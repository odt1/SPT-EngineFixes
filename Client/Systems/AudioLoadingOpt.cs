using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Audio.Data;
using Audio.SpatialSystem;
using BepInEx.Configuration;
using BepInEx.Logging;
using EFT;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using MonoMod.Cil;
using UnityEngine;

namespace EngineFixes.Systems;

/// <summary>
/// Audio loading work, ported from FuckThisLoadingScreen.
/// <list type="number">
/// <item><description><b>Reader batch size</b> (<see cref="Settings.AudioLoadingBatchSize"/>): the single <c>% 300</c> in
/// <c>AudioBakeDataReader.HasReachedMaxIterationsPerFrame</c> uses the configured batch size, only while a map loads.</description></item>
/// <item><description><b>Background clip loading</b> (<see cref="Settings.SoundClipLoading"/>): a play of an audio clip whose data
/// is not loaded makes Unity load and decode the clip on the main thread. The native <c>SampleClip+0x5d</c> byte behind
/// <c>AudioClip.loadInBackground</c> is written right before the play, so the load the play triggers takes Unity's
/// asynchronous path. Prefixes on the three <c>AudioSource</c> play internal calls cover every managed entry point. Only clips
/// whose state is <c>Unloaded</c> are ever written (a loaded, loading or procedural clip has nothing left to load), only on the
/// main thread, and only after the native layout was cross-checked against several clips. An explicit
/// <c>AudioClip.LoadAudioData()</c> from another caller still loads synchronously: that is the caller's contract, so the flag
/// this system set is lifted for the duration of that call.</description></item>
/// <item><description><b>Weapon sound preload</b> (<see cref="SoundClipLoadingMode.BackgroundAndWeaponPreload"/>): the sounds of a
/// weapon are queued for background loading when its <c>WeaponSoundPlayer</c> is initialised, so the first shots do not meet
/// unloaded clips. Only clips that background loading accepted are loaded (an unflagged explicit load would be synchronous).
/// The banks that depend on the silencer are loaded when <c>IsSilenced</c> is assigned, so only the active set is loaded.</description></item>
/// </list>
/// All patches install once in <see cref="Init"/> and are gated live. Switching clip loading off restores the native flag of
/// every clip this system flagged; clips already loaded (by a play or by the preload) stay loaded. Clip loading and the preload
/// are not installed on a headless host (nothing audible there, and decoded clips would only occupy memory).
/// </summary>
internal static class AudioLoadingOpt
{
    /// <summary>Native <c>SampleClip</c> byte behind <c>AudioClip.loadInBackground</c>; <c>CalculateFMODMode</c> adds <c>FMOD_NONBLOCKING</c> when set.</summary>
    private const int LoadInBackgroundOffset = 0x5d;

    /// <summary>Native <c>SampleClip</c> byte behind <c>AudioClip.preloadAudioData</c>; only read, to cross-check the layout.</summary>
    private const int PreloadAudioDataOffset = 0x5c;

    /// <summary>
    /// Native <c>SampleClip</c> byte that marks a tracked music file. <c>CalculateFMODMode</c> ignores <c>+0x5d</c> for those
    /// (it warns and blocks), so such clips are not touched.
    /// </summary>
    private const int TrackedMusicOffset = 0x44;

    /// <summary>Smallest size at which <see cref="Flagged"/> is compacted.</summary>
    private const int PruneMinimum = 256;

    private static ManualLogSource? _log;
    private static bool _initialized;

    private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>? _cachedPtr;

    // Which parts installed (their targets matched the verified signatures).
    private static bool _batchPatched;

    // Whether the IL manipulator found its exact expected divisor (it runs inside harmony.Patch).
    private static bool _batchMatched;
    private static bool _clipsPatched;
    private static bool _preloadPatched;

    // Live gates, recomputed by Apply() and cleared by a failing handler or a failed layout check.
    private static volatile int _batchSize = AudioLoadingMath.VanillaBatchSize;
    private static volatile bool _clipsOn;
    private static volatile bool _preloadOn;

    private static bool _clipsFaulted;
    private static bool _layoutVerified;
    private static bool _writeVerified;
    private static readonly ClipLayoutCheck LayoutCheck = new();

