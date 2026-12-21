using System;
using System.IO;
using System.Text.RegularExpressions;
using EngineFixes.Systems;

namespace EngineFixes.Tests;

internal static class AreaLightBatchTests
{
    private static void Assert(bool cond, string msg)
    {
        if (!cond)
            throw new Exception(msg);
    }

    /// <summary>
    /// Reproduces the exact Labs Hangar Issue #6 geometry/load order:
    /// level82 (Laboratory_Hangar) registers two ShadowRendererToDraw AreaLights at _entries[0..1]
    /// ahead of level114 (Laboratory_LIGHT)'s 28 normal Hangar AreaLights at _entries[2..29].
    /// Verifies that normal lights always execute BEFORE ShadowRendererToDraw lights and that a
    /// trailing ClearStencil(192) pass is requested iff at least one ShadowRendererToDraw light ran.
    /// </summary>
    public static void TestShadowRendererDeferredAndTrailingStencilRestore()
    {
        var normal = new AreaLightBatchPolicy.VisibleLightItem[4];
        var shadow = new AreaLightBatchPolicy.VisibleLightItem[4];
        var outIdx = new int[8];

        // Labs Hangar: container_6m_green (entry 0, seq 1) & container_6m_red_new (entry 1, seq 2)
        // followed by Hangar positive AreaLights (entries 2, 3, 4 with seq 3, 4, 5).
        shadow[0] = new AreaLightBatchPolicy.VisibleLightItem(0, 1);
        shadow[1] = new AreaLightBatchPolicy.VisibleLightItem(1, 2);
        normal[0] = new AreaLightBatchPolicy.VisibleLightItem(2, 3);
        normal[1] = new AreaLightBatchPolicy.VisibleLightItem(3, 4);
        normal[2] = new AreaLightBatchPolicy.VisibleLightItem(4, 5);

        int total = AreaLightBatchPolicy.FinalizeVisibleOrder(normal, 3, shadow, 2, orderScrambled: false, outIdx);
        Assert(total == 5, $"Expected 5 visible lights, got {total}");
        Assert(outIdx[0] == 2 && outIdx[1] == 3 && outIdx[2] == 4,
            $"Normal AreaLights must emit first in order [2,3,4], got [{outIdx[0]},{outIdx[1]},{outIdx[2]}]");
        Assert(outIdx[3] == 0 && outIdx[4] == 1,
            $"ShadowRendererToDraw lights must emit last [0,1], got [{outIdx[3]},{outIdx[4]}]");
        Assert(AreaLightBatchPolicy.NeedsTrailingStencilRestore(2),
            "Trailing ClearStencil(192) must be emitted whenever ShadowRendererToDraw lights ran");

        // When both containers are frustum-culled (shadowRendererCount == 0), no trailing clear is needed.
        int normalOnly = AreaLightBatchPolicy.FinalizeVisibleOrder(normal, 3, shadow, 0, orderScrambled: false, outIdx);
        Assert(normalOnly == 3, $"Expected 3 visible normal lights, got {normalOnly}");
        Assert(!AreaLightBatchPolicy.NeedsTrailingStencilRestore(0),
            "Trailing ClearStencil(192) must be skipped when no ShadowRendererToDraw light is visible");

        // Single ShadowRendererToDraw light with zero normal lights still requires trailing clear
        // so any subsequent TubeLight CommandBuffer sees Stencil == 192.
        int shadowOnly = AreaLightBatchPolicy.FinalizeVisibleOrder(normal, 0, shadow, 1, orderScrambled: false, outIdx);
        Assert(shadowOnly == 1 && outIdx[0] == 0, "Single ShadowRendererToDraw light should emit at slot 0");
        Assert(AreaLightBatchPolicy.NeedsTrailingStencilRestore(1),
            "ShadowRendererToDraw-only batch must still emit trailing ClearStencil(192) for subsequent TubeLights");

        Assert(AreaLightBatchPolicy.StencilBaselineValue == 192f,
            $"AreaLight stencil baseline must stay 192f (AreaLightManager.STENCIL_VALUE), got {AreaLightBatchPolicy.StencilBaselineValue}");

        // Uninitialized AreaLight (bool_4 == false, bool_3 == false) with live ShadowRendererToDraw
        // and ShadowRendererMaterial must still classify as a ShadowRenderer light so toggle-OFF
        // restore before first render never places it ahead of normal AreaLights.
        Assert(AreaLightBatchPolicy.IsShadowRendererLight(false, false, true, true),
            "Uninitialized light with live ShadowRenderer + Material must classify as ShadowRenderer");
        Assert(!AreaLightBatchPolicy.IsShadowRendererLight(false, false, false, true),
            "Uninitialized light with null ShadowRenderer must classify as normal");
        Assert(!AreaLightBatchPolicy.IsShadowRendererLight(true, false, true, true),
            "Initialized light with bool_3 == false must classify as normal");
        Assert(AreaLightBatchPolicy.IsShadowRendererLight(true, true, true, true),
            "Initialized light with bool_3 == true and live refs must classify as ShadowRenderer");
        Assert(!AreaLightBatchPolicy.IsShadowRendererLight(true, true, false, true),
            "Initialized light with destroyed ShadowRenderer must fall back to normal");
    }

