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
/// Controls Unity's job system waiting and worker threads:
/// 1. FastUnityJobWait (native patch in UnityPlayer!ujob_wait_for at RVA 0x57970E;
///    tools/asm/ujob_wait_spin.s): caches the QPC spin tick budget in a shared RW cell instead of
///    re-reading BootConfig and running sscanf on every wait, with 8x PAUSE backoff and live
///    updates from Settings.JobWaitSpinUs.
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

    private const long DefaultSpinNsRva = 0x1BFF938;
    private const ulong MaxSaneDefaultSpinNs = 50_000_000UL;
    private const ulong FallbackDefaultSpinNs = 100_000UL;

    internal static readonly byte[] Original =
    {
        0x33, 0xC0, 0x4D, 0x85, 0xED, 0x0F, 0x85, 0x07, 0x01, 0x00, 0x00, 0x48, 0x8D, 0x4D, 0xCF, 0x48,
        0x89, 0x45, 0xCF,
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

    // Native spin-loop patch state
    private static NativePatchEngine.BytePatch? _patch;
    private static IntPtr _caveAddress;
    private static IntPtr _spinCell;
    private static bool _nativeReady;
    private static bool _nativeFailed;
    private static bool _loggedOn;
    private static bool _defaultSpinObserved;
    private static ulong _defaultSpinNs;
    private static long _lastWrittenTicks = -1;

    // Managed JobsUtility.JobWorkerCount state
    private static int _maxWorkers;
    private static bool _hasOriginalWorkers;
    private static int _originalWorkers;
    private static bool _workersOverridden;
    private static int _appliedWorkers;
    private static bool _workerErrorLogged;

    internal static void Init(ManualLogSource log)
    {
        _nativeReady = BuildVerifier.UnityPlayerMatched && BuildVerifier.UnityPlayerBase != IntPtr.Zero && NativeBridge.Available;
        _nativeFailed = false;
        _loggedOn = false;
        _lastWrittenTicks = -1;
        _workerErrorLogged = false;

        if (!_nativeReady && Settings.FastUnityJobWait != null)
        {
            string reason = !NativeBridge.Available
                ? "EngineFixesNative.dll unavailable"
                : "UnityPlayer.dll build mismatch";
            RuntimeGate.MarkUnavailable(Settings.FastUnityJobWait, reason);
        }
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
            if (_patch != null && _patch.Applied)
            {
                if (_patch.SetEnabled(false, log) && _loggedOn)
                {
                    _loggedOn = false;
                    log.LogInfo("[UnityJobWaitPatch] ujob_wait_for spin loop: OFF");
                }
            }
            return;
        }

        if (_nativeFailed)
            return;

        int spinUs = Settings.JobWaitSpinUs != null ? Settings.JobWaitSpinUs.Value : -1;

        if (_patch == null)
        {
            IntPtr unityBase = BuildVerifier.UnityPlayerBase;
            IntPtr target = new IntPtr(unityBase.ToInt64() + TargetRva);

            if (!NativePatchEngine.VerifyBytes(target, Original))
            {
                log.LogWarning($"[UnityJobWaitPatch] Original byte mismatch at RVA 0x{TargetRva:X}; skipping.");
                _nativeFailed = true;
                return;
            }

            if (_spinCell == IntPtr.Zero)
            {
                _spinCell = NativePatchEngine.AllocateNearData("Unity.UjobWaitSpin.TickBudget", target, 8);
                if (_spinCell == IntPtr.Zero)
                {
                    log.LogError("[UnityJobWaitPatch] Failed to allocate spin tick budget cell; skipping.");
                    _nativeFailed = true;
                    return;
                }
            }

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
                return;
            }

            _caveAddress = caveAddr;
            byte[] jump = NativePatchEngine.MakeRel32Jump(target, caveAddr, Original.Length);
            _patch = new NativePatchEngine.BytePatch("Unity.UjobWaitSpin", target, Original, jump);
        }
        else
        {
            SyncSpinTicks(log, spinUs);
        }

        if (!_patch.Applied)
        {
            if (_patch.SetEnabled(true, log) && !_loggedOn)
            {
                _loggedOn = true;
                bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
                if (detailed)
                    log.LogInfo($"[UnityJobWaitPatch] ujob_wait_for spin loop: ON (RVA 0x{TargetRva:X}, cave=0x{_caveAddress.ToInt64():X}, cell=0x{_spinCell.ToInt64():X})");
                else
                    log.LogInfo("[UnityJobWaitPatch] ujob_wait_for spin loop: ON");
            }
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        if (_patch != null && _patch.Applied)
            _patch.SetEnabled(false, log);
        _patch = null;
        _caveAddress = IntPtr.Zero;
        _spinCell = IntPtr.Zero;
        _nativeReady = false;
        _nativeFailed = false;
        _loggedOn = false;
        _lastWrittenTicks = -1;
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
