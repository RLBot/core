using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Bridge.State;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RLBot.Flat;
using RLBotCS.Conversion;
using RLBotCS.ManagerTools;
using Physics = Bridge.Models.Phys.Physics;
using Rotator = Bridge.Models.Phys.Rotator;
using Vector3 = Bridge.Models.Phys.Vector3;

namespace RLBotCSTests;

[TestClass]
[DoNotParallelize]
public class BallPrediction
{
    private const int NumSlices = 6 * 120;
    private const float BallRadius = 91.25f;
    private readonly BallPredictor _predictor = new();

    private static GameState CreateGameState()
    {
        var gameState = new GameState();
        gameState.Balls[12345] = new()
        {
            Physics = new Physics(
                new Vector3(0, 0, 1.1f * BallRadius),
                new Vector3(600, 1550, 0),
                new Vector3(0, 0, 0),
                new Rotator(0, 0, 0)
            ),
        };
        return gameState;
    }

    private static GamePacketT CreateBallPacket(
        Vector3T location,
        Vector3T velocity,
        RotatorT? rotation = null,
        Vector3T? angularVelocity = null,
        float seconds = 0f,
        float gravityZ = -650f,
        float targetSpeed = 0f,
        List<PlayerInfoT>? players = null,
        List<TileDamageLevel>? tiles = null
    )
    {
        return new GamePacketT
        {
            Players = players ?? [],
            Balls =
            [
                new()
                {
                    Physics = new PhysicsT
                    {
                        Location = location,
                        Rotation = rotation ?? new RotatorT(),
                        Velocity = velocity,
                        AngularVelocity = angularVelocity ?? new Vector3T(),
                    },
                    Shape = CollisionShapeUnion.FromSphereShape(
                        new SphereShapeT { Diameter = BallRadius * 2f }
                    ),
                    TargetSpeed = targetSpeed,
                },
            ],
            MatchInfo = new MatchInfoT
            {
                SecondsElapsed = seconds,
                MatchPhase = MatchPhase.Active,
                WorldGravityZ = gravityZ,
                GameSpeed = 1f,
            },
            Tiles = tiles,
        };
    }

    private void RequireNative(PredictionMode mode)
    {
        if (
            OperatingSystem.IsMacOS()
            && !File.Exists(
                Path.Combine(AppContext.BaseDirectory, "librocketsim_prediction.dylib")
            )
        )
            Assert.Inconclusive("The macOS RocketSim prediction library is not installed.");

        _predictor.SetMode(mode);
        Assert.IsTrue(
            BallPredictor.TryConfigureNative(mode),
            $"Native rocketsim_prediction is not available in {mode} mode."
        );
    }

    private BallPredictionT Predict(GamePacketT packet)
    {
        var frame = _predictor.PreparePacket(packet, requested: true);
        Assert.IsNotNull(frame);
        var prediction = BallPredictor.StepPrediction(frame.Value);
        Assert.IsNotNull(prediction);
        Assert.HasCount(NumSlices, prediction.Slices);
        return prediction;
    }

    private static float DistanceY(Vector3T start, Vector3T end) => MathF.Abs(end.Y - start.Y);

    [TestMethod]
    public void ModeSwitchesKeepProducingFullForecasts()
    {
        RequireNative(PredictionMode.Soccar);
        (GameMode gameMode, PredictionMode expected)[] modes =
        [
            (GameMode.Soccar, PredictionMode.Soccar),
            (GameMode.Heatseeker, PredictionMode.Heatseeker),
            (GameMode.Dropshot, PredictionMode.Dropshot),
            (GameMode.Hoops, PredictionMode.Hoops),
            (GameMode.Snowday, PredictionMode.Snowday),
            (GameMode.Knockout, PredictionMode.Unsupported),
            (GameMode.Rumble, PredictionMode.Soccar),
        ];

        foreach (var (gameMode, expected) in modes)
        {
            var selected = _predictor.UpdateMode(
                new MatchConfigurationT { GameMode = gameMode }
            );
            Assert.AreEqual(expected, selected);

            const float StartTime = 10f;
            var packet = CreateBallPacket(
                new Vector3T { Z = 400f },
                new Vector3T { X = 600f, Y = 1550f },
                seconds: StartTime,
                tiles: gameMode == GameMode.Dropshot ? new(new TileDamageLevel[140]) : null
            );
            if (selected == PredictionMode.Unsupported)
            {
                Assert.IsNull(_predictor.PreparePacket(packet, requested: true));
                continue;
            }

            Assert.IsTrue(BallPredictor.TryConfigureNative(selected));
            var prediction = Predict(packet);
            Assert.AreEqual(StartTime + 1f / 120f, prediction.Slices[0].GameSeconds, 0.0001f);
            Assert.AreEqual(StartTime + 6f, prediction.Slices[^1].GameSeconds, 0.0001f);
        }
    }

