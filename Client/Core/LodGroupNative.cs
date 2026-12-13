using System;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace EngineFixes.Core;

/// <summary>
/// Clean-room direct accessor for Unity 2022.3.43f1's native LODGroupManager forced-LOD mask table.
///
/// Struct layout verified directly in UnityPlayer.dll (RSDS BD9605D7A8BC4F21AF766D4707334ADC1)
/// via UnityPlayer!LODGroup_CUSTOM_ForceLOD (RVA 0x0CC620), LODGroupManager::CalculateLODMasks (RVA 0x4FC670),
/// LODGroupManager::CalculateLODDataArray (RVA 0x4FCCD0), and LODGroupManager::RemoveLODGroup (RVA 0x4FD550):
///   - Global singleton pointer: *(IntPtr*)(UnityPlayer + 0x1CF96A0) -> LODGroupManager*
///   - [LODGroupManager + 0x08] : LODGroupDesc* data array
///   - [LODGroupManager + 0x18] : ulong count (number of allocated slots; slot 0 is sentinel)
///   - [LODGroupManager + 0x38] : LODMaskCacheEntry** per-camera mask cache pointer vector
///   - [LODGroupManager + 0x48] : ulong per-camera mask cache count
///   - [LODMaskCacheEntry + 0x10]: byte* persistent masks[] buffer
///   - [LODMaskCacheEntry + 0x20]: ulong persistent masks[] length
///   - sizeof(LODGroupDesc)     : 0x68 bytes
///   - [LODGroupDesc + 0x14]    : uint32 lodCount
///   - [LODGroupDesc + 0x58]    : LODGroup* owning native object backpointer
///   - [LODGroupDesc + 0x60]    : byte forcedLODMask (0 = normal, 1&lt;&lt;level = forced level, 0x80 = culled when lodCount &lt; 7)
///   - [LODGroup* + 0x70]       : uint32 m_LODGroupIndex (0 = unregistered/destroyed; updated live by RemoveLODGroup swap-remove)
///
/// Safety invariants:
///   - Zero-alloc m_CachedPtr AccessTools.FieldRef (never boxes IntPtr).
///   - Validates GetNativePtr(group) == expectedNative BEFORE dereferencing native slot memory (ABA safety),
///     then resolves liveSlot dynamically from [expectedNative + 0x70] and verifies backpointer [desc + 0x58] == expectedNative
///     so LODGroupManager::RemoveLODGroup swap-removes never strand forced groups.
///   - Tracks force-culled slots in a dedicated out-of-band bitset (shared via a permanent 16-byte BitsetControl
///     block with UnityLodLoopV2Patch) so UnityLodLoopV2Patch skips ONLY slots where masks[i] == 0x80 AND our
///     forced bit is set, eliminating collisions with vanilla lodCount == 8 (LOD7) and lodCount == 7 animated crossfades.
///   - UnityLodLoopV2Patch also hooks LODGroupManager::RemoveLODGroup (RVA 0x4FD7A0) to mirror swap-removes in
///     the shared bitset so despawning/disabling any LODGroup never leaks or shifts forced bits across slots.
///   - Unforce() clears our bitset bit AND clears 0x80 in every per-camera masks[liveSlot] cache entry so
///     UnityLodLoopV2Patch's 255-frame fast skip immediately recalculates the unforced group on the very next frame.
///   - Never writes or claims 0x80 when lodCount &gt;= 7 or when externally forced (*maskPtr != 0).
/// </summary>
internal static class LodGroupNative
{
    private const int GlobalManagerRva = 0x1CF96A0;
    private const int ManagerDataOffset = 0x08;
    private const int ManagerCountOffset = 0x18;
    private const int ManagerCachesDataOffset = 0x38;
    private const int ManagerCachesCountOffset = 0x48;
    private const int CacheMasksDataOffset = 0x10;
    private const int CacheMasksCountOffset = 0x20;
    private const int DescStride = 0x68;
    private const int DescLodCountOffset = 0x14;
    private const int DescOwnerPtrOffset = 0x58;
    private const int DescForcedMaskOffset = 0x60;
    private const int NativeGroupIndexOffset = 0x70;
    private const byte ForcedCullMask = 0x80;

    // Permanent 16-byte BitsetControl block layout shared with UnityLodLoopV2Patch:
    //   [+0x00] uint32 passCounter (atomically incremented via lock xadd by lodloop.c / lod_loop_v3.s)
    //   [+0x04] uint32 bitCapacity (number of slot bits covered by bitsPtr; always multiple of 256; 0 = inactive)
    //   [+0x08] IntPtr bitsPtr     (page-aligned RW bitset buffer; never VirtualFree'd on growth)
    private const int InitialBitCapacity = 262144; // 32,768 bytes
    private const int MaxBitCapacity = 16 * 1024 * 1024; // 2 MB cap (multiple of 256)
    private const int BitsetControlCapacityOffset = 0x04;
    private const int BitsetControlBitsPtrOffset = 0x08;

