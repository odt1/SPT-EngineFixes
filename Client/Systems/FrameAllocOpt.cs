using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.Security;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using EFT;
using EFT.Hideout;
using EFT.InventoryLogic;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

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
internal static class FrameAllocOpt
{
    private const int MaxSlotDepth = 16;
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
    internal static long CloudBuffersReused, ImprovementsSkipped, StencilDrawsFast, PlayerTicksFast;

    private static volatile bool _initialized;
    private static ManualLogSource? _log;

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

        _initialized = true;
    }

    public static void OnRaidEnd()
    {
        _cachedNoneStyle = null;
        _stencilSortedSnapshot.Clear();
        _stencilSortedVersion = -1;
        _cloudCache = new ConditionalWeakTable<CommandBufferManager, CloudManagerCache>();
    }

    public static void Shutdown()
    {
        _initialized = false;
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
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"[FrameAllocOpt] AmbientLight.DrawStencilShadow trim skipped: {ex.Message}");
        }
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
            || _ambientQuadMesh == null || _ambientClearStencilMat == null || _ambientWriteStencilMat == null)
        {
            return true;
        }

        var began = false;
        try
        {
            var removeList = getRemoveList(__instance);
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
                    ProcessStencilShadow(__instance, cmdBuf, _stencilSortedSnapshot[i], camPos, frustrumPlanes, removeList);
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
                    ProcessStencilShadow(__instance, cmdBuf, item, camPos, frustrumPlanes, removeList);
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
        Plane[] frustrumPlanes,
        List<UnityEngine.Object> removeList)
    {
        if ((bool)item && (bool)item.gameObject && item.isActiveAndEnabled)
        {
            if (!item.Renderer)
            {
                item.Awake();
            }

            if (GeometryUtility.TestPlanesAABB(frustrumPlanes, item.Bounds))
            {
                DrawStencilShadowUnitFast(instance, cmdBuf, item, camPos, disableColorPass: false);
            }
        }
        else
        {
            removeList.Add(item);
        }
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
        if (!ss.Culling.PassCulling((bounds.center - camPos).sqrMagnitude, out var fadeValue))
        {
            return false;
        }

        var quadMesh = _ambientQuadMesh!();
        var clearMat = _ambientClearStencilMat!(instance);
        var writeMat = _ambientWriteStencilMat!(instance);
        var renderer = ss.Renderer;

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

        return true;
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
}