    [TestMethod]
    [DataRow(GameMode.Gridiron, "Stadium_P")]
    [DataRow(GameMode.Knockout, "Stadium_P")]
    [DataRow((GameMode)byte.MaxValue, "Stadium_P")]
    [DataRow(GameMode.Soccar, "ThrowbackStadium_P")]
    [DataRow(GameMode.Snowday, "throwbackhockey_p")]
    public void UnsupportedModesDoNotUseSoccarPhysics(GameMode mode, string map)
    {
        var selected = _predictor.UpdateMode(
            new MatchConfigurationT { GameMode = mode, GameMapUpk = map }
        );
        Assert.AreEqual(PredictionMode.Unsupported, selected);
        Assert.IsNull(
            _predictor.PreparePacket(CreateGameState().ToFlatBuffers(), requested: true)
        );
    }

    [TestMethod]
    public void HoopsForecastLaunchesTheBallAtKickoff()
    {
        RequireNative(PredictionMode.Hoops);
        var packet = CreateBallPacket(new Vector3T { Z = 93.15f }, new Vector3T());
        packet.MatchInfo.MatchPhase = MatchPhase.Kickoff;

        var prediction = Predict(packet);
        Assert.IsGreaterThan(500f, prediction.Slices[32].Physics.Velocity.Z);

        packet.MatchInfo.MatchPhase = MatchPhase.Active;
        var active = Predict(packet);
        Assert.IsLessThan(100f, active.Slices[32].Physics.Velocity.Z);
    }

    [TestMethod]
    public void SnowdayForecastUsesThePuckHeight()
    {
        RequireNative(PredictionMode.Snowday);
        var packet = CreateBallPacket(new Vector3T { Z = 400f }, new Vector3T());
        packet.Balls[0].Shape = CollisionShapeUnion.FromCylinderShape(
            new CylinderShapeT { Diameter = 228.5f, Height = 62.5f }
        );

        var prediction = Predict(packet);
        Assert.IsInRange(30f, 40f, prediction.Slices[^1].Physics.Location.Z);
    }

    [TestMethod]
    public void UnsupportedBallShapeDoesNotProduceAForecast()
    {
        RequireNative(PredictionMode.Soccar);
        var packet = CreateBallPacket(new Vector3T { Z = 400f }, new Vector3T());
        packet.Balls[0].Shape = CollisionShapeUnion.FromBoxShape(
            new BoxShapeT
            {
                Length = 180f,
                Width = 180f,
                Height = 180f,
            }
        );
        Assert.IsNull(_predictor.PreparePacket(packet, requested: true));
    }

    [TestMethod]
    public void TestNativeAbiStructLayout()
    {
        Assert.AreEqual(92, Marshal.SizeOf<PredictionInput>(), "PredictionInput size");
        Assert.AreEqual(52, Marshal.SizeOf<RocketSimSlice>(), "RocketSimSlice size");
    }

    [TestMethod]
    public void TestNativePredictionUsesRotation()
    {
        RequireNative(PredictionMode.Soccar);

        RotatorT rotation = new()
        {
            Pitch = 0.3f,
            Yaw = 0.5f,
            Roll = -0.4f,
        };
        var packet = CreateBallPacket(
            new Vector3T
            {
                X = 0f,
                Y = 0f,
                Z = 500f,
            },
            new Vector3T(),
            rotation: rotation,
            seconds: 10f
        );

        var prediction = Predict(packet);

        var actual = prediction.Slices[0].Physics.Rotation;
        Assert.AreEqual(rotation.Pitch, actual.Pitch, 0.01f, "pitch");
        Assert.AreEqual(rotation.Yaw, actual.Yaw, 0.01f, "yaw");
        Assert.AreEqual(rotation.Roll, actual.Roll, 0.01f, "roll");
    }