    // True only while the weapon preload runs its own LoadAudioData, so that call keeps the flag. Main thread only.
    private static bool _ownLoad;

    /// <summary>
    /// Clips whose background-load flag this system set (not clips that carried it natively), by instance id; restored on
    /// switch-off. Compaction drops only clips known to be destroyed. An entry whose managed wrapper was collected stays:
    /// the native clip may still be loaded with our flag, and a fresh wrapper keeps the same instance id, so the
    /// LoadAudioData prefix must still recognise it. Bounded by the number of distinct clips flagged this session. Main
    /// thread only.
    /// </summary>
    private static readonly Dictionary<int, WeakReference<AudioClip>> Flagged = new();

    private static readonly List<int> PruneScratch = new();
    private static int _pruneAt = PruneMinimum;

    // -------------------------------------------------------------------------
    // Lifecycle
    // -------------------------------------------------------------------------

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;
        _initialized = true;
        _log = log;

        try
        {
            InstallBatchSize(harmony);
            _batchPatched = _batchMatched;
            if (!_batchMatched)
                RuntimeGate.MarkUnavailable(Settings.AudioLoadingBatchSize, "disabled: audio reader batch divisor not found");
        }
        catch (Exception ex)
        {
            RuntimeGate.MarkUnavailable(Settings.AudioLoadingBatchSize, "disabled: " + ex.Message);
        }

        // The native flag is only written on a verified UnityPlayer build (the plugin marks the setting unavailable otherwise),
        // and a headless host has no listener: in neither case anything is installed.
        if (RuntimeGate.IsHeadless)
            RuntimeGate.MarkUnavailable(Settings.SoundClipLoading, "disabled: headless mode");

        if (!RuntimeGate.IsUnavailable(Settings.SoundClipLoading))
        {
            try
            {
                InstallClipLoading(harmony);
                _clipsPatched = true;
            }
            catch (Exception ex)
            {
                RuntimeGate.MarkUnavailable(Settings.SoundClipLoading, "disabled: " + ex.Message);
            }
        }

        if (_clipsPatched)
        {
            try
            {
                InstallWeaponPreload(harmony);
                _preloadPatched = true;
            }
            catch (Exception ex)
            {
                // Shares its key with background loading, which stays usable without the preload.
                log.LogWarning($"[AudioLoadingOpt] Weapon sound preload unavailable, background clip loading kept: {ex.Message}");
            }
        }

        Apply();

