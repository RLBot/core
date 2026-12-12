using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;

namespace RLBotCS.Server;

/// <summary>
/// Owns the RLBotSim viewer prediction subscription, credit, and delivery.
/// </summary>
/// <remarks>
/// The helper never predicts. It schedules and reuses results from the shared
/// <see cref="BallPredictionWorker"/>. The simulator grants one delivery credit
/// with each non-zero token. A repeated token acknowledges the previous result
/// and grants one new credit.
///
/// Deliveries are limited to one per <see cref="ServerContext.ViewerPredictionInterval"/>.
/// A credit that arrives during the window is held. A single one-shot timer
/// retries at the end of the window, so a latest tick is delivered even when the
/// game sends no more ticks.
///
/// A server-owned packet revision identifies the accepted game packet. It
/// distinguishes a refreshed state that keeps the same frame number, such as a
/// freeplay action.
/// </remarks>
internal sealed class ViewerPredictionDelivery(ChannelWriter<IServerMessage> output)
{
    private const long NoRevision = -1;

    private readonly record struct CompletedPrediction(
        long WorkerGeneration,
        long MatchGeneration,
        ulong TouchRevision,
        long PacketRevision,
        uint FrameNum,
        BallPredictionT Prediction
    );

    private readonly record struct Retry : IServerMessage
    {
        public ServerAction Execute(ServerContext context)
        {
            context.ViewerPrediction.OnRetry(context);
            return ServerAction.Continue;
        }
    }

    private ulong _token;
    private long _matchGeneration;
    private bool _credit;
    private long? _lastDeliveryAt;
    private long _packetRevision;
    private long _latestScheduledRevision = NoRevision;
    private long _lastDeliveredRevision = NoRevision;
    private CompletedPrediction? _lastCompleted;
    private bool _retryArmed;
    private Timer? _retryTimer;
    private bool _disposed;

    public ulong Token => _token;

    public bool HasDemand => _token != 0;

    /// <summary>Records one accepted game packet and requests a forecast.</summary>
    public void OnGamePacket(ServerContext context, GamePacketT packet, long matchGeneration)
    {
        _packetRevision++;

        // Even when throttled, observe touches to invalidate in-flight forecasts.
        bool requested =
            context.PredictionSessions.Count > 0 || (_credit && DeliveryAllowed(context));
        if (
            context.Predictor.PreparePacket(packet, requested, HasDemand && !requested) is
            { } frame
        )
            Schedule(context, frame, matchGeneration);
        else if (requested)
            _latestScheduledRevision = _packetRevision;
    }

    /// <summary>Applies one token from the simulator.</summary>
    public void Accept(ServerContext context, ulong token, long matchGeneration)
    {
        if (!context.IsCurrentMatchGeneration(matchGeneration))
        {
            context.Logger.LogDebug("Ignoring a viewer prediction token for a stale match.");
            return;
        }

        if (context.MatchConfig is null || context.FieldInfo is null)
        {
            context.Logger.LogDebug(
                "Ignoring a viewer prediction token before the match is accepted."
            );
            return;
        }

        if (token == 0)
        {
            if (context.PredictionSessions.Count == 0)
                context.ResetPredictionDemand();
            else
                ClearSession();
            return;
        }

        if (token != _token || matchGeneration != _matchGeneration)
        {
            // A new session gets one immediate delivery.
            _lastDeliveryAt = null;
            _lastDeliveredRevision = NoRevision;
            DisarmRetry();
        }

        _token = token;
        _matchGeneration = matchGeneration;
        _credit = true;

        TryDeliverOrScheduleLatest(context);
    }

    /// <summary>Removes viewer demand for the next match.</summary>
    public void Reset()
    {
        ClearSession();
        _latestScheduledRevision = NoRevision;
        _lastDeliveredRevision = NoRevision;
        _lastCompleted = null;
    }

