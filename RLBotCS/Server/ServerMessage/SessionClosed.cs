using RLBotCS.Server.BridgeMessage;

namespace RLBotCS.Server.ServerMessage;

readonly struct SessionClosed(int ClientId) : IServerMessage
{
    public ServerAction Execute(ServerContext context)
    {
        context.Bridge.TryWrite(new RemoveClientRenders(ClientId));

        // A session can close while it waits for the accepted intro data. Drop
        // its waiters so a later match cannot send data to the closed session.
        if (context.Sessions.Remove(ClientId, out var session))
        {
            context.WaitingIntroDataRequests.Remove(session.writer);
            context.WaitingMatchConfigRequests.Remove(session.writer);
            context.WaitingFieldInfoRequests.Remove(session.writer);

            // Send the simulator unreserve on the server queue. This orders it
            // after the session's IntroDataRequest, which forwards the agent
            // reservation, and after any earlier queued startup request.
            if (context.DeferMatchConfigUntilFieldInfo)
                context.Bridge.TryWrite(new UnreserveAgents(ClientId, session.writer));
        }

        if (
            context.PredictionSessions.Remove(ClientId)
            && context.PredictionSessions.Count == 0
        )
            context.Predictions.Invalidate();
        context.MissedMessagesCount.Remove(ClientId);

        return ServerAction.Continue;
    }
}
