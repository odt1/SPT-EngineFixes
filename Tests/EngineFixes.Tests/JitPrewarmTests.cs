using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
    // 2. KeyText & TypeKey grammar + P0-2 suffix-depth DoS & boundary checks
    // =========================================================================

    internal static void TestKeyTextAndTypeKeyGrammar()
    {
        var sb = new StringBuilder();
        JitKeyText.AppendEscaped(sb, "My Mod%A;1<2>");
        string escaped = sb.ToString();
        Assert(escaped == "My%20Mod%25A%3B1%3C2%3E", $"Unexpected escape: {escaped}");
        Assert(JitKeyText.TryUnescape(escaped, 0, escaped.Length, out string unescaped) && unescaped == "My Mod%A;1<2>", "Unescape roundtrip failed");

        // Pure safe ASCII fast path + non-ASCII UTF-8 round-trip + lowercase %xx acceptance
        sb.Clear();
        JitKeyText.AppendEscaped(sb, "Assembly-CSharp_01.dll");
        Assert(sb.ToString() == "Assembly-CSharp_01.dll", "Pure safe ASCII must pass through verbatim");

        sb.Clear();
        JitKeyText.AppendEscaped(sb, "日本語 Mod");
        string utf8Esc = sb.ToString();
        Assert(JitKeyText.TryUnescape(utf8Esc, 0, utf8Esc.Length, out string utf8Round) && utf8Round == "日本語 Mod", "UTF-8 round-trip failed");
        Assert(JitKeyText.TryUnescape("A%2aB", 0, 5, out string lowerHex) && lowerHex == "A*B", "Lowercase %2a must unescape");

        // Overflow-safe bounds checks (P2-10)
        Assert(!JitKeyText.TryUnescape("abc", int.MaxValue, 1, out _), "Overflow start+length in TryUnescape must fail");
        Assert(!JitKeyText.TryParseMvid(new string('a', 32), int.MaxValue, 32, out _), "Overflow in TryParseMvid must fail");
        Assert(!JitKeyText.TryParseToken("06000001", int.MaxValue, 8, out _), "Overflow in TryParseToken must fail");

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
        Assert(JitKeyText.TryParseToken("060000AB", 0, 8, out int upTok) && upTok == 0x060000AB, "Uppercase hex token parse mismatch");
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

        // P0-2: exact suffix-depth boundary (16 pass, 17 fail), DoS, and illegal CLR suffix combinations
        string baseDef = intKey.ToString();
        Assert(JitTypeKey.TryParse(baseDef + new string('*', JitTypeKey.MaxSuffixDepth), out _), "MaxSuffixDepth (16) must pass");
        Assert(!JitTypeKey.TryParse(baseDef + new string('*', JitTypeKey.MaxSuffixDepth + 1), out _), "MaxSuffixDepth+1 (17) must fail");
        Assert(!JitTypeKey.TryParse(baseDef + new string('*', 200), out _), "200 trailing '*' suffixes must be rejected");
        var sbArr = new StringBuilder(baseDef);
        for (int i = 0; i < 40; i++) sbArr.Append("[]");
        Assert(!JitTypeKey.TryParse(sbArr.ToString(), out _), "40 trailing '[]' suffixes must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "&&", out _), "Double ByRef '&&' must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "&*", out _), "Pointer to ByRef '&*' must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "&[]", out _), "Array of ByRef '&[]' must be rejected");
        Assert(!JitTypeKey.TryParse(baseDef + "[0]", out _), "Rank 0 array must be rejected");
        Assert(JitTypeKey.TryParse(baseDef + "[32]", out _), "Rank 32 array must pass");
        Assert(!JitTypeKey.TryParse(baseDef + "[33]", out _), "Rank 33 array must be rejected");

        // Exact generic nesting boundary: 64 passes, 65 fails
        string rawDefInner = baseDef.Substring(1, baseDef.Length - 2);
        string BuildNested(int depth)
        {
            var nested = new StringBuilder();
            for (int i = 0; i < depth; i++) nested.Append('(').Append(rawDefInner).Append('<');
            nested.Append(baseDef);
            for (int i = 0; i < depth; i++) nested.Append(">)");
            return nested.ToString();
        }
        Assert(JitTypeKey.TryParse(BuildNested(JitTypeKey.MaxGenericDepth), out _), "MaxGenericDepth (64) must pass");
        Assert(!JitTypeKey.TryParse(BuildNested(JitTypeKey.MaxGenericDepth + 1), out _), "MaxGenericDepth+1 (65) must fail");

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
    // 3. MethodKey grammar & ReferencesAnyAssembly
    // =========================================================================

    internal static void TestMethodKeyGrammar()
    {
        Guid mvid = Guid.Parse("cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7");
        var t1 = JitTypeKey.Definition("mscorlib", mvid, 0x02000010);
        var t2 = JitTypeKey.Definition("Assembly-CSharp", mvid, 0x02000020);
        var tExcl = JitTypeKey.Definition("FuckThisJIT", mvid, 0x02000030);

        var plain = new JitMethodKey("Assembly-CSharp", mvid, 0x06000042);
        var withBoth = new JitMethodKey("Assembly-CSharp", mvid, 0x06000043, new[] { t1 }, new[] { t2, JitTypeKey.SzArray(t1) });
        var withExclArg = new JitMethodKey("mscorlib", mvid, 0x06000044, new[] { JitTypeKey.SzArray(tExcl) });

        Assert(JitMethodKey.TryParse(plain.ToString(), out JitMethodKey? p1) && plain.Equals(p1), "Plain MethodKey roundtrip");
        Assert(JitMethodKey.TryParse(withBoth.ToString(), out JitMethodKey? p2) && withBoth.Equals(p2), "Generic MethodKey roundtrip");

        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "FuckThisJIT", "ODT-EngineFixes" };
        Assert(!withBoth.ReferencesAnyAssembly(excluded), "Non-excluded key must not match excluded set");
        Assert(withExclArg.ReferencesAnyAssembly(excluded), "Generic-arg excluded assembly must match ReferencesAnyAssembly");

        Assert(!JitMethodKey.TryParse(null, out _), "Null MethodKey must fail");
        Assert(!JitMethodKey.TryParse("", out _), "Empty MethodKey must fail");
        Assert(!JitMethodKey.TryParse("Asm;short;06000001", out _), "Short MVID must fail");
        Assert(!JitMethodKey.TryParse(plain.ToString() + "trailing", out _), "Trailing garbage must fail");
        Assert(!JitMethodKey.TryParse(plain.ToString() + "!", out _), "Dangling '!' must fail");
        Assert(!JitMethodKey.TryParse(plain.ToString() + "<>", out _), "Empty type args must fail");
    }

    // =========================================================================
    // 4. ReflectionKeys round-trips, P0-1 byte[]/Location, P0-1 .cctor guard, P1-1 excluded generic args
    // =========================================================================

    private sealed class BeforeFieldInitFixture
    {
        public static readonly int Value = 42;
        public int Add(int x) => x + Value;
    }

    private static bool _explicitCctorRan;
    private static bool _genericExplicitCctorRan;

    private sealed class ExplicitCctorFixture
    {
        static ExplicitCctorFixture()
        {
            _explicitCctorRan = true;
        }

        public static int Ping() => 1;
    }

    private sealed class GenericExplicitCctorFixture<T>
    {
        static GenericExplicitCctorFixture()
        {
            _genericExplicitCctorRan = true;
        }

        public static int Touch(T _) => 1;
    }

    private abstract class AbstractFixture
    {
        public abstract int Compute();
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
        int gen = 0;
        var keys = new JitReflectionKeys(excludedAssemblies: new[] { "ExcludedMod" }, assemblyLoadGeneration: () => gen);

        // P0-1 (.cctor): Explicit non-BeforeFieldInit static constructors (plain + closed generic) rejected WITHOUT running .cctor
        _explicitCctorRan = false;
        _genericExplicitCctorRan = false;
        MethodInfo ping = typeof(ExplicitCctorFixture).GetMethod(nameof(ExplicitCctorFixture.Ping))!;
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(ping), "Method on explicit non-BeforeFieldInit type must be skipped");
        Assert(!_explicitCctorRan, "IsCompilableForPrewarm must NOT invoke the type's .cctor");

        MethodInfo genTouch = typeof(GenericExplicitCctorFixture<int>).GetMethod(nameof(GenericExplicitCctorFixture<int>.Touch))!;
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(genTouch), "Method on closed generic explicit non-BeforeFieldInit type must be skipped");
        Assert(!_genericExplicitCctorRan, "IsCompilableForPrewarm must NOT invoke generic type's .cctor");

        ConstructorInfo bfiCctor = typeof(BeforeFieldInitFixture).TypeInitializer!;
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(bfiCctor), "Static constructor itself must always be skipped");

        Assert(!JitReflectionKeys.IsCompilableForPrewarm(typeof(AbstractFixture).GetMethod(nameof(AbstractFixture.Compute))!), "Abstract method must be skipped");
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(typeof(Action).GetMethod("Invoke")!), "Delegate Runtime Invoke must be skipped");
        Assert(!JitReflectionKeys.IsCompilableForPrewarm(typeof(JitPrewarmTests).GetMethod(nameof(EngineFixesJitRecordSize), BindingFlags.Static | BindingFlags.NonPublic)!), "P/Invoke method must be skipped");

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

