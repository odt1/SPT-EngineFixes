using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// MonoMod ILContext manipulators for BotSpawnOpt and AudioLoadingOpt. Uses ilmanipulator instead of Harmony transpilers for
/// the same reason as <see cref="MipStreamingIlPatcher"/>: HarmonyX 2.9.0.0's transpiler writer corrupts an async MoveNext
/// catch block's trailing <c>leave ret</c>. Every operation modifies nothing unless the exact expected shape is found.
/// </summary>
internal static class BotAudioIlPatcher
{
    /// <summary>
    /// Replaces every call to the static method <c>declaringType.name</c> (with <paramref name="parameterCount"/> parameters
    /// and exactly the given generic type arguments, or none for <see langword="null"/>) with a call to
    /// <paramref name="replacement"/>, which must have the same signature. Another instantiation of the same generic method is
    /// left alone. Nothing is modified unless exactly <paramref name="expected"/> call sites match. Type names are
    /// System.Reflection full names ('+' for nested types).
    /// </summary>
    /// <returns>The number of call sites replaced (0 when the count did not match).</returns>
    public static int ReplaceCalls(
        ILContext il,
        string declaringType,
        string name,
        int parameterCount,
        string[]? genericArguments,
        MethodInfo replacement,
        int expected)
    {
        var matches = new List<Instruction>();
        foreach (Instruction ins in il.Instrs)
        {
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && Matches(mr, declaringType, name, parameterCount, genericArguments))
            {
                matches.Add(ins);
            }
        }

        if (matches.Count != expected)
            return 0;

        MethodReference imported = il.Import(replacement);
        foreach (Instruction ins in matches)
        {
            ins.OpCode = OpCodes.Call;
            ins.Operand = imported;
        }

