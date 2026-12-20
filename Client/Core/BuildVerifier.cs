using System;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Logging;

namespace EngineFixes.Core;

/// <summary>
/// Clean-room in-memory PE IMAGE_DEBUG_DIRECTORY (CodeView RSDS) verifier.
/// Reads directly from the mapped module image via GetModuleHandleW with explicit SizeOfImage
/// bounds checking - zero disk I/O and zero LOH byte-array allocations.
/// </summary>
internal static class BuildVerifier
{
    public const string ExpectedUnityPlayerPdbId = "BD9605D7A8BC4F21AF766D4707334ADC1";
    public const uint ExpectedUnityPlayerImageSize = 0x1E42000u;
    public const uint ExpectedUnityPlayerTimeDateStamp = 0x66BBDD84u;

    public const string ExpectedMonoBdwgcPdbId = "84118EDF9E7A43D6B39AAD583715AA2F1";
    public const uint ExpectedMonoBdwgcImageSize = 0xA53000u;
    public const uint ExpectedMonoBdwgcTimeDateStamp = 0x66830118u;

    public const string ExpectedMetaXrAudioPdbId = "0EB4B5089C461CF08A96B91EAA87F0911";
    public const uint ExpectedMetaXrAudioImageSize = 0x274000u;
    public const uint ExpectedMetaXrAudioTimeDateStamp = 0x3BC1BACDu;

