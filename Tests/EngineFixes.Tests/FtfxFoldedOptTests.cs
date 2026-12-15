using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Cecil = Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
#endif

namespace EngineFixes.Tests;

internal static class FtfxFoldedOptTests
{
    private const string ExpectedEmbeddedBundleName = "EngineFixes.Resources.distantshadows";
    private const int ExpectedEmbeddedBundleLength = 22817;
    private const string ExpectedEmbeddedBundleSha256 = "07C2643B1A3B048294F025E50BE7AE8E8618E6FADB3FF69B6510D90FEC87608C";

    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    public static void Run(string repoRoot, string sptPath)
    {
        TestPostFxScaleMath();
        TestDistantShadowSampleMath();
        TestDistantShadowResolutionState();
        TestDistantShadowDrainSnapshotAndRaidEndIsolation(repoRoot);
        TestFtfxUpgradeNoticeInvariants(repoRoot);
        TestEmbeddedResource(repoRoot);
#if HAS_MONOMOD
        TestLivePeContractsAndIlManipulators(sptPath);
#endif
    }

    private static void TestPostFxScaleMath()
    {
        // Prism exposure scaling
        Assert(PostFxScaleMath.ScaleExposure(1920, 100) == 1920, "100% preserves exact width");
        Assert(PostFxScaleMath.ScaleExposure(1919, 100) == 1919, "100% preserves odd width");
        Assert(PostFxScaleMath.ScaleExposure(1920, 66) == 1267, "66% of 1920 -> 1267");
        Assert(PostFxScaleMath.ScaleExposure(1920, 50) == 960, "50% of 1920 -> 960");
        Assert(PostFxScaleMath.ScaleExposure(50, 1) == 1, "minimum dimension clamps to 1");
        Assert(PostFxScaleMath.ScaleExposure(1920, 0) == 19, "percent <= 0 clamps to 1%");
        Assert(PostFxScaleMath.ScaleExposure(1920, 250) == 1920, "percent > 100 clamps to 100%");
        Assert(PostFxScaleMath.ScaleExposure(0, 66) == 1, "non-positive side returns 1");

        // UltimateBloom input scaling
        PostFxScaleMath.ResolveBloomDimensions(2560, 1440, 1.0f, out int w, out int h);
        Assert(w == 2560 && h == 1440, "1.0 preserves exact bloom dimensions");

        PostFxScaleMath.ResolveBloomDimensions(2560, 1440, 0.5f, out w, out h);
        Assert(w == 1280 && h == 720, "0.5 halves 2560x1440");

        PostFxScaleMath.ResolveBloomDimensions(101, 51, 0.5f, out w, out h);
        Assert(w == 51 && h == 26, "MidpointRounding.AwayFromZero on odd dims");

        PostFxScaleMath.ResolveBloomDimensions(1000, 800, 0.10f, out w, out h);
        Assert(w == 250 && h == 200, "scale below 0.25 clamps to 0.25");

        PostFxScaleMath.ResolveBloomDimensions(1920, 1080, float.NaN, out w, out h);
        Assert(w == 1920 && h == 1080, "NaN falls back to 1.0");

        PostFxScaleMath.ResolveBloomDimensions(1920, 1080, float.PositiveInfinity, out w, out h);
        Assert(w == 1920 && h == 1080, "Infinity falls back to 1.0");
    }

