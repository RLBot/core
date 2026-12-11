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

    public readonly SpecStreamReader SocketSpecReader = new(stream);
    public readonly SpecStreamWriter SocketSpecWriter = new(stream);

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

    private bool _startPending;
    private bool _fieldInfoReceived;

    public void PrepareMatchStart()
    {
        _startPending = true;
        _fieldInfoReceived = false;
    }

    public void CancelMatchStart() => _startPending = false;

    public void TryStartMatch()
    {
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
                var fieldInfo = msg.MessageAsFieldInfo().UnPack();
                MatchStarter.OnMapSpawn();

                Writer.TryWrite(new DistributeFieldInfo(fieldInfo));
                if (!_startPending || MatchConfig is null)
                    break;

                foreach (var request in WaitingAgentRequests)
                    request.SimHandleMessage(this);
                WaitingAgentRequests.Clear();

                foreach (var request in WaitingInitLoadouts)
                    request.SimHandleMessage(this);
                WaitingInitLoadouts.Clear();

                _fieldInfoReceived = true;
                TryStartMatch();
                break;

            case CoreMessage.GamePacket:
                var gamePacket = msg.MessageAsGamePacket().UnPack();
                Writer.TryWrite(new DistributeGamePacket(gamePacket));
                break;
        }

        return true;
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
