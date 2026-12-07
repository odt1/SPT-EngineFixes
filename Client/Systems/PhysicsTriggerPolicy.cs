using System;
using System.Reflection;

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
