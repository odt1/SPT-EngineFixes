using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure C# capsule/segment geometry for the PhysicsGateOpt tripwire walk-in detector (no UnityEngine
/// types: System.Numerics.Vectors is not shipped with the game). Compiled into both EngineFixes.Client
/// (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public static class TripwireMath
{
    /// <summary>
    /// A capsule counts as having left a wire only once it is this much (meters) further than touching,
    /// so standing on the wire does not roll the bot ignore chance again.
    /// </summary>
    public const float ExitHysteresis = 0.01f;

    /// <summary>Moves above this distance between two frames are teleports and are not swept.</summary>
    public const float MaxSweepDistance = 25f;

    public const int MaxSweepSteps = 16;

    private const float SegmentEpsilon = 1e-8f;
    private const float ParallelEpsilon = 1e-7f;

    public enum ContactTransition : byte
    {
        Unchanged = 0,
        Entered = 1,
        Left = 2,
    }

    public readonly struct Point
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public Point(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Point operator +(Point a, Point b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

        public static Point operator -(Point a, Point b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static Point operator *(Point a, float s) => new(a.X * s, a.Y * s, a.Z * s);

        public float Dot(Point other) => X * other.X + Y * other.Y + Z * other.Z;

        public float SqrMagnitude => X * X + Y * Y + Z * Z;
    }

    public static Point Midpoint(Point a, Point b) => (a + b) * 0.5f;

    public static Point Lerp(Point a, Point b, float t) => a + (b - a) * t;

    public static float DistanceSquared(Point a, Point b) => (a - b).SqrMagnitude;

    /// <summary>
    /// Radius of the bounding sphere around the midpoint of a capsule segment.
    /// </summary>
    public static float Reach(Point a, Point b, float radius) => (float)Math.Sqrt((b - a).SqrMagnitude) * 0.5f + radius;

    /// <summary>
    /// Half length of the capsule axis segment and its scaled radius, as Unity scales them: the radius by the
    /// larger of the two non-axis scales, the height (both end caps included) by the axis scale. Never negative:
    /// a capsule shorter than its diameter degenerates to a sphere.
    /// </summary>
    public static float CapsuleHalfSegment(float radius, float height, float axisScale, float crossScale, out float scaledRadius)
    {
        scaledRadius = radius * Math.Abs(crossScale);
        return Math.Max(0f, height * Math.Abs(axisScale) * 0.5f - scaledRadius);
    }

    /// <summary>
    /// Bounding-sphere reach for the broad phase between a wire and a player capsule, widened by the exit margin
    /// and by how far the capsule moved since the previous frame.
    /// </summary>
    public static float BroadPhaseReach(float wireReach, float slotReach, float moved) =>
        wireReach + slotReach + ExitHysteresis + moved;

    /// <summary>
    /// Measures the capsule move between two frames and the number of intermediate poses to test. Returns false for
    /// teleports (further than <see cref="MaxSweepDistance"/>, or non-finite), which are never swept. Moves not
    /// larger than the capsule radius need no intermediate pose (<paramref name="steps"/> = 1).
    /// </summary>
    public static bool TryMeasureMove(Point prevA, Point prevB, Point a, Point b, float radius, out float moved, out int steps)
    {
        float movedSquared = Math.Max((a - prevA).SqrMagnitude, (b - prevB).SqrMagnitude);
        moved = (float)Math.Sqrt(movedSquared);
        steps = 1;
        if (float.IsNaN(moved) || moved > MaxSweepDistance)
        {
            moved = 0f;
            return false;
        }

        if (moved > radius && radius > 0f)
            steps = Math.Min(MaxSweepSteps, (int)Math.Ceiling(moved / radius));
        return true;
    }

    /// <summary>
    /// Enter/exit edge for one wire and one capsule. <paramref name="limit"/> is the sum of both radii. A capsule
    /// that is inside only leaves once it is farther than touching by <see cref="ExitHysteresis"/>; one that is
    /// outside enters when the segments touch.
    /// </summary>
    public static ContactTransition Transition(bool wasInside, float distanceSquared, float limit)
    {
        if (wasInside)
        {
            float exit = limit + ExitHysteresis;
            return distanceSquared > exit * exit ? ContactTransition.Left : ContactTransition.Unchanged;
        }

        return distanceSquared <= limit * limit ? ContactTransition.Entered : ContactTransition.Unchanged;
    }

    /// <summary>
    /// Tests the intermediate capsule poses between last frame (prev) and this frame (the endpoints themselves are
    /// tested by the caller) against the wire, so a fast mover cannot skip a thin wire.
    /// </summary>
    public static bool SweepHits(Point wireA, Point wireB, Point prevA, Point prevB, Point a, Point b, int steps, float limit)
    {
        float limitSquared = limit * limit;
        for (int k = 1; k < steps; k++)
        {
            float t = (float)k / steps;
            if (SegmentDistanceSquared(wireA, wireB, Lerp(prevA, a, t), Lerp(prevB, b, t)) <= limitSquared)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Squared distance between segments p1-q1 and p2-q2 (closest points of two segments,
    /// Ericson, Real-Time Collision Detection 5.1.9). Degenerate segments act as points.
    /// </summary>
    public static float SegmentDistanceSquared(Point p1, Point q1, Point p2, Point q2)
    {
        Point d1 = q1 - p1;
        Point d2 = q2 - p2;
        Point r = p1 - p2;
        float a = d1.Dot(d1);
        float e = d2.Dot(d2);
        float f = d2.Dot(r);
        float s;
        float t;

        if (a <= SegmentEpsilon && e <= SegmentEpsilon)
            return r.SqrMagnitude;

        if (a <= SegmentEpsilon)
        {
            s = 0f;
            t = Clamp01(f / e);
        }
        else
        {
            float c = d1.Dot(r);
            if (e <= SegmentEpsilon)
            {
                t = 0f;
                s = Clamp01(-c / a);
            }
            else
            {
                float b = d1.Dot(d2);
                float denominator = a * e - b * b;
                s = denominator > ParallelEpsilon * a * e ? Clamp01((b * f - c * e) / denominator) : 0f;
                t = (b * s + f) / e;
                if (t < 0f)
                {
                    t = 0f;
                    s = Clamp01(-c / a);
                }
                else if (t > 1f)
                {
                    t = 1f;
                    s = Clamp01((b - c) / a);
                }
            }
        }

        return DistanceSquared(p1 + d1 * s, p2 + d2 * t);
    }

    private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
}
