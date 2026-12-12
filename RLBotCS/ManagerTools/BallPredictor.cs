using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using RLBot.Flat;
using RLBotCS.Model;

namespace RLBotCS.ManagerTools;

[StructLayout(LayoutKind.Sequential)]
struct Vec3(float x, float y, float z)
{
    public float X = x;
    public float Y = y;
    public float Z = z;
}

/// <summary>
/// Input for <c>rs_prediction_step</c>. The field order must match the native
/// struct exactly.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
struct PredictionInput
{
    public Vec3 Position;
    public Vec3 Velocity;
    public Vec3 AngularVelocity;
    public Vec3 Rotation;
    public float Time;
    public float GravityZ;
    public float BallRadius;
    public float MaxSpeed;
    public float TargetSpeed;
    public float TimeSinceHit;
    public int TargetSide;
    public int ChargeLevel;
    public int DamageSide;
    public int KickoffTicks;

    /// <summary>
    /// Approximate time below the RocketSim sleeping thresholds. The field
    /// order must match the native struct exactly.
    /// </summary>
    public float DeactivationTime;
}

/// <summary>
/// Output slice for <c>rs_prediction_step</c>. The field order must match the
/// native struct exactly.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
struct RocketSimSlice
{
    public float Time;
    public Vec3 Position;
    public Vec3 Velocity;
    public Vec3 AngularVelocity;
    public Vec3 Rotation;
}

// Keep the IDs in sync with rs_prediction_configure.
public enum PredictionMode : uint
{
    Soccar = 0,
    Heatseeker = 1,
    Dropshot = 2,
    Hoops = 3,
    Snowday = 4,
    Unsupported = uint.MaxValue,
}

internal readonly record struct PredictionFrame(
    PredictionInput Input,
    byte[]? Tiles,
    ulong TouchRevision = 0,
    uint FrameNum = 0,
    long PacketRevision = 0
);

internal sealed partial class BallPredictor
{
    private readonly record struct ObservedTouch(float Time, uint? Team);

    private readonly record struct HeatseekerSample(float Time, Vec3 Position, Vec3 Velocity);

    private const int SlicesPerSecond = 120;
    private const int NumSeconds = 6;
    private const int NumSlices = NumSeconds * SlicesPerSecond;

    private const int NativeAbiVersion = 2;

    private const float DefaultBallMaxSpeed = 6000f;
    private const float SoccarBallRadius = 91.24999f;
    private const float SnowdayPuckRadius = 114.25f;

    // RocketSim can reverse the target within 300 uu of the back wall.
    private const float HeatseekerWallY = 4820f;

    // RocketSim uses a ball linear sleeping threshold of 0.8 Bullet units per
    // second (40 uu/s), an angular threshold of 1 radian per second, and a
    // delay of 2 seconds below both. These values come from rocketsim 0.4.1.
    private const float BallSleepLinearSpeed = 40f;
    private const float BallSleepAngularSpeed = 1f;
    private const float BallSleepDelay = 2f;

    // A reset can move the ball far in one packet. A ball below the sleeping
    // thresholds cannot travel this distance in one packet interval. Do not
    // carry a sleep timer across that jump.
    private const float BallTeleportDistance = 500f;

    private static readonly ILogger Logger = Logging.GetLogger("BallPredictor");

    // The prediction worker owns all native calls.
    [LibraryImport("rocketsim_prediction", EntryPoint = "rs_prediction_abi_version")]
    private static partial int AbiVersionNative();

    [LibraryImport("rocketsim_prediction", EntryPoint = "rs_prediction_configure")]
    private static partial int ConfigureNative(uint mode);

    [LibraryImport("rocketsim_prediction", EntryPoint = "rs_prediction_step")]
    private static unsafe partial int StepNative(
        PredictionInput* input,
        byte* tiles,
        nuint tileCount,
        RocketSimSlice* output,
        nuint len
    );

    private bool _loggedUnsupportedShape;
    private float _maxSpeed = DefaultBallMaxSpeed;
    private ObservedTouch? _observedTouch;

    public ulong TouchRevision { get; private set; }

    private int _heatseekerTargetSide;
    private float _heatseekerLastTouch = float.NegativeInfinity;
    private HeatseekerSample? _heatseekerPrevious;
    private bool _kickoffActive;
    private float _kickoffStartTime;

    private int _dropshotDamageSide;
    private float _dropshotLastTouch = float.NegativeInfinity;
    private byte[]? _lastTiles;

