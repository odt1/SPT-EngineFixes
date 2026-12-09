using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using EngineFixes.Systems;

namespace EngineFixes.Tests;

/// <summary>
/// Offline coverage for the FTLS-migrated MipStreaming behaviour: texture quality as a global mipmap limit
/// (no double quality reduction), pin targets under a mipmap limit, and the decal texture-array resync decisions.
/// </summary>
internal static class MipFixesTests
{
    // EFT texture quality values: Low = 0, Medium = 1, High = 2.
    private const int Low = 0;
    private const int Medium = 1;
    private const int High = 2;

    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    private static void AssertNear(float expected, float actual, string message)
    {
        Assert(Math.Abs(expected - actual) < 1e-4f, $"{message} (expected {expected}, got {actual})");
    }

    internal static void TestStreamingBiasKeepsQualityTerm()
    {
        // The quality term is part of the camera bias in every mode: requestedMipmapLevel is absolute and the
        // global mipmap limit is only a floor, so dropping the term would sharpen streamed textures.
        AssertNear(0f, MipStreamingMath.ComputeCameraStreamingBias(High, false, false, 1f, 0f), "High");
        AssertNear(1f, MipStreamingMath.ComputeCameraStreamingBias(Medium, false, false, 1f, 0f), "Medium");
        AssertNear(2f, MipStreamingMath.ComputeCameraStreamingBias(Low, false, false, 1f, 0f), "Low");
        AssertNear(1f, MipStreamingMath.ComputeCameraStreamingBias(High, true, false, 1f, 0f), "High + SD");
        AssertNear(2f, MipStreamingMath.ComputeCameraStreamingBias(Medium, true, false, 1f, 0f), "Medium + SD");
        AssertNear(2f, MipStreamingMath.ComputeCameraStreamingBias(Low, true, false, 1f, 0f), "Low + SD clamps to 2");

        float upscaler = MipStreamingMath.ComputeUpscalerMipBias(true, 0.5f);
        Assert(upscaler < 0f, "upscaler bias is negative for a 50% render scale");
        AssertNear(upscaler + 2f + 0.5f, MipStreamingMath.ComputeCameraStreamingBias(Low, false, true, 0.5f, 0.5f), "quality + upscaler + offset");
        AssertNear(3f, MipStreamingMath.ComputeCameraStreamingBias(High, false, false, 1f, 99f), "offset clamps high");
        AssertNear(-2f, MipStreamingMath.ComputeCameraStreamingBias(High, false, false, 1f, -99f), "offset clamps low");

        // GPU-driven floor keeps the quality term; the request clears only when the floor reaches the reduction
        // ceiling, never because of the mipmap limit (see TestGpuDrivenFloorIgnoresMipmapLimitForClearing).
        const int mipCount = 11;
        int mediumFloor = MipStreamingMath.ComputeGpuDrivenTargetMip(
            Medium, false, 1f, MipStreamingMath.GpuDrivenFullDetailDistM, MipStreamingMath.GpuDrivenHalfDetailDistM,
            mipCount, false, MipStreamingMath.ComputeMaxLevelReduction(Medium), 0, out bool mediumClear);
        Assert(!mediumClear && mediumFloor == 1, "Medium GPU-driven floor keeps its quality term");

        MipStreamingMath.ComputeGpuDrivenTargetMip(
            Low, false, MipStreamingMath.GpuDrivenFullDetailDistM + 10f, MipStreamingMath.GpuDrivenFullDetailDistM, MipStreamingMath.GpuDrivenHalfDetailDistM,
            mipCount, true, MipStreamingMath.ComputeMaxLevelReduction(Low), 2, out bool lowClear);
        Assert(lowClear, "Low quality term plus distance and low headroom reaches the reduction ceiling and clears the request");

        // Decal requests take the same quality term as a plain bias.
        int decal = MipStreamingMath.ComputeDecalQuadTreeMip(2, 1, 2, mipCount, out bool decalClear);
        Assert(!decalClear && decal == 5, $"decal mip with a quality bias of 2 expected 5, got {decal}");
        Assert(MipStreamingMath.ComputeDecalQuadTreeMip(9, 1, 0, mipCount, out _) == mipCount - 1, "decal mip clamps to the last mip");
        MipStreamingMath.ComputeDecalQuadTreeMip(0, 0, 0, 1, out bool clearSingle);
        Assert(clearSingle, "single-mip decal texture clears its request");
        MipStreamingMath.ComputeDecalQuadTreeMip(mipCount, 0, 0, mipCount, out bool clearUnseen);
        Assert(clearUnseen, "decal texture no tree sample touched clears its request");
    }