    /// <summary>
    /// Verifies that after dense swap-remove scrambles _entries[] indices, OrderSeq sorting
    /// restores exact registration order within both normal and ShadowRendererToDraw partitions
    /// (preserving m_Negative / m_Ambient draw order on unsigned R11G11B10 targets) and that
    /// BuildRestoreOrder restores vanilla delegates forward-by-OrderSeq with ShadowRenderer last.
    /// </summary>
    public static void TestOrderSeqStabilityAfterSwapRemoveAndRestore()
    {
        var normal = new[]
        {
            new AreaLightBatchPolicy.VisibleLightItem(10, 500), // swapped from tail into low slot
            new AreaLightBatchPolicy.VisibleLightItem(11, 20),
            new AreaLightBatchPolicy.VisibleLightItem(12, 300),
            new AreaLightBatchPolicy.VisibleLightItem(13, 10),
        };
        var shadow = new[]
        {
            new AreaLightBatchPolicy.VisibleLightItem(2, 99),
            new AreaLightBatchPolicy.VisibleLightItem(1, 5),
        };
        var outIdx = new int[6];

        int total = AreaLightBatchPolicy.FinalizeVisibleOrder(normal, 4, shadow, 2, orderScrambled: true, outIdx);
        Assert(total == 6, $"Expected 6 lights, got {total}");
        Assert(outIdx[0] == 13 && outIdx[1] == 11 && outIdx[2] == 12 && outIdx[3] == 10,
            $"Scrambled normal lights must sort by OrderSeq [13,11,12,10], got [{outIdx[0]},{outIdx[1]},{outIdx[2]},{outIdx[3]}]");
        Assert(outIdx[4] == 1 && outIdx[5] == 2,
            $"Scrambled ShadowRenderer lights must sort by OrderSeq [1,2], got [{outIdx[4]},{outIdx[5]}]");

        // BuildRestoreOrder always sorts ascending OrderSeq even without orderScrambled flag,
        // placing normal lights ahead of ShadowRendererToDraw lights so live toggle-OFF never
        // places container_6m_green/red_new ahead of Laboratory_LIGHT Hangar AreaLights.
        var restoreNormal = new[]
        {
            new AreaLightBatchPolicy.VisibleLightItem(7, 42),
            new AreaLightBatchPolicy.VisibleLightItem(3, 12),
            new AreaLightBatchPolicy.VisibleLightItem(9, 25),
        };
        var restoreShadow = new[]
        {
            new AreaLightBatchPolicy.VisibleLightItem(1, 2),
            new AreaLightBatchPolicy.VisibleLightItem(0, 1),
        };
        var restoreOut = new int[5];
        int rc = AreaLightBatchPolicy.BuildRestoreOrder(restoreNormal, 3, restoreShadow, 2, restoreOut);
        Assert(rc == 5, $"Expected 5 restored lights, got {rc}");
        Assert(restoreOut[0] == 3 && restoreOut[1] == 9 && restoreOut[2] == 7,
            $"Restored normal lights must be ascending OrderSeq [3,9,7], got [{restoreOut[0]},{restoreOut[1]},{restoreOut[2]}]");
        Assert(restoreOut[3] == 0 && restoreOut[4] == 1,
            $"Restored ShadowRenderer lights must come last in ascending OrderSeq [0,1], got [{restoreOut[3]},{restoreOut[4]}]");
    }

