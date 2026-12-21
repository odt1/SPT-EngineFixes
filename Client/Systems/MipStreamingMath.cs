using System;

namespace EngineFixes.Systems;

/// <summary>
/// Pure C# (zero-Unity) mipmap streaming budget, bias, and decal-quadtree math helpers,
/// compiled directly into both ODT-EngineFixes and EngineFixes.Tests for offline verification.
/// </summary>
internal static class MipStreamingMath
{
    public const float MinBudgetMb = 512f;
    public const float MaxBudgetMb = 32768f;
    public const float FallbackAutoBudgetMb = 4096f;
    public const float NonStreamingHeadroomMb = 1024f;
    public const float MaxNonStreamingHeadroomMb = 2560f;
    public const float AdaptiveHeadroomMinCeilingMb = 8192f;
    public const float AdaptiveHeadroomFullCeilingMb = 12288f;
    public const float MaxDormantNonStreamCreditMb = 4096f;
    public const float LowHeadroomThresholdMb = 512f;
    public const float LowHeadroomExitThresholdMb = 704f;
    public const float BudgetWriteDeadbandMb = 64f;
    public const float MaxVramCeilingFraction = 0.80f;
    public const float MaxDxgiVramCeilingFraction = 0.88f;
    public const float DxgiReserveFraction = 0.12f;
    public const float DxgiMinReserveMb = 768f;
    public const float MaxEffectiveDxgiReserveFraction = 0.60f;
    public const float DxgiMinSaneFraction = 0.20f;
    public const int DxgiSanityMinVramMb = 3584;
    public const float UmaDedicatedThresholdMb = 4096f;
    public const float UmaMinBudgetAnchorMb = 1024f;
    public const float UmaBudgetMultiplier = 1.25f;
    public const float UmaDxgiCeilingFraction = 0.85f;
    public const float UmaSystemRamCapFraction = 0.50f;
    public const float WineUnifiedRamFraction = 0.65f;
    public const int NvidiaVendorId = 0x10DE;
    public const float WineNonLocalDiscreteThresholdMb = 512f;
    public const int WineNoDxgiUnifiedMaxRamMb = 20480;
    public const float GpuDrivenFullDetailDistM = 60f;
    public const float GpuDrivenImpostorDistM = 100f;
    public const float GpuDrivenHalfDetailDistM = 180f;
    public const int UnityClearedMinimumMipSentinel = 8;

    public const int MinUploadBufferMb = 16;
    public const int MaxUploadBufferMb = 256;
    public const int AutoUploadBufferFallbackMb = 64;
    public const int MinMaxFileIoRequests = 256;
    public const int MaxMaxFileIoRequests = 4096;
    public const int AutoMaxFileIoRequests = 1024;

    /// <summary>
    /// Computes a VRAM-aware Unity Texture2D streaming budget in MB.
    /// Unity's QualitySettings.streamingMipmapsMemoryBudget counts BOTH nonStreamingTextureMemory
    /// and streaming textures; keeping budget above nonStreamingMb + 1024-2560 MB adaptive headroom
    /// (up to the safe VRAM ceiling, plus bounded WDDM dormant-texture relief when live DXGI confirms
    /// free physical VRAM) avoids streaming budget starvation on 10-16+ GB GPUs while still evicting
    /// distant mips and protecting tight 6-8 GB GPUs and unified-memory APUs.
    /// </summary>
    public static float ComputeMemoryBudgetMb(
        int gpuVramMb,
        int vramBudgetPercent,
        int explicitBudgetMb,
        float nonStreamingMb,
        float vanillaMapBudgetMb)
    {
        return ComputeMemoryBudgetMb(
            gpuVramMb,
            vramBudgetPercent,
            explicitBudgetMb,
            nonStreamingMb,
            vanillaMapBudgetMb,
            dxgiLocalBudgetMb: 0f,
            out _);
    }

    /// <summary>
    /// Computes a VRAM- and DXGI-1.4-budget-aware Unity Texture2D streaming budget in MB.
    /// When dxgiLocalBudgetMb &gt; 0 (live WDDM OS budget minus DWM/background apps), caps the ceiling
    /// against both dxgiLocalBudgetMb - max(768 MB, 12%) and 88% of physical VRAM so 6-8 GB GPUs
    /// tighten automatically under external VRAM pressure while avoiding false starvation on clean desktops.
    /// Detects integrated/UMA adapters (dedicated VRAM &lt;= 4096 MB while WDDM budget &gt; 1.25x) so APUs
    /// and handhelds with 512 MB - 4 GB BIOS carve-outs scale from their real WDDM shared budget (capped by system RAM).
    /// Sets isLowHeadroom when nonStreamingMb leaves less than 512 MB inside the final budget.
    /// </summary>
    public static float ComputeMemoryBudgetMb(
        int gpuVramMb,
        int vramBudgetPercent,
        int explicitBudgetMb,
        float nonStreamingMb,
        float vanillaMapBudgetMb,
        float dxgiLocalBudgetMb,
        out bool isLowHeadroom)
    {
        return ComputeMemoryBudgetMb(
            gpuVramMb,
            vramBudgetPercent,
            explicitBudgetMb,
            nonStreamingMb,
            vanillaMapBudgetMb,
            dxgiLocalBudgetMb,
            dxgiDedicatedVramMb: 0f,
            systemRamMb: 0,
            out isLowHeadroom);
    }

