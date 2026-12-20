using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.NativePatches;

/// <summary>
/// Stop-the-world inline native patches for MetaXRAudioUnity.dll 1.103.0
/// (RSDS 0EB4B5089C461CF08A96B91EAA87F0911, TimeDateStamp 0x3BC1BACD, SizeOfImage 0x274000),
/// fixing the vanilla 1024-sample (~46.875 Hz) infinite acoustic-reverb buzz bug in
/// ovra::GeometricAudioContext's cluster source mixer (sub_1800e2500, RVA 0xE2500):
///
/// 1. MetaXR.EvictStarvedFadeOut (RVA 0xE2730..0xE2753, 36 bytes inline; tools/asm/meta_xr_audio_buzz.s):
///    When a stopped spatialized AudioSource stays enabled (so Unity calls FMOD::DSP::setActive(false)
///    without resetting its Meta XR voice) and a cluster transition moves it out of Cluster A
///    (lastSeenEpoch &lt; cluster.epoch), sub_1800e2500 feeds r14 == 0 samples into MixFirst/MixAdd.
///    Because dt = 0 / sampleRate = 0.0f &lt; fadeTime (0.05f), currentGain and fadeTime never reach
///    zero, so the vanilla eviction check never passes and Cluster A stays zombified forever.
///    The replacement immediately evicts a fading-out reader when r14 == 0 (zero samples were already
///    mixed into the cluster buffer) while preserving exact IEEE-754 +/-0.0f NaN-safe fade checks
///    when r14 &gt; 0.
///
/// 2. MetaXR.StopStaleWriteGenPump (RVA 0xE278C..0xE2793, 8 bytes inline; tools/asm/meta_xr_audio_buzz.s):
///    Vanilla copies reader.nextReadGen back into shared sourceBuf-&gt;writeGen (`mov [r15+0x34], eax`)
///    and then falls through into `readOffset += r14; if (readOffset &gt;= availSamples) nextReadGen++`.
///    On silent ticks (r14 == 0), 0 &gt;= 0 is true, so Cluster A bumps shared writeGen to W+1 and its
///    own nextReadGen to W+2 every 1024-sample tick, tricking Cluster B into re-reading and convolving
///    the frozen 1024-sample block indefinitely at 48000 / 1024 = 46.875 Hz. On live reads (r14 &gt; 0),
///    0xE2602 already synced reader.nextReadGen = sourceBuf-&gt;writeGen, making the writeback a no-op.
///    The replacement tests r14 and jumps directly to `inc r12d` (RVA 0xE27BB) when r14 == 0, making
///    ListenerRead strictly read-only on sourceBuf-&gt;writeGen and preserving seamless post-silence resume.
/// </summary>
internal static class MetaXrAudioPatches
{
    internal const long EvictStarvedFadeOutRva = 0xE2730;
    internal const long StopStaleWriteGenPumpRva = 0xE278C;

    internal static readonly byte[] EvictStarvedFadeOutOriginal =
    {
        0xF3, 0x0F, 0x10, 0x45, 0x0C, 0x0F, 0x2E, 0xC6, 0x7A, 0x52, 0x75, 0x50,
        0xF3, 0x0F, 0x10, 0x45, 0x10, 0x0F, 0x2E, 0xC6, 0x7A, 0x46, 0x75, 0x44,
        0xF3, 0x0F, 0x10, 0x45, 0x14, 0x0F, 0x2E, 0xC6, 0x7A, 0x3A, 0x75, 0x38,
    };

    // tools/asm/meta_xr_audio_buzz.s -> ef_metaxr_evict_patch (36 bytes exact, zero cave needed)
    internal static readonly byte[] EvictStarvedFadeOutReplacement =
    {
        0x4D, 0x85, 0xF6, 0x74, 0x1F, 0x8B, 0x45, 0x0C, 0x0B, 0x45, 0x10, 0x0B,
        0x45, 0x14, 0xA9, 0xFF, 0xFF, 0xFF, 0x7F, 0x75, 0x47, 0x90, 0x90, 0x90,
        0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
    };

