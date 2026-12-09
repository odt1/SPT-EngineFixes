using System;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// MonoMod ILContext manipulator for JobBudgetOpt. Uses ilmanipulator instead of a Harmony transpiler for the same reason
/// as <see cref="BotAudioIlPatcher"/>, and patches the large, loop-bearing <c>ExecuteContinuations</c> rather than the tiny
/// <c>HasLoopTicks</c> getter so Mono's JIT cannot have inlined the patched call away. Modifies nothing unless the exact
/// expected shape is found.
/// </summary>
internal static class JobBudgetIlPatcher
{
    /// <summary>
    /// Replaces every call to the parameterless instance <c>bool</c> getter <c>declaringType.name</c> with a call to the
    /// static <paramref name="replacement"/> taking the instance. The instance already sits on the stack as the call's
    /// receiver and the result is a <c>bool</c> either way, so the stack shape and control flow do not change. Nothing is
    /// modified unless exactly <paramref name="expected"/> call sites match. Type names are System.Reflection full names
    /// ('+' for nested types).
    /// </summary>
    /// <returns>The number of call sites replaced (0 when the count did not match).</returns>
    public static int ReplaceInstanceBoolGetter(ILContext il, string declaringType, string name, MethodInfo replacement, int expected)
    {
        ParameterInfo[] parameters = replacement.GetParameters();
        if (!replacement.IsStatic || replacement.ReturnType != typeof(bool) || parameters.Length != 1)
            throw new ArgumentException("The replacement must be 'static bool Method(Instance)'.", nameof(replacement));

        var matches = new List<Instruction>();
        foreach (Instruction ins in il.Instrs)
        {
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && Matches(mr, declaringType, name))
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

    private static bool Matches(MethodReference mr, string declaringType, string name)
        => mr.Name == name
            && mr.HasThis
            && mr.Parameters.Count == 0
            && mr.ReturnType.FullName == "System.Boolean"
            && mr.DeclaringType != null
            && string.Equals(mr.DeclaringType.FullName.Replace('/', '+'), declaringType, StringComparison.Ordinal);
}
