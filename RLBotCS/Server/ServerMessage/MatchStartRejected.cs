using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server.BridgeMessage;

namespace RLBotCS.Server.ServerMessage;

/// <summary>
/// Removes the state of a match that RLBotSim rejected.
/// </summary>
/// <remarks>
/// A newer match request can replace the request before this message reaches
/// the server thread. The generation check keeps the newer request intact.
/// This message only comes from the RLBotSim connection, so the Rocket League
/// path is unchanged.
/// </remarks>
readonly struct MatchStartRejected : IServerMessage
{
    public MatchStartRejected(long generation) => Generation = generation;

    public long Generation { get; }

    public ServerAction Execute(ServerContext context)
    {
        if (!context.IsCurrentMatchGeneration(Generation))
        {
            context.Logger.LogDebug(
                "Ignoring a match rejection for a replaced or stopped request."
            );
            return ServerAction.Continue;
        }

        context.ClearMatchGeneration();
        context.ClearPendingMatchConfig();
        context.FieldInfo = null;
        context.LastTickPacket = null;
        context.MatchConfig = null;

        // The rejected configuration is no longer active. Do not let its
        // rendering or state-setting settings apply to clients.
        context.RenderingIsEnabled = DebugRendering.OffByDefault;
        context.StateSettingIsEnabled = false;

        context.Predictions.Invalidate();
        context.Predictor.SetMode(PredictionMode.Unsupported);

        context.Bridge.TryWrite(new ClearRenders());
        context.Bridge.TryWrite(new EndMatch());

        // Keep the simulator intro waiters. They receive the next accepted
        // config and field as one pair. The Rocket League path keeps its field
        // info waiters and sends the next config to them.
        if (!context.DeferMatchConfigUntilFieldInfo)
        {
            foreach (var writer in context.WaitingFieldInfoRequests)
            {
                if (!context.WaitingMatchConfigRequests.Contains(writer))
                    context.WaitingMatchConfigRequests.Add(writer);
            }
        }

        foreach (var (writer, _) in context.Sessions.Values)
        {
            writer.TryWrite(new SessionMessage.RendersAllowed(false));
            writer.TryWrite(new SessionMessage.StateSettingAllowed(false));
            writer.TryWrite(new SessionMessage.StopMatch(false));
        }

        return ServerAction.Continue;
    }
}