    internal static void TestGpuDrivenFloorIgnoresMipmapLimitForClearing()
    {
        const int mipCount = 11;
        float full = MipStreamingMath.GpuDrivenFullDetailDistM;
        float half = MipStreamingMath.GpuDrivenHalfDetailDistM;

        // The cases the limit used to clear (maxLevelReduction - limit): the request must now stay and keep its mip.
        int low = MipStreamingMath.ComputeGpuDrivenTargetMip(
            Low, false, 1f, full, half, mipCount, false, MipStreamingMath.ComputeMaxLevelReduction(Low), 2, out bool lowClear);
        Assert(!lowClear && low == 2, $"Low near with limit 2 keeps mip 2 (got {low}, clear {lowClear})");

        int highSd = MipStreamingMath.ComputeGpuDrivenTargetMip(
            High, true, 1f, full, half, mipCount, false, MipStreamingMath.ComputeMaxLevelReduction(High), 1, out bool highSdClear);
        Assert(!highSdClear && highSd == 1, $"High + SDMode with limit 1 keeps mip 1 (got {highSd}, clear {highSdClear})");

        int mediumSd = MipStreamingMath.ComputeGpuDrivenTargetMip(
            Medium, true, 1f, full, half, mipCount, false, MipStreamingMath.ComputeMaxLevelReduction(Medium), 2, out bool mediumSdClear);
        Assert(!mediumSdClear && mediumSd == 2, $"Medium + SDMode with limit 2 keeps mip 2 (got {mediumSd}, clear {mediumSdClear})");

        int mediumMid = MipStreamingMath.ComputeGpuDrivenTargetMip(
            Medium, false, full + 10f, full, half, mipCount, false, MipStreamingMath.ComputeMaxLevelReduction(Medium), 1, out bool mediumMidClear);
        Assert(!mediumMidClear && mediumMid == 2, $"Medium mid-range with limit 1 keeps mip 2 (got {mediumMid}, clear {mediumMidClear})");

        // A target sharper than the limit is raised to the limit; a limit beyond the chain clamps to the last mip.
        int raised = MipStreamingMath.ComputeGpuDrivenTargetMip(
            High, false, 1f, full, half, mipCount, false, int.MaxValue, 1, out bool raisedClear);
        Assert(!raisedClear && raised == 1, $"mip 0 under limit 1 is raised to 1 (got {raised})");
        int clamped = MipStreamingMath.ComputeGpuDrivenTargetMip(
            High, false, 1f, full, half, 3, false, int.MaxValue, 20, out _);
        Assert(clamped == 2, $"limit beyond the chain clamps to the last mip (got {clamped})");

        // Invariant: the limit never changes whether a request clears and never lowers the mip.
        for (int quality = Low; quality <= High; quality++)
        {
            for (int sd = 0; sd <= 1; sd++)
            {
                for (int headroom = 0; headroom <= 1; headroom++)
                {
                    foreach (float dist in new[] { 1f, full + 10f, half + 10f })
                    {
                        int maxRed = MipStreamingMath.ComputeMaxLevelReduction(quality);
                        int baseline = MipStreamingMath.ComputeGpuDrivenTargetMip(
                            quality, sd == 1, dist, full, half, mipCount, headroom == 1, maxRed, 0, out bool baselineClear);
                        for (int limit = 1; limit <= 2; limit++)
                        {
                            int limited = MipStreamingMath.ComputeGpuDrivenTargetMip(
                                quality, sd == 1, dist, full, half, mipCount, headroom == 1, maxRed, limit, out bool limitedClear);
                            string where = $"quality {quality} sd {sd} headroom {headroom} dist {dist} limit {limit}";
                            Assert(limitedClear == baselineClear, "limit must not change the clear decision: " + where);
                            Assert(limitedClear || (limited >= baseline && limited >= limit), "limit only raises the mip to the limit: " + where);
                        }
                    }
                }
            }
        }
    }

