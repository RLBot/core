using System.Threading;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RLBot.Flat;

namespace RLBotCS.Server.BridgeMessage;

/// <summary>
/// Sets the loadout of a bot that has yet to ready up and spawn (replaces loadout generators from v4).
/// See also <see cref="StateSetLoadout"/> for loadout change during matches.
/// </summary>
readonly struct SetInitLoadout(
    PlayerLoadoutT Loadout,
    int PlayerId,
    int? ClientId = null,
    ChannelWriter<SessionMessage>? SessionWriter = null,
    CancellationToken Liveness = default
) : IBridgeMessage
{
    /// <summary>True when the session closed before this loadout was applied.</summary>
    public bool IsSessionClosed => Liveness.IsCancellationRequested;

    /// <summary>Returns true when this loadout belongs to the given session.
    /// A client id can be reused, so the session writer verifies ownership.</summary>
    public bool BelongsToSession(
        int matchClientId,
        ChannelWriter<SessionMessage> matchSessionWriter
    ) => ClientId == matchClientId && ReferenceEquals(SessionWriter, matchSessionWriter);

    public void BridgeHandleMessage(BridgeContext context)
    {
        var matchConfig = context.MatchConfig;
        if (matchConfig is null)
        {
            context.WaitingInitLoadouts.Add(this);
            return;
        }

        if (context.MatchStarter.HasSpawnedCars)
        {
            // BUG: If "wait_for_agents=false" then you cannot use the new 'loadout generators'
            context.Logger.LogWarning(
                "Cannot set initial loadout of bot with player id {}. Cars have already spawned.",
                PlayerId
            );
            return;
        }

        int thisPlayerId = PlayerId;
        var player = matchConfig.PlayerConfigurations.Find(p => p.PlayerId == thisPlayerId);
        if (player is null)
        {
            context.Logger.LogError(
                "Cannot set loadout of player with player id {}. No such player exists.",
                PlayerId
            );
            return;
        }

        var bot = player.Variety.AsCustomBot();
        bot.Loadout = Loadout;
    }

    public void SimHandleMessage(SimContext context)
    {
        if (Liveness.IsCancellationRequested)
            return;

        // Do not apply a loadout to a config that RLBotSim has not accepted.
        // A request that arrives early waits until FieldInfo.
        var matchConfig = context.IsMatchAccepted ? context.MatchConfig : null;
        if (matchConfig is null)
        {
            context.WaitingInitLoadouts.Add(this);
            return;
        }

        // A queued loadout can outlive the session's reservation. Apply it only
        // when the session still owns the player, not merely the shared agent id.
        if (ClientId is int owner && !context.AgentMapping.OwnsPlayer(owner, PlayerId))
        {
            context.Logger.LogDebug(
                "Skipping an initial loadout for a player that the session does not own."
            );
            return;
        }

        int thisPlayerId = PlayerId;
        int slot = matchConfig.PlayerConfigurations.FindIndex(player =>
            player.PlayerId == thisPlayerId
        );
        if (slot < 0)
        {
            context.Logger.LogError(
                "Cannot set loadout of player with player id {}. No such player exists.",
                PlayerId
            );
            return;
        }

        context.SocketSpecWriter!.Write(
            InterfaceMessageUnion.FromSetLoadout(
                new SetLoadoutT { Index = (uint)slot, Loadout = Loadout }
            )
        );
        context.SocketSpecWriter!.Send();
    }
}