    /// <summary>
    /// Verifies 0-frame m_SourceRenderer recovery when intensity bounces >0 -> 0 -> >0 between
    /// LightSystemsOpt ticks, while never overriding renderers disabled externally (e.g. PerfectCulling).
    /// </summary>
    public static void TestSourceRendererStateMachine()
    {
        bool disabledByBatch = false;

        // 1. Steady active light: no action.
        var a1 = AreaLightBatchPolicy.EvaluateSourceRenderer(1.5f, true, rendererEnabled: true, ref disabledByBatch);
        Assert(a1 == AreaLightBatchPolicy.SourceRendererAction.None && !disabledByBatch,
            "Active light with enabled renderer must be a no-op");

        // 2. Intensity drops to 0 while renderer is enabled -> batch disables it and records ownership.
        var a2 = AreaLightBatchPolicy.EvaluateSourceRenderer(0f, false, rendererEnabled: true, ref disabledByBatch);
        Assert(a2 == AreaLightBatchPolicy.SourceRendererAction.Disable && disabledByBatch,
            "Zero intensity with enabled renderer must disable and mark disabledByBatch");

        // 3. Stays at 0 with renderer already disabled -> no redundant disable, ownership stays true.
        var a3 = AreaLightBatchPolicy.EvaluateSourceRenderer(0f, false, rendererEnabled: false, ref disabledByBatch);
        Assert(a3 == AreaLightBatchPolicy.SourceRendererAction.None && disabledByBatch,
            "Staying at zero intensity must preserve disabledByBatch without extra disable");

        // 4. Intensity bounces back >0 before LightSystemsOpt ticks -> immediate 0-frame Restore!
        var a4 = AreaLightBatchPolicy.EvaluateSourceRenderer(1.5f, lightActiveAndEnabled: true, rendererEnabled: false, ref disabledByBatch);
        Assert(a4 == AreaLightBatchPolicy.SourceRendererAction.Restore && !disabledByBatch,
            "Returning intensity > 0 on batch-disabled renderer must immediately Restore and clear flag");

        // 5. If LightSystemsOpt already re-enabled the renderer before PreCull ran -> clear flag, no redundant icall.
        disabledByBatch = true;
        var a5 = AreaLightBatchPolicy.EvaluateSourceRenderer(1.5f, lightActiveAndEnabled: true, rendererEnabled: true, ref disabledByBatch);
        Assert(a5 == AreaLightBatchPolicy.SourceRendererAction.None && !disabledByBatch,
            "Already-enabled renderer must clear flag with no redundant Restore");

        // 6. Externally disabled renderer (e.g. PerfectCulling) stays untouched across 0 -> >0!
        disabledByBatch = false;
        var a6 = AreaLightBatchPolicy.EvaluateSourceRenderer(0f, false, rendererEnabled: false, ref disabledByBatch);
        Assert(a6 == AreaLightBatchPolicy.SourceRendererAction.None && !disabledByBatch,
            "Externally disabled renderer at zero intensity must not be claimed by batch");
        var a7 = AreaLightBatchPolicy.EvaluateSourceRenderer(1.5f, lightActiveAndEnabled: true, rendererEnabled: false, ref disabledByBatch);
        Assert(a7 == AreaLightBatchPolicy.SourceRendererAction.None && !disabledByBatch,
            "Externally disabled renderer must never be force-enabled when intensity rises");

        // 7. Inactive/disabled AreaLight with intensity > 0 clears ownership without enabling renderer.
        disabledByBatch = true;
        var a8 = AreaLightBatchPolicy.EvaluateSourceRenderer(1.5f, lightActiveAndEnabled: false, rendererEnabled: false, ref disabledByBatch);
        Assert(a8 == AreaLightBatchPolicy.SourceRendererAction.None && !disabledByBatch,
            "Inactive AreaLight must clear disabledByBatch without enabling m_SourceRenderer");
    }