    public static float ComputeMemoryBudgetMb(
        int gpuVramMb,
        int vramBudgetPercent,
        int explicitBudgetMb,
        float nonStreamingMb,
        float vanillaMapBudgetMb,
        float dxgiLocalBudgetMb,
        float dxgiDedicatedVramMb,
        int systemRamMb,
        out bool isLowHeadroom)
    {
        return ComputeMemoryBudgetMb(
            gpuVramMb,
            vramBudgetPercent,
            explicitBudgetMb,
            nonStreamingMb,
            vanillaMapBudgetMb,
            dxgiLocalBudgetMb,
            dxgiDedicatedVramMb,
            systemRamMb,
            isWine: false,
            out isLowHeadroom,
            out _);
    }

    public static float ComputeMemoryBudgetMb(
        int gpuVramMb,
        int vramBudgetPercent,
        int explicitBudgetMb,
        float nonStreamingMb,
        float vanillaMapBudgetMb,
        float dxgiLocalBudgetMb,
        float dxgiDedicatedVramMb,
        int systemRamMb,
        bool isWine,
        out bool isLowHeadroom,
        out bool dxgiBudgetRejected)
    {
        return ComputeMemoryBudgetMb(
            gpuVramMb,
            vramBudgetPercent,
            explicitBudgetMb,
            nonStreamingMb,
            vanillaMapBudgetMb,
            dxgiLocalBudgetMb,
            dxgiDedicatedVramMb,
            systemRamMb,
            isWine,
            gpuVendorId: 0,
            dxgiNonLocalBudgetMb: 0f,
            out isLowHeadroom,
            out dxgiBudgetRejected);
    }

    /// <summary>
    /// Computes the target streaming texture headroom above Texture.nonStreamingTextureMemory.
    /// Keeps 1024 MB on tight &lt;= 8 GB discrete GPUs and unified-memory APUs/handhelds, and scales
    /// smoothly up to 2560 MB on 10-16+ GB discrete GPUs (ceiling 8192-12288+ MB) so heavy maps
    /// (Lighthouse, Streets) do not thrash mip uploads when nonStreamingTextureMemory climbs.
    /// </summary>
    public static float ComputeStreamingHeadroomMb(float ceilingMb, bool isUnifiedMemory)
    {
        if (isUnifiedMemory
            || float.IsNaN(ceilingMb)
            || float.IsInfinity(ceilingMb)
            || ceilingMb <= AdaptiveHeadroomMinCeilingMb)
        {
            return NonStreamingHeadroomMb;
        }

        float t = Clamp(
            (ceilingMb - AdaptiveHeadroomMinCeilingMb) / (AdaptiveHeadroomFullCeilingMb - AdaptiveHeadroomMinCeilingMb),
            0f,
            1f);
        return NonStreamingHeadroomMb + t * (MaxNonStreamingHeadroomMb - NonStreamingHeadroomMb);
    }

    public static float ComputeMemoryBudgetMb(
        int gpuVramMb,
        int vramBudgetPercent,
        int explicitBudgetMb,
        float nonStreamingMb,
        float vanillaMapBudgetMb,
        float dxgiLocalBudgetMb,
        float dxgiDedicatedVramMb,
        int systemRamMb,
        bool isWine,
        int gpuVendorId,
        float dxgiNonLocalBudgetMb,
        out bool isLowHeadroom,
        out bool dxgiBudgetRejected)
    {
        return ComputeMemoryBudgetMb(
            gpuVramMb,
            vramBudgetPercent,
            explicitBudgetMb,
            nonStreamingMb,
            vanillaMapBudgetMb,
            dxgiLocalBudgetMb,
            dxgiDedicatedVramMb,
            systemRamMb,
            isWine,
            gpuVendorId,
            dxgiNonLocalBudgetMb,
            dxgiLocalUsageMb: 0f,
            currentTextureMb: 0f,
            out isLowHeadroom,
            out dxgiBudgetRejected);
    }

