using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// Pure MonoMod <see cref="ILContext"/> manipulators for folded FTFX render-pass optimizations:
///   1. DepthOfField.OnRenderImage zero-aperture disc early exit (after native WriteCoc alpha pass)
///   2. PrismEffects.HandleExposure first exposure temporary RT resolution scaling
///   3. UltimateBloom.OnRenderImageInternal original scene source preservation in both combine paths
///
/// Uses in-place MonoMod ILContext edits (never Harmony transpilers) and fails closed before modifying any
/// instruction whenever the expected EFT 0.16.9.40743 IL shape does not match.
/// </summary>
internal static class RenderPassIlPatcher
{
    public static bool TryPatchDofZeroExit(ILContext? il, MethodInfo? canExitDofMethod, ILLabel? retLabel = null)
    {
        if (il == null || canExitDofMethod == null)
            return false;

        var instrs = il.Instrs;
        if (instrs.Count < 9)
            return false;

        // Locate the single disc-branch WriteCoc(source, true) immediately followed by
        // RenderTexture.GetTemporary(source.width >> 1, ...):
        //   [i-3] ldarg.0
        //   [i-2] ldarg.1
        //   [i-1] ldc.i4.1
        //   [i]   call WriteCoc
        //   [i+1] ldarg.1
        //   [i+2] callvirt Texture::get_width()
        //   [i+3] ldc.i4.1
        //   [i+4] shr
        int matchedIndex = -1;
        for (int i = 3; i + 4 < instrs.Count; i++)
        {
            if (instrs[i - 3].OpCode != OpCodes.Ldarg_0
                || instrs[i - 2].OpCode != OpCodes.Ldarg_1
                || instrs[i - 1].OpCode != OpCodes.Ldc_I4_1
                || !IsCallTo(instrs[i], "WriteCoc")
                || instrs[i + 1].OpCode != OpCodes.Ldarg_1
                || !IsCallTo(instrs[i + 2], "get_width", "UnityEngine.Texture")
                || instrs[i + 3].OpCode != OpCodes.Ldc_I4_1
                || instrs[i + 4].OpCode != OpCodes.Shr)
            {
                continue;
            }

            if (matchedIndex >= 0)
                return false; // Ambiguous match: fail closed.
            matchedIndex = i;
        }

        if (matchedIndex < 0)
            return false;

        Instruction resumeTarget = instrs[matchedIndex + 1];
        var cursor = new ILCursor(il);
        cursor.Goto(resumeTarget, MoveType.AfterLabel);

        ILLabel resumeLabel = cursor.DefineLabel();
        cursor.Emit(OpCodes.Ldarg_0);
        cursor.Emit(OpCodes.Ldarg_1);
        cursor.Emit(OpCodes.Call, il.Import(canExitDofMethod));
        cursor.Emit(OpCodes.Brfalse, resumeLabel);
        if (retLabel != null)
            cursor.Emit(OpCodes.Br, retLabel);
        else
            cursor.Emit(OpCodes.Ret);
        cursor.MarkLabel(resumeLabel);
        return true;
    }

    public static bool TryPatchPrismExposureInput(ILContext? il, MethodInfo? getExposureInputMethod)
    {
        if (il == null || getExposureInputMethod == null)
            return false;

        var instrs = il.Instrs;
        if (instrs.Count < 11)
            return false;

        // Scan for the exact EFT 40743 PrismEffects.HandleExposure initial exposure RT allocation sequence
        // (scanning instead of hardcoding index 0 keeps the manipulator resilient to Harmony prefixes):
        //   [i+0] ldarg.1
        //   [i+1] callvirt Texture::get_width()
        //   [i+2] ldc.i4.2
        //   [i+3] div
        //   [i+4] ldarg.1
        //   [i+5] callvirt Texture::get_width()
        //   [i+6] ldc.i4.2
        //   [i+7] div
        //   [i+8] ldc.i4.0
        //   [i+9] ldarg.2
        //   [i+10] call RenderTexture::GetTemporary(int, int, int, RenderTextureFormat)
        int matchedIndex = -1;
        for (int i = 0; i + 10 < instrs.Count; i++)
        {
            if (instrs[i].OpCode != OpCodes.Ldarg_1
                || !IsCallTo(instrs[i + 1], "get_width", "UnityEngine.Texture")
                || instrs[i + 2].OpCode != OpCodes.Ldc_I4_2
                || instrs[i + 3].OpCode != OpCodes.Div
                || instrs[i + 4].OpCode != OpCodes.Ldarg_1
                || !IsCallTo(instrs[i + 5], "get_width", "UnityEngine.Texture")
                || instrs[i + 6].OpCode != OpCodes.Ldc_I4_2
                || instrs[i + 7].OpCode != OpCodes.Div
                || instrs[i + 8].OpCode != OpCodes.Ldc_I4_0
                || instrs[i + 9].OpCode != OpCodes.Ldarg_2
                || !IsRenderTextureGetTemporary4(instrs[i + 10]))
            {
                continue;
            }

            if (matchedIndex >= 0)
                return false; // Ambiguous match: fail closed.
            matchedIndex = i;
        }

        if (matchedIndex < 0)
            return false;

        instrs[matchedIndex + 10].OpCode = OpCodes.Call;
        instrs[matchedIndex + 10].Operand = il.Import(getExposureInputMethod);
        return true;
    }