    /// <summary>
    /// Verifies NaN-safe float cache equality so degenerate vanilla AreaLight matrices
    /// (such as Labs Hangar AreaLight (57) and negative (172), whose matrix4x4_3 row 2 is NaN)
    /// match steady-state cached CommandBuffers instead of rebuilding 100% of frames.
    /// </summary>
    public static void TestNanSafeCacheFloatEquality()
    {
        float posQuietNan = BitConverter.Int32BitsToSingle(0x7FC00000);
        float negQuietNan = BitConverter.Int32BitsToSingle(unchecked((int)0xFFC00001));

        Assert(AreaLightBatchPolicy.FloatEquals(1.25f, 1.25f), "Equal finite floats must match");
        Assert(!AreaLightBatchPolicy.FloatEquals(1.25f, 1.5f), "Different finite floats must not match");
        Assert(AreaLightBatchPolicy.FloatEquals(0f, -0f), "+0f and -0f must match");
        Assert(AreaLightBatchPolicy.FloatEquals(float.PositiveInfinity, float.PositiveInfinity), "+Inf == +Inf must match");
        Assert(!AreaLightBatchPolicy.FloatEquals(float.PositiveInfinity, float.NegativeInfinity), "+Inf != -Inf");
        Assert(AreaLightBatchPolicy.FloatEquals(float.NaN, float.NaN), "NaN == NaN must match for steady-state cache");
        Assert(AreaLightBatchPolicy.FloatEquals(posQuietNan, negQuietNan), "Distinct quiet NaN payloads must match");
        Assert(!AreaLightBatchPolicy.FloatEquals(float.NaN, 0f), "NaN must not match 0f");
        Assert(!AreaLightBatchPolicy.FloatEquals(0f, float.NaN), "0f must not match NaN");
        Assert(!AreaLightBatchPolicy.FloatEquals(float.NaN, float.PositiveInfinity), "NaN must not match +Inf");
    }

    /// <summary>
    /// Verifies ClearStencil anchor detection at CameraEvent.AfterImageEffectsOpaque so
    /// "AreaLights (Batched)" always inserts immediately after "ClearStencil For AreaLight"
    /// and ahead of foreign buffers such as TraceSix's GiGlassCamera.
    /// </summary>
    public static void TestClearStencilAnchorOrdering()
    {
        Assert(AreaLightBatchPolicy.FindClearStencilAnchorIndex(null) == -1, "null array -> -1");
        Assert(AreaLightBatchPolicy.FindClearStencilAnchorIndex(Array.Empty<string?>()) == -1, "empty array -> -1");

        Assert(AreaLightBatchPolicy.FindClearStencilAnchorIndex(new[]
        {
            "ClearStencil For AreaLight",
            "TraceSix Glass: The Picture Behind, Then The Glass",
        }) == 0, "anchor must be index 0 before TraceSix Glass");

        Assert(AreaLightBatchPolicy.FindClearStencilAnchorIndex(new[]
        {
            "Other",
            "ClearStencil For AreaLight",
            "TubeLight (1)",
            "TraceSix Glass: The Picture Behind, Then The Glass",
        }) == 1, "anchor must land right after ClearStencil before TubeLight and TraceSix Glass");

        Assert(AreaLightBatchPolicy.FindClearStencilAnchorIndex(new[]
        {
            "TraceSix Glass: The Picture Behind, Then The Glass",
        }) == -1, "missing ClearStencil returns -1 so batch inserts at index 0 before TraceSix Glass");

        Assert(AreaLightBatchPolicy.FindClearStencilAnchorIndex(new[]
        {
            "ClearStencil For AreaLight",
            "ClearStencil For AreaLight",
            "TraceSix Glass: The Picture Behind, Then The Glass",
        }) == 1, "duplicate ClearStencil anchors at last occurrence");
    }

