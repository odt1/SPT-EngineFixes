using System;
using EngineFixes.Systems;

namespace EngineFixes.Tests;

internal static class ViewmodelBlendMathTests
{
    private const float Step = 0.02f;

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 1e-5f;

    internal static void TestViewmodelBlendAlphaClampedAndSafe()
    {
        // Mid-tick frame at 144 fps: fixed tick 10 ms ago.
        Check(Near(ViewmodelBlendMath.BlendAlpha(1.01f, 1.00f, Step), 0.5f), "half-way alpha");
        Check(ViewmodelBlendMath.BlendAlpha(1.0f, 1.0f, Step) == 0f, "frame exactly on a tick presents the previous tick");

        // Below 50 Hz a frame spans several ticks: time - fixedTime can exceed one step; never extrapolate.
        Check(ViewmodelBlendMath.BlendAlpha(1.2f, 1.0f, Step) == 1f, "20 fps frame clamps to 1");
        // Time slightly behind fixedTime (float rounding at a tick boundary) never goes negative.
        Check(ViewmodelBlendMath.BlendAlpha(0.99999f, 1.0f, Step) == 0f, "negative difference clamps to 0");

        // Invalid step or inputs fall back to the latest tick instead of producing NaN poses.
        Check(ViewmodelBlendMath.BlendAlpha(1.01f, 1.0f, 0f) == 1f, "zero step");
        Check(ViewmodelBlendMath.BlendAlpha(1.01f, 1.0f, -Step) == 1f, "negative step");
        Check(ViewmodelBlendMath.BlendAlpha(1.01f, 1.0f, float.NaN) == 1f, "NaN step");
        Check(ViewmodelBlendMath.BlendAlpha(1.01f, 1.0f, float.PositiveInfinity) == 1f, "infinite step");
        Check(ViewmodelBlendMath.BlendAlpha(1.01f, 1.0f, float.NegativeInfinity) == 1f, "negative infinite step");
        Check(ViewmodelBlendMath.BlendAlpha(float.NaN, 1.0f, Step) == 1f, "NaN time");
        Check(ViewmodelBlendMath.BlendAlpha(float.PositiveInfinity, 1.0f, Step) == 1f, "infinite time clamps");
        Check(ViewmodelBlendMath.BlendAlpha(float.NegativeInfinity, 1.0f, Step) == 0f, "negative infinite time clamps");
    }

    internal static void TestViewmodelBlendLerpEndpointsExact()
    {
        // Endpoints are bit-exact so an unblended frame never perturbs the simulated state.
        float a = 0.1f;
        float b = 0.7f;
        Check(ViewmodelBlendMath.Lerp(a, b, 0f) == a, "t=0 returns a");
        Check(ViewmodelBlendMath.Lerp(a, b, 1f) == b, "t=1 returns b exactly");
        Check(ViewmodelBlendMath.Lerp(a, b, 5f) == b, "t>1 clamps to b");
        Check(ViewmodelBlendMath.Lerp(a, b, -3f) == a, "t<0 clamps to a");
        Check(ViewmodelBlendMath.Lerp(a, b, float.NaN) == b, "NaN t presents the latest tick");
        Check(Near(ViewmodelBlendMath.Lerp(a, b, 0.25f), 0.25f), "quarter point");
        Check(ViewmodelBlendMath.Lerp(3f, 3f, 0.4f) == 3f, "equal endpoints are stable");
    }

    internal static void TestViewmodelBlendRestoreKeepsLaterWrites()
    {
        float cur = 2.5f;
        float blended = 1.75f;

        // Field untouched since the swap: restores exactly the simulated state.
        Check(ViewmodelBlendMath.Restore(cur, blended, blended) == cur, "untouched field restores to cur");

        // A write made during Apply* (or by another hook between swap and restore) survives as a delta on top of liveBeforeSwap.
        Check(Near(ViewmodelBlendMath.Restore(cur, blended + 0.5f, blended), cur + 0.5f), "later delta is preserved");
        Check(Near(ViewmodelBlendMath.Restore(cur, blended - 0.25f, blended), cur - 0.25f), "negative delta is preserved");

        // Slot that was never written (a throw partway): Blended was seeded from LiveBeforeSwap, so it restores cleanly.
        float live = 9f;
        Check(ViewmodelBlendMath.Restore(live, live, live) == live, "unwritten slot restores to live");
    }

    internal static void TestViewmodelBlendHistoryNeedsTwoTicksAndResets()
    {
        int history = ViewmodelBlendMath.NoHistory;
        Check(!ViewmodelBlendMath.CanBlend(history), "no blend without snapshots");

        // Seed after a reset (teleport, weapon swap, first person left) gives one snapshot: still nothing to blend towards.
        history = ViewmodelBlendMath.SeededHistory;
        Check(!ViewmodelBlendMath.CanBlend(history), "no blend with only the seed");

        // A frame that ran no tick (above 50 fps right after a reset) stays unblended; the first tick enables blending.
        history = ViewmodelBlendMath.AdvanceHistory(history);
        Check(ViewmodelBlendMath.CanBlend(history), "blend after the first tick since reset");

        // Several ticks in one frame (below 50 fps) saturate.
        for (int i = 0; i < 5; i++)
            history = ViewmodelBlendMath.AdvanceHistory(history);
        Check(history == ViewmodelBlendMath.ReadyHistory, "history saturates");

        // Teleport/discontinuity: caller restarts the history, so the next frame is unblended again.
        history = ViewmodelBlendMath.NoHistory;
        Check(!ViewmodelBlendMath.CanBlend(history), "teleport reset blocks blending until reseed plus one tick");
        history = ViewmodelBlendMath.AdvanceHistory(ViewmodelBlendMath.SeededHistory);
        Check(ViewmodelBlendMath.CanBlend(history), "blend resumes after reseed plus one tick");
    }

    internal static void TestViewmodelBlendRestartsHistoryOnStepOrIdentityChange()
    {
        Check(!ViewmodelBlendMath.RestartsHistory(false, Step, Step), "steady state does not restart");
        Check(ViewmodelBlendMath.RestartsHistory(true, Step, Step), "identity change restarts");
        Check(ViewmodelBlendMath.RestartsHistory(false, 1f / 60f, Step), "fixed step change restarts");
        Check(ViewmodelBlendMath.RestartsHistory(false, Step, 0f), "first frame after clear (tracked step 0) restarts");

        // A persistently invalid step must not restart the history every frame (that would permanently disable blending).
        Check(!ViewmodelBlendMath.StepChanged(float.NaN, float.NaN), "NaN equals NaN");
        Check(ViewmodelBlendMath.StepChanged(float.NaN, Step), "NaN vs valid step restarts");
    }
}
