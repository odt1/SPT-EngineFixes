using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Koenigz.PerfectCulling;
using Koenigz.PerfectCulling.EFT;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityObject = UnityEngine.Object;

namespace EngineFixes.Systems;

/// <summary>
/// Streets of Tarkov omitted-glass culling fix (dormant on FIKA Headless and all other maps).
/// Propagates native <see cref="PerfectCullingBakeGroup"/> visibility of enclosing opaque references to glass panes
/// listed on <see cref="PerfectCullingCrossSceneContentMeshes.Windows"/> when no live <see cref="WindowsManager"/>
/// or FuckThisCulling Hi-Z culler owns them.
/// Ported from rootdarkarchon's SPT-FuckTheseFX (MIT).
/// </summary>
internal static class StreetsGlassCullingOpt
{
    private const string HiZCullingGuid = "com.rootdarkarchon.fuckthisculling";
    private const float AuditIntervalSec = 0.25f;
    private const double AuditBudgetMs = 0.1;

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _sceneSubscribed;
    private static bool _enabled;
    private static bool _pending;
    private static bool _managerPresent;
    private static bool _hiZPresent;
    private static float _scanAfter;
    private static float _scanDeadline;
    private static int _auditCursor;
    private static float _nextAuditAt;
    private static int _auditTurn;
    private static AbstractGame? _raid;
    private static GameWorld? _raidWorld;
    private static IEnumerator<bool>? _scan;
    private static GlassCullingParentIndex? _parentIndex;

    private static bool _hiZSettingResolved;
    private static ConfigEntry<bool>? _hiZCullingSetting;

