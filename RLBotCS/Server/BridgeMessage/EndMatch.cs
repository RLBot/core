using Microsoft.Extensions.Logging;
using RLBot.Flat;

namespace RLBotCS.Server.BridgeMessage;

readonly struct EndMatch() : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        context.MatchCommandQueue.AddMatchEndCommand();
        context.MatchCommandQueue.Flush();
        context.MatchStarter.ResetMatchStarting();
    }

    public void SimHandleMessage(SimContext context)
    {
        context.CancelMatchStart();
        context.MatchStarter.ResetMatchStarting();
        context.SocketSpecWriter!.Write(
            InterfaceMessageUnion.FromStopCommand(new() { ShutdownServer = false })
        );
        context.SocketSpecWriter!.Send();
    }
}
