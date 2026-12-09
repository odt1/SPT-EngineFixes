using System;
using System.Runtime.InteropServices;

namespace EngineFixes.Core.JitPrewarm;

/// <summary>
/// Blittable 16-byte record drained from <c>EngineFixesNative.dll</c>'s Mono JIT profiler queue.
/// Layout must match <c>EfJitRecord</c> in <c>Native/jitprof.c</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct JitRecord
{
    internal const uint FlagMainThread = 1u << 0;
    internal const uint FlagInRaid = 1u << 1;
    internal const uint Tier0Mask = FlagMainThread | FlagInRaid;

    internal IntPtr Method;
    internal uint Flags;
    internal uint Reserved;

    /// <summary>Tier 0 = compiled on the main thread during a raid; Tier 1 = everything else.</summary>
    internal readonly int Tier => (Flags & Tier0Mask) == Tier0Mask ? 0 : 1;
}
