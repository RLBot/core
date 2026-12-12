using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.FlatBuffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;
using StartMatchMessage = RLBotCS.Server.BridgeMessage.StartMatch;

namespace RLBotCSTests.Server;

[TestClass]
public class StartCommandTests
{
    private const string BotAgentId = "test/bot";
    private const string ScriptAgentId = "test/script";

    [TestMethod]
    public void FieldInfoStartsHumanOnlyMatch()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig());

        Assert.AreEqual(0, harness.StartCommandCount(), "a match without FieldInfo started");

        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void FieldInfoBeforeAgentsStartsWhenLastAgentIsReady()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateAgentConfig());

        harness.FieldInfo();
        Assert.AreEqual(0, harness.StartCommandCount(), "the match started before all agents");

        harness.Ready(1, BotAgentId);
        Assert.AreEqual(0, harness.StartCommandCount(), "the match started before all agents");

        harness.Ready(2, ScriptAgentId);
        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void EarlyAgentRequestsAreHandledAfterFieldInfo()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();
        var request = new AgentReservationRequest(1, session.Writer, BotAgentId);
        request.SimHandleMessage(harness.Context);

        harness.BeginMatch(CreateAgentConfig());
        Assert.IsFalse(session.Reader.TryRead(out _));

        harness.FieldInfo();
        Assert.IsTrue(session.Reader.TryRead(out var reply));
        Assert.IsInstanceOfType<SessionMessage.PlayerIdPairs>(reply);
        Assert.AreEqual(0, harness.StartCommandCount());

        new SessionReady(1).SimHandleMessage(harness.Context);
        harness.Ready(2, ScriptAgentId);
        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void AgentRequestsWaitForAcceptance()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateAgentConfig());
        new AgentReservationRequest(1, session.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );

        Assert.IsFalse(
            session.Reader.TryRead(out _),
            "a pending config reserved an agent before acceptance"
        );

        harness.FieldInfo();

        Assert.IsTrue(session.Reader.TryRead(out var reply));
        Assert.IsInstanceOfType<SessionMessage.PlayerIdPairs>(reply);
        Assert.AreEqual(0, harness.StartCommandCount());

        new SessionReady(1).SimHandleMessage(harness.Context);
        harness.Ready(2, ScriptAgentId);
        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void RejectedPendingMatchDoesNotReserveAgents()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateAgentConfig(), generation: 1);
        new AgentReservationRequest(1, session.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );

        harness.Reject("the map is not available");
        Assert.IsFalse(session.Reader.TryRead(out _), "the rejected match reserved an agent");

        harness.BeginMatch(CreateAgentConfig(), generation: 2);
        harness.FieldInfo();

        Assert.IsFalse(
            session.Reader.TryRead(out _),
            "a reservation from the rejected match bound to the replacement"
        );
    }

    [TestMethod]
    public void InitLoadoutWaitsForAcceptance()
    {
        using Harness harness = new();
        var loadout = new SetInitLoadout(new PlayerLoadoutT(), PlayerId: 1);

        harness.BeginMatch(CreateAgentConfig());
        loadout.SimHandleMessage(harness.Context);

        Assert.AreEqual(
            0,
            harness.InterfaceMessageCount(InterfaceMessage.SetLoadout),
            "a pending config received a loadout before acceptance"
        );

        harness.FieldInfo();

        Assert.AreEqual(1, harness.InterfaceMessageCount(InterfaceMessage.SetLoadout));
    }

    [TestMethod]
    public void AgentsBeforeFieldInfoStartsOnFieldInfo()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateAgentConfig());

        harness.Ready(1, BotAgentId);
        harness.Ready(2, ScriptAgentId);
        Assert.AreEqual(0, harness.StartCommandCount(), "the match started without FieldInfo");

        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void StartCommandIsSentOnce()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateAgentConfig());
        harness.Ready(1, BotAgentId);
        harness.Ready(2, ScriptAgentId);
        harness.FieldInfo();

        harness.FieldInfo();
        new SessionReady(1).SimHandleMessage(harness.Context);

        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void StopBlocksStartUntilReplacement()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateAgentConfig());
        harness.StopMatch();

        harness.Ready(1, BotAgentId);
        harness.Ready(2, ScriptAgentId);
        harness.FieldInfo();
        Assert.AreEqual(0, harness.StartCommandCount(), "a stopped match started");

        harness.BeginMatch(CreateAgentConfig());
        harness.Ready(3, BotAgentId);
        harness.Ready(4, ScriptAgentId);
        harness.FieldInfo();

        Assert.AreEqual(1, harness.StartCommandCount(), "the replacement match did not start");
    }

    [TestMethod]
    public void ReplacementMatchStartsAgain()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig());
        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount());

        harness.BeginMatch(CreateHumanOnlyConfig());
        harness.FieldInfo();

        Assert.AreEqual(2, harness.StartCommandCount());
    }

    [TestMethod]
    public void RejectedMatchDoesNotStartAndCanBeRetried()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 7, clientId: 41);

        harness.Reject("the map is not available");

        Assert.AreEqual(0, harness.StartCommandCount(), "a rejected match started");
        Assert.IsNull(harness.Context.MatchConfig, "the rejected config was kept");

        MatchStartRejected rejection = harness
            .DrainServerMessages()
            .OfType<MatchStartRejected>()
            .Single();
        Assert.AreEqual(7L, rejection.Generation);

        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 8);
        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount(), "the replacement match did not start");
    }

    [TestMethod]
    public void RejectionOfReplacedRequestDoesNotClearTheNewerRequest()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 1);
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 2);

        harness.Reject("the first configuration failed");

        Assert.IsNotNull(harness.Context.MatchConfig, "the replacement config was cleared");
        Assert.AreEqual(0, harness.StartCommandCount());
        Assert.IsEmpty(harness.DrainServerMessages().OfType<MatchStartRejected>());

        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount(), "the replacement match did not start");
    }

    [TestMethod]
    public void SupersededFieldInfoIsIgnored()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 1);
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 2);

        harness.FieldInfo();
        Assert.AreEqual(0, harness.StartCommandCount(), "a replaced match started");
        Assert.IsEmpty(harness.DrainServerMessages().OfType<DistributeFieldInfo>());

        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount(), "the latest match did not start");

        DistributeFieldInfo fieldInfo = harness
            .DrainServerMessages()
            .OfType<DistributeFieldInfo>()
            .Single();
        Assert.AreEqual(2L, fieldInfo.MatchGeneration);
    }

    [TestMethod]
    public void PausedFramesBeforeStartAreDistributedAfterFieldInfo()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateAgentConfig(), generation: 3);

        harness.SendGamePacket();
        Assert.IsEmpty(harness.DrainServerMessages().OfType<DistributeGamePacket>());

        harness.FieldInfo();
        // The agents are not ready, so the match has not started.
        Assert.AreEqual(0, harness.StartCommandCount());

        harness.SendGamePacket();
        DistributeGamePacket packet = harness
            .DrainServerMessages()
            .OfType<DistributeGamePacket>()
            .Single();
        Assert.AreEqual(3L, packet.MatchGeneration);
    }

    [TestMethod]
    public void StopDropsGamePacketsUntilReplacement()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 4);
        harness.FieldInfo();
        harness.StopMatch();
        harness.DrainServerMessages();

        harness.SendGamePacket();
        Assert.IsEmpty(harness.DrainServerMessages().OfType<DistributeGamePacket>());

        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 5);
        harness.FieldInfo();
        harness.SendGamePacket();
        DistributeGamePacket packet = harness
            .DrainServerMessages()
            .OfType<DistributeGamePacket>()
            .Single();
        Assert.AreEqual(5L, packet.MatchGeneration);
    }

    [TestMethod]
    public void OldFieldInfoAfterStopDoesNotStartNewRequest()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 1);
        harness.StopMatch();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 2);

        harness.FieldInfo();
        Assert.AreEqual(0, harness.StartCommandCount(), "an old reply started the new match");
        Assert.IsEmpty(harness.DrainServerMessages().OfType<DistributeFieldInfo>());

        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount(), "the new match did not start");

        DistributeFieldInfo fieldInfo = harness
            .DrainServerMessages()
            .OfType<DistributeFieldInfo>()
            .Single();
        Assert.AreEqual(2L, fieldInfo.MatchGeneration);
    }

    [TestMethod]
    public void OldRejectionAfterStopDoesNotRejectNewRequest()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 1);
        harness.StopMatch();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 2);

        harness.Reject("the old configuration failed");

        Assert.IsNotNull(
            harness.Context.MatchConfig,
            "the old rejection cleared the new request"
        );
        Assert.IsEmpty(harness.DrainServerMessages().OfType<MatchStartRejected>());

        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount(), "the new match did not start");
    }

    [TestMethod]
    public void ZeroAgentMatchStartsOnFieldInfo()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateZeroAgentConfig());

        harness.FieldInfo();

        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void DisconnectedClientReservationDoesNotBindAtAcceptance()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateAgentConfig());
        new AgentReservationRequest(1, session.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );

        // Simulate FlatBuffersSession.Cleanup for client 1.
        session.Writer.TryComplete();
        new UnreserveAgents(1, session.Writer).SimHandleMessage(harness.Context);

        harness.FieldInfo();

        Assert.IsNotNull(
            harness.Context.AgentMapping.ReserveAgent(2, BotAgentId),
            "a queued reservation from a disconnected client survived acceptance"
        );
    }

    [TestMethod]
    public void ReservationReleasedWhenDisconnectFollowsAcceptance()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateSingleBotConfig());
        new AgentReservationRequest(1, session.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );

        harness.FieldInfo();

        Assert.IsTrue(session.Reader.TryRead(out var reply));
        Assert.IsInstanceOfType<SessionMessage.PlayerIdPairs>(reply);
        Assert.IsNull(
            harness.Context.AgentMapping.ReserveAgent(2, BotAgentId),
            "the accepted match did not reserve the agent"
        );

        // Simulate FlatBuffersSession.Cleanup after FieldInfo accepted the match.
        session.Writer.TryComplete();
        new UnreserveAgents(1, session.Writer).SimHandleMessage(harness.Context);

        Assert.IsNotNull(
            harness.Context.AgentMapping.ReserveAgent(2, BotAgentId),
            "the agent stayed reserved to the closed session"
        );
    }

    [TestMethod]
    public void DisconnectedOldSessionKeepsNewSessionWithReusedClientId()
    {
        using Harness harness = new();
        var oldSession = Channel.CreateUnbounded<SessionMessage>();
        var newSession = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateSingleBotConfig());
        new AgentReservationRequest(1, oldSession.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );
        new AgentReservationRequest(1, newSession.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );

        new UnreserveAgents(1, oldSession.Writer).SimHandleMessage(harness.Context);

        harness.FieldInfo();

        Assert.IsFalse(
            oldSession.Reader.TryRead(out _),
            "the closed session received a reservation"
        );
        Assert.IsTrue(
            newSession.Reader.TryRead(out var reply),
            "a reused client id lost the newer session's reservation"
        );
        Assert.IsInstanceOfType<SessionMessage.PlayerIdPairs>(reply);

        new SessionReady(1).SimHandleMessage(harness.Context);
        Assert.AreEqual(1, harness.StartCommandCount());

        new SessionReady(1).SimHandleMessage(harness.Context);
        Assert.AreEqual(1, harness.StartCommandCount(), "a second ready sent another start");
    }

    [TestMethod]
    public void OtherClientReservationSurvivesDisconnect()
    {
        using Harness harness = new();
        var botSession = Channel.CreateUnbounded<SessionMessage>();
        var scriptSession = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateAgentConfig());
        new AgentReservationRequest(1, botSession.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );
        new AgentReservationRequest(2, scriptSession.Writer, ScriptAgentId).SimHandleMessage(
            harness.Context
        );

        new UnreserveAgents(1, botSession.Writer).SimHandleMessage(harness.Context);

        harness.FieldInfo();

        Assert.IsFalse(botSession.Reader.TryRead(out _));
        Assert.IsTrue(scriptSession.Reader.TryRead(out var reply));
        Assert.IsInstanceOfType<SessionMessage.PlayerIdPairs>(reply);

        new SessionReady(2).SimHandleMessage(harness.Context);
        harness.Ready(3, BotAgentId);
        Assert.AreEqual(1, harness.StartCommandCount());
    }

    [TestMethod]
    public void DisconnectedClientLoadoutIsNotSentAtAcceptance()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateAgentConfig());
        new AgentReservationRequest(1, session.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );
        new SetInitLoadout(
            new PlayerLoadoutT(),
            PlayerId: 1,
            ClientId: 1,
            SessionWriter: session.Writer
        ).SimHandleMessage(harness.Context);

        new UnreserveAgents(1, session.Writer).SimHandleMessage(harness.Context);

        harness.FieldInfo();

        Assert.AreEqual(
            0,
            harness.InterfaceMessageCount(InterfaceMessage.SetLoadout),
            "a queued loadout from a disconnected client reached the simulator"
        );
    }

    [TestMethod]
    public void OtherClientLoadoutSurvivesDisconnect()
    {
        using Harness harness = new();
        var other = Channel.CreateUnbounded<SessionMessage>();
        var owner = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateAgentConfig());
        new AgentReservationRequest(2, owner.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );
        new SetInitLoadout(
            new PlayerLoadoutT(),
            PlayerId: 1,
            ClientId: 2,
            SessionWriter: owner.Writer
        ).SimHandleMessage(harness.Context);

        new UnreserveAgents(1, other.Writer).SimHandleMessage(harness.Context);

        harness.FieldInfo();

        Assert.AreEqual(1, harness.InterfaceMessageCount(InterfaceMessage.SetLoadout));
    }

    [TestMethod]
    public void ClosedSessionLoadoutIsSkippedBeforeUnreserve()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();
        using CancellationTokenSource liveness = new();

        harness.BeginMatch(CreateSingleBotConfig());

        // The old client already owns the player. The loadout is queued for the
        // pending config, and cleanup cancels liveness before the server forwards
        // the unreserve.
        Assert.IsNotNull(harness.Context.AgentMapping.ReserveAgent(1, BotAgentId));
        new SetInitLoadout(
            new PlayerLoadoutT(),
            PlayerId: 1,
            ClientId: 1,
            SessionWriter: session.Writer,
            Liveness: liveness.Token
        ).SimHandleMessage(harness.Context);

        liveness.Cancel();
        session.Writer.TryComplete();

        harness.FieldInfo();

        Assert.AreEqual(
            0,
            harness.InterfaceMessageCount(InterfaceMessage.SetLoadout),
            "a closed session's owned loadout reached the simulator before the unreserve"
        );
    }

    [TestMethod]
    public void ClosedSessionReservationIsSkippedBeforeUnreserve()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();
        using CancellationTokenSource liveness = new();

        harness.BeginMatch(CreateSingleBotConfig());
        new AgentReservationRequest(
            1,
            session.Writer,
            BotAgentId,
            liveness.Token
        ).SimHandleMessage(harness.Context);

        liveness.Cancel();

        harness.FieldInfo();

        Assert.IsFalse(
            session.Reader.TryRead(out _),
            "the closed session received a reservation"
        );
        Assert.IsNotNull(
            harness.Context.AgentMapping.ReserveAgent(2, BotAgentId),
            "a closed session's queued reservation owned the agent before the unreserve"
        );
    }

    [TestMethod]
    public void StaleLoadoutWithoutReservationIsSkipped()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateSingleBotConfig());
        new SetInitLoadout(
            new PlayerLoadoutT(),
            PlayerId: 1,
            ClientId: 1,
            SessionWriter: session.Writer
        ).SimHandleMessage(harness.Context);

        harness.FieldInfo();

        Assert.AreEqual(
            0,
            harness.InterfaceMessageCount(InterfaceMessage.SetLoadout),
            "a loadout was applied without a matching reservation"
        );
    }

    [TestMethod]
    public void LateReservationForwardedAfterCleanupDoesNotOwnAgent()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();

        harness.BeginMatch(CreateSingleBotConfig());

        // Simulate the old ordering: cleanup reached the bridge before the
        // server forwarded the session's intro request.
        session.Writer.TryComplete();
        new UnreserveAgents(1, session.Writer).SimHandleMessage(harness.Context);
        new AgentReservationRequest(1, session.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );

        harness.FieldInfo();

        Assert.IsNotNull(
            harness.Context.AgentMapping.ReserveAgent(2, BotAgentId),
            "a late reservation from a closed session owned the agent"
        );
    }

    [TestMethod]
    public void RejectionClearsStartupRequests()
    {
        using Harness harness = new();
        var session = Channel.CreateUnbounded<SessionMessage>();
        new AgentReservationRequest(1, session.Writer, BotAgentId).SimHandleMessage(
            harness.Context
        );
        Assert.IsFalse(session.Reader.TryRead(out _));

        harness.BeginMatch(CreateAgentConfig(), generation: 1);
        harness.Reject("the map is not available");
        Assert.IsFalse(session.Reader.TryRead(out _), "the rejected match reserved an agent");

        harness.BeginMatch(CreateAgentConfig(), generation: 2);
        harness.FieldInfo();

        Assert.IsFalse(
            session.Reader.TryRead(out _),
            "a request from the rejected match bound to the replacement"
        );
        Assert.AreEqual(0, harness.StartCommandCount());
    }

    [TestMethod]
    public void OversizedConfigurationIsRejectedWithoutBeingQueued()
    {
        using Harness harness = new();
        MatchConfigurationT config = CreateHumanOnlyConfig();
        config.ScriptConfigurations =
        [
            new ScriptConfigurationT
            {
                Name = "Large",
                RootDir = new string('a', 70_000),
                RunCommand = "script",
                ScriptId = 1,
                AgentId = "test/large",
            },
        ];

        harness.BeginMatch(config, generation: 11, clientId: 23);

        Assert.AreEqual(0, harness.StartCommandCount(), "an unsent config started");
        Assert.AreEqual(0, harness.SimOutputLength, "part of an unsent config was written");
        Assert.IsNull(harness.Context.MatchConfig);

        MatchStartRejected rejection = harness
            .DrainServerMessages()
            .OfType<MatchStartRejected>()
            .Single();
        Assert.AreEqual(11L, rejection.Generation);

        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 12);
        harness.FieldInfo();
        Assert.AreEqual(1, harness.StartCommandCount(), "the replacement match did not start");
    }

    [TestMethod]
    public async Task SimulatorRejectionMatchCommParses()
    {
        const string reason = "unsupported game mode";
        byte[] payload = BuildMatchCommPayload(
            "rlbotsim/rejected",
            Encoding.UTF8.GetBytes(reason)
        );
        byte[] frame = new byte[2 + payload.Length];
        frame[0] = (byte)(payload.Length >> 8);
        frame[1] = (byte)payload.Length;
        payload.CopyTo(frame, 2);

        using MemoryStream stream = new(frame);
        SpecStreamReader reader = new(stream);

        CorePacket? packet = null;
        await foreach (CorePacket message in reader.ReadAllCoreAsync())
            packet = message;

        Assert.IsNotNull(packet);
        Assert.AreEqual(CoreMessage.MatchComm, packet.Value.MessageType);
        MatchCommT comm = packet.Value.MessageAsMatchComm().UnPack();
        Assert.AreEqual("rlbotsim/rejected", comm.Display);
        Assert.AreEqual(reason, Encoding.UTF8.GetString(comm.Content.ToArray()));
    }

    private static byte[] BuildMatchCommPayload(string display, byte[] content)
    {
        FlatBufferBuilder builder = new(64);
        CorePacketT packet = new()
        {
            Message = CoreMessageUnion.FromMatchComm(
                new MatchCommT { Display = display, Content = [.. content] }
            ),
        };
        builder.Finish(CorePacket.Pack(builder, packet).Value);
        return builder.SizedByteArray();
    }

    [TestMethod]
    public void ViewerPredictionTokenRoutesAfterAcceptance()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 5);
        harness.FieldInfo();
        harness.DrainServerMessages();

        harness.Predict("7");

        List<IServerMessage> enabled = harness.DrainServerMessages();
        SimulatorPredictionSubscription subscription = enabled
            .OfType<SimulatorPredictionSubscription>()
            .Single();
        Assert.AreEqual(7UL, subscription.Token);
        Assert.AreEqual(5L, subscription.MatchGeneration);
        Assert.IsFalse(enabled.Any(message => message is SendMatchComm));

        harness.Predict("0");

        List<IServerMessage> disabled = harness.DrainServerMessages();
        SimulatorPredictionSubscription cleared = disabled
            .OfType<SimulatorPredictionSubscription>()
            .Single();
        Assert.AreEqual(0UL, cleared.Token);
        Assert.AreEqual(5L, cleared.MatchGeneration);
        Assert.IsFalse(disabled.Any(message => message is SendMatchComm));
    }

    [TestMethod]
    public void RejectionMatchCommIsAppliedWithoutRelay()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateAgentConfig(), generation: 3);

        harness.Reject("the map is not available");

        List<IServerMessage> messages = harness.DrainServerMessages();
        MatchStartRejected rejection = messages.OfType<MatchStartRejected>().Single();
        Assert.AreEqual(3L, rejection.Generation);
        Assert.IsFalse(messages.Any(message => message is SendMatchComm));
    }

    [TestMethod]
    public void ViewerPredictionTokenIsIgnoredBeforeAcceptance()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 5);

        harness.Predict("7");

        Assert.IsFalse(
            harness.DrainServerMessages().OfType<SimulatorPredictionSubscription>().Any()
        );
    }

    [TestMethod]
    public void InvalidViewerPredictionTokenIsIgnored()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 5);
        harness.FieldInfo();
        harness.DrainServerMessages();

        harness.Predict("not-a-number");

        Assert.IsFalse(
            harness.DrainServerMessages().OfType<SimulatorPredictionSubscription>().Any()
        );
    }

    [TestMethod]
    public void UnknownSimulatorMatchCommIsNotRelayed()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 5);
        harness.FieldInfo();
        harness.DrainServerMessages();

        harness.Comm("rlbotsim/unknown", "hello");

        List<IServerMessage> messages = harness.DrainServerMessages();
        Assert.IsFalse(
            messages.Any(message =>
                message is SimulatorPredictionSubscription or MatchStartRejected
            )
        );
        Assert.IsFalse(messages.Any(message => message is SendMatchComm));
    }

    [TestMethod]
    public void PredictionResponseWritesMatchCommThenRenderGroup()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 5);
        harness.FieldInfo();
        harness.Predict("7");
        harness.DrainServerMessages();

        long start = harness.SimOutputLength;
        RenderGroupT group = new() { Id = 99, RenderMessages = [] };
        harness.Context.TryForwardBallPrediction(7, 42, 3.5f, group, 5);

        List<InterfacePacket> packets = harness.ReadInterfacePackets(start);
        Assert.HasCount(2, packets);
        Assert.AreEqual(InterfaceMessage.MatchComm, packets[0].MessageType);

        MatchCommT comm = packets[0].MessageAsMatchComm().UnPack();
        Assert.AreEqual("rlbotsim/prediction", comm.Display);
        Assert.AreEqual("7:42:3.5", Encoding.ASCII.GetString(comm.Content.ToArray()));

        Assert.AreEqual(InterfaceMessage.RenderGroup, packets[1].MessageType);
        RenderGroupT rendered = packets[1].MessageAsRenderGroup().UnPack();
        Assert.AreEqual(SimulationBallPrediction.GroupId, rendered.Id);
    }

    [TestMethod]
    public void UnavailablePredictionResponseClearsTheGroup()
    {
        using Harness harness = new();
        harness.BeginMatch(CreateHumanOnlyConfig(), generation: 5);
        harness.FieldInfo();
        harness.Predict("7");
        harness.DrainServerMessages();

        long start = harness.SimOutputLength;
        harness.Context.TryForwardBallPrediction(7, 42, 3.5f, null, 5);

        List<InterfacePacket> packets = harness.ReadInterfacePackets(start);
        Assert.HasCount(2, packets);
        Assert.AreEqual(InterfaceMessage.MatchComm, packets[0].MessageType);

        MatchCommT comm = packets[0].MessageAsMatchComm().UnPack();
        Assert.AreEqual("rlbotsim/prediction", comm.Display);
        Assert.AreEqual("7:42:0", Encoding.ASCII.GetString(comm.Content.ToArray()));

        Assert.AreEqual(InterfaceMessage.RemoveRenderGroup, packets[1].MessageType);
        Assert.AreEqual(
            SimulationBallPrediction.GroupId,
            packets[1].MessageAsRemoveRenderGroup().Id
        );
    }

    private static MatchConfigurationT CreateAgentConfig() =>
        new()
        {
            LauncherArg = "",
            AutoStartAgents = false,
            GameMapUpk = "",
            PlayerConfigurations =
            [
                new PlayerConfigurationT
                {
                    Team = 0,
                    PlayerId = 1,
                    Variety = PlayerClassUnion.FromCustomBot(
                        new CustomBotT
                        {
                            Name = "Bot",
                            RootDir = ".",
                            RunCommand = "bot",
                            AgentId = BotAgentId,
                        }
                    ),
                },
            ],
            ScriptConfigurations =
            [
                new ScriptConfigurationT
                {
                    Name = "Script",
                    RootDir = ".",
                    RunCommand = "script",
                    ScriptId = 2,
                    AgentId = ScriptAgentId,
                },
            ],
        };

    private static MatchConfigurationT CreateSingleBotConfig() =>
        new()
        {
            LauncherArg = "",
            AutoStartAgents = false,
            GameMapUpk = "",
            PlayerConfigurations =
            [
                new PlayerConfigurationT
                {
                    Team = 0,
                    PlayerId = 1,
                    Variety = PlayerClassUnion.FromCustomBot(
                        new CustomBotT
                        {
                            Name = "Bot",
                            RootDir = ".",
                            RunCommand = "bot",
                            AgentId = BotAgentId,
                        }
                    ),
                },
            ],
            ScriptConfigurations = [],
        };

    private static MatchConfigurationT CreateHumanOnlyConfig() =>
        new()
        {
            LauncherArg = "",
            AutoStartAgents = false,
            GameMapUpk = "",
            PlayerConfigurations =
            [
                new PlayerConfigurationT
                {
                    Team = 0,
                    PlayerId = 1,
                    Variety = PlayerClassUnion.FromHuman(new HumanT()),
                },
            ],
            ScriptConfigurations = [],
        };

    private static MatchConfigurationT CreateZeroAgentConfig() =>
        new()
        {
            LauncherArg = "",
            AutoStartAgents = false,
            GameMapUpk = "",
            PlayerConfigurations = [],
            ScriptConfigurations = [],
        };

    private sealed class Harness : IDisposable
    {
        private readonly MemoryStream _simOutput = new();
        private readonly Channel<IServerMessage> _serverMessages =
            Channel.CreateUnbounded<IServerMessage>();
        private readonly Channel<IBridgeMessage> _bridgeMessages =
            Channel.CreateUnbounded<IBridgeMessage>();

        public Harness()
        {
            Context = new SimContext(
                _serverMessages.Writer,
                _bridgeMessages.Reader,
                _simOutput,
                new MatchStarter(0, 0)
            );
        }

        public SimContext Context { get; }

        public long SimOutputLength => _simOutput.Length;

        private long _nextGeneration = 1;

        public void BeginMatch(
            MatchConfigurationT config,
            long? generation = null,
            int? clientId = null
        )
        {
            long requestGeneration = generation ?? _nextGeneration++;
            if (generation is long explicitGeneration)
                _nextGeneration = Math.Max(_nextGeneration, explicitGeneration + 1);

            new StartMatchMessage(config, requestGeneration, clientId).SimHandleMessage(
                Context
            );
        }

        public void StopMatch() => new EndMatch().SimHandleMessage(Context);

        public void FieldInfo() => Context.ParseClientMessage(CreateFieldInfoPacket());

        public void Reject(string reason) =>
            Context.ParseClientMessage(
                CreateMatchCommPacket("rlbotsim/rejected", Encoding.UTF8.GetBytes(reason))
            );

        public void Predict(string content) =>
            Context.ParseClientMessage(
                CreateMatchCommPacket("rlbotsim/prediction", Encoding.ASCII.GetBytes(content))
            );

        public void Comm(string display, string content) =>
            Context.ParseClientMessage(
                CreateMatchCommPacket(display, Encoding.UTF8.GetBytes(content))
            );

        public void SendGamePacket() => Context.ParseClientMessage(CreateGamePacketPacket());

        public List<IServerMessage> DrainServerMessages()
        {
            List<IServerMessage> messages = [];
            while (_serverMessages.Reader.TryRead(out IServerMessage? message))
                messages.Add(message);

            return messages;
        }

        public void Ready(int clientId, string agentId)
        {
            Assert.IsNotNull(
                Context.AgentMapping.ReserveAgent(clientId, agentId),
                $"Could not reserve agent {agentId}"
            );
            new SessionReady(clientId).SimHandleMessage(Context);
        }

        public int StartCommandCount() => InterfaceMessageCount(InterfaceMessage.StartCommand);

        public List<InterfacePacket> ReadInterfacePackets(long start)
        {
            byte[] data = _simOutput.ToArray();
            List<InterfacePacket> packets = [];
            int offset = (int)start;
            while (offset + 2 <= data.Length)
            {
                int length = (data[offset] << 8) | data[offset + 1];
                offset += 2;
                if (offset + length > data.Length)
                    break;

                packets.Add(
                    InterfacePacket.GetRootAsInterfacePacket(new ByteBuffer(data, offset))
                );
                offset += length;
            }

            return packets;
        }

        public int InterfaceMessageCount(InterfaceMessage messageType)
        {
            int count = 0;
            foreach (InterfaceMessage message in ReadInterfaceMessages())
            {
                if (message == messageType)
                    count++;
            }

            return count;
        }

        public void Dispose()
        {
            _simOutput.Dispose();
            _serverMessages.Writer.TryComplete();
            _bridgeMessages.Writer.TryComplete();
        }

        private List<InterfaceMessage> ReadInterfaceMessages()
        {
            byte[] data = _simOutput.ToArray();
            List<InterfaceMessage> messages = [];
            int offset = 0;
            while (offset + 2 <= data.Length)
            {
                int length = (data[offset] << 8) | data[offset + 1];
                offset += 2;
                if (offset + length > data.Length)
                    break;

                InterfacePacket packet = InterfacePacket.GetRootAsInterfacePacket(
                    new ByteBuffer(data, offset)
                );
                messages.Add(packet.MessageType);
                offset += length;
            }

            return messages;
        }

        private static CorePacket CreateFieldInfoPacket()
        {
            FlatBufferBuilder builder = new(64);
            CorePacketT packet = new()
            {
                Message = CoreMessageUnion.FromFieldInfo(
                    new FieldInfoT
                    {
                        BoostPads = [],
                        Goals = [],
                        Tiles = [],
                    }
                ),
            };
            builder.Finish(CorePacket.Pack(builder, packet).Value);
            return CorePacket.GetRootAsCorePacket(new ByteBuffer(builder.SizedByteArray()));
        }

        private static CorePacket CreateGamePacketPacket()
        {
            FlatBufferBuilder builder = new(64);
            CorePacketT packet = new()
            {
                Message = CoreMessageUnion.FromGamePacket(
                    new GamePacketT
                    {
                        Players = [],
                        BoostPads = [],
                        Balls = [],
                        MatchInfo = new MatchInfoT(),
                        Teams = [],
                        Tiles = [],
                    }
                ),
            };
            builder.Finish(CorePacket.Pack(builder, packet).Value);
            return CorePacket.GetRootAsCorePacket(new ByteBuffer(builder.SizedByteArray()));
        }

        private static CorePacket CreateMatchCommPacket(string display, byte[] content)
        {
            FlatBufferBuilder builder = new(64);
            CorePacketT packet = new()
            {
                Message = CoreMessageUnion.FromMatchComm(
                    new MatchCommT { Display = display, Content = [.. content] }
                ),
            };
            builder.Finish(CorePacket.Pack(builder, packet).Value);
            return CorePacket.GetRootAsCorePacket(new ByteBuffer(builder.SizedByteArray()));
        }
    }
}
