using System;
using BepInEx.Logging;
using EngineFixes.Config;
using EngineFixes.Core;

namespace EngineFixes.NativePatches;

/// <summary>
/// Wave 5A: 100% bit-exact stop-the-world native fast-path caves for the 9 hottest Unity C#-&gt;C++
/// scripting icalls in UnityPlayer.dll (Unity 2022.3.43f1, RSDS BD9605D7A8BC4F21AF766D4707334ADC1).
/// Active on Solo, FIKA Host/Peer, and FIKA Headless (low-32-bit ASLR safe via
/// NativePatchEngine.AllocateNearCave); live-toggleable via Section 9
/// (Settings.EnableBotPerfExperimental + Settings.FastUnityIcalls, gated by EnableNativePatches):
///
///   1. Behaviour_Get_Custom_PropEnabled                 (0xA27E0, 5B -&gt; 48B cave; COMDAT-folded 6x get_enabled)
///   2. Component_Get_Custom_PropTransform               (0xF8800, 5B -&gt; 96B cave; 4-cond strong wrapper proof)
///   3. Component_Get_Custom_PropGameObject              (0xF8BB0, 7B -&gt; 72B cave; 4-cond strong wrapper proof)
///   4. GameObject_Get_Custom_PropTransform              (0xFD2D0, 5B -&gt; 88B cave; 4-cond strong wrapper proof)
///   5. Transform_CUSTOM_get_position_Injected           (0x1120D0, 5B -&gt; 56B cave; leaf tail-call -&gt; 0x6779B0)
///   6. Transform_CUSTOM_get_rotation_Injected           (0x112850, 5B -&gt; 96B cave; 16B sret -&gt; 0x4C210)
///   7. Transform_CUSTOM_SetPositionAndRotation_Injected (0x1136F0, 5B -&gt; 56B cave; leaf tail-call -&gt; 0x677460)
///   8. Transform_CUSTOM_set_rotation_Injected           (0x1129C0, 5B -&gt; 56B cave; leaf tail-call -&gt; 0x676DC0)
///   9. Transform_Get_Custom_PropHasChanged              (0x116380, 5B -&gt; 104B cave; leaf bit test, shift @ 0x1C02248)
///
/// Every non-fast-path condition (null/destroyed wrapper, missing GameObject/Transform, weak/uncached/stale
/// wrapper, or active TransformAccessJob fence) preserves all argument registers untouched, replays the exact
/// stolen prologue bytes, and resumes vanilla execution at entry + stolenLen.
/// Assembly source &amp; verification: tools/asm/unity_icalls.s + tools/asm/unity_icalls_check.sh.
/// </summary>
internal static class UnityIcallPatches
{
    // 1. Behaviour_Get_Custom_PropEnabled (RVA 0xA27E0, 5B stolen -> 0xA27E5; COMDAT-folded with Collider/Renderer)
    internal const long BehaviourGetEnabledRva = 0xA27E0;
    internal const long BehaviourGetEnabledBackRva = 0xA27E5;
    internal const int BehaviourGetEnabledBackSlot = 0x28;

