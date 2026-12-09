using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using EngineFixes.Core.JitPrewarm;

namespace EngineFixes.Tests;

internal static class JitPrewarmTests
{
    private const string NativeDll = "EngineFixesNative.dll";

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesJitRecordSize();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesJitSelfTestQueue();

    private static void Assert(bool cond, string msg)
    {
        if (!cond)
            throw new Exception(msg);
    }

    private static void AssertThrows<TEx>(Action action, string msg) where TEx : Exception
    {
        try
        {
            action();
        }
        catch (TEx)
        {
            return;
        }
        throw new Exception($"{msg} (expected {typeof(TEx).Name})");
    }

    // =========================================================================
    // 1. Native C11 ABI layout & queue self-test
    // =========================================================================

    internal static void TestNativeAbiAndQueue()
    {
        int managedSize = Marshal.SizeOf<JitRecord>();
        Assert(managedSize == 16, $"Expected JitRecord size 16, got {managedSize}");
        Assert(Marshal.OffsetOf<JitRecord>(nameof(JitRecord.Method)) == IntPtr.Zero, "JitRecord.Method offset != 0");
        Assert(Marshal.OffsetOf<JitRecord>(nameof(JitRecord.Flags)) == (IntPtr)8, "JitRecord.Flags offset != 8");
        Assert(Marshal.OffsetOf<JitRecord>(nameof(JitRecord.Reserved)) == (IntPtr)12, "JitRecord.Reserved offset != 12");

        Assert(new JitRecord { Flags = 0 }.Tier == 1, "flags=0 must be tier 1");
        Assert(new JitRecord { Flags = JitRecord.FlagMainThread }.Tier == 1, "main-only must be tier 1");
        Assert(new JitRecord { Flags = JitRecord.FlagInRaid }.Tier == 1, "raid-only must be tier 1");
        Assert(new JitRecord { Flags = JitRecord.Tier0Mask }.Tier == 0, "main+raid must be tier 0");

        int nativeSize = EngineFixesJitRecordSize();
        Assert(nativeSize == managedSize, $"Native EfJitRecord size ({nativeSize}) != managed ({managedSize})");
        Assert(EngineFixesJitSelfTestQueue() == 1, "Native EngineFixesJitSelfTestQueue failed");
    }

    // =========================================================================
    // 2. KeyText & TypeKey grammar + P0-2 suffix-depth DoS protection
    // =========================================================================

