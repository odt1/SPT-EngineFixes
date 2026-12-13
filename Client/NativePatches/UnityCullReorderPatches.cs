using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.NativePatches;

/// <summary>
/// Zero-cave in-place native patches for UnityPlayer.dll mesh-prep and dynamic/shadow culling
/// jobs (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1; tools/asm/unity_cull_reorder.s).
/// Active on rendering clients only (!RuntimeGate.IsHeadless), controlled by Settings.FastUnityCoreLoops:
/// 1. Unity.PrepareMeshNoDupFlatten (RVA 0x506038, 4B jmp short -> 0x506049): skips an exact
///    duplicate read-only BaseRenderer::CanFlattenSharedMaterialData&lt;1&gt; call inside
///    PrepareMeshRenderNodes&lt;1&gt; without modifying the call or its return address (0x50603C..0x506048).
/// 2. Unity.CullDynamicLodFirst (RVA 0x3C3DB1, 70B): checks L2-resident LODDataArray visibility
///    before dereferencing cold BaseRenderer+0x108 (forceRenderingOff) in CullDynamicObjectsJob.
/// 3. Unity.ShadowKernel8LodFirst (RVA 0x411B82, 79B): same lossless LOD-first reorder in
///    ProcessShadowCasterNodeVisibilityAndCullWithoutUmbra_Kernel&lt;0,8&gt;.
/// 4. Unity.ShadowKernel12LodFirst (RVA 0x412582, 79B): same lossless LOD-first reorder in
///    ProcessShadowCasterNodeVisibilityAndCullWithoutUmbra_Kernel&lt;0,12&gt;.
/// </summary>
internal static class UnityCullReorderPatches
{
    // 1. PrepareMeshRenderNodes<1> RVA 0x506038..0x50603B (4 bytes; jmp short +0x11 -> 0x506049,
    //    leaving call 0x3825C0 and its return address 0x506041..0x506048 untouched)
    internal const long PrepareMeshNoDupFlattenRva = 0x506038;

    internal static readonly byte[] PrepareMeshNoDupFlattenOriginal =
    {
        0x48, 0x8D, 0x4E, 0x38,
    };

    // tools/asm/unity_cull_reorder.s -> prepare_mesh_skip..prepare_mesh_skip_end (4 bytes)
    internal static readonly byte[] PrepareMeshNoDupFlattenReplacement =
    {
        0xEB, 0x0F, 0x90, 0x90,
    };

    // 2. CullDynamicObjectsJob RVA 0x3C3DB1..0x3C3DF6 (70 bytes)
    internal const long CullDynamicLodFirstRva = 0x3C3DB1;

    internal static readonly byte[] CullDynamicLodFirstOriginal =
    {
        0x48, 0x8B, 0x42, 0xEC, 0x48, 0x85, 0xC0, 0x74, 0x4C, 0x41, 0x0F, 0xBA, 0xE0, 0x1D, 0x72, 0x45,
        0x44, 0x38, 0xB8, 0x08, 0x01, 0x00, 0x00, 0x75, 0x3C, 0x41, 0xF7, 0xC0, 0xFF, 0xFF, 0xFF, 0x0F,
        0x74, 0x24, 0x0F, 0xB7, 0x42, 0xFC, 0x41, 0x81, 0xE0, 0xFF, 0xFF, 0xFF, 0x0F, 0x48, 0x8D, 0x0C,
        0x40, 0x49, 0x8B, 0x83, 0xB8, 0x01, 0x00, 0x00, 0x48, 0x8B, 0x04, 0xC8, 0x41, 0x0F, 0xB6, 0x0C,
        0x00, 0x84, 0x4A, 0xFE, 0x74, 0x0F,
    };

    // tools/asm/unity_cull_reorder.s -> cull_dynamic_lod_first..cull_dynamic_lod_first_end (70 bytes)
    internal static readonly byte[] CullDynamicLodFirstReplacement =
    {
        0x48, 0x83, 0x7A, 0xEC, 0x00, 0x74, 0x4E, 0x41, 0x0F, 0xBA, 0xE0, 0x1D, 0x72, 0x47, 0x41, 0x81,
        0xE0, 0xFF, 0xFF, 0xFF, 0x0F, 0x74, 0x1D, 0x0F, 0xB7, 0x42, 0xFC, 0x48, 0x8D, 0x0C, 0x40, 0x49,
        0x8B, 0x83, 0xB8, 0x01, 0x00, 0x00, 0x48, 0x8B, 0x04, 0xC8, 0x41, 0x0F, 0xB6, 0x0C, 0x00, 0x84,
        0x4A, 0xFE, 0x74, 0x21, 0x48, 0x8B, 0x42, 0xEC, 0x44, 0x38, 0xB8, 0x08, 0x01, 0x00, 0x00, 0x75,
        0x14, 0x0F, 0x1F, 0x44, 0x00, 0x00,
    };