    private float _ballSleepTimer;
    private float _ballSleepLastTime = float.NaN;
    private Vec3 _ballSleepLastPosition;
    private bool _ballSleepHaveLast;
    private bool _ballSleepLastBelow;

    private static Vec3 ToVec3(Vector3T vec) => new(vec.X, vec.Y, vec.Z);

    private static Vector3T ToVector3T(Vec3 vec) =>
        new()
        {
            X = vec.X,
            Y = vec.Y,
            Z = vec.Z,
        };

    public PredictionMode CurrentMode { get; private set; } = PredictionMode.Soccar;

    public void SetMode(PredictionMode mode)
    {
        CurrentMode = mode;
        _maxSpeed = DefaultBallMaxSpeed;
        ObserveTouch(null);

        _heatseekerTargetSide = 0;
        _heatseekerLastTouch = float.NegativeInfinity;
        _heatseekerPrevious = null;
        _kickoffActive = false;
        _kickoffStartTime = 0f;
        _dropshotDamageSide = 0;
        _dropshotLastTouch = float.NegativeInfinity;
        _lastTiles = null;

        ResetBallSleepTimer();

        _loggedUnsupportedShape = false;
    }

    public static PredictionMode GetModeOf(MatchConfigurationT matchConfig)
    {
        if (
            matchConfig.GameMapUpk?.Contains("Throwback", StringComparison.OrdinalIgnoreCase)
            == true
        )
            return PredictionMode.Unsupported;

        return matchConfig.GameMode switch
        {
            GameMode.Soccar or GameMode.Rumble => PredictionMode.Soccar,
            GameMode.Dropshot => PredictionMode.Dropshot,
            GameMode.Hoops => PredictionMode.Hoops,
            GameMode.Heatseeker => PredictionMode.Heatseeker,
            GameMode.Snowday => PredictionMode.Snowday,
            _ => PredictionMode.Unsupported,
        };
    }

    public PredictionMode UpdateMode(MatchConfigurationT matchConfig)
    {
        var mode = GetModeOf(matchConfig);
        SetMode(mode);
        _maxSpeed = MapBallMaxSpeed(matchConfig.Mutators?.BallMaxSpeed);
        return mode;
    }

    public PredictionFrame? PreparePacket(
        GamePacketT packet,
        bool requested,
        bool trackTouch = false
    )
    {
        if (CurrentMode == PredictionMode.Unsupported)
            return null;

        var firstBall = packet.Balls is { Count: > 0 } balls ? balls[0] : null;
        if (firstBall is null)
        {
            ObserveTouch(null);
            _heatseekerPrevious = null;
            ResetBallSleepTimer();
            return null;
        }

        var lastTouch =
            requested
            || trackTouch
            || CurrentMode is PredictionMode.Dropshot or PredictionMode.Heatseeker
                ? FindLatestTouchOnBallZero(packet)
                : null;
        ObserveTouch(lastTouch);
        var matchInfo = packet.MatchInfo;

        float currentTime = matchInfo?.SecondsElapsed ?? 0f;
        float gravityZ = matchInfo?.WorldGravityZ ?? -650f;
        var phase = matchInfo?.MatchPhase ?? MatchPhase.Inactive;

        return PrepareFrame(
            currentTime,
            firstBall,
            lastTouch,
            gravityZ,
            phase,
            packet.Tiles,
            requested,
            matchInfo?.FrameNum ?? 0
        );
    }

