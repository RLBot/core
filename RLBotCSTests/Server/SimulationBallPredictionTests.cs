using System;
using System.Collections.Generic;
using System.Linq;
using Google.FlatBuffers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RLBot.Flat;
using RLBotCS.Server;

namespace RLBotCSTests.Server;

[TestClass]
public class SimulationBallPredictionTests
{
    private const float BallRadius = 91.24999f;

    [TestMethod]
    public void FullPredictionFitsOneGeneratedProtocolFrame()
    {
        var prediction = CreatePrediction(
            1024,
            0.05f,
            index =>
            {
                float progress = index / 1023f;
                return new Vector3T
                {
                    X = 0.0f,
                    Y = 4800.0f + 1200.0f * progress,
                    Z = 200.0f,
                };
            }
        );

        RenderGroupT? group = SimulationBallPrediction.Render(
            prediction,
            CreateConfig(GameMode.Soccar),
            CreateGamePacket(BallRadius)
        );

        Assert.IsNotNull(group);
        Assert.AreEqual(SimulationBallPrediction.GroupId, group.Id);

        var builder = new FlatBufferBuilder(1 << 16);
        var packet = new InterfacePacketT
        {
            Message = InterfaceMessageUnion.FromRenderGroup(group),
        };
        builder.Finish(InterfacePacket.Pack(builder, packet).Value);

        int length = builder.DataBuffer.Length - builder.DataBuffer.Position;
        Assert.IsLessThanOrEqualTo(ushort.MaxValue, length);

        InterfacePacket root = InterfacePacket.GetRootAsInterfacePacket(builder.DataBuffer);
        Assert.AreEqual(InterfaceMessage.RenderGroup, root.MessageType);
        Assert.AreEqual(SimulationBallPrediction.GroupId, root.MessageAsRenderGroup().Id);
        Assert.IsGreaterThan(0, root.MessageAsRenderGroup().RenderMessagesLength);
    }

    [TestMethod]
    public void PredictionUsesSixteenFadingCyanBands()
    {
        var prediction = CreatePrediction(
            31,
            0.1f,
            index => new Vector3T
            {
                X = index,
                Y = 0.0f,
                Z = 200.0f,
            }
        );

        RenderGroupT? group = SimulationBallPrediction.Render(
            prediction,
            CreateConfig(GameMode.Soccar),
            CreateGamePacket(BallRadius)
        );

        Assert.IsNotNull(group);
        List<PolyLine3DT> bands = group
            .RenderMessages.Where(IsCyan)
            .Select(message => message.Variety.AsPolyLine3D())
            .ToList();

        Assert.HasCount(16, bands);
        Assert.AreEqual(byte.MaxValue, bands[0].Color.A);
        Assert.IsTrue(
            bands.Zip(bands.Skip(1)).All(pair => pair.First.Color.A >= pair.Second.Color.A),
            "the cyan bands do not fade in order"
        );
    }

    [TestMethod]
    public void MarkersUseHalfSecondOrangeAndOneSecondYellow()
    {
        var prediction = CreatePrediction(
            31,
            0.1f,
            index => new Vector3T
            {
                X = index,
                Y = 0.0f,
                Z = 200.0f,
            }
        );

        RenderGroupT? group = SimulationBallPrediction.Render(
            prediction,
            CreateConfig(GameMode.Soccar),
            CreateGamePacket(BallRadius)
        );

        Assert.IsNotNull(group);

        // The three orange crosses have three lines each. The three yellow
        // rings have one polyline each.
        Assert.AreEqual(9, group.RenderMessages.Count(IsOrange));
        Assert.AreEqual(3, group.RenderMessages.Count(IsYellow));
        Assert.AreEqual(0, group.RenderMessages.Count(IsGreen));
    }

    [TestMethod]
    [DataRow(GameMode.Soccar, true)]
    [DataRow(GameMode.Snowday, true)]
    [DataRow(GameMode.Heatseeker, true)]
    [DataRow(GameMode.Hoops, false)]
    [DataRow(GameMode.Dropshot, false)]
    [DataRow(GameMode.Rumble, false)]
    [DataRow(GameMode.Gridiron, false)]
    [DataRow(GameMode.Knockout, false)]
    public void GoalIndicatorFollowsArenaMode(GameMode gameMode, bool expected)
    {
        var prediction = CreatePrediction(
            31,
            0.1f,
            index =>
            {
                float progress = index / 30f;
                return new Vector3T
                {
                    X = 0.0f,
                    Y = 4800.0f + 600.0f * progress,
                    Z = 200.0f,
                };
            }
        );

        RenderGroupT? group = SimulationBallPrediction.Render(
            prediction,
            CreateConfig(gameMode),
            CreateGamePacket(BallRadius)
        );

        Assert.IsNotNull(group);
        Assert.AreEqual(expected ? 3 : 0, group.RenderMessages.Count(IsGreen));
    }