    private static readonly object BitsetSync = new();
    private static IntPtr _bitsetControlPtr;
    private static IntPtr _bitsPtr;
    private static int _bitCapacity;

    private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>? _cachedPtrRef;
    private static IntPtr _managerGlobalSlot;
    private static bool _ready;

    public static bool IsReady => _ready;

    /// <summary>
    /// Ensures the permanent 16-byte BitsetControl block and initial 32 KB zeroed forced-cull bitset
    /// buffer are allocated (never VirtualFree'd so concurrent native readers can never UAF).
    /// </summary>
    internal static unsafe IntPtr EnsureBitsetControl(IntPtr nearAddress)
    {
        lock (BitsetSync)
        {
            if (_bitsetControlPtr != IntPtr.Zero)
                return _bitsetControlPtr;

            IntPtr ctrl = NativePatchEngine.AllocateNearData("Unity.LodGroup.BitsetControl", nearAddress, 16);
            if (ctrl == IntPtr.Zero)
                return IntPtr.Zero;

            int byteLen = InitialBitCapacity >> 3;
            IntPtr bits = NativePatchEngine.AllocateNearData("Unity.LodGroup.BitsetData", nearAddress, byteLen);
            byte* ctrlPtr = (byte*)ctrl.ToPointer();
            *(uint*)(ctrlPtr + 0x00) = 0;

            if (bits == IntPtr.Zero)
            {
                *(uint*)(ctrlPtr + BitsetControlCapacityOffset) = 0;
                *(IntPtr*)(ctrlPtr + BitsetControlBitsPtrOffset) = IntPtr.Zero;
                _bitsPtr = IntPtr.Zero;
                _bitCapacity = 0;
                _bitsetControlPtr = ctrl;
                return ctrl;
            }

            *(IntPtr*)(ctrlPtr + BitsetControlBitsPtrOffset) = bits;
            Thread.MemoryBarrier();
            *(uint*)(ctrlPtr + BitsetControlCapacityOffset) = (uint)InitialBitCapacity;

            _bitsPtr = bits;
            _bitCapacity = InitialBitCapacity;
            _bitsetControlPtr = ctrl;
            return ctrl;
        }
    }