#if HAS_MONOMOD
        // P0-1 (BepInEx Preloader Assembly.Load(byte[])): empty-Location non-dynamic assembly MUST be keyable & resolvable!
        {
            byte[] peBytes;
            using (var cecilAsm = Mono.Cecil.AssemblyDefinition.CreateAssembly(
                new Mono.Cecil.AssemblyNameDefinition("EfPreloaderMemProbe", new Version(1, 0, 0, 0)),
                "EfPreloaderMemProbe.dll",
                Mono.Cecil.ModuleKind.Dll))
            {
                var objRef = cecilAsm.MainModule.TypeSystem.Object;
                var voidRef = cecilAsm.MainModule.TypeSystem.Void;
                var typeDef = new Mono.Cecil.TypeDefinition("ProbeNs", "ProbeType",
                    Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, objRef);
                var methodDef = new Mono.Cecil.MethodDefinition("Ping",
                    Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, voidRef);
                methodDef.Body.GetILProcessor().Emit(Mono.Cecil.Cil.OpCodes.Ret);
                typeDef.Methods.Add(methodDef);
                cecilAsm.MainModule.Types.Add(typeDef);
                using var ms = new MemoryStream();
                cecilAsm.Write(ms);
                peBytes = ms.ToArray();
            }

            Assembly memAsm = Assembly.Load(peBytes);
            gen++; // simulate AppDomain.AssemblyLoad notification
            Assert(string.IsNullOrEmpty(memAsm.Location), "Byte-array loaded assembly must have empty Location");
            MethodInfo memPing = memAsm.GetType("ProbeNs.ProbeType")!.GetMethod("Ping")!;
            JitMethodKey memKey = keys.KeyOf(memPing);
            Assert(keys.Resolve(memKey, out MethodBase? memResolved, out string? memDetail) == JitResolveStatus.Resolved
                && memResolved != null && memResolved.MethodHandle.Value == memPing.MethodHandle.Value,
                $"Empty-Location Assembly.Load(byte[]) must round-trip cleanly (detail={memDetail})");

            // Ephemeral DMDASM.* byte[] assembly MUST still be rejected
            byte[] dmdBytes;
            using (var cecilDmd = Mono.Cecil.AssemblyDefinition.CreateAssembly(
                new Mono.Cecil.AssemblyNameDefinition("DMDASM.12345678.Cecil", new Version(1, 0, 0, 0)),
                "DMDASM.12345678.Cecil.dll",
                Mono.Cecil.ModuleKind.Dll))
            {
                var objRef = cecilDmd.MainModule.TypeSystem.Object;
                var voidRef = cecilDmd.MainModule.TypeSystem.Void;
                var typeDef = new Mono.Cecil.TypeDefinition("DmdNs", "DmdType",
                    Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, objRef);
                var methodDef = new Mono.Cecil.MethodDefinition("Run",
                    Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, voidRef);
                methodDef.Body.GetILProcessor().Emit(Mono.Cecil.Cil.OpCodes.Ret);
                typeDef.Methods.Add(methodDef);
                cecilDmd.MainModule.Types.Add(typeDef);
                using var ms = new MemoryStream();
                cecilDmd.Write(ms);
                dmdBytes = ms.ToArray();
            }
            Assembly dmdAsm = Assembly.Load(dmdBytes);
            gen++;
            AssertThrows<NotSupportedException>(() => keys.KeyOf(dmdAsm.GetType("DmdNs.DmdType")!.GetMethod("Run")!),
                "Ephemeral DMDASM.* assembly must be rejected");
        }
