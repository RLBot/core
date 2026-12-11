using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Channels;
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

        public void BeginMatch(MatchConfigurationT config) =>
            new StartMatchMessage(config).SimHandleMessage(Context);

        public void StopMatch() => new EndMatch().SimHandleMessage(Context);

        public void FieldInfo() => Context.ParseClientMessage(CreateFieldInfoPacket());

        public void Ready(int clientId, string agentId)
        {
            Assert.IsNotNull(
                Context.AgentMapping.ReserveAgent(clientId, agentId),
                $"Could not reserve agent {agentId}"
            );
            new SessionReady(clientId).SimHandleMessage(Context);
        }

        public int StartCommandCount()
        {
            int count = 0;
            foreach (InterfaceMessage message in ReadInterfaceMessages())
            {
                if (message == InterfaceMessage.StartCommand)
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
                    new FieldInfoT { BoostPads = [], Goals = [], Tiles = [] }
                ),
            };
            builder.Finish(CorePacket.Pack(builder, packet).Value);
            return CorePacket.GetRootAsCorePacket(new ByteBuffer(builder.SizedByteArray()));
        }
    }
}
