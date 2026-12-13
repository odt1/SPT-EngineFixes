using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace EngineFixes.Core;

/// <summary>
/// Thread-safe, <see cref="AppDomain.AssemblyLoad"/>-generation-invalidated lookup cache matching
/// HarmonyX's <c>AccessTools.TypeByName(string)</c> semantics without re-running
/// <c>Assembly.GetTypes()</c> across every loaded assembly on repeated calls or misses.
///
/// Lookup order mirrors vanilla HarmonyX 2.9.0.0:
///   1. <c>Type.GetType(name, throwOnError: false)</c>
///   2. First <c>FullName == name</c> across non-<c>Microsoft.VisualStudio*</c> loaded assemblies
///      in <see cref="AppDomain.GetAssemblies()"/> order (probed first via O(1) <c>Assembly.GetType</c>,
///      falling back to a lazy per-static-assembly index and live dynamic-assembly scan).
///   3. First <c>Name == name</c> across the same assemblies in the same order.
///
/// Static assemblies (<c>!assembly.IsDynamic</c>) have immutable type tables for the lifetime of the
/// AppDomain, so each static assembly is indexed at most once on demand. Dynamic assemblies are never
/// negatively cached so types emitted via <c>TypeBuilder.CreateType()</c> remain immediately visible.
/// </summary>
internal sealed class TypeByNameCacheCore : IDisposable
{
    private sealed class StaticAssemblyIndex
    {
        public readonly Dictionary<string, Type> ByFullName;
        public readonly Dictionary<string, Type> ByShortName;

        public StaticAssemblyIndex(Dictionary<string, Type> byFullName, Dictionary<string, Type> byShortName)
        {
            ByFullName = byFullName;
            ByShortName = byShortName;
        }
    }

    private sealed class GenerationSnapshot
    {
        public readonly int Generation;
        public readonly Assembly[] FilteredAssemblies;
        public readonly Assembly[] DynamicAssemblies;
        public readonly ConcurrentDictionary<string, Type?> Results = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, byte> LoggedMisses = new(StringComparer.Ordinal);

        public GenerationSnapshot(int generation, Assembly[] filteredAssemblies, Assembly[] dynamicAssemblies)
        {
            Generation = generation;
            FilteredAssemblies = filteredAssemblies;
            DynamicAssemblies = dynamicAssemblies;
        }
    }

    private readonly AppDomain? _domain;
    private readonly Func<Assembly[]> _getAssemblies;
    private readonly Func<string, Type?> _resolveDirect;
    private readonly Action<string>? _onFirstMiss;

    // Immutable per-static-assembly type indices (populated lazily only when O(1) Assembly.GetType misses).
    private readonly ConcurrentDictionary<Assembly, StaticAssemblyIndex> _staticIndices = new();

    private readonly object _snapshotLock = new();
    private volatile GenerationSnapshot? _snapshot;
    private int _generation;
    private int _disposed;

    public TypeByNameCacheCore(Action<string>? onFirstMiss = null)
        : this(
            AppDomain.CurrentDomain,
            static () => AppDomain.CurrentDomain.GetAssemblies(),
            static name => Type.GetType(name, throwOnError: false),
            onFirstMiss)
    {
    }

    internal TypeByNameCacheCore(
        AppDomain? domain,
        Func<Assembly[]> getAssemblies,
        Func<string, Type?> resolveDirect,
        Action<string>? onFirstMiss = null)
    {
        _domain = domain;
        _getAssemblies = getAssemblies ?? throw new ArgumentNullException(nameof(getAssemblies));
        _resolveDirect = resolveDirect ?? throw new ArgumentNullException(nameof(resolveDirect));
        _onFirstMiss = onFirstMiss;

        if (_domain != null)
            _domain.AssemblyLoad += OnAssemblyLoad;
    }

    public int Generation => Volatile.Read(ref _generation);

    public int IndexedStaticAssemblyCount => _staticIndices.Count;

