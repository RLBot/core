using System.Diagnostics;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server.BridgeMessage;

namespace RLBotCS.Server.ServerMessage;

class ServerContext(
    Channel<IServerMessage, IServerMessage> incomingMessages,
    ChannelWriter<IBridgeMessage> bridge,
    BallPredictionWorker? predictions = null
)
{
    public readonly ILogger Logger = Logging.GetLogger("FlatBuffersServer");

    public TcpListener? Server { get; init; }
    public ChannelReader<IServerMessage> IncomingMessages { get; } = incomingMessages.Reader;
    public ChannelWriter<IServerMessage> IncomingMessagesWriter { get; } =
        incomingMessages.Writer;
    public Dictionary<
        int,
        (ChannelWriter<SessionMessage> writer, Thread thread)
    > Sessions { get; } = [];

    public HashSet<int> PredictionSessions { get; } = [];
    public BallPredictor Predictor { get; } = new();
    public BallPredictionWorker Predictions { get; } =
        predictions ?? new(incomingMessages.Writer);

    private const int ViewerPredictionRateHz = 10;

    private readonly ViewerPredictionDelivery _viewerPrediction = new(incomingMessages.Writer);

    /// <summary>The RLBotSim viewer prediction subscription and delivery state.</summary>
    public ViewerPredictionDelivery ViewerPrediction => _viewerPrediction;

    /// <summary>The clock for viewer prediction rate limits. Use Stopwatch ticks.</summary>
    public Func<long> Clock { get; init; } = Stopwatch.GetTimestamp;

    /// <summary>The minimum interval between viewer prediction deliveries.</summary>
    public long ViewerPredictionInterval { get; init; } =
        Stopwatch.Frequency / ViewerPredictionRateHz;

    /// <summary>The active viewer prediction token. Zero means no viewer demand.</summary>
    public ulong ViewerPredictionToken => _viewerPrediction.Token;

    /// <summary>True when a client or the simulator viewer wants predictions.</summary>
    public bool HasPredictionDemand =>
        PredictionSessions.Count > 0 || _viewerPrediction.HasDemand;

    /// <summary>Applies a viewer prediction token from RLBotSim.</summary>
    public void AcceptViewerPredictionToken(ulong token, long matchGeneration) =>
        _viewerPrediction.Accept(this, token, matchGeneration);

    /// <summary>Clears demand for a stopped, rejected, or replaced match.</summary>
    /// <remarks>
    /// Agent subscriptions stay because those clients can join the next match.
    /// The worker generation changes, so late results are discarded.
    /// </remarks>
    public void ResetPredictionDemand()
    {
        _viewerPrediction.Reset();
        Predictions.Invalidate();
    }

    public FieldInfoT? FieldInfo { get; set; }

    /// <summary>When true, the server waits for RLBotSim to accept a match
    /// configuration before it sends the configuration to clients. The Rocket
    /// League path keeps the default value, false.</summary>
    public bool DeferMatchConfigUntilFieldInfo { get; init; }

    /// <summary>The validated configuration for the newest RLBotSim match request
    /// that the simulator has not accepted yet. Null when no simulator request is
    /// pending. The server never sends this configuration to a client.</summary>
    public MatchConfigurationT? PendingMatchConfig { get; set; }

    /// <summary>The generation of <see cref="PendingMatchConfig"/>.</summary>
    public long PendingMatchGeneration { get; set; }

    /// <summary>The generation of the latest match request. Zero means that no
    /// match request is active.</summary>
    public long MatchGeneration { get; private set; }

    private long _nextMatchGeneration;

    /// <summary>Starts a new match request generation.</summary>
    public long BeginMatchGeneration() => MatchGeneration = ++_nextMatchGeneration;

    /// <summary>Returns true when the generation is the active match request.
    /// A generation of zero means that the message has no match identity.</summary>
    public bool IsCurrentMatchGeneration(long generation) =>
        generation != 0 && generation == MatchGeneration;

    public void ClearMatchGeneration() => MatchGeneration = 0;

    /// <summary>Removes a configuration that the simulator has not accepted.</summary>
    public void ClearPendingMatchConfig()
    {
        PendingMatchConfig = null;
        PendingMatchGeneration = 0;
    }

    /// <summary>Promotes the pending simulator configuration when it belongs to
    /// the current generation and returns it. Returns null when no matching
    /// configuration is pending.</summary>
    public MatchConfigurationT? TakeAcceptedMatchConfig(long generation)
    {
        if (
            PendingMatchConfig is not { } config
            || !IsCurrentMatchGeneration(generation)
            || PendingMatchGeneration != generation
        )
            return null;

        ClearPendingMatchConfig();
        return config;
    }

    /// <summary>Adds a session to the simulator intro data waiters. The session
    /// receives the accepted configuration and field info together.</summary>
    public void WaitForIntroData(ChannelWriter<SessionMessage> writer) =>
        WaitingIntroDataRequests.Add(writer);

    /// <summary>Sends intro data to one session. One message keeps the
    /// configuration and field info together. Returns false when the message
    /// was not queued.</summary>
    public bool TrySendIntroData(
        ChannelWriter<SessionMessage> writer,
        MatchConfigurationT config,
        FieldInfoT fieldInfo
    )
    {
        var message = new SessionMessage.IntroData(config, fieldInfo);
        if (writer.TryWrite(message))
            return true;

        // A full queue would lose the only intro data that this session waits
        // for. Close the session instead of leaving it waiting.
        if (writer.TryComplete())
        {
            Logger.LogWarning(
                "Closed a session because its outbound queue was full before intro data."
            );
        }

        return false;
    }

    /// <summary>Sends an accepted configuration and its field info to every
    /// session that waits for intro data.</summary>
    public void DistributeIntroData(MatchConfigurationT config, FieldInfoT fieldInfo)
    {
        foreach (var writer in WaitingIntroDataRequests)
            TrySendIntroData(writer, config, fieldInfo);

        WaitingIntroDataRequests.Clear();
    }

    /// <summary>Sessions that wait for the accepted simulator intro data. The
    /// Rocket League path uses the config and field info lists below.</summary>
    public HashSet<ChannelWriter<SessionMessage>> WaitingIntroDataRequests { get; } = [];

    /// <summary>List of sessions that have yet to receive the match config.
    /// We clear the list once they have been notified.</summary>
    public List<ChannelWriter<SessionMessage>> WaitingMatchConfigRequests { get; } = [];

    /// <summary>List of sessions that have yet to receive the field info.
    /// We clear the list once they have been notified.</summary>
    public List<ChannelWriter<SessionMessage>> WaitingFieldInfoRequests { get; } = [];

    public ChannelWriter<IBridgeMessage> Bridge { get; } = bridge;

    public bool StateSettingIsEnabled = false;
    public DebugRendering RenderingIsEnabled = DebugRendering.OffByDefault;

    public GamePacketT? LastTickPacket { get; set; }

    /// <summary>The MatchConfig for the latest started match.
    /// Note that this config is not necessarily identical to the one at BridgeHandler.
    /// This one is the original validated config from the client.
    /// The BridgeHandler's config may contain updated names, e.g. "Nexto (2)",
    /// and updated loadouts.</summary>
    public MatchConfigurationT? MatchConfig { get; set; }

    public readonly Dictionary<int, uint> MissedMessagesCount = new();

    public void DistributeMessage(SessionMessage message)
    {
        foreach (var (id, (writer, _)) in Sessions)
        {
            if (
                message is SessionMessage.DistributeBallPrediction
                && !PredictionSessions.Contains(id)
            )
                continue;
            if (!writer.TryWrite(message))
            {
                uint missedMessages = MissedMessagesCount.GetValueOrDefault(id) + 1;
                MissedMessagesCount[id] = missedMessages;

                // Log warning with exponential backoff,
                // e.g. every 10, 100, 1000, etc. messages missed
                // (including the first missed message)
                uint powerOfTen = (uint)Math.Pow(10, Math.Ceiling(Math.Log10(missedMessages)));
                if (missedMessages == powerOfTen)
                {
                    Logger.LogWarning(
                        "Session {}'s outbound message queue is full ({} messages missed)",
                        id,
                        missedMessages
                    );
                }
            }
        }
    }
}