        if (Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo($"[AudioLoadingOpt] Installed batch size={_batchPatched}, clip loading={_clipsPatched}, weapon preload={_preloadPatched}.");
        }
    }

    public static void Apply()
    {
        bool batch = _batchPatched && KeyOn(Settings.AudioLoadingBatchSize);
        _batchSize = batch
            ? AudioLoadingMath.ConfiguredBatchSize(Settings.AudioLoadingBatchSize.Value)
            : AudioLoadingMath.VanillaBatchSize;

        SoundClipLoadingMode mode = Settings.SoundClipLoading.Value;
        bool clips = _clipsPatched
            && !_clipsFaulted
            && mode != SoundClipLoadingMode.Vanilla
            && KeyOn(Settings.SoundClipLoading);
        bool preload = clips && _preloadPatched && mode == SoundClipLoadingMode.BackgroundAndWeaponPreload;

        _clipsOn = clips;
        _preloadOn = preload;
        if (!clips)
            RestoreFlags();
    }

    public static void Shutdown()
    {
        _batchSize = AudioLoadingMath.VanillaBatchSize;
        _clipsOn = false;
        _preloadOn = false;
        RestoreFlags();
        _layoutVerified = false;
        _writeVerified = false;
        LayoutCheck.Reset();
        _ownLoad = false;
        _pruneAt = PruneMinimum;
        _clipsFaulted = false;
        _initialized = false;
    }

    /// <summary>Non-bool keys: the global kill switch, the section master and both entries' failed/unavailable state.</summary>
    private static bool KeyOn(ConfigEntryBase key)
    {
        return !RuntimeGate.DisabledAll
            && Settings.EnableLoadingAndSpawnOpt.Value
            && !RuntimeGate.IsFailed(Settings.EnableLoadingAndSpawnOpt)
            && !RuntimeGate.IsUnavailable(Settings.EnableLoadingAndSpawnOpt)
            && !RuntimeGate.IsFailed(key)
            && !RuntimeGate.IsUnavailable(key);
    }

    // -------------------------------------------------------------------------
    // Install
    // -------------------------------------------------------------------------

    private static void InstallBatchSize(Harmony harmony)
    {
        MethodInfo getter = AccessTools.PropertyGetter(typeof(AudioBakeDataReader), nameof(AudioBakeDataReader.HasReachedMaxIterationsPerFrame))
            ?? throw new MissingMethodException("AudioBakeDataReader.get_HasReachedMaxIterationsPerFrame");

        ManipulatorInstaller.Patch(harmony, getter, typeof(AudioLoadingOpt), nameof(BatchSizeManipulator), () => _batchMatched);
    }

    private static void InstallClipLoading(Harmony harmony)
    {
        // Resolve and validate everything before the first patch is applied.
        AccessTools.FieldRef<UnityEngine.Object, IntPtr> cachedPtr =
            AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");
        MethodInfo play = InternalCall(typeof(AudioSource), "Play", isStatic: false, typeof(double));
        MethodInfo playHelper = InternalCall(typeof(AudioSource), "PlayHelper", isStatic: true, typeof(AudioSource), typeof(ulong));
        MethodInfo playOneShot = InternalCall(typeof(AudioSource), "PlayOneShotHelper", isStatic: true, typeof(AudioSource), typeof(AudioClip), typeof(float));
        MethodInfo loadAudioData = InternalCall(typeof(AudioClip), "LoadAudioData", isStatic: false);
        if (loadAudioData.ReturnType != typeof(bool))
            throw new MissingMethodException("extern bool UnityEngine.AudioClip.LoadAudioData()");

        _cachedPtr = cachedPtr;
        try
        {
            harmony.Patch(play, prefix: new HarmonyMethod(typeof(AudioLoadingOpt), nameof(PlayPrefix)));
            harmony.Patch(playHelper, prefix: new HarmonyMethod(typeof(AudioLoadingOpt), nameof(PlayHelperPrefix)));
            harmony.Patch(playOneShot, prefix: new HarmonyMethod(typeof(AudioLoadingOpt), nameof(PlayOneShotPrefix)));
            harmony.Patch(
                loadAudioData,
                prefix: new HarmonyMethod(typeof(AudioLoadingOpt), nameof(LoadAudioDataPrefix)),
                finalizer: new HarmonyMethod(typeof(AudioLoadingOpt), nameof(LoadAudioDataFinalizer)));
        }
        catch
        {
            // No half-installed feature: only this system patches these four methods under this Harmony id.
            _cachedPtr = null;
            harmony.Unpatch(play, HarmonyPatchType.All, harmony.Id);
            harmony.Unpatch(playHelper, HarmonyPatchType.All, harmony.Id);
            harmony.Unpatch(playOneShot, HarmonyPatchType.All, harmony.Id);
            harmony.Unpatch(loadAudioData, HarmonyPatchType.All, harmony.Id);
            throw;
        }
    }

    private static void InstallWeaponPreload(Harmony harmony)
    {
        MethodInfo init = AccessTools.Method(typeof(WeaponSoundPlayer), nameof(WeaponSoundPlayer.Init), new[] { typeof(BifacialTransform) })
            ?? throw new MissingMethodException("WeaponSoundPlayer.Init(BifacialTransform)");
        if (init.IsStatic || init.ReturnType != typeof(void))
            throw new MissingMethodException("void WeaponSoundPlayer.Init(BifacialTransform)");

        MethodInfo setSilenced = AccessTools.PropertySetter(typeof(WeaponSoundPlayer), nameof(WeaponSoundPlayer.IsSilenced))
            ?? throw new MissingMethodException("WeaponSoundPlayer.set_IsSilenced(bool)");
        if (setSilenced.IsStatic || setSilenced.DeclaringType != typeof(WeaponSoundPlayer))
            throw new MissingMethodException("override void WeaponSoundPlayer.set_IsSilenced(bool)");

        try
        {
            harmony.Patch(init, postfix: new HarmonyMethod(typeof(AudioLoadingOpt), nameof(WeaponSoundInitPostfix)));
            harmony.Patch(setSilenced, postfix: new HarmonyMethod(typeof(AudioLoadingOpt), nameof(WeaponSoundSilencedPostfix)));
        }
        catch
        {
            // No half-installed preload: only this system patches these two methods under this Harmony id.
            harmony.Unpatch(init, HarmonyPatchType.All, harmony.Id);
            harmony.Unpatch(setSilenced, HarmonyPatchType.All, harmony.Id);
            throw;
        }
    }

    private static MethodInfo InternalCall(Type owner, string name, bool isStatic, params Type[] parameters)
    {
        MethodInfo? method = AccessTools.DeclaredMethod(owner, name, parameters);
        if (method == null
            || method.IsStatic != isStatic
            || (method.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) == 0)
        {
            string signature = (isStatic ? "static extern " : "extern ")
                + owner.FullName + "." + name + "(" + string.Join(", ", Array.ConvertAll(parameters, p => p.FullName)) + ")";
            throw new MissingMethodException(signature);
        }

        return method;
    }

    // -------------------------------------------------------------------------
    // Batch size
    // -------------------------------------------------------------------------

    /// <summary>The reader's divisor right now; the configured size applies only while a map loads.</summary>
    private static int EffectiveBatchSize()
        => AudioLoadingMath.EffectiveBatchSize(_batchSize, LoadingScope.IsMapLoading);

    /// <summary>Replaces the one <c>ldc.i4 300</c> that feeds a <c>rem</c>; any other shape leaves the getter untouched.</summary>
    private static void BatchSizeManipulator(ILContext il)
    {
        MethodInfo replacement = AccessTools.Method(typeof(AudioLoadingOpt), nameof(EffectiveBatchSize));
        _batchMatched = BotAudioIlPatcher.ReplaceConstantFeedingRem(il, AudioLoadingMath.VanillaBatchSize, replacement) == 1;
        if (!_batchMatched)
            _log?.LogWarning("[AudioLoadingOpt] Audio batch size unavailable: expected one modulo-300 divisor.");
    }

    // -------------------------------------------------------------------------
    // Background clip loading
    // -------------------------------------------------------------------------

    /// <summary>
    /// Sets the background-load flag of <paramref name="clip"/> so the load that starts after this call is asynchronous. Returns
    /// true when the clip is <c>Unloaded</c> and carries the flag (set now or already): a live native clip that is not a tracked
    /// music file. Clips that are loaded, loading or procedural are never written, and nothing is written off the main thread
    /// or before the native layout is verified. Allocation-free except for the first flag of a clip.
    /// </summary>
    private static bool Prepare(AudioClip? clip)
    {
        AccessTools.FieldRef<UnityEngine.Object, IntPtr>? cachedPtr = _cachedPtr;
        if (!_clipsOn || cachedPtr == null || clip is null || !RuntimeGate.IsMainThread)
            return false;

        IntPtr native = cachedPtr(clip);
        if (native == IntPtr.Zero)
            return false;
        if (!_layoutVerified && !VerifyLayout(clip, native))
            return false;
        if (clip.loadState != AudioDataLoadState.Unloaded)
            return false;
        if (Marshal.ReadByte(native, TrackedMusicOffset) != 0)
            return false;
        if (Marshal.ReadByte(native, LoadInBackgroundOffset) != 0)
            return true;

        Marshal.WriteByte(native, LoadInBackgroundOffset, 1);
        if (!_writeVerified && !VerifyWrite(clip, native))
            return false;

        Track(clip);
        return true;
    }

    /// <summary>
    /// Cross-checks the native layout on the first clips of the session (see <see cref="ClipLayoutCheck"/>): the managed
    /// <c>loadInBackground</c> and <c>preloadAudioData</c> getters read the two native bytes, so each must agree with a raw read
    /// at the offsets. A disagreement means the native layout differs from the one the offsets were verified against; the
    /// feature then switches itself off before it writes anything. Returns true once the layout is verified.
    /// </summary>
    private static bool VerifyLayout(AudioClip clip, IntPtr native)
    {
        byte background = Marshal.ReadByte(native, LoadInBackgroundOffset);
        byte preload = Marshal.ReadByte(native, PreloadAudioDataOffset);
        switch (LayoutCheck.Sample(background, preload, clip.loadInBackground, clip.preloadAudioData))
        {
            case ClipLayoutState.Verified:
                _layoutVerified = true;
                return true;
            case ClipLayoutState.Mismatch:
                Fault("the native AudioClip layout does not match the verified offsets (loadInBackground "
                    + background + " vs " + clip.loadInBackground + ", preloadAudioData " + preload + " vs " + clip.preloadAudioData + ")");
                return false;
            default:
                return false;
        }
    }

    /// <summary>Once per session, after the first write: the managed getter must now report the flag; otherwise the byte is restored and the feature stops.</summary>
    private static bool VerifyWrite(AudioClip clip, IntPtr native)
    {
        if (!clip.loadInBackground)
        {
            Marshal.WriteByte(native, LoadInBackgroundOffset, 0);
            Fault("writing the native loadInBackground byte did not change AudioClip.loadInBackground");
            return false;
        }

        _writeVerified = true;
        return true;
    }

    /// <summary>Records a clip flagged by this system; compacts the table first when it has doubled since the last compaction.</summary>
    private static void Track(AudioClip clip)
    {
        if (Flagged.Count >= _pruneAt)
            PruneFlagged();
        Flagged[clip.GetInstanceID()] = new WeakReference<AudioClip>(clip);
    }

    /// <summary>Drops the entries of destroyed clips, then sets the next compaction at twice the survivors.</summary>
    private static void PruneFlagged()
    {
        AccessTools.FieldRef<UnityEngine.Object, IntPtr>? cachedPtr = _cachedPtr;
        if (cachedPtr == null)
            return;

        PruneScratch.Clear();
        foreach (KeyValuePair<int, WeakReference<AudioClip>> entry in Flagged)
        {
            // A collected wrapper says nothing about the native clip, so only a live wrapper with no native object is dropped.
            if (entry.Value.TryGetTarget(out AudioClip? clip) && clip is not null && cachedPtr(clip) == IntPtr.Zero)
                PruneScratch.Add(entry.Key);
        }

        for (int i = 0; i < PruneScratch.Count; i++)
            Flagged.Remove(PruneScratch[i]);
        PruneScratch.Clear();
        _pruneAt = Math.Max(PruneMinimum, Flagged.Count * 2);
    }

    /// <summary>Expected native mismatch: the feature is unavailable, and Apply() restores every flag already written.</summary>
    private static void Fault(string reason)
    {
        _clipsFaulted = true;
        _clipsOn = false;
        _preloadOn = false;
        RuntimeGate.MarkUnavailable(Settings.SoundClipLoading, "disabled: " + reason);
        RuntimeGate.RequestApplyFixes();
    }

    /// <summary>Unexpected error in a hook: trips the feature off and lets Apply() restore the flags.</summary>
    private static void FailClips(Exception ex, string context)
    {
        _clipsOn = false;
        _preloadOn = false;
        RuntimeGate.Fail(Settings.SoundClipLoading, ex, context);
    }

    /// <summary>
    /// Writes the native byte back to 0 on every clip this system flagged and that is still alive and still flagged. Clips that
    /// carried the flag natively were never recorded and are left alone.
    /// </summary>
    private static void RestoreFlags()
    {
        if (Flagged.Count == 0)
            return;

        AccessTools.FieldRef<UnityEngine.Object, IntPtr>? cachedPtr = _cachedPtr;
        try
        {
            if (cachedPtr != null)
            {
                foreach (WeakReference<AudioClip> entry in Flagged.Values)
                {
                    if (!entry.TryGetTarget(out AudioClip? clip) || clip is null)
                        continue;
                    IntPtr native = cachedPtr(clip);
                    if (native != IntPtr.Zero && Marshal.ReadByte(native, LoadInBackgroundOffset) != 0)
                        Marshal.WriteByte(native, LoadInBackgroundOffset, 0);
                }
            }
        }
        catch (Exception ex)
        {
            _log?.LogError($"[AudioLoadingOpt] Could not restore clip background-load flags: {ex}");
        }
        finally
        {
            Flagged.Clear();
            _pruneAt = PruneMinimum;
        }
    }

    /// <summary>Prefix of the private extern <c>AudioSource.Play(double)</c>, which <c>PlayScheduled</c> and <c>PlayDelayed</c> call.</summary>
    private static void PlayPrefix(AudioSource __instance, bool __runOriginal)
    {
        if (__runOriginal && _clipsOn)
            OnPlay(__instance, null);
    }

    /// <summary>Prefix of the static extern <c>AudioSource.PlayHelper(AudioSource, ulong)</c>, which <c>Play()</c>, <c>Play(ulong)</c> and <c>PlayClipAtPoint</c> call.</summary>
    private static void PlayHelperPrefix(AudioSource source, bool __runOriginal)
    {
        if (__runOriginal && _clipsOn)
            OnPlay(source, null);
    }

    /// <summary>Prefix of the static extern <c>AudioSource.PlayOneShotHelper(AudioSource, AudioClip, float)</c>, which both <c>PlayOneShot</c> overloads call.</summary>
    private static void PlayOneShotPrefix(AudioClip clip, bool __runOriginal)
    {
        if (__runOriginal && _clipsOn)
            OnPlay(null, clip);
    }

    /// <summary>
    /// Flags the clip of a play. With a <paramref name="source"/> the clip is the source's current one; a null or destroyed
    /// source is left to the original call, which reports it.
    /// </summary>
    private static void OnPlay(AudioSource? source, AudioClip? clip)
    {
        AccessTools.FieldRef<UnityEngine.Object, IntPtr>? cachedPtr = _cachedPtr;
        if (cachedPtr == null || !RuntimeGate.IsMainThread)
            return;

        try
        {
            if (source is not null)
            {
                if (cachedPtr(source) == IntPtr.Zero)
                    return;
                clip = source.clip;
            }

            if (clip is null)
                return;
            Prepare(clip);
        }
        catch (Exception ex)
        {
            // A prefix exception would surface in the game's play call; the play itself does not depend on the flag.
            FailClips(ex, nameof(OnPlay));
        }
    }

    /// <summary>
    /// Prefix of the extern <c>AudioClip.LoadAudioData()</c>. A caller other than the weapon preload asks for a synchronous load
    /// (EFT's <c>AudioArray.PlaySequence</c> sets <c>AudioSource.time</c> right after it; other mods read the samples), so the
    /// flag this system set on that clip is lifted until the call returns. Clips that carried the flag natively are not
    /// touched. Not a skipping prefix.
    /// </summary>
    private static void LoadAudioDataPrefix(AudioClip __instance, bool __runOriginal, out bool __state)
    {
        __state = false;
        AccessTools.FieldRef<UnityEngine.Object, IntPtr>? cachedPtr = _cachedPtr;
        if (!__runOriginal || _ownLoad || Flagged.Count == 0 || cachedPtr == null || !RuntimeGate.IsMainThread)
            return;

        try
        {
            IntPtr native = cachedPtr(__instance);
            if (native == IntPtr.Zero || !Flagged.ContainsKey(__instance.GetInstanceID()))
                return;
            if (Marshal.ReadByte(native, LoadInBackgroundOffset) == 0)
                return;

            Marshal.WriteByte(native, LoadInBackgroundOffset, 0);
            __state = true;
        }
        catch (Exception ex)
        {
            FailClips(ex, nameof(LoadAudioDataPrefix));
        }
    }

    /// <summary>Finalizer of <c>AudioClip.LoadAudioData()</c>: puts back the flag the prefix lifted, whatever the call did. Never swallows the call's exception.</summary>
    private static void LoadAudioDataFinalizer(AudioClip __instance, bool __state)
    {
        AccessTools.FieldRef<UnityEngine.Object, IntPtr>? cachedPtr = _cachedPtr;
        if (!__state || cachedPtr == null)
            return;

        try
        {
            IntPtr native = cachedPtr(__instance);
            if (native != IntPtr.Zero && _clipsOn)
                Marshal.WriteByte(native, LoadInBackgroundOffset, 1);
        }
        catch (Exception ex)
        {
            FailClips(ex, nameof(LoadAudioDataFinalizer));
        }
    }

    // -------------------------------------------------------------------------
    // Weapon sound preload
    // -------------------------------------------------------------------------

    /// <summary>
    /// Postfix of <c>WeaponSoundPlayer.Init(BifacialTransform)</c>: the clips that do not depend on the silencer
    /// (<c>BaseSoundPlayer.MainSounds</c>, the additional sounds, the aiming and the vertical-mount sounds). Does nothing when
    /// an earlier prefix skipped the original.
    /// </summary>
    private static void WeaponSoundInitPostfix(WeaponSoundPlayer __instance, bool __runOriginal)
    {
        if (!__runOriginal || !_preloadOn || __instance == null || !RuntimeGate.IsMainThread)
            return;

        try
        {
            PreloadElements(__instance.MainSounds);
            PreloadBank(__instance._verticalMountSounds);

            List<BaseSoundPlayer.SoundElement>? additional = __instance.AdditionalSounds;
            if (additional != null)
            {
                for (int i = 0; i < additional.Count; i++)
                {
                    BaseSoundPlayer.SoundElement? element = additional[i];
                    if (element != null)
                        PreloadClips(element.SoundClips);
                }
            }

            SoundBankWithSettings? aimingBank = __instance._aimingSoundsBank;
            List<AudioClip>? aiming = aimingBank == null ? null : aimingBank.Clips;
            if (aiming != null)
            {
                for (int i = 0; i < aiming.Count; i++)
                    PreloadClip(aiming[i]);
            }
        }
        catch (Exception ex)
        {
            // A postfix exception would surface in the game's weapon setup; the preload is an optimisation only.
            FailClips(ex, nameof(WeaponSoundInitPostfix));
        }
    }

    /// <summary>
    /// Postfix of <c>WeaponSoundPlayer.IsSilenced</c>'s setter, which EFT assigns after <c>Init</c> (<c>FirearmController.InitSoundPlayer</c>,
    /// <c>WeaponModified</c>, the observed hands controller) and whenever a silencer is attached or removed. Only the banks the
    /// weapon fires with in that state are loaded, so a silenced weapon does not also decode its unsilenced banks, and the
    /// reverse. Does nothing when an earlier prefix skipped the original.
    /// </summary>
    private static void WeaponSoundSilencedPostfix(WeaponSoundPlayer __instance, bool __runOriginal)
    {
        if (!__runOriginal || !_preloadOn || __instance == null || !RuntimeGate.IsMainThread)
            return;

        try
        {
            if (__instance.IsSilenced)
            {
                PreloadBank(__instance.BodySilenced);
                PreloadBank(__instance.TailSilenced);
                PreloadBank(__instance.DoubletSilenced);
            }
            else
            {
                PreloadBank(__instance.Body);
                PreloadBank(__instance.Tail);
                PreloadBank(__instance.Doublet);
            }
        }
        catch (Exception ex)
        {
            FailClips(ex, nameof(WeaponSoundSilencedPostfix));
        }
    }

    private static void PreloadElements(BaseSoundPlayer.SoundElement[]? elements)
    {
        if (elements == null)
            return;
        for (int i = 0; i < elements.Length; i++)
        {
            BaseSoundPlayer.SoundElement? element = elements[i];
            if (element != null)
                PreloadClips(element.SoundClips);
        }
    }

    /// <summary>Walks <c>SoundBank.Environments[i].Clips[j].Clips[k]</c>. Banks are Unity objects, so a destroyed one is skipped through Unity's null check.</summary>
    private static void PreloadBank(SoundBank? bank)
    {
        if (bank == null)
            return;

        EnvironmentVariety[]? environments = bank.Environments;
        if (environments == null)
            return;

        for (int i = 0; i < environments.Length; i++)
        {
            DistanceVarity[]? distances = environments[i]?.Clips;
            if (distances == null)
                continue;
            for (int j = 0; j < distances.Length; j++)
                PreloadClips(distances[j]?.Clips);
        }
    }

    private static void PreloadClips(AudioClip[]? clips)
    {
        if (clips == null)
            return;
        for (int i = 0; i < clips.Length; i++)
            PreloadClip(clips[i]);
    }

    /// <summary>
    /// A clip that is unloaded and that background loading accepted gets its load queued; the flag makes that load
    /// asynchronous, exactly as the first play of the clip would trigger it. Loaded and loading clips are left alone.
    /// </summary>
    private static void PreloadClip(AudioClip? clip)
    {
        if (!Prepare(clip))
            return;

        _ownLoad = true;
        try
        {
            clip!.LoadAudioData();
        }
        finally
        {
            _ownLoad = false;
        }
    }
}
