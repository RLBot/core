using RLBot.Flat;

namespace RLBotCS.Server.ServerMessage;

readonly struct DistributeFieldInfo : IServerMessage
{
    public DistributeFieldInfo(FieldInfoT fieldInfo, long matchGeneration = 0)
    {
        FieldInfo = fieldInfo;
        MatchGeneration = matchGeneration;
    }

    public FieldInfoT FieldInfo { get; }
    public long MatchGeneration { get; }

    public ServerAction Execute(ServerContext context)
    {
        if (MatchGeneration != 0 && !context.IsCurrentMatchGeneration(MatchGeneration))
            return ServerAction.Continue;

        if (context.DeferMatchConfigUntilFieldInfo && MatchGeneration != 0)
        {
            // FieldInfo accepts the current RLBotSim request. Promote the
            // pending config only when it belongs to this generation, then send
            // the accepted config and field as one matching pair.
            if (context.TakeAcceptedMatchConfig(MatchGeneration) is not { } config)
                return ServerAction.Continue;

            context.FieldInfo = FieldInfo;
            context.MatchConfig = config;
            context.DistributeIntroData(config, FieldInfo);

            return ServerAction.Continue;
        }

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
