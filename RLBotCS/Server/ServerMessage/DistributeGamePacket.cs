using RLBot.Flat;

namespace RLBotCS.Server.ServerMessage;

readonly struct DistributeGamePacket : IServerMessage
{
    public DistributeGamePacket(GamePacketT packet, long matchGeneration = 0)
    {
        Packet = packet;
        MatchGeneration = matchGeneration;
    }

    public GamePacketT Packet { get; }
    public long MatchGeneration { get; }

    public ServerAction Execute(ServerContext context)
    {
        if (MatchGeneration != 0 && !context.IsCurrentMatchGeneration(MatchGeneration))
            return ServerAction.Continue;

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