    public static bool TryPatchBloomPreserveSceneSource(ILContext? il, MethodInfo? compositeSourceMethod)
    {
        if (il == null || compositeSourceMethod == null)
            return false;

        var instrs = il.Instrs;
        if (instrs.Count < 3)
            return false;

        int materialCount = 0;
        int propBlockCount = 0;
        var setTexTargets = new List<Instruction>(2);

        for (int i = 0; i + 2 < instrs.Count; i++)
        {
            if (instrs[i].OpCode != OpCodes.Ldsfld
                || instrs[i].Operand is not FieldReference field
                || !string.Equals(field.Name, "_colorBuffer", StringComparison.Ordinal)
                || field.DeclaringType == null
                || !string.Equals(field.DeclaringType.Name, "UltimateBloom", StringComparison.Ordinal)
                || instrs[i + 1].OpCode != OpCodes.Ldarg_1)
            {
                continue;
            }

            if (instrs[i + 2].OpCode != OpCodes.Call && instrs[i + 2].OpCode != OpCodes.Callvirt)
                continue;
            if (instrs[i + 2].Operand is not MethodReference call
                || !string.Equals(call.Name, "SetTexture", StringComparison.Ordinal)
                || call.Parameters.Count != 2
                || !string.Equals(call.Parameters[0].ParameterType.FullName, "System.Int32", StringComparison.Ordinal)
                || !string.Equals(call.Parameters[1].ParameterType.FullName, "UnityEngine.Texture", StringComparison.Ordinal)
                || call.DeclaringType == null)
            {
                continue;
            }

            string declFull = call.DeclaringType.FullName;
            if (string.Equals(declFull, "UnityEngine.Material", StringComparison.Ordinal))
            {
                materialCount++;
                setTexTargets.Add(instrs[i + 2]);
            }
            else if (string.Equals(declFull, "UnityEngine.MaterialPropertyBlock", StringComparison.Ordinal))
            {
                propBlockCount++;
                setTexTargets.Add(instrs[i + 2]);
            }
        }

        // Fail closed before editing if either native combine path changed.
        if (materialCount != 1 || propBlockCount != 1 || setTexTargets.Count != 2)
            return false;

        MethodReference restoreRef = il.Import(compositeSourceMethod);
        var cursor = new ILCursor(il);
        for (int i = 0; i < setTexTargets.Count; i++)
        {
            cursor.Goto(setTexTargets[i], MoveType.Before);
            cursor.Emit(OpCodes.Call, restoreRef);
        }

        return true;
    }

    private static bool IsCallTo(Instruction ins, string methodName, string? declaringTypeFullName = null)
    {
        if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
            return false;
        if (ins.Operand is not MethodReference mr || !string.Equals(mr.Name, methodName, StringComparison.Ordinal))
            return false;
        if (declaringTypeFullName == null)
            return true;
        return mr.DeclaringType != null && string.Equals(mr.DeclaringType.FullName, declaringTypeFullName, StringComparison.Ordinal);
    }

    private static bool IsRenderTextureGetTemporary4(Instruction ins)
    {
        if (ins.OpCode != OpCodes.Call)
            return false;
        if (ins.Operand is not MethodReference mr
            || !string.Equals(mr.Name, "GetTemporary", StringComparison.Ordinal)
            || mr.DeclaringType == null
            || !string.Equals(mr.DeclaringType.FullName, "UnityEngine.RenderTexture", StringComparison.Ordinal)
            || mr.Parameters.Count != 4)
        {
            return false;
        }

        return string.Equals(mr.Parameters[0].ParameterType.FullName, "System.Int32", StringComparison.Ordinal)
            && string.Equals(mr.Parameters[1].ParameterType.FullName, "System.Int32", StringComparison.Ordinal)
            && string.Equals(mr.Parameters[2].ParameterType.FullName, "System.Int32", StringComparison.Ordinal)
            && string.Equals(mr.Parameters[3].ParameterType.FullName, "UnityEngine.RenderTextureFormat", StringComparison.Ordinal);
    }
}
