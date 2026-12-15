using System;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;

namespace EngineFixes.Systems;

/// <summary>
/// Pure MonoMod ILContext manipulators for AssetPoolFixes.
/// Compiled into both ODT-EngineFixes and EngineFixes.Tests so live Assembly-CSharp.dll
/// targets can be verified offline without touching Unity/EFT runtime state.
/// Uses MonoMod ilmanipulator hooks (never Harmony transpilers) so async MoveNext catch-block
/// trailing `leave ret` instructions are preserved intact.
/// </summary>
internal static class AssetPoolIlPatcher
{
    private const string EasyAssetsExtensionsFullName = "EFT.EasyAssetsExtensions";
    private const string WaitForAllBundlesMethodName = "WaitForAllBundles";
    private const string DependencyGraphTokenPrefix = "Diz.DependencyManager.DependencyGraph`1/Token<";

    /// <summary>
    /// Replaces calls to
    /// <c>EFT.EasyAssetsExtensions.WaitForAllBundles(DependencyGraph&lt;IEasyBundle&gt;.Token, Action, CancellationToken, IProgress&lt;float&gt;)</c>
    /// (the single-token overload, never the <c>Token[]</c> overload) in-place with <paramref name="replacement"/>.
    /// Zero instructions inserted or removed, preserving all branch targets and stack depths.
    /// </summary>
    public static int ReplaceSingleTokenWaitForAllBundlesCalls(ILContext? il, MethodInfo? replacement)
    {
        if (il == null || replacement == null)
            return 0;

        MethodReference? repRef = null;
        int replaced = 0;

        foreach (Instruction ins in il.Instrs)
        {
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                continue;
            if (ins.Operand is not MethodReference mr || mr.HasThis || mr.Parameters.Count != 4)
                continue;
            if (!MatchesDeclaringAndName(mr, EasyAssetsExtensionsFullName, WaitForAllBundlesMethodName))
                continue;

            TypeReference p0 = mr.Parameters[0].ParameterType;
            if (p0.IsArray)
                continue;
            string p0Full = p0.FullName;
            if (!p0Full.StartsWith(DependencyGraphTokenPrefix, StringComparison.Ordinal))
                continue;

            repRef ??= il.Import(replacement);
            ins.OpCode = OpCodes.Call;
            ins.Operand = repRef;
            replaced++;
        }

        return replaced;
    }

    /// <summary>
    /// Injects a call to <paramref name="releaseHelper"/> (taking the state machine's single
    /// <c>DependencyGraph&lt;IEasyBundle&gt;.Token</c> field) immediately after the entry instruction
    /// of the single <c>catch</c> handler in an async state machine's <c>MoveNext()</c>.
    /// Inserting after <c>HandlerStart</c> (the compiler's initial <c>stloc</c> of the caught exception)
    /// keeps <c>HandlerStart</c>, <c>HandlerEnd</c>, and the trailing <c>leave ret</c> untouched,
    /// while reading the token field before the compiler's catch cleanup nulls it out.
    /// </summary>
    public static bool InjectAsyncCatchTokenRelease(
        ILContext? il,
        MethodInfo? releaseHelper,
        string? requiredTokenTypeFullName = null)
    {
        if (il == null || releaseHelper == null || il.Method?.DeclaringType == null)
            return false;

        FieldDefinition? tokenField = null;
        int tokenFieldCount = 0;
        foreach (FieldDefinition field in il.Method.DeclaringType.Fields)
        {
            if (field.IsStatic)
                continue;

            string fType = field.FieldType.FullName;
            bool match = requiredTokenTypeFullName != null
                ? string.Equals(fType, requiredTokenTypeFullName, StringComparison.Ordinal)
                    || string.Equals(fType.Replace('/', '+'), requiredTokenTypeFullName, StringComparison.Ordinal)
                : fType.StartsWith(DependencyGraphTokenPrefix, StringComparison.Ordinal);

            if (match)
            {
                tokenField = field;
                tokenFieldCount++;
            }
        }

        if (tokenFieldCount != 1 || tokenField == null)
            return false;

        ExceptionHandler? catchHandler = null;
        int catchCount = 0;
        foreach (ExceptionHandler eh in il.Body.ExceptionHandlers)
        {
            if (eh.HandlerType == ExceptionHandlerType.Catch)
            {
                catchHandler = eh;
                catchCount++;
            }
        }

        if (catchCount != 1 || catchHandler?.HandlerStart == null)
            return false;

        Instruction start = catchHandler.HandlerStart;
        if (!IsExceptionStoreOpcode(start.OpCode))
            return false;

        var cursor = new ILCursor(il);
        cursor.Goto(start, MoveType.After);
        cursor.Emit(OpCodes.Ldarg_0);
        cursor.Emit(OpCodes.Ldfld, tokenField);
        cursor.Emit(OpCodes.Call, il.Import(releaseHelper));
        return true;
    }

    private static bool IsExceptionStoreOpcode(OpCode op)
    {
        return op == OpCodes.Stloc
            || op == OpCodes.Stloc_0
            || op == OpCodes.Stloc_1
            || op == OpCodes.Stloc_2
            || op == OpCodes.Stloc_3
            || op == OpCodes.Stloc_S
            || op == OpCodes.Pop;
    }

    private static bool MatchesDeclaringAndName(MethodReference mr, string expectedDeclFullName, string expectedName)
    {
        if (!string.Equals(mr.Name, expectedName, StringComparison.Ordinal))
            return false;
        if (mr.DeclaringType == null)
            return false;

        string cecilDecl = mr.DeclaringType.FullName;
        return string.Equals(cecilDecl, expectedDeclFullName, StringComparison.Ordinal)
            || string.Equals(cecilDecl.Replace('/', '+'), expectedDeclFullName, StringComparison.Ordinal);
    }
}
