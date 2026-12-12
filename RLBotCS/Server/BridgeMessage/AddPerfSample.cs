using Microsoft.Extensions.Logging;

namespace RLBotCS.Server.BridgeMessage;

readonly struct AddPerfSample(uint Index, bool GotInput) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        if (context.GameState.GameCars.TryGetValue(Index, out var car))
            context.PerfMonitor.AddSample(car.Name, GotInput);
    }

    public void SimHandleMessage(SimContext context)
    {
        // context.Logger.LogDebug("AddPerfSample is unsupported with RLBotSim");
    }
}
