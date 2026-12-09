using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace EngineFixes.Core.JitPrewarm;

internal enum JitResolveStatus
{
    Resolved = 0,
    AssemblyUnavailable = 1,
    MvidMismatch = 2,
    Unresolvable = 3,
}

/// <summary>
/// Converts runtime methods and types to stable <see cref="JitMethodKey"/>/<see cref="JitTypeKey"/> values and back.
/// Single-threaded (owns small lookup caches). Hardened against ephemeral in-memory assemblies, side-by-side duplicate
/// assembly names, throwing third-party <c>AssemblyResolve</c> handlers, open generics, and non-<c>BeforeFieldInit</c>
/// static constructors.
/// </summary>
internal sealed class JitReflectionKeys
{
    private readonly Dictionary<Assembly, string> _assemblyNames = new();
    private readonly Dictionary<Module, Guid> _moduleIds = new();
    private readonly Dictionary<string, List<Assembly>> _loaded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unavailable = new(StringComparer.Ordinal);
    private readonly HashSet<string> _excludedAssemblies;
    private readonly bool _allowEmptyLocation;
    private int _knownAssemblyCount = -1;

    internal JitReflectionKeys(IEnumerable<string>? excludedAssemblies = null, bool allowEmptyLocation = false)
    {
        _excludedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (excludedAssemblies != null)
        {
            foreach (string name in excludedAssemblies)
            {
                if (!string.IsNullOrEmpty(name))
                    _excludedAssemblies.Add(name);
            }
        }
        _allowEmptyLocation = allowEmptyLocation;
    }