    public static float ComputeMemoryBudgetMb(
        int gpuVramMb,
        int vramBudgetPercent,
        int explicitBudgetMb,
        float nonStreamingMb,
        float vanillaMapBudgetMb,
        float dxgiLocalBudgetMb,
        float dxgiDedicatedVramMb,
        int systemRamMb,
        bool isWine,
        int gpuVendorId,
        float dxgiNonLocalBudgetMb,
        float dxgiLocalUsageMb,
        float currentTextureMb,
        out bool isLowHeadroom,
        out bool dxgiBudgetRejected)
    {
        dxgiBudgetRejected = false;

        float safeNonStream = float.IsNaN(nonStreamingMb) || float.IsInfinity(nonStreamingMb) || nonStreamingMb < 0f
            ? 0f
            : nonStreamingMb;

        if (explicitBudgetMb > 0)
        {
            float manual = Clamp(explicitBudgetMb, MinBudgetMb, MaxBudgetMb);
            isLowHeadroom = safeNonStream > 0f && (manual - safeNonStream) < LowHeadroomThresholdMb;
            return manual;
        }

        float safeVanilla = float.IsNaN(vanillaMapBudgetMb) || float.IsInfinity(vanillaMapBudgetMb)
            ? 1024f
            : Math.Max(MinBudgetMb, vanillaMapBudgetMb);

        float safeDxgiBudget = float.IsNaN(dxgiLocalBudgetMb) || float.IsInfinity(dxgiLocalBudgetMb) || dxgiLocalBudgetMb <= 0f
            ? 0f
            : dxgiLocalBudgetMb;

        float safeDedicated = float.IsNaN(dxgiDedicatedVramMb) || float.IsInfinity(dxgiDedicatedVramMb) || dxgiDedicatedVramMb <= 0f
            ? 0f
            : dxgiDedicatedVramMb;

        float safeNonLocalBudget = float.IsNaN(dxgiNonLocalBudgetMb) || float.IsInfinity(dxgiNonLocalBudgetMb) || dxgiNonLocalBudgetMb <= 0f
            ? 0f
            : dxgiNonLocalBudgetMb;

        float safeDxgiUsage = float.IsNaN(dxgiLocalUsageMb) || float.IsInfinity(dxgiLocalUsageMb) || dxgiLocalUsageMb <= 0f
            ? 0f
            : dxgiLocalUsageMb;

        float safeCurrentTex = float.IsNaN(currentTextureMb) || float.IsInfinity(currentTextureMb) || currentTextureMb <= 0f
            ? 0f
            : currentTextureMb;

        if (gpuVramMb <= 0 && safeDxgiBudget <= 0f)
        {
            float fallback = Math.Max(FallbackAutoBudgetMb, safeVanilla);
            if (safeNonStream > 0f)
                fallback = Math.Max(fallback, safeNonStream + NonStreamingHeadroomMb);
            fallback = Clamp(fallback, MinBudgetMb, MaxBudgetMb);
            isLowHeadroom = safeNonStream > 0f && (fallback - safeNonStream) < LowHeadroomThresholdMb;
            return fallback;
        }

        // Detect UMA / integrated APUs:
        // 1. Windows WDDM carveouts (512 MB - 4 GB dedicated VRAM with WDDM local budget > 1.25x).
        //    Discrete WDDM GPUs never report local budget above dedicated VRAM.
        // 2. Linux / Wine / Proton DXVK RADV APUs (e.g. Steam Deck), which expose unified
        //    DEVICE_LOCAL RAM (~12-14 GB on 16 GB handhelds) directly as DedicatedVideoMemory with
        //    no separate host non-local segment. Exclude NVIDIA (never an x86 unified APU) and any
        //    discrete AMD/Intel GPU reporting a separate host non-local memory segment (> 512 MB).
        float refDedicatedMb = safeDedicated > 0f ? safeDedicated : (gpuVramMb > 0 ? gpuVramMb : 0f);
        bool isUma = safeDxgiBudget > 0f
            && refDedicatedMb > 0f
            && refDedicatedMb <= UmaDedicatedThresholdMb
            && safeDxgiBudget > Math.Max(refDedicatedMb, UmaMinBudgetAnchorMb) * UmaBudgetMultiplier;
        bool isWineUnified = !isUma
            && isWine
            && gpuVendorId != NvidiaVendorId
            && systemRamMb > 0
            && refDedicatedMb >= systemRamMb * WineUnifiedRamFraction
            && safeNonLocalBudget <= WineNonLocalDiscreteThresholdMb
            && (safeDxgiBudget > 0f || systemRamMb <= WineNoDxgiUnifiedMaxRamMb);

        // Sanity guard against broken WDDM/DXVK wrappers reporting an implausibly tiny Budget
        // (e.g. <20% of physical/unified VRAM on a >=3.5 GB GPU), which would crush textures blurry.
        float sanityRefMb = isWineUnified ? Math.Min(refDedicatedMb, systemRamMb) : gpuVramMb;
        if (!isUma && sanityRefMb >= DxgiSanityMinVramMb
            && safeDxgiBudget > 0f && safeDxgiBudget < sanityRefMb * DxgiMinSaneFraction)
        {
            safeDxgiBudget = 0f;
            dxgiBudgetRejected = true;
        }

        float pct = Clamp(vramBudgetPercent, 25, 80) / 100f;
        float ceiling;
        float baseVram;
        if (isUma)
        {
            float reserve = ComputeEffectiveDxgiReserveMb(safeDxgiBudget, safeDxgiUsage, safeCurrentTex);
            float dxgiSafeCeiling = Math.Max(
                MinBudgetMb,
                Math.Min(safeDxgiBudget - reserve, safeDxgiBudget * UmaDxgiCeilingFraction));
            ceiling = systemRamMb > 0
                ? Math.Min(dxgiSafeCeiling, Math.Max(MinBudgetMb, systemRamMb * UmaSystemRamCapFraction))
                : dxgiSafeCeiling;
            baseVram = safeDxgiBudget;
        }
        else if (isWineUnified)
        {
            float ramCeiling = Math.Max(MinBudgetMb, systemRamMb * UmaSystemRamCapFraction);
            if (safeDxgiBudget > 0f)
            {
                float reserve = ComputeEffectiveDxgiReserveMb(safeDxgiBudget, safeDxgiUsage, safeCurrentTex);
                float dxgiSafeCeiling = Math.Max(
                    MinBudgetMb,
                    Math.Min(safeDxgiBudget - reserve, safeDxgiBudget * UmaDxgiCeilingFraction));
                ceiling = Math.Min(dxgiSafeCeiling, ramCeiling);
                baseVram = Math.Min(safeDxgiBudget, systemRamMb);
            }
            else
            {
                float vramCeiling = Math.Max(MinBudgetMb, refDedicatedMb * MaxVramCeilingFraction);
                ceiling = Math.Min(vramCeiling, ramCeiling);
                baseVram = Math.Min(refDedicatedMb, systemRamMb);
            }
        }
        else if (safeDxgiBudget > 0f)
        {
            float reserve = ComputeEffectiveDxgiReserveMb(safeDxgiBudget, safeDxgiUsage, safeCurrentTex);
            float dxgiSafeCeiling = Math.Max(MinBudgetMb, safeDxgiBudget - reserve);
            ceiling = gpuVramMb > 0
                ? Math.Min(Math.Max(MinBudgetMb, gpuVramMb * MaxDxgiVramCeilingFraction), dxgiSafeCeiling)
                : dxgiSafeCeiling;
            baseVram = gpuVramMb > 0 ? gpuVramMb : safeDxgiBudget;
        }
        else
        {
            ceiling = Math.Max(MinBudgetMb, gpuVramMb * MaxVramCeilingFraction);
            baseVram = gpuVramMb;
        }

        float target = baseVram * pct;

        // Never drop below the map's own authored budget (up to the safe VRAM ceiling).
        if (safeVanilla > target)
            target = safeVanilla;

        if (target > ceiling)
            target = ceiling;

        // Keep streaming headroom above Texture.nonStreamingTextureMemory (1024 MB on <= 8 GB / UMA,
        // scaling up to 2560 MB on 10-16+ GB discrete GPUs). When WDDM has evicted dormant non-streaming
        // textures out of local VRAM, (currentTextureMb - dxgiLocalUsageMb) isolates dormant texture bloat
        // invariant to streaming uploads (streamingLoaded cancels out) and lets floorWithHeadroom rise
        // without starving streaming textures while physical local VRAM stays bounded by ceiling.
        if (safeNonStream > 0f)
        {
            bool isUnified = isUma || isWineUnified;
            float streamingHeadroom = ComputeStreamingHeadroomMb(ceiling, isUnified);
            float effectiveCeiling = ceiling;
            if (!isUnified
                && safeDxgiBudget > 0f
                && ceiling > AdaptiveHeadroomMinCeilingMb
                && safeDxgiUsage > 0f
                && safeCurrentTex >= safeNonStream)
            {
                float dormantCredit = Clamp(
                    safeCurrentTex - safeDxgiUsage,
                    0f,
                    Math.Min(safeNonStream, MaxDormantNonStreamCreditMb));
                effectiveCeiling = ceiling + dormantCredit;
            }

            float floorWithHeadroom = Math.Min(safeNonStream + streamingHeadroom, effectiveCeiling);
            if (floorWithHeadroom > target)
                target = floorWithHeadroom;
        }

        float finalBudget = Clamp(target, MinBudgetMb, MaxBudgetMb);
        isLowHeadroom = safeNonStream > 0f && (finalBudget - safeNonStream) < LowHeadroomThresholdMb;
        return finalBudget;
    }

