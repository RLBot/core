using System;
using System.Collections.Generic;
using RLBot.Flat;

namespace RLBotCS.Server;

/// <summary>Builds the viewer render group for a ball prediction.</summary>
internal static class SimulationBallPrediction
{
    /// <summary>The retained render group id for the prediction.</summary>
    public const int GroupId = -1;
    internal const int MaxSlices = 1024;
    private const int FadeBands = 16;
    private const int MaxMarkers = 64;
    private const int RingSegments = 12;
    private const float MinAlpha = 0.15f;
    private const float MarkerInterval = 0.5f;
    private const float Epsilon = 1.0e-4f;
    private const float GoalBaseY = 5124.25f;
    private const float GoalHalfWidth = 892.755f;
    private const float GoalHeight = 642.775f;
    private const float SoccarRadius = 91.24999f;
    private const float SnowdayRadius = 114.25f;
    private const float CrossHalf = 12.0f;
    private const float YellowRing = 18.0f;

    /// <summary>Builds one render group. Returns null for invalid input.</summary>
    public static RenderGroupT? Render(BallPredictionT p, MatchConfigurationT c, GamePacketT g)
    {
        if (p?.Slices is not { } slices || c is null || g is null)
            return null;
        int count = Math.Min(slices.Count, MaxSlices);
        if (count == 0)
            return null;
        float previous = float.NegativeInfinity;
        for (int index = 0; index < count; index++)
        {
            if (slices[index]?.Physics?.Location is not { } position || !Finite(position))
                return null;
            float time = slices[index].GameSeconds;
            if (!float.IsFinite(time) || time < previous)
                return null;
            previous = time;
        }
        var messages = new List<RenderMessageT>();
        if (count == 1)
            AddCross(messages, slices[0].Physics.Location, C(0, 255, 255));
        else
        {
            AddBands(messages, slices, count);
            AddMarkers(messages, slices, count);
            if (GoalCrossing(slices, count, c.GameMode, g) is { } goal)
                AddCross(messages, goal, C(0, 255, 0));
        }
        return new RenderGroupT { Id = GroupId, RenderMessages = messages };
    }

    private static void AddBands(List<RenderMessageT> m, List<PredictionSliceT> s, int n)
    {
        int segments = n - 1;
        int bands = Math.Min(segments, FadeBands);
        for (int band = 0; band < bands; band++)
        {
            int first = band * segments / bands;
            int after = (band + 1) * segments / bands;
            float alpha = Math.Clamp(
                1.0f - (1.0f - MinAlpha) * (first / (float)segments),
                MinAlpha,
                1.0f
            );
            var points = new List<Vector3T>(after - first + 1);
            for (int index = first; index <= after; index++)
                points.Add(s[index].Physics.Location);
            AddPoly(m, points, C(0, 255, 255, Alpha(alpha)));
        }
    }

    private static void AddMarkers(List<RenderMessageT> m, List<PredictionSliceT> s, int n)
    {
        float start = s[0].GameSeconds;
        float span = MathF.Max(s[n - 1].GameSeconds - start, 0.0f);
        int limit = (int)MathF.Min(MathF.Floor(span / MarkerInterval), MaxMarkers);
        int segment = 1;
        for (int marker = 1; marker <= limit; marker++)
        {
            float offset = marker * MarkerInterval;
            while (segment < n && s[segment].GameSeconds - start < offset - Epsilon)
                segment++;
            if (segment == n)
                break;
            float a = s[segment - 1].GameSeconds - start;
            float b = s[segment].GameSeconds - start;
            if (!float.IsFinite(a) || !float.IsFinite(b))
                continue;
            Vector3T position = LerpPoint(
                s[segment - 1].Physics.Location,
                s[segment].Physics.Location,
                a,
                b,
                offset
            );
            if (marker % 2 == 0)
                AddPoly(m, Ring(position, YellowRing), C(255, 255, 0));
            else
                AddCross(m, position, C(255, 128, 0));
        }
    }