    internal static void TestDecalResyncExpiryAndCopyRules()
    {
        float timeout = MipStreamingMath.DecalResyncTimeoutSec;
        Assert(timeout > 0f, "decal resync timeout is positive");

        Assert(!MipStreamingMath.HasDecalResyncExpired(100f, 100f + timeout - 0.01f, timeout), "not expired just before the cap");
        Assert(MipStreamingMath.HasDecalResyncExpired(100f, 100f + timeout, timeout), "expired exactly at the cap");
        Assert(MipStreamingMath.HasDecalResyncExpired(100f, 500f, timeout), "expired long after the cap");

        // The array was built at the source's size shifted by the limit in force then.
        Assert(MipStreamingMath.IsDecalSliceCopyCompatible(1024, 1024, 0, 1024, 1024), "no limit, full-size array");
        Assert(MipStreamingMath.IsDecalSliceCopyCompatible(1024, 1024, 1, 512, 512), "limit 1, half-size array");
        Assert(MipStreamingMath.IsDecalSliceCopyCompatible(1024, 512, 2, 256, 128), "limit 2, non-square");
        Assert(!MipStreamingMath.IsDecalSliceCopyCompatible(1024, 1024, 1, 1024, 1024), "limit raised after the array was built");
        Assert(!MipStreamingMath.IsDecalSliceCopyCompatible(1024, 1024, 0, 512, 512), "limit released after the array was built");
        Assert(!MipStreamingMath.IsDecalSliceCopyCompatible(1024, 512, 1, 512, 512), "height mismatch alone blocks the copy");
        Assert(MipStreamingMath.IsDecalSliceCopyCompatible(1024, 1024, -1, 1024, 1024), "a negative limit counts as none");

        // While a slice waits, the quad tree may sharpen the request but neither blur nor clear it.
        Assert(MipStreamingMath.ComputeDecalRequestUnderPendingResync(5, false, 1) == 1, "tree request blurrier than the target is clamped");
        Assert(MipStreamingMath.ComputeDecalRequestUnderPendingResync(1, false, 1) == 1, "tree request at the target is kept");
        Assert(MipStreamingMath.ComputeDecalRequestUnderPendingResync(0, false, 1) == 0, "sharper tree request is kept");
        Assert(MipStreamingMath.ComputeDecalRequestUnderPendingResync(0, true, 2) == 2, "tree clear becomes the target");
        Assert(MipStreamingMath.ComputeDecalRequestUnderPendingResync(0, true, 0) == 0, "tree clear with a mip 0 target stays at mip 0");
    }

    internal static void TestPinTargetFollowsActiveMipmapLimit()
    {
        Assert(MipStreamingMath.ComputePinTargetMip(0, 11) == 0, "no limit pins mip 0");
        Assert(MipStreamingMath.ComputePinTargetMip(1, 11) == 1, "Medium limit pins mip 1");
        Assert(MipStreamingMath.ComputePinTargetMip(2, 11) == 2, "Low limit pins mip 2");
        Assert(MipStreamingMath.ComputePinTargetMip(5, 3) == 2, "limit beyond the chain clamps to the last mip");
        Assert(MipStreamingMath.ComputePinTargetMip(2, 1) == 0, "single-mip textures pin mip 0");
        Assert(MipStreamingMath.ComputePinTargetMip(-1, 11) == 0, "negative limit never produces a negative request");
        Assert(MipStreamingMath.ComputePinTargetMip(2, 0) == 0, "empty chain pins mip 0");
    }

