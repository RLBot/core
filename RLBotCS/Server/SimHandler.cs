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
    Stream stream,
    MatchStarter matchStarter
)
{
    private readonly SimContext _context = new(writer, reader, stream, matchStarter);

    private bool _serverConnectionEnded;

    internal async Task HandleInternalMessages()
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
                catch (Exception e) when (e is IOException or ObjectDisposedException)
                {
                    // The connection can have a partial frame, so it cannot be
                    // used for more reads or writes.
                    _context.Logger.LogDebug(
                        "RLBotSim connection closed while writing a packet."
                    );
                    return;
                }
                catch (Exception e)
                {
                    _context.Logger.LogError(
                        $"Error while handling message in SimHandler: {e}"
                    );
                }
            }
        }

        SendSimulatorShutdown();
    }

    /// <summary>Tells RLBotSim to shut down when the Core bridge channel
    /// completes. An ordinary Core shutdown otherwise leaves the simulator
    /// connection open until the process exits.</summary>
    private void SendSimulatorShutdown()
    {
        lock (_context)
        {
            if (_serverConnectionEnded)
                return;

            try
            {
                if (
                    _context.SocketSpecWriter.Write(
                        InterfaceMessageUnion.FromStopCommand(new() { ShutdownServer = true })
                    )
                )
                    _context.SocketSpecWriter.Send();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // The simulator connection is already closed.
            }
        }
    }

    internal async Task HandleServer()
    {
        _context.Logger.LogInformation("Connected to RLBotSim");

        try
        {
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
        finally
        {
            lock (_context)
                _serverConnectionEnded = true;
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
