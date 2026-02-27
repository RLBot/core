using System.Net.Sockets;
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
    NetworkStream stream,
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
                break;

            case CoreMessage.GamePacket:
                var gamePacket = msg.MessageAsGamePacket().UnPack();
                Writer.TryWrite(new DistributeGamePacket(gamePacket));
                break;
        }

        return true;
    }
}