    internal static void TestResidencyAndReassertRules()
    {
        // A texture loaded at the limit is resident: with a limit of 1 it can never reach mip 0, so a
        // mip-0 check would keep the pin (and the decal slice copy) pending for the whole raid.
        int target = MipStreamingMath.ComputePinTargetMip(1, 11);
        Assert(MipStreamingMath.IsMipResident(1, target), "mip 1 is resident for target 1");
        Assert(!MipStreamingMath.IsMipResident(2, target), "mip 2 is not resident for target 1");
        Assert(MipStreamingMath.IsMipResident(0, target), "a sharper mip is resident");
        Assert(!MipStreamingMath.IsMipResident(1, 0), "limit-1 texture is not resident for a mip-0 target");

        Assert(MipStreamingMath.ShouldReassertMipRequest(-1, 0), "cleared request is re-asserted");
        Assert(MipStreamingMath.ShouldReassertMipRequest(3, 1), "blurrier request is re-asserted");
        Assert(!MipStreamingMath.ShouldReassertMipRequest(1, 1), "equal request is left alone");
        Assert(!MipStreamingMath.ShouldReassertMipRequest(0, 1), "sharper request is left alone");
    }

    internal static void TestDecalSliceCopyBranches()
    {
        Assert(MipStreamingMath.ShouldCopyDecalSliceAtOnce(0, 11, 11), "no limit and equal chains copy in one call");
        Assert(!MipStreamingMath.ShouldCopyDecalSliceAtOnce(1, 11, 11), "a global limit forces the per-mip copy");
        Assert(!MipStreamingMath.ShouldCopyDecalSliceAtOnce(0, 11, 10), "different chains force the per-mip copy");
        Assert(MipStreamingMath.ComputeDecalSliceCopyMipCount(11, 10) == 10, "per-mip copy stops at the array's mip count");
        Assert(MipStreamingMath.ComputeDecalSliceCopyMipCount(8, 10) == 8, "per-mip copy stops at the source's mip count");
    }

    internal static void TestIconZeroMipReportFollowsMipmapLimit()
    {
        Assert(MipStreamingMath.ReportZeroMipLoaded(true, 0), "resident textures without a limit report mip 0 loaded (persisted, as in vanilla)");
        Assert(!MipStreamingMath.ReportZeroMipLoaded(true, 1), "Medium limit never reports mip 0 loaded");
        Assert(!MipStreamingMath.ReportZeroMipLoaded(true, 2), "Low limit never reports mip 0 loaded");
        Assert(!MipStreamingMath.ReportZeroMipLoaded(false, 0), "textures that did not load are never reported loaded");
    }

    private sealed class ManualScheduler
    {
        private readonly Queue<Action> _waiting = new();

        public int Pending => _waiting.Count;

        public void Enqueue(Action continuation) => _waiting.Enqueue(continuation);

        /// <summary>Resumes every step that was waiting when the pass began, in order, on the calling thread.</summary>
        public void RunPass()
        {
            for (int count = _waiting.Count; count > 0; count--)
                _waiting.Dequeue().Invoke();
        }

        /// <summary>Runs passes until nothing waits.</summary>
        public void RunAll()
        {
            for (int round = 0; _waiting.Count > 0; round++)
            {
                Assert(round < 1000, "scheduler did not drain (render spinning forever)");
                RunPass();
            }
        }
    }

    private readonly struct SchedulerAwaiter : IYieldAwaiter
    {
        private readonly ManualScheduler _scheduler;

        public SchedulerAwaiter(ManualScheduler scheduler)
        {
            _scheduler = scheduler;
        }

        public bool IsCompleted => false;

        public void GetResult()
        {
        }

        public void OnCompleted(Action continuation) => _scheduler.Enqueue(continuation);
    }

    private sealed class SharedCaptureFlag
    {
        public bool Held;
        public readonly List<string> Writes = new();

        public int CountWrites(string host, bool value) => Writes.Count(w => w == host + "=" + value);
    }