    // 3. ProcessShadowCasterNodeVisibilityAndCullWithoutUmbra_Kernel<0,8> RVA 0x411B82..0x411BD0 (79 bytes)
    internal const long ShadowKernel8LodFirstRva = 0x411B82;

    internal static readonly byte[] ShadowKernel8LodFirstOriginal =
    {
        0x48, 0x8B, 0x42, 0xEC, 0x48, 0x85, 0xC0, 0x0F, 0x84, 0x39, 0x01, 0x00, 0x00, 0x41, 0x0F, 0xBA,
        0xE0, 0x1D, 0x0F, 0x82, 0x2E, 0x01, 0x00, 0x00, 0x80, 0xB8, 0x08, 0x01, 0x00, 0x00, 0x00, 0x0F,
        0x85, 0x21, 0x01, 0x00, 0x00, 0x41, 0xF7, 0xC0, 0xFF, 0xFF, 0xFF, 0x0F, 0x74, 0x21, 0x0F, 0xB7,
        0x42, 0xFC, 0x41, 0x81, 0xE0, 0xFF, 0xFF, 0xFF, 0x0F, 0x48, 0x8D, 0x04, 0x40, 0x49, 0x8B, 0x04,
        0xC6, 0x41, 0x0F, 0xB6, 0x0C, 0x00, 0x84, 0x4A, 0xFE, 0x0F, 0x84, 0xF7, 0x00, 0x00, 0x00,
    };

    // tools/asm/unity_cull_reorder.s -> shadow_kernel8_lod_first..shadow_kernel8_lod_first_end (79 bytes)
    internal static readonly byte[] ShadowKernel8LodFirstReplacement =
    {
        0x48, 0x83, 0x7A, 0xEC, 0x00, 0x0F, 0x84, 0x3B, 0x01, 0x00, 0x00, 0x41, 0x0F, 0xBA, 0xE0, 0x1D,
        0x0F, 0x82, 0x30, 0x01, 0x00, 0x00, 0x41, 0x81, 0xE0, 0xFF, 0xFF, 0xFF, 0x0F, 0x74, 0x1A, 0x0F,
        0xB7, 0x42, 0xFC, 0x48, 0x8D, 0x04, 0x40, 0x49, 0x8B, 0x04, 0xC6, 0x41, 0x0F, 0xB6, 0x0C, 0x00,
        0x84, 0x4A, 0xFE, 0x0F, 0x84, 0x0D, 0x01, 0x00, 0x00, 0x48, 0x8B, 0x42, 0xEC, 0x80, 0xB8, 0x08,
        0x01, 0x00, 0x00, 0x00, 0x0F, 0x85, 0xFC, 0x00, 0x00, 0x00, 0x0F, 0x1F, 0x44, 0x00, 0x00,
    };

    // 4. ProcessShadowCasterNodeVisibilityAndCullWithoutUmbra_Kernel<0,12> RVA 0x412582..0x4125D0 (79 bytes)
    internal const long ShadowKernel12LodFirstRva = 0x412582;

    internal static readonly byte[] ShadowKernel12LodFirstOriginal =
    {
        0x48, 0x8B, 0x42, 0xEC, 0x48, 0x85, 0xC0, 0x0F, 0x84, 0x96, 0x01, 0x00, 0x00, 0x41, 0x0F, 0xBA,
        0xE0, 0x1D, 0x0F, 0x82, 0x8B, 0x01, 0x00, 0x00, 0x80, 0xB8, 0x08, 0x01, 0x00, 0x00, 0x00, 0x0F,
        0x85, 0x7E, 0x01, 0x00, 0x00, 0x41, 0xF7, 0xC0, 0xFF, 0xFF, 0xFF, 0x0F, 0x74, 0x21, 0x0F, 0xB7,
        0x42, 0xFC, 0x41, 0x81, 0xE0, 0xFF, 0xFF, 0xFF, 0x0F, 0x48, 0x8D, 0x04, 0x40, 0x49, 0x8B, 0x04,
        0xC6, 0x41, 0x0F, 0xB6, 0x0C, 0x00, 0x84, 0x4A, 0xFE, 0x0F, 0x84, 0x54, 0x01, 0x00, 0x00,
    };

