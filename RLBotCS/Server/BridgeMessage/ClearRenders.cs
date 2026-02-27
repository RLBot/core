using Microsoft.Extensions.Logging;

namespace RLBotCS.Server.BridgeMessage;

readonly struct ClearRenders() : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        context.QuickChat.ClearChats();
        context.PerfMonitor.ClearAll();
        context.RenderingMgmt.ClearAllRenders();
    }

    public void SimHandleMessage(SimContext context)
    {
        context.Logger.LogDebug("ClearRenders is unsupported with RLBotSim");
    }
}
