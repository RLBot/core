using RLBotCS.Server.BridgeMessage;

namespace RLBotCS.Server.ServerMessage;

readonly struct SessionClosed(int ClientId) : IServerMessage
{
    public ServerAction Execute(ServerContext context)
    {
        context.Bridge.TryWrite(new RemoveClientRenders(ClientId));
        context.Sessions.Remove(ClientId);
        if (
            context.PredictionSessions.Remove(ClientId)
            && context.PredictionSessions.Count == 0
        )
            context.Predictions.Invalidate();
        context.MissedMessagesCount.Remove(ClientId);

        return ServerAction.Continue;
    }
}
