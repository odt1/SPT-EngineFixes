using System;
using System.IO;
using System.Text;

namespace EngineFixes.Preloader;

internal readonly struct EarlyPatchConfig
{
    public readonly bool EnableNativePatches;
    public readonly bool FastMonoTypeHash;
    public readonly bool FastMonoWriteBarriers;

    public EarlyPatchConfig(bool enableNativePatches, bool fastMonoTypeHash, bool fastMonoWriteBarriers)
    {
        EnableNativePatches = enableNativePatches;
        FastMonoTypeHash = fastMonoTypeHash;
        FastMonoWriteBarriers = fastMonoWriteBarriers;
    }

    public bool AnyEnabled => EnableNativePatches && (FastMonoTypeHash || FastMonoWriteBarriers);
    public bool WantMonoTypeHash => EnableNativePatches && FastMonoTypeHash;
    public bool WantGcDirtyFastPath => EnableNativePatches && FastMonoWriteBarriers;
}

/// <summary>
/// Pure read-only parser for BepInEx's <c>com.odt.enginefixes.cfg</c> so the early preloader
/// honors the user's Section 1 toggles before Chainloader runs. Missing files or missing keys
/// default to ON, matching <c>Settings.cs</c>.
/// </summary>
internal static class PreloaderConfig
{
    internal const string SectionNative = "1. Engine Core Optimizations";
    internal const string KeyEnableNativePatches = "Enable core engine speedups";
    internal const string KeyFastMonoTypeHash = "Speed up script reflection type lookup";
    internal const string KeyFastMonoWriteBarriers = "Speed up script memory tracking";

    public static EarlyPatchConfig LoadFromFile(string cfgPath)
    {
        if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath))
            return new EarlyPatchConfig(enableNativePatches: true, fastMonoTypeHash: true, fastMonoWriteBarriers: true);

        try
        {
            string text = File.ReadAllText(cfgPath, Encoding.UTF8);
            return Parse(text);
        }
        catch
        {
            // An existing config file could not be read (e.g. lock/permission); fail closed so early
            // patches do not silently override a user who tried to disable them.
            return new EarlyPatchConfig(enableNativePatches: false, fastMonoTypeHash: false, fastMonoWriteBarriers: false);
        }
    }

    public static EarlyPatchConfig Parse(string? text)
    {
        bool enableNative = true;
        bool fastTypeHash = true;
        bool fastWriteBarriers = true;

        if (string.IsNullOrEmpty(text))
            return new EarlyPatchConfig(enableNative, fastTypeHash, fastWriteBarriers);

        // Strip leading UTF-8 BOM if present.
        int start = text![0] == '\uFEFF' ? 1 : 0;
        bool inNativeSection = false;

        int i = start;
        int len = text.Length;
        while (i < len)
        {
            int lineEnd = text.IndexOf('\n', i);
            if (lineEnd < 0)
                lineEnd = len;

            int trimEnd = lineEnd;
            if (trimEnd > i && text[trimEnd - 1] == '\r')
                trimEnd--;

            string line = text.Substring(i, trimEnd - i).Trim();
            i = lineEnd + 1;

            if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                continue;

            if (line[0] == '[' && line[line.Length - 1] == ']')
            {
                string section = line.Substring(1, line.Length - 2).Trim();
                inNativeSection = string.Equals(section, SectionNative, StringComparison.Ordinal);
                continue;
            }

            if (!inNativeSection)
                continue;

            int eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            string key = line.Substring(0, eq).Trim();
            string val = line.Substring(eq + 1).Trim();

            if (!TryParseBool(val, out bool parsed))
                continue;

            if (string.Equals(key, KeyEnableNativePatches, StringComparison.Ordinal))
                enableNative = parsed;
            else if (string.Equals(key, KeyFastMonoTypeHash, StringComparison.Ordinal))
                fastTypeHash = parsed;
            else if (string.Equals(key, KeyFastMonoWriteBarriers, StringComparison.Ordinal))
                fastWriteBarriers = parsed;
        }

        return new EarlyPatchConfig(enableNative, fastTypeHash, fastWriteBarriers);
    }

    private static bool TryParseBool(string value, out bool result)
    {
        if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase))
        {
            result = true;
            return true;
        }
        if (string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
        {
            result = false;
            return true;
        }
        result = false;
        return false;
    }
}
