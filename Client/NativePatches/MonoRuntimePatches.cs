using System;
using System.Reflection;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.NativePatches;

/// <summary>
/// Stop-the-world native patches for mono-2.0-bdwgc.dll (Unity 2022.3.43f1, RSDS
/// 84118EDF9E7A43D6B39AAD583715AA2F1):
/// - FastMonoWriteBarriers: GC_dirty_inner read-before-CAS fast path + mono_gc_wbarrier_set_field
///   leaf fast path when suspend policy == PREEMPTIVE (1).
/// - SkipMonoCoopGcStubs: 4 cooperative-GC safe-region entry/exit stubs that always no-op under
///   Unity's preemptive suspend policy.
/// </summary>
internal static class MonoRuntimePatches
{
    internal const long GcDirtyRva = 0x4E5490;
    internal const long WbarrierRva = 0x1C5560;
    internal const long CoopGcEnterUnbalRva = 0x88110;
    internal const long CoopGcEnterInfoRva = 0x88190;
    internal const long CoopGcExitInternalRva = 0x884C0;
    internal const long CoopGcExitUnbalRva = 0x88790;

    // mono-2.0-bdwgc!GC_dirty_inner+0x20 (RVA 0x4E5490, 25B; tools/asm/gc_dirty_check.sh)
    internal static readonly byte[] GcDirtyOriginal =
    {
        0x41, 0x0F, 0x0D, 0x0C, 0xD1, 0x49, 0x8B, 0x04, 0xD1, 0x48, 0x8B, 0xC8, 0x4C, 0x0F, 0xAB, 0xC1,
        0xF0, 0x49, 0x0F, 0xB1, 0x0C, 0xD1, 0x75, 0xED, 0xC3,
    };

    internal static readonly byte[] GcDirtyPatched =
    {
        0x49, 0x8B, 0x04, 0xD1, 0x48, 0x89, 0xC1, 0x4C, 0x0F, 0xAB, 0xC1, 0x72, 0x08, 0xF0, 0x49, 0x0F,
        0xB1, 0x0C, 0xD1, 0x75, 0xEF, 0xC3, 0x90, 0x90, 0x90,
    };

