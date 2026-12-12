using RLBot.Flat;

namespace RLBotCS.Server.BridgeMessage;

readonly struct RunConsoleCommand(ConsoleCommandT command) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        context.MatchCommandQueue.AddConsoleCommand(command.Command);
    }

    public void SimHandleMessage(SimContext context)
    {
        // context.Logger.LogDebug("RunConsoleCommand is unsupported with RLBotSim");
    }
}
