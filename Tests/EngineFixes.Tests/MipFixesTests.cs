using System;
using EngineFixes.Systems;

namespace EngineFixes.Tests;

/// <summary>
/// Offline coverage for the FTLS-migrated MipStreaming behaviour: texture quality as a global mipmap limit
/// (no double quality reduction), pin targets under a mipmap limit, and the decal texture-array resync decisions.
/// </summary>
internal static class MipFixesTests
{
    // EFT texture quality values: Low = 0, Medium = 1, High = 2.
    private const int Low = 0;
    private const int Medium = 1;
    private const int High = 2;

    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    private static void AssertNear(float expected, float actual, string message)
    {
        Assert(Math.Abs(expected - actual) < 1e-4f, $"{message} (expected {expected}, got {actual})");
    }

    internal static void TestStreamingBiasKeepsQualityTerm()
    {
        // The quality term is part of the camera bias in every mode: requestedMipmapLevel is absolute and the
        // global mipmap limit is only a floor, so dropping the term would sharpen streamed textures.
        AssertNear(0f, MipStreamingMath.ComputeCameraStreamingBias(High, false, false, 1f, 0f), "High");
        AssertNear(1f, MipStreamingMath.ComputeCameraStreamingBias(Medium, false, false, 1f, 0f), "Medium");
        AssertNear(2f, MipStreamingMath.ComputeCameraStreamingBias(Low, false, false, 1f, 0f), "Low");
        AssertNear(1f, MipStreamingMath.ComputeCameraStreamingBias(High, true, false, 1f, 0f), "High + SD");
        AssertNear(2f, MipStreamingMath.ComputeCameraStreamingBias(Medium, true, false, 1f, 0f), "Medium + SD");
        AssertNear(2f, MipStreamingMath.ComputeCameraStreamingBias(Low, true, false, 1f, 0f), "Low + SD clamps to 2");

        float upscaler = MipStreamingMath.ComputeUpscalerMipBias(true, 0.5f);
        Assert(upscaler < 0f, "upscaler bias is negative for a 50% render scale");
        AssertNear(upscaler + 2f + 0.5f, MipStreamingMath.ComputeCameraStreamingBias(Low, false, true, 0.5f, 0.5f), "quality + upscaler + offset");
        AssertNear(3f, MipStreamingMath.ComputeCameraStreamingBias(High, false, false, 1f, 99f), "offset clamps high");
        AssertNear(-2f, MipStreamingMath.ComputeCameraStreamingBias(High, false, false, 1f, -99f), "offset clamps low");

        // GPU-driven floor keeps the quality term; at Low the floor reaches the reduction ceiling and clears.
        const int mipCount = 11;
        int mediumFloor = MipStreamingMath.ComputeGpuDrivenTargetMip(
            Medium, false, 1f, MipStreamingMath.GpuDrivenFullDetailDistM, MipStreamingMath.GpuDrivenHalfDetailDistM,
            mipCount, false, MipStreamingMath.ComputeMaxLevelReduction(Medium), 0, out bool mediumClear);
        Assert(!mediumClear && mediumFloor == 1, "Medium GPU-driven floor keeps its quality term");

        MipStreamingMath.ComputeGpuDrivenTargetMip(
            Low, false, 1f, MipStreamingMath.GpuDrivenFullDetailDistM, MipStreamingMath.GpuDrivenHalfDetailDistM,
            mipCount, false, MipStreamingMath.ComputeMaxLevelReduction(Low), 2, out bool lowClear);
        Assert(lowClear, "Low quality term reaches the reduction ceiling and clears the request");

        // Decal requests take the same quality term as a plain bias.
        int decal = MipStreamingMath.ComputeDecalQuadTreeMip(2, 1, 2, mipCount, out bool decalClear);
        Assert(!decalClear && decal == 5, $"decal mip with a quality bias of 2 expected 5, got {decal}");
        Assert(MipStreamingMath.ComputeDecalQuadTreeMip(9, 1, 0, mipCount, out _) == mipCount - 1, "decal mip clamps to the last mip");
        MipStreamingMath.ComputeDecalQuadTreeMip(0, 0, 0, 1, out bool clearSingle);
        Assert(clearSingle, "single-mip decal texture clears its request");
        MipStreamingMath.ComputeDecalQuadTreeMip(mipCount, 0, 0, mipCount, out bool clearUnseen);
        Assert(clearUnseen, "decal texture no tree sample touched clears its request");
    }

    internal static void TestDecalResyncExpiryRules()
    {
        float timeout = MipStreamingMath.DecalResyncTimeoutSec;
        Assert(timeout > 0f, "decal resync timeout is positive");

        Assert(!MipStreamingMath.HasDecalResyncExpired(100f, 100f + timeout - 0.01f, timeout), "not expired just before the cap");
        Assert(MipStreamingMath.HasDecalResyncExpired(100f, 100f + timeout, timeout), "expired exactly at the cap");
        Assert(MipStreamingMath.HasDecalResyncExpired(100f, 500f, timeout), "expired long after the cap");

        // Lower mip index = larger texture. Only an improvement since the first copy is worth recopying.
        Assert(MipStreamingMath.ShouldCopyExpiredDecalSlice(loadedMipNow: 2, loadedMipAtQueue: 4), "sharper than at queue time is copied");
        Assert(!MipStreamingMath.ShouldCopyExpiredDecalSlice(loadedMipNow: 4, loadedMipAtQueue: 4), "unchanged level is dropped");
        Assert(!MipStreamingMath.ShouldCopyExpiredDecalSlice(loadedMipNow: 5, loadedMipAtQueue: 4), "blurrier level is dropped");
    }

