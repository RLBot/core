using RLBot.Flat;

namespace RLBotCS.Server.BridgeMessage;

readonly struct UpdatePerformanceMonitor(PerformanceMonitor Mode) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        context.PerfMonitor.SetDisplayMode(Mode);
    }

    public void SimHandleMessage(SimContext context)
    {
        // context.Logger.LogDebug("UpdatePerformanceMonitor is unsupported with RLBotSim");
    }
}
