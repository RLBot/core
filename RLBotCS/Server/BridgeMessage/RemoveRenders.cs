namespace RLBotCS.Server.BridgeMessage;

readonly struct RemoveRenders(int ClientId, int RenderId) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context) =>
        context.RenderingMgmt.RemoveRenderGroup(ClientId, RenderId);

    public void SimHandleMessage(SimContext context) =>
        context.RemoveRenderGroup(ClientId, RenderId);
}