    /// <summary>
    /// Computes the effective DXGI local VRAM reserve for non-texture in-process allocations.
    /// Baseline is max(768 MB, 12% of DXGI budget). When live DXGI Local.CurrentUsage exceeds
    /// Unity's currentTextureMemory by more than that baseline (e.g. external D3D12 raytracing
    /// heaps from TraceSixRT.dll or heavy 3D RenderTextures), raises the reserve to match the
    /// observed non-texture usage (capped at 60% of DXGI budget) so Unity textures do not
    /// oversubscribe WDDM on 8-12 GB GPUs. Because streaming texture uploads raise both
    /// dxgiLocalUsageMb and currentTextureMb equally, the difference is fixed-point stable.
    /// </summary>
    public static float ComputeEffectiveDxgiReserveMb(
        float dxgiLocalBudgetMb,
        float dxgiLocalUsageMb,
        float currentTextureMb)
    {
        float safeBudget = SanitizePositive(dxgiLocalBudgetMb);
        float baseReserve = Math.Max(DxgiMinReserveMb, safeBudget * DxgiReserveFraction);
        float safeUsage = SanitizePositive(dxgiLocalUsageMb);
        float safeCurrent = SanitizePositive(currentTextureMb);
        if (safeUsage > 0f && safeCurrent > 0f && safeUsage > safeCurrent)
        {
            float nonTextureLocalMb = safeUsage - safeCurrent;
            if (nonTextureLocalMb > baseReserve)
            {
                float maxReserve = Math.Max(baseReserve, safeBudget * MaxEffectiveDxgiReserveFraction);
                return Math.Min(nonTextureLocalMb, maxReserve);
            }
        }

        return baseReserve;
    }

