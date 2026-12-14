using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.Security;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Animations;
using EFT.HandBook;
using EFT.Hideout;
using EFT.InventoryLogic;
using EFT.Quests;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Mono.Cecil;
using MonoMod.Cil;
using UnityEngine;
using UnityEngine.Rendering;
using CecilInstruction = Mono.Cecil.Cil.Instruction;
using CecilOpCodes = Mono.Cecil.Cil.OpCodes;

namespace EngineFixes.Systems;

// Zero-allocation hot-path fixes for core Mono/Unity/EFT per-frame allocation churn:
//
// 1. ReuseTlsBuffers (Mono.Net.Security.BufferOffsetSize2.Reset):
//    Reuses the existing byte[] buffer when Buffer.Length == InitialSize instead of allocating a
//    new 16 KB byte[] on every TLS read/write cycle (oversized MakeRoom buffers still fall back to
//    vanilla allocation so they shrink back to InitialSize). Uses a compiled DynamicMethod (zero
//    reflection boxing) because BufferOffsetSize2 is internal to System.dll.
//
// 2. ReuseEmptyGuiLayout (UnityEngine.GUILayoutUtility.Begin):
//    When Event.current.type == EventType.Layout and the cached topLevel/windows GUILayoutGroups
//    are untouched empty standard groups (entries.Count == 0), resets every mutable field back to
//    exact new GUILayoutGroup() defaults in place via a compiled DynamicMethod instead of
//    allocating 2 GUILayoutGroups + 2 List<GUILayoutEntry>s on every empty OnGUI pass.
//
// 3. CacheCloudCommandBuffer (CommandBufferManager.UpdateOnRenderObject):
//    Vanilla unconditionally removes the camera from Cameras/SSAAs every frame just to call
//    Camera.GetCommandBuffers() (allocating CommandBuffer[]) and GetComponent<SSAA>() and re-add
//    the exact same CommandBuffer. Reuses the cached buffer with disposal validation (m_Ptr != 0),
//    (pixelWidth, pixelHeight, qualityLevel) invalidation, periodic camera attachment verification
//    every 60 lookups, and SSAA refresh when missing or destroyed.
//
// 4. TrimVanillaFrameAllocs:
//    a. FastWeaponUnderbarrel (Weapon.GetUnderbarrelWeapon / Weapon.GetLauncherSlot):
//       Replaces Weapon.AllSlots.FirstOrDefault(s => s.ContainedItem is Launcher) with a direct
//       zero-alloc slot walk matching AllSlots's exact traversal order.
//    b. FastStringIsNullOrEmpty (MyExtensions.IsNullOrEmpty<char>):
//       Closed value-type specialization (char gets its own non-gshared Mono native method).
//       Avoids Enumerable.Any<char>() allocating a CharEnumerator on every call site.
//    c. ImprovementController.Update(float): lazily allocates the completion Dictionary only when
//       at least one improvement actually finished, and iterates the concrete Dictionary struct
//       enumerator instead of calling .Any().
//    d. AmbientLight.DrawStencilShadow (both overloads): precomputes marker + "_unit", early-outs
//       on empty stencil sets, uses concrete HashSet struct enumeration when unsorted, and uses a
//       version-tracked snapshot List<StencilShadow> when sorted.
//    e. GameWorld.PlayerTick / GameWorld.AfterPlayerTick / GameWorld.DoOtherWorldTick:
//       replaces per-frame `new Action<Player>(...)` delegate allocations with cached static
//       readonly Action<Player> delegates.
//
// 5. SkipThirdPersonFovCoroutines (Player.LateUpdate -> ProceduralWeaponAnimation.StartFovCoroutine,
//    skipped on FIKA Headless):
//    Replaces the single StartFovCoroutine call site in Player.LateUpdate (avoiding 15-byte
//    StartFovCoroutine Mono JIT inlining) so 3P bots with unchanged 1.0 ribcage scale skip
//    allocating WaitForEndOfFrame coroutines while keeping 1P and 1P->3P transitions untouched.
//
// 6. OptimizeBotAndQuestAllocs:
//    a. ConditionsConnectorsManagerQuestClientBackend/Game.GetItemsForConditionCount: zero-alloc
//       inventory tree walk matching AllExceptHideoutStashes + all 6 vanilla condition checks
//       (preserving CurrencyUtil.IsCurrencyId verbatim).
//    b. EnemyInfo.HaveNightVision: zero-alloc merged-children NightVisionComponent walk.
//    c. ConditionCounterManager.Test(int, ConditionCheck[]): zero-alloc for 0 or 1 matching
//       counter, snapshotting only when >= 2 counters match (exact re-entrancy parity).
//    d. RollingMedian.get_Avarage: zero-alloc double-accumulated sum matching Enumerable.Sum
//       bit-for-bit.
internal static class FrameAllocOpt
{
    private const int MaxSlotDepth = 16;
    private const int MaxContainerDepth = 64;
    private const int CloudVerifyInterval = 60;

    private delegate bool TryReuseEmptyGuiLayoutFn(
        int instanceId,
        GUIStyle styleNone,
        int stretchW,
        int stretchH,
        int marginL,
        int marginR,
        int marginT,
        int marginB);

    private struct CloudEntryState
    {
        public IntPtr LastCmdPtr;
        public int PixelWidth;
        public int PixelHeight;
        public int QualityLevel;
        public int LookupsSinceVerify;
    }

    private sealed class CloudManagerCache
    {
        public readonly Dictionary<int, CloudEntryState> Entries = new();
    }

    internal static long TlsBuffersReused, GuiLayoutsReused, UnderbarrelLookups, StringIsNullOrEmptyFast;
    internal static long CloudBuffersReused, ImprovementsSkipped, StencilDrawsFast, AnalyticDrawsFast, PlayerTicksFast;
    internal static long ThirdPersonFovCoroutinesSkipped, QuestItemCountsFast, NightVisionChecksFast;
    internal static long ConditionCounterTestsFast, RollingMedianFast;

    private static readonly AccessTools.FieldRef<UnityEngine.Object, IntPtr>? CachedPtrRef = BindCachedPtr();

    private struct Frustum6
    {
        public float Nx0, Ny0, Nz0, D0, Ax0, Ay0, Az0;
        public float Nx1, Ny1, Nz1, D1, Ax1, Ay1, Az1;
        public float Nx2, Ny2, Nz2, D2, Ax2, Ay2, Az2;
        public float Nx3, Ny3, Nz3, D3, Ax3, Ay3, Az3;
        public float Nx4, Ny4, Nz4, D4, Ax4, Ay4, Az4;
        public float Nx5, Ny5, Nz5, D5, Ax5, Ay5, Az5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Frustum6 FromPlanes(Plane[] planes)
        {
            Frustum6 f = default;
            Vector3 n = planes[0].normal;
            f.Nx0 = n.x; f.Ny0 = n.y; f.Nz0 = n.z; f.D0 = planes[0].distance;
            f.Ax0 = Math.Abs(n.x); f.Ay0 = Math.Abs(n.y); f.Az0 = Math.Abs(n.z);

            n = planes[1].normal;
            f.Nx1 = n.x; f.Ny1 = n.y; f.Nz1 = n.z; f.D1 = planes[1].distance;
            f.Ax1 = Math.Abs(n.x); f.Ay1 = Math.Abs(n.y); f.Az1 = Math.Abs(n.z);

            n = planes[2].normal;
            f.Nx2 = n.x; f.Ny2 = n.y; f.Nz2 = n.z; f.D2 = planes[2].distance;
            f.Ax2 = Math.Abs(n.x); f.Ay2 = Math.Abs(n.y); f.Az2 = Math.Abs(n.z);

            n = planes[3].normal;
            f.Nx3 = n.x; f.Ny3 = n.y; f.Nz3 = n.z; f.D3 = planes[3].distance;
            f.Ax3 = Math.Abs(n.x); f.Ay3 = Math.Abs(n.y); f.Az3 = Math.Abs(n.z);

            n = planes[4].normal;
            f.Nx4 = n.x; f.Ny4 = n.y; f.Nz4 = n.z; f.D4 = planes[4].distance;
            f.Ax4 = Math.Abs(n.x); f.Ay4 = Math.Abs(n.y); f.Az4 = Math.Abs(n.z);

            n = planes[5].normal;
            f.Nx5 = n.x; f.Ny5 = n.y; f.Nz5 = n.z; f.D5 = planes[5].distance;
            f.Ax5 = Math.Abs(n.x); f.Ay5 = Math.Abs(n.y); f.Az5 = Math.Abs(n.z);
            return f;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public readonly bool IntersectsAabb(float cx, float cy, float cz, float ex, float ey, float ez)
        {
            if (Nx0 * cx + Ny0 * cy + Nz0 * cz + D0 + (Ax0 * ex + Ay0 * ey + Az0 * ez) < 0f) return false;
            if (Nx1 * cx + Ny1 * cy + Nz1 * cz + D1 + (Ax1 * ex + Ay1 * ey + Az1 * ez) < 0f) return false;
            if (Nx2 * cx + Ny2 * cy + Nz2 * cz + D2 + (Ax2 * ex + Ay2 * ey + Az2 * ez) < 0f) return false;
            if (Nx3 * cx + Ny3 * cy + Nz3 * cz + D3 + (Ax3 * ex + Ay3 * ey + Az3 * ez) < 0f) return false;
            if (Nx4 * cx + Ny4 * cy + Nz4 * cz + D4 + (Ax4 * ex + Ay4 * ey + Az4 * ez) < 0f) return false;
            if (Nx5 * cx + Ny5 * cy + Nz5 * cz + D5 + (Ax5 * ex + Ay5 * ey + Az5 * ez) < 0f) return false;
            return true;
        }
    }

    private struct AnalyticCacheEntry
    {
        public AnalyticSource Source;
        public float Cx, Cy, Cz;
        public float Ex, Ey, Ez;
        public float MaxSqrDist, MinSqrDist, InvSqrDistRange;
        public byte Flags; // bit 0 = DynamicAnalyticSource, bit 1 = HasCulling
    }

    private static volatile bool _initialized;
    private static ManualLogSource? _log;
    private static bool _fovCoroutineMatched;

    // 1. ReuseTlsBuffers
    private static Func<object, bool>? _tryResetTlsBuffer;

    // 2. ReuseEmptyGuiLayout
    private static TryReuseEmptyGuiLayoutFn? _tryReuseGuiLayout;
    private static Type? _guiLayoutGroupType;
    private static GUIStyle? _cachedNoneStyle;
    private static int _noneStretchWidth;
    private static int _noneStretchHeight;
    private static int _noneMarginLeft;
    private static int _noneMarginRight;
    private static int _noneMarginTop;
    private static int _noneMarginBottom;

    // 3. CacheCloudCommandBuffer
    private static AccessTools.FieldRef<CommandBuffer, IntPtr>? _cmdBufPtrRef;
    private static ConditionalWeakTable<CommandBufferManager, CloudManagerCache> _cloudCache = new();

    // 4d. AmbientLight.DrawStencilShadow
    private static HashSet<StencilShadow>? _ambientStencilObjects;
    private static SortedSet<StencilShadow>? _ambientStencilSorted;
    private static AccessTools.FieldRef<SortedSet<StencilShadow>, int>? _sortedSetVersion;
    private static AccessTools.FieldRef<AmbientLight, List<UnityEngine.Object>>? _ambientRemoveList;
    private static AccessTools.FieldRef<AmbientLight, Material?>? _ambientClearStencilMat;
    private static AccessTools.FieldRef<AmbientLight, Material?>? _ambientWriteStencilMat;
    private static AccessTools.FieldRef<Mesh?>? _ambientQuadMesh;
    private static Matrix4x4 _ambientMatrixIdentity = Matrix4x4.identity;
    private static string _stencilShadowsMarker = "StencilShadows";
    private static string _stencilShadowsUnitMarker = "StencilShadows_unit";
    private static int _stencilAmbientColorId;
    private static int _stencilFogAttenuationId;
    private static readonly List<StencilShadow> _stencilSortedSnapshot = new();
    private static int _stencilSortedVersion = -1;

    // 4d-ii. AmbientLight.RuntimeDrawStaticSourcesOptimized
    private static AccessTools.FieldRef<List<AnalyticSource>?>? _ambientStaticSourcesRef;
    private static AccessTools.FieldRef<List<AnalyticSource>, int>? _analyticListVersion;
    private static AccessTools.FieldRef<Mesh?>? _ambientQubeMesh;
    private static AccessTools.FieldRef<AmbientLight, Material?>? _ambientAnalyticMat;
    private static int _analyticCullId;
    private static int _analyticZTestId;
    private static int _analyticCullingFadeId;
    private static AnalyticCacheEntry[] _analyticCache = Array.Empty<AnalyticCacheEntry>();
    private static int _analyticCacheCount;
    private static List<AnalyticSource>? _cachedStaticList;
    private static int _cachedStaticListVersion = -1;
    private static int _cachedStaticListCount = -1;
    private static int _analyticSettingsGen;
    private static int _cachedAnalyticSettingsGen = -1;