    private static Vector3T? GoalCrossing(
        List<PredictionSliceT> s,
        int n,
        GameMode m,
        GamePacketT p
    )
    {
        if (m is not (GameMode.Soccar or GameMode.Snowday or GameMode.Heatseeker))
            return null;
        float radius = BallRadius(p, m);
        float threshold = GoalBaseY + radius;
        float halfWidth = GoalHalfWidth - radius;
        float high = GoalHeight - radius;
        if (!float.IsFinite(radius) || radius <= 0.0f || halfWidth <= 0.0f || high <= radius)
            return null;
        for (int index = 1; index < n; index++)
        {
            Vector3T a = s[index - 1].Physics.Location;
            Vector3T b = s[index].Physics.Location;
            for (int side = 1; side >= -1; side -= 2)
            {
                float plane = side * threshold;
                if (!((a.Y < plane && b.Y >= plane) || (a.Y > plane && b.Y <= plane)))
                    continue;
                Vector3T goal = LerpPoint(a, b, a.Y, b.Y, plane);
                if (MathF.Abs(goal.X) <= halfWidth && goal.Z >= radius && goal.Z <= high)
                    return goal;
            }
        }
        return null;
    }

    private static float BallRadius(GamePacketT p, GameMode m)
    {
        float r =
            p.Balls is { Count: > 0 } b && b[0]?.Shape?.AsSphereShape() is { } s
                ? s.Diameter / 2.0f
                : 0.0f;
        return float.IsFinite(r) && r > 0.0f ? r
            : m == GameMode.Snowday ? SnowdayRadius
            : SoccarRadius;
    }

    private static List<Vector3T> Ring(Vector3T center, float radius)
    {
        var points = new List<Vector3T>(RingSegments + 1);
        for (int index = 0; index <= RingSegments; index++)
        {
            float angle = MathF.Tau * index / RingSegments;
            float x = center.X + radius * MathF.Cos(angle);
            float y = center.Y + radius * MathF.Sin(angle);
            points.Add(V(x, y, center.Z));
        }
        return points;
    }

    private static void AddCross(List<RenderMessageT> m, Vector3T p, ColorT c)
    {
        AddLine(m, V(p.X - CrossHalf, p.Y, p.Z), V(p.X + CrossHalf, p.Y, p.Z), c);
        AddLine(m, V(p.X, p.Y - CrossHalf, p.Z), V(p.X, p.Y + CrossHalf, p.Z), c);
        AddLine(m, V(p.X, p.Y, p.Z - CrossHalf), V(p.X, p.Y, p.Z + CrossHalf), c);
    }

    private static void AddLine(List<RenderMessageT> m, Vector3T a, Vector3T b, ColorT c)
    {
        var line = new Line3DT();
        line.Start = new() { World = a };
        line.End = new() { World = b };
        line.Color = c;
        m.Add(new() { Variety = RenderTypeUnion.FromLine3D(line) });
    }

    private static void AddPoly(List<RenderMessageT> m, List<Vector3T> points, ColorT c)
    {
        var poly = new PolyLine3DT { Points = points };
        poly.Color = c;
        m.Add(new() { Variety = RenderTypeUnion.FromPolyLine3D(poly) });
    }

    private static Vector3T LerpPoint(Vector3T a, Vector3T b, float t0, float t1, float t)
    {
        float span = t1 - t0;
        float factor =
            MathF.Abs(span) > Epsilon ? Math.Clamp((t - t0) / span, 0.0f, 1.0f) : 0.0f;
        return V(
            a.X + (b.X - a.X) * factor,
            a.Y + (b.Y - a.Y) * factor,
            a.Z + (b.Z - a.Z) * factor
        );
    }

    private static bool Finite(Vector3T p) =>
        float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

    private static Vector3T V(float x, float y, float z)
    {
        var v = new Vector3T { X = x, Y = y };
        v.Z = z;
        return v;
    }

    private static ColorT C(byte r, byte g, byte b, byte a = 255)
    {
        var c = new ColorT { R = r, G = g };
        c.B = b;
        c.A = a;
        return c;
    }

    private static byte Alpha(float alpha) =>
        (byte)Math.Clamp((int)MathF.Round(alpha * 255), 0, 255);
}