    [TestMethod]
    public void RenderCapsThePredictionAt1024Slices()
    {
        var prediction = CreatePrediction(
            2048,
            0.01f,
            index => new Vector3T
            {
                X = index,
                Y = 0.0f,
                Z = 200.0f,
            }
        );

        RenderGroupT? group = SimulationBallPrediction.Render(
            prediction,
            CreateConfig(GameMode.Soccar),
            CreateGamePacket(BallRadius)
        );

        Assert.IsNotNull(group);
        List<PolyLine3DT> bands = group
            .RenderMessages.Where(IsCyan)
            .Select(message => message.Variety.AsPolyLine3D())
            .ToList();

        Assert.HasCount(16, bands);
        Assert.AreEqual(1023.0f, bands.SelectMany(band => band.Points).Max(point => point.X));
    }

    [TestMethod]
    public void InvalidPredictionReturnsNoRenderGroup()
    {
        MatchConfigurationT config = CreateConfig(GameMode.Soccar);
        GamePacketT packet = CreateGamePacket(BallRadius);

        Assert.IsNull(SimulationBallPrediction.Render(null!, config, packet));
        Assert.IsNull(SimulationBallPrediction.Render(new BallPredictionT(), config, packet));
        Assert.IsNull(
            SimulationBallPrediction.Render(
                new BallPredictionT { Slices = [] },
                config,
                packet
            )
        );
        Assert.IsNull(
            SimulationBallPrediction.Render(
                new BallPredictionT { Slices = [null!] },
                config,
                packet
            )
        );
        Assert.IsNull(
            SimulationBallPrediction.Render(
                CreatePrediction(2, 0.1f, DefaultPosition),
                null!,
                packet
            )
        );
        Assert.IsNull(
            SimulationBallPrediction.Render(
                CreatePrediction(2, 0.1f, DefaultPosition),
                config,
                null!
            )
        );
    }

    [TestMethod]
    public void NonFiniteOrUnorderedSlicesReturnNoRenderGroup()
    {
        MatchConfigurationT config = CreateConfig(GameMode.Soccar);
        GamePacketT packet = CreateGamePacket(BallRadius);

        BallPredictionT notFinite = CreatePrediction(2, 0.1f, DefaultPosition);
        notFinite.Slices[1].Physics.Location.Y = float.NaN;
        Assert.IsNull(SimulationBallPrediction.Render(notFinite, config, packet));

        BallPredictionT unordered = CreatePrediction(2, 0.1f, DefaultPosition);
        unordered.Slices[0].GameSeconds = 1.0f;
        unordered.Slices[1].GameSeconds = 0.5f;
        Assert.IsNull(SimulationBallPrediction.Render(unordered, config, packet));
    }

    private static Vector3T DefaultPosition(int index) =>
        new()
        {
            X = index,
            Y = 0.0f,
            Z = 200.0f,
        };

    private static BallPredictionT CreatePrediction(
        int count,
        float step,
        Func<int, Vector3T> position
    )
    {
        var prediction = new BallPredictionT { Slices = new List<PredictionSliceT>(count) };

        for (int index = 0; index < count; index++)
        {
            prediction.Slices.Add(
                new PredictionSliceT
                {
                    GameSeconds = index * step,
                    Physics = new PhysicsT { Location = position(index) },
                }
            );
        }

        return prediction;
    }

    private static MatchConfigurationT CreateConfig(GameMode gameMode) =>
        new() { GameMode = gameMode };

    private static GamePacketT CreateGamePacket(float radius) =>
        new()
        {
            Balls =
            [
                new BallInfoT
                {
                    Shape = CollisionShapeUnion.FromSphereShape(
                        new SphereShapeT { Diameter = radius * 2.0f }
                    ),
                },
            ],
        };

    private static bool IsCyan(RenderMessageT message) =>
        IsColor(message, 0, byte.MaxValue, byte.MaxValue);

    private static bool IsOrange(RenderMessageT message) =>
        IsColor(message, byte.MaxValue, 128, 0);

    private static bool IsYellow(RenderMessageT message) =>
        IsColor(message, byte.MaxValue, byte.MaxValue, 0);

    private static bool IsGreen(RenderMessageT message) =>
        IsColor(message, 0, byte.MaxValue, 0);

    private static bool IsColor(RenderMessageT message, byte r, byte g, byte b)
    {
        ColorT? color = message.Variety.Type switch
        {
            RenderType.Line3D => message.Variety.AsLine3D()?.Color,
            RenderType.PolyLine3D => message.Variety.AsPolyLine3D()?.Color,
            _ => null,
        };

        return color is { } value && value.R == r && value.G == g && value.B == b;
    }
}