    private static void TestDistantShadowSampleMath()
    {
        Assert(DistantShadowSampleMath.SelectSampleCount(0, 25, 12, 8) == 25, "Quarter sample select");
        Assert(DistantShadowSampleMath.SelectSampleCount(1, 25, 12, 8) == 12, "Half sample select");
        Assert(DistantShadowSampleMath.SelectSampleCount(2, 25, 12, 8) == 8, "Full sample select");
        Assert(DistantShadowSampleMath.SelectSampleCount(0, 0, 12, 8) == 1, "Low clamp to 1");
        Assert(DistantShadowSampleMath.SelectSampleCount(2, 25, 12, 99) == 25, "High clamp to 25");

        for (int n = 1; n <= 25; n++)
        {
            (float X, float Y)[] taps = DistantShadowSampleMath.ComputeTapCoords(n);
            Assert(taps.Length == 25, $"taps length must be 25 for n={n}");
            var distinct = new HashSet<(float, float)>();
            for (int i = 0; i < n; i++)
            {
                Assert(taps[i].X >= -3f && taps[i].X <= 2f && taps[i].Y >= -3f && taps[i].Y <= 2f,
                    $"tap out of native 5x5 footprint for n={n} i={i}: ({taps[i].X}, {taps[i].Y})");
                Assert(distinct.Add(taps[i]), $"duplicate tap coordinate for n={n} i={i}");
            }
        }

        (float X, float Y)[] full = DistantShadowSampleMath.ComputeTapCoords(25);
        for (int i = 0; i < 25; i++)
        {
            float ex = (i % 5) - 2.5f;
            float ey = (i / 5) - 2.5f;
            Assert(Math.Abs(full[i].X - ex) < 1e-6f && Math.Abs(full[i].Y - ey) < 1e-6f,
                $"n=25 tap {i} must match native 5x5 grid");
        }
    }

    private static void TestDistantShadowResolutionState()
    {
        var state = new DistantShadowResolutionState();
        // Disabled initially passes through untouched.
        Assert(state.Select(0, -1) == 0, "idle passthrough");
        // Enable -> Half (1), remember external Quarter (0).
        Assert(state.Select(0, 1) == 1, "apply Half over Quarter");
        // Live change to Full (2) while still owning preserves original external Quarter (0).
        Assert(state.Select(1, 2) == 2, "switch Half -> Full keeps external Quarter");
        // Disable restores original external Quarter (0).
        Assert(state.Select(2, -1) == 0, "disable restores Quarter");

        // External mod writes Full (2) while EngineFixes owns Half (1) -> disabling respects external write.
        Assert(state.Select(0, 1) == 1, "re-apply Half");
        Assert(state.Select(2, -1) == 2, "external write preserved on disable");
    }

    private static void TestDistantShadowDrainSnapshotAndRaidEndIsolation(string repoRoot)
    {
        // Reproduces raid-exit / F12 disable re-entrancy: ReRecordNativeCommandBuffers iterates tracked
        // buffers while SetupComputeShadowMaskCommandBuffer's Harmony postfix calls Recordings.Remove(cb).
        var recordings = new Dictionary<string, int>
        {
            ["mainMaskBuf"] = 1,
            ["opticMaskBuf"] = 2,
        };
        var snapshot = new List<KeyValuePair<string, int>>
        {
            new("stale", 99),
        };

        DistantShadowSampleMath.DrainSnapshot(recordings, snapshot);
        Assert(recordings.Count == 0, "DrainSnapshot must clear source before iteration");
        Assert(snapshot.Count == 2, $"DrainSnapshot must overwrite stale entries and hold 2 items, got {snapshot.Count}");

        var visited = new HashSet<string>();
        for (int i = 0; i < snapshot.Count; i++)
        {
            string key = snapshot[i].Key;
            visited.Add(key);
            // Simulate AfterMaskRecordingPostfix removing/mutating source mid-loop.
            recordings.Remove(key);
            recordings["reentrant_" + key] = snapshot[i].Value;
        }
        Assert(visited.SetEquals(new[] { "mainMaskBuf", "opticMaskBuf" }), "all snapshotted command buffers must be restored");

        // Empty drain must still clear destination.
        recordings.Clear();
        DistantShadowSampleMath.DrainSnapshot(recordings, snapshot);
        Assert(snapshot.Count == 0, "empty DrainSnapshot must clear destination");

        string dsSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Systems", "DistantShadowQualityOpt.cs"));
        Assert(dsSrc.Contains("DistantShadowSampleMath.DrainSnapshot(Recordings, PendingRestores);", StringComparison.Ordinal),
            "DistantShadowQualityOpt.ReRecordNativeCommandBuffers must drain Recordings into PendingRestores before invoking _setupMaskMethod");
        Assert(!dsSrc.Contains("foreach (KeyValuePair<CommandBuffer, MaskRecording> pair in Recordings)\n        {\n            CommandBuffer cb", StringComparison.Ordinal)
            && !dsSrc.Contains("foreach (KeyValuePair<CommandBuffer, MaskRecording> pair in Recordings)\r\n        {\r\n            CommandBuffer cb", StringComparison.Ordinal),
            "ReRecordNativeCommandBuffers must not enumerate Recordings directly while invoking SetupComputeShadowMaskCommandBuffer");

        string pluginSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Plugin.cs"));
        Assert(pluginSrc.Contains("SafeStaticStep(\"DistantShadowQualityOpt.OnRaidEnd\", DistantShadowQualityOpt.OnRaidEnd);", StringComparison.Ordinal),
            "Plugin.NotifyRaidEnd must isolate DistantShadowQualityOpt.OnRaidEnd via SafeStaticStep");
    }