    private sealed class FakeCaptureHost : IIconCaptureHost<string, SchedulerAwaiter>
    {
        private readonly string _name;
        private readonly SharedCaptureFlag _flag;
        private readonly ManualScheduler _scheduler;
        private readonly bool _prepareFaults;
        private readonly bool _captureFaults;

        public FakeCaptureHost(string name, SharedCaptureFlag flag, ManualScheduler scheduler, bool prepareFaults = false, bool captureFaults = false)
        {
            _name = name;
            _flag = flag;
            _scheduler = scheduler;
            _prepareFaults = prepareFaults;
            _captureFaults = captureFaults;
        }

        public bool CaptureHeld
        {
            get => _flag.Held;
            set
            {
                _flag.Writes.Add(_name + "=" + value);
                _flag.Held = value;
            }
        }

        public Task PrepareAsync() => _prepareFaults ? Task.FromException(new InvalidOperationException("prepare " + _name)) : Task.CompletedTask;

        public SchedulerAwaiter GetYieldAwaiter() => new(_scheduler);

        public string Capture() => _captureFaults ? throw new InvalidOperationException("capture " + _name) : _name;
    }

    internal static void TestIconCaptureOwnerFaultReleasesFlagForWaiters()
    {
        SharedCaptureFlag flag = new();
        ManualScheduler scheduler = new();

        // The first render takes the flag; three more spin behind it. Then the owner's capture throws.
        Task<string> owner = IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("owner", flag, scheduler, captureFaults: true));
        Assert(flag.Held, "the owner holds the flag while it waits to capture");
        Task<string>[] waiters =
        {
            IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("w1", flag, scheduler)),
            IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("w2", flag, scheduler)),
            IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("w3", flag, scheduler)),
        };
        Assert(flag.Writes.Count == 1, "waiters must not write the flag while it is held");

        scheduler.RunAll();

        Assert(owner.IsFaulted, "the owner's capture fault surfaces to its caller");
        Assert(waiters.All(w => w.IsCompletedSuccessfully), "every waiter proceeds after the owner faulted");
        Assert(!flag.Held, "the flag is clear at the end");
        Assert(flag.CountWrites("owner", false) == 1 && flag.CountWrites("owner", true) == 1, "the owner takes and releases the flag exactly once");
        foreach (string name in new[] { "w1", "w2", "w3" })
            Assert(flag.CountWrites(name, true) == 1 && flag.CountWrites(name, false) == 1, name + " takes and releases the flag exactly once");
    }

    internal static void TestIconCaptureNonOwnerFaultNeverClearsOwnersFlag()
    {
        SharedCaptureFlag flag = new();
        ManualScheduler scheduler = new();

        Task<string> owner = IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("owner", flag, scheduler));
        Assert(flag.Held, "the owner holds the flag");

        // A render that faults before taking the flag (camera preparation) must leave the owner's flag alone.
        Task<string> broken = IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("broken", flag, scheduler, prepareFaults: true));
        Assert(broken.IsFaulted, "the camera fault surfaces");
        Assert(flag.Held, "a non-owner fault must not clear the owner's flag");
        Assert(flag.Writes.All(w => !w.StartsWith("broken", StringComparison.Ordinal)), "a render that never took the flag never writes it");

        // A waiter that later takes the flag and faults releases only its own hold.
        Task<string> waiter = IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("waiter", flag, scheduler, captureFaults: true));
        Task<string> last = IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("last", flag, scheduler));
        Assert(flag.Held && flag.CountWrites("waiter", true) == 0, "waiters stay out while the owner holds the flag");

        scheduler.RunAll();

        Assert(owner.IsCompletedSuccessfully && last.IsCompletedSuccessfully && waiter.IsFaulted, "owner and last succeed, waiter fault surfaces");
        Assert(!flag.Held, "flag is clear at the end");
        Assert(flag.CountWrites("owner", false) == 1 && flag.CountWrites("waiter", false) == 1 && flag.CountWrites("last", false) == 1,
            "each render that took the flag released it exactly once");
    }

    internal static void TestIconCaptureWaitLoopDoesNotAllocatePerPass()
    {
        // Another creator render holds the flag (taken outside the gate, as a vanilla or foreign render would).
        SharedCaptureFlag flag = new() { Held = true };
        ManualScheduler scheduler = new();
        Task<string> waiter = IconCaptureGate.RunExclusiveAsync(new FakeCaptureHost("waiter", flag, scheduler));
        Assert(scheduler.Pending == 1, "the waiter queued itself once");

        for (int pass = 0; pass < 100; pass++)
            scheduler.RunPass();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int pass = 0; pass < 1000; pass++)
            scheduler.RunPass();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert(!waiter.IsCompleted && scheduler.Pending == 1, "the waiter keeps waiting while the flag is held");
        Assert(allocated < 1024, $"a waiting render must not allocate per scheduler pass ({allocated} bytes over 1000 passes)");

        flag.Held = false;
        scheduler.RunAll();
        Assert(waiter.IsCompletedSuccessfully && !flag.Held, "the waiter proceeds once the flag clears");
    }

