using Microsoft.Extensions.Logging;
using RLBot.Flat;

namespace RLBotCS.Server.BridgeMessage;

readonly struct ShowQuickChat(MatchCommT MatchComm) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        if (context.GameState.GameCars.TryGetValue(MatchComm.Index, out var car))
            context.QuickChat.AddChat(MatchComm, car.Name, context.GameState.SecondsElapsed);
    }

    public void SimHandleMessage(SimContext context)
    {
        context.Logger.LogDebug("ShowQuickChat is unsupported with RLBotSim");
    }
}