    private static void TestFtfxUpgradeNoticeInvariants(string repoRoot)
    {
        string pluginSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Plugin.cs"));
        Assert(!pluginSrc.Contains("BepInDependency(FuckTheseFxGuid", StringComparison.Ordinal),
            "Plugin.cs must NOT declare BepInDependency on FuckTheseFX (FTFX 2.0.0 depends on EngineFixes; back-edge would create a Chainloader cycle)");
        Assert(pluginSrc.Contains("public static bool OwnsFtfxVanillaOptimizations", StringComparison.Ordinal),
            "Plugin.cs must expose OwnsFtfxVanillaOptimizations reflection contract for FTFX 2.0.0+");
        Assert(pluginSrc.Contains("MinCompatibleFtfxVersion = new(2, 0, 0)", StringComparison.Ordinal),
            "Plugin.cs must gate FTFX upgrade warning at version 2.0.0");
        Assert(pluginSrc.Contains("CheckFuckTheseFxCompatibility()", StringComparison.Ordinal),
            "Plugin.cs must check FTFX compatibility in Start() after Chainloader finishes");
        Assert(!pluginSrc.Contains("TryHandleSupersededPlugin(\n                FuckTheseFxGuid", StringComparison.Ordinal)
            && !pluginSrc.Contains("TryHandleSupersededPlugin(FuckTheseFxGuid", StringComparison.Ordinal),
            "EngineFixes must NOT eject or disable FuckTheseFX when old version is detected");
    }

    private static void TestEmbeddedResource(string repoRoot)
    {
        string resourceFile = Path.Combine(repoRoot, "Client", "Resources", "distantshadows");
        Assert(File.Exists(resourceFile), "Client/Resources/distantshadows missing");
        byte[] raw = File.ReadAllBytes(resourceFile);
        Assert(raw.Length == ExpectedEmbeddedBundleLength, $"Resource length {raw.Length} != {ExpectedEmbeddedBundleLength}");
        string rawHash = Convert.ToHexString(SHA256.HashData(raw));
        Assert(rawHash == ExpectedEmbeddedBundleSha256, $"Resource SHA-256 mismatch: {rawHash}");

#if HAS_MONOMOD
        string[] candidates =
        {
            Path.Combine(repoRoot, "Client", "bin", "Release", "netstandard2.1", "ODT-EngineFixes.dll"),
            Path.Combine(repoRoot, "Client", "bin", "Debug", "netstandard2.1", "ODT-EngineFixes.dll"),
        };
        string? builtDll = candidates.FirstOrDefault(File.Exists);
        if (builtDll == null)
            return;

        using Cecil.AssemblyDefinition asm = Cecil.AssemblyDefinition.ReadAssembly(builtDll);
        Cecil.EmbeddedResource? res = asm.MainModule.Resources
            .OfType<Cecil.EmbeddedResource>()
            .FirstOrDefault(r => r.Name == ExpectedEmbeddedBundleName);
        Assert(res != null, $"Built ODT-EngineFixes.dll missing embedded resource {ExpectedEmbeddedBundleName}");
        byte[] embedded = res!.GetResourceData();
        Assert(embedded.Length == ExpectedEmbeddedBundleLength, $"Embedded resource size {embedded.Length} != {ExpectedEmbeddedBundleLength}");
        Assert(Convert.ToHexString(SHA256.HashData(embedded)) == ExpectedEmbeddedBundleSha256, "Embedded resource SHA-256 mismatch");
#endif
    }

#if HAS_MONOMOD
    private static bool DummyCanExitDof(object effect, object source) => false;
    private static object? DummyGetExposureInput(int w, int h, int d, int fmt) => null;
    private static object DummyCompositeSource(object source) => source;
    private static object DummySelectMaskMaterial(object orig, object owner, int res, object cb) => orig;

