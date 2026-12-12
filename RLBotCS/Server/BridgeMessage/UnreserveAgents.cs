using System.Threading.Channels;

namespace RLBotCS.Server.BridgeMessage;

readonly struct UnreserveAgents(
    int clientId,
    ChannelWriter<SessionMessage>? sessionWriter = null
) : IBridgeMessage
{
    public void BridgeHandleMessage(BridgeContext context) =>
        context.AgentMapping.UnreserveAgents(clientId);

    public void SimHandleMessage(SimContext context)
    {
        context.AgentMapping.UnreserveAgents(clientId);

        // Remove startup requests that the closed session queued before
        // acceptance. The writer verifies that a reused client id does not
        // remove a newer session's request.
        if (sessionWriter is not null)
            context.RemoveWaitingStartupRequests(clientId, sessionWriter);
    }
}