    internal static readonly byte[] BehaviourGetEnabledOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x18,
    };

    // tools/asm/unity_icalls.s -> ef_behaviour_get_enabled (48B, back_slot=0x28)
    internal static readonly byte[] BehaviourGetEnabledRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x15, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x0C, 0x48, 0x89,
        0xC1, 0x48, 0x8B, 0x01, 0xFF, 0xA0, 0xC8, 0x00, 0x00, 0x00, 0x48, 0x89, 0x5C, 0x24, 0x18, 0xFF,
        0x25, 0x03, 0x00, 0x00, 0x00, 0x0F, 0x1F, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] BehaviourGetEnabledSlots =
    {
        (BehaviourGetEnabledBackSlot, BehaviourGetEnabledBackRva),
    };

    // 2. Component_Get_Custom_PropTransform (RVA 0xF8800, 5B stolen -> 0xF8805)
    internal const long ComponentGetTransformRva = 0xF8800;
    internal const long ComponentGetTransformBackRva = 0xF8805;
    internal const int ComponentGetTransformBackSlot = 0x58;

    internal static readonly byte[] ComponentGetTransformOriginal =
    {
        0x40, 0x55, 0x53, 0x56, 0x57,
    };

    // tools/asm/unity_icalls.s -> ef_comp_get_transform (96B, back_slot=0x58)
    internal static readonly byte[] ComponentGetTransformRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x48, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x3F, 0x48, 0x8B,
        0x40, 0x30, 0x48, 0x85, 0xC0, 0x74, 0x36, 0x48, 0x83, 0x78, 0x40, 0x00, 0x74, 0x2F, 0x48, 0x8B,
        0x40, 0x30, 0x48, 0x85, 0xC0, 0x74, 0x26, 0x48, 0x8B, 0x50, 0x08, 0x48, 0x85, 0xD2, 0x74, 0x1D,
        0x83, 0x7A, 0x20, 0x02, 0x75, 0x17, 0x48, 0x83, 0x7A, 0x18, 0x00, 0x74, 0x10, 0x48, 0x8B, 0x42,
        0x28, 0x48, 0x85, 0xC0, 0x74, 0x07, 0x48, 0x39, 0x50, 0x10, 0x75, 0x01, 0xC3, 0x55, 0x53, 0x56,
        0x57, 0xFF, 0x25, 0x01, 0x00, 0x00, 0x00, 0x90, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] ComponentGetTransformSlots =
    {
        (ComponentGetTransformBackSlot, ComponentGetTransformBackRva),
    };

    // 3. Component_Get_Custom_PropGameObject (RVA 0xF8BB0, 7B stolen -> 0xF8BB7)
    internal const long ComponentGetGameObjectRva = 0xF8BB0;
    internal const long ComponentGetGameObjectBackRva = 0xF8BB7;
    internal const int ComponentGetGameObjectBackSlot = 0x40;

    internal static readonly byte[] ComponentGetGameObjectOriginal =
    {
        0x40, 0x55, 0x53, 0x57, 0x48, 0x8B, 0xEC,
    };

    // tools/asm/unity_icalls.s -> ef_comp_get_gameobject (72B, back_slot=0x40)
    internal static readonly byte[] ComponentGetGameObjectRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x2F, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x26, 0x48, 0x8B,
        0x50, 0x30, 0x48, 0x85, 0xD2, 0x74, 0x1D, 0x83, 0x7A, 0x20, 0x02, 0x75, 0x17, 0x48, 0x83, 0x7A,
        0x18, 0x00, 0x74, 0x10, 0x48, 0x8B, 0x42, 0x28, 0x48, 0x85, 0xC0, 0x74, 0x07, 0x48, 0x39, 0x50,
        0x10, 0x75, 0x01, 0xC3, 0x55, 0x53, 0x57, 0x48, 0x89, 0xE5, 0xFF, 0x25, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] ComponentGetGameObjectSlots =
    {
        (ComponentGetGameObjectBackSlot, ComponentGetGameObjectBackRva),
    };

    // 4. GameObject_Get_Custom_PropTransform (RVA 0xFD2D0, 5B stolen -> 0xFD2D5)
    internal const long GameObjectGetTransformRva = 0xFD2D0;
    internal const long GameObjectGetTransformBackRva = 0xFD2D5;
    internal const int GameObjectGetTransformBackSlot = 0x50;

    internal static readonly byte[] GameObjectGetTransformOriginal =
    {
        0x40, 0x55, 0x53, 0x41, 0x56,
    };

    // tools/asm/unity_icalls.s -> ef_go_get_transform (88B, back_slot=0x50)
    internal static readonly byte[] GameObjectGetTransformRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x3F, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x36, 0x48, 0x83,
        0x78, 0x40, 0x00, 0x74, 0x2F, 0x48, 0x8B, 0x40, 0x30, 0x48, 0x85, 0xC0, 0x74, 0x26, 0x48, 0x8B,
        0x50, 0x08, 0x48, 0x85, 0xD2, 0x74, 0x1D, 0x83, 0x7A, 0x20, 0x02, 0x75, 0x17, 0x48, 0x83, 0x7A,
        0x18, 0x00, 0x74, 0x10, 0x48, 0x8B, 0x42, 0x28, 0x48, 0x85, 0xC0, 0x74, 0x07, 0x48, 0x39, 0x50,
        0x10, 0x75, 0x01, 0xC3, 0x55, 0x53, 0x41, 0x56, 0xFF, 0x25, 0x02, 0x00, 0x00, 0x00, 0x66, 0x90,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] GameObjectGetTransformSlots =
    {
        (GameObjectGetTransformBackSlot, GameObjectGetTransformBackRva),
    };

    // 5. Transform_CUSTOM_get_position_Injected (RVA 0x1120D0, 5B stolen -> 0x1120D5; Transform::GetPosition @ 0x6779B0)
    internal const long TransformGetPositionRva = 0x1120D0;
    internal const long TransformGetPositionTargetRva = 0x6779B0;
    internal const long TransformGetPositionBackRva = 0x1120D5;
    internal const int TransformGetPositionTargetSlot = 0x28;
    internal const int TransformGetPositionBackSlot = 0x30;

    internal static readonly byte[] TransformGetPositionOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x10,
    };

    // tools/asm/unity_icalls.s -> ef_transform_get_position (56B, target_slot=0x28, back_slot=0x30)
    internal static readonly byte[] TransformGetPositionRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x12, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x09, 0x48, 0x89,
        0xC1, 0xFF, 0x25, 0x11, 0x00, 0x00, 0x00, 0x48, 0x89, 0x5C, 0x24, 0x10, 0xFF, 0x25, 0x0E, 0x00,
        0x00, 0x00, 0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] TransformGetPositionSlots =
    {
        (TransformGetPositionTargetSlot, TransformGetPositionTargetRva),
        (TransformGetPositionBackSlot, TransformGetPositionBackRva),
    };

    // 6. Transform_CUSTOM_get_rotation_Injected (RVA 0x112850, 5B stolen -> 0x112855; CalculateGlobalRotation @ 0x4C210)
    internal const long TransformGetRotationRva = 0x112850;
    internal const long TransformGetRotationCalcRva = 0x4C210;
    internal const long TransformGetRotationBackRva = 0x112855;
    internal const int TransformGetRotationCalcSlot = 0x50;
    internal const int TransformGetRotationBackSlot = 0x58;

    internal static readonly byte[] TransformGetRotationOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x10,
    };

    // tools/asm/unity_icalls.s -> ef_transform_get_rotation (96B, calc_slot=0x50, back_slot=0x58)
    internal static readonly byte[] TransformGetRotationRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x40, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x37, 0x4C, 0x8B,
        0x40, 0x38, 0x4D, 0x85, 0xC0, 0x74, 0x2E, 0x49, 0x83, 0x38, 0x00, 0x75, 0x28, 0x48, 0x83, 0xEC,
        0x38, 0x48, 0x89, 0x54, 0x24, 0x30, 0x48, 0x8D, 0x4C, 0x24, 0x20, 0x48, 0x8D, 0x50, 0x38, 0xFF,
        0x15, 0x1B, 0x00, 0x00, 0x00, 0x0F, 0x28, 0x00, 0x48, 0x8B, 0x54, 0x24, 0x30, 0x0F, 0x11, 0x02,
        0x48, 0x83, 0xC4, 0x38, 0xC3, 0x48, 0x89, 0x5C, 0x24, 0x10, 0xFF, 0x25, 0x08, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] TransformGetRotationSlots =
    {
        (TransformGetRotationCalcSlot, TransformGetRotationCalcRva),
        (TransformGetRotationBackSlot, TransformGetRotationBackRva),
    };

    // 7. Transform_CUSTOM_SetPositionAndRotation_Injected (RVA 0x1136F0, 5B stolen -> 0x1136F5; SetPositionAndRotation @ 0x677460)
    internal const long TransformSetPosRotRva = 0x1136F0;
    internal const long TransformSetPosRotTargetRva = 0x677460;
    internal const long TransformSetPosRotBackRva = 0x1136F5;
    internal const int TransformSetPosRotTargetSlot = 0x28;
    internal const int TransformSetPosRotBackSlot = 0x30;

    internal static readonly byte[] TransformSetPosRotOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x10,
    };

    // tools/asm/unity_icalls.s -> ef_transform_set_pos_rot (56B, target_slot=0x28, back_slot=0x30)
    internal static readonly byte[] TransformSetPosRotRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x12, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x09, 0x48, 0x89,
        0xC1, 0xFF, 0x25, 0x11, 0x00, 0x00, 0x00, 0x48, 0x89, 0x5C, 0x24, 0x10, 0xFF, 0x25, 0x0E, 0x00,
        0x00, 0x00, 0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] TransformSetPosRotSlots =
    {
        (TransformSetPosRotTargetSlot, TransformSetPosRotTargetRva),
        (TransformSetPosRotBackSlot, TransformSetPosRotBackRva),
    };

    // 8. Transform_CUSTOM_set_rotation_Injected (RVA 0x1129C0, 5B stolen -> 0x1129C5; Transform::SetRotation @ 0x676DC0)
    internal const long TransformSetRotationRva = 0x1129C0;
    internal const long TransformSetRotationTargetRva = 0x676DC0;
    internal const long TransformSetRotationBackRva = 0x1129C5;
    internal const int TransformSetRotationTargetSlot = 0x28;
    internal const int TransformSetRotationBackSlot = 0x30;

    internal static readonly byte[] TransformSetRotationOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x10,
    };

    // tools/asm/unity_icalls.s -> ef_transform_set_rot (56B, target_slot=0x28, back_slot=0x30)
    internal static readonly byte[] TransformSetRotationRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x12, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x09, 0x48, 0x89,
        0xC1, 0xFF, 0x25, 0x11, 0x00, 0x00, 0x00, 0x48, 0x89, 0x5C, 0x24, 0x10, 0xFF, 0x25, 0x0E, 0x00,
        0x00, 0x00, 0x66, 0x0F, 0x1F, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] TransformSetRotationSlots =
    {
        (TransformSetRotationTargetSlot, TransformSetRotationTargetRva),
        (TransformSetRotationBackSlot, TransformSetRotationBackRva),
    };

    // 9. Transform_Get_Custom_PropHasChanged (RVA 0x116380, 5B stolen -> 0x116385; global shift @ 0x1C02248)
    internal const long TransformGetHasChangedRva = 0x116380;
    internal const long TransformGetHasChangedShiftRva = 0x1C02248;
    internal const long TransformGetHasChangedBackRva = 0x116385;
    internal const int TransformGetHasChangedShiftSlot = 0x58;
    internal const int TransformGetHasChangedBackSlot = 0x60;

    internal static readonly byte[] TransformGetHasChangedOriginal =
    {
        0x48, 0x89, 0x5C, 0x24, 0x20,
    };

    // tools/asm/unity_icalls.s -> ef_transform_get_has_changed (104B, shift_slot=0x58, back_slot=0x60)
    internal static readonly byte[] TransformGetHasChangedRoutine =
    {
        0x48, 0x85, 0xC9, 0x74, 0x41, 0x48, 0x8B, 0x41, 0x10, 0x48, 0x85, 0xC0, 0x74, 0x38, 0x4C, 0x8B,
        0x40, 0x38, 0x4D, 0x85, 0xC0, 0x74, 0x2F, 0x49, 0x83, 0x38, 0x00, 0x75, 0x29, 0x4D, 0x8B, 0x48,
        0x48, 0x4D, 0x85, 0xC9, 0x74, 0x20, 0x4C, 0x8B, 0x1D, 0x2B, 0x00, 0x00, 0x00, 0x41, 0x8B, 0x0B,
        0x41, 0xBA, 0x01, 0x00, 0x00, 0x00, 0x49, 0xD3, 0xE2, 0x8B, 0x50, 0x40, 0x31, 0xC0, 0x4D, 0x85,
        0x14, 0xD1, 0x0F, 0x95, 0xC0, 0xC3, 0x48, 0x89, 0x5C, 0x24, 0x20, 0xFF, 0x25, 0x0F, 0x00, 0x00,
        0x00, 0x0F, 0x1F, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    };

    internal static readonly (int Offset, long Rva)[] TransformGetHasChangedSlots =
    {
        (TransformGetHasChangedShiftSlot, TransformGetHasChangedShiftRva),
        (TransformGetHasChangedBackSlot, TransformGetHasChangedBackRva),
    };

    private sealed class IcallPatchSlot
    {
        public readonly string Name;
        public readonly long Rva;
        public readonly byte[] Original;
        public readonly byte[] Routine;
        public readonly (int Offset, long Rva)[] AddressSlots;

        public IntPtr Target;
        public IntPtr CaveAddress;
        public NativePatchEngine.BytePatch? Patch;
        public bool Ready;
        public bool Failed;

        public IcallPatchSlot(
            string name,
            long rva,
            byte[] original,
            byte[] routine,
            (int Offset, long Rva)[] addressSlots)
        {
            Name = name;
            Rva = rva;
            Original = original;
            Routine = routine;
            AddressSlots = addressSlots;
        }

        public bool IsApplied => Patch != null && Patch.Applied;

        public void Prepare(long unityBase, ManualLogSource log, bool detailed)
        {
            Target = IntPtr.Zero;
            CaveAddress = IntPtr.Zero;
            Patch = null;
            Ready = false;
            Failed = false;

            IntPtr addr = new IntPtr(unityBase + Rva);
            if (!NativePatchEngine.VerifyBytes(addr, Original))
            {
                log.LogWarning($"[UnityIcallPatches] Original byte mismatch for '{Name}' at RVA 0x{Rva:X}; skipping.");
                return;
            }

            Target = addr;
            Ready = true;
            if (detailed)
                log.LogInfo($"[UnityIcallPatches] Verified '{Name}' at 0x{addr.ToInt64():X} ({Original.Length}B -> {Routine.Length}B cave).");
        }

        public void Sync(long unityBase, bool enable, ManualLogSource log)
        {
            if (!enable)
            {
                if (Patch != null && Patch.Applied && Patch.SetEnabled(false, log))
                    LogState(log, enabled: false);
                return;
            }

            if (!Ready || Failed)
                return;

            if (Patch == null)
            {
                byte[] code = (byte[])Routine.Clone();
                for (int i = 0; i < AddressSlots.Length; i++)
                {
                    var (offset, slotRva) = AddressSlots[i];
                    NativePatchEngine.WriteUInt64(code, offset, unchecked((ulong)(unityBase + slotRva)));
                }

                IntPtr caveAddr = NativePatchEngine.AllocateNearCave(Name, Target, code);
                if (caveAddr == IntPtr.Zero)
                {
                    log.LogError($"[UnityIcallPatches] Failed to allocate near cave '{Name}'; disabling site.");
                    Failed = true;
                    return;
                }

                CaveAddress = caveAddr;
                byte[] jmp;
                try
                {
                    jmp = NativePatchEngine.MakeRel32Jump(Target, caveAddr, Original.Length);
                }
                catch (Exception ex)
                {
                    log.LogError($"[UnityIcallPatches] Failed to build rel32 jump for '{Name}': {ex.Message}");
                    Failed = true;
                    return;
                }
                Patch = new NativePatchEngine.BytePatch(Name, Target, Original, jmp);
            }

            if (!Patch.Applied)
            {
                if (Patch.SetEnabled(true, log))
                {
                    LogState(log, enabled: true);
                }
                else
                {
                    log.LogWarning($"[UnityIcallPatches] BytePatch failed for '{Name}'; disabling site.");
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

        private void LogState(ManualLogSource log, bool enabled)
        {
            bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;
            if (!detailed)
                return;
            if (enabled && CaveAddress != IntPtr.Zero)
                log.LogInfo($"[UnityIcallPatches] {Name}: ON (RVA 0x{Rva:X}, cave=0x{CaveAddress.ToInt64():X})");
            else
                log.LogInfo($"[UnityIcallPatches] {Name}: {(enabled ? "ON" : "OFF")} (RVA 0x{Rva:X})");
        }
    }

    private static readonly IcallPatchSlot[] Slots =
    {
        new("Unity.Icall.BehaviourGetEnabled", BehaviourGetEnabledRva, BehaviourGetEnabledOriginal, BehaviourGetEnabledRoutine, BehaviourGetEnabledSlots),
        new("Unity.Icall.ComponentGetTransform", ComponentGetTransformRva, ComponentGetTransformOriginal, ComponentGetTransformRoutine, ComponentGetTransformSlots),
        new("Unity.Icall.ComponentGetGameObject", ComponentGetGameObjectRva, ComponentGetGameObjectOriginal, ComponentGetGameObjectRoutine, ComponentGetGameObjectSlots),
        new("Unity.Icall.GameObjectGetTransform", GameObjectGetTransformRva, GameObjectGetTransformOriginal, GameObjectGetTransformRoutine, GameObjectGetTransformSlots),
        new("Unity.Icall.TransformGetPosition", TransformGetPositionRva, TransformGetPositionOriginal, TransformGetPositionRoutine, TransformGetPositionSlots),
        new("Unity.Icall.TransformGetRotation", TransformGetRotationRva, TransformGetRotationOriginal, TransformGetRotationRoutine, TransformGetRotationSlots),
        new("Unity.Icall.TransformSetPosRot", TransformSetPosRotRva, TransformSetPosRotOriginal, TransformSetPosRotRoutine, TransformSetPosRotSlots),
        new("Unity.Icall.TransformSetRotation", TransformSetRotationRva, TransformSetRotationOriginal, TransformSetRotationRoutine, TransformSetRotationSlots),
        new("Unity.Icall.TransformGetHasChanged", TransformGetHasChangedRva, TransformGetHasChangedOriginal, TransformGetHasChangedRoutine, TransformGetHasChangedSlots),
    };

    private static bool _ready;
    private static int _loggedAppliedCount = -1;

    public static bool IsActive => AppliedCount > 0;

    public static int AppliedCount
    {
        get
        {
            int count = 0;
            for (int i = 0; i < Slots.Length; i++)
            {
                if (Slots[i].IsApplied)
                    count++;
            }
            return count;
        }
    }

    internal static void Init(ManualLogSource log)
    {
        _ready = false;
        _loggedAppliedCount = -1;

        if (!NativeBridge.Available || !BuildVerifier.UnityPlayerMatched || BuildVerifier.UnityPlayerBase == IntPtr.Zero)
        {
            if (Settings.FastUnityIcalls != null)
            {
                string reason = !NativeBridge.Available
                    ? "EngineFixesNative.dll unavailable"
                    : "UnityPlayer.dll build mismatch";
                RuntimeGate.MarkUnavailable(Settings.FastUnityIcalls, reason);
            }
            return;
        }

        long unityBase = BuildVerifier.UnityPlayerBase.ToInt64();
        bool detailed = Settings.DetailedPatchLogging != null && Settings.DetailedPatchLogging.Value;

        int readyCount = 0;
        for (int i = 0; i < Slots.Length; i++)
        {
            Slots[i].Prepare(unityBase, log, detailed);
            if (Slots[i].Ready)
                readyCount++;
        }

        if (readyCount == 0 && Settings.FastUnityIcalls != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityIcalls, "Unity icall byte signature mismatch");

        _ready = readyCount > 0;
    }

    internal static void Apply(ManualLogSource log)
    {
        if (!_ready)
            return;

        long unityBase = BuildVerifier.UnityPlayerBase.ToInt64();
        bool nativeMasterOn = Settings.EnableNativePatches == null
            || (Settings.EnableNativePatches.Value
                && !RuntimeGate.IsFailed(Settings.EnableNativePatches)
                && !RuntimeGate.IsUnavailable(Settings.EnableNativePatches));

        bool want = nativeMasterOn
            && Settings.EnableBotPerfExperimental != null
            && Settings.FastUnityIcalls != null
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableBotPerfExperimental, Settings.FastUnityIcalls);

        int applied = 0;
        bool anyReady = false;
        for (int i = 0; i < Slots.Length; i++)
        {
            Slots[i].Sync(unityBase, want, log);
            if (Slots[i].IsApplied)
                applied++;
            if (Slots[i].Ready && !Slots[i].Failed)
                anyReady = true;
        }

        if (want && applied == 0 && !anyReady && Settings.FastUnityIcalls != null)
            RuntimeGate.MarkUnavailable(Settings.FastUnityIcalls, "native cave allocation/patch failed");

        if (applied != _loggedAppliedCount && (_loggedAppliedCount >= 0 || applied > 0))
        {
            _loggedAppliedCount = applied;
            log.LogInfo($"[UnityIcallPatches] Unity scripting icalls: {(applied > 0 ? $"ON ({applied}/{Slots.Length})" : "OFF")}");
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
