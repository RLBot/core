using RLBotCS.ManagerTools;
using RLBotCS.Server.BridgeMessage;

namespace RLBotCS.Server.ServerMessage;

readonly struct StopMatch(bool ShutdownServer) : IServerMessage
{
    public ServerAction Execute(ServerContext context)
    {
        context.Predictions.Invalidate();
        context.Predictor.SetMode(PredictionMode.Unsupported);

        if (ShutdownServer)
        {
            context.IncomingMessagesWriter.TryComplete();
            return ServerAction.Stop;
        }

        context.FieldInfo = null;
        context.LastTickPacket = null;
        context.MatchConfig = null;
        context.Bridge.TryWrite(new ClearRenders());
        context.Bridge.TryWrite(new EndMatch());

        foreach (var (writer, _) in context.Sessions.Values)
            writer.TryWrite(new SessionMessage.StopMatch(ShutdownServer));

        return ServerAction.Continue;
    }
}
