using RLBot.Flat;
using RLBotCS.Conversion;
using RLBotCS.Server.ServerMessage;

namespace RLBotCS.Server.BridgeMessage;

/// <summary>
/// Begins the process of starting a match on the <see cref="BridgeHandler"/>.
/// This message should only be sent from the <see cref="FlatBuffersServer"/>,
/// not from <see cref="FlatBuffersSession"/>, as the <see cref="FlatBuffersServer"/>
/// needs to be reset too to avoid distributing old match configs.
/// </summary>
readonly struct StartMatch : IBridgeMessage
{
    public StartMatch(
        MatchConfigurationT matchConfig,
        long generation,
        int? initiatingClientId = null
    )
    {
        MatchConfig = matchConfig;
        Generation = generation;
        InitiatingClientId = initiatingClientId;
    }

    public MatchConfigurationT MatchConfig { get; }
    public long Generation { get; }
    public int? InitiatingClientId { get; }

    public void BridgeHandleMessage(BridgeContext context)
    {
        context.AgentMapping.SetAgents(MatchConfig);
        context.MatchStarter.StartMatch(MatchConfig, context.GetPlayerSpawner()); // May modify the match config
        context.UpdateTimeMutators();
        context.PerfMonitor.SetDisplayMode(MatchConfig.PerformanceMonitor);

        // Handle messages that required a match config
        foreach (var infoRequest in context.WaitingAgentRequests)
        {
            infoRequest.BridgeHandleMessage(context);
        }

        foreach (var setLoadoutsMsg in context.WaitingInitLoadouts)
        {
            setLoadoutsMsg.BridgeHandleMessage(context);
        }

        context.WaitingAgentRequests.Clear();
        context.WaitingInitLoadouts.Clear();

        if (context.MatchStarter.HasSpawnedMap)
        {
            // We are not going to load a new map, so we reuse the old field info.
            context.Writer.TryWrite(new DistributeFieldInfo(context.GameState.ToFieldInfo()));
        }
    }

    public void SimHandleMessage(SimContext context)
    {
        context.AgentMapping.SetAgents(MatchConfig);
        context.MatchStarter.StartMatch(MatchConfig); // May modify the match config

        // SimHandler holds the context lock while it handles bridge messages and
        // while it reads from RLBotSim. A reply cannot arrive before the request
        // is queued below.
        if (
            !context.SocketSpecWriter!.Write(
                InterfaceMessageUnion.FromMatchConfiguration(MatchConfig)
            )
        )
        {
            context.RejectLocalMatchStart(
                Generation,
                InitiatingClientId,
                "Core could not send the match configuration to RLBotSim. "
                    + "The configuration is too large for the protocol frame."
            );
            return;
        }

        context.SocketSpecWriter.Send();
        context.PrepareMatchStart(Generation, InitiatingClientId);
    }
}
