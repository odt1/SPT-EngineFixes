using System;
using System.Runtime.CompilerServices;

namespace EngineFixes.Systems;

/// <summary>
/// Pure, Unity-free ordering, stencil-safety, and source-renderer policy for AreaLightBatchOpt.
///
/// Key invariants:
///   1. Normal AreaLights rely on AreaLightManager's stencil baseline (192): Pass 0 decrements
///      inside-volume pixels 192 -> 191, and Pass 1/2 shades where Stencil == 191 while restoring
///      191 -> 192 via Pass IncrSat.
///   2. AreaLights with ShadowRendererToDraw (Hidden/AdvancedLightShadowMesh) execute Pass 0 with
///      Stencil { Ref 128, Comp Always, Pass Replace } (and raw clip-space geometry that can cover
///      100% of the screen, e.g. Laboratory_Hangar's container_6m_green/red_new AreaLight (57)),
///      followed by AreaLight Pass 3..6 with Pass Keep, leaving stencil at 128/129 instead of 192.
///      Therefore all normal AreaLights must be drawn BEFORE any ShadowRendererToDraw AreaLight,
///      and a trailing ClearStencil(192) pass must be emitted whenever at least one
///      ShadowRendererToDraw light ran so subsequent TubeLight CommandBuffers also see 192.
///   3. Within each partition (and when restoring vanilla Camera.onPreCull delegates on toggle-OFF),
///      entries preserve ascending registration OrderSeq so swap-remove in the dense entry array
///      never scrambles m_Negative / m_Ambient draw order on unsigned R11G11B10 HDR targets.
/// </summary>
internal static class AreaLightBatchPolicy
{
    internal const float StencilBaselineValue = 192f;
    internal const string ClearStencilCommandBufferName = "ClearStencil For AreaLight";

    internal enum SourceRendererAction : byte
    {
        None = 0,
        Disable = 1,
        Restore = 2,
    }

    internal readonly struct VisibleLightItem
    {
        public readonly int EntryIndex;
        public readonly ulong OrderSeq;

        public VisibleLightItem(int entryIndex, ulong orderSeq)
        {
            EntryIndex = entryIndex;
            OrderSeq = orderSeq;
        }
    }

    /// <summary>
    /// Orders visible normal AreaLights before ShadowRendererToDraw AreaLights.
    /// When <paramref name="orderScrambled"/> is true (after swap-remove), insertion-sorts each
    /// partition by ascending registration <see cref="VisibleLightItem.OrderSeq"/>.
    /// Writes the final render order into <paramref name="outIndices"/> and returns total count.
    /// </summary>
    internal static int FinalizeVisibleOrder(
        VisibleLightItem[] normalItems,
        int normalCount,
        VisibleLightItem[] shadowRendererItems,
        int shadowRendererCount,
        bool orderScrambled,
        int[] outIndices)
    {
        if (orderScrambled)
        {
            if (normalCount > 1)
                InsertionSortByOrderSeq(normalItems, normalCount);
            if (shadowRendererCount > 1)
                InsertionSortByOrderSeq(shadowRendererItems, shadowRendererCount);
        }

        int pos = 0;
        for (int i = 0; i < normalCount; i++)
            outIndices[pos++] = normalItems[i].EntryIndex;

        for (int i = 0; i < shadowRendererCount; i++)
            outIndices[pos++] = shadowRendererItems[i].EntryIndex;

        return pos;
    }

