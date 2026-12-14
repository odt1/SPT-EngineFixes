using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace EngineFixes.Systems;

/// <summary>
/// Pure C# classification policy for detecting third-party MonoBehaviours that declare Unity
/// PhysX trigger callbacks (<c>OnTriggerEnter</c>, <c>OnTriggerStay</c>, <c>OnTriggerExit</c>).
///
/// Compiled directly into both <c>EngineFixes.Client</c> and <c>EngineFixes.Tests</c>.
/// Unity dispatches PhysX trigger messages strictly to <c>MonoBehaviour</c> instance methods
/// with exact name <c>OnTriggerEnter</c>/<c>OnTriggerStay</c>/<c>OnTriggerExit</c> and either
/// 0 parameters or 1 parameter assignable from <c>UnityEngine.Collider</c> (including
/// <c>Collider</c>, <c>Component</c>, <c>UnityEngine.Object</c>, or <c>object</c>).
/// Explicit <c>IPhysicsTrigger.OnTrigger*</c> implementations and vanilla <c>TriggerWithId</c>
/// subclasses that do not declare their own Unity trigger callbacks are never dispatched by PhysX
/// onto HitCollider (Layer 16) in ways broken by <c>SkipUnusedHitTriggers</c>.
/// </summary>
internal static class PhysicsTriggerPolicy
{
    private const BindingFlags DeclaredInstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    private static readonly OpCode[] SingleByteOpCodes = new OpCode[256];
    private static readonly bool[] SingleByteOpCodeValid = new bool[256];
    private static readonly OpCode[] MultiByteOpCodes = new OpCode[256];
    private static readonly bool[] MultiByteOpCodeValid = new bool[256];