    internal static void TestPinTargetFollowsActiveMipmapLimit()
    {
        Assert(MipStreamingMath.ComputePinTargetMip(0, 11) == 0, "no limit pins mip 0");
        Assert(MipStreamingMath.ComputePinTargetMip(1, 11) == 1, "Medium limit pins mip 1");
        Assert(MipStreamingMath.ComputePinTargetMip(2, 11) == 2, "Low limit pins mip 2");
        Assert(MipStreamingMath.ComputePinTargetMip(5, 3) == 2, "limit beyond the chain clamps to the last mip");
        Assert(MipStreamingMath.ComputePinTargetMip(2, 1) == 0, "single-mip textures pin mip 0");
        Assert(MipStreamingMath.ComputePinTargetMip(-1, 11) == 0, "negative limit never produces a negative request");
        Assert(MipStreamingMath.ComputePinTargetMip(2, 0) == 0, "empty chain pins mip 0");
    }

    internal static void TestResidencyAndReassertRules()
    {
        // A texture loaded at the limit is resident: with a limit of 1 it can never reach mip 0, so a
        // mip-0 check would keep the pin (and the decal slice copy) pending for the whole raid.
        int target = MipStreamingMath.ComputePinTargetMip(1, 11);
        Assert(MipStreamingMath.IsMipResident(1, target), "mip 1 is resident for target 1");
        Assert(!MipStreamingMath.IsMipResident(2, target), "mip 2 is not resident for target 1");
        Assert(MipStreamingMath.IsMipResident(0, target), "a sharper mip is resident");
        Assert(!MipStreamingMath.IsMipResident(1, 0), "limit-1 texture is not resident for a mip-0 target");

        Assert(MipStreamingMath.ShouldReassertMipRequest(-1, 0), "cleared request is re-asserted");
        Assert(MipStreamingMath.ShouldReassertMipRequest(3, 1), "blurrier request is re-asserted");
        Assert(!MipStreamingMath.ShouldReassertMipRequest(1, 1), "equal request is left alone");
        Assert(!MipStreamingMath.ShouldReassertMipRequest(0, 1), "sharper request is left alone");
    }

    internal static void TestDecalSliceCopyBranches()
    {
        Assert(MipStreamingMath.ShouldCopyDecalSliceAtOnce(0, 11, 11), "no limit and equal chains copy in one call");
        Assert(!MipStreamingMath.ShouldCopyDecalSliceAtOnce(1, 11, 11), "a global limit forces the per-mip copy");
        Assert(!MipStreamingMath.ShouldCopyDecalSliceAtOnce(0, 11, 10), "different chains force the per-mip copy");
        Assert(MipStreamingMath.ComputeDecalSliceCopyMipCount(11, 10) == 10, "per-mip copy stops at the array's mip count");
        Assert(MipStreamingMath.ComputeDecalSliceCopyMipCount(8, 10) == 8, "per-mip copy stops at the source's mip count");
    }

    internal static void TestIconCaptureFlagReleaseOwnership()
    {
        // Stuck flag: faulted render, complete tracking, nobody else running.
        Assert(MipStreamingMath.ShouldReleaseIconCaptureFlag(true, true, 0, true), "stuck flag is released");

        // Another render in flight may own the flag (tracked, untracked or gate-off): never clear.
        Assert(!MipStreamingMath.ShouldReleaseIconCaptureFlag(true, true, 1, true), "flag of another in-flight render is kept");

        // Tracking not yet known to be complete (render predating the hook): never clear.
        Assert(!MipStreamingMath.ShouldReleaseIconCaptureFlag(true, false, 0, true), "untrusted tracking keeps the flag");

        // A render that did not fault, or a flag that is already clear, needs no release.
        Assert(!MipStreamingMath.ShouldReleaseIconCaptureFlag(false, true, 0, true), "successful render keeps the flag untouched");
        Assert(!MipStreamingMath.ShouldReleaseIconCaptureFlag(true, true, 0, false), "clear flag needs no release");

        // Trust is gained only by observing the creator idle, and is never lost afterwards.
        Assert(MipStreamingMath.IsIconRenderTrackingTrusted(false, 0, false), "idle creator becomes trusted");
        Assert(!MipStreamingMath.IsIconRenderTrackingTrusted(false, 1, false), "busy creator is not trusted");
        Assert(!MipStreamingMath.IsIconRenderTrackingTrusted(false, 0, true), "creator holding the flag is not trusted");
        Assert(MipStreamingMath.IsIconRenderTrackingTrusted(true, 3, true), "trust is sticky");
    }
}
