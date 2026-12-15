using System;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using EngineFixes.Systems;

namespace EngineFixes.NativePatches;

/// <summary>
/// Stop-the-world native replacement v3 for the perspective loop of
/// UnityPlayer!LODGroupManager::CalculateLODMasks (RVA 0x4FC7C0 -> resume 0x4FC872;
/// tools/asm/lod_loop_v3.s + Native/lodloop.c), controlled by Settings.FastUnityLodLoopV2.
///
/// Uses a 152-byte zero-VEX trampoline calling EngineFixesLodLoopV3Avx2 / EngineFixesLodLoopV3Sse2
/// in EngineFixesNative.dll with:
/// - A1 multi-manager guard (this == *(UnityPlayer + 0x1CF96A0)) on BOTH LodLoopV3 and
///   RemoveLODGroup swap-remove sync (RVA 0x4FD7A0; tools/asm/lod_remove_sync.s).
/// - 3-cache-line descriptor prefetch (+0x00, +0x40, +0x60), dense-chunk linear streaming,
///   4-wide -ffp-contract=off dist2/maxDistance SIMD, branchless 8-lane AVX2 (or 4+4 SSE2)
///   lodDistances[] selection, and unified sqrt-free CrossFade/None + inline SpeedTree/Animated.
/// </summary>
internal static class UnityLodLoopV2Patch
{
    internal const long TargetRva = 0x4FC7C0;
    internal const long BackRva = 0x4FC872;
    internal const long MaskRva = 0x4FC400;
    internal const long SqrtRva = 0x18343FC;
    internal const long GlobalMgrRva = 0x1CF96A0;

    internal static readonly byte[] Original =
    {
        0x4C, 0x8B, 0x6E, 0x08, 0x4A, 0x8D, 0x04, 0x03, 0x4C, 0x03, 0xEF, 0x48, 0x89, 0x84, 0x24, 0xB0,
        0x00, 0x00, 0x00,
    };