#if HAS_MONOMOD
    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(MipFixesTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }

    /// <summary>
    /// MipStreamingFix recognises the sprite factory of FillIconWithNewSpriteAsync by the nested closure type
    /// IconCreatorBase`2+CG_MoveNext. Checks against the installed game that this closure is the one whose async
    /// body writes _isIconCreating, that GetItemSpriteAsync uses the other one, and that FillIconWithNewSpriteAsync
    /// instantiates the former.
    /// </summary>
    internal static void TestFillFactoryAnchorMatchesLiveGameIl()
    {
        string managed = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(managed))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll sprite factory anchor (SPT Managed dir not found)");
            return;
        }

        using Mono.Cecil.AssemblyDefinition game = Mono.Cecil.AssemblyDefinition.ReadAssembly(managed);
        Mono.Cecil.TypeDefinition creatorBase = game.MainModule.GetType("IconCreatorBase`2");
        Mono.Cecil.TypeDefinition fillClosure = creatorBase.NestedTypes.Single(t => t.Name == "CG_MoveNext");
        Mono.Cecil.TypeDefinition otherClosure = creatorBase.NestedTypes.Single(t => t.Name == "CG_MoveNext1");

        static bool WritesCaptureFlag(Mono.Cecil.TypeDefinition closure)
        {
            return closure.NestedTypes
                .SelectMany(nested => nested.Methods)
                .Where(m => m.Name == "MoveNext" && m.HasBody)
                .Any(m => m.Body.Instructions.Any(i =>
                    i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld && ((Mono.Cecil.FieldReference)i.Operand).Name == "_isIconCreating"));
        }

        static bool Instantiates(Mono.Cecil.TypeDefinition stateMachine, string closureName)
        {
            return stateMachine.Methods
                .Where(m => m.Name == "MoveNext" && m.HasBody)
                .Any(m => m.Body.Instructions.Any(i =>
                    i.OpCode == Mono.Cecil.Cil.OpCodes.Newobj && ((Mono.Cecil.MethodReference)i.Operand).DeclaringType.Name == closureName));
        }

        Assert(WritesCaptureFlag(fillClosure), "CG_MoveNext must be the closure whose async body writes _isIconCreating");
        Assert(!WritesCaptureFlag(otherClosure), "CG_MoveNext1 must not touch the capture flag");
        Assert(fillClosure.Fields.Single(f => f.Name == "size").FieldType.FullName == "IntVec2", "the closure captures size as IntVec2");
        Assert(Instantiates(creatorBase.NestedTypes.Single(t => t.Name == "CG_FillIconWithNewSpriteAsync"), "CG_MoveNext"),
            "FillIconWithNewSpriteAsync must create CG_MoveNext as its sprite factory");
        Assert(Instantiates(creatorBase.NestedTypes.Single(t => t.Name == "CG_GetItemSpriteAsync"), "CG_MoveNext1"),
            "GetItemSpriteAsync must create CG_MoveNext1 as its sprite factory");
    }
#endif
}
