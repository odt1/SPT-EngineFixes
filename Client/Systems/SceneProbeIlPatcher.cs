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
    /// the state machine's own field <paramref name="extraFieldName"/>. Nothing is modified unless exactly one
    /// call site matches and the field exists with the type of the replacement's last parameter.
    /// </summary>
    /// <returns>The number of call sites replaced (0 or 1).</returns>
    public static int ReplaceCallAppendingThisField(
        ILContext il,
        MethodBase target,
        MethodInfo replacement,
        string extraFieldName)
    {
        TypeDefinition? owner = il.Method.DeclaringType;
        FieldDefinition? extra = null;
        if (owner != null)
        {
            foreach (FieldDefinition field in owner.Fields)
            {
                if (field.Name == extraFieldName)
                {
                    extra = field;
                    break;
                }
            }
        }

        ParameterInfo[] replacementParams = replacement.GetParameters();
        if (extra == null
            || replacementParams.Length != target.GetParameters().Length + (target.IsStatic ? 1 : 2)
            || !TypeNameMatches(extra.FieldType.FullName, replacementParams[replacementParams.Length - 1].ParameterType))
        {
            return 0;
        }

        Instruction? call = null;
        int matches = 0;
        foreach (Instruction ins in il.Instrs)
        {
            if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && Matches(mr, target))
            {
                call = ins;
                matches++;
            }
        }

        if (matches != 1)
            return 0;

        int index = il.Instrs.IndexOf(call!);
        Instruction load = Instruction.Create(OpCodes.Ldarg_0);
        Instruction loadField = Instruction.Create(OpCodes.Ldfld, extra);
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
        call.Operand = il.Import(replacement);
        return 1;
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