    [TestMethod]
    [DataRow(0, 1)]
    [DataRow(1, -1)]
    public void TestNativeHeatseekerSignedTarget(int touchTeam, int expectedDirection)
    {
        RequireNative(PredictionMode.Heatseeker);

        var players = new List<PlayerInfoT>
        {
            new()
            {
                Team = (uint)touchTeam,
                LatestTouch = new TouchT { BallIndex = 0, GameSeconds = 9.9f },
            },
        };
        var packet = CreateBallPacket(
            new Vector3T
            {
                X = 0f,
                Y = 0f,
                Z = 300f,
            },
            new Vector3T(),
            seconds: 10f,
            targetSpeed: 2900f,
            players: players
        );

        var prediction = Predict(packet);

        float yVelocity = prediction.Slices[10].Physics.Velocity.Y;
        Assert.AreEqual(expectedDirection, yVelocity > 0f ? 1 : -1, "Y velocity direction");
        Assert.IsGreaterThan(100f, MathF.Abs(yVelocity), "Heatseeker did not steer the ball");
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(-1)]
    public void HeatseekerKeepsTheNewTargetAfterABackboardRebound(int side)
    {
        _predictor.SetMode(PredictionMode.Heatseeker);
        var packet = CreateBallPacket(
            new Vector3T { Y = side * 5040.04f, Z = 1182.38f },
            new Vector3T { Y = side * 2966.89f, Z = -293.03f },
            seconds: 10f,
            players:
            [
                new PlayerInfoT
                {
                    Team = side == 1 ? 0u : 1u,
                    LatestTouch = new TouchT { GameSeconds = 9f },
                },
            ]
        );
        Assert.AreEqual(
            side,
            _predictor.PreparePacket(packet, requested: true)?.Input.TargetSide
        );

        packet.MatchInfo.SecondsElapsed += 1f / 120f;
        packet.Balls[0].Physics.Location = new Vector3T { Y = side * 5016.18f, Z = 1180.50f };
        packet.Balls[0].Physics.Velocity = new Vector3T { Y = side * -2472.51f, Z = 13.70f };
        Assert.AreEqual(
            -side,
            _predictor.PreparePacket(packet, requested: true)?.Input.TargetSide
        );

        packet.MatchInfo.SecondsElapsed += 1f / 120f;
        packet.Balls[0].Physics.Location.Y -= side * 22f;
        Assert.AreEqual(
            -side,
            _predictor.PreparePacket(packet, requested: true)?.Input.TargetSide
        );
    }

    [TestMethod]
    [DataRow(
        0f,
        400f,
        0f,
        3000f,
        3905f,
        4884f,
        618f,
        -1904f,
        DisplayName = "State set near corner"
    )]
    [DataRow(
        3980f,
        4884f,
        2500f,
        -1900f,
        3980f,
        4868f,
        -1500f,
        -1850f,
        DisplayName = "Already traveling away"
    )]
    [DataRow(
        3980f,
        4884f,
        2500f,
        20f,
        3980f,
        4883f,
        -1500f,
        -20f,
        DisplayName = "Mostly lateral wall impulse"
    )]
    public void HeatseekerDoesNotMistakeCornerMotionForABackboardRebound(
        float xBefore,
        float yBefore,
        float vxBefore,
        float vyBefore,
        float xAfter,
        float yAfter,
        float vxAfter,
        float vyAfter
    )
    {
        _predictor.SetMode(PredictionMode.Heatseeker);
        var packet = CreateBallPacket(
            new Vector3T
            {
                X = xBefore,
                Y = yBefore,
                Z = 300f,
            },
            new Vector3T { X = vxBefore, Y = vyBefore },
            seconds: 10f,
            players:
            [
                new PlayerInfoT
                {
                    Team = 0,
                    LatestTouch = new TouchT { GameSeconds = 9f },
                },
            ]
        );
        Assert.AreEqual(
            1,
            _predictor.PreparePacket(packet, requested: true)?.Input.TargetSide
        );

        packet.MatchInfo.SecondsElapsed += 1f / 120f;
        packet.Balls[0].Physics.Location = new Vector3T
        {
            X = xAfter,
            Y = yAfter,
            Z = 300f,
        };
        packet.Balls[0].Physics.Velocity = new Vector3T { X = vxAfter, Y = vyAfter };
        Assert.AreEqual(
            1,
            _predictor.PreparePacket(packet, requested: true)?.Input.TargetSide
        );
    }

    [TestMethod]
    [DataRow(PredictionMode.Heatseeker)]
    [DataRow(PredictionMode.Dropshot)]
    public void ForecastUsesNewestTeamAndDoesNotGuessOpposingTouchesInTheSameTick(
        PredictionMode mode
    )
    {
        _predictor.SetMode(mode);
        var blue = new PlayerInfoT
        {
            Team = 0,
            LatestTouch = new TouchT { GameSeconds = 10f },
        };
        var orange = new PlayerInfoT
        {
            Team = 1,
            LatestTouch = new TouchT { GameSeconds = 9f },
        };
        var otherBall = new PlayerInfoT
        {
            Team = 0,
            LatestTouch = new TouchT { BallIndex = 1, GameSeconds = 12f },
        };
        var packet = CreateBallPacket(
            new Vector3T { Z = 300f },
            new Vector3T(),
            seconds: 10f,
            players: [blue, orange, otherBall],
            tiles: new(new TileDamageLevel[140])
        );

        AssertTargetSide(1);
        orange.LatestTouch.GameSeconds = 11f;
        packet.MatchInfo.SecondsElapsed = 11f;
        AssertTargetSide(-1);

        blue.LatestTouch.GameSeconds = 11f;
        Assert.IsNull(_predictor.PreparePacket(packet, requested: true));
        packet.Players.Reverse();
        Assert.IsNull(_predictor.PreparePacket(packet, requested: true));

        blue.LatestTouch.GameSeconds = 12f;
        packet.MatchInfo.SecondsElapsed = 12f;
        AssertTargetSide(1);

        if (mode == PredictionMode.Dropshot)
        {
            packet.Tiles[100] = TileDamageLevel.Damaged;
            packet.MatchInfo.SecondsElapsed = 12.25f;
            AssertTargetSide(0);
            orange.LatestTouch.GameSeconds = 12.5f;
            packet.MatchInfo.SecondsElapsed = 12.5f;
            AssertTargetSide(-1);
        }

        void AssertTargetSide(int expected)
        {
            var frame = _predictor.PreparePacket(packet, requested: true);
            Assert.IsNotNull(frame);
            var input = frame.Value.Input;
            Assert.AreEqual(
                expected,
                mode == PredictionMode.Heatseeker ? input.TargetSide : input.DamageSide
            );
        }
    }