    public void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        _snapshot = null;
    }

    public Type? Resolve(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;

        GenerationSnapshot snap = GetOrCreateSnapshot();

        if (snap.Results.TryGetValue(name, out Type? cached))
        {
            if (cached != null)
                return cached;

            // Negative cache hit: probe live dynamic assemblies so types created after the first miss
            // via TypeBuilder.CreateType() are still discovered without scanning static assemblies.
            Type? dynamicHit = ProbeDynamicAssemblies(snap.DynamicAssemblies, name);
            if (dynamicHit != null)
            {
                // Promote to positive result if still on the same generation.
                if (snap.Generation == Volatile.Read(ref _generation))
                    snap.Results[name] = dynamicHit;
                return dynamicHit;
            }

            return null;
        }

        // Cache miss: run exact vanilla HarmonyX resolution order.
        Type? resolved = ResolveUncached(snap, name);

        // Only cache if no new assembly loaded mid-resolution.
        if (snap.Generation == Volatile.Read(ref _generation))
            snap.Results[name] = resolved;

        if (resolved == null && _onFirstMiss != null && snap.LoggedMisses.TryAdd(name, 0))
        {
            try
            {
                _onFirstMiss(name);
            }
            catch
            {
                // Diagnostic logging must never break type resolution.
            }
        }

        return resolved;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_domain != null)
            _domain.AssemblyLoad -= OnAssemblyLoad;
        _snapshot = null;
        _staticIndices.Clear();
    }

    private void OnAssemblyLoad(object? sender, AssemblyLoadEventArgs args)
    {
        Invalidate();
    }

    private GenerationSnapshot GetOrCreateSnapshot()
    {
        int gen = Volatile.Read(ref _generation);
        GenerationSnapshot? snap = _snapshot;
        if (snap != null && snap.Generation == gen)
            return snap;

        lock (_snapshotLock)
        {
            gen = Volatile.Read(ref _generation);
            snap = _snapshot;
            if (snap != null && snap.Generation == gen)
                return snap;

            Assembly[] raw = _getAssemblies();
            var filtered = new List<Assembly>(raw.Length);
            var dynamicList = new List<Assembly>(8);

            for (int i = 0; i < raw.Length; i++)
            {
                Assembly a = raw[i];
                if (a == null)
                    continue;
                string? fullName;
                try
                {
                    fullName = a.FullName;
                }
                catch
                {
                    continue;
                }

                if (fullName != null && fullName.StartsWith("Microsoft.VisualStudio", StringComparison.Ordinal))
                    continue;

                filtered.Add(a);
                if (a.IsDynamic)
                    dynamicList.Add(a);
            }

            snap = new GenerationSnapshot(gen, filtered.ToArray(), dynamicList.ToArray());
            // Only publish if no AssemblyLoad raced while enumerating GetAssemblies().
            if (gen == Volatile.Read(ref _generation))
                _snapshot = snap;
            return snap;
        }
    }

    private Type? ResolveUncached(GenerationSnapshot snap, string name)
    {
        // Step 1: exact vanilla Type.GetType(name, throwOnError: false).
        Type? direct = null;
        try
        {
            direct = _resolveDirect(name);
        }
        catch
        {
            direct = null;
        }
        if (direct != null)
            return direct;

        Assembly[] assemblies = snap.FilteredAssemblies;

        // Step 2a: fast O(1) native Mono probe via Assembly.GetType(name, false) in exact GetAssemblies() order.
        // Handles 99%+ of FullName lookups (including nested '+' and generic '`N' names) without calling GetTypes().
        for (int i = 0; i < assemblies.Length; i++)
        {
            Type? candidate = TryAssemblyGetTypeExactFullName(assemblies[i], name);
            if (candidate != null)
                return candidate;
        }

        // Step 2b: full FullName pass via lazy per-static-assembly index + live dynamic scan
        // (covers edge-case obfuscated/special-char names where Assembly.GetType syntax differs from Type.FullName).
        for (int i = 0; i < assemblies.Length; i++)
        {
            Assembly a = assemblies[i];
            if (a.IsDynamic)
            {
                Type? dyn = FindInTypesByFullName(SafeGetTypes(a), name);
                if (dyn != null)
                    return dyn;
            }
            else
            {
                StaticAssemblyIndex idx = GetOrBuildStaticIndex(a);
                if (idx.ByFullName.TryGetValue(name, out Type? hit))
                    return hit;
            }
        }

        // Step 3: short-name (Type.Name) fallback across all assemblies in exact GetAssemblies() order.
        for (int i = 0; i < assemblies.Length; i++)
        {
            Assembly a = assemblies[i];
            if (a.IsDynamic)
            {
                Type? dyn = FindInTypesByShortName(SafeGetTypes(a), name);
                if (dyn != null)
                    return dyn;
            }
            else
            {
                StaticAssemblyIndex idx = GetOrBuildStaticIndex(a);
                if (idx.ByShortName.TryGetValue(name, out Type? hit))
                    return hit;
            }
        }

        return null;
    }

    private static Type? ProbeDynamicAssemblies(Assembly[] dynamicAssemblies, string name)
    {
        if (dynamicAssemblies.Length == 0)
            return null;

        // FullName pass across dynamic assemblies first (including SafeGetTypes fallback for CLR-syntax names like DMD<...>).
        for (int i = 0; i < dynamicAssemblies.Length; i++)
        {
            Assembly dynAsm = dynamicAssemblies[i];
            Type? t = TryAssemblyGetTypeExactFullName(dynAsm, name);
            if (t != null)
                return t;
        }

        if (name.IndexOf('.') >= 0 || name.IndexOf('+') >= 0)
        {
            for (int i = 0; i < dynamicAssemblies.Length; i++)
            {
                Type? t = FindInTypesByFullName(SafeGetTypes(dynamicAssemblies[i]), name);
                if (t != null)
                    return t;
            }
            return null;
        }

        // Short-name scan across dynamic assemblies when name has no '.' or '+'.
        for (int i = 0; i < dynamicAssemblies.Length; i++)
        {
            Type? t = FindInTypesByShortName(SafeGetTypes(dynamicAssemblies[i]), name);
            if (t != null)
                return t;
        }

        return null;
    }

    private StaticAssemblyIndex GetOrBuildStaticIndex(Assembly assembly)
    {
        if (_staticIndices.TryGetValue(assembly, out StaticAssemblyIndex? existing))
            return existing;

        Type[] types = SafeGetTypes(assembly);
        var byFull = new Dictionary<string, Type>(types.Length, StringComparer.Ordinal);
        var byShort = new Dictionary<string, Type>(types.Length, StringComparer.Ordinal);

        for (int i = 0; i < types.Length; i++)
        {
            Type? t = types[i];
            if (t == null)
                continue;

            string? full = t.FullName;
            if (!string.IsNullOrEmpty(full) && !byFull.ContainsKey(full!))
                byFull.Add(full!, t);

            string? shortName = t.Name;
            if (!string.IsNullOrEmpty(shortName) && !byShort.ContainsKey(shortName!))
                byShort.Add(shortName!, t);
        }

        var built = new StaticAssemblyIndex(byFull, byShort);
        return _staticIndices.GetOrAdd(assembly, built);
    }

    private static Type? TryAssemblyGetTypeExactFullName(Assembly assembly, string name)
    {
        try
        {
            Type? t = assembly.GetType(name, throwOnError: false);
            if (t != null && string.Equals(t.FullName, name, StringComparison.Ordinal))
                return t;
        }
        catch
        {
            // Malformed syntax or broken type metadata: treat as not found here.
        }
        return null;
    }

    private static Type[] SafeGetTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            Type?[]? raw = ex.Types;
            if (raw == null || raw.Length == 0)
                return Array.Empty<Type>();

            int count = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] != null)
                    count++;
            }
            if (count == 0)
                return Array.Empty<Type>();

            var filtered = new Type[count];
            int dst = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] != null)
                    filtered[dst++] = raw[i]!;
            }
            return filtered;
        }
        catch
        {
            return Array.Empty<Type>();
        }
    }

    private static Type? FindInTypesByFullName(Type[] types, string name)
    {
        for (int i = 0; i < types.Length; i++)
        {
            Type? t = types[i];
            if (t != null && string.Equals(t.FullName, name, StringComparison.Ordinal))
                return t;
        }
        return null;
    }

    private static Type? FindInTypesByShortName(Type[] types, string name)
    {
        for (int i = 0; i < types.Length; i++)
        {
            Type? t = types[i];
            if (t != null && string.Equals(t.Name, name, StringComparison.Ordinal))
                return t;
        }
        return null;
    }
}