    static PhysicsTriggerPolicy()
    {
        FieldInfo[] fields = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static);
        for (int i = 0; i < fields.Length; i++)
        {
            if (fields[i].FieldType != typeof(OpCode))
                continue;

            OpCode op = (OpCode)fields[i].GetValue(null)!;
            ushort val = unchecked((ushort)op.Value);
            if (op.Size == 1 && val < 256)
            {
                SingleByteOpCodes[val] = op;
                SingleByteOpCodeValid[val] = true;
            }
            else if (op.Size == 2 && (val >> 8) == 0xFE)
            {
                byte lo = (byte)(val & 0xFF);
                MultiByteOpCodes[lo] = op;
                MultiByteOpCodeValid[lo] = true;
            }
        }
    }

    /// <summary>
    /// Scans <paramref name="types"/> and returns the first type that declares (or inherits from
    /// a non-audited base, including closed generic bases such as <c>TriggerBase&lt;Collider&gt;</c>)
    /// a Unity-dispatchable <c>OnTriggerEnter</c>/<c>OnTriggerStay</c>/<c>OnTriggerExit</c> callback.
    /// </summary>
    public static Type? FindDeclaredTriggerListener(
        Type?[]? types,
        Type monoBehaviourBaseType,
        Type? colliderType)
    {
        return FindDeclaredTriggerListener(types, monoBehaviourBaseType, colliderType, null, out _);
    }

    public static Type? FindDeclaredTriggerListener(
        Type?[]? types,
        Type monoBehaviourBaseType,
        Type? colliderType,
        Func<Type, bool>? isAuditedBaseType,
        out bool hadInspectionFailure)
    {
        hadInspectionFailure = false;
        if (types == null || monoBehaviourBaseType == null)
            return null;

        for (int i = 0; i < types.Length; i++)
        {
            Type? type = types[i];
            if (DeclaresUnityTriggerCallback(type, monoBehaviourBaseType, colliderType, isAuditedBaseType, out bool failed))
                return type;
            if (failed)
                hadInspectionFailure = true;
        }

        return null;
    }

    /// <summary>
    /// Returns true iff <paramref name="type"/> is a <c>MonoBehaviour</c> subclass (concrete,
    /// abstract, or open generic) that declares - or inherits from a non-audited ancestor (such as
    /// a closed generic base <c>Base&lt;Collider&gt;</c>) - a concrete non-generic instance method
    /// named OnTriggerEnter, OnTriggerStay, or OnTriggerExit with Unity's dispatchable signature:
    /// 0 parameters or 1 parameter assignable from <paramref name="colliderType"/>.
    /// </summary>
    public static bool DeclaresUnityTriggerCallback(
        Type? type,
        Type monoBehaviourBaseType,
        Type? colliderType)
    {
        return DeclaresUnityTriggerCallback(type, monoBehaviourBaseType, colliderType, null, out _);
    }

    public static bool DeclaresUnityTriggerCallback(
        Type? type,
        Type monoBehaviourBaseType,
        Type? colliderType,
        Func<Type, bool>? isAuditedBaseType,
        out bool inspectionFailed)
    {
        return DeclaresUnityTriggerCallback(type, monoBehaviourBaseType, colliderType, isAuditedBaseType, null, out inspectionFailed);
    }

    public static bool DeclaresUnityTriggerCallback(
        Type? type,
        Type monoBehaviourBaseType,
        Type? colliderType,
        Func<Type, bool>? isAuditedBaseType,
        string? assemblyNameOverride,
        out bool inspectionFailed)
    {
        inspectionFailed = false;
        if (type == null || type.IsInterface || type == monoBehaviourBaseType)
            return false;

        string? assemblyName = assemblyNameOverride ?? GetAssemblyNameSafe(type);
        if (IsKnownSafeLibraryTriggerType(assemblyName, type.FullName))
            return false;

        try
        {
            if (!monoBehaviourBaseType.IsAssignableFrom(type))
                return false;
        }
        catch
        {
            inspectionFailed = true;
            return false;
        }

        // Walk type and any non-audited ancestor classes up to MonoBehaviour so closed generic bases
        // (e.g. `class HitTrigger : TriggerBase<Collider>` where `TriggerBase<T>` declares
        // `OnTriggerEnter(T)`) and cross-assembly non-audited bases are detected reliably.
        Type? current = type;
        int depth = 0;
        while (current != null && current != monoBehaviourBaseType && depth++ < 64)
        {
            if (current != type && isAuditedBaseType != null)
            {
                try
                {
                    if (isAuditedBaseType(current))
                        break;
                }
                catch
                {
                    // Keep walking conservatively if ancestor inspection throws.
                }
            }

            if (HasDeclaredTriggerMethod(current, colliderType, out bool currentFailed))
                return true;
            if (currentFailed)
                inspectionFailed = true;

            try
            {
                current = current.BaseType;
            }
            catch
            {
                inspectionFailed = true;
                break;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns true iff <paramref name="method"/> is a concrete, non-static, non-generic Unity
    /// PhysX trigger callback (<c>OnTriggerEnter</c>/<c>OnTriggerStay</c>/<c>OnTriggerExit</c>)
    /// declared on a <c>MonoBehaviour</c> subclass with a Unity-dispatchable parameter list.
    /// Used to inspect Harmony-patched vanilla trigger targets in addition to declared mod types.
    /// </summary>
    public static bool IsUnityTriggerCallbackMethod(
        MethodBase? method,
        Type monoBehaviourBaseType,
        Type? colliderType)
    {
        if (method is not MethodInfo mi || monoBehaviourBaseType == null)
            return false;

        if (mi.IsStatic || mi.IsAbstract || mi.IsGenericMethod || !IsUnityTriggerMethodName(mi.Name))
            return false;

        Type? decl = mi.DeclaringType;
        if (decl == null || decl.IsInterface || decl == monoBehaviourBaseType)
            return false;

        try
        {
            if (!monoBehaviourBaseType.IsAssignableFrom(decl))
                return false;
        }
        catch
        {
            return false;
        }

        return HasUnityTriggerSignature(mi, colliderType);
    }

    /// <summary>
    /// Returns true strictly for the 3 audited sealed UniTask 3D trigger adapter MonoBehaviours
    /// inside <c>UniTask.dll</c> (bundled by <c>UnityToolkit</c>) whose mere presence as an unused
    /// utility dependency must not disable <c>SkipUnusedHitTriggers</c>. Actual third-party mod
    /// consumers (which use these sealed types via composition, e.g. <c>GetAsyncTriggerEnterTrigger()</c>
    /// or <c>AddComponent&lt;AsyncTriggerEnterTrigger&gt;()</c>) are detected separately by scanning
    /// non-<c>UniTask</c> plugin assemblies' PE <c>TypeRef</c>/<c>MemberRef</c> tables via
    /// <see cref="IsUniTaskTriggerTypeReference"/> and <see cref="IsUniTaskTriggerMemberReference"/>,
    /// and ILRepacked copies embedded inside another assembly fail the assembly-name check.
    /// </summary>
    public static bool IsKnownSafeLibraryTriggerType(string? assemblyName, string? typeFullName)
    {
        if (!string.Equals(assemblyName, "UniTask", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(typeFullName))
        {
            return false;
        }

        return string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger", StringComparison.Ordinal)
            || string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerStayTrigger", StringComparison.Ordinal)
            || string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerExitTrigger", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true if a third-party plugin assembly's PE <c>TypeRef</c> references any of
    /// UniTask's 3D trigger adapter components or handler interfaces, indicating active runtime
    /// composition usage that requires preserving Layer 16/13 trigger callbacks.
    /// </summary>
    public static bool IsUniTaskTriggerTypeReference(string? typeFullName)
    {
        if (string.IsNullOrEmpty(typeFullName))
            return false;

        return string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger", StringComparison.Ordinal)
            || string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerStayTrigger", StringComparison.Ordinal)
            || string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerExitTrigger", StringComparison.Ordinal)
            || string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.IAsyncOnTriggerEnterHandler", StringComparison.Ordinal)
            || string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.IAsyncOnTriggerStayHandler", StringComparison.Ordinal)
            || string.Equals(typeFullName, "Cysharp.Threading.Tasks.Triggers.IAsyncOnTriggerExitHandler", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true if a third-party plugin assembly's PE <c>MemberRef</c> calls any of
    /// <c>AsyncTriggerExtensions</c>'s 3D trigger attachment helpers.
    /// </summary>
    public static bool IsUniTaskTriggerMemberReference(string? declaringTypeFullName, string? memberName)
    {
        if (!string.Equals(declaringTypeFullName, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerExtensions", StringComparison.Ordinal)
            || string.IsNullOrEmpty(memberName))
        {
            return false;
        }

        return string.Equals(memberName, "GetAsyncTriggerEnterTrigger", StringComparison.Ordinal)
            || string.Equals(memberName, "GetAsyncTriggerStayTrigger", StringComparison.Ordinal)
            || string.Equals(memberName, "GetAsyncTriggerExitTrigger", StringComparison.Ordinal);
    }

    private static string? GetAssemblyNameSafe(Type type)
    {
        try
        {
            return type.Assembly?.GetName()?.Name;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns true for audited third-party library MonoBehaviours that are allowed ONLY when the
    /// live-toggleable <c>AllowAuditedTriggerMods</c> gate is ON.
    /// Currently strictly <c>VolumetricFogAndMist.FogVolume</c> (exact full name, any assembly —
    /// bundled Kronnect VolumetricFogAndMist script that checks only camera/targetCollider).
    /// </summary>
    public static bool IsAuditedOptInTriggerType(string? typeFullName)
    {
        return string.Equals(typeFullName, "VolumetricFogAndMist.FogVolume", StringComparison.Ordinal);
    }

    /// <summary>
    /// Returns true strictly for <c>tarkin.doordash.PlayerDamager</c> inside <c>tarkin.doordash.dll</c>.
    /// Must NEVER be trusted on name alone — callers must also verify <c>OnTriggerEnter</c> IL via
    /// <see cref="EvaluateDoorDashPlayerDamagerSymbols"/> (Cecil) or
    /// <see cref="VerifyDoorDashPlayerDamagerByReflection"/> (Reflection fallback).
    /// </summary>
    public static bool IsDoorDashPlayerDamagerType(string? assemblyName, string? typeFullName)
    {
        return string.Equals(assemblyName, "tarkin.doordash", StringComparison.OrdinalIgnoreCase)
            && string.Equals(typeFullName, "tarkin.doordash.PlayerDamager", StringComparison.Ordinal);
    }

    /// <summary>
    /// Pure IL-symbol audit for <c>tarkin.doordash.PlayerDamager.OnTriggerEnter</c>.
    /// Returns true iff the trigger method references <c>PlayerLayer</c> (e.g.
    /// <c>LayersMaskController.PlayerLayer</c>) AND does NOT reference <c>HitColliderLayer</c> /
    /// <c>HitCollider</c> or <c>BodyPartCollider</c> anywhere in its own body (opcodes, locals,
    /// generic arguments, or string literals).
    /// </summary>
    public static bool EvaluateDoorDashPlayerDamagerSymbols(
        IEnumerable<string>? memberAndTypeSymbols,
        IEnumerable<string>? stringLiterals = null)
    {
        if (memberAndTypeSymbols == null)
            return false;

        bool hasPlayerLayer = false;
        foreach (string symbol in memberAndTypeSymbols)
        {
            if (string.IsNullOrEmpty(symbol))
                continue;

            if (IsForbiddenDoorDashSymbol(symbol))
                return false;

            if (IsPlayerLayerSymbol(symbol))
                hasPlayerLayer = true;
        }

        if (stringLiterals != null)
        {
            foreach (string lit in stringLiterals)
            {
                if (!string.IsNullOrEmpty(lit) && IsForbiddenDoorDashSymbol(lit))
                    return false;
            }
        }

        return hasPlayerLayer;
    }

    /// <summary>
    /// Pure-Reflection <c>MethodBody</c> IL verifier for <c>tarkin.doordash.PlayerDamager</c>,
    /// used both as the runtime fallback when <c>Assembly.Location</c> is unavailable for Cecil
    /// and directly in unit tests. Fails closed on any missing/unreadable body, unexpected
    /// <c>OnTriggerStay</c>/<c>OnTriggerExit</c>, hidden base class, <c>calli</c>, or unresolvable
    /// metadata token.
    /// </summary>
    public static bool VerifyDoorDashPlayerDamagerByReflection(
        Type? type,
        Type monoBehaviourBaseType,
        Type? colliderType)
    {
        if (type == null || monoBehaviourBaseType == null || type.IsInterface)
            return false;

        try
        {
            // Require direct MonoBehaviour inheritance so no non-audited base can smuggle extra trigger callbacks.
            if (type.BaseType != monoBehaviourBaseType)
                return false;

            MethodInfo[] methods = type.GetMethods(DeclaredInstanceFlags);
            MethodInfo? onTriggerEnter = null;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.IsAbstract || m.IsGenericMethod || !IsUnityTriggerMethodName(m.Name))
                    continue;
                if (!HasUnityTriggerSignature(m, colliderType))
                    continue;

                if (!string.Equals(m.Name, "OnTriggerEnter", StringComparison.Ordinal))
                    return false;
                if (onTriggerEnter != null)
                    return false;

                onTriggerEnter = m;
            }

            if (onTriggerEnter == null)
                return false;

            MethodBody? body = onTriggerEnter.GetMethodBody();
            if (body == null)
                return false;

            byte[]? il = body.GetILAsByteArray();
            if (il == null || il.Length == 0)
                return false;

            var symbols = new List<string>(32);
            var stringLiterals = new List<string>(4);

            IList<LocalVariableInfo> locals = body.LocalVariables;
            for (int i = 0; i < locals.Count; i++)
                CollectReflectionTypeSymbols(locals[i].LocalType, symbols, 0);

            Module module = onTriggerEnter.Module;
            Type[]? typeGenArgs = type.IsGenericType ? type.GetGenericArguments() : null;
            Type[]? methodGenArgs = onTriggerEnter.IsGenericMethod ? onTriggerEnter.GetGenericArguments() : null;

            int offset = 0;
            while (offset < il.Length)
            {
                byte opByte = il[offset++];
                OpCode op;
                if (opByte == 0xFE)
                {
                    if (offset >= il.Length)
                        return false;
                    byte second = il[offset++];
                    if (!MultiByteOpCodeValid[second])
                        return false;
                    op = MultiByteOpCodes[second];
                }
                else
                {
                    if (!SingleByteOpCodeValid[opByte])
                        return false;
                    op = SingleByteOpCodes[opByte];
                }

                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar:
                        if (offset + 1 > il.Length)
                            return false;
                        offset += 1;
                        break;
                    case OperandType.InlineVar:
                        if (offset + 2 > il.Length)
                            return false;
                        offset += 2;
                        break;
                    case OperandType.InlineBrTarget:
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR:
                        if (offset + 4 > il.Length)
                            return false;
                        offset += 4;
                        break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR:
                        if (offset + 8 > il.Length)
                            return false;
                        offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        if (offset + 4 > il.Length)
                            return false;
                        int count = ReadInt32LittleEndian(il, offset);
                        offset += 4;
                        if (count < 0 || count > (il.Length - offset) / 4)
                            return false;
                        offset += count * 4;
                        break;
                    case OperandType.InlineSig:
                        // Fail closed on indirect calli signatures.
                        return false;
                    case OperandType.InlineString:
                        if (offset + 4 > il.Length)
                            return false;
                        int strToken = ReadInt32LittleEndian(il, offset);
                        offset += 4;
                        string? literal = module.ResolveString(strToken);
                        if (literal != null)
                            stringLiterals.Add(literal);
                        break;
                    case OperandType.InlineField:
                        if (offset + 4 > il.Length)
                            return false;
                        int fieldToken = ReadInt32LittleEndian(il, offset);
                        offset += 4;
                        FieldInfo? field = module.ResolveField(fieldToken, typeGenArgs, methodGenArgs);
                        if (field == null)
                            return false;
                        CollectReflectionMemberSymbols(field, symbols);
                        break;
                    case OperandType.InlineMethod:
                        if (offset + 4 > il.Length)
                            return false;
                        int methodToken = ReadInt32LittleEndian(il, offset);
                        offset += 4;
                        MethodBase? resolvedMethod = module.ResolveMethod(methodToken, typeGenArgs, methodGenArgs);
                        if (resolvedMethod == null)
                            return false;
                        CollectReflectionMemberSymbols(resolvedMethod, symbols);
                        break;
                    case OperandType.InlineType:
                        if (offset + 4 > il.Length)
                            return false;
                        int typeToken = ReadInt32LittleEndian(il, offset);
                        offset += 4;
                        Type? resolvedType = module.ResolveType(typeToken, typeGenArgs, methodGenArgs);
                        if (resolvedType == null)
                            return false;
                        CollectReflectionTypeSymbols(resolvedType, symbols, 0);
                        break;
                    case OperandType.InlineTok:
                        if (offset + 4 > il.Length)
                            return false;
                        int tok = ReadInt32LittleEndian(il, offset);
                        offset += 4;
                        MemberInfo? member = module.ResolveMember(tok, typeGenArgs, methodGenArgs);
                        if (member == null)
                            return false;
                        CollectReflectionMemberSymbols(member, symbols);
                        break;
                    default:
                        return false;
                }
            }

            return EvaluateDoorDashPlayerDamagerSymbols(symbols, stringLiterals);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsForbiddenDoorDashSymbol(string symbol)
    {
        return symbol.IndexOf("HitCollider", StringComparison.OrdinalIgnoreCase) >= 0
            || symbol.IndexOf("BodyPartCollider", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsPlayerLayerSymbol(string symbol)
    {
        return string.Equals(symbol, "PlayerLayer", StringComparison.Ordinal)
            || symbol.EndsWith(".PlayerLayer", StringComparison.Ordinal)
            || symbol.EndsWith("::PlayerLayer", StringComparison.Ordinal);
    }

    private static int ReadInt32LittleEndian(byte[] buf, int offset)
    {
        return buf[offset]
            | (buf[offset + 1] << 8)
            | (buf[offset + 2] << 16)
            | (buf[offset + 3] << 24);
    }

    private static void CollectReflectionMemberSymbols(MemberInfo member, List<string> symbols)
    {
        if (member is Type t)
        {
            CollectReflectionTypeSymbols(t, symbols, 0);
            return;
        }

        if (!string.IsNullOrEmpty(member.Name))
            symbols.Add(member.Name);

        Type? decl = member.DeclaringType;
        if (decl != null)
        {
            symbols.Add($"{decl.Name}.{member.Name}");
            if (!string.IsNullOrEmpty(decl.FullName))
                symbols.Add($"{decl.FullName}::{member.Name}");
            CollectReflectionTypeSymbols(decl, symbols, 0);
        }

        if (member is FieldInfo fi)
        {
            CollectReflectionTypeSymbols(fi.FieldType, symbols, 0);
        }
        else if (member is MethodBase mb)
        {
            if (mb is MethodInfo mi)
            {
                if (mi.IsGenericMethod)
                {
                    Type[] genArgs = mi.GetGenericArguments();
                    for (int i = 0; i < genArgs.Length; i++)
                        CollectReflectionTypeSymbols(genArgs[i], symbols, 0);
                }

                CollectReflectionTypeSymbols(mi.ReturnType, symbols, 0);
            }

            ParameterInfo[] parameters = mb.GetParameters();
            for (int i = 0; i < parameters.Length; i++)
                CollectReflectionTypeSymbols(parameters[i].ParameterType, symbols, 0);
        }
    }

    private static void CollectReflectionTypeSymbols(Type? type, List<string> symbols, int depth)
    {
        if (type == null || depth > 8)
            return;

        if (!string.IsNullOrEmpty(type.Name))
            symbols.Add(type.Name);
        if (!string.IsNullOrEmpty(type.FullName))
            symbols.Add(type.FullName!);

        if (type.HasElementType)
            CollectReflectionTypeSymbols(type.GetElementType(), symbols, depth + 1);

        if (type.IsGenericType)
        {
            Type[] genArgs = type.GetGenericArguments();
            for (int i = 0; i < genArgs.Length; i++)
                CollectReflectionTypeSymbols(genArgs[i], symbols, depth + 1);
        }
    }

    /// <summary>
    /// Returns true for audited opt-in Harmony trigger patches controlled live by
    /// <c>AllowAuditedTriggerMods</c> (currently MapVariants' <c>TransitPoint.OnTriggerEnter</c>
    /// patch, which resolves only the local player's capsule via <c>GetComponentInParent&lt;Player&gt;</c>
    /// and never depends on Layer 16 HitCollider).
    /// </summary>
    public static bool IsAuditedOptInHarmonyTriggerPatch(
        string? targetDeclaringTypeFullName,
        string? targetMethodName,
        string? patchOwner,
        string? patchDeclaringTypeFullName)
    {
        if (string.Equals(targetDeclaringTypeFullName, "EFT.Interactive.TransitPoint", StringComparison.Ordinal)
            && string.Equals(targetMethodName, "OnTriggerEnter", StringComparison.Ordinal))
        {
            bool ownerMatches = !string.IsNullOrEmpty(patchOwner)
                && string.Equals(patchOwner, "com.lennoxp90.mapvariants.transitclaim", StringComparison.OrdinalIgnoreCase);
            bool typeMatches = !string.IsNullOrEmpty(patchDeclaringTypeFullName)
                && (string.Equals(patchDeclaringTypeFullName, "MapVariants.Client.TransitVariantClaim", StringComparison.Ordinal)
                    || patchDeclaringTypeFullName!.StartsWith("MapVariants.Client.TransitVariantClaim+", StringComparison.Ordinal));
            if (ownerMatches || typeMatches)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true for audited third-party Harmony patches on vanilla trigger callbacks that
    /// resolve only character capsule/spirit colliders (never Layer 16 HitCollider).
    /// </summary>
    public static bool IsKnownSafeHarmonyTriggerPatch(
        string? targetDeclaringTypeFullName,
        string? targetMethodName,
        string? patchOwner,
        string? patchDeclaringTypeFullName)
    {
        // Fika's MineDirectional_OnTriggerEnter_Patch intercepts MineDirectional.OnTriggerEnter
        // for multiplayer mine sync; MineDirectional resolves only via GetAlivePlayerBridgeByCollider
        // (character capsule/spirit collider, never Layer 16 HitCollider).
        if (string.Equals(targetDeclaringTypeFullName, "MineDirectional", StringComparison.Ordinal)
            && string.Equals(targetMethodName, "OnTriggerEnter", StringComparison.Ordinal))
        {
            if ((!string.IsNullOrEmpty(patchDeclaringTypeFullName)
                    && patchDeclaringTypeFullName!.StartsWith("Fika.", StringComparison.Ordinal))
                || (!string.IsNullOrEmpty(patchOwner)
                    && (patchOwner!.StartsWith("com.fika", StringComparison.OrdinalIgnoreCase)
                        || patchOwner.StartsWith("Fika.", StringComparison.OrdinalIgnoreCase))))
            {
                return true;
            }
        }

        if (IsAuditedOptInHarmonyTriggerPatch(
                targetDeclaringTypeFullName,
                targetMethodName,
                patchOwner,
                patchDeclaringTypeFullName))
        {
            return true;
        }

        return false;
    }

    private static bool HasDeclaredTriggerMethod(Type type, Type? colliderType, out bool inspectionFailed)
    {
        inspectionFailed = false;
        MethodInfo[] methods;
        try
        {
            // Walk all declared instance methods rather than GetMethod(name) so overloaded methods
            // (e.g. OnTriggerEnter(int) + OnTriggerEnter(Collider)) never throw AmbiguousMatchException.
            methods = type.GetMethods(DeclaredInstanceFlags);
        }
        catch
        {
            inspectionFailed = true;
            return false;
        }

        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo m = methods[i];
            if (m.IsAbstract || m.IsGenericMethod || !IsUnityTriggerMethodName(m.Name))
                continue;

            if (HasUnityTriggerSignature(m, colliderType))
                return true;
        }

        return false;
    }

    private static bool HasUnityTriggerSignature(MethodInfo method, Type? colliderType)
    {
        ParameterInfo[] parameters;
        try
        {
            parameters = method.GetParameters();
        }
        catch
        {
            // Parameter type from an unloaded soft dependency cannot be UnityEngine.Collider.
            return false;
        }

        if (parameters.Length == 0)
            return true;

        if (parameters.Length == 1)
        {
            Type paramType = parameters[0].ParameterType;
            if (colliderType == null || paramType.IsAssignableFrom(colliderType))
                return true;
        }

        return false;
    }

    private static bool IsUnityTriggerMethodName(string name)
    {
        return string.Equals(name, "OnTriggerEnter", StringComparison.Ordinal)
            || string.Equals(name, "OnTriggerStay", StringComparison.Ordinal)
            || string.Equals(name, "OnTriggerExit", StringComparison.Ordinal);
    }
}