    private const uint DosMagic = 0x5A4D;        // "MZ"
    private const uint PeSignature = 0x00004550; // "PE\0\0"
    private const ushort Pe32PlusMagic = 0x020B;
    private const uint DebugTypeCodeView = 2;
    private const uint RsdsSignature = 0x53445352; // "RSDS"

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string lpModuleName);

    public static IntPtr UnityPlayerBase { get; private set; }
    public static uint UnityPlayerImageSize { get; private set; }
    public static uint UnityPlayerTimeDateStamp { get; private set; }
    public static string? UnityPlayerPdbId { get; private set; }
    public static bool UnityPlayerMatched { get; private set; }

    public static IntPtr MonoBdwgcBase { get; private set; }
    public static uint MonoBdwgcImageSize { get; private set; }
    public static uint MonoBdwgcTimeDateStamp { get; private set; }
    public static string? MonoBdwgcPdbId { get; private set; }
    public static bool MonoBdwgcMatched { get; private set; }

    public static IntPtr MetaXrAudioBase { get; private set; }
    public static uint MetaXrAudioImageSize { get; private set; }
    public static uint MetaXrAudioTimeDateStamp { get; private set; }
    public static string? MetaXrAudioPdbId { get; private set; }
    public static bool MetaXrAudioMatched { get; private set; }

    public static void Probe(ManualLogSource log, bool probeMetaXrAudio = true)
    {
        UnityPlayerBase = GetModuleHandleW("UnityPlayer.dll");
        if (UnityPlayerBase != IntPtr.Zero && TryReadInMemoryRsds(UnityPlayerBase, out string? uId, out uint uSize, out uint uStamp))
        {
            UnityPlayerImageSize = uSize;
            UnityPlayerTimeDateStamp = uStamp;
            UnityPlayerPdbId = uId;
            UnityPlayerMatched = string.Equals(uId, ExpectedUnityPlayerPdbId, StringComparison.OrdinalIgnoreCase)
                && uSize == ExpectedUnityPlayerImageSize
                && uStamp == ExpectedUnityPlayerTimeDateStamp;
            log.LogInfo($"[BuildVerifier] UnityPlayer.dll base=0x{UnityPlayerBase.ToInt64():X} size=0x{uSize:X} ts=0x{uStamp:X8} PDB={uId} match={UnityPlayerMatched}");
        }
        else
        {
            UnityPlayerImageSize = 0;
            UnityPlayerTimeDateStamp = 0;
            UnityPlayerPdbId = null;
            UnityPlayerMatched = false;
            log.LogWarning("[BuildVerifier] UnityPlayer.dll RSDS header not found; Unity native patches disabled.");
        }

        MonoBdwgcBase = GetModuleHandleW("mono-2.0-bdwgc.dll");
        if (MonoBdwgcBase != IntPtr.Zero && TryReadInMemoryRsds(MonoBdwgcBase, out string? mId, out uint mSize, out uint mStamp))
        {
            MonoBdwgcImageSize = mSize;
            MonoBdwgcTimeDateStamp = mStamp;
            MonoBdwgcPdbId = mId;
            MonoBdwgcMatched = string.Equals(mId, ExpectedMonoBdwgcPdbId, StringComparison.OrdinalIgnoreCase)
                && mSize == ExpectedMonoBdwgcImageSize
                && mStamp == ExpectedMonoBdwgcTimeDateStamp;
            log.LogInfo($"[BuildVerifier] mono-2.0-bdwgc.dll base=0x{MonoBdwgcBase.ToInt64():X} size=0x{mSize:X} ts=0x{mStamp:X8} PDB={mId} match={MonoBdwgcMatched}");
        }
        else
        {
            MonoBdwgcImageSize = 0;
            MonoBdwgcTimeDateStamp = 0;
            MonoBdwgcPdbId = null;
            MonoBdwgcMatched = false;
            log.LogWarning("[BuildVerifier] mono-2.0-bdwgc.dll RSDS header not found; Mono native patches disabled.");
        }

        if (!probeMetaXrAudio)
        {
            MetaXrAudioBase = IntPtr.Zero;
            MetaXrAudioImageSize = 0;
            MetaXrAudioTimeDateStamp = 0;
            MetaXrAudioPdbId = null;
            MetaXrAudioMatched = false;
            return;
        }

        MetaXrAudioBase = GetModuleHandleW("MetaXRAudioUnity.dll");
        if (MetaXrAudioBase != IntPtr.Zero && TryReadInMemoryRsds(MetaXrAudioBase, out string? xId, out uint xSize, out uint xStamp))
        {
            MetaXrAudioImageSize = xSize;
            MetaXrAudioTimeDateStamp = xStamp;
            MetaXrAudioPdbId = xId;
            MetaXrAudioMatched = string.Equals(xId, ExpectedMetaXrAudioPdbId, StringComparison.OrdinalIgnoreCase)
                && xSize == ExpectedMetaXrAudioImageSize
                && xStamp == ExpectedMetaXrAudioTimeDateStamp;
            log.LogInfo($"[BuildVerifier] MetaXRAudioUnity.dll base=0x{MetaXrAudioBase.ToInt64():X} size=0x{xSize:X} ts=0x{xStamp:X8} PDB={xId} match={MetaXrAudioMatched}");
        }
        else
        {
            MetaXrAudioImageSize = 0;
            MetaXrAudioTimeDateStamp = 0;
            MetaXrAudioPdbId = null;
            MetaXrAudioMatched = false;
            log.LogWarning(MetaXrAudioBase == IntPtr.Zero
                ? "[BuildVerifier] MetaXRAudioUnity.dll not loaded; Meta XR Audio native fixes disabled."
                : "[BuildVerifier] MetaXRAudioUnity.dll RSDS header not found; Meta XR Audio native fixes disabled.");
        }
    }

    public static unsafe bool TryReadInMemoryRsds(IntPtr moduleBase, out string? pdbId, out uint sizeOfImage, out uint timeDateStamp)
    {
        pdbId = null;
        sizeOfImage = 0;
        timeDateStamp = 0;
        if (moduleBase == IntPtr.Zero)
            return false;

        try
        {
            byte* p = (byte*)moduleBase.ToPointer();

            // DOS header
            if (*(ushort*)p != DosMagic)
                return false;

            uint peOff = *(uint*)(p + 0x3C);
            if (peOff < 0x40 || peOff > 0x1000)
                return false;

            // PE signature + COFF header (24 bytes total before OptionalHeader)
            if (*(uint*)(p + peOff) != PeSignature)
                return false;

            timeDateStamp = *(uint*)(p + peOff + 8);

            ushort optSize = *(ushort*)(p + peOff + 20);
            if (optSize < 168)
                return false;

            byte* opt = p + peOff + 24;
            ushort magic = *(ushort*)opt;
            if (magic != Pe32PlusMagic)
                return false;

            uint imgSize = *(uint*)(opt + 56);
            if (imgSize < peOff + 264)
                return false;
            sizeOfImage = imgSize;

            uint numRvaAndSizes = *(uint*)(opt + 108);
            if (numRvaAndSizes <= 6)
                return false;

            // IMAGE_DIRECTORY_ENTRY_DEBUG = index 6 -> offset 112 + 6*8 = 160 in PE32+ OptionalHeader
            uint debugRva = *(uint*)(opt + 160);
            uint debugSize = *(uint*)(opt + 164);
            if (debugRva == 0 || debugSize < 28 || (ulong)debugRva + debugSize > imgSize)
                return false;

            int entryCount = (int)(debugSize / 28);
            for (int i = 0; i < entryCount; i++)
            {
                byte* dir = p + debugRva + ((ulong)i * 28);
                uint type = *(uint*)(dir + 12);
                if (type != DebugTypeCodeView)
                    continue;

                uint dataSize = *(uint*)(dir + 16);
                uint addrOfRawData = *(uint*)(dir + 20);
                if (addrOfRawData == 0 || dataSize < 24 || (ulong)addrOfRawData + dataSize > imgSize)
                    continue;

                byte* cv = p + addrOfRawData;
                if (*(uint*)cv != RsdsSignature)
                    continue;

                // GUID (16 bytes mixed-endian) + Age (uint32)
                uint d1 = *(uint*)(cv + 4);
                ushort d2 = *(ushort*)(cv + 8);
                ushort d3 = *(ushort*)(cv + 10);
                uint age = *(uint*)(cv + 20);

                var sb = new StringBuilder(40);
                sb.Append(d1.ToString("X8"));
                sb.Append(d2.ToString("X4"));
                sb.Append(d3.ToString("X4"));
                for (int b = 12; b < 20; b++)
                    sb.Append(cv[b].ToString("X2"));
                sb.Append(age.ToString("X"));

                pdbId = sb.ToString();
                return true;
            }
        }
        catch
        {
            pdbId = null;
            return false;
        }

        return false;
    }
}