    /// <summary>
    /// True when <paramref name="method"/> is safe to compile in the menu via <c>RuntimeMethodHandle.GetFunctionPointer()</c>.
    /// Explicitly skips <c>.cctor</c> methods and declaring types with an explicit non-<c>BeforeFieldInit</c> static constructor,
    /// because Mono's <c>mono_jit_compile_method_with_opt</c> unconditionally invokes <c>mono_runtime_class_init_full</c> and
    /// permanently latches <c>vtable-&gt;init_failed</c> if a raid-only <c>.cctor</c> throws.
    /// </summary>
    internal static bool IsCompilableForPrewarm(MethodBase? method)
    {
        if (method == null || method is DynamicMethod)
            return false;

        Type? declaring = method.DeclaringType;
        if (declaring == null)
            return false;

        // Static constructors run at most once in the process lifetime; never run them prematurely.
        // Note: MethodBase.IsConstructor is false for .cctor in .NET/Mono; check ConstructorInfo + TypeConstructorName.
        if (method.IsStatic && (method is ConstructorInfo || (method.IsSpecialName && method.Name == ConstructorInfo.TypeConstructorName)))
            return false;

        // Explicit non-BeforeFieldInit static constructors (e.g. Audio2DPlayer, UBHelper, FastRndom,
        // SAIN.PersonalityDictionary) rely on lazy first-use semantics; checking TypeInitializer is
        // pure metadata reflection and never invokes the .cctor.
        if (declaring.TypeInitializer != null && (declaring.Attributes & TypeAttributes.BeforeFieldInit) == 0)
            return false;

        if (method.IsAbstract
            || method.ContainsGenericParameters
            || (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
            return false;

        MethodImplAttributes impl = method.GetMethodImplementationFlags();
        return (impl & MethodImplAttributes.InternalCall) == 0
            && (impl & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL;
    }

    /// <summary>Builds a stable key for a closed, disk-backed method.</summary>
    /// <exception cref="NotSupportedException">The method has no stable build-independent identity.</exception>
    internal JitMethodKey KeyOf(MethodBase method)
    {
        if (method == null)
            throw new ArgumentNullException(nameof(method));
        if (method is DynamicMethod)
            throw new NotSupportedException("The method is a dynamic method.");

        int token;
        try
        {
            token = method.MetadataToken;
        }
        catch (InvalidOperationException ex)
        {
            throw new NotSupportedException("The method has no metadata token.", ex);
        }

        if (token == 0)
            throw new NotSupportedException("The method has no metadata token.");

        Module module;
        try
        {
            module = method.Module;
        }
        catch (Exception ex) when (ex is NotImplementedException or InvalidOperationException)
        {
            throw new NotSupportedException("The method has no runtime module.", ex);
        }

        Assembly assembly = module.Assembly;
        ValidateKeyableAssembly(assembly, module);

        string assemblyName = AssemblyNameOf(assembly);
        if (string.IsNullOrEmpty(assemblyName))
            throw new NotSupportedException("The method's assembly has no simple name.");
        if (_excludedAssemblies.Contains(assemblyName))
            throw new NotSupportedException("The method belongs to an excluded assembly.");

        Type? declaring = method.DeclaringType;
        if (declaring != null && declaring.ContainsGenericParameters)
            throw new NotSupportedException("The declaring type contains open generic parameters.");
        if (method.ContainsGenericParameters)
            throw new NotSupportedException("The method contains open generic parameters.");

        JitTypeKey[]? typeArguments = declaring != null && declaring.IsGenericType
            ? KeysOf(declaring.GetGenericArguments())
            : null;
        JitTypeKey[]? methodArguments = method.IsGenericMethod
            ? KeysOf(method.GetGenericArguments())
            : null;

        return new JitMethodKey(assemblyName, ModuleIdOf(module), token, typeArguments, methodArguments);
    }

    /// <summary>Builds a stable key for a closed, disk-backed type.</summary>
    /// <exception cref="NotSupportedException">The type is open, dynamic, secondary-module, or ephemeral.</exception>
    internal JitTypeKey KeyOf(Type type)
    {
        if (type == null)
            throw new ArgumentNullException(nameof(type));

        if (type.IsByRef)
            return JitTypeKey.ByRef(KeyOf(type.GetElementType()!));

        if (type.IsPointer)
            return JitTypeKey.Pointer(KeyOf(type.GetElementType()!));

        if (type.IsArray)
        {
            Type element = type.GetElementType()!;
            JitTypeKey elementKey = KeyOf(element);
            int rank = type.GetArrayRank();
            return rank == 1 && type == element.MakeArrayType()
                ? JitTypeKey.SzArray(elementKey)
                : JitTypeKey.MultiArray(elementKey, rank);
        }

        if (type.ContainsGenericParameters)
            throw new NotSupportedException("The type contains a generic parameter.");

        // Never erase System.__Canon to typeof(object): on EFT's Unity Mono System.__Canon does not exist
        // (Mono uses synthetic generic parameters rejected above), and blind typeof(object) substitution
        // violates generic constraints (where T : Base/Interface) on CoreCLR.
        if (string.Equals(type.FullName, "System.__Canon", StringComparison.Ordinal))
            throw new NotSupportedException("Shared canonical placeholder type cannot be keyed safely.");

        Type definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        int token;
        try
        {
            token = definition.MetadataToken;
        }
        catch (InvalidOperationException ex)
        {
            throw new NotSupportedException("The type has no metadata token.", ex);
        }
        if (token == 0)
            throw new NotSupportedException("The type has no metadata token.");

        Module module = definition.Module;
        Assembly assembly = module.Assembly;
        ValidateKeyableAssembly(assembly, module);

        string assemblyName = AssemblyNameOf(assembly);
        if (string.IsNullOrEmpty(assemblyName))
            throw new NotSupportedException("The type's assembly has no simple name.");

        JitTypeKey[]? arguments = type.IsGenericType ? KeysOf(type.GetGenericArguments()) : null;
        return JitTypeKey.Definition(assemblyName, ModuleIdOf(module), token, arguments);
    }

    /// <summary>
    /// Resolves a method key back to a closed <see cref="MethodBase"/>. Never throws for missing assemblies,
    /// MVID mismatches, constraint failures, or third-party <c>AssemblyResolve</c> errors.
    /// </summary>
    internal JitResolveStatus Resolve(JitMethodKey key, out MethodBase? method, out string? detail)
    {
        method = null;
        detail = null;
        if (key == null)
        {
            detail = "null method key";
            return JitResolveStatus.Unresolvable;
        }

        JitResolveStatus status = FindModule(key.AssemblyName, key.Mvid, out Module? module, out detail);
        if (status != JitResolveStatus.Resolved || module == null)
            return status;

        status = ResolveAll(key.TypeArguments, out Type[]? typeArguments, out detail);
        if (status != JitResolveStatus.Resolved)
            return status;

        status = ResolveAll(key.MethodArguments, out Type[]? methodArguments, out detail);
        if (status != JitResolveStatus.Resolved)
            return status;

        try
        {
            method = MaterialiseMethod(module, key.Token, typeArguments, methodArguments);
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return JitResolveStatus.Unresolvable;
        }

        if (method == null)
        {
            detail = "metadata token did not resolve to a method";
            return JitResolveStatus.Unresolvable;
        }

        // Reject keys that omitted generic arguments and resolved to an open generic definition.
        Type? declaring = method.DeclaringType;
        if ((declaring != null && declaring.ContainsGenericParameters) || method.ContainsGenericParameters)
        {
            method = null;
            detail = "resolved method still contains open generic parameters";
            return JitResolveStatus.Unresolvable;
        }

        return JitResolveStatus.Resolved;
    }

    internal JitResolveStatus Resolve(JitTypeKey key, out Type? type, out string? detail)
    {
        type = null;
        detail = null;
        if (key == null)
        {
            detail = "null type key";
            return JitResolveStatus.Unresolvable;
        }

        if (key.Kind != JitTypeKeyKind.Definition)
        {
            // Iterative suffix unwind matching bounded MaxSuffixDepth.
            var wrappers = new Stack<JitTypeKey>(4);
            JitTypeKey root = key;
            while (root.Kind != JitTypeKeyKind.Definition)
            {
                wrappers.Push(root);
                root = root.Element!;
            }

            JitResolveStatus rootStatus = ResolveDefinition(root, out Type? current, out detail);
            if (rootStatus != JitResolveStatus.Resolved || current == null)
                return rootStatus;

            try
            {
                while (wrappers.Count > 0)
                {
                    JitTypeKey w = wrappers.Pop();
                    current = w.Kind switch
                    {
                        JitTypeKeyKind.SzArray => current.MakeArrayType(),
                        JitTypeKeyKind.Array => current.MakeArrayType(w.Rank),
                        JitTypeKeyKind.ByRef => current.MakeByRefType(),
                        _ => current.MakePointerType(),
                    };
                }
            }
            catch (Exception ex)
            {
                detail = ex.GetType().Name + ": " + ex.Message;
                return JitResolveStatus.Unresolvable;
            }

            type = current;
            return JitResolveStatus.Resolved;
        }

        return ResolveDefinition(key, out type, out detail);
    }

    private JitResolveStatus ResolveDefinition(JitTypeKey key, out Type? type, out string? detail)
    {
        type = null;
        JitResolveStatus moduleStatus = FindModule(key.AssemblyName, key.Mvid, out Module? module, out detail);
        if (moduleStatus != JitResolveStatus.Resolved || module == null)
            return moduleStatus;

        JitResolveStatus argStatus = ResolveAll(key.Arguments, out Type[]? arguments, out detail);
        if (argStatus != JitResolveStatus.Resolved)
            return argStatus;

        try
        {
            Type? definition = module.ResolveType(key.Token);
            if (definition == null)
            {
                detail = "metadata token did not resolve to a type";
                return JitResolveStatus.Unresolvable;
            }

            Type resolved = arguments == null ? definition : definition.MakeGenericType(arguments);
            if (resolved.ContainsGenericParameters)
            {
                detail = "resolved type still contains open generic parameters";
                return JitResolveStatus.Unresolvable;
            }

            type = resolved;
            return JitResolveStatus.Resolved;
        }
        catch (Exception ex)
        {
            detail = ex.GetType().Name + ": " + ex.Message;
            return JitResolveStatus.Unresolvable;
        }
    }

    private static MethodBase? MaterialiseMethod(Module module, int token, Type[]? typeArguments, Type[]? methodArguments)
    {
        MethodBase? method = module.ResolveMethod(token);
        if (method == null)
            return null;

        if (typeArguments != null)
        {
            Type? declaring = method.DeclaringType;
            if (declaring == null)
                return null;

            Type closed = declaring.MakeGenericType(typeArguments);
            method = MethodBase.GetMethodFromHandle(method.MethodHandle, closed.TypeHandle);
            if (method == null)
                return null;
        }

        if (methodArguments != null)
        {
            if (method is not MethodInfo info)
                return null;
            method = info.MakeGenericMethod(methodArguments);
        }

        return method;
    }

    private void ValidateKeyableAssembly(Assembly assembly, Module module)
    {
        if (assembly.IsDynamic)
            throw new NotSupportedException("The member belongs to a dynamic assembly.");

        if (module != assembly.ManifestModule)
            throw new NotSupportedException("The member belongs to a secondary module.");

        if (!_allowEmptyLocation)
        {
            string? location;
            try
            {
                location = assembly.Location;
            }
            catch (NotSupportedException ex)
            {
                throw new NotSupportedException("The assembly has no disk location.", ex);
            }

            if (string.IsNullOrEmpty(location))
                throw new NotSupportedException("The member belongs to an in-memory assembly with no disk location.");
        }
    }

    private JitTypeKey[] KeysOf(Type[] types)
    {
        var keys = new JitTypeKey[types.Length];
        for (int i = 0; i < types.Length; i++)
            keys[i] = KeyOf(types[i]);
        return keys;
    }

    private JitResolveStatus ResolveAll(IReadOnlyList<JitTypeKey> keys, out Type[]? types, out string? detail)
    {
        types = null;
        detail = null;
        if (keys.Count == 0)
            return JitResolveStatus.Resolved;

        var resolved = new Type[keys.Count];
        for (int i = 0; i < keys.Count; i++)
        {
            JitResolveStatus status = Resolve(keys[i], out Type? item, out detail);
            if (status != JitResolveStatus.Resolved || item == null)
                return status;
            resolved[i] = item;
        }

        types = resolved;
        return JitResolveStatus.Resolved;
    }

    private string AssemblyNameOf(Assembly assembly)
    {
        if (!_assemblyNames.TryGetValue(assembly, out string? name))
        {
            name = assembly.GetName().Name ?? string.Empty;
            _assemblyNames.Add(assembly, name);
        }

        return name;
    }

    private Guid ModuleIdOf(Module module)
    {
        if (!_moduleIds.TryGetValue(module, out Guid id))
        {
            id = module.ModuleVersionId;
            _moduleIds.Add(module, id);
        }

        return id;
    }

    private JitResolveStatus FindModule(string assemblyName, Guid mvid, out Module? module, out string? detail)
    {
        module = null;
        detail = null;
        List<Assembly>? candidates = FindAssemblies(assemblyName);
        if (candidates == null)
        {
            detail = "assembly '" + assemblyName + "' is not loaded and cannot be loaded";
            return JitResolveStatus.AssemblyUnavailable;
        }

        if (TryMatchMvid(candidates, mvid, out module))
            return JitResolveStatus.Resolved;

        // Re-check loaded assemblies once in case a side-by-side copy of the same simple name was loaded after caching.
        RefreshLoaded();
        if (_loaded.TryGetValue(assemblyName, out List<Assembly>? refreshed)
            && TryMatchMvid(refreshed, mvid, out module))
            return JitResolveStatus.Resolved;

        detail = "assembly '" + assemblyName + "' has a different module version id";
        return JitResolveStatus.MvidMismatch;
    }

    private bool TryMatchMvid(List<Assembly> candidates, Guid mvid, out Module? module)
    {
        for (int i = 0; i < candidates.Count; i++)
        {
            Module candidate = candidates[i].ManifestModule;
            if (ModuleIdOf(candidate) == mvid)
            {
                module = candidate;
                return true;
            }
        }

        module = null;
        return false;
    }

    private List<Assembly>? FindAssemblies(string name)
    {
        if (_loaded.TryGetValue(name, out List<Assembly>? list))
            return list;

        RefreshLoaded();
        if (_loaded.TryGetValue(name, out list))
            return list;

        if (_unavailable.Contains(name))
            return null;

        try
        {
            Assembly.Load(new AssemblyName { Name = name });
        }
        catch (Exception)
        {
            _unavailable.Add(name);
            return null;
        }

        RefreshLoaded(force: true);
        if (_loaded.TryGetValue(name, out list))
            return list;

        _unavailable.Add(name);
        return null;
    }

    private void RefreshLoaded(bool force = false)
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        if (!force && assemblies.Length == _knownAssemblyCount)
            return;

        _knownAssemblyCount = assemblies.Length;
        _loaded.Clear();
        for (int i = 0; i < assemblies.Length; i++)
        {
            Assembly assembly = assemblies[i];
            if (assembly.IsDynamic)
                continue;

            string name = AssemblyNameOf(assembly);
            if (string.IsNullOrEmpty(name))
                continue;

            if (!_loaded.TryGetValue(name, out List<Assembly>? list))
            {
                list = new List<Assembly>(1);
                _loaded.Add(name, list);
            }

            list.Add(assembly);
        }
    }
}
