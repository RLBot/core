using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RLBot.Flat;
using RLBotCS.ManagerTools;
using RLBotCS.Server;
using RLBotCS.Server.BridgeMessage;
using RLBotCS.Server.ServerMessage;

namespace RLBotCSTests.Server;

[TestClass]
public class ViewerPredictionDisconnectTests
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

    [TestMethod]
    public void TokenZeroKeepsAgentWorkerAndCachedResultForFreshToken()
    {
        using var harness = new Harness();
        long generation = harness.Context.BeginMatchGeneration();
        harness.Context.MatchConfig = new MatchConfigurationT { GameMode = GameMode.Soccar };
        harness.Context.FieldInfo = new FieldInfoT
        {
            BoostPads = [],
            Goals = [],
            Tiles = [],
        };

        // The simulator viewer subscribes while an agent is also subscribed.
        new SimulatorPredictionSubscription(7, generation).Execute(harness.Context);
        Assert.IsTrue(harness.Context.ViewerPrediction.HasDemand);

        // One active tick schedules a forecast for the agent and the viewer.
        new DistributeGamePacket(CreateGamePacket(1f), generation).Execute(harness.Context);
        Assert.IsTrue(harness.Predictor.WaitForCall(), "the forecast did not start");

        // The simulator stops only its own viewer demand.
        new SimulatorPredictionSubscription(0, generation).Execute(harness.Context);

        Assert.AreEqual(0UL, harness.Context.ViewerPredictionToken);
        Assert.IsFalse(harness.Context.ViewerPrediction.HasDemand);
        Assert.IsTrue(
            harness.Context.HasPredictionDemand,
            "disabling the viewer removed the agent demand"
        );
        Assert.HasCount(1, harness.Context.PredictionSessions);
        Assert.IsFalse(
            harness.TryReadBridge(out _),
            "the viewer received a prediction after token 0"
        );

        // The forecast that was in flight keeps its worker generation and still
        // reaches the agent.
        harness.ReadCompletion().Execute(harness.Context);

        var predictions = ReadPredictions(harness.AgentSession);
        Assert.HasCount(1, predictions);
        Assert.AreEqual(1f, predictions[0].Slices[0].GameSeconds);
        Assert.IsFalse(
            harness.TryReadBridge(out _),
            "the agent forecast went to the disabled viewer"
        );

        // A fresh token reuses the latest cached result without a new tick.
        new SimulatorPredictionSubscription(8, generation).Execute(harness.Context);

        Assert.IsTrue(
            harness.TryReadBridge(out var message),
            "the viewer got no cached prediction"
        );
        var forwarded = (ForwardBallPrediction)message!;
        Assert.AreEqual(8UL, forwarded.Token);
        Assert.AreEqual(generation, forwarded.MatchGeneration);
        Assert.AreEqual(0u, forwarded.FrameNum);
        if (forwarded.Group is null)
        {
            Assert.AreEqual(0f, forwarded.EndSeconds);
        }
        else
        {
            Assert.AreEqual(SimulationBallPrediction.GroupId, forwarded.Group.Id);
            Assert.AreEqual(1f, forwarded.EndSeconds);
        }
        Assert.AreEqual(1, harness.Predictor.ConfigureCount);
        Assert.AreEqual(1, harness.Predictor.CallCount);
        Assert.IsFalse(
            harness.TryReadCompletion(out _),
            "the fresh token scheduled a new forecast"
        );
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

    private sealed class Harness : IDisposable
    {
        private const int AgentId = 1;

        private readonly Channel<IServerMessage> _output =
            Channel.CreateUnbounded<IServerMessage>();
        private readonly Channel<IBridgeMessage> _bridge =
            Channel.CreateUnbounded<IBridgeMessage>();
        private readonly Channel<SessionMessage> _agent =
            Channel.CreateUnbounded<SessionMessage>();

        public Harness()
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
            Context.Sessions[AgentId] = (_agent.Writer, null!);
            Context.PredictionSessions.Add(AgentId);
        }

        public FakePredictor Predictor { get; }
        public BallPredictionWorker Worker { get; }
        public ServerContext Context { get; }
        public ChannelReader<SessionMessage> AgentSession => _agent.Reader;

        public IServerMessage ReadCompletion()
        {
            using var timeout = new CancellationTokenSource(WaitTimeout);
            return _output.Reader.ReadAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        }

        public bool TryReadCompletion(out IServerMessage? message) =>
            _output.Reader.TryRead(out message);

        public bool TryReadBridge(out IBridgeMessage? message) =>
            _bridge.Reader.TryRead(out message);

        public void Dispose() => Worker.Dispose();
    }

    private sealed class FakePredictor
    {
        private readonly SemaphoreSlim _callStarted = new(0);
        private int _configureCount;
        private int _callCount;

        public int ConfigureCount => Volatile.Read(ref _configureCount);

        public int CallCount => Volatile.Read(ref _callCount);

        public bool Configure(PredictionMode mode)
        {
            Interlocked.Increment(ref _configureCount);
            return true;
        }

        public BallPredictionT? Predict(PredictionFrame frame)
        {
            Interlocked.Increment(ref _callCount);
            _callStarted.Release();
            return new BallPredictionT
            {
                Slices =
                [
                    new PredictionSliceT
                    {
                        GameSeconds = frame.Input.Time,
                        Physics = new PhysicsT(),
                    },
                ],
            };
        }

        public bool WaitForCall() => _callStarted.Wait(WaitTimeout);
    }
}