    private PredictionFrame? PrepareFrame(
        float currentTime,
        BallInfoT currentBall,
        ObservedTouch? lastTouch,
        float gravityZ,
        MatchPhase phase,
        IReadOnlyList<TileDamageLevel>? tiles,
        bool requested,
        uint frameNum
    )
    {
        if (currentBall.Physics is null)
            return null;

        var mode = CurrentMode;

        Vec3 position = ToVec3(currentBall.Physics.Location);
        Vec3 velocity = ToVec3(currentBall.Physics.Velocity);
        Vec3 angularVelocity = ToVec3(currentBall.Physics.AngularVelocity);
        float deactivationTime = UpdateBallSleepTimer(currentBall, currentTime, phase);

        bool waitingForTouch = phase is MatchPhase.Countdown or MatchPhase.Kickoff;
        int targetSide =
            mode == PredictionMode.Heatseeker
                ? UpdateHeatseekerTarget(
                    new HeatseekerSample(currentTime, position, velocity),
                    lastTouch,
                    waitingForTouch
                )
                : 0;

        int kickoffTicks = UpdateKickoffTicks(phase, currentTime, mode);

        byte[]? tileBytes = null;
        int damageSide = 0;
        if (mode == PredictionMode.Dropshot)
            (tileBytes, damageSide) = UpdateDropshotState(tiles, lastTouch, waitingForTouch);

        // Keep live mode history for clients that subscribe mid-match.
        if (!requested)
            return null;

        // The packet does not specify which opposing touch happened last within a tick.
        if (
            !waitingForTouch
            && mode is (PredictionMode.Heatseeker or PredictionMode.Dropshot)
            && lastTouch is { Team: null }
        )
            return null;

        if (!SupportsNativeShape(currentBall, mode))
        {
            if (!_loggedUnsupportedShape)
            {
                _loggedUnsupportedShape = true;
                Logger.LogWarning(
                    "RocketSim ball prediction does not support this ball shape in {Mode} mode",
                    mode
                );
            }
            return null;
        }

        if (mode == PredictionMode.Dropshot && tileBytes is null)
            return null;

        PredictionInput input = new()
        {
            Position = position,
            Velocity = velocity,
            AngularVelocity = angularVelocity,
            Rotation = new Vec3(
                currentBall.Physics.Rotation.Pitch,
                currentBall.Physics.Rotation.Yaw,
                currentBall.Physics.Rotation.Roll
            ),
            Time = currentTime,
            GravityZ = gravityZ,
            BallRadius = GetBallRadius(currentBall, mode),
            MaxSpeed = _maxSpeed,
            TargetSpeed = currentBall.TargetSpeed,
            TimeSinceHit = lastTouch is { } touch
                ? MathF.Max(0f, currentTime - touch.Time)
                : 0f,
            TargetSide = targetSide,
            ChargeLevel = Math.Clamp(currentBall.ChargeLevel, 0, 2),
            DamageSide = damageSide,
            KickoffTicks = kickoffTicks,
            DeactivationTime = deactivationTime,
        };

        // The next game packet can update tile history while the worker reads this frame.
        return new PredictionFrame(input, tileBytes?.ToArray(), TouchRevision, frameNum);
    }

    private void ObserveTouch(ObservedTouch? touch)
    {
        if (_observedTouch != touch)
        {
            _observedTouch = touch;
            TouchRevision++;
        }
    }

    private static ObservedTouch? FindLatestTouchOnBallZero(GamePacketT packet)
    {
        ObservedTouch? latest = null;
        if (packet.Players is null)
            return null;

        foreach (var car in packet.Players)
        {
            if (car.LatestTouch is not { BallIndex: 0 } touch)
                continue;

            if (latest is not { } previous || touch.GameSeconds > previous.Time)
                latest = new ObservedTouch(touch.GameSeconds, car.Team);
            else if (touch.GameSeconds == previous.Time && car.Team != previous.Team)
                latest = previous with { Team = null };
        }

        return latest;
    }

    private int UpdateHeatseekerTarget(
        HeatseekerSample current,
        ObservedTouch? lastTouch,
        bool waitingForTouch
    )
    {
        var previous = _heatseekerPrevious;
        _heatseekerPrevious = null;
        if (waitingForTouch || lastTouch is null)
        {
            _heatseekerTargetSide = 0;
            if (lastTouch is { } touch)
                _heatseekerLastTouch = touch.Time;
            return 0;
        }

        if (lastTouch is not { Team: uint team } observed)
            return 0;

        _heatseekerPrevious = current;
        if (observed.Time > _heatseekerLastTouch)
        {
            _heatseekerLastTouch = observed.Time;
            _heatseekerTargetSide = OpposingSide(team);
        }
        else if (previous is { } before && LooksLikeBackWallRebound(before, current))
        {
            _heatseekerTargetSide = -_heatseekerTargetSide;
        }

        return _heatseekerTargetSide;
    }

    private bool LooksLikeBackWallRebound(HeatseekerSample before, HeatseekerSample after)
    {
        int side = _heatseekerTargetSide;
        if (
            before.Position.Y * side < HeatseekerWallY
            || before.Velocity.Y * side <= 0f
            || after.Velocity.Y * side >= 0f
        )
            return false;

        // Ignore teleports and gaps. Allow two simulation ticks and 2 uu of contact correction.
        float elapsed = after.Time - before.Time;
        float maxTravel = _maxSpeed * elapsed + 2f;
        if (
            !(elapsed > 0f && elapsed <= 2.5f / SlicesPerSecond)
            || DistanceSquared(before.Position, after.Position) > maxTravel * maxTravel
        )
            return false;

        // Packets lack the contact normal. Use the velocity change as an estimate.
        // A side-wall impact can change the sign of Y without a backboard reversal.
        float deltaY = after.Velocity.Y - before.Velocity.Y;
        return deltaY * deltaY >= 0.25f * DistanceSquared(before.Velocity, after.Velocity);
    }

