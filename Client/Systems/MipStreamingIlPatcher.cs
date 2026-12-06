using System;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// Pure MonoMod ILContext manipulators for MipStreamingFix.
/// Uses in-place operand swaps via HarmonyX ilmanipulator: instead of Harmony transpilers
/// (CodeInstruction streams), avoiding HarmonyX 2.9.0.0's ILManipulator.WriteTo bug that
/// rewrites an async MoveNext catch block's trailing `leave ret` into `leave HandlerEnd`
/// (falling straight into AsyncTaskMethodBuilder.SetResult after SetException).
/// </summary>
internal static class MipStreamingIlPatcher
{
    public static int ReplaceStaticCalls(
        ILContext il,
        MethodInfo? targetA,
        MethodInfo? replacementA,
        MethodInfo? targetB,
        MethodInfo? replacementB)
    {
        if (il == null)
            return 0;

        MethodReference? repRefA = null;
        MethodReference? repRefB = null;
        int replaced = 0;

        foreach (Instruction ins in il.Instrs)
        {
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                continue;
            if (ins.Operand is not MethodReference mr)
                continue;

            if (targetA != null && replacementA != null && MatchesMethod(mr, targetA))
            {
                repRefA ??= il.Import(replacementA);
                ins.OpCode = OpCodes.Call;
                ins.Operand = repRefA;
                replaced++;
            }
            else if (targetB != null && replacementB != null && MatchesMethod(mr, targetB))
            {
                repRefB ??= il.Import(replacementB);
                ins.OpCode = OpCodes.Call;
                ins.Operand = repRefB;
                replaced++;
            }
        }

        return replaced;
    }

    public static int ReplaceParameterlessStaticCalls(
        ILContext il,
        string targetDeclaringTypeA,
        string targetNameA,
        MethodInfo? replacementA,
        string targetDeclaringTypeB,
        string targetNameB,
        MethodInfo? replacementB)
    {
        if (il == null)
            return 0;

        MethodReference? repRefA = null;
        MethodReference? repRefB = null;
        int replaced = 0;

        foreach (Instruction ins in il.Instrs)
        {
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                continue;
            if (ins.Operand is not MethodReference mr || mr.Parameters.Count != 0)
                continue;

            if (replacementA != null && MatchesDeclaringAndName(mr, targetDeclaringTypeA, targetNameA))
            {
                repRefA ??= il.Import(replacementA);
                ins.OpCode = OpCodes.Call;
                ins.Operand = repRefA;
                replaced++;
            }
            else if (replacementB != null && MatchesDeclaringAndName(mr, targetDeclaringTypeB, targetNameB))
            {
                repRefB ??= il.Import(replacementB);
                ins.OpCode = OpCodes.Call;
                ins.Operand = repRefB;
                replaced++;
            }
        }

        return replaced;
    }

    public static int ReplaceNewobjWithStaticCall(
        ILContext il,
        ConstructorInfo? targetCtor,
        MethodInfo? replacementFactory)
    {
        if (il == null || targetCtor == null || replacementFactory == null)
            return 0;

        MethodReference? repRef = null;
        int replaced = 0;

        foreach (Instruction ins in il.Instrs)
        {
            if (ins.OpCode != OpCodes.Newobj)
                continue;
            if (ins.Operand is not MethodReference mr)
                continue;

            if (MatchesMethod(mr, targetCtor))
            {
                repRef ??= il.Import(replacementFactory);
                ins.OpCode = OpCodes.Call;
                ins.Operand = repRef;
                replaced++;
            }
        }

        return replaced;
    }

    private static bool MatchesDeclaringAndName(MethodReference mr, string expectedDeclFullName, string expectedName)
    {
        if (!string.Equals(mr.Name, expectedName, StringComparison.Ordinal))
            return false;
        if (mr.DeclaringType == null)
            return false;

        // Mono.Cecil uses '/' for nested types; System.Reflection FullName uses '+'.
        string cecilDecl = mr.DeclaringType.FullName;
        return string.Equals(cecilDecl, expectedDeclFullName, StringComparison.Ordinal)
            || string.Equals(cecilDecl.Replace('/', '+'), expectedDeclFullName, StringComparison.Ordinal);
    }

    private static bool MatchesMethod(MethodReference mr, MethodBase target)
    {
        Type? decl = target.DeclaringType;
        if (decl == null || !MatchesDeclaringAndName(mr, decl.FullName ?? decl.Name, target.Name))
            return false;

        ParameterInfo[] expectedParams = target.GetParameters();
        if (mr.Parameters.Count != expectedParams.Length)
            return false;

        for (int i = 0; i < expectedParams.Length; i++)
        {
            string cecilParam = mr.Parameters[i].ParameterType.FullName;
            string reflParam = expectedParams[i].ParameterType.FullName ?? expectedParams[i].ParameterType.Name;
            if (!string.Equals(cecilParam, reflParam, StringComparison.Ordinal)
                && !string.Equals(cecilParam.Replace('/', '+'), reflParam, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
