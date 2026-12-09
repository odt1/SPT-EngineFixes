using System;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// MonoMod ILContext manipulator for SceneLoadOpt's built-in scene probe skip. Uses ilmanipulator instead of a
/// Harmony transpiler for the same reason as <see cref="MipStreamingIlPatcher"/>: HarmonyX 2.9.0.0's transpiler
/// writer corrupts an async MoveNext catch block's trailing <c>leave ret</c>.
/// </summary>
internal static class SceneProbeIlPatcher
{
    /// <summary>
    /// Replaces every call to <paramref name="target"/> inside the state machine method with a static call to
    /// <paramref name="replacement"/>, which receives the original arguments plus one trailing argument read from
    /// the state machine's own field <paramref name="extraField"/>. Nothing is modified unless the replacement is a
    /// static method whose signature matches the target (receiver, parameters, an assignable return type and the
    /// field's type as the trailing parameter) and exactly one call site matches.
    /// </summary>
    /// <remarks>
    /// The field is passed as reflection metadata because under HarmonyX the <see cref="ILContext"/> method is a
    /// DynamicMethodDefinition copy hosted in a synthetic <c>DMD&lt;...&gt;</c> type, so the state machine's fields
    /// cannot be found through <c>il.Method.DeclaringType</c> at runtime.
    /// </remarks>
    /// <returns>The number of call sites replaced (0 or 1).</returns>
    public static int ReplaceCallAppendingThisField(
        ILContext il,
        MethodBase target,
        MethodInfo replacement,
        FieldInfo extraField)
    {
        if (!IsCompatible(target, replacement, extraField))
            return 0;

        return ReplaceSingleCall(
            il,
            reference => Matches(reference, target),
            () => il.Import(extraField),
            () => il.Import(replacement));
    }

    /// <summary>
    /// The rewrite itself, on metadata references: finds the single call whose operand satisfies
    /// <paramref name="isTarget"/>, loads <c>this.field</c> in front of it and points it at the replacement.
    /// The references are produced only once exactly one call site matched.
    /// </summary>
    /// <returns>The number of call sites replaced (0 or 1).</returns>
    internal static int ReplaceSingleCall(
        ILContext il,
        Func<MethodReference, bool> isTarget,
        Func<FieldReference> field,
        Func<MethodReference> replacement)
    {
        Instruction? call = null;
        int matches = 0;
        foreach (Instruction ins in il.Instrs)
        {
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && isTarget(mr))
            {
                call = ins;
                matches++;
            }
        }

        if (matches != 1)
            return 0;

        int index = il.Instrs.IndexOf(call!);
        Instruction load = Instruction.Create(OpCodes.Ldarg_0);
        Instruction loadField = Instruction.Create(OpCodes.Ldfld, field());
        il.Instrs.Insert(index, load);
        il.Instrs.Insert(index + 1, loadField);

        // Branches and exception regions that pointed at the call must now enter at the inserted loads.
        foreach (Instruction ins in il.Instrs)
        {
            if (ReferenceEquals(ins.Operand, call))
            {
                ins.Operand = load;
            }
            else if (ins.Operand is Instruction[] targets)
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    if (ReferenceEquals(targets[i], call))
                        targets[i] = load;
                }
            }
        }

        foreach (ExceptionHandler handler in il.Body.ExceptionHandlers)
        {
            if (ReferenceEquals(handler.TryStart, call))
                handler.TryStart = load;
            if (ReferenceEquals(handler.TryEnd, call))
                handler.TryEnd = load;
            if (ReferenceEquals(handler.HandlerStart, call))
                handler.HandlerStart = load;
            if (ReferenceEquals(handler.HandlerEnd, call))
                handler.HandlerEnd = load;
            if (ReferenceEquals(handler.FilterStart, call))
                handler.FilterStart = load;
        }

        call!.OpCode = OpCodes.Call;
        call.Operand = replacement();
        return 1;
    }

    private static bool IsCompatible(MethodBase target, MethodInfo replacement, FieldInfo extraField)
    {
        if (!replacement.IsStatic || extraField.IsStatic)
            return false;

        ParameterInfo[] targetParams = target.GetParameters();
        ParameterInfo[] replacementParams = replacement.GetParameters();
        int receiver = target.IsStatic ? 0 : 1;
        if (replacementParams.Length != targetParams.Length + receiver + 1)
            return false;

        if (receiver == 1)
        {
            Type? declaring = target.DeclaringType;
            if (declaring == null || !replacementParams[0].ParameterType.IsAssignableFrom(declaring))
                return false;
        }

        for (int i = 0; i < targetParams.Length; i++)
        {
            if (replacementParams[receiver + i].ParameterType != targetParams[i].ParameterType)
                return false;
        }

        if (extraField.FieldType != replacementParams[replacementParams.Length - 1].ParameterType)
            return false;

        // The call site consumes the result as the target's return type.
        return target is not MethodInfo targetInfo || targetInfo.ReturnType.IsAssignableFrom(replacement.ReturnType);
    }

    private static bool Matches(MethodReference reference, MethodBase target)
    {
        if (reference.Name != target.Name || reference.HasThis == target.IsStatic)
            return false;

        Type? declaring = target.DeclaringType;
        if (declaring == null || !TypeNameMatches(reference.DeclaringType.FullName, declaring))
            return false;

        ParameterInfo[] parameters = target.GetParameters();
        if (reference.Parameters.Count != parameters.Length)
            return false;

        for (int i = 0; i < parameters.Length; i++)
        {
            if (!TypeNameMatches(reference.Parameters[i].ParameterType.FullName, parameters[i].ParameterType))
                return false;
        }

        return true;
    }

    private static bool TypeNameMatches(string cecilFullName, Type type)
    {
        // Mono.Cecil uses '/' for nested types; System.Reflection uses '+'.
        string expected = type.FullName ?? type.Name;
        return string.Equals(cecilFullName.Replace('/', '+'), expected, StringComparison.Ordinal);
    }
}
