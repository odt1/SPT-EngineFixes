using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.NativePatches;

/// <summary>
/// Wave 4: 100% bit-exact stop-the-world native UnityPlayer.dll bot-scaling kernels
/// (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1).
/// Active on Solo, FIKA Host/Peer, and FIKA Headless; live-toggleable per group via
/// Section 9 (Settings.EnableBotPerfExperimental + Settings.FastUnity*):
///
/// 4A (Settings.FastUnityPlayableTraversal — tools/asm/unity_playable_traverse.s + Native/botkernels.c):
///   - Unity.PlayableTraverse (PreOrderPlayableTraverser::Traverse, RVA 0x768160, 5B -> 16B near cave)
///   - Unity.PreProcessAnimation (AnimationPlayable::PreProcessAnimation, RVA 0xB46C20, 5B -> 16B near cave)
///
/// 4B (Settings.FastUnityPhysxShapeChange — tools/asm/unity_physx_shape_change.s + Native/botkernels.c):
///   - Unity.PhysxShapeChange (physx::Sc::ShapeSim::onVolumeOrTransformChange, RVA 0x147C990, 5B -> 16B near cave)
///
/// 4C (Settings.FastUnityStackAllocator — tools/asm/unity_stack_alloc.s):
///   - 7 zero-cave inline patches + 2 tiny near caves eliminating 17 redundant LOCK instructions
///     and 4 virtual GetPtrSize calls across strictly thread-local StackAllocator&lt;0&gt; / TLSAllocator&lt;0&gt;
///     (plus StackAllocator&lt;0&gt;::GetOverheadSize used by 2,776 inlined dealloc sites).
///
/// 4D (Settings.FastUnityAnimatorBehaviours — tools/asm/unity_animator_behaviours.s + Native/botkernels.c):
///   - Unity.AnimatorFireBehaviours (Animator::FireBehaviours, RVA 0xB19570, 5B -> 16B near cave)
///   - Unity.GetActiveChildCount.{AVX2,SSE2} (mecanim::statemachine::GetActiveChildCount, RVA 0xB8C350, 7B -> 16B near cave)
/// </summary>
internal static class UnityBotKernelPatches
{
    // =========================================================================
    // 4A: PlayableGraph Traversal & PreProcessAnimation
    // =========================================================================

    internal const long PlayableTraverseRva = 0x768160;
    internal const int PlayableTraverseFnSlot = 0x08;

    internal static readonly byte[] PlayableTraverseOriginal =
    {
        0x40, 0x53, 0x56, 0x41, 0x57,
    };

