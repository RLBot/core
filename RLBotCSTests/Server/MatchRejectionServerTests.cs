using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;
using BridgeStartMatch = RLBotCS.Server.BridgeMessage.StartMatch;
using ServerStartMatch = RLBotCS.Server.ServerMessage.StartMatch;

namespace RLBotCSTests.Server;

[TestClass]
[DoNotParallelize]
public class MatchRejectionServerTests
{
    [TestMethod]
    public void StartMatchCarriesGenerationAndSessionToSimulator()
    {
        using Harness harness = new();
        MatchConfigurationT config = CreateConfig();

        long generation = harness.StartMatch(config, clientId: 42);

        BridgeStartMatch start = harness.ReadStartMatch();
        Assert.AreEqual(generation, start.Generation);
        Assert.AreEqual(42, start.InitiatingClientId);
        Assert.AreSame(config, start.MatchConfig);
    }

    [TestMethod]
    public void RejectionOnlyClearsTheCurrentRequest()
    {
        using Harness harness = new();
        MatchConfigurationT first = CreateConfig();
        MatchConfigurationT second = CreateConfig();
        long firstGeneration = harness.StartMatch(first);
        long secondGeneration = harness.StartMatch(second);
        harness.Context.FieldInfo = new FieldInfoT
        {
            BoostPads = [],
            Goals = [],
            Tiles = [],
        };
        harness.Context.LastTickPacket = new GamePacketT();

        new MatchStartRejected(firstGeneration).Execute(harness.Context);

        Assert.AreSame(second, harness.Context.MatchConfig);
        Assert.IsNotNull(
            harness.Context.FieldInfo,
            "a stale rejection cleared the replacement match"
        );
        Assert.IsNotNull(harness.Context.LastTickPacket);

        new MatchStartRejected(secondGeneration).Execute(harness.Context);

        Assert.IsNull(harness.Context.MatchConfig);
        Assert.IsNull(harness.Context.FieldInfo);
        Assert.IsNull(harness.Context.LastTickPacket);
        Assert.AreEqual(0L, harness.Context.MatchGeneration);
        Assert.AreEqual(PredictionMode.Unsupported, harness.Context.Predictor.CurrentMode);
    }

    [TestMethod]
    public void RejectionResetsMatchSettingsAndQueuesSessionsForNextConfig()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.Context.Sessions[1] = (session.Writer, null!);
        harness.Context.WaitingMatchConfigRequests.Add(session.Writer);
        harness.Context.WaitingFieldInfoRequests.Add(session.Writer);

        MatchConfigurationT config = CreateConfig();
        config.EnableRendering = DebugRendering.OnByDefault;
        config.EnableStateSetting = true;
        long generation = harness.StartMatch(config);
        Drain(session.Reader);

        new MatchStartRejected(generation).Execute(harness.Context);

        Assert.AreEqual(DebugRendering.OffByDefault, harness.Context.RenderingIsEnabled);
        Assert.IsFalse(harness.Context.StateSettingIsEnabled);
        Assert.Contains(session.Writer, harness.Context.WaitingMatchConfigRequests);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.IsTrue(
            messages.Any(m => m is SessionMessage.RendersAllowed { Allowed: false })
        );
        Assert.IsTrue(
            messages.Any(m => m is SessionMessage.StateSettingAllowed { Allowed: false })
        );
        Assert.IsTrue(messages.Any(m => m is SessionMessage.StopMatch { Force: false }));