    internal static readonly byte[] StopStaleWriteGenPumpOriginal =
    {
        0x8B, 0x44, 0xDF, 0x2C, 0x41, 0x89, 0x47, 0x34,
    };

    // tools/asm/meta_xr_audio_buzz.s -> ef_metaxr_pump_patch (8 bytes exact, zero cave needed)
    internal static readonly byte[] StopStaleWriteGenPumpReplacement =
    {
        0x4D, 0x85, 0xF6, 0x74, 0x2A, 0x0F, 0x1F, 0x00,
    };

    private static NativePatchEngine.BytePatch? _evictPatch;
    private static NativePatchEngine.BytePatch? _pumpPatch;
    private static bool _ready;
    private static bool _lastWant;
    private static int _loggedApplied = -1;

    public static bool IsActive =>
        _evictPatch != null && _evictPatch.Applied && _pumpPatch != null && _pumpPatch.Applied;

    internal static void Init(ManualLogSource log)
    {
        _evictPatch = null;
        _pumpPatch = null;
        _ready = false;
        _lastWant = false;
        _loggedApplied = -1;

        if (RuntimeGate.IsHeadless)
            return;

        if (!NativeBridge.Available || !BuildVerifier.MetaXrAudioMatched || BuildVerifier.MetaXrAudioBase == IntPtr.Zero)
            return;

        long metaBase = BuildVerifier.MetaXrAudioBase.ToInt64();
        IntPtr evictTarget = new IntPtr(metaBase + EvictStarvedFadeOutRva);
        IntPtr pumpTarget = new IntPtr(metaBase + StopStaleWriteGenPumpRva);

        bool evictOk = NativePatchEngine.VerifyBytes(evictTarget, EvictStarvedFadeOutOriginal);
        bool pumpOk = NativePatchEngine.VerifyBytes(pumpTarget, StopStaleWriteGenPumpOriginal);
        if (!evictOk || !pumpOk)
        {
            log.LogWarning(
                $"[MetaXrAudioPatches] Byte signature mismatch in MetaXRAudioUnity.dll " +
                $"(evict@0x{EvictStarvedFadeOutRva:X}={(evictOk ? "OK" : "MISMATCH")}, " +
                $"pump@0x{StopStaleWriteGenPumpRva:X}={(pumpOk ? "OK" : "MISMATCH")}); skipping.");
            if (Settings.FixMetaXrAudioBuzz != null)
                RuntimeGate.MarkUnavailable(Settings.FixMetaXrAudioBuzz, "disabled: MetaXRAudioUnity bytes modified");
            return;
        }

        _evictPatch = new NativePatchEngine.BytePatch(
            "MetaXR.EvictStarvedFadeOut",
            evictTarget,
            EvictStarvedFadeOutOriginal,
            EvictStarvedFadeOutReplacement);
        _pumpPatch = new NativePatchEngine.BytePatch(
            "MetaXR.StopStaleWriteGenPump",
            pumpTarget,
            StopStaleWriteGenPumpOriginal,
            StopStaleWriteGenPumpReplacement);
        _ready = true;

        bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
        if (detailed)
        {
            log.LogInfo(
                $"[MetaXrAudioPatches] Verified MetaXRAudioUnity.dll sub_1800e2500 inline sites " +
                $"(evict=0x{evictTarget.ToInt64():X} [36B], pump=0x{pumpTarget.ToInt64():X} [8B]).");
        }
    }

    internal static void Apply(ManualLogSource log)
    {
        if (RuntimeGate.IsHeadless || !_ready || _evictPatch == null || _pumpPatch == null)
            return;

        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FixMetaXrAudioBuzz);
        _lastWant = want;
        bool evictOk = _evictPatch.SetEnabled(want, log);
        bool pumpOk = _pumpPatch.SetEnabled(want, log);

