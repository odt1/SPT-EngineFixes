using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EngineFixes.Preloader;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Cecil = Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
#endif

namespace EngineFixes.Tests;

internal static class Program
{
    private const string NativeDll = "EngineFixesNative.dll";

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint EngineFixesCpuFeatures();

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong EngineFixesCalibrateTscPerUs();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePatchOp
    {
        public IntPtr Target;
        public IntPtr Bytes;
        public UIntPtr Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public uint PartitionIdAndPad;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
        public uint AlignmentPad;
    }

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int EngineFixesPatchBytesSafe(void* target, byte* bytes, UIntPtr len);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe int EngineFixesPatchBytesBatchSafe(NativePatchOp* ops, UIntPtr opCount);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void EngineFixesClassifyLodCells(
        int cellCount,
        float* centers,
        float* radii,
        float* planes,
        float eyeX, float eyeY, float eyeZ,
        float showMargin, float hideMargin, float hideShare, float keepDist,
        float* outNear,
        byte* outFlags);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void EngineFixesClassifyOpticCells(
        int cellCount,
        float* centers,
        float* radii,
        float* planes,
        float eyeX, float eyeY, float eyeZ,
        float scopeMargin, float shadowKeepDist,
        float* outNear,
        byte* outFlags);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesQueryVramInfo(
        out ulong localUsageBytes,
        out ulong localBudgetBytes,
        out ulong nonlocalUsageBytes,
        out ulong nonlocalBudgetBytes,
        out ulong dedicatedVramBytes);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesQueryVramInfoForAdapter(
        uint targetVendorId,
        uint targetDeviceId,
        out ulong localUsageBytes,
        out ulong localBudgetBytes,
        out ulong nonlocalUsageBytes,
        out ulong nonlocalBudgetBytes,
        out ulong dedicatedVramBytes);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void EngineFixesCombineMipBatchesAvx2(void* resultsPtr, ulong batchCount, ulong texCount);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern unsafe void EngineFixesCombineMipBatchesSse2(void* resultsPtr, ulong batchCount, ulong texCount);

    [DllImport(NativeDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int EngineFixesMonoTypeHashSelfTest();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr VirtualQuery(IntPtr lpAddress, out MemoryBasicInformation lpBuffer, UIntPtr dwLength);

    private static int _passed;
    private static int _failed;

    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static int Main()
    {
        Run("HexParse randomized & edge parity", TestHexParse);
        Run("FastDelegateList FIFO/LIFO/re-entrancy/immutable", TestFastDelegateList);
        Run("ShadowCullMath distances, hysteresis & layers", TestShadowCullMath);
        Run("CullerBuildPolicy build deferral, cache TTL & scene chunking", TestCullerBuildPolicy);
        Run("CullerBuildPolicy sorted cell split O(1)/O(delta) parity", TestSortedCellSplit);
        Run("CameraCullPolicy active/external/multi-camera classification", TestCameraCullPolicy);
        Run("PhysicsRateMath 60 Hz accumulator across 30-240 fps + hitches", TestPhysicsRateMath);
        Run("PhysicsTriggerPolicy declared MonoBehaviour trigger classification", TestPhysicsTriggerPolicy);
        Run("Wave 1 BotPhysicsLeak allowlist, IL audit & live PE targets", BotPhysicsLeakTests.Run);
        Run("Wave 2 BotCoverSearch 10k-seed differential fuzz, heap/NaN, visited wraparound & live PE targets", BotCoverSearchTests.Run);
        Run("Wave 3 BotCoreOpt & FrameAllocOpt math + live PE/IL targets", BotCoreOptTests.Run);
        Run("Wave 5 CombatLoopPolicy, 10k ballistic fuzz & live PE targets", CombatLoopTests.Run);
        Run("TripwireMath segment distance (parallel, skew, degenerate)", TripwireMathTests.TestTripwireSegmentDistance);
        Run("TripwireMath enter edge & exit hysteresis", TripwireMathTests.TestTripwireEnterExitHysteresis);
        Run("TripwireMath sweep catches fast crossings", TripwireMathTests.TestTripwireSweepCatchesFastCrossing);
        Run("TripwireMath teleports are not swept", TripwireMathTests.TestTripwireTeleportNotSwept);
        Run("TripwireMath capsule scaling", TripwireMathTests.TestTripwireCapsuleScaling);
        Run("ViewmodelBlendMath alpha clamp & invalid fixed step", ViewmodelBlendMathTests.TestViewmodelBlendAlphaClampedAndSafe);
        Run("ViewmodelBlendMath exact lerp endpoints", ViewmodelBlendMathTests.TestViewmodelBlendLerpEndpointsExact);
        Run("ViewmodelBlendMath restore keeps later writes", ViewmodelBlendMathTests.TestViewmodelBlendRestoreKeepsLaterWrites);
        Run("ViewmodelBlendMath history seeding & teleport reset", ViewmodelBlendMathTests.TestViewmodelBlendHistoryNeedsTwoTicksAndResets);
        Run("ViewmodelBlendMath history restart on step/identity change", ViewmodelBlendMathTests.TestViewmodelBlendRestartsHistoryOnStepOrIdentityChange);
        Run("AssetPoolPolicy AddToken, UnloadPools zombies, retention & safe dispose", TestAssetPoolPolicy);
        Run("DynamicDecalMath frustum/distance/zoom culling, slot wrap & decal/wet/optic-SSR contracts", TestDynamicDecalAndPassFixes);
        Run("VolumetricLightMath point/spot frustum & cone bounds", TestVolumetricLightMath);
        Run("MipStreamingMath budget, UMA, hysteresis, deadband, bias & decal bounds", TestMipStreamingMath);
        Run("MipStreamingFix IL manipulators preserve async MoveNext catch-leave & lazy hooks", TestMipStreamingIlManipulators);
        Run("Native CPUID & OSXSAVE feature detection", TestNativeCpuFeatures);
        Run("Native DXGI 1.4 QueryVramInfo adapter query", TestNativeDxgiVramQuery);
        Run("Native PatchBytesSafe multi-threaded stress (250 cycles)", TestNativePatchBytesSafeStress);
        Run("Native PatchBytesSafe concurrent patchers + thread churn", TestNativePatchBytesSafeConcurrentAndChurn);
        Run("Native PatchBytesBatchSafe cross-page, RX restore, fail-closed & VM-churn stress", TestNativePatchBytesBatchSafe);
        Run("Native ClassifyLodCells & ClassifyOpticCells exact float32 parity", TestNativeLodCullParity);
        Run("Native CombineMipBatches AVX2 & SSE2 exact IEEE-754 parity", TestNativeMipCombineParity);
        Run("Native MonoTypeHash soundness, collision stress & live mono-2.0-bdwgc.dll prologues", TestNativeMonoTypeHashAndPrologues);
        Run("PreloaderConfig INI parser, BOM/comments & Settings.cs key parity", TestPreloaderConfigParser);
        Run("TypeByNameCacheCore resolution order, lazy static index & single-log miss cache", TypeByNameCacheTests.TestResolutionSemanticsAndCache);
        Run("TypeByNameCacheCore dynamic assembly visibility & concurrent stress", TypeByNameCacheTests.TestDynamicAssemblyVisibilityAndConcurrency);
        Run("JsonEnvelopeScanner valid EFT JsonResponse envelopes & all JSON value shapes", JsonEnvelopeTests.TestValidEnvelopesAndAllDataShapes);
        Run("JsonEnvelopeScanner fail-closed rejection on errors, bad escapes, overflow & nesting", JsonEnvelopeTests.TestFailClosedEdgeCases);
        Run("JsonEnvelopeScanner parity against live /client/items JSON payload", JsonEnvelopeTests.TestRealItemsPayloadParityIfPresent);
        Run("JobBudgetMath spin ticks, sentinel, floor & ceiling clamp", JobBudgetTests.TestSpinTicksForBudget);
        Run("JobBudgetMath spin decision never extends EFT's loop and only applies when active", JobBudgetTests.TestSpinDecision);
#if HAS_MONOMOD
        Run("JobBudgetIlPatcher replaces only the single HasLoopTicks call & matches live game IL", JobBudgetTests.TestJobBudgetIlManipulator);
#endif
        Run("AudioLoadingMath batch size sentinel, clamp & map-loading gate", BotAndAudioTests.TestAudioBatchSizeMapping);
        Run("BotSpawnPolicy profile delay constant", BotAndAudioTests.TestBotSpawnWaitDecisions);
#if HAS_MONOMOD
        Run("BotAudioIlPatcher manipulators fail closed on foreign shapes & match live game IL", BotAndAudioTests.TestBotAudioIlManipulators);
#endif
        Run("ItemDatabasePolicy fingerprint is length + SHA-1 and rejects error-sized bodies", ItemDatabaseTests.TestFingerprint);
        Run("ItemDatabasePolicy streaming HTTP/zlib & UTF-8 string hashers match byte[] parity", ItemDatabaseTests.TestStreamingAndUtf8Fingerprints);
        Run("ItemDatabasePolicy keeps the database only on two equal, known fingerprints", ItemDatabaseTests.TestReuseDecision);
        Run("ItemDatabaseOpt cancellation, generation, and proxy-path invariants", ItemDatabaseTests.TestSourceInvariants);
#if HAS_MONOMOD
        Run("ItemDatabaseOpt item factory creation task flow matches live game IL", ItemDatabaseTests.TestItemFactoryCreationShapeLiveGame);
#endif
        Run("MipFixes camera, GPU-driven & decal biases keep the texture quality term in every mode", MipFixesTests.TestStreamingBiasKeepsQualityTerm);
        Run("MipFixes GPU-driven floor never clears because of the mipmap limit", MipFixesTests.TestGpuDrivenFloorIgnoresMipmapLimitForClearing);
        Run("MipFixes decal resync expiry, copy compatibility & quad tree clamp", MipFixesTests.TestDecalResyncExpiryAndCopyRules);
        Run("MipFixes pin target follows active mipmap limit", MipFixesTests.TestPinTargetFollowsActiveMipmapLimit);
        Run("MipFixes residency & request re-assert rules", MipFixesTests.TestResidencyAndReassertRules);
        Run("MipFixes decal slice copy branches", MipFixesTests.TestDecalSliceCopyBranches);
        Run("MipFixes icon zero-mip report follows the mipmap limit", MipFixesTests.TestIconZeroMipReportFollowsMipmapLimit);
        Run("MipFixes icon capture owner fault releases the flag once and waiters proceed", MipFixesTests.TestIconCaptureOwnerFaultReleasesFlagForWaiters);
        Run("MipFixes non-owner icon render fault never clears the owner's flag", MipFixesTests.TestIconCaptureNonOwnerFaultNeverClearsOwnersFlag);
        Run("MipFixes icon capture wait loop does not allocate per scheduler pass", MipFixesTests.TestIconCaptureWaitLoopDoesNotAllocatePerPass);
#if HAS_MONOMOD
        Run("MipFixes FillIconWithNewSpriteAsync sprite factory anchor matches live game IL", MipFixesTests.TestFillFactoryAnchorMatchesLiveGameIl);
#endif
        Run("Loading frame limit sentinels (0 vanilla, 1-59 -> 60, clamp 360) & priority/frame-cap wants", LoadingTests.TestFrameLimitSentinels);
        Run("Loading cold-boot state machine (client, FIKA Headless, ChangeFramerate handoff, timeout)", LoadingTests.TestBootLoadingStateAndColdBootPolicy);
        Run("Loading lease restores only an unchanged applied value (external change wins)", LoadingTests.TestLeaseRestoresOnlyUnchangedValue);
        Run("Loading lease is level-triggered (live retarget, live off/on, foreign write)", LoadingTests.TestLeaseIsLevelTriggered);
        Run("SceneSchedulePolicy mode precedence (bounded beats parallel) & window clamp", LoadingTests.TestSceneModeResolution);
        Run("Bounded scenes never launch index 0, honor window & submission order", LoadingTests.TestBoundedScheduleOrderWindowAndFirstScene);
        Run("Bounded scenes single-scene preset & window above 4", LoadingTests.TestBoundedScheduleSingleSceneAndWindowClamp);
        Run("Bounded scenes cancel drains in-flight loads without admitting more", LoadingTests.TestBoundedScheduleCancelDrainsInFlight);
        Run("Bounded scenes launch/scene faults drain then surface", LoadingTests.TestBoundedScheduleScopeEndAndFaults);
        Run("Bounded scenes scope ending mid-preset finishes the remaining scenes sequentially; token cancel still stops", LoadingTests.TestBoundedScheduleScopeEndFinishesVanillaWay);
        Run("Loading lease release writes only when there is something to restore", LoadingTests.TestLeaseReleaseWritesOnlyWhenThereIsSomethingToRestore);
        Run("Parallel preset commitments cover children of committed presets only", LoadingTests.TestParallelCommitTrackerCoversChildrenOnly);
        Run("LoadingScope attempt lifecycle, scope cap & timeout clock", LoadingTests.TestLoadingScopeLifecycleAndTimeout);
        Run("LoadingScope dynamic FIKA timeout & EnterLoot timeout refresh", LoadingTests.TestLoadingScopeDynamicTimeoutAndLootRefresh);
        Run("LoadingScope terminal events (failed root, supersede, stale completions, metrics, EndCurrent)", LoadingTests.TestLoadingScopeTerminalEvents);
        Run("LoadingScope drains worker-queued work before opening attempts and scopes", LoadingTests.TestLoadingScopeKeepsWorkerOrder);
#if HAS_MONOMOD
        Run("SceneProbeIlPatcher single call site rewrite preserves async catch-leave", LoadingTests.TestSceneProbeIlRewrite);
        Run("SceneProbeIlPatcher rejects incompatible replacement signatures before touching IL", LoadingTests.TestSceneProbeIlRejectsIncompatibleReplacements);
        Run("SceneProbeIlPatcher rewrite matches the live scene coroutine IL", LoadingTests.TestSceneProbeIlLiveGame);
        Run("EasyBundle post-allAssets yield & CollectAsync memory IL rewrites match live game IL", LoadingTests.TestBundleYieldAndCollectAsyncIlLiveGame);
#endif
        Run("StreamableBundles LZ4 block decoder known vectors", StreamableBundleTests.TestLz4DecoderKnownVectors);
        Run("StreamableBundles LZ4 block decoder rejects malformed blocks", StreamableBundleTests.TestLz4DecoderRejectsMalformedBlocks);
        Run("StreamableBundles reader finds exact flag offsets (padding, multi-entry, inline blobs)", StreamableBundleTests.TestBundleReaderFindsFlagOffsets);
        Run("StreamableBundles reader eligibility rules", StreamableBundleTests.TestBundleReaderEligibilityRules);
        Run("StreamableBundles reader block info layouts (raw/LZ4, info at start/end)", StreamableBundleTests.TestBundleReaderBlockInfoLayouts);
        Run("StreamableBundles reader yields nothing or throws for what it cannot read", StreamableBundleTests.TestBundleReaderRejectsWhatItCannotRead);
        Run("StreamableBundles reader stored type trees & script-backed types", StreamableBundleTests.TestBundleReaderStoredTypeTreesAndScriptTypes);
        Run("StreamableBundles flag stream only turns 0 into 1 across seek/read boundaries", StreamableBundleTests.TestFlagPatchStreamOnlyTurnsZeroIntoOne);
        Run("StreamableBundles flag stream seeks the inner stream only when needed", StreamableBundleTests.TestFlagPatchStreamSeeksInnerStreamOnlyWhenNeeded);
        Run("StreamableBundles index line round trip & malformed lines", StreamableBundleTests.TestIndexLineRoundTripAndMalformedLines);
        Run("StreamableBundles index scope, staleness & atomic persistence", StreamableBundleTests.TestIndexScopeStalenessAndPersistence);
        Run("StreamableBundles index scan rules (rescan only stale, failures, cancellation)", StreamableBundleTests.TestIndexScanRules);
        Run("StreamableBundles index key & lookup reject unusable paths", StreamableBundleTests.TestIndexKeyAndLookupRejectUnusablePaths);
        Run("StreamableBundles index scan tolerates vanished files", StreamableBundleTests.TestIndexScanToleratesVanishedFiles);
        Run("StreamableBundles index synchronize never replaces a valid cache with less", StreamableBundleTests.TestIndexSynchronizeNeverReplacesAValidCacheWithLess);
        Run("StreamableBundles index save leaves no temporary file", StreamableBundleTests.TestIndexSaveLeavesNoTemporaryFile);
        Run("StreamableBundles live item bundles report only zero flag bytes", StreamableBundleTests.TestLiveItemBundlesReportOnlyZeroFlagBytes);
        Run("JitPrewarm native C11 ABI layout & queue self-test", JitPrewarmTests.TestNativeAbiAndQueue);
        Run("JitPrewarm KeyText & TypeKey grammar + suffix DoS protection", JitPrewarmTests.TestKeyTextAndTypeKeyGrammar);
        Run("JitPrewarm MethodKey grammar & validation", JitPrewarmTests.TestMethodKeyGrammar);
        Run("JitPrewarm ReflectionKeys round-trip, .cctor guard & hardening", JitPrewarmTests.TestReflectionKeysAndCctorSafety);
        Run("JitPrewarm MethodStore semantics, canonical merge & sequence guard", JitPrewarmTests.TestMethodStoreSemantics);
        Run("JitPrewarm MethodStoreFile atomic persistence & async saver", JitPrewarmTests.TestMethodStoreFileAndAsyncSaver);
        Run("JitPrewarm TimeSlice bounds & overflow protection", JitPrewarmTests.TestTimeSliceBounds);
        Run("BepInEx config section & key character validation", TestBepInExConfigKeys);
        Run("Debug-pass source invariants (lazy GC wrap, Headless config parity, gshared safety)", TestDebugPassSourceInvariants);
        Run("BuildVerifier PE TimeDateStamp, SizeOfImage & RSDS parity", TestBuildVerifierPeConstants);
        Run("MetaXRAudioUnity.dll buzz fix invariants & live PE targets", () => MetaXrAudioTests.Run(FindRepoRoot(), ResolveSptPath()));
        Run("AreaLightBatchPolicy defers ShadowRendererToDraw lights & requests trailing ClearStencil(192)", AreaLightBatchTests.TestShadowRendererDeferredAndTrailingStencilRestore);
        Run("AreaLightBatchPolicy preserves OrderSeq after swap-remove & restores normal lights first", AreaLightBatchTests.TestOrderSeqStabilityAfterSwapRemoveAndRestore);
        Run("AreaLightBatchPolicy source-renderer state machine restores in 0 frames without overriding external culls", AreaLightBatchTests.TestSourceRendererStateMachine);
        Run("AreaLightBatchPolicy NaN-safe float cache equality prevents degenerate matrix rebuild storms", AreaLightBatchTests.TestNanSafeCacheFloatEquality);
        Run("AreaLightBatchPolicy ClearStencil anchor keeps batch ahead of foreign AfterImageEffectsOpaque buffers", AreaLightBatchTests.TestClearStencilAnchorOrdering);
        Run("AreaLightBatchOpt source invariants (stencil restore, forward restore, no static Unity refs)", () => AreaLightBatchTests.TestAreaLightBatchOptSourceInvariants(FindRepoRoot()));
        Run("Reflection preflight against Assembly-CSharp.dll", TestReflectionPreflight);
        Run("Folded FTFX optimizations math, embedded shader, live PE contracts & IL manipulators", () => FtfxFoldedOptTests.Run(FindRepoRoot(), ResolveSptPath()));
        Run("DependencyGraph.Token & DLSSWrapper leak fixes + Handbook.CreateNodeTree parity & live IL", () => TokenLeakAndHandbookTests.Run(FindRepoRoot(), ResolveSptPath()));

        Console.WriteLine($"\nSummary: {_passed} passed, {_failed} failed.");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestHexParse()
    {
        var rng = new Random(0x5EED1234);
        const string chars = "0123456789abcdefABCDEF";

        for (int i = 0; i < 2000; i++)
        {
            char[] s8 = new char[8];
            for (int j = 0; j < 8; j++) s8[j] = chars[rng.Next(chars.Length)];
            string str8 = new string(s8);
            Assert(HexParse.TryParseHexUInt32(str8, 0, 8, out uint got32), $"TryParseHexUInt32({str8})");
            Assert(got32 == Convert.ToUInt32(str8, 16), $"u32 mismatch on {str8}");

            char[] s16 = new char[16];
            for (int j = 0; j < 16; j++) s16[j] = chars[rng.Next(chars.Length)];
            string str16 = new string(s16);
            Assert(HexParse.TryParseHexUInt64(str16, 0, 16, out ulong got64), $"TryParseHexUInt64({str16})");
            Assert(got64 == Convert.ToUInt64(str16, 16), $"u64 mismatch on {str16}");
        }

        // Substring offsets
        Assert(HexParse.TryParseHexUInt32("zzDEADBEEFzz", 2, 8, out uint sub32) && sub32 == 0xDEADBEEFu, "sub32");
        Assert(HexParse.TryParseHexUInt64("xx0123456789aBcDeFyy", 2, 16, out ulong sub64) && sub64 == 0x0123456789ABCDEFul, "sub64");

        // Invalid edges
        Assert(!HexParse.TryParseHexUInt32(null, 0, 8, out _), "null u32");
        Assert(!HexParse.TryParseHexUInt32("1234", 0, 8, out _), "short u32");
        Assert(!HexParse.TryParseHexUInt32("1234567G", 0, 8, out _), "bad char u32");
        Assert(!HexParse.TryParseHexUInt32("12345678", -1, 8, out _), "neg offset");
        Assert(!HexParse.TryParseHexUInt64("0123456789abcde/", 0, 16, out _), "slash u64");
        Assert(!HexParse.TryParseHexUInt64("0123456789abcde:", 0, 16, out _), "colon u64");
    }

    private static void TestFastDelegateList()
    {
        var list = new FastDelegateList<Action<int>>(4);
        var order = new List<int>();

        Action<int> a = x => order.Add(x + 1);
        Action<int> b = x => order.Add(x + 2);
        Action<int> c = x => order.Add(x + 3);

        // Add FIFO + duplicate add + LIFO remove
        list.Add(a);
        list.Add(b);
        list.Add(a);
        list.Add(c);
        Assert(list.Count == 4 && list.HasSubscribers, "count 4");

        var snap1 = list.SnapshotImmutable();
        var snap2 = list.SnapshotImmutable();
        Assert(snap1 != null && ReferenceEquals(snap1, snap2), "immutable snapshot reused");
        foreach (var d in snap1!) d(10);
        Assert(string.Join(",", order) == "11,12,11,13", "FIFO order");

        // LIFO remove removes the second 'a' (index 2), leaving a, b, c
        Assert(list.Remove(a), "remove second a");
        order.Clear();
        var snap3 = list.SnapshotImmutable();
        Assert(snap3 != null && !ReferenceEquals(snap3, snap1), "snapshot invalidated on remove");
        foreach (var d in snap3!) d(20);
        Assert(string.Join(",", order) == "21,22,23", "LIFO remove preserved first a");

        // Re-entrancy: remove during snapshot iteration does not corrupt iteration
        Action<int>? self = null;
        int selfHits = 0;
        self = _ => { selfHits++; list.Remove(self); };
        list.Add(self);
        var snap4 = list.Snapshot();
        foreach (var d in snap4!) d(0);
        Assert(selfHits == 1 && list.Count == 3, "re-entrant remove safe");

        // Multicast add flattens into individual entries & LIFO remove matches MulticastDelegate.RemoveImpl
        Action<int> dTail = x => order.Add(x + 4);
        Action<int> multi = a + dTail;
        list.Add(multi);
        Assert(list.Count == 5, "multicast flattened into 2 entries (3 + 2 = 5)");
        Assert(list.Remove(dTail), "remove dTail from flattened multicast");
        Assert(list.Count == 4, "count drops to 4 with 'a' remaining at tail");
        order.Clear();
        foreach (var d in list.Snapshot()!) d(30);
        Assert(string.Join(",", order) == "31,32,33,31", "flattened multicast remove left 'a' at tail");
        Assert(list.Remove(a), "remove trailing 'a' (LIFO)");
        Assert(list.Count == 3, "count back to 3");

        // M21 regression: Add(a); Add(c); Add(a + b); Remove(a) removes LAST 'a' -> [a, c, b]
        var listM = new FastDelegateList<Action<int>>(4);
        listM.Add(a);
        listM.Add(c);
        listM.Add(a + b);
        Assert(listM.Count == 4, "flattened count 4");
        Assert(listM.Remove(a), "remove last 'a'");
        order.Clear();
        foreach (var d in listM.Snapshot()!) d(40);
        Assert(string.Join(",", order) == "41,43,42", "LIFO remove after multicast add left [a, c, b]");

        // M21 regression: multicast Remove(a + b) removes right-most contiguous [a, b] subsequence only
        var listSub = new FastDelegateList<Action<int>>(8);
        listSub.Add(a);
        listSub.Add(b);
        listSub.Add(c);
        listSub.Add(a);
        listSub.Add(b);
        Assert(!listSub.Remove(a + c), "non-contiguous multicast remove must fail");
        Assert(listSub.Count == 5, "failed multicast remove leaves count 5");
        Assert(listSub.Remove(a + b), "contiguous multicast remove succeeds");
        Assert(listSub.Count == 3, "contiguous multicast remove drops 2 entries");
        order.Clear();
        foreach (var d in listSub.Snapshot()!) d(50);
        Assert(string.Join(",", order) == "51,52,53", "contiguous multicast remove removed trailing [a, b]");

        // H9 regression: sealed-hub protocol (TryAdd/TryRemove/TrySealAndSnapshot/Unseal/SealAndClear)
        var hub = new FastDelegateList<Action<int>>(4);
        Assert(hub.TryAdd(a), "TryAdd when unsealed");
        Assert(hub.TrySealAndSnapshot(out var sealedSnap) && sealedSnap != null && sealedSnap.Length == 1, "TrySealAndSnapshot succeeds once");
        Assert(!hub.TrySealAndSnapshot(out _), "double TrySealAndSnapshot rejected");
        Assert(!hub.TryAdd(b), "TryAdd rejected while sealed");
        Assert(!hub.TryRemove(a, out _), "TryRemove rejected while sealed");
        hub.Unseal();
        Assert(hub.TryAdd(b), "TryAdd succeeds after Unseal");
        Assert(hub.TryRemove(a, out bool remA) && remA, "TryRemove succeeds after Unseal");
        Assert(hub.TrySealAndSnapshot(out var sealedSnap2) && sealedSnap2 != null && sealedSnap2.Length == 1, "re-seal captures updated list");
        // EF-H4 regression: detached sealed hub keeps its frozen snapshot intact for in-flight readers until GC
        var frozenInFlight = hub.SnapshotImmutable();
        Assert(frozenInFlight != null && frozenInFlight.Length == 1 && !hub.TryAdd(c), "sealed hub preserves frozen snapshot for in-flight readers");
        hub.SealAndClear();
        Assert(hub.Count == 0 && !hub.TryAdd(c), "SealAndClear empties and stays permanently sealed");

        // H9 concurrency stress: parallel TryAdd/TryRemove/TrySealAndSnapshot/Unseal
        var conc = new FastDelegateList<Action<int>>(16);
        int stressErrors = 0;
        var threads = new Thread[4];
        for (int t = 0; t < threads.Length; t++)
        {
            int tid = t;
            threads[t] = new Thread(() =>
            {
                Action<int> handler = tid == 0 ? a : (tid == 1 ? b : (tid == 2 ? c : dTail));
                for (int iter = 0; iter < 2500; iter++)
                {
                    try
                    {
                        if (tid == 3 && (iter & 7) == 0)
                        {
                            if (conc.TrySealAndSnapshot(out _))
                                conc.Unseal();
                        }
                        else if ((iter & 1) == 0)
                        {
                            conc.TryAdd(handler);
                        }
                        else
                        {
                            conc.TryRemove(handler, out _);
                        }
                    }
                    catch
                    {
                        Interlocked.Increment(ref stressErrors);
                    }
                }
            });
            threads[t].Start();
        }
        for (int t = 0; t < threads.Length; t++) threads[t].Join();
        Assert(stressErrors == 0, $"FastDelegateList concurrency stress errors={stressErrors}");

        list.Clear();
        Assert(list.Count == 0 && !list.HasSubscribers && list.SnapshotImmutable() == null, "cleared");
    }

    private static void TestShadowCullMath()
    {
        Assert(Math.Abs(ShadowCullMath.KeepDistance(30f) - 45f) < 1e-5f, "KeepDistance(30)");
        Assert(Math.Abs(ShadowCullMath.KeepDistance(5f) - 30f) < 1e-5f, "KeepDistance floor");
        Assert(Math.Abs(ShadowCullMath.HideDistance(45f) - 55f) < 1e-5f, "HideDistance(45)");
        Assert(ShadowCullMath.IsDeadLayer(1, 21) && !ShadowCullMath.IsDeadLayer(1 << 21, 21), "IsDeadLayer");
        Assert(ShadowCullMath.ClassifyShadowLayer(1, 1 << 21, 21) == ShadowCullMath.ShadowLayerKind.LocalOnly, "LocalOnly");
        Assert(ShadowCullMath.ClassifyShadowLayer(1, 1, 0) == ShadowCullMath.ShadowLayerKind.Directional, "Directional");
        Assert(ShadowCullMath.ClassifyShadowLayer(1, 0, 21) == ShadowCullMath.ShadowLayerKind.Dead, "Dead");

        // Hysteresis & sqr parity
        for (float d = 0f; d <= 120f; d += 1.5f)
        {
            foreach (bool wasHidden in new[] { false, true })
            {
                bool a = ShadowCullMath.NextCellState(wasHidden, d - 10f, 45f, 55f);
                bool b = ShadowCullMath.NextCellStateSqr(wasHidden, d * d, 10f, 45f, 55f);
                Assert(a == b, $"NextCellState parity mismatch at d={d} wasHidden={wasHidden}: {a} vs {b}");
            }
        }

        // Sun direction stationary, camera moves 121 m -> resume
        Assert(ShadowCullMath.ShouldResumeDistantShadow(0, 1, 0, 0, 1, 0, 0, 0, 0, 121, 0, 0, 1.0, 120.0), "resume on move");
        // Sun direction shifts 2 deg, camera stationary -> resume
        double rad2 = 2.0 * Math.PI / 180.0;
        Assert(ShadowCullMath.ShouldResumeDistantShadow(0, 1, 0, Math.Sin(rad2), Math.Cos(rad2), 0, 0, 0, 0, 0, 0, 0, 1.0, 120.0), "resume on sun");
        // Both below threshold -> stay paused
        double rad04 = 0.4 * Math.PI / 180.0;
        Assert(!ShadowCullMath.ShouldResumeDistantShadow(0, 1, 0, Math.Sin(rad04), Math.Cos(rad04), 0, 0, 0, 0, 50, 0, 0, 1.0, 120.0), "stay paused");
    }

    private static void TestCameraCullPolicy()
    {
        const int worldLayers = (1 << 0) | (1 << 11) | (1 << 12) | (1 << 26); // Default, Terrain, HighPolyCollider, Foliage
        const int weaponPreviewLayer = 1 << 29;
        const int uiLayer = 1 << 5;

        // 1. Auxiliary target texture classification
        Assert(!CameraCullPolicy.IsAuxiliaryTargetTexture(false, false, 1920, 1080), "full color 2D RT is not auxiliary");
        Assert(!CameraCullPolicy.IsAuxiliaryTargetTexture(false, false, 128, 128), "128x128 color 2D RT passes min size");
        Assert(CameraCullPolicy.IsAuxiliaryTargetTexture(true, false, 512, 512), "cubemap/3D RT is auxiliary");
        Assert(CameraCullPolicy.IsAuxiliaryTargetTexture(false, true, 2048, 2048), "shadowmap/depth RT is auxiliary");
        Assert(CameraCullPolicy.IsAuxiliaryTargetTexture(false, false, 127, 256), "narrow <128px RT is auxiliary");
        Assert(CameraCullPolicy.IsAuxiliaryTargetTexture(false, false, 256, 64), "short <128px RT is auxiliary");
        Assert(CameraCullPolicy.IsAuxiliaryTargetTexture(false, false, 0, 0), "zero-size RT is auxiliary");

        // 2. World perspective camera classification
        Assert(CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: false,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false), "normal screen world camera");

        Assert(CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: false,
            cullingMask: 1 << 0, managedLayerMask: worldLayers,
            hasTargetTexture: true, isAuxiliaryTargetTexture: false), "SSAA / full color RT world camera");

        Assert(!CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: false, isGameCameraType: true, isOrthographic: false,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false), "disabled manual-Render camera ignored");

        Assert(!CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: true,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false), "orthographic camera ignored");

