using System;
using System.Reflection;

namespace EngineFixes.Systems;

/// <summary>
/// Pure C# reflection classifier that identifies third-party Unity MonoBehaviour types declaring
/// Unity PhysX trigger callbacks (OnTriggerEnter / OnTriggerStay / OnTriggerExit).
/// Compiled into both EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
///
/// Why we check declared MonoBehaviour trigger messages instead of IPhysicsTrigger assignability:
/// - Third-party subclasses of audited vanilla EFT TriggerWithId (such as WTT-ClientCommonLib's
///   SalvageItemTrigger and ZoneFlareTrigger) inherit TriggerWithId's vanilla OnTriggerEnter/Exit,
///   which only matches GameWorld.PlayersColliders (never HitCollider layer 16) and is driven by
///   TriggerColliderSearcher's matrix-independent OverlapBoxAsync.
/// - Third-party MonoBehaviours implementing IPhysicsTrigger explicitly
///   (void IPhysicsTrigger.OnTriggerEnter) have explicit interface metadata names and are never
///   dispatched by Unity PhysX; only OverlapBoxAsync invokes them.
/// - Third-party MonoBehaviours declaring OnTriggerEnter/Stay/Exit directly (standalone listeners,
///   implicit IPhysicsTrigger implementations, TriggerWithId subclasses shadowing/adding OnTrigger*,
///   or abstract MonoBehaviour base classes) ARE invoked by Unity PhysX and are caught cleanly.
/// </summary>
internal static class PhysicsTriggerPolicy
{
    private const BindingFlags DeclaredInstanceFlags =
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    /// <summary>
    /// Scans <paramref name="types"/> from a third-party assembly and returns the first type that
    /// declares a Unity-dispatchable OnTriggerEnter, OnTriggerStay, or OnTriggerExit callback on a
    /// <paramref name="monoBehaviourBaseType"/> subclass (including abstract base classes).
    /// </summary>
    public static Type? FindDeclaredTriggerListener(
        Type?[]? types,
        Type monoBehaviourBaseType,
        Type? colliderType)
    {
        if (types == null || monoBehaviourBaseType == null)
            return null;

        for (int i = 0; i < types.Length; i++)
        {
            Type? t = types[i];
            if (DeclaresUnityTriggerCallback(t, monoBehaviourBaseType, colliderType))
                return t;
        }

        return null;
    }

    /// <summary>
    /// Returns true iff <paramref name="type"/> is a non-interface subclass of
    /// <paramref name="monoBehaviourBaseType"/> (abstract or concrete) that directly declares a
    /// non-abstract, non-generic instance method named OnTriggerEnter, OnTriggerStay, or
    /// OnTriggerExit with Unity's dispatchable signature: 0 parameters or 1 parameter assignable
    /// from <paramref name="colliderType"/>.
    /// </summary>
    public static bool DeclaresUnityTriggerCallback(
        Type? type,
        Type monoBehaviourBaseType,
        Type? colliderType)
    {
        if (type == null || type.IsInterface || type == monoBehaviourBaseType)
            return false;

        try
        {
            if (!monoBehaviourBaseType.IsAssignableFrom(type))
                return false;

            // Walk all declared instance methods rather than GetMethod(name) so overloaded methods
            // (e.g. OnTriggerEnter(int) + OnTriggerEnter(Collider)) never throw AmbiguousMatchException.
            MethodInfo[] methods = type.GetMethods(DeclaredInstanceFlags);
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
        }
        catch
        {
            return false;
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
