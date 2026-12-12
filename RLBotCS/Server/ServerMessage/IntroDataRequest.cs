using System.Threading;
using System.Threading.Channels;
using RLBotCS.Server.BridgeMessage;

namespace RLBotCS.Server.ServerMessage;

/// <summary>
/// Fetch match config, field info, and relevant bot indexes for a client.
/// </summary>
readonly struct IntroDataRequest(
    int ClientId,
    ChannelWriter<SessionMessage> SessionWriter,
    string AgentId,
    bool WantsBallPredictions,
    CancellationToken Liveness = default
) : IServerMessage
{
    public ServerAction Execute(ServerContext context)
    {
        // The session can close before the server handles this queued request.
        if (Liveness.IsCancellationRequested)
            return ServerAction.Continue;

        if (WantsBallPredictions)
            context.PredictionSessions.Add(ClientId);

        if (context.DeferMatchConfigUntilFieldInfo)
        {
            // A pending simulator configuration is not accepted until FieldInfo
            // arrives. Send the accepted config and field as one pair only.
            if (context.MatchConfig is { } matchConfig && context.FieldInfo is { } fieldInfo)
            {
                // Use the same close-on-full policy as the waiting cohort. If
                // the session was closed, do not reserve an agent for it.
                if (context.TrySendIntroData(SessionWriter, matchConfig, fieldInfo))
                    RequestAgentReservation(context);
            }
            else
            {
                context.WaitForIntroData(SessionWriter);
                RequestAgentReservation(context);
            }
        }
        else
        {
            if (context.MatchConfig is { } matchConfig)
            {
                SessionWriter.TryWrite(new SessionMessage.MatchConfig(matchConfig));
            }
            else
            {
                // Notify the client when it arrives
                context.WaitingMatchConfigRequests.Add(SessionWriter);
            }

            RequestAgentReservation(context);

            if (context.FieldInfo is { } fieldInfo)
            {
                SessionWriter.TryWrite(new SessionMessage.FieldInfo(fieldInfo));
            }
            else
            {
                // Notify the client when it arrives
                context.WaitingFieldInfoRequests.Add(SessionWriter);
            }
        }

        return ServerAction.Continue;
    }

    private void RequestAgentReservation(ServerContext context)
    {
        if (AgentId != "")
        {
            context.Bridge.TryWrite(
                new AgentReservationRequest(ClientId, SessionWriter, AgentId, Liveness)
            );
        }
    }
}