    /// <summary>
    /// Builds the restore order for re-subscribing vanilla AreaLight.PreCull delegates:
    /// normal AreaLights first in ascending OrderSeq, followed by ShadowRendererToDraw AreaLights
    /// in ascending OrderSeq so live toggle-OFF never places a full-screen stencil-wiping light
    /// ahead of normal AreaLights.
    /// </summary>
    internal static int BuildRestoreOrder(
        VisibleLightItem[] normalItems,
        int normalCount,
        VisibleLightItem[] shadowRendererItems,
        int shadowRendererCount,
        int[] outIndices)
    {
        if (normalCount > 1)
            InsertionSortByOrderSeq(normalItems, normalCount);
        if (shadowRendererCount > 1)
            InsertionSortByOrderSeq(shadowRendererItems, shadowRendererCount);

        int pos = 0;
        for (int i = 0; i < normalCount; i++)
            outIndices[pos++] = normalItems[i].EntryIndex;

        for (int i = 0; i < shadowRendererCount; i++)
            outIndices[pos++] = shadowRendererItems[i].EntryIndex;

        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool NeedsTrailingStencilRestore(int shadowRendererCount) => shadowRendererCount > 0;

    /// <summary>
    /// NaN-safe float equality for steady-state CommandBuffer cache matching.
    /// Treats matching finite/infinite values as equal (+0 == -0) and treats NaN == NaN as equal
    /// so degenerate vanilla matrices (e.g. AreaLight.matrix4x4_3 row 2 = NaN on non-shadowed
    /// lights such as Labs Hangar AreaLight (57) and negative (172)) do not force 100% per-frame
    /// CommandBuffer rebuilds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool FloatEquals(float a, float b)
    {
        return a == b || (float.IsNaN(a) && float.IsNaN(b));
    }

    /// <summary>
    /// Returns the last index of vanilla AreaLightManager's "ClearStencil For AreaLight"
    /// CommandBuffer at CameraEvent.AfterImageEffectsOpaque, or -1 if absent.
    /// AreaLightBatchOpt inserts "AreaLights (Batched)" immediately after this anchor so it
    /// always executes after stencil clearing and before foreign AfterImageEffectsOpaque passes
    /// (such as TraceSix's GiGlassCamera) even when attached mid-raid.
    /// </summary>
    internal static int FindClearStencilAnchorIndex(string?[]? bufferNames)
    {
        if (bufferNames == null || bufferNames.Length == 0)
            return -1;

        int anchor = -1;
        for (int i = 0; i < bufferNames.Length; i++)
        {
            if (string.Equals(bufferNames[i], ClearStencilCommandBufferName, StringComparison.Ordinal))
                anchor = i;
        }
        return anchor;
    }

    /// <summary>
    /// Classifies whether an AreaLight will execute DrawRenderer(ShadowRendererToDraw, ShadowRendererMaterial).
    /// Before AreaLight.CalculateDefaultValues() runs (defaultsInitialized == false), bool_3 has not been
    /// populated yet, so live renderer + material presence determines classification.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsShadowRendererLight(
        bool defaultsInitialized,
        bool cachedShadowRendererFlag,
        bool rendererAlive,
        bool materialAlive)
    {
        return rendererAlive && materialAlive && (!defaultsInitialized || cachedShadowRendererFlag);
    }

    /// <summary>
    /// Tracks whether AreaLightBatchOpt disabled an AreaLight's m_SourceRenderer while its
    /// intensity was <= 0, and requests an immediate 0-frame restore as soon as intensity rises
    /// above 0 again (preventing a 31-frame stale-disabled window when intensity bounces
    /// >0 -> 0 -> >0 between LightSystemsOpt ticks without ever forcing an externally disabled
    /// renderer back on).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static SourceRendererAction EvaluateSourceRenderer(
        float intensity,
        bool lightActiveAndEnabled,
        bool rendererEnabled,
        ref bool disabledByBatch)
    {
        if (intensity <= 0f)
        {
            if (rendererEnabled)
            {
                disabledByBatch = true;
                return SourceRendererAction.Disable;
            }
            return SourceRendererAction.None;
        }

        if (disabledByBatch)
        {
            disabledByBatch = false;
            if (lightActiveAndEnabled && !rendererEnabled)
                return SourceRendererAction.Restore;
        }

        return SourceRendererAction.None;
    }

    internal static void InsertionSortByOrderSeq(VisibleLightItem[] items, int count)
    {
        for (int i = 1; i < count; i++)
        {
            VisibleLightItem key = items[i];
            int j = i - 1;
            while (j >= 0 && items[j].OrderSeq > key.OrderSeq)
            {
                items[j + 1] = items[j];
                j--;
            }
            items[j + 1] = key;
        }
    }
}