    private static int OpposingSide(uint team)
    {
        // Team values are mutable static fields, not constants, so they cannot
        // be used as switch patterns (CS9135).
        if (team == Team.Blue)
            return 1;
        if (team == Team.Orange)
            return -1;
        return 0;
    }

    private void ResetBallSleepTimer()
    {
        _ballSleepTimer = 0f;
        _ballSleepLastTime = float.NaN;
        _ballSleepLastPosition = default;
        _ballSleepHaveLast = false;
        _ballSleepLastBelow = false;
    }

    private float UpdateBallSleepTimer(BallInfoT ball, float currentTime, MatchPhase phase)
    {
        // Only in-play packets can prove that the ball stayed slow. Kickoff,
        // replay, and reset phases can place the ball at rest, so they must
        // not accumulate time.
        if (phase != MatchPhase.Active || ball.Physics is null || !float.IsFinite(currentTime))
        {
            ResetBallSleepTimer();
            return 0f;
        }

        Vec3 position = ToVec3(ball.Physics.Location);
        Vec3 velocity = ToVec3(ball.Physics.Velocity);
        Vec3 angularVelocity = ToVec3(ball.Physics.AngularVelocity);

        bool belowSleepThresholds = IsBelowSleepThresholds(velocity, angularVelocity);
        bool teleported =
            _ballSleepHaveLast
            && DistanceSquared(position, _ballSleepLastPosition)
                > BallTeleportDistance * BallTeleportDistance;

        if (
            !_ballSleepHaveLast
            || teleported
            || currentTime < _ballSleepLastTime
            || !belowSleepThresholds
        )
        {
            _ballSleepTimer = 0f;
        }
        else if (_ballSleepLastBelow && currentTime > _ballSleepLastTime)
        {
            // The native timer advances once per simulation tick. Packets are
            // observations, so add only the interval between two observed slow
            // states. This estimate can under-count the time, which keeps the
            // ball active a little longer instead of freezing it too early.
            _ballSleepTimer = MathF.Min(
                _ballSleepTimer + (currentTime - _ballSleepLastTime),
                BallSleepDelay
            );
        }

        _ballSleepLastPosition = position;
        _ballSleepLastTime = currentTime;
        _ballSleepLastBelow = belowSleepThresholds;
        _ballSleepHaveLast = true;

        return _ballSleepTimer;
    }

    private static bool IsBelowSleepThresholds(Vec3 velocity, Vec3 angularVelocity)
    {
        float linearSquared =
            velocity.X * velocity.X + velocity.Y * velocity.Y + velocity.Z * velocity.Z;
        float angularSquared =
            angularVelocity.X * angularVelocity.X
            + angularVelocity.Y * angularVelocity.Y
            + angularVelocity.Z * angularVelocity.Z;

        return linearSquared < BallSleepLinearSpeed * BallSleepLinearSpeed
            && angularSquared < BallSleepAngularSpeed * BallSleepAngularSpeed;
    }

    private static float DistanceSquared(Vec3 a, Vec3 b)
    {
        float x = a.X - b.X;
        float y = a.Y - b.Y;
        float z = a.Z - b.Z;
        return x * x + y * y + z * z;
    }

    private int UpdateKickoffTicks(MatchPhase phase, float currentTime, PredictionMode mode)
    {
        if (
            mode is not (PredictionMode.Hoops or PredictionMode.Dropshot)
            || phase != MatchPhase.Kickoff
        )
        {
            _kickoffActive = false;
            return -1;
        }

        if (!_kickoffActive)
        {
            _kickoffActive = true;
            _kickoffStartTime = currentTime;
        }

        return (int)
            Math.Clamp(
                MathF.Round((currentTime - _kickoffStartTime) * SlicesPerSecond),
                0f,
                NumSlices
            );
    }