#endif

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

        // P1-1: Excluded assembly rejected in declaring position, generic argument position, AND Resolve()!
        string selfAsmName = typeof(JitPrewarmTests).Assembly.GetName().Name!;
        var selfExcluded = new JitReflectionKeys(excludedAssemblies: new[] { selfAsmName });
        AssertThrows<NotSupportedException>(() => selfExcluded.KeyOf(bfiMethod), "Excluded declaring assembly must be rejected");
        AssertThrows<NotSupportedException>(() => selfExcluded.KeyOf(typeof(BeforeFieldInitFixture)), "Excluded type must be rejected");
        MethodInfo listAddExcluded = typeof(List<BeforeFieldInitFixture>).GetMethod("Add")!;
        AssertThrows<NotSupportedException>(() => selfExcluded.KeyOf(listAddExcluded), "Generic arg from excluded assembly must be rejected");

        JitMethodKey validListKey = keys.KeyOf(listAddExcluded);
        Assert(selfExcluded.Resolve(validListKey, out _, out _) == JitResolveStatus.Unresolvable,
            "Resolve() must return Unresolvable (not AssemblyUnavailable) for keys referencing excluded assemblies");

        // P2-3: Corrupted key omitting generic arguments must NOT resolve as open generic
        var openKey = new JitMethodKey(
            typeof(List<>).Assembly.GetName().Name!,
            typeof(List<>).Module.ModuleVersionId,
            typeof(List<>).GetMethod("Add")!.MetadataToken);
        Assert(keys.Resolve(openKey, out _, out _) == JitResolveStatus.Unresolvable, "Omitted generic args must return Unresolvable");

        // Unknown assembly -> AssemblyUnavailable; bad MVID -> MvidMismatch (memoized cleanly); constraint violation -> Unresolvable
        var missingAsm = new JitMethodKey("NonExistent.Assembly.For.Test", Guid.NewGuid(), 0x06000001);
        Assert(keys.Resolve(missingAsm, out _, out _) == JitResolveStatus.AssemblyUnavailable, "Unknown assembly must return AssemblyUnavailable");
        Assert(keys.Resolve(missingAsm, out _, out _) == JitResolveStatus.AssemblyUnavailable, "Repeated unknown assembly must stay AssemblyUnavailable");

        var wrongMvid = new JitMethodKey(selfAsmName, Guid.NewGuid(), bfiMethod.MetadataToken);
        Assert(keys.Resolve(wrongMvid, out _, out _) == JitResolveStatus.MvidMismatch, "Mismatched MVID must return MvidMismatch");
        Assert(keys.Resolve(wrongMvid, out _, out _) == JitResolveStatus.MvidMismatch, "Memoized MvidMismatch must persist across calls");

        // Constraint violation: Nullable<string>
        Guid corlibMvid = typeof(int).Module.ModuleVersionId;
        string corlibName = typeof(int).Assembly.GetName().Name!;
        var badNullable = JitTypeKey.Definition(corlibName, corlibMvid, typeof(Nullable<>).MetadataToken,
            new[] { JitTypeKey.Definition(corlibName, corlibMvid, typeof(string).MetadataToken) });
        Assert(keys.Resolve(badNullable, out _, out _) == JitResolveStatus.Unresolvable, "Constraint violation must return Unresolvable");
    }

    // =========================================================================
    // 5. MethodStore semantics, canonical dedup (P2-1), long.MaxValue (P2-5), excluded generic args (P1-1)
    // =========================================================================

    internal static void TestMethodStoreSemantics()
    {
        Guid mvid = Guid.Parse("8ce0bd04-a7a0-4b4b-9395-538239d3fdd8");
        string kA = new JitMethodKey("AsmA", mvid, 0x060000AB).ToString();
        string kB = new JitMethodKey("AsmB", mvid, 0x06000002).ToString();
        string kC = new JitMethodKey("FuckThisJIT", mvid, 0x06000003).ToString();
        string kD = new JitMethodKey("mscorlib", mvid, 0x06000004,
            new[] { JitTypeKey.SzArray(JitTypeKey.Definition("FuckThisJIT", mvid, 0x0200000D)) }).ToString();

        var store = new JitMethodStore();
        Assert(store.Add(kA, 1), "First add kA tier 1");
        Assert(!store.Add(kA, 1), "Duplicate kA tier 1 no-op");
        Assert(store.Add(kB, 0), "First add kB tier 0");
        Assert(store.Add(kC, 0), "First add kC tier 0");
        Assert(store.Add(kD, 1), "First add kD (mscorlib<FuckThisJIT[]>) tier 1");

        // Quarantine kA, then promote kA to tier 0: quarantine must stay true
        Assert(store.TryGet(kA, out JitMethodEntry? entryA) && entryA != null, "TryGet kA");
        Assert(store.Quarantine(entryA!), "Quarantine kA");
        Assert(store.Add(kA, 0), "Promote kA 1 -> 0");
        Assert(entryA!.Tier == 0 && entryA.Quarantined, "Tier 0 promotion must preserve quarantine");
        Assert(!store.Add(kA, 1), "Must never demote 0 -> 1");

        // Stale/detached entry Quarantine & Evict must be no-ops
        Assert(store.TryGet(kB, out JitMethodEntry? entryB) && entryB != null, "TryGet kB");
        store.MarkClean();
        Assert(store.Evict(entryB!), "Evict kB");
        store.MarkClean();
        Assert(!store.Quarantine(entryB!), "Quarantining evicted entry must return false");
        Assert(!store.Evict(entryB!), "Double evict must return false");
        Assert(!store.Dirty, "No-op Quarantine/Evict must not flip Dirty");
        Assert(store.Add(kB, 0), "Re-add kB");

        // Prewarm order excludes quarantined and orders tier 0 before tier 1
        JitMethodEntry[] order = store.BuildPrewarmOrder(out int qCount);
        Assert(qCount == 1 && order.Length == 3 && order[0].Key == kC && order[1].Key == kB && order[2].Key == kD, "Prewarm order mismatch");

        // P1-1: RemoveExcludedAssemblies must strip BOTH declaring-level (kC) AND generic-arg (kD)!
        int stripped = store.RemoveExcludedAssemblies(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "FuckThisJIT" });
        Assert(stripped == 2 && store.Count == 2 && !store.TryGet(kC, out _) && !store.TryGet(kD, out _),
            $"RemoveExcludedAssemblies must strip both declaring and generic-arg references (stripped={stripped})");

        // MarkCleanIfUnchanged must NOT clear Dirty when ChangeVersion advanced
        long snapVer = store.ChangeVersion;
        store.Add(kC, 1);
        store.MarkCleanIfUnchanged(snapVer);
        Assert(store.Dirty, "MarkCleanIfUnchanged must stay dirty when ChangeVersion advanced");
        store.MarkCleanIfUnchanged(store.ChangeVersion);
        Assert(!store.Dirty, "MarkCleanIfUnchanged must clear Dirty when version matches");

        // P2-1: Non-canonical keys (uppercase MVID & token 060000AB, %41='A', [02] rank) canonicalize and merge cleanly
        string arrKey = new JitMethodKey("AsmA", mvid, 0x060000AB,
            new[] { JitTypeKey.MultiArray(JitTypeKey.Definition("AsmA", mvid, 0x02000001), 2) }).ToString();
        string nonCanonical =
            "#ftj-methods\t1\n" +
            "#key\ttier\tsequence\tquarantined\n" +
            "%41smA;8CE0BD04A7A04B4B9395538239D3FDD8;060000AB<(%41smA;8CE0BD04A7A04B4B9395538239D3FDD8;02000001)[02]>\t1\t5\t0\n" +
            arrKey + "\t0\t9\t1\n" +
            "malformed_line_only_one_col\n";
        JitMethodStore read = JitMethodStore.Read(new StringReader(nonCanonical), out int malformed);
        Assert(malformed == 1, $"Expected 1 malformed line, got {malformed}");
        Assert(read.Count == 1 && read.Dirty, "Canonical merge should yield 1 dirty entry");
        Assert(read.TryGet(arrKey, out JitMethodEntry? merged) && merged != null, "Merged entry must be keyed canonically");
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
    // 6. Store file atomic persistence, off-thread sort, & JitAsyncStoreSaver (P1-7, P1-8, P1-9)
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

            // Async saver coalescing, off-thread sort parity, & FlushAndStop
            var saver = new JitAsyncStoreSaver();
            for (int i = 2; i <= 10; i++)
            {
                empty.Add(new JitMethodKey("Asm1", mvid, 0x06000000 + i), i % 2);
                JitMethodEntrySnapshot[] snap = empty.SnapshotForSave(out long ver);
                saver.Enqueue(cachePath, snap, ver);
            }
            Assert(saver.WaitForIdle(5000), "WaitForIdle must return true");
            Assert(saver.TryConsumeCompleted(out long savedVer, out Exception? err) && err == null && savedVer == empty.ChangeVersion,
                $"Async saver failed: err={err?.Message}, savedVer={savedVer}, expected={empty.ChangeVersion}");
            empty.MarkCleanIfUnchanged(savedVer);
            Assert(!empty.Dirty, "MarkCleanIfUnchanged must clear Dirty when version matches");
            Assert(Directory.GetFiles(tempDir, "*.tmp*").Length == 0, "No leftover temp files after async save");

            // Verify off-thread sorted file matches synchronous Write() byte-for-byte
            var expectedWriter = new StringWriter();
            empty.Write(expectedWriter);
            string diskText = File.ReadAllText(cachePath, new UTF8Encoding(false));
            Assert(diskText == expectedWriter.ToString(), "Off-thread sorted SaveSnapshot output must match Write() byte-for-byte");

            // P1-7: FlushAndStop persists final snapshot and blocks later enqueues
            empty.Add(new JitMethodKey("Asm1", mvid, 0x06000011), 0);
            JitMethodEntrySnapshot[] finalSnap = empty.SnapshotForSave(out long finalVer);
            Assert(saver.FlushAndStop(cachePath, finalSnap, finalVer, 5000), "FlushAndStop must return true");
            empty.Add(new JitMethodKey("Asm1", mvid, 0x06000012), 0);
            saver.Enqueue(cachePath, empty.SnapshotForSave(out long postStopVer), postStopVer); // must be ignored after stop
            Assert(saver.WaitForIdle(1000), "Post-stop saver must stay idle");
            JitMethodStore reloaded = JitMethodStoreFile.Load(cachePath, out int m1);
            Assert(m1 == 0 && reloaded.Count == 11, $"Expected 11 entries after FlushAndStop, got {reloaded.Count} (malformed={m1})");

            // P1-7: Concurrent SaveSnapshot calls use unique temp files without colliding
            Task tA = Task.Run(() => JitMethodStoreFile.SaveSnapshot(cachePath, reloaded.SnapshotForSave(out _)));
            Task tB = Task.Run(() => JitMethodStoreFile.SaveSnapshot(cachePath, reloaded.SnapshotForSave(out _)));
            Task.WaitAll(tA, tB);
            Assert(Directory.GetFiles(tempDir, "*.tmp*").Length == 0, "No leftover temp files after concurrent saves");

            // P1-8: Fail-then-succeed in WorkerLoop must clear stale _lastError before TryConsumeCompleted
            int calls = 0;
            using var enteredCall1 = new ManualResetEventSlim(false);
            using var gate = new ManualResetEventSlim(false);
            var flakySaver = new JitAsyncStoreSaver((_, _) =>
            {
                int c = Interlocked.Increment(ref calls);
                if (c == 1)
                {
                    enteredCall1.Set();
                    gate.Wait(2000);
                    throw new IOException("transient failure");
                }
            });
            flakySaver.Enqueue(cachePath, Array.Empty<JitMethodEntrySnapshot>(), 1);
            Assert(enteredCall1.Wait(2000), "Worker must enter call 1 before queuing call 2");
            flakySaver.Enqueue(cachePath, Array.Empty<JitMethodEntrySnapshot>(), 2);
            gate.Set();
            Assert(flakySaver.WaitForIdle(5000), "Flaky saver must become idle");
            Assert(flakySaver.TryConsumeCompleted(out long flakyVer, out Exception? flakyErr), "Expected completion result");
            Assert(flakyVer == 2 && flakyErr == null, $"Subsequent success must clear stale error (ver={flakyVer}, err={flakyErr?.Message})");

            // P1-7: WaitForIdle returns false on timeout while writer is blocked, then true once unblocked
            using var slowGate = new ManualResetEventSlim(false);
            var slowSaver = new JitAsyncStoreSaver((_, _) => slowGate.Wait(5000));
            slowSaver.Enqueue(cachePath, Array.Empty<JitMethodEntrySnapshot>(), 1);
            Assert(!slowSaver.WaitForIdle(25), "WaitForIdle must return false when worker exceeds timeout");
            slowGate.Set();
            Assert(slowSaver.WaitForIdle(5000), "WaitForIdle must return true once worker finishes");

            // BOM-prefixed + CRLF input file loads cleanly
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
    // 7. TimeSlice bounds & overflow protection (P2-6, P2-8)
    // =========================================================================

    internal static void TestTimeSliceBounds()
    {
        Assert(JitTimeSlice.Start(0d).IsExpired(), "0 ms slice must start expired");
        Assert(JitTimeSlice.Start(-5d).IsExpired(), "Negative slice must start expired");
        Assert(JitTimeSlice.Start(double.NaN).IsExpired(), "NaN slice must start expired");
        Assert(JitTimeSlice.Start(double.PositiveInfinity).IsExpired(), "+Inf slice must start expired");
        Assert(!JitTimeSlice.Start(double.MaxValue).IsExpired(), "double.MaxValue slice must clamp cleanly without overflow");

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

        // Overflow saturation near long.MaxValue AND negative startTicks (P2-8)
        JitTimeSlice sat = JitTimeSlice.FromTicks(long.MaxValue - 10L, 1000L);
        Assert(!sat.IsExpired(long.MaxValue - 5L) && sat.IsExpired(long.MaxValue), "FromTicks positive overflow must saturate");

        JitTimeSlice negStart = JitTimeSlice.FromTicks(-100L, 50L);
        Assert(!negStart.IsExpired(-51L) && negStart.IsExpired(-50L) && negStart.IsExpired(0L),
            "FromTicks with negative startTicks must not overflow deadline to long.MaxValue");
    }
}
