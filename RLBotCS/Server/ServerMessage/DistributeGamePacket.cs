using RLBot.Flat;

namespace RLBotCS.Server.ServerMessage;

readonly struct DistributeGamePacket(GamePacketT Packet) : IServerMessage
{
    public ServerAction Execute(ServerContext context)
    {
        context.LastTickPacket = Packet;
        context.DistributeMessage(new SessionMessage.DistributeGameState(Packet));

        if (
            context.Predictor.PreparePacket(Packet, context.PredictionSessions.Count > 0) is
            { } frame
        )
            context.Predictions.TrySchedule(context.Predictor.CurrentMode, frame);

        return ServerAction.Continue;
    }
}