    /// <summary>
    /// Two-sample persistence filter for in-process external non-texture local VRAM
    /// (dxgiLocalUsageMb - currentTextureMb). Prevents single-tick D3D11/WDDM staging or scene-load
    /// spikes from transiently dropping the texture ceiling on 6-8 GB GPUs while confirming steady
    /// allocations (such as TraceSixRT.dll D3D12 heaps) within 1-2 seconds. When dxgiLocalUsageMb
    /// is at or below currentTextureMb, returns dxgiLocalUsageMb unmodified so WDDM dormant-texture
    /// relief works identically.
    /// </summary>
    public static float FilterExternalNonTextureUsageMb(
        float dxgiLocalUsageMb,
        float currentTextureMb,
        ref float prevNonTextureMb,
        ref bool hasPrevNonTexture)
    {
        float safeUsage = SanitizePositive(dxgiLocalUsageMb);
        float safeCurrent = SanitizePositive(currentTextureMb);
        if (safeUsage <= 0f || safeCurrent <= 0f || safeUsage <= safeCurrent)
        {
            prevNonTextureMb = 0f;
            hasPrevNonTexture = false;
            return safeUsage;
        }

        float curNonTex = safeUsage - safeCurrent;
        if (!hasPrevNonTexture)
        {
            prevNonTextureMb = curNonTex;
            hasPrevNonTexture = true;
            return safeCurrent;
        }

        float confirmedNonTex = Math.Min(prevNonTextureMb, curNonTex);
        prevNonTextureMb = curNonTex;
        return safeCurrent + confirmedNonTex;
    }

    private static float SanitizePositive(float value)
    {
        return float.IsNaN(value) || float.IsInfinity(value) || value <= 0f ? 0f : value;
    }

    /// <summary>
    /// Schmitt-trigger hysteresis for low-headroom classification (enter below 512 MB, exit at &gt;= 704 MB)
    /// so borderline VRAM pressure never oscillates GPU-driven mip levels at 1 Hz.
    /// </summary>
    public static bool ComputeLowHeadroomState(float headroomMb, float nonStreamingMb, bool priorLowHeadroom)
    {
        if (nonStreamingMb <= 0f || float.IsNaN(headroomMb) || float.IsInfinity(headroomMb))
            return false;

        return priorLowHeadroom
            ? headroomMb < LowHeadroomExitThresholdMb
            : headroomMb < LowHeadroomThresholdMb;
    }

    /// <summary>
    /// Deadband gate (&gt;= 64 MB) before writing QualitySettings.streamingMipmapsMemoryBudget on 1 Hz ticks,
    /// preventing Unity QualitySettings dirtying and WDDM eviction/upload oscillation loops.
    /// </summary>
    public static bool ShouldApplyBudgetChange(
        float currentAppliedMb,
        float targetMb,
        bool hasAppliedBudget,
        bool forceWrite = false)
    {
        if (forceWrite || !hasAppliedBudget)
            return true;

        return Math.Abs(targetMb - currentAppliedMb) >= BudgetWriteDeadbandMb;
    }

    /// <summary>
    /// Unity 2022.3 stores 8 (not -1) as the cleared sentinel for Texture2D.minimumMipmapLevel
    /// (verified in UnityPlayer.dll TextureStreamingData::AddTexture 0x670590 &amp; ClearMinimumMipmapLevel 0x0E0E40).
    /// </summary>
    public static bool IsMinimumMipmapLevelCleared(int minimumMipmapLevel)
    {
        return minimumMipmapLevel < 0 || minimumMipmapLevel >= UnityClearedMinimumMipSentinel;
    }

    /// <summary>
    /// Computes the target minimumMipmapLevel floor for streaming Texture2Ds driven by custom
    /// GPU-driven draw paths (GPUInstancer, WindowsManager, Impostors) that bypass Unity's Renderer
    /// registration. Using minimumMipmapLevel (while keeping requestedMipmapLevel == -1) allows
    /// TextureStreamingCombineDesiredMipLevels to compute min(calculatedMip, minimumMipmapLevel),
    /// so shared standard MeshRenderers close to the camera always stay sharp at Mip 0 while
    /// blind GPU-driven textures sharpen cleanly and still respect Unity's VRAM budget reduction.
    /// </summary>
    public static int ComputeGpuDrivenTargetMip(
        int textureQuality,
        bool applySdMode,
        float minDistToBoundsM,
        float fullDetailDistM,
        float halfDetailDistM,
        int mipmapCount,
        bool isLowHeadroom,
        out bool shouldClearRequest)
    {
        return ComputeGpuDrivenTargetMip(
            textureQuality,
            applySdMode,
            minDistToBoundsM,
            fullDetailDistM,
            halfDetailDistM,
            mipmapCount,
            isLowHeadroom,
            maxLevelReduction: int.MaxValue,
            activeMipmapLimit: 0,
            out shouldClearRequest);
    }