    /// <summary>
    /// Source invariants guarding against regressions in AreaLightBatchOpt.cs:
    /// no reverse-order PreCull restoration, trailing ClearStencil(192) present, owned fallback
    /// ClearStencil assets disposed on CameraBatchState.Dispose, and zero static Unity refs.
    /// </summary>
    public static void TestAreaLightBatchOptSourceInvariants(string repoRoot)
    {
        string srcPath = Path.Combine(repoRoot, "Client", "Systems", "AreaLightBatchOpt.cs");
        Assert(File.Exists(srcPath), $"AreaLightBatchOpt.cs not found at {srcPath}");
        string src = File.ReadAllText(srcPath);

        Assert(src.Contains("AreaLightBatchPolicy.FinalizeVisibleOrder", StringComparison.Ordinal),
            "AreaLightBatchOpt must partition and order visible lights via AreaLightBatchPolicy.FinalizeVisibleOrder");
        Assert(src.Contains("AreaLightBatchPolicy.BuildRestoreOrder", StringComparison.Ordinal),
            "RestoreDetachedLightsAndPruneDead must use AreaLightBatchPolicy.BuildRestoreOrder (not reverse-index loop)");
        Assert(src.Contains("AreaLightBatchPolicy.IsShadowRendererLight", StringComparison.Ordinal),
            "RestoreDetachedLightsAndPruneDead must classify uninitialized (bool_4 == false) ShadowRendererToDraw lights");
        Assert(src.Contains("AreaLightBatchPolicy.NeedsTrailingStencilRestore", StringComparison.Ordinal),
            "AreaLightBatchOpt must check AreaLightBatchPolicy.NeedsTrailingStencilRestore");
        Assert(src.Contains("TryResolveClearStencil", StringComparison.Ordinal),
            "AreaLightBatchOpt must emit trailing ClearStencil(192) when ShadowRendererToDraw lights run");
        Assert(src.Contains("ReleaseClearStencilAssets", StringComparison.Ordinal),
            "CameraBatchState.Dispose must release any owned fallback ClearStencil Material/Mesh");
        Assert(src.Contains("CachedHasTrailingClearStencil", StringComparison.Ordinal),
            "Steady-state cache key must include trailing ClearStencil state");
        Assert(src.Contains("AreaLightBatchPolicy.FloatEquals", StringComparison.Ordinal),
            "MatrixEqualsFull and SnapshotMatches must use NaN-safe AreaLightBatchPolicy.FloatEquals");
        Assert(src.Contains("AttachBatchAfterClearStencil", StringComparison.Ordinal)
            && src.Contains("CmdBufPtrRef", StringComparison.Ordinal)
            && src.Contains("AreaLightBatchPolicy.FindClearStencilAnchorIndex", StringComparison.Ordinal)
            && src.Contains("ClearCameraBatchIfPresent", StringComparison.Ordinal)
            && !src.Contains("DetachCameraBatchIfPresent", StringComparison.Ordinal),
            "AreaLightBatchOpt must insert after ClearStencil For AreaLight using native m_Ptr identity and clear in place on 0 visible lights so foreign AfterImageEffectsOpaque buffers (TraceSix GiGlassCamera) never invert order");
        Assert(src.Contains("_inPreCull", StringComparison.Ordinal),
            "OnCameraPreCull must guard static scratch buffers against re-entrant Camera.onPreCull callbacks");
        Assert(!Regex.IsMatch(src, @"(?:private|internal|public)\s+static\s+(?:readonly\s+)?(?:Material|Mesh|Shader|Camera|AreaLightManager)\??\s+[A-Za-z_]"),
            "AreaLightBatchOpt must not hold static Unity object references (must live on CameraBatchState and dispose cleanly)");
    }
}
