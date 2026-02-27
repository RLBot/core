namespace RLBotCS.Server.BridgeMessage;

readonly struct UnreserveAgents(int clientId) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context) =>
        context.AgentMapping.UnreserveAgents(clientId);

    public void SimHandleMessage(SimContext context) =>
        context.AgentMapping.UnreserveAgents(clientId);
}