    // tools/asm/lod_loop_v3.s -> lod_loop_v3_trampoline..lod_loop_v3_end (152 bytes)
    internal static readonly byte[] RoutineV3 =
    {
        0x48, 0x83, 0xEC, 0x60, 0x48, 0x89, 0x74, 0x24, 0x20, 0x4C, 0x89, 0x64, 0x24, 0x28, 0x48, 0x8B,
        0x84, 0x24, 0x08, 0x01, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x30, 0x48, 0x8D, 0x45, 0xFC, 0x48,
        0x89, 0x44, 0x24, 0x38, 0x4C, 0x89, 0x74, 0x24, 0x40, 0xF3, 0x0F, 0x11, 0x74, 0x24, 0x48, 0xF3,
        0x0F, 0x11, 0x7C, 0x24, 0x4C, 0x41, 0x0F, 0xB6, 0xC7, 0x89, 0x44, 0x24, 0x50, 0x48, 0x8B, 0x15,
        0x4C, 0x00, 0x00, 0x00, 0x48, 0x89, 0x54, 0x24, 0x58, 0x31, 0xC0, 0x48, 0x85, 0xD2, 0x74, 0x17,
        0x4C, 0x8B, 0x42, 0x08, 0x4D, 0x85, 0xC0, 0x74, 0x0E, 0x4D, 0x8B, 0x08, 0x4D, 0x85, 0xC9, 0x74,
        0x06, 0x4C, 0x39, 0xCE, 0x0F, 0x94, 0xC0, 0x89, 0x44, 0x24, 0x54, 0x48, 0x8D, 0x4C, 0x24, 0x20,
        0xFF, 0x15, 0x0A, 0x00, 0x00, 0x00, 0x48, 0x83, 0xC4, 0x60, 0xFF, 0x25, 0x08, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal const int V3FnSlot = 0x80;
    internal const int V3BackSlot = 0x88;
    internal const int V3RuntimeSlot = 0x90;

    // Companion out-of-band bitset swap-remove sync cave on UnityPlayer!LODGroupManager::RemoveLODGroup
    // (RVA 0x4FD7A0 -> resume 0x4FD7A5; tools/asm/lod_remove_sync.s). Installed BEFORE the loop v3
    // cave (followed by StaticLodCuller.ResyncForcedBits) and removed AFTER it so despawning/disabling
    // any LODGroup can never leak or shift forced-cull bits onto unrelated slots. Guarded on
    // this == *(UnityPlayer + 0x1CF96A0) so secondary Terrain tree LODGroupManagers never mutate bits.
    internal const long RemoveTargetRva = 0x4FD7A0;
    internal const long RemoveBackRva = 0x4FD7A5;

    internal static readonly byte[] RemoveOriginal =
    {
        0x48, 0x8B, 0x5C, 0x24, 0x70,
    };

    // tools/asm/lod_remove_sync.s -> lod_remove_sync..lod_remove_sync_end (192 bytes)
    internal static readonly byte[] RemoveRoutine =
    {
        0x4C, 0x8B, 0x15, 0xB1, 0x00, 0x00, 0x00, 0x4D, 0x85, 0xD2, 0x0F, 0x84, 0x87, 0x00, 0x00, 0x00,
        0x49, 0x8B, 0x02, 0x48, 0x85, 0xC0, 0x74, 0x7F, 0x48, 0x39, 0xC7, 0x75, 0x7A, 0x4C, 0x8B, 0x15,
        0x8C, 0x00, 0x00, 0x00, 0x4D, 0x85, 0xD2, 0x74, 0x6E, 0x45, 0x8B, 0x5A, 0x04, 0x4D, 0x85, 0xDB,
        0x74, 0x65, 0x4D, 0x8B, 0x52, 0x08, 0x4D, 0x85, 0xD2, 0x74, 0x5C, 0x48, 0x8B, 0x47, 0x18, 0x45,
        0x31, 0xC0, 0x4C, 0x39, 0xD8, 0x73, 0x21, 0x49, 0x89, 0xC1, 0x49, 0xC1, 0xE9, 0x03, 0x89, 0xC1,
        0x83, 0xE1, 0x07, 0xBA, 0x01, 0x00, 0x00, 0x00, 0xD3, 0xE2, 0x47, 0x0F, 0xB6, 0x04, 0x0A, 0x41,
        0x21, 0xD0, 0xF6, 0xD2, 0x43, 0x20, 0x14, 0x0A, 0x49, 0x39, 0xC7, 0x73, 0x2A, 0x4D, 0x39, 0xDF,
        0x73, 0x25, 0x4D, 0x89, 0xF9, 0x49, 0xC1, 0xE9, 0x03, 0x44, 0x89, 0xF9, 0x83, 0xE1, 0x07, 0xBA,
        0x01, 0x00, 0x00, 0x00, 0xD3, 0xE2, 0x45, 0x85, 0xC0, 0x74, 0x06, 0x43, 0x08, 0x14, 0x0A, 0xEB,
        0x06, 0xF6, 0xD2, 0x43, 0x20, 0x14, 0x0A, 0x48, 0x8B, 0x5C, 0x24, 0x70, 0xFF, 0x25, 0x06, 0x00,
        0x00, 0x00, 0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal const int RemoveBackSlot = 0xA8;
    internal const int RemoveCellSlot = 0xB0;
    internal const int RemoveGlobalMgrSlot = 0xB8;

    private static NativePatchEngine.BytePatch? _patch;
    private static NativePatchEngine.BytePatch? _removePatch;
    private static IntPtr _caveAddress;
    private static IntPtr _removeCaveAddress;
    private static IntPtr _counterCell;
    private static IntPtr _runtimeCell;
    private static IntPtr _v3FnAddress;
    private static bool _usesAvx2;
    private static bool _ready;
    private static bool _failed;
    private static bool _loggedOn;

    internal static bool Applied => _patch != null && _patch.Applied && _removePatch != null && _removePatch.Applied;

    internal static void Init(ManualLogSource log)
    {
        _patch = null;
        _removePatch = null;
        _caveAddress = IntPtr.Zero;
        _removeCaveAddress = IntPtr.Zero;
        _counterCell = IntPtr.Zero;
        _runtimeCell = IntPtr.Zero;
        _v3FnAddress = IntPtr.Zero;
        _usesAvx2 = false;
        _failed = false;
        _loggedOn = false;

        bool envOk = BuildVerifier.UnityPlayerMatched && BuildVerifier.UnityPlayerBase != IntPtr.Zero && NativeBridge.Available;
        if (!envOk)
        {
            _ready = false;
            if (Settings.FastUnityLodLoopV2 != null)
            {
                string reason = !NativeBridge.Available
                    ? "EngineFixesNative.dll unavailable"
                    : "UnityPlayer.dll build mismatch";
                RuntimeGate.MarkUnavailable(Settings.FastUnityLodLoopV2, reason);
            }
            return;
        }

        _v3FnAddress = NativeBridge.GetLodLoopV3Address(out _usesAvx2);
        if (_v3FnAddress == IntPtr.Zero)
        {
            _ready = false;
            log.LogWarning("[UnityLodLoopV2Patch] Native LOD loop v3 export not found in EngineFixesNative.dll; skipping.");
            if (Settings.FastUnityLodLoopV2 != null)
                RuntimeGate.MarkUnavailable(Settings.FastUnityLodLoopV2, "EngineFixesNative.dll missing LOD loop v3 export");
            return;
        }

        _ready = true;
    }

    internal static void Apply(ManualLogSource log)
    {
        if (!_ready)
            return;

        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastUnityLodLoopV2);
        string isa = _usesAvx2 ? "AVX2" : "SSE2";

        if (!want)
        {
            bool loopWasOn = _patch != null && _patch.Applied;
            if (loopWasOn)
                _patch!.SetEnabled(false, log);
            if (_removePatch != null && _removePatch.Applied)
                _removePatch.SetEnabled(false, log);

            if ((loopWasOn || _loggedOn) && !Applied)
            {
                _loggedOn = false;
                log.LogInfo($"[UnityLodLoopV2Patch] LOD loop v3 ({isa}): OFF");
            }
            return;
        }

        if (_failed)
            return;

        if (_patch == null || _removePatch == null)
        {
            IntPtr unityBase = BuildVerifier.UnityPlayerBase;
            long unityBaseAddr = unityBase.ToInt64();
            IntPtr target = new IntPtr(unityBaseAddr + TargetRva);
            IntPtr removeTarget = new IntPtr(unityBaseAddr + RemoveTargetRva);
            long globalMgrSlotAddr = unityBaseAddr + GlobalMgrRva;

            if (!NativePatchEngine.VerifyBytes(target, Original))
            {
                log.LogWarning($"[UnityLodLoopV2Patch] Original byte mismatch at RVA 0x{TargetRva:X}; skipping.");
                _failed = true;
                return;
            }

            if (!NativePatchEngine.VerifyBytes(removeTarget, RemoveOriginal))
            {
                log.LogWarning($"[UnityLodLoopV2Patch] RemoveLODGroup byte mismatch at RVA 0x{RemoveTargetRva:X}; skipping.");
                _failed = true;
                return;
            }

            if (_counterCell == IntPtr.Zero)
            {
                _counterCell = LodGroupNative.EnsureBitsetControl(target);
                if (_counterCell == IntPtr.Zero)
                {
                    log.LogError("[UnityLodLoopV2Patch] Failed to allocate LodGroupNative bitset control block; skipping.");
                    _failed = true;
                    return;
                }
            }

            if (_runtimeCell == IntPtr.Zero)
            {
                IntPtr rtCell = NativePatchEngine.AllocateNearData("Unity.LodLoopV3.Runtime", target, 32);
                if (rtCell == IntPtr.Zero)
                {
                    log.LogError("[UnityLodLoopV2Patch] Failed to allocate LodLoopV3Runtime block; skipping.");
                    _failed = true;
                    return;
                }

                // LodLoopV3Runtime (32B): { bitsetControl, globalMgrSlot, sqrtNegFn, maskSlowFn }
                Marshal.WriteInt64(rtCell, 0x00, _counterCell.ToInt64());
                Marshal.WriteInt64(rtCell, 0x08, globalMgrSlotAddr);
                Marshal.WriteInt64(rtCell, 0x10, unityBaseAddr + SqrtRva);
                Marshal.WriteInt64(rtCell, 0x18, unityBaseAddr + MaskRva);
                Thread.MemoryBarrier();
                _runtimeCell = rtCell;
            }

            if (_removePatch == null)
            {
                byte[] removeRoutine = (byte[])RemoveRoutine.Clone();
                NativePatchEngine.WriteUInt64(removeRoutine, RemoveBackSlot, unchecked((ulong)(unityBaseAddr + RemoveBackRva)));
                NativePatchEngine.WriteUInt64(removeRoutine, RemoveCellSlot, unchecked((ulong)_counterCell.ToInt64()));
                NativePatchEngine.WriteUInt64(removeRoutine, RemoveGlobalMgrSlot, unchecked((ulong)globalMgrSlotAddr));

                IntPtr removeCave = NativePatchEngine.AllocateNearCave("Unity.LodRemoveSync", removeTarget, removeRoutine);
                if (removeCave == IntPtr.Zero)
                {
                    log.LogError("[UnityLodLoopV2Patch] Failed to allocate RemoveLODGroup bitset-sync cave; skipping.");
                    _failed = true;
                    return;
                }

                _removeCaveAddress = removeCave;
                byte[] removeJump = NativePatchEngine.MakeRel32Jump(removeTarget, removeCave, RemoveOriginal.Length);
                _removePatch = new NativePatchEngine.BytePatch("Unity.LodRemoveSync", removeTarget, RemoveOriginal, removeJump);
            }

            if (_patch == null)
            {
                byte[] routine = (byte[])RoutineV3.Clone();
                NativePatchEngine.WriteUInt64(routine, V3FnSlot, unchecked((ulong)_v3FnAddress.ToInt64()));
                NativePatchEngine.WriteUInt64(routine, V3BackSlot, unchecked((ulong)(unityBaseAddr + BackRva)));
                NativePatchEngine.WriteUInt64(routine, V3RuntimeSlot, unchecked((ulong)_runtimeCell.ToInt64()));

                string caveName = _usesAvx2 ? "Unity.LodLoopV3.AVX2" : "Unity.LodLoopV3.SSE2";
                IntPtr caveAddr = NativePatchEngine.AllocateNearCave(caveName, target, routine);
                if (caveAddr == IntPtr.Zero)
                {
                    log.LogError($"[UnityLodLoopV2Patch] Failed to allocate cave '{caveName}'; skipping.");
                    _failed = true;
                    return;
                }

                _caveAddress = caveAddr;
                byte[] jump = NativePatchEngine.MakeRel32Jump(target, caveAddr, Original.Length);
                _patch = new NativePatchEngine.BytePatch("Unity.LodLoopV3", target, Original, jump);
            }
        }

        if (!_removePatch.Applied)
        {
            if (!_removePatch.SetEnabled(true, log))
                return;
            // Rebuild bitset from StaticLodCuller's live forced groups after RemoveLODGroup sync is active
            // so any swap-removes that happened while FastUnityLodLoopV2 was OFF cannot leave stale bits.
            StaticLodCuller.ResyncForcedBits();
        }

        if (!_patch.Applied)
        {
            if (!_patch.SetEnabled(true, log))
            {
                _removePatch.SetEnabled(false, log);
                return;
            }

            if (!_loggedOn)
            {
                _loggedOn = true;
                bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
                if (detailed)
                    log.LogInfo($"[UnityLodLoopV2Patch] LOD loop v3 ({isa}): ON (RVA 0x{TargetRva:X}, cave=0x{_caveAddress.ToInt64():X}, fn=0x{_v3FnAddress.ToInt64():X}, removeSync=0x{_removeCaveAddress.ToInt64():X}, runtime=0x{_runtimeCell.ToInt64():X})");
                else
                    log.LogInfo($"[UnityLodLoopV2Patch] LOD loop v3 ({isa}): ON");
            }
        }
    }

    /// <summary>
    /// Enforces the pairing invariant between Unity.LodLoopV3 and Unity.LodRemoveSync after a
    /// batched native commit (in case a per-site fallback partially succeeded/failed).
    /// </summary>
    internal static void ReconcilePostBatch(ManualLogSource log)
    {
        bool loopOn = _patch != null && _patch.Applied;
        bool removeOn = _removePatch != null && _removePatch.Applied;

        if (loopOn && !removeOn)
        {
            log.LogWarning("[UnityLodLoopV2Patch] Unity.LodRemoveSync failed to commit; disabling Unity.LodLoopV3 to preserve bitset consistency.");
            _patch!.SetEnabled(false, log);
            _loggedOn = false;
        }
        else if (removeOn && !loopOn)
        {
            _removePatch!.SetEnabled(false, log);
            _loggedOn = false;
        }
        else if (_loggedOn && !Applied)
        {
            _loggedOn = false;
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        if (_patch != null && _patch.Applied)
            _patch.SetEnabled(false, log);
        if (_removePatch != null && _removePatch.Applied)
            _removePatch.SetEnabled(false, log);
        _patch = null;
        _removePatch = null;
        _caveAddress = IntPtr.Zero;
        _removeCaveAddress = IntPtr.Zero;
        _counterCell = IntPtr.Zero;
        _runtimeCell = IntPtr.Zero;
        _v3FnAddress = IntPtr.Zero;
        _usesAvx2 = false;
        _ready = false;
        _failed = false;
        _loggedOn = false;
    }
}
