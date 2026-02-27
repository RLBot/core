using RLBot.Flat;

namespace RLBotCS.Server.ServerMessage;

readonly struct DistributeFieldInfo(FieldInfoT FieldInfo) : IServerMessage
{
    public ServerAction Execute(ServerContext context)
    {
        context.FieldInfo = FieldInfo;

        // Distribute the field info to all waiting sessions
        foreach (var writer in context.WaitingFieldInfoRequests)
        {
            writer.TryWrite(new SessionMessage.FieldInfo(context.FieldInfo));
        }

        context.WaitingFieldInfoRequests.Clear();

        return ServerAction.Continue;
    }
}