    // mono-2.0-bdwgc!mono_gc_wbarrier_set_field (RVA 0x1C5560, 107B + 160B slow cave; tools/asm/mono_wbarrier.s)
    internal static readonly byte[] WbarrierOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18, 0x56, 0x48, 0x83, 0xEC, 0x30, 0x48,
        0x8D, 0x44, 0x24, 0x20, 0x33, 0xDB, 0x39, 0x1D, 0x4C, 0xB8, 0x58, 0x00, 0x49, 0x8B, 0xE8, 0x48,
        0x89, 0x44, 0x24, 0x20, 0x48, 0x8B, 0xF2, 0x48, 0x8D, 0x05, 0x1A, 0x9C, 0x4D, 0x00, 0x48, 0x89,
        0x44, 0x24, 0x28, 0x74, 0x33, 0x65, 0x48, 0x8B, 0x0C, 0x25, 0x30, 0x00, 0x00, 0x00, 0x8B, 0x05,
        0xD4, 0xB7, 0x58, 0x00, 0x83, 0xF8, 0x40, 0x73, 0x0A, 0x48, 0x8B, 0x8C, 0xC1, 0x80, 0x14, 0x00,
        0x00, 0xEB, 0x18, 0x48, 0x8B, 0x91, 0x80, 0x17, 0x00, 0x00, 0x48, 0x85, 0xD2, 0x74, 0x09, 0x83,
        0xC0, 0xC0, 0x48, 0x8B, 0x0C, 0xC2, 0xEB, 0x03, 0x48, 0x8B, 0xCB,
    };

    internal static readonly byte[] WbarrierPatched =
    {
        0x80, 0x3D, 0x59, 0x0A, 0x85, 0x00, 0x01, 0x75, 0x3B, 0x4C, 0x89, 0x02, 0x4D, 0x85, 0xC0, 0x74,
        0x32, 0x83, 0x3D, 0x2C, 0x87, 0x58, 0x00, 0x00, 0x74, 0x29, 0x48, 0x89, 0xD1, 0x48, 0xC1, 0xEA,
        0x0C, 0x81, 0xE2, 0xFF, 0xFF, 0x1F, 0x00, 0x4C, 0x8D, 0x0D, 0xF2, 0x00, 0x5F, 0x00, 0x89, 0xD0,
        0x48, 0xC1, 0xE8, 0x06, 0x4D, 0x8B, 0x14, 0xC1, 0x49, 0x0F, 0xA3, 0xD2, 0x72, 0x05, 0xE9, 0xCD,
        0xFE, 0x31, 0x00, 0xC3, 0xFF, 0x25, 0x06, 0x00, 0x00, 0x00, 0x90, 0x0F, 0x1F, 0x44, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
        0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
    };

    internal static readonly byte[] WbarrierSlowCave =
    {
        0x48, 0x89, 0x5C, 0x24, 0x10, 0x48, 0x89, 0x6C, 0x24, 0x18, 0x56, 0x48, 0x83, 0xEC, 0x30, 0x48,
        0x8D, 0x44, 0x24, 0x20, 0x31, 0xDB, 0x4C, 0x8B, 0x0D, 0x63, 0x00, 0x00, 0x00, 0x41, 0x39, 0x19,
        0x4C, 0x89, 0xC5, 0x48, 0x89, 0x44, 0x24, 0x20, 0x48, 0x89, 0xD6, 0x48, 0x8B, 0x05, 0x56, 0x00,
        0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x28, 0x74, 0x37, 0x65, 0x48, 0x8B, 0x0C, 0x25, 0x30, 0x00,
        0x00, 0x00, 0x4C, 0x8B, 0x0D, 0x47, 0x00, 0x00, 0x00, 0x41, 0x8B, 0x01, 0x83, 0xF8, 0x40, 0x73,
        0x0A, 0x48, 0x8B, 0x8C, 0xC1, 0x80, 0x14, 0x00, 0x00, 0xEB, 0x18, 0x48, 0x8B, 0x91, 0x80, 0x17,
        0x00, 0x00, 0x48, 0x85, 0xD2, 0x74, 0x09, 0x83, 0xC0, 0xC0, 0x48, 0x8B, 0x0C, 0xC2, 0xEB, 0x03,
        0x48, 0x89, 0xD9, 0xFF, 0x25, 0x1F, 0x00, 0x00, 0x00, 0x0F, 0x1F, 0x80, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal const int WbarrierSlowPtrSlot = 0x50;
    internal static readonly (int Offset, long Rva)[] WbarrierSlowSlots =
    {
        (0x80, 0x750DC8),
        (0x88, 0x69F1A8),
        (0x90, 0x750D78),
        (0x98, 0x1C55CB),
    };

    // 4 cooperative-GC safe-region stubs (tools/asm/mono_gc_safe.s)
    internal static readonly byte[] CoopGcEnterUnbalOriginal =
    {
        0x48, 0x83, 0xEC, 0x38, 0x83, 0x3D, 0xAD, 0x8C, 0x6C, 0x00, 0x00, 0x48, 0x8D, 0x05, 0x6E, 0xE5,
        0x5F, 0x00, 0x48, 0x89, 0x44, 0x24, 0x28, 0x48, 0x89, 0x4C, 0x24, 0x20, 0x74, 0x4D, 0x65, 0x48,
        0x8B, 0x0C, 0x25, 0x30, 0x00, 0x00, 0x00,
    };

    internal static readonly byte[] CoopGcEnterUnbalPatched =
    {
        0x0F, 0xBE, 0x05, 0xA9, 0xDE, 0x98, 0x00, 0x83, 0xE8, 0x01, 0x75, 0x01, 0xC3, 0xFF, 0x25, 0x05,
        0x00, 0x00, 0x00, 0x90, 0x0F, 0x1F, 0x40, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
    };

    internal static readonly byte[] CoopGcEnterUnbalSlowCave =
    {
        0x48, 0x83, 0xEC, 0x38, 0x4C, 0x8B, 0x0D, 0x65, 0x00, 0x00, 0x00, 0x48, 0x8B, 0x05, 0x66, 0x00,
        0x00, 0x00, 0x41, 0x83, 0x39, 0x00, 0x48, 0x89, 0x44, 0x24, 0x28, 0x48, 0x89, 0x4C, 0x24, 0x20,
        0x74, 0x37, 0x65, 0x48, 0x8B, 0x0C, 0x25, 0x30, 0x00, 0x00, 0x00, 0x4C, 0x8B, 0x0D, 0x4E, 0x00,
        0x00, 0x00, 0x41, 0x8B, 0x01, 0x83, 0xF8, 0x40, 0x73, 0x0A, 0x48, 0x8B, 0x8C, 0xC1, 0x80, 0x14,
        0x00, 0x00, 0xEB, 0x17, 0x48, 0x8B, 0x91, 0x80, 0x17, 0x00, 0x00, 0x48, 0x85, 0xD2, 0x74, 0x09,
        0x83, 0xC0, 0xC0, 0x48, 0x8B, 0x0C, 0xC2, 0xEB, 0x02, 0x31, 0xC9, 0x48, 0x8D, 0x54, 0x24, 0x20,
        0xFF, 0x15, 0x22, 0x00, 0x00, 0x00, 0x48, 0x83, 0xC4, 0x38, 0xC3, 0x0F, 0x1F, 0x44, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal const int CoopGcEnterUnbalSlowPtrSlot = 0x18;
    internal static readonly (int Offset, long Rva)[] CoopGcEnterUnbalSlowSlots =
    {
        (0x70, 0x750DC8),
        (0x78, 0x686690),
        (0x80, 0x750D78),
        (0x88, 0x88190),
    };

    internal static readonly byte[] CoopGcEnterInfoOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x18, 0x55, 0x56, 0x57, 0x48, 0x81, 0xEC, 0x40, 0x01, 0x00, 0x00, 0x48,
        0x8B, 0x05, 0x52, 0x21, 0x6C, 0x00, 0x48, 0x33, 0xC4, 0x48, 0x89, 0x84, 0x24, 0x30, 0x01, 0x00,
        0x00, 0x48, 0x8B, 0xD9, 0x48, 0x8B, 0xFA, 0x0F, 0xBE, 0x0D, 0x02, 0xDE, 0x98, 0x00, 0x83, 0xE9,
        0x01, 0x0F, 0x84, 0x3B, 0x02, 0x00, 0x00,
    };

    internal static readonly byte[] CoopGcEnterInfoPatched =
    {
        0x0F, 0xBE, 0x05, 0x29, 0xDE, 0x98, 0x00, 0x83, 0xE8, 0x01, 0x75, 0x01, 0xC3, 0x48, 0x89, 0x5C,
        0x24, 0x18, 0x55, 0x56, 0x57, 0x48, 0x81, 0xEC, 0x40, 0x01, 0x00, 0x00, 0x48, 0x89, 0xCB, 0x89,
        0xC1, 0x48, 0x89, 0xD7, 0x48, 0x8B, 0x05, 0x3D, 0x21, 0x6C, 0x00, 0x48, 0x31, 0xE0, 0x48, 0x89,
        0x84, 0x24, 0x30, 0x01, 0x00, 0x00, 0x90,
    };

    internal static readonly byte[] CoopGcExitInternalOriginal =
    {
        0x40, 0x53, 0x48, 0x83, 0xEC, 0x50, 0x48, 0x8B, 0xD9, 0x0F, 0xBE, 0x0D, 0xF0, 0xDA, 0x98, 0x00,
        0x83, 0xE9, 0x01, 0x0F, 0x84, 0xE5, 0x01, 0x00, 0x00,
    };

    internal static readonly byte[] CoopGcExitInternalPatched =
    {
        0x0F, 0xBE, 0x05, 0xF9, 0xDA, 0x98, 0x00, 0x83, 0xE8, 0x01, 0x75, 0x01, 0xC3, 0x53, 0x48, 0x83,
        0xEC, 0x50, 0x48, 0x89, 0xCB, 0x89, 0xC1, 0x90, 0x90,
    };

    internal static readonly byte[] CoopGcExitUnbalOriginal =
    {
        0x48, 0x83, 0xEC, 0x38, 0x48, 0x8D, 0x05, 0x7D, 0xDF, 0x5F, 0x00, 0x48, 0x89, 0x54, 0x24, 0x20,
        0x48, 0x8D, 0x54, 0x24, 0x20, 0x48, 0x89, 0x44, 0x24, 0x28, 0xE8, 0x11, 0xFD, 0xFF, 0xFF,
    };

    internal static readonly byte[] CoopGcExitUnbalPatched =
    {
        0x80, 0x3D, 0x29, 0xD8, 0x98, 0x00, 0x01, 0x75, 0x01, 0xC3, 0xFF, 0x25, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90,
    };

    internal static readonly byte[] CoopGcExitUnbalSlowCave =
    {
        0x48, 0x83, 0xEC, 0x38, 0x48, 0x8B, 0x05, 0x1D, 0x00, 0x00, 0x00, 0x48, 0x89, 0x54, 0x24, 0x20,
        0x48, 0x8D, 0x54, 0x24, 0x20, 0x48, 0x89, 0x44, 0x24, 0x28, 0xFF, 0x15, 0x10, 0x00, 0x00, 0x00,
        0x48, 0x83, 0xC4, 0x38, 0xC3, 0x0F, 0x1F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal const int CoopGcExitUnbalSlowPtrSlot = 0x10;
    internal static readonly (int Offset, long Rva)[] CoopGcExitUnbalSlowSlots =
    {
        (0x28, 0x686718),
        (0x30, 0x884C0),
    };

    private sealed class MonoPatchSlot
    {
        public readonly string Name;
        public readonly long Rva;
        public readonly byte[] Original;
        public readonly byte[] Replacement;
        public readonly byte[]? SlowCave;
        public readonly int SlowPtrSlot;
        public readonly (int Offset, long Rva)[] SlowSlots;

        public NativePatchEngine.BytePatch? Patch;
        public IntPtr CaveAddress;
        public bool Failed;

        public MonoPatchSlot(
            string name,
            long rva,
            byte[] original,
            byte[] replacement,
            byte[]? slowCave = null,
            int slowPtrSlot = -1,
            (int Offset, long Rva)[]? slowSlots = null)
        {
            Name = name;
            Rva = rva;
            Original = original;
            Replacement = replacement;
            SlowCave = slowCave;
            SlowPtrSlot = slowPtrSlot;
            SlowSlots = slowSlots ?? Array.Empty<(int, long)>();
        }

        public bool TryAdoptPreapplied(IntPtr moduleBase, ManualLogSource log)
        {
            if (Patch != null || SlowCave != null || moduleBase == IntPtr.Zero)
                return false;

            IntPtr target = new IntPtr(moduleBase.ToInt64() + Rva);
            if (!NativePatchEngine.VerifyBytes(target, Replacement))
                return false;

            Patch = new NativePatchEngine.BytePatch(Name, target, Original, Replacement, initiallyApplied: true);
            if (Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value)
                log.LogInfo($"[MonoRuntimePatches] {Name}: adopted early patch from preloader (RVA 0x{Rva:X})");
            return true;
        }

        public void Sync(IntPtr moduleBase, bool enable, ManualLogSource log)
        {
            if (!enable)
            {
                if (Patch != null && Patch.Applied)
                {
                    if (Patch.SetEnabled(false, log))
                        LogState(log, enabled: false);
                }
                return;
            }

            if (Failed)
                return;

            if (Patch == null)
            {
                IntPtr target = new IntPtr(moduleBase.ToInt64() + Rva);
                if (!NativePatchEngine.VerifyBytes(target, Original))
                {
                    log.LogWarning($"[MonoRuntimePatches] Original byte mismatch for '{Name}' at RVA 0x{Rva:X}; skipping.");
                    Failed = true;
                    return;
                }

                byte[] patched;
                if (SlowCave != null)
                {
                    byte[] cave = (byte[])SlowCave.Clone();
                    for (int i = 0; i < SlowSlots.Length; i++)
                    {
                        var (offset, slotRva) = SlowSlots[i];
                        NativePatchEngine.WriteUInt64(cave, offset, unchecked((ulong)(moduleBase.ToInt64() + slotRva)));
                    }

                    // All three Mono slow caves are entered via indirect 64-bit jmp [rip+disp] and use
                    // 64-bit absolute literal pools internally (zero rel32 targets), so allocating in
                    // unrestricted 64-bit VA avoids low-4 GB contention (e.g. FIKA Headless / Wine ASLR).
                    IntPtr caveAddr = NativePatchEngine.AllocateCave($"{Name}.SlowCave", cave);
                    if (caveAddr == IntPtr.Zero)
                    {
                        log.LogError($"[MonoRuntimePatches] Failed to allocate slow cave for '{Name}'; skipping.");
                        Failed = true;
                        return;
                    }

                    CaveAddress = caveAddr;
                    patched = (byte[])Replacement.Clone();
                    NativePatchEngine.WriteUInt64(patched, SlowPtrSlot, unchecked((ulong)caveAddr.ToInt64()));
                }
                else
                {
                    patched = Replacement;
                }

                Patch = new NativePatchEngine.BytePatch(Name, target, Original, patched);
            }

            if (!Patch.Applied)
            {
                if (Patch.SetEnabled(true, log))
                    LogState(log, enabled: true);
            }
        }

        public void Shutdown(ManualLogSource log)
        {
            if (Patch != null && Patch.Applied)
                Patch.SetEnabled(false, log);
            Patch = null;
            CaveAddress = IntPtr.Zero;
            Failed = false;
        }

        private void LogState(ManualLogSource log, bool enabled)
        {
            bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
            if (detailed && enabled && CaveAddress != IntPtr.Zero)
                log.LogInfo($"[MonoRuntimePatches] {Name}: ON (RVA 0x{Rva:X}, slowCave=0x{CaveAddress.ToInt64():X})");
            else if (detailed)
                log.LogInfo($"[MonoRuntimePatches] {Name}: {(enabled ? "ON" : "OFF")} (RVA 0x{Rva:X})");
        }
    }

    private static readonly MonoPatchSlot[] WriteBarrierSlots =
    {
        new("Mono.GcDirtyFastPath", GcDirtyRva, GcDirtyOriginal, GcDirtyPatched),
        new("Mono.WbarrierSetField", WbarrierRva, WbarrierOriginal, WbarrierPatched,
            WbarrierSlowCave, WbarrierSlowPtrSlot, WbarrierSlowSlots),
    };

    private static readonly MonoPatchSlot[] CoopGcSlots =
    {
        new("Mono.CoopGcEnterUnbal", CoopGcEnterUnbalRva, CoopGcEnterUnbalOriginal, CoopGcEnterUnbalPatched,
            CoopGcEnterUnbalSlowCave, CoopGcEnterUnbalSlowPtrSlot, CoopGcEnterUnbalSlowSlots),
        new("Mono.CoopGcEnterInfo", CoopGcEnterInfoRva, CoopGcEnterInfoOriginal, CoopGcEnterInfoPatched),
        new("Mono.CoopGcExitInternal", CoopGcExitInternalRva, CoopGcExitInternalOriginal, CoopGcExitInternalPatched),
        new("Mono.CoopGcExitUnbal", CoopGcExitUnbalRva, CoopGcExitUnbalOriginal, CoopGcExitUnbalPatched,
            CoopGcExitUnbalSlowCave, CoopGcExitUnbalSlowPtrSlot, CoopGcExitUnbalSlowSlots),
    };

    private const string PreloaderAssemblyName = "ODT-EngineFixes.Preloader";
    private const string PreloaderTypeName = "EngineFixes.Preloader.EarlyMonoPreloader";

    private static bool _ready;
    private static bool _typeHashReady;
    private static int _typeHashLoggedState = -1;
    private static int _writeBarriersLoggedCount = -1;
    private static int _coopGcLoggedCount = -1;

    internal static bool IsTypeHashReady => _typeHashReady;

    internal static void Init(ManualLogSource log)
    {
        _ready = BuildVerifier.MonoBdwgcMatched && BuildVerifier.MonoBdwgcBase != IntPtr.Zero && NativeBridge.Available;
        _typeHashReady = false;
        _typeHashLoggedState = -1;
        _writeBarriersLoggedCount = -1;
        _coopGcLoggedCount = -1;

        if (!_ready)
        {
            RevertEarlyPreloaderPatchesIfLoaded(log);
            string reason = !NativeBridge.Available
                ? "EngineFixesNative.dll unavailable"
                : "mono-2.0-bdwgc.dll build mismatch";
            if (Settings.FastMonoWriteBarriers != null)
                RuntimeGate.MarkUnavailable(Settings.FastMonoWriteBarriers, reason);
            if (Settings.SkipMonoCoopGcStubs != null)
                RuntimeGate.MarkUnavailable(Settings.SkipMonoCoopGcStubs, reason);
            return;
        }

        // Adopt early GC_dirty_inner fast-path ONLY when ODT-EngineFixes.Preloader.dll actually applied it,
        // so live DisableAllFixes, toggling OFF, and Shutdown restore GcDirtyOriginal cleanly without adopting
        // bytes written by any other mod.
        if (IsPreloaderGcDirtyApplied())
            WriteBarrierSlots[0].TryAdoptPreapplied(BuildVerifier.MonoBdwgcBase, log);

        if (NativeBridge.TryMonoTypeHashInit(BuildVerifier.MonoBdwgcBase, out string typeHashErr))
        {
            _typeHashReady = true;
        }
        else
        {
            log.LogWarning($"[MonoRuntimePatches] Native type_hash unavailable (managed TypeByName cache remains active): {typeHashErr}");
        }
    }

    internal static void RevertEarlyPreloaderPatchesIfLoaded(ManualLogSource log)
    {
        IntPtr monoBase = BuildVerifier.MonoBdwgcBase;
        if (monoBase == IntPtr.Zero)
        {
            IntPtr hMono = NativeBridge.GetModuleHandle("mono-2.0-bdwgc.dll");
            if (hMono != IntPtr.Zero
                && BuildVerifier.TryReadInMemoryRsds(hMono, out string? pdbId, out uint imgSize, out uint stamp)
                && string.Equals(pdbId, BuildVerifier.ExpectedMonoBdwgcPdbId, StringComparison.OrdinalIgnoreCase)
                && imgSize == BuildVerifier.ExpectedMonoBdwgcImageSize
                && stamp == BuildVerifier.ExpectedMonoBdwgcTimeDateStamp)
            {
                monoBase = hMono;
            }
        }
        else if (!BuildVerifier.MonoBdwgcMatched)
        {
            monoBase = IntPtr.Zero;
        }

        bool preloaderAppliedGcDirty = IsPreloaderGcDirtyApplied();
        if (NativeBridge.TryRevertEarlyPreloaderPatches(
            monoBase,
            preloaderAppliedGcDirty,
            GcDirtyRva,
            GcDirtyOriginal,
            GcDirtyPatched,
            out bool revertedTypeHash,
            out bool revertedGcDirty))
        {
            if (revertedGcDirty)
                MarkPreloaderGcDirtyReverted();
            log.LogInfo($"[MonoRuntimePatches] Reverted early preloader patches (type_hash={revertedTypeHash}, gc_dirty={revertedGcDirty}).");
        }
    }

    internal static void Apply(ManualLogSource log)
    {
        if (!_ready)
            return;

        IntPtr monoBase = BuildVerifier.MonoBdwgcBase;

        if (_typeHashReady)
        {
            bool wantTypeHash = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastMonoTypeHash);
            bool currentTypeHash = NativeBridge.MonoTypeHashIsEnabled();
            if (wantTypeHash != currentTypeHash)
            {
                if (NativeBridge.TryMonoTypeHashSetEnabled(
                    wantTypeHash,
                    out uint inUse,
                    out uint tableSize,
                    out uint maxBefore,
                    out uint maxAfter,
                    out string err))
                {
                    _typeHashLoggedState = wantTypeHash ? 1 : 0;
                    log.LogInfo($"[MonoRuntimePatches] Type hash table: {(wantTypeHash ? "ON" : "OFF")} (inUse={inUse}, buckets={tableSize}, maxChain {maxBefore}->{maxAfter})");
                }
                else
                {
                    log.LogWarning($"[MonoRuntimePatches] Failed to toggle native type_hash ({wantTypeHash}): {err}");
                    _typeHashReady = false;
                }
            }
            else if (_typeHashLoggedState < 0 && wantTypeHash)
            {
                // Already enabled before Chainloader by ODT-EngineFixes.Preloader.dll; read current table metrics once.
                _typeHashLoggedState = 1;
                if (NativeBridge.TryMonoTypeHashSetEnabled(
                    true,
                    out uint inUse,
                    out uint tableSize,
                    out uint maxChain,
                    out _,
                    out _))
                {
                    log.LogInfo($"[MonoRuntimePatches] Type hash table: ON (adopted from preloader; inUse={inUse}, buckets={tableSize}, maxChain={maxChain})");
                }
                else
                {
                    log.LogInfo("[MonoRuntimePatches] Type hash table: ON (adopted from preloader)");
                }
            }
        }

        bool wantWb = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FastMonoWriteBarriers);
        for (int i = 0; i < WriteBarrierSlots.Length; i++)
            WriteBarrierSlots[i].Sync(monoBase, wantWb, log);

        int wbAppliedCount = CountApplied(WriteBarrierSlots);
        if (wbAppliedCount != _writeBarriersLoggedCount && (_writeBarriersLoggedCount >= 0 || wbAppliedCount > 0))
        {
            _writeBarriersLoggedCount = wbAppliedCount;
            log.LogInfo($"[MonoRuntimePatches] Write barriers: {(wbAppliedCount > 0 ? $"ON ({wbAppliedCount}/{WriteBarrierSlots.Length})" : "OFF")}");
        }

        bool wantCoop = RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.SkipMonoCoopGcStubs);
        for (int i = 0; i < CoopGcSlots.Length; i++)
            CoopGcSlots[i].Sync(monoBase, wantCoop, log);

        int coopAppliedCount = CountApplied(CoopGcSlots);
        if (coopAppliedCount != _coopGcLoggedCount && (_coopGcLoggedCount >= 0 || coopAppliedCount > 0))
        {
            _coopGcLoggedCount = coopAppliedCount;
            log.LogInfo($"[MonoRuntimePatches] Coop-GC stubs: {(coopAppliedCount > 0 ? $"ON ({coopAppliedCount}/{CoopGcSlots.Length})" : "OFF")}");
        }
    }

    internal static void Shutdown(ManualLogSource log, bool skipTypeHashRehash = false)
    {
        if (!_ready)
        {
            // Cover CleanupPartialInit exceptions thrown before MonoRuntimePatches.Init().
            if (!skipTypeHashRehash)
                RevertEarlyPreloaderPatchesIfLoaded(log);
            return;
        }

        if (!skipTypeHashRehash && _typeHashReady && NativeBridge.MonoTypeHashIsEnabled())
        {
            NativeBridge.TryMonoTypeHashSetEnabled(false, out _, out _, out _, out _, out _);
        }
        for (int i = 0; i < CoopGcSlots.Length; i++)
            CoopGcSlots[i].Shutdown(log);
        for (int i = 0; i < WriteBarrierSlots.Length; i++)
            WriteBarrierSlots[i].Shutdown(log);
        MarkPreloaderGcDirtyReverted();
        _ready = false;
        _typeHashReady = false;
        _typeHashLoggedState = -1;
        _writeBarriersLoggedCount = -1;
        _coopGcLoggedCount = -1;
    }

    private static bool IsPreloaderGcDirtyApplied()
    {
        try
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Assembly a = assemblies[i];
                if (a == null || a.IsDynamic)
                    continue;
                string? name;
                try { name = a.GetName().Name; }
                catch { continue; }
                if (!string.Equals(name, PreloaderAssemblyName, StringComparison.Ordinal))
                    continue;

                Type? t = a.GetType(PreloaderTypeName, throwOnError: false);
                PropertyInfo? prop = t?.GetProperty("AppliedGcDirty", BindingFlags.Public | BindingFlags.Static);
                if (prop != null && prop.GetValue(null) is bool applied && applied)
                    return true;
            }
        }
        catch
        {
            // Fail closed: do not adopt/revert GC_dirty_inner unless Preloader confirmed ownership.
        }
        return false;
    }

    private static void MarkPreloaderGcDirtyReverted()
    {
        try
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Assembly a = assemblies[i];
                if (a == null || a.IsDynamic)
                    continue;
                string? name;
                try { name = a.GetName().Name; }
                catch { continue; }
                if (!string.Equals(name, PreloaderAssemblyName, StringComparison.Ordinal))
                    continue;

                Type? t = a.GetType(PreloaderTypeName, throwOnError: false);
                MethodInfo? method = t?.GetMethod("MarkGcDirtyReverted", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                method?.Invoke(null, null);
            }
        }
        catch
        {
            // Best-effort bookkeeping clear.
        }
    }

    private static int CountApplied(MonoPatchSlot[] slots)
    {
        int count = 0;
        for (int i = 0; i < slots.Length; i++)
        {
            if (slots[i].Patch != null && slots[i].Patch!.Applied)
                count++;
        }
        return count;
    }
}