    /// <summary>
    /// Overload for GPU-driven floors under a global mipmap limit. Unity's <c>minimumMipmapLevel</c> floor is
    /// absolute and the limit is only a floor on top of it (<c>max(activeMipmapLimit, min(calculated, minimum))</c>), so
    /// the limit never makes a request futile: only a target at or beyond <paramref name="maxLevelReduction"/>
    /// (Unity's own default reduction for blind textures) cannot sharpen anything and clears the request.
    /// A target sharper than the limit is raised to the limit, the sharpest level the texture can hold. The
    /// native setter clamp is not verified offline; every reading of it is safe because a request is never
    /// cleared because of the limit.
    /// </summary>
    public static int ComputeGpuDrivenTargetMip(
        int textureQuality,
        bool applySdMode,
        float minDistToBoundsM,
        float fullDetailDistM,
        float halfDetailDistM,
        int mipmapCount,
        bool isLowHeadroom,
        int maxLevelReduction,
        int activeMipmapLimit,
        out bool shouldClearRequest)
    {
        if (mipmapCount <= 1 || float.IsNaN(minDistToBoundsM) || float.IsInfinity(minDistToBoundsM) || minDistToBoundsM > halfDetailDistM)
        {
            shouldClearRequest = true;
            return 0;
        }

        int rawQualityBias = 2 - textureQuality + (applySdMode ? 1 : 0);
        int qualityBias = rawQualityBias < 0 ? 0 : (rawQualityBias > 2 ? 2 : rawQualityBias);
        int distStep = minDistToBoundsM <= fullDetailDistM ? 0 : 1;
        int headroomStep = isLowHeadroom ? 1 : 0;

        int maxMip = mipmapCount - 1;
        int mip = qualityBias + distStep + headroomStep;
        if (mip < 0)
            mip = 0;
        else if (mip > maxMip)
            mip = maxMip;

        if (maxLevelReduction != int.MaxValue && (maxLevelReduction <= 0 || mip >= maxLevelReduction))
        {
            shouldClearRequest = true;
            return 0;
        }

        if (activeMipmapLimit > mip)
            mip = activeMipmapLimit > maxMip ? maxMip : activeMipmapLimit;

        shouldClearRequest = false;
        return mip;
    }

    /// <summary>Longest a decal slice resync may keep its source texture's mip request pinned (unscaled seconds).</summary>
    public const float DecalResyncTimeoutSec = 10f;

    /// <summary>True once a decal resync has waited at least <paramref name="timeoutSec"/> since it was queued.</summary>
    public static bool HasDecalResyncExpired(float queuedAt, float now, float timeoutSec)
    {
        return now - queuedAt >= timeoutSec;
    }

    /// <summary>
    /// True when a decal source texture can be copied into an array slice: the array was built at the source's
    /// size shifted by the global mipmap limit, and the source is still shifted by the same limit. A limit that
    /// changed after the array was built makes the per-mip copy boxes disagree with the array's mips, so the slice
    /// must be left as EFT built it. A copy also requires the source's loaded mip to be resident
    /// (<see cref="IsMipResident"/>); an expired resync never copies because a non-resident level has a smaller
    /// GPU allocation than the copy box.
    /// </summary>
    public static bool IsDecalSliceCopyCompatible(int textureWidth, int textureHeight, int activeMipmapLimit, int arrayWidth, int arrayHeight)
    {
        int shift = activeMipmapLimit < 0 ? 0 : activeMipmapLimit;
        return (textureWidth >> shift) == arrayWidth && (textureHeight >> shift) == arrayHeight;
    }

    /// <summary>
    /// The request a decal quad tree may write for a texture whose array slice still waits for its pin target:
    /// never blurrier than the target, and never cleared. A sharper request from the tree is left alone. Without
    /// this the tree's per-frame write undoes the resync's request before native streaming reads it.
    /// </summary>
    public static int ComputeDecalRequestUnderPendingResync(int treeMip, bool treeWantsClear, int pinTargetMip)
    {
        if (treeWantsClear)
            return pinTargetMip;

        return treeMip > pinTargetMip ? pinTargetMip : treeMip;
    }

    /// <summary>
    /// Computes QualitySettings.asyncUploadBufferSize (CPU RAM staging ring buffer in MB),
    /// completely overriding EFT's 16-64 MB menu slider while MipStreamingFix is active.
    /// Auto (0) scales from usable system RAM (with headroom below exact powers of two):
    /// <14 GB -> 32 MB, 14-27.9 GB (16 GB systems) -> 64 MB, >=28 GB (32+ GB systems) -> 128 MB.
    /// </summary>
    public static int ComputeUploadBufferMb(int systemRamMb, int explicitBufferMb)
    {
        if (explicitBufferMb > 0)
            return Clamp(explicitBufferMb, MinUploadBufferMb, MaxUploadBufferMb);

        if (systemRamMb <= 0)
            return AutoUploadBufferFallbackMb;
        if (systemRamMb >= 28672)
            return 128;
        if (systemRamMb >= 14336)
            return 64;
        return 32;
    }

    /// <summary>
    /// Computes QualitySettings.streamingMipmapsMaxFileIORequests, completely overriding EFT's
    /// 256-1024 disk usage intensity slider while MipStreamingFix is active. Auto (0) uses 1024.
    /// </summary>
    public static int ComputeMaxFileIoRequests(int explicitIoRequests)
    {
        if (explicitIoRequests > 0)
            return Clamp(explicitIoRequests, MinMaxFileIoRequests, MaxMaxFileIoRequests);

        return AutoMaxFileIoRequests;
    }

