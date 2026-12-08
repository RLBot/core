using RLBot.Flat;

namespace RLBotCS.Server.BridgeMessage;

readonly struct AddRenders(int ClientId, int RenderId, List<RenderMessageT> RenderItems)
    : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        lock (context)
            context.RenderingMgmt.AddRenderGroup(
                ClientId,
                RenderId,
                RenderItems,
                context.GameState
            );
    }

    public void SimHandleMessage(SimContext context) =>
        context.AddRenderGroup(ClientId, RenderId, RenderItems);
}