    private static void TestLivePeContractsAndIlManipulators(string sptPath)
    {
        string managed = Path.Combine(sptPath, "EscapeFromTarkov_Data", "Managed");
        string acsPath = Path.Combine(managed, "Assembly-CSharp.dll");
        string firstpassPath = Path.Combine(managed, "Assembly-CSharp-firstpass.dll");
        string ppPath = Path.Combine(managed, "Unity.Postprocessing.Runtime.dll");
        if (!File.Exists(acsPath) || !File.Exists(firstpassPath) || !File.Exists(ppPath))
            return;

        using Cecil.AssemblyDefinition acs = Cecil.AssemblyDefinition.ReadAssembly(acsPath);
        using Cecil.AssemblyDefinition firstpass = Cecil.AssemblyDefinition.ReadAssembly(firstpassPath);
        using Cecil.AssemblyDefinition pp = Cecil.AssemblyDefinition.ReadAssembly(ppPath);

        Assert(acs.MainModule.Mvid == new Guid("cc2d80b0-6d5b-4cb1-a581-6d2cc901d4c7"), "Assembly-CSharp MVID mismatch");
        Assert(firstpass.MainModule.Mvid == new Guid("79ed6e2f-9190-49a0-a4ee-138078f70dc9"), "Assembly-CSharp-firstpass MVID mismatch");
        Assert(pp.MainModule.Mvid == new Guid("bb1716ca-81b5-4288-9a04-95ef431a6ddf"), "Unity.Postprocessing.Runtime MVID mismatch");

        // 1. DepthOfField.OnRenderImage zero-aperture early exit (with HarmonyX retLabel -> OpCodes.Br)
        Cecil.TypeDefinition dofType = firstpass.MainModule.GetType("UnityStandardAssets.ImageEffects.DepthOfField")
            ?? throw new Exception("DepthOfField missing");
        Cecil.TypeDefinition postEffectsBase = firstpass.MainModule.GetType("UnityStandardAssets.ImageEffects.PostEffectsBase")
            ?? throw new Exception("PostEffectsBase missing");
        Assert(dofType.Fields.Any(f => f.Name == "_ssaaPropagator") || postEffectsBase.Fields.Any(f => f.Name == "_ssaaPropagator"),
            "DepthOfField/PostEffectsBase._ssaaPropagator missing");
        Assert(dofType.Fields.Any(f => f.Name == "focalDistance01"), "DepthOfField.focalDistance01 missing");
        Cecil.MethodDefinition dofMethod = dofType.Methods.Single(m => m.Name == "OnRenderImage" && m.Parameters.Count == 2);
        int dofBefore = dofMethod.Body.Instructions.Count;
        var dofIl = new ILContext(dofMethod);
        ILLabel retLabel = dofIl.DefineLabel(dofMethod.Body.Instructions.Last());
        MethodInfo dummyDof = typeof(FtfxFoldedOptTests).GetMethod(nameof(DummyCanExitDof), BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert(RenderPassIlPatcher.TryPatchDofZeroExit(dofIl, dummyDof, retLabel), "TryPatchDofZeroExit must match live DepthOfField.OnRenderImage");
        Assert(dofMethod.Body.Instructions.Count == dofBefore + 5, $"Expected +5 instructions in DepthOfField.OnRenderImage, got {dofMethod.Body.Instructions.Count - dofBefore}");
        Assert(dofMethod.Body.Instructions.Any(ins => ins.OpCode == OpCodes.Br && ReferenceEquals(ins.Operand, retLabel)),
            "TryPatchDofZeroExit must emit OpCodes.Br to HarmonyX retLabel (never raw OpCodes.Ret inside Finalizer try blocks)");
        // Re-running on already-patched IL must fail closed (WriteCoc no longer directly precedes ldarg.1 get_width).
        Assert(!RenderPassIlPatcher.TryPatchDofZeroExit(dofIl, dummyDof, retLabel), "TryPatchDofZeroExit must fail closed on already-patched body");

        // 2. PrismEffects.HandleExposure (prepend synthetic Harmony prefix instructions to verify prefix resilience)
        Cecil.TypeDefinition prismType = acs.MainModule.GetType("PrismEffects")
            ?? throw new Exception("PrismEffects missing");
        Cecil.MethodDefinition exposureMethod = prismType.Methods.Single(m => m.Name == "HandleExposure" && m.Parameters.Count == 2);
        exposureMethod.Body.GetILProcessor().InsertBefore(exposureMethod.Body.Instructions[0], Instruction.Create(OpCodes.Nop));
        exposureMethod.Body.GetILProcessor().InsertBefore(exposureMethod.Body.Instructions[0], Instruction.Create(OpCodes.Nop));
        int expBefore = exposureMethod.Body.Instructions.Count;
        var expIl = new ILContext(exposureMethod);
        MethodInfo dummyExp = typeof(FtfxFoldedOptTests).GetMethod(nameof(DummyGetExposureInput), BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert(RenderPassIlPatcher.TryPatchPrismExposureInput(expIl, dummyExp), "TryPatchPrismExposureInput must match live PrismEffects.HandleExposure even after Harmony prefixes");
        Assert(exposureMethod.Body.Instructions.Count == expBefore, "PrismExposure must be an in-place swap with zero added instructions");
        Assert(!RenderPassIlPatcher.TryPatchPrismExposureInput(expIl, dummyExp), "TryPatchPrismExposureInput must fail closed once swapped");

        // 3. UltimateBloom.OnRenderImageInternal (verify match AND fail-closed once a transpiler/patch alters combine IL)
        Cecil.TypeDefinition bloomType = acs.MainModule.GetType("UltimateBloom")
            ?? throw new Exception("UltimateBloom missing");
        Cecil.MethodDefinition bloomMethod = bloomType.Methods.Single(m => m.Name == "OnRenderImageInternal" && m.Parameters.Count == 2);
        int bloomBefore = bloomMethod.Body.Instructions.Count;
        var bloomIl = new ILContext(bloomMethod);
        MethodInfo dummyBloom = typeof(FtfxFoldedOptTests).GetMethod(nameof(DummyCompositeSource), BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert(RenderPassIlPatcher.TryPatchBloomPreserveSceneSource(bloomIl, dummyBloom), "TryPatchBloomPreserveSceneSource must match live UltimateBloom.OnRenderImageInternal");
        Assert(bloomMethod.Body.Instructions.Count == bloomBefore + 2, "Bloom preserve must insert exactly 2 calls");
        Assert(!RenderPassIlPatcher.TryPatchBloomPreserveSceneSource(bloomIl, dummyBloom),
            "TryPatchBloomPreserveSceneSource must fail closed if another transpiler already modified combine IL");

        // 4. DistantShadow.SetupComputeShadowMaskCommandBuffer: verify BOTH HarmonyX static-DMD shape
        //    (HasThis == false, 14 params with param[0] = DistantShadow this) AND raw Cecil shape.
        Cecil.TypeDefinition dsType = acs.MainModule.GetType("DistantShadow")
            ?? throw new Exception("DistantShadow missing");
        Cecil.MethodDefinition dsMethod = dsType.Methods.Single(m => m.Name == "SetupComputeShadowMaskCommandBuffer" && m.Parameters.Count == 13);
        MethodInfo dummyDs = typeof(FtfxFoldedOptTests).GetMethod(nameof(DummySelectMaskMaterial), BindingFlags.Static | BindingFlags.NonPublic)!;

        // 4a. HarmonyX DynamicMethodDefinition shape (static wrapper with explicit param[0] = this)
        dsMethod.HasThis = false;
        dsMethod.Parameters.Insert(0, new Cecil.ParameterDefinition("this", Cecil.ParameterAttributes.None, dsType));
        int dsDmdBefore = dsMethod.Body.Instructions.Count;
        var dsDmdIl = new ILContext(dsMethod);
        Assert(RenderPassIlPatcher.TryPatchDistantShadowMaskDraw(dsDmdIl, dummyDs),
            "TryPatchDistantShadowMaskDraw must match HarmonyX static-DMD shape (HasThis=false, 14 params)");
        Assert(dsMethod.Body.Instructions.Count == dsDmdBefore + 4,
            "DistantShadow DMD mask draw must insert exactly 4 instructions");
        Instruction? ldResDmd = dsMethod.Body.Instructions.FirstOrDefault(
            ins => ins.OpCode == OpCodes.Ldarg && ins.Operand is Cecil.ParameterDefinition p && p.ParameterType.Name == "ResolutionState");
        Assert(ldResDmd != null && ((Cecil.ParameterDefinition)ldResDmd!.Operand).Index == 8,
            "DistantShadow DMD ldarg for ResolutionState must target arg slot 8");

        // 4b. Re-read clean assembly and verify raw Cecil instance shape (HasThis == true, 13 params)
        using Cecil.AssemblyDefinition acsRaw = Cecil.AssemblyDefinition.ReadAssembly(acsPath);
        Cecil.MethodDefinition dsRawMethod = acsRaw.MainModule.GetType("DistantShadow")!
            .Methods.Single(m => m.Name == "SetupComputeShadowMaskCommandBuffer" && m.Parameters.Count == 13);
        int dsRawBefore = dsRawMethod.Body.Instructions.Count;
        var dsRawIl = new ILContext(dsRawMethod);
        Assert(RenderPassIlPatcher.TryPatchDistantShadowMaskDraw(dsRawIl, dummyDs),
            "TryPatchDistantShadowMaskDraw must match raw Cecil instance shape (HasThis=true, 13 params)");
        Assert(dsRawMethod.Body.Instructions.Count == dsRawBefore + 4,
            "DistantShadow raw mask draw must insert exactly 4 instructions");

        // 5. Neutral status effect targets & Streets Glass Culling targets
        foreach (string effectName in new[] { "DeathFade", "BloodOnScreen", "PostprocessGrayscale", "InfectionEffect" })
        {
            Cecil.TypeDefinition t = acs.MainModule.GetType(effectName) ?? throw new Exception($"{effectName} missing");
            Assert(t.Methods.Any(m => m.Name == "OnRenderImage" && m.Parameters.Count == 2), $"{effectName}.OnRenderImage missing");
        }

        Cecil.TypeDefinition bakeGroup = acs.MainModule.GetType("Koenigz.PerfectCulling.PerfectCullingBakeGroup")
            ?? throw new Exception("PerfectCullingBakeGroup missing");
        Assert(bakeGroup.Methods.Any(m => m.Name == "Toggle"), "PerfectCullingBakeGroup.Toggle missing");
        Assert(bakeGroup.Methods.Any(m => m.Name == "RuntimeSetForceRenderingOff"), "PerfectCullingBakeGroup.RuntimeSetForceRenderingOff missing");
        Assert(bakeGroup.Methods.Any(m => m.Name == "Init"), "PerfectCullingBakeGroup.Init missing");
        Assert(acs.MainModule.GetType("Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneContentMeshes") != null, "PerfectCullingCrossSceneContentMeshes missing");
        Assert(acs.MainModule.GetType("Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneGroup") != null, "PerfectCullingCrossSceneGroup missing");
        Assert(acs.MainModule.GetType("Koenigz.PerfectCulling.EFT.PerfectCullingCrossSceneContent") != null, "PerfectCullingCrossSceneContent missing");
    }
#endif
}