    /// <summary>
    /// Matches EFT's 4 - quality formula (High=2, Med=3, Low=4), clamped to [1, 4],
    /// and never degraded to 4 on High during icon renders.
    /// </summary>
    public static int ComputeMaxLevelReduction(int textureQuality)
    {
        int q = textureQuality < 0 ? 0 : (textureQuality > 3 ? 3 : textureQuality);
        int reduction = 4 - q;
        return reduction < 1 ? 1 : (reduction > 4 ? 4 : reduction);
    }

    /// <summary>
    /// Computes an accurate negative StreamingController mip bias for DLSS/FSR upscalers from
    /// actual internal/output render scale: log2(scaleRatio) - 0.25f.
    /// Replaces vanilla CameraManager's flat -1.5f over-bias (which over-fetched ~2.8x on Quality).
    /// </summary>
    public static float ComputeUpscalerMipBias(bool upscalerActive, float scaleRatio)
    {
        if (!upscalerActive || float.IsNaN(scaleRatio) || float.IsInfinity(scaleRatio)
            || scaleRatio <= 0f || scaleRatio >= 0.999f)
            return 0f;

        float ratio = Clamp(scaleRatio, 0.25f, 1.0f);
        float bias = (float)(Math.Log(ratio) / Math.Log(2.0)) - 0.25f;
        return Clamp(bias, -2.0f, 0.0f);
    }

    public static float ComputeUpscalerMipBias(bool upscalerActive, int inputWidth, int outputWidth)
    {
        if (!upscalerActive || inputWidth <= 0 || outputWidth <= 0 || inputWidth >= outputWidth)
            return 0f;

        return ComputeUpscalerMipBias(true, (float)inputWidth / outputWidth);
    }

    /// <summary>
    /// Computes EFT's TextureQualityToMipBias(quality, sdMode) + upscaler bias + optional camera offset.
    /// </summary>
    public static float ComputeCameraStreamingBias(
        int textureQuality,
        bool applySdMode,
        bool upscalerActive,
        float upscalerScaleRatio,
        float extraBiasOffset)
    {
        int rawQualityBias = 2 - textureQuality + (applySdMode ? 1 : 0);
        int qualityBias = rawQualityBias < 0 ? 0 : (rawQualityBias > 2 ? 2 : rawQualityBias);
        float upscalerBias = ComputeUpscalerMipBias(upscalerActive, upscalerScaleRatio);
        float safeOffset = float.IsNaN(extraBiasOffset) || float.IsInfinity(extraBiasOffset)
            ? 0f
            : Clamp(extraBiasOffset, -2.0f, 3.0f);
        return qualityBias + upscalerBias + safeOffset;
    }

    public static float ComputeCameraStreamingBias(
        int textureQuality,
        bool applySdMode,
        bool upscalerActive,
        int inputWidth,
        int outputWidth,
        float extraBiasOffset)
    {
        float ratio = (inputWidth > 0 && outputWidth > 0) ? (float)inputWidth / outputWidth : 1f;
        return ComputeCameraStreamingBias(textureQuality, applySdMode, upscalerActive, ratio, extraBiasOffset);
    }

    /// <summary>
    /// Computes the valid requested mip level for TextureQuadTree static deferred decals, fixing
    /// vanilla's Math.Max(..., -1) bug that assigned -1 to Texture2D.requestedMipmapLevel.
    /// </summary>
    public static int ComputeDecalQuadTreeMip(
        int bestCalculatedMip,
        int mipOffset,
        int qualityBias,
        int mipmapCount,
        out bool shouldClearRequest)
    {
        if (mipmapCount <= 1 || bestCalculatedMip >= mipmapCount)
        {
            shouldClearRequest = true;
            return 0;
        }

        shouldClearRequest = false;
        int maxMip = mipmapCount - 1;
        int mip = bestCalculatedMip + mipOffset + qualityBias;
        if (mip < 0)
            mip = 0;
        else if (mip > maxMip)
            mip = maxMip;
        return mip;
    }

    /// <summary>
    /// Mip level a pin (held gear, icon render, decal resync) must request to be fully resident: the
    /// texture's active mipmap limit, because level 0 can never load while a global limit is in force.
    /// Pass 0 as <paramref name="activeMipmapLimit"/> when the quality mip-limit mode is off.
    /// </summary>
    public static int ComputePinTargetMip(int activeMipmapLimit, int mipmapCount)
    {
        if (mipmapCount <= 1 || activeMipmapLimit <= 0)
            return 0;

        int maxMip = mipmapCount - 1;
        return activeMipmapLimit > maxMip ? maxMip : activeMipmapLimit;
    }

    /// <summary>
    /// True once a streamed texture's loaded mip is at least as sharp as the pin target
    /// (a lower mip index means a larger texture).
    /// </summary>
    public static bool IsMipResident(int loadedMipmapLevel, int targetMip)
    {
        return loadedMipmapLevel <= targetMip;
    }

