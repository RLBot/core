using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;

namespace RLBotCSTests.Server;

[TestClass]
public class BallPredictionWorkerTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [TestMethod]
    public void NoSubscribersSkipConfigureAndPredict()
    {
        using var harness = new Harness(sessions: [2], predictions: []);
        harness.Context.MatchConfig = new MatchConfigurationT { GameMode = GameMode.Soccar };

        new DistributeGamePacket(CreateGamePacket(1f)).Execute(harness.Context);

        Assert.IsFalse(
            harness.Predictor.WaitForCall(TimeSpan.FromMilliseconds(500)),
            "the worker predicted without a subscriber"
        );
        Assert.AreEqual(0, harness.Predictor.ConfigureCount);

        var states = ReadGameStates(harness.Session(2));
        Assert.HasCount(1, states);
        Assert.AreEqual(1f, states[0].MatchInfo.SecondsElapsed);

        Assert.IsFalse(
            harness.TryReadCompletion(out _),
            "the worker posted a forecast without a subscriber"
        );
    }

    [TestMethod]
    public void BlockedForecastDoesNotDelayGameStateForNonSubscribers()
    {
        using var harness = new Harness(sessions: [1, 2], predictions: [1]);
        harness.Context.MatchConfig = new MatchConfigurationT { GameMode = GameMode.Soccar };
        harness.Predictor.BlockFirst = true;

        new DistributeGamePacket(CreateGamePacket(1f)).Execute(harness.Context);
        Assert.IsTrue(harness.Predictor.WaitForCall(), "the forecast did not start");

        Task second = Task.Run(() =>
            new DistributeGamePacket(CreateGamePacket(2f)).Execute(harness.Context)
        );
        Assert.IsTrue(second.Wait(WaitTimeout), "scheduling a forecast blocked the server");
        Assert.AreEqual(1, harness.Predictor.CallCount);

        var states = ReadGameStates(harness.Session(2));
        Assert.HasCount(2, states);
        Assert.AreEqual(1f, states[0].MatchInfo.SecondsElapsed);
        Assert.AreEqual(2f, states[1].MatchInfo.SecondsElapsed);
    }

    [TestMethod]
    public void OnlyNewestWaitingFrameIsPredicted()
    {
        using var harness = new Harness(sessions: [1], predictions: [1]);
        harness.Predictor.BlockFirst = true;
        var first = CreateFrame(10);
        var stale = CreateFrame(11);
        var newest = CreateFrame(12);

        ScheduleBounded(harness.Worker, first);
        Assert.IsTrue(harness.Predictor.WaitForCall(), "the first forecast did not start");

        ScheduleBounded(harness.Worker, stale);
        ScheduleBounded(harness.Worker, newest);
        Assert.AreEqual(1, harness.Predictor.CallCount);

        harness.Predictor.BlockFirst = false;
        harness.Predictor.Release();
        Assert.IsTrue(harness.Predictor.WaitForCall(), "the coalesced forecast did not start");

        Assert.AreEqual(2, harness.Predictor.CallCount);
        Assert.AreEqual(10f, Marker(harness.Predictor.CallAt(0)));
        Assert.AreEqual(12f, Marker(harness.Predictor.CallAt(1)));
    }

    [TestMethod]
    public void InvalidateDiscardsQueuedCompletion()
    {
        using var harness = new Harness(sessions: [1], predictions: [1]);
        ScheduleBounded(harness.Worker, CreateFrame(20));
        var staleCompletion = harness.ReadCompletion();

        harness.Worker.Invalidate();
        staleCompletion.Execute(harness.Context);
        Assert.HasCount(0, ReadPredictions(harness.Session(1)));

        ScheduleBounded(harness.Worker, CreateFrame(21));
        harness.ReadCompletion().Execute(harness.Context);

        var predictions = ReadPredictions(harness.Session(1));
        Assert.HasCount(1, predictions);
        Assert.AreEqual(21f, predictions[0].Slices[0].GameSeconds);
    }

    [TestMethod]
    public void UnsubscribeDiscardsPendingForecastForLaterSubscriber()
    {
        using var harness = new Harness(sessions: [1, 2], predictions: [1]);
        harness.Predictor.BlockFirst = true;

        ScheduleBounded(harness.Worker, CreateFrame(30));
        Assert.IsTrue(harness.Predictor.WaitForCall(), "the forecast did not start");

        ScheduleBounded(harness.Worker, CreateFrame(31));
        new SessionClosed(1).Execute(harness.Context);
        Assert.DoesNotContain(1, harness.Context.PredictionSessions);

        // A new client subscribes before the old forecast completes.
        harness.Context.PredictionSessions.Add(2);
        ScheduleBounded(harness.Worker, CreateFrame(32));
        harness.Predictor.Release();
        harness.ReadCompletion().Execute(harness.Context);

        var predictions = ReadPredictions(harness.Session(2));
        Assert.HasCount(1, predictions);
        Assert.AreEqual(32f, predictions[0].Slices[0].GameSeconds);
        Assert.AreEqual(2, harness.Predictor.CallCount);
    }

    [TestMethod]
    public void TouchDiscardsInFlightForecastWithoutReconfiguring()
    {
        using var harness = new Harness(sessions: [1], predictions: [1]);
        harness.Predictor.BlockFirst = true;
        new DistributeGamePacket(CreateGamePacket(1f)).Execute(harness.Context);
        Assert.IsTrue(harness.Predictor.WaitForCall(), "the pre-touch forecast did not start");

        var afterTouch = CreateGamePacket(2f);
        afterTouch.Players.Add(
            new PlayerInfoT
            {
                Team = 1,
                LatestTouch = new TouchT { GameSeconds = 2f },
            }
        );
        new DistributeGamePacket(afterTouch).Execute(harness.Context);
        harness.Predictor.Release();

        harness.ReadCompletion().Execute(harness.Context);
        harness.ReadCompletion().Execute(harness.Context);
        var predictions = ReadPredictions(harness.Session(1));
        Assert.HasCount(1, predictions);
        Assert.AreEqual(2f, predictions[0].Slices[0].GameSeconds);
        Assert.AreEqual(1, harness.Predictor.ConfigureCount);
    }

    [TestMethod]
    public void CompletionOnlyReachesPredictionSubscribers()
    {
        using var harness = new Harness(sessions: [1, 2], predictions: [1]);

        ScheduleBounded(harness.Worker, CreateFrame(40));
        harness.ReadCompletion().Execute(harness.Context);

        var predictions = ReadPredictions(harness.Session(1));
        Assert.HasCount(1, predictions);
        Assert.AreEqual(40f, predictions[0].Slices[0].GameSeconds);
        Assert.HasCount(0, ReadPredictions(harness.Session(2)));
    }

    private static GamePacketT CreateGamePacket(float seconds) =>
        new()
        {
            Players = [],
            Balls =
            [
                new BallInfoT
                {
                    Physics = new PhysicsT
                    {
                        Location = new Vector3T(),
                        Rotation = new RotatorT(),
                        Velocity = new Vector3T(),
                        AngularVelocity = new Vector3T(),
                    },
                    Shape = CollisionShapeUnion.FromSphereShape(
                        new SphereShapeT { Diameter = 182.5f }
                    ),
                },
            ],
            MatchInfo = new MatchInfoT
            {
                SecondsElapsed = seconds,
                MatchPhase = MatchPhase.Active,
                WorldGravityZ = -650f,
                GameSpeed = 1f,
            },
        };

    private static void ScheduleBounded(BallPredictionWorker worker, PredictionFrame frame)
    {
        Task schedule = Task.Run(() => worker.TrySchedule(PredictionMode.Soccar, frame));
        Assert.IsTrue(schedule.Wait(WaitTimeout), "TrySchedule blocked the caller");
    }

    private static PredictionFrame CreateFrame(float seconds) =>
        new(new PredictionInput { Time = seconds }, null);

    private static float Marker(PredictionFrame frame) => frame.Input.Time;

    private static List<BallPredictionT> ReadPredictions(ChannelReader<SessionMessage> reader)
    {
        List<BallPredictionT> predictions = [];
        while (reader.TryRead(out var message))
        {
            if (message is SessionMessage.DistributeBallPrediction prediction)
                predictions.Add(prediction.BallPrediction);
        }
        return predictions;
    }

    private static List<GamePacketT> ReadGameStates(ChannelReader<SessionMessage> reader)
    {
        List<GamePacketT> states = [];
        while (reader.TryRead(out var message))
        {
            if (message is SessionMessage.DistributeGameState state)
                states.Add(state.GameState);
        }
        return states;
    }

    private sealed class Harness : IDisposable
    {
        private readonly Channel<IServerMessage> _output =
            Channel.CreateUnbounded<IServerMessage>();
        private readonly Channel<IBridgeMessage> _bridge =
            Channel.CreateUnbounded<IBridgeMessage>();
        private readonly Dictionary<int, Channel<SessionMessage>> _sessions = [];

        public Harness(IEnumerable<int> sessions, IEnumerable<int> predictions)
        {
            Predictor = new FakePredictor();
            Worker = new BallPredictionWorker(
                _output.Writer,
                Predictor.Configure,
                Predictor.Predict
            );
            Context = new ServerContext(
                Channel.CreateUnbounded<IServerMessage>(),
                _bridge.Writer,
                predictions: Worker
            );

            foreach (int id in sessions)
            {
                var channel = Channel.CreateUnbounded<SessionMessage>();
                _sessions[id] = channel;
                Context.Sessions[id] = (channel.Writer, null!);
            }
            foreach (int id in predictions)
                Context.PredictionSessions.Add(id);
        }

        public FakePredictor Predictor { get; }
        public BallPredictionWorker Worker { get; }
        public ServerContext Context { get; }

        public ChannelReader<SessionMessage> Session(int id) => _sessions[id].Reader;

        public IServerMessage ReadCompletion()
        {
            using var timeout = new CancellationTokenSource(WaitTimeout);
            return _output.Reader.ReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        }

        public bool TryReadCompletion(out IServerMessage? message) =>
            _output.Reader.TryRead(out message);

        public void Dispose()
        {
            Predictor.BlockFirst = false;
            Predictor.Release();
            Worker.Dispose();
        }
    }

    private sealed class FakePredictor
    {
        private readonly object _lock = new();
        private readonly List<PredictionFrame> _calls = [];
        private readonly SemaphoreSlim _callStarted = new(0);
        private readonly ManualResetEventSlim _release = new(false);
        private int _configureCount;

        private volatile bool _blockFirst;

        public bool BlockFirst
        {
            get => _blockFirst;
            set => _blockFirst = value;
        }

        public int ConfigureCount => Volatile.Read(ref _configureCount);

        public int CallCount
        {
            get
            {
                lock (_lock)
                    return _calls.Count;
            }
        }

        public PredictionFrame CallAt(int index)
        {
            lock (_lock)
                return _calls[index];
        }

        public bool Configure(PredictionMode mode)
        {
            Interlocked.Increment(ref _configureCount);
            return true;
        }

        public BallPredictionT? Predict(PredictionFrame frame)
        {
            bool block;
            lock (_lock)
            {
                _calls.Add(frame);
                block = BlockFirst && _calls.Count == 1;
            }
            _callStarted.Release();

            if (block)
                _release.Wait(WaitTimeout);

            return new BallPredictionT
            {
                Slices =
                [
                    new PredictionSliceT
                    {
                        GameSeconds = Marker(frame),
                        Physics = new PhysicsT(),
                    },
                ],
            };
        }

        public bool WaitForCall() => WaitForCall(WaitTimeout);

        public bool WaitForCall(TimeSpan timeout) => _callStarted.Wait(timeout);

        public void Release() => _release.Set();
    }
}