        if (want && (!evictOk || !pumpOk))
        {
            // Keep both sites consistent if either fails outside a batch scope.
            if (_evictPatch.Applied)
                _evictPatch.SetEnabled(false, log);
            if (_pumpPatch.Applied)
                _pumpPatch.SetEnabled(false, log);

            log.LogWarning("[MetaXrAudioPatches] Failed to apply MetaXRAudioUnity.dll inline patches; disabling.");
            _ready = false;
            _loggedApplied = 0;
            if (Settings.FixMetaXrAudioBuzz != null)
                RuntimeGate.MarkUnavailable(Settings.FixMetaXrAudioBuzz, "disabled: native patch failed");
            return;
        }
    }

    /// <summary>
    /// Enforces the two-site pairing invariant and emits authoritative state-transition logs after
    /// Plugin.ApplyFixes() commits its NativePatchEngine.BatchScope (handles per-site fallback if
    /// EngineFixesPatchBytesBatchSafe fails mid-raid).
    /// </summary>
    internal static void ReconcilePostBatch(ManualLogSource log)
    {
        if (RuntimeGate.IsHeadless || _evictPatch == null || _pumpPatch == null)
            return;

        bool evictOn = _evictPatch.Applied;
        bool pumpOn = _pumpPatch.Applied;

        if (_lastWant)
        {
            if (evictOn != pumpOn)
            {
                log.LogWarning(
                    $"[MetaXrAudioPatches] Partial batch commit detected (evict={evictOn}, pump={pumpOn}); " +
                    "reverting survivor to preserve paired-site consistency.");
                if (evictOn)
                    _evictPatch.SetEnabled(false, log);
                if (pumpOn)
                    _pumpPatch.SetEnabled(false, log);
            }

            int afterApply = (_evictPatch.Applied ? 1 : 0) + (_pumpPatch.Applied ? 1 : 0);
            if (afterApply != 2)
            {
                if (afterApply == 0)
                {
                    log.LogWarning("[MetaXrAudioPatches] MetaXRAudioUnity.dll inline patches did not commit; disabling.");
                    _ready = false;
                    if (Settings.FixMetaXrAudioBuzz != null)
                        RuntimeGate.MarkUnavailable(Settings.FixMetaXrAudioBuzz, "disabled: native patch failed");
                }
                else
                {
                    log.LogError($"[MetaXrAudioPatches] Rollback left partial patch state ({afterApply}/2 active).");
                }
            }
        }
        else if (evictOn || pumpOn)
        {
            // Retry restoring any site whose batched restore fell back and failed.
            if (pumpOn)
                _pumpPatch.SetEnabled(false, log);
            if (evictOn)
                _evictPatch.SetEnabled(false, log);

            int remaining = (_evictPatch.Applied ? 1 : 0) + (_pumpPatch.Applied ? 1 : 0);
            if (remaining > 0)
                log.LogWarning($"[MetaXrAudioPatches] Failed to restore {remaining}/2 MetaXRAudioUnity.dll site(s) on disable.");
        }

        int applied = (_evictPatch.Applied ? 1 : 0) + (_pumpPatch.Applied ? 1 : 0);
        if (applied != _loggedApplied && (_loggedApplied >= 0 || applied > 0))
        {
            _loggedApplied = applied;
            string status = applied == 2 ? "ON (2/2)" : (applied == 0 ? "OFF" : $"PARTIAL ({applied}/2)");
            log.LogInfo($"[MetaXrAudioPatches] Meta XR Audio buzz fix: {status}");
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        if (_pumpPatch != null && _pumpPatch.Applied)
            _pumpPatch.SetEnabled(false, log);
        if (_evictPatch != null && _evictPatch.Applied)
            _evictPatch.SetEnabled(false, log);

        _pumpPatch = null;
        _evictPatch = null;
        _ready = false;
        _lastWant = false;
        _loggedApplied = -1;
    }
}