    /// <summary>
    /// True when an existing request must be re-asserted to keep a pending texture pinned: the request
    /// was cleared (negative) or is blurrier than the target. A sharper request is left alone so the
    /// decal quad tree's own writes do not flap.
    /// </summary>
    public static bool ShouldReassertMipRequest(int currentRequestedMip, int targetMip)
    {
        return currentRequestedMip < 0 || currentRequestedMip > targetMip;
    }

    /// <summary>
    /// Mirrors StaticDeferredDecalDrawInstance.CreateTextureArray: a slice is copied with a single
    /// CopyTexture call only without a global mipmap limit and when source and array mip counts match;
    /// otherwise mips are copied one by one (<see cref="ComputeDecalSliceCopyMipCount"/>).
    /// </summary>
    public static bool ShouldCopyDecalSliceAtOnce(int globalMipmapLimit, int textureMipCount, int arrayMipCount)
    {
        return globalMipmapLimit == 0 && textureMipCount == arrayMipCount;
    }

    /// <summary>Number of mips the per-mip decal slice copy covers: min(source mips, array mips).</summary>
    public static int ComputeDecalSliceCopyMipCount(int textureMipCount, int arrayMipCount)
    {
        return textureMipCount < arrayMipCount ? textureMipCount : arrayMipCount;
    }

    /// <summary>
    /// The value an item icon render reports as "mip 0 was loaded". EFT saves a new icon to its persistent disk
    /// cache only then (<c>requireZeroMip</c>), and that cache outlives the session and the texture quality setting.
    /// Under a global mipmap limit the textures cannot reach level 0, so the icon is never full quality and must
    /// not be persisted as such.
    /// </summary>
    public static bool ReportZeroMipLoaded(bool pinnedTexturesResident, int globalMipmapLimit)
    {
        return pinnedTexturesResident && globalMipmapLimit <= 0;
    }

    /// <summary>
    /// Expands an axis-aligned 2D rectangle (minX, minY, maxX, maxY) to include a square centered at
    /// (cx, cy) with side length size. Fixes TextureQuadTree.Insert where `flag` was never set true.
    /// </summary>
    public static void ExpandBoundsRect(
        ref bool initialized,
        ref float minX,
        ref float minY,
        ref float maxX,
        ref float maxY,
        float cx,
        float cy,
        float size)
    {
        float half = Math.Abs(size) * 0.5f;
        float x0 = cx - half;
        float y0 = cy - half;
        float x1 = cx + half;
        float y1 = cy + half;

        if (!initialized)
        {
            minX = x0;
            minY = y0;
            maxX = x1;
            maxY = y1;
            initialized = true;
            return;
        }

        if (x0 < minX) minX = x0;
        if (y0 < minY) minY = y0;
        if (x1 > maxX) maxX = x1;
        if (y1 > maxY) maxY = y1;
    }

    /// <summary>
    /// Accumulates horizontal/vertical screen-space pixel factors and closest distance for one
    /// TextureQuadTree decal entry. Fixes two vanilla TextureTreeQuadrant.GetMaxPixelsSizeFactor
    /// bugs: dividing the accumulated max by uvSpan on every loop iteration (exponential blow-up
    /// instead of max(acc, (maxSize / dist) / uvSpan)) and dividing by zero on degenerate UV spans.
    /// </summary>
    public static void AccumulateDecalPixelsFactor(
        float dx,
        float dy,
        float dz,
        float maxSize,
        float uvMinX,
        float uvMinY,
        float uvMaxX,
        float uvMaxY,
        ref float maxHPixelsFactor,
        ref float maxVPixelsFactor,
        ref float closestDist)
    {
        if (float.IsNaN(maxSize) || float.IsInfinity(maxSize) || maxSize <= 0f)
            return;

        float sqrMag = dx * dx + dy * dy + dz * dz;
        if (float.IsNaN(sqrMag) || float.IsInfinity(sqrMag))
            return;

        float dist = sqrMag > 0.001f ? (float)Math.Sqrt(sqrMag) : 1f;
        if (dist < closestDist)
            closestDist = dist;

        float sizeOverDist = maxSize / dist;
        float uvW = Math.Abs(uvMaxX - uvMinX);
        float uvH = Math.Abs(uvMaxY - uvMinY);

        if (!float.IsNaN(uvW) && !float.IsInfinity(uvW) && uvW > 1e-4f)
        {
            float h = sizeOverDist / uvW;
            if (h > maxHPixelsFactor)
                maxHPixelsFactor = h;
        }

        if (!float.IsNaN(uvH) && !float.IsInfinity(uvH) && uvH > 1e-4f)
        {
            float v = sizeOverDist / uvH;
            if (v > maxVPixelsFactor)
                maxVPixelsFactor = v;
        }
    }

    /// <summary>
    /// Returns true only while a live local player is viewing their own first-person weapon and hands.
    /// Releases first-person mip pins when dead, extracted, spectating (e.g. FIKA FreeCam), or in Hideout overview.
    /// </summary>
    public static bool ShouldPinFirstPersonGear(bool hasPlayer, bool isFirstPerson, bool isAlive)
    {
        return hasPlayer && isFirstPerson && isAlive;
    }

    private static float Clamp(float v, float min, float max)
    {
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }

    private static int Clamp(int v, int min, int max)
    {
        if (v < min) return min;
        if (v > max) return max;
        return v;
    }
}
