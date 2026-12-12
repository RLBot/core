namespace RLBotCS.Server.ServerMessage;

/// <summary>
/// Applies a viewer prediction token from RLBotSim after the simulator accepted
/// the current match with FieldInfo.
/// </summary>
/// <remarks>
/// The generation is the accepted match generation. A token for a replaced or
/// stopped match is ignored.
/// </remarks>
readonly struct SimulatorPredictionSubscription : IServerMessage
{
    public SimulatorPredictionSubscription(ulong token, long matchGeneration)
    {
        Token = token;
        MatchGeneration = matchGeneration;
    }

    public ulong Token { get; }
    public long MatchGeneration { get; }

    public ServerAction Execute(ServerContext context)
    {
        context.AcceptViewerPredictionToken(Token, MatchGeneration);
        return ServerAction.Continue;
    }
}
