using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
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
using BridgeStartMatch = RLBotCS.Server.BridgeMessage.StartMatch;

namespace RLBotCSTests.Server;

[TestClass]
public class SimHandlerTests
{
    [TestMethod]
    public async Task BridgeCompletionSendsShutdownToSimulator()
    {
        var server = Channel.CreateUnbounded<IServerMessage>();
        var bridge = Channel.CreateUnbounded<IBridgeMessage>();
        using MemoryStream simOutput = new();
        SimHandler handler = new(
            server.Writer,
            bridge.Reader,
            simOutput,
            new MatchStarter(0, 0)
        );

        bridge.Writer.TryComplete();
        await handler.HandleInternalMessages().WaitAsync(TimeSpan.FromSeconds(5));

        byte[] data = simOutput.ToArray();
        Assert.IsGreaterThan(2, data.Length, "RLBotSim received no shutdown packet");

        int payloadLength = (data[0] << 8) | data[1];
        Assert.HasCount(2 + payloadLength, data);

        InterfacePacket packet = InterfacePacket.GetRootAsInterfacePacket(
            new ByteBuffer(data, 2)
        );
        Assert.AreEqual(InterfaceMessage.StopCommand, packet.MessageType);
        Assert.IsTrue(packet.MessageAsStopCommand().ShutdownServer);

        handler.Cleanup();
    }

    [TestMethod]
    public async Task DisconnectedSimulatorClientDoesNotHoldReusedAgent()
    {
        const string agentId = "test/bot";

        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient simClient = new();
        Task connect = simClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint!);
        using TcpClient coreClient = await listener.AcceptTcpClientAsync();
        await connect;
        coreClient.NoDelay = true;
        simClient.NoDelay = true;

        NetworkStream simStream = simClient.GetStream();
        var serverMessages = Channel.CreateUnbounded<IServerMessage>();
        var bridge = Channel.CreateUnbounded<IBridgeMessage>();
        SimHandler handler = new(
            serverMessages.Writer,
            bridge.Reader,
            coreClient.GetStream(),
            new MatchStarter(0, 0)
        );
        Task handlerTask = Task.Run(handler.BlockingRun);

        try
        {
            using CancellationTokenSource cts = new(TimeSpan.FromSeconds(10));

            bridge.Writer.TryWrite(new BridgeStartMatch(CreateSingleBotConfig(), 1, 1));
            InterfacePacket request = await ReadInterfacePacketAsync(simStream, cts.Token);
            Assert.AreEqual(InterfaceMessage.MatchConfiguration, request.MessageType);

            var oldSession = Channel.CreateUnbounded<SessionMessage>();
            var newSession = Channel.CreateUnbounded<SessionMessage>();

            TaskCompletionSource cleaned = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            TaskCompletionSource queued = new(
                TaskCreationOptions.RunContinuationsAsynchronously
            );

            bridge.Writer.TryWrite(new AgentReservationRequest(1, oldSession.Writer, agentId));
            oldSession.Writer.TryComplete();
            bridge.Writer.TryWrite(new UnreserveAgents(1, oldSession.Writer));
            bridge.Writer.TryWrite(new SignalMessage(() => cleaned.TrySetResult()));
            await cleaned.Task.WaitAsync(TimeSpan.FromSeconds(5));

            bridge.Writer.TryWrite(new AgentReservationRequest(1, newSession.Writer, agentId));
            bridge.Writer.TryWrite(new SignalMessage(() => queued.TrySetResult()));
            await queued.Task.WaitAsync(TimeSpan.FromSeconds(5));

            SpecStreamWriter writer = new(simStream);
            writer.Write(
                CoreMessageUnion.FromFieldInfo(
                    new FieldInfoT
                    {
                        BoostPads = [],
                        Goals = [],
                        Tiles = [],
                    }
                )
            );
            writer.Send();

            SessionMessage reply = await newSession.Reader.ReadAsync(cts.Token);
            Assert.IsInstanceOfType<SessionMessage.PlayerIdPairs>(reply);
            Assert.IsFalse(oldSession.Reader.TryRead(out _));

            bridge.Writer.TryWrite(new SessionReady(1));

            int startCommands = 0;
            DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (DateTime.UtcNow < deadline)
            {
                using CancellationTokenSource readCts = new(deadline - DateTime.UtcNow);
                InterfacePacket packet;
                try
                {
                    packet = await ReadInterfacePacketAsync(simStream, readCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (packet.MessageType == InterfaceMessage.StartCommand)
                    startCommands++;
            }

            Assert.AreEqual(1, startCommands, "the reused agent did not start exactly once");
        }
        finally
        {
            bridge.Writer.TryComplete();
            coreClient.Close();
            handler.Cleanup();
            try
            {
                await handlerTask.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException) { }
        }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task SessionCleanupRoutesUnreserveByMode(bool deferMatchConfigUntilFieldInfo)
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient client = new();
        Task connect = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint!);
        using TcpClient peer = await listener.AcceptTcpClientAsync();
        await connect;

        var incoming = Channel.CreateUnbounded<SessionMessage>();
        var serverMessages = Channel.CreateUnbounded<IServerMessage>();
        var bridge = Channel.CreateUnbounded<IBridgeMessage>();
        FlatBuffersSession session = new(
            peer,
            1,
            incoming,
            serverMessages.Writer,
            bridge.Writer,
            DebugRendering.OffByDefault,
            false,
            deferMatchConfigUntilFieldInfo
        );

        session.Cleanup();

        List<IBridgeMessage> bridgeMessages = [];
        while (bridge.Reader.TryRead(out IBridgeMessage? message))
            bridgeMessages.Add(message);

        Assert.AreEqual(
            !deferMatchConfigUntilFieldInfo,
            bridgeMessages.Any(message => message is UnreserveAgents),
            "the direct unreserve did not match the session mode"
        );
        Assert.IsTrue(serverMessages.Reader.TryRead(out IServerMessage? closed));
        Assert.IsInstanceOfType<SessionClosed>(closed);
    }

    private static async Task<InterfacePacket> ReadInterfacePacketAsync(
        Stream stream,
        CancellationToken token
    )
    {
        byte[] header = new byte[2];
        await stream.ReadExactlyAsync(header, token);
        int length = (header[0] << 8) | header[1];
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, token);
        return InterfacePacket.GetRootAsInterfacePacket(new ByteBuffer(payload));
    }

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
                            AgentId = "test/bot",
                        }
                    ),
                },
            ],
            ScriptConfigurations = [],
        };

    private sealed class SignalMessage(Action action) : IBridgeMessage
    {
        public void BridgeHandleMessage(BridgeContext context) => action();

        public void SimHandleMessage(SimContext context) => action();
    }

    [TestMethod]
    public async Task ClosedSimulatorDoesNotReceiveShutdownPacket()
    {
        var server = Channel.CreateUnbounded<IServerMessage>();
        var bridge = Channel.CreateUnbounded<IBridgeMessage>();
        using MemoryStream simOutput = new();
        SimHandler handler = new(
            server.Writer,
            bridge.Reader,
            simOutput,
            new MatchStarter(0, 0)
        );

        await handler.HandleServer().WaitAsync(TimeSpan.FromSeconds(5));
        bridge.Writer.TryComplete();
        await handler.HandleInternalMessages().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(0L, simOutput.Length, "a closed simulator received a shutdown packet");

        handler.Cleanup();
    }
}
