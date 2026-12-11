using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;

namespace RLBotCS.Server.BridgeMessage;

readonly struct AgentReservationRequest(
    int ClientId,
    ChannelWriter<SessionMessage> SessionWriter,
    string AgentId
) : IBridgeMessage
{
    public void HandleMessage(
        MatchConfigurationT? matchConfig,
        List<AgentReservationRequest> waitingAgentRequests,
        AgentMapping agentMapping,
        ILogger logger
    )
    {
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
                SessionWriter.TryWrite(new SessionMessage.PlayerIdPairs(team, players));
                return;
            }
        }
        else
        {
            if (agentMapping.ReserveAgent(ClientId, AgentId) is var (player, team))
            {
                SessionWriter.TryWrite(new SessionMessage.PlayerIdPairs(team, [player]));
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
