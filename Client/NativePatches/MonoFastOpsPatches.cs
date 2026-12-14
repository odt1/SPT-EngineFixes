using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.NativePatches;

/// <summary>
/// Wave 5B: 100% bit-exact stop-the-world native fast-path caves in mono-2.0-bdwgc.dll
/// (Unity 2022.3.43f1, RSDS 84118EDF9E7A43D6B39AAD583715AA2F1).
/// Active on Solo, FIKA Host/Peer, and FIKA Headless; live-toggleable via
/// Settings.EnableBotPerfExperimental + Settings.FastMonoArrayAndCopy (and Settings.EnableNativePatches):
/// - Mono.ArrayClearFast (ves_icall_System_Array_ClearInternal_raw, RVA 0x1168C0, 5B -> 392B near cave;
///   tools/asm/mono_array_clear.s): leaf SSE2 fast path dropping TLS lookup, unmodified handle-stack
///   lock barrier, and scalar 8B zeroing loop while preserving 8B/16B aligned BDWGC-safe stores.
/// - Mono.WbarrierRangeCopy (mono_gc_wbarrier_range_copy, RVA 0x26FFF0, 5B -> 328B near cave;
///   tools/asm/mono_wbarrier_range.s): leaf overlap-safe SSE2/GPR inline copy for <= 64 B structs
///   with read-before-CAS dirty-page bit test, falling back to stock memcpy + mono_gc_dirty_range
///   for > 64 B, negative size, or gc_strict_wbarriers != 0.
/// </summary>
internal static class MonoFastOpsPatches
{
    // =========================================================================
    // 1. ves_icall_System_Array_ClearInternal_raw (RVA 0x1168C0, size 257B)
    // =========================================================================

    internal const long ArrayClearRva = 0x1168C0;
    internal const long ArrayClearResumeRva = 0x1168C5;
    internal const int ArrayClearResumeSlot = 0x180;

