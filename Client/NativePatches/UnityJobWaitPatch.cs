using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEngine;

namespace EngineFixes.NativePatches;

/// <summary>
/// Controls Unity's job system waiting, work-stealing fences, and worker threads:
/// 1. FastUnityJobWait (native patches in UnityPlayer!ujob_wait_for / lane_try_steal /
///    handle_ring_t::try_dequeue / lane_guts):
///    - Unity.UjobWaitSpin (RVA 0x57970E; tools/asm/ujob_wait_spin.s): caches the QPC spin tick
///      budget in a shared RW cell instead of re-reading BootConfig/sscanf on every wait, with 8x
///      PAUSE backoff and live updates from Settings.JobWaitSpinUs.
///    - Unity.TryDequeueTso (RVA 0x5779D6) & Unity.LaneTryStealTso (RVA 0x578007): 5-byte NOPs
///      over redundant Chase-Lev Load(top)->Load(bottom) `lock or dword [rsp], 0` fences on x86-64 TSO.
///    - Unity.LaneGutsEmptyFast (RVA 0x578460; tools/asm/ujob_lane_guts.s): skips bottom
///      decrement/publish stores and `lock or [rsp], r13d` when the owning lane is already empty.
///    - Unity.LaneGutsWorkerSpin (RVA 0x5785D7; tools/asm/ujob_worker_spin.s): bounded PAUSE
///      worker idle spin at esi == 9 (before the 10th final steal) for primary g_jobQueue workers
///      during focused in-raid gameplay on >8 logical-thread CPUs with InvariantTSC; live-gated
///      to 0 outside raids, on Alt-Tab, on Headless, or on A/B disable.
/// 2. JobWorkerThreads (managed JobsUtility.JobWorkerCount override when !RuntimeGate.DisabledAll):
///    saves the original JobsUtility.JobWorkerCount before overriding and restores it cleanly on
///    toggle, A/B disable, or Shutdown().
/// </summary>
internal static unsafe class UnityJobWaitPatch
{
    internal const long TargetRva = 0x57970E;
    internal const long QpcIatRva = 0x184A700;
    internal const long BackCmpRva = 0x579835;
    internal const long SleepRva = 0x57983E;

    internal const int QpcIatSlot = 0x88;
    internal const int BackCmpSlot = 0x90;
    internal const int SleepSlot = 0x98;
    internal const int CellSlot = 0xA0;

    internal const long TryDequeueTsoRva = 0x5779D6;
    internal const long LaneTryStealTsoRva = 0x578007;
    internal const long LaneGutsRva = 0x578460;
    internal const long LaneGutsNonEmptyRva = 0x578478;
    internal const long LaneGutsEmptyRva = 0x578588;

    internal const int LaneGutsNonEmptySlot = 0x38;
    internal const int LaneGutsEmptySlot = 0x40;

    internal const long GJobQueueRva = 0x1CF9850;
    internal const long WorkerSpinRva = 0x5785D7;
    internal const long WorkerSpinRetryPauseRva = 0x578699;
    internal const long WorkerSpinWakeResetRva = 0x578696;
    internal const long WorkerSpinSleepRva = 0x5785E4;
    internal const long WorkerSpinExitRva = 0x5786AF;

    internal const int WorkerSpinCtrlBlockSlot = 0xF8;
    internal const int WorkerSpinRetryPauseSlot = 0x100;
    internal const int WorkerSpinWakeResetSlot = 0x108;
    internal const int WorkerSpinSleepSlot = 0x110;
    internal const int WorkerSpinExitSlot = 0x118;

    private const long DefaultSpinNsRva = 0x1BFF938;
    private const ulong MaxSaneDefaultSpinNs = 50_000_000UL;
    private const ulong FallbackDefaultSpinNs = 100_000UL;

    internal static readonly byte[] Original =
    {
        0x33, 0xC0, 0x4D, 0x85, 0xED, 0x0F, 0x85, 0x07, 0x01, 0x00, 0x00, 0x48, 0x8D, 0x4D, 0xCF, 0x48,
        0x89, 0x45, 0xCF,
    };

    // lock or dword ptr [rsp], 0 -> 5-byte NOP (x86-64 TSO guarantees Load->Load ordering)
    internal static readonly byte[] TsoFenceOriginal =
    {
        0xF0, 0x83, 0x0C, 0x24, 0x00,
    };

    internal static readonly byte[] TsoFenceNop =
    {
        0x0F, 0x1F, 0x44, 0x00, 0x00,
    };

    // UnityPlayer!lane_guts RVA 0x578460..0x578477 (24 bytes)
    internal static readonly byte[] LaneGutsOriginal =
    {
        0x4C, 0x8B, 0x8F, 0x08, 0x01, 0x00, 0x00, 0x49, 0xFF, 0xC9, 0x4C, 0x89, 0x8F, 0x08, 0x01, 0x00,
        0x00, 0x4C, 0x89, 0x8F, 0x00, 0x01, 0x00, 0x00,
    };

