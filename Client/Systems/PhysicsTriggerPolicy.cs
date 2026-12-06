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
        inspectionFailed = false;
        if (type == null || type.IsInterface || type == monoBehaviourBaseType)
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

            ParameterInfo[] parameters;
            try
            {
                parameters = m.GetParameters();
            }
            catch
            {
                // Parameter type from an unloaded soft dependency cannot be UnityEngine.Collider.
                continue;
            }

            if (parameters.Length == 0)
                return true;

            if (parameters.Length == 1)
            {
                Type paramType = parameters[0].ParameterType;
                if (colliderType == null || paramType.IsAssignableFrom(colliderType))
                    return true;
            }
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