    /// <summary>Cancels and releases the one-shot retry timer.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        DisarmRetry();
        _retryTimer?.Dispose();
        _retryTimer = null;
    }

    /// <summary>Handles one completion from the shared worker.</summary>
    public void OnPredictionReady(
        ServerContext context,
        long workerGeneration,
        long matchGeneration,
        long packetRevision,
        uint frameNum,
        ulong touchRevision,
        BallPredictionT prediction
    )
    {
        var completed = new CompletedPrediction(
            workerGeneration,
            matchGeneration,
            touchRevision,
            packetRevision,
            frameNum,
            prediction
        );
        _lastCompleted = completed;

        if (context.PredictionSessions.Count > 0)
            context.DistributeMessage(new SessionMessage.DistributeBallPrediction(prediction));

        if (!HasDemand || !IsValid(context, completed) || !_credit)
            return;

        // Do not resend a result that the simulator already acknowledged.
        if (completed.PacketRevision > _lastDeliveredRevision && DeliveryAllowed(context))
            Deliver(context, completed);
    }

    /// <summary>Runs the one-shot retry after the delivery window ends.</summary>
    private void OnRetry(ServerContext context)
    {
        _retryArmed = false;

        if (!_disposed)
            TryDeliverOrScheduleLatest(context);
    }

    private void TryDeliverOrScheduleLatest(ServerContext context)
    {
        if (!_credit)
            return;

        if (_latestScheduledRevision < _packetRevision && context.LastTickPacket is { } packet)
        {
            // A paused match may never send another packet. Retry this one when due.
            if (!DeliveryAllowed(context))
                return;
            _latestScheduledRevision = _packetRevision;
            if (
                context.Predictor.CurrentMode != PredictionMode.Unsupported
                && context.Predictor.PreparePacket(packet, requested: true) is { } frame
            )
                Schedule(context, frame, context.MatchGeneration);
            return;
        }

        if (
            _lastCompleted is { } completed
            && completed.PacketRevision > _lastDeliveredRevision
            && IsValid(context, completed)
            && DeliveryAllowed(context)
        )
            Deliver(context, completed);
    }

    /// <summary>Schedules one frame and marks its packet revision as attempted.</summary>
    private void Schedule(ServerContext context, PredictionFrame frame, long matchGeneration)
    {
        frame = frame with { PacketRevision = _packetRevision };
        _latestScheduledRevision = frame.PacketRevision;
        context.Predictions.TrySchedule(context.Predictor.CurrentMode, frame, matchGeneration);
    }

    private void ClearSession()
    {
        _token = 0;
        _matchGeneration = 0;
        _credit = false;
        _lastDeliveryAt = null;
        DisarmRetry();
    }

    private bool IsValid(ServerContext context, CompletedPrediction completed) =>
        completed.MatchGeneration == _matchGeneration
        && context.IsCurrentMatchGeneration(completed.MatchGeneration)
        && context.Predictions.IsCurrent(completed.WorkerGeneration)
        && context.Predictor.TouchRevision == completed.TouchRevision;

    private void Deliver(ServerContext context, CompletedPrediction completed)
    {
        _lastDeliveredRevision = completed.PacketRevision;
        _credit = false;
        _lastDeliveryAt = context.Clock();

        // Render with the current match state. A null group tells the simulator
        // to clear the prediction display.
        RenderGroupT? group = null;
        if (context.MatchConfig is { } config && context.LastTickPacket is { } packet)
            group = SimulationBallPrediction.Render(completed.Prediction, config, packet);

        float endSeconds = 0f;
        if (group is not null && completed.Prediction.Slices is { Count: > 0 } slices)
            endSeconds = slices[
                Math.Min(slices.Count, SimulationBallPrediction.MaxSlices) - 1
            ].GameSeconds;

        context.Bridge.TryWrite(
            new ForwardBallPrediction(
                _token,
                completed.FrameNum,
                endSeconds,
                group,
                _matchGeneration
            )
        );
    }

    private bool CooldownElapsed(ServerContext context) =>
        _lastDeliveryAt is not { } last
        || context.Clock() - last >= context.ViewerPredictionInterval;

    /// <summary>Returns true when the delivery window is open. Otherwise arms
    /// the one-shot retry and returns false.</summary>
    private bool DeliveryAllowed(ServerContext context)
    {
        if (CooldownElapsed(context))
            return true;

        ArmRetry(context);
        return false;
    }

    private void ArmRetry(ServerContext context)
    {
        if (_disposed || _retryArmed)
            return;

        _retryArmed = true;
        long remaining = context.ViewerPredictionInterval;
        if (_lastDeliveryAt is { } last)
            remaining -= context.Clock() - last;

        double seconds = (double)Math.Max(0, remaining) / Stopwatch.Frequency;
        int delayMs = Math.Max(1, (int)Math.Ceiling(seconds * 1000d));

        _retryTimer ??= new Timer(
            static state => ((ViewerPredictionDelivery)state!).EnqueueRetry(),
            this,
            Timeout.Infinite,
            Timeout.Infinite
        );
        _retryTimer.Change(delayMs, Timeout.Infinite);
    }

    private void EnqueueRetry() => output.TryWrite(new Retry());

    private void DisarmRetry()
    {
        _retryArmed = false;
        _retryTimer?.Change(Timeout.Infinite, Timeout.Infinite);
    }
}
