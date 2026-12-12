using RLBot.Flat;

namespace RLBotCS.Server.BridgeMessage;

/// <summary>
/// Sends one viewer prediction to RLBotSim. The prediction is already converted
/// to a render group by <see cref="SimulationBallPrediction"/>.
/// </summary>
readonly struct ForwardBallPrediction : IBridgeMessage
{
    public ForwardBallPrediction(
        ulong token,
        uint frameNum,
        float endSeconds,
        RenderGroupT? group,
        long matchGeneration
    )
    {
        Token = token;
        FrameNum = frameNum;
        EndSeconds = endSeconds;
        Group = group;
        MatchGeneration = matchGeneration;
    }

    public ulong Token { get; }
    public uint FrameNum { get; }
    public float EndSeconds { get; }

    /// <summary>The render group for the prediction, or null when the prediction
    /// cannot be rendered.</summary>
    public RenderGroupT? Group { get; }

    public long MatchGeneration { get; }

    public void BridgeHandleMessage(BridgeContext context)
    {
        // The Rocket League game connection has no viewer prediction channel.
    }

    public void SimHandleMessage(SimContext context) =>
        context.TryForwardBallPrediction(Token, FrameNum, EndSeconds, Group, MatchGeneration);
}