    // tools/asm/unity_cull_reorder.s -> shadow_kernel12_lod_first..shadow_kernel12_lod_first_end (79 bytes)
    internal static readonly byte[] ShadowKernel12LodFirstReplacement =
    {
        0x48, 0x83, 0x7A, 0xEC, 0x00, 0x0F, 0x84, 0x98, 0x01, 0x00, 0x00, 0x41, 0x0F, 0xBA, 0xE0, 0x1D,
        0x0F, 0x82, 0x8D, 0x01, 0x00, 0x00, 0x41, 0x81, 0xE0, 0xFF, 0xFF, 0xFF, 0x0F, 0x74, 0x1A, 0x0F,
        0xB7, 0x42, 0xFC, 0x48, 0x8D, 0x04, 0x40, 0x49, 0x8B, 0x04, 0xC6, 0x41, 0x0F, 0xB6, 0x0C, 0x00,
        0x84, 0x4A, 0xFE, 0x0F, 0x84, 0x6A, 0x01, 0x00, 0x00, 0x48, 0x8B, 0x42, 0xEC, 0x80, 0xB8, 0x08,
        0x01, 0x00, 0x00, 0x00, 0x0F, 0x85, 0x59, 0x01, 0x00, 0x00, 0x0F, 0x1F, 0x44, 0x00, 0x00,
    };

    private sealed class InlinePatchSlot
    {
        public readonly string Name;
        public readonly long Rva;
        public readonly byte[] Original;
        public readonly byte[] Replacement;

        public NativePatchEngine.BytePatch? Patch;
        public bool Failed;

        public InlinePatchSlot(string name, long rva, byte[] original, byte[] replacement)
        {
            Name = name;
            Rva = rva;
            Original = original;
            Replacement = replacement;
        }

        public void Sync(IntPtr unityBase, bool enable, ManualLogSource log)
        {
            if (!enable)
            {
                if (Patch != null && Patch.Applied && Patch.SetEnabled(false, log))
                    LogState(log, enabled: false);
                return;
            }

            if (Failed)
                return;

            if (Patch == null)
            {
                IntPtr target = new IntPtr(unityBase.ToInt64() + Rva);
                if (!NativePatchEngine.VerifyBytes(target, Original))
                {
                    log.LogWarning($"[UnityCullReorderPatches] Original byte mismatch for '{Name}' at RVA 0x{Rva:X}; skipping.");
                    Failed = true;
                    return;
                }

                Patch = new NativePatchEngine.BytePatch(Name, target, Original, Replacement);
            }

            if (!Patch.Applied && Patch.SetEnabled(true, log))
                LogState(log, enabled: true);
        }

        public void Shutdown(ManualLogSource log)
        {
            if (Patch != null && Patch.Applied)
                Patch.SetEnabled(false, log);
            Patch = null;
            Failed = false;
        }

        private void LogState(ManualLogSource log, bool enabled)
        {
            if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
                log.LogInfo($"[UnityCullReorderPatches] {Name}: {(enabled ? "ON" : "OFF")} (RVA 0x{Rva:X})");
        }
    }

    private static readonly InlinePatchSlot[] Slots =
    {
        new("Unity.PrepareMeshNoDupFlatten", PrepareMeshNoDupFlattenRva, PrepareMeshNoDupFlattenOriginal, PrepareMeshNoDupFlattenReplacement),
        new("Unity.CullDynamicLodFirst", CullDynamicLodFirstRva, CullDynamicLodFirstOriginal, CullDynamicLodFirstReplacement),
        new("Unity.ShadowKernel8LodFirst", ShadowKernel8LodFirstRva, ShadowKernel8LodFirstOriginal, ShadowKernel8LodFirstReplacement),
        new("Unity.ShadowKernel12LodFirst", ShadowKernel12LodFirstRva, ShadowKernel12LodFirstOriginal, ShadowKernel12LodFirstReplacement),
    };

    private static bool _ready;
    private static int _loggedAppliedCount = -1;

    internal static void Init(ManualLogSource log)
    {
        _loggedAppliedCount = -1;
        if (RuntimeGate.IsHeadless)
        {
            _ready = false;
            return;
        }

        _ready = BuildVerifier.UnityPlayerMatched && BuildVerifier.UnityPlayerBase != IntPtr.Zero && NativeBridge.Available;
    }

    internal static void Apply(ManualLogSource log)
    {
        if (!_ready || RuntimeGate.IsHeadless)
            return;

        IntPtr unityBase = BuildVerifier.UnityPlayerBase;
        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastUnityCoreLoops);

        int applied = 0;
        for (int i = 0; i < Slots.Length; i++)
        {
            Slots[i].Sync(unityBase, want, log);
            if (Slots[i].Patch != null && Slots[i].Patch!.Applied)
                applied++;
        }

        if (applied != _loggedAppliedCount && (_loggedAppliedCount >= 0 || applied > 0))
        {
            _loggedAppliedCount = applied;
            log.LogInfo($"[UnityCullReorderPatches] Culling LOD-first & PrepareMesh dedup: {(applied > 0 ? $"ON ({applied}/{Slots.Length})" : "OFF")}");
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        for (int i = Slots.Length - 1; i >= 0; i--)
            Slots[i].Shutdown(log);
        _ready = false;
        _loggedAppliedCount = -1;
    }
}
