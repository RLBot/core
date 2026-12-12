using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;

namespace RLBotCS.Server;

class SimContext(
    ChannelWriter<IServerMessage> writer,
    ChannelReader<IBridgeMessage> reader,
    Stream stream,
    MatchStarter matchStarter
)
{
    public readonly ILogger Logger = Logging.GetLogger("SimHandler");

    public MatchStarter MatchStarter { get; } = matchStarter;
    public MatchConfigurationT? MatchConfig => MatchStarter.GetMatchConfig();
    public AgentMapping AgentMapping => MatchStarter.AgentMapping;

    public ChannelWriter<IServerMessage> Writer { get; } = writer;
    public ChannelReader<IBridgeMessage> Reader { get; } = reader;

    /// <summary>True when RLBotSim accepted the current configuration with
    /// FieldInfo. Startup requests wait until this value is true.</summary>
    public bool IsMatchAccepted => _fieldInfoReceived;

    public readonly SpecStreamReader SocketSpecReader = new(stream);
    public readonly SpecStreamWriter SocketSpecWriter = new(stream);

    private const string RejectionDisplay = "rlbotsim/rejected";

    /// <summary>List of messages that wants to reserve an agent id once
    /// bridge receives the new match config. Cleared afterward.</summary>
    public List<AgentReservationRequest> WaitingAgentRequests = [];

    /// <summary>List of messages that wants to set their agent's loadout once
    /// bridge receives the new match config. Cleared afterward.</summary>
    public List<SetInitLoadout> WaitingInitLoadouts = [];

    /// <summary>Maps a client's render group id to a wire group id that is unique
    /// on the sim connection. Different clients can use the same render group id.</summary>
    private readonly Dictionary<(int ClientId, int GroupId), int> _renderGroupIds = [];

    private int _nextRenderGroupId;

    private readonly record struct PendingMatchStart(long Generation, int? InitiatingClientId);

    /// <summary>Match requests that have no reply yet. RLBotSim sends one
    /// FieldInfo or MatchRejected reply for each request, in order. A stopped
    /// request stays in this queue until its reply arrives, so a late reply
    /// cannot be attributed to a newer request.</summary>
    private readonly Queue<PendingMatchStart> _pendingMatchStarts = new();

    /// <summary>The generation of the newest request whose reply has not
    /// arrived. Zero means that no request is waiting for a reply. Stop clears
    /// this value, and a replacement changes it to the new generation.</summary>
    private long _currentPendingMatchGeneration;

    private bool _startPending;
    private bool _fieldInfoReceived;
    private bool _acceptGamePackets;
    private bool _loggedDroppedGamePacket;
    private long _acceptedMatchGeneration;

    public void PrepareMatchStart(long generation, int? initiatingClientId)
    {
        Debug.Assert(generation != 0, "A match request needs a non-zero generation.");

        // RLBotSim replies to each configuration with FieldInfo or
        // MatchRejected. StartCommand comes after FieldInfo and agent readiness.
        _pendingMatchStarts.Enqueue(new PendingMatchStart(generation, initiatingClientId));
        _currentPendingMatchGeneration = generation;
        _startPending = true;
        _fieldInfoReceived = false;
        _acceptGamePackets = false;
        _loggedDroppedGamePacket = false;
    }

    public void CancelMatchStart()
    {
        // Keep the queued requests. RLBotSim can still send a reply for a
        // configuration that Core sent before the stop. The zero current
        // generation makes those replies stale.
        _currentPendingMatchGeneration = 0;
        _startPending = false;
        _fieldInfoReceived = false;
        _acceptGamePackets = false;
        _acceptedMatchGeneration = 0;
        ClearWaitingStartupRequests();
    }

    public void TryStartMatch()
    {
        // FieldInfo is the acceptance reply. Core sends StartCommand after the
        // accepted config and all agents are ready. A config without agents is
        // ready immediately.
        if (!_startPending || !_fieldInfoReceived || !MatchStarter.GetAgentReadyStatus())
            return;

        _startPending = false;
        SocketSpecWriter.Write(
            InterfaceMessageUnion.FromStartCommand(new() { ConfigPath = "" })
        );
        SocketSpecWriter.Send();
    }

    public bool ParseClientMessage(CorePacket msg)
    {
        switch (msg.MessageType)
        {
            case CoreMessage.NONE:
                Logger.LogError(
                    $"Received a message with type NONE from RLBotSim. "
                        + "Something has gone very wrong. Disconnecting."
                );
                return false;

            case CoreMessage.DisconnectSignal:
                // The client requested that we close the connection
                return false;

            case CoreMessage.FieldInfo:
                if (!TakeCurrentReply(out PendingMatchStart matchStart))
                    break;

                var fieldInfo = msg.MessageAsFieldInfo().UnPack();
                MatchStarter.OnMapSpawn();

                Writer.TryWrite(new DistributeFieldInfo(fieldInfo, matchStart.Generation));
                if (!_startPending || MatchConfig is null)
                    break;

                // FieldInfo accepts the configuration. Set the acceptance state
                // before the queued startup requests run, so they use the
                // accepted config instead of the pending config.
                _fieldInfoReceived = true;
                _acceptGamePackets = true;
                _acceptedMatchGeneration = matchStart.Generation;
                _loggedDroppedGamePacket = false;

                // A session can close after it queued a request but before
                // RLBotSim accepted the configuration. Do not bind that
                // request to the accepted match.
                foreach (var request in WaitingAgentRequests)
                    if (!request.IsSessionClosed)
                        request.SimHandleMessage(this);
                WaitingAgentRequests.Clear();

                foreach (var request in WaitingInitLoadouts)
                    if (!request.IsSessionClosed)
                        request.SimHandleMessage(this);
                WaitingInitLoadouts.Clear();

                TryStartMatch();
                break;

            case CoreMessage.MatchComm:
                HandleSimulatorMatchComm(msg.MessageAsMatchComm().UnPack());
                break;

            case CoreMessage.GamePacket:
                if (!_acceptGamePackets)
                {
                    if (!_loggedDroppedGamePacket)
                    {
                        _loggedDroppedGamePacket = true;
                        Logger.LogDebug(
                            "Ignoring game packets from RLBotSim until the current match starts."
                        );
                    }
                    break;
                }

                var gamePacket = msg.MessageAsGamePacket().UnPack();
                Writer.TryWrite(
                    new DistributeGamePacket(gamePacket, _acceptedMatchGeneration)
                );
                break;
        }

        return true;
    }

    private void HandleSimulatorMatchComm(MatchCommT comm)
    {
        switch (comm.Display)
        {
            case RejectionDisplay:
                HandleSimulatorRejection(comm.Content);
                break;
            default:
                Logger.LogDebug(
                    "Ignoring a simulator MatchComm with an unknown display: {Display}",
                    comm.Display
                );
                break;
        }
    }

    private void HandleSimulatorRejection(List<byte>? content)
    {
        string reason = content is { Count: > 0 }
            ? Encoding.UTF8.GetString(content.ToArray())
            : "";
        if (string.IsNullOrWhiteSpace(reason))
            reason = "RLBotSim did not provide a reason.";

        if (!TakeCurrentReply(out PendingMatchStart rejectedStart))
        {
            Logger.LogDebug(
                "Ignoring a match rejection that does not match the current request: {Reason}",
                reason
            );
            return;
        }

        RejectMatchStart(rejectedStart, reason);
    }

    /// <summary>
    /// Removes the oldest match request and returns true when it is the current
    /// pending request. A stopped request has generation zero, and a replaced
    /// request has an older generation, so both replies are discarded.
    /// </summary>
    /// <remarks>
    /// The association assumes that RLBotSim sends exactly one reply for each
    /// configuration. If a reply is missing, later replies cannot be matched to
    /// their request.
    /// </remarks>
    private bool TakeCurrentReply(out PendingMatchStart matchStart)
    {
        if (!_pendingMatchStarts.TryDequeue(out matchStart))
        {
            Logger.LogDebug("Ignoring an unsolicited FieldInfo or rejection from RLBotSim.");
            return false;
        }

        if (
            matchStart.Generation == 0
            || matchStart.Generation != _currentPendingMatchGeneration
        )
        {
            Logger.LogDebug("Ignoring a reply for a stopped or replaced match request.");
            return false;
        }

        _currentPendingMatchGeneration = 0;
        return true;
    }

    /// <summary>
    /// Rejects a start that Core could not send. The request was never queued,
    /// so RLBotSim will not send a reply for it. Older requests stay queued and
    /// their replies are discarded.
    /// </summary>
    public void RejectLocalMatchStart(long generation, int? initiatingClientId, string reason)
    {
        _currentPendingMatchGeneration = 0;

        var matchStart = new PendingMatchStart(generation, initiatingClientId);
        LogRejection(matchStart, reason);
        ResetRejectedMatchStart(matchStart);
    }

    private void RejectMatchStart(PendingMatchStart matchStart, string reason)
    {
        LogRejection(matchStart, "RLBotSim rejected the match: " + reason);
        ResetRejectedMatchStart(matchStart);
    }

    private void LogRejection(PendingMatchStart matchStart, string reason)
    {
        string session = matchStart.InitiatingClientId is int clientId
            ? $"session {clientId}"
            : "an unknown session";

        Logger.LogError(
            "The match from {Session} did not start: {Reason}. "
                + "Correct the match configuration, then start the match again.",
            session,
            reason
        );
    }

    private void ResetRejectedMatchStart(PendingMatchStart matchStart)
    {
        _startPending = false;
        _fieldInfoReceived = false;
        _acceptGamePackets = false;
        _acceptedMatchGeneration = 0;
        _currentPendingMatchGeneration = 0;
        ClearWaitingStartupRequests();
        MatchStarter.ResetMatchStarting();

        Writer.TryWrite(new MatchStartRejected(matchStart.Generation));
    }

    private void ClearWaitingStartupRequests()
    {
        // These requests belong to the stopped or rejected match. Do not bind
        // them to a replacement match.
        WaitingAgentRequests.Clear();
        WaitingInitLoadouts.Clear();
    }

    /// <summary>Removes the startup requests that a closed session queued. The
    /// session writer verifies ownership, so a reused client id keeps a newer
    /// session's requests.</summary>
    public void RemoveWaitingStartupRequests(
        int clientId,
        ChannelWriter<SessionMessage> sessionWriter
    )
    {
        WaitingAgentRequests.RemoveAll(request =>
            request.BelongsToSession(clientId, sessionWriter)
        );
        WaitingInitLoadouts.RemoveAll(request =>
            request.BelongsToSession(clientId, sessionWriter)
        );
    }

    public void AddRenderGroup(int clientId, int renderId, List<RenderMessageT>? renderItems)
    {
        List<RenderMessageT> renderMessages = SanitizeRenderMessages(renderItems);

        bool isMapped = _renderGroupIds.TryGetValue((clientId, renderId), out int wireGroupId);

        // Nothing is mapped and nothing is rendered, so there is no group to clear.
        if (!isMapped && renderMessages.Count == 0)
            return;

        if (!isMapped)
        {
            wireGroupId = AllocateRenderGroupId();
            _renderGroupIds[(clientId, renderId)] = wireGroupId;
        }

        SocketSpecWriter.Write(
            InterfaceMessageUnion.FromRenderGroup(
                new RenderGroupT { Id = wireGroupId, RenderMessages = renderMessages }
            )
        );
        SocketSpecWriter.Send();

        // The sim treats an empty group as a request to clear the group.
        if (renderMessages.Count == 0)
            _renderGroupIds.Remove((clientId, renderId));
    }

    public void RemoveRenderGroup(int clientId, int renderId)
    {
        if (!_renderGroupIds.Remove((clientId, renderId), out int wireGroupId))
            return;

        SendRemoveRenderGroup(wireGroupId);
        SocketSpecWriter.Send();
    }

    public void RemoveClientRenderGroups(int clientId)
    {
        List<(int ClientId, int GroupId)>? keys = null;
        foreach (var key in _renderGroupIds.Keys)
        {
            if (key.ClientId == clientId)
                (keys ??= []).Add(key);
        }

        if (keys is null)
            return;

        foreach (var key in keys)
        {
            int wireGroupId = _renderGroupIds[key];
            _renderGroupIds.Remove(key);
            SendRemoveRenderGroup(wireGroupId);
        }

        SocketSpecWriter.Send();
    }

    public void ClearRenderGroups()
    {
        if (_renderGroupIds.Count == 0)
            return;

        List<int> wireGroupIds = [.. _renderGroupIds.Values];
        _renderGroupIds.Clear();

        foreach (int wireGroupId in wireGroupIds)
            SendRemoveRenderGroup(wireGroupId);

        SocketSpecWriter.Send();
    }

    private int AllocateRenderGroupId()
    {
        if (_nextRenderGroupId == int.MaxValue)
        {
            // Wrap around and skip ids that are still in use.
            _nextRenderGroupId = 1;
            while (_renderGroupIds.ContainsValue(_nextRenderGroupId))
                _nextRenderGroupId++;
        }
        else
        {
            _nextRenderGroupId++;
        }

        return _nextRenderGroupId;
    }

    private void SendRemoveRenderGroup(int wireGroupId) =>
        SocketSpecWriter.Write(
            InterfaceMessageUnion.FromRemoveRenderGroup(
                new RemoveRenderGroupT { Id = wireGroupId }
            )
        );

    private static List<RenderMessageT> SanitizeRenderMessages(
        List<RenderMessageT>? renderItems
    )
    {
        if (renderItems is null || renderItems.Count == 0)
            return [];

        List<RenderMessageT> renderMessages = new(renderItems.Count);
        foreach (RenderMessageT? renderItem in renderItems)
        {
            // A FlatBuffers union with type NONE has no value and cannot be packed.
            if (renderItem?.Variety is { Type: not RenderType.NONE, Value: not null })
                renderMessages.Add(renderItem);
        }

        return renderMessages;
    }
}