    private static readonly List<GlassCullingFamily> Families = new();
    private static readonly Dictionary<PerfectCullingBakeGroup, List<GlassCullingFamily>> ByGroup = new();

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized || RuntimeGate.IsHeadless)
            return;

        _log = log;

        try
        {
            MethodInfo? mToggle = AccessTools.Method(typeof(PerfectCullingBakeGroup), nameof(PerfectCullingBakeGroup.Toggle));
            MethodInfo? mForceOff = AccessTools.Method(typeof(PerfectCullingBakeGroup), nameof(PerfectCullingBakeGroup.RuntimeSetForceRenderingOff));
            MethodInfo? mInit = AccessTools.Method(typeof(PerfectCullingBakeGroup), nameof(PerfectCullingBakeGroup.Init));
            if (mToggle == null || mForceOff == null || mInit == null)
            {
                RuntimeGate.MarkUnavailable(Settings.FixStreetsGlassCulling, "disabled: PerfectCullingBakeGroup methods not found");
                return;
            }

            var changed = new HarmonyMethod(typeof(StreetsGlassCullingOpt), nameof(GroupChangedPostfix));
            harmony.Patch(mToggle, postfix: changed);
            harmony.Patch(mForceOff, postfix: changed);
            harmony.Patch(mInit, prefix: new HarmonyMethod(typeof(StreetsGlassCullingOpt), nameof(GroupInitializingPrefix)));

            SceneManager.sceneLoaded += OnSceneLoaded;
            SceneManager.sceneUnloaded += OnSceneUnloaded;
            _sceneSubscribed = true;
            _initialized = true;

            if (Settings.DetailedPatchLogging.Value)
                log.LogInfo("[StreetsGlassCullingOpt] Initialized Streets glass culling hooks.");
        }
        catch (Exception ex)
        {
            RuntimeGate.Fail(Settings.FixStreetsGlassCulling, ex, nameof(Init));
        }
    }

    public static void Apply()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        if (!IsFeatureEnabled())
        {
            Suspend();
        }
    }

    public static void Tick()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        AbstractGame? currentRaid = Singleton<AbstractGame>.Instantiated ? Singleton<AbstractGame>.Instance : null;
        GameWorld? currentWorld = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        if (!ReferenceEquals(_raid, currentRaid) || !ReferenceEquals(_raidWorld, currentWorld))
        {
            Invalidate();
            _raid = currentRaid;
            _raidWorld = currentWorld;
        }

        // Poll native readiness so enabling during loading or FIKA Start Raid lobby never misses a one-shot event.
        bool ready = IsRaidReady(_raid, _raidWorld);
        bool requested = IsFeatureEnabled() && ready;
        bool manager = WindowsManager.Instance && WindowsManager.Instance.isActiveAndEnabled;
        bool hiZ = IsHiZCullingEnabled();

        if (_enabled != requested || _managerPresent != manager || _hiZPresent != hiZ)
        {
            _enabled = requested;
            _managerPresent = manager;
            _hiZPresent = hiZ;
            Invalidate();
            if (_enabled && _managerPresent)
                _log?.LogInfo("[StreetsGlassCullingOpt] Bypassed while WindowsManager is active.");
            else if (_enabled && _hiZPresent)
                _log?.LogInfo("[StreetsGlassCullingOpt] Bypassed while FuckThisCulling Hi-Z culling is enabled.");
        }

        if (!_enabled || _managerPresent || _hiZPresent)
            return;

        try
        {
            if (_pending && Time.realtimeSinceStartup >= _scanAfter)
            {
                // Avoid colliding with StaticLodCuller / ShadowCasterCuller raid-start warmup burst
                // (capped by _scanDeadline so Streets glass still builds even if a culler warmup is slow).
                bool cullersWarming = StaticLodCuller.IsPendingBuild || ShadowCasterCuller.IsWarmingUp;
                if (!cullersWarming || Time.realtimeSinceStartup >= _scanDeadline)
                {
                    _pending = false;
                    _scan = BuildAssociations();
                }
            }

            if (_scan != null)
            {
                // Amortized 2 ms discovery slices (native FindObjectsOfType calls themselves cannot be sliced).
                long start = Stopwatch.GetTimestamp();
                do
                {
                    if (!_scan.MoveNext())
                    {
                        _scan.Dispose();
                        _scan = null;
                        break;
                    }
                }
                while (((Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency) < 2d);
            }

            if (_scan == null && !_pending && Time.realtimeSinceStartup >= _nextAuditAt)
            {
                Maintain();
            }
        }
        catch (Exception ex)
        {
            Suspend();
            RuntimeGate.Fail(Settings.FixStreetsGlassCulling, ex, nameof(Tick));
        }
    }

    public static void OnRaidEnd()
    {
        if (!_initialized || RuntimeGate.IsHeadless)
            return;

        Suspend();
        _raid = null;
        _raidWorld = null;
    }

    public static void Shutdown()
    {
        _initialized = false;
        Suspend();

        if (_sceneSubscribed)
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneUnloaded -= OnSceneUnloaded;
            _sceneSubscribed = false;
        }

        _raid = null;
        _raidWorld = null;
        _hiZSettingResolved = false;
        _hiZCullingSetting = null;
        _log = null;
    }

    private static bool IsFeatureEnabled()
    {
        return RuntimeGate.IsRaidFeatureOn(Settings.EnableCullingAndShadows, Settings.FixStreetsGlassCulling);
    }

    private static bool IsHiZCullingEnabled()
    {
        if (!_hiZSettingResolved)
        {
            _hiZSettingResolved = true;
            if (Chainloader.PluginInfos.TryGetValue(HiZCullingGuid, out var info) && info.Instance != null)
            {
                info.Instance.Config.TryGetEntry("Controls", "EnableHiZCulling", out _hiZCullingSetting);
            }
        }

        return _hiZCullingSetting != null && _hiZCullingSetting.Value;
    }

    private static bool IsRaidReady(AbstractGame? game, GameWorld? world)
    {
        if (!game || !world || game!.GameType == EGameType.Hideout)
            return false;
        if (!string.Equals(world!.LocationId, "tarkovstreets", StringComparison.OrdinalIgnoreCase))
            return false;

        switch (game.Status)
        {
            case GameStatus.Running:
            case GameStatus.Runned:
            case GameStatus.Starting:
            case GameStatus.Started:
                break;
            default:
                return false;
        }

        // EFT attaches PlayerOwner after local-player creation; FIKA reaches this same state at Start Raid.
        if (game is BaseLocalGame<EftGamePlayerOwner> local)
        {
            EftGamePlayerOwner? owner = local.PlayerOwner;
            Player? player = owner ? owner!.Player : null;
            return player != null && ReferenceEquals(player.GameWorld, world);
        }

        return game.Status == GameStatus.Started;
    }

    private static void GroupChangedPostfix(PerfectCullingBakeGroup __instance)
    {
        if (!_initialized || !_enabled || _managerPresent || _hiZPresent || !IsFeatureEnabled())
            return;

        try
        {
            if (ByGroup.TryGetValue(__instance, out List<GlassCullingFamily>? affected))
            {
                for (int i = 0; i < affected.Count; i++)
                    affected[i].Apply(validate: false);
            }

            _parentIndex?.GroupChanged(__instance);
        }
        catch (Exception ex)
        {
            Suspend();
            RuntimeGate.Fail(Settings.FixStreetsGlassCulling, ex, nameof(GroupChangedPostfix));
        }
    }

    private static void GroupInitializingPrefix(PerfectCullingBakeGroup __instance)
    {
        if (!_initialized || !_enabled)
            return;

        // Runtime arrays are rebuilt by Init. Never retain associations across that boundary.
        Invalidate();
    }

    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => Invalidate();
    private static void OnSceneUnloaded(Scene scene) => Invalidate();

    private static void Suspend()
    {
        _enabled = false;
        Invalidate();
    }

    private static void Invalidate()
    {
        _scan?.Dispose();
        _scan = null;
        _parentIndex = null;

        for (int i = 0; i < Families.Count; i++)
            Families[i].Restore();

        Families.Clear();
        ByGroup.Clear();
        GlassCullingFamily.ClearScratch();
        _auditCursor = 0;
        _nextAuditAt = Time.realtimeSinceStartup + AuditIntervalSec;
        _auditTurn = 0;
        _pending = true;
        _scanAfter = Time.realtimeSinceStartup + 2f;
        _scanDeadline = _scanAfter + 25f;
    }

    private static void Maintain()
    {
        _nextAuditAt = Time.realtimeSinceStartup + AuditIntervalSec;
        long start = Stopwatch.GetTimestamp();
        int familyChecks = Math.Min(8, Families.Count);
        int referenceChecks = Math.Min(32, _parentIndex?.ReferenceCount ?? 0);

        do
        {
            if (familyChecks == 0 && referenceChecks == 0)
                break;

            bool familyTurn = (_auditTurn++ & 3) == 0;
            if (familyChecks > 0 && (familyTurn || referenceChecks == 0))
            {
                if (_auditCursor >= Families.Count)
                    _auditCursor = 0;
                Families[_auditCursor++].Apply(validate: true);
                familyChecks--;
            }
            else if (_parentIndex != null)
            {
                _parentIndex.AuditOne();
                referenceChecks--;
            }
        }
        while (((Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency) < AuditBudgetMs);
    }

    private static IEnumerator<bool> BuildAssociations()
    {
        var candidates = new Dictionary<LODGroup, HashSet<Renderer>>();
        var wanted = new HashSet<Renderer>();
        var members = new Dictionary<LODGroup, Renderer[]>();
        var owners = new Dictionary<Renderer, HashSet<PerfectCullingBakeGroup>>();
        var registered = new HashSet<Renderer>();
        int windows = 0;
        int noLod = 0;
        bool logDetail = Settings.DetailedPatchLogging.Value;
        Dictionary<string, int>? reasons = logDetail ? new Dictionary<string, int>() : null;

        foreach (PerfectCullingCrossSceneContentMeshes content in UnityObject.FindObjectsOfType<PerfectCullingCrossSceneContentMeshes>(true))
        {
            if (!content || content.Windows == null)
                continue;

            foreach (Renderer glass in content.Windows)
            {
                yield return true;
                if (!glass || !glass.gameObject.activeInHierarchy || !GlassCullingFamily.IsGlass(glass))
                    continue;

                windows++;
                LODGroup? lod = glass.GetComponentInParent<LODGroup>();
                if (!lod)
                {
                    noLod++;
                    continue;
                }

                if (!candidates.TryGetValue(lod!, out HashSet<Renderer>? set))
                    candidates.Add(lod!, set = new HashSet<Renderer>());
                set.Add(glass);
            }
        }

        foreach (KeyValuePair<LODGroup, HashSet<Renderer>> pair in candidates)
        {
            if (!pair.Key)
                continue;

            var set = new HashSet<Renderer>();
            foreach (LOD level in pair.Key.GetLODs())
            {
                if (level.renderers == null)
                    continue;
                foreach (Renderer renderer in level.renderers)
                {
                    if (renderer)
                    {
                        set.Add(renderer);
                        wanted.Add(renderer);
                    }
                }
            }

            members.Add(pair.Key, new List<Renderer>(set).ToArray());
            yield return true;
        }

        var assemblies = new Dictionary<LODGroup, GlassCullingResolver.Assembly>();
        var assemblyCache = new Dictionary<Transform, GlassCullingResolver.Assembly>();
        foreach (KeyValuePair<LODGroup, Renderer[]> pair in members)
        {
            if (!pair.Key)
                continue;

            bool hasReference = false;
            foreach (Renderer renderer in pair.Value)
            {
                if (GlassCullingFamily.HasOpaqueMaterial(renderer))
                {
                    hasReference = true;
                    break;
                }
            }

            if (hasReference)
                continue;

            Transform? parent = pair.Key.transform.parent;
            for (int depth = 0; depth < 2 && parent; depth++, parent = parent!.parent)
            {
                if (!assemblyCache.TryGetValue(parent!, out GlassCullingResolver.Assembly? assembly))
                {
                    assembly = new GlassCullingResolver.Assembly { Root = parent };
                    assemblyCache.Add(parent!, assembly);
                    foreach (bool step in GlassCullingResolver.InspectAssembly(assembly))
                        yield return step;
                }

                if (assembly.TooLarge)
                {
                    assemblies.Add(pair.Key, assembly);
                    break;
                }

                if (assembly.Peers.Length == 0)
                    continue;

                assemblies.Add(pair.Key, assembly);
                foreach (Renderer peer in assembly.Peers)
                    wanted.Add(peer);
                break;
            }

            yield return true;
        }

        var groups = new HashSet<PerfectCullingBakeGroup>();
        var controllers = new Dictionary<Transform, PerfectCullingCrossSceneGroup>();
        PerfectCullingCrossSceneGroup[] crossGroups =
            PerfectCullingCrossSceneGroup.AllCrossGroups != null && PerfectCullingCrossSceneGroup.AllCrossGroups.Count > 0
                ? PerfectCullingCrossSceneGroup.AllCrossGroups.ToArray()
                : UnityObject.FindObjectsOfType<PerfectCullingCrossSceneGroup>(true);
        for (int ci = 0; ci < crossGroups.Length; ci++)
        {
            PerfectCullingCrossSceneGroup controller = crossGroups[ci];
            if (!controller || controller.bakeGroups == null)
                continue;

            controllers[controller.transform] = controller;
            foreach (PerfectCullingBakeGroup group in controller.bakeGroups)
            {
                if (group != null)
                    groups.Add(group);
                yield return true;
            }
        }

        foreach (PerfectCullingCrossSceneContent content in UnityObject.FindObjectsOfType<PerfectCullingCrossSceneContent>(true))
        {
            if (!content || content.BakeGroups == null)
                continue;

            foreach (PerfectCullingBakeGroup group in content.BakeGroups)
            {
                if (group != null)
                    groups.Add(group);
                yield return true;
            }
        }

        foreach (PerfectCullingBakeGroup group in groups)
        {
            if (group.renderers != null)
            {
                foreach (Renderer renderer in group.renderers)
                {
                    if (renderer && wanted.Contains(renderer))
                        registered.Add(renderer);
                }
            }

            var data = group.RuntimeGroupData;
            int count = group.runtimeGroupDataSize;
            if (data != null && count >= 0 && count <= data.Length)
            {
                for (int i = 0; i < count; i++)
                {
                    Renderer? renderer = data[i].Renderer;
                    if (renderer)
                    {
                        if (wanted.Contains(renderer!))
                            registered.Add(renderer!);
                        if (!owners.TryGetValue(renderer!, out HashSet<PerfectCullingBakeGroup>? set))
                            owners.Add(renderer!, set = new HashSet<PerfectCullingBakeGroup>());
                        set.Add(group);
                    }

                    yield return true;
                }
            }

            yield return true;
        }

        var controlledObjects = new HashSet<GameObject>();
        foreach (CullingObject culler in UnityObject.FindObjectsOfType<CullingObject>(true))
        {
            if (culler._componentsToTurnOff != null)
            {
                foreach (Component component in culler._componentsToTurnOff)
                {
                    if (component is Renderer renderer && wanted.Contains(renderer))
                        registered.Add(renderer);
                }
            }

            if (culler._gameObjectsToTurnOff != null)
            {
                foreach (GameObject go in culler._gameObjectsToTurnOff)
                {
                    if (go)
                        controlledObjects.Add(go);
                }
            }

            yield return true;
        }

        int attached = 0;
        int suppressed = 0;
        var assigned = new HashSet<Renderer>();
        HashSet<LODGroup>? matchedLods = logDetail ? new HashSet<LODGroup>() : null;
        Dictionary<string, int>? kinds = logDetail ? new Dictionary<string, int>() : null;
        var unmatched = new List<GlassCullingParentIndex.Candidate>();

        foreach (KeyValuePair<LODGroup, HashSet<Renderer>> pair in candidates)
        {
            if (!pair.Key || !members.TryGetValue(pair.Key, out Renderer[]? familyMembers))
                continue;

            GlassCullingFamily? original = SelectFamily(pair.Key, pair.Value, familyMembers, owners, registered, controlledObjects, out _);
            if (original != null)
            {
                Register(original);
                suppressed += original.Apply(validate: true);
                foreach (Renderer glass in original.Glass)
                    assigned.Add(glass);
                attached += original.Glass.Length;
                if (kinds != null) Count(kinds, original.Kind, original.Glass.Length);
                matchedLods?.Add(pair.Key);
            }

            assemblies.TryGetValue(pair.Key, out GlassCullingResolver.Assembly? assembly);
            var parts = new Dictionary<Transform, List<GlassCullingFamily>>();
            foreach (Renderer glass in pair.Value)
            {
                if (!pair.Key)
                    break;
                if (!glass || assigned.Contains(glass))
                    continue;

                GlassCullingFamily? match = GlassCullingResolver.SelectAdditional(
                    pair.Key, glass, familyMembers, assembly, owners, registered, controlledObjects, out string reason);
                if (match == null)
                {
                    if (pair.Key
                        && pair.Key.enabled
                        && glass
                        && glass.transform.IsChildOf(pair.Key.transform)
                        && Array.IndexOf(familyMembers, glass) >= 0
                        && GlassCullingResolver.Eligible(glass, registered, controlledObjects))
                    {
                        unmatched.Add(new GlassCullingParentIndex.Candidate { Lod = pair.Key, Glass = glass, Reason = reason });
                    }
                    else if (reasons != null)
                    {
                        Count(reasons, reason, 1);
                    }
                }
                else
                {
                    assigned.Add(glass);
                    if (!parts.TryGetValue(match.Scope, out List<GlassCullingFamily>? list))
                        parts.Add(match.Scope, list = new List<GlassCullingFamily>());
                    list.Add(match);
                }

                yield return true;
            }

            if (!pair.Key)
                continue;

            foreach (List<GlassCullingFamily> part in parts.Values)
            {
                if (!pair.Key)
                    break;
                GlassCullingFamily first = part[0];
                var glassArr = new Renderer[part.Count];
                for (int i = 0; i < part.Count; i++)
                    glassArr[i] = part[i].Glass[0];

                var family = new GlassCullingFamily(pair.Key, first.Peers, glassArr, first.Owners, first.Scope, first.Kind);
                Register(family);
                suppressed += family.Apply(validate: true);
                attached += glassArr.Length;
                if (kinds != null) Count(kinds, family.Kind, glassArr.Length);
                matchedLods?.Add(pair.Key);
                yield return true;
            }

            yield return true;
        }

        if (unmatched.Count > 0)
        {
            _parentIndex = new GlassCullingParentIndex();
            foreach (bool step in _parentIndex.Build(unmatched, controllers, owners))
                yield return step;

            var parentFamilies = new Dictionary<LODGroup, Dictionary<GlassCullingParentScope, List<Renderer>>>();
            foreach (GlassCullingParentIndex.Candidate candidate in unmatched)
            {
                if (candidate.Match == null)
                {
                    if (reasons != null && candidate.Reason != null)
                        Count(reasons, candidate.Reason, 1);
                }
                else if (candidate.Glass && candidate.Lod && assigned.Add(candidate.Glass!))
                {
                    if (!parentFamilies.TryGetValue(candidate.Lod!, out Dictionary<GlassCullingParentScope, List<Renderer>>? scopes))
                        parentFamilies.Add(candidate.Lod!, scopes = new Dictionary<GlassCullingParentScope, List<Renderer>>());
                    if (!scopes.TryGetValue(candidate.Match, out List<Renderer>? glassList))
                        scopes.Add(candidate.Match, glassList = new List<Renderer>());
                    glassList.Add(candidate.Glass!);
                }

                yield return true;
            }

            foreach (KeyValuePair<LODGroup, Dictionary<GlassCullingParentScope, List<Renderer>>> lod in parentFamilies)
            {
                if (!lod.Key)
                    continue;
                foreach (KeyValuePair<GlassCullingParentScope, List<Renderer>> pair in lod.Value)
                {
                    GlassCullingParentScope parent = pair.Key;
                    if (!lod.Key || !parent.Root)
                        continue;
                    var family = new GlassCullingFamily(
                        lod.Key,
                        Array.Empty<Renderer>(),
                        pair.Value.ToArray(),
                        Array.Empty<PerfectCullingBakeGroup>(),
                        parent.Root,
                        "parent",
                        parent);
                    Register(family);
                    suppressed += family.Apply(validate: true);
                    attached += family.Glass.Length;
                    if (kinds != null) Count(kinds, family.Kind, family.Glass.Length);
                    matchedLods?.Add(lod.Key);
                    yield return true;
                }
            }
        }

        GlassCullingFamily.ClearScratch();
        _log?.LogInfo($"[StreetsGlassCullingOpt] Ready: {attached} glass renderers associated; {suppressed} initially suppressed.");
        if (logDetail && _log != null)
        {
            var nativeGroups = new HashSet<PerfectCullingBakeGroup>(ByGroup.Keys);
            if (_parentIndex != null)
                nativeGroups.UnionWith(_parentIndex.Groups);
            _log.LogInfo(
                $"[StreetsGlassCullingOpt] Detail: {attached} renderers in {Families.Count} associations / {matchedLods?.Count ?? 0} LOD families; " +
                $"candidates={windows}, noLOD={noLod}, nativeGroups={nativeGroups.Count}, parentScopes={_parentIndex?.ScopeCount ?? 0}.");
            if (kinds != null)
            {
                foreach (KeyValuePair<string, int> kind in kinds)
                    _log.LogInfo($"[StreetsGlassCullingOpt] Matched {kind.Key}={kind.Value}");
            }
            if (reasons != null)
            {
                foreach (KeyValuePair<string, int> reason in reasons)
                    _log.LogInfo($"[StreetsGlassCullingOpt] Skipped {reason.Key}={reason.Value}");
            }
        }
    }

    private static void Count(Dictionary<string, int> counts, string key, int value)
    {
        counts.TryGetValue(key, out int old);
        counts[key] = old + value;
    }

    private static void Register(GlassCullingFamily family)
    {
        Families.Add(family);
        if (family.Parent != null)
        {
            family.Parent.Families.Add(family);
            return;
        }

        foreach (PerfectCullingBakeGroup owner in family.Owners)
        {
            if (!ByGroup.TryGetValue(owner, out List<GlassCullingFamily>? list))
                ByGroup.Add(owner, list = new List<GlassCullingFamily>());
            list.Add(family);
        }
    }

    private static GlassCullingFamily? SelectFamily(
        LODGroup lod,
        HashSet<Renderer> candidates,
        Renderer[] members,
        Dictionary<Renderer, HashSet<PerfectCullingBakeGroup>> owners,
        HashSet<Renderer> registered,
        HashSet<GameObject> controlledObjects,
        out string reason)
    {
        reason = "inactive-LOD";
        if (!lod || !lod.enabled)
            return null;

        var peers = new List<Renderer>();
        HashSet<PerfectCullingBakeGroup>? common = null;
        foreach (Renderer renderer in members)
        {
            if (!GlassCullingFamily.IsOpaque(renderer))
                continue;
            if (!owners.TryGetValue(renderer, out HashSet<PerfectCullingBakeGroup>? set) || set.Count == 0)
            {
                reason = "opaque-peer-without-runtime-owner";
                return null;
            }
            if (common == null)
                common = set;
            else if (!GlassCullingFamily.SameOwners(common, set))
            {
                reason = "conflicting-native-owners";
                return null;
            }
            peers.Add(renderer);
        }

        if (peers.Count == 0 || common == null)
        {
            reason = "no-opaque-peer";
            return null;
        }

        Renderer[] peerArray = peers.ToArray();
        var glass = new List<Renderer>();
        foreach (Renderer renderer in members)
        {
            if (!candidates.Contains(renderer) || registered.Contains(renderer) || !GlassCullingFamily.IsGlass(renderer))
                continue;

            bool controlled = false;
            for (Transform? parent = renderer.transform; parent; parent = parent!.parent)
            {
                if (controlledObjects.Contains(parent!.gameObject))
                {
                    controlled = true;
                    break;
                }
            }

            if (!controlled && GlassCullingFamily.Encloses(peerArray, renderer))
                glass.Add(renderer);
        }

        reason = glass.Count == 0 ? "no-unowned-contained-glass" : "accepted";
        return glass.Count == 0
            ? null
            : new GlassCullingFamily(lod, peerArray, glass.ToArray(), new List<PerfectCullingBakeGroup>(common).ToArray());
    }

    private sealed class GlassCullingFamily
    {
        internal readonly LODGroup Lod;
        internal readonly Transform Scope;
        internal readonly string Kind;
        internal readonly Renderer[] Peers;
        internal readonly Renderer[] Glass;
        internal readonly PerfectCullingBakeGroup[] Owners;
        internal readonly GlassCullingParentScope? Parent;
        private readonly bool[] _forced;
        private bool[]? _excluded;
        private bool _retired;
        private bool _hasVisibility;
        private bool _lastHidden;
        private int _forcedCount;

        internal GlassCullingFamily(
            LODGroup lod,
            Renderer[] peers,
            Renderer[] glass,
            PerfectCullingBakeGroup[] owners,
            Transform? scope = null,
            string kind = "lod",
            GlassCullingParentScope? parent = null)
        {
            Lod = lod;
            Peers = peers;
            Glass = glass;
            Owners = owners;
            Scope = scope ? scope! : lod.transform;
            Kind = kind;
            Parent = parent;
            _forced = new bool[glass.Length];
        }

        private static readonly List<Material> SharedMaterialsScratch = new(8);
        private static readonly int PropFogSixGlass = Shader.PropertyToID("_FogSixGlass");
        private static readonly int PropTraceSixGameGlassCanary = Shader.PropertyToID("_GISixGameGlassCanary");

        internal static void ClearScratch() => SharedMaterialsScratch.Clear();

        private static bool IsGlassMaterial(Material? material)
        {
            if (!material || !material!.shader)
                return false;

            string name = material.shader.name;
            // Recognizes native Streets glass, FogSix's validated glass port, and TraceSix 1.2.0's
            // GiGameGlassShading port (swapped exclusively from those two shaders) across in-place swaps.
            return name == "Global Fog/Transparent Reflective Specular"
                || (name == "FogSix/Glass/Transparent Reflective Specular" && material.HasProperty(PropFogSixGlass))
                || material.HasProperty(PropTraceSixGameGlassCanary);
        }

        internal static bool IsGlass(Renderer? renderer)
        {
            if (!renderer || renderer is not MeshRenderer || renderer!.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                return false;

            SharedMaterialsScratch.Clear();
            renderer.GetSharedMaterials(SharedMaterialsScratch);
            if (SharedMaterialsScratch.Count == 0)
                return false;

            for (int i = 0; i < SharedMaterialsScratch.Count; i++)
            {
                if (!IsGlassMaterial(SharedMaterialsScratch[i]))
                    return false;
            }

            return true;
        }

        internal static bool IsOpaque(Renderer? renderer)
        {
            if (!renderer || renderer!.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                return false;

            SharedMaterialsScratch.Clear();
            renderer.GetSharedMaterials(SharedMaterialsScratch);
            if (SharedMaterialsScratch.Count == 0)
                return false;

            for (int i = 0; i < SharedMaterialsScratch.Count; i++)
            {
                Material mat = SharedMaterialsScratch[i];
                if (!mat || !mat.shader || mat.renderQueue > 2500 || IsGlassMaterial(mat))
                    return false;
            }

            return true;
        }

        internal static bool HasOpaqueMaterial(Renderer? renderer)
        {
            if (!renderer || renderer!.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                return false;

            SharedMaterialsScratch.Clear();
            renderer.GetSharedMaterials(SharedMaterialsScratch);
            for (int i = 0; i < SharedMaterialsScratch.Count; i++)
            {
                Material mat = SharedMaterialsScratch[i];
                if (mat && mat.shader && mat.renderQueue <= 2500 && !IsGlassMaterial(mat))
                    return true;
            }

            return false;
        }

        internal static bool Encloses(Renderer[] peers, Renderer? glass)
        {
            if (!glass || !TryBounds(peers, null, out Bounds bounds))
                return false;

            Bounds glassBounds = glass!.bounds;
            return bounds.Contains(glassBounds.min) && bounds.Contains(glassBounds.max);
        }

        private static bool TryBounds(Renderer[] peers, Transform? scope, out Bounds bounds)
        {
            bounds = default;
            if (peers.Length == 0)
                return false;

            bool first = true;
            for (int i = 0; i < peers.Length; i++)
            {
                Renderer peer = peers[i];
                if (!peer || (scope && !peer.transform.IsChildOf(scope!)))
                    return false;

                if (first)
                {
                    bounds = peer.bounds;
                    first = false;
                }
                else
                {
                    bounds.Encapsulate(peer.bounds);
                }
            }

            // 10 cm per side permits coplanar windows and floating point tolerance.
            bounds.Expand(0.2f);
            return true;
        }

        internal int Apply(bool validate)
        {
            if (_retired)
                return 0;
            if (!Lod || !Scope)
            {
                Retire();
                return 0;
            }
            if (!Lod.enabled || !Lod.gameObject.activeInHierarchy || !Scope.gameObject.activeInHierarchy)
            {
                Restore();
                return 0;
            }

            bool hidden = Parent == null || Parent.Hidden;
            if (Parent == null)
            {
                for (int i = 0; i < Peers.Length; i++)
                {
                    Renderer peer = Peers[i];
                    if (!peer || (validate && !peer.transform.IsChildOf(Scope)))
                    {
                        Retire();
                        return 0;
                    }

                    if (peer.gameObject.activeInHierarchy && peer.enabled && !peer.forceRenderingOff)
                        hidden = false;
                }
            }

            if (!validate && _hasVisibility && hidden == _lastHidden)
                return _forcedCount;

            _hasVisibility = true;
            _lastHidden = hidden;

            Bounds peerBounds = default;
            if (validate && hidden && Parent == null && !TryBounds(Peers, Scope, out peerBounds))
            {
                Retire();
                return 0;
            }

            int count = 0;
            for (int i = 0; i < Glass.Length; i++)
            {
                Renderer glass = Glass[i];
                if (!glass)
                    continue;

                if (_excluded != null && _excluded[i])
                {
                    Release(i);
                    continue;
                }

                // On hot PerfectCullingBakeGroup.Toggle flips (validate == false), geometry and parent
                // enclosure were already verified at build time and are re-checked periodically by Maintain(),
                // so skip expensive Transform.IsChildOf and Renderer.bounds world-AABB icalls here.
                bool suppress = hidden && glass.gameObject.activeInHierarchy;
                if (suppress && validate)
                {
                    bool valid = glass.transform.IsChildOf(Scope);
                    if (valid)
                    {
                        if (Parent != null)
                        {
                            valid = Parent.Contains(glass);
                        }
                        else
                        {
                            Bounds glassBounds = glass.bounds;
                            valid = peerBounds.Contains(glassBounds.min) && peerBounds.Contains(glassBounds.max);
                        }
                    }

                    if (!valid)
                    {
                        _excluded ??= new bool[Glass.Length];
                        _excluded[i] = true;
                        suppress = false;
                    }
                }

                if (suppress)
                {
                    if (!glass.forceRenderingOff)
                    {
                        glass.forceRenderingOff = true;
                        _forced[i] = true;
                    }

                    if (_forced[i])
                        count++;
                }
                else
                {
                    Release(i);
                }
            }

            _forcedCount = count;
            return count;
        }

        private void Release(int index)
        {
            if (_forced[index] && Glass[index])
                Glass[index].forceRenderingOff = false;
            _forced[index] = false;
        }

        internal void Restore()
        {
            for (int i = 0; i < Glass.Length; i++)
                Release(i);
            _forcedCount = 0;
            _hasVisibility = false;
        }

        internal void Retire()
        {
            Restore();
            _retired = true;
        }

        internal static bool SameOwners(HashSet<PerfectCullingBakeGroup>? a, HashSet<PerfectCullingBakeGroup>? b)
            => a != null && a.Count > 0 && b != null && a.SetEquals(b);
    }

    private static class GlassCullingResolver
    {
        internal sealed class Assembly
        {
            internal Transform? Root;
            internal Renderer[] Peers = Array.Empty<Renderer>();
            internal bool TooLarge;
        }

        internal static IEnumerable<bool> InspectAssembly(Assembly assembly)
        {
            var stack = new Stack<Transform>();
            var peers = new List<Renderer>();
            if (assembly.Root != null)
                stack.Push(assembly.Root);

            int nodes = 0;
            while (stack.Count > 0)
            {
                Transform node = stack.Pop();
                if (!node)
                    continue;

                if (++nodes > 128 || node.childCount > 128)
                {
                    assembly.TooLarge = true;
                    yield break;
                }

                foreach (Renderer renderer in node.GetComponents<Renderer>())
                {
                    if (GlassCullingFamily.HasOpaqueMaterial(renderer))
                    {
                        peers.Add(renderer);
                        if (peers.Count > 16)
                        {
                            assembly.TooLarge = true;
                            yield break;
                        }
                    }
                }

                for (int i = 0; i < node.childCount; i++)
                    stack.Push(node.GetChild(i));

                yield return true;
            }

            assembly.Peers = peers.ToArray();
        }

        internal static GlassCullingFamily? SelectAdditional(
            LODGroup lod,
            Renderer glass,
            Renderer[] members,
            Assembly? assembly,
            Dictionary<Renderer, HashSet<PerfectCullingBakeGroup>> owners,
            HashSet<Renderer> registered,
            HashSet<GameObject> controlledObjects,
            out string reason)
        {
            reason = "no-part-reference";
            if (!lod || !lod.enabled)
                return null;
            if (!Eligible(glass, registered, controlledObjects))
            {
                reason = "already-controlled-or-ineligible";
                return null;
            }
            if (!glass.transform.IsChildOf(lod.transform))
                return null;

            var anchors = new List<Renderer>();
            bool listed = false;
            foreach (Renderer renderer in members)
            {
                listed |= ReferenceEquals(renderer, glass);
                if (GlassCullingFamily.HasOpaqueMaterial(renderer))
                    anchors.Add(renderer);
            }

            if (!listed)
            {
                reason = "glass-not-in-LOD";
                return null;
            }

            if (anchors.Count > 0)
            {
                for (Transform? node = glass.transform; node; node = node!.parent)
                {
                    var peers = new List<Renderer>();
                    foreach (Renderer anchor in anchors)
                    {
                        if (anchor.transform == node || anchor.transform.parent == node)
                            peers.Add(anchor);
                    }

                    if (peers.Count > 0)
                        return Match(lod, glass, node!, peers.ToArray(), "part", owners, out reason);

                    if (node == lod.transform)
                        break;
                }

                return null;
            }

            if (assembly != null && assembly.TooLarge)
            {
                reason = "enclosing-hierarchy-search-limit";
                return null;
            }
            if (assembly == null || !assembly.Root || assembly.Peers.Length == 0)
                return null;
            if (!lod.transform.IsChildOf(assembly.Root!))
                return null;

            return Match(lod, glass, assembly.Root!, assembly.Peers, "assembly", owners, out reason);
        }

        private static GlassCullingFamily? Match(
            LODGroup lod,
            Renderer glass,
            Transform scope,
            Renderer[] peers,
            string kind,
            Dictionary<Renderer, HashSet<PerfectCullingBakeGroup>> owners,
            out string reason)
        {
            reason = "reference-without-runtime-owner";
            HashSet<PerfectCullingBakeGroup>? common = null;
            bool mixed = false;
            foreach (Renderer peer in peers)
            {
                if (!peer || !owners.TryGetValue(peer, out HashSet<PerfectCullingBakeGroup>? set) || set.Count == 0)
                    return null;
                if (common == null)
                    common = set;
                else if (!GlassCullingFamily.SameOwners(common, set))
                {
                    reason = "conflicting-part-owners";
                    return null;
                }
                mixed |= !GlassCullingFamily.IsOpaque(peer);
            }

            if (common == null)
                return null;
            if (!GlassCullingFamily.Encloses(peers, glass))
            {
                reason = "outside-reference-bounds";
                return null;
            }

            reason = "accepted";
            return new GlassCullingFamily(
                lod,
                peers,
                new[] { glass },
                new List<PerfectCullingBakeGroup>(common).ToArray(),
                scope,
                mixed ? kind + "-mixed" : kind);
        }

        internal static bool Eligible(Renderer glass, HashSet<Renderer> registered, HashSet<GameObject> controlledObjects)
        {
            if (!GlassCullingFamily.IsGlass(glass) || registered.Contains(glass))
                return false;

            for (Transform? parent = glass.transform; parent; parent = parent!.parent)
            {
                if (controlledObjects.Contains(parent!.gameObject))
                    return false;
            }

            return true;
        }
    }

    private sealed class GlassCullingParentScope
    {
        internal readonly Transform Root;
        internal readonly PerfectCullingCrossSceneGroup Controller;
        internal readonly List<Renderer> Anchors = new();
        internal readonly List<Renderer> Guards = new();
        internal readonly HashSet<PerfectCullingBakeGroup> Groups = new();
        internal readonly List<GlassCullingFamily> Families = new();
        internal Bounds Bounds;
        internal bool HasBounds;
        internal bool Bound;
        private bool _retired;
        private int _available;

        internal GlassCullingParentScope(Transform root, PerfectCullingCrossSceneGroup controller)
        {
            Root = root;
            Controller = controller;
        }

        internal bool Hidden => !_retired
            && _available == 0
            && Root
            && Controller
            && Root.gameObject.activeInHierarchy
            && Root.IsChildOf(Controller.transform);

        internal bool Contains(Renderer glass)
        {
            if (!glass || !HasBounds)
                return false;

            Bounds bounds = glass.bounds;
            Bounds box = Bounds;
            box.Expand(0.2f);
            return box.Contains(bounds.min) && box.Contains(bounds.max);
        }

        internal void Add(Renderer renderer, HashSet<PerfectCullingBakeGroup>? owners)
        {
            if (!renderer)
                return;

            if (owners == null || owners.Count == 0)
            {
                Guards.Add(renderer);
                return;
            }

            Anchors.Add(renderer);
            Groups.UnionWith(owners);
            if (!renderer.gameObject.activeInHierarchy)
                return;

            if (!HasBounds)
            {
                Bounds = renderer.bounds;
                HasBounds = true;
            }
            else
            {
                Bounds.Encapsulate(renderer.bounds);
            }
        }

        internal void AvailabilityChanged(int delta)
        {
            bool wasHidden = _available == 0;
            _available += delta;
            if (wasHidden != (_available == 0))
            {
                for (int i = 0; i < Families.Count; i++)
                    Families[i].Apply(validate: false);
            }
        }

        internal void Retire()
        {
            if (_retired)
                return;

            _retired = true;
            for (int i = 0; i < Families.Count; i++)
                Families[i].Retire();
        }
    }

    private sealed class GlassCullingParentIndex
    {
        internal sealed class Candidate
        {
            internal LODGroup? Lod;
            internal Renderer? Glass;
            internal string? Reason;
            internal GlassCullingParentScope? Match;
            internal readonly List<Transform> Chain = new();
        }

        private sealed class GroupAvailability
        {
            internal int Available;
            internal readonly List<GlassCullingParentScope> Scopes = new();

            internal void Change(int delta)
            {
                bool before = Available != 0;
                Available += delta;
                if (before != (Available != 0))
                {
                    int scopeDelta = Available != 0 ? 1 : -1;
                    for (int i = 0; i < Scopes.Count; i++)
                        Scopes[i].AvailabilityChanged(scopeDelta);
                }
            }
        }

        private sealed class Reference
        {
            internal Renderer? Renderer;
            internal Transform? Parent;
            internal Bounds Bounds;
            internal bool Available;
            internal readonly List<GlassCullingParentScope> Anchors = new();
            internal readonly List<GlassCullingParentScope> Guards = new();
            internal readonly List<GroupAvailability> Groups = new();

            internal void Read(bool validateBounds = true)
            {
                if (!Renderer || Renderer!.transform.parent != Parent)
                {
                    for (int i = 0; i < Anchors.Count; i++) Anchors[i].Retire();
                    for (int i = 0; i < Guards.Count; i++) Guards[i].Retire();
                    for (int i = 0; i < Groups.Count; i++)
                    {
                        List<GlassCullingParentScope> scopes = Groups[i].Scopes;
                        for (int j = 0; j < scopes.Count; j++)
                            scopes[j].Retire();
                    }
                    return;
                }

                if (validateBounds && Anchors.Count != 0)
                {
                    Bounds box = Renderer.bounds;
                    bool moved = (box.center - Bounds.center).sqrMagnitude > 0.000001f
                        || (box.size - Bounds.size).sqrMagnitude > 0.000001f;
                    for (int i = 0; i < Anchors.Count; i++)
                    {
                        GlassCullingParentScope scope = Anchors[i];
                        if (moved || !scope.Root || !Renderer.transform.IsChildOf(scope.Root))
                            scope.Retire();
                    }
                }

                bool current = IsAvailable(Renderer);
                if (current == Available)
                    return;

                Available = current;
                int delta = current ? 1 : -1;
                for (int i = 0; i < Guards.Count; i++) Guards[i].AvailabilityChanged(delta);
                for (int i = 0; i < Groups.Count; i++) Groups[i].Change(delta);
            }
        }

        private readonly Dictionary<Renderer, Reference> _references = new();
        private readonly List<Reference> _audit = new();
        private readonly HashSet<PerfectCullingBakeGroup> _watchedGroups = new();
        private readonly Dictionary<PerfectCullingBakeGroup, GroupAvailability> _groupAvailability = new();
        private int _cursor;

        internal int ScopeCount { get; private set; }
        internal int ReferenceCount => _audit.Count;
        internal IEnumerable<PerfectCullingBakeGroup> Groups => _watchedGroups;

        private static bool IsAvailable(Renderer? renderer) => renderer != null
            && renderer
            && renderer.gameObject.activeInHierarchy
            && renderer.enabled
            && !renderer.forceRenderingOff
            && renderer.shadowCastingMode != ShadowCastingMode.ShadowsOnly;

        internal IEnumerable<bool> Build(
            List<Candidate> candidates,
            Dictionary<Transform, PerfectCullingCrossSceneGroup> controllers,
            Dictionary<Renderer, HashSet<PerfectCullingBakeGroup>> owners)
        {
            var scopes = new Dictionary<Transform, GlassCullingParentScope>();
            var roots = new HashSet<Transform>();
            foreach (Candidate candidate in candidates)
            {
                if (!candidate.Glass)
                    continue;

                PerfectCullingCrossSceneGroup? controller = null;
                for (Transform? node = candidate.Glass!.transform; node; node = node!.parent)
                {
                    candidate.Chain.Add(node!);
                    if (controllers.TryGetValue(node!, out PerfectCullingCrossSceneGroup? found))
                    {
                        controller = found;
                        break;
                    }

                    yield return true;
                }

                if (!controller)
                {
                    candidate.Chain.Clear();
                    candidate.Reason = "no-parent-controller";
                    continue;
                }

                roots.Add(controller!.transform);
                foreach (Transform node in candidate.Chain)
                {
                    if (!scopes.ContainsKey(node))
                        scopes.Add(node, new GlassCullingParentScope(node, controller));
                    yield return true;
                }
            }

            var renderers = new List<Renderer>();
            foreach (Transform root in roots)
            {
                var stack = new Stack<KeyValuePair<Transform, int>>();
                stack.Push(new KeyValuePair<Transform, int>(root, -1));
                while (stack.Count > 0)
                {
                    KeyValuePair<Transform, int> visit = stack.Pop();
                    Transform node = visit.Key;
                    if (!node)
                        continue;

                    if (visit.Value == -1)
                    {
                        if (node != root && controllers.ContainsKey(node))
                            continue;

                        renderers.Clear();
                        node.GetComponents(renderers);
                        foreach (Renderer renderer in renderers)
                        {
                            if (GlassCullingFamily.HasOpaqueMaterial(renderer))
                            {
                                for (Transform? parent = node; parent && renderer; parent = parent!.parent)
                                {
                                    if (scopes.TryGetValue(parent!, out GlassCullingParentScope? scope))
                                    {
                                        owners.TryGetValue(renderer, out HashSet<PerfectCullingBakeGroup>? native);
                                        scope.Add(renderer, native);
                                    }

                                    if (parent == root)
                                        break;
                                    yield return true;
                                }
                            }

                            yield return true;
                        }

                        stack.Push(new KeyValuePair<Transform, int>(node, 0));
                    }
                    else if (visit.Value < node.childCount)
                    {
                        stack.Push(new KeyValuePair<Transform, int>(node, visit.Value + 1));
                        stack.Push(new KeyValuePair<Transform, int>(node.GetChild(visit.Value), -1));
                    }

                    yield return true;
                }
            }

            var bindings = new HashSet<GlassCullingParentScope>();
            foreach (Candidate candidate in candidates)
            {
                if (!candidate.Glass || !candidate.Lod)
                    continue;

                foreach (Transform node in candidate.Chain)
                {
                    GlassCullingParentScope scope = scopes[node];
                    if (!scope.Contains(candidate.Glass!))
                        continue;

                    candidate.Match = scope;
                    bindings.Add(scope);
                    break;
                }

                if (candidate.Match == null && candidate.Chain.Count > 0)
                    candidate.Reason = "outside-parent-reference-bounds";
                yield return true;
            }

            foreach (GlassCullingParentScope scope in bindings)
            {
                foreach (bool step in Bind(scope, owners))
                    yield return step;
                scope.Bound = true;
                ScopeCount++;
            }
        }

        private Reference GetReference(Renderer renderer, Dictionary<Renderer, HashSet<PerfectCullingBakeGroup>> owners)
        {
            if (owners.TryGetValue(renderer, out HashSet<PerfectCullingBakeGroup>? aliases))
                _watchedGroups.UnionWith(aliases);

            if (!_references.TryGetValue(renderer, out Reference? reference))
            {
                reference = new Reference
                {
                    Renderer = renderer,
                    Parent = renderer.transform.parent,
                    Bounds = renderer.bounds,
                    Available = IsAvailable(renderer),
                };
                _references.Add(renderer, reference);
                _audit.Add(reference);
            }
            else
            {
                reference.Read(validateBounds: false);
            }

            return reference;
        }

        private IEnumerable<bool> Bind(
            GlassCullingParentScope scope,
            Dictionary<Renderer, HashSet<PerfectCullingBakeGroup>> owners)
        {
            foreach (Renderer anchor in scope.Anchors)
            {
                if (!anchor)
                {
                    scope.Retire();
                    continue;
                }

                GetReference(anchor, owners).Anchors.Add(scope);
                yield return true;
            }

            foreach (Renderer guard in scope.Guards)
            {
                if (!guard)
                {
                    scope.Retire();
                    continue;
                }

                Reference reference = GetReference(guard, owners);
                reference.Guards.Add(scope);
                if (reference.Available)
                    scope.AvailabilityChanged(1);
                yield return true;
            }

            foreach (PerfectCullingBakeGroup group in scope.Groups)
            {
                _watchedGroups.Add(group);
                if (!_groupAvailability.TryGetValue(group, out GroupAvailability? availability))
                {
                    availability = new GroupAvailability();
                    var data = group.RuntimeGroupData;
                    int count = group.runtimeGroupDataSize;
                    if (data == null || count < 0 || count > data.Length)
                    {
                        scope.Retire();
                        yield break;
                    }

                    var members = new HashSet<Renderer>();
                    for (int i = 0; i < count; i++)
                    {
                        Renderer? renderer = data[i].Renderer;
                        if (renderer && renderer!.shadowCastingMode != ShadowCastingMode.ShadowsOnly && members.Add(renderer))
                        {
                            Reference reference = GetReference(renderer, owners);
                            reference.Groups.Add(availability);
                            if (reference.Available)
                                availability.Change(1);
                        }

                        yield return true;
                    }

                    _groupAvailability.Add(group, availability);
                }

                availability.Scopes.Add(scope);
                if (availability.Available != 0)
                    scope.AvailabilityChanged(1);
                yield return true;
            }

            scope.Anchors.Clear();
            scope.Guards.Clear();
        }

        internal void GroupChanged(PerfectCullingBakeGroup group)
        {
            if (!_watchedGroups.Contains(group))
                return;

            var data = group.RuntimeGroupData;
            int count = group.runtimeGroupDataSize;
            if (data == null || count < 0 || count > data.Length)
                return;

            for (int i = 0; i < count; i++)
            {
                Renderer? renderer = data[i].Renderer;
                if (renderer && _references.TryGetValue(renderer!, out Reference? reference))
                    reference.Read(validateBounds: false);
            }
        }

        internal void AuditOne()
        {
            if (_audit.Count == 0)
                return;
            if (_cursor >= _audit.Count)
                _cursor = 0;
            _audit[_cursor++].Read(validateBounds: true);
        }
    }
}
