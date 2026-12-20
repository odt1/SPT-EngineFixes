using System;
using System.IO;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace EngineFixes.Tests;

internal static class MetaXrAudioTests
{
    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    private static byte[] ExtractByteArray(string src, string name)
    {
        Match m = Regex.Match(src, $@"byte\[\]\s+{Regex.Escape(name)}\s*=\s*\{{(.*?)\}}\s*;", RegexOptions.Singleline);
        Assert(m.Success, $"Missing byte[] {name} in MetaXrAudioPatches.cs");
        MatchCollection hexMatches = Regex.Matches(m.Groups[1].Value, @"0x([0-9A-Fa-f]{2})\b");
        byte[] result = new byte[hexMatches.Count];
        for (int i = 0; i < hexMatches.Count; i++)
            result[i] = Convert.ToByte(hexMatches[i].Groups[1].Value, 16);
        return result;
    }

    private static int ExtractHexRva(string src, string name)
    {
        Match m = Regex.Match(src, $@"const\s+long\s+{Regex.Escape(name)}\s*=\s*0x([0-9A-Fa-f]+)\s*;");
        Assert(m.Success, $"Missing const long {name} in MetaXrAudioPatches.cs");
        return Convert.ToInt32(m.Groups[1].Value, 16);
    }

    public static void Run(string repoRoot, string sptPath)
    {
        string patchPath = Path.Combine(repoRoot, "Client", "NativePatches", "MetaXrAudioPatches.cs");
        string patchSrc = File.ReadAllText(patchPath);

        int evictRva = ExtractHexRva(patchSrc, "EvictStarvedFadeOutRva");
        int pumpRva = ExtractHexRva(patchSrc, "StopStaleWriteGenPumpRva");
        Assert(evictRva == 0xE2730, $"Expected EvictStarvedFadeOutRva=0xE2730, got 0x{evictRva:X}");
        Assert(pumpRva == 0xE278C, $"Expected StopStaleWriteGenPumpRva=0xE278C, got 0x{pumpRva:X}");

        byte[] evictOrig = ExtractByteArray(patchSrc, "EvictStarvedFadeOutOriginal");
        byte[] evictRep = ExtractByteArray(patchSrc, "EvictStarvedFadeOutReplacement");
        byte[] pumpOrig = ExtractByteArray(patchSrc, "StopStaleWriteGenPumpOriginal");
        byte[] pumpRep = ExtractByteArray(patchSrc, "StopStaleWriteGenPumpReplacement");

        Assert(evictOrig.Length == 36 && evictRep.Length == 36,
            $"EvictStarvedFadeOut byte lengths must be 36/36, got {evictOrig.Length}/{evictRep.Length}");
        Assert(pumpOrig.Length == 8 && pumpRep.Length == 8,
            $"StopStaleWriteGenPump byte lengths must be 8/8, got {pumpOrig.Length}/{pumpRep.Length}");

        // Verify replacement bytes preserve key opcodes:
        //   Site 2: test r14, r14 (4D 85 F6); jz +0x1F (74 1F); ...; test eax, 0x7FFFFFFF (A9 FF FF FF 7F); jnz +0x47 (75 47)
        Assert(evictRep[0] == 0x4D && evictRep[1] == 0x85 && evictRep[2] == 0xF6
            && evictRep[3] == 0x74 && evictRep[4] == 0x1F
            && evictRep[14] == 0xA9 && evictRep[18] == 0x7F
            && evictRep[19] == 0x75 && evictRep[20] == 0x47,
            "EvictStarvedFadeOutReplacement opcode invariant mismatch");

        //   Site 1: test r14, r14 (4D 85 F6); jz +0x2A (74 2A); nop dword ptr [rax] (0F 1F 00)
        //   and NEVER writes [r15 + 0x34] (41 89 47 34)
        Assert(pumpRep[0] == 0x4D && pumpRep[1] == 0x85 && pumpRep[2] == 0xF6
            && pumpRep[3] == 0x74 && pumpRep[4] == 0x2A
            && pumpRep[5] == 0x0F && pumpRep[6] == 0x1F && pumpRep[7] == 0x00,
            "StopStaleWriteGenPumpReplacement opcode invariant mismatch");

        // Verify Plugin.cs lifecycle wiring (Init, Apply, ReconcilePostBatch, Shutdown x2, Headless skip, unavailability marks)
        string pluginSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Plugin.cs"));
        Assert(pluginSrc.Contains("MetaXrAudioPatches.Init(Logger);", StringComparison.Ordinal)
            && pluginSrc.Contains("MetaXrAudioPatches.Apply(Logger);", StringComparison.Ordinal)
            && pluginSrc.Contains("MetaXrAudioPatches.ReconcilePostBatch(Logger);", StringComparison.Ordinal)
            && Regex.Matches(pluginSrc, @"MetaXrAudioPatches\.Shutdown\(Logger\)").Count == 2
            && pluginSrc.Contains("RuntimeGate.MarkUnavailable(Settings.FixMetaXrAudioBuzz", StringComparison.Ordinal)
            && pluginSrc.Contains("BuildVerifier.MetaXrAudioMatched", StringComparison.Ordinal),
            "Plugin.cs missing MetaXrAudioPatches Init/Apply/ReconcilePostBatch/Shutdown/Unavailable wiring");

        // Verify BuildVerifier.cs stays Preloader-compatible (no RuntimeGate / UnityEngine references)
        // and Plugin.cs disables MetaXR probing on Headless.
        string buildVerifierSrc = File.ReadAllText(Path.Combine(repoRoot, "Client", "Core", "BuildVerifier.cs"));
        Assert(!buildVerifierSrc.Contains("RuntimeGate", StringComparison.Ordinal),
            "BuildVerifier.cs is linked into EngineFixes.Preloader and must not reference RuntimeGate");
        Assert(pluginSrc.Contains("BuildVerifier.Probe(Logger, probeMetaXrAudio: !isHeadless);", StringComparison.Ordinal),
            "Plugin.cs must pass probeMetaXrAudio: !isHeadless to BuildVerifier.Probe");

        // Verify MetaXrAudioPatches uses global gating (active in Menu, Hideout, and Raid - fixes Hideout Cat too!)
        // and stays strictly dormant on FIKA Headless.
        Assert(patchSrc.Contains("RuntimeGate.IsHeadless", StringComparison.Ordinal)
            && patchSrc.Contains("RuntimeGate.IsGlobalFeatureOn(Settings.EnableNativePatches, Settings.FixMetaXrAudioBuzz)", StringComparison.Ordinal),
            "MetaXrAudioPatches must guard IsHeadless and use IsGlobalFeatureOn (active in Hideout and Raid)");

        // Verify live MetaXRAudioUnity.dll bytes at RVAs 0xE2730 and 0xE278C when SPT install is present.
        string metaPath = Path.Combine(sptPath, "EscapeFromTarkov_Data", "Plugins", "x86_64", "MetaXRAudioUnity.dll");
        if (!File.Exists(metaPath))
        {
            Console.WriteLine("       [SKIP] Live MetaXRAudioUnity.dll byte check (file not found under " + sptPath + ")");
            return;
        }

        using FileStream fs = File.OpenRead(metaPath);
        using PEReader pe = new(fs);

        void VerifyLiveBytes(string label, int rva, byte[] expected)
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

        VerifyLiveBytes("MetaXR.EvictStarvedFadeOut", evictRva, evictOrig);
        VerifyLiveBytes("MetaXR.StopStaleWriteGenPump", pumpRva, pumpOrig);
        Console.WriteLine("       Verified MetaXrAudioPatches invariants + live MetaXRAudioUnity.dll bytes at 0xE2730 (36B) & 0xE278C (8B)");
    }
}