    private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>? BindCachedPtr()
    {
        try
        {
            return AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr");
        }
        catch
        {
            return null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsUnityAlive(UnityEngine.Object? obj)
    {
        if (obj is null)
            return false;
        return CachedPtrRef != null ? CachedPtrRef(obj) != IntPtr.Zero : obj != null;
    }

    private static void ClearAnalyticCache()
    {
        if (_analyticCacheCount > 0 && _analyticCache.Length > 0)
            Array.Clear(_analyticCache, 0, Math.Min(_analyticCacheCount, _analyticCache.Length));
        _analyticCacheCount = 0;
        _cachedStaticList = null;
        _cachedStaticListVersion = -1;
        _cachedStaticListCount = -1;
        _cachedAnalyticSettingsGen = -1;
    }

    // 4e. GameWorld player ticks
    private static readonly Action<Player> CachedPlayerTick = static player =>
    {
        if (player.UpdateQueue == EUpdateQueue.Update)
        {
            player.UpdateTick();
        }
        else if (player.UpdateQueue == EUpdateQueue.FixedUpdate)
        {
            player.FixedUpdateTick();
        }
    };

    private static readonly Action<Player> CachedAfterPlayerTick = static player =>
    {
        player.AfterMainTick();
    };

    private static readonly Action<Player> CachedDoOtherWorldTick = static player =>
    {
        if (player.UpdateQueue == EUpdateQueue.Update)
        {
            player.FixedUpdateTick();
        }
        else if (player.UpdateQueue == EUpdateQueue.FixedUpdate)
        {
            player.UpdateTick();
        }
    };

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized) return;
        _log = log;

        EnableTlsBufferReuse(harmony);
        if (!RuntimeGate.IsHeadless)
            EnableEmptyGuiLayoutReuse(harmony);
        if (!RuntimeGate.IsHeadless)
            EnableCloudCommandBufferCache(harmony);
        EnableWeaponUnderbarrelFastPath(harmony);
        EnableStringIsNullOrEmptyFastPath(harmony);
        EnableImprovementControllerTrim(harmony);
        if (!RuntimeGate.IsHeadless)
            EnableAmbientLightStencilTrim(harmony);
        EnableGameWorldPlayerTickTrim(harmony);
        if (!RuntimeGate.IsHeadless)
            EnableThirdPersonFovCoroutineSkip(harmony);
        EnableQuestItemCountFastPath(harmony);
        EnableEnemyNightVisionFastPath(harmony);
        EnableConditionCounterTestFastPath(harmony);
        EnableRollingMedianAverageFastPath(harmony);

        _initialized = true;
    }

    public static void OnRaidEnd()
    {
        _cachedNoneStyle = null;
        _stencilSortedSnapshot.Clear();
        _stencilSortedVersion = -1;
        ClearAnalyticCache();
        _cloudCache = new ConditionalWeakTable<CommandBufferManager, CloudManagerCache>();
    }

    public static void Shutdown()
    {
        _initialized = false;
        _fovCoroutineMatched = false;
        _tryResetTlsBuffer = null;
        _tryReuseGuiLayout = null;
        _guiLayoutGroupType = null;
        _cmdBufPtrRef = null;
        _ambientStencilObjects = null;
        _ambientStencilSorted = null;
        _sortedSetVersion = null;
        _ambientRemoveList = null;
        _ambientClearStencilMat = null;
        _ambientWriteStencilMat = null;
        _ambientQuadMesh = null;
        _ambientStaticSourcesRef = null;
        _analyticListVersion = null;
        _ambientQubeMesh = null;
        _ambientAnalyticMat = null;
        _log = null;
        OnRaidEnd();
    }

    // -------------------------------------------------------------------------
    // 1. ReuseTlsBuffers: Mono.Net.Security.BufferOffsetSize2.Reset()
    // -------------------------------------------------------------------------

    private static void EnableTlsBufferReuse(Harmony harmony)
    {
        try
        {
            var buffer2Type = typeof(SslStream).Assembly.GetType("Mono.Net.Security.BufferOffsetSize2", false);
            var baseType = buffer2Type?.BaseType;
            if (buffer2Type == null || baseType == null)
            {
                _log?.LogWarning("[FrameAllocOpt] Mono.Net.Security.BufferOffsetSize2 not found, skipping TLS buffer reuse");
                return;
            }

            var target = AccessTools.Method(buffer2Type, "Reset", Type.EmptyTypes);
            var fBuffer = AccessTools.Field(baseType, "Buffer");
            var fOffset = AccessTools.Field(baseType, "Offset");
            var fSize = AccessTools.Field(baseType, "Size");
            var fTotalBytes = AccessTools.Field(baseType, "TotalBytes");
            var fComplete = AccessTools.Field(baseType, "Complete");
            var fInitialSize = AccessTools.Field(buffer2Type, "InitialSize");
            if (target == null || fBuffer == null || fOffset == null || fSize == null
                || fTotalBytes == null || fComplete == null || fInitialSize == null)
            {
                _log?.LogWarning("[FrameAllocOpt] BufferOffsetSize2 members missing, skipping TLS buffer reuse");
                return;
            }

            if (fBuffer.FieldType != typeof(byte[]) || fOffset.FieldType != typeof(int)
                || fSize.FieldType != typeof(int) || fTotalBytes.FieldType != typeof(int)
                || fComplete.FieldType != typeof(bool) || fInitialSize.FieldType != typeof(int))
            {
                _log?.LogWarning("[FrameAllocOpt] BufferOffsetSize2 field types mismatch, skipping TLS buffer reuse");
                return;
            }

            var dm = new DynamicMethod(
                "EngineFixes_TryResetTlsBuffer",
                typeof(bool),
                new[] { typeof(object) },
                typeof(FrameAllocOpt).Module,
                skipVisibility: true);
            var il = dm.GetILGenerator();
            var localInst = il.DeclareLocal(buffer2Type);
            var localBuf = il.DeclareLocal(typeof(byte[]));
            var failLabel = il.DefineLabel();

            // BufferOffsetSize2 inst = (BufferOffsetSize2)arg0;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, buffer2Type);
            il.Emit(OpCodes.Stloc, localInst);

            // byte[] buf = inst.Buffer; if (buf == null) return false;
            il.Emit(OpCodes.Ldloc, localInst);
            il.Emit(OpCodes.Ldfld, fBuffer);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, localBuf);
            il.Emit(OpCodes.Brfalse, failLabel);

            // if (buf.Length != inst.InitialSize) return false;
            il.Emit(OpCodes.Ldloc, localBuf);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, localInst);
            il.Emit(OpCodes.Ldfld, fInitialSize);
            il.Emit(OpCodes.Bne_Un, failLabel);

            // inst.Offset = 0; inst.Size = 0; inst.TotalBytes = 0; inst.Complete = false;
            il.Emit(OpCodes.Ldloc, localInst);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, fOffset);