    private (byte[]? tiles, int damageSide) UpdateDropshotState(
        IReadOnlyList<TileDamageLevel>? tiles,
        ObservedTouch? lastTouch,
        bool waitingForTouch
    )
    {
        const int TileCount = 140;
        if (tiles?.Count != TileCount)
        {
            _lastTiles = null;
            _dropshotDamageSide = 0;
            return (null, 0);
        }

        if (waitingForTouch || lastTouch is null)
        {
            _dropshotDamageSide = 0;
            if (lastTouch is { } touch)
                _dropshotLastTouch = touch.Time;
        }
        else if (lastTouch is { Team: uint team } touch && touch.Time > _dropshotLastTouch)
        {
            _dropshotLastTouch = touch.Time;
            _dropshotDamageSide = OpposingSide(team);
        }

        var previous = _lastTiles;
        var current = previous ?? new byte[TileCount];
        for (int i = 0; i < current.Length; i++)
        {
            byte level = (byte)tiles[i];
            // The impact consumes the pending damage, even on the lowest charge level.
            if (previous is not null && level > previous[i])
                _dropshotDamageSide = 0;
            current[i] = level;
        }

        _lastTiles = current;
        return (current, _dropshotDamageSide);
    }

    private static bool SupportsNativeShape(BallInfoT ball, PredictionMode mode)
    {
        var shape = ball.Shape?.Type ?? CollisionShape.NONE;

        return shape switch
        {
            CollisionShape.NONE => true,
            CollisionShape.SphereShape => true,
            // RocketSim models Snowday with a convex puck. A puck in any other
            // mode is a different shape than the native predictor supports.
            CollisionShape.CylinderShape => mode == PredictionMode.Snowday,
            _ => false,
        };
    }

    private static float GetBallRadius(BallInfoT ball, PredictionMode mode)
    {
        if (mode == PredictionMode.Snowday)
        {
            if (ball.Shape?.Value is CylinderShapeT cylinder && cylinder.Diameter > 0f)
                return cylinder.Diameter * 0.5f;

            // The first Snowday packets can still report the default sphere.
            // Plan the initial shape as a cylinder.
            return SnowdayPuckRadius;
        }

        if (ball.Shape?.Value is SphereShapeT sphere && sphere.Diameter > 0f)
            return sphere.Diameter * 0.5f;

        if (ball.Shape?.Value is CylinderShapeT puck && puck.Diameter > 0f)
            return puck.Diameter * 0.5f;

        return SoccarBallRadius;
    }

    private static float MapBallMaxSpeed(BallMaxSpeedMutator? mutator) =>
        (mutator ?? BallMaxSpeedMutator.Default) switch
        {
            BallMaxSpeedMutator.Slow => 1500f,
            BallMaxSpeedMutator.Fast => 9000f,
            BallMaxSpeedMutator.SuperFast => 15000f,
            _ => DefaultBallMaxSpeed,
        };

    public static bool TryConfigureNative(PredictionMode mode)
    {
        try
        {
            if (AbiVersionNative() != NativeAbiVersion)
            {
                Logger.LogWarning("RocketSim ball prediction ABI version is not supported");
                return false;
            }

            if (ConfigureNative((uint)mode) == 1)
                return true;

            Logger.LogWarning(
                "Could not configure RocketSim ball prediction in {Mode} mode",
                mode
            );
            return false;
        }
        catch (Exception ex) when (IsMissingNativeException(ex))
        {
            Logger.LogWarning(ex, "Could not load the RocketSim ball prediction library");
            return false;
        }
    }

    public static unsafe BallPredictionT? StepPrediction(PredictionFrame frame)
    {
        var input = frame.Input;
        var slices = new RocketSimSlice[NumSlices];
        int count;

        fixed (RocketSimSlice* output = slices)
        fixed (byte* tileBytes = frame.Tiles)
            count = StepNative(
                &input,
                tileBytes,
                (nuint)(frame.Tiles?.Length ?? 0),
                output,
                (nuint)NumSlices
            );

        // The protocol requires the full prediction window.
        return count == NumSlices ? BuildNativePrediction(slices) : null;
    }

    private static BallPredictionT BuildNativePrediction(RocketSimSlice[] slices)
    {
        BallPredictionT prediction = new()
        {
            Slices = new List<PredictionSliceT>(slices.Length),
        };

        foreach (var raw in slices)
        {
            prediction.Slices.Add(
                new PredictionSliceT
                {
                    GameSeconds = raw.Time,
                    Physics = new PhysicsT
                    {
                        Location = ToVector3T(raw.Position),
                        Velocity = ToVector3T(raw.Velocity),
                        AngularVelocity = ToVector3T(raw.AngularVelocity),
                        Rotation = new RotatorT
                        {
                            Pitch = raw.Rotation.X,
                            Yaw = raw.Rotation.Y,
                            Roll = raw.Rotation.Z,
                        },
                    },
                }
            );
        }

        return prediction;
    }

    private static bool IsMissingNativeException(Exception ex) =>
        ex
            is DllNotFoundException
                or EntryPointNotFoundException
                or BadImageFormatException
                or NotSupportedException;
}
