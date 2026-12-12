using System.Threading;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;

namespace RLBotCS.Server.BridgeMessage;

readonly struct AgentReservationRequest(
    int ClientId,
    ChannelWriter<SessionMessage> SessionWriter,
    string AgentId,
    CancellationToken Liveness = default
) : IBridgeMessage
{
    /// <summary>True when the session closed before this request was applied.</summary>
    public bool IsSessionClosed => Liveness.IsCancellationRequested;

    /// <summary>Returns true when this request belongs to the given session.
    /// A client id can be reused, so the session writer verifies ownership.</summary>
    public bool BelongsToSession(
        int matchClientId,
        ChannelWriter<SessionMessage> matchSessionWriter
    ) => ClientId == matchClientId && ReferenceEquals(SessionWriter, matchSessionWriter);

    public void HandleMessage(
        MatchConfigurationT? matchConfig,
        List<AgentReservationRequest> waitingAgentRequests,
        AgentMapping agentMapping,
        ILogger logger
    )
    {
        if (Liveness.IsCancellationRequested)
            return;

        if (matchConfig == null)
        {
            waitingAgentRequests.Add(this);
            return;
        }

        bool isHivemind = false;

        foreach (var player in matchConfig.PlayerConfigurations)
        {
            if (player.Variety.Value is CustomBotT bot && bot.AgentId == AgentId)
            {
                isHivemind = bot.Hivemind;
                break;
            }
        }

        if (isHivemind)
        {
            if (agentMapping.ReserveAgents(ClientId, AgentId) is var (players, team))
            {
                if (SessionWriter.TryWrite(new SessionMessage.PlayerIdPairs(team, players)))
                    return;

                // The session closed before it received the reservation. Release
                // the new reservations so they cannot hold the agent slots.
                foreach (var player in players)
                    agentMapping.UnreserveAgent(ClientId, player.Index, team);
                return;
            }
        }
        else
        {
            if (agentMapping.ReserveAgent(ClientId, AgentId) is var (player, team))
            {
                if (SessionWriter.TryWrite(new SessionMessage.PlayerIdPairs(team, [player])))
                    return;

                agentMapping.UnreserveAgent(ClientId, player.Index, team);
                return;
            }
        }

        logger.LogError($"Failed to reserve bot/script with agent id {AgentId}");
    }

    public void BridgeHandleMessage(BridgeContext context)
    {
        HandleMessage(
            context.MatchConfig,
            context.WaitingAgentRequests,
            context.AgentMapping,
            context.Logger
        );
    }

    public void SimHandleMessage(SimContext context)
    {
        // Do not reserve an agent for a config that RLBotSim has not accepted.
        // A request that arrives early waits until FieldInfo.
        HandleMessage(
            context.IsMatchAccepted ? context.MatchConfig : null,
            context.WaitingAgentRequests,
            context.AgentMapping,
            context.Logger
        );
    }
}