    // tools/asm/ujob_lane_guts.s (72 bytes; slots at 0x38, 0x40)
    internal static readonly byte[] LaneGutsRoutine =
    {
        0x4C, 0x8B, 0x8F, 0x08, 0x01, 0x00, 0x00, 0x49, 0xFF, 0xC9, 0x4C, 0x89, 0xC8, 0x48, 0x2B, 0x87,
        0xC0, 0x00, 0x00, 0x00, 0x48, 0x3D, 0x00, 0x10, 0x00, 0x00, 0x73, 0x14, 0x4C, 0x89, 0x8F, 0x08,
        0x01, 0x00, 0x00, 0x4C, 0x89, 0x8F, 0x00, 0x01, 0x00, 0x00, 0xFF, 0x25, 0x08, 0x00, 0x00, 0x00,
        0xFF, 0x25, 0x0A, 0x00, 0x00, 0x00, 0x66, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // UnityPlayer!lane_guts RVA 0x5785D7..0x5785E3 (13 bytes)
    internal static readonly byte[] WorkerSpinOriginal =
    {
        0x8B, 0xC6, 0xFF, 0xC6, 0x83, 0xF8, 0x0A, 0x0F, 0x8C, 0xB5, 0x00, 0x00, 0x00,
    };

    // tools/asm/ujob_worker_spin.s (288 bytes; slots at 0xF8, 0x100, 0x108, 0x110, 0x118)
    internal static readonly byte[] WorkerSpinRoutine =
    {
        0x89, 0xF0, 0xFF, 0xC6, 0x83, 0xF8, 0x09, 0x0F, 0x8C, 0xCC, 0x00, 0x00, 0x00, 0x0F, 0x8F, 0xD2,
        0x00, 0x00, 0x00, 0x4C, 0x8B, 0x1D, 0xDE, 0x00, 0x00, 0x00, 0x4D, 0x8B, 0x03, 0x4D, 0x85, 0xC0,
        0x0F, 0x84, 0xB3, 0x00, 0x00, 0x00, 0x4D, 0x3B, 0x73, 0x08, 0x0F, 0x85, 0xA9, 0x00, 0x00, 0x00,
        0x41, 0x83, 0x7E, 0x3C, 0x00, 0x0F, 0x85, 0xB0, 0x00, 0x00, 0x00, 0x41, 0x8B, 0x46, 0x40, 0x41,
        0x3B, 0x46, 0x38, 0x0F, 0x87, 0x9C, 0x00, 0x00, 0x00, 0x39, 0x2F, 0x0F, 0x85, 0x8E, 0x00, 0x00,
        0x00, 0x0F, 0x31, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09, 0xD0, 0x49, 0x89, 0xC0, 0x45, 0x8B, 0x8E,
        0x00, 0x03, 0x00, 0x00, 0x4D, 0x8B, 0x96, 0x40, 0x03, 0x00, 0x00, 0x49, 0x8B, 0x06, 0x48, 0x8B,
        0x88, 0x00, 0x01, 0x00, 0x00, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3,
        0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3,
        0x90, 0xF3, 0x90, 0xF3, 0x90, 0x41, 0x83, 0x7E, 0x3C, 0x00, 0x75, 0x4F, 0x39, 0x2F, 0x75, 0x3F,
        0x45, 0x39, 0x8E, 0x00, 0x03, 0x00, 0x00, 0x75, 0x36, 0x4D, 0x39, 0x96, 0x40, 0x03, 0x00, 0x00,
        0x75, 0x2D, 0x49, 0x8B, 0x06, 0x48, 0x39, 0x88, 0x00, 0x01, 0x00, 0x00, 0x75, 0x21, 0x41, 0x8B,
        0x46, 0x40, 0x41, 0x3B, 0x46, 0x38, 0x77, 0x1D, 0x0F, 0x31, 0x48, 0xC1, 0xE2, 0x20, 0x48, 0x09,
        0xD0, 0x4C, 0x29, 0xC0, 0x49, 0x3B, 0x03, 0x72, 0x9C, 0xFF, 0x25, 0x21, 0x00, 0x00, 0x00, 0xFF,
        0x25, 0x23, 0x00, 0x00, 0x00, 0xFF, 0x25, 0x25, 0x00, 0x00, 0x00, 0xFF, 0x25, 0x27, 0x00, 0x00,
        0x00, 0x0F, 0x1F, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // tools/asm/ujob_wait_spin.s (168 bytes; slots at 0x88, 0x90, 0x98, 0xA0)
    internal static readonly byte[] Routine =
    {
        0x48, 0x8B, 0x05, 0x99, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x10, 0x48, 0x85, 0xD2, 0x74, 0x6B, 0x4D,
        0x85, 0xED, 0x75, 0x36, 0x31, 0xC0, 0x48, 0x89, 0x45, 0xCF, 0x48, 0x8D, 0x4D, 0xCF, 0x48, 0x8B,
        0x05, 0x63, 0x00, 0x00, 0x00, 0xFF, 0x10, 0x48, 0x8B, 0x05, 0x72, 0x00, 0x00, 0x00, 0x48, 0x8B,
        0x10, 0x4C, 0x8B, 0x6D, 0xCF, 0x4D, 0x89, 0xEF, 0x4C, 0x89, 0xEF, 0x48, 0x01, 0xD7, 0x48, 0x19,
        0xC0, 0x48, 0x09, 0xC7, 0xFF, 0x25, 0x46, 0x00, 0x00, 0x00, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90,
        0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0xF3, 0x90, 0x31, 0xC0, 0x48, 0x89, 0x45, 0xD7,
        0x48, 0x8D, 0x4D, 0xD7, 0x48, 0x8B, 0x05, 0x1D, 0x00, 0x00, 0x00, 0xFF, 0x10, 0x4C, 0x8B, 0x7D,
        0xD7, 0x45, 0x31, 0xF6, 0xFF, 0x25, 0x16, 0x00, 0x00, 0x00, 0x45, 0x31, 0xF6, 0xFF, 0x25, 0x15,
        0x00, 0x00, 0x00, 0x0F, 0x1F, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // Native job-scheduler patch state (spin loop + TSO fence NOPs + lane_guts empty/worker-spin caves)
    private static NativePatchEngine.BytePatch? _patch;
    private static NativePatchEngine.BytePatch? _tryDequeueTsoPatch;
    private static NativePatchEngine.BytePatch? _laneTryStealTsoPatch;
    private static NativePatchEngine.BytePatch? _laneGutsPatch;
    private static NativePatchEngine.BytePatch? _workerSpinPatch;
    private static IntPtr _caveAddress;
    private static IntPtr _laneGutsCaveAddress;
    private static IntPtr _workerSpinCaveAddress;
    private static IntPtr _spinCell;
    private static IntPtr _workerSpinCtrlBlock;
    private static bool _nativeReady;
    private static bool _nativeFailed;
    private static bool _tsoInitialized;
    private static bool _workerSpinInitialized;
    private static bool _workerSpinFailed;
    private static int _loggedActiveCount;
    private static bool _defaultSpinObserved;
    private static ulong _defaultSpinNs;
    private static long _lastWrittenTicks = -1;
    private static bool _tscCalibrated;
    private static ulong _tscPerUs;
    private static ulong _lastObservedPrimaryCtrl;
    private static ulong _lastWrittenWorkerSpinTicks = ulong.MaxValue;
    private static volatile bool _hasFocus = true;

    // Managed JobsUtility.JobWorkerCount state
    private static int _maxWorkers;
    private static bool _hasOriginalWorkers;
    private static int _originalWorkers;
    private static bool _workersOverridden;
    private static int _appliedWorkers;
    private static bool _workerErrorLogged;

    internal static int ResolveWorkerSpinUs(int settingValue, int processorCount)
    {
        if (settingValue >= 0)
            return Math.Min(settingValue, 250);
        if (processorCount <= 8)
            return 0;
        if (processorCount <= 12)
            return 50;
        return 75;
    }

    internal static void OnApplicationFocus(bool hasFocus)
    {
        _hasFocus = hasFocus;
        SyncWorkerSpinTicks(log: null);
    }

    internal static void Init(ManualLogSource log)
    {
        _nativeReady = BuildVerifier.UnityPlayerMatched && BuildVerifier.UnityPlayerBase != IntPtr.Zero && NativeBridge.Available;
        _nativeFailed = false;
        _tsoInitialized = false;
        _workerSpinInitialized = false;
        _workerSpinFailed = false;
        _loggedActiveCount = 0;
        _lastWrittenTicks = -1;
        _tscCalibrated = false;
        _tscPerUs = 0UL;
        _lastObservedPrimaryCtrl = 0UL;
        _lastWrittenWorkerSpinTicks = ulong.MaxValue;
        _workerErrorLogged = false;

        try
        {
            _hasFocus = Application.isFocused;
        }
        catch
        {
            _hasFocus = true;
        }

        if (!_nativeReady)
        {
            string reason = !NativeBridge.Available
                ? "EngineFixesNative.dll unavailable"
                : "UnityPlayer.dll build mismatch";
            if (Settings.FastUnityJobWait != null)
                RuntimeGate.MarkUnavailable(Settings.FastUnityJobWait, reason);
            if (Settings.JobWaitSpinUs != null)
                RuntimeGate.MarkUnavailable(Settings.JobWaitSpinUs, reason);
            if (Settings.JobWorkerSpinUs != null)
                RuntimeGate.MarkUnavailable(Settings.JobWorkerSpinUs, reason);
        }
        else if (!RuntimeGate.IsHeadless && !NativeBridge.HasInvariantTsc && Settings.JobWorkerSpinUs != null)
        {
            RuntimeGate.MarkUnavailable(Settings.JobWorkerSpinUs, "disabled: CPU lacks InvariantTSC");
        }
    }

    private static void InitTsoPatches(ManualLogSource log)
    {
        if (_tsoInitialized)
            return;
        _tsoInitialized = true;

        IntPtr unityBase = BuildVerifier.UnityPlayerBase;

        IntPtr tdTarget = new IntPtr(unityBase.ToInt64() + TryDequeueTsoRva);
        if (NativePatchEngine.VerifyBytes(tdTarget, TsoFenceOriginal))
        {
            _tryDequeueTsoPatch = new NativePatchEngine.BytePatch("Unity.TryDequeueTso", tdTarget, TsoFenceOriginal, TsoFenceNop);
        }
        else
        {
            log.LogWarning($"[UnityJobWaitPatch] Byte mismatch at handle_ring_t::try_dequeue RVA 0x{TryDequeueTsoRva:X}; skipping.");
        }

        IntPtr ltsTarget = new IntPtr(unityBase.ToInt64() + LaneTryStealTsoRva);
        if (NativePatchEngine.VerifyBytes(ltsTarget, TsoFenceOriginal))
        {
            _laneTryStealTsoPatch = new NativePatchEngine.BytePatch("Unity.LaneTryStealTso", ltsTarget, TsoFenceOriginal, TsoFenceNop);
        }
        else
        {
            log.LogWarning($"[UnityJobWaitPatch] Byte mismatch at lane_try_steal RVA 0x{LaneTryStealTsoRva:X}; skipping.");
        }

        IntPtr lgTarget = new IntPtr(unityBase.ToInt64() + LaneGutsRva);
        if (NativePatchEngine.VerifyBytes(lgTarget, LaneGutsOriginal))
        {
            byte[] lgCode = (byte[])LaneGutsRoutine.Clone();
            NativePatchEngine.WriteUInt64(lgCode, LaneGutsNonEmptySlot, unchecked((ulong)(unityBase.ToInt64() + LaneGutsNonEmptyRva)));
            NativePatchEngine.WriteUInt64(lgCode, LaneGutsEmptySlot, unchecked((ulong)(unityBase.ToInt64() + LaneGutsEmptyRva)));
            IntPtr lgCave = NativePatchEngine.AllocateNearCave("Unity.LaneGutsEmptyFast", lgTarget, lgCode);
            if (lgCave != IntPtr.Zero)
            {
                _laneGutsCaveAddress = lgCave;
                byte[] lgJump = NativePatchEngine.MakeRel32Jump(lgTarget, lgCave, LaneGutsOriginal.Length);
                _laneGutsPatch = new NativePatchEngine.BytePatch("Unity.LaneGutsEmptyFast", lgTarget, LaneGutsOriginal, lgJump);
            }
            else
            {
                log.LogError("[UnityJobWaitPatch] Failed to allocate cave for LaneGutsEmptyFast; skipping.");
            }
        }
        else
        {
            log.LogWarning($"[UnityJobWaitPatch] Byte mismatch at lane_guts RVA 0x{LaneGutsRva:X}; skipping.");
        }
    }

    private static void InitWorkerSpinPatch(ManualLogSource log)
    {
        if (_workerSpinInitialized || _workerSpinFailed)
            return;
        if (RuntimeGate.IsHeadless || !NativeBridge.HasInvariantTsc)
            return;

        _workerSpinInitialized = true;

        IntPtr unityBase = BuildVerifier.UnityPlayerBase;
        IntPtr target = new IntPtr(unityBase.ToInt64() + WorkerSpinRva);
        if (!NativePatchEngine.VerifyBytes(target, WorkerSpinOriginal))
        {
            log.LogWarning($"[UnityJobWaitPatch] Byte mismatch at lane_guts worker spin RVA 0x{WorkerSpinRva:X}; skipping.");
            _workerSpinFailed = true;
            return;
        }

        if (_workerSpinCtrlBlock == IntPtr.Zero)
        {
            _workerSpinCtrlBlock = NativePatchEngine.AllocateNearData("Unity.LaneGutsWorkerSpin.Ctrl", target, 16);
            if (_workerSpinCtrlBlock == IntPtr.Zero)
            {
                log.LogError("[UnityJobWaitPatch] Failed to allocate control block for LaneGutsWorkerSpin; skipping.");
                _workerSpinFailed = true;
                return;
            }

            ulong* ctrl = (ulong*)_workerSpinCtrlBlock.ToPointer();
            Volatile.Write(ref ctrl[0], 0UL);
            Volatile.Write(ref ctrl[1], 0UL);
        }

        // Populate primaryCtrlPtr and initial budget (0 out of raid) BEFORE installing the jump.
        SyncWorkerSpinTicks(log);

        byte[] code = (byte[])WorkerSpinRoutine.Clone();
        NativePatchEngine.WriteUInt64(code, WorkerSpinCtrlBlockSlot, unchecked((ulong)_workerSpinCtrlBlock.ToInt64()));
        NativePatchEngine.WriteUInt64(code, WorkerSpinRetryPauseSlot, unchecked((ulong)(unityBase.ToInt64() + WorkerSpinRetryPauseRva)));
        NativePatchEngine.WriteUInt64(code, WorkerSpinWakeResetSlot, unchecked((ulong)(unityBase.ToInt64() + WorkerSpinWakeResetRva)));
        NativePatchEngine.WriteUInt64(code, WorkerSpinSleepSlot, unchecked((ulong)(unityBase.ToInt64() + WorkerSpinSleepRva)));
        NativePatchEngine.WriteUInt64(code, WorkerSpinExitSlot, unchecked((ulong)(unityBase.ToInt64() + WorkerSpinExitRva)));

        IntPtr caveAddr = NativePatchEngine.AllocateNearCave("Unity.LaneGutsWorkerSpin", target, code);
        if (caveAddr == IntPtr.Zero)
        {
            log.LogError("[UnityJobWaitPatch] Failed to allocate cave for LaneGutsWorkerSpin; skipping.");
            _workerSpinFailed = true;
            return;
        }

        _workerSpinCaveAddress = caveAddr;
        byte[] jump = NativePatchEngine.MakeRel32Jump(target, caveAddr, WorkerSpinOriginal.Length);
        _workerSpinPatch = new NativePatchEngine.BytePatch("Unity.LaneGutsWorkerSpin", target, WorkerSpinOriginal, jump);
    }

    private static ulong TryReadPrimaryJobQueueCtrl()
    {
        IntPtr unityBase = BuildVerifier.UnityPlayerBase;
        if (!BuildVerifier.UnityPlayerMatched || unityBase == IntPtr.Zero
            || (ulong)(GJobQueueRva + 8) > BuildVerifier.UnityPlayerImageSize)
        {
            return 0UL;
        }

        IntPtr jobQueuePtr = *(IntPtr*)(unityBase.ToInt64() + GJobQueueRva);
        if (jobQueuePtr == IntPtr.Zero)
            return 0UL;

        return *(ulong*)(jobQueuePtr.ToInt64() + 0x20);
    }

    private static void ZeroWorkerSpinBudget()
    {
        if (_workerSpinCtrlBlock == IntPtr.Zero)
            return;

        ulong* ctrl = (ulong*)_workerSpinCtrlBlock.ToPointer();
        Volatile.Write(ref ctrl[0], 0UL);
        _lastWrittenWorkerSpinTicks = 0UL;
    }

    private static void SyncWorkerSpinTicks(ManualLogSource? log)
    {
        if (_workerSpinCtrlBlock == IntPtr.Zero)
            return;

        ulong* ctrl = (ulong*)_workerSpinCtrlBlock.ToPointer();

        if (_lastObservedPrimaryCtrl == 0UL)
        {
            ulong primaryCtrl = TryReadPrimaryJobQueueCtrl();
            if (primaryCtrl != 0UL)
            {
                _lastObservedPrimaryCtrl = primaryCtrl;
                Volatile.Write(ref ctrl[1], primaryCtrl);
            }
        }

        bool allowed = _nativeReady
            && !RuntimeGate.DisabledAll
            && !RuntimeGate.IsHeadless
            && NativeBridge.HasInvariantTsc
            && RuntimeGate.InRaid
            && _hasFocus
            && Settings.EnableNativePatches != null
            && Settings.FastUnityJobWait != null
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastUnityJobWait)
            && !RuntimeGate.IsUnavailable(Settings.JobWorkerSpinUs)
            && !RuntimeGate.IsFailed(Settings.JobWorkerSpinUs);

        int settingUs = Settings.JobWorkerSpinUs != null ? Settings.JobWorkerSpinUs.Value : -1;
        int resolvedUs = allowed ? ResolveWorkerSpinUs(settingUs, Environment.ProcessorCount) : 0;

        ulong desiredTicks = 0UL;
        if (resolvedUs > 0 && _lastObservedPrimaryCtrl != 0UL)
        {
            if (!_tscCalibrated)
            {
                _tscCalibrated = true;
                _tscPerUs = NativeBridge.CalibrateTscPerUs();
            }

            if (_tscPerUs > 0UL)
                desiredTicks = (ulong)resolvedUs * _tscPerUs;
        }

        if (_lastWrittenWorkerSpinTicks == desiredTicks && Volatile.Read(ref ctrl[0]) == desiredTicks)
            return;

        Volatile.Write(ref ctrl[0], desiredTicks);
        ulong prev = _lastWrittenWorkerSpinTicks;
        _lastWrittenWorkerSpinTicks = desiredTicks;

        if (log != null && (desiredTicks > 0UL || (prev != ulong.MaxValue && prev > 0UL)))
        {
            if (desiredTicks > 0UL)
                log.LogInfo($"[UnityJobWaitPatch] lane_guts worker idle spin = {resolvedUs} us ({desiredTicks} TSC ticks @ {_tscPerUs}/us)");
            else
                log.LogInfo("[UnityJobWaitPatch] lane_guts worker idle spin = 0 us (paused)");
        }
    }

    private static int CountAppliedPatches()
    {
        int n = 0;
        if (_patch != null && _patch.Applied) n++;
        if (_tryDequeueTsoPatch != null && _tryDequeueTsoPatch.Applied) n++;
        if (_laneTryStealTsoPatch != null && _laneTryStealTsoPatch.Applied) n++;
        if (_laneGutsPatch != null && _laneGutsPatch.Applied) n++;
        if (_workerSpinPatch != null && _workerSpinPatch.Applied) n++;
        return n;
    }

    private static int ExpectedPatchCount()
    {
        return (!RuntimeGate.IsHeadless && NativeBridge.HasInvariantTsc) ? 5 : 4;
    }

    internal static void Apply(ManualLogSource log)
    {
        if (Settings.JobWorkerThreads != null)
            SyncWorkerCount(log, Settings.JobWorkerThreads.Value, !RuntimeGate.DisabledAll);

        if (!_nativeReady)
            return;

        bool wantSpin = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastUnityJobWait);
        if (!wantSpin)
        {
            // Zero spinTscTicks BEFORE restoring the 13B jump so spinning workers exit within ~200 ns.
            ZeroWorkerSpinBudget();
            if (_workerSpinPatch != null && _workerSpinPatch.Applied)
                _workerSpinPatch.SetEnabled(false, log);
            if (_laneGutsPatch != null && _laneGutsPatch.Applied)
                _laneGutsPatch.SetEnabled(false, log);
            if (_laneTryStealTsoPatch != null && _laneTryStealTsoPatch.Applied)
                _laneTryStealTsoPatch.SetEnabled(false, log);
            if (_tryDequeueTsoPatch != null && _tryDequeueTsoPatch.Applied)
                _tryDequeueTsoPatch.SetEnabled(false, log);
            if (_patch != null && _patch.Applied)
                _patch.SetEnabled(false, log);

            int remaining = CountAppliedPatches();
            if (remaining != _loggedActiveCount)
            {
                _loggedActiveCount = remaining;
                if (remaining == 0)
                    log.LogInfo("[UnityJobWaitPatch] ujob_wait_for spin & TSO fences: OFF");
                else
                    log.LogWarning($"[UnityJobWaitPatch] ujob_wait_for spin & TSO fences: partial OFF ({remaining}/{ExpectedPatchCount()} still applied)");
            }
            return;
        }

        InitTsoPatches(log);
        InitWorkerSpinPatch(log);

        int spinUs = Settings.JobWaitSpinUs != null ? Settings.JobWaitSpinUs.Value : -1;

        if (!_nativeFailed && _patch == null)
        {
            IntPtr unityBase = BuildVerifier.UnityPlayerBase;
            IntPtr target = new IntPtr(unityBase.ToInt64() + TargetRva);

            if (!NativePatchEngine.VerifyBytes(target, Original))
            {
                log.LogWarning($"[UnityJobWaitPatch] Original byte mismatch at RVA 0x{TargetRva:X}; skipping.");
                _nativeFailed = true;
            }
            else
            {
                if (_spinCell == IntPtr.Zero)
                {
                    _spinCell = NativePatchEngine.AllocateNearData("Unity.UjobWaitSpin.TickBudget", target, 8);
                    if (_spinCell == IntPtr.Zero)
                    {
                        log.LogError("[UnityJobWaitPatch] Failed to allocate spin tick budget cell; skipping.");
                        _nativeFailed = true;
                    }
                }

                if (!_nativeFailed)
                {
                    // Populate spin budget BEFORE installing the trampoline so the first worker sees a valid value.
                    SyncSpinTicks(log, spinUs);

                    byte[] code = (byte[])Routine.Clone();
                    NativePatchEngine.WriteUInt64(code, QpcIatSlot, unchecked((ulong)(unityBase.ToInt64() + QpcIatRva)));
                    NativePatchEngine.WriteUInt64(code, BackCmpSlot, unchecked((ulong)(unityBase.ToInt64() + BackCmpRva)));
                    NativePatchEngine.WriteUInt64(code, SleepSlot, unchecked((ulong)(unityBase.ToInt64() + SleepRva)));
                    NativePatchEngine.WriteUInt64(code, CellSlot, unchecked((ulong)_spinCell.ToInt64()));

                    IntPtr caveAddr = NativePatchEngine.AllocateNearCave("Unity.UjobWaitSpin", target, code);
                    if (caveAddr == IntPtr.Zero)
                    {
                        log.LogError("[UnityJobWaitPatch] Failed to allocate cave for UjobWaitSpin; skipping.");
                        _nativeFailed = true;
                    }
                    else
                    {
                        _caveAddress = caveAddr;
                        byte[] jump = NativePatchEngine.MakeRel32Jump(target, caveAddr, Original.Length);
                        _patch = new NativePatchEngine.BytePatch("Unity.UjobWaitSpin", target, Original, jump);
                    }
                }
            }
        }
        else if (_patch != null)
        {
            SyncSpinTicks(log, spinUs);
        }

        SyncWorkerSpinTicks(log);

        if (_patch != null && !_patch.Applied)
            _patch.SetEnabled(true, log);
        if (_tryDequeueTsoPatch != null && !_tryDequeueTsoPatch.Applied)
            _tryDequeueTsoPatch.SetEnabled(true, log);
        if (_laneTryStealTsoPatch != null && !_laneTryStealTsoPatch.Applied)
            _laneTryStealTsoPatch.SetEnabled(true, log);
        if (_laneGutsPatch != null && !_laneGutsPatch.Applied)
            _laneGutsPatch.SetEnabled(true, log);
        if (_workerSpinPatch != null && !_workerSpinPatch.Applied)
            _workerSpinPatch.SetEnabled(true, log);

        int applied = CountAppliedPatches();
        if (applied != _loggedActiveCount)
        {
            _loggedActiveCount = applied;
            int expected = ExpectedPatchCount();
            if (applied > 0)
            {
                bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
                if (detailed)
                    log.LogInfo($"[UnityJobWaitPatch] ujob_wait_for spin & TSO fences: ON ({applied}/{expected}; spinCave=0x{_caveAddress.ToInt64():X}, cell=0x{_spinCell.ToInt64():X}, laneGutsCave=0x{_laneGutsCaveAddress.ToInt64():X}, workerSpinCave=0x{_workerSpinCaveAddress.ToInt64():X}, workerCtrl=0x{_workerSpinCtrlBlock.ToInt64():X})");
                else
                    log.LogInfo($"[UnityJobWaitPatch] ujob_wait_for spin & TSO fences: ON ({applied}/{expected})");
            }
            else
            {
                log.LogInfo("[UnityJobWaitPatch] ujob_wait_for spin & TSO fences: OFF");
            }
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        // Zero spinTscTicks BEFORE restoring the 13B jump so spinning workers exit cleanly.
        ZeroWorkerSpinBudget();
        if (_workerSpinPatch != null && _workerSpinPatch.Applied)
            _workerSpinPatch.SetEnabled(false, log);
        if (_laneGutsPatch != null && _laneGutsPatch.Applied)
            _laneGutsPatch.SetEnabled(false, log);
        if (_laneTryStealTsoPatch != null && _laneTryStealTsoPatch.Applied)
            _laneTryStealTsoPatch.SetEnabled(false, log);
        if (_tryDequeueTsoPatch != null && _tryDequeueTsoPatch.Applied)
            _tryDequeueTsoPatch.SetEnabled(false, log);
        if (_patch != null && _patch.Applied)
            _patch.SetEnabled(false, log);

        _patch = null;
        _tryDequeueTsoPatch = null;
        _laneTryStealTsoPatch = null;
        _laneGutsPatch = null;
        _workerSpinPatch = null;
        _caveAddress = IntPtr.Zero;
        _laneGutsCaveAddress = IntPtr.Zero;
        _workerSpinCaveAddress = IntPtr.Zero;
        _spinCell = IntPtr.Zero;
        _workerSpinCtrlBlock = IntPtr.Zero;
        _nativeReady = false;
        _nativeFailed = false;
        _tsoInitialized = false;
        _workerSpinInitialized = false;
        _workerSpinFailed = false;
        _loggedActiveCount = 0;
        _lastWrittenTicks = -1;
        _tscCalibrated = false;
        _tscPerUs = 0UL;
        _lastObservedPrimaryCtrl = 0UL;
        _lastWrittenWorkerSpinTicks = ulong.MaxValue;
        _defaultSpinObserved = false;
        _defaultSpinNs = 0;

        RestoreWorkerCount(log);
        _hasOriginalWorkers = false;
        _originalWorkers = 0;
        _workersOverridden = false;
        _appliedWorkers = 0;
    }

    private static int GetMaxWorkers(ManualLogSource log)
    {
        if (_maxWorkers > 0)
            return _maxWorkers;

        try
        {
            int max = JobsUtility.JobWorkerMaximumCount;
            if (max >= 1)
            {
                _maxWorkers = max;
                return max;
            }
        }
        catch (Exception ex)
        {
            log.LogWarning($"[UnityJobWaitPatch] Reading JobWorkerMaximumCount failed: {ex.Message}");
        }

        return Math.Max(1, Environment.ProcessorCount - 1);
    }

    private static void SyncWorkerCount(ManualLogSource log, int desiredWorkers, bool active)
    {
        try
        {
            if (!active || desiredWorkers <= 0)
            {
                RestoreWorkerCount(log);
                return;
            }

            int max = GetMaxWorkers(log);
            int clamped = Math.Max(1, Math.Min(desiredWorkers, max));

            if (!_workersOverridden || _appliedWorkers != clamped)
            {
                if (!_hasOriginalWorkers)
                {
                    _originalWorkers = JobsUtility.JobWorkerCount;
                    _hasOriginalWorkers = true;
                }

                JobsUtility.JobWorkerCount = clamped;
                _workersOverridden = true;
                _appliedWorkers = clamped;
                _workerErrorLogged = false;
                log.LogInfo($"[UnityJobWaitPatch] Set JobWorkerCount = {clamped} (original {_originalWorkers}, max {max})");
            }
        }
        catch (Exception ex)
        {
            if (!_workerErrorLogged)
            {
                _workerErrorLogged = true;
                log.LogError($"[UnityJobWaitPatch] Failed to sync JobWorkerCount: {ex.Message}");
            }
        }
    }

    private static void RestoreWorkerCount(ManualLogSource log)
    {
        if (!_workersOverridden)
            return;

        try
        {
            if (_hasOriginalWorkers && _originalWorkers > 0)
                JobsUtility.JobWorkerCount = _originalWorkers;
            else
                JobsUtility.ResetJobWorkerCount();

            _workersOverridden = false;
            _hasOriginalWorkers = false;
            _originalWorkers = 0;
            _appliedWorkers = 0;
            _workerErrorLogged = false;
            log.LogInfo($"[UnityJobWaitPatch] Restored JobWorkerCount = {JobsUtility.JobWorkerCount}");
        }
        catch (Exception ex)
        {
            log.LogWarning($"[UnityJobWaitPatch] Failed to restore JobWorkerCount: {ex.Message}");
        }
    }

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    private static long GetQpcFrequency()
    {
        return QueryPerformanceFrequency(out long qpcFreq) && qpcFreq > 0
            ? qpcFreq
            : Stopwatch.Frequency;
    }

    private static void SyncSpinTicks(ManualLogSource log, int spinUsOverride)
    {
        if (_spinCell == IntPtr.Zero)
            return;

        long freq = GetQpcFrequency();
        long ticks;
        if (spinUsOverride < 0)
        {
            ulong defaultNs = ReadDefaultSpinNs(log);
            ticks = freq > 0 ? Math.Max(0L, (long)Math.Round(defaultNs * (freq / 1_000_000_000.0))) : 0L;
        }
        else if (spinUsOverride == 0)
        {
            ticks = 0L;
        }
        else
        {
            ticks = freq > 0 ? Math.Max(1L, (long)Math.Round(spinUsOverride * (freq / 1_000_000.0))) : 1L;
        }

        long* cellPtr = (long*)_spinCell.ToPointer();
        if (_lastWrittenTicks == ticks && Volatile.Read(ref *cellPtr) == ticks)
            return;

        Volatile.Write(ref *cellPtr, ticks);
        _lastWrittenTicks = ticks;
        double us = freq > 0 ? ticks * 1_000_000.0 / freq : 0.0;
        log.LogInfo($"[UnityJobWaitPatch] ujob_wait_for spin budget = {ticks} QPC ticks ({us.ToString("0.0", CultureInfo.InvariantCulture)} us)");
    }

    private static bool TryReadBootConfigSpinNs(ManualLogSource log, out ulong ns)
    {
        ns = 0;
        try
        {
            string dataPath = Application.dataPath;
            if (string.IsNullOrEmpty(dataPath))
                return false;

            string bootConfigPath = Path.Combine(dataPath, "boot.config");
            if (!File.Exists(bootConfigPath))
                return false;

            const string key = "job-system-wait-spin-time-ns=";
            bool found = false;
            foreach (string rawLine in File.ReadLines(bootConfigPath))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                if (!line.StartsWith(key, StringComparison.Ordinal))
                    continue;

                string value = line.Substring(key.Length).Trim();
                int hashIdx = value.IndexOf('#');
                if (hashIdx >= 0)
                    value = value.Substring(0, hashIdx).Trim();

                // Match Unity's sscanf("%llu") behavior: parse the leading unsigned integer token
                // (ignoring trailing whitespace/garbage) and apply last-key-wins strictly (an invalid
                // or out-of-range duplicate overrides an earlier valid entry rather than keeping it).
                int endIdx = 0;
                if (endIdx < value.Length && value[endIdx] == '+')
                    endIdx++;
                int digitsStart = endIdx;
                while (endIdx < value.Length && value[endIdx] >= '0' && value[endIdx] <= '9')
                    endIdx++;

                string token = endIdx > digitsStart ? value.Substring(digitsStart, endIdx - digitsStart) : string.Empty;
                if (token.Length > 0 && ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed))
                {
                    if (parsed <= MaxSaneDefaultSpinNs)
                    {
                        ns = parsed;
                        found = true;
                    }
                    else
                    {
                        log.LogWarning($"[UnityJobWaitPatch] Ignoring out-of-range boot.config {key}{value} (> {MaxSaneDefaultSpinNs} ns); falling back to Unity default.");
                        ns = 0;
                        found = false;
                    }
                }
                else
                {
                    log.LogWarning($"[UnityJobWaitPatch] Ignoring invalid boot.config {key}{value}; falling back to Unity default.");
                    ns = 0;
                    found = false;
                }
            }
            return found;
        }
        catch
        {
            return false;
        }
    }