    // Exact stolen 5B at 0x1168C0..0x1168C4: mov qword ptr [rsp+0x08], rbx
    internal static readonly byte[] ArrayClearOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x08,
    };

    // tools/asm/mono_array_clear.s -> array_clear_cave..array_clear_cave_end (392 bytes; slot at 0x180)
    internal static readonly byte[] ArrayClearCave =
    {
        0x48, 0x85, 0xC9, 0x0F, 0x84, 0x6B, 0x01, 0x00, 0x00, 0x48, 0x8B, 0x01, 0x48, 0x85, 0xC0, 0x0F,
        0x84, 0x5F, 0x01, 0x00, 0x00, 0x4C, 0x8B, 0x08, 0x4D, 0x85, 0xC9, 0x0F, 0x84, 0x53, 0x01, 0x00,
        0x00, 0x4D, 0x8B, 0x09, 0x4D, 0x85, 0xC9, 0x0F, 0x84, 0x47, 0x01, 0x00, 0x00, 0x41, 0x80, 0x79,
        0x1A, 0x00, 0x0F, 0x84, 0x3C, 0x01, 0x00, 0x00, 0x41, 0xF6, 0x41, 0x20, 0x02, 0x0F, 0x84, 0x31,
        0x01, 0x00, 0x00, 0x85, 0xD2, 0x0F, 0x88, 0x29, 0x01, 0x00, 0x00, 0x45, 0x85, 0xC0, 0x0F, 0x88,
        0x20, 0x01, 0x00, 0x00, 0x0F, 0x84, 0xD0, 0x00, 0x00, 0x00, 0x4D, 0x63, 0x89, 0x90, 0x00, 0x00,
        0x00, 0x4D, 0x85, 0xC9, 0x0F, 0x88, 0x0A, 0x01, 0x00, 0x00, 0x0F, 0x84, 0xBA, 0x00, 0x00, 0x00,
        0x41, 0x89, 0xD2, 0x4D, 0x0F, 0xAF, 0xD1, 0x45, 0x89, 0xC3, 0x4D, 0x0F, 0xAF, 0xD9, 0x4E, 0x8D,
        0x54, 0x10, 0x20, 0x66, 0x0F, 0xEF, 0xC0, 0x31, 0xC0, 0x41, 0xF6, 0xC2, 0x07, 0x0F, 0x85, 0x98,
        0x00, 0x00, 0x00, 0x49, 0x83, 0xFB, 0x10, 0x72, 0x55, 0x41, 0xF6, 0xC2, 0x0F, 0x74, 0x0B, 0x49,
        0x89, 0x02, 0x49, 0x83, 0xC2, 0x08, 0x49, 0x83, 0xEB, 0x08, 0x49, 0x83, 0xFB, 0x40, 0x72, 0x25,
        0x66, 0x41, 0x0F, 0x7F, 0x02, 0x66, 0x41, 0x0F, 0x7F, 0x42, 0x10, 0x66, 0x41, 0x0F, 0x7F, 0x42,
        0x20, 0x66, 0x41, 0x0F, 0x7F, 0x42, 0x30, 0x49, 0x83, 0xC2, 0x40, 0x49, 0x83, 0xEB, 0x40, 0x49,
        0x83, 0xFB, 0x40, 0x73, 0xDB, 0x49, 0x83, 0xFB, 0x10, 0x72, 0x13, 0x66, 0x41, 0x0F, 0x7F, 0x02,
        0x49, 0x83, 0xC2, 0x10, 0x49, 0x83, 0xEB, 0x10, 0x49, 0x83, 0xFB, 0x10, 0x73, 0xED, 0x4D, 0x85,
        0xDB, 0x74, 0x37, 0x49, 0x83, 0xFB, 0x08, 0x72, 0x0D, 0x49, 0x89, 0x02, 0x49, 0x83, 0xC2, 0x08,
        0x49, 0x83, 0xEB, 0x08, 0x74, 0x24, 0x41, 0xF6, 0xC3, 0x04, 0x74, 0x07, 0x41, 0x89, 0x02, 0x49,
        0x83, 0xC2, 0x04, 0x41, 0xF6, 0xC3, 0x02, 0x74, 0x08, 0x66, 0x41, 0x89, 0x02, 0x49, 0x83, 0xC2,
        0x02, 0x41, 0xF6, 0xC3, 0x01, 0x74, 0x03, 0x41, 0x88, 0x02, 0xC3, 0x49, 0x83, 0xFB, 0x40, 0x72,
        0x25, 0xF3, 0x41, 0x0F, 0x7F, 0x02, 0xF3, 0x41, 0x0F, 0x7F, 0x42, 0x10, 0xF3, 0x41, 0x0F, 0x7F,
        0x42, 0x20, 0xF3, 0x41, 0x0F, 0x7F, 0x42, 0x30, 0x49, 0x83, 0xC2, 0x40, 0x49, 0x83, 0xEB, 0x40,
        0x49, 0x83, 0xFB, 0x40, 0x73, 0xDB, 0x49, 0x83, 0xFB, 0x10, 0x72, 0x92, 0xF3, 0x41, 0x0F, 0x7F,
        0x02, 0x49, 0x83, 0xC2, 0x10, 0x49, 0x83, 0xEB, 0x10, 0x49, 0x83, 0xFB, 0x10, 0x73, 0xED, 0xE9,
        0x7A, 0xFF, 0xFF, 0xFF, 0x48, 0x89, 0x5C, 0x24, 0x08, 0xFF, 0x25, 0x01, 0x00, 0x00, 0x00, 0x90,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] ArrayClearCaveSlots =
    {
        (ArrayClearResumeSlot, ArrayClearResumeRva),
    };

    // =========================================================================
    // 2. mono_gc_wbarrier_range_copy (RVA 0x26FFF0, size 45B)
    // =========================================================================

    internal const long WbarrierRangeRva = 0x26FFF0;
    internal const long WbarrierRangeResumeRva = 0x26FFF5;
    internal const long GcStrictWbarriersRva = 0x75488C;
    internal const long GcIncrementalRva = 0x74DCA4;
    internal const long GcDirtyPagesRva = 0x7B5680;
    internal const long GcDirtyInnerRva = 0x4E5470;

    internal const int WbarrierRangeStrictSlot = 0x120;
    internal const int WbarrierRangeGcIncSlot = 0x128;
    internal const int WbarrierRangeDirtyPagesSlot = 0x130;
    internal const int WbarrierRangeGcDirtyInnerSlot = 0x138;
    internal const int WbarrierRangeResumeSlot = 0x140;

    // Exact stolen 5B at 0x26FFF0..0x26FFF4: mov qword ptr [rsp+0x08], rbx
    internal static readonly byte[] WbarrierRangeOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x08,
    };

    // tools/asm/mono_wbarrier_range.s -> wbarrier_range_cave..wbarrier_range_cave_end (328 bytes)
    internal static readonly byte[] WbarrierRangeCave =
    {
        0x4C, 0x8B, 0x0D, 0x19, 0x01, 0x00, 0x00, 0x41, 0x83, 0x39, 0x00, 0x0F, 0x85, 0x00, 0x01, 0x00,
        0x00, 0x41, 0x83, 0xF8, 0x40, 0x0F, 0x87, 0xF6, 0x00, 0x00, 0x00, 0x45, 0x89, 0xC0, 0x41, 0x83,
        0xF8, 0x10, 0x0F, 0x82, 0x86, 0x00, 0x00, 0x00, 0x41, 0x83, 0xF8, 0x20, 0x77, 0x50, 0xF3, 0x0F,
        0x6F, 0x02, 0xF3, 0x42, 0x0F, 0x6F, 0x4C, 0x02, 0xF0, 0xF3, 0x0F, 0x7F, 0x01, 0xF3, 0x42, 0x0F,
        0x7F, 0x4C, 0x01, 0xF0, 0x4C, 0x8B, 0x0D, 0xDD, 0x00, 0x00, 0x00, 0x41, 0x83, 0x39, 0x00, 0x74,
        0x2C, 0x49, 0x89, 0xCA, 0x49, 0xC1, 0xEA, 0x0C, 0x41, 0x81, 0xE2, 0xFF, 0xFF, 0x1F, 0x00, 0x4C,
        0x8B, 0x0D, 0xCA, 0x00, 0x00, 0x00, 0x44, 0x89, 0xD0, 0x48, 0xC1, 0xE8, 0x06, 0x4D, 0x8B, 0x1C,
        0xC1, 0x4D, 0x0F, 0xA3, 0xD3, 0x72, 0x06, 0xFF, 0x25, 0xBB, 0x00, 0x00, 0x00, 0xC3, 0xF3, 0x0F,
        0x6F, 0x02, 0xF3, 0x0F, 0x6F, 0x4A, 0x10, 0xF3, 0x42, 0x0F, 0x6F, 0x54, 0x02, 0xE0, 0xF3, 0x42,
        0x0F, 0x6F, 0x5C, 0x02, 0xF0, 0xF3, 0x0F, 0x7F, 0x01, 0xF3, 0x0F, 0x7F, 0x49, 0x10, 0xF3, 0x42,
        0x0F, 0x7F, 0x54, 0x01, 0xE0, 0xF3, 0x42, 0x0F, 0x7F, 0x5C, 0x01, 0xF0, 0xEB, 0x96, 0x41, 0x83,
        0xF8, 0x08, 0x72, 0x15, 0x48, 0x8B, 0x02, 0x4E, 0x8B, 0x54, 0x02, 0xF8, 0x48, 0x89, 0x01, 0x4E,
        0x89, 0x54, 0x01, 0xF8, 0xE9, 0x7B, 0xFF, 0xFF, 0xFF, 0x41, 0x83, 0xF8, 0x04, 0x72, 0x13, 0x8B,
        0x02, 0x46, 0x8B, 0x54, 0x02, 0xFC, 0x89, 0x01, 0x46, 0x89, 0x54, 0x01, 0xFC, 0xE9, 0x62, 0xFF,
        0xFF, 0xFF, 0x41, 0x83, 0xF8, 0x02, 0x72, 0x17, 0x0F, 0xB7, 0x02, 0x46, 0x0F, 0xB7, 0x54, 0x02,
        0xFE, 0x66, 0x89, 0x01, 0x66, 0x46, 0x89, 0x54, 0x01, 0xFE, 0xE9, 0x45, 0xFF, 0xFF, 0xFF, 0x45,
        0x85, 0xC0, 0x0F, 0x84, 0x3C, 0xFF, 0xFF, 0xFF, 0x8A, 0x02, 0x88, 0x01, 0xE9, 0x33, 0xFF, 0xFF,
        0xFF, 0x48, 0x89, 0x5C, 0x24, 0x08, 0xFF, 0x25, 0x24, 0x00, 0x00, 0x00, 0x0F, 0x1F, 0x40, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] WbarrierRangeCaveSlots =
    {
        (WbarrierRangeStrictSlot, GcStrictWbarriersRva),
        (WbarrierRangeGcIncSlot, GcIncrementalRva),
        (WbarrierRangeDirtyPagesSlot, GcDirtyPagesRva),
        (WbarrierRangeGcDirtyInnerSlot, GcDirtyInnerRva),
        (WbarrierRangeResumeSlot, WbarrierRangeResumeRva),
    };

    // =========================================================================
    // Patch slot state
    // =========================================================================

    private sealed class NearCaveSlot
    {
        public readonly string Name;
        public readonly long Rva;
        public readonly byte[] Original;
        public readonly byte[] CaveTemplate;
        public readonly (int Offset, long Rva)[] Slots;

        public IntPtr Target;
        public IntPtr CaveAddress;
        public NativePatchEngine.BytePatch? Patch;
        public bool Ready;
        public bool Failed;

        public NearCaveSlot(
            string name,
            long rva,
            byte[] original,
            byte[] caveTemplate,
            (int Offset, long Rva)[] slots)
        {
            Name = name;
            Rva = rva;
            Original = original;
            CaveTemplate = caveTemplate;
            Slots = slots;
        }

        public bool IsApplied => Patch != null && Patch.Applied;

        public void Prepare(long monoBase, ManualLogSource log, bool detailed)
        {
            Target = IntPtr.Zero;
            CaveAddress = IntPtr.Zero;
            Patch = null;
            Ready = false;
            Failed = false;

            IntPtr addr = new IntPtr(monoBase + Rva);
            if (!NativePatchEngine.VerifyBytes(addr, Original))
            {
                log.LogWarning($"[MonoFastOpsPatches] Original byte mismatch for '{Name}' at RVA 0x{Rva:X}; skipping.");
                return;
            }

            Target = addr;
            Ready = true;
            if (detailed)
                log.LogInfo($"[MonoFastOpsPatches] Verified '{Name}' at 0x{addr.ToInt64():X} ({Original.Length}B -> {CaveTemplate.Length}B near cave).");
        }

        public void Sync(IntPtr monoBase, bool enable, ManualLogSource log)
        {
            bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;

            if (!enable)
            {
                if (Patch != null && Patch.Applied && Patch.SetEnabled(false, log) && detailed)
                    log.LogInfo($"[MonoFastOpsPatches] {Name}: OFF (RVA 0x{Rva:X})");
                return;
            }

            if (!Ready || Failed)
                return;

            if (Patch == null)
            {
                byte[] caveCode = (byte[])CaveTemplate.Clone();
                long baseLong = monoBase.ToInt64();
                for (int i = 0; i < Slots.Length; i++)
                {
                    var (offset, slotRva) = Slots[i];
                    NativePatchEngine.WriteUInt64(caveCode, offset, unchecked((ulong)(baseLong + slotRva)));
                }

                // Allocate near mono-2.0-bdwgc.dll base (+/- 1.9375 GB via VirtualQuery MEM_FREE slab)
                // so 5B rel32 jump succeeds even under low-32-bit ASLR (FIKA Headless / Wine).
                IntPtr cave = NativePatchEngine.AllocateNearCave(Name, monoBase, caveCode);
                if (cave == IntPtr.Zero)
                {
                    log.LogError($"[MonoFastOpsPatches] Failed to allocate near cave '{Name}'; disabling site.");
                    Failed = true;
                    return;
                }

                byte[] jmp;
                try
                {
                    jmp = NativePatchEngine.MakeRel32Jump(Target, cave, Original.Length);
                }
                catch (Exception ex)
                {
                    log.LogError($"[MonoFastOpsPatches] Rel32 jump out of range for '{Name}': {ex.Message}");
                    Failed = true;
                    return;
                }

                CaveAddress = cave;
                Patch = new NativePatchEngine.BytePatch(Name, Target, Original, jmp);
            }

            if (!Patch.Applied)
            {
                if (Patch.SetEnabled(true, log))
                {
                    if (detailed)
                        log.LogInfo($"[MonoFastOpsPatches] {Name}: ON (RVA 0x{Rva:X}, cave=0x{CaveAddress.ToInt64():X})");
                }
                else
                {
                    log.LogWarning($"[MonoFastOpsPatches] BytePatch failed for '{Name}'; disabling site.");
                    Patch = null;
                    Failed = true;
                }
            }
        }

        public void Shutdown(ManualLogSource log)
        {
            if (Patch != null && Patch.Applied)
                Patch.SetEnabled(false, log);
            Patch = null;
            Target = IntPtr.Zero;
            CaveAddress = IntPtr.Zero;
            Ready = false;
            Failed = false;
        }
    }

    private static readonly NearCaveSlot SlotArrayClear = new(
        "Mono.ArrayClearFast",
        ArrayClearRva,
        ArrayClearOriginal,
        ArrayClearCave,
        ArrayClearCaveSlots);

    private static readonly NearCaveSlot SlotWbarrierRange = new(
        "Mono.WbarrierRangeCopy",
        WbarrierRangeRva,
        WbarrierRangeOriginal,
        WbarrierRangeCave,
        WbarrierRangeCaveSlots);

    private static bool _ready;
    private static int _loggedMask = -1;

    public static bool IsArrayClearActive => SlotArrayClear.IsApplied;
    public static bool IsWbarrierRangeActive => SlotWbarrierRange.IsApplied;
    public static bool IsActive => SlotArrayClear.IsApplied || SlotWbarrierRange.IsApplied;

    internal static void Init(ManualLogSource log)
    {
        _ready = false;
        _loggedMask = -1;

        if (!NativeBridge.Available || !BuildVerifier.MonoBdwgcMatched || BuildVerifier.MonoBdwgcBase == IntPtr.Zero)
        {
            string reason = !NativeBridge.Available
                ? "EngineFixesNative.dll unavailable"
                : "mono-2.0-bdwgc.dll build mismatch";
            if (Settings.FastMonoArrayAndCopy != null)
                RuntimeGate.MarkUnavailable(Settings.FastMonoArrayAndCopy, reason);
            return;
        }

        long monoBase = BuildVerifier.MonoBdwgcBase.ToInt64();
        bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;

        SlotArrayClear.Prepare(monoBase, log, detailed);
        SlotWbarrierRange.Prepare(monoBase, log, detailed);

        if (!SlotArrayClear.Ready && !SlotWbarrierRange.Ready)
        {
            if (Settings.FastMonoArrayAndCopy != null)
                RuntimeGate.MarkUnavailable(Settings.FastMonoArrayAndCopy, "mono-2.0-bdwgc.dll byte signature mismatch");
            return;
        }

        _ready = true;
    }

    internal static void Apply(ManualLogSource log)
    {
        if (!_ready)
            return;

        bool nativeMasterOn = Settings.EnableNativePatches == null
            || (Settings.EnableNativePatches.Value
                && !RuntimeGate.IsFailed(Settings.EnableNativePatches)
                && !RuntimeGate.IsUnavailable(Settings.EnableNativePatches));

        bool want = nativeMasterOn
            && Settings.EnableBotPerfExperimental != null
            && Settings.FastMonoArrayAndCopy != null
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.FastMonoArrayAndCopy);

        IntPtr monoBase = BuildVerifier.MonoBdwgcBase;
        SlotArrayClear.Sync(monoBase, want, log);
        SlotWbarrierRange.Sync(monoBase, want, log);

        if (want
            && (!SlotArrayClear.Ready || SlotArrayClear.Failed)
            && (!SlotWbarrierRange.Ready || SlotWbarrierRange.Failed)
            && Settings.FastMonoArrayAndCopy != null)
        {
            RuntimeGate.MarkUnavailable(Settings.FastMonoArrayAndCopy, "native cave allocation/patch failed");
        }

        int ac = SlotArrayClear.IsApplied ? 1 : 0;
        int wb = SlotWbarrierRange.IsApplied ? 1 : 0;
        int mask = ac | (wb << 1);
        if (mask != _loggedMask && (_loggedMask >= 0 || mask != 0))
        {
            _loggedMask = mask;
            if (mask != 0)
                log.LogInfo($"[MonoFastOpsPatches] Active: ArrayClear={ac}/1, WbarrierRangeCopy={wb}/1");
            else
                log.LogInfo("[MonoFastOpsPatches] OFF");
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        SlotWbarrierRange.Shutdown(log);
        SlotArrayClear.Shutdown(log);
        _ready = false;
        _loggedMask = -1;
    }
}