    public static void Init(ManualLogSource log)
    {
        _ready = false;
        _managerGlobalSlot = IntPtr.Zero;

        if (!BuildVerifier.UnityPlayerMatched || BuildVerifier.UnityPlayerBase == IntPtr.Zero)
            return;

        try
        {
            _cachedPtrRef = AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");
        }
        catch (Exception ex)
        {
            log.LogWarning($"[LodGroupNative] Failed to bind UnityEngine.Object.m_CachedPtr: {ex.Message}; static LOD culling disabled.");
            return;
        }

        _managerGlobalSlot = IntPtr.Add(BuildVerifier.UnityPlayerBase, GlobalManagerRva);
        _ready = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static IntPtr GetNativePtr(LODGroup? group)
    {
        if (!_ready || group is null || _cachedPtrRef == null)
            return IntPtr.Zero;
        return _cachedPtrRef(group);
    }

    /// <summary>
    /// Reads a LODGroup's current slot index and validates it is registered, backpointer-consistent,
    /// and safe to force-cull (1 &lt;= lodCount &lt; 7). Returns 0 if invalid or unsuitable.
    /// </summary>
    public static unsafe int TryGetCullableSlot(LODGroup group, out IntPtr nativePtr)
    {
        nativePtr = IntPtr.Zero;
        if (!_ready || group is null)
            return 0;

        nativePtr = GetNativePtr(group);
        if (nativePtr == IntPtr.Zero)
            return 0;

        byte* desc = ResolveDescPtr(nativePtr, out byte* _, out int slotIndex);
        if (desc == null)
            return 0;

        uint lodCount = *(uint*)(desc + DescLodCountOffset);
        if (lodCount == 0 || lodCount >= 7)
            return 0;

        return slotIndex;
    }

    /// <summary>
    /// Forces a static LODGroup to culled (0x80) only if its current mask is 0 (not externally forced)
    /// and its native pointer still matches <paramref name="expectedNative"/>.
    /// Dynamically follows RemoveLODGroup swap-removes via liveSlot + backpointer verification.
    /// </summary>
    public static unsafe bool TryForceCull(LODGroup? group, IntPtr expectedNative, int ignoredHintSlot)
    {
        if (!_ready || group is null || expectedNative == IntPtr.Zero || ignoredHintSlot <= 0)
            return false;

        // ABA check BEFORE reading native memory
        if (GetNativePtr(group) != expectedNative)
            return false;

        byte* desc = ResolveDescPtr(expectedNative, out _, out int liveSlot);
        if (desc == null)
            return false;

        uint lodCount = *(uint*)(desc + DescLodCountOffset);
        if (lodCount == 0 || lodCount >= 7)
            return false;

        byte* maskPtr = desc + DescForcedMaskOffset;
        // Strict ownership: never hijack a group already forced (even to 0x80) by another system
        if (*maskPtr != 0)
            return false;

        *maskPtr = ForcedCullMask;
        SetForcedBit(liveSlot);
        return true;
    }

    /// <summary>
    /// Clears our 0x80 cull mask back to 0 (normal LOD selection), clears the out-of-band forced bit,
    /// AND clears 0x80 from all Unity per-camera persistent LOD masks[] caches so UnityLodLoopV2Patch
    /// un-skips immediately next frame.
    /// </summary>
    public static unsafe void Unforce(LODGroup? group, IntPtr expectedNative, int ignoredHintSlot)
    {
        if (!_ready || group is null || expectedNative == IntPtr.Zero || ignoredHintSlot <= 0)
            return;

        // ABA check BEFORE reading native memory
        if (GetNativePtr(group) != expectedNative)
            return;

        byte* desc = ResolveDescPtr(expectedNative, out byte* mgr, out int liveSlot);
        if (desc == null || mgr == null)
            return;

        byte* maskPtr = desc + DescForcedMaskOffset;
        if (*maskPtr == ForcedCullMask)
            *maskPtr = 0;

        ClearForcedBit(liveSlot);
        ClearPerCameraMaskCaches(mgr, (ulong)(uint)liveSlot);
    }

    /// <summary>
    /// Returns true if the group is currently forced to 0x80, checking native pointer identity FIRST.
    /// </summary>
    public static unsafe bool IsForcedCulled(LODGroup? group, IntPtr expectedNative, int ignoredHintSlot)
    {
        if (!_ready || group is null || expectedNative == IntPtr.Zero || ignoredHintSlot <= 0)
            return false;

        if (GetNativePtr(group) != expectedNative)
            return false;

        byte* desc = ResolveDescPtr(expectedNative, out _, out _);
        if (desc == null)
            return false;

        uint lodCount = *(uint*)(desc + DescLodCountOffset);
        if (lodCount == 0 || lodCount >= 7)
            return false;

        return *(desc + DescForcedMaskOffset) == ForcedCullMask;
    }

    /// <summary>
    /// Live check used by ShadowCasterCuller when inspecting active LODGroups.
    /// Validates live native pointer, backpointer, and lodCount &lt; 7.
    /// </summary>
    public static unsafe bool IsLiveGroupForcedCulled(LODGroup? group)
    {
        if (!_ready || group is null)
            return false;

        IntPtr native = GetNativePtr(group);
        if (native == IntPtr.Zero)
            return false;

        byte* desc = ResolveDescPtr(native, out _, out _);
        if (desc == null)
            return false;

        uint lodCount = *(uint*)(desc + DescLodCountOffset);
        if (lodCount == 0 || lodCount >= 7)
            return false;

        return *(desc + DescForcedMaskOffset) == ForcedCullMask;
    }

    /// <summary>
    /// If <paramref name="group"/> still maps to <paramref name="expectedNative"/> and is force-culled (0x80)
    /// with lodCount &lt; 7, sets its current live slot bit in the out-of-band bitset. Used by
    /// StaticLodCuller.ResyncForcedBits() when UnityLodLoopV2Patch activates mid-raid.
    /// </summary>
    internal static unsafe void TryMarkForcedBitIfCulled(LODGroup? group, IntPtr expectedNative)
    {
        if (!_ready || group is null || expectedNative == IntPtr.Zero)
            return;

        if (GetNativePtr(group) != expectedNative)
            return;

        byte* desc = ResolveDescPtr(expectedNative, out _, out int liveSlot);
        if (desc == null)
            return;

        uint lodCount = *(uint*)(desc + DescLodCountOffset);
        if (lodCount == 0 || lodCount >= 7)
            return;

        if (*(desc + DescForcedMaskOffset) == ForcedCullMask)
            SetForcedBit(liveSlot);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ClearPerCameraMaskCaches(byte* mgr, ulong slot)
    {
        ulong cacheCount = *(ulong*)(mgr + ManagerCachesCountOffset);
        if (cacheCount == 0 || cacheCount > 4096)
            return;

        byte** caches = *(byte***)(mgr + ManagerCachesDataOffset);
        if (caches == null)
            return;

        for (ulong i = 0; i < cacheCount; i++)
        {
            byte* entry = caches[i];
            if (entry == null)
                continue;

            ulong masksLen = *(ulong*)(entry + CacheMasksCountOffset);
            if (slot >= masksLen)
                continue;

            byte* masks = *(byte**)(entry + CacheMasksDataOffset);
            if (masks != null && masks[slot] == ForcedCullMask)
                masks[slot] = 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe byte* ResolveDescPtr(IntPtr nativeGroupPtr, out byte* mgr, out int slotIndex)
    {
        mgr = null;
        slotIndex = 0;
        if (_managerGlobalSlot == IntPtr.Zero || nativeGroupPtr == IntPtr.Zero)
            return null;

        uint idx = *(uint*)((byte*)nativeGroupPtr.ToPointer() + NativeGroupIndexOffset);
        if (idx == 0)
            return null;

        mgr = *(byte**)_managerGlobalSlot.ToPointer();
        if (mgr == null)
            return null;

        ulong count = *(ulong*)(mgr + ManagerCountOffset);
        if (idx >= count)
            return null;

        byte* data = *(byte**)(mgr + ManagerDataOffset);
        if (data == null)
            return null;

        byte* desc = data + ((long)idx * DescStride);

        // Verify native backpointer [LODGroupDesc + 0x58] == owning LODGroup* (confirmed in RemoveLODGroup)
        if (*(IntPtr*)(desc + DescOwnerPtrOffset) != nativeGroupPtr)
            return null;

        slotIndex = (int)idx;
        return desc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void SetForcedBit(int liveSlot)
    {
        if (liveSlot <= 0)
            return;
        if ((liveSlot >= _bitCapacity || _bitsPtr == IntPtr.Zero) && !EnsureBitCapacity(liveSlot))
            return;

        byte* bits = (byte*)_bitsPtr.ToPointer();
        if (bits != null)
            bits[liveSlot >> 3] |= (byte)(1 << (liveSlot & 7));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ClearForcedBit(int liveSlot)
    {
        if (liveSlot <= 0 || liveSlot >= _bitCapacity || _bitsPtr == IntPtr.Zero)
            return;

        byte* bits = (byte*)_bitsPtr.ToPointer();
        if (bits != null)
            bits[liveSlot >> 3] &= (byte)~(1 << (liveSlot & 7));
    }

    private static unsafe bool EnsureBitCapacity(int liveSlot)
    {
        lock (BitsetSync)
        {
            if (liveSlot < 0 || liveSlot >= MaxBitCapacity)
                return false;

            if (_bitsetControlPtr == IntPtr.Zero)
            {
                IntPtr nearAddr = _managerGlobalSlot != IntPtr.Zero ? _managerGlobalSlot : BuildVerifier.UnityPlayerBase;
                if (EnsureBitsetControl(nearAddr) == IntPtr.Zero)
                    return false;
            }

            if (liveSlot < _bitCapacity && _bitsPtr != IntPtr.Zero)
                return true;

            int newCap = _bitCapacity > 0 ? _bitCapacity : InitialBitCapacity;
            while (newCap <= liveSlot)
            {
                if (newCap > MaxBitCapacity / 2)
                    return false;
                newCap <<= 1;
            }

            int newByteLen = newCap >> 3;
            IntPtr newBuf = NativePatchEngine.AllocateNearData("Unity.LodGroup.BitsetData", _bitsetControlPtr, newByteLen);
            if (newBuf == IntPtr.Zero)
                return false;

            if (_bitsPtr != IntPtr.Zero && _bitCapacity > 0)
            {
                Buffer.MemoryCopy(_bitsPtr.ToPointer(), newBuf.ToPointer(), newByteLen, _bitCapacity >> 3);
            }

            // Publish wait-free for native readers (old buffer is never VirtualFree'd).
            byte* ctrlPtr = (byte*)_bitsetControlPtr.ToPointer();
            *(uint*)(ctrlPtr + BitsetControlCapacityOffset) = 0;
            Thread.MemoryBarrier();
            *(IntPtr*)(ctrlPtr + BitsetControlBitsPtrOffset) = newBuf;
            Thread.MemoryBarrier();
            *(uint*)(ctrlPtr + BitsetControlCapacityOffset) = (uint)newCap;

            _bitsPtr = newBuf;
            _bitCapacity = newCap;
            return true;
        }
    }

    /// <summary>
    /// Zeroes all bits in the out-of-band forced-cull bitset (safe if unallocated).
    /// </summary>
    public static unsafe void ClearAllForcedBits()
    {
        lock (BitsetSync)
        {
            if (_bitsPtr == IntPtr.Zero || _bitCapacity <= 0)
                return;

            int qwords = (_bitCapacity >> 3) >> 3;
            ulong* p = (ulong*)_bitsPtr.ToPointer();
            for (int i = 0; i < qwords; i++)
                p[i] = 0;
        }
    }

    public static void Reset()
    {
        ClearAllForcedBits();
    }
}