    internal static void TestKeyTextAndTypeKeyGrammar()
    {
        var sb = new StringBuilder();
        JitKeyText.AppendEscaped(sb, "My Mod%A;1<2>");
        string escaped = sb.ToString();
        Assert(escaped == "My%20Mod%25A%3B1%3C2%3E", $"Unexpected escape: {escaped}");
        Assert(JitKeyText.TryUnescape(escaped, 0, escaped.Length, out string unescaped) && unescaped == "My Mod%A;1<2>", "Unescape roundtrip failed");

        // Invalid escape & invalid UTF-8 bytes
        Assert(!JitKeyText.TryUnescape("%", 0, 1, out _), "Trailing % must fail");
        Assert(!JitKeyText.TryUnescape("%A", 0, 2, out _), "Short %A must fail");
        Assert(!JitKeyText.TryUnescape("%ZZ", 0, 3, out _), "Non-hex %ZZ must fail");
        Assert(!JitKeyText.TryUnescape("%FF", 0, 3, out _), "Invalid UTF-8 %FF must fail");
        Assert(!JitKeyText.TryUnescape("%C0%AF", 0, 6, out _), "Overlong UTF-8 %C0%AF must fail");
        Assert(!JitKeyText.TryUnescape("%ED%A0%80", 0, 9, out _), "Surrogate UTF-8 must fail");

        // High-bit tokens
        sb.Clear();
        JitKeyText.AppendToken(sb, unchecked((int)0x80000001u));
        Assert(sb.ToString() == "80000001", "High-bit token format mismatch");
        Assert(JitKeyText.TryParseToken("80000001", 0, 8, out int hiTok) && unchecked((uint)hiTok) == 0x80000001u, "High-bit token parse mismatch");
        Assert(!JitKeyText.TryParseToken("00000000", 0, 8, out _), "Zero token must fail");
        Assert(!JitKeyText.TryParseToken("0x060001", 0, 8, out _), "0x prefix must fail");

        Guid mvid = Guid.Parse("8ce0bd04-a7a0-4b4b-9395-538239d3fdd8");
        var intKey = JitTypeKey.Definition("mscorlib", mvid, 0x02000149);
        var arrSz = JitTypeKey.SzArray(intKey);
        var arrRank1 = JitTypeKey.MultiArray(intKey, 1);
        var arrRank2 = JitTypeKey.MultiArray(intKey, 2);
        var jagged = JitTypeKey.SzArray(arrRank2);
        var ptrRef = JitTypeKey.ByRef(JitTypeKey.Pointer(intKey));

        Assert(arrSz.ToString().EndsWith("[]", StringComparison.Ordinal), "SZ array suffix");
        Assert(arrRank1.ToString().EndsWith("[1]", StringComparison.Ordinal), "Rank-1 multi-array suffix");
        Assert(arrRank2.ToString().EndsWith("[2]", StringComparison.Ordinal), "Rank-2 multi-array suffix");
        Assert(arrSz.ToString() != arrRank1.ToString(), "SZ array and rank-1 array must differ");
        Assert(JitTypeKey.TryParse(jagged.ToString(), out JitTypeKey? parsedJagged) && jagged.Equals(parsedJagged), "Jagged roundtrip");
        Assert(JitTypeKey.TryParse(ptrRef.ToString(), out JitTypeKey? parsedPtrRef) && ptrRef.Equals(parsedPtrRef), "Ptr+ByRef roundtrip");

        // P0-2: unbounded suffix chain DoS and illegal CLR suffix combinations must fail cleanly
        string baseDef = intKey.ToString();
        string dosPtr = baseDef + new string('*', 200);
        Assert(!JitTypeKey.TryParse(dosPtr, out _), "200 trailing '*' suffixes must be rejected");
        string dosArr = baseDef + string.Concat(new string[40]).Replace("\0", "[]");
        var sbArr = new StringBuilder(baseDef);
        for (int i = 0; i < 40; i++) sbArr.Append("[]");
        Assert(!JitTypeKey.TryParse(sbArr.ToString(), out _), "40 trailing '[]' suffixes must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "&&", out _), "Double ByRef '&&' must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "&*", out _), "Pointer to ByRef '&*' must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "&[]", out _), "Array of ByRef '&[]' must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "[0]", out _), "Rank 0 array must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "[33]", out _), "Rank 33 array must be rejected");

        // Deep generic nesting > MaxGenericDepth rejected
        string rawDefInner = baseDef.Substring(1, baseDef.Length - 2);
        var sbDeep = new StringBuilder();
        for (int i = 0; i < 70; i++) sbDeep.Append('(').Append(rawDefInner).Append('<');
        sbDeep.Append(baseDef);
        for (int i = 0; i < 70; i++) sbDeep.Append(">)");
        Assert(!JitTypeKey.TryParse(sbDeep.ToString(), out _), "70-level generic nesting must be rejected");

        // Wire compatibility with #ftj-methods v1: array suffix sits outside (...) inside generic args
        string ftjV1ArrayArg = $"mscorlib;{mvid:N};060022dd<({rawDefInner})[]>";
        Assert(JitMethodKey.TryParse(ftjV1ArrayArg, out JitMethodKey? v1Parsed) && v1Parsed != null
            && v1Parsed.ToString() == ftjV1ArrayArg, "FTJ v1 array-in-generic wire format must round-trip identically");

