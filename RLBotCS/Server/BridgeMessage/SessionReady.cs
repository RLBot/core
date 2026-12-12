namespace RLBotCS.Server.BridgeMessage;

readonly struct SessionReady(int ClientId) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context)
    {
        context.AgentMapping.ReadyAgents(ClientId);
        context.MatchStarter.CheckAgentReadyStatus(context.GetPlayerSpawner());
    }

    public void SimHandleMessage(SimContext context)
    {
        context.AgentMapping.ReadyAgents(ClientId);
        context.TryStartMatch();
    }
}