    [TestMethod]
    [DataRow(39, -1454.868f)]
    [DataRow(100, 1454.868f)]
    public void DropshotForecastCrossesGoalThresholdOnlyThroughBrokenTile(
        int tileIndex,
        float y
    )
    {
        RequireNative(PredictionMode.Dropshot);
        const float DropshotRadius = 100.2565f;
        const float GoalThreshold = -DropshotRadius * 1.75f;
        var tiles = new List<TileDamageLevel>(new TileDamageLevel[140]);
        var packet = CreateBallPacket(
            new Vector3T { Y = y, Z = 500f },
            new Vector3T { Z = -1500f },
            seconds: 10f,
            tiles: tiles
        );
        packet.Balls[0].Shape = CollisionShapeUnion.FromSphereShape(
            new SphereShapeT { Diameter = 2f * DropshotRadius }
        );

        Assert.IsFalse(
            Predict(packet).Slices.Exists(slice => slice.Physics.Location.Z < GoalThreshold)
        );

        tiles[tileIndex] = TileDamageLevel.Broken;
        var slices = Predict(packet).Slices;
        int goalTick = slices.FindIndex(slice => slice.Physics.Location.Z < GoalThreshold);
        Assert.IsInRange(
            1,
            120,
            goalTick,
            "the ball did not cross the Dropshot goal threshold"
        );
        Assert.AreEqual(y, slices[goalTick].Physics.Location.Y, 0.01f);
    }

    [TestMethod]
    public void TestNativePredictionPreservesSlowRollTimer()
    {
        RequireNative(PredictionMode.Heatseeker);

        var location = new Vector3T
        {
            X = 0f,
            Y = 0f,
            Z = 500f,
        };
        var velocity = new Vector3T
        {
            X = 0f,
            Y = 30f,
            Z = 0f,
        };

        // Feed 1.9 seconds of observed slow states below the RocketSim
        // sleeping thresholds. Zero gravity keeps the ball moving.
        for (int i = 0; i <= 19; i++)
        {
            var history = CreateBallPacket(
                location,
                velocity,
                seconds: 10f + i * 0.1f,
                gravityZ: 0f
            );
            _predictor.PreparePacket(history, requested: false);
        }

        var packet = CreateBallPacket(location, velocity, seconds: 11.9f, gravityZ: 0f);
        var withHistory = Predict(packet);
        float historyTravel = DistanceY(
            location,
            withHistory.Slices[NumSlices - 1].Physics.Location
        );

        // Reset the history and predict the same state without a timer.
        _predictor.SetMode(PredictionMode.Heatseeker);
        var withoutHistory = Predict(packet);
        float freshTravel = DistanceY(
            location,
            withoutHistory.Slices[NumSlices - 1].Physics.Location
        );

        Assert.IsLessThan(
            freshTravel,
            historyTravel,
            $"the sleep timer did not shorten the roll: {historyTravel} >= {freshTravel}"
        );
    }

    [TestMethod]
    public void TestNativePredictionIsDeterministic()
    {
        RequireNative(PredictionMode.Soccar);

        var packet = CreateGameState().ToFlatBuffers();

        var first = Predict(packet);
        var second = Predict(packet);

        for (int i = 0; i < NumSlices; i++)
        {
            Assert.AreEqual(first.Slices[i].GameSeconds, second.Slices[i].GameSeconds);
            Assert.AreEqual(
                first.Slices[i].Physics.Location.X,
                second.Slices[i].Physics.Location.X
            );
            Assert.AreEqual(
                first.Slices[i].Physics.Location.Y,
                second.Slices[i].Physics.Location.Y
            );
            Assert.AreEqual(
                first.Slices[i].Physics.Location.Z,
                second.Slices[i].Physics.Location.Z
            );
        }
    }
}