        // Defensive copy of caller array
        var argArr = new[] { intKey };
        var genKey = JitTypeKey.Definition("mscorlib", mvid, 0x02000100, argArr);
        argArr[0] = arrSz;
        Assert(genKey.Arguments[0].Equals(intKey), "TypeKey must defensively copy arguments array");
    }

    // =========================================================================
    // 3. MethodKey grammar
    // =========================================================================

    internal static void TestMethodKeyGrammar()
    {
        Guid mvid = Guid.Parse("cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7");
        var t1 = JitTypeKey.Definition("mscorlib", mvid, 0x02000010);
        var t2 = JitTypeKey.Definition("Assembly-CSharp", mvid, 0x02000020);

        var plain = new JitMethodKey("Assembly-CSharp", mvid, 0x06000042);
        var withBoth = new JitMethodKey("Assembly-CSharp", mvid, 0x06000043, new[] { t1 }, new[] { t2, JitTypeKey.SzArray(t1) });

        Assert(JitMethodKey.TryParse(plain.ToString(), out JitMethodKey? p1) && plain.Equals(p1), "Plain MethodKey roundtrip");
        Assert(JitMethodKey.TryParse(withBoth.ToString(), out JitMethodKey? p2) && withBoth.Equals(p2), "Generic MethodKey roundtrip");

        Assert(!JitMethodKey.TryParse(null, out _), "Null MethodKey must fail");
        Assert(!JitMethodKey.TryParse("", out _), "Empty MethodKey must fail");
        Assert(!JitMethodKey.TryParse("Asm;short;06000001", out _), "Short MVID must fail");
        Assert(!JitMethodKey.TryParse(plain.ToString() + "trailing", out _), "Trailing garbage must fail");
        Assert(!JitMethodKey.TryParse(plain.ToString() + "!", out _), "Dangling '!' must fail");
        Assert(!JitMethodKey.TryParse(plain.ToString() + "<>", out _), "Empty type args must fail");
    }

    // =========================================================================
    // 4. ReflectionKeys round-trips, P0-1 .cctor guard, and hardening
    // =========================================================================

    private sealed class BeforeFieldInitFixture
    {
        public static readonly int Value = 42;
        public int Add(int x) => x + Value;
    }

    private static bool _explicitCctorRan;

    private sealed class ExplicitCctorFixture
    {
        static ExplicitCctorFixture()
        {
            _explicitCctorRan = true;
        }

        public static int Ping() => 1;
    }

    private sealed class GenericOuter<T> where T : IDisposable
    {
        public sealed class NestedPlain
        {
            public int Measure(T item, int[][,] jagged, int[,][] multi) => 0;
        }

        public U Convert<U>(T input, ref U output) where U : class => output;
    }

    private interface IExplicitContract
    {
        int Run();
    }

    private sealed class ExplicitImplFixture : IExplicitContract
    {
        int IExplicitContract.Run() => 7;
    }

    private sealed class DummyDisposable : IDisposable
    {
        public void Dispose() { }
    }

    internal static void TestReflectionKeysAndCctorSafety()
    {
        var keys = new JitReflectionKeys(excludedAssemblies: new[] { "ExcludedMod" });

        // P0-1: Explicit non-BeforeFieldInit static constructor must be rejected WITHOUT running .cctor!
        _explicitCctorRan = false;
        MethodInfo ping = typeof(ExplicitCctorFixture).GetMethod(nameof(ExplicitCctorFixture.Ping))!;
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(ping), "Method on explicit non-BeforeFieldInit type must be skipped");
        Assert(!_explicitCctorRan, "IsCompilableForPrewarm must NOT invoke the type's .cctor");

        ConstructorInfo bfiCctor = typeof(BeforeFieldInitFixture).TypeInitializer!;
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(bfiCctor), "Static constructor itself must always be skipped");

        MethodInfo bfiMethod = typeof(BeforeFieldInitFixture).GetMethod(nameof(BeforeFieldInitFixture.Add))!;
        Assert(JitReflectionKeys.IsCompilableForPrewarm(bfiMethod), "Normal method on BeforeFieldInit type must be compilable");

        // Round-trip: regular, generic type + nested plain + jagged/multi-dim arrays, generic method on constrained generic type, explicit interface impl
        MethodBase[] targets =
        {
            bfiMethod,
            typeof(List<int>).GetConstructor(Type.EmptyTypes)!,
            typeof(GenericOuter<DummyDisposable>.NestedPlain).GetMethod(nameof(GenericOuter<DummyDisposable>.NestedPlain.Measure))!,
            typeof(GenericOuter<DummyDisposable>).GetMethod(nameof(GenericOuter<DummyDisposable>.Convert))!.MakeGenericMethod(typeof(string)),
            typeof(ExplicitImplFixture).GetInterfaceMap(typeof(IExplicitContract)).TargetMethods[0],
        };

        for (int i = 0; i < targets.Length; i++)
        {
            MethodBase orig = targets[i];
            JitMethodKey mk = keys.KeyOf(orig);
            Assert(JitMethodKey.TryParse(mk.ToString(), out JitMethodKey? reparsed) && reparsed != null, $"Reparse failed for {orig}");
            JitResolveStatus st = keys.Resolve(reparsed!, out MethodBase? resolved, out string? detail);
            Assert(st == JitResolveStatus.Resolved && resolved != null, $"Resolve failed for {orig}: {st} ({detail})");
            Assert(resolved!.MethodHandle.Value == orig.MethodHandle.Value, $"MethodHandle mismatch for {orig}");
        }

        // DynamicMethod & open generic rejected
        var dm = new DynamicMethod("probe_dm", typeof(void), Type.EmptyTypes, typeof(JitPrewarmTests).Module);
        dm.GetILGenerator().Emit(OpCodes.Ret);
        AssertThrows<NotSupportedException>(() => keys.KeyOf(dm), "DynamicMethod must be rejected");
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(dm), "DynamicMethod is not compilable for prewarm");

        MethodInfo openGen = typeof(GenericOuter<>).GetMethod(nameof(GenericOuter<DummyDisposable>.Convert))!;
        AssertThrows<NotSupportedException>(() => keys.KeyOf(openGen), "Open generic method must be rejected");
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(openGen), "Open generic method is not compilable");

        // Dynamic AssemblyBuilder rejected for both MethodBase and Type
        AssemblyBuilder dynAsm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("EfTestDynAsm"), AssemblyBuilderAccess.Run);
        ModuleBuilder dynMod = dynAsm.DefineDynamicModule("Main");
        TypeBuilder tb = dynMod.DefineType("DynType", TypeAttributes.Public);
        MethodBuilder mb = tb.DefineMethod("Foo", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        mb.GetILGenerator().Emit(OpCodes.Ret);
        Type dynType = tb.CreateType()!;
        AssertThrows<NotSupportedException>(() => keys.KeyOf(dynType), "Dynamic assembly type must be rejected");
        AssertThrows<NotSupportedException>(() => keys.KeyOf(dynType.GetMethod("Foo")!), "Dynamic assembly method must be rejected");

        // Excluded assembly rejected
        string selfAsmName = typeof(JitPrewarmTests).Assembly.GetName().Name!;
        var selfExcluded = new JitReflectionKeys(excludedAssemblies: new[] { selfAsmName });
        AssertThrows<NotSupportedException>(() => selfExcluded.KeyOf(bfiMethod), "Excluded assembly must be rejected");

        // P2-3: Corrupted key omitting generic arguments must NOT resolve as open generic
        var openKey = new JitMethodKey(
            typeof(List<>).Assembly.GetName().Name!,
            typeof(List<>).Module.ModuleVersionId,
            typeof(List<>).GetMethod("Add")!.MetadataToken);
        Assert(keys.Resolve(openKey, out _, out _) == JitResolveStatus.Unresolvable, "Omitted generic args must return Unresolvable");

        // Unknown assembly -> AssemblyUnavailable; bad MVID -> MvidMismatch; constraint violation -> Unresolvable
        var missingAsm = new JitMethodKey("NonExistent.Assembly.For.Test", Guid.NewGuid(), 0x06000001);
        Assert(keys.Resolve(missingAsm, out _, out _) == JitResolveStatus.AssemblyUnavailable, "Unknown assembly must return AssemblyUnavailable");

        var wrongMvid = new JitMethodKey(selfAsmName, Guid.NewGuid(), bfiMethod.MetadataToken);
        Assert(keys.Resolve(wrongMvid, out _, out _) == JitResolveStatus.MvidMismatch, "Mismatched MVID must return MvidMismatch");

        // Constraint violation: Nullable<string>
        Guid corlibMvid = typeof(int).Module.ModuleVersionId;
        string corlibName = typeof(int).Assembly.GetName().Name!;
        var badNullable = JitTypeKey.Definition(corlibName, corlibMvid, typeof(Nullable<>).MetadataToken,
            new[] { JitTypeKey.Definition(corlibName, corlibMvid, typeof(string).MetadataToken) });
        Assert(keys.Resolve(badNullable, out _, out _) == JitResolveStatus.Unresolvable, "Constraint violation must return Unresolvable");
    }

    // =========================================================================
    // 5. MethodStore semantics, canonical dedup (P2-1), long.MaxValue (P2-5)
    // =========================================================================

    internal static void TestMethodStoreSemantics()
    {
        Guid mvid = Guid.Parse("8ce0bd04-a7a0-4b4b-9395-538239d3fdd8");
        string kA = new JitMethodKey("AsmA", mvid, 0x06000001).ToString();
        string kB = new JitMethodKey("AsmB", mvid, 0x06000002).ToString();
        string kC = new JitMethodKey("FuckThisJIT", mvid, 0x06000003).ToString();

        var store = new JitMethodStore();
        Assert(store.Add(kA, 1), "First add kA tier 1");
        Assert(!store.Add(kA, 1), "Duplicate kA tier 1 no-op");
        Assert(store.Add(kB, 0), "First add kB tier 0");
        Assert(store.Add(kC, 0), "First add kC tier 0");

        // Quarantine kA, then promote kA to tier 0: quarantine must stay true
        Assert(store.TryGet(kA, out JitMethodEntry? entryA) && entryA != null, "TryGet kA");
        Assert(store.Quarantine(entryA!), "Quarantine kA");
        Assert(store.Add(kA, 0), "Promote kA 1 -> 0");
        Assert(entryA!.Tier == 0 && entryA.Quarantined, "Tier 0 promotion must preserve quarantine");
        Assert(!store.Add(kA, 1), "Must never demote 0 -> 1");

        // Prewarm order excludes quarantined and orders tier 0 before tier 1
        JitMethodEntry[] order = store.BuildPrewarmOrder(out int qCount);
        Assert(qCount == 1 && order.Length == 2 && order[0].Key == kB && order[1].Key == kC, "Prewarm order mismatch");

        // RemoveExcludedAssemblies
        int stripped = store.RemoveExcludedAssemblies(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "FuckThisJIT" });
        Assert(stripped == 1 && store.Count == 2 && !store.TryGet(kC, out _), "RemoveExcludedAssemblies failed");

        // P2-1: Non-canonical keys (uppercase MVID/token, %41='A', [02]) canonicalize and merge cleanly
        string nonCanonical =
            "#ftj-methods\t1\n" +
            "#key\ttier\tsequence\tquarantined\n" +
            "%41smA;8CE0BD04A7A04B4B9395538239D3FDD8;06000001\t1\t5\t0\n" +
            "AsmA;8ce0bd04a7a04b4b9395538239d3fdd8;06000001\t0\t9\t1\n" +
            "malformed_line_only_one_col\n";
        JitMethodStore read = JitMethodStore.Read(new StringReader(nonCanonical), out int malformed);
        Assert(malformed == 1, $"Expected 1 malformed line, got {malformed}");
        Assert(read.Count == 1 && read.Dirty, "Canonical merge should yield 1 dirty entry");
        Assert(read.TryGet(kA, out JitMethodEntry? merged) && merged != null, "Merged entry must be keyed canonically");
        Assert(merged!.Tier == 0 && merged.Sequence == 5 && merged.Quarantined, "Merged tier/seq/quarantine mismatch");

        // P2-5: Sequence == long.MaxValue must renumber safely and not overflow to negative!
        string maxSeqText =
            "#ftj-methods\t1\n" +
            kA + "\t0\t" + long.MaxValue + "\t0\n";
        JitMethodStore maxStore = JitMethodStore.Read(new StringReader(maxSeqText), out int m2);
        Assert(m2 == 0 && maxStore.Dirty, "long.MaxValue sequence should trigger renumber");
        Assert(maxStore.Add(kB, 1), "Add after long.MaxValue must succeed");
        var sw = new StringWriter();
        maxStore.Write(sw);
        JitMethodStore roundTripped = JitMethodStore.Read(new StringReader(sw.ToString()), out int m3);
        Assert(m3 == 0 && roundTripped.Count == 2, "Round-trip after long.MaxValue renumber must have 0 malformed lines");

        // Unknown header/version throws InvalidDataException
        AssertThrows<InvalidDataException>(() => JitMethodStore.Read(new StringReader("#wrong\t1\n"), out _), "Wrong header must throw");
        AssertThrows<InvalidDataException>(() => JitMethodStore.Read(new StringReader("#ftj-methods\t99\n"), out _), "Future version must throw");
    }

    // =========================================================================
    // 6. Store file atomic persistence & JitAsyncStoreSaver
    // =========================================================================

    internal static void TestMethodStoreFileAndAsyncSaver()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "ef_jit_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string cachePath = Path.Combine(tempDir, "JitPrewarmMethods.tsv");
            JitMethodStore empty = JitMethodStoreFile.Load(cachePath, out int m0);
            Assert(empty.Count == 0 && m0 == 0, "Missing file must return empty store");

            Guid mvid = Guid.Parse("8ce0bd04-a7a0-4b4b-9395-538239d3fdd8");
            empty.Add(new JitMethodKey("Asm1", mvid, 0x06000001), 0);
            JitMethodStoreFile.Save(cachePath, empty);
            Assert(!empty.Dirty, "Save must clear Dirty");

            byte[] raw = File.ReadAllBytes(cachePath);
            Assert(!(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF), "Saved file must be BOM-free UTF-8");
            Assert(Directory.GetFiles(tempDir, "*.tmp*").Length == 0, "No leftover temp files after Save");

            // Async saver coalescing & replacement
            var saver = new JitAsyncStoreSaver();
            for (int i = 2; i <= 10; i++)
            {
                empty.Add(new JitMethodKey("Asm1", mvid, 0x06000000 + i), i % 2);
                JitMethodEntrySnapshot[] snap = empty.SnapshotForSave(out long ver);
                saver.Enqueue(cachePath, snap, ver);
            }
            saver.WaitForIdle(5000);
            Assert(saver.TryConsumeCompleted(out long savedVer, out Exception? err) && err == null && savedVer == empty.ChangeVersion,
                $"Async saver failed: err={err?.Message}, savedVer={savedVer}, expected={empty.ChangeVersion}");
            empty.MarkCleanIfUnchanged(savedVer);
            Assert(!empty.Dirty, "MarkCleanIfUnchanged must clear Dirty when version matches");
            Assert(Directory.GetFiles(tempDir, "*.tmp*").Length == 0, "No leftover temp files after async save");

            JitMethodStore reloaded = JitMethodStoreFile.Load(cachePath, out int m1);
            Assert(m1 == 0 && reloaded.Count == 10, $"Expected 10 entries on reload, got {reloaded.Count} (malformed={m1})");

            // BOM-prefixed input file loads cleanly
            string bomPath = Path.Combine(tempDir, "bom.tsv");
            File.WriteAllText(bomPath, "#ftj-methods\t1\r\n" + new JitMethodKey("Asm1", mvid, 0x06000099) + "\t1\t0\t0\r\n", new UTF8Encoding(true));
            JitMethodStore bomLoaded = JitMethodStoreFile.Load(bomPath, out int mBom);
            Assert(mBom == 0 && bomLoaded.Count == 1, "BOM + CRLF load failed");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    // =========================================================================
    // 7. TimeSlice bounds & overflow protection (P2-6)
    // =========================================================================

    internal static void TestTimeSliceBounds()
    {
        Assert(JitTimeSlice.Start(0d).IsExpired(), "0 ms slice must start expired");
        Assert(JitTimeSlice.Start(-5d).IsExpired(), "Negative slice must start expired");
        Assert(JitTimeSlice.Start(double.NaN).IsExpired(), "NaN slice must start expired");
        Assert(JitTimeSlice.Start(double.PositiveInfinity).IsExpired(), "+Inf slice must start expired");

        JitTimeSlice parent = JitTimeSlice.FromTicks(1000L, 100L);
        Assert(!parent.IsExpired(1099L) && parent.IsExpired(1100L), "Parent deadline mismatch");

        JitTimeSlice half = parent.Portion(0.5);
        Assert(!half.IsExpired(1049L) && half.IsExpired(1050L), "Half portion mismatch");

        JitTimeSlice over = parent.Portion(2.5);
        Assert(over.IsExpired(1100L) && !over.IsExpired(1099L), "Portion > 1 must clamp to parent deadline");

        JitTimeSlice neg = parent.Portion(-0.5);
        Assert(neg.IsExpired(1000L), "Negative portion must clamp to 0");

        JitTimeSlice nan = parent.Portion(double.NaN);
        Assert(nan.IsExpired(1000L), "NaN portion must clamp to 0");

        // Overflow saturation near long.MaxValue
        JitTimeSlice sat = JitTimeSlice.FromTicks(long.MaxValue - 10L, 1000L);
        Assert(!sat.IsExpired(long.MaxValue - 5L) && sat.IsExpired(long.MaxValue), "FromTicks overflow must saturate");
    }
}
