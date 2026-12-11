using System;
using System.IO;
using System.Threading.Channels;
using System.Threading.Tasks;
using Google.FlatBuffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;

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