        Assert(!CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: false, isOrthographic: false,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false), "Reflection/Preview cameraType ignored");

        Assert(!CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: false,
            cullingMask: weaponPreviewLayer, managedLayerMask: worldLayers,
            hasTargetTexture: true, isAuxiliaryTargetTexture: false), "WeaponPreview disjoint layer mask ignored");

        Assert(!CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: false,
            cullingMask: uiLayer, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false), "UI camera disjoint layer mask ignored");

        Assert(!CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: false,
            cullingMask: worldLayers, managedLayerMask: 0,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false), "empty managedLayerMask ignored");

        Assert(!CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: false,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: true, isAuxiliaryTargetTexture: true), "auxiliary cubemap/shadowmap/depth/tiny RT ignored");

        Assert(CameraCullPolicy.IsWorldPerspectiveCamera(
            isActiveAndEnabled: true, isGameCameraType: true, isOrthographic: false,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: true), "screen camera ignores auxiliary RT flag when hasTargetTexture is false");

        // 3. Normal & scoped raid dispatch
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: true, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: true, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.EvaluatePrimary,
            "normal FPS Camera evaluates primary");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: true, isCullingOpticCam: false, isOpticRendering: true,
            isMainCamActive: true, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.EvaluatePrimary,
            "scoped FPS Camera evaluates primary");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: true, isOpticRendering: true,
            isMainCamActive: true, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.EvaluatePrimary,
            "scoped BaseOpticCamera evaluates primary union");

        // 4. Unscope transition & IE_PreWarm safety (never misclassified as external camera)
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: true, isOpticRendering: false,
            isMainCamActive: true, isCullingWorldPerspective: true,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.Ignore,
            "unscope / IE_PreWarm BaseOpticCamera ignored");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: true, isOpticRendering: true,
            isMainCamActive: false, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.EvaluateExternalPrimary,
            "standalone active BaseOpticCamera takes over when FPS Camera is disabled");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: true, isOpticRendering: true,
            isMainCamActive: false, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1, hasOtherExternalWorldCamThisFrame: true) == PreCullCameraAction.SuspendForMultiCamera,
            "standalone BaseOpticCamera alongside another external camera suspends culling");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: true, isOpticRendering: true,
            isMainCamActive: false, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1, hasPrimaryCamThisFrame: true) == PreCullCameraAction.SuspendForMultiCamera,
            "standalone BaseOpticCamera alongside manual FPS Camera render suspends culling");

        // Manual FPS Camera.Render() while disabled + external world camera in the same frame -> suspend both orders
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: true, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1, hasOtherExternalWorldCamThisFrame: true) == PreCullCameraAction.SuspendForMultiCamera,
            "manual FPS Camera.Render() after external world camera suspends culling");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: true,
            currentFrame: 100, suspendUntilFrame: -1, hasPrimaryCamThisFrame: true) == PreCullCameraAction.SuspendForMultiCamera,
            "external world camera after manual FPS Camera.Render() suspends culling");

        // 5. Failure Mode A: FPS Camera disabled + separate freecam / Killcam / UnityExplorer camera
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: true,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.EvaluateExternalPrimary,
            "external world camera replaces disabled FPS Camera");

        // Auxiliary camera while FPS Camera is disabled stays ignored
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: false,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.Ignore,
            "auxiliary camera ignored when FPS Camera disabled");

        // 6. Failure Mode B: FPS Camera active + second live world camera -> suspend + grace window
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: true, isCullingWorldPerspective: true,
            currentFrame: 100, suspendUntilFrame: -1) == PreCullCameraAction.SuspendForMultiCamera,
            "second world camera alongside active FPS Camera suspends culling");

        int suspendUntil = 100 + CameraCullPolicy.ExternalCameraSuspendGraceFrames;
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: true, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: true, isCullingWorldPerspective: false,
            currentFrame: 101, suspendUntilFrame: suspendUntil) == PreCullCameraAction.Ignore,
            "FPS Camera ignored during suspend grace window");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: true, isOpticRendering: true,
            isMainCamActive: true, isCullingWorldPerspective: false,
            currentFrame: suspendUntil, suspendUntilFrame: suspendUntil) == PreCullCameraAction.Ignore,
            "BaseOpticCamera ignored on last frame of suspend grace window");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: true, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: true, isCullingWorldPerspective: false,
            currentFrame: suspendUntil + 1, suspendUntilFrame: suspendUntil) == PreCullCameraAction.EvaluatePrimary,
            "FPS Camera resumes cleanly after grace window expires");

        // 7. Dual external cameras while FPS Camera is disabled -> suspend without ping-pong
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: true,
            currentFrame: 200, suspendUntilFrame: -1, hasOtherExternalWorldCamThisFrame: true) == PreCullCameraAction.SuspendForMultiCamera,
            "second external world camera in same frame suspends culling");

        int extSuspendUntil = 200 + CameraCullPolicy.ExternalCameraSuspendGraceFrames;
        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: true,
            currentFrame: 201, suspendUntilFrame: extSuspendUntil, hasOtherExternalWorldCamThisFrame: false) == PreCullCameraAction.Ignore,
            "first external camera stays suspended during grace window");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: true,
            currentFrame: 201, suspendUntilFrame: extSuspendUntil, hasOtherExternalWorldCamThisFrame: true) == PreCullCameraAction.SuspendForMultiCamera,
            "second external camera refreshes suspend grace window");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: true,
            currentFrame: extSuspendUntil + 1, suspendUntilFrame: extSuspendUntil, hasOtherExternalWorldCamThisFrame: false) == PreCullCameraAction.EvaluateExternalPrimary,
            "sole remaining external camera resumes cleanly after grace window");

        // 8. Throttled secondary camera (e.g. firing every 15 frames) stays continuously suspended across grace window
        Assert(CameraCullPolicy.ExternalCameraSuspendGraceFrames >= 15,
            $"grace window {CameraCullPolicy.ExternalCameraSuspendGraceFrames} must cover >= 15-frame throttled secondary cameras");
        int throttledSuspend = -1;
        for (int f = 300; f < 360; f++)
        {
            if ((f - 300) % 15 == 0)
            {
                PreCullCameraAction secAction = CameraCullPolicy.DecidePreCullAction(
                    isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
                    isMainCamActive: true, isCullingWorldPerspective: true,
                    currentFrame: f, suspendUntilFrame: throttledSuspend);
                Assert(secAction == PreCullCameraAction.SuspendForMultiCamera, $"throttled secondary cam frame {f} must suspend");
                throttledSuspend = f + CameraCullPolicy.ExternalCameraSuspendGraceFrames;
            }
            PreCullCameraAction mainAction = CameraCullPolicy.DecidePreCullAction(
                isCullingMainCam: true, isCullingOpticCam: false, isOpticRendering: false,
                isMainCamActive: true, isCullingWorldPerspective: false,
                currentFrame: f, suspendUntilFrame: throttledSuspend);
            Assert(mainAction == PreCullCameraAction.Ignore, $"FPS Camera must stay suspended at throttled frame {f}");
        }

        // 9. H4 + M14: ClassifyExternalCamera (manual disabled perspective & orthographic world cameras)
        Assert(CameraCullPolicy.ClassifyExternalCamera(
            isGameCameraType: true, isOrthographic: false,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false) == ExternalCameraKind.WorldPerspective,
            "manual disabled perspective world camera classified as WorldPerspective");

        Assert(CameraCullPolicy.ClassifyExternalCamera(
            isGameCameraType: true, isOrthographic: true,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: false, isAuxiliaryTargetTexture: false) == ExternalCameraKind.WorldOrthographic,
            "orthographic screen world camera classified as WorldOrthographic");

        Assert(CameraCullPolicy.ClassifyExternalCamera(
            isGameCameraType: true, isOrthographic: true,
            cullingMask: worldLayers, managedLayerMask: worldLayers,
            hasTargetTexture: true, isAuxiliaryTargetTexture: true) == ExternalCameraKind.None,
            "auxiliary orthographic depth RT (DepthPhotograper/WinterScript) ignored");

        Assert(CameraCullPolicy.DecidePreCullAction(
            isCullingMainCam: false, isCullingOpticCam: false, isOpticRendering: false,
            isMainCamActive: false, isCullingWorldPerspective: false,
            currentFrame: 400, suspendUntilFrame: -1,
            isCullingWorldOrthographic: true) == PreCullCameraAction.SuspendForMultiCamera,
            "orthographic world camera suspends culling instead of stranding MainCamera culls");
    }

    private static void TestPhysicsRateMath()
    {
        const float maxStep = 0.03f;

        // 1. Below or at 60 fps with zero pending debt: ALWAYS pass through with owed == 0
        foreach (float fps in new[] { 20f, 30f, 45f, 59.5f, 60f })
        {
            float owed = 0f;
            float dt = 1f / fps;
            bool step = PhysicsRateMath.TryConsumeStep(ref owed, dt, maxStep, out float simDt);
            Assert(step && Math.Abs(simDt - dt) < 1e-6f && owed == 0f, $"passthrough at {fps} fps");
        }

        // 1b. Oscillating across 60 fps (58/62 fps and 55/65 fps): must NOT drop pending debt (simTotal/realTotal ~ 1.0)
        foreach ((float dtA, float dtB) in new[] { (1f / 62f, 1f / 58f), (1f / 65f, 1f / 55f), (0.0160f, 0.0170f) })
        {
            float owed = 0f;
            double realTotal = 0.0;
            double simTotal = 0.0;
            for (int i = 0; i < 6000; i++)
            {
                float dt = (i & 1) == 0 ? dtA : dtB;
                realTotal += dt;
                if (PhysicsRateMath.TryConsumeStep(ref owed, dt, maxStep, out float simDt))
                {
                    Assert(simDt <= maxStep + 1e-6f, $"oscillating simDt > maxStep ({simDt})");
                    simTotal += simDt;
                }
            }
            double ratio = simTotal / realTotal;
            Assert(ratio > 0.98 && ratio < 1.02, $"oscillating ({dtA:F4}/{dtB:F4}) physics time ratio drift: {ratio:F4}");
        }

        // 2. Above 60 fps: steady 60.00 Hz average across 61..240 fps, every simDt == 1/60f <= maxStep
        foreach (float fps in new[] { 61f, 75f, 90f, 120f, 144f, 165f, 240f })
        {
            float owed = 0f;
            float dt = 1f / fps;
            int steps = 0;
            const int frames = 12000;
            for (int i = 0; i < frames; i++)
            {
                if (PhysicsRateMath.TryConsumeStep(ref owed, dt, maxStep, out float simDt))
                {
                    steps++;
                    Assert(simDt <= maxStep + 1e-6f, $"simDt > maxStep at {fps} fps");
                    Assert(Math.Abs(simDt - PhysicsRateMath.TargetStep) < 1e-5f, $"exact 1/60 step at {fps} fps");
                }
            }
            double elapsed = frames * (double)dt;
            double hz = steps / elapsed;
            Assert(Math.Abs(hz - 60.0) < 0.25, $"expected ~60 Hz at {fps} fps, got {hz:F2} Hz");
        }

        // 3. Hitch clamping (pre-accumulated owed >= 2*TargetStep): clamped strictly to maxStep
        {
            float owed = 0.05f;
            bool step = PhysicsRateMath.TryConsumeStep(ref owed, 0.01f, maxStep, out float simDt);
            Assert(step && Math.Abs(simDt - maxStep) < 1e-6f && owed == 0f, "hitch clamped to maxStep");
        }

        // 4. H7 regression: >60 fps -> steady 35..59 fps transition drains owed monotonically with zero sawtooth
        foreach (float lowFps in new[] { 35f, 45f, 50f, 55f, 59f })
        {
            float owed = 0.005f;
            float dt = 1f / lowFps;
            int maxDrainFrames = (int)Math.Ceiling(owed / (maxStep - dt));
            float prevOwed = owed;
            for (int f = 0; f < 60; f++)
            {
                bool stepped = PhysicsRateMath.TryConsumeStep(ref owed, dt, maxStep, out float simDt);
                Assert(stepped, $"must step every frame at {lowFps} fps (f={f})");
                Assert(simDt <= maxStep + 1e-6f, $"simDt > maxStep at {lowFps} fps");
                Assert(owed <= prevOwed + 1e-6f, $"owed must never grow at {lowFps} fps (f={f}: {prevOwed:F6} -> {owed:F6})");
                prevOwed = owed;
                if (f >= maxDrainFrames)
                {
                    Assert(owed == 0f, $"owed must drain to 0 by frame {maxDrainFrames} at {lowFps} fps, got {owed:F6}");
                    Assert(Math.Abs(simDt - dt) < 1e-5f, $"exact passthrough expected after drain at {lowFps} fps, got {simDt:F5} vs {dt:F5}");
                }
            }
        }

        // 5. Invalid / NaN / zero dt: passes through safely without NaN poison
        {
            float owed = 0.005f;
            Assert(PhysicsRateMath.TryConsumeStep(ref owed, float.NaN, maxStep, out _) && owed == 0f, "NaN dt");
            owed = 0.005f;
            Assert(PhysicsRateMath.TryConsumeStep(ref owed, 0f, maxStep, out _) && owed == 0f, "zero dt");
        }
    }

    // Minimal zero-Unity stand-ins mirroring UnityEngine.MonoBehaviour, UnityEngine.Collider,
    // IPhysicsTrigger, and EFT.Interactive.TriggerWithId for PhysicsTriggerPolicy tests.
    private class FakeMonoBehaviour { }
    private class FakeCollider { }
    private class FakeDerivedCollider : FakeCollider { }
    private interface IFakePhysicsTrigger
    {
        void OnTriggerEnter(FakeCollider col);
        void OnTriggerExit(FakeCollider col);
    }
    private class FakeVanillaTriggerWithId : FakeMonoBehaviour, IFakePhysicsTrigger
    {
        public void OnTriggerEnter(FakeCollider col) { }
        public void OnTriggerExit(FakeCollider col) { }
        public virtual void TriggerEnter(object player) { }
    }
    private sealed class FakeSalvageItemTrigger : FakeVanillaTriggerWithId { }
    private sealed class FakeZoneFlareTrigger : FakeVanillaTriggerWithId
    {
        public override void TriggerEnter(object player) { }
    }
    private sealed class FakeExplicitPhysicsTrigger : FakeMonoBehaviour, IFakePhysicsTrigger
    {
        void IFakePhysicsTrigger.OnTriggerEnter(FakeCollider col) { }
        void IFakePhysicsTrigger.OnTriggerExit(FakeCollider col) { }
    }
    private sealed class FakeImplicitPhysicsTrigger : FakeMonoBehaviour, IFakePhysicsTrigger
    {
        public void OnTriggerEnter(FakeCollider col) { }
        public void OnTriggerExit(FakeCollider col) { }
    }
    private sealed class FakeShadowTriggerWithId : FakeVanillaTriggerWithId
    {
        private new void OnTriggerEnter(FakeCollider col) { }
    }
    private sealed class FakeStayTriggerWithId : FakeVanillaTriggerWithId
    {
        private void OnTriggerStay(FakeCollider col) { }
    }
    private sealed class FakeStandaloneEnterListener : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other) { }
    }
    private sealed class FakeStandaloneExitListener : FakeMonoBehaviour
    {
        private void OnTriggerExit(FakeCollider other) { }
    }
    private sealed class FakeParameterlessTrigger : FakeMonoBehaviour
    {
        private void OnTriggerEnter() { }
    }
    private sealed class FakeCoroutineTrigger : FakeMonoBehaviour
    {
        private System.Collections.IEnumerator OnTriggerEnter(FakeCollider other) { yield break; }
    }
    private sealed class FakeOverloadedTrigger : FakeMonoBehaviour
    {
        private void OnTriggerEnter(int customId) { }
        private void OnTriggerEnter(FakeCollider other) { }
    }
    private abstract class FakeAbstractConcreteTriggerBase : FakeMonoBehaviour
    {
        protected void OnTriggerStay(FakeCollider other) { }
    }
    private sealed class FakeDerivedFromAbstractBase : FakeAbstractConcreteTriggerBase { }
    private abstract class FakeAbstractMethodOnlyBase : FakeMonoBehaviour
    {
        protected abstract void OnTriggerEnter(FakeCollider other);
    }
    private sealed class FakeConcreteOverrideOfAbstract : FakeAbstractMethodOnlyBase
    {
        protected override void OnTriggerEnter(FakeCollider other) { }
    }
    private abstract class FakeGenericTriggerBase<T> : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeCollider other) { }
    }
    private abstract class FakeGenericParamBase<T> : FakeMonoBehaviour
    {
        protected void OnTriggerEnter(T other) { }
    }
    private sealed class FakeSubCollider : FakeGenericParamBase<FakeCollider> { }
    private sealed class FakeSubInt : FakeGenericParamBase<int> { }
    private sealed class FakeObjectParamTrigger : FakeMonoBehaviour
    {
        private void OnTriggerEnter(object other) { }
    }
    private sealed class FakeDerivedColliderTrigger : FakeMonoBehaviour
    {
        private void OnTriggerEnter(FakeDerivedCollider other) { }
    }
    private sealed class FakeAsyncVoidTrigger : FakeMonoBehaviour
    {
        private async void OnTriggerEnter(FakeCollider other)
        {
            await Task.Yield();
        }
    }
    private sealed class FakeNonColliderParamMono : FakeMonoBehaviour
    {
        private void OnTriggerEnter(string customEvent) { }
        private void OnTriggerStay(FakeCollider entered, FakeCollider trigger) { }
        private void OnTriggerExit(ref FakeCollider byRef) { }
    }
    private sealed class FakeStaticAndGenericOnlyMono : FakeMonoBehaviour
    {
        private static void OnTriggerEnter(FakeCollider other) { }
        private void OnTriggerEnter<T>(T value) { }
    }
    private sealed class FakeNonMonoWithTrigger
    {
        public void OnTriggerEnter(FakeCollider other) { }
    }

    private static void TestPhysicsTriggerPolicy()
    {
        Type mono = typeof(FakeMonoBehaviour);
        Type col = typeof(FakeCollider);
        static bool IsFakeAuditedBase(Type t) => t == typeof(FakeVanillaTriggerWithId);

        // Safe types (must NOT trigger false positives)
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeSalvageItemTrigger), mono, col, IsFakeAuditedBase, out bool f1) && !f1,
            "WTT-style TriggerWithId data subclass must not be flagged when vanilla base is audited");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeZoneFlareTrigger), mono, col, IsFakeAuditedBase, out bool f2) && !f2,
            "WTT-style TriggerWithId overriding TriggerEnter(player) must not be flagged when vanilla base is audited");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeExplicitPhysicsTrigger), mono, col, IsFakeAuditedBase, out _),
            "explicit IPhysicsTrigger implementation must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeNonColliderParamMono), mono, col, IsFakeAuditedBase, out _),
            "non-Collider, 2-arg, or ref-param methods must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeStaticAndGenericOnlyMono), mono, col, IsFakeAuditedBase, out _),
            "static or generic OnTriggerEnter must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeNonMonoWithTrigger), mono, col, IsFakeAuditedBase, out _),
            "non-MonoBehaviour POCO must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(IFakePhysicsTrigger), mono, col, IsFakeAuditedBase, out _),
            "interface must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(mono, mono, col, IsFakeAuditedBase, out _),
            "MonoBehaviour base itself must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeAbstractMethodOnlyBase), mono, col, IsFakeAuditedBase, out _),
            "unimplemented abstract method signature alone must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeDerivedColliderTrigger), mono, col, IsFakeAuditedBase, out _),
            "OnTriggerEnter(DerivedCollider) cannot receive base Collider and must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeSubInt), mono, col, IsFakeAuditedBase, out _),
            "closed generic TriggerBase<int> must not be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(null, mono, col, IsFakeAuditedBase, out _),
            "null type must not be flagged");

        // Real Unity PhysX trigger listeners (MUST be caught)
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeImplicitPhysicsTrigger), mono, col, IsFakeAuditedBase, out _),
            "implicit third-party IPhysicsTrigger on MonoBehaviour must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeShadowTriggerWithId), mono, col, IsFakeAuditedBase, out _),
            "TriggerWithId subclass shadowing OnTriggerEnter must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeStayTriggerWithId), mono, col, IsFakeAuditedBase, out _),
            "TriggerWithId subclass adding OnTriggerStay must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeStandaloneEnterListener), mono, col, IsFakeAuditedBase, out _),
            "standalone MonoBehaviour OnTriggerEnter must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeStandaloneExitListener), mono, col, IsFakeAuditedBase, out _),
            "standalone MonoBehaviour OnTriggerExit must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeParameterlessTrigger), mono, col, IsFakeAuditedBase, out _),
            "parameterless MonoBehaviour OnTriggerEnter() must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeCoroutineTrigger), mono, col, IsFakeAuditedBase, out _),
            "coroutine IEnumerator OnTriggerEnter(Collider) must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeAsyncVoidTrigger), mono, col, IsFakeAuditedBase, out _),
            "async void OnTriggerEnter(Collider) must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeObjectParamTrigger), mono, col, IsFakeAuditedBase, out _),
            "OnTriggerEnter(object) is assignable from Collider and must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeOverloadedTrigger), mono, col, IsFakeAuditedBase, out _),
            "overloaded OnTriggerEnter must be caught without AmbiguousMatchException");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeAbstractConcreteTriggerBase), mono, col, IsFakeAuditedBase, out _),
            "abstract MonoBehaviour base declaring concrete OnTriggerStay must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeDerivedFromAbstractBase), mono, col, IsFakeAuditedBase, out _),
            "derived subclass of non-audited abstract trigger base must be caught via BaseType walk");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeDerivedFromAbstractBase), mono, col, t => t == typeof(FakeAbstractConcreteTriggerBase), out _),
            "BaseType walk must stop at audited base types");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeConcreteOverrideOfAbstract), mono, col, IsFakeAuditedBase, out _),
            "concrete override of abstract OnTriggerEnter must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeGenericTriggerBase<>), mono, col, IsFakeAuditedBase, out _),
            "open generic MonoBehaviour base declaring OnTriggerEnter must be caught");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeSubCollider), mono, col, IsFakeAuditedBase, out _),
            "closed generic TriggerBase<Collider> subclass must be caught via BaseType walk");

        // Fail-closed colliderType == null fallback
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeStandaloneEnterListener), mono, null, IsFakeAuditedBase, out _),
            "null colliderType fallback catches 1-param OnTriggerEnter");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeParameterlessTrigger), mono, null, IsFakeAuditedBase, out _),
            "null colliderType fallback catches 0-param OnTriggerEnter");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(FakeNonColliderParamMono), mono, null, IsFakeAuditedBase, out _),
            "null colliderType fallback fails closed on any 1-param OnTriggerEnter");

        // Assembly-type array scan
        Type?[] safeAssembly =
        {
            null,
            typeof(FakeSalvageItemTrigger),
            typeof(FakeZoneFlareTrigger),
            typeof(FakeExplicitPhysicsTrigger),
            typeof(FakeNonColliderParamMono),
            typeof(FakeStaticAndGenericOnlyMono),
            typeof(FakeNonMonoWithTrigger),
            typeof(FakeDerivedColliderTrigger),
            typeof(FakeSubInt),
            typeof(IFakePhysicsTrigger),
        };
        Assert(PhysicsTriggerPolicy.FindDeclaredTriggerListener(safeAssembly, mono, col, IsFakeAuditedBase, out bool safeFailed) == null && !safeFailed,
            "assembly containing only WTT-like and non-Unity triggers returns null");

        Type?[] mixedWithAbstractBase =
        {
            null,
            typeof(FakeSalvageItemTrigger),
            typeof(FakeAbstractConcreteTriggerBase),
            typeof(FakeDerivedFromAbstractBase),
        };
        Assert(PhysicsTriggerPolicy.FindDeclaredTriggerListener(mixedWithAbstractBase, mono, col, IsFakeAuditedBase, out _) == typeof(FakeAbstractConcreteTriggerBase),
            "assembly with abstract MonoBehaviour trigger base returns that base type");

        Type?[] closedGenericOnly =
        {
            typeof(FakeSalvageItemTrigger),
            typeof(FakeSubCollider),
        };
        Assert(PhysicsTriggerPolicy.FindDeclaredTriggerListener(closedGenericOnly, mono, col, IsFakeAuditedBase, out _) == typeof(FakeSubCollider),
            "assembly with closed generic TriggerBase<Collider> subclass returns that subclass");

        // Harmony target method classification (MonoBehaviour OnTrigger* methods)
        const BindingFlags AnyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Assert(PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeStandaloneEnterListener).GetMethod("OnTriggerEnter", AnyInst), mono, col),
            "concrete MonoBehaviour.OnTriggerEnter(Collider) is a Unity trigger target");
        Assert(PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeParameterlessTrigger).GetMethod("OnTriggerEnter", AnyInst), mono, col),
            "parameterless MonoBehaviour.OnTriggerEnter() is a Unity trigger target");
        Assert(PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeObjectParamTrigger).GetMethod("OnTriggerEnter", AnyInst), mono, col),
            "MonoBehaviour.OnTriggerEnter(object) is a Unity trigger target");
        Assert(!PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeStaticAndGenericOnlyMono).GetMethod("OnTriggerEnter", BindingFlags.Static | BindingFlags.NonPublic), mono, col),
            "static OnTriggerEnter is not a Unity trigger target");
        Assert(!PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeNonMonoWithTrigger).GetMethod("OnTriggerEnter", AnyInst), mono, col),
            "non-MonoBehaviour OnTriggerEnter is not a Unity trigger target");
        Assert(!PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeAbstractMethodOnlyBase).GetMethod("OnTriggerEnter", AnyInst), mono, col),
            "abstract OnTriggerEnter is not a Unity trigger target");
        Assert(!PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeDerivedColliderTrigger).GetMethod("OnTriggerEnter", AnyInst), mono, col),
            "OnTriggerEnter(DerivedCollider) is not a Unity trigger target");
        Assert(!PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(typeof(FakeStandaloneEnterListener).GetConstructors()[0], mono, col),
            "constructor is not a Unity trigger target");

        // Known-safe audited Harmony trigger patch allowlist (Fika MineDirectional)
        Assert(PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch("MineDirectional", "OnTriggerEnter", "com.fika.core", "Fika.Core.Main.Patches.Mines.MineDirectional_OnTriggerEnter_Patch"),
            "Fika MineDirectional OnTriggerEnter patch is allowlisted");
        Assert(PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch("MineDirectional", "OnTriggerEnter", "Fika.Core", null),
            "Fika owner prefix on MineDirectional.OnTriggerEnter is allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch("MineDirectional", "OnTriggerEnter", "com.other.mod", "OtherMod.MinePatch"),
            "unknown mod patching MineDirectional.OnTriggerEnter must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch("DamageTrigger", "OnTriggerEnter", "com.fika.core", "Fika.Core.SomePatch"),
            "non-MineDirectional trigger patch must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeHarmonyTriggerPatch("MineDirectional", "OnTriggerStay", "com.fika.core", "Fika.Core.Main.Patches.Mines.MineDirectional_OnTriggerEnter_Patch"),
            "OnTriggerStay on MineDirectional must not be allowlisted");

        // Known-safe library trigger adapters (exact 3 sealed 3D types inside UniTask.dll only)
        Assert(PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger"),
            "UniTask AsyncTriggerEnterTrigger is allowlisted");
        Assert(PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("unitask", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerStayTrigger"),
            "UniTask AsyncTriggerStayTrigger is allowlisted case-insensitively on assembly name");
        Assert(PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerExitTrigger"),
            "UniTask AsyncTriggerExitTrigger is allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("SomeMod", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger"),
            "ILRepacked or spoofed AsyncTriggerEnterTrigger outside UniTask.dll must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType(null, "Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger"),
            "null assembly name must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger"),
            "empty assembly name must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", "MyMod.AsyncTriggerEnterTrigger"),
            "non-Cysharp AsyncTriggerEnterTrigger must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerCustomMod"),
            "prefix collision in Cysharp namespace must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger+NestedTrigger"),
            "nested type under AsyncTriggerEnterTrigger must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", "Cysharp.Threading.Tasks.Triggers.AsyncTriggerBase`1"),
            "open generic AsyncTriggerBase`1 must not be allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", ""), "empty library type name is not allowlisted");
        Assert(!PhysicsTriggerPolicy.IsKnownSafeLibraryTriggerType("UniTask", null), "null library type name is not allowlisted");

        // Consumer PE TypeRef/MemberRef predicates (detects real composition usage in third-party plugins)
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger"),
            "AsyncTriggerEnterTrigger TypeRef detected");
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerStayTrigger"),
            "AsyncTriggerStayTrigger TypeRef detected");
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerExitTrigger"),
            "AsyncTriggerExitTrigger TypeRef detected");
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.Triggers.IAsyncOnTriggerEnterHandler"),
            "IAsyncOnTriggerEnterHandler TypeRef detected");
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.Triggers.IAsyncOnTriggerStayHandler"),
            "IAsyncOnTriggerStayHandler TypeRef detected");
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.Triggers.IAsyncOnTriggerExitHandler"),
            "IAsyncOnTriggerExitHandler TypeRef detected");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnter2DTrigger"),
            "2D UniTask trigger TypeRef ignored");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference("Cysharp.Threading.Tasks.TriggerEvent`1"),
            "generic UniTask TriggerEvent`1 TypeRef ignored");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference(""), "empty TypeRef ignored");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerTypeReference(null), "null TypeRef ignored");

        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerExtensions", "GetAsyncTriggerEnterTrigger"),
            "GetAsyncTriggerEnterTrigger MemberRef detected");
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerExtensions", "GetAsyncTriggerStayTrigger"),
            "GetAsyncTriggerStayTrigger MemberRef detected");
        Assert(PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerExtensions", "GetAsyncTriggerExitTrigger"),
            "GetAsyncTriggerExitTrigger MemberRef detected");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerExtensions", "GetAsyncTriggerEnter2DTrigger"),
            "2D GetAsyncTriggerEnter2DTrigger MemberRef ignored");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference("Other.Extensions", "GetAsyncTriggerEnterTrigger"),
            "unrelated declaring type MemberRef ignored");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference(null, "GetAsyncTriggerEnterTrigger"), "null declaring type ignored");
        Assert(!PhysicsTriggerPolicy.IsUniTaskTriggerMemberReference("Cysharp.Threading.Tasks.Triggers.AsyncTriggerExtensions", ""), "empty member name ignored");

        Type utMono = typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerFixtureMonoBehaviour);
        Type utCol = typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerFixtureCollider);
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger), utMono, utCol, null, out _),
            "AsyncTriggerEnterTrigger inside a non-UniTask assembly (ILRepack/spoof) must still be flagged");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger), utMono, utCol, null, "UniTask", out bool utFail1) && !utFail1,
            "UniTask.dll AsyncTriggerEnterTrigger must not disable SkipUnusedHitTriggers");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerStayTrigger), utMono, utCol, null, "UniTask", out bool utFail2) && !utFail2,
            "UniTask.dll AsyncTriggerStayTrigger must not disable SkipUnusedHitTriggers");
        Assert(!PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerExitTrigger), utMono, utCol, null, "UniTask", out bool utFail3) && !utFail3,
            "UniTask.dll AsyncTriggerExitTrigger must not disable SkipUnusedHitTriggers");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerCustomMod), utMono, utCol, null, "UniTask", out _),
            "prefix-colliding AsyncTriggerCustomMod must still be flagged even if assemblyName is UniTask");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger.NestedTrigger), utMono, utCol, null, "UniTask", out _),
            "nested trigger type under AsyncTriggerEnterTrigger must still be flagged");
        Assert(PhysicsTriggerPolicy.DeclaresUnityTriggerCallback(typeof(global::EngineFixes.Tests.UniTaskDerivedFixture.ModCustomUniTaskBaseTrigger), utMono, utCol, null, out _),
            "third-party mod subclassing UniTask AsyncTriggerBase<T> with OnTriggerEnter must still be detected");

        MethodInfo utEnterMethod = typeof(global::Cysharp.Threading.Tasks.Triggers.AsyncTriggerEnterTrigger)
            .GetMethod("OnTriggerEnter", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert(PhysicsTriggerPolicy.IsUnityTriggerCallbackMethod(utEnterMethod, utMono, utCol),
            "Harmony patch scan must still flag patches targeting AsyncTriggerEnterTrigger.OnTriggerEnter");

        string physicsSrc = File.ReadAllText(Path.Combine(FindRepoRoot(), "Client", "Systems", "PhysicsFixes.cs"));
        Assert(Regex.Matches(physicsSrc, @"\bTryFindUniTaskTriggerReference\s*\(").Count >= 2,
            "PhysicsFixes must invoke TryFindUniTaskTriggerReference to detect composition-based UniTask trigger consumers");
    }

    private static void TestCullerBuildPolicy()
    {
        // Scene hierarchy DFS chunk expansion policy
        Assert(!CullerBuildPolicy.ShouldExpandSceneNode(0, 0), "leaf root must not expand");
        Assert(!CullerBuildPolicy.ShouldExpandSceneNode(-1, 10), "negative depth must not expand");
        Assert(CullerBuildPolicy.ShouldExpandSceneNode(0, 1), "depth 0 with children expands");
        Assert(CullerBuildPolicy.ShouldExpandSceneNode(1, 2), "depth 1 with children expands");
        Assert(!CullerBuildPolicy.ShouldExpandSceneNode(2, CullerBuildPolicy.Depth2ExpandChildThreshold), "depth 2 at threshold stays leaf chunk");
        Assert(CullerBuildPolicy.ShouldExpandSceneNode(2, CullerBuildPolicy.Depth2ExpandChildThreshold + 1), "depth 2 above threshold expands");
        Assert(!CullerBuildPolicy.ShouldExpandSceneNode(3, CullerBuildPolicy.Depth3ExpandChildThreshold), "depth 3 at threshold stays leaf chunk");
        Assert(CullerBuildPolicy.ShouldExpandSceneNode(3, CullerBuildPolicy.Depth3ExpandChildThreshold + 1), "depth 3 above threshold expands");
        Assert(!CullerBuildPolicy.ShouldExpandSceneNode(4, 10000), "depth 4+ never expands");

        // Warmup preset invariants (Aggressive / Balanced / Smooth + invalid fallback; TTL > 15 s deferral window)
        CullerWarmupProfile aggressive = CullerBuildPolicy.GetWarmupProfile(CullerWarmupMode.Aggressive);
        CullerWarmupProfile balanced = CullerBuildPolicy.GetWarmupProfile(CullerWarmupMode.Balanced);
        CullerWarmupProfile smooth = CullerBuildPolicy.GetWarmupProfile(CullerWarmupMode.Smooth);
        CullerWarmupProfile fallback = CullerBuildPolicy.GetWarmupProfile((CullerWarmupMode)99);

        Assert(aggressive.BuildDelaySeconds == 2f && aggressive.ShadowBuildForceCapSeconds == 17f && aggressive.BuildSliceMs == 5.0
            && aggressive.InitialDisableBudget == 750 && aggressive.InitialDisableBudgetMs == 3.0
            && aggressive.SteadyDisableBudget == 350 && aggressive.SteadyDisableBudgetMs == 1.5,
            "Aggressive warmup profile matches 2 s / 17 s / 5 ms / 750@3ms -> 350@1.5ms");
        Assert(balanced.BuildDelaySeconds == 5f && balanced.ShadowBuildForceCapSeconds == 20f && balanced.BuildSliceMs == 2.5
            && balanced.InitialDisableBudget == 350 && balanced.InitialDisableBudgetMs == 1.5
            && balanced.SteadyDisableBudget == 350 && balanced.SteadyDisableBudgetMs == 1.5,
            "Balanced warmup profile matches 5 s / 20 s / 2.5 ms / 350@1.5ms");
        Assert(smooth.BuildDelaySeconds == 8f && smooth.ShadowBuildForceCapSeconds == 23f && smooth.BuildSliceMs == 1.5
            && smooth.InitialDisableBudget == 200 && smooth.InitialDisableBudgetMs == 1.0
            && smooth.SteadyDisableBudget == 200 && smooth.SteadyDisableBudgetMs == 1.0,
            "Smooth warmup profile matches 8 s / 23 s / 1.5 ms / 200@1.0ms");
        Assert(fallback.BuildDelaySeconds == aggressive.BuildDelaySeconds && fallback.BuildSliceMs == aggressive.BuildSliceMs
            && fallback.InitialDisableBudget == aggressive.InitialDisableBudget && fallback.SteadyDisableBudget == aggressive.SteadyDisableBudget,
            "unknown CullerWarmupMode falls back safely to Aggressive");

        Assert(aggressive.BuildDelaySeconds < balanced.BuildDelaySeconds && balanced.BuildDelaySeconds < smooth.BuildDelaySeconds,
            "warmup delays increase monotonically Aggressive < Balanced < Smooth");
        Assert(aggressive.BuildSliceMs > balanced.BuildSliceMs && balanced.BuildSliceMs > smooth.BuildSliceMs,
            "warmup build slices decrease monotonically Aggressive > Balanced > Smooth");
        Assert(aggressive.InitialDisableBudget > balanced.InitialDisableBudget && balanced.InitialDisableBudget > smooth.InitialDisableBudget,
            "warmup initial disable budgets decrease monotonically Aggressive > Balanced > Smooth");

        foreach (CullerWarmupProfile p in new[] { aggressive, balanced, smooth })
        {
            float deferralWindow = p.ShadowBuildForceCapSeconds - p.BuildDelaySeconds;
            Assert(Math.Abs(deferralWindow - CullerBuildPolicy.ShadowBuildDeferralWindowSeconds) < 1e-4f,
                "every warmup profile preserves the 15 s Shadow force-cap deferral window");
            Assert(CullerBuildPolicy.SharedCacheTtlSeconds > deferralWindow,
                "shared LODGroup cache TTL must outlive every profile's Shadow build deferral window");
            Assert(p.InitialDisableBudget >= p.SteadyDisableBudget && p.SteadyDisableBudget > 0,
                "initial disable budget must be >= positive steady budget");
            Assert(p.InitialDisableBudgetMs >= p.SteadyDisableBudgetMs && p.SteadyDisableBudgetMs > 0.0,
                "initial disable time cap must be >= positive steady time cap");
        }

        // Hybrid count + wall-clock disable budget policy
        Assert(CullerBuildPolicy.ShouldStopDisableBudget(0, 350, 0, 15000), "stops immediately when count cap hits 0");
        Assert(CullerBuildPolicy.ShouldStopDisableBudget(-1, 350, 0, 15000), "stops on negative remaining count");
        Assert(!CullerBuildPolicy.ShouldStopDisableBudget(100, 0, 999999, 15000), "0 disables never triggers time cap");
        Assert(!CullerBuildPolicy.ShouldStopDisableBudget(100, 15, 999999, 15000), "only checks clock on 16-disable poll boundary");
        Assert(!CullerBuildPolicy.ShouldStopDisableBudget(100, 16, 14999, 15000), "continues below time cap on poll boundary");
        Assert(CullerBuildPolicy.ShouldStopDisableBudget(100, 16, 15000, 15000), "stops at exact time cap on 16-disable boundary");
        Assert(CullerBuildPolicy.ShouldStopDisableBudget(100, 32, 20000, 15000), "stops above time cap on 32-disable boundary");
        Assert(!CullerBuildPolicy.ShouldStopDisableBudget(100, 16, 20000, 0), "non-positive maxTicks disables time cap safely");

        // Raid-start build serialization between StaticLodCuller and ShadowCasterCuller
        float delay = aggressive.BuildDelaySeconds;
        float cap = aggressive.ShadowBuildForceCapSeconds;
        Assert(CullerBuildPolicy.ShouldDeferShadowBuild(true, false, 100f, cap), "active StaticLod build always defers Shadow build");
        Assert(CullerBuildPolicy.ShouldDeferShadowBuild(false, true, delay, cap), "pending StaticLod defers Shadow before force cap");
        Assert(!CullerBuildPolicy.ShouldDeferShadowBuild(false, true, cap, cap), "force cap releases pending deferral");
        Assert(!CullerBuildPolicy.ShouldDeferShadowBuild(false, false, delay, cap), "disabled/built StaticLod does not defer Shadow");
        Assert(!CullerBuildPolicy.ShouldDeferShadowBuild(false, true, float.NaN, cap), "NaN time fails open");

        // Raid-scoped LODGroup[] cache TTL expiry
        Assert(CullerBuildPolicy.IsSharedCacheExpired(-1f, delay), "unset cache is expired");
        Assert(!CullerBuildPolicy.IsSharedCacheExpired(delay, delay), "fresh cache at t=0 is valid");
        Assert(!CullerBuildPolicy.IsSharedCacheExpired(delay, delay + CullerBuildPolicy.SharedCacheTtlSeconds - 0.1f), "cache within TTL is valid");
        Assert(CullerBuildPolicy.IsSharedCacheExpired(delay, delay + CullerBuildPolicy.SharedCacheTtlSeconds), "cache at TTL expires");
        Assert(CullerBuildPolicy.IsSharedCacheExpired(delay, delay - 1f), "backward clock jump expires cache");
        Assert(CullerBuildPolicy.IsSharedCacheExpired(delay, float.NaN), "NaN clock expires cache");

        // Regression guard: raid-start culler and menu-video code must never re-introduce
        // un-yieldable global FindObjectsInactive.Include / FindObjectsOfType(..., true) scans.
        string systemsDir = Path.Combine(FindRepoRoot(), "Client", "Systems");
        foreach (string fileName in new[] { "RaidFixes.cs", "StaticLodCuller.cs", "ShadowCasterCuller.cs" })
        {
            string src = File.ReadAllText(Path.Combine(systemsDir, fileName));
            Assert(!src.Contains("FindObjectsInactive.Include", StringComparison.Ordinal),
                $"{fileName} must not call FindObjectsByType with FindObjectsInactive.Include");
            Assert(!Regex.IsMatch(src, @"FindObjectsOfType\s*<[^>]+>\s*\([^)]*true"),
                $"{fileName} must not call FindObjectsOfType(..., includeInactive: true)");
        }

        // Regression guard: ShadowCasterCuller DFS must invoke single-pass ClassifyMonoBehaviours
        // across all 3 DFS branches (declaration + 3 call sites), never re-introduce per-type
        // GetComponentsInChildren sweeps, clear its buffer before returning, and preserve
        // _initialDrainDone across mid-raid ShowAll() calls (only resetting on Clear()).
        string shadowSrc = File.ReadAllText(Path.Combine(systemsDir, "ShadowCasterCuller.cs"));
        Assert(Regex.Matches(shadowSrc, @"\bClassifyMonoBehaviours\s*\(").Count >= 4,
            "ShadowCasterCuller must declare and invoke ClassifyMonoBehaviours across all 3 DFS branches");
        Assert(!Regex.IsMatch(shadowSrc, @"GetComponentsInChildren\s*(?:<\s*(?:DisablerCullingObject|CullingObject|LampController|ControlledLampGroup|AreaLight)\s*>)?\s*\([^;]*(?:disabler|culling|lamp|controlledLamp|area)Buf", RegexOptions.IgnoreCase),
            "ShadowCasterCuller DFS must not run redundant per-type GetComponentsInChildren walks");
        Assert(Regex.IsMatch(shadowSrc, @"private static void ClassifyMonoBehaviours\b[\s\S]*?buffer\.Clear\(\);\s*\}"),
            "ClassifyMonoBehaviours must clear buffer before returning so no MonoBehaviour refs survive across yield");
        Match showAllMatch = Regex.Match(shadowSrc, @"public static void ShowAll\(\)[\s\S]*?\n    \}");
        Assert(showAllMatch.Success && !showAllMatch.Value.Contains("_initialDrainDone", StringComparison.Ordinal),
            "ShowAll() must not reset _initialDrainDone so mid-raid recovery stays on smooth pacing");
        Match clearMatch = Regex.Match(shadowSrc, @"public static void Clear\(\)[\s\S]*?\n    \}");
        Assert(clearMatch.Success && clearMatch.Value.Contains("_initialDrainDone = false;", StringComparison.Ordinal),
            "Clear() must reset _initialDrainDone on raid exit");
        Assert(shadowSrc.Contains("_buildScheduleAnchorUnscaled", StringComparison.Ordinal)
            && shadowSrc.Contains("goto CheckInitialDrain;", StringComparison.Ordinal),
            "ShadowCasterCuller must track a separate build-schedule anchor and latch _initialDrainDone on stationary frames");

        string lodSrc = File.ReadAllText(Path.Combine(systemsDir, "StaticLodCuller.cs"));
        Assert(lodSrc.Contains("_buildScheduleAnchorUnscaled", StringComparison.Ordinal),
            "StaticLodCuller must track a separate build-schedule anchor to prevent backwards timer jumps on F12 edits");

        string mipSrc = File.ReadAllText(Path.Combine(systemsDir, "MipStreamingFix.cs"));
        Assert(mipSrc.Contains("_lastDxgiBudgetRejected = dxgiBudgetRejected;", StringComparison.Ordinal)
            && mipSrc.Contains("totalTexCur/Des=", StringComparison.Ordinal)
            && Regex.IsMatch(mipSrc, @"private static void LogActiveBudgetStatus\b[\s\S]*?_loggedActiveOnce = true;"),
            "MipStreamingFix.LogActiveBudgetStatus must mark _loggedActiveOnce, label totalTexCur/Des, and reflect rejected DXGI fallback");
    }

    private static void TestSortedCellSplit()
    {
        // Edge cases with non-zero start offset (sentinels outside [start, start + count) must never be read)
        float[] edge = { float.NaN, 1f, 5f, 5f, 5f, 12f, float.PositiveInfinity, float.NaN };
        const int start = 1;
        const int count = 6;
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, 0, 0, 10f) == 0, "empty cell must stay 0");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 3, float.NaN) == 0, "NaN threshold must retreat to 0");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 3, float.NegativeInfinity) == 0, "-Inf threshold must retreat to 0");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 0, 1f) == 0, "exact min equality must stay 0 (strict <)");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 0, 5f) == 1, "threshold=5 excludes duplicate 5s");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 1, 5.001f) == 4, "threshold=5.001 crosses all duplicate 5s");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 4, float.PositiveInfinity) == 5, "+Inf metric stays unforced under +Inf threshold");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 5, 5f) == 1, "retreat across duplicate 5s lands at 1");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, -5, 6f) == 4, "negative split clamps cleanly");
        Assert(CullerBuildPolicy.StepSortedSplit(edge, start, count, 99, 6f) == 4, "overflow split clamps cleanly");

        // 10,000-step randomized differential parity test against naive O(N) linear scan,
        // including duplicate metrics, +Inf entries, externally-locked groups, and SetAllForced/Unforced transitions.
        var rng = new Random(0x5017C311);
        for (int trial = 0; trial < 20; trial++)
        {
            int n = 1 + rng.Next(64);
            int pad = 3;
            var metrics = new float[pad + n + pad];
            for (int i = 0; i < metrics.Length; i++)
                metrics[i] = float.NaN;

            var cellMetrics = new float[n];
            for (int i = 0; i < n; i++)
            {
                int kind = rng.Next(12);
                cellMetrics[i] = kind == 0
                    ? float.PositiveInfinity
                    : (kind <= 3 ? (1 + rng.Next(4)) * 10f : (float)(0.5 + rng.NextDouble() * 120.0));
            }
            Array.Sort(cellMetrics);
            Array.Copy(cellMetrics, 0, metrics, pad, n);

            var externLocked = new bool[n];
            for (int i = 0; i < n; i++)
                externLocked[i] = rng.Next(10) == 0;

            var fastForced = new byte[n];
            var refForced = new byte[n];
            int fastCount = 0;
            int refCount = 0;
            int split = 0;
            byte appliedState = 0; // 0 = Unforced, 1 = Forced, 2 = Mixed

            for (int step = 0; step < 500; step++)
            {
                int op = rng.Next(10);
                if (op == 0)
                {
                    // SetCellAllForced
                    if (appliedState != 1)
                    {
                        for (int i = split; i < n; i++)
                        {
                            if (fastForced[i] == 0 && !externLocked[i])
                            {
                                fastForced[i] = 1;
                                fastCount++;
                            }
                        }
                        split = n;
                        appliedState = 1;
                    }

                    for (int i = 0; i < n; i++)
                    {
                        if (refForced[i] == 0 && !externLocked[i])
                        {
                            refForced[i] = 1;
                            refCount++;
                        }
                    }
                }
                else if (op == 1)
                {
                    // SetCellAllUnforced
                    if (appliedState != 0)
                    {
                        for (int i = 0; i < split; i++)
                        {
                            if (fastForced[i] != 0)
                            {
                                fastForced[i] = 0;
                                fastCount--;
                            }
                        }
                        split = 0;
                        appliedState = 0;
                    }

                    for (int i = 0; i < n; i++)
                    {
                        if (refForced[i] != 0)
                        {
                            refForced[i] = 0;
                            refCount--;
                        }
                    }
                }
                else
                {
                    // ApplyCellPerGroupThreshold (mix of smooth drift, jumps, boundary values, NaN, +/-Inf)
                    float thresh;
                    int tKind = rng.Next(20);
                    if (tKind == 0) thresh = float.NaN;
                    else if (tKind == 1) thresh = float.NegativeInfinity;
                    else if (tKind == 2) thresh = float.PositiveInfinity;
                    else if (tKind <= 5) thresh = cellMetrics[rng.Next(n)];
                    else thresh = (float)(rng.NextDouble() * 140.0 - 5.0);

                    int oldSplit = split;
                    int newSplit = CullerBuildPolicy.StepSortedSplit(metrics, pad, n, oldSplit, thresh);
                    if (newSplit > oldSplit)
                    {
                        for (int i = oldSplit; i < newSplit; i++)
                        {
                            if (fastForced[i] == 0 && !externLocked[i])
                            {
                                fastForced[i] = 1;
                                fastCount++;
                            }
                        }
                    }
                    else if (newSplit < oldSplit)
                    {
                        for (int i = newSplit; i < oldSplit; i++)
                        {
                            if (fastForced[i] != 0)
                            {
                                fastForced[i] = 0;
                                fastCount--;
                            }
                        }
                    }
                    if (newSplit != oldSplit)
                    {
                        split = newSplit;
                        appliedState = newSplit == 0 ? (byte)0 : (newSplit == n ? (byte)1 : (byte)2);
                    }

                    // Reference O(N) scan
                    for (int i = 0; i < n; i++)
                    {
                        bool tooFar = cellMetrics[i] < thresh;
                        if (tooFar)
                        {
                            if (refForced[i] == 0 && !externLocked[i])
                            {
                                refForced[i] = 1;
                                refCount++;
                            }
                        }
                        else if (refForced[i] != 0)
                        {
                            refForced[i] = 0;
                            refCount--;
                        }
                    }
                }

                Assert(fastCount == refCount, $"trial={trial} step={step}: forcedCount mismatch fast={fastCount} ref={refCount}");
                for (int i = 0; i < n; i++)
                {
                    Assert(fastForced[i] == refForced[i],
                        $"trial={trial} step={step} i={i}: forced mismatch fast={fastForced[i]} ref={refForced[i]} split={split}");
                }
            }
        }

        // Transient external-lock invariant: if a group in [0, split) transiently fails TryForceCull
        // and unlocks later, split stays strictly conservative (never orphans forced bits) and heals
        // cleanly once split retreats past it and advances again.
        float[] tMetrics = { 5f, 10f, 20f };
        var tForced = new byte[3];
        int tSplit = CullerBuildPolicy.StepSortedSplit(tMetrics, 0, 3, 0, 15f);
        Assert(tSplit == 2, "advance past 5 and 10");
        tForced[0] = 1; // slot 0 succeeded; slot 1 transiently failed TryForceCull -> tForced[1] = 0
        int tRetreat = CullerBuildPolicy.StepSortedSplit(tMetrics, 0, 3, tSplit, 6f);
        Assert(tRetreat == 1, "retreat below 10");
        Assert(tForced[1] == 0, "transiently-unforced slot never gets over-unforced");
        int tAdvance = CullerBuildPolicy.StepSortedSplit(tMetrics, 0, 3, tRetreat, 15f);
        Assert(tAdvance == 2, "re-advancing retries slot 1 cleanly once unlocked");
    }

    private static void TestNativeCpuFeatures()
    {
        uint feat = EngineFixesCpuFeatures();
        bool hasAvx2 = (feat & 1u) != 0;
        bool hasSse41 = (feat & 2u) != 0;
        bool hasPopcnt = (feat & 4u) != 0;
        bool hasInvariantTsc = (feat & 8u) != 0;
        Console.WriteLine($"       EngineFixesCpuFeatures = 0x{feat:X} (AVX2={hasAvx2}, SSE4.1={hasSse41}, POPCNT={hasPopcnt}, InvariantTSC={hasInvariantTsc})");
        Assert((feat & ~15u) == 0, "unexpected reserved CPU feature bits");

        ulong tscPerUs1 = EngineFixesCalibrateTscPerUs();
        ulong tscPerUs2 = EngineFixesCalibrateTscPerUs();
        if (hasInvariantTsc)
        {
            Assert(tscPerUs1 >= 100UL && tscPerUs1 <= 20000UL, $"EngineFixesCalibrateTscPerUs out of range: {tscPerUs1}");
            Assert(tscPerUs2 == tscPerUs1, $"EngineFixesCalibrateTscPerUs must cache its result ({tscPerUs1} vs {tscPerUs2})");
            Console.WriteLine($"       EngineFixesCalibrateTscPerUs = {tscPerUs1} ticks/us");
        }
        else
        {
            Assert(tscPerUs1 == 0UL && tscPerUs2 == 0UL, $"Expected 0 ticks/us without InvariantTSC, got {tscPerUs1}");
        }
    }

    private static void TestNativeDxgiVramQuery()
    {
        int ok = EngineFixesQueryVramInfo(
            out ulong localUsage,
            out ulong localBudget,
            out ulong nonlocalUsage,
            out ulong nonlocalBudget,
            out ulong dedicatedVram);
        Assert(ok == 1, $"EngineFixesQueryVramInfo returned {ok}");
        Assert(localBudget > 0UL, "DXGI localBudget must be > 0");
        Assert(dedicatedVram > 0UL, "DXGI dedicatedVram must be > 0");

        // Fail-closed adapter match: bogus non-zero VendorId/DeviceId must return 0 (never guess another GPU)
        int miss = EngineFixesQueryVramInfoForAdapter(
            0xDEADu,
            0xBEEFu,
            out ulong missLocalUsage,
            out ulong missLocalBudget,
            out _,
            out _,
            out ulong missDedicated);
        Assert(miss == 0 && missLocalUsage == 0UL && missLocalBudget == 0UL && missDedicated == 0UL,
            "EngineFixesQueryVramInfoForAdapter must fail closed on non-matching VendorId/DeviceId");

        // Wildcard query still succeeds cleanly after a targeted miss
        int okAgain = EngineFixesQueryVramInfoForAdapter(0u, 0u, out _, out ulong budgetAgain, out _, out _, out _);
        Assert(okAgain == 1 && budgetAgain > 0UL, "EngineFixesQueryVramInfoForAdapter(0,0) succeeds after targeted miss");

        Console.WriteLine(
            $"       DXGI VRAM: local={localUsage / 1048576.0:F0}/{localBudget / 1048576.0:F0} MB, " +
            $"nonlocal={nonlocalUsage / 1048576.0:F0}/{nonlocalBudget / 1048576.0:F0} MB, " +
            $"dedicated={dedicatedVram / 1048576.0:F0} MB");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBatchEntry
    {
        public float DistSq;
        public byte Mip;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeBatchVec
    {
        public IntPtr Data;
        public ulong Reserved;
        public ulong Size;
        public ulong Capacity;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFinalMipEntry
    {
        public float DistSq;
        public byte CalculatedMip;
        public byte DesiredMip;
        public byte TargetMip;
        public byte Pad;
        public uint SortKey;
    }

    private static unsafe void TestNativeMipCombineParity()
    {
        bool hasAvx2 = (EngineFixesCpuFeatures() & 1u) != 0;
        var rng = new Random(0x41B0C0DE);
        const int batchCount = 37;
        const int texCount = 1031;

        var initial = new NativeFinalMipEntry[texCount];
        for (int i = 0; i < texCount; i++)
        {
            float d = i switch
            {
                0 => BitConverter.Int32BitsToSingle(0x00000000),      // +0.0
                1 => BitConverter.Int32BitsToSingle(unchecked((int)0x80000000)), // -0.0
                2 => BitConverter.Int32BitsToSingle(0x7FC00001),      // qNaN
                3 => 10f,
                4 => float.PositiveInfinity,
                _ => (float)(rng.NextDouble() * 50000.0),
            };
            initial[i] = new NativeFinalMipEntry
            {
                DistSq = d,
                CalculatedMip = (byte)rng.Next(256),
                DesiredMip = (byte)rng.Next(256),
                TargetMip = (byte)rng.Next(256),
                Pad = (byte)(0x5Au ^ (i & 0xFF)),
                SortKey = 0xCAFEBABEu ^ (uint)i,
            };
        }

        var batchArrays = new NativeBatchEntry[batchCount][];
        var batchHandles = new GCHandle[batchCount];
        var batchVecs = new NativeBatchVec[batchCount];
        try
        {
            for (int b = 0; b < batchCount; b++)
            {
                int n = b == 1 ? 0 : (b == 2 ? 515 : (b == 3 ? 7 : texCount));
                var arr = new NativeBatchEntry[n + 1];
                for (int i = 0; i < n; i++)
                {
                    float d = (b == 0 && i == 0) ? BitConverter.Int32BitsToSingle(unchecked((int)0x80000000))
                        : (b == 0 && i == 1) ? BitConverter.Int32BitsToSingle(0x00000000)
                        : (b == 0 && i == 2) ? 1f
                        : (b == 0 && i == 3) ? BitConverter.Int32BitsToSingle(0x7FC00002)
                        : (b == 0 && i == 4) ? float.NegativeInfinity
                        : (float)(rng.NextDouble() * 50000.0);
                    arr[i] = new NativeBatchEntry
                    {
                        DistSq = d,
                        Mip = (byte)rng.Next(256),
                        Pad0 = (byte)rng.Next(256),
                        Pad1 = (byte)rng.Next(256),
                        Pad2 = (byte)rng.Next(256),
                    };
                }
                batchArrays[b] = arr;
                batchHandles[b] = GCHandle.Alloc(arr, GCHandleType.Pinned);
                batchVecs[b] = new NativeBatchVec
                {
                    Data = b == 5 ? IntPtr.Zero : batchHandles[b].AddrOfPinnedObject(),
                    Size = (ulong)n,
                    Capacity = (ulong)n,
                };
            }

            // Reference scalar reduction matching vanilla Loop 2 (comiss(acc, batch); cmova)
            var expected = (NativeFinalMipEntry[])initial.Clone();
            for (int b = 0; b < batchCount; b++)
            {
                if (batchVecs[b].Data == IntPtr.Zero)
                    continue;
                int n = (int)Math.Min(batchVecs[b].Size, (ulong)texCount);
                NativeBatchEntry[] src = batchArrays[b];
                for (int i = 0; i < n; i++)
                {
                    if (expected[i].DistSq > src[i].DistSq)
                        expected[i].DistSq = src[i].DistSq;
                    if (src[i].Mip < expected[i].CalculatedMip)
                        expected[i].CalculatedMip = src[i].Mip;
                }
            }

            void VerifyKernel(string name, Action<IntPtr, ulong, ulong> kernel)
            {
                var actual = (NativeFinalMipEntry[])initial.Clone();
                byte* resultsBuf = stackalloc byte[0x70];
                for (int i = 0; i < 0x70; i++) resultsBuf[i] = 0;

                fixed (NativeBatchVec* pBatches = batchVecs)
                fixed (NativeFinalMipEntry* pFinal = actual)
                {
                    *(IntPtr*)(resultsBuf + 0x10) = (IntPtr)pBatches;
                    *(ulong*)(resultsBuf + 0x20) = (ulong)batchCount;
                    *(IntPtr*)(resultsBuf + 0x50) = (IntPtr)pFinal;
                    *(ulong*)(resultsBuf + 0x60) = (ulong)texCount;
                    kernel((IntPtr)resultsBuf, (ulong)batchCount, (ulong)texCount);
                }

                for (int i = 0; i < texCount; i++)
                {
                    int gotBits = BitConverter.SingleToInt32Bits(actual[i].DistSq);
                    int expBits = BitConverter.SingleToInt32Bits(expected[i].DistSq);
                    Assert(gotBits == expBits, $"{name} distSq mismatch at {i}: got=0x{gotBits:X8} exp=0x{expBits:X8}");
                    Assert(actual[i].CalculatedMip == expected[i].CalculatedMip,
                        $"{name} calculatedMip mismatch at {i}: got={actual[i].CalculatedMip} exp={expected[i].CalculatedMip}");
                    Assert(actual[i].DesiredMip == expected[i].DesiredMip
                        && actual[i].TargetMip == expected[i].TargetMip
                        && actual[i].Pad == expected[i].Pad
                        && actual[i].SortKey == expected[i].SortKey,
                        $"{name} clobbered untouched FinalMipEntry fields at {i}");
                }
            }

            VerifyKernel("SSE2", (p, b, t) => EngineFixesCombineMipBatchesSse2(p.ToPointer(), b, t));
            if (hasAvx2)
                VerifyKernel("AVX2", (p, b, t) => EngineFixesCombineMipBatchesAvx2(p.ToPointer(), b, t));
        }
        finally
        {
            for (int b = 0; b < batchCount; b++)
            {
                if (batchHandles[b].IsAllocated)
                    batchHandles[b].Free();
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ReturnIntDelegate();

    private static unsafe void TestNativePatchBytesSafeStress()
    {
        // Allocate executable page with function returning either 0x11111111 or 0x22222222
        IntPtr page = VirtualAlloc(IntPtr.Zero, (UIntPtr)4096, 0x3000, 0x40);
        Assert(page != IntPtr.Zero, "VirtualAlloc failed");
        try
        {
            // mov eax, 0x11111111; ret  vs  mov eax, 0x22222222; ret
            byte[] codeA = { 0xB8, 0x11, 0x11, 0x11, 0x11, 0xC3 };
            byte[] codeB = { 0xB8, 0x22, 0x22, 0x22, 0x22, 0xC3 };
            Marshal.Copy(codeA, 0, page, codeA.Length);

            var fn = Marshal.GetDelegateForFunctionPointer<ReturnIntDelegate>(page);
            Assert(fn() == 0x11111111, "initial call");

            int stop = 0;
            int torn = 0;
            long calls = 0;
            long heapOps = 0;
            using var ready = new CountdownEvent(5);
            var workers = new Thread[5];
            for (int w = 0; w < 4; w++)
            {
                workers[w] = new Thread(() =>
                {
                    ready.Signal();
                    long local = 0;
                    while (Volatile.Read(ref stop) == 0)
                    {
                        int v = fn();
                        if (v != 0x11111111 && v != 0x22222222)
                            Interlocked.Increment(ref torn);
                        local++;
                    }
                    Interlocked.Add(ref calls, local);
                });
                workers[w].Start();
            }

            // Dedicated heap-contention worker: continuously acquires/releases the Windows process
            // heap lock while PatchBytesSafe suspends sibling threads (guards against Toolhelp32
            // snapshot-while-suspended heap-lock deadlocks).
            workers[4] = new Thread(() =>
            {
                ready.Signal();
                long local = 0;
                while (Volatile.Read(ref stop) == 0)
                {
                    IntPtr mem = Marshal.AllocHGlobal(64 + (int)(local & 255));
                    Marshal.FreeHGlobal(mem);
                    local++;
                }
                Interlocked.Add(ref heapOps, local);
            });
            workers[4].Start();

            Assert(ready.Wait(TimeSpan.FromSeconds(5)), "stress workers failed to start in time");

            fixed (byte* pA = codeA)
            fixed (byte* pB = codeB)
            {
                for (int i = 0; i < 250; i++)
                {
                    byte* src = (i & 1) == 0 ? pB : pA;
                    int ok = EngineFixesPatchBytesSafe(page.ToPointer(), src, (UIntPtr)codeA.Length);
                    Assert(ok != 0, $"PatchBytesSafe failed on cycle {i}");
                }
            }

            Volatile.Write(ref stop, 1);
            foreach (var t in workers)
                Assert(t.Join(TimeSpan.FromSeconds(10)), "stress worker failed to exit");

            Console.WriteLine($"       250 stop-the-world patches across {calls:N0} concurrent calls + {heapOps:N0} heap ops -> torn={torn}");
            Assert(calls > 0, "expected reader workers to execute calls during patching");
            Assert(heapOps > 0, "expected heap worker to execute allocations during patching");
            Assert(torn == 0, $"detected {torn} torn reads");
        }
        finally
        {
            VirtualFree(page, UIntPtr.Zero, 0x8000);
        }
    }

    private static unsafe void TestNativePatchBytesSafeConcurrentAndChurn()
    {
        IntPtr page = VirtualAlloc(IntPtr.Zero, (UIntPtr)4096, 0x3000, 0x40);
        Assert(page != IntPtr.Zero, "VirtualAlloc failed");
        try
        {
            IntPtr siteA = page;
            IntPtr siteB = IntPtr.Add(page, 64);

            byte[] codeA1 = { 0xB8, 0x11, 0x11, 0x11, 0x11, 0xC3 };
            byte[] codeA2 = { 0xB8, 0x22, 0x22, 0x22, 0x22, 0xC3 };
            byte[] codeB1 = { 0xB8, 0x33, 0x33, 0x33, 0x33, 0xC3 };
            byte[] codeB2 = { 0xB8, 0x44, 0x44, 0x44, 0x44, 0xC3 };
            Marshal.Copy(codeA1, 0, siteA, codeA1.Length);
            Marshal.Copy(codeB1, 0, siteB, codeB1.Length);

            var fnA = Marshal.GetDelegateForFunctionPointer<ReturnIntDelegate>(siteA);
            var fnB = Marshal.GetDelegateForFunctionPointer<ReturnIntDelegate>(siteB);

            int stop = 0;
            int torn = 0;
            int patchFailed = 0;
            int patchesA = 0;
            int patchesB = 0;
            long calls = 0;
            long spawnedThreads = 0;

            using var ready = new CountdownEvent(5);
            var threads = new List<Thread>();

            // 2 reader threads continuously executing both patched sites
            for (int r = 0; r < 2; r++)
            {
                threads.Add(new Thread(() =>
                {
                    ready.Signal();
                    long local = 0;
                    while (Volatile.Read(ref stop) == 0)
                    {
                        int va = fnA();
                        if (va != 0x11111111 && va != 0x22222222)
                            Interlocked.Increment(ref torn);
                        int vb = fnB();
                        if (vb != 0x33333333 && vb != 0x44444444)
                            Interlocked.Increment(ref torn);
                        local += 2;
                    }
                    Interlocked.Add(ref calls, local);
                }));
            }

            // 1 thread-churn worker continuously spawning and joining short-lived OS threads
            threads.Add(new Thread(() =>
            {
                ready.Signal();
                while (Volatile.Read(ref stop) == 0)
                {
                    var transient = new Thread(() => Thread.SpinWait(64));
                    transient.Start();
                    transient.Join();
                    Interlocked.Increment(ref spawnedThreads);
                }
            }));

            // 2 concurrent patcher threads hammering EngineFixesPatchBytesSafe simultaneously
            // (exercises g_patch_lock serialization so simultaneous callers never deadlock)
            var patcherA = new Thread(() =>
            {
                ready.Signal();
                fixed (byte* p1 = codeA1)
                fixed (byte* p2 = codeA2)
                {
                    for (int i = 0; i < 80; i++)
                    {
                        byte* src = (i & 1) == 0 ? p2 : p1;
                        if (EngineFixesPatchBytesSafe(siteA.ToPointer(), src, (UIntPtr)codeA1.Length) == 0)
                            Interlocked.Increment(ref patchFailed);
                        else
                            Interlocked.Increment(ref patchesA);
                    }
                }
            });
            var patcherB = new Thread(() =>
            {
                ready.Signal();
                fixed (byte* p1 = codeB1)
                fixed (byte* p2 = codeB2)
                {
                    for (int i = 0; i < 80; i++)
                    {
                        byte* src = (i & 1) == 0 ? p2 : p1;
                        if (EngineFixesPatchBytesSafe(siteB.ToPointer(), src, (UIntPtr)codeB1.Length) == 0)
                            Interlocked.Increment(ref patchFailed);
                        else
                            Interlocked.Increment(ref patchesB);
                    }
                }
            });

            foreach (var t in threads) t.Start();
            patcherA.Start();
            patcherB.Start();

            Assert(ready.Wait(TimeSpan.FromSeconds(5)), "concurrent stress threads failed to start");
            Assert(patcherA.Join(TimeSpan.FromSeconds(15)), "concurrent patcherA deadlocked or timed out");
            Assert(patcherB.Join(TimeSpan.FromSeconds(15)), "concurrent patcherB deadlocked or timed out");

            Volatile.Write(ref stop, 1);
            foreach (var t in threads)
                Assert(t.Join(TimeSpan.FromSeconds(10)), "concurrent helper thread failed to exit");

            Console.WriteLine($"       160 concurrent dual-patcher cycles across {calls:N0} calls + {spawnedThreads:N0} churned threads -> failed={patchFailed}, torn={torn}");
            Assert(patchFailed == 0, $"{patchFailed} concurrent PatchBytesSafe calls failed");
            Assert(patchesA == 80 && patchesB == 80, $"expected 80+80 patches, got {patchesA}+{patchesB}");
            Assert(calls > 0, "expected reader calls > 0");
            Assert(spawnedThreads > 0, "expected thread churn > 0");
            Assert(torn == 0, $"detected {torn} torn reads under concurrent patching");
        }
        finally
        {
            VirtualFree(page, UIntPtr.Zero, 0x8000);
        }
    }

    private static uint QueryPageProtect(IntPtr address)
    {
        UIntPtr res = VirtualQuery(address, out MemoryBasicInformation mbi, (UIntPtr)Marshal.SizeOf<MemoryBasicInformation>());
        Assert(res != UIntPtr.Zero, $"VirtualQuery failed at 0x{address.ToInt64():X}");
        return mbi.Protect;
    }

    private static unsafe void TestNativePatchBytesBatchSafe()
    {
        // Two contiguous 4 KB pages so we exercise:
        //   - multiple ops on the same page (unique-page VirtualProtect deduplication)
        //   - a single 6-byte op straddling the 4096-byte page boundary
        //   - exact restoration of PAGE_EXECUTE_READ (0x20) after patching
        //   - rollback of unprotected pages when another op in the batch targets an invalid address
        //   - fail-closed rejection of null/zero/overlapping batches
        //   - concurrent readers + VM-churn thread (VirtualAlloc/VirtualProtect/VirtualFree)
        const uint PageExecuteRead = 0x20;
        IntPtr pages = VirtualAlloc(IntPtr.Zero, (UIntPtr)8192, 0x3000, 0x40);
        Assert(pages != IntPtr.Zero, "VirtualAlloc(8192) failed");
        try
        {
            IntPtr page0 = pages;
            IntPtr page1 = IntPtr.Add(pages, 4096);
            IntPtr site0 = page0;                  // page 0
            IntPtr site1 = IntPtr.Add(page0, 64);  // page 0 (shared page with site0)
            IntPtr site2 = IntPtr.Add(page0, 4093); // straddles page 0 -> page 1 (3B + 3B)
            IntPtr site3 = IntPtr.Add(page1, 64);  // page 1

            byte[] a0 = { 0xB8, 0x10, 0x00, 0x00, 0x00, 0xC3 };
            byte[] b0 = { 0xB8, 0x11, 0x00, 0x00, 0x00, 0xC3 };
            byte[] a1 = { 0xB8, 0x20, 0x00, 0x00, 0x00, 0xC3 };
            byte[] b1 = { 0xB8, 0x21, 0x00, 0x00, 0x00, 0xC3 };
            byte[] a2 = { 0xB8, 0x30, 0x00, 0x00, 0x00, 0xC3 };
            byte[] b2 = { 0xB8, 0x31, 0x00, 0x00, 0x00, 0xC3 };
            byte[] a3 = { 0xB8, 0x40, 0x00, 0x00, 0x00, 0xC3 };
            byte[] b3 = { 0xB8, 0x41, 0x00, 0x00, 0x00, 0xC3 };

            Marshal.Copy(a0, 0, site0, a0.Length);
            Marshal.Copy(a1, 0, site1, a1.Length);
            Marshal.Copy(a2, 0, site2, a2.Length);
            Marshal.Copy(a3, 0, site3, a3.Length);

            // Switch both pages to strict RX (0x20) to verify pre-suspend RWX and post-resume RX restore.
            Assert(VirtualProtect(pages, (UIntPtr)8192, PageExecuteRead, out _), "VirtualProtect(RX) failed");
            Assert(QueryPageProtect(page0) == PageExecuteRead && QueryPageProtect(page1) == PageExecuteRead,
                "expected initial PAGE_EXECUTE_READ on both pages");

            var fn0 = Marshal.GetDelegateForFunctionPointer<ReturnIntDelegate>(site0);
            var fn1 = Marshal.GetDelegateForFunctionPointer<ReturnIntDelegate>(site1);
            var fn2 = Marshal.GetDelegateForFunctionPointer<ReturnIntDelegate>(site2);
            var fn3 = Marshal.GetDelegateForFunctionPointer<ReturnIntDelegate>(site3);
            Assert(fn0() == 0x10 && fn1() == 0x20 && fn2() == 0x30 && fn3() == 0x40, "initial batch site values");

            // 1. Fail-closed input validation (null, zero, per-op invalid fields, wraparound, overlapping, invalid page rollback)
            Assert(EngineFixesPatchBytesBatchSafe(null, UIntPtr.Zero) == 0, "null/zero batch must fail");
            fixed (byte* pB0 = b0)
            fixed (byte* pB1 = b1)
            {
                NativePatchOp* badOp = stackalloc NativePatchOp[1];
                badOp[0] = new NativePatchOp { Target = IntPtr.Zero, Bytes = (IntPtr)pB0, Length = (UIntPtr)6 };
                Assert(EngineFixesPatchBytesBatchSafe(badOp, (UIntPtr)1) == 0, "null Target must fail closed");
                badOp[0] = new NativePatchOp { Target = site0, Bytes = IntPtr.Zero, Length = (UIntPtr)6 };
                Assert(EngineFixesPatchBytesBatchSafe(badOp, (UIntPtr)1) == 0, "null Bytes must fail closed");
                badOp[0] = new NativePatchOp { Target = site0, Bytes = (IntPtr)pB0, Length = UIntPtr.Zero };
                Assert(EngineFixesPatchBytesBatchSafe(badOp, (UIntPtr)1) == 0, "zero Length must fail closed");
                badOp[0] = new NativePatchOp { Target = new IntPtr(unchecked((long)ulong.MaxValue - 2)), Bytes = (IntPtr)pB0, Length = (UIntPtr)6 };
                Assert(EngineFixesPatchBytesBatchSafe(badOp, (UIntPtr)1) == 0, "target+len wraparound must fail closed");

                NativePatchOp* overlap = stackalloc NativePatchOp[2];
                overlap[0] = new NativePatchOp { Target = site0, Bytes = (IntPtr)pB0, Length = (UIntPtr)b0.Length };
                overlap[1] = new NativePatchOp { Target = IntPtr.Add(site0, 3), Bytes = (IntPtr)pB1, Length = (UIntPtr)b1.Length };
                Assert(EngineFixesPatchBytesBatchSafe(overlap, (UIntPtr)2) == 0, "overlapping ops must fail closed");
                Assert(fn0() == 0x10, "overlapping failure must write 0 bytes");
                Assert(QueryPageProtect(page0) == PageExecuteRead, "overlapping failure must preserve RX");

                NativePatchOp* badPage = stackalloc NativePatchOp[2];
                badPage[0] = new NativePatchOp { Target = site0, Bytes = (IntPtr)pB0, Length = (UIntPtr)b0.Length };
                badPage[1] = new NativePatchOp { Target = new IntPtr(0x1000), Bytes = (IntPtr)pB1, Length = (UIntPtr)b1.Length };
                Assert(EngineFixesPatchBytesBatchSafe(badPage, (UIntPtr)2) == 0, "unmapped target op must fail closed");
                Assert(fn0() == 0x10, "unmapped target failure must write 0 bytes to valid op");
                Assert(QueryPageProtect(page0) == PageExecuteRead, "unmapped target failure must roll back page0 protection to RX");
            }

            // 2. Multi-threaded stress: 4 readers across all 4 sites + 1 VM/heap churn worker
            int stop = 0;
            int torn = 0;
            long calls = 0;
            long vmOps = 0;
            using var ready = new CountdownEvent(5);
            var workers = new Thread[5];

            for (int w = 0; w < 4; w++)
            {
                workers[w] = new Thread(() =>
                {
                    ready.Signal();
                    long local = 0;
                    while (Volatile.Read(ref stop) == 0)
                    {
                        int v0 = fn0();
                        int v1 = fn1();
                        int v2 = fn2();
                        int v3 = fn3();
                        if ((v0 != 0x10 && v0 != 0x11)
                            || (v1 != 0x20 && v1 != 0x21)
                            || (v2 != 0x30 && v2 != 0x31)
                            || (v3 != 0x40 && v3 != 0x41))
                        {
                            Interlocked.Increment(ref torn);
                        }
                        local += 4;
                    }
                    Interlocked.Add(ref calls, local);
                });
                workers[w].Start();
            }

            workers[4] = new Thread(() =>
            {
                ready.Signal();
                long local = 0;
                while (Volatile.Read(ref stop) == 0)
                {
                    IntPtr tmp = VirtualAlloc(IntPtr.Zero, (UIntPtr)4096, 0x3000, 0x04);
                    if (tmp != IntPtr.Zero)
                    {
                        VirtualProtect(tmp, (UIntPtr)4096, PageExecuteRead, out _);
                        VirtualFree(tmp, UIntPtr.Zero, 0x8000);
                    }
                    IntPtr hmem = Marshal.AllocHGlobal(128);
                    Marshal.FreeHGlobal(hmem);
                    local++;
                }
                Interlocked.Add(ref vmOps, local);
            });
            workers[4].Start();

            Assert(ready.Wait(TimeSpan.FromSeconds(5)), "batch stress workers failed to start");

            fixed (byte* pA0 = a0)
            fixed (byte* pB0 = b0)
            fixed (byte* pA1 = a1)
            fixed (byte* pB1 = b1)
            fixed (byte* pA2 = a2)
            fixed (byte* pB2 = b2)
            fixed (byte* pA3 = a3)
            fixed (byte* pB3 = b3)
            {
                NativePatchOp* batchOps = stackalloc NativePatchOp[4];
                for (int i = 0; i < 200; i++)
                {
                    bool toB = (i & 1) == 0;
                    batchOps[0] = new NativePatchOp { Target = site0, Bytes = (IntPtr)(toB ? pB0 : pA0), Length = (UIntPtr)6 };
                    batchOps[1] = new NativePatchOp { Target = site1, Bytes = (IntPtr)(toB ? pB1 : pA1), Length = (UIntPtr)6 };
                    batchOps[2] = new NativePatchOp { Target = site2, Bytes = (IntPtr)(toB ? pB2 : pA2), Length = (UIntPtr)6 };
                    batchOps[3] = new NativePatchOp { Target = site3, Bytes = (IntPtr)(toB ? pB3 : pA3), Length = (UIntPtr)6 };

                    int ok = EngineFixesPatchBytesBatchSafe(batchOps, (UIntPtr)4);
                    Assert(ok != 0, $"PatchBytesBatchSafe failed on cycle {i}");
                }
            }

            Volatile.Write(ref stop, 1);
            foreach (var t in workers)
                Assert(t.Join(TimeSpan.FromSeconds(10)), "batch stress worker failed to exit");

            Assert(fn0() == 0x10 && fn1() == 0x20 && fn2() == 0x30 && fn3() == 0x40, "final restored batch values");
            Assert(QueryPageProtect(page0) == PageExecuteRead && QueryPageProtect(page1) == PageExecuteRead,
                $"expected PAGE_EXECUTE_READ restored on both pages, got 0x{QueryPageProtect(page0):X} / 0x{QueryPageProtect(page1):X}");
            Console.WriteLine($"       200 4-site cross-page batches across {calls:N0} calls + {vmOps:N0} VM/heap ops -> torn={torn}, RX restored");
            Assert(calls > 0 && vmOps > 0, "expected reader and VM-churn activity");
            Assert(torn == 0, $"detected {torn} torn reads in batch stress");

            // 3. Concurrent dual-batcher threads on shared RX pages (verifies g_patch_lock protects oldProtect save/restore)
            int dualFail = 0;
            using var dualReady = new CountdownEvent(2);
            var batcherA = new Thread(() =>
            {
                dualReady.Signal();
                fixed (byte* pA0 = a0)
                fixed (byte* pB0 = b0)
                fixed (byte* pA2 = a2)
                fixed (byte* pB2 = b2)
                {
                    NativePatchOp* opsA = stackalloc NativePatchOp[2];
                    for (int i = 0; i < 60; i++)
                    {
                        bool toB = (i & 1) == 0;
                        opsA[0] = new NativePatchOp { Target = site0, Bytes = (IntPtr)(toB ? pB0 : pA0), Length = (UIntPtr)6 };
                        opsA[1] = new NativePatchOp { Target = site2, Bytes = (IntPtr)(toB ? pB2 : pA2), Length = (UIntPtr)6 };
                        if (EngineFixesPatchBytesBatchSafe(opsA, (UIntPtr)2) == 0)
                            Interlocked.Increment(ref dualFail);
                    }
                }
            });
            var batcherB = new Thread(() =>
            {
                dualReady.Signal();
                fixed (byte* pA1 = a1)
                fixed (byte* pB1 = b1)
                fixed (byte* pA3 = a3)
                fixed (byte* pB3 = b3)
                {
                    NativePatchOp* opsB = stackalloc NativePatchOp[2];
                    for (int i = 0; i < 60; i++)
                    {
                        bool toB = (i & 1) == 0;
                        opsB[0] = new NativePatchOp { Target = site1, Bytes = (IntPtr)(toB ? pB1 : pA1), Length = (UIntPtr)6 };
                        opsB[1] = new NativePatchOp { Target = site3, Bytes = (IntPtr)(toB ? pB3 : pA3), Length = (UIntPtr)6 };
                        if (EngineFixesPatchBytesBatchSafe(opsB, (UIntPtr)2) == 0)
                            Interlocked.Increment(ref dualFail);
                    }
                }
            });
            batcherA.Start();
            batcherB.Start();
            Assert(dualReady.Wait(TimeSpan.FromSeconds(5)), "dual batchers failed to start");
            Assert(batcherA.Join(TimeSpan.FromSeconds(15)) && batcherB.Join(TimeSpan.FromSeconds(15)), "dual batchers timed out");
            Assert(dualFail == 0, $"dual RX batchers failed {dualFail} times");
            Assert(QueryPageProtect(page0) == PageExecuteRead && QueryPageProtect(page1) == PageExecuteRead,
                "dual RX batchers corrupted restored page protection");

            // 4. >128 unique pages (140 pages) exercising HeapAlloc/HeapReAlloc/HeapFree page-table growth
            //    and mixed initial protections (even pages RX, odd pages RWX) restored identically.
            const int ManyPages = 140;
            const uint PageExecuteReadWrite = 0x40;
            IntPtr bigBlock = VirtualAlloc(IntPtr.Zero, (UIntPtr)(ManyPages * 4096), 0x3000, PageExecuteReadWrite);
            Assert(bigBlock != IntPtr.Zero, "VirtualAlloc(140 pages) failed");
            try
            {
                for (int p = 0; p < ManyPages; p++)
                {
                    IntPtr pg = IntPtr.Add(bigBlock, p * 4096);
                    Marshal.WriteByte(pg, 0, 0x90);
                    Marshal.WriteByte(pg, 1, 0xC3);
                    if ((p & 1) == 0)
                        Assert(VirtualProtect(pg, (UIntPtr)4096, PageExecuteRead, out _), $"VirtualProtect(RX) failed on page {p}");
                }

                byte[] patchTwo = { 0xCC, 0xC3 };
                fixed (byte* pTwo = patchTwo)
                {
                    var opsMany = new NativePatchOp[ManyPages];
                    for (int p = 0; p < ManyPages; p++)
                    {
                        opsMany[p] = new NativePatchOp
                        {
                            Target = IntPtr.Add(bigBlock, p * 4096),
                            Bytes = (IntPtr)pTwo,
                            Length = (UIntPtr)2,
                        };
                    }
                    fixed (NativePatchOp* pMany = opsMany)
                    {
                        Assert(EngineFixesPatchBytesBatchSafe(pMany, (UIntPtr)ManyPages) != 0, "140-page batch failed");
                    }
                }

                for (int p = 0; p < ManyPages; p++)
                {
                    IntPtr pg = IntPtr.Add(bigBlock, p * 4096);
                    Assert(Marshal.ReadByte(pg, 0) == 0xCC && Marshal.ReadByte(pg, 1) == 0xC3, $"140-page byte mismatch at page {p}");
                    uint expectedProt = (p & 1) == 0 ? PageExecuteRead : PageExecuteReadWrite;
                    uint actualProt = QueryPageProtect(pg);
                    Assert(actualProt == expectedProt, $"140-page protection mismatch on page {p}: expected 0x{expectedProt:X}, got 0x{actualProt:X}");
                }
            }
            finally
            {
                VirtualFree(bigBlock, UIntPtr.Zero, 0x8000);
            }
        }
        finally
        {
            VirtualFree(pages, UIntPtr.Zero, 0x8000);
        }
    }

    private static unsafe void TestNativeLodCullParity()
    {
        var rng = new Random(0xC0FFEE);
        const int n = 131; // non-multiple of 4 to test SIMD + scalar tail
        float[] centers = new float[n * 3];
        float[] radii = new float[n];
        float[] planes =
        {
            1f, 0f, 0.2f, 5f,
            -1f, 0f, 0.2f, 5f,
            0f, 1f, 0.2f, 4f,
            0f, -1f, 0.2f, 4f
        };

        for (int i = 0; i < n; i++)
        {
            centers[i * 3 + 0] = (float)(rng.NextDouble() * 400.0 - 200.0);
            centers[i * 3 + 1] = (float)(rng.NextDouble() * 100.0 - 50.0);
            centers[i * 3 + 2] = (float)(rng.NextDouble() * 400.0 - 100.0);
            radii[i] = (float)(rng.NextDouble() * 30.0 + 1.0);
        }
        // Inject NaN & +Inf edge cells
        centers[0] = float.NaN;
        radii[1] = float.PositiveInfinity;

        float[] gotNear = new float[n];
        byte[] gotFlags = new byte[n];

        const float eyeX = 3f, eyeY = 2f, eyeZ = -5f;
        const float showM = 1.5f, hideM = 4f, hideS = 0.05f, keepD = 60f;

        fixed (float* pC = centers)
        fixed (float* pR = radii)
        fixed (float* pP = planes)
        fixed (float* pN = gotNear)
        fixed (byte* pF = gotFlags)
        {
            EngineFixesClassifyLodCells(n, pC, pR, pP, eyeX, eyeY, eyeZ, showM, hideM, hideS, keepD, pN, pF);
        }

        for (int i = 0; i < n; i++)
        {
            float cx = centers[i * 3 + 0], cy = centers[i * 3 + 1], cz = centers[i * 3 + 2];
            float r = radii[i];
            float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
            float dist = MathF.Sqrt((dx * dx + dy * dy) + dz * dz);
            float near = dist - r;

            if (float.IsNaN(near))
                Assert(float.IsNaN(gotNear[i]), $"cell {i} expected NaN");
            else if (float.IsInfinity(near))
                Assert(float.IsInfinity(gotNear[i]) && MathF.Sign(near) == MathF.Sign(gotNear[i]), $"cell {i} inf mismatch");
            else
                Assert(MathF.Abs(gotNear[i] - near) <= 1e-4f, $"cell {i} near mismatch {gotNear[i]} vs {near}");

            float d0 = ((planes[0] * cx + planes[1] * cy) + planes[2] * cz) + planes[3];
            float d1 = ((planes[4] * cx + planes[5] * cy) + planes[6] * cz) + planes[7];
            float d2 = ((planes[8] * cx + planes[9] * cy) + planes[10] * cz) + planes[11];
            float d3 = ((planes[12] * cx + planes[13] * cy) + planes[14] * cz) + planes[15];
            float negShow = -(r + showM);
            float negHide = -((r + hideM) + hideS * dist);
            byte expFlags = 0;
            if (d0 >= negShow && d1 >= negShow && d2 >= negShow && d3 >= negShow) expFlags |= 1;
            if (d0 >= negHide && d1 >= negHide && d2 >= negHide && d3 >= negHide) expFlags |= 2;
            if (near <= keepD) expFlags |= 4;
            Assert(gotFlags[i] == expFlags, $"cell {i} lod flags mismatch {gotFlags[i]} vs {expFlags}");
        }

        fixed (float* pC = centers)
        fixed (float* pR = radii)
        fixed (float* pP = planes)
        fixed (float* pN = gotNear)
        fixed (byte* pF = gotFlags)
        {
            EngineFixesClassifyOpticCells(n, pC, pR, pP, eyeX, eyeY, eyeZ, 2.5f, keepD, pN, pF);
        }

        for (int i = 0; i < n; i++)
        {
            float cx = centers[i * 3 + 0], cy = centers[i * 3 + 1], cz = centers[i * 3 + 2];
            float r = radii[i];
            float dx = cx - eyeX, dy = cy - eyeY, dz = cz - eyeZ;
            float dist = MathF.Sqrt((dx * dx + dy * dy) + dz * dz);
            float near = dist - r;
            float d0 = ((planes[0] * cx + planes[1] * cy) + planes[2] * cz) + planes[3];
            float d1 = ((planes[4] * cx + planes[5] * cy) + planes[6] * cz) + planes[7];
            float d2 = ((planes[8] * cx + planes[9] * cy) + planes[10] * cz) + planes[11];
            float d3 = ((planes[12] * cx + planes[13] * cy) + planes[14] * cz) + planes[15];
            float negScope = -(r + 2.5f);
            byte expFlags = 0;
            if (d0 >= negScope && d1 >= negScope && d2 >= negScope && d3 >= negScope) expFlags |= 1;
            if (near <= keepD) expFlags |= 4;
            Assert(gotFlags[i] == expFlags, $"cell {i} optic flags mismatch {gotFlags[i]} vs {expFlags}");
        }
    }

    private static string FindRepoRoot()
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8; i++)
        {
            if (File.Exists(Path.Combine(dir, "Directory.Build.props")) &&
                Directory.Exists(Path.Combine(dir, "Client")))
                return dir;
            dir = Path.GetDirectoryName(dir) ?? dir;
        }
        throw new Exception("Could not locate EngineFixes repo root");
    }

    private static void TestBepInExConfigKeys()
    {
        string settingsPath = Path.Combine(FindRepoRoot(), "Client", "Config", "Settings.cs");
        string src = File.ReadAllText(settingsPath);
        char[] forbidden = { '=', '\n', '\t', '\\', '"', '\'', '[', ']' };

        int sectionCount = 0;
        foreach (Match m in Regex.Matches(src, @"public const string Section\w+\s*=\s*""([^""]+)"";"))
        {
            string val = m.Groups[1].Value;
            Assert(val == val.Trim(), $"Leading/trailing whitespace in section '{val}'");
            Assert(val.IndexOfAny(forbidden) < 0, $"Forbidden char in section '{val}'");
            sectionCount++;
        }
        Assert(sectionCount == 9, $"Expected 9 config sections, found {sectionCount}");

        int totalBindCalls = Regex.Matches(src, @"\bBind(?:Standard|Advanced)\(config,").Count;
        int keyCount = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenOrders = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(src, @"Bind(?:Standard|Advanced)\(config,\s*(Section\w+),\s*""([^""]+)""[\s\S]*?"",\s*(\d+)\s*(?:,\s*new\s+AcceptableValueRange|\))"))
        {
            string sec = m.Groups[1].Value;
            string key = m.Groups[2].Value;
            string order = m.Groups[3].Value;
            Assert(key == key.Trim(), $"Leading/trailing whitespace in key '{key}'");
            Assert(key.IndexOfAny(forbidden) < 0, $"Forbidden char in key '{key}'");
            Assert(seen.Add(sec + "|" + key), $"Duplicate config key '{sec} / {key}'");
            Assert(seenOrders.Add(sec + "|" + order), $"Duplicate Order {order} in {sec} (key '{key}')");
            keyCount++;
        }
        // Guard against ConfigurationManager Utils.ToProperCase splitting consecutive uppercase letters (e.g. "CPU" -> "C P U")
        foreach (Match enumMatch in Regex.Matches(src, @"public enum (\w+)\s*\{([\s\S]*?)\}"))
        {
            string enumName = enumMatch.Groups[1].Value;
            string body = enumMatch.Groups[2].Value;
            foreach (Match member in Regex.Matches(body, @"(?:\[Description\(""([^""]+)""\)\]\s*)?(\b[A-Za-z_]\w*)\s*=\s*\d+"))
            {
                string desc = member.Groups[1].Value;
                string memberName = member.Groups[2].Value;
                bool hasConsecutiveUpper = Regex.IsMatch(memberName, @"[A-Z]{2,}");
                Assert(!hasConsecutiveUpper || !string.IsNullOrEmpty(desc),
                    $"Enum member {enumName}.{memberName} has consecutive uppercase letters and needs [Description(...)] for ConfigurationManager");
            }
        }
        Console.WriteLine($"       Validated {sectionCount} sections and {keyCount} unique BepInEx config keys (0 forbidden chars, 0 duplicate Orders)");
        Assert(keyCount == totalBindCalls, $"Config regex missed Bind calls: matched={keyCount}, totalBindCalls={totalBindCalls}");
        Assert(keyCount >= 40, $"Expected >= 40 config keys, found {keyCount}");
    }

    private static void TestBuildVerifierPeConstants()
    {
        string bvPath = Path.Combine(FindRepoRoot(), "Client", "Core", "BuildVerifier.cs");
        string src = File.ReadAllText(bvPath);

        string ParseStringConst(string name)
        {
            Match m = Regex.Match(src, $@"public const string {name}\s*=\s*""([^""]+)"";");
            Assert(m.Success, $"Missing string constant {name} in BuildVerifier.cs");
            return m.Groups[1].Value;
        }

        uint ParseHexUIntConst(string name)
        {
            Match m = Regex.Match(src, $@"public const uint {name}\s*=\s*0x([0-9A-Fa-f]+)u?;");
            Assert(m.Success, $"Missing hex uint constant {name} in BuildVerifier.cs");
            return Convert.ToUInt32(m.Groups[1].Value, 16);
        }

        string expUnityPdb = ParseStringConst("ExpectedUnityPlayerPdbId");
        uint expUnitySize = ParseHexUIntConst("ExpectedUnityPlayerImageSize");
        uint expUnityStamp = ParseHexUIntConst("ExpectedUnityPlayerTimeDateStamp");
        string expMonoPdb = ParseStringConst("ExpectedMonoBdwgcPdbId");
        uint expMonoSize = ParseHexUIntConst("ExpectedMonoBdwgcImageSize");
        uint expMonoStamp = ParseHexUIntConst("ExpectedMonoBdwgcTimeDateStamp");
        string expMetaPdb = ParseStringConst("ExpectedMetaXrAudioPdbId");
        uint expMetaSize = ParseHexUIntConst("ExpectedMetaXrAudioImageSize");
        uint expMetaStamp = ParseHexUIntConst("ExpectedMetaXrAudioTimeDateStamp");

        string sptPath = ResolveSptPath();
        string unityPath = Path.Combine(sptPath, "UnityPlayer.dll");
        string monoPath = Path.Combine(sptPath, "MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll");
        string metaPath = Path.Combine(sptPath, "EscapeFromTarkov_Data", "Plugins", "x86_64", "MetaXRAudioUnity.dll");
        if (!File.Exists(unityPath) || !File.Exists(monoPath))
        {
            Console.WriteLine("       [SKIP] Live UnityPlayer.dll / mono-2.0-bdwgc.dll not found under " + sptPath);
            return;
        }

        void VerifyBinary(string path, string label, string expPdb, uint expSize, uint expStamp)
        {
            using FileStream fs = File.OpenRead(path);
            using PEReader pe = new(fs);
            PEHeaders hdr = pe.PEHeaders;
            uint actualStamp = unchecked((uint)hdr.CoffHeader.TimeDateStamp);
            uint actualSize = unchecked((uint)hdr.PEHeader!.SizeOfImage);
            Assert(actualStamp == expStamp, $"{label} TimeDateStamp mismatch: 0x{actualStamp:X8} vs expected 0x{expStamp:X8}");
            Assert(actualSize == expSize, $"{label} SizeOfImage mismatch: 0x{actualSize:X} vs expected 0x{expSize:X}");

            string? actualPdb = null;
            foreach (DebugDirectoryEntry entry in pe.ReadDebugDirectory())
            {
                if (entry.Type == DebugDirectoryEntryType.CodeView)
                {
                    CodeViewDebugDirectoryData cv = pe.ReadCodeViewDebugDirectoryData(entry);
                    actualPdb = cv.Guid.ToString("N").ToUpperInvariant() + cv.Age.ToString("X");
                    break;
                }
            }
            Assert(string.Equals(actualPdb, expPdb, StringComparison.OrdinalIgnoreCase),
                $"{label} RSDS PDB ID mismatch: {actualPdb} vs expected {expPdb}");
        }

        VerifyBinary(unityPath, "UnityPlayer.dll", expUnityPdb, expUnitySize, expUnityStamp);
        VerifyBinary(monoPath, "mono-2.0-bdwgc.dll", expMonoPdb, expMonoSize, expMonoStamp);
        if (File.Exists(metaPath))
        {
            VerifyBinary(metaPath, "MetaXRAudioUnity.dll", expMetaPdb, expMetaSize, expMetaStamp);
            Console.WriteLine($"       Verified UnityPlayer.dll (ts=0x{expUnityStamp:X8}, size=0x{expUnitySize:X}), mono-2.0-bdwgc.dll (ts=0x{expMonoStamp:X8}, size=0x{expMonoSize:X}), and MetaXRAudioUnity.dll (ts=0x{expMetaStamp:X8}, size=0x{expMetaSize:X})");
        }
        else
        {
            Console.WriteLine($"       Verified UnityPlayer.dll (ts=0x{expUnityStamp:X8}, size=0x{expUnitySize:X}) and mono-2.0-bdwgc.dll (ts=0x{expMonoStamp:X8}, size=0x{expMonoSize:X}) [MetaXRAudioUnity.dll not present]");
        }
    }

    private static void TestNativeMonoTypeHashAndPrologues()
    {
        Assert(EngineFixesMonoTypeHashSelfTest() == 1, "EngineFixesMonoTypeHashSelfTest returned failure");

        string sptPath = ResolveSptPath();
        string monoPath = Path.Combine(sptPath, "MonoBleedingEdge", "EmbedRuntime", "mono-2.0-bdwgc.dll");
        if (!File.Exists(monoPath))
        {
            Console.WriteLine("       [SKIP] Live mono-2.0-bdwgc.dll prologue check (file not found under " + sptPath + ")");
            return;
        }

        using FileStream fs = File.OpenRead(monoPath);
        using PEReader pe = new(fs);

        void VerifyRvaBytes(string label, int rva, byte[] expected)
        {
            PEMemoryBlock block = pe.GetSectionData(rva);
            Assert(block.Length >= expected.Length, $"{label} RVA 0x{rva:X} out of section bounds");
            byte[] actual = block.GetReader(0, expected.Length).ReadBytes(expected.Length);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert(actual[i] == expected[i],
                    $"{label} RVA 0x{rva:X} byte[{i}] mismatch: actual=0x{actual[i]:X2}, expected=0x{expected[i]:X2}");
            }
        }

        VerifyRvaBytes("mono_get_root_domain", 0x0A71B0, new byte[] { 0x48, 0x8B, 0x05, 0x69, 0x9E, 0x6A, 0x00, 0xC3 });
        VerifyRvaBytes("mono_domain_lock", 0x0A9F20, new byte[] { 0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x83, 0x79, 0x28, 0x00 });
        VerifyRvaBytes("mono_domain_unlock", 0x0AA020, new byte[] { 0x83, 0x79, 0x28, 0x00, 0x74, 0x07 });
        VerifyRvaBytes("mono_loader_lock", 0x153C10, new byte[] { 0x40, 0x53, 0x48, 0x83, 0xEC, 0x30, 0x83, 0x3D });
        VerifyRvaBytes("mono_loader_unlock", 0x153D70, new byte[] { 0x48, 0x83, 0xEC, 0x28, 0x83, 0x3D });
        VerifyRvaBytes("mono_metadata_type_hash", 0x191450, new byte[] { 0x40, 0x53, 0x48, 0x83, 0xEC, 0x20, 0x8B, 0x41, 0x08 });
        VerifyRvaBytes("mono_metadata_type_equal", 0x192230, new byte[] { 0x45, 0x33, 0xC0, 0xE9, 0x28, 0xFD, 0xFF, 0xFF });
        VerifyRvaBytes("rehash", 0x1B8C70, new byte[] { 0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10 });
        VerifyRvaBytes("GC_collect_a_little", 0x4E2E6C, new byte[]
        {
            0x83, 0x3D, 0x91, 0xB4, 0x26, 0x00, 0x00, 0x75, 0x0A, 0xB9, 0x01, 0x00, 0x00, 0x00, 0xE8, 0x41,
            0x00, 0x00, 0x00, 0x33, 0xDB,
        });
        Console.WriteLine("       Verified EngineFixesMonoTypeHashSelfTest + all 9 mono-2.0-bdwgc.dll RVA prologues/sites");
    }

    private static void TestPreloaderConfigParser()
    {
        // Defaults on missing/empty config
        EarlyPatchConfig def = PreloaderConfig.Parse(null);
        Assert(def.EnableNativePatches && def.FastMonoTypeHash && def.FastMonoWriteBarriers && def.AnyEnabled,
            "missing config defaults all early patches ON");

        // UTF-8 BOM, comments, section isolation, case-insensitive bools
        string sample = "\uFEFF# Header comment\r\n"
            + "[7. Troubleshooting and Benchmarks]\r\n"
            + "Enable core engine speedups = false\r\n"
            + "Disable all fixes (A/B test) = true\r\n"
            + "\r\n"
            + "[1. Engine Core Optimizations]\r\n"
            + "; comment line\r\n"
            + "Enable core engine speedups = TRUE\r\n"
            + "Speed up script reflection type lookup = False\r\n"
            + "Speed up script memory tracking = true\r\n";
        EarlyPatchConfig p1 = PreloaderConfig.Parse(sample);
        Assert(p1.EnableNativePatches && !p1.FastMonoTypeHash && p1.FastMonoWriteBarriers,
            "section isolation and individual toggles must match");
        Assert(!p1.WantMonoTypeHash && p1.WantGcDirtyFastPath && p1.AnyEnabled,
            "Want* helpers must reflect individual toggles");

        // Master OFF suppresses both early patches
        string masterOff = "[1. Engine Core Optimizations]\n"
            + "Enable core engine speedups = false\n"
            + "Speed up script reflection type lookup = true\n"
            + "Speed up script memory tracking = true\n";
        EarlyPatchConfig p2 = PreloaderConfig.Parse(masterOff);
        Assert(!p2.EnableNativePatches && !p2.WantMonoTypeHash && !p2.WantGcDirtyFastPath && !p2.AnyEnabled,
            "EnableNativePatches = false must suppress all early patches");

        // Exact constant parity against Client/Config/Settings.cs
        string settingsSrc = File.ReadAllText(Path.Combine(FindRepoRoot(), "Client", "Config", "Settings.cs"));
        Assert(settingsSrc.Contains($"\"{PreloaderConfig.SectionNative}\""), "SectionNative constant must match Settings.cs");
        Assert(settingsSrc.Contains($"\"{PreloaderConfig.KeyEnableNativePatches}\""), "KeyEnableNativePatches must match Settings.cs");
        Assert(settingsSrc.Contains($"\"{PreloaderConfig.KeyFastMonoTypeHash}\""), "KeyFastMonoTypeHash must match Settings.cs");
        Assert(settingsSrc.Contains($"\"{PreloaderConfig.KeyFastMonoWriteBarriers}\""), "KeyFastMonoWriteBarriers must match Settings.cs");
    }

    private sealed class PeMetaIndex : IDisposable
    {
        private readonly FileStream _fs;
        private readonly PEReader _pe;
        private readonly MetadataReader _mr;
        private readonly Dictionary<string, TypeDefinitionHandle> _types = new(StringComparer.Ordinal);

        public string Name { get; }

        public PeMetaIndex(string dllPath)
        {
            Name = Path.GetFileName(dllPath);
            _fs = File.OpenRead(dllPath);
            _pe = new PEReader(_fs);
            _mr = _pe.GetMetadataReader();

            foreach (TypeDefinitionHandle h in _mr.TypeDefinitions)
            {
                string fullName = BuildFullName(h);
                _types[fullName] = h;
            }
        }

        private string BuildFullName(TypeDefinitionHandle h)
        {
            TypeDefinition td = _mr.GetTypeDefinition(h);
            string name = _mr.GetString(td.Name);
            TypeDefinitionHandle decl = td.GetDeclaringType();
            if (!decl.IsNil)
                return BuildFullName(decl) + "+" + name;
            string ns = _mr.GetString(td.Namespace);
            return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
        }

        public bool HasMethod(string typeName, string methodName, int? paramCount = null)
        {
            if (!_types.TryGetValue(typeName, out TypeDefinitionHandle h))
                return false;
            TypeDefinition td = _mr.GetTypeDefinition(h);
            foreach (MethodDefinitionHandle mh in td.GetMethods())
            {
                MethodDefinition md = _mr.GetMethodDefinition(mh);
                if (_mr.GetString(md.Name) != methodName)
                    continue;
                if (paramCount.HasValue)
                {
                    BlobReader sig = _mr.GetBlobReader(md.Signature);
                    SignatureHeader header = sig.ReadSignatureHeader();
                    if (header.IsGeneric)
                        sig.ReadCompressedInteger();
                    int pCount = sig.ReadCompressedInteger();
                    if (pCount != paramCount.Value)
                        continue;
                }
                return true;
            }
            return false;
        }

        public void RequireMethod(string typeName, string methodName, int? paramCount = null, string[]? paramNames = null)
        {
            Assert(_types.TryGetValue(typeName, out TypeDefinitionHandle h), $"Missing type {typeName} in {Name}");
            TypeDefinition td = _mr.GetTypeDefinition(h);
            foreach (MethodDefinitionHandle mh in td.GetMethods())
            {
                MethodDefinition md = _mr.GetMethodDefinition(mh);
                if (_mr.GetString(md.Name) != methodName)
                    continue;
                if (paramCount.HasValue)
                {
                    BlobReader sig = _mr.GetBlobReader(md.Signature);
                    SignatureHeader header = sig.ReadSignatureHeader();
                    if (header.IsGeneric)
                        sig.ReadCompressedInteger();
                    int pCount = sig.ReadCompressedInteger();
                    if (pCount != paramCount.Value)
                        continue;
                }
                if (paramNames != null)
                {
                    var actual = new string[paramNames.Length];
                    foreach (ParameterHandle ph in md.GetParameters())
                    {
                        Parameter p = _mr.GetParameter(ph);
                        if (p.SequenceNumber >= 1 && p.SequenceNumber <= paramNames.Length)
                            actual[p.SequenceNumber - 1] = _mr.GetString(p.Name);
                    }
                    bool namesMatch = true;
                    for (int i = 0; i < paramNames.Length; i++)
                    {
                        if (paramNames[i] != null && actual[i] != paramNames[i])
                        {
                            namesMatch = false;
                            break;
                        }
                    }
                    if (!namesMatch)
                        continue;
                }
                return;
            }
            Assert(false, $"Missing method {typeName}.{methodName}" + (paramCount.HasValue ? $"({paramCount} params)" : "") + $" in {Name}");
        }

        public void RequireField(string typeName, string fieldName)
        {
            Assert(_types.TryGetValue(typeName, out TypeDefinitionHandle h), $"Missing type {typeName} in {Name}");
            TypeDefinition td = _mr.GetTypeDefinition(h);
            foreach (FieldDefinitionHandle fh in td.GetFields())
            {
                FieldDefinition fd = _mr.GetFieldDefinition(fh);
                if (_mr.GetString(fd.Name) == fieldName)
                    return;
            }
            Assert(false, $"Missing field {typeName}.{fieldName} in {Name}");
        }

        public void Dispose()
        {
            _pe.Dispose();
            _fs.Dispose();
        }
    }

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }

    private static void TestReflectionPreflight()
    {
        string sptPath = ResolveSptPath();
        string managedDir = Path.Combine(sptPath, "EscapeFromTarkov_Data", "Managed");
        string sptPluginsDir = Path.Combine(sptPath, "BepInEx", "plugins", "spt");
        if (!Directory.Exists(managedDir))
        {
            Console.WriteLine("       [SKIP] SPT Managed directory not found at " + managedDir);
            return;
        }

        using var asmCSharp = new PeMetaIndex(Path.Combine(managedDir, "Assembly-CSharp.dll"));
        using var sptCustom = new PeMetaIndex(Path.Combine(sptPluginsDir, "spt-custom.dll"));
        using var sptCommon = new PeMetaIndex(Path.Combine(sptPluginsDir, "spt-common.dll"));
        using var unityCore = new PeMetaIndex(Path.Combine(managedDir, "UnityEngine.CoreModule.dll"));
        using var unityAudio = new PeMetaIndex(Path.Combine(managedDir, "UnityEngine.AudioModule.dll"));
        using var unityImgui = new PeMetaIndex(Path.Combine(managedDir, "UnityEngine.IMGUIModule.dll"));
        using var unityPost = new PeMetaIndex(Path.Combine(managedDir, "Unity.Postprocessing.Runtime.dll"));
        using var sysDll = new PeMetaIndex(Path.Combine(managedDir, "System.dll"));
        using var mscorlibDll = new PeMetaIndex(Path.Combine(managedDir, "mscorlib.dll"));
        using var newtonsoftDll = new PeMetaIndex(Path.Combine(managedDir, "Newtonsoft.Json.dll"));
        using var nlogDll = new PeMetaIndex(Path.Combine(managedDir, "NLog.dll"));

        int checkedCount = 0;
        void CheckM(PeMetaIndex a, string t, string m, int? p = null, string[]? pn = null) { a.RequireMethod(t, m, p, pn); checkedCount++; }
        void CheckF(PeMetaIndex a, string t, string f) { a.RequireField(t, f); checkedCount++; }

        // Lifecycle & Core
        CheckM(asmCSharp, "EFT.GameWorld", "Awake", 0);
        CheckM(asmCSharp, "EFT.GameWorld", "OnGameStarted", 0);
        CheckM(asmCSharp, "EFT.GameWorld", "Dispose", 0);
        CheckM(asmCSharp, "EFT.AbstractGame", "get_Status", 0);
        CheckM(asmCSharp, "EFT.TarkovApplication", "OnApplicationLoaded", 0);
        CheckM(asmCSharp, "EFT.AbstractApplication", "Awake", 0);
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "ChangeVSync", 1);
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "ChangeFramerate", 1);
        CheckM(asmCSharp, "EFT.UI.PreloaderUI", "ShowErrorScreen", 3);
        CheckF(unityCore, "UnityEngine.Object", "m_CachedPtr");
        CheckF(unityCore, "UnityEngine.Rendering.CommandBuffer", "m_Ptr");

        // Culling & Shadows
        CheckF(asmCSharp, "Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneGroup", "AllCrossGroups");
        CheckF(asmCSharp, "Koenigz.PerfectCulling.EFT.ScreenDistanceSwitcher", "AllSwitchers");
        CheckM(asmCSharp, "CullingManager", "Update", 0);
        CheckM(asmCSharp, "CullingManager", "ForceEnable", 1);
        CheckM(asmCSharp, "CullingObject", "SetAutocullVisibility", 1);
        CheckM(asmCSharp, "EFT.Interactive.LampController", "Switch", 1);
        CheckM(asmCSharp, "DistantShadow", "InvalidateRenderers", 0);
        CheckM(asmCSharp, "DistantShadow", "Update", 0);
        CheckM(asmCSharp, "DistantShadow", "OnDestroy", 0);
        CheckF(asmCSharp, "ControlledLampGroup", "_lights");
        CheckF(asmCSharp, "EFT.CameraControl.OpticCameraManager", "_warmUpRoutine");
        CheckF(asmCSharp, "EFT.CameraControl.CameraLodBiasController", "LodBiasFactor");
        CheckF(unityCore, "UnityEngine.Camera", "onPostRender");
        CheckM(unityCore, "UnityEngine.Experimental.Rendering.GraphicsFormatUtility", "GetColorComponentCount", 1);

        // RaidFixes & VolumetricLightOpt
        CheckM(asmCSharp, "VolumetricLightRenderer", "CreateOpticVolumetricRenderTexture", 1);
        CheckM(asmCSharp, "VolumetricLightRenderer", "RecreateRTsIfNeeded", 0);
        CheckM(asmCSharp, "VolumetricLightRenderer", "Update", 0);
        CheckM(asmCSharp, "VolumetricLightRenderer", "OnPreRender", 0);
        CheckM(asmCSharp, "VolumetricLightRenderer", "SetOpticTextures", 0);
        CheckM(asmCSharp, "VolumetricLightRenderer", "CreateVolumetricRenderTextures", 0);
        CheckM(asmCSharp, "VolumetricLightRenderer", "InitPrePass", 0);
        CheckM(asmCSharp, "VolumetricLightRenderer", "UpdateMaterialParameters", 0);
        CheckM(asmCSharp, "VolumetricLightRenderer", "InitPostRenderPass", 0);
        CheckF(asmCSharp, "VolumetricLightRenderer", "_lights");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_camera");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_ssaa");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_globalCommandBuffer");
        CheckF(asmCSharp, "VolumetricLightRenderer", "commandBuffer_1");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_currentResolution");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_opticTexturesInited");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_opticTexturesUsedSize");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_isNeedToRecreateRT");
        CheckF(asmCSharp, "VolumetricLightRenderer", "_isNeedToRecreateOpticRT");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_0");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_1");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_2");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_3");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_4");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_5");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_6");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_7");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_8");
        CheckF(asmCSharp, "VolumetricLightRenderer", "renderTexture_9");
        CheckM(asmCSharp, "VolumetricLight", "VolumetricLightPreRender", 2);
        CheckF(asmCSharp, "VolumetricLight", "_light");
        CheckF(asmCSharp, "VolumetricLight", "_commandBuffer");

        CheckM(asmCSharp, "AmbientLight", "method_1", 0);
        CheckM(asmCSharp, "BotCreatorClient", "SwitchBotVisual", 2);
        CheckM(asmCSharp, "BotCreatorClient", "method_3", 4);
        CheckM(asmCSharp, "EFT.SpawnDelaysService", "Dispose", 0);
        CheckM(asmCSharp, "EFT.Airdrop.ServerAirDrop", "ManualUpdate", 1);
        CheckM(asmCSharp, "EFT.Airdrop.ServerAirDrop", "ReturnToPool", 0);
        CheckM(asmCSharp, "EFT.Airdrop.ServerAirDrop", "UpdateOfflineClientLogic", 1);
        CheckF(asmCSharp, "EFT.Airdrop.ServerAirDrop", "_offlineSyncPacket");
        CheckM(asmCSharp, "EFT.Airdrop.ServerPlane", "UpdateOfflineClientLogic", 1);
        CheckF(asmCSharp, "EFT.Airdrop.ServerPlane", "_offlineSyncPacket");
        CheckF(asmCSharp, "EFT.Airdrop.ClientAirDrop", "OfflineServerLogic");
        CheckF(asmCSharp, "EFT.Airdrop.ClientAirDrop", "_airdropFlare");
        CheckF(asmCSharp, "EFT.Airdrop.ClientAirPlane", "OfflineServerLogic");
        CheckM(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObjectLogicProcessor", "Dispose", 0);
        CheckM(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObjectLogicProcessor", "UpdateRequiredHandler", 1);
        CheckF(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObjectLogicProcessor", "_activeSynchronizableObjects");
        CheckF(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObjectLogicProcessor", "_staticSynchronizableObjects");
        CheckF(asmCSharp, "EFT.SynchronizableObjects.ClientSynchronizableObjectLogicProcessor", "ServerAirdropManager");
        CheckM(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObject", "ReturnToPool", 0);
        CheckM(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObject", "get_Logic", 0);
        CheckF(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObject", "IsActive");
        CheckF(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObject", "IsInited");
        CheckF(asmCSharp, "EFT.SynchronizableObjects.SynchronizableObject", "IsStatic");
        CheckM(asmCSharp, "EFT.Player", "OnDead", 1);
        CheckF(asmCSharp, "EFT.Player", "Corpse");
        CheckM(asmCSharp, "EFT.Player", "DropCurrentController", 3, new[] { "callback", "fastDrop", "nextControllerItem" });
        CheckM(asmCSharp, "EFT.Player", "SetSlotItem", 2);
        CheckM(asmCSharp, "EFT.Player+MedsController+MedsInHandsOperation", "HideWeapon", 1);
        CheckM(asmCSharp, "EFT.Player+MedsController+MedsInHandsOperation", "OnEffectRemoved", 1);
        CheckF(asmCSharp, "EFT.Player+MedsController+MedsInHandsOperation", "_controller");
        CheckF(asmCSharp, "EFT.Player+MedsController+MedsInHandsOperation", "_onHiddenCallback");
        CheckF(asmCSharp, "EFT.Player+MedsController+MedsInHandsOperation", "_onUsedCallback");
        CheckM(asmCSharp, "BotWeaponManager", "UpdateHandsController", 2, new[] { "handsController", "allFine" });
        CheckF(asmCSharp, "BotWeaponManager", "_disposed");
        CheckF(asmCSharp, "BotData", "_owner");
        CheckF(asmCSharp, "BotWeaponManager", "info");
        CheckM(asmCSharp, "BotWeaponManager", "get_Melee", 0);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "RegisterDecal", 2, new[] { "decal", "updateInstances" });
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "UnregisterDecal", 2, new[] { "decal", "updateInstances" });
        CheckM(asmCSharp, "StaticDeferredDecal", "get_DecalMaterial", 0);
        CheckM(asmCSharp, "EFT.CameraControl.CameraManager", "method_10", 0);
        CheckM(asmCSharp, "EFT.CameraControl.CameraManager", "get_OpticCameraManager", 0);
        CheckF(asmCSharp, "EFT.CameraControl.CameraManager", "ReflexController");
        CheckF(asmCSharp, "EFT.CameraControl.CameraManager", "nonLensRenderer");
        CheckF(asmCSharp, "EFT.CameraControl.CameraManager", "handsRenderers");
        CheckF(asmCSharp, "EFT.CameraControl.CameraManager", "sightRenderers");
        CheckM(asmCSharp, "ScopePrefabCache", "Awake", 0);
        CheckM(asmCSharp, "DistantShadow", "SetupComputeShadowMaskCommandBuffer");
        CheckM(asmCSharp, "BloodOnScreen", "Hit", 1);
        CheckM(asmCSharp, "BloodOnScreen", "HitBleeding", 2);
        CheckM(asmCSharp, "DeathFade", "EnableEffect", 0);
        CheckM(asmCSharp, "Posteffect", "set_EffectAmount", 1);
        CheckF(asmCSharp, "Posteffect", "_effectAmount");
        CheckM(asmCSharp, "DistortCameraFX", "AddRenderer", 1);
        CheckF(asmCSharp, "DistortCameraFX", "DistortNBlurRenderers");
        CheckM(asmCSharp, "MuzzleLight", "Start", 0);
        CheckM(asmCSharp, "MuzzleLight", "OnShot", 0);
        CheckF(asmCSharp, "EFT.UI.EnvironmentUI", "_currentEnvironment");
        CheckF(asmCSharp, "EFT.UI.VideoEnvironmentUIRoot", "_videoPlayers");
        CheckF(asmCSharp, "EFT.UI.VideoEnvironmentUIRoot", "_videoHolderGameObject");
        CheckM(asmCSharp, "EFT.UI.VideoEnvironmentUIRoot", "Init", 4);

        // MipStreamingFix
        CheckM(asmCSharp, "LevelSettings", "ApplySettings", 0);
        CheckF(asmCSharp, "LevelSettings", "MaxMapTextureMemory");
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "RefreshStreamingMemoryBudget", 2, new[] { "budgets", "quality" });
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "ChangeTexturesQuality", 2, new[] { "mipStreamingIsOn", "quality" });
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "CG_method_13", 1, new[] { "x" });
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "IncreaseMemoryBudgetForIcon", 0);
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "RestoreMemoryBudget", 0);
        CheckF(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "MipStreamingMemoryBudget");
        CheckF(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "StreamingMipmapsMaxLevelReduction");
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "get_ApplySDModeOnRuntime", 0);
        CheckM(asmCSharp, "EFT.SDModeController", "ApplySDModeSettings", 0);
        CheckM(asmCSharp, "EFT.SDModeController", "RevertSDModeSettings", 0);
        CheckM(asmCSharp, "EFT.CameraControl.CameraManager", "IncreaseStreamingMipMapBias", 1);
        CheckM(asmCSharp, "EFT.CameraControl.CameraManager", "SetMipStreamingBufferSize", 1);
        CheckM(asmCSharp, "EFT.CameraControl.CameraManager", "SetMipStreamingIOCount", 1);
        CheckM(asmCSharp, "EFT.CameraControl.CameraManager", "method_3", 0);
        CheckF(asmCSharp, "EFT.CameraControl.CameraManager", "_streamingController");
        CheckF(asmCSharp, "EFT.CameraControl.CameraManager", "_sSAA");
        CheckM(asmCSharp, "EFT.CameraControl.OpticCameraManager", "Init", 0);
        CheckF(asmCSharp, "EFT.CameraControl.OpticCameraManager", "_streamingController");
        CheckM(asmCSharp, "EFT.UI.WeaponModding.WeaponPreview", "CreateWeaponPreviewCamera", 0);
        CheckM(asmCSharp, "EFT.UI.WeaponModding.WeaponPreview", "get_WeaponPreviewCamera", 0);
        CheckM(asmCSharp, "WeaponPrefab", "RecalculateObjectInstanceRenderers", 0);
        CheckF(asmCSharp, "WeaponPrefab", "_player");
        CheckM(asmCSharp, "EFT.Player", "get_PlayerBody", 0);
        CheckM(asmCSharp, "EFT.Player", "get_FirstPersonPointOfView", 0);
        CheckM(asmCSharp, "EFT.Player", "get_HealthController", 0);
        CheckF(asmCSharp, "EFT.PlayerBody", "PointOfView");
        CheckM(asmCSharp, "EFT.HealthSystem.IHealthController", "get_IsAlive", 0);
        CheckM(asmCSharp, "ItemIconCreator", "RenderModel", 2);
        CheckM(asmCSharp, "ItemIconCreator+CG_RenderModel", "MoveNext", 0);
        CheckM(asmCSharp, "ItemIconCreator", "RequestMipZero", 1, new[] { "obj" });
        CheckM(asmCSharp, "EFT.PlayerIcons.PlayerIconCreator", "RenderModel", 2);
        CheckM(asmCSharp, "IconCreatorGraphicsSettings", "Prepare", 0);
        CheckM(asmCSharp, "IconCreatorGraphicsSettings", "Restore", 0);
        CheckM(asmCSharp, "IconCreatorGraphicsSettings", "RequestMipZero", 1, new[] { "obj" });
        CheckM(asmCSharp, "IconCreatorGraphicsSettings", "RequestMipZeroFast", 1, new[] { "obj" });
        CheckM(asmCSharp, "IconCreatorGraphicsSettings", "ResetRequestedMip", 1, new[] { "obj" });
        CheckM(asmCSharp, "TextureQuadTree", ".ctor", 0);
        CheckM(asmCSharp, "TextureQuadTree", "Insert", 2, new[] { "infosList", "texture" });
        CheckM(asmCSharp, "TextureQuadTree", "SetThreadParams", 4, new[] { "camera", "frustum", "maxScreenHScale", "maxScreenVScale" });
        CheckM(asmCSharp, "TextureQuadTree", "UpdateTextureRequestedMipMapLevel", 0);
        CheckM(asmCSharp, "TextureQuadTree", "GetMaxMipFactor", 1, new[] { "frustum" });
        CheckM(asmCSharp, "TextureQuadTree", "WorkThread", 1, new[] { "p" });
        CheckM(asmCSharp, "TextureQuadTree", "Dispose", 0);
        CheckF(asmCSharp, "TextureTreeQuadrant", "_bounds");
        CheckF(asmCSharp, "TextureQuadTree", "_texture");
        CheckF(asmCSharp, "TextureQuadTree", "_results");
        CheckF(asmCSharp, "TextureQuadTree", "_trees");
        CheckF(asmCSharp, "TextureQuadTree", "_treesLock");
        CheckF(asmCSharp, "TextureQuadTree", "_updateParams");
        CheckF(asmCSharp, "TextureQuadTree", "_workThreads");
        CheckF(asmCSharp, "TextureQuadTree", "_terminateTokenSource");
        CheckF(asmCSharp, "TextureQuadTree", "_terminateToken");
        CheckF(asmCSharp, "TextureQuadTree", "ThreadSkipJob");
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "get_Instance", 0);
        CheckF(asmCSharp, "StaticDeferredDecalRenderer", "_texturesQuadTrees");
        CheckM(asmCSharp, "StaticDeferredDecalDrawInstance", "CreateTextureArray", 5, new[] { "textureArray", "width", "height", "format", "textureID" });
        CheckF(asmCSharp, "StaticDeferredDecalDrawInstance", "_materials");
        CheckM(asmCSharp, "ItemIconCreator", "RenderModel", 2, new[] { "item", "spriteFactory" });
        CheckF(asmCSharp, "IconCreatorBase`2", "_memoryCacheIndex");
        CheckF(asmCSharp, "IconCreatorBase`2", "_isIconCreating");
        CheckF(asmCSharp, "IconCreatorBase`2", "_queueCount");
        CheckF(asmCSharp, "IconCreatorBase`2", "_fileCacheIndex");
        CheckF(asmCSharp, "IconCreatorBase`2", "_indexPath");
        CheckM(asmCSharp, "IconCreatorBase`2", "CheckCacheFolder", 0);
        CheckM(asmCSharp, "JsonExtensions", "ToJson", 2);
        CheckM(asmCSharp, "IconCreatorBase`2", "PrepareCameraAsync", 0);
        CheckM(asmCSharp, "IconCreatorBase`2", "CaptureSpriteOfModel", 3, new[] { "model", "size", "previewPivot" });
        CheckM(asmCSharp, "IconCreatorBase`2+CG_MoveNext", "method_0", 2, new[] { "model", "pivot" });
        CheckF(asmCSharp, "IconCreatorBase`2+CG_MoveNext", "size");
        CheckF(asmCSharp, "EFT.SDModeController", "_lastMasterTextureLimit");
        CheckM(asmCSharp, "IconsHash", "GetItemHash", 1, new[] { "item" });
        CheckM(asmCSharp, "ItemIcon", "get_Sprite", 0);
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsGroup", "TextureQualityToMipBias", 1, new[] { "quality" });
        CheckM(asmCSharp, "EFT.LoadScenesFromPresetOperation", "LoadPresetAsync", 1);
        CheckM(asmCSharp, "EFT.ModernLoadScenesFromPreset", "Load", 1);
        CheckM(unityCore, "UnityEngine.Texture2D", "get_loadAllMips", 0);
        CheckM(unityCore, "UnityEngine.Texture2D", "set_loadAllMips", 1);
        CheckM(unityCore, "UnityEngine.Material", "GetTexturePropertyNameIDs", 1);
        CheckM(unityPost, "SSAA", "GetCurrentSSRatio", 0);
        CheckM(unityPost, "SSAA", "GetInputWidth", 0);
        CheckM(unityPost, "SSAA", "GetOutputWidth", 0);
        CheckM(unityPost, "SSAA", "UsesDLSSUpscaler", 0);
        CheckM(unityPost, "SSAA", "UsesFSRUpscaler", 0);
        CheckM(unityPost, "SSAA", "UsesFSR2Upscaler", 0);
        CheckM(unityPost, "SSAA", "UsesFSR3Upscaler", 0);
        CheckF(unityPost, "SSAAImpl", "_failedToInitializeDLSS");
        CheckF(unityPost, "SSAAImpl", "_failedToInitializeFSR");
        CheckF(unityPost, "SSAAImpl", "_failedToInitializeFSR2");
        CheckF(unityPost, "SSAAImpl", "_failedToInitializeFSR3");

        // PhysicsFixes & Combat/Vaulting & GC
        CheckM(asmCSharp, "LevelPhysicsSettings", "ApplySettings", 0);
        CheckM(asmCSharp, "PhysicsExtensions", "SyncTransforms", 0);
        CheckF(asmCSharp, "PhysicsExtensions+UpdateController", "_enabled");
        CheckF(asmCSharp, "PhysicsExtensions+UpdateController", "_rigidbodies");
        CheckM(asmCSharp, "PhysicsExtensions+UpdateController", "UnsupportRigidbody", 1);
        CheckM(asmCSharp, "PhysicsExtensions+Simulation", "SmoothSimulate", 1);
        CheckM(asmCSharp, "ColliderExtrusion", "Calculate");
        CheckM(asmCSharp, "ColliderExtrusion", "RefreshNeighbours");
        CheckM(asmCSharp, "EFT.Shell", "ActivatePhysics", 4);
        CheckM(asmCSharp, "LaserBeam", "LateUpdate", 0);
        CheckM(asmCSharp, "VehicleBase", "SnapToSurface", 0);
        CheckM(asmCSharp, "VehicleBase", "Reset", 0);
        CheckM(asmCSharp, "VehicleBase", "MoveEnable", 0);
        CheckM(asmCSharp, "EFT.MoveInputTranslator", "TranslateCommand", 1);
        CheckM(asmCSharp, "EFT.MovementContext", "get_AutoVaultingSettingEnabled", 0);
        CheckM(asmCSharp, "EFT.Vaulting.VaultingComponent", "DoVaultingTick", 0);
        CheckM(asmCSharp, "EFT.Vaulting.Models.ObstacleCalculatorModel", "CalculateMainObstacle", 1);
        CheckM(asmCSharp, "EFT.Vaulting.Models.ObstacleCalculatorModel", "Clear", 0);
        CheckM(asmCSharp, "EFT.UI.MenuTaskBar", "OnScreenChanged", 1, new[] { "eftScreenType" });
        Assert(
            sptCustom.HasMethod("SPT.Custom.Patches.MemoryCollectionPatch", "PatchPostfix", 1)
                || sptCustom.HasMethod("SPT.Custom.Patches.MemoryCollectionPatch", "PatchPostfix", 0),
            "Missing method SPT.Custom.Patches.MemoryCollectionPatch.PatchPostfix(0 or 1 params) in spt-custom.dll");
        CheckF(asmCSharp, "EFT.UI.Screens.EftScreenManager", "_instance");

        // AssetPoolFixes (ObjectsFactory.Pools leak & cross-raid retention fixes)
        CheckM(asmCSharp, "EFT.ObjectsFactory+Pools", "AddToken", 2);
        CheckM(asmCSharp, "EFT.ObjectsFactory+Pools", "InitAndFillPools", 5);
        CheckM(asmCSharp, "EFT.ObjectsFactory+Pools", "UnloadPools", 0);
        CheckM(asmCSharp, "EFT.ObjectsFactory+Pools", "UnloadUselessPools", 2);
        CheckM(asmCSharp, "EFT.ObjectsFactory+Pools", "Dispose", 1);
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools", "PoolsDictionary");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools", "PlayerAssetPool");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools", "PlayerZombieAssetPool");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools", "ParentTransform");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools", "_poolCancellationSource");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools+AssetPoolData", "Source");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools+AssetPoolData", "CancellationSource");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools+AssetPoolData", "BundleToken");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools+AssetPoolData", "DontDestroy");
        CheckF(asmCSharp, "EFT.ObjectsFactory+Pools+AssetPoolData", "LastRaidUseNumber");
        CheckM(asmCSharp, "Diz.DependencyManager.DependencyGraph`1+TokenBase", "Release", 0);
        CheckF(asmCSharp, "Diz.DependencyManager.DependencyGraph`1+TokenBase", "_released");
        CheckM(asmCSharp, "EFT.AssetsManager.IAssetPool", "get_IsDisposed", 0);
        CheckM(asmCSharp, "EFT.AssetsManager.IAssetPool", "get_ParentObject", 0);
        CheckM(asmCSharp, "EFT.AssetsManager.IAssetPool", "QuickDispose", 0);
        CheckM(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "ReturnToPool", 0);
        CheckM(asmCSharp, "WeaponPrefab", "ReturnToPool", 0);
        CheckM(asmCSharp, "EFT.Interactive.CommonTransportee", "get_ParentTransform", 0);
        CheckM(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "ClearChildren", 3);
        CheckM(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "DisposeContainerCollectionView", 0);
        CheckM(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "get_IsStub", 0);
        CheckF(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "_assetsPoolParent");
        CheckF(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "_isDestroyedByAssetPool");
        CheckM(asmCSharp, "EFT.PlayerBody+SlotView", "CreateItemAsync", 1);
        CheckM(asmCSharp, "EFT.PlayerBody+SlotView", "DestroyCurrentModel", 0);
        CheckM(asmCSharp, "EFT.PlayerBody+SlotView", "Dispose", 0);
        CheckM(asmCSharp, "EFT.PlayerBody", "OnDestroy", 0);
        CheckM(asmCSharp, "EFT.Hideout.HideoutAreaStashController", "SpawnNewItem", 2);
        CheckM(asmCSharp, "EFT.Hideout.HideoutAreaStashController", "Dispose", 0);
        CheckF(asmCSharp, "EFT.Hideout.HideoutAreaStashController", "_updateCancellationToken");
        CheckM(asmCSharp, "EFT.Hideout.StashItemModel", "Dispose", 0);
        CheckM(asmCSharp, "EFT.UI.WeaponModding.WeaponPreview", "SetupItemPreview", 7);
        CheckM(asmCSharp, "EFT.UI.WeaponModding.WeaponPreview", "OnDestroy", 0);
        CheckF(asmCSharp, "EFT.UI.WeaponModding.WeaponPreview", "_objectTokens");
        CheckF(asmCSharp, "EFT.UI.WeaponModding.WeaponPreview", "_previousTokens");
        CheckF(asmCSharp, "EFT.UI.WeaponModding.WeaponPreview", "_unsubscribe");
        CheckM(asmCSharp, "Diz.DependencyManager.DependencyGraph`1+TokenContainer", "ReleaseInternal", 0);
        CheckM(asmCSharp, "EFT.HandBook.Handbook", "CreateNodeTree", 3);
        CheckF(asmCSharp, "EFT.HandBook.Handbook", "_newNodesCount");
        CheckF(asmCSharp, "EFT.HandBook.Handbook", "dictionary_0");
        CheckF(asmCSharp, "EFT.HandBook.Handbook", "list_0");
        CheckM(unityPost, "DLSSWrapper", "OnDestroy", 0);
        CheckF(unityPost, "DLSSWrapper", "_textureBuffer");
        CheckF(unityPost, "DLSSWrapper", "_srcCopyUAV");
        CheckF(unityPost, "DLSSWrapper", "_motionVectorsCopy");
        CheckF(unityPost, "DLSSWrapper", "_depthCopy");
        CheckF(unityPost, "DLSSWrapper", "_mesh");
        CheckF(unityPost, "DLSSWrapper", "_cmdBufEvaluate");
        CheckF(unityPost, "DLSSWrapper", "_cmdBufCopy");
        CheckF(unityPost, "DLSSWrapper", "_dlssHandle");
        CheckF(unityPost, "DLSSWrapper", "_createdDLSSBuffers");
        CheckF(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "Components");
        CheckF(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "RegisteredComponentsToClean");
        CheckF(asmCSharp, "EFT.AssetsManager.AssetPoolObject", "RegisteredCollidersToDisable");

        // PhysicsGateOpt (BTR suspension, tripwires, post-death transform sync)
        CheckM(asmCSharp, "VehicleSuspension", "SuspensionOff", 0);
        CheckM(asmCSharp, "VehicleSuspension", "SuspensionOn", 0);
        CheckF(asmCSharp, "VehicleSuspension", "parentBody");
        CheckF(asmCSharp, "VehicleSuspension", "springFLeft");
        CheckF(asmCSharp, "VehicleSuspension", "springFRight");
        CheckF(asmCSharp, "VehicleSuspension", "springBLeft");
        CheckF(asmCSharp, "VehicleSuspension", "springBRight");
        CheckF(asmCSharp, "SuspensionSpring", "spring");
        CheckM(asmCSharp, "EFT.Vehicle.Vehicles.VehicleSuspensionSpring", "set_SuspensionForce", 1);
        CheckM(asmCSharp, "EFT.SynchronizableObjects.BaseTripwire", "Init", 3);
        CheckM(asmCSharp, "EFT.SynchronizableObjects.BaseTripwire", "ReturnToPool", 0);
        CheckM(asmCSharp, "EFT.SynchronizableObjects.BaseTripwire", "CollisionEnter", 1);
        CheckM(asmCSharp, "EFT.SynchronizableObjects.BaseTripwire", "get_SyncObjectRigidbody", 0);
        CheckF(asmCSharp, "EFT.SynchronizableObjects.BaseTripwire", "_tripwireSyncObject");
        CheckF(asmCSharp, "EFT.SynchronizableObjects.TripwireSynchronizableObject", "_collisionCollider");
        CheckM(asmCSharp, "EFT.SynchronizableObjects.TripwireSynchronizableObject", "get_TripwireState", 0);
        CheckM(asmCSharp, "EFT.SynchronizableObjects.SyncObjectCollisionChecker", "OnTriggerEnter", 1, new[] { "colliderComponent" });
        CheckM(asmCSharp, "PhysicsExtensions+Simulation", "Update", 0);
        CheckM(asmCSharp, "PhysicsExtensions+Simulation", "SyncTransforms", 0);
        CheckM(asmCSharp, "PhysicsExtensions+UpdateController", "SupportRigidbody", 3);
        CheckF(asmCSharp, "PhysicsExtensions+UpdateController+RigidbodyData", "rigidbody");
        CheckM(asmCSharp, "EFT.GameWorld", "GetPlayerByCollider", 1);
        CheckF(asmCSharp, "EFT.GameWorld", "AllAlivePlayersList");
        CheckM(asmCSharp, "EFT.Player", "ArmsLateUpdate", 1);
        CheckF(asmCSharp, "EFT.Player", "_handsController");

        // ViewmodelInterpolation
        CheckM(asmCSharp, "FirstPersonStrategy", "ProcessEffectors", 3, new[] { "pwa", "deltaTime", "nFixedFrames" });
        CheckM(asmCSharp, "MountingStrategy", "ProcessEffectors", 3, new[] { "pwa", "deltaTime", "nFixedFrames" });
        CheckM(asmCSharp, "StationaryStrategy", "ProcessEffectors", 3, new[] { "pwa", "deltaTime", "nFixedFrames" });
        CheckM(asmCSharp, "EFT.Animations.Spring", "FixedUpdate", 2);
        CheckM(asmCSharp, "EFT.Animations.ProceduralWeaponAnimation", "LateTransformations", 1);
        CheckF(asmCSharp, "EFT.Animations.PlayerSpring", "WeaponRootAnim");
        CheckM(asmCSharp, "EFT.Player", "Teleport", 2);
        CheckF(asmCSharp, "BetterSpring", "_pPos");
        CheckF(asmCSharp, "TurnAwayEffector", "_position");
        CheckF(asmCSharp, "TurnAwayEffector", "_rotation");
        CheckF(asmCSharp, "TurnAwayEffector", "_cameraShift");
        CheckF(asmCSharp, "TurnAwayEffector", "_lElbowShift");
        CheckF(asmCSharp, "TurnAwayEffector", "_rElbowShift");
        CheckF(asmCSharp, "WeaponRecoilProcessBase", "_current");

        // JitPrewarmOpt
        CheckM(asmCSharp, "EFT.TarkovApplication", "OnApplicationLoaded", 0);
        CheckM(asmCSharp, "EFT.CameraControl.PlayerCameraController", "Destroy", 1);
        CheckM(mscorlibDll, "System.RuntimeMethodHandle", ".ctor", 1);
        CheckM(mscorlibDll, "System.RuntimeTypeHandle", ".ctor", 1);
        CheckM(mscorlibDll, "System.RuntimeMethodHandle", "GetFunctionPointer", 0);
        CheckM(mscorlibDll, "System.Reflection.MethodBase", "GetMethodFromHandle", 2);

        // FrameAllocOpt
        CheckM(sysDll, "Mono.Net.Security.BufferOffsetSize2", "Reset", 0);
        CheckF(sysDll, "Mono.Net.Security.BufferOffsetSize2", "InitialSize");
        CheckF(sysDll, "Mono.Net.Security.BufferOffsetSize", "Buffer");
        CheckF(sysDll, "Mono.Net.Security.BufferOffsetSize", "Offset");
        CheckF(sysDll, "Mono.Net.Security.BufferOffsetSize", "Size");
        CheckF(sysDll, "Mono.Net.Security.BufferOffsetSize", "TotalBytes");
        CheckF(sysDll, "Mono.Net.Security.BufferOffsetSize", "Complete");
        CheckF(mscorlibDll, "System.MulticastDelegate", "delegates");
        CheckF(mscorlibDll, "System.Collections.ObjectModel.Collection`1", "items");
        CheckF(mscorlibDll, "System.Collections.Generic.List`1", "_version");
        CheckF(newtonsoftDll, "Newtonsoft.Json.JsonSerializer", "_referenceResolver");
        CheckF(newtonsoftDll, "Newtonsoft.Json.JsonSerializer", "_converters");
        CheckM(newtonsoftDll, "Newtonsoft.Json.JsonSerializer", "GetMatchingConverter", 2);
        CheckM(newtonsoftDll, "Newtonsoft.Json.JsonConvert", "DeserializeObject", 3);
        CheckM(newtonsoftDll, "Newtonsoft.Json.JsonConvert", "SerializeObject", 2);
        CheckM(newtonsoftDll, "Newtonsoft.Json.JsonConvert", "SerializeObjectInternal", 3);
        CheckM(unityImgui, "UnityEngine.GUILayoutUtility", "Begin", 1);
        CheckF(unityImgui, "UnityEngine.GUILayoutGroup", "entries");
        CheckF(unityImgui, "UnityEngine.GUILayoutGroup", "isVertical");
        CheckM(asmCSharp, "EFT.InventoryLogic.Weapon", "GetUnderbarrelWeapon", 0);
        CheckM(asmCSharp, "EFT.InventoryLogic.Weapon", "GetLauncherSlot", 0);
        CheckM(asmCSharp, "CommandBufferManager", "UpdateOnRenderObject", 1);
        CheckM(asmCSharp, "EFT.Hideout.ImprovementController", "Update", 1);
        CheckM(asmCSharp, "AmbientLight", "DrawStencilShadow", 3);
        CheckM(asmCSharp, "AmbientLight", "DrawStencilShadow", 4);
        CheckM(asmCSharp, "AmbientLight", "RuntimeDrawStaticSourcesOptimized", 3);
        CheckM(asmCSharp, "AnalyticSource", "UpdateSettings", 0);
        CheckM(asmCSharp, "EFT.GameWorld", "PlayerTick", 1);
        CheckM(asmCSharp, "EFT.GameWorld", "AfterPlayerTick", 1);
        CheckM(asmCSharp, "EFT.GameWorld", "DoOtherWorldTick", 1);

        // NLogTimerCoalesceOpt (A3)
        CheckM(nlogDll, "NLog.Targets.Wrappers.AsyncTargetWrapper", "InitializeTarget", 0);
        CheckM(nlogDll, "NLog.Targets.Wrappers.AsyncTargetWrapper", "StartLazyWriterTimer", 0);
        CheckM(nlogDll, "NLog.Targets.Wrappers.AsyncTargetWrapper", "ProcessPendingEvents", 1);
        CheckM(nlogDll, "NLog.Targets.Wrappers.AsyncTargetWrapper", "StopLazyWriterThread", 0);
        CheckF(nlogDll, "NLog.Targets.Wrappers.AsyncTargetWrapper", "_timerLockObject");
        CheckF(nlogDll, "NLog.Targets.Wrappers.AsyncTargetWrapper", "_lazyWriterTimer");

        // AreaLightBatchOpt (C1)
        CheckM(asmCSharp, "AreaLight", "OnEnable", 0);
        CheckM(asmCSharp, "AreaLight", "OnDisable", 0);
        CheckM(asmCSharp, "AreaLight", "OnDestroy", 0);
        CheckM(asmCSharp, "AreaLight", "PreCull", 1);
        CheckF(asmCSharp, "AreaLightManager", "ClearStencilShader");
        CheckF(asmCSharp, "AreaLightManager", "_clearStencilMat");
        CheckF(asmCSharp, "AreaLightManager", "_quadMesh");
        CheckM(asmCSharp, "AmbientLight", "GetQuadMesh", 0);

        // RenderPassOpt (C3-C5)
        CheckM(asmCSharp, "DistortCameraFX", "DrawRenderers", 2);
        CheckM(asmCSharp, "DistortCameraFX", "OnPreCull", 0);
        CheckM(asmCSharp, "DistortCameraFX", "OnRenderImage", 2);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "CameraRender", 1);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "RemoveCommandBuffersForCamera", 1);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "UpdateInstancesBuffers", 0);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "ReInitialize", 0);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "ClearCamerasData", 0);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "ClearDecals", 0);
        CheckM(asmCSharp, "StaticDeferredDecalRenderer", "RemoveDecal", 2);
        CheckM(asmCSharp, "PrismEffects", "OnRenderImageInternal", 2);
        CheckM(unityPost, "UnityEngine.Rendering.PostProcessing.PostProcessLayer", "OnRenderImage", 2);
        CheckM(unityPost, "UnityEngine.Rendering.PostProcessing.PostProcessLayer", "BuildCommandBuffers", 0);
        CheckM(unityPost, "UnityEngine.Rendering.PostProcessing.PostProcessLayer", "InitLegacy", 0);
        CheckM(unityPost, "UnityEngine.Rendering.PostProcessing.PostProcessLayer", "RemoveBuffers", 0);
        CheckM(asmCSharp, "RainScreenDrops", "OnRenderImage", 2);
        CheckM(asmCSharp, "ScreenWater", "OnRenderImage", 2);
        CheckM(unityPost, "SSAAPropagator", "FillCommandBuffer", 3);
        CheckM(unityPost, "SSAAPropagatorOpaque", "OnRenderImage", 2);
        CheckM(unityPost, "SSAA", "Switch", 1);
        CheckM(unityPost, "SSAAImpl", "Awake", 0);
        CheckM(unityPost, "SSAAImpl", "ApplySwitch", 0);
        CheckM(unityPost, "SSAAImpl", "OnRenderImage", 2);
        CheckM(asmCSharp, "DistantShadow", "CheckCommandBuffers", 0);
        CheckM(asmCSharp, "DistantShadow", "DisableFeature", 0);
        CheckM(asmCSharp, "DistantShadow", "EnableFeature", 0);
        CheckM(asmCSharp, "ThermalVision", "Init", 0);
        CheckM(asmCSharp, "ThermalVision", "OnPreCull", 0);
        CheckM(asmCSharp, "BSG.CameraEffects.NightVision", "Init", 0);
        CheckM(asmCSharp, "BSG.CameraEffects.NightVision", "OnPreCull", 0);
        CheckM(asmCSharp, "BSG.CameraEffects.NightVision", "OnDisable", 0);
        CheckM(asmCSharp, "WaterRendererv2", "CameraRender", 1);
        CheckM(asmCSharp, "UltimateBloom", "CreateMaterials", 0);
        CheckM(asmCSharp, "UltimateBloom", "ComputeResolutionRelativeData", 0);
        CheckM(asmCSharp, "UltimateBloom", "ForceShadersReload", 0);
        CheckM(asmCSharp, "UltimateBloom", "CachedDownsample", 4);
        CheckM(asmCSharp, "UltimateBloom", "CachedUpsample", 5);
        CheckM(asmCSharp, "WetRenderer", "ManualOnRenderObject", 1);
        CheckM(asmCSharp, "WetRenderer", "Update", 0);
        CheckF(asmCSharp, "WetRenderer", "_cbManager");
        CheckF(asmCSharp, "WetRenderer", "Intensity");
        CheckM(asmCSharp, "WetRenderer", "get_WetOffMaskUsed", 0);
        CheckM(asmCSharp, "CC_Sharpen", "OnRenderImage", 2);
        CheckF(asmCSharp, "CC_Sharpen", "strength");
        CheckF(asmCSharp, "CC_Sharpen", "DoDesaturate");
        CheckM(asmCSharp, "CC_Vintage", "OnRenderImage", 2);
        CheckF(asmCSharp, "CC_Vintage", "filter");
        CheckF(asmCSharp, "CC_Vintage", "m_CurrentFilter");
        CheckF(asmCSharp, "CC_LookupFilter", "lookupTexture");

        // DynamicDecalOpt
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "OnPreCullCameraRender", 1);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "OnPreCameraRender", 1);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "Update", 0);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "CreateDynamicDecals", 0);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "DestroyDynamicDecals", 0);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "GetDynamicDecal", 6);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "ClearCamData", 0);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "Clear", 0);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "OnDestroy", 0);
        CheckF(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "_dynamicDecals");
        CheckF(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "_maxDynamicDecals");
        CheckF(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "_currentDynamicDecalIndex");
        CheckF(asmCSharp, "DeferredDecals.DeferredDecalRenderer", "_cameras");
        CheckM(asmCSharp, "DynamicDeferredDecalRenderer", "Init", 6);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer+ManagedMesh", "PasteProjectorIntoMiddle", 7);
        CheckM(asmCSharp, "DeferredDecals.DeferredDecalRenderer+ManagedMesh", "Dispose", 0);

        // OpticFixes (D1-D5)
        CheckM(unityPost, "UnityEngine.Rendering.PostProcessing.ScreenSpaceReflections", "IsEnabledAndSupported", 1);
        CheckM(unityPost, "UnityEngine.Rendering.PostProcessing.PostProcessLayer", "GetBundle", 0);
        CheckF(unityPost, "UnityEngine.Rendering.PostProcessing.PostProcessBundle", "m_Renderer");
        CheckM(asmCSharp, "AmbientLight", "InitAmbientBuffer", 2);
        CheckM(asmCSharp, "AmbientLight", "get_IsSSREnable", 0);
        CheckF(asmCSharp, "AmbientLight", "_screenAmbientBlock");
        CheckF(asmCSharp, "AmbientLight", "_reflectionWettingFunc");
        CheckF(asmCSharp, "AmbientLight", "ReflectionIntensity");
        CheckM(asmCSharp, "RainController", "get_Wetting", 0);
        CheckM(asmCSharp, "EFT.Animations.ProceduralWeaponAnimation", "method_1", 0);
        CheckM(asmCSharp, "EFT.CameraControl.CameraManager", "OpticCameraManagerOnCollimatorDisabled", 1);
        CheckM(unityPost, "SSAA", "DisableCollimatorRenderer", 1);
        CheckF(unityPost, "SSAA", "_objectId");
        CheckF(unityPost, "SSAA", "_collimatorRenderer");
        CheckF(unityPost, "SSAA", "_prop");
        CheckM(unityPost, "SSAAPropagator", "SetLensRenderer", 3, new[] { "opticLensRenderer", "sightNonLensRenderers", "otherWeaponRenderers" });
        CheckF(unityPost, "SSAAPropagator", "_opticLensRenderer");
        CheckF(unityPost, "SSAAPropagator", "_opticLensMaterial");
        CheckF(unityPost, "SSAAPropagator", "_sightNonLensRenderers");
        CheckF(unityPost, "SSAAPropagator", "_sightNonLensRenderersMaterials");
        CheckF(unityPost, "SSAAPropagator", "_otherWeaponRenderers");
        CheckF(unityPost, "SSAAPropagator", "_otherWeaponRenderersMaterials");
        CheckF(unityPost, "SSAAPropagator", "_collimatorRenderer");
        CheckM(asmCSharp, "SightModVisualControllers", "Init", 0);
        CheckM(asmCSharp, "EFT.CameraControl.OpticSight", "OnEnable", 0);
        CheckM(asmCSharp, "EFT.CameraControl.OpticSight", "OnDisable", 0);
        CheckF(asmCSharp, "ScopeZoomHandler", "_adjustableOpticData");

        // MenuUiOpt (Wave 7A + Wave 7B)
        CheckM(asmCSharp, "EFT.MongoID", "ConvertTimeStamp", 1);
        CheckM(asmCSharp, "EFT.MongoID", "ConvertCounter", 1);
        CheckM(asmCSharp, "EFT.InventoryLogic.ItemTemplate", "IsChildOf", 1);
        CheckM(asmCSharp, "EFT.ItemDeserializer", "CreateItem", 2);
        CheckM(asmCSharp, "JsonExtensions", "ParseJsonTo", 4);
        CheckM(asmCSharp, "EFT.WishlistManager", "add_OnAddInWishlist", 1);
        CheckM(asmCSharp, "EFT.WishlistManager", "remove_OnAddInWishlist", 1);
        CheckM(asmCSharp, "EFT.WishlistManager", "AddToWishlist", 3);
        CheckM(asmCSharp, "EFT.WishlistManager", "RemoveFromWishlist", 2);
        CheckM(asmCSharp, "EFT.WishlistManager", "ChangeItemGroup", 3);
        CheckM(asmCSharp, "EFT.HandBook.BaseHandbook`1", "IsChildOf", 2);
        CheckM(asmCSharp, "EFT.HandBook.Handbook", "Forget", 1);
        CheckM(asmCSharp, "EFT.HandBook.Handbook", "InsertInParent", 2);
        CheckM(asmCSharp, "EFT.HandBook.Handbook", "UpdateCompletableCount", 0);
        CheckM(asmCSharp, "EFT.UI.FilterPanel", "FilterItemByType", 2);
        CheckM(asmCSharp, "EFT.UI.FilterPanel", "SetFilterTabAlpha", 1);
        CheckM(asmCSharp, "EFT.UI.HandbookFilterPanel", "SetFilterTabAlpha", 1);
        CheckM(asmCSharp, "EFT.UI.HandbookFilterPanel", "SetBarterAlpha", 0);
        CheckF(asmCSharp, "EFT.UI.HandbookFilterPanel", "handbook");
        CheckF(asmCSharp, "EFT.UI.HandbookFilterPanel", "_registeredCategoryNodes");
        CheckF(asmCSharp, "EFT.UI.HandbookFilterPanel", "_registeredCategories");
        CheckF(asmCSharp, "EFT.UI.HandbookFilterPanel", "_barterCategoryIndex");
        CheckM(asmCSharp, "EFT.UI.DragAndDrop.TradingItemView", "SetPrice", 1);
        CheckM(asmCSharp, "EFT.UI.DragAndDrop.TradingItemView", "UpdateInfo", 0);
        CheckM(asmCSharp, "UI.DragAndDrop.ItemViews.WishlistGridView", "SetElementsActive", 1);
        CheckM(asmCSharp, "EFT.InventoryLogic.CompoundItem", "CalculateExtraSize", 4);
        CheckM(asmCSharp, "Diz.Binding.BindableEvent", "add_Event_0", 1);
        CheckM(asmCSharp, "Diz.Binding.BindableEvent", "remove_Event_0", 1);
        CheckF(asmCSharp, "Diz.Binding.BindableEvent", "_onChange");
        CheckM(asmCSharp, "EFT.UI.UICanvasScalerController", "add_OnResolutionChanged", 1);
        CheckM(asmCSharp, "EFT.UI.UICanvasScalerController", "remove_OnResolutionChanged", 1);
        CheckF(asmCSharp, "EFT.UI.UICanvasScalerController", "_onResolutionChanged");
        CheckM(asmCSharp, "EFT.InventoryLogic.ItemController", "add_ExamineEvent", 1);
        CheckM(asmCSharp, "EFT.InventoryLogic.ItemController", "remove_ExamineEvent", 1);
        CheckF(asmCSharp, "EFT.InventoryLogic.ItemController", "_examineEvent");
        CheckM(asmCSharp, "EFT.InventoryLogic.InventorySelectableItemContext+SelectionContextWrapper", "add_OnItemSelected", 1);
        CheckM(asmCSharp, "EFT.InventoryLogic.InventorySelectableItemContext+SelectionContextWrapper", "remove_OnItemSelected", 1);
        CheckF(asmCSharp, "EFT.InventoryLogic.InventorySelectableItemContext+SelectionContextWrapper", "_onItemSelected");
        CheckM(asmCSharp, "EFT.InventoryLogic.ItemContext", "add_OnDisposed", 1);
        CheckM(asmCSharp, "EFT.InventoryLogic.ItemContext", "remove_OnDisposed", 1);
        CheckF(asmCSharp, "EFT.InventoryLogic.ItemContext", "_onDisposed");

        // GPU-driven MipStreaming targets (GPUInstancer, WindowsManager, ImpostorsRenderer)
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerManager", "activeManagerList");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerManager", "runtimeDataList");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerManager", "instancingBounds");
        CheckM(asmCSharp, "GPUInstancer.GPUInstancerManager", "get_isCulled", 0);
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerTerrainManager", "_terrain");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerRuntimeData", "instanceCount");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerRuntimeData", "instanceLODs");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerRuntimeData", "shadowCasterMaterial");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerRuntimeData", "prototype");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerDetailPrototype", "prototypeTexture");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerDetailPrototype", "bumpMap");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerBillboard", "albedoAtlasTexture");
        CheckF(asmCSharp, "GPUInstancer.GPUInstancerBillboard", "normalAtlasTexture");
        CheckM(asmCSharp, "WindowsManager", "InstanceIsActive", 0);
        CheckF(asmCSharp, "WindowsManager", "WindowsMaterial");
        CheckF(asmCSharp, "WindowsManager", "_commandBuffers");
        CheckF(asmCSharp, "WindowsManager", "_requiredTexturesList");
        CheckF(asmCSharp, "EFT.Impostors.ImpostorsRenderer", "_drawInstance");
        CheckF(asmCSharp, "EFT.Impostors.ImpostorsRenderer", "_impostorsArray");
        CheckF(asmCSharp, "EFT.Impostors.ImpostorsDrawInstance", "_materialLoader");

        // BotSpawnOpt, BundleLoadOpt, AudioLoadingOpt, JobBudgetOpt
        CheckM(asmCSharp, "EFT.Game.Spawning.SpawnPointsCollection", "CreateFromScene", 2);
        CheckM(asmCSharp, "EFT.Game.Spawning.SpawnPointsCollection", "FixSpawns", 4, new[] { "logger", "markers", "zones", "parameters" });
        CheckM(asmCSharp, "EFT.Game.Spawning.SpawnPointMarker", "Create", 2);
        CheckM(asmCSharp, "FindObjectsProxy", "FindUnityObjectsOfType", 0);
        CheckM(asmCSharp, "InGameMemoryManagement", "Collect", 5);
        CheckM(asmCSharp, "InGameMemoryManagement", "CollectAsync", 0);
        CheckM(asmCSharp, "InGameMemoryManagement", "GetTotalAllocatedMemoryGB", 0);
        CheckM(asmCSharp, "InGameMemoryManagement", "get_Settings", 0);
        CheckF(asmCSharp, "InGameMemoryManagement+MemoryManagementSettings", "AggressiveGC");
        CheckM(asmCSharp, "Diz.Resources.EasyBundle", "LoadingCoroutine", 0);
        CheckM(asmCSharp, "Diz.Jobs.JobScheduler", "Yield", 2);
        CheckM(asmCSharp, "ShadersFinder", "InitShadersDictionary", 0);
        CheckF(asmCSharp, "ShadersFinder", "SHADERS");
        CheckF(asmCSharp, "ShadersFinder", "_isInited");
        CheckM(asmCSharp, "HTTPTransportManager", "ParseResponseToText", 2);
        CheckM(asmCSharp, "EFT.UnparsedDataConverter", "WriteJson", 3);
        CheckF(asmCSharp, "EFT.EftJsonConverters", "Converters");
        CheckF(asmCSharp, "JsonResponse", "err");
        CheckF(asmCSharp, "JsonResponse", "errmsg");
        CheckF(asmCSharp, "JsonResponse", "data");
        CheckF(asmCSharp, "JsonResponse", "crc");
        CheckF(asmCSharp, "UnparsedData", "JToken");
        CheckM(asmCSharp, "BotProfileClient", "LoadBots", 1);
        CheckM(asmCSharp, "DebugBotData", "Load", 0);
        CheckM(asmCSharp, "Audio.SpatialSystem.AudioBakeDataReader", "get_HasReachedMaxIterationsPerFrame", 0);
        CheckM(asmCSharp, "WeaponSoundPlayer", "Init", 1);
        CheckM(asmCSharp, "WeaponSoundPlayer", "set_IsSilenced", 1);
        CheckF(asmCSharp, "WeaponSoundPlayer", "_aimingSoundsBank");
        CheckF(asmCSharp, "WeaponSoundPlayer", "_verticalMountSounds");
        CheckM(asmCSharp, "Diz.Jobs.JobScheduler", "ExecuteContinuations", 0);
        CheckM(asmCSharp, "Diz.Jobs.JobScheduler", "get_HasLoopTicks", 0);
        CheckF(asmCSharp, "Diz.Jobs.JobScheduler", "_loop");
        CheckM(unityAudio, "UnityEngine.AudioSource", "Play", 1);
        CheckM(unityAudio, "UnityEngine.AudioSource", "PlayHelper", 2, new[] { "source", null! });
        CheckM(unityAudio, "UnityEngine.AudioSource", "PlayOneShotHelper", 3, new[] { "source", "clip", null! });
        CheckM(unityAudio, "UnityEngine.AudioClip", "LoadAudioData", 0);

        // LoadingFixes, SceneLoadOpt
        CheckM(asmCSharp, "EFT.TarkovApplication", "LocalGameMatching", 2, new[] { "timeAndWeather", "inTransition" });
        CheckM(asmCSharp, "EFT.TarkovApplication", "NetworkGameMatching", 2);
        CheckM(asmCSharp, "EFT.TarkovApplication", "GameReconnect", 5);
        CheckM(asmCSharp, "EFT.TarkovApplication", "LoadMapAndData", 4);
        CheckM(asmCSharp, "EFT.TarkovApplication", "GamePrepare", 1, new[] { "isRaid" });
        CheckM(asmCSharp, "EFT.TarkovApplication", "NetworkGameCreateJob", 4);
        CheckM(asmCSharp, "EFT.TarkovApplication", "ComebackToMainMenu", 0);
        CheckM(asmCSharp, "EFT.TarkovApplication", "OnApplicationLoaded", 0);
        CheckM(asmCSharp, "EFT.AbstractApplication", "Awake", 0);
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "ChangeVSync", 1);
        CheckM(asmCSharp, "EFT.Settings.Graphics.GraphicsSettingsController", "ChangeFramerate", 1);
        CheckM(asmCSharp, "EFT.UI.PreloaderUI", "ShowErrorScreen", 3);
        CheckM(asmCSharp, "EFT.UI.PreloaderUI", "ShowCriticalErrorScreen", 4);
        CheckM(asmCSharp, "EFT.Utilities.ClientMetricsEvents", "SetGameStarted", 0);
        CheckM(asmCSharp, "EFT.ObjectsFactory", "LoadBundlesAndCreatePools", 6, new[] { "pools" });
        CheckM(asmCSharp, "EFT.BaseLocalGame`1", "SpawnLoot", 1);
        CheckM(asmCSharp, "EFT.LoadScenesFromPresetOperation", "Execute", 7, new[] { null!, null!, null!, "loadInParallelMode", "allowSceneActivation" });
        CheckM(asmCSharp, "EFT.LoadScenesFromPresetOperation", "DirectLoadCoroutine", 2, new[] { "scenes", "progress" });
        CheckM(asmCSharp, "EFT.LoadScenesFromPresetOperation", "ParallelLoadCoroutine", 2);
        CheckF(asmCSharp, "EFT.LoadScenesFromPresetOperation", "_allowSceneActivation");
        CheckF(asmCSharp, "EFT.LoadScenesFromPresetOperation", "_cancellationToken");
        CheckF(asmCSharp, "EFT.LoadScenesFromPresetOperation", "_loadSceneOperations");
        CheckF(asmCSharp, "EFT.LoadScenesFromPresetOperation", "_subPresetsOperations");
        CheckF(asmCSharp, "EFT.LoadScenesFromPresetOperation", "_loadParallel");
        CheckF(asmCSharp, "EFT.LoadScenesFromPresetOperation", "_assetsManager");
        CheckM(asmCSharp, "EFT.AssetsManager.AssetsManager", "LoadScene", 5, new[] { null!, null!, null!, "allowSceneActivation" });
        CheckM(asmCSharp, "EFT.AssetsManager.AssetsManager+LoadSceneOperation", "Coroutine", 6);
        CheckM(asmCSharp, "EFT.AssetsManager.BundlesManager", "LoadBundleAsync", 2);
        CheckM(asmCSharp, "EFT.AssetsManager.BundlesManager", "get_DownloadingUrl", 0);
        CheckM(asmCSharp, "EFT.AssetsManager.BundlesManager", "get_Manifest", 0);
        CheckF(asmCSharp, "EFT.AssetsManager.BundlesManager", "_bundles");
        CheckF(asmCSharp, "EFT.AssetsManager.BundlesManager", "_loadBundleOperations");
        CheckF(sptCustom, "SPT.Custom.Utils.BundleManager", "Bundles");

        // ItemDatabaseOpt
        CheckM(asmCSharp, "EFT.ItemFactoryCreateOperation", "PrepareItemTemplatesForItemFactory", 2, new[] { "backendSession", "itemFactory" });
        CheckM(asmCSharp, "EFT.ItemFactoryCreateOperation", "GetItemFactoryCreationTask", 2);
        CheckM(asmCSharp, "EFT.ItemFactoryCreateOperation", "CreateItemFactory", 2);
        CheckF(asmCSharp, "EFT.ItemFactoryCreateOperation", "_itemFactoryCreationTask");
        CheckF(asmCSharp, "EFT.ItemFactory", "ItemTemplates");
        CheckF(asmCSharp, "EFT.ItemFactory", "_cachedItemNames");
        CheckF(asmCSharp, "EFT.ItemFactory", "_weaponBuildsStorage");
        CheckF(asmCSharp, "BackendRequestParams", "BackendMethod");
        CheckF(sptCommon, "SPT.Common.Http.RequestHandler", "HttpClient");
        CheckF(sptCommon, "SPT.Common.Http.RequestHandler", "IsLocal");
        CheckM(sptCommon, "SPT.Common.Http.Client", "get_HttpClient", 0);
        CheckM(sptCommon, "SPT.Common.Http.Client", "CreateNewHttpRequest", 2);
        CheckM(sptCommon, "SPT.Common.Http.Client", "PostAsync", 3);

        Console.WriteLine($"       Verified {checkedCount} critical EFT/Unity/SPT PE metadata targets against live DLLs");
    }

    private static void TestVolumetricLightMath()
    {
        // Orthographic box frustum: x in [-10, 10], y in [-10, 10], z in [0, 100] (inward normals).
        float[] boxPlanes =
        {
            1f, 0f, 0f, 10f,    // x >= -10
           -1f, 0f, 0f, 10f,    // x <= 10
            0f, 1f, 0f, 10f,    // y >= -10
            0f,-1f, 0f, 10f,    // y <= 10
            0f, 0f, 1f, 0f,     // z >= 0
            0f, 0f,-1f, 100f,   // z <= 100
        };

        // Point lights: inside, touching boundary with +1 m margin, strictly outside, zero/negative range, NaN
        Assert(VolumetricLightMath.IsPointLightVisible(boxPlanes, 0f, 0f, 50f, 5f), "center point visible");
        Assert(VolumetricLightMath.IsPointLightVisible(boxPlanes, 0f, 0f, -5.5f, 5f), "point touching near plane (+1m margin) visible");
        Assert(!VolumetricLightMath.IsPointLightVisible(boxPlanes, 0f, 0f, -7.0f, 5f), "point behind near plane culled");
        Assert(!VolumetricLightMath.IsPointLightVisible(boxPlanes, 20f, 0f, 50f, 5f), "point right of frustum culled");
        Assert(!VolumetricLightMath.IsPointLightVisible(boxPlanes, 0f, 0f, 110f, 5f), "point beyond far plane culled");
        Assert(!VolumetricLightMath.IsPointLightVisible(boxPlanes, 0f, 0f, 50f, 0f), "zero range point culled");
        Assert(!VolumetricLightMath.IsPointLightVisible(boxPlanes, 0f, 0f, 50f, float.NaN), "NaN range point culled");

        // Spot lights: pointing into frustum from behind near plane, pointing away behind camera, wide angle, far off side
        Assert(VolumetricLightMath.IsSpotLightVisible(boxPlanes, 0f, 0f, -15f, 0f, 0f, 1f, 30f, 45f), "spot behind camera shining forward into frustum visible");
        Assert(!VolumetricLightMath.IsSpotLightVisible(boxPlanes, 0f, 0f, -15f, 0f, 0f, -1f, 10f, 45f), "spot behind camera shining away culled");
        Assert(!VolumetricLightMath.IsSpotLightVisible(boxPlanes, 40f, 0f, 50f, 1f, 0f, 0f, 10f, 30f), "spot far right shining away culled");
        Assert(VolumetricLightMath.IsSpotLightVisible(boxPlanes, 18f, 0f, 50f, -1f, 0f, 0f, 20f, 40f), "spot right of frustum shining in visible");
        Assert(VolumetricLightMath.IsSpotLightVisible(boxPlanes, 0f, 0f, -500f, 0f, 0f, -1f, 10f, 178f), "near-180 deg spot stays conservatively visible");
        Assert(!VolumetricLightMath.IsSpotLightVisible(boxPlanes, 0f, 0f, 50f, 0f, 0f, 1f, 0f, 45f), "zero range spot culled");
        Assert(!VolumetricLightMath.IsSpotLightVisible(boxPlanes, 0f, 0f, 50f, 0f, 0f, 1f, 20f, 0f), "zero angle spot culled");

        // Verify bounding sphere strictly encloses spotlight apex and base rim across angles 5..170 deg
        for (int deg = 5; deg <= 170; deg += 15)
        {
            float range = 25f;
            float halfRad = (deg + VolumetricLightMath.SpotAnglePaddingDeg) * 0.5f * (MathF.PI / 180f);
            float rimR = range * MathF.Tan((deg + 1f) * 0.5f * (MathF.PI / 180f));
            // Place a tiny frustum right around the base rim point (rimR, 0, range)
            float[] rimFrustum =
            {
                1f, 0f, 0f, -(rimR - 0.1f),
               -1f, 0f, 0f,  (rimR + 0.1f),
                0f, 1f, 0f,  0.1f,
                0f,-1f, 0f,  0.1f,
                0f, 0f, 1f, -(range - 0.1f),
                0f, 0f,-1f,  (range + 0.1f),
            };
            Assert(VolumetricLightMath.IsSpotLightVisible(rimFrustum, 0f, 0f, 0f, 0f, 0f, 1f, range, deg),
                $"spot cone base rim must remain visible at {deg} deg (halfRad={halfRad:F2})");
        }
    }

    private static void TestMipStreamingMath()
    {
        // 1. Dynamic VRAM-aware memory budget across GPU tiers
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(16384, 55, 0, 2000f, 1024f) - 16384f * 0.55f) < 1e-2f, "16 GB @ 55%");
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(8192, 55, 0, 1500f, 1024f) - 8192f * 0.55f) < 1e-2f, "8 GB @ 55%");
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(24576, 55, 0, 3000f, 1024f) - 24576f * 0.55f) < 1e-2f, "24 GB @ 55%");

        // Explicit override clamps cleanly to [MinBudgetMb, MaxBudgetMb]
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(16384, 55, 6144, 2000f, 1024f) - 6144f) < 1e-2f, "explicit 6144 MB");
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(16384, 55, 100, 2000f, 1024f) - MipStreamingMath.MinBudgetMb) < 1e-2f, "explicit min clamp");
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(16384, 55, 99999, 2000f, 1024f) - MipStreamingMath.MaxBudgetMb) < 1e-2f, "explicit max clamp");

        // Non-streaming headroom floor scales smoothly (1024 MB on <= 8 GB / UMA up to 2560 MB on 16+ GB discrete)
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(16384, 40, 0, 9000f, 1024f) - (9000f + MipStreamingMath.MaxNonStreamingHeadroomMb)) < 1e-2f, "16 GB adaptive nonStream headroom floor");
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(8192, 40, 0, 4500f, 1024f) - 5524f) < 1e-2f, "8 GB keeps 1024 MB nonStream headroom floor");
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(8192, 55, 0, 7000f, 1024f) - 8192f * 0.80f) < 1e-2f, "80% VRAM ceiling");

        // Vanilla map budget respected when higher than percent target (up to 80% ceiling)
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(6144, 25, 0, 500f, 2048f) - 2048f) < 1e-2f, "vanilla map floor");

        // Unknown VRAM fallback + NaN/Inf safety
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(0, 55, 0, float.NaN, float.PositiveInfinity) - MipStreamingMath.FallbackAutoBudgetMb) < 1e-2f, "unknown VRAM fallback");
        Assert(Math.Abs(MipStreamingMath.ComputeMemoryBudgetMb(-1, 55, 0, 5000f, 1024f) - 6024f) < 1e-2f, "unknown VRAM with nonStream headroom");

        // 2. MaxLevelReduction across qualities
        Assert(MipStreamingMath.ComputeMaxLevelReduction(0) == 4, "Low -> 4");
        Assert(MipStreamingMath.ComputeMaxLevelReduction(1) == 3, "Med -> 3");
        Assert(MipStreamingMath.ComputeMaxLevelReduction(2) == 2, "High -> 2");
        Assert(MipStreamingMath.ComputeMaxLevelReduction(3) == 1, "Ultra -> 1");
        Assert(MipStreamingMath.ComputeMaxLevelReduction(-5) == 4, "neg quality clamp");
        Assert(MipStreamingMath.ComputeMaxLevelReduction(10) == 1, "high quality clamp");

        // 3. Upscaler mip bias (off, 1:1 DLAA, DLSS Quality/Balanced/Perf/UltraPerf, invalid)
        Assert(MipStreamingMath.ComputeUpscalerMipBias(false, 1280, 2560) == 0f, "upscaler off -> 0");
        Assert(MipStreamingMath.ComputeUpscalerMipBias(true, 2560, 2560) == 0f, "1:1 DLAA -> 0");
        Assert(MipStreamingMath.ComputeUpscalerMipBias(true, 1.0f) == 0f, "ratio 1.0 -> 0");
        Assert(MipStreamingMath.ComputeUpscalerMipBias(true, float.NaN) == 0f, "NaN ratio -> 0");
        Assert(MipStreamingMath.ComputeUpscalerMipBias(true, 0, 2560) == 0f, "zero inputW -> 0");

        float dlssQuality = MipStreamingMath.ComputeUpscalerMipBias(true, 2f / 3f);
        Assert(Math.Abs(dlssQuality - (MathF.Log2(2f / 3f) - 0.25f)) < 1e-4f, $"DLSS Quality bias {dlssQuality}");
        float dlssPerf = MipStreamingMath.ComputeUpscalerMipBias(true, 1280, 2560);
        Assert(Math.Abs(dlssPerf - (-1.25f)) < 1e-4f, $"DLSS Performance bias {dlssPerf}");
        float dlssUltra = MipStreamingMath.ComputeUpscalerMipBias(true, 1f / 3f);
        Assert(dlssUltra >= -2.0f && dlssUltra < -1.8f, $"DLSS UltraPerf bias {dlssUltra}");

        // Camera streaming bias combines quality + SDMode + upscaler + optic offset
        Assert(Math.Abs(MipStreamingMath.ComputeCameraStreamingBias(2, false, false, 1f, 0f) - 0f) < 1e-4f, "High native");
        Assert(Math.Abs(MipStreamingMath.ComputeCameraStreamingBias(2, true, false, 1f, 0f) - 1f) < 1e-4f, "High SDMode");
        Assert(Math.Abs(MipStreamingMath.ComputeCameraStreamingBias(1, false, true, 0.5f, 0.5f) - (1f - 1.25f + 0.5f)) < 1e-4f, "Med + Perf + Optic +0.5");
        Assert(Math.Abs(MipStreamingMath.ComputeCameraStreamingBias(2, false, false, 1f, float.NaN) - 0f) < 1e-4f, "NaN optic offset");

        // 4. Decal quadtree mip calculation (fixes vanilla -1 bug)
        int mipClose = MipStreamingMath.ComputeDecalQuadTreeMip(0, -1, 0, 10, out bool clearClose);
        Assert(!clearClose && mipClose == 0, $"close decal clamped to 0, not -1 (got {mipClose})");

        int mipMid = MipStreamingMath.ComputeDecalQuadTreeMip(3, -1, 1, 10, out bool clearMid);
        Assert(!clearMid && mipMid == 3, $"mid decal mip 3 (got {mipMid})");

        int mipFar = MipStreamingMath.ComputeDecalQuadTreeMip(9, 2, 1, 10, out bool clearFar);
        Assert(!clearFar && mipFar == 9, $"far decal clamped to maxMip 9 (got {mipFar})");

        MipStreamingMath.ComputeDecalQuadTreeMip(10, -1, 0, 10, out bool clearUnseen);
        Assert(clearUnseen, "unseen decal clears request");

        MipStreamingMath.ComputeDecalQuadTreeMip(0, 0, 0, 1, out bool clearSingle);
        Assert(clearSingle, "single-mip texture clears request");

        // 5. QuadTree bounds union expansion (fixes vanilla flag=false bug)
        bool init = false;
        float minX = 0f, minY = 0f, maxX = 0f, maxY = 0f;
        MipStreamingMath.ExpandBoundsRect(ref init, ref minX, ref minY, ref maxX, ref maxY, -10f, 20f, 4f);
        Assert(init && minX == -12f && maxX == -8f && minY == 18f && maxY == 22f, "first decal rect");
        MipStreamingMath.ExpandBoundsRect(ref init, ref minX, ref minY, ref maxX, ref maxY, 30f, -5f, -6f);
        Assert(init && minX == -12f && maxX == 33f && minY == -8f && maxY == 22f, "union of two decals");

        // 6. Decal quadtree pixel-factor accumulation (fixes vanilla / uvSpan loop blow-up & div0)
        {
            float maxH = 0f, maxV = 0f, closest = float.MaxValue;
            // 10 identical decals with uvSpan = 0.25 at dist = 2m, maxSize = 1m -> factor must stay 2.0 (not 2 * 4^9!)
            for (int k = 0; k < 10; k++)
            {
                MipStreamingMath.AccumulateDecalPixelsFactor(
                    0f, 0f, 2f, 1f, 0f, 0f, 0.25f, 0.5f,
                    ref maxH, ref maxV, ref closest);
            }
            Assert(Math.Abs(maxH - 2.0f) < 1e-4f, $"no exponential uvW blow-up (got {maxH})");
            Assert(Math.Abs(maxV - 1.0f) < 1e-4f, $"no exponential uvH blow-up (got {maxV})");
            Assert(Math.Abs(closest - 2.0f) < 1e-4f, $"closest dist 2.0 (got {closest})");

            // Degenerate zero-UV, negative maxSize, NaN, and near-zero distance (< sqrt(0.001) clamps dist to 1.0)
            MipStreamingMath.AccumulateDecalPixelsFactor(0f, 0f, 1f, 10f, 0.5f, 0.5f, 0.5f, 0.5f, ref maxH, ref maxV, ref closest);
            Assert(Math.Abs(maxH - 2.0f) < 1e-4f && Math.Abs(maxV - 1.0f) < 1e-4f, "zero UV span ignored safely");

            MipStreamingMath.AccumulateDecalPixelsFactor(0f, 0f, 0f, -5f, 0f, 0f, 1f, 1f, ref maxH, ref maxV, ref closest);
            MipStreamingMath.AccumulateDecalPixelsFactor(float.NaN, 0f, 0f, 5f, 0f, 0f, 1f, 1f, ref maxH, ref maxV, ref closest);
            Assert(Math.Abs(closest - 1.0f) < 1e-4f, $"closest updated to 1.0 from zero-UV decal, unaffected by invalid (got {closest})");

            MipStreamingMath.AccumulateDecalPixelsFactor(0.01f, 0f, 0f, 3f, 0.75f, 0.5f, 0.25f, 0.0f, ref maxH, ref maxV, ref closest);
            Assert(Math.Abs(maxH - 6.0f) < 1e-4f && Math.Abs(maxV - 6.0f) < 1e-4f, $"inverted UV span + close clamp -> 6.0 (got {maxH}, {maxV})");
        }

        // 7. Upload buffer size (RAM-scaled auto + explicit override) and max file IO requests
        Assert(MipStreamingMath.ComputeUploadBufferMb(8192, 0) == 32, "8 GB RAM auto -> 32 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(12288, 0) == 32, "12 GB RAM auto -> 32 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(16100, 0) == 64, "16 GB usable RAM auto -> 64 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(24576, 0) == 64, "24 GB RAM auto -> 64 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(32512, 0) == 128, "32 GB usable RAM auto -> 128 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(65280, 0) == 128, "64 GB usable RAM auto -> 128 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(0, 0) == MipStreamingMath.AutoUploadBufferFallbackMb, "unknown RAM fallback -> 64 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(65280, 32) == 32, "explicit 32 MB overrides 64 GB auto");
        Assert(MipStreamingMath.ComputeUploadBufferMb(65280, 4) == MipStreamingMath.MinUploadBufferMb, "explicit min clamp -> 16 MB");
        Assert(MipStreamingMath.ComputeUploadBufferMb(65280, 9999) == MipStreamingMath.MaxUploadBufferMb, "explicit max clamp -> 256 MB");
        Assert(MipStreamingMath.MaxUploadBufferMb == 256, "upload buffer cap stays <= 256 MB so 2x scene-load boost fits Unity 512 MB limit");

        Assert(MipStreamingMath.ComputeMaxFileIoRequests(0) == MipStreamingMath.AutoMaxFileIoRequests, "auto IO -> 1024");
        Assert(MipStreamingMath.ComputeMaxFileIoRequests(-10) == MipStreamingMath.AutoMaxFileIoRequests, "neg IO -> 1024");
        Assert(MipStreamingMath.ComputeMaxFileIoRequests(512) == 512, "explicit 512 overrides auto 1024");
        Assert(MipStreamingMath.ComputeMaxFileIoRequests(64) == MipStreamingMath.MinMaxFileIoRequests, "explicit min clamp -> 256");
        Assert(MipStreamingMath.ComputeMaxFileIoRequests(99999) == MipStreamingMath.MaxMaxFileIoRequests, "explicit max clamp -> 4096");

        // 8. First-person weapon/hands mip-pin gating (dead / spectator / FreeCam / Hideout overview / Headless)
        Assert(MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: true, isFirstPerson: true, isAlive: true), "living 1P local player pins");
        Assert(!MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: true, isFirstPerson: true, isAlive: false), "dead local player unpins");
        Assert(!MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: true, isFirstPerson: false, isAlive: true), "living 3P / FreeCam / Hideout overview unpins");
        Assert(!MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: true, isFirstPerson: false, isAlive: false), "dead spectator / FreeCam unpins");
        Assert(!MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: false, isFirstPerson: true, isAlive: true), "null player / Headless unpins (1)");
        Assert(!MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: false, isFirstPerson: true, isAlive: false), "null player / Headless unpins (2)");
        Assert(!MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: false, isFirstPerson: false, isAlive: true), "null player / Headless unpins (3)");
        Assert(!MipStreamingMath.ShouldPinFirstPersonGear(hasPlayer: false, isFirstPerson: false, isAlive: false), "null player / Headless unpins (4)");

        // 9. DXGI 1.4 real-budget auto-sizing and low-headroom detection (6/8/16 GB GPUs)
        float b16 = MipStreamingMath.ComputeMemoryBudgetMb(16045, 55, 0, 4929f, 1900f, 15277f, out bool low16);
        Assert(Math.Abs(b16 - 16045f * 0.55f) < 1e-2f && !low16, $"16 GB DXGI normal: {b16}, low={low16}");

        // 8 GB GPU under external VRAM pressure (DXGI budget 6250 MB -> reserve 768 MB -> safe ceiling 5482 MB)
        float b8Press = MipStreamingMath.ComputeMemoryBudgetMb(8192, 55, 0, 5200f, 1900f, 6250f, out bool low8Press);
        Assert(Math.Abs(b8Press - (6250f - 768f)) < 1e-2f && low8Press, $"8 GB DXGI pressured ceiling + low headroom: {b8Press}, low={low8Press}");

        // 8 GB GPU on clean desktop (DXGI budget 7450 MB -> reserve 894 MB -> safe ceiling 6556 MB)
        float b8Clean = MipStreamingMath.ComputeMemoryBudgetMb(8192, 55, 0, 5400f, 1900f, 7450f, out bool low8Clean);
        Assert(Math.Abs(b8Clean - 6424f) < 1e-2f && !low8Clean, $"8 GB DXGI clean headroom floor: {b8Clean}, low={low8Clean}");

        // 6 GB GPU (DXGI budget 5300 MB -> reserve 768 MB -> ceiling 4532 MB)
        float b6 = MipStreamingMath.ComputeMemoryBudgetMb(6144, 55, 0, 4200f, 1500f, 5300f, out bool low6);
        Assert(Math.Abs(b6 - (5300f - 768f)) < 1e-2f && low6, $"6 GB DXGI tight ceiling + low headroom: {b6}, low={low6}");

        // 10. GPU-driven renderer target mip math (quality, SDMode, distance bands, low-headroom yield)
        int gm0 = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 0f, 60f, 180f, 11, false, out bool gc0);
        Assert(!gc0 && gm0 == 0, $"High near -> mip 0 (got {gm0})");
        int gm1 = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 90f, 60f, 180f, 11, false, out bool gc1);
        Assert(!gc1 && gm1 == 1, $"High mid -> mip 1 (got {gm1})");
        int gm2 = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 200f, 60f, 180f, 11, false, out bool gc2);
        Assert(gc2, "Far beyond halfDetailDist clears request");
        int gmLow = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 10f, 60f, 180f, 11, true, out bool gcLow);
        Assert(!gcLow && gmLow == 1, $"Low headroom steps down +1 mip (got {gmLow})");
        int gmMedSd = MipStreamingMath.ComputeGpuDrivenTargetMip(1, true, 15f, 60f, 180f, 11, false, out bool gcMedSd);
        Assert(!gcMedSd && gmMedSd == 2, $"Med+SDMode near -> mip 2 (got {gmMedSd})");
        MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, float.NaN, 60f, 180f, 11, false, out bool gcNan);
        Assert(gcNan, "NaN distance clears request");

        // M2 regression: targets at or beyond maxLevelReduction cannot sharpen beyond Unity's default floor and must
        // clear instead of looping. The mipmap limit never makes a request futile; it only raises the mip to the limit.
        int gmClampOk = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 10f, 60f, 180f, 11, false, maxLevelReduction: 2, activeMipmapLimit: 0, out bool gcClampOk);
        Assert(!gcClampOk && gmClampOk == 0, $"High near with maxRed=2 -> mip 0 (got {gmClampOk})");
        MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 90f, 60f, 180f, 11, true, maxLevelReduction: 2, activeMipmapLimit: 0, out bool gcClampAtFloor);
        Assert(gcClampAtFloor, "High mid + lowHeadroom (mip=2 >= maxRed=2) must clear instead of write-looping");
        MipStreamingMath.ComputeGpuDrivenTargetMip(2, true, 90f, 60f, 180f, 11, true, maxLevelReduction: 2, activeMipmapLimit: 0, out bool gcClampOverFloor);
        Assert(gcClampOverFloor, "High+SDMode mid + lowHeadroom (mip=3 >= maxRed=2) must clear");
        int gmLimit0 = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 10f, 60f, 180f, 11, false, maxLevelReduction: 2, activeMipmapLimit: 1, out bool gcLimit0);
        Assert(!gcLimit0 && gmLimit0 == 1, $"activeMipmapLimit=1 raises mip 0 to the limit without clearing (got {gmLimit0})");
        int gmLimit1 = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 90f, 60f, 180f, 11, false, maxLevelReduction: 2, activeMipmapLimit: 1, out bool gcLimit1);
        Assert(!gcLimit1 && gmLimit1 == 1, $"activeMipmapLimit=1 with maxRed=2: mip 1 < maxRed stays (got {gmLimit1})");
        int gmLimitMax = MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 10f, 60f, 180f, 11, false, maxLevelReduction: 2, activeMipmapLimit: 2, out bool gcLimitMax);
        Assert(!gcLimitMax && gmLimitMax == 2, $"activeMipmapLimit==maxRed raises mip 0 to the limit without clearing (got {gmLimitMax})");
        MipStreamingMath.ComputeGpuDrivenTargetMip(2, false, 10f, 60f, 180f, 11, false, maxLevelReduction: int.MinValue, activeMipmapLimit: 2, out bool gcUnderflow);
        Assert(gcUnderflow, "defensive int.MinValue maxLevelReduction clears without underflow");

        // 11. UMA / APU shared-memory budget sizing (512 MB, 2 GB, and 4 GB ROG Ally carveouts + negative discrete bounds)
        float bUma = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 512,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 2000f,
            vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 7200f,
            dxgiDedicatedVramMb: 512f,
            systemRamMb: 16384,
            out bool lowUma);
        Assert(Math.Abs(bUma - (7200f * 0.55f)) < 1e-2f && !lowUma, $"UMA 512MB carveout / 7.2GB DXGI -> 3960 MB (got {bUma}, low={lowUma})");

        // 2 GB APU carveout with 7.2 GB WDDM shared local budget -> UMA (> 2048 * 1.5 = 3072 MB)
        float bUma2g = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 2048,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 2500f,
            vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 7200f,
            dxgiDedicatedVramMb: 2048f,
            systemRamMb: 16384,
            out bool lowUma2g);
        Assert(Math.Abs(bUma2g - (7200f * 0.55f)) < 1e-2f && !lowUma2g, $"UMA 2GB carveout / 7.2GB DXGI -> 3960 MB (got {bUma2g}, low={lowUma2g})");

        // 4 GB handheld/APU carveout (e.g., ROG Ally) with 12 GB WDDM shared local budget -> UMA (> 4096 * 1.25 = 5120 MB)
        float bUma4g = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 4096,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 4000f,
            vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 12000f,
            dxgiDedicatedVramMb: 4096f,
            systemRamMb: 32768,
            out bool lowUma4g);
        Assert(Math.Abs(bUma4g - (12000f * 0.55f)) < 1e-2f && !lowUma4g, $"UMA 4GB carveout / 12GB DXGI -> 6600 MB (got {bUma4g}, low={lowUma4g})");

        // 16 GB Windows handheld with 4 GB UMA carveout and 5500 MB WDDM budget (> 4096 * 1.25 = 5120 MB) stays in UMA mode
        float bUma16g4g = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 4096,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 3500f,
            vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 5500f,
            dxgiDedicatedVramMb: 4096f,
            systemRamMb: 16384,
            out bool lowUma16g4g);
        Assert(Math.Abs(bUma16g4g - 4524f) < 1e-2f && !lowUma16g4g, $"Windows 16GB handheld 4GB carveout stays UMA (got {bUma16g4g}, low={lowUma16g4g})");

        // 12. Linux / Wine / Proton Steam Deck RADV unified-memory cap (50% system RAM) + discrete Linux GPUs + bogus DXGI sanity guard
        float bSteamDeck = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 13000,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 13000f,
            dxgiDedicatedVramMb: 13000f,
            systemRamMb: 16384,
            isWine: true,
            gpuVendorId: 0x1002,
            dxgiNonLocalBudgetMb: 0f,
            out bool lowDeck,
            out bool deckRej);
        Assert(Math.Abs(bSteamDeck - 8192f) < 1e-2f && !lowDeck && !deckRej,
            $"Steam Deck RADV/DXVK 16GB unified RAM capped at 50% (8192 MB, got {bSteamDeck})");

        // High #2 regression: Steam Deck RADV unified APU with bogus low DXGI Budget (512 MB) rejects DXGI -> safe 50% RAM fallback
        float bDeckBogus = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 13000,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 512f,
            dxgiDedicatedVramMb: 13000f,
            systemRamMb: 16384,
            isWine: true,
            gpuVendorId: 0x1002,
            dxgiNonLocalBudgetMb: 0f,
            out bool lowDeckBogus,
            out bool deckBogusRej);
        Assert(deckBogusRej && Math.Abs(bDeckBogus - 8192f) < 1e-2f && !lowDeckBogus,
            $"Steam Deck bogus 512 MB DXGI rejected cleanly -> 8192 MB fallback (got {bDeckBogus}, rej={deckBogusRej})");

        // High #1 regressions: discrete Linux/Wine NVIDIA & AMD GPUs must NOT be capped at 50% system RAM
        float bWineNv16 = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 16045,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15200f,
            dxgiDedicatedVramMb: 16045f,
            systemRamMb: 16384,
            isWine: true,
            gpuVendorId: MipStreamingMath.NvidiaVendorId,
            dxgiNonLocalBudgetMb: 0f,
            out bool lowWineNv16,
            out bool wineNv16Rej);
        Assert(bWineNv16 > 12000f && !lowWineNv16 && !wineNv16Rej,
            $"Wine discrete NVIDIA 16GB on 16GB RAM keeps discrete budget (got {bWineNv16})");

        float bWineNv5090 = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 32768,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 0f,
            dxgiDedicatedVramMb: 0f,
            systemRamMb: 32768,
            isWine: true,
            gpuVendorId: MipStreamingMath.NvidiaVendorId,
            dxgiNonLocalBudgetMb: 0f,
            out bool lowWine5090,
            out bool wine5090Rej);
        Assert(Math.Abs(bWineNv5090 - 32768f * 0.80f) < 1e-2f && !lowWine5090 && !wine5090Rej,
            $"Wine discrete NVIDIA 32GB on 32GB RAM (DXGI OFF) keeps 80% VRAM (got {bWineNv5090})");

        float bWineAmdDisc = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 16384,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15200f,
            dxgiDedicatedVramMb: 16384f,
            systemRamMb: 16384,
            isWine: true,
            gpuVendorId: 0x1002,
            dxgiNonLocalBudgetMb: 8192f,
            out bool lowWineAmd,
            out bool wineAmdRej);
        Assert(bWineAmdDisc > 12000f && !lowWineAmd && !wineAmdRej,
            $"Wine discrete AMD 16GB (separate 8GB non-local heap) keeps discrete budget (got {bWineAmdDisc})");

        float bWineAmd24NoDxgi = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 24576,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 0f,
            dxgiDedicatedVramMb: 0f,
            systemRamMb: 32768,
            isWine: true,
            gpuVendorId: 0x1002,
            dxgiNonLocalBudgetMb: 0f,
            out bool lowWineAmd24,
            out bool wineAmd24Rej);
        Assert(Math.Abs(bWineAmd24NoDxgi - 24576f * 0.80f) < 1e-2f && !lowWineAmd24 && !wineAmd24Rej,
            $"Wine discrete AMD 24GB on 32GB RAM (DXGI OFF) keeps 80% VRAM (got {bWineAmd24NoDxgi})");

        // Windows discrete 16 GB GPU on 16 GB RAM must NOT be misclassified as Wine unified memory
        float bWinDisc16 = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 16384,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15200f,
            dxgiDedicatedVramMb: 16384f,
            systemRamMb: 16384,
            isWine: false,
            out bool lowWin16,
            out bool win16Rej);
        Assert(bWinDisc16 > 12000f && !lowWin16 && !win16Rej,
            $"Windows discrete 16GB GPU keeps discrete ceiling (got {bWinDisc16})");

        // Bogus low DXGI budget (<20% of >=3.5 GB physical VRAM) rejected -> 80% physical VRAM fallback
        float bBogusDxgi = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 16384,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 5000f,
            vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 1024f,
            dxgiDedicatedVramMb: 16384f,
            systemRamMb: 32768,
            isWine: true,
            out bool lowBogus,
            out bool bogusRej);
        Assert(bogusRej && Math.Abs(bBogusDxgi - (16384f * 0.55f)) < 1e-2f && !lowBogus,
            $"Bogus 1024 MB DXGI on 16GB GPU rejected cleanly (got {bBogusDxgi}, rej={bogusRej})");

        // Medium #6 regression: real 4 GB GPU reporting 3960 MB (< 4096, >= 3584) still triggers bogus DXGI rejection
        float bBogus4g = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 3960,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 2000f,
            vanillaMapBudgetMb: 1024f,
            dxgiLocalBudgetMb: 512f,
            dxgiDedicatedVramMb: 3960f,
            systemRamMb: 16384,
            isWine: false,
            out bool lowBogus4g,
            out bool bogus4gRej);
        Assert(bogus4gRej && Math.Abs(bBogus4g - 3960f * 0.80f) < 1e-2f && !lowBogus4g,
            $"Bogus 512 MB DXGI on 3960 MB (4GB) GPU rejected cleanly (got {bBogus4g}, rej={bogus4gRej})");

        // Legitimate 8 GB GPU under heavy desktop pressure (2500 MB >= 20% = 1638 MB) is NOT rejected
        float bTightDxgi = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 8192,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 2000f,
            vanillaMapBudgetMb: 1024f,
            dxgiLocalBudgetMb: 2500f,
            dxgiDedicatedVramMb: 8192f,
            systemRamMb: 16384,
            isWine: false,
            out bool lowTight,
            out bool tightRej);
        Assert(!tightRej && Math.Abs(bTightDxgi - (2500f - 768f)) < 1e-2f && lowTight,
            $"Legitimate tight 2500 MB DXGI on 8GB GPU respected (got {bTightDxgi}, rej={tightRej})");

        // Negative boundary: 4 GB discrete GPU (DXGI 3600 <= 5120) stays discrete (3600 - 768 = 2832 MB ceiling)
        float bDisc4g = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 4096,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 2500f,
            vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 3600f,
            dxgiDedicatedVramMb: 4096f,
            systemRamMb: 32768,
            out bool lowDisc4g);
        Assert(Math.Abs(bDisc4g - (3600f - 768f)) < 1e-2f && lowDisc4g, $"Discrete 4GB GPU stays discrete (got {bDisc4g}, low={lowDisc4g})");

        // Negative boundary: 512 MB carveout with tiny 1200 MB DXGI budget (<= 1024 * 1.25 = 1280) does NOT trigger UMA
        float bTinyNotUma = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 512,
            vramBudgetPercent: 55,
            explicitBudgetMb: 0,
            nonStreamingMb: 0f,
            vanillaMapBudgetMb: 1024f,
            dxgiLocalBudgetMb: 1200f,
            dxgiDedicatedVramMb: 512f,
            systemRamMb: 16384,
            out _);
        Assert(Math.Abs(bTinyNotUma - 512f) < 1e-2f, $"512MB with 1200MB DXGI (<= 1280 anchor) stays non-UMA (got {bTinyNotUma})");

        // UMA with huge DXGI budget is still bounded by 50% of system RAM
        float bUmaRamCap = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 512,
            vramBudgetPercent: 80,
            explicitBudgetMb: 0,
            nonStreamingMb: 9000f,
            vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 14000f,
            dxgiDedicatedVramMb: 512f,
            systemRamMb: 16384,
            out bool lowUmaRamCap);
        Assert(Math.Abs(bUmaRamCap - 8192f) < 1e-2f && lowUmaRamCap, $"UMA capped at 50% of 16GB RAM = 8192 MB (got {bUmaRamCap}, low={lowUmaRamCap})");

        // 12. Schmitt-trigger low-headroom hysteresis & 64 MB budget write deadband (EF-H2 regression)
        Assert(!MipStreamingMath.ComputeLowHeadroomState(520f, 4000f, priorLowHeadroom: false), "520 MB does not enter low headroom");
        Assert(MipStreamingMath.ComputeLowHeadroomState(511f, 4000f, priorLowHeadroom: false), "511 MB enters low headroom");
        Assert(MipStreamingMath.ComputeLowHeadroomState(520f, 4000f, priorLowHeadroom: true), "520 MB stays in low headroom (hysteresis)");
        Assert(MipStreamingMath.ComputeLowHeadroomState(703f, 4000f, priorLowHeadroom: true), "703 MB stays in low headroom");
        Assert(!MipStreamingMath.ComputeLowHeadroomState(704f, 4000f, priorLowHeadroom: true), "704 MB exits low headroom");
        Assert(!MipStreamingMath.ComputeLowHeadroomState(100f, 0f, priorLowHeadroom: true), "0 nonStreaming exits low headroom");

        Assert(MipStreamingMath.ShouldApplyBudgetChange(0f, 4096f, hasAppliedBudget: false), "first write always applies");
        Assert(!MipStreamingMath.ShouldApplyBudgetChange(4096f, 4159f, hasAppliedBudget: true), "63 MB delta suppressed by deadband");
        Assert(MipStreamingMath.ShouldApplyBudgetChange(4096f, 4160f, hasAppliedBudget: true), "64 MB delta applies");
        Assert(MipStreamingMath.ShouldApplyBudgetChange(4096f, 4100f, hasAppliedBudget: true, forceWrite: true), "forceWrite bypasses deadband");

        // 13. Unity 2022.3 cleared minimumMipmapLevel sentinel == 8 (EF-C4 regression)
        Assert(MipStreamingMath.IsMinimumMipmapLevelCleared(-1), "-1 treated as cleared");
        Assert(MipStreamingMath.IsMinimumMipmapLevelCleared(8), "8 sentinel treated as cleared");
        Assert(MipStreamingMath.IsMinimumMipmapLevelCleared(9), ">= 8 treated as cleared");
        for (int m = 0; m <= 7; m++)
            Assert(!MipStreamingMath.IsMinimumMipmapLevelCleared(m), $"mip {m} is active minimumMipmapLevel");

        // 14. Adaptive streaming headroom (1024-2560 MB on 10-16+ GB discrete) + WDDM dormant-texture relief
        Assert(Math.Abs(MipStreamingMath.ComputeStreamingHeadroomMb(6556f, isUnifiedMemory: false) - 1024f) < 1e-2f, "8 GB discrete stays 1024 MB");
        Assert(Math.Abs(MipStreamingMath.ComputeStreamingHeadroomMb(8192f, isUnifiedMemory: false) - 1024f) < 1e-2f, "ceiling==8192 boundary stays 1024 MB");
        Assert(Math.Abs(MipStreamingMath.ComputeStreamingHeadroomMb(10240f, isUnifiedMemory: false) - 1792f) < 1e-2f, "mid 12 GB discrete scales linearly (1792 MB)");
        Assert(Math.Abs(MipStreamingMath.ComputeStreamingHeadroomMb(12288f, isUnifiedMemory: false) - 2560f) < 1e-2f, "16+ GB discrete reaches 2560 MB");
        Assert(Math.Abs(MipStreamingMath.ComputeStreamingHeadroomMb(16384f, isUnifiedMemory: true) - 1024f) < 1e-2f, "unified memory stays 1024 MB regardless of ceiling");
        Assert(Math.Abs(MipStreamingMath.ComputeStreamingHeadroomMb(float.NaN, isUnifiedMemory: false) - 1024f) < 1e-2f, "NaN ceiling stays 1024 MB");

        // Fresh 16 GB Lighthouse raid (nonStream 5206 MB): 55% target (8787 MB) already exceeds 5206 + 2560 = 7766 MB -> unchanged
        float b16Fresh = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 15977, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 5206f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15209f, dxgiDedicatedVramMb: 15977f, systemRamMb: 65536,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 32000f,
            dxgiLocalUsageMb: 6200f, currentTextureMb: 6251f,
            out bool low16Fresh, out bool rej16Fresh);
        Assert(Math.Abs(b16Fresh - 15977f * 0.55f) < 1e-1f && !low16Fresh && !rej16Fresh,
            $"16 GB fresh Lighthouse keeps 55% target (got {b16Fresh:F1})");

        // Multi-raid 16 GB Lighthouse (nonStream 8561 MB, cur 9500 MB, DXGI 5412/15209 MB):
        // previously starved at 9585 MB (1024 MB headroom -> 215k mip uploads); now gets 8561 + 2560 = 11121 MB (< 13384 ceiling)
        float b16Multi = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 15977, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 8561f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15209f, dxgiDedicatedVramMb: 15977f, systemRamMb: 65536,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 32000f,
            dxgiLocalUsageMb: 5412f, currentTextureMb: 9500f,
            out bool low16Multi, out bool rej16Multi);
        Assert(Math.Abs(b16Multi - (8561f + 2560f)) < 1e-1f && !low16Multi && !rej16Multi,
            $"16 GB multi-raid Lighthouse gets 2560 MB headroom (got {b16Multi:F1})");

        // Heavy-modded 16 GB with WDDM-evicted dormant textures (nonStream 12500, cur 13300, dxgiUsage 6800, ceiling 13384):
        // dormantCredit = min(13300 - 6800, 4096) = 4096 -> effectiveCeiling = 17480 -> budget = 15060 MB
        float b16Dormant = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 15977, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 12500f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15209f, dxgiDedicatedVramMb: 15977f, systemRamMb: 65536,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 32000f,
            dxgiLocalUsageMb: 6800f, currentTextureMb: 13300f,
            out bool low16Dormant, out _);
        Assert(Math.Abs(b16Dormant - 15060f) < 1e-1f && !low16Dormant,
            $"16 GB dormant-texture relief yields 15060 MB (got {b16Dormant:F1})");

        // Fixed-point stability proof: uploading +1760 MB of streaming textures raises BOTH currentTextureMb and dxgiLocalUsageMb
        // by +1760 MB, so (currentTextureMb - dxgiLocalUsageMb) stays identical and budget has 0.00 MB oscillation
        float b16DormantAfterUpload = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 15977, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 12500f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15209f, dxgiDedicatedVramMb: 15977f, systemRamMb: 65536,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 32000f,
            dxgiLocalUsageMb: 6800f + 1760f, currentTextureMb: 13300f + 1760f,
            out _, out _);
        Assert(Math.Abs(b16DormantAfterUpload - b16Dormant) < 1e-3f,
            $"dormant-texture relief must be fixed-point invariant to streaming uploads ({b16Dormant:F1} vs {b16DormantAfterUpload:F1})");

        // Real VRAM saturation (zero dormant textures: cur 12500, dxgiUsage 12800): dormantCredit == 0, strictly capped at raw ceiling 13384 MB
        float b16Saturated = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 15977, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 11500f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 15209f, dxgiDedicatedVramMb: 15977f, systemRamMb: 65536,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 32000f,
            dxgiLocalUsageMb: 12800f, currentTextureMb: 12500f,
            out bool low16Sat, out _);
        float expected16Ceiling = 15209f - (15209f * 0.12f);
        Assert(Math.Abs(b16Saturated - expected16Ceiling) < 1e-1f && !low16Sat,
            $"16 GB active VRAM saturation stays strictly capped at raw DXGI ceiling (got {b16Saturated:F1}, expected {expected16Ceiling:F1})");

        // External DXGI pressure on 16 GB GPU (OBS/Chrome drops DXGI budget to 9200 MB -> ceiling 8096 <= 8192):
        // headroom automatically tightens back to 1024 MB (at 40% target = 6391 -> 6500 + 1024 = 7524) and dormant relief stays off
        float b16ExtPress = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 15977, vramBudgetPercent: 40, explicitBudgetMb: 0,
            nonStreamingMb: 6500f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 9200f, dxgiDedicatedVramMb: 15977f, systemRamMb: 65536,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 32000f,
            dxgiLocalUsageMb: 4000f, currentTextureMb: 7000f,
            out bool low16Ext, out _);
        Assert(Math.Abs(b16ExtPress - 7524f) < 1e-1f && !low16Ext,
            $"16 GB under heavy external DXGI pressure tightens headroom to 1024 MB (got {b16ExtPress:F1})");

        float b16ExtPressCap = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 15977, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 7800f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 9200f, dxgiDedicatedVramMb: 15977f, systemRamMb: 65536,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 32000f,
            dxgiLocalUsageMb: 4000f, currentTextureMb: 8300f,
            out bool low16ExtCap, out _);
        Assert(Math.Abs(b16ExtPressCap - 8096f) < 1e-1f && low16ExtCap,
            $"16 GB under heavy external DXGI pressure disables dormant relief and caps at 8096 MB (got {b16ExtPressCap:F1})");

        // 12 GB discrete GPU multi-raid (ceiling = 11500 * 0.88 = 10120 -> headroom ~1745 MB)
        float b12Multi = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 12288, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 7500f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 11500f, dxgiDedicatedVramMb: 12288f, systemRamMb: 32768,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 16000f,
            dxgiLocalUsageMb: 6000f, currentTextureMb: 8200f,
            out bool low12Multi, out _);
        float expected12Headroom = MipStreamingMath.ComputeStreamingHeadroomMb(11500f * 0.88f, isUnifiedMemory: false);
        Assert(Math.Abs(b12Multi - (7500f + expected12Headroom)) < 1e-1f && !low12Multi && expected12Headroom > 1700f && expected12Headroom < 1800f,
            $"12 GB multi-raid gets scaled headroom {expected12Headroom:F1} MB (budget={b12Multi:F1})");

        // Rejected bogus DXGI budget must NOT apply dormant-texture relief
        float b16RejDormant = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 16384, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 12500f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 1024f, dxgiDedicatedVramMb: 16384f, systemRamMb: 32768,
            isWine: true, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 0f,
            dxgiLocalUsageMb: 500f, currentTextureMb: 13000f,
            out _, out bool rejDormant);
        Assert(rejDormant && Math.Abs(b16RejDormant - 16384f * 0.80f) < 1e-1f,
            $"rejected DXGI budget disables dormant relief and caps at 80% VRAM (got {b16RejDormant:F1})");

        // 15. External in-process non-texture local VRAM deduction (e.g. TraceSixRT.dll D3D12 heaps + 3D RTs)
        // Normal usage within baseline reserve (nonTex = 500 <= 894) -> unchanged baseline reserve
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(7450f, 5000f, 4500f) - 894f) < 1e-2f,
            "normal non-texture usage within 12% reserve keeps exact baseline");
        // Missing usage or currentTex -> unchanged baseline reserve
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(7450f, 0f, 4500f) - 894f) < 1e-2f,
            "zero usage keeps exact baseline reserve");
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(7450f, 5000f, 0f) - 894f) < 1e-2f,
            "zero currentTextureMb keeps exact baseline reserve");

        // 8 GB GPU with TraceSixRT (~1.6 GB non-texture local VRAM: dxgiUsage=6100, currentTex=4500 -> nonTex=1600 > 894)
        // Effective ceiling = 7450 - 1600 = 5850 MB (textures + non-texture local stay <= 7450 MB WDDM budget)
        float b8TraceSix = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 8192, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 5400f, vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 7450f, dxgiDedicatedVramMb: 8192f, systemRamMb: 32768,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 16000f,
            dxgiLocalUsageMb: 6100f, currentTextureMb: 4500f,
            out bool low8TraceSix, out _);
        Assert(Math.Abs(b8TraceSix - 5850f) < 1e-1f && low8TraceSix,
            $"8 GB GPU with 1.6 GB TraceSixRT D3D12 tightens ceiling to 5850 MB (got {b8TraceSix:F1}, low={low8TraceSix})");

        // Fixed-point stability: uploading +400 MB streaming textures raises BOTH dxgiUsage and currentTex by +400 MB
        float b8TraceSixAfterUpload = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 8192, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 5400f, vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 7450f, dxgiDedicatedVramMb: 8192f, systemRamMb: 32768,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 16000f,
            dxgiLocalUsageMb: 6100f + 400f, currentTextureMb: 4500f + 400f,
            out _, out _);
        Assert(Math.Abs(b8TraceSixAfterUpload - b8TraceSix) < 1e-3f,
            $"external non-texture deduction must be fixed-point invariant to streaming uploads ({b8TraceSix:F1} vs {b8TraceSixAfterUpload:F1})");

        // 12 GB GPU with TraceSixRT (2.5 GB non-texture local VRAM: dxgiUsage=8000, currentTex=5500 -> ceiling = 11300 - 2500 = 8800)
        float b12TraceSix = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 12288, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 8000f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 11300f, dxgiDedicatedVramMb: 12288f, systemRamMb: 32768,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 16000f,
            dxgiLocalUsageMb: 8000f, currentTextureMb: 5500f,
            out bool low12TraceSix, out _);
        Assert(Math.Abs(b12TraceSix - 8800f) < 1e-1f && !low12TraceSix,
            $"12 GB GPU with 2.5 GB TraceSixRT tightens ceiling to 8800 MB (got {b12TraceSix:F1}, low={low12TraceSix})");

        // Extreme driver counter spike capped at 60% effective reserve (leaves >= 40% of DXGI budget for textures)
        float cappedRes = MipStreamingMath.ComputeEffectiveDxgiReserveMb(8000f, 7900f, 500f);
        Assert(Math.Abs(cappedRes - 8000f * MipStreamingMath.MaxEffectiveDxgiReserveFraction) < 1e-2f,
            $"extreme non-texture spike caps reserve at 60% of DXGI budget (got {cappedRes:F1})");

        // NaN / +/-Infinity / negative inputs sanitize cleanly to baseline reserve
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(7450f, float.NaN, 4500f) - 894f) < 1e-2f,
            "NaN usage keeps exact baseline reserve");
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(7450f, float.PositiveInfinity, 4500f) - 894f) < 1e-2f,
            "+Inf usage keeps exact baseline reserve");
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(7450f, -100f, 4500f) - 894f) < 1e-2f,
            "negative usage keeps exact baseline reserve");
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(7450f, 6100f, float.NegativeInfinity) - 894f) < 1e-2f,
            "-Inf currentTextureMb keeps exact baseline reserve");

        // Mutual exclusion with dormant-texture relief: when currentTex > dxgiUsage, reserve stays baseline
        Assert(Math.Abs(MipStreamingMath.ComputeEffectiveDxgiReserveMb(15209f, 6800f, 13300f) - (15209f * 0.12f)) < 1e-2f,
            "dormant-texture state (currentTex > dxgiUsage) keeps baseline reserve");

        // 6 GB GPU with 1.4 GB external non-texture local VRAM (dxgiBudget=5300, nonTex=1400 > 768 -> ceiling=3900)
        float b6TraceSix = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 6144, vramBudgetPercent: 55, explicitBudgetMb: 0,
            nonStreamingMb: 4200f, vanillaMapBudgetMb: 1500f,
            dxgiLocalBudgetMb: 5300f, dxgiDedicatedVramMb: 6144f, systemRamMb: 16384,
            isWine: false, gpuVendorId: MipStreamingMath.NvidiaVendorId, dxgiNonLocalBudgetMb: 8192f,
            dxgiLocalUsageMb: 4400f, currentTextureMb: 3000f,
            out bool low6TraceSix, out _);
        Assert(Math.Abs(b6TraceSix - 3900f) < 1e-1f && low6TraceSix,
            $"6 GB GPU with 1.4 GB external non-texture VRAM tightens ceiling to 3900 MB (got {b6TraceSix:F1}, low={low6TraceSix})");

        // UMA & Wine-unified GPUs also respect excess non-texture reserve
        float bUmaExt = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 512, vramBudgetPercent: 80, explicitBudgetMb: 0,
            nonStreamingMb: 5000f, vanillaMapBudgetMb: 1900f,
            dxgiLocalBudgetMb: 7200f, dxgiDedicatedVramMb: 512f, systemRamMb: 16384,
            isWine: false, gpuVendorId: 0x1002, dxgiNonLocalBudgetMb: 0f,
            dxgiLocalUsageMb: 5000f, currentTextureMb: 3000f,
            out bool lowUmaExt, out _);
        Assert(Math.Abs(bUmaExt - 5200f) < 1e-1f && lowUmaExt,
            $"UMA GPU with 2.0 GB external non-texture VRAM tightens ceiling to 5200 MB (got {bUmaExt:F1}, low={lowUmaExt})");

        float bWineExt = MipStreamingMath.ComputeMemoryBudgetMb(
            gpuVramMb: 13000, vramBudgetPercent: 80, explicitBudgetMb: 0,
            nonStreamingMb: 7000f, vanillaMapBudgetMb: 3350f,
            dxgiLocalBudgetMb: 10000f, dxgiDedicatedVramMb: 13000f, systemRamMb: 16384,
            isWine: true, gpuVendorId: 0x1002, dxgiNonLocalBudgetMb: 0f,
            dxgiLocalUsageMb: 7500f, currentTextureMb: 4500f,
            out bool lowWineExt, out _);
        Assert(Math.Abs(bWineExt - 7000f) < 1e-1f && lowWineExt,
            $"Wine unified GPU with 3.0 GB external non-texture VRAM tightens ceiling to 7000 MB (got {bWineExt:F1}, low={lowWineExt})");

        // 2-tick persistence filter: rejects single-tick scene-load spikes, confirms sustained TraceSixRT in 2 ticks,
        // and passes dormant-texture (usage <= currentTex) through untouched
        {
            float prev = 0f;
            bool hasPrev = false;
            // Tick 1 transient spike (+2100 MB non-texture) -> suppressed to currentTex (4500)
            float f1 = MipStreamingMath.FilterExternalNonTextureUsageMb(6600f, 4500f, ref prev, ref hasPrev);
            Assert(Math.Abs(f1 - 4500f) < 1e-2f && hasPrev && Math.Abs(prev - 2100f) < 1e-2f,
                $"single-tick transient spike suppressed (got {f1:F1})");
            // Tick 2 drops back to +500 MB -> confirmed = min(2100, 500) = 500 (within baseline reserve)
            float f2 = MipStreamingMath.FilterExternalNonTextureUsageMb(5000f, 4500f, ref prev, ref hasPrev);
            Assert(Math.Abs(f2 - 5000f) < 1e-2f && Math.Abs(prev - 500f) < 1e-2f,
                $"rebounding tick confirms min(2100, 500)=500 MB (got {f2:F1})");
            // Sustained TraceSixRT (+1600 MB across 2 ticks): tick 3 confirms min(500, 1600)=500, tick 4 confirms 1600
            float f3 = MipStreamingMath.FilterExternalNonTextureUsageMb(6100f, 4500f, ref prev, ref hasPrev);
            Assert(Math.Abs(f3 - 5000f) < 1e-2f, $"first TraceSixRT tick waits for confirmation (got {f3:F1})");
            float f4 = MipStreamingMath.FilterExternalNonTextureUsageMb(6100f, 4500f, ref prev, ref hasPrev);
            Assert(Math.Abs(f4 - 6100f) < 1e-2f, $"second TraceSixRT tick confirms sustained +1600 MB (got {f4:F1})");
            // Dormant-texture state (usage < currentTex) passes raw usage untouched and resets filter state
            float fDorm = MipStreamingMath.FilterExternalNonTextureUsageMb(4000f, 8000f, ref prev, ref hasPrev);
            Assert(Math.Abs(fDorm - 4000f) < 1e-2f && !hasPrev && prev == 0f,
                $"dormant state passes raw usage untouched and resets filter (got {fDorm:F1})");
        }
    }

    private static void TestAssetPoolPolicy()
    {
        // 1. AddToken duplicate-overwrite leak prevention
        Assert(AssetPoolPolicy.DecideAddToken(false, false, false, true, false, false) == AddTokenAction.AssignIncoming,
            "new key assigns incoming token");
        Assert(AssetPoolPolicy.DecideAddToken(true, true, false, true, false, false) == AddTokenAction.RepairNullEntryAndAssign,
            "corrupted null entry repaired and assigned");
        Assert(AssetPoolPolicy.DecideAddToken(true, false, false, true, false, false) == AddTokenAction.AssignIncoming,
            "existing entry with null/released token accepts fresh incoming token");
        Assert(AssetPoolPolicy.DecideAddToken(true, false, true, false, false, false) == AddTokenAction.KeepExisting,
            "live existing token never overwritten by null");
        Assert(AssetPoolPolicy.DecideAddToken(true, false, true, true, true, false) == AddTokenAction.KeepExisting,
            "live existing token never overwritten by already-released token");
        Assert(AssetPoolPolicy.DecideAddToken(true, false, true, true, false, true) == AddTokenAction.KeepExisting,
            "identical token reference is a no-op");
        Assert(AssetPoolPolicy.DecideAddToken(true, false, true, true, false, false) == AddTokenAction.ReleaseIncomingAndKeepExisting,
            "concurrent distinct live token releases incoming duplicate and keeps existing");

        // 2. UnloadPools leftover zombie classification
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(true, false, false, false, false, false, true) == UnloadLeftoverAction.RemoveKeyOnly,
            "null data entry removed regardless of active init");
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(false, false, false, false, false, false, false) == UnloadLeftoverAction.CancelReleaseAndRemove,
            "Source==null with no uncanceled InitAndFillPools cleaned safely");
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(false, false, false, false, false, false, true) == UnloadLeftoverAction.Keep,
            "Source==null preserved while uncanceled InitAndFillPools is mid-loop (prevents KeyNotFoundException)");
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(false, true, false, false, false, false, true) == UnloadLeftoverAction.CancelReleaseAndRemove,
            "incomplete Source.Task cleaned immediately (SetResult is synchronous before first await)");
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(false, true, true, true, false, true, true) == UnloadLeftoverAction.CancelReleaseAndRemove,
            "canceled Source.Task cleaned immediately even if DontDestroy");
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(false, true, true, false, true, true, false) == UnloadLeftoverAction.CancelReleaseAndRemove,
            "faulted Source.Task cleaned immediately without reading Task.Result");
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(false, true, true, false, false, true, false) == UnloadLeftoverAction.Keep,
            "valid completed DontDestroy pool kept for UnloadUselessPools");
        Assert(AssetPoolPolicy.ClassifyUnloadLeftover(false, true, true, false, false, false, false) == UnloadLeftoverAction.SafeQuickDisposeAndRemove,
            "stray completed non-DontDestroy pool safely quick-disposed and removed");

        // 3. Cross-raid DontDestroy retention policy & overflow safety
        Assert(AssetPoolPolicy.GetEffectiveRetentionDiff(1, flushOnRaidExit: false) == 1, "vanilla diff preserved when flush OFF");
        Assert(AssetPoolPolicy.GetEffectiveRetentionDiff(1, flushOnRaidExit: true) == -1, "flush ON lowers diff 1 -> -1");
        Assert(AssetPoolPolicy.GetEffectiveRetentionDiff(-2, flushOnRaidExit: true) == -2, "already stricter diff preserved");

        // Vanilla diff = 1 retains Hideout (0) and Raid 1 (1) at Raid 1 exit, and retains Raid 1 (1) even at Raid 2 exit!
        Assert(!AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 1, lastRaidUseNumber: 0, effectiveDiff: 1),
            "vanilla diff=1 keeps Hideout(0) at Raid 1 exit");
        Assert(!AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 1, lastRaidUseNumber: 1, effectiveDiff: 1),
            "vanilla diff=1 keeps Raid 1(1) at Raid 1 exit");
        Assert(!AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 2, lastRaidUseNumber: 1, effectiveDiff: 1),
            "vanilla diff=1 still keeps Raid 1(1) at Raid 2 exit");
        Assert(AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 3, lastRaidUseNumber: 1, effectiveDiff: 1),
            "vanilla diff=1 only evicts Raid 1(1) at Raid 3 exit");

        // Flush diff = -1 evicts Hideout (0) and Raid 1 (1) cleanly at Raid 1 exit (and Raid 0 fallback)
        Assert(AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 0, lastRaidUseNumber: 0, effectiveDiff: -1),
            "flush diff=-1 evicts raid 0 entries");
        Assert(AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 1, lastRaidUseNumber: 0, effectiveDiff: -1),
            "flush diff=-1 evicts Hideout(0) at Raid 1 exit");
        Assert(AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 1, lastRaidUseNumber: 1, effectiveDiff: -1),
            "flush diff=-1 evicts Raid 1(1) at Raid 1 exit");
        Assert(AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: 0, lastRaidUseNumber: -90, effectiveDiff: 1),
            "default LastRaidUseNumber=-90 evicted cleanly");
        Assert(AssetPoolPolicy.ShouldEvictDontDestroyPool(currentRaidNumber: int.MaxValue, lastRaidUseNumber: int.MinValue, effectiveDiff: 1),
            "no signed overflow on extreme raid numbers");

        // 4. Crash-safe dispose mode selection (guards ObjectDisposedException & null ParentObject NRE)
        Assert(AssetPoolPolicy.ChoosePoolDisposeMode(false, false, false, true) == PoolDisposeMode.Skip,
            "missing/invalid pool skips dispose");
        Assert(AssetPoolPolicy.ChoosePoolDisposeMode(true, true, false, true) == PoolDisposeMode.Skip,
            "already-disposed pool skips dispose (prevents ObjectDisposedException)");
        Assert(AssetPoolPolicy.ChoosePoolDisposeMode(true, false, true, true) == PoolDisposeMode.QuickDispose,
            "quickDispose uses QuickDispose");
        Assert(AssetPoolPolicy.ChoosePoolDisposeMode(true, false, false, false) == PoolDisposeMode.QuickDispose,
            "null ParentObject falls back to QuickDispose (prevents DestroyImmediate(ParentObject.gameObject) NRE)");
        Assert(AssetPoolPolicy.ChoosePoolDisposeMode(true, false, false, true) == PoolDisposeMode.FullDispose,
            "valid pool with ParentObject uses FullDispose");

        // 5. ReturnToPool after parent pool disposal (prevents error spam and orphaned GameObject leaks)
        Assert(AssetPoolPolicy.ClassifyReturnToPool(isStub: true, hasPoolParent: true, isPoolDisposed: true, isAlreadyDestroyed: false) == ReturnToPoolAction.RunVanilla,
            "stub objects always fall through to vanilla");
        Assert(AssetPoolPolicy.ClassifyReturnToPool(isStub: false, hasPoolParent: false, isPoolDisposed: false, isAlreadyDestroyed: false) == ReturnToPoolAction.RunVanilla,
            "null pool parent falls through to vanilla null-destroy path");
        Assert(AssetPoolPolicy.ClassifyReturnToPool(isStub: false, hasPoolParent: true, isPoolDisposed: false, isAlreadyDestroyed: false) == ReturnToPoolAction.RunVanilla,
            "live parent pool runs vanilla ReturnToPool");
        Assert(AssetPoolPolicy.ClassifyReturnToPool(isStub: false, hasPoolParent: true, isPoolDisposed: true, isAlreadyDestroyed: true) == ReturnToPoolAction.SkipAlreadyDestroying,
            "duplicate same-frame return on already-destroying orphan is skipped cleanly");
        Assert(AssetPoolPolicy.ClassifyReturnToPool(isStub: false, hasPoolParent: true, isPoolDisposed: true, isAlreadyDestroyed: false) == ReturnToPoolAction.CleanupAndDestroy,
            "non-stub object returning to disposed pool cleans up and destroys safely");
    }

    private static float SampleVanillaIncreaseBudget() => 1024f;
    private static void SampleVanillaRestoreBudget() { }
    private static float SampleHookIncreaseBudget() => 4096f;
    private static void SampleHookRestoreBudget() { }
    private static CancellationTokenSource SampleCtsFactory() => new();

    private sealed class SampleInstanceCallHost
    {
        public float SampleVanillaIncreaseBudget() => 1f;
        public static float SampleVanillaIncreaseBudget(int extraArg) => extraArg;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float SampleNegativeCallTargets(SampleInstanceCallHost host)
    {
        return host.SampleVanillaIncreaseBudget() + SampleInstanceCallHost.SampleVanillaIncreaseBudget(1);
    }

    private static async Task<int> SampleAsyncRenderModel(bool fail)
    {
        float budget = SampleVanillaIncreaseBudget();
        await Task.Yield();
        if (fail)
            throw new NullReferenceException("missing PreviewPivot");
        SampleVanillaRestoreBudget();
        return (int)budget;
    }

    private static void TestDebugPassSourceInvariants()
    {
        string repoRoot = FindRepoRoot();
        string clientDir = Path.Combine(repoRoot, "Client");
        string systemsDir = Path.Combine(clientDir, "Systems");

        // 1. 0.34.0 SPT 4.1.7+ & regression-fix source invariants:
        string mipSrcGuard = File.ReadAllText(Path.Combine(systemsDir, "MipStreamingFix.cs"));
        Assert(!Regex.IsMatch(mipSrcGuard, @"GraphicsSettingsController\.MipStreamingMemoryBudget\s*="),
            "MipStreamingFix must not overwrite GraphicsSettingsController.MipStreamingMemoryBudget");
        Assert(!Regex.IsMatch(mipSrcGuard, @"GraphicsSettingsController\.StreamingMipmapsMaxLevelReduction\s*="),
            "MipStreamingFix must not overwrite GraphicsSettingsController.StreamingMipmapsMaxLevelReduction");

        Assert(!File.Exists(Path.Combine(systemsDir, "RaidGcController.cs"))
            && !File.Exists(Path.Combine(systemsDir, "RaidGcMath.cs")),
            "RaidGcController and RaidGcMath must stay retired in 0.34.0 (SPT 4.1.7+ keeps GC enabled natively)");

        string monoPatchesSrc = File.ReadAllText(Path.Combine(clientDir, "NativePatches", "MonoRuntimePatches.cs"));
        Assert(monoPatchesSrc.Contains("GcCollectALittleRva = 0x4E2E6C", StringComparison.Ordinal)
            && monoPatchesSrc.Contains("GcCollectALittleOriginal", StringComparison.Ordinal)
            && monoPatchesSrc.Contains("GcCollectALittlePatched", StringComparison.Ordinal),
            "MonoRuntimePatches must include the 21-byte GC_collect_a_little RVA 0x4E2E6C guard");

        string jobWaitSrc = File.ReadAllText(Path.Combine(clientDir, "NativePatches", "UnityJobWaitPatch.cs"));
        Assert(jobWaitSrc.Contains("ExpectedPatchCount() => 4;", StringComparison.Ordinal)
            && !jobWaitSrc.Contains("LaneGutsWorkerSpin", StringComparison.Ordinal)
            && !jobWaitSrc.Contains("JobWorkerSpinUs", StringComparison.Ordinal),
            "UnityJobWaitPatch must keep ExpectedPatchCount() => 4 with LaneGutsWorkerSpin retired");

        string settingsSrc = File.ReadAllText(Path.Combine(clientDir, "Config", "Settings.cs"));
        Assert(Regex.IsMatch(settingsSrc, @"FixDistantShadowResolution\s*=\s*BindAdvanced\(config,\s*SectionCulling,\s*""[^""]+"",\s*true,"),
            "FixDistantShadowResolution must default to true with the 4-shader /O3 DistantShadow pipeline");

        string dsQualSrc = File.ReadAllText(Path.Combine(systemsDir, "DistantShadowQualityOpt.cs"));
        Assert(dsQualSrc.Contains("CanUseOptimizedPipeline", StringComparison.Ordinal)
            && dsQualSrc.Contains("DownscaleShaderAssetPath", StringComparison.Ordinal)
            && dsQualSrc.Contains("UpscaleShaderAssetPath", StringComparison.Ordinal)
            && dsQualSrc.Contains("BlurShaderAssetPath", StringComparison.Ordinal),
            "DistantShadowQualityOpt must guard resolution escalation with CanUseOptimizedPipeline and load all 4 optimized shaders");
        Match getCloneMatch = Regex.Match(dsQualSrc, @"private static Material GetOrCreateClonedMaterial\([\s\S]*?\r?\n    \}");
        Assert(getCloneMatch.Success && !getCloneMatch.Value.Contains("CopyPropertiesFromMaterial(", StringComparison.Ordinal),
            "DistantShadowQualityOpt.GetOrCreateClonedMaterial must not run CopyPropertiesFromMaterial per frame");
        Match setupPrefixMatch = Regex.Match(dsQualSrc, @"private static bool SetupComputeMaskPrefix\([\s\S]*?\r?\n    \}");
        Assert(setupPrefixMatch.Success
            && setupPrefixMatch.Value.Contains("if (!__runOriginal", StringComparison.Ordinal)
            && !setupPrefixMatch.Value.Contains("CopyPropertiesFromMaterial(", StringComparison.Ordinal)
            && setupPrefixMatch.Value.Contains("EnableShaderKeyword(blurMaskKw)", StringComparison.Ordinal)
            && setupPrefixMatch.Value.Contains("DisableShaderKeyword(blurMaskKw)", StringComparison.Ordinal),
            "DistantShadowQualityOpt.SetupComputeMaskPrefix must respect __runOriginal, avoid per-frame CopyPropertiesFromMaterial, and cleanly scope ENABLE_BLUR_MASK");

        string glassSrc = File.ReadAllText(Path.Combine(systemsDir, "StreetsGlassCullingOpt.cs"));
        Assert(glassSrc.Contains("StaticLodCuller.IsPendingBuild", StringComparison.Ordinal)
            && glassSrc.Contains("ShadowCasterCuller.IsWarmingUp", StringComparison.Ordinal)
            && glassSrc.Contains("GetSharedMaterials(SharedMaterialsScratch)", StringComparison.Ordinal)
            && glassSrc.Contains("AllCrossGroups.ToArray()", StringComparison.Ordinal),
            "StreetsGlassCullingOpt must defer warmup builds, snapshot AllCrossGroups, and reuse SharedMaterialsScratch");

        string jitKeysSrc = File.ReadAllText(Path.Combine(clientDir, "Core", "JitPrewarm", "JitReflectionKeys.cs"));
        Assert(jitKeysSrc.Contains("\"spt-\"", StringComparison.Ordinal)
            && jitKeysSrc.Contains("\"Fika.\"", StringComparison.Ordinal)
            && jitKeysSrc.Contains("TypeInitializer != null", StringComparison.Ordinal),
            "JitReflectionKeys must skip spt-* and Fika.* declaring types with static constructors");

        string pluginSrc = File.ReadAllText(Path.Combine(clientDir, "Plugin.cs"));
        Assert(pluginSrc.Contains("nameof(OnGameWorldStartedPostfix)) { priority = Priority.First }", StringComparison.Ordinal)
            && pluginSrc.Contains("GameStatus.Started", StringComparison.Ordinal)
            && pluginSrc.Contains("_activeRaidWorldId", StringComparison.Ordinal),
            "Plugin must patch GameWorld.OnGameStarted at Priority.First, recover GameStatus.Started in Update(), and deduplicate by _activeRaidWorldId");

        // 2. Track 1 P2 #1-#3: Plugin.MarkHeadlessSkippedConfigs covers Headless-skipped AudioLoadingBatchSize,
        //    KeepTransformSyncAfterDeath, and all dependent tuning sliders.
        Match headlessMark = Regex.Match(pluginSrc, @"private static void MarkHeadlessSkippedConfigs\(\)[\s\S]*?\n    \}");
        Assert(headlessMark.Success, "Could not locate Plugin.MarkHeadlessSkippedConfigs");
        string[] requiredHeadlessMarks =
        {
            "Settings.FixMetaXrAudioBuzz",
            "Settings.AudioLoadingBatchSize",
            "Settings.KeepTransformSyncAfterDeath",
            "Settings.AutoVaultScanHz",
            "Settings.ShellPhysicsMaxDistance",
            "Settings.JitPrewarmBudgetMs",
            "Settings.ShadowProxyMinSize",
            "Settings.FixStreetsGlassCulling",
            "Settings.DistantShadowMoveMeters",
            "Settings.DistantShadowSunDeg",
            "Settings.FixDistantShadowResolution",
            "Settings.DistantShadowResolution",
            "Settings.AdjustDistantShadowFilterSamples",
            "Settings.DistantShadowQuarterSamples",
            "Settings.DistantShadowHalfSamples",
            "Settings.DistantShadowFullSamples",
            "Settings.PrismExposureResolutionPercent",
            "Settings.UltimateBloomInputScalePercent",
            "Settings.MipStreamingVramBudgetPercent",
            "Settings.MipStreamingMemoryBudgetMb",
            "Settings.MipStreamingRenderersPerFrame",
            "Settings.MipStreamingUploadTimeSliceMs",
            "Settings.MipStreamingUploadBufferMb",
            "Settings.MipStreamingMaxIoRequests",
            "Settings.MainCameraMipBiasOffset",
            "Settings.OpticCameraMipBiasOffset",
            "Settings.OptimizeDeferredDecals",
            "Settings.FixOpticScopeRendering",
            "Settings.FastOpticDepthPrepass",
            "Settings.DisableOpticSsr",
            "Settings.OptimizeMuzzleUpdates",
            "Settings.SkipThirdPersonFovCoroutines",
        };
        foreach (string key in requiredHeadlessMarks)
        {
            Assert(headlessMark.Value.Contains(key, StringComparison.Ordinal),
                $"MarkHeadlessSkippedConfigs missing {key}");
        }

        // 2b. Wave A2/A3/D1 source invariants:
        string nlogSrc = File.ReadAllText(Path.Combine(systemsDir, "NLogTimerCoalesceOpt.cs"));
        string nlogCode = Regex.Replace(nlogSrc, @"//[^\r\n]*", string.Empty);
        Assert(!Regex.IsMatch(nlogCode, @"TimeToSleepBetweenBatches\s*=(?!=)"),
            "NLogTimerCoalesceOpt must NEVER mutate TimeToSleepBetweenBatches (keeps idle targets on-demand)");

        string opticSrc = File.ReadAllText(Path.Combine(systemsDir, "OpticFixes.cs"));
        Assert(opticSrc.Contains("BoneRelatesToOptics", StringComparison.Ordinal)
            && opticSrc.Contains("SetLensCollimator(null)", StringComparison.Ordinal)
            && opticSrc.Contains("Custom/DepthWriter", StringComparison.Ordinal)
            && opticSrc.Contains("DetectDerpOverlap", StringComparison.Ordinal)
            && opticSrc.Contains("SightModVisualControllersInitPostfix", StringComparison.Ordinal)
            && opticSrc.Contains("OpticSightOnEnablePrefix", StringComparison.Ordinal)
            && opticSrc.Contains("OpticSightOnDisablePrefix", StringComparison.Ordinal)
            && opticSrc.Contains("ScreenSpaceReflectionsIsEnabledPrefix", StringComparison.Ordinal)
            && opticSrc.Contains("EnsureFtfxSsrConfigResolved", StringComparison.Ordinal)
            && opticSrc.Contains("ReflectSixGuid", StringComparison.Ordinal)
            && opticSrc.Contains("EnsureReflectSixConfigResolved", StringComparison.Ordinal)
            && opticSrc.Contains("IsReflectSixOpticSsrActive", StringComparison.Ordinal)
            && opticSrc.Contains("NotifyChainloaderComplete", StringComparison.Ordinal),
            "OpticFixes must enforce BoneRelatesToOptics sibling guard, SetLensCollimator(null), Custom/DepthWriter, DERP overlap yield, D4 loose-loot OpticSight guards, and D5 Optic SSR suppression with FTFX + ReflectSix yields gated on chainloader completion");
        // Verify D5 Optic SSR truth table directly (FTFX + ReflectSix):
        Assert(OpticSightPolicy.ShouldDisableOpticSsr(isOpticCamera: true, ftfxOpticSsrActive: false, reflectSixOpticSsrActive: false),
            "D5 must disable vanilla SSR on BaseOpticCamera when both FTFX and ReflectSix optic SSR are inactive");
        Assert(!OpticSightPolicy.ShouldDisableOpticSsr(isOpticCamera: true, ftfxOpticSsrActive: true, reflectSixOpticSsrActive: false),
            "D5 must yield on BaseOpticCamera when FTFX Stochastic GGX Optic SSR is explicitly enabled");
        Assert(!OpticSightPolicy.ShouldDisableOpticSsr(isOpticCamera: true, ftfxOpticSsrActive: false, reflectSixOpticSsrActive: true),
            "D5 must yield on BaseOpticCamera when ReflectSix Reflections In Scopes is active");
        Assert(!OpticSightPolicy.ShouldDisableOpticSsr(isOpticCamera: true, ftfxOpticSsrActive: true, reflectSixOpticSsrActive: true),
            "D5 must yield on BaseOpticCamera when both FTFX and ReflectSix optic SSR are active");
        Assert(!OpticSightPolicy.ShouldDisableOpticSsr(isOpticCamera: false, ftfxOpticSsrActive: false, reflectSixOpticSsrActive: false),
            "D5 must never disable SSR on MainCamera");
        Assert(!OpticSightPolicy.ShouldDisableOpticSsr(isOpticCamera: false, ftfxOpticSsrActive: true, reflectSixOpticSsrActive: false),
            "D5 must never disable SSR on MainCamera with FTFX active");
        Assert(!OpticSightPolicy.ShouldDisableOpticSsr(isOpticCamera: false, ftfxOpticSsrActive: false, reflectSixOpticSsrActive: true),
            "D5 must never disable SSR on MainCamera with ReflectSix active");

        // Verify Matsix TraceSix compatibility invariants in StreetsGlassCullingOpt and ShadowCasterCuller:
        string streetsGlassSrc = File.ReadAllText(Path.Combine(systemsDir, "StreetsGlassCullingOpt.cs"));
        Assert(streetsGlassSrc.Contains("_GISixGameGlassCanary", StringComparison.Ordinal),
            "StreetsGlassCullingOpt must recognize TraceSix 1.2.0 GiGameGlassShading via _GISixGameGlassCanary");
        string shadowCullerSrc = File.ReadAllText(Path.Combine(systemsDir, "ShadowCasterCuller.cs"));
        Assert(shadowCullerSrc.Contains("HideFlags.DontSave", StringComparison.Ordinal),
            "ShadowCasterCuller must skip runtime HideFlags.DontSave shadow helpers (e.g. TraceSix Sun Mask Caster)");
        // Verify D4 rogue optic classification truth table directly:
        Assert(OpticSightPolicy.ShouldBlockOpticSightEnable(isLootLayer: true, hasWeaponModPoolParent: false, hasWeaponPrefabParent: false, isNonLocalPlayerOwned: false, isAdjustableOptic: false, hasInitializedZoomHandler: true),
            "D4 must block loose-loot OpticSight on Loot layer");
        Assert(OpticSightPolicy.ShouldBlockOpticSightEnable(isLootLayer: false, hasWeaponModPoolParent: true, hasWeaponPrefabParent: false, isNonLocalPlayerOwned: false, isAdjustableOptic: false, hasInitializedZoomHandler: true),
            "D4 must block unmounted WeaponModPoolObject OpticSight without WeaponPrefab parent");
        Assert(OpticSightPolicy.ShouldBlockOpticSightEnable(isLootLayer: false, hasWeaponModPoolParent: true, hasWeaponPrefabParent: true, isNonLocalPlayerOwned: true, isAdjustableOptic: false, hasInitializedZoomHandler: true),
            "D4 must block non-local player (AI bot or FIKA ObservedPlayer) OpticSight");
        Assert(OpticSightPolicy.ShouldBlockOpticSightEnable(isLootLayer: false, hasWeaponModPoolParent: true, hasWeaponPrefabParent: true, isNonLocalPlayerOwned: false, isAdjustableOptic: true, hasInitializedZoomHandler: false),
            "D4 must block uninitialized adjustable ScopeZoomHandler OpticSight");
        Assert(!OpticSightPolicy.ShouldBlockOpticSightEnable(isLootLayer: false, hasWeaponModPoolParent: true, hasWeaponPrefabParent: true, isNonLocalPlayerOwned: false, isAdjustableOptic: true, hasInitializedZoomHandler: true),
            "D4 must allow initialized local-player adjustable OpticSight (e.g. March Shorty 1-8x24)");
        Assert(!OpticSightPolicy.ShouldBlockOpticSightEnable(isLootLayer: false, hasWeaponModPoolParent: true, hasWeaponPrefabParent: true, isNonLocalPlayerOwned: false, isAdjustableOptic: false, hasInitializedZoomHandler: true),
            "D4 must allow standard local-player mounted OpticSight");
        Assert(!OpticSightPolicy.ShouldBlockOpticSightEnable(isLootLayer: false, hasWeaponModPoolParent: false, hasWeaponPrefabParent: false, isNonLocalPlayerOwned: false, isAdjustableOptic: false, hasInitializedZoomHandler: true),
            "D4 must not block standalone custom non-loot non-pool OpticSight mods");
        string opticWithoutGuid = opticSrc.Replace("com.Shibatsu.DynamicExternalResolution", string.Empty, StringComparison.Ordinal);
        Assert(!opticWithoutGuid.Contains("Shibatsui", StringComparison.OrdinalIgnoreCase)
            && !opticWithoutGuid.Contains("DynamicExternalResolution", StringComparison.OrdinalIgnoreCase),
            "OpticFixes must remain 100% clean-room MIT with zero upstream DERP code");

        // 3. Track 1 P1 #1 & #3: JitPrewarmOpt guards late OnApplicationLoaded and enlarges Headless shutdown drain budget.
        string jitSrc = File.ReadAllText(Path.Combine(systemsDir, "JitPrewarmOpt.cs"));
        Assert(jitSrc.Contains("HeadlessQuitFlushBudgetMs", StringComparison.Ordinal),
            "JitPrewarmOpt must define HeadlessQuitFlushBudgetMs");
        Assert(jitSrc.Contains("LoadingScope.IsLoading || RuntimeGate.InRaid", StringComparison.Ordinal),
            "JitPrewarmOpt.OnApplicationLoadedPostfix must guard active load/raid phase");

        // 4. Mono gshared safety & FIKA Revive downed safety: never Harmony-patch generic Player.Process<,>
        //    and gate dead-player hands guards via IsPlayerTrulyDead (Player.OnDead / Corpse), not raw !IsAlive.
        string raidSrc = File.ReadAllText(Path.Combine(systemsDir, "RaidFixes.cs"));
        Assert(!raidSrc.Contains("typeof(Player.Process<", StringComparison.Ordinal),
            "RaidFixes must never Harmony-patch generic Player.Process<,> (Mono gshared hazard)");
        Assert(raidSrc.Contains("PlayerOnDeadPrefix", StringComparison.Ordinal)
            && raidSrc.Contains("IsPlayerTrulyDead", StringComparison.Ordinal),
            "RaidFixes must track true death via PlayerOnDeadPrefix / IsPlayerTrulyDead so FIKA Revive downed players are not soft-locked");
        Assert(raidSrc.Contains("ClientAirDropReturnToPoolPrefix", StringComparison.Ordinal)
            && raidSrc.Contains("HasDestroyedRenderer", StringComparison.Ordinal)
            && raidSrc.Contains("PruneDestroyedTriggerChildren", StringComparison.Ordinal)
            && raidSrc.Contains("onStack", StringComparison.Ordinal)
            && !raidSrc.Contains("PruneVisitedTriggerGroupIds", StringComparison.Ordinal)
            && raidSrc.Contains("EnvironmentManagerTryFindTriggerFinalizer", StringComparison.Ordinal)
            && !raidSrc.Contains("IndoorTriggerCheckPrefix", StringComparison.Ordinal)
            && !raidSrc.Contains("TriggerGroupCheckPrefix", StringComparison.Ordinal),
            "RaidFixes must guard ClientAirDrop.ReturnToPool (including destroyed renderers) and use local DAG/cycle-safe root pruning/finalizers without per-node Check hooks");

        // 5. Same-frame WeaponPrefab LIFO pool safety: DestroyImmediate for Joint/Rigidbody prevents handing a dying
        //    Rigidbody to LootItem.CreateLootWithRigidbody when discarding a corpse's weapon.
        string poolSrc = File.ReadAllText(Path.Combine(systemsDir, "AssetPoolFixes.cs"));
        Assert(poolSrc.Contains("DestroyImmediate(joint)", StringComparison.Ordinal)
            && poolSrc.Contains("DestroyImmediate(rb)", StringComparison.Ordinal),
            "AssetPoolFixes.WeaponPrefabReturnToPoolPrefix must DestroyImmediate(joint) and DestroyImmediate(rb)");
    }

    private static void TestDynamicDecalAndPassFixes()
    {
        // 1. Cube bounding radius (conservative circumscribed sphere across arbitrary scales + NaN guard)
        float unitRadius = DynamicDecalMath.ComputeCubeBoundingRadius(1f, 1f, 1f);
        Assert(Math.Abs(unitRadius - 0.8660254f) < 1e-4f, $"Unit cube radius expected ~0.8660, got {unitRadius}");
        Assert(Math.Abs(DynamicDecalMath.ComputeCubeBoundingRadius(-0.3f, 0.5f, -0.3f) - DynamicDecalMath.ComputeCubeBoundingRadius(0.3f, 0.5f, 0.3f)) < 1e-6f,
            "Negative scales must produce identical circumscribed radius");
        Assert(DynamicDecalMath.ComputeCubeBoundingRadius(float.NaN, 0f, float.PositiveInfinity) == 0f,
            "NaN/Infinity scales must safely clamp to 0");

        // 2. Effective cull distance (main camera exact, optic camera zoom-scaled up to 3x)
        Assert(DynamicDecalMath.ComputeEffectiveCullDistance(60f, isOpticCamera: false, cameraFovDeg: 75f) == 60f,
            "Main camera must use vanilla _cullDistance verbatim");
        Assert(DynamicDecalMath.ComputeEffectiveCullDistance(0f, isOpticCamera: false, cameraFovDeg: 75f) == 1f,
            "Sub-1m cull distances must clamp to 1m");
        Assert(DynamicDecalMath.ComputeEffectiveCullDistance(float.NaN, isOpticCamera: false, cameraFovDeg: 75f) == 60f,
            "NaN cull distance must fall back to 60m");
        Assert(Math.Abs(DynamicDecalMath.ComputeEffectiveCullDistance(60f, isOpticCamera: true, cameraFovDeg: 30f) - 120f) < 1e-4f,
            "2x optic FOV (30 deg) must scale cull distance by 2x");
        Assert(Math.Abs(DynamicDecalMath.ComputeEffectiveCullDistance(60f, isOpticCamera: true, cameraFovDeg: 6f) - 180f) < 1e-4f,
            "High-power optic FOV (6 deg) must cap zoom scale at 3x");
        Assert(Math.Abs(DynamicDecalMath.ComputeEffectiveCullDistance(60f, isOpticCamera: true, cameraFovDeg: 65f) - 60f) < 1e-4f,
            "Wide 1x optic FOV must not shrink cull distance below base");

        // 3. Squared-distance + 6-plane frustum sphere test (camera at origin looking down +Z, box [-10..10] x [-10..10] x [0.1..100])
        float[] boxPlanes =
        {
            1f, 0f, 0f, 10f,    // x >= -10
            -1f, 0f, 0f, 10f,   // x <= 10
            0f, 1f, 0f, 10f,    // y >= -10
            0f, -1f, 0f, 10f,   // y <= 10
            0f, 0f, 1f, -0.1f,  // z >= 0.1 (near)
            0f, 0f, -1f, 100f,  // z <= 100 (far)
        };
        Assert(DynamicDecalMath.IsSphereVisible(0f, 0f, 20f, 0.5f, 0f, 0f, 0f, 60f, boxPlanes),
            "In-frustum decal at 20m must be visible");
        Assert(!DynamicDecalMath.IsSphereVisible(0f, 0f, 70f, 0.5f, 0f, 0f, 0f, 60f, boxPlanes),
            "In-frustum decal at 70m (> 60m + 0.5m) must be distance-culled");
        Assert(DynamicDecalMath.IsSphereVisible(0f, 0f, 60.4f, 0.5f, 0f, 0f, 0f, 60f, boxPlanes),
            "Boundary sphere overlapping 60m cull radius must stay visible");
        Assert(!DynamicDecalMath.IsSphereVisible(0f, 0f, -5f, 0.5f, 0f, 0f, 0f, 60f, boxPlanes),
            "Decal behind camera must be frustum-culled");
        Assert(!DynamicDecalMath.IsSphereVisible(12f, 0f, 20f, 0.5f, 0f, 0f, 0f, 60f, boxPlanes),
            "Decal outside right frustum plane must be culled");
        Assert(DynamicDecalMath.IsSphereVisible(10.3f, 0f, 20f, 0.5f, 0f, 0f, 0f, 60f, boxPlanes),
            "Sphere straddling frustum plane within its radius must stay visible");

        // 4. Stationary camera scan skip (FOV-scaled rotation, camera roll, aspect, bufferValid) + visibility set equality + ring-buffer slot index wrap
        Assert(DynamicDecalMath.ComputeStationaryMinDot(5f) > DynamicDecalMath.ComputeStationaryMinDot(65f),
            "5 deg magnified optic FOV must enforce tighter stationary angle threshold than 65 deg main FOV");
        Assert(DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, true, 1f, 2f, 3f, 1.01f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65f, 65f, 1.7778f, 1.7778f),
            "Stationary camera within 5cm / FOV-scaled rotation with matching decalsGen must skip scan");
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, false, 1f, 2f, 3f, 1f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65f, 65f, 1.7778f, 1.7778f),
            "Unpopulated/invalid buffer must force scan");
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(true, 5, 5, true, 1f, 2f, 3f, 1f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65f, 65f, 1.7778f, 1.7778f),
            "Dirty buffer must force scan");
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(false, 6, 5, true, 1f, 2f, 3f, 1f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65f, 65f, 1.7778f, 1.7778f),
            "Changed decalsGen must force scan");
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, true, 1.1f, 2f, 3f, 1f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65f, 65f, 1.7778f, 1.7778f),
            "10cm camera move must force scan");
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, true, 1f, 2f, 3f, 1f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65.1f, 65f, 1.7778f, 1.7778f),
            "0.1 deg FOV change must force scan");
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, true, 1f, 2f, 3f, 1f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65f, 65f, 1.3333f, 1.7778f),
            "Aspect ratio change must force scan");
        float rollRad = 1.0f * (MathF.PI / 180f);
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, true, 1f, 2f, 3f, 1f, 2f, 3f, 0f, 0f, 1f, 0f, 0f, 1f, MathF.Sin(rollRad), MathF.Cos(rollRad), 0f, 0f, 1f, 0f, 65f, 65f, 1.7778f, 1.7778f),
            "Camera roll (up-vector change) must force scan even when forward vector is unchanged");
        float opticYawRad = 0.2f * (MathF.PI / 180f);
        Assert(!DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, true, 1f, 2f, 3f, 1f, 2f, 3f, MathF.Sin(opticYawRad), 0f, MathF.Cos(opticYawRad), 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 5f, 5f, 1f, 1f),
            "0.2 deg yaw at 5 deg optic FOV (4% of viewport) must force scan");
        Assert(DynamicDecalMath.ShouldSkipCameraScan(false, 5, 5, true, 1f, 2f, 3f, 1f, 2f, 3f, MathF.Sin(opticYawRad), 0f, MathF.Cos(opticYawRad), 0f, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 65f, 65f, 1.7778f, 1.7778f),
            "0.2 deg yaw at 65 deg main FOV (< 0.57 deg cap) may skip scan");
        Assert(DynamicDecalMath.VisibleSetsEqual(new[] { 1, 7, 42 }, 3, new[] { 1, 7, 42, 99 }, 3),
            "Matching prefix of visible indices must be equal");
        Assert(!DynamicDecalMath.VisibleSetsEqual(new[] { 1, 8, 42 }, 3, new[] { 1, 7, 42 }, 3),
            "Different visible index must not be equal");
        Assert(DynamicDecalMath.ResolveLastWrittenSlotIndex(0, 2048) == 2047,
            "Ring-buffer index 0 after wrap must resolve to slot 2047");
        Assert(DynamicDecalMath.ResolveLastWrittenSlotIndex(1, 2048) == 0,
            "Ring-buffer index 1 must resolve to slot 0");
        Assert(DynamicDecalMath.ResolveLastWrittenSlotIndex(0, 0) == -1,
            "Empty decal list must return -1");

        // 5. Source invariants for DynamicDecalOpt, RenderPassOpt, OpticFixes D3/D5, Plugin teardown & RuntimeGate reset
        string repoRoot = FindRepoRoot();
        string systemsDir = Path.Combine(repoRoot, "Client", "Systems");
        string decalSrc = File.ReadAllText(Path.Combine(systemsDir, "DynamicDecalOpt.cs"));
        string decalCode = Regex.Replace(decalSrc, @"//[^\r\n]*", string.Empty);
        Assert(decalSrc.Contains("priority = Priority.Last", StringComparison.Ordinal)
            && decalSrc.Contains("bool __runOriginal", StringComparison.Ordinal)
            && decalSrc.Contains("GetDynamicDecalPostfix", StringComparison.Ordinal)
            && !decalSrc.Contains("GetDynamicDecalPrefix", StringComparison.Ordinal)
            && decalSrc.Contains("MaterialPropertyBlock", StringComparison.Ordinal)
            && decalSrc.Contains("PasteProjectorPrefix", StringComparison.Ordinal)
            && decalSrc.Contains("DestroyDynamicDecalsPrefix", StringComparison.Ordinal)
            && decalSrc.Contains("FallbackVanillaClones", StringComparison.Ordinal)
            && decalSrc.Contains("ReclaimFallbackVanillaClones", StringComparison.Ordinal)
            && decalSrc.Contains("_lastGate", StringComparison.Ordinal)
            && decalSrc.Contains("ClearAllCameraDynamicBuffersAndDirty", StringComparison.Ordinal)
            && decalSrc.Contains("LastAllowHdr", StringComparison.Ordinal)
            && decalSrc.Contains("!ReferenceEquals(d, null)", StringComparison.Ordinal),
            "DynamicDecalOpt must keep GetDynamicDecal postfix-only (FumsCustoms transpiler safe), honor __runOriginal at Priority.Last (DERP safe), gate Apply transitions with _lastGate, clear camera CommandBuffers before reclaiming clones, track allowHDR changes, clean destroyed decal IDs via ReferenceEquals, and coalesce PasteProjectorIntoMiddle");

        string dsqSrc = File.ReadAllText(Path.Combine(systemsDir, "DistantShadowQualityOpt.cs"));
        Assert(dsqSrc.Contains("ReferenceEqualityComparer<DistantShadow>", StringComparison.Ordinal)
            && dsqSrc.Contains("ReferenceEqualityComparer<Material>", StringComparison.Ordinal),
            "DistantShadowQualityOpt must key Unity Object dictionaries with ReferenceEqualityComparer (fake-null safe)");

        string combatSrc = File.ReadAllText(Path.Combine(systemsDir, "CombatLoopOpt.cs"));
        Assert(Regex.Matches(combatSrc, @"bool __runOriginal").Count >= 6,
            "CombatLoopOpt hot prefixes must accept and honor bool __runOriginal");
        Assert(!Regex.IsMatch(decalCode, @"CullingGroupSphereIndex\s*=\s*(i|slotIdx)\b"),
            "DynamicDecalOpt must NEVER write slot indices > 0 into CullingGroupSphereIndex (vanilla SetMaxDynamicDecals never resizes _dynamicDecalsBoundingSpheres)");

        string pluginSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Plugin.cs"));
        Match onDestroyMatch = Regex.Match(pluginSrc, @"private void OnDestroy\([\s\S]*?\n    \}");
        Assert(onDestroyMatch.Success && onDestroyMatch.Value.Contains("DynamicDecalOpt.Shutdown", StringComparison.Ordinal),
            "Plugin.OnDestroy must shut down DynamicDecalOpt");

        string gateSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Core", "RuntimeGate.cs"));
        Match resetAllMatch = Regex.Match(gateSrc, @"public static void ResetAll\([\s\S]*?\n    \}");
        Assert(resetAllMatch.Success
            && resetAllMatch.Value.Contains("GateOptimizeDeferredDecals = false;", StringComparison.Ordinal)
            && resetAllMatch.Value.Contains("GateDisableOpticSsr = false;", StringComparison.Ordinal),
            "RuntimeGate.ResetAll must clear GateOptimizeDeferredDecals and GateDisableOpticSsr");

        string opticSrc = File.ReadAllText(Path.Combine(systemsDir, "OpticFixes.cs"));
        Match prepassMatMatch = Regex.Match(opticSrc, @"private static Material\? ResolvePrepassMaterial\([\s\S]*?\n    \}");
        Assert(opticSrc.Contains("ScreenSpaceReflectionsOpticPatch", StringComparison.Ordinal)
            && opticSrc.Contains("ReleaseOpticSsrResourcesSafe", StringComparison.Ordinal)
            && opticSrc.Contains("ResetOpticSsrHistorySafe", StringComparison.Ordinal)
            && opticSrc.Contains("IsFtfxOpticSsrActive", StringComparison.Ordinal)
            && opticSrc.Contains("AmbientLightInitAmbientBufferPrefix", StringComparison.Ordinal)
            && opticSrc.Contains("AmbientLightInitAmbientBufferFinalizer", StringComparison.Ordinal)
            && opticSrc.Contains("PropReflectionIntensity", StringComparison.Ordinal)
            && prepassMatMatch.Success
            && prepassMatMatch.Value.Contains("ShadowCastingMode.ShadowsOnly", StringComparison.Ordinal)
            && !prepassMatMatch.Value.Contains("forceRenderingOff", StringComparison.Ordinal),
            "OpticFixes must yield DisableOpticSsr to DERP ScreenSpaceReflectionsOpticPatch, match non-SSR AmbientLight _ReflectionIntensity on BaseOpticCamera, release/reset optic SSR RTs on transitions, check FTFX enabled/AB state, and skip ShadowsOnly renderers without stripping forceRenderingOff");

        string rpSrc = File.ReadAllText(Path.Combine(systemsDir, "RenderPassOpt.cs"));
        Assert(rpSrc.Contains("ShouldSkipDryWetRenderer", StringComparison.Ordinal)
            && rpSrc.Contains("!wetOffMaskUsed", StringComparison.Ordinal)
            && rpSrc.Contains("SharpenOnRenderImagePrefix", StringComparison.Ordinal)
            && rpSrc.Contains("VintageOnRenderImagePrefix", StringComparison.Ordinal),
            "RenderPassOpt must guard WetRenderer dry-skip with !WetOffMaskUsed (winter snow RT safety) and include Priority.Last FTFX-safe CC_Sharpen/CC_Vintage skips");
    }

    private static void TestMipStreamingIlManipulators()
    {
        string repoRoot = FindRepoRoot();
        string systemsDir = Path.Combine(repoRoot, "Client", "Systems");

        // 1. Source guard: never use Harmony transpilers (HarmonyX 2.9.0.0 ILManipulator.WriteTo
        //    corrupts catch-block `leave ret` into `leave HandlerEnd` on async MoveNext methods).
        foreach (string csFile in Directory.GetFiles(systemsDir, "*.cs"))
        {
            string src = File.ReadAllText(csFile);
            Assert(!Regex.IsMatch(src, @"\btranspiler\s*:"),
                $"Harmony transpiler: found in {Path.GetFileName(csFile)}; use MonoMod ilmanipulator: instead");
        }

        // 2. Source guard: MipStreamingFix.Init must defer active ItemIconCreator / TextureQuadTree
        //    patches to EnsureActivePatchesInstalled so MIP Streaming: OFF installs stay untouched.
        string mipSrc = File.ReadAllText(Path.Combine(systemsDir, "MipStreamingFix.cs"));
        Match initMatch = Regex.Match(mipSrc, @"public static void Init\([\s\S]*?\n    \}");
        Assert(initMatch.Success, "Could not locate MipStreamingFix.Init");
        Assert(!initMatch.Value.Contains("typeof(ItemIconCreator)"), "MipStreamingFix.Init must not eagerly patch ItemIconCreator");
        Assert(!initMatch.Value.Contains("typeof(TextureQuadTree)"), "MipStreamingFix.Init must not eagerly patch TextureQuadTree");
        Assert(!initMatch.Value.Contains("typeof(IconCreatorGraphicsSettings)"), "MipStreamingFix.Init must not eagerly patch IconCreatorGraphicsSettings");
        Assert(mipSrc.Contains("EnsureActivePatchesInstalled"), "MipStreamingFix must use lazy EnsureActivePatchesInstalled");

        // 2b. Source guard: main-thread MipStreamingFix.RefreshGpuDrivenMipRequests,
        //     CollectQuadTreeTextureIds, and Shutdown must never call blocking
        //     Monitor.Enter(TextureQuadTree._treesLock) (vanilla WorkThread sleeps 10+ ms
        //     per visible tree while holding _treesLock, causing 10-80+ s freezes if enabled mid-raid).
        static string StripLineComments(string s) => Regex.Replace(s, @"//[^\r\n]*", string.Empty);

        Match refreshMatch = Regex.Match(mipSrc, @"private static void RefreshGpuDrivenMipRequests\([\s\S]*?\n    \}");
        Assert(refreshMatch.Success, "Could not locate MipStreamingFix.RefreshGpuDrivenMipRequests");
        Assert(!StripLineComments(refreshMatch.Value).Contains("Monitor.Enter("),
            "RefreshGpuDrivenMipRequests must not call blocking Monitor.Enter");

        Match collectMatch = Regex.Match(mipSrc, @"private static void CollectQuadTreeTextureIds\([\s\S]*?\n    \}");
        Assert(collectMatch.Success, "Could not locate MipStreamingFix.CollectQuadTreeTextureIds");
        string collectCode = StripLineComments(collectMatch.Value);
        Assert(!collectCode.Contains("Monitor.Enter("),
            "CollectQuadTreeTextureIds must use non-blocking Monitor.TryEnter, not Monitor.Enter");
        Assert(collectCode.Contains("Monitor.TryEnter("),
            "CollectQuadTreeTextureIds must use Monitor.TryEnter");
        Assert(collectCode.Contains("StaticDeferredDecalRenderer.Instance"),
            "CollectQuadTreeTextureIds must fall back to lock-free StaticDeferredDecalRenderer.Instance._texturesQuadTrees");

        Match shutdownMatch = Regex.Match(mipSrc, @"public static void Shutdown\([\s\S]*?\n    \}");
        Assert(shutdownMatch.Success, "Could not locate MipStreamingFix.Shutdown");
        Assert(!StripLineComments(shutdownMatch.Value).Contains("Monitor.Enter("),
            "MipStreamingFix.Shutdown must not block on TextureQuadTree._treesLock");

#if HAS_MONOMOD
        // 3. Verify MipStreamingIlPatcher on a real compiled async Task<int> state machine MoveNext
        string selfDll = typeof(Program).Assembly.Location;
        Assert(File.Exists(selfDll), "EngineFixes.Tests assembly path missing");
        using (Cecil.AssemblyDefinition selfAsm = Cecil.AssemblyDefinition.ReadAssembly(selfDll))
        {
            MethodInfo sampleAsync = typeof(Program).GetMethod(nameof(SampleAsyncRenderModel), BindingFlags.Static | BindingFlags.NonPublic)!;
            Type smType = sampleAsync.GetCustomAttribute<AsyncStateMachineAttribute>()!.StateMachineType;
            Cecil.TypeDefinition? progDef = selfAsm.MainModule.GetType(typeof(Program).FullName);
            Assert(progDef != null, "Program Cecil type not found");
            Cecil.TypeDefinition? smDef = null;
            foreach (Cecil.TypeDefinition nt in progDef!.NestedTypes)
            {
                if (nt.Name == smType.Name) { smDef = nt; break; }
            }
            Assert(smDef != null, "SampleAsyncRenderModel state machine Cecil type not found");
            Cecil.MethodDefinition? moveNextDef = null;
            foreach (Cecil.MethodDefinition md in smDef!.Methods)
            {
                if (md.Name == "MoveNext") { moveNextDef = md; break; }
            }
            Assert(moveNextDef != null, "SampleAsyncRenderModel MoveNext not found");

            MethodInfo hookInc = typeof(Program).GetMethod(nameof(SampleHookIncreaseBudget), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo hookRes = typeof(Program).GetMethod(nameof(SampleHookRestoreBudget), BindingFlags.Static | BindingFlags.NonPublic)!;
            string progFullName = typeof(Program).FullName!;

            // Null ILContext safety check
            Assert(MipStreamingIlPatcher.ReplaceParameterlessStaticCalls(
                null!, progFullName, nameof(SampleVanillaIncreaseBudget), hookInc,
                progFullName, nameof(SampleVanillaRestoreBudget), hookRes) == (0, 0),
                "null ILContext must return (0, 0)");

            int incCount = 0;
            int resCount = 0;
            using (ILContext ctx = new(moveNextDef!))
            {
                ctx.Invoke(il =>
                {
                    (incCount, resCount) = MipStreamingIlPatcher.ReplaceParameterlessStaticCalls(
                        il,
                        progFullName,
                        nameof(SampleVanillaIncreaseBudget),
                        hookInc,
                        progFullName,
                        nameof(SampleVanillaRestoreBudget),
                        hookRes);
                });
            }

            Assert(incCount == 1 && resCount == 1, $"Expected (1, 1) replaced calls in SampleAsyncRenderModel.MoveNext, got ({incCount}, {resCount})");
            AssertReplacedCallOperands(
                moveNextDef!,
                "SampleAsyncRenderModel.MoveNext",
                nameof(SampleVanillaIncreaseBudget),
                nameof(SampleVanillaRestoreBudget),
                nameof(SampleHookIncreaseBudget),
                nameof(SampleHookRestoreBudget));
            AssertAsyncMoveNextCatchLeavePreserved(moveNextDef!, "SampleAsyncRenderModel.MoveNext");

            // Negative check: instance method with identical name (HasThis == true) and 1-arg static overload must NOT be replaced
            Cecil.MethodDefinition? negDef = null;
            foreach (Cecil.MethodDefinition md in progDef!.Methods)
            {
                if (md.Name == nameof(SampleNegativeCallTargets)) { negDef = md; break; }
            }
            Assert(negDef != null, "SampleNegativeCallTargets Cecil method not found");
            string hostFullName = typeof(SampleInstanceCallHost).FullName!;
            int negInc = 0, negRes = 0;
            using (ILContext ctx = new(negDef!))
            {
                ctx.Invoke(il =>
                {
                    (negInc, negRes) = MipStreamingIlPatcher.ReplaceParameterlessStaticCalls(
                        il,
                        hostFullName,
                        nameof(SampleVanillaIncreaseBudget),
                        hookInc,
                        hostFullName,
                        nameof(SampleVanillaRestoreBudget),
                        hookRes);
                });
            }
            Assert(negInc == 0 && negRes == 0, $"Instance/1-arg overloads must not be replaced, got ({negInc}, {negRes})");
        }

        // 4. Verify MipStreamingIlPatcher directly against EFT's real ItemIconCreator/CG_RenderModel::MoveNext
        //    and TextureQuadTree..ctor() in Assembly-CSharp.dll when SPT is installed.
        string sptPath = ResolveSptPath();
        string asmCSharpPath = Path.Combine(sptPath, "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (File.Exists(asmCSharpPath))
        {
            using Cecil.AssemblyDefinition gameAsm = Cecil.AssemblyDefinition.ReadAssembly(asmCSharpPath);
            Cecil.TypeDefinition? iconCreator = gameAsm.MainModule.GetType("ItemIconCreator");
            Assert(iconCreator != null, "ItemIconCreator not found in Assembly-CSharp.dll");

            Cecil.TypeDefinition? renderSm = null;
            foreach (Cecil.TypeDefinition nt in iconCreator!.NestedTypes)
            {
                if (nt.Name.Contains("RenderModel", StringComparison.Ordinal)) { renderSm = nt; break; }
            }
            Assert(renderSm != null, "ItemIconCreator RenderModel state machine not found");

            Cecil.MethodDefinition? gameMoveNext = null;
            foreach (Cecil.MethodDefinition md in renderSm!.Methods)
            {
                if (md.Name == "MoveNext") { gameMoveNext = md; break; }
            }
            Assert(gameMoveNext != null, "ItemIconCreator RenderModel MoveNext not found");

            MethodInfo hookInc = typeof(Program).GetMethod(nameof(SampleHookIncreaseBudget), BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo hookRes = typeof(Program).GetMethod(nameof(SampleHookRestoreBudget), BindingFlags.Static | BindingFlags.NonPublic)!;

            int gameInc = 0;
            int gameRes = 0;
            using (ILContext ctx = new(gameMoveNext!))
            {
                ctx.Invoke(il =>
                {
                    (gameInc, gameRes) = MipStreamingIlPatcher.ReplaceParameterlessStaticCalls(
                        il,
                        "EFT.Settings.Graphics.GraphicsSettingsController",
                        "IncreaseMemoryBudgetForIcon",
                        hookInc,
                        "EFT.Settings.Graphics.GraphicsSettingsController",
                        "RestoreMemoryBudget",
                        hookRes);
                });
            }

            Assert(gameInc == 1 && gameRes == 1, $"Expected (1, 1) replaced calls in ItemIconCreator.RenderModel.MoveNext, got ({gameInc}, {gameRes})");
            AssertReplacedCallOperands(
                gameMoveNext!,
                "ItemIconCreator.RenderModel.MoveNext",
                "IncreaseMemoryBudgetForIcon",
                "RestoreMemoryBudget",
                nameof(SampleHookIncreaseBudget),
                nameof(SampleHookRestoreBudget));
            AssertAsyncMoveNextCatchLeavePreserved(gameMoveNext!, "ItemIconCreator.RenderModel.MoveNext");

            Cecil.TypeDefinition? quadTree = gameAsm.MainModule.GetType("TextureQuadTree");
            Assert(quadTree != null, "TextureQuadTree not found in Assembly-CSharp.dll");
            Cecil.MethodDefinition? qtCtor = null;
            foreach (Cecil.MethodDefinition md in quadTree!.Methods)
            {
                if (md.Name == ".ctor" && md.Parameters.Count == 0) { qtCtor = md; break; }
            }
            Assert(qtCtor != null, "TextureQuadTree..ctor() not found");

            ConstructorInfo ctsCtor = typeof(CancellationTokenSource).GetConstructor(Type.EmptyTypes)!;
            MethodInfo ctsFactory = typeof(Program).GetMethod(nameof(SampleCtsFactory), BindingFlags.Static | BindingFlags.NonPublic)!;
            int ctorReplaced = 0;
            using (ILContext ctx = new(qtCtor!))
            {
                ctx.Invoke(il =>
                {
                    ctorReplaced = MipStreamingIlPatcher.ReplaceNewobjWithStaticCall(il, ctsCtor, ctsFactory);
                });
            }

            Assert(ctorReplaced == 1, $"Expected 1 replaced newobj in TextureQuadTree..ctor(), got {ctorReplaced}");
            int remainingCtsNewobj = 0;
            int factoryCalls = 0;
            foreach (Instruction ins in qtCtor!.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Newobj && ins.Operand is Cecil.MethodReference mr
                    && mr.DeclaringType?.FullName == typeof(CancellationTokenSource).FullName && mr.Parameters.Count == 0)
                {
                    remainingCtsNewobj++;
                }
                else if (ins.OpCode == OpCodes.Call && ins.Operand is Cecil.MethodReference cr
                    && cr.Name == nameof(SampleCtsFactory))
                {
                    factoryCalls++;
                }
            }
            Assert(remainingCtsNewobj == 0 && factoryCalls == 1,
                $"TextureQuadTree..ctor() post-IL mismatch: remainingCtsNewobj={remainingCtsNewobj}, factoryCalls={factoryCalls}");
            Console.WriteLine("       Verified ILContext manipulators against synthetic async MoveNext + negative overloads + live Assembly-CSharp.dll");
        }
        else
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll ILContext verification (SPT Managed dir not found)");
        }
#else
        Console.WriteLine("       [SKIP] MonoMod ILContext tests (BepInEx/core Mono.Cecil/MonoMod.Utils not found)");
#endif
    }

#if HAS_MONOMOD
    private static void AssertReplacedCallOperands(
        Cecil.MethodDefinition method,
        string label,
        string origNameA,
        string origNameB,
        string repNameA,
        string repNameB)
    {
        int origA = 0, origB = 0, repA = 0, repB = 0;
        foreach (Instruction ins in method.Body.Instructions)
        {
            if (ins.Operand is not Cecil.MethodReference mr)
                continue;
            if (mr.Name == origNameA) origA++;
            if (mr.Name == origNameB) origB++;
            if (mr.Name == repNameA)
            {
                Assert(ins.OpCode == OpCodes.Call, $"{label}: {repNameA} must use OpCodes.Call, got {ins.OpCode}");
                repA++;
            }
            if (mr.Name == repNameB)
            {
                Assert(ins.OpCode == OpCodes.Call, $"{label}: {repNameB} must use OpCodes.Call, got {ins.OpCode}");
                repB++;
            }
        }
        Assert(origA == 0 && origB == 0 && repA == 1 && repB == 1,
            $"{label}: post-IL operand mismatch orig=({origA},{origB}) rep=({repA},{repB})");
    }

    private static void AssertAsyncMoveNextCatchLeavePreserved(Cecil.MethodDefinition moveNext, string label)
    {
        Assert(moveNext.Body.ExceptionHandlers.Count == 1, $"{label}: expected 1 exception handler, got {moveNext.Body.ExceptionHandlers.Count}");
        ExceptionHandler eh = moveNext.Body.ExceptionHandlers[0];
        Assert(eh.HandlerType == ExceptionHandlerType.Catch, $"{label}: expected Catch handler");
        Assert(eh.HandlerEnd != null && eh.HandlerEnd.Previous != null, $"{label}: missing HandlerEnd/Previous");

        Instruction catchLeave = eh.HandlerEnd!.Previous!;
        Assert(catchLeave.OpCode == OpCodes.Leave || catchLeave.OpCode == OpCodes.Leave_S,
            $"{label}: expected catch exit to be Leave/Leave_S, got {catchLeave.OpCode}");
        Instruction? target = catchLeave.Operand as Instruction;
        Assert(target != null, $"{label}: catch exit Leave has null target");
        Assert(!ReferenceEquals(target, eh.HandlerEnd),
            $"{label}: catch exit Leave was corrupted to fall through into HandlerEnd (SetResult)!");
        Assert(target!.OpCode == OpCodes.Ret,
            $"{label}: expected catch exit Leave to target Ret, got {target.OpCode}");
    }
#endif
}
