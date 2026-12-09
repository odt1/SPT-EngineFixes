using System;
using EngineFixes.Systems;

namespace EngineFixes.Tests;

internal static class TripwireMathTests
{
    private static TripwireMath.Point P(float x, float y, float z) => new(x, y, z);

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException("ASSERT FAILED: " + message);
    }

    private static void CheckNear(float expected, float actual, string message)
    {
        if (Math.Abs(expected - actual) > 1e-4f)
            throw new InvalidOperationException($"ASSERT FAILED: {message} (expected {expected}, got {actual})");
    }

    private static void CheckSegments(string name, float expected, TripwireMath.Point p1, TripwireMath.Point q1, TripwireMath.Point p2, TripwireMath.Point q2)
    {
        CheckNear(expected, TripwireMath.SegmentDistanceSquared(p1, q1, p2, q2), name);
        // The distance is symmetric in both the segment order and each segment's direction.
        CheckNear(expected, TripwireMath.SegmentDistanceSquared(p2, q2, p1, q1), name + " (swapped)");
        CheckNear(expected, TripwireMath.SegmentDistanceSquared(q1, p1, q2, p2), name + " (reversed)");
    }

    internal static void TestTripwireSegmentDistance()
    {
        CheckSegments("parallel", 1f, P(0, 0, 0), P(1, 0, 0), P(0, 1, 0), P(1, 1, 0));
        CheckSegments("antiparallel", 1f, P(0, 0, 0), P(1, 0, 0), P(1, 1, 0), P(0, 1, 0));
        CheckSegments("parallel, shifted past the end", 2f, P(0, 0, 0), P(1, 0, 0), P(2, 1, 0), P(3, 1, 0));
        CheckSegments("skew crossing", 1f, P(-1, 0, 0), P(1, 0, 0), P(0, -1, 1), P(0, 1, 1));
        CheckSegments("intersecting", 0f, P(-1, 0, 0), P(1, 0, 0), P(0, -1, 0), P(0, 1, 0));
        CheckSegments("closest points are endpoints", 4f, P(0, 0, 0), P(1, 0, 0), P(3, 0, 0), P(3, 1, 0));

        // A zero-length segment behaves as a point on either side; both degenerate is point to point.
        CheckSegments("point to point", 25f, P(0, 0, 0), P(0, 0, 0), P(3, 4, 0), P(3, 4, 0));
        CheckSegments("point to segment", 4f, P(0, 2, 0), P(0, 2, 0), P(-1, 0, 0), P(1, 0, 0));
        CheckSegments("point beyond the segment end", 2f, P(3, 1, 0), P(3, 1, 0), P(-1, 0, 0), P(2, 0, 0));
    }

    internal static void TestTripwireEnterExitHysteresis()
    {
        const float limit = 0.33f;
        float Squared(float distance) => distance * distance;

        // Touching counts as an enter, a hair outside does not.
        Check(TripwireMath.Transition(false, Squared(limit), limit) == TripwireMath.ContactTransition.Entered, "touching enters");
        Check(TripwireMath.Transition(false, Squared(limit + 0.001f), limit) == TripwireMath.ContactTransition.Unchanged, "just outside does not enter");

        // Inside, a capsule only leaves once it is farther than touching by the exit margin.
        Check(TripwireMath.Transition(true, Squared(limit + TripwireMath.ExitHysteresis * 0.5f), limit) == TripwireMath.ContactTransition.Unchanged,
            "inside the hysteresis band stays inside");
        Check(TripwireMath.Transition(true, Squared(limit + TripwireMath.ExitHysteresis * 2f), limit) == TripwireMath.ContactTransition.Left,
            "beyond the hysteresis band leaves");

        // Standing on the wire and jittering across the touch distance must produce one enter, not one per jitter.
        float[] distances = { 1.0f, 0.32f, 0.335f, 0.32f, 0.338f, 0.331f, 0.345f, 0.5f, 0.32f, 0.335f };
        bool inside = false;
        int enters = 0;
        int leaves = 0;
        foreach (float distance in distances)
        {
            switch (TripwireMath.Transition(inside, Squared(distance), limit))
            {
                case TripwireMath.ContactTransition.Entered:
                    inside = true;
                    enters++;
                    break;
                case TripwireMath.ContactTransition.Left:
                    inside = false;
                    leaves++;
                    break;
            }
        }

        Check(enters == 2 && leaves == 1 && inside, $"jitter produced enters={enters} leaves={leaves} inside={inside}");
    }

    internal static void TestTripwireSweepCatchesFastCrossing()
    {
        // A 6 cm-wide wire along X at the origin; an upright player capsule (radius 0.3) crosses it between two frames.
        TripwireMath.Point wireA = P(-1, 0, 0);
        TripwireMath.Point wireB = P(1, 0, 0);
        const float wireRadius = 0.05f;
        const float playerRadius = 0.3f;
        const float limit = wireRadius + playerRadius;

        TripwireMath.Point prevA = P(0, 0.3f, -1.5f);
        TripwireMath.Point prevB = P(0, 1.5f, -1.5f);
        TripwireMath.Point a = P(0, 0.3f, 1.5f);
        TripwireMath.Point b = P(0, 1.5f, 1.5f);

        float endDistance = TripwireMath.SegmentDistanceSquared(wireA, wireB, a, b);
        float prevDistance = TripwireMath.SegmentDistanceSquared(wireA, wireB, prevA, prevB);
        Check(endDistance > limit * limit && prevDistance > limit * limit, "neither frame overlaps the wire");

        Check(TripwireMath.TryMeasureMove(prevA, prevB, a, b, playerRadius, out float moved, out int steps), "a 3 m move is swept");
        CheckNear(3f, moved, "moved distance");
        Check(steps >= 10, $"3 m at radius 0.3 needs at least 10 steps, got {steps}");
        Check(TripwireMath.SweepHits(wireA, wireB, prevA, prevB, a, b, steps, limit), "the sweep catches the crossing");
        Check(!TripwireMath.SweepHits(wireA, wireB, prevA, prevB, a, b, 1, limit), "without intermediate poses the crossing is missed");

        // The broad phase must not exclude a mover the sweep would catch.
        float wireReach = TripwireMath.Reach(wireA, wireB, wireRadius);
        float slotReach = TripwireMath.Reach(a, b, playerRadius);
        float reach = TripwireMath.BroadPhaseReach(wireReach, slotReach, moved);
        float midDistance = TripwireMath.DistanceSquared(TripwireMath.Midpoint(wireA, wireB), TripwireMath.Midpoint(a, b));
        Check(midDistance <= reach * reach, "broad phase keeps the fast mover");

        // A move that stays within the capsule radius needs no intermediate pose.
        TripwireMath.Point slowA = P(0, 0.3f, -1.4f);
        TripwireMath.Point slowB = P(0, 1.5f, -1.4f);
        Check(TripwireMath.TryMeasureMove(prevA, prevB, slowA, slowB, playerRadius, out float slowMoved, out int slowSteps), "small move is measured");
        Check(slowSteps == 1, $"slow move ({slowMoved} m) needs one step, got {slowSteps}");
    }

    internal static void TestTripwireTeleportNotSwept()
    {
        const float radius = 0.3f;
        TripwireMath.Point prevA = P(0, 0.3f, 0);
        TripwireMath.Point prevB = P(0, 1.5f, 0);

        // Exactly at the cutoff is still a move; the step count is capped for very long moves.
        Check(TripwireMath.TryMeasureMove(prevA, prevB, P(0, 0.3f, TripwireMath.MaxSweepDistance), P(0, 1.5f, TripwireMath.MaxSweepDistance), radius, out float moved, out int steps),
            "a 25 m move is still swept");
        CheckNear(TripwireMath.MaxSweepDistance, moved, "moved at the cutoff");
        Check(steps == TripwireMath.MaxSweepSteps, $"steps capped at {TripwireMath.MaxSweepSteps}, got {steps}");

        // Beyond the cutoff it is a teleport: not swept, and no stale move distance widens the broad phase.
        Check(!TripwireMath.TryMeasureMove(prevA, prevB, P(0, 0.3f, 30f), P(0, 1.5f, 30f), radius, out moved, out steps), "a 30 m move is a teleport");
        Check(moved == 0f && steps == 1, "teleport leaves no sweep data");

        // The larger of the two endpoint moves decides (a capsule that rotates around one end).
        Check(!TripwireMath.TryMeasureMove(prevA, prevB, P(0, 0.3f, 0), P(0, 1.5f, 40f), radius, out _, out _), "only the far end moved: still a teleport");

        // Non-finite poses never sweep.
        Check(!TripwireMath.TryMeasureMove(prevA, prevB, P(float.NaN, 0, 0), P(0, 1.5f, 0), radius, out _, out _), "NaN pose is not swept");
        Check(!TripwireMath.TryMeasureMove(prevA, prevB, P(float.PositiveInfinity, 0, 0), P(0, 1.5f, 0), radius, out _, out _), "infinite pose is not swept");
    }

    internal static void TestTripwireCapsuleScaling()
    {
        // Radius scales with the larger cross scale, height (caps included) with the axis scale.
        float half = TripwireMath.CapsuleHalfSegment(0.5f, 4f, 2f, 3f, out float radius);
        CheckNear(1.5f, radius, "scaled radius");
        CheckNear(4f * 2f * 0.5f - 1.5f, half, "scaled half segment");

        // Mirrored scales act as their absolute value.
        half = TripwireMath.CapsuleHalfSegment(0.5f, 4f, -2f, -2f, out radius);
        CheckNear(1f, radius, "mirrored radius");
        CheckNear(3f, half, "mirrored half segment");

        // A capsule shorter than its diameter degenerates to a sphere: zero-length segment, never negative.
        half = TripwireMath.CapsuleHalfSegment(0.5f, 0.5f, 1f, 1f, out radius);
        CheckNear(0.5f, radius, "degenerate radius");
        Check(half == 0f, $"degenerate capsule has half segment 0, got {half}");

        // The degenerate capsule still takes part in distance tests as a point.
        TripwireMath.Point center = P(0, 1, 0);
        CheckNear(1f, TripwireMath.SegmentDistanceSquared(center, center, P(1, 1, 0), P(1, 1, 0)), "sphere-capsule distance");
        CheckNear(1.5f, TripwireMath.Reach(P(0, 0, 0), P(0, 2, 0), 0.5f), "reach of a capsule");
        CheckNear(0.5f, TripwireMath.Reach(center, center, 0.5f), "reach of a degenerate capsule");
    }
}
