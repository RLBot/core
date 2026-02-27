using System.Net.Sockets;
using System.Threading.Channels;
using Bridge.Conversion;
using Bridge.TCP;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.Conversion;
using RLBotCS.ManagerTools;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;
using MatchPhase = Bridge.Models.Message.MatchPhase;

namespace RLBotCS.Server;

class SimHandler(
    ChannelWriter<IServerMessage> writer,
    ChannelReader<IBridgeMessage> reader,
    NetworkStream stream,
    MatchStarter matchStarter
)
{
    private readonly SimContext _context = new(writer, reader, stream, matchStarter);

    private async Task HandleInternalMessages()
    {
        _context.Logger.LogDebug("Started reading internal messages");

        await foreach (IBridgeMessage message in _context.Reader.ReadAllAsync())
        {
            lock (_context)
            {
                try
                {
                    message.SimHandleMessage(_context);
                }
                catch (Exception e)
                {
                    _context.Logger.LogError(
                        $"Error while handling message in SimHandler: {e}"
                    );
                }
            }
        }
    }

    private async Task HandleServer()
    {
        _context.Logger.LogInformation("Connected to RLBotSim");

        await foreach (CorePacket message in _context.SocketSpecReader.ReadAllCoreAsync())
        {
            lock (_context)
            {
                bool keepRunning = _context.ParseClientMessage(message);
                if (keepRunning)
                    continue;
                return;
            }
        }
    }

    public void BlockingRun() =>
        Task.WhenAny(Task.Run(HandleInternalMessages), Task.Run(HandleServer)).Wait();

    public void Cleanup()
    {
        lock (_context)
        {
            _context.Logger.LogDebug("Shutting down SimHandler");
            _context.Writer.TryComplete();
        }
    }
}
