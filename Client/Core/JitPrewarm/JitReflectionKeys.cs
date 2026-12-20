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
/// Single-threaded (owns small lookup caches). Supports BepInEx preloader-patched assemblies loaded from byte arrays
/// (<c>Assembly-CSharp</c>, <c>UnityEngine.CoreModule</c>), rejects dynamic/ReflectionOnly/MonoMod-DMD/excluded
/// assemblies across both declaring and generic-argument positions, and protects non-<c>BeforeFieldInit</c> static
/// constructors from premature execution.
/// </summary>
internal sealed class JitReflectionKeys
{
    private readonly Dictionary<Assembly, string> _assemblyNames = new();
    private readonly Dictionary<Module, Guid> _moduleIds = new();
    private readonly Dictionary<string, List<Assembly>> _loaded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unavailable = new(StringComparer.Ordinal);
    private readonly HashSet<(string Name, Guid Mvid)> _mismatchedMvids = new();
    private readonly HashSet<string> _excludedAssemblies;
    private readonly Func<int>? _assemblyLoadGeneration;
    private int _knownAssemblyCount = -1;
    private int _knownGeneration = int.MinValue;

    internal JitReflectionKeys(IEnumerable<string>? excludedAssemblies = null, Func<int>? assemblyLoadGeneration = null)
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
        _assemblyLoadGeneration = assemblyLoadGeneration;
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
        if (declaring.TypeInitializer != null)
        {
            if ((declaring.Attributes & TypeAttributes.BeforeFieldInit) == 0)
                return false;

            // SPT and FIKA client modules can have compiler-generated BeforeFieldInit static field initializers
            // with heavy side effects (e.g. SPT.Custom.Patches.CustomAiPatch issuing synchronous backend HTTP
            // requests, or Fika.Core's NatDiscoverer starting a permanent 2s UPnP Timer / LZ4 AllocHGlobal).
            // Never trigger their .cctor prematurely during a Main Menu prewarm slice.
            string? asmFullName = declaring.Assembly.FullName;
            if (asmFullName != null
                && (asmFullName.StartsWith("spt-", StringComparison.OrdinalIgnoreCase)
                    || asmFullName.StartsWith("Fika.", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        if (method.IsAbstract
            || method.ContainsGenericParameters
            || (method.Attributes & MethodAttributes.PinvokeImpl) != 0)
            return false;

        MethodImplAttributes impl = method.GetMethodImplementationFlags();
        return (impl & MethodImplAttributes.InternalCall) == 0
            && (impl & MethodImplAttributes.ManagedMask) == MethodImplAttributes.Managed
            && (impl & MethodImplAttributes.CodeTypeMask) == MethodImplAttributes.IL;
    }

    /// <summary>Builds a stable key for a closed, non-dynamic method.</summary>
    /// <exception cref="NotSupportedException">The method has no stable build-independent identity.</exception>
    internal JitMethodKey KeyOf(MethodBase method)
    {
        if (method == null)
            throw new ArgumentNullException(nameof(method));
        if (method is DynamicMethod)
            throw new NotSupportedException("The method is a dynamic method.");

        Type? declaring = method.DeclaringType;
        if (declaring == null)
            throw new NotSupportedException("Global <Module> methods without a declaring type are not prewarmed.");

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
        string assemblyName = AssemblyNameOf(assembly);
        ValidateKeyableAssembly(assembly, module, assemblyName);

        if (declaring.ContainsGenericParameters)
            throw new NotSupportedException("The declaring type contains open generic parameters.");
        if (method.ContainsGenericParameters)
            throw new NotSupportedException("The method contains open generic parameters.");

        JitTypeKey[]? typeArguments = declaring.IsGenericType
            ? KeysOf(declaring.GetGenericArguments())
            : null;
        JitTypeKey[]? methodArguments = method.IsGenericMethod
            ? KeysOf(method.GetGenericArguments())
            : null;

        return new JitMethodKey(assemblyName, ModuleIdOf(module), token, typeArguments, methodArguments);
    }

    /// <summary>Builds a stable key for a closed, non-dynamic type.</summary>
    /// <exception cref="NotSupportedException">The type is open, dynamic, secondary-module, or belongs to an excluded assembly.</exception>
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
        string assemblyName = AssemblyNameOf(assembly);
        ValidateKeyableAssembly(assembly, module, assemblyName);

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

        Type? declaring = method.DeclaringType;
        if (declaring == null || declaring.ContainsGenericParameters || method.ContainsGenericParameters)
        {
            method = null;
            detail = "resolved method is global or contains open generic parameters";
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

    private void ValidateKeyableAssembly(Assembly assembly, Module module, string assemblyName)
    {
        if (assembly.IsDynamic)
            throw new NotSupportedException("The member belongs to a dynamic assembly.");

        if (assembly.ReflectionOnly)
            throw new NotSupportedException("The member belongs to a ReflectionOnly assembly.");

        if (module != assembly.ManifestModule)
            throw new NotSupportedException("The member belongs to a secondary module.");

        if (string.IsNullOrEmpty(assemblyName))
            throw new NotSupportedException("The member's assembly has no simple name.");

        // Note: do NOT reject string.IsNullOrEmpty(assembly.Location). BepInEx.Preloader loads
        // pre-patched Assembly-CSharp and UnityEngine.CoreModule via Assembly.Load(byte[]), leaving
        // RuntimeAssembly.Location == "" on EFT's Unity Mono. Filter only ephemeral MonoMod Cecil DMD
        // assemblies (which get a fresh random MVID every launch) and explicitly excluded assemblies.
        if (assemblyName.StartsWith("DMDASM.", StringComparison.Ordinal))
            throw new NotSupportedException("The member belongs to an ephemeral MonoMod DMD assembly.");

        if (_excludedAssemblies.Contains(assemblyName))
            throw new NotSupportedException("The member belongs to an excluded assembly.");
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

        // Excluded assemblies (e.g. ODT-EngineFixes, FuckThisJIT) are never resolved or loaded;
        // returning Unresolvable evicts any stray legacy entries referencing them cleanly.
        if (_excludedAssemblies.Contains(assemblyName))
        {
            detail = "assembly '" + assemblyName + "' is excluded from JIT prewarming";
            return JitResolveStatus.Unresolvable;
        }

        RefreshLoadedIfChanged();

        if (_mismatchedMvids.Contains((assemblyName, mvid)))
        {
            detail = "assembly '" + assemblyName + "' has a different module version id";
            return JitResolveStatus.MvidMismatch;
        }

        List<Assembly>? candidates = FindAssemblies(assemblyName);
        if (candidates == null)
        {
            detail = "assembly '" + assemblyName + "' is not loaded and cannot be loaded";
            return JitResolveStatus.AssemblyUnavailable;
        }

        if (TryMatchMvid(candidates, mvid, out module))
            return JitResolveStatus.Resolved;

        // Re-check loaded assemblies once when no generation callback is supplied (fallback for standalone tests).
        if (_assemblyLoadGeneration == null)
        {
            RefreshLoaded(force: false);
            if (_loaded.TryGetValue(assemblyName, out List<Assembly>? refreshed)
                && TryMatchMvid(refreshed, mvid, out module))
                return JitResolveStatus.Resolved;
        }

        _mismatchedMvids.Add((assemblyName, mvid));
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

        if (_assemblyLoadGeneration == null)
        {
            RefreshLoaded(force: false);
            if (_loaded.TryGetValue(name, out list))
                return list;
        }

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

    private void RefreshLoadedIfChanged()
    {
        if (_assemblyLoadGeneration != null)
        {
            int gen = _assemblyLoadGeneration();
            if (gen == _knownGeneration)
                return;
            _knownGeneration = gen;
            RefreshLoaded(force: true);
        }
        else if (_knownAssemblyCount < 0)
        {
            RefreshLoaded(force: true);
        }
    }

    private void RefreshLoaded(bool force)
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        if (!force && assemblies.Length == _knownAssemblyCount)
            return;

        _knownAssemblyCount = assemblies.Length;
        if (_assemblyLoadGeneration != null)
            _knownGeneration = _assemblyLoadGeneration();

        _loaded.Clear();
        _mismatchedMvids.Clear();
        _unavailable.Clear();

        for (int i = 0; i < assemblies.Length; i++)
        {
            Assembly assembly = assemblies[i];
            if (assembly.IsDynamic || assembly.ReflectionOnly)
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
