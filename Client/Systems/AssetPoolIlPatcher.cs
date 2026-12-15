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
    /// <remarks>
    /// Under HarmonyX <c>ilmanipulator:</c>, <c>il.Method</c> is a static <c>DynamicMethodDefinition</c>
    /// hosted in a synthetic <c>DMD&lt;...&gt;</c> owner (<c>HasThis == false</c>,
    /// <c>DeclaringType == null</c> or fieldless, with <c>Parameters[0]</c> carrying the explicit
    /// <c>this</c> reference). Therefore, the token field is resolved via explicit reflection
    /// <paramref name="explicitTokenField"/> (imported into <paramref name="il"/>) or by scanning
    /// existing <c>ldfld</c>/<c>stfld</c>/<c>ldflda</c> operands on the state machine's receiver type,
    /// never via <c>il.Method.DeclaringType.Fields</c>.
    /// </remarks>
    public static bool InjectAsyncCatchTokenRelease(
        ILContext? il,
        MethodInfo? releaseHelper,
        FieldInfo? explicitTokenField = null,
        string? requiredTokenTypeFullName = null)
    {
        return InjectAsyncCatchTokenRelease(il, releaseHelper, explicitTokenField, requiredTokenTypeFullName, out _);
    }

    public static bool InjectAsyncCatchTokenRelease(
        ILContext? il,
        MethodInfo? releaseHelper,
        FieldInfo? explicitTokenField,
        string? requiredTokenTypeFullName,
        out string? failureReason)
    {
        failureReason = null;
        if (il == null || releaseHelper == null || il.Method == null || il.Body == null)
        {
            failureReason = "null-context-or-helper";
            return false;
        }

        string? stateMachineTypeName = GetStateMachineReceiverTypeName(il.Method);
        if (string.IsNullOrEmpty(stateMachineTypeName))
        {
            failureReason = $"no-receiver-type(hasThis={il.Method.HasThis},params={il.Method.Parameters.Count})";
            return false;
        }

        FieldReference? tokenField;
        if (explicitTokenField != null)
        {
            if (explicitTokenField.IsStatic || explicitTokenField.DeclaringType == null)
            {
                failureReason = "explicit-field-static-or-unowned";
                return false;
            }

            string explicitDecl = explicitTokenField.DeclaringType.FullName ?? explicitTokenField.DeclaringType.Name;
            if (!TypeNamesEqual(explicitDecl, stateMachineTypeName!))
            {
                failureReason = $"explicit-field-owner-mismatch({explicitDecl}!={stateMachineTypeName})";
                return false;
            }

            if (!MatchesReflectionTokenFieldType(explicitTokenField.FieldType, requiredTokenTypeFullName))
            {
                failureReason = $"explicit-field-type-mismatch({explicitTokenField.FieldType.FullName})";
                return false;
            }

            tokenField = il.Import(explicitTokenField);
        }
        else
        {
            tokenField = FindUniqueTokenFieldReference(il, stateMachineTypeName!, requiredTokenTypeFullName, out int foundCount);
            if (tokenField == null)
            {
                failureReason = $"token-field-scan-count={foundCount}(receiver={stateMachineTypeName})";
                return false;
            }
        }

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
        {
            failureReason = $"catch-handler-count={catchCount}";
            return false;
        }

        Instruction start = catchHandler.HandlerStart;
        if (!IsExceptionStoreOpcode(start.OpCode))
        {
            failureReason = $"unexpected-handler-start={start.OpCode}";
            return false;
        }

        // Fail closed on duplicate application.
        if (start.Next != null
            && start.Next.OpCode == OpCodes.Ldarg_0
            && start.Next.Next != null
            && start.Next.Next.OpCode == OpCodes.Ldfld
            && start.Next.Next.Next != null
            && start.Next.Next.Next.OpCode == OpCodes.Call
            && start.Next.Next.Next.Operand is MethodReference existingCall
            && releaseHelper.DeclaringType != null
            && MatchesDeclaringAndName(
                existingCall,
                releaseHelper.DeclaringType.FullName ?? releaseHelper.DeclaringType.Name,
                releaseHelper.Name))
        {
            failureReason = "already-patched";
            return false;
        }

        var cursor = new ILCursor(il);
        cursor.Goto(start, MoveType.After);
        cursor.Emit(OpCodes.Ldarg_0);
        cursor.Emit(OpCodes.Ldfld, tokenField);
        cursor.Emit(OpCodes.Call, il.Import(releaseHelper));
        return true;
    }

    private static string? GetStateMachineReceiverTypeName(MethodDefinition method)
    {
        if (method.HasThis && method.DeclaringType != null)
            return method.DeclaringType.FullName;

        if (!method.HasThis && method.Parameters.Count > 0)
        {
            TypeReference p0 = method.Parameters[0].ParameterType;
            if (p0 is ByReferenceType byRef)
                p0 = byRef.ElementType;
            return p0.FullName.TrimEnd('&');
        }

        return null;
    }

    private static FieldReference? FindUniqueTokenFieldReference(
        ILContext il,
        string stateMachineTypeName,
        string? requiredTokenTypeFullName,
        out int distinctCount)
    {
        FieldReference? match = null;
        string? matchFullName = null;
        distinctCount = 0;

        foreach (Instruction ins in il.Instrs)
        {
            if (ins.OpCode != OpCodes.Ldfld && ins.OpCode != OpCodes.Stfld && ins.OpCode != OpCodes.Ldflda)
                continue;
            if (ins.Operand is not FieldReference fr || fr.DeclaringType == null)
                continue;
            if (!TypeNamesEqual(fr.DeclaringType.FullName, stateMachineTypeName))
                continue;

            string fType = fr.FieldType.FullName;
            bool typeMatches = requiredTokenTypeFullName != null
                ? TypeNamesEqual(fType, requiredTokenTypeFullName)
                : fType.StartsWith(DependencyGraphTokenPrefix, StringComparison.Ordinal);

            if (!typeMatches)
                continue;

            string frFull = fr.FullName;
            if (match == null)
            {
                match = fr;
                matchFullName = frFull;
                distinctCount = 1;
            }
            else if (!string.Equals(matchFullName, frFull, StringComparison.Ordinal))
            {
                distinctCount++;
                return null;
            }
        }

        return match;
    }

    private static bool MatchesReflectionTokenFieldType(Type fieldType, string? requiredTokenTypeFullName)
    {
        if (requiredTokenTypeFullName != null)
        {
            string full = fieldType.FullName ?? fieldType.Name;
            return TypeNamesEqual(full, requiredTokenTypeFullName);
        }

        if (!string.Equals(fieldType.Name, "Token", StringComparison.Ordinal) || fieldType.DeclaringType == null)
            return false;

        Type decl = fieldType.DeclaringType.IsGenericType
            ? fieldType.DeclaringType.GetGenericTypeDefinition()
            : fieldType.DeclaringType;
        return string.Equals(decl.FullName, "Diz.DependencyManager.DependencyGraph`1", StringComparison.Ordinal);
    }

    private static bool TypeNamesEqual(string a, string b)
    {
        return string.Equals(a, b, StringComparison.Ordinal)
            || string.Equals(a.Replace('/', '+'), b.Replace('/', '+'), StringComparison.Ordinal);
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