        return matches.Count;
    }

    /// <summary>
    /// Replaces the <c>ldc.i4 <paramref name="constant"/></c> that directly feeds a <c>rem</c> with a call to the
    /// parameterless int <paramref name="replacement"/>. Nothing is modified unless exactly one such pair exists.
    /// </summary>
    /// <returns>The number of constants replaced (0 or 1).</returns>
    public static int ReplaceConstantFeedingRem(ILContext il, int constant, MethodInfo replacement)
    {
        var matches = new List<Instruction>();
        for (int i = 0; i + 1 < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int value && value == constant
                && il.Instrs[i + 1].OpCode == OpCodes.Rem)
            {
                matches.Add(ins);
            }
        }

        if (matches.Count != 1)
            return 0;

        matches[0].OpCode = OpCodes.Call;
        matches[0].Operand = il.Import(replacement);
        return 1;
    }

    /// <summary>
    /// Inserts a call to the <c>int -&gt; int</c> <paramref name="hook"/> between the <c>ldc.i4 <paramref name="constantMs"/></c>
    /// and the <c>Task.Delay(int)</c> that consumes it. The method must contain exactly one <c>Task.Delay(int)</c>, fed by that
    /// constant, with no branch or exception region boundary on the call, so control flow and Task identity stay native.
    /// </summary>
    /// <returns>The number of calls inserted (0 or 1).</returns>
    public static int InsertHookBeforeDelay(ILContext il, int constantMs, MethodInfo hook)
    {
        // Every reference counts, whatever the opcode: a second (even indirect) use of Task.Delay(int) fails closed.
        int slot = -1;
        int references = 0;
        for (int i = 0; i < il.Instrs.Count; i++)
        {
            if (il.Instrs[i].Operand is MethodReference mr && IsTaskDelayInt(mr))
            {
                slot = i;
                references++;
            }
        }

        if (references != 1 || slot == 0)
            return 0;

        Instruction call = il.Instrs[slot];
        if (call.OpCode != OpCodes.Call)
            return 0;

        Instruction constant = il.Instrs[slot - 1];
        if (constant.OpCode != OpCodes.Ldc_I4 || constant.Operand is not int value || value != constantMs)
            return 0;
        if (IsBoundary(il, call))
            return 0;

        il.Instrs.Insert(slot, Instruction.Create(OpCodes.Call, il.Import(hook)));
        return 1;
    }

    /// <summary>
    /// Replaces ONLY the single <c>Diz.Jobs.JobScheduler.Yield(EJobPriority, JobYield)</c> call that occurs after
    /// <c>UnityEngine.AssetBundleRequest.get_allAssets()</c> inside <c>EasyBundle.LoadingCoroutine</c>'s state machine.
    /// Fails closed (modifies nothing and returns 0) unless the method contains:
    ///   - exactly 1 call to <paramref name="anchorDeclaringType"/>.<paramref name="anchorMethodName"/> (0 params),
    ///   - exactly <paramref name="expectedYieldsBefore"/> calls to <paramref name="yieldDeclaringType"/>.<paramref name="yieldMethodName"/>
    ///     before that anchor, and
    ///   - exactly 1 such yield call after that anchor.
    /// </summary>
    /// <returns>1 when the post-anchor yield call was replaced; 0 otherwise.</returns>
    public static int ReplaceSingleCallAfterAnchor(
        ILContext il,
        string anchorDeclaringType,
        string anchorMethodName,
        string targetDeclaringType,
        string targetMethodName,
        int targetParamCount,
        int expectedTargetsBeforeAnchor,
        MethodInfo replacement)
    {
        int anchorIndex = -1;
        int anchorCount = 0;
        var targetsBefore = new List<Instruction>();
        var targetsAfter = new List<Instruction>();

        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference mr)
                continue;

            if (MatchesAnyInstanceOrStatic(mr, anchorDeclaringType, anchorMethodName, parameterCount: 0))
            {
                anchorIndex = i;
                anchorCount++;
            }
        }

        if (anchorCount != 1 || anchorIndex < 0)
            return 0;

        for (int i = 0; i < il.Instrs.Count; i++)
        {
            Instruction ins = il.Instrs[i];
            if ((ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt) || ins.Operand is not MethodReference mr)
                continue;

            if (Matches(mr, targetDeclaringType, targetMethodName, targetParamCount, genericArguments: null))
            {
                if (i < anchorIndex)
                    targetsBefore.Add(ins);
                else if (i > anchorIndex)
                    targetsAfter.Add(ins);
            }
        }

        if (targetsBefore.Count != expectedTargetsBeforeAnchor || targetsAfter.Count != 1)
            return 0;

        Instruction target = targetsAfter[0];
        target.OpCode = OpCodes.Call;
        target.Operand = il.Import(replacement);
        return 1;
    }

    private static bool MatchesAnyInstanceOrStatic(MethodReference mr, string declaringType, string name, int parameterCount)
    {
        if (mr.Name != name || mr.DeclaringType == null)
            return false;
        if (!string.Equals(mr.DeclaringType.FullName.Replace('/', '+'), declaringType, StringComparison.Ordinal))
            return false;

        MethodReference definition = mr is GenericInstanceMethod generic ? generic.ElementMethod : mr;
        return definition.Parameters.Count == parameterCount && mr is not GenericInstanceMethod;
    }

    private static bool IsTaskDelayInt(MethodReference mr)
        => mr.Name == "Delay"
            && !mr.HasThis
            && mr.DeclaringType != null
            && mr.DeclaringType.FullName == "System.Threading.Tasks.Task"
            && mr.Parameters.Count == 1
            && mr.Parameters[0].ParameterType.FullName == "System.Int32";

    /// <summary>True when a branch or an exception region boundary refers to <paramref name="target"/>.</summary>
    private static bool IsBoundary(ILContext il, Instruction target)
    {
        foreach (Instruction ins in il.Instrs)
        {
            if (ReferenceEquals(ins.Operand, target))
                return true;
            if (ins.Operand is Instruction[] targets && Array.IndexOf(targets, target) >= 0)
                return true;
        }

        foreach (ExceptionHandler handler in il.Body.ExceptionHandlers)
        {
            if (ReferenceEquals(handler.TryStart, target) || ReferenceEquals(handler.TryEnd, target)
                || ReferenceEquals(handler.HandlerStart, target) || ReferenceEquals(handler.HandlerEnd, target)
                || ReferenceEquals(handler.FilterStart, target))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Matches(MethodReference mr, string declaringType, string name, int parameterCount, string[]? genericArguments)
    {
        if (mr.Name != name || mr.HasThis || mr.DeclaringType == null)
            return false;
        if (!string.Equals(mr.DeclaringType.FullName.Replace('/', '+'), declaringType, StringComparison.Ordinal))
            return false;

        MethodReference definition = mr is GenericInstanceMethod generic ? generic.ElementMethod : mr;
        if (definition.Parameters.Count != parameterCount)
            return false;

        if (genericArguments == null)
            return mr is not GenericInstanceMethod;
        if (mr is not GenericInstanceMethod instance || instance.GenericArguments.Count != genericArguments.Length)
            return false;
        for (int i = 0; i < genericArguments.Length; i++)
        {
            if (!string.Equals(instance.GenericArguments[i].FullName.Replace('/', '+'), genericArguments[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }
}
