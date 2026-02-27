using Microsoft.Extensions.Logging;

namespace RLBotCS.Server.BridgeMessage;

readonly struct RemoveClientRenders(int ClientId) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context) =>
        context.RenderingMgmt.ClearClientRenders(ClientId);

    public void SimHandleMessage(SimContext context)
    {
        context.Logger.LogDebug("RemoveClientRenders is unsupported with RLBotSim");
    }
}