    // tools/asm/unity_playable_traverse.s -> playable_traverse_trampoline (16B, traverse_fn_slot=0x08)
    internal static readonly byte[] PlayableTraverseRoutine =
    {
        0xFF, 0x25, 0x02, 0x00, 0x00, 0x00, 0x66, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal const long PreProcessAnimationRva = 0xB46C20;
    internal const int PreProcessAnimationFnSlot = 0x08;

    internal static readonly byte[] PreProcessAnimationOriginal =
    {
        0x48, 0x89, 0x6C, 0x24, 0x18,
    };

    // tools/asm/unity_playable_traverse.s -> preprocess_anim_trampoline (16B, preprocess_fn_slot=0x08)
    internal static readonly byte[] PreProcessAnimationRoutine =
    {
        0xFF, 0x25, 0x02, 0x00, 0x00, 0x00, 0x66, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // =========================================================================
    // 4B: PhysX ShapeSim::onVolumeOrTransformChange
    // =========================================================================

    internal const long PhysxShapeChangeRva = 0x147C990;
    internal const int PhysxShapeChangeFnSlot = 0x08;

    internal static readonly byte[] PhysxShapeChangeOriginal =
    {
        0x48, 0x89, 0x6C, 0x24, 0x18,
    };

    // tools/asm/unity_physx_shape_change.s -> physx_shape_change_trampoline (16B, shape_change_fn_slot=0x08)
    internal static readonly byte[] PhysxShapeChangeRoutine =
    {
        0xFF, 0x25, 0x02, 0x00, 0x00, 0x00, 0x66, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // =========================================================================
    // 4C: StackAllocator<0> / TLSAllocator<0> (7 inline + 2 tiny caves)
    // =========================================================================

    internal const long StackAllocGetPtrSizeRva = 0x36128A;
    internal const long StackAllocNoLockRva = 0x3612AB;
    internal const long StackTryDeallocGetPtrSizeRva = 0x3615A4;
    internal const long StackTryDeallocGetPtrSizeBackRva = 0x3615AD;
    internal const int StackTryDeallocGetPtrSizeBackSlot = 0x10;
    internal const long StackTryDeallocLifoNoLockRva = 0x3615C2;
    internal const long StackTryDeallocOooNoLockRva = 0x361643;
    internal const long TlsTryDeallocGetPtrSizeRva = 0x361DF6;
    internal const long TlsTryDeallocLifoNoLockRva = 0x361E17;
    internal const long TlsTryDeallocOooNoLockRva = 0x361E98;
    internal const long StackGetOverheadSizeRva = 0x3616C0;

    internal static readonly byte[] StackAllocGetPtrSizeOriginal =
    {
        0x48, 0x8B, 0x03, 0x48, 0x8B, 0xD6, 0x48, 0x8B, 0xCB,
    };

    internal static readonly byte[] TlsTryDeallocGetPtrSizeOriginal =
    {
        0x48, 0x8B, 0x00, 0x48, 0x8B, 0xD6, 0x48, 0x8B, 0xCB,
    };

    // tools/asm/unity_stack_alloc.s -> stack_alloc_getptrsize_inline (9B, shared by Allocate & TLS::TryDeallocate)
    internal static readonly byte[] StackGetPtrSizeInlineReplacement =
    {
        0x8B, 0x46, 0xF8, 0x48, 0xD1, 0xE8, 0xEB, 0x04, 0x90,
    };

    internal static readonly byte[] StackAllocNoLockOriginal =
    {
        0xF0, 0x48, 0x0F, 0xC1, 0x4B, 0x68, 0x48, 0x8B, 0xCD, 0xF0, 0x48, 0x0F, 0xC1, 0x4B, 0x50, 0x48,
        0x8B, 0x43, 0x60, 0x48, 0x03, 0xCD, 0x48, 0x3B, 0xC8, 0x76, 0x0D, 0xF0, 0x48, 0x0F, 0xB1, 0x4B,
        0x60, 0x74, 0x05, 0x48, 0x3B, 0xC8, 0x77, 0xF3, 0x48, 0x8B, 0x43, 0x70, 0x48, 0x3B, 0xC8, 0x76,
        0x11, 0x0F, 0x1F, 0x40, 0x00, 0xF0, 0x48, 0x0F, 0xB1, 0x4B, 0x70, 0x74, 0x05, 0x48, 0x3B, 0xC8,
        0x77, 0xF3, 0xB9, 0x01, 0x00, 0x00, 0x00, 0xF0, 0x0F, 0xC1, 0x4B, 0x4C,
    };

    // tools/asm/unity_stack_alloc.s -> stack_alloc_nolock_inline (76B)
    internal static readonly byte[] StackAllocNoLockReplacement =
    {
        0x48, 0x01, 0x4B, 0x68, 0x48, 0x8B, 0x4B, 0x50, 0x48, 0x01, 0xE9, 0x48, 0x89, 0x4B, 0x50, 0x48,
        0x3B, 0x4B, 0x60, 0x76, 0x04, 0x48, 0x89, 0x4B, 0x60, 0x48, 0x3B, 0x4B, 0x70, 0x76, 0x04, 0x48,
        0x89, 0x4B, 0x70, 0xFF, 0x43, 0x4C, 0x0F, 0x1F, 0x44, 0x00, 0x00, 0x66, 0x66, 0x2E, 0x0F, 0x1F,
        0x84, 0x00, 0x00, 0x00, 0x00, 0x00, 0x66, 0x66, 0x2E, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x66, 0x66, 0x2E, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly byte[] StackTryDeallocGetPtrSizeOriginal =
    {
        0x48, 0x8B, 0x01, 0x48, 0x8B, 0xD6,
    };

    // tools/asm/unity_stack_alloc.s -> stack_trydealloc_getptrsize_cave (24B, trydealloc_back_slot=0x10)
    internal static readonly byte[] StackTryDeallocGetPtrSizeRoutine =
    {
        0x8B, 0x46, 0xF8, 0x48, 0xD1, 0xE8, 0xFF, 0x25, 0x04, 0x00, 0x00, 0x00, 0x0F, 0x1F, 0x40, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly byte[] StackTryDeallocLifoNoLockOriginal =
    {
        0x8B, 0x47, 0xF8, 0x48, 0xD1, 0xE8, 0x48, 0xF7, 0xD8, 0xF0, 0x48, 0x0F, 0xC1, 0x43, 0x50, 0x48,
        0xF7, 0xD9, 0xF0, 0x48, 0x0F, 0xC1, 0x4B, 0x68, 0xB8, 0xFF, 0xFF, 0xFF, 0xFF, 0xF0, 0x0F, 0xC1,
        0x43, 0x4C,
    };

    // tools/asm/unity_stack_alloc.s -> stack_trydealloc_lifo_nolock_inline (34B)
    internal static readonly byte[] StackTryDeallocLifoNoLockReplacement =
    {
        0x8B, 0x47, 0xF8, 0x48, 0xD1, 0xE8, 0x48, 0x29, 0x43, 0x50, 0x48, 0x29, 0x4B, 0x68, 0xFF, 0x4B,
        0x4C, 0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00, 0x66, 0x66, 0x2E, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00,
        0x00, 0x00,
    };

    internal static readonly byte[] StackTryDeallocOooNoLockOriginal =
    {
        0xF0, 0x48, 0x0F, 0xC1, 0x4B, 0x50, 0x48, 0xF7, 0xD8, 0xF0, 0x48, 0x0F, 0xC1, 0x43, 0x68, 0xB8,
        0xFF, 0xFF, 0xFF, 0xFF, 0xF0, 0x0F, 0xC1, 0x43, 0x4C,
    };

    // tools/asm/unity_stack_alloc.s -> stack_trydealloc_ooo_nolock_inline (25B)
    internal static readonly byte[] StackTryDeallocOooNoLockReplacement =
    {
        0x48, 0x01, 0x4B, 0x50, 0x48, 0x29, 0x43, 0x68, 0xFF, 0x4B, 0x4C, 0x0F, 0x1F, 0x00, 0x66, 0x66,
        0x2E, 0x0F, 0x1F, 0x84, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly byte[] StackGetOverheadSizeOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x08,
    };

    // tools/asm/unity_stack_alloc.s -> stack_get_overhead_cave (34B leaf cave)
    internal static readonly byte[] StackGetOverheadSizeRoutine =
    {
        0x4C, 0x8B, 0x42, 0xF0, 0x48, 0x89, 0xD0, 0x4D, 0x85, 0xC0, 0x74, 0x0E, 0x41, 0x8B, 0x48, 0xF8,
        0x48, 0xD1, 0xE9, 0x4C, 0x29, 0xC0, 0x48, 0x29, 0xC8, 0xC3, 0x48, 0x2B, 0x81, 0x08, 0x01, 0x00,
        0x00, 0xC3,
    };

    // =========================================================================
    // 4D: Animator::FireBehaviours & mecanim::statemachine::GetActiveChildCount
    // =========================================================================

    internal const long AnimatorFireBehavioursRva = 0xB19570;
    internal const int AnimatorFireBehavioursFnSlot = 0x08;

    internal static readonly byte[] AnimatorFireBehavioursOriginal =
    {
        0x44, 0x89, 0x4C, 0x24, 0x20,
    };

    // tools/asm/unity_animator_behaviours.s -> animator_fire_behaviours_trampoline (16B, fire_behaviours_fn_slot=0x08)
    internal static readonly byte[] AnimatorFireBehavioursRoutine =
    {
        0xFF, 0x25, 0x02, 0x00, 0x00, 0x00, 0x66, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal const long GetActiveChildCountRva = 0xB8C350;
    internal const int GetActiveChildCountFnSlot = 0x08;

    internal static readonly byte[] GetActiveChildCountOriginal =
    {
        0x48, 0x83, 0xEC, 0x08, 0x45, 0x84, 0xC9,
    };

    // tools/asm/unity_animator_behaviours.s -> active_child_count_trampoline (16B, active_child_fn_slot=0x08)
    internal static readonly byte[] GetActiveChildCountRoutine =
    {
        0xFF, 0x25, 0x02, 0x00, 0x00, 0x00, 0x66, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    // =========================================================================
    // Patch slot state
    // =========================================================================

    private sealed class TailCaveSlot
    {
        public readonly string Name;
        public readonly long Rva;
        public readonly byte[] Original;
        public readonly byte[] Routine;
        public readonly int PtrSlotOffset;

        public IntPtr Target;
        public IntPtr TargetPtrValue;
        public IntPtr CaveAddress;
        public NativePatchEngine.BytePatch? Patch;
        public bool Ready;
        public bool Failed;

        public TailCaveSlot(string name, long rva, byte[] original, byte[] routine, int ptrSlotOffset)
        {
            Name = name;
            Rva = rva;
            Original = original;
            Routine = routine;
            PtrSlotOffset = ptrSlotOffset;
        }

        public bool IsApplied => Patch != null && Patch.Applied;

        public void Prepare(long unityBase, IntPtr ptrValue, ManualLogSource log, bool detailed)
        {
            Target = IntPtr.Zero;
            TargetPtrValue = IntPtr.Zero;
            CaveAddress = IntPtr.Zero;
            Patch = null;
            Ready = false;
            Failed = false;

            if (PtrSlotOffset >= 0 && ptrValue == IntPtr.Zero)
            {
                log.LogWarning($"[UnityBotKernelPatches] Export/target pointer missing for '{Name}'; skipping.");
                return;
            }

            IntPtr addr = new IntPtr(unityBase + Rva);
            if (!NativePatchEngine.VerifyBytes(addr, Original))
            {
                log.LogWarning($"[UnityBotKernelPatches] Original byte mismatch for '{Name}' at RVA 0x{Rva:X}; skipping.");
                return;
            }

            Target = addr;
            TargetPtrValue = ptrValue;
            Ready = true;
            if (detailed)
                log.LogInfo($"[UnityBotKernelPatches] Verified '{Name}' at 0x{addr.ToInt64():X} ({Original.Length}B -> {Routine.Length}B cave).");
        }

        public void Sync(bool enable, string caveNameOverride, ManualLogSource log)
        {
            if (!enable)
            {
                if (Patch != null && Patch.Applied)
                    Patch.SetEnabled(false, log);
                return;
            }

            if (!Ready || Failed)
                return;

            if (Patch == null)
            {
                byte[] caveCode = (byte[])Routine.Clone();
                if (PtrSlotOffset >= 0)
                    NativePatchEngine.WriteUInt64(caveCode, PtrSlotOffset, unchecked((ulong)TargetPtrValue.ToInt64()));

                string caveName = string.IsNullOrEmpty(caveNameOverride) ? Name : caveNameOverride;
                IntPtr cave = NativePatchEngine.AllocateNearCave(caveName, Target, caveCode);
                if (cave == IntPtr.Zero)
                {
                    log.LogError($"[UnityBotKernelPatches] Failed to allocate near cave '{caveName}'; disabling site.");
                    Failed = true;
                    return;
                }

                CaveAddress = cave;
                byte[] jmp = NativePatchEngine.MakeRel32Jump(Target, cave, Original.Length);
                Patch = new NativePatchEngine.BytePatch(Name, Target, Original, jmp);
                bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
                if (detailed)
                    log.LogInfo($"[UnityBotKernelPatches] Allocated cave '{caveName}' at 0x{cave.ToInt64():X} (RVA 0x{Rva:X}).");
            }

            if (!Patch.Applied && !Patch.SetEnabled(true, log))
            {
                log.LogWarning($"[UnityBotKernelPatches] BytePatch failed for '{Name}'; disabling site.");
                Patch = null;
                Failed = true;
            }
        }

        public void Shutdown(ManualLogSource log)
        {
            if (Patch != null && Patch.Applied)
                Patch.SetEnabled(false, log);
            Patch = null;
            Target = IntPtr.Zero;
            TargetPtrValue = IntPtr.Zero;
            CaveAddress = IntPtr.Zero;
            Ready = false;
            Failed = false;
        }
    }

    private sealed class InlineSlot
    {
        public readonly string Name;
        public readonly long Rva;
        public readonly byte[] Original;
        public readonly byte[] Replacement;

        public NativePatchEngine.BytePatch? Patch;
        public bool Ready;
        public bool Failed;

        public InlineSlot(string name, long rva, byte[] original, byte[] replacement)
        {
            Name = name;
            Rva = rva;
            Original = original;
            Replacement = replacement;
        }

        public bool IsApplied => Patch != null && Patch.Applied;

        public void Prepare(long unityBase, ManualLogSource log, bool detailed)
        {
            Patch = null;
            Ready = false;
            Failed = false;

            IntPtr addr = new IntPtr(unityBase + Rva);
            if (!NativePatchEngine.VerifyBytes(addr, Original))
            {
                log.LogWarning($"[UnityBotKernelPatches] Original byte mismatch for '{Name}' at RVA 0x{Rva:X}; skipping.");
                return;
            }

            Patch = new NativePatchEngine.BytePatch(Name, addr, Original, Replacement);
            Ready = true;
            if (detailed)
                log.LogInfo($"[UnityBotKernelPatches] Verified '{Name}' at 0x{addr.ToInt64():X} ({Original.Length}B inline).");
        }

        public void Sync(bool enable, ManualLogSource log)
        {
            if (!enable)
            {
                if (Patch != null && Patch.Applied)
                    Patch.SetEnabled(false, log);
                return;
            }

            if (!Ready || Failed || Patch == null)
                return;

            if (!Patch.Applied && !Patch.SetEnabled(true, log))
            {
                log.LogWarning($"[UnityBotKernelPatches] BytePatch failed for '{Name}'; disabling site.");
                Patch = null;
                Failed = true;
            }
        }

        public void Shutdown(ManualLogSource log)
        {
            if (Patch != null && Patch.Applied)
                Patch.SetEnabled(false, log);
            Patch = null;
            Ready = false;
            Failed = false;
        }
    }

    // 4A slots
    private static readonly TailCaveSlot SlotPlayableTraverse = new(
        "Unity.PlayableTraverse", PlayableTraverseRva, PlayableTraverseOriginal, PlayableTraverseRoutine, PlayableTraverseFnSlot);
    private static readonly TailCaveSlot SlotPreProcessAnim = new(
        "Unity.PreProcessAnimation", PreProcessAnimationRva, PreProcessAnimationOriginal, PreProcessAnimationRoutine, PreProcessAnimationFnSlot);

    // 4B slot
    private static readonly TailCaveSlot SlotPhysxShapeChange = new(
        "Unity.PhysxShapeChange", PhysxShapeChangeRva, PhysxShapeChangeOriginal, PhysxShapeChangeRoutine, PhysxShapeChangeFnSlot);

    // 4C slots (7 inline + 2 tiny near caves)
    private static readonly InlineSlot[] StackInlineSlots =
    {
        new("Unity.StackAllocGetPtrSize", StackAllocGetPtrSizeRva, StackAllocGetPtrSizeOriginal, StackGetPtrSizeInlineReplacement),
        new("Unity.StackAllocNoLock", StackAllocNoLockRva, StackAllocNoLockOriginal, StackAllocNoLockReplacement),
        new("Unity.StackTryDeallocLifoNoLock", StackTryDeallocLifoNoLockRva, StackTryDeallocLifoNoLockOriginal, StackTryDeallocLifoNoLockReplacement),
        new("Unity.StackTryDeallocOooNoLock", StackTryDeallocOooNoLockRva, StackTryDeallocOooNoLockOriginal, StackTryDeallocOooNoLockReplacement),
        new("Unity.TlsTryDeallocGetPtrSize", TlsTryDeallocGetPtrSizeRva, TlsTryDeallocGetPtrSizeOriginal, StackGetPtrSizeInlineReplacement),
        new("Unity.TlsTryDeallocLifoNoLock", TlsTryDeallocLifoNoLockRva, StackTryDeallocLifoNoLockOriginal, StackTryDeallocLifoNoLockReplacement),
        new("Unity.TlsTryDeallocOooNoLock", TlsTryDeallocOooNoLockRva, StackTryDeallocOooNoLockOriginal, StackTryDeallocOooNoLockReplacement),
    };
    private static readonly TailCaveSlot SlotStackTryDeallocGetPtrSize = new(
        "Unity.StackTryDeallocGetPtrSize", StackTryDeallocGetPtrSizeRva, StackTryDeallocGetPtrSizeOriginal, StackTryDeallocGetPtrSizeRoutine, StackTryDeallocGetPtrSizeBackSlot);
    private static readonly TailCaveSlot SlotStackGetOverheadSize = new(
        "Unity.StackGetOverheadSize", StackGetOverheadSizeRva, StackGetOverheadSizeOriginal, StackGetOverheadSizeRoutine, -1);

    // 4D slots
    private static readonly TailCaveSlot SlotAnimatorFireBehaviours = new(
        "Unity.AnimatorFireBehaviours", AnimatorFireBehavioursRva, AnimatorFireBehavioursOriginal, AnimatorFireBehavioursRoutine, AnimatorFireBehavioursFnSlot);
    private static readonly TailCaveSlot SlotGetActiveChildCount = new(
        "Unity.GetActiveChildCount", GetActiveChildCountRva, GetActiveChildCountOriginal, GetActiveChildCountRoutine, GetActiveChildCountFnSlot);

    private static bool _ready;
    private static bool _botKernelsInitOk;
    private static bool _activeChildUsesAvx2;
    private static int _loggedMask = -1;

    public static bool IsPlayableTraversalActive => SlotPlayableTraverse.IsApplied || SlotPreProcessAnim.IsApplied;
    public static bool IsPhysxShapeChangeActive => SlotPhysxShapeChange.IsApplied;
    public static bool IsStackAllocatorActive
    {
        get
        {
            for (int i = 0; i < StackInlineSlots.Length; i++)
            {
                if (StackInlineSlots[i].IsApplied)
                    return true;
            }
            return SlotStackTryDeallocGetPtrSize.IsApplied || SlotStackGetOverheadSize.IsApplied;
        }
    }
    public static bool IsAnimatorBehavioursActive => SlotAnimatorFireBehaviours.IsApplied || SlotGetActiveChildCount.IsApplied;

    internal static void Init(ManualLogSource log)
    {
        _ready = false;
        _botKernelsInitOk = false;
        _activeChildUsesAvx2 = false;
        _loggedMask = -1;

        if (!NativeBridge.Available || !BuildVerifier.UnityPlayerMatched || BuildVerifier.UnityPlayerBase == IntPtr.Zero)
        {
            string reason = !NativeBridge.Available
                ? "EngineFixesNative.dll unavailable"
                : "UnityPlayer.dll build mismatch";
            MarkAllUnavailable(reason);
            return;
        }

        IntPtr unityBasePtr = BuildVerifier.UnityPlayerBase;
        long unityBase = unityBasePtr.ToInt64();
        bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;

        _botKernelsInitOk = NativeBridge.TryInitBotKernels(unityBasePtr);

        // 4A
        if (_botKernelsInitOk)
        {
            SlotPlayableTraverse.Prepare(unityBase, NativeBridge.GetPlayableTraverseAddress(), log, detailed);
            SlotPreProcessAnim.Prepare(unityBase, NativeBridge.GetPreProcessAnimationAddress(), log, detailed);
        }
        if (!SlotPlayableTraverse.Ready && !SlotPreProcessAnim.Ready && Settings.FastUnityPlayableTraversal != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityPlayableTraversal, "botkernels export/signature unavailable");

        // 4B
        if (_botKernelsInitOk)
            SlotPhysxShapeChange.Prepare(unityBase, NativeBridge.GetPhysxShapeChangeAddress(), log, detailed);
        if (!SlotPhysxShapeChange.Ready && Settings.FastUnityPhysxShapeChange != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityPhysxShapeChange, "botkernels export/signature unavailable");

        // 4C (pure GAS inline + tiny caves; does not require botkernels.c exports, only PatchBytesSafe)
        int stackReady = 0;
        for (int i = 0; i < StackInlineSlots.Length; i++)
        {
            StackInlineSlots[i].Prepare(unityBase, log, detailed);
            if (StackInlineSlots[i].Ready)
                stackReady++;
        }
        SlotStackTryDeallocGetPtrSize.Prepare(unityBase, new IntPtr(unityBase + StackTryDeallocGetPtrSizeBackRva), log, detailed);
        if (SlotStackTryDeallocGetPtrSize.Ready)
            stackReady++;
        SlotStackGetOverheadSize.Prepare(unityBase, IntPtr.Zero, log, detailed);
        if (SlotStackGetOverheadSize.Ready)
            stackReady++;
        if (stackReady == 0 && Settings.FastUnityStackAllocator != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityStackAllocator, "StackAllocator byte signature mismatch");

        // 4D
        if (_botKernelsInitOk)
        {
            SlotAnimatorFireBehaviours.Prepare(unityBase, NativeBridge.GetAnimatorFireBehavioursAddress(), log, detailed);
            IntPtr activeChildFn = NativeBridge.GetActiveChildCountAddress(out _activeChildUsesAvx2);
            SlotGetActiveChildCount.Prepare(unityBase, activeChildFn, log, detailed);
        }
        if (!SlotAnimatorFireBehaviours.Ready && !SlotGetActiveChildCount.Ready && Settings.FastUnityAnimatorBehaviours != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityAnimatorBehaviours, "botkernels export/signature unavailable");

        _ready = SlotPlayableTraverse.Ready || SlotPreProcessAnim.Ready
            || SlotPhysxShapeChange.Ready
            || stackReady > 0
            || SlotAnimatorFireBehaviours.Ready || SlotGetActiveChildCount.Ready;
    }

    internal static void Apply(ManualLogSource log)
    {
        if (!_ready)
            return;

        bool nativeMasterOn = Settings.EnableNativePatches == null
            || (Settings.EnableNativePatches.Value
                && !RuntimeGate.IsFailed(Settings.EnableNativePatches)
                && !RuntimeGate.IsUnavailable(Settings.EnableNativePatches));

        bool want4A = nativeMasterOn
            && _botKernelsInitOk
            && Settings.EnableBotPerfExperimental != null
            && Settings.FastUnityPlayableTraversal != null
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.FastUnityPlayableTraversal);

        bool want4B = nativeMasterOn
            && _botKernelsInitOk
            && Settings.EnableBotPerfExperimental != null
            && Settings.FastUnityPhysxShapeChange != null
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.FastUnityPhysxShapeChange);

        bool want4C = nativeMasterOn
            && Settings.EnableBotPerfExperimental != null
            && Settings.FastUnityStackAllocator != null
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.FastUnityStackAllocator);

        bool want4D = nativeMasterOn
            && _botKernelsInitOk
            && Settings.EnableBotPerfExperimental != null
            && Settings.FastUnityAnimatorBehaviours != null
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.FastUnityAnimatorBehaviours);

        // 4A
        SlotPlayableTraverse.Sync(want4A, "Unity.PlayableTraverse", log);
        SlotPreProcessAnim.Sync(want4A, "Unity.PreProcessAnimation", log);

        // 4B
        SlotPhysxShapeChange.Sync(want4B, "Unity.PhysxShapeChange", log);

        // 4C
        for (int i = 0; i < StackInlineSlots.Length; i++)
            StackInlineSlots[i].Sync(want4C, log);
        SlotStackTryDeallocGetPtrSize.Sync(want4C, "Unity.StackTryDeallocGetPtrSize", log);
        SlotStackGetOverheadSize.Sync(want4C, "Unity.StackGetOverheadSize", log);

        // 4D
        SlotAnimatorFireBehaviours.Sync(want4D, "Unity.AnimatorFireBehaviours", log);
        string activeChildCaveName = _activeChildUsesAvx2 ? "Unity.GetActiveChildCount.AVX2" : "Unity.GetActiveChildCount.SSE2";
        SlotGetActiveChildCount.Sync(want4D, activeChildCaveName, log);

        int count4A = (SlotPlayableTraverse.IsApplied ? 1 : 0) + (SlotPreProcessAnim.IsApplied ? 1 : 0);
        int count4B = SlotPhysxShapeChange.IsApplied ? 1 : 0;
        int count4C = (SlotStackTryDeallocGetPtrSize.IsApplied ? 1 : 0) + (SlotStackGetOverheadSize.IsApplied ? 1 : 0);
        for (int i = 0; i < StackInlineSlots.Length; i++)
        {
            if (StackInlineSlots[i].IsApplied)
                count4C++;
        }
        int count4D = (SlotAnimatorFireBehaviours.IsApplied ? 1 : 0) + (SlotGetActiveChildCount.IsApplied ? 1 : 0);

        int mask = (count4A << 0) | (count4B << 4) | (count4C << 8) | (count4D << 16);
        if (mask != _loggedMask && (_loggedMask >= 0 || mask != 0))
        {
            _loggedMask = mask;
            if (mask != 0)
            {
                string isa = _activeChildUsesAvx2 ? "AVX2" : "SSE2";
                log.LogInfo(
                    $"[UnityBotKernelPatches] Active: Playable={count4A}/2, PhysX={count4B}/1, StackAlloc={count4C}/9, Animator={count4D}/2 ({isa})");
            }
            else
            {
                log.LogInfo("[UnityBotKernelPatches] OFF");
            }
        }
    }

    internal static void Shutdown(ManualLogSource log)
    {
        SlotGetActiveChildCount.Shutdown(log);
        SlotAnimatorFireBehaviours.Shutdown(log);

        SlotStackGetOverheadSize.Shutdown(log);
        SlotStackTryDeallocGetPtrSize.Shutdown(log);
        for (int i = StackInlineSlots.Length - 1; i >= 0; i--)
            StackInlineSlots[i].Shutdown(log);

        SlotPhysxShapeChange.Shutdown(log);

        SlotPreProcessAnim.Shutdown(log);
        SlotPlayableTraverse.Shutdown(log);

        _ready = false;
        _botKernelsInitOk = false;
        _activeChildUsesAvx2 = false;
        _loggedMask = -1;
    }

    private static void MarkAllUnavailable(string reason)
    {
        if (Settings.FastUnityPlayableTraversal != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityPlayableTraversal, reason);
        if (Settings.FastUnityPhysxShapeChange != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityPhysxShapeChange, reason);
        if (Settings.FastUnityStackAllocator != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityStackAllocator, reason);
        if (Settings.FastUnityAnimatorBehaviours != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityAnimatorBehaviours, reason);
    }
}
