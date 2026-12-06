using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Logging;

namespace EngineFixes.Core;

/// <summary>
/// Manages executable code caves, byte-verified stop-the-world native code patches, and
/// a public cave address registry discovered via reflection by ODT-Telemetry's JitResolver.
/// Every native write/restore strictly uses NativeBridge.PatchBytesSafe.
/// </summary>
public static class NativePatchEngine
{
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const uint PageExecuteRead = 0x20;
    private const uint PageExecuteReadWrite = 0x40;
    private const long AllocationGranularity = 0x10000; // 64 KB Windows allocation granularity

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(IntPtr lpAddress, UIntPtr dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushInstructionCache(IntPtr hProcess, IntPtr lpBaseAddress, UIntPtr dwSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private readonly struct CaveBlock
    {
        public readonly string Name;
        public readonly IntPtr Address;
        public readonly int Size;
        public readonly bool Executable;

        public CaveBlock(string name, IntPtr address, int size, bool executable)
        {
            Name = name;
            Address = address;
            Size = size;
            Executable = executable;
        }
    }

    private static readonly object Sync = new();
    private static readonly List<CaveBlock> AllocatedCaves = new();
    private static ManualLogSource? _log;

    internal static void Init(ManualLogSource log)
    {
        _log = log;
    }

    /// <summary>
    /// Discovered by ODT-Telemetry's JitResolver to symbolize ETW stack frames inside EngineFixes caves.
    /// </summary>
    public static IReadOnlyList<(string Name, ulong Start, ulong End)> GetActiveCaves()
    {
        lock (Sync)
        {
            var result = new List<(string, ulong, ulong)>(AllocatedCaves.Count);
            for (int i = 0; i < AllocatedCaves.Count; i++)
            {
                CaveBlock c = AllocatedCaves[i];
                if (!c.Executable || c.Address == IntPtr.Zero || c.Size <= 0)
                    continue;
                ulong start = unchecked((ulong)c.Address.ToInt64());
                result.Add((c.Name, start, start + (ulong)c.Size));
            }
            return result;
        }
    }

    /// <summary>
    /// Allocates an executable code cave within +/- 1.9 GB of <paramref name="nearAddress"/> so
    /// 5-byte rel32 jumps reach it directly. Writes <paramref name="code"/> and switches to RX.
    /// </summary>
    internal static IntPtr AllocateNearCave(string name, IntPtr nearAddress, byte[] code, bool keepWritable = false)
    {
        if (code == null || code.Length == 0)
            return IntPtr.Zero;

        int allocSize = Math.Max(4096, (code.Length + 4095) & ~4095);
        IntPtr mem = AllocNear(nearAddress, (UIntPtr)allocSize, PageReadWrite);
        if (mem == IntPtr.Zero)
        {
            _log?.LogError($"[NativePatchEngine] Failed to allocate near cave '{name}' ({allocSize} B near 0x{nearAddress.ToInt64():X}).");
            return IntPtr.Zero;
        }

        Marshal.Copy(code, 0, mem, code.Length);
        uint targetProtect = keepWritable ? PageExecuteReadWrite : PageExecuteRead;
        if (!VirtualProtect(mem, (UIntPtr)allocSize, targetProtect, out _))
        {
            int err = Marshal.GetLastWin32Error();
            _log?.LogError($"[NativePatchEngine] VirtualProtect(0x{targetProtect:X}) failed for cave '{name}' at 0x{mem.ToInt64():X} (Win32 error {err}).");
            VirtualFree(mem, UIntPtr.Zero, MemRelease);
            return IntPtr.Zero;
        }
        FlushInstructionCache(GetCurrentProcess(), mem, (UIntPtr)code.Length);

        lock (Sync)
        {
            AllocatedCaves.Add(new CaveBlock(name, mem, code.Length, executable: true));
        }

        return mem;
    }

    /// <summary>
    /// Allocates a small RW data page (for example, the shared QPC spin-budget cell).
    /// </summary>
    internal static IntPtr AllocateNearData(string name, IntPtr nearAddress, int size = 4096)
    {
        int allocSize = Math.Max(4096, (size + 4095) & ~4095);
        IntPtr mem = AllocNear(nearAddress, (UIntPtr)allocSize, PageReadWrite);
        if (mem == IntPtr.Zero)
            mem = VirtualAlloc(IntPtr.Zero, (UIntPtr)allocSize, MemCommit | MemReserve, PageReadWrite);
        if (mem == IntPtr.Zero)
            return IntPtr.Zero;

        lock (Sync)
        {
            AllocatedCaves.Add(new CaveBlock(name, mem, allocSize, executable: false));
        }
        return mem;
    }

    private static IntPtr AllocNear(IntPtr nearAddress, UIntPtr size, uint protect)
    {
        if (nearAddress == IntPtr.Zero)
            return VirtualAlloc(IntPtr.Zero, size, MemCommit | MemReserve, protect);

        long center = nearAddress.ToInt64() & ~(AllocationGranularity - 1);
        const long maxDelta = 0x70000000L; // 1.75 GB safe margin within +/- 2 GB rel32

        for (long delta = AllocationGranularity; delta < maxDelta; delta += 0x100000L) // 1 MB stride
        {
            long hi = center + delta;
            if (hi > 0)
            {
                IntPtr p = VirtualAlloc(new IntPtr(hi), size, MemCommit | MemReserve, protect);
                if (p != IntPtr.Zero)
                    return p;
            }

            long lo = center - delta;
            if (lo > 0x10000)
            {
                IntPtr p = VirtualAlloc(new IntPtr(lo), size, MemCommit | MemReserve, protect);
                if (p != IntPtr.Zero)
                    return p;
            }
        }

        // Dense fallback (64 KB stride near center)
        for (long delta = AllocationGranularity; delta < 0x10000000L; delta += AllocationGranularity)
        {
            long hi = center + delta;
            if (hi > 0)
            {
                IntPtr p = VirtualAlloc(new IntPtr(hi), size, MemCommit | MemReserve, protect);
                if (p != IntPtr.Zero)
                    return p;
            }
            long lo = center - delta;
            if (lo > 0x10000)
            {
                IntPtr p = VirtualAlloc(new IntPtr(lo), size, MemCommit | MemReserve, protect);
                if (p != IntPtr.Zero)
                    return p;
            }
        }

        return IntPtr.Zero;
    }

    internal static unsafe bool VerifyBytes(IntPtr address, byte[] expected)
    {
        if (address == IntPtr.Zero || expected == null || expected.Length == 0)
            return false;

        byte* p = (byte*)address.ToPointer();
        for (int i = 0; i < expected.Length; i++)
        {
            if (p[i] != expected[i])
                return false;
        }
        return true;
    }

    internal static byte[] MakeRel32Jump(IntPtr fromAddress, IntPtr toAddress, int totalLen)
    {
        if (totalLen < 5)
            throw new ArgumentOutOfRangeException(nameof(totalLen));

        long rel = toAddress.ToInt64() - (fromAddress.ToInt64() + 5);
        if (rel < int.MinValue || rel > int.MaxValue)
            throw new InvalidOperationException($"Jump target 0x{toAddress.ToInt64():X} out of rel32 range from 0x{fromAddress.ToInt64():X}");

        byte[] patch = new byte[totalLen];
        patch[0] = 0xE9;
        int rel32 = (int)rel;
        patch[1] = (byte)(rel32 & 0xFF);
        patch[2] = (byte)((rel32 >> 8) & 0xFF);
        patch[3] = (byte)((rel32 >> 16) & 0xFF);
        patch[4] = (byte)((rel32 >> 24) & 0xFF);
        for (int i = 5; i < totalLen; i++)
            patch[i] = 0x90;
        return patch;
    }

    internal static byte[] MakeRel32Call(IntPtr fromAddress, IntPtr toAddress, int totalLen)
    {
        if (totalLen < 5)
            throw new ArgumentOutOfRangeException(nameof(totalLen));

        long rel = toAddress.ToInt64() - (fromAddress.ToInt64() + 5);
        if (rel < int.MinValue || rel > int.MaxValue)
            throw new InvalidOperationException($"Call target 0x{toAddress.ToInt64():X} out of rel32 range from 0x{fromAddress.ToInt64():X}");

        byte[] patch = new byte[totalLen];
        patch[0] = 0xE8;
        int rel32 = (int)rel;
        patch[1] = (byte)(rel32 & 0xFF);
        patch[2] = (byte)((rel32 >> 8) & 0xFF);
        patch[3] = (byte)((rel32 >> 16) & 0xFF);
        patch[4] = (byte)((rel32 >> 24) & 0xFF);
        for (int i = 5; i < totalLen; i++)
            patch[i] = 0x90;
        return patch;
    }

    internal static void WriteUInt64(byte[] buffer, int offset, ulong value)
    {
        for (int i = 0; i < 8; i++)
            buffer[offset + i] = (byte)((value >> (i * 8)) & 0xFF);
    }

    internal static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset + 0] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    internal static void WriteRel32(byte[] buffer, int dispOffset, IntPtr caveBase, int nextInstOffset, IntPtr targetAddress)
    {
        long rel = targetAddress.ToInt64() - (caveBase.ToInt64() + nextInstOffset);
        if (rel < int.MinValue || rel > int.MaxValue)
            throw new InvalidOperationException($"Rel32 overflow in cave: target=0x{targetAddress.ToInt64():X}, next=0x{caveBase.ToInt64() + nextInstOffset:X}");
        WriteInt32(buffer, dispOffset, (int)rel);
    }

    internal sealed class BytePatch
    {
        private readonly object _sync = new();
        private volatile bool _applied;

        public string Name { get; }
        public IntPtr Address { get; }
        public byte[] Original { get; }
        public byte[] Patched { get; }
        public bool Applied => _applied;

        public BytePatch(string name, IntPtr address, byte[] original, byte[] patched)
        {
            if (original.Length != patched.Length)
                throw new ArgumentException($"Length mismatch for patch '{name}': orig={original.Length}, patched={patched.Length}");
            Name = name;
            Address = address;
            Original = original;
            Patched = patched;
        }

        public bool SetEnabled(bool enable, ManualLogSource? log = null)
        {
            if (!RuntimeGate.IsMainThread)
            {
                log?.LogError($"[NativePatchEngine] SetEnabled('{Name}', {enable}) refused off main thread.");
                return false;
            }

            lock (_sync)
            {
                if (enable == _applied)
                    return true;

                if (enable)
                {
                    if (!VerifyBytes(Address, Original))
                    {
                        log?.LogWarning($"[NativePatchEngine] Byte mismatch before applying '{Name}' at 0x{Address.ToInt64():X}; skipping.");
                        return false;
                    }
                    if (!NativeBridge.PatchBytesSafe(Address, Patched))
                    {
                        log?.LogError($"[NativePatchEngine] PatchBytesSafe failed applying '{Name}' at 0x{Address.ToInt64():X}.");
                        return false;
                    }
                    _applied = true;
                    return true;
                }
                else
                {
                    if (!VerifyBytes(Address, Patched))
                    {
                        log?.LogWarning($"[NativePatchEngine] Byte mismatch before restoring '{Name}' at 0x{Address.ToInt64():X}; leaving untouched.");
                        _applied = false;
                        return false;
                    }
                    if (!NativeBridge.PatchBytesSafe(Address, Original))
                    {
                        log?.LogError($"[NativePatchEngine] PatchBytesSafe failed restoring '{Name}' at 0x{Address.ToInt64():X}.");
                        return false;
                    }
                    _applied = false;
                    return true;
                }
            }
        }
    }

    /// <summary>
    /// Clears cave metadata on Plugin.OnDestroy() without calling VirtualFree(MEM_RELEASE).
    /// Multi-threaded Unity job workers / Mono threads may still have stack return addresses
    /// inside an allocated cave (e.g. inside QueryPerformanceCounter called from ujob_wait_for);
    /// leaving the ~64 KB of pages mapped until OS process exit guarantees zero shutdown UAFs.
    /// </summary>
    internal static void ClearCaveRegistry()
    {
        lock (Sync)
        {
            AllocatedCaves.Clear();
        }
    }
}