            il.Emit(OpCodes.Ldloc, localInst);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, fSize);

            il.Emit(OpCodes.Ldloc, localInst);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, fTotalBytes);

            il.Emit(OpCodes.Ldloc, localInst);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, fComplete);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(failLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            _tryResetTlsBuffer = (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));

            var prefix = AccessTools.Method(typeof(FrameAllocOpt), nameof(TlsBufferResetPrefix));
            if (prefix == null) return;
            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _tryResetTlsBuffer = null;
            _log?.LogWarning($"[FrameAllocOpt] TLS buffer reuse skipped: {ex.Message}");
        }
    }

    private static bool TlsBufferResetPrefix(object? __instance)
    {
        if (!_initialized || __instance == null || !RuntimeGate.GateReuseTlsBuffers) return true;
        var reset = _tryResetTlsBuffer;
        if (reset == null) return true;
        try
        {
            if (reset(__instance))
            {
                Interlocked.Increment(ref TlsBuffersReused);
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ReuseTlsBuffers, ex, "BufferOffsetSize2.Reset");
        }

        return true;
    }

    // -------------------------------------------------------------------------
    // 2. ReuseEmptyGuiLayout: UnityEngine.GUILayoutUtility.Begin(int)
    // -------------------------------------------------------------------------

    private static void EnableEmptyGuiLayoutReuse(Harmony harmony)
    {
        try
        {
            var tUtility = typeof(GUILayoutUtility);
            var tCache = tUtility.GetNestedType("LayoutCache", BindingFlags.NonPublic | BindingFlags.Public);
            var tGroup = tUtility.Assembly.GetType("UnityEngine.GUILayoutGroup", false);
            var tEntry = tUtility.Assembly.GetType("UnityEngine.GUILayoutEntry", false);
            var target = AccessTools.Method(tUtility, "Begin", new[] { typeof(int) });
            var mSelectIdList = AccessTools.Method(tUtility, "SelectIDList", new[] { typeof(int), typeof(bool) });
            var fCurrent = AccessTools.Field(tUtility, "current");

            if (tCache == null || tGroup == null || tEntry == null
                || target == null || mSelectIdList == null || fCurrent == null)
            {
                _log?.LogWarning("[FrameAllocOpt] GUILayoutUtility types/methods missing, skipping empty GUI layout reuse");
                return;
            }

            var fCacheTopLevel = AccessTools.Field(tCache, "topLevel");
            var fCacheLayoutGroups = AccessTools.Field(tCache, "layoutGroups");
            var fCacheWindows = AccessTools.Field(tCache, "windows");

            var fGroupEntries = AccessTools.Field(tGroup, "entries");
            var fGroupIsVertical = AccessTools.Field(tGroup, "isVertical");
            var fGroupResetCoords = AccessTools.Field(tGroup, "resetCoords");
            var fGroupSpacing = AccessTools.Field(tGroup, "spacing");
            var fGroupSameSize = AccessTools.Field(tGroup, "sameSize");
            var fGroupIsWindow = AccessTools.Field(tGroup, "isWindow");
            var fGroupWindowId = AccessTools.Field(tGroup, "windowID");
            var fGroupCursor = AccessTools.Field(tGroup, "m_Cursor");
            var fGroupStretchX = AccessTools.Field(tGroup, "m_StretchableCountX");
            var fGroupStretchY = AccessTools.Field(tGroup, "m_StretchableCountY");
            var fGroupUserW = AccessTools.Field(tGroup, "m_UserSpecifiedWidth");
            var fGroupUserH = AccessTools.Field(tGroup, "m_UserSpecifiedHeight");
            var fGroupChildMinW = AccessTools.Field(tGroup, "m_ChildMinWidth");
            var fGroupChildMaxW = AccessTools.Field(tGroup, "m_ChildMaxWidth");
            var fGroupChildMinH = AccessTools.Field(tGroup, "m_ChildMinHeight");
            var fGroupChildMaxH = AccessTools.Field(tGroup, "m_ChildMaxHeight");
            var fGroupMarginL = AccessTools.Field(tGroup, "m_MarginLeft");
            var fGroupMarginR = AccessTools.Field(tGroup, "m_MarginRight");
            var fGroupMarginT = AccessTools.Field(tGroup, "m_MarginTop");
            var fGroupMarginB = AccessTools.Field(tGroup, "m_MarginBottom");

            var fEntryMinW = AccessTools.Field(tEntry, "minWidth");
            var fEntryMaxW = AccessTools.Field(tEntry, "maxWidth");
            var fEntryMinH = AccessTools.Field(tEntry, "minHeight");
            var fEntryMaxH = AccessTools.Field(tEntry, "maxHeight");
            var fEntryRect = AccessTools.Field(tEntry, "rect");
            var fEntryStretchW = AccessTools.Field(tEntry, "stretchWidth");
            var fEntryStretchH = AccessTools.Field(tEntry, "stretchHeight");
            var fEntryConsidered = AccessTools.Field(tEntry, "consideredForMargin");
            var fEntryStyle = AccessTools.Field(tEntry, "m_Style");

            var mEntriesCount = fGroupEntries?.FieldType.GetProperty("Count")?.GetGetMethod();
            var mStackClear = typeof(Stack).GetMethod(nameof(Stack.Clear), Type.EmptyTypes);
            var mStackPush = typeof(Stack).GetMethod(nameof(Stack.Push), new[] { typeof(object) });
            var mObjGetType = typeof(object).GetMethod(nameof(object.GetType), Type.EmptyTypes);
            var fGroupTypeCache = typeof(FrameAllocOpt).GetField(nameof(_guiLayoutGroupType), BindingFlags.NonPublic | BindingFlags.Static);

            if (fCacheTopLevel == null || fCacheLayoutGroups == null || fCacheWindows == null
                || fGroupEntries == null || mEntriesCount == null
                || fGroupIsVertical == null || fGroupResetCoords == null || fGroupSpacing == null
                || fGroupSameSize == null || fGroupIsWindow == null || fGroupWindowId == null
                || fGroupCursor == null || fGroupStretchX == null || fGroupStretchY == null
                || fGroupUserW == null || fGroupUserH == null
                || fGroupChildMinW == null || fGroupChildMaxW == null || fGroupChildMinH == null || fGroupChildMaxH == null
                || fGroupMarginL == null || fGroupMarginR == null || fGroupMarginT == null || fGroupMarginB == null
                || fEntryMinW == null || fEntryMaxW == null || fEntryMinH == null || fEntryMaxH == null
                || fEntryRect == null || fEntryStretchW == null || fEntryStretchH == null
                || fEntryConsidered == null || fEntryStyle == null
                || mStackClear == null || mStackPush == null || mObjGetType == null || fGroupTypeCache == null
                || !typeof(Stack).IsAssignableFrom(fCacheLayoutGroups.FieldType))
            {
                _log?.LogWarning("[FrameAllocOpt] GUILayoutGroup/Entry fields missing, skipping empty GUI layout reuse");
                return;
            }

            _guiLayoutGroupType = tGroup;

            var dm = new DynamicMethod(
                "EngineFixes_TryReuseEmptyGuiLayout",
                typeof(bool),
                new[]
                {
                    typeof(int),      // arg 0: instanceId
                    typeof(GUIStyle), // arg 1: styleNone
                    typeof(int),      // arg 2: stretchW
                    typeof(int),      // arg 3: stretchH
                    typeof(int),      // arg 4: marginL
                    typeof(int),      // arg 5: marginR
                    typeof(int),      // arg 6: marginT
                    typeof(int),      // arg 7: marginB
                },
                typeof(FrameAllocOpt).Module,
                skipVisibility: true);

            var il = dm.GetILGenerator();
            var localCache = il.DeclareLocal(tCache);
            var localCurrent = il.DeclareLocal(tCache);
            var localGroups = il.DeclareLocal(fCacheLayoutGroups.FieldType);
            var localTop = il.DeclareLocal(tGroup);
            var localWin = il.DeclareLocal(tGroup);
            var localEntries = il.DeclareLocal(fGroupEntries.FieldType);
            var failLabel = il.DefineLabel();

            // LayoutCache cache = SelectIDList(instanceId, false); if (cache == null) return false;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, mSelectIdList);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, localCache);
            il.Emit(OpCodes.Brfalse, failLabel);

            // LayoutCache current = GUILayoutUtility.current; if (current == null) return false;
            il.Emit(OpCodes.Ldsfld, fCurrent);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, localCurrent);
            il.Emit(OpCodes.Brfalse, failLabel);

            // GenericStack groups = cache.layoutGroups; if (groups == null) return false;
            il.Emit(OpCodes.Ldloc, localCache);
            il.Emit(OpCodes.Ldfld, fCacheLayoutGroups);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, localGroups);
            il.Emit(OpCodes.Brfalse, failLabel);

            // GUILayoutGroup top = cache.topLevel; if (top == null) return false;
            il.Emit(OpCodes.Ldloc, localCache);
            il.Emit(OpCodes.Ldfld, fCacheTopLevel);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, localTop);
            il.Emit(OpCodes.Brfalse, failLabel);

            // GUILayoutGroup win = cache.windows; if (win == null) return false;
            il.Emit(OpCodes.Ldloc, localCache);
            il.Emit(OpCodes.Ldfld, fCacheWindows);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, localWin);
            il.Emit(OpCodes.Brfalse, failLabel);

            // Guard against aliasing (topLevel == windows).
            il.Emit(OpCodes.Ldloc, localTop);
            il.Emit(OpCodes.Ldloc, localWin);
            il.Emit(OpCodes.Beq, failLabel);

            void EmitCheckGroup(LocalBuilder groupLocal)
            {
                // Exact runtime type == GUILayoutGroup (not a subclass).
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Call, mObjGetType);
                il.Emit(OpCodes.Ldsfld, fGroupTypeCache);
                il.Emit(OpCodes.Bne_Un, failLabel);

                // entries != null && entries.Count == 0
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fGroupEntries);
                il.Emit(OpCodes.Stloc, localEntries);
                il.Emit(OpCodes.Ldloc, localEntries);
                il.Emit(OpCodes.Brfalse, failLabel);
                il.Emit(OpCodes.Ldloc, localEntries);
                il.Emit(OpCodes.Callvirt, mEntriesCount);
                il.Emit(OpCodes.Brtrue, failLabel);

                // windowID == -1
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fGroupWindowId);
                il.Emit(OpCodes.Ldc_I4_M1);
                il.Emit(OpCodes.Bne_Un, failLabel);

                // isVertical == true
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fGroupIsVertical);
                il.Emit(OpCodes.Brfalse, failLabel);

                // isWindow == false
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fGroupIsWindow);
                il.Emit(OpCodes.Brtrue, failLabel);

                // resetCoords == false
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fGroupResetCoords);
                il.Emit(OpCodes.Brtrue, failLabel);

                // spacing == 0f (ceq + brfalse rejects NaN safely)
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fGroupSpacing);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Ceq);
                il.Emit(OpCodes.Brfalse, failLabel);

                // sameSize == true
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fGroupSameSize);
                il.Emit(OpCodes.Brfalse, failLabel);

                // ReferenceEquals(m_Style, styleNone)
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldfld, fEntryStyle);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Bne_Un, failLabel);
            }

            void EmitResetGroup(LocalBuilder groupLocal)
            {
                // GUILayoutEntry fields
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stfld, fEntryMinW);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stfld, fEntryMaxW);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stfld, fEntryMinH);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 0f);
                il.Emit(OpCodes.Stfld, fEntryMaxH);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldflda, fEntryRect);
                il.Emit(OpCodes.Initobj, typeof(Rect));

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Stfld, fEntryStretchW);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Stfld, fEntryStretchH);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Stfld, fEntryConsidered);

                // GUILayoutGroup fields
                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stfld, fGroupCursor);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_I4, 100);
                il.Emit(OpCodes.Stfld, fGroupStretchX);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_I4, 100);
                il.Emit(OpCodes.Stfld, fGroupStretchY);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stfld, fGroupUserW);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stfld, fGroupUserH);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 100f);
                il.Emit(OpCodes.Stfld, fGroupChildMinW);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 100f);
                il.Emit(OpCodes.Stfld, fGroupChildMaxW);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 100f);
                il.Emit(OpCodes.Stfld, fGroupChildMinH);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldc_R4, 100f);
                il.Emit(OpCodes.Stfld, fGroupChildMaxH);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldarg_S, (byte)4);
                il.Emit(OpCodes.Stfld, fGroupMarginL);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldarg_S, (byte)5);
                il.Emit(OpCodes.Stfld, fGroupMarginR);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldarg_S, (byte)6);
                il.Emit(OpCodes.Stfld, fGroupMarginT);

                il.Emit(OpCodes.Ldloc, groupLocal);
                il.Emit(OpCodes.Ldarg_S, (byte)7);
                il.Emit(OpCodes.Stfld, fGroupMarginB);
            }

            // Validate both groups before mutating either.
            EmitCheckGroup(localTop);
            EmitCheckGroup(localWin);

            EmitResetGroup(localTop);
            EmitResetGroup(localWin);

            // current.topLevel = top; current.layoutGroups = groups;
            // groups.Clear(); groups.Push(top); current.windows = win;
            il.Emit(OpCodes.Ldloc, localCurrent);
            il.Emit(OpCodes.Ldloc, localTop);
            il.Emit(OpCodes.Stfld, fCacheTopLevel);

            il.Emit(OpCodes.Ldloc, localCurrent);
            il.Emit(OpCodes.Ldloc, localGroups);
            il.Emit(OpCodes.Stfld, fCacheLayoutGroups);

            il.Emit(OpCodes.Ldloc, localGroups);
            il.Emit(OpCodes.Callvirt, mStackClear);

            il.Emit(OpCodes.Ldloc, localGroups);
            il.Emit(OpCodes.Ldloc, localTop);
            il.Emit(OpCodes.Callvirt, mStackPush);

            il.Emit(OpCodes.Ldloc, localCurrent);
            il.Emit(OpCodes.Ldloc, localWin);
            il.Emit(OpCodes.Stfld, fCacheWindows);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(failLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            _tryReuseGuiLayout = (TryReuseEmptyGuiLayoutFn)dm.CreateDelegate(typeof(TryReuseEmptyGuiLayoutFn));

            var prefix = AccessTools.Method(typeof(FrameAllocOpt), nameof(GuiLayoutBeginPrefix));
            if (prefix == null) return;
            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _tryReuseGuiLayout = null;
            _guiLayoutGroupType = null;
            _log?.LogWarning($"[FrameAllocOpt] empty GUI layout reuse skipped: {ex.Message}");
        }
    }

    private static bool GuiLayoutBeginPrefix(int instanceID)
    {
        if (!_initialized || !RuntimeGate.GateReuseEmptyGuiLayout) return true;
        var reuse = _tryReuseGuiLayout;
        if (reuse == null || _guiLayoutGroupType == null) return true;
        var ev = Event.current;
        if (ev == null || ev.type != EventType.Layout) return true;

        try
        {
            var none = GUIStyle.none;
            if (none == null) return true;
            if (!ReferenceEquals(none, _cachedNoneStyle))
            {
                _noneStretchWidth = (none.fixedWidth == 0f && none.stretchWidth) ? 1 : 0;
                _noneStretchHeight = (none.fixedHeight == 0f && none.stretchHeight) ? 1 : 0;
                var margin = none.margin;
                _noneMarginLeft = margin.left;
                _noneMarginRight = margin.right;
                _noneMarginTop = margin.top;
                _noneMarginBottom = margin.bottom;
                _cachedNoneStyle = none;
            }

            if (reuse(
                instanceID,
                none,
                _noneStretchWidth,
                _noneStretchHeight,
                _noneMarginLeft,
                _noneMarginRight,
                _noneMarginTop,
                _noneMarginBottom))
            {
                GuiLayoutsReused++;
                return false;
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.ReuseEmptyGuiLayout, ex, "GUILayoutUtility.Begin");
        }

        return true;
    }

    // -------------------------------------------------------------------------
    // 3. CacheCloudCommandBuffer: CommandBufferManager.UpdateOnRenderObject
    //    (Hardened with m_Ptr disposal check, (width, height, quality) tracking,
    //     periodic attachment verification, and SSAA refresh.)
    // -------------------------------------------------------------------------

    private static void EnableCloudCommandBufferCache(Harmony harmony)
    {
        try
        {
            var fPtr = typeof(CommandBuffer).GetField("m_Ptr", BindingFlags.Instance | BindingFlags.NonPublic);
            if (fPtr == null || fPtr.FieldType != typeof(IntPtr))
            {
                _log?.LogWarning("[FrameAllocOpt] CommandBuffer.m_Ptr not found, skipping cloud CommandBuffer cache");
                return;
            }

            var target = AccessTools.Method(
                typeof(CommandBufferManager),
                nameof(CommandBufferManager.UpdateOnRenderObject),
                new[] { typeof(CommandBuffer).MakeByRefType() });
            var prefix = AccessTools.Method(typeof(FrameAllocOpt), nameof(CommandBufferUpdatePrefix));
            if (target == null || prefix == null)
            {
                _log?.LogWarning("[FrameAllocOpt] CommandBufferManager.UpdateOnRenderObject not found, skipping");
                return;
            }

            _cmdBufPtrRef = AccessTools.FieldRefAccess<CommandBuffer, IntPtr>(fPtr);
            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _cmdBufPtrRef = null;
            _log?.LogWarning($"[FrameAllocOpt] cloud CommandBuffer cache skipped: {ex.Message}");
        }
    }

    private static bool IsCommandBufferAttached(
        Camera cam,
        CameraEvent evt,
        CommandBuffer cached,
        IntPtr cachedPtr,
        string expectedName,
        AccessTools.FieldRef<CommandBuffer, IntPtr> getCmdPtr)
    {
        var buffers = cam.GetCommandBuffers(evt);
        if (buffers == null) return false;
        for (var i = 0; i < buffers.Length; i++)
        {
            var b = buffers[i];
            if (b == null) continue;
            if (ReferenceEquals(b, cached) || getCmdPtr(b) == cachedPtr)
            {
                return b.name == expectedName;
            }
            if (b.name == expectedName)
            {
                // A different native CommandBuffer with the same name replaced ours -> force rebuild.
                return false;
            }
        }
        return false;
    }

    private static bool CommandBufferUpdatePrefix(
        CommandBufferManager __instance,
        ref CommandBuffer? buffer,
        ref bool __result)
    {
        if (!_initialized || !RuntimeGate.GateCacheCloudCommandBuffers) return true;
        var getCmdPtr = _cmdBufPtrRef;
        if (getCmdPtr == null) return true;

        try
        {
            var current = Camera.current;
            if (!current)
            {
                buffer = null;
                __result = false;
                return false;
            }

            if (!__instance.Cameras.TryGetValue(current, out var cached) || cached == null)
            {
                return true;
            }

            // Verify native CommandBuffer handle has not been disposed/released.
            var cachedPtr = getCmdPtr(cached);
            if (cachedPtr == IntPtr.Zero)
            {
                if (_cloudCache.TryGetValue(__instance, out var staleMgr))
                {
                    staleMgr.Entries.Remove(current.GetInstanceID());
                }
                return true;
            }

            var width = current.pixelWidth;
            var height = current.pixelHeight;
            var quality = QualitySettings.GetQualityLevel();
            var camId = current.GetInstanceID();

            var mgrCache = _cloudCache.GetOrCreateValue(__instance);
            var needVerify = false;

            if (mgrCache.Entries.TryGetValue(camId, out var state))
            {
                if (state.PixelWidth != width || state.PixelHeight != height || state.QualityLevel != quality)
                {
                    // Resolution or graphics quality changed -> let vanilla rebuild cleanly.
                    mgrCache.Entries.Remove(camId);
                    return true;
                }

                if (state.LastCmdPtr != cachedPtr)
                {
                    // A fresh CommandBuffer was installed (e.g. after DestroyBuffers); re-verify once.
                    state.LastCmdPtr = cachedPtr;
                    state.LookupsSinceVerify = 0;
                    needVerify = true;
                }
                else if (++state.LookupsSinceVerify >= CloudVerifyInterval)
                {
                    state.LookupsSinceVerify = 0;
                    needVerify = true;
                }
            }
            else
            {
                state = new CloudEntryState
                {
                    LastCmdPtr = cachedPtr,
                    PixelWidth = width,
                    PixelHeight = height,
                    QualityLevel = quality,
                    LookupsSinceVerify = 0,
                };
                needVerify = true;
            }

            // Refresh SSAAs[current] if missing, Unity-destroyed, or periodically if null.
            if (!__instance.SSAAs.TryGetValue(current, out var ssaa))
            {
                __instance.SSAAs[current] = current.GetComponent<SSAA>();
            }
            else if ((!ReferenceEquals(ssaa, null) && !ssaa) || (needVerify && ReferenceEquals(ssaa, null)))
            {
                __instance.SSAAs[current] = current.GetComponent<SSAA>();
            }

            // Confirm the cached CommandBuffer is still attached on the camera on first hit and every 60 lookups.
            if (needVerify)
            {
                if (!IsCommandBufferAttached(current, __instance.CameraEvent, cached, cachedPtr, __instance.BufferName, getCmdPtr))
                {
                    mgrCache.Entries.Remove(camId);
                    return true;
                }
            }

            mgrCache.Entries[camId] = state;
            buffer = cached;
            __result = true;
            CloudBuffersReused++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.CacheCloudCommandBuffers, ex, "CommandBufferManager.UpdateOnRenderObject");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 4a. FastWeaponUnderbarrel: Weapon.GetUnderbarrelWeapon / GetLauncherSlot
    // -------------------------------------------------------------------------

    private static void EnableWeaponUnderbarrelFastPath(Harmony harmony)
    {
        try
        {
            var mGetUb = AccessTools.Method(typeof(Weapon), nameof(Weapon.GetUnderbarrelWeapon), Type.EmptyTypes);
            var mGetSlot = AccessTools.Method(typeof(Weapon), nameof(Weapon.GetLauncherSlot), Type.EmptyTypes);
            var pUb = AccessTools.Method(typeof(FrameAllocOpt), nameof(WeaponGetUnderbarrelPrefix));
            var pSlot = AccessTools.Method(typeof(FrameAllocOpt), nameof(WeaponGetLauncherSlotPrefix));

            if (mGetUb != null && pUb != null)
            {
                if (RuntimeGate.IsFikaInstalled || HasExternalPrefix(mGetUb))
                {
                    if (Settings.DetailedPatchLogging.Value)
                        _log?.LogInfo("[FrameAllocOpt] Yielded Weapon.GetUnderbarrelWeapon to FIKA/external prefix; keeping Weapon.GetLauncherSlot fast path.");
                }
                else
                {
                    harmony.Patch(mGetUb, prefix: new HarmonyMethod(pUb));
                }
            }
            else
            {
                _log?.LogWarning("[FrameAllocOpt] Weapon.GetUnderbarrelWeapon not found, skipping");
            }

            if (mGetSlot != null && pSlot != null)
            {
                harmony.Patch(mGetSlot, prefix: new HarmonyMethod(pSlot));
            }
            else
            {
                _log?.LogWarning("[FrameAllocOpt] Weapon.GetLauncherSlot not found, skipping");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] weapon underbarrel fast path skipped: {ex.Message}");
        }
    }

    private static bool HasExternalPrefix(MethodBase target)
    {
        Patches? info = Harmony.GetPatchInfo(target);
        if (info?.Prefixes == null || info.Prefixes.Count == 0)
            return false;

        foreach (Patch p in info.Prefixes)
        {
            if (p.owner != ModInfo.Guid)
                return true;
        }
        return false;
    }

    private static bool WeaponGetUnderbarrelPrefix(Weapon __instance, ref Launcher? __result)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        try
        {
            var slot = FindLauncherSlotInWeapon(__instance);
            __result = slot?.ContainedItem as Launcher;
            Interlocked.Increment(ref UnderbarrelLookups);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "Weapon.GetUnderbarrelWeapon");
            return true;
        }
    }

    private static bool WeaponGetLauncherSlotPrefix(Weapon __instance, ref Slot? __result)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        try
        {
            __result = FindLauncherSlotInWeapon(__instance);
            Interlocked.Increment(ref UnderbarrelLookups);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "Weapon.GetLauncherSlot");
            return true;
        }
    }

    // Exact traversal parity with Weapon.AllSlots => base.AllSlotsWithoutArrayInside.Concat(Chambers),
    // where AllSlotsWithoutArrayInside uses Diz.Utils.LinqExtensions.FlattenWithoutArray (all direct
    // slots of each container are visited before descending into each slot's children).
    private static Slot? FindLauncherSlotInWeapon(Weapon weapon)
    {
        var slots = weapon.Slots;
        if (slots != null && slots.Length > 0)
        {
            var found = FindLauncherSlotInSlots(slots, 0);
            if (found != null) return found;
        }

        var chambers = weapon.Chambers;
        if (chambers != null)
        {
            for (var i = 0; i < chambers.Length; i++)
            {
                var chamber = chambers[i];
                if (chamber != null && chamber.ContainedItem is Launcher) return chamber;
            }
        }

        return null;
    }

    private static Slot? FindLauncherSlotInSlots(Slot[]? slots, int depth)
    {
        if (slots == null || slots.Length == 0 || depth > MaxSlotDepth) return null;

        // Pass 1: direct slots in array order.
        for (var i = 0; i < slots.Length; i++)
        {
            var slot = slots[i];
            if (slot != null && slot.ContainedItem is Launcher) return slot;
        }

        // Pass 2: descendants of each direct slot in Flatten order.
        if (depth >= MaxSlotDepth) return null;
        for (var i = 0; i < slots.Length; i++)
        {
            if (slots[i]?.ContainedItem is ContainerCollection cc)
            {
                var found = FindLauncherSlotInCollection(cc, depth + 1);
                if (found != null) return found;
            }
        }

        return null;
    }

    private static Slot? FindLauncherSlotInCollection(ContainerCollection collection, int depth)
    {
        if (depth > MaxSlotDepth) return null;

        // Magazine inherits GearMod -> Mod -> CompoundItem, but overrides Containers to yield only
        // Cartridges (a StackSlot, not a Slot); CylinderMagazine appends Camoras (Slot[]).
        if (collection is Magazine magazine)
        {
            return magazine is CylinderMagazine cylinder
                ? FindLauncherSlotInSlots(cylinder.Camoras, depth)
                : null;
        }

        // SortingTable inherits Stash -> CompoundItem, but overrides Containers to yield Grids + BuildSlot.
        if (collection is SortingTable sortingTable)
        {
            var buildSlot = sortingTable.BuildSlot;
            if (buildSlot == null) return null;
            if (buildSlot.ContainedItem is Launcher) return buildSlot;
            return depth < MaxSlotDepth && buildSlot.ContainedItem is ContainerCollection nested
                ? FindLauncherSlotInCollection(nested, depth + 1)
                : null;
        }

        if (collection is CompoundItem compound)
        {
            var slots = compound.Slots;
            var extraChambers = compound is Weapon w ? w.Chambers
                : compound is Launcher l ? l.Chambers
                : null;

            // Pass 1: all direct Slot containers of this CompoundItem (Slots, then Chambers if Weapon/Launcher).
            if (slots != null)
            {
                for (var i = 0; i < slots.Length; i++)
                {
                    var slot = slots[i];
                    if (slot != null && slot.ContainedItem is Launcher) return slot;
                }
            }

            if (extraChambers != null)
            {
                for (var i = 0; i < extraChambers.Length; i++)
                {
                    var chamber = extraChambers[i];
                    if (chamber != null && chamber.ContainedItem is Launcher) return chamber;
                }
            }

            // Pass 2: descendants of each direct slot.
            if (depth >= MaxSlotDepth) return null;

            if (slots != null)
            {
                for (var i = 0; i < slots.Length; i++)
                {
                    if (slots[i]?.ContainedItem is ContainerCollection childCc)
                    {
                        var found = FindLauncherSlotInCollection(childCc, depth + 1);
                        if (found != null) return found;
                    }
                }
            }

            if (extraChambers != null)
            {
                for (var i = 0; i < extraChambers.Length; i++)
                {
                    if (extraChambers[i]?.ContainedItem is ContainerCollection childCc)
                    {
                        var found = FindLauncherSlotInCollection(childCc, depth + 1);
                        if (found != null) return found;
                    }
                }
            }

            return null;
        }

        // AmmoBox.Containers yields only Cartridges (StackSlot, not a Slot).
        if (collection is AmmoBox) return null;

        // Fallback for any custom modded ContainerCollection subclass.
        foreach (var container in collection.Containers)
        {
            if (container is Slot slot && slot.ContainedItem is Launcher) return slot;
        }

        if (depth >= MaxSlotDepth) return null;
        foreach (var container in collection.Containers)
        {
            if (container is Slot slot && slot.ContainedItem is ContainerCollection childCc)
            {
                var found = FindLauncherSlotInCollection(childCc, depth + 1);
                if (found != null) return found;
            }
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // 4b. FastStringIsNullOrEmpty: MyExtensions.IsNullOrEmpty<char>
    // -------------------------------------------------------------------------

    private static void EnableStringIsNullOrEmptyFastPath(Harmony harmony)
    {
        try
        {
            MethodInfo? openMethod = null;
            foreach (var method in typeof(MyExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (method.Name == nameof(MyExtensions.IsNullOrEmpty)
                    && method.IsGenericMethodDefinition
                    && method.GetGenericArguments().Length == 1
                    && method.GetParameters().Length == 1)
                {
                    openMethod = method;
                    break;
                }
            }

            if (openMethod == null)
            {
                _log?.LogWarning("[FrameAllocOpt] MyExtensions.IsNullOrEmpty<T> not found, skipping");
                return;
            }

            var target = openMethod.MakeGenericMethod(typeof(char));
            var prefix = AccessTools.Method(typeof(FrameAllocOpt), nameof(IsNullOrEmptyCharPrefix));
            if (prefix == null) return;
            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] MyExtensions.IsNullOrEmpty<char> skipped: {ex.Message}");
        }
    }

    private static bool IsNullOrEmptyCharPrefix(IEnumerable<char>? collection, ref bool __result)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        if (collection == null)
        {
            __result = true;
            Interlocked.Increment(ref StringIsNullOrEmptyFast);
            return false;
        }

        if (collection is string s)
        {
            __result = s.Length == 0;
            Interlocked.Increment(ref StringIsNullOrEmptyFast);
            return false;
        }

        if (collection is char[] arr)
        {
            __result = arr.Length == 0;
            Interlocked.Increment(ref StringIsNullOrEmptyFast);
            return false;
        }

        if (collection is ICollection<char> c)
        {
            __result = c.Count == 0;
            Interlocked.Increment(ref StringIsNullOrEmptyFast);
            return false;
        }

        return true;
    }

    // -------------------------------------------------------------------------
    // 4c. EFT.Hideout.ImprovementController.Update(float)
    // -------------------------------------------------------------------------

    private static void EnableImprovementControllerTrim(Harmony harmony)
    {
        try
        {
            var target = AccessTools.Method(
                typeof(ImprovementController),
                nameof(ImprovementController.Update),
                new[] { typeof(float) });
            var prefix = AccessTools.Method(typeof(FrameAllocOpt), nameof(ImprovementControllerUpdatePrefix));
            if (target == null || prefix == null)
            {
                _log?.LogWarning("[FrameAllocOpt] ImprovementController.Update not found, skipping");
                return;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] ImprovementController.Update trim skipped: {ex.Message}");
        }
    }

    private static bool ImprovementControllerUpdatePrefix(ImprovementController __instance)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        try
        {
            var byId = __instance._improvementDataBy;
            if (byId == null || byId.Count == 0)
            {
                ImprovementsSkipped++;
                return false;
            }

            Dictionary<string, ImprovementData>? completed = null;
            var now = DateTimeExtensions.UtcNowUnixInt;
            foreach (var kvp in byId)
            {
                var data = kvp.Value;
                if (data != null && !data.Completed && data.CompleteTimestamp < now)
                {
                    completed ??= new Dictionary<string, ImprovementData>();
                    completed.Add(kvp.Key, new ImprovementData
                    {
                        Completed = true,
                        CompleteTimestamp = data.CompleteTimestamp,
                    });
                }
            }

            if (completed != null)
            {
                __instance.UpdateImprovementDataset(completed);
            }
            else
            {
                ImprovementsSkipped++;
            }

            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "ImprovementController.Update");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 4d. AmbientLight.DrawStencilShadow (both overloads)
    // -------------------------------------------------------------------------

    private static void EnableAmbientLightStencilTrim(Harmony harmony)
    {
        try
        {
            var tAmbient = typeof(AmbientLight);
            var mDrawAll = AccessTools.Method(
                tAmbient,
                nameof(AmbientLight.DrawStencilShadow),
                new[] { typeof(CommandBuffer), typeof(Vector3), typeof(Plane[]) });
            var mDrawUnit = AccessTools.Method(
                tAmbient,
                nameof(AmbientLight.DrawStencilShadow),
                new[] { typeof(CommandBuffer), typeof(StencilShadow), typeof(Vector3), typeof(bool) });

            var fObjects = AccessTools.Field(tAmbient, "StencilShadowsObjects");
            var fSorted = AccessTools.Field(tAmbient, "StencilShadowsObjectsSorted");
            var fMarker = AccessTools.Field(tAmbient, "_stencilShadowsMarkerName");
            var fMatrix = AccessTools.Field(tAmbient, "MatrixIdentity");
            var fQuadMesh = AccessTools.Field(tAmbient, "_quadMesh");
            var fRemoveList = AccessTools.Field(tAmbient, "_removeList");
            var fClearMat = AccessTools.Field(tAmbient, "_clearStencilMaterial");
            var fWriteMat = AccessTools.Field(tAmbient, "_writeStencilMaterial");
            var fSortedVersion = AccessTools.Field(typeof(SortedSet<StencilShadow>), "version");

            if (mDrawAll == null || mDrawUnit == null
                || fObjects == null || fSorted == null || fMarker == null || fMatrix == null
                || fQuadMesh == null || fRemoveList == null || fClearMat == null || fWriteMat == null
                || fSortedVersion == null)
            {
                _log?.LogWarning("[FrameAllocOpt] AmbientLight stencil members missing, skipping");
                return;
            }

            var objects = fObjects.GetValue(null) as HashSet<StencilShadow>;
            var sorted = fSorted.GetValue(null) as SortedSet<StencilShadow>;
            var marker = fMarker.GetValue(null) as string;
            if (objects == null || sorted == null || marker == null)
            {
                _log?.LogWarning("[FrameAllocOpt] AmbientLight static stencil collections unavailable, skipping");
                return;
            }

            _ambientStencilObjects = objects;
            _ambientStencilSorted = sorted;
            _sortedSetVersion = AccessTools.FieldRefAccess<SortedSet<StencilShadow>, int>("version");
            _ambientRemoveList = AccessTools.FieldRefAccess<AmbientLight, List<UnityEngine.Object>>("_removeList");
            _ambientClearStencilMat = AccessTools.FieldRefAccess<AmbientLight, Material?>("_clearStencilMaterial");
            _ambientWriteStencilMat = AccessTools.FieldRefAccess<AmbientLight, Material?>("_writeStencilMaterial");
            _ambientQuadMesh = AccessTools.StaticFieldRefAccess<Mesh?>(fQuadMesh);
            _ambientMatrixIdentity = fMatrix.GetValue(null) is Matrix4x4 m ? m : Matrix4x4.identity;
            _stencilShadowsMarker = marker;
            _stencilShadowsUnitMarker = marker + "_unit";
            _stencilAmbientColorId = Shader.PropertyToID("_StencilAmbientColor");
            _stencilFogAttenuationId = Shader.PropertyToID("_StencilFogAttenuation");

            var pDrawAll = AccessTools.Method(typeof(FrameAllocOpt), nameof(AmbientDrawStencilAllPrefix));
            var pDrawUnit = AccessTools.Method(typeof(FrameAllocOpt), nameof(AmbientDrawStencilUnitPrefix));
            if (pDrawAll == null || pDrawUnit == null) return;

            harmony.Patch(mDrawAll, prefix: new HarmonyMethod(pDrawAll));
            harmony.Patch(mDrawUnit, prefix: new HarmonyMethod(pDrawUnit));

            EnableAmbientLightAnalyticSourceTrim(harmony, tAmbient);
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] AmbientLight.DrawStencilShadow trim skipped: {ex.Message}");
        }
    }

    private static void EnableAmbientLightAnalyticSourceTrim(Harmony harmony, Type tAmbient)
    {
        try
        {
            var mDrawStatic = AccessTools.Method(
                tAmbient,
                nameof(AmbientLight.RuntimeDrawStaticSourcesOptimized),
                new[] { typeof(CommandBuffer), typeof(Vector3), typeof(Plane[]) });
            var mUpdateSettings = AccessTools.Method(
                typeof(AnalyticSource),
                nameof(AnalyticSource.UpdateSettings),
                Type.EmptyTypes);
            var fStaticSources = AccessTools.Field(tAmbient, "_runtimeStaticSources");
            var fQubeMesh = AccessTools.Field(tAmbient, "_qubeMesh");
            var fAnalyticMat = AccessTools.Field(tAmbient, "_analyticSourceMaterial");
            var fListVersion = AccessTools.Field(typeof(List<AnalyticSource>), "_version");

            if (mDrawStatic == null || fStaticSources == null || fQubeMesh == null
                || fAnalyticMat == null || fListVersion == null)
            {
                _log?.LogWarning("[FrameAllocOpt] AmbientLight analytic source members missing, skipping");
                return;
            }

            _ambientStaticSourcesRef = AccessTools.StaticFieldRefAccess<List<AnalyticSource>?>(fStaticSources);
            _analyticListVersion = AccessTools.FieldRefAccess<List<AnalyticSource>, int>("_version");
            _ambientQubeMesh = AccessTools.StaticFieldRefAccess<Mesh?>(fQubeMesh);
            _ambientAnalyticMat = AccessTools.FieldRefAccess<AmbientLight, Material?>("_analyticSourceMaterial");
            _analyticCullId = Shader.PropertyToID("_Cull");
            _analyticZTestId = Shader.PropertyToID("_ZTest");
            _analyticCullingFadeId = Shader.PropertyToID("_CullingFade");

            var pDrawStatic = AccessTools.Method(typeof(FrameAllocOpt), nameof(AmbientRuntimeDrawStaticSourcesPrefix));
            if (pDrawStatic == null) return;
            harmony.Patch(mDrawStatic, prefix: new HarmonyMethod(pDrawStatic));

            if (mUpdateSettings != null)
            {
                var pUpdateSettings = AccessTools.Method(typeof(FrameAllocOpt), nameof(AnalyticSourceUpdateSettingsPostfix));
                if (pUpdateSettings != null)
                    harmony.Patch(mUpdateSettings, postfix: new HarmonyMethod(pUpdateSettings));
            }
        }
        catch (Exception ex)
        {
            _ambientStaticSourcesRef = null;
            _analyticListVersion = null;
            _ambientQubeMesh = null;
            _ambientAnalyticMat = null;
            _log?.LogWarning($"[FrameAllocOpt] AmbientLight analytic source trim skipped: {ex.Message}");
        }
    }

    private static void AnalyticSourceUpdateSettingsPostfix()
    {
        _analyticSettingsGen++;
    }

    private static bool AmbientDrawStencilAllPrefix(
        AmbientLight __instance,
        CommandBuffer cmdBuf,
        Vector3 camPos,
        Plane[] frustrumPlanes)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs)
        {
            if (_stencilSortedSnapshot.Count > 0)
            {
                _stencilSortedSnapshot.Clear();
                _stencilSortedVersion = -1;
            }
            return true;
        }
        var objects = _ambientStencilObjects;
        var sorted = _ambientStencilSorted;
        var getVersion = _sortedSetVersion;
        var getRemoveList = _ambientRemoveList;
        if (objects == null || sorted == null || getVersion == null || getRemoveList == null
            || _ambientQuadMesh == null || _ambientClearStencilMat == null || _ambientWriteStencilMat == null
            || frustrumPlanes == null || frustrumPlanes.Length < 6)
        {
            return true;
        }

        var began = false;
        try
        {
            var removeList = getRemoveList(__instance);
            Frustum6 frustum = Frustum6.FromPlanes(frustrumPlanes);

            if (AmbientLight.UseSortedSources)
            {
                if (sorted.Count == 0)
                {
                    if (_stencilSortedSnapshot.Count > 0)
                    {
                        _stencilSortedSnapshot.Clear();
                        _stencilSortedVersion = -1;
                    }

                    StencilDrawsFast++;
                    return false;
                }

                var version = getVersion(sorted);
                if (version != _stencilSortedVersion)
                {
                    _stencilSortedSnapshot.Clear();
                    foreach (var ss in sorted)
                    {
                        _stencilSortedSnapshot.Add(ss);
                    }

                    _stencilSortedVersion = version;
                }

                cmdBuf.BeginSample(_stencilShadowsMarker);
                began = true;
                for (var i = 0; i < _stencilSortedSnapshot.Count; i++)
                {
                    ProcessStencilShadow(__instance, cmdBuf, _stencilSortedSnapshot[i], camPos, in frustum, removeList);
                }
            }
            else
            {
                if (_stencilSortedSnapshot.Count > 0)
                {
                    _stencilSortedSnapshot.Clear();
                    _stencilSortedVersion = -1;
                }

                if (objects.Count == 0)
                {
                    StencilDrawsFast++;
                    return false;
                }

                cmdBuf.BeginSample(_stencilShadowsMarker);
                began = true;
                foreach (var item in objects)
                {
                    ProcessStencilShadow(__instance, cmdBuf, item, camPos, in frustum, removeList);
                }
            }

            if (removeList.Count > 0)
            {
                for (var i = 0; i < removeList.Count; i++)
                {
                    var stencilShadow = removeList[i] as StencilShadow;
                    if (stencilShadow != null)
                    {
                        objects.Remove(stencilShadow);
                        sorted.Remove(stencilShadow);
                    }
                }

                removeList.Clear();
            }

            cmdBuf.EndSample(_stencilShadowsMarker);
            began = false;
            StencilDrawsFast++;
            return false;
        }
        catch (Exception ex)
        {
            if (began) cmdBuf.EndSample(_stencilShadowsMarker);
            _stencilSortedSnapshot.Clear();
            _stencilSortedVersion = -1;
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "AmbientLight.DrawStencilShadow");
            return !began;
        }
    }

    private static void ProcessStencilShadow(
        AmbientLight instance,
        CommandBuffer cmdBuf,
        StencilShadow item,
        Vector3 camPos,
        in Frustum6 frustum,
        List<UnityEngine.Object> removeList)
    {
        if (!IsUnityAlive(item))
        {
            removeList.Add(item);
            return;
        }

        // Guard lazy-init and DynamicStencilShadow (whose Bounds getter reads Renderer.bounds)
        // via pure-managed m_CachedPtr before reading Bounds.
        Renderer? renderer = item.Renderer;
        if (!IsUnityAlive(renderer))
        {
            if (!(bool)item.gameObject || !item.isActiveAndEnabled)
            {
                removeList.Add(item);
                return;
            }

            item.Awake();
            renderer = item.Renderer;
            if (!IsUnityAlive(renderer))
                return;
        }

        // Distance cutoff first (pure managed float math rejects ~85-90% with zero native calls),
        // then pure-managed 6-plane AABB test, deferring Unity active/gameObject checks to survivors.
        Bounds bounds = item.Bounds;
        Vector3 center = bounds.center;
        float dx = center.x - camPos.x;
        float dy = center.y - camPos.y;
        float dz = center.z - camPos.z;
        AmbientLight.CullingSettings? culling = item.Culling;
        if (culling == null || !culling.PassCulling(dx * dx + dy * dy + dz * dz, out float fadeValue))
            return;

        Vector3 ext = bounds.extents;
        if (!frustum.IntersectsAabb(center.x, center.y, center.z, ext.x, ext.y, ext.z))
            return;

        if (!(bool)item.gameObject || !item.isActiveAndEnabled)
        {
            removeList.Add(item);
            return;
        }

        DrawStencilShadowEmitFast(instance, cmdBuf, item, renderer!, fadeValue, disableColorPass: false);
    }

    private static bool AmbientDrawStencilUnitPrefix(
        AmbientLight __instance,
        CommandBuffer cmdBuf,
        StencilShadow ss,
        Vector3 camPos,
        bool disableColorPass,
        ref bool __result)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        if (_ambientQuadMesh == null || _ambientClearStencilMat == null || _ambientWriteStencilMat == null) return true;

        try
        {
            __result = DrawStencilShadowUnitFast(__instance, cmdBuf, ss, camPos, disableColorPass);
            StencilDrawsFast++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "AmbientLight.DrawStencilShadow(unit)");
            return true;
        }
    }

    private static bool DrawStencilShadowUnitFast(
        AmbientLight instance,
        CommandBuffer cmdBuf,
        StencilShadow ss,
        Vector3 camPos,
        bool disableColorPass)
    {
        var bounds = ss.Bounds;
        Vector3 center = bounds.center;
        float dx = center.x - camPos.x;
        float dy = center.y - camPos.y;
        float dz = center.z - camPos.z;
        if (!ss.Culling.PassCulling(dx * dx + dy * dy + dz * dz, out var fadeValue))
        {
            return false;
        }

        DrawStencilShadowEmitFast(instance, cmdBuf, ss, ss.Renderer, fadeValue, disableColorPass);
        return true;
    }

    private static void DrawStencilShadowEmitFast(
        AmbientLight instance,
        CommandBuffer cmdBuf,
        StencilShadow ss,
        Renderer renderer,
        float fadeValue,
        bool disableColorPass)
    {
        var quadMesh = _ambientQuadMesh!();
        var clearMat = _ambientClearStencilMat!(instance);
        var writeMat = _ambientWriteStencilMat!(instance);

        cmdBuf.BeginSample(_stencilShadowsUnitMarker);
        try
        {
            cmdBuf.DrawMesh(quadMesh, _ambientMatrixIdentity, clearMat);
            cmdBuf.DrawRenderer(renderer, writeMat, 0, 0);
            cmdBuf.DrawRenderer(renderer, writeMat, 0, 1);
            if (!disableColorPass)
            {
                cmdBuf.SetGlobalColor(_stencilAmbientColorId, ss.Ambient * fadeValue);
                cmdBuf.SetGlobalFloat(_stencilFogAttenuationId, ss.FogAttenuation);
                cmdBuf.DrawMesh(quadMesh, _ambientMatrixIdentity, writeMat, 0, 2);
            }

            cmdBuf.DrawRenderer(renderer, writeMat, 0, 3);
            cmdBuf.DrawRenderer(renderer, writeMat, 0, 4);
        }
        finally
        {
            cmdBuf.EndSample(_stencilShadowsUnitMarker);
        }
    }

    private static void RebuildAnalyticCache(List<AnalyticSource> list, int version)
    {
        int count = list.Count;
        int prevCount = _analyticCacheCount;
        if (_analyticCache.Length < count)
        {
            int newCap = Math.Max(64, Math.Max(count, _analyticCache.Length * 2));
            _analyticCache = new AnalyticCacheEntry[newCap];
        }

        int written = 0;
        for (int i = 0; i < count; i++)
        {
            AnalyticSource? src = list[i];
            if (!IsUnityAlive(src))
                continue;

            Bounds b = src!.Bounds;
            Vector3 c = b.center;
            Vector3 e = b.extents;
            AmbientLight.CullingSettings? culling = src.Culling;
            byte flags = src is DynamicAnalyticSource ? (byte)1 : (byte)0;

            if (culling != null)
            {
                flags |= 2;
                _analyticCache[written++] = new AnalyticCacheEntry
                {
                    Source = src,
                    Cx = c.x,
                    Cy = c.y,
                    Cz = c.z,
                    Ex = e.x,
                    Ey = e.y,
                    Ez = e.z,
                    MaxSqrDist = culling._maxSqrtDistance,
                    MinSqrDist = culling._minSqrtDistance,
                    InvSqrDistRange = culling._invSqrtDistRange,
                    Flags = flags,
                };
            }
            else
            {
                _analyticCache[written++] = new AnalyticCacheEntry
                {
                    Source = src,
                    Cx = c.x,
                    Cy = c.y,
                    Cz = c.z,
                    Ex = e.x,
                    Ey = e.y,
                    Ez = e.z,
                    Flags = flags,
                };
            }
        }

        if (written < prevCount)
            Array.Clear(_analyticCache, written, prevCount - written);

        _analyticCacheCount = written;
        _cachedStaticList = list;
        _cachedStaticListVersion = version;
        _cachedStaticListCount = count;
        _cachedAnalyticSettingsGen = _analyticSettingsGen;
    }

    private static bool AmbientRuntimeDrawStaticSourcesPrefix(
        AmbientLight __instance,
        CommandBuffer cmdBuf,
        Vector3 camPos,
        Plane[] frustrumPlanes)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs)
        {
            if (_analyticCacheCount > 0)
                ClearAnalyticCache();
            return true;
        }

        var getList = _ambientStaticSourcesRef;
        var getVersion = _analyticListVersion;
        var getQube = _ambientQubeMesh;
        var getMat = _ambientAnalyticMat;
        if (getList == null || getVersion == null || getQube == null || getMat == null
            || frustrumPlanes == null || frustrumPlanes.Length < 6)
        {
            return true;
        }

        try
        {
            List<AnalyticSource>? list = getList();
            if (list == null || list.Count == 0)
            {
                if (_analyticCacheCount > 0)
                    ClearAnalyticCache();
                AnalyticDrawsFast++;
                return false;
            }

            Mesh? qubeMesh = getQube();
            Material? analyticMat = getMat(__instance);
            if (qubeMesh == null || analyticMat == null)
                return true;

            int version = getVersion(list);
            if (!ReferenceEquals(list, _cachedStaticList)
                || version != _cachedStaticListVersion
                || list.Count != _cachedStaticListCount
                || _analyticSettingsGen != _cachedAnalyticSettingsGen)
            {
                RebuildAnalyticCache(list, version);
            }

            int count = _analyticCacheCount;
            if (count == 0)
            {
                AnalyticDrawsFast++;
                return false;
            }

            Frustum6 frustum = Frustum6.FromPlanes(frustrumPlanes);
            bool enableAutoculling = AnalyticSource.EnableAutoculling;
            float camX = camPos.x;
            float camY = camPos.y;
            float camZ = camPos.z;
            AnalyticCacheEntry[] cache = _analyticCache;

            for (int i = 0; i < count; i++)
            {
                ref readonly AnalyticCacheEntry e = ref cache[i];
                if ((e.Flags & 2) == 0)
                    continue;

                float cx, cy, cz, ex, ey, ez, maxSqr, minSqr, invRange;
                if ((e.Flags & 1) == 0)
                {
                    cx = e.Cx; cy = e.Cy; cz = e.Cz;
                    maxSqr = e.MaxSqrDist;

                    float dx = cx - camX;
                    float dy = cy - camY;
                    float dz = cz - camZ;
                    float sqrDist = dx * dx + dy * dy + dz * dz;
                    if (sqrDist > maxSqr)
                        continue;

                    ex = e.Ex; ey = e.Ey; ez = e.Ez;
                    if (!frustum.IntersectsAabb(cx, cy, cz, ex, ey, ez))
                        continue;

                    AnalyticSource source = e.Source;
                    if (enableAutoculling && !source.IsAutocullVisible)
                        continue;

                    minSqr = e.MinSqrDist;
                    invRange = e.InvSqrDistRange;
                    float fadeValue = sqrDist < minSqr ? 1f : (sqrDist - maxSqr) * invRange;
                    EmitAnalyticSource(__instance, cmdBuf, source, camPos, qubeMesh, analyticMat, cx, cy, cz, ex, ey, ez, fadeValue);
                }
                else
                {
                    AnalyticSource source = e.Source;
                    if (enableAutoculling && !source.IsAutocullVisible)
                        continue;

                    Bounds b = source.Bounds;
                    Vector3 c = b.center;
                    cx = c.x; cy = c.y; cz = c.z;
                    float dx = cx - camX;
                    float dy = cy - camY;
                    float dz = cz - camZ;
                    float sqrDist = dx * dx + dy * dy + dz * dz;
                    AmbientLight.CullingSettings? culling = source.Culling;
                    if (culling == null || !culling.PassCulling(sqrDist, out float fadeValue))
                        continue;

                    Vector3 ext = b.extents;
                    ex = ext.x; ey = ext.y; ez = ext.z;
                    if (!frustum.IntersectsAabb(cx, cy, cz, ex, ey, ez))
                        continue;

                    EmitAnalyticSource(__instance, cmdBuf, source, camPos, qubeMesh, analyticMat, cx, cy, cz, ex, ey, ez, fadeValue);
                }
            }

            AnalyticDrawsFast++;
            return false;
        }
        catch (Exception ex)
        {
            ClearAnalyticCache();
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "AmbientLight.RuntimeDrawStaticSourcesOptimized");
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitAnalyticSource(
        AmbientLight instance,
        CommandBuffer cmdBuf,
        AnalyticSource source,
        Vector3 camPos,
        Mesh qubeMesh,
        Material analyticMat,
        float cx,
        float cy,
        float cz,
        float ex,
        float ey,
        float ez,
        float fadeValue)
    {
        // Single m_CachedPtr check replaces two UnityEngine.Object.op_Inequality P/Invokes.
        if (!IsUnityAlive(source))
            return;
        MaterialPropertyBlock? mpb = source.MaterialPropertyBlock;
        if (mpb == null)
            return;

        // Pure-managed inline AABB containment (avoids native Bounds.Contains_Injected P/Invoke).
        if (camPos.x >= cx - ex && camPos.x <= cx + ex
            && camPos.y >= cy - ey && camPos.y <= cy + ey
            && camPos.z >= cz - ez && camPos.z <= cz + ez)
        {
            cmdBuf.SetGlobalFloat(_analyticCullId, 1f);
            cmdBuf.SetGlobalFloat(_analyticZTestId, 5f);
        }
        else
        {
            cmdBuf.SetGlobalFloat(_analyticCullId, 2f);
            cmdBuf.SetGlobalFloat(_analyticZTestId, 2f);
        }

        StencilShadow? linked = source.LinkedStencilShadow;
        bool hasLinked = !ReferenceEquals(linked, null) && IsUnityAlive(linked);
        if (hasLinked)
        {
            if (IsUnityAlive(linked!.Renderer) && linked.Culling != null)
            {
                DrawStencilShadowUnitFast(instance, cmdBuf, linked, camPos, disableColorPass: true);
            }
            else
            {
                hasLinked = false;
            }
        }

        int shaderPass = source.ShaderPath + (hasLinked ? 3 : 0);
        mpb.SetFloat(_analyticCullingFadeId, fadeValue);
        cmdBuf.DrawMesh(qubeMesh, source.LocalToWorldMatrix, analyticMat, 0, shaderPass, mpb);
    }

    // -------------------------------------------------------------------------
    // 4e. GameWorld.PlayerTick / AfterPlayerTick / DoOtherWorldTick
    // -------------------------------------------------------------------------

    private static void EnableGameWorldPlayerTickTrim(Harmony harmony)
    {
        try
        {
            var floatArg = new[] { typeof(float) };

            var mPlayerTick = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.PlayerTick), floatArg);
            var pPlayerTick = AccessTools.Method(typeof(FrameAllocOpt), nameof(GameWorldPlayerTickPrefix));
            if (mPlayerTick != null && pPlayerTick != null)
            {
                harmony.Patch(mPlayerTick, prefix: new HarmonyMethod(pPlayerTick));
            }
            else
            {
                _log?.LogWarning("[FrameAllocOpt] GameWorld.PlayerTick not found, skipping");
            }

            var mAfterPlayerTick = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.AfterPlayerTick), floatArg);
            var pAfterPlayerTick = AccessTools.Method(typeof(FrameAllocOpt), nameof(GameWorldAfterPlayerTickPrefix));
            if (mAfterPlayerTick != null && pAfterPlayerTick != null)
            {
                harmony.Patch(mAfterPlayerTick, prefix: new HarmonyMethod(pAfterPlayerTick));
            }
            else
            {
                _log?.LogWarning("[FrameAllocOpt] GameWorld.AfterPlayerTick not found, skipping");
            }

            var mOtherTick = AccessTools.Method(typeof(GameWorld), nameof(GameWorld.DoOtherWorldTick), floatArg);
            var pOtherTick = AccessTools.Method(typeof(FrameAllocOpt), nameof(GameWorldDoOtherWorldTickPrefix));
            if (mOtherTick != null && pOtherTick != null)
            {
                harmony.Patch(mOtherTick, prefix: new HarmonyMethod(pOtherTick));
            }
            else
            {
                _log?.LogWarning("[FrameAllocOpt] GameWorld.DoOtherWorldTick not found, skipping");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] GameWorld tick delegate trim skipped: {ex.Message}");
        }
    }

    private static bool GameWorldPlayerTickPrefix(GameWorld __instance)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        try
        {
            __instance.SafePlayerOperation(CachedPlayerTick);
            PlayerTicksFast++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "GameWorld.PlayerTick");
            return true;
        }
    }

    private static bool GameWorldAfterPlayerTickPrefix(GameWorld __instance)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        try
        {
            __instance.SafePlayerOperation(CachedAfterPlayerTick);
            PlayerTicksFast++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "GameWorld.AfterPlayerTick");
            return true;
        }
    }

    private static bool GameWorldDoOtherWorldTickPrefix(GameWorld __instance)
    {
        if (!_initialized || !RuntimeGate.GateTrimVanillaFrameAllocs) return true;
        try
        {
            __instance.SafePlayerOperation(CachedDoOtherWorldTick);
            PlayerTicksFast++;
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.TrimVanillaFrameAllocs, ex, "GameWorld.DoOtherWorldTick");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 5. SkipThirdPersonFovCoroutines: Player.LateUpdate -> StartFovCoroutine
    //    (Skipped entirely on FIKA Headless; uses IL call-site replacement so
    //     15-byte StartFovCoroutine cannot be inlined past a Harmony prefix.)
    // -------------------------------------------------------------------------

    private static void EnableThirdPersonFovCoroutineSkip(Harmony harmony)
    {
        try
        {
            MethodInfo? lateUpdate = AccessTools.Method(typeof(Player), nameof(Player.LateUpdate), Type.EmptyTypes);
            if (lateUpdate == null)
            {
                RuntimeGate.MarkUnavailable(Settings.SkipThirdPersonFovCoroutines, "disabled: Player.LateUpdate not found");
                return;
            }

            _fovCoroutineMatched = false;
            bool installed = ManipulatorInstaller.Patch(
                harmony,
                lateUpdate,
                typeof(FrameAllocOpt),
                nameof(PlayerLateUpdateFovManipulator),
                () => _fovCoroutineMatched);

            if (!installed)
            {
                RuntimeGate.MarkUnavailable(Settings.SkipThirdPersonFovCoroutines, "disabled: Player.LateUpdate IL mismatch");
                _log?.LogWarning("[FrameAllocOpt] Player.LateUpdate did not match expected StartFovCoroutine call; skipped.");
            }
            else if (Settings.DetailedPatchLogging.Value)
            {
                _log?.LogInfo("[FrameAllocOpt] Installed Player.LateUpdate third-person FOV coroutine skip IL manipulator.");
            }
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.SkipThirdPersonFovCoroutines, ex, "Player.LateUpdate(StartFovCoroutine)");
        }
    }

    private static void PlayerLateUpdateFovManipulator(ILContext il)
    {
        _fovCoroutineMatched = false;
        MethodInfo? replacement = AccessTools.DeclaredMethod(typeof(FrameAllocOpt), nameof(StartFovCoroutineFast));
        if (replacement == null)
            return;

        var instrs = il.Instrs;
        int matchCount = 0;
        CecilInstruction? targetInstr = null;

        for (int i = 0; i < instrs.Count; i++)
        {
            CecilInstruction ins = instrs[i];
            if ((ins.OpCode == CecilOpCodes.Call || ins.OpCode == CecilOpCodes.Callvirt)
                && ins.Operand is MethodReference mr
                && mr.HasThis
                && string.Equals(mr.Name, nameof(ProceduralWeaponAnimation.StartFovCoroutine), StringComparison.Ordinal)
                && mr.Parameters.Count == 1
                && mr.DeclaringType != null
                && string.Equals(mr.DeclaringType.FullName, "EFT.Animations.ProceduralWeaponAnimation", StringComparison.Ordinal)
                && string.Equals(mr.Parameters[0].ParameterType.FullName, "EFT.Player", StringComparison.Ordinal)
                && string.Equals(mr.ReturnType.FullName, "System.Void", StringComparison.Ordinal))
            {
                matchCount++;
                targetInstr = ins;
            }
        }

        if (matchCount != 1 || targetInstr == null)
            return;

        targetInstr.OpCode = CecilOpCodes.Call;
        targetInstr.Operand = il.Import(replacement);
        _fovCoroutineMatched = true;
    }

    private static void StartFovCoroutineFast(ProceduralWeaponAnimation pwa, Player player)
    {
        if (_initialized && RuntimeGate.GateSkipThirdPersonFovCoroutines && pwa is not null && player is not null)
        {
            try
            {
                IProceduralAnimationStrategy? strategy = pwa._strategy;
                bool isNoOpStrategy = strategy is ThirdPersonStrategy
                    || (strategy is StationaryStrategy && pwa.PointOfView != EPointOfView.FirstPerson)
                    || (strategy is MountingStrategy && pwa.PointOfView != EPointOfView.FirstPerson);

                if (isNoOpStrategy)
                {
                    PlayerBones? bones = player.PlayerBones;
                    Transform? ribcage = IsUnityAlive(bones) ? bones!.Ribcage?.Original : null;
                    if (IsUnityAlive(ribcage) && Mathf.Approximately(ribcage!.localScale.z, 1f))
                    {
                        player.RibcageScaleCurrent = 1f;
                        ThirdPersonFovCoroutinesSkipped++;
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                RuntimeGate.Fail(Settings.SkipThirdPersonFovCoroutines, ex, "ProceduralWeaponAnimation.StartFovCoroutine");
            }
        }

        pwa!.StartFovCoroutine(player);
    }

    // -------------------------------------------------------------------------
    // 6a. OptimizeBotAndQuestAllocs:
    //     ConditionsConnectorsManagerQuestClientBackend/Game.GetItemsForConditionCount
    // -------------------------------------------------------------------------

    private static void EnableQuestItemCountFastPath(Harmony harmony)
    {
        try
        {
            Type[] paramTypes = { typeof(Inventory), typeof(ConditionFindItem) };
            MethodInfo? prefix = AccessTools.DeclaredMethod(typeof(FrameAllocOpt), nameof(QuestGetItemsForConditionCountPrefix));
            if (prefix == null)
                return;

            MethodInfo? mBackend = AccessTools.Method(
                typeof(ConditionsConnectorsManagerQuestClientBackend),
                nameof(ConditionsConnectorsManagerQuestClientBackend.GetItemsForConditionCount),
                paramTypes);
            if (mBackend != null)
            {
                harmony.Patch(mBackend, prefix: new HarmonyMethod(prefix));
            }
            else
            {
                _log?.LogWarning("[FrameAllocOpt] ConditionsConnectorsManagerQuestClientBackend.GetItemsForConditionCount not found, skipping");
            }

            MethodInfo? mGame = AccessTools.Method(
                typeof(ConditionsConnectorsManagerQuestClientGame),
                nameof(ConditionsConnectorsManagerQuestClientGame.GetItemsForConditionCount),
                paramTypes);
            if (mGame != null)
            {
                harmony.Patch(mGame, prefix: new HarmonyMethod(prefix));
            }
            else
            {
                _log?.LogWarning("[FrameAllocOpt] ConditionsConnectorsManagerQuestClientGame.GetItemsForConditionCount not found, skipping");
            }
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] quest item count fast path skipped: {ex.Message}");
        }
    }

    private static bool QuestGetItemsForConditionCountPrefix(
        Inventory? inventory,
        ConditionFindItem? condition,
        ref int __result,
        bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotAndQuestAllocs)
            return true;
        if (inventory == null || condition == null || condition.target == null || condition.target.Length == 0)
            return true;

        try
        {
            // Preserve vanilla's currency branch (GetMoneySums over NonQuestItems[ECurrencyType.RUB]).
            if (CurrencyUtil.IsCurrencyId(condition.target[0]))
                return true;

            bool targetIsCategory = condition.TargetIsCategory;
            IBaseHandbook? handbook = targetIsCategory ? Singleton<IBaseHandbook>.Instance : null;
            Item? equippedDogtag = inventory.Equipment?.GetSlot(EquipmentSlot.Dogtag)?.ContainedItem;

            int total = 0;
            bool depthExceeded = false;
            // Exact match for Inventory.GetPlayerItems(EPlayerItems.AllExceptHideoutStashes)
            // (Stash | Equipment | QuestItems | SortingTable).
            if (inventory.Stash != null)
                CountMatchingItemsInCollection(inventory.Stash, condition, targetIsCategory, handbook, equippedDogtag, ref total, 0, ref depthExceeded);
            if (!depthExceeded && inventory.Equipment != null)
                CountMatchingItemsInCollection(inventory.Equipment, condition, targetIsCategory, handbook, equippedDogtag, ref total, 0, ref depthExceeded);
            if (!depthExceeded && inventory.QuestRaidItems != null)
                CountMatchingItemsInCollection(inventory.QuestRaidItems, condition, targetIsCategory, handbook, equippedDogtag, ref total, 0, ref depthExceeded);
            if (!depthExceeded && inventory.QuestStashItems != null)
                CountMatchingItemsInCollection(inventory.QuestStashItems, condition, targetIsCategory, handbook, equippedDogtag, ref total, 0, ref depthExceeded);
            if (!depthExceeded && inventory.SortingTable != null)
                CountMatchingItemsInCollection(inventory.SortingTable, condition, targetIsCategory, handbook, equippedDogtag, ref total, 0, ref depthExceeded);

            if (depthExceeded)
                return true;

            __result = total;
            Interlocked.Increment(ref QuestItemCountsFast);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotAndQuestAllocs, ex, "GetItemsForConditionCount");
            return true;
        }
    }

    private static void CountMatchingItem(
        Item item,
        ConditionFindItem condition,
        bool targetIsCategory,
        IBaseHandbook? handbook,
        Item? equippedDogtag,
        ref int total,
        int depth,
        ref bool depthExceeded)
    {
        if (item is ContainerCollection cc)
        {
            CountMatchingItemsInCollection(cc, condition, targetIsCategory, handbook, equippedDogtag, ref total, depth, ref depthExceeded);
            return;
        }

        if (MatchesFindItemCondition(item, condition, targetIsCategory, handbook, equippedDogtag))
        {
            total += item.StackObjectsCount;
        }
    }

    private static void CountMatchingItemsInCollection(
        ContainerCollection collection,
        ConditionFindItem condition,
        bool targetIsCategory,
        IBaseHandbook? handbook,
        Item? equippedDogtag,
        ref int total,
        int depth,
        ref bool depthExceeded)
    {
        if (depth >= MaxContainerDepth)
        {
            depthExceeded = true;
            return;
        }

        if (MatchesFindItemCondition(collection, condition, targetIsCategory, handbook, equippedDogtag))
        {
            total += collection.StackObjectsCount;
        }

        int nextDepth = depth + 1;

        // Magazine inherits GearMod -> Mod -> CompoundItem, overriding Containers to yield only Cartridges
        // (and CylinderMagazine appends Camoras).
        if (collection is Magazine magazine)
        {
            CountMatchingItemsInStackSlot(magazine.Cartridges, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
            if (!depthExceeded && magazine is CylinderMagazine cylinder)
            {
                CountMatchingItemsInSlots(cylinder.Camoras, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
            }
            return;
        }

        // SortingTable inherits Stash -> CompoundItem, overriding Containers to yield Grids + BuildSlot.
        if (collection is SortingTable sortingTable)
        {
            CountMatchingItemsInGrids(sortingTable.Grids, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
            if (!depthExceeded)
            {
                Item? buildItem = sortingTable.BuildSlot?.ContainedItem;
                if (buildItem != null)
                {
                    CountMatchingItem(buildItem, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
                }
            }
            return;
        }

        if (collection is CompoundItem compound)
        {
            CountMatchingItemsInSlots(compound.Slots, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
            if (!depthExceeded)
                CountMatchingItemsInGrids(compound.Grids, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
            if (!depthExceeded)
            {
                if (compound is Weapon weapon)
                {
                    CountMatchingItemsInSlots(weapon.Chambers, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
                }
                else if (compound is Launcher launcher)
                {
                    CountMatchingItemsInSlots(launcher.Chambers, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
                }
            }
            return;
        }

        if (collection is AmmoBox ammoBox)
        {
            CountMatchingItemsInStackSlot(ammoBox.Cartridges, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
            return;
        }

        // Safe fallback for any unknown third-party ContainerCollection subclass.
        foreach (IContainer container in collection.Containers)
        {
            if (container == null)
                continue;
            foreach (Item child in container.Items)
            {
                if (child != null)
                {
                    CountMatchingItem(child, condition, targetIsCategory, handbook, equippedDogtag, ref total, nextDepth, ref depthExceeded);
                    if (depthExceeded)
                        return;
                }
            }
        }
    }

    private static void CountMatchingItemsInSlots(
        Slot[]? slots,
        ConditionFindItem condition,
        bool targetIsCategory,
        IBaseHandbook? handbook,
        Item? equippedDogtag,
        ref int total,
        int depth,
        ref bool depthExceeded)
    {
        if (slots == null)
            return;
        for (int i = 0; i < slots.Length; i++)
        {
            Item? child = slots[i]?.ContainedItem;
            if (child != null)
            {
                CountMatchingItem(child, condition, targetIsCategory, handbook, equippedDogtag, ref total, depth, ref depthExceeded);
                if (depthExceeded)
                    return;
            }
        }
    }

    private static void CountMatchingItemsInGrids(
        EFT.InventoryLogic.Grid[]? grids,
        ConditionFindItem condition,
        bool targetIsCategory,
        IBaseHandbook? handbook,
        Item? equippedDogtag,
        ref int total,
        int depth,
        ref bool depthExceeded)
    {
        if (grids == null)
            return;
        for (int i = 0; i < grids.Length; i++)
        {
            GridItemCollection? itemCol = grids[i]?.ItemCollection;
            if (itemCol?.Items == null || itemCol.Items.Count == 0)
                continue;
            foreach (Item child in itemCol.Items.Keys)
            {
                if (child != null)
                {
                    CountMatchingItem(child, condition, targetIsCategory, handbook, equippedDogtag, ref total, depth, ref depthExceeded);
                    if (depthExceeded)
                        return;
                }
            }
        }
    }

    private static void CountMatchingItemsInStackSlot(
        StackSlot? stackSlot,
        ConditionFindItem condition,
        bool targetIsCategory,
        IBaseHandbook? handbook,
        Item? equippedDogtag,
        ref int total,
        int depth,
        ref bool depthExceeded)
    {
        List<Item>? items = stackSlot?._items;
        if (items == null)
            return;
        for (int i = 0; i < items.Count; i++)
        {
            Item? child = items[i];
            if (child != null)
            {
                CountMatchingItem(child, condition, targetIsCategory, handbook, equippedDogtag, ref total, depth, ref depthExceeded);
                if (depthExceeded)
                    return;
            }
        }
    }

    private static bool MatchesFindItemCondition(
        Item item,
        ConditionFindItem condition,
        bool targetIsCategory,
        IBaseHandbook? handbook,
        Item? equippedDogtag)
    {
        // 1. CheckForValidParent
        if (item.CurrentAddress?.Container is StackSlot)
            return false;

        // 2. ContainsPass (pure read-only; checked early to reject ~99.9% of items before component/slot checks)
        string[] targets = condition.target;
        string stringTplId = item.StringTemplateId;
        bool matched = false;
        for (int i = 0; i < targets.Length; i++)
        {
            if (targets[i] == stringTplId)
            {
                matched = true;
                break;
            }
        }

        if (!matched)
        {
            if (!targetIsCategory || handbook == null)
                return false;

            MongoID tplId = item.TemplateId;
            for (int i = 0; i < targets.Length; i++)
            {
                if (handbook.IsChildOf(tplId, targets[i]))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
                return false;
        }

        // 3. FindInItemPass (onlyFoundInRaid -> MarkedAsSpawnedInSession)
        if (condition.onlyFoundInRaid && !IsMarkedAsSpawnedInSessionFast(item, 0))
            return false;

        // 4. CheckItemPredicate (durability, food/drink, medkit, resource, armor holder locked plates, dogtag)
        if (!CheckItemPredicateFast(condition, item, equippedDogtag))
            return false;

        // 5. VitalPartsAcceptable (CompoundItem && !(item is Mod) -> !MissingVitalParts.Any())
        if (item is CompoundItem compound && item is not Mod && HasMissingVitalPart(compound))
            return false;

        // 6. CheckRecodableComponent
        if (item is IRecodableItem recodable && recodable.IsEncoded() != condition.isEncoded)
            return false;

        return true;
    }

    private static bool CheckItemPredicateFast(ConditionFindItem condition, Item currentItem, Item? equippedDogtag)
    {
        float minDur = condition.minDurability;
        float maxDur = condition.maxDurability;
        if (minDur > 0f || maxDur > 0f)
        {
            if (currentItem.TryGetItemComponent<RepairableComponent>(out var repairable)
                && (repairable.Durability < minDur * (float)repairable.TemplateDurability / 100f
                    || repairable.Durability > maxDur * (float)repairable.TemplateDurability / 100f))
            {
                return false;
            }

            if (currentItem.TryGetItemComponent<FoodDrinkComponent>(out var foodDrink)
                && (foodDrink.HpPercent < minDur * foodDrink.MaxResource / 100f
                    || foodDrink.HpPercent > maxDur * foodDrink.MaxResource / 100f))
            {
                return false;
            }

            if (currentItem.TryGetItemComponent<MedKitComponent>(out var medKit)
                && (medKit.HpResource < minDur * (float)medKit.MaxHpResource / 100f
                    || medKit.HpResource > maxDur * (float)medKit.MaxHpResource / 100f))
            {
                return false;
            }

            if (currentItem.TryGetItemComponent<ResourceComponent>(out var resource)
                && (resource.Value < minDur * resource.MaxResource / 100f
                    || resource.Value > maxDur * resource.MaxResource / 100f))
            {
                return false;
            }

            if (currentItem.TryGetItemComponent<ArmorHolderComponent>(out var _))
            {
                float curDur = 0f;
                float maxDurSum = 0f;
                int durCount = 0;
                if (currentItem.TryGetItemComponent<RepairableComponent>(out var armorRepairable))
                {
                    curDur += armorRepairable.Durability;
                    maxDurSum += armorRepairable.MaxDurability;
                    durCount++;
                }

                // Exact zero-alloc match for ArmorHolderComponent.LockedArmorPlates.
                bool hasLockedPlates = false;
                if (currentItem is CompoundItem holderCompound && holderCompound.Slots != null)
                {
                    Slot[] slots = holderCompound.Slots;
                    for (int i = 0; i < slots.Length; i++)
                    {
                        Slot? slot = slots[i];
                        if (slot is ArmorSlot && slot.Locked && slot.ContainedItem is ArmorPlate plate)
                        {
                            hasLockedPlates = true;
                            if (plate.TryGetItemComponent<RepairableComponent>(out var plateRep))
                            {
                                curDur += plateRep.Durability;
                                maxDurSum += plateRep.MaxDurability;
                                durCount++;
                            }
                        }
                    }
                }

                if (!hasLockedPlates)
                {
                    return true;
                }

                if (durCount == 0)
                {
                    return false;
                }

                float pct = curDur / maxDurSum * 100f;
                if (pct < minDur || pct > maxDur)
                {
                    return false;
                }
            }
        }

        if (currentItem.TryGetItemComponent<DogtagComponent>(out var dogtag)
            && (dogtag == null || dogtag.Level < condition.dogtagLevel || equippedDogtag == currentItem))
        {
            return false;
        }

        return true;
    }

    private static bool IsMarkedAsSpawnedInSessionFast(Item item, int depth)
    {
        if (!item.SpawnedInSession)
            return false;
        if (item is not CompoundItem compound || depth >= MaxSlotDepth)
            return true;

        if (!AllSlotsSpawnedInSession(compound.Slots, depth + 1))
            return false;

        if (compound is Weapon weapon && !ChambersSpawnedInSession(weapon.Chambers, depth + 1))
            return false;
        if (compound is Launcher launcher && !ChambersSpawnedInSession(launcher.Chambers, depth + 1))
            return false;

        return true;
    }

    private static bool ChambersSpawnedInSession(Slot[]? chambers, int depth)
    {
        if (chambers == null)
            return true;
        for (int i = 0; i < chambers.Length; i++)
        {
            Item? child = chambers[i]?.ContainedItem;
            if (child != null && child.ImportantForCheckSpawnedInSession && !IsMarkedAsSpawnedInSessionFast(child, depth))
                return false;
        }
        return true;
    }

    private static bool AllSlotsSpawnedInSession(Slot[]? slots, int depth)
    {
        if (slots == null || depth > MaxSlotDepth)
            return true;
        for (int i = 0; i < slots.Length; i++)
        {
            Item? child = slots[i]?.ContainedItem;
            if (child == null)
                continue;
            if (child.ImportantForCheckSpawnedInSession && !IsMarkedAsSpawnedInSessionFast(child, depth))
                return false;
            if (child is ContainerCollection childCc && !AllCollectionSlotsSpawnedInSession(childCc, depth + 1))
                return false;
        }
        return true;
    }

    private static bool AllCollectionSlotsSpawnedInSession(ContainerCollection cc, int depth)
    {
        if (depth > MaxSlotDepth)
            return true;

        if (cc is Magazine magazine)
        {
            return magazine is not CylinderMagazine cylinder || AllSlotsSpawnedInSession(cylinder.Camoras, depth);
        }

        if (cc is SortingTable sortingTable)
        {
            Item? child = sortingTable.BuildSlot?.ContainedItem;
            if (child == null)
                return true;
            if (child.ImportantForCheckSpawnedInSession && !IsMarkedAsSpawnedInSessionFast(child, depth))
                return false;
            return child is not ContainerCollection childCc || AllCollectionSlotsSpawnedInSession(childCc, depth + 1);
        }

        if (cc is CompoundItem compound)
        {
            if (!AllSlotsSpawnedInSession(compound.Slots, depth))
                return false;
            if (compound is Weapon weapon && !AllSlotsSpawnedInSession(weapon.Chambers, depth))
                return false;
            if (compound is Launcher launcher && !AllSlotsSpawnedInSession(launcher.Chambers, depth))
                return false;
            return true;
        }

        if (cc is AmmoBox)
            return true;

        foreach (IContainer container in cc.Containers)
        {
            if (container is Slot slot && slot.ContainedItem is { } child)
            {
                if (child.ImportantForCheckSpawnedInSession && !IsMarkedAsSpawnedInSessionFast(child, depth))
                    return false;
                if (child is ContainerCollection childCc && !AllCollectionSlotsSpawnedInSession(childCc, depth + 1))
                    return false;
            }
        }

        return true;
    }

    private static bool HasMissingVitalPart(CompoundItem compound)
    {
        if (HasMissingVitalPartInSlots(compound.Slots, 0))
            return true;
        if (compound is Weapon weapon && HasMissingVitalPartInDirectSlots(weapon.Chambers))
            return true;
        if (compound is Launcher launcher && HasMissingVitalPartInDirectSlots(launcher.Chambers))
            return true;
        return false;
    }

    private static bool HasMissingVitalPartInDirectSlots(Slot[]? slots)
    {
        if (slots == null)
            return false;
        for (int i = 0; i < slots.Length; i++)
        {
            Slot? slot = slots[i];
            if (slot != null && slot.Required && slot.ContainedItem == null)
                return true;
        }
        return false;
    }

    private static bool HasMissingVitalPartInSlots(Slot[]? slots, int depth)
    {
        if (slots == null || depth > MaxSlotDepth)
            return false;
        for (int i = 0; i < slots.Length; i++)
        {
            Slot? slot = slots[i];
            if (slot == null)
                continue;
            Item? child = slot.ContainedItem;
            if (child == null)
            {
                if (slot.Required)
                    return true;
                continue;
            }
            if (child is ContainerCollection childCc && HasMissingVitalPartInCollection(childCc, depth + 1))
                return true;
        }
        return false;
    }

    private static bool HasMissingVitalPartInCollection(ContainerCollection cc, int depth)
    {
        if (depth > MaxSlotDepth)
            return false;

        if (cc is Magazine magazine)
        {
            return magazine is CylinderMagazine cylinder && HasMissingVitalPartInSlots(cylinder.Camoras, depth);
        }

        if (cc is SortingTable sortingTable)
        {
            Slot? buildSlot = sortingTable.BuildSlot;
            if (buildSlot == null)
                return false;
            if (buildSlot.ContainedItem == null)
                return buildSlot.Required;
            return buildSlot.ContainedItem is ContainerCollection nested && HasMissingVitalPartInCollection(nested, depth + 1);
        }

        if (cc is CompoundItem compound)
        {
            if (HasMissingVitalPartInSlots(compound.Slots, depth))
                return true;
            if (compound is Weapon weapon && HasMissingVitalPartInSlots(weapon.Chambers, depth))
                return true;
            if (compound is Launcher launcher && HasMissingVitalPartInSlots(launcher.Chambers, depth))
                return true;
            return false;
        }

        if (cc is AmmoBox)
            return false;

        foreach (IContainer container in cc.Containers)
        {
            if (container is Slot slot)
            {
                Item? child = slot.ContainedItem;
                if (child == null)
                {
                    if (slot.Required)
                        return true;
                }
                else if (child is ContainerCollection childCc && HasMissingVitalPartInCollection(childCc, depth + 1))
                {
                    return true;
                }
            }
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // 6b. OptimizeBotAndQuestAllocs: EnemyInfo.HaveNightVision()
    // -------------------------------------------------------------------------

    private static void EnableEnemyNightVisionFastPath(Harmony harmony)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(typeof(EnemyInfo), nameof(EnemyInfo.HaveNightVision), Type.EmptyTypes);
            MethodInfo? prefix = AccessTools.DeclaredMethod(typeof(FrameAllocOpt), nameof(EnemyInfoHaveNightVisionPrefix));
            if (target == null || prefix == null)
            {
                _log?.LogWarning("[FrameAllocOpt] EnemyInfo.HaveNightVision not found, skipping");
                return;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] EnemyInfo.HaveNightVision fast path skipped: {ex.Message}");
        }
    }

    private static bool EnemyInfoHaveNightVisionPrefix(EnemyInfo __instance, ref bool __result, bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotAndQuestAllocs)
            return true;

        try
        {
            Item? headwear = __instance.Person.AIData.Player.InventoryController.Inventory.Equipment
                .GetSlot(EquipmentSlot.Headwear).ContainedItem;
            __result = headwear is CompoundItem compound && HasNightVisionInMergedChildren(compound, 0);
            Interlocked.Increment(ref NightVisionChecksFast);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotAndQuestAllocs, ex, "EnemyInfo.HaveNightVision");
            return true;
        }
    }

    private static bool HasNightVisionInMergedChildren(Item item, int depth)
    {
        if (item.GetItemComponent<NightVisionComponent>() != null)
            return true;

        if (depth >= MaxContainerDepth || item is not ContainerCollection cc)
            return false;

        int nextDepth = depth + 1;

        if (cc is Magazine magazine)
        {
            StackSlot? cartridges = magazine.Cartridges;
            if (cartridges != null && cartridges.MergesWithChildren() && HasNightVisionInStackSlot(cartridges, nextDepth))
                return true;
            if (magazine is CylinderMagazine cylinder && HasNightVisionInSlots(cylinder.Camoras, nextDepth))
                return true;
            return false;
        }

        if (cc is SortingTable sortingTable)
        {
            if (HasNightVisionInGrids(sortingTable.Grids, nextDepth))
                return true;
            Slot? buildSlot = sortingTable.BuildSlot;
            return buildSlot != null && buildSlot.MergesWithChildren() && buildSlot.ContainedItem != null
                && HasNightVisionInMergedChildren(buildSlot.ContainedItem, nextDepth);
        }

        if (cc is CompoundItem compound)
        {
            if (HasNightVisionInSlots(compound.Slots, nextDepth))
                return true;
            if (HasNightVisionInGrids(compound.Grids, nextDepth))
                return true;
            if (compound is Weapon weapon && HasNightVisionInSlots(weapon.Chambers, nextDepth))
                return true;
            if (compound is Launcher launcher && HasNightVisionInSlots(launcher.Chambers, nextDepth))
                return true;
            return false;
        }

        if (cc is AmmoBox ammoBox)
        {
            StackSlot? cartridges = ammoBox.Cartridges;
            return cartridges != null && cartridges.MergesWithChildren() && HasNightVisionInStackSlot(cartridges, nextDepth);
        }

        foreach (IContainer container in cc.Containers)
        {
            if (container == null || !container.MergesWithChildren())
                continue;
            foreach (Item child in container.Items)
            {
                if (child != null && HasNightVisionInMergedChildren(child, nextDepth))
                    return true;
            }
        }

        return false;
    }

    private static bool HasNightVisionInSlots(Slot[]? slots, int depth)
    {
        if (slots == null)
            return false;
        for (int i = 0; i < slots.Length; i++)
        {
            Slot? slot = slots[i];
            if (slot == null || !slot.MergesWithChildren())
                continue;
            Item? child = slot.ContainedItem;
            if (child != null && HasNightVisionInMergedChildren(child, depth))
                return true;
        }
        return false;
    }

    private static bool HasNightVisionInGrids(EFT.InventoryLogic.Grid[]? grids, int depth)
    {
        if (grids == null)
            return false;
        for (int i = 0; i < grids.Length; i++)
        {
            EFT.InventoryLogic.Grid? grid = grids[i];
            if (grid == null || !grid.MergesWithChildren())
                continue;
            GridItemCollection? itemCol = grid.ItemCollection;
            if (itemCol?.Items == null || itemCol.Items.Count == 0)
                continue;
            foreach (Item child in itemCol.Items.Keys)
            {
                if (child != null && HasNightVisionInMergedChildren(child, depth))
                    return true;
            }
        }
        return false;
    }

    private static bool HasNightVisionInStackSlot(StackSlot stackSlot, int depth)
    {
        List<Item>? items = stackSlot._items;
        if (items == null)
            return false;
        for (int i = 0; i < items.Count; i++)
        {
            Item? child = items[i];
            if (child != null && HasNightVisionInMergedChildren(child, depth))
                return true;
        }
        return false;
    }

    // -------------------------------------------------------------------------
    // 6c. OptimizeBotAndQuestAllocs: ConditionCounterManager.Test(int, ConditionCheck[])
    // -------------------------------------------------------------------------

    private static void EnableConditionCounterTestFastPath(Harmony harmony)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(
                typeof(ConditionCounterManager),
                nameof(ConditionCounterManager.Test),
                new[] { typeof(int), typeof(ConditionCheck[]) });
            MethodInfo? prefix = AccessTools.DeclaredMethod(typeof(FrameAllocOpt), nameof(ConditionCounterManagerTestPrefix));
            if (target == null || prefix == null)
            {
                _log?.LogWarning("[FrameAllocOpt] ConditionCounterManager.Test(int, ConditionCheck[]) not found, skipping");
                return;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] ConditionCounterManager.Test fast path skipped: {ex.Message}");
        }
    }

    private static bool ConditionCounterManagerTestPrefix(
        ConditionCounterManager __instance,
        int valueToAdd,
        ConditionCheck[]? checks,
        bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotAndQuestAllocs)
            return true;
        if (checks == null)
            return true;

        try
        {
            if (valueToAdd == 0)
            {
                Interlocked.Increment(ref ConditionCounterTestsFast);
                return false;
            }

            List<TaskConditionCounter>? counters = __instance._counters;
            if (counters == null || counters.Count == 0)
            {
                Interlocked.Increment(ref ConditionCounterTestsFast);
                return false;
            }

            TaskConditionCounter? firstMatch = null;
            List<TaskConditionCounter>? multiMatches = null;
            int count = counters.Count;

            for (int i = 0; i < count; i++)
            {
                TaskConditionCounter counter = counters[i];
                if (counter.Template is ConditionCounterCreator creator
                    && creator.Conditions != null
                    && creator.Conditions.MatchIdentities(checks))
                {
                    if (firstMatch == null)
                    {
                        firstMatch = counter;
                    }
                    else
                    {
                        if (multiMatches == null)
                        {
                            multiMatches = new List<TaskConditionCounter>(4);
                            multiMatches.Add(firstMatch);
                        }
                        multiMatches.Add(counter);
                    }
                }
            }

            if (multiMatches != null)
            {
                for (int i = 0; i < multiMatches.Count; i++)
                {
                    ConditionCounterManager.Test(valueToAdd, multiMatches[i], checks);
                }
            }
            else if (firstMatch != null)
            {
                ConditionCounterManager.Test(valueToAdd, firstMatch, checks);
            }

            Interlocked.Increment(ref ConditionCounterTestsFast);
            return false;
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.OptimizeBotAndQuestAllocs, ex, "ConditionCounterManager.Test");
            return true;
        }
    }

    // -------------------------------------------------------------------------
    // 6d. OptimizeBotAndQuestAllocs: RollingMedian.get_Avarage()
    // -------------------------------------------------------------------------

    private static void EnableRollingMedianAverageFastPath(Harmony harmony)
    {
        try
        {
            MethodInfo? target = AccessTools.PropertyGetter(typeof(RollingMedian), nameof(RollingMedian.Avarage));
            MethodInfo? prefix = AccessTools.DeclaredMethod(typeof(FrameAllocOpt), nameof(RollingMedianAveragePrefix));
            if (target == null || prefix == null)
            {
                _log?.LogWarning("[FrameAllocOpt] RollingMedian.get_Avarage not found, skipping");
                return;
            }

            harmony.Patch(target, prefix: new HarmonyMethod(prefix));
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] RollingMedian.Avarage fast path skipped: {ex.Message}");
        }
    }

    private static bool RollingMedianAveragePrefix(RollingMedian __instance, ref float __result, bool __runOriginal)
    {
        if (!__runOriginal || !_initialized || !RuntimeGate.GateOptimizeBotAndQuestAllocs)
            return true;

        int count = __instance.bufferCount;
        if (count == 0)
        {
            __result = 0f;
            Interlocked.Increment(ref RollingMedianFast);
            return false;
        }

        if (__instance._dirty)
        {
            float[]? buf = __instance.buffer;
            if (buf == null)
                return true;

            // Match System.Linq.Enumerable.Sum(IEnumerable<float>) bit-for-bit:
            // accumulate in double, cast to float, then divide by (float)bufferCount.
            double sum = 0.0;
            for (int i = 0; i < buf.Length; i++)
            {
                sum += buf[i];
            }

            __instance._dirty = false;
            float avg = (float)sum / (float)count;
            __instance.cachedAvarage = avg;
            __result = avg;
        }
        else
        {
            __result = __instance.cachedAvarage;
        }

        Interlocked.Increment(ref RollingMedianFast);
        return false;
    }
}
