using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using EngineFixes.Core;

internal static class TypeByNameCacheTests
{
    public sealed class OuterProbeType
    {
        public sealed class NestedProbeType { }
    }

    public sealed class GenericProbeType<T> { }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERT FAILED: " + message);
    }

    internal static void TestResolutionSemanticsAndCache()
    {
        var missed = new ConcurrentBag<string>();
        using var cache = new TypeByNameCacheCore(onFirstMiss: name => missed.Add(name));

        // 1. Direct Type.GetType assembly-qualified & array names hit without indexing static assemblies.
        Type? direct = cache.Resolve(typeof(OuterProbeType).AssemblyQualifiedName!);
        Check(direct == typeof(OuterProbeType), "assembly-qualified name resolves via Type.GetType");
        Check(cache.Resolve("System.Int32[]") == typeof(int[]), "array type name resolves");

        // 2. FullName, nested '+', and generic '`1' resolve via O(1) Assembly.GetType without scanning GetTypes().
        Check(cache.Resolve(typeof(OuterProbeType).FullName!) == typeof(OuterProbeType), "FullName resolves");
        Check(cache.Resolve(typeof(OuterProbeType.NestedProbeType).FullName!) == typeof(OuterProbeType.NestedProbeType), "nested FullName resolves");
        Check(cache.Resolve(typeof(GenericProbeType<>).FullName!) == typeof(GenericProbeType<>), "generic definition FullName resolves");
        Check(cache.IndexedStaticAssemblyCount == 0, "O(1) Assembly.GetType probes must not index static assemblies");

        // 3. Short-name fallback works and builds static index lazily.
        Check(cache.Resolve(nameof(OuterProbeType.NestedProbeType)) == typeof(OuterProbeType.NestedProbeType), "short name fallback resolves nested type");
        Check(cache.IndexedStaticAssemblyCount > 0, "short name fallback lazily indexes static assemblies");

        // 4. Repeated misses log onFirstMiss strictly once per generation.
        const string missingName = "EngineFixes.DoesNotExist.MissingProbeType";
        for (int i = 0; i < 100; i++)
            Check(cache.Resolve(missingName) == null, "missing type returns null");

        int missLogs = 0;
        foreach (string s in missed)
        {
            if (s == missingName)
                missLogs++;
        }
        Check(missLogs == 1, $"repeated misses must log exactly once per generation (got {missLogs})");

        // 5. Invalidate bumps generation, clears result cache, preserves already-built static assembly indices.
        int genBefore = cache.Generation;
        int indexedBefore = cache.IndexedStaticAssemblyCount;
        cache.Invalidate();
        Check(cache.Generation == genBefore + 1, "Invalidate advances generation");
        Check(cache.IndexedStaticAssemblyCount == indexedBefore, "static assembly indices survive generation bump");
        Check(cache.Resolve(missingName) == null, "miss after Invalidate returns null");

        int missLogsAfter = 0;
        foreach (string s in missed)
        {
            if (s == missingName)
                missLogsAfter++;
        }
        Check(missLogsAfter == 2, $"miss in a new generation logs once again (got {missLogsAfter})");

        // 6. Empty/null returns null without logging a miss.
        Check(cache.Resolve(string.Empty) == null, "empty string returns null");
    }

    internal static void TestDynamicAssemblyVisibilityAndConcurrency()
    {
        var asmName = new AssemblyName("EngineFixes_DynTest_" + Guid.NewGuid().ToString("N"));
        AssemblyBuilder dynAsm = AssemblyBuilder.DefineDynamicAssembly(asmName, AssemblyBuilderAccess.Run);
        ModuleBuilder mod = dynAsm.DefineDynamicModule("Main");

        using var cache = new TypeByNameCacheCore();

        // Query BEFORE emitting the dynamic type -> negative cached at current generation.
        const string dynFullName = "EngineFixes.DynTest.EmittedLateType";
        Check(cache.Resolve(dynFullName) == null, "dynamic type absent before CreateType");
        Check(cache.Resolve("EmittedLateType") == null, "dynamic short name absent before CreateType");

        int genBefore = cache.Generation;
        TypeBuilder tb = mod.DefineType(dynFullName, TypeAttributes.Public | TypeAttributes.Class);
        Type created = tb.CreateType()!;

        // Generation did NOT change (AssemblyLoad does not fire on CreateType), yet dynamic probe must find it!
        Check(cache.Generation == genBefore, "CreateType does not fire AssemblyLoad");
        Check(cache.Resolve(dynFullName) == created, "negative cache must discover newly emitted dynamic type by FullName");
        Check(cache.Resolve("EmittedLateType") == created, "negative cache must discover newly emitted dynamic type by short Name");

        // Concurrent resolve + invalidation stress test.
        string[] queries =
        {
            typeof(OuterProbeType).FullName!,
            typeof(OuterProbeType.NestedProbeType).FullName!,
            nameof(OuterProbeType),
            dynFullName,
            "EngineFixes.Concurrent.Missing1",
            "EngineFixes.Concurrent.Missing2",
        };

        var errors = new ConcurrentQueue<Exception>();
        Task[] workers = new Task[4];
        for (int w = 0; w < workers.Length; w++)
        {
            int workerId = w;
            workers[w] = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 400; i++)
                    {
                        if (workerId == 0 && (i % 50) == 0)
                            cache.Invalidate();

                        string q = queries[(i + workerId) % queries.Length];
                        Type? res = cache.Resolve(q);
                        if (q == typeof(OuterProbeType).FullName && res != typeof(OuterProbeType))
                            throw new Exception("Mismatch on OuterProbeType");
                        if (q == dynFullName && res != created)
                            throw new Exception("Mismatch on dynamic type");
                        if (q.StartsWith("EngineFixes.Concurrent.Missing", StringComparison.Ordinal) && res != null)
                            throw new Exception("False positive on missing type");
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            });
        }

        Check(Task.WaitAll(workers, 15_000), "concurrent stress tasks finished in time");
        Check(errors.IsEmpty, "concurrent stress threw: " + (errors.TryPeek(out Exception? e) ? e.ToString() : "none"));
    }
}