        harness.StartMatch(CreateConfig());
        Assert.IsTrue(
            Drain(session.Reader).Any(m => m is SessionMessage.MatchConfig),
            "the next match config did not reach the waiting session"
        );
    }

    [TestMethod]
    public void StopClearsTheMatchGeneration()
    {
        using Harness harness = new();
        long generation = harness.StartMatch(CreateConfig());

        new StopMatch(false).Execute(harness.Context);

        Assert.AreEqual(0L, harness.Context.MatchGeneration);
        Assert.IsNull(harness.Context.MatchConfig);

        new MatchStartRejected(generation).Execute(harness.Context);
        Assert.IsNull(harness.Context.MatchConfig);
    }

    [TestMethod]
    public void StaleSimulatorRepliesAreDropped()
    {
        using Harness harness = new();
        long oldGeneration = harness.StartMatch(CreateConfig());
        long newGeneration = harness.StartMatch(CreateConfig());
        FieldInfoT fieldInfo = new()
        {
            BoostPads = [],
            Goals = [],
            Tiles = [],
        };
        GamePacketT packet = CreateGamePacket();

        new DistributeFieldInfo(fieldInfo, oldGeneration).Execute(harness.Context);
        Assert.IsNull(harness.Context.FieldInfo);

        new DistributeFieldInfo(fieldInfo, newGeneration).Execute(harness.Context);
        Assert.AreSame(fieldInfo, harness.Context.FieldInfo);

        new DistributeGamePacket(packet, oldGeneration).Execute(harness.Context);
        Assert.IsNull(harness.Context.LastTickPacket);

        new DistributeGamePacket(packet, newGeneration).Execute(harness.Context);
        Assert.AreSame(packet, harness.Context.LastTickPacket);
    }

    [TestMethod]
    public void PendingConfigIsReplacedBeforeAcceptance()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.RequestIntroData(1, session.Writer);

        MatchConfigurationT first = CreateConfig();
        MatchConfigurationT second = CreateConfig();
        long firstGeneration = harness.StartMatch(first);
        long secondGeneration = harness.StartMatch(second);

        Assert.IsNull(harness.Context.MatchConfig, "a pending config was exposed");
        Assert.AreSame(second, harness.Context.PendingMatchConfig);
        Assert.IsEmpty(Drain(session.Reader), "a pending config reached the session");

        FieldInfoT firstField = CreateFieldInfo();
        FieldInfoT secondField = CreateFieldInfo();

        new DistributeFieldInfo(firstField, firstGeneration).Execute(harness.Context);

        Assert.IsEmpty(Drain(session.Reader), "a stale field was paired with the replacement");
        Assert.IsNull(harness.Context.MatchConfig);
        Assert.AreSame(second, harness.Context.PendingMatchConfig);

        new DistributeFieldInfo(secondField, secondGeneration).Execute(harness.Context);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.IntroData intro = Assert.IsInstanceOfType<SessionMessage.IntroData>(
            messages[0]
        );
        Assert.AreSame(second, intro.Config);
        Assert.AreSame(secondField, intro.Info);
        Assert.AreSame(second, harness.Context.MatchConfig);
        Assert.AreSame(secondField, harness.Context.FieldInfo);
        Assert.IsNull(harness.Context.PendingMatchConfig);
    }

    [TestMethod]
    public void StaleRejectionKeepsTheReplacementPendingConfig()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.RequestIntroData(1, session.Writer);

        long firstGeneration = harness.StartMatch(CreateConfig());
        MatchConfigurationT second = CreateConfig();
        long secondGeneration = harness.StartMatch(second);

        new MatchStartRejected(firstGeneration).Execute(harness.Context);

        Assert.AreSame(second, harness.Context.PendingMatchConfig);
        Assert.IsNull(harness.Context.MatchConfig);
        Assert.IsEmpty(Drain(session.Reader), "a stale rejection reached the session");

        FieldInfoT fieldInfo = CreateFieldInfo();
        new DistributeFieldInfo(fieldInfo, secondGeneration).Execute(harness.Context);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.IntroData intro = Assert.IsInstanceOfType<SessionMessage.IntroData>(
            messages[0]
        );
        Assert.AreSame(second, intro.Config);
        Assert.AreSame(fieldInfo, intro.Info);
    }

    [TestMethod]
    public void RejectedPendingConfigIsNeverSentAndReplacementIsPaired()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.RequestIntroData(1, session.Writer);

        long rejectedGeneration = harness.StartMatch(CreateConfig());
        new MatchStartRejected(rejectedGeneration).Execute(harness.Context);

        Assert.IsNull(harness.Context.MatchConfig);
        Assert.IsNull(harness.Context.PendingMatchConfig);
        Assert.IsEmpty(Drain(session.Reader), "a rejected config reached the session");

        MatchConfigurationT replacement = CreateConfig();
        long acceptedGeneration = harness.StartMatch(replacement);
        Assert.IsEmpty(Drain(session.Reader), "a pending replacement reached the session");

        FieldInfoT fieldInfo = CreateFieldInfo();
        new DistributeFieldInfo(fieldInfo, acceptedGeneration).Execute(harness.Context);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.IntroData intro = Assert.IsInstanceOfType<SessionMessage.IntroData>(
            messages[0]
        );
        Assert.AreSame(replacement, intro.Config);
        Assert.AreSame(fieldInfo, intro.Info);
    }

    [TestMethod]
    public void SessionJoiningWhilePendingWaitsForAcceptance()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        MatchConfigurationT config = CreateConfig();
        long generation = harness.StartMatch(config);

        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.RequestIntroData(1, session.Writer);
        Assert.IsEmpty(Drain(session.Reader), "a pending config reached a new session");

        FieldInfoT fieldInfo = CreateFieldInfo();
        new DistributeFieldInfo(fieldInfo, generation).Execute(harness.Context);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.IntroData intro = Assert.IsInstanceOfType<SessionMessage.IntroData>(
            messages[0]
        );
        Assert.AreSame(config, intro.Config);
        Assert.AreSame(fieldInfo, intro.Info);
    }

    [TestMethod]
    public void SessionJoiningAfterAcceptanceReceivesAcceptedPair()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        MatchConfigurationT config = CreateConfig();
        long generation = harness.StartMatch(config);
        FieldInfoT fieldInfo = CreateFieldInfo();
        new DistributeFieldInfo(fieldInfo, generation).Execute(harness.Context);

        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.RequestIntroData(1, session.Writer);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.IntroData intro = Assert.IsInstanceOfType<SessionMessage.IntroData>(
            messages[0]
        );
        Assert.AreSame(config, intro.Config);
        Assert.AreSame(fieldInfo, intro.Info);
    }

    [TestMethod]
    public void WaiterSurvivesStopUntilNextAcceptance()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.RequestIntroData(1, session.Writer);

        harness.StartMatch(CreateConfig());
        new StopMatch(false).Execute(harness.Context);
        Assert.IsEmpty(Drain(session.Reader));

        MatchConfigurationT replacement = CreateConfig();
        long generation = harness.StartMatch(replacement);
        FieldInfoT fieldInfo = CreateFieldInfo();
        new DistributeFieldInfo(fieldInfo, generation).Execute(harness.Context);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.IntroData intro = Assert.IsInstanceOfType<SessionMessage.IntroData>(
            messages[0]
        );
        Assert.AreSame(replacement, intro.Config);
        Assert.AreSame(fieldInfo, intro.Info);
    }

    [TestMethod]
    public async Task FullIntroQueueClosesTheWaitingSession()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var session = Channel.CreateBounded<SessionMessage>(1);
        Assert.IsTrue(session.Writer.TryWrite(new SessionMessage.RendersAllowed(false)));

        harness.RequestIntroData(1, session.Writer);
        long generation = harness.StartMatch(CreateConfig());

        new DistributeFieldInfo(CreateFieldInfo(), generation).Execute(harness.Context);

        Assert.IsTrue(session.Reader.TryRead(out _), "the original queue item was lost");
        await session.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.IsEmpty(harness.Context.WaitingIntroDataRequests);
    }

    [TestMethod]
    public async Task FullIntroQueueOnJoinSkipsAgentReservation()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        MatchConfigurationT config = CreateConfig();
        long generation = harness.StartMatch(config);
        new DistributeFieldInfo(CreateFieldInfo(), generation).Execute(harness.Context);

        var session = Channel.CreateBounded<SessionMessage>(1);
        Assert.IsTrue(session.Writer.TryWrite(new SessionMessage.RendersAllowed(false)));

        new IntroDataRequest(
            1,
            session.Writer,
            AgentId: "test/agent",
            WantsBallPredictions: false
        ).Execute(harness.Context);

        Assert.IsTrue(session.Reader.TryRead(out _), "the original queue item was lost");
        await session.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.IsFalse(harness.HasBridgeMessage<AgentReservationRequest>());
    }

    [TestMethod]
    public void SessionClosedRemovesOnlyItsIntroWaiter()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var closed = Channel.CreateUnbounded<SessionMessage>();
        var retained = Channel.CreateUnbounded<SessionMessage>();
        harness.Context.Sessions[1] = (closed.Writer, null!);
        harness.Context.Sessions[2] = (retained.Writer, null!);

        harness.RequestIntroData(1, closed.Writer);
        harness.RequestIntroData(2, retained.Writer);
        Assert.HasCount(2, harness.Context.WaitingIntroDataRequests);

        new SessionClosed(1).Execute(harness.Context);

        Assert.DoesNotContain(closed.Writer, harness.Context.WaitingIntroDataRequests);
        Assert.Contains(retained.Writer, harness.Context.WaitingIntroDataRequests);

        long generation = harness.StartMatch(CreateConfig());
        Drain(retained.Reader);
        new DistributeFieldInfo(CreateFieldInfo(), generation).Execute(harness.Context);

        Assert.IsEmpty(Drain(closed.Reader), "a closed session received intro data");
        List<SessionMessage> messages = Drain(retained.Reader);
        Assert.HasCount(1, messages);
        Assert.IsInstanceOfType<SessionMessage.IntroData>(messages[0]);
    }

    [TestMethod]
    public void ClosedIntroRequestForwardsNoReservation()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var session = Channel.CreateUnbounded<SessionMessage>();
        using CancellationTokenSource liveness = new();
        liveness.Cancel();

        new IntroDataRequest(
            1,
            session.Writer,
            AgentId: "test/agent",
            WantsBallPredictions: true,
            Liveness: liveness.Token
        ).Execute(harness.Context);

        Assert.IsEmpty(harness.Context.WaitingIntroDataRequests);
        Assert.IsEmpty(harness.Context.PredictionSessions);
        Assert.IsFalse(harness.DrainBridge().Any(m => m is AgentReservationRequest));
    }

    [TestMethod]
    public void SessionClosedRoutesSimulatorUnreserveAfterIntroRequest()
    {
        using Harness harness = new(deferMatchConfigUntilFieldInfo: true);
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.Context.Sessions[1] = (session.Writer, null!);

        new IntroDataRequest(
            1,
            session.Writer,
            AgentId: "test/agent",
            WantsBallPredictions: false
        ).Execute(harness.Context);
        new SessionClosed(1).Execute(harness.Context);

        List<IBridgeMessage> messages = harness.DrainBridge();
        int reservation = messages.FindIndex(m => m is AgentReservationRequest);
        int unreserve = messages.FindIndex(m => m is UnreserveAgents);

        Assert.IsGreaterThanOrEqualTo(
            0,
            reservation,
            "the intro request forwarded no reservation"
        );
        Assert.IsGreaterThan(
            reservation,
            unreserve,
            "the close was routed before the intro request"
        );
    }

    [TestMethod]
    public void RocketLeagueSessionClosedDoesNotRouteUnreserve()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.Context.Sessions[1] = (session.Writer, null!);

        new IntroDataRequest(
            1,
            session.Writer,
            AgentId: "test/agent",
            WantsBallPredictions: false
        ).Execute(harness.Context);
        new SessionClosed(1).Execute(harness.Context);

        List<IBridgeMessage> messages = harness.DrainBridge();
        Assert.IsFalse(
            messages.Any(message => message is UnreserveAgents),
            "the Rocket League path used the simulator route"
        );
    }

    [TestMethod]
    public void RocketLeagueStillDistributesConfigBeforeFieldInfo()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();
        harness.RequestIntroData(1, session.Writer);

        MatchConfigurationT config = CreateConfig();
        harness.StartMatch(config);

        List<SessionMessage> messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.MatchConfig matchConfig =
            Assert.IsInstanceOfType<SessionMessage.MatchConfig>(messages[0]);
        Assert.AreSame(config, matchConfig.Config);
        Assert.AreSame(config, harness.Context.MatchConfig);

        FieldInfoT fieldInfo = CreateFieldInfo();
        new DistributeFieldInfo(fieldInfo).Execute(harness.Context);

        messages = Drain(session.Reader);
        Assert.HasCount(1, messages);
        SessionMessage.FieldInfo field = Assert.IsInstanceOfType<SessionMessage.FieldInfo>(
            messages[0]
        );
        Assert.AreSame(fieldInfo, field.Info);
        Assert.AreSame(fieldInfo, harness.Context.FieldInfo);
    }

    [TestMethod]
    public void RepliesWithoutGenerationAreAcceptedForRocketLeague()
    {
        using Harness harness = new();
        FieldInfoT fieldInfo = new()
        {
            BoostPads = [],
            Goals = [],
            Tiles = [],
        };
        GamePacketT packet = CreateGamePacket();

        new DistributeFieldInfo(fieldInfo).Execute(harness.Context);
        new DistributeGamePacket(packet).Execute(harness.Context);

        Assert.AreSame(fieldInfo, harness.Context.FieldInfo);
        Assert.AreSame(packet, harness.Context.LastTickPacket);
    }

    private static MatchConfigurationT CreateConfig() =>
        new()
        {
            LauncherArg = "",
            AutoStartAgents = false,
            GameMapUpk = "",
            PlayerConfigurations = [],
            ScriptConfigurations = [],
        };

    private static FieldInfoT CreateFieldInfo() =>
        new()
        {
            BoostPads = [],
            Goals = [],
            Tiles = [],
        };

    private static GamePacketT CreateGamePacket() =>
        new()
        {
            Players = [],
            BoostPads = [],
            Balls = [],
            MatchInfo = new MatchInfoT(),
            Teams = [],
            Tiles = [],
        };

    private static List<SessionMessage> Drain(ChannelReader<SessionMessage> reader)
    {
        List<SessionMessage> messages = [];
        while (reader.TryRead(out SessionMessage? message))
            messages.Add(message);

        return messages;
    }

    private sealed class Harness : IDisposable
    {
        private readonly Channel<IServerMessage> _incoming =
            Channel.CreateUnbounded<IServerMessage>();
        private readonly Channel<IBridgeMessage> _bridge =
            Channel.CreateUnbounded<IBridgeMessage>();

        public Harness(bool deferMatchConfigUntilFieldInfo = false) =>
            Context = new ServerContext(_incoming, _bridge.Writer)
            {
                DeferMatchConfigUntilFieldInfo = deferMatchConfigUntilFieldInfo,
            };

        public ServerContext Context { get; }

        public long StartMatch(MatchConfigurationT config, int? clientId = null)
        {
            new ServerStartMatch(config, clientId).Execute(Context);
            return Context.MatchGeneration;
        }

        public void RequestIntroData(int clientId, ChannelWriter<SessionMessage> writer) =>
            new IntroDataRequest(
                clientId,
                writer,
                AgentId: "",
                WantsBallPredictions: false
            ).Execute(Context);

        public bool HasBridgeMessage<T>()
            where T : IBridgeMessage
        {
            while (_bridge.Reader.TryRead(out IBridgeMessage? message))
            {
                if (message is T)
                    return true;
            }

            return false;
        }

        public List<IBridgeMessage> DrainBridge()
        {
            List<IBridgeMessage> messages = [];
            while (_bridge.Reader.TryRead(out IBridgeMessage? message))
                messages.Add(message);

            return messages;
        }

        public BridgeStartMatch ReadStartMatch()
        {
            while (_bridge.Reader.TryRead(out IBridgeMessage? message))
            {
                if (message is BridgeStartMatch start)
                    return start;
            }

            throw new AssertFailedException("The server did not send a StartMatch message.");
        }

        public void Dispose() { }
    }
}