    private static ulong ReadDefaultSpinNs(ManualLogSource log)
    {
        if (_defaultSpinObserved)
            return _defaultSpinNs;

        if (TryReadBootConfigSpinNs(log, out ulong bootNs))
        {
            _defaultSpinNs = bootNs;
            _defaultSpinObserved = true;
            double us = bootNs / 1_000.0;
            log.LogInfo($"[UnityJobWaitPatch] Observed boot.config job-system-wait-spin-time-ns = {bootNs} ns ({us.ToString("0.0", CultureInfo.InvariantCulture)} us)");
            return bootNs;
        }

        IntPtr unityBase = BuildVerifier.UnityPlayerBase;
        if (BuildVerifier.UnityPlayerMatched && unityBase != IntPtr.Zero
            && (ulong)(DefaultSpinNsRva + 8) <= BuildVerifier.UnityPlayerImageSize)
        {
            ulong raw = *(ulong*)(unityBase.ToInt64() + DefaultSpinNsRva);
            if (raw <= MaxSaneDefaultSpinNs)
            {
                _defaultSpinNs = raw;
                _defaultSpinObserved = true;
                double us = raw / 1_000.0;
                log.LogInfo($"[UnityJobWaitPatch] Observed Unity default ujob_wait_for spin = {raw} ns ({us.ToString("0.0", CultureInfo.InvariantCulture)} us)");
                return raw;
            }

            _defaultSpinNs = FallbackDefaultSpinNs;
            _defaultSpinObserved = true;
            log.LogWarning($"[UnityJobWaitPatch] Unity default ujob_wait_for spin at +0x{DefaultSpinNsRva:X} out of range ({raw} ns); using fallback {FallbackDefaultSpinNs} ns");
            return FallbackDefaultSpinNs;
        }

        return FallbackDefaultSpinNs;
    }
}
