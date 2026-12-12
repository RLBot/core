using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server.ServerMessage;

namespace RLBotCS.Server;

sealed class BallPredictionWorker(
    ChannelWriter<IServerMessage> output,
    Func<PredictionMode, bool>? configure = null,
    Func<PredictionFrame, BallPredictionT?>? predict = null
) : IDisposable
{
    private readonly record struct Request(
        long Generation,
        long MatchGeneration,
        PredictionMode Mode,
        PredictionFrame Frame
    );

    private readonly record struct PredictionReady(
        long Generation,
        long MatchGeneration,
        long PacketRevision,
        uint FrameNum,
        ulong TouchRevision,
        BallPredictionT Prediction
    ) : IServerMessage
    {
        public ServerAction Execute(ServerContext context)
        {
            if (
                !context.Predictions.IsCurrent(Generation)
                || context.Predictor.TouchRevision != TouchRevision
            )
                return ServerAction.Continue;

            context.ViewerPrediction.OnPredictionReady(
                context,
                Generation,
                MatchGeneration,
                PacketRevision,
                FrameNum,
                TouchRevision,
                Prediction
            );
            return ServerAction.Continue;
        }
    }

    private static readonly ILogger Logger = Logging.GetLogger("BallPredictor");
    private readonly Func<PredictionMode, bool> _configure =
        configure ?? BallPredictor.TryConfigureNative;
    private readonly Func<PredictionFrame, BallPredictionT?> _predict =
        predict ?? BallPredictor.StepPrediction;

    // Keep one waiting frame. Never build a queue of forecasts for old game packets.
    private readonly Channel<Request> _pending = Channel.CreateBounded<Request>(
        new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        }
    );
    private readonly object _lifecycle = new();
    private Thread? _thread;
    private bool _disposed;
    private long _generation;

    public void TrySchedule(
        PredictionMode mode,
        PredictionFrame frame,
        long matchGeneration = 0
    )
    {
        if (
            !_pending.Writer.TryWrite(
                new Request(
                    Volatile.Read(ref _generation),
                    matchGeneration,
                    mode,
                    frame
                )
            )
        )
            return;

        if (Volatile.Read(ref _thread) is not null)
            return;

        lock (_lifecycle)
        {
            if (_thread is not null || _disposed)
                return;

            _thread = new Thread(Run) { IsBackground = true, Name = "Ball prediction" };
            _thread.Start();
        }
    }

    public void Invalidate() => Interlocked.Increment(ref _generation);

    internal bool IsCurrent(long generation) => Volatile.Read(ref _generation) == generation;

    private void Run()
    {
        long configuredGeneration = -1;
        bool configured = false;
        bool loggedStepFailure = false;
        var reader = _pending.Reader;

        while (reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
        {
            if (!reader.TryRead(out var request) || !IsCurrent(request.Generation))
                continue;

            try
            {
                if (request.Generation != configuredGeneration)
                {
                    configuredGeneration = request.Generation;
                    configured = _configure(request.Mode);
                    loggedStepFailure = false;
                }

                if (!configured || !IsCurrent(request.Generation))
                    continue;

                var prediction = _predict(request.Frame);
                if (prediction is not null && IsCurrent(request.Generation))
                    output.TryWrite(
                        new PredictionReady(
                            request.Generation,
                            request.MatchGeneration,
                            request.Frame.PacketRevision,
                            request.Frame.FrameNum,
                            request.Frame.TouchRevision,
                            prediction
                        )
                    );
                else if (prediction is null && !loggedStepFailure)
                {
                    loggedStepFailure = true;
                    Logger.LogWarning(
                        "RocketSim ball prediction failed in {Mode} mode",
                        request.Mode
                    );
                }
            }
            catch (Exception ex)
            {
                configured = false;
                Logger.LogWarning(
                    ex,
                    "RocketSim ball prediction stopped in {Mode} mode",
                    request.Mode
                );
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycle)
        {
            _disposed = true;
            _pending.Writer.TryComplete();
            Invalidate();
        }

        _thread?.Join();
    }
}
