using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;

namespace EngineFixes.Systems;

/// <summary>
/// Keeps the loaded item database while the server's item list is unchanged
/// (<see cref="Settings.ReuseUnchangedItemDatabase"/>), ported from SPT Speedups and hardened for EngineFixes.
/// <para>After every raid <c>TarkovApplication.PrepareGameJob</c> asks for a new <c>ItemFactory</c>:
/// <c>ItemFactoryCreateOperation.PrepareItemTemplatesForItemFactory</c> starts <c>CreateItemFactory(backend, null)</c>,
/// which downloads and parses the whole <c>/client/items</c> list again. <c>CreateItemFactory</c> hands back the factory
/// it was given when the backend answers from its cache, but SPT never answers that way and the post-raid call passes no
/// factory.</para>
/// <para>At cold boot and on any vanilla reload, the already-fetched <c>/client/items</c> response text is fingerprinted
/// directly inside <c>HTTPTransportManager.ParseResponseToText</c> on EFT's background thread (zero duplicate cold-boot
/// download; falls back to a streaming HTTP fetch if that hook is inactive). On subsequent calls, a <c>Priority.Last</c>
/// skipping prefix on <c>PrepareItemTemplatesForItemFactory</c> streams <c>/client/items</c> directly through SPT's
/// underlying <see cref="HttpClient"/> with a real <see cref="CancellationToken"/> timeout, <c>responsecompressed: 0</c>
/// on loopback (streaming zlib inflate on remote hosts), and 64 KB chunked SHA-1 hashing (zero LOH allocations). When the
/// fingerprints match, <c>_itemFactoryCreationTask</c> completes with the loaded factory (clearing <c>_cachedItemNames</c>
/// and <c>_weaponBuildsStorage</c> for fresh-factory parity). Any change, error, timeout, or mid-check toggle falls back
/// cleanly to vanilla <c>CreateItemFactory</c>.</para>
/// Surgically disables SPT Speedups' (<c>com.kaz.speedups</c> / legacy GUIDs) overlapping <c>CreateItemFactory</c>
/// Harmony hooks in <c>Plugin.Start()</c> (and defensively on first use, with no <c>[BepInDependency]</c>) so
/// EngineFixes' hardened implementation owns item database reuse while SPT Speedups' non-overlapping Hand-in checks
/// remain active. Fails closed (yields) if unpatching fails.
/// </summary>
internal static class ItemDatabaseOpt
{
    /// <summary>Primary BepInEx GUID and Harmony id of SPT Speedups.</summary>
    internal const string SptSpeedupsGuid = "com.kaz.speedups";

    private const string LogTag = "[ItemDatabaseOpt]";
    private const string RequestHandlerType = "SPT.Common.Http.RequestHandler";
    private const string ItemsRoute = "/client/items";

    private static readonly byte[] EmptyJsonBytes = Encoding.UTF8.GetBytes("{}");
    private static readonly object ObserveLock = new();

    private static Harmony? _harmony;
    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _patched;
    private static bool _yieldedToSpeedups;
    private static bool _wasOn;
    private static volatile bool _on;
    private static volatile bool _checkStopped;

    private static Func<CancellationToken, Task<string?>>? _fetchFingerprint;

    // Monotonic main-thread operation generation (guards against overlapping PrepareItemTemplatesForItemFactory calls).
    private static int _opGeneration;
    // Incremented whenever the setting turns OFF (cancels an in-flight ReuseOrLoadAsync without discarding a valid
    // cached fingerprint during a mid-raid A/B toggle).
    private static int _disableEpoch;

    // Fingerprint captured directly from EFT's own /client/items ParseResponseToText on a background thread.
    private static int _awaitingObservedGen;
    private static int _observedGen;
    private static string? _observedFingerprint;
    private static bool _missedVanillaObservation;

    // Active cancellation token for an in-flight post-raid fingerprint check so toggle-OFF, supersede,
    // or Shutdown cancels immediately instead of waiting up to FingerprintTimeoutMs.
    private static CancellationTokenSource? _activeCheckCts;

    // Fingerprint of the list behind the factory the game holds. Compared and replaced on the main thread only; a load
    // started anywhere else or while disabled clears it.
    private static volatile Task<string?>? _loadedFingerprint;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _initialized = true;
        _harmony = harmony;
        _log = log;
        _patched = false;
        _yieldedToSpeedups = false;
        _wasOn = false;
        _fetchFingerprint = null;
        _opGeneration = 0;
        Interlocked.Exchange(ref _disableEpoch, 0);
        ForgetAll();

        try
        {
            Install(harmony);
            _patched = true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"{LogTag} Item database reuse unavailable, vanilla behavior kept: {ex.Message}");
            RuntimeGate.MarkUnavailable(Settings.ReuseUnchangedItemDatabase, "disabled: item database targets not found");
        }

        Apply();

        if (Settings.DetailedPatchLogging.Value)
            log.LogInfo($"{LogTag} Installed item database reuse={_patched}.");
    }

    /// <summary>
    /// Surgically unpatches SPT Speedups' overlapping <c>CreateItemFactory</c> hooks after all plugins have run
    /// <c>Awake()</c>, without declaring a BepInEx dependency and without touching SPT Speedups' Hand-in hooks.
    /// Fails closed (yields EngineFixes' toggle) if a Speedups hook cannot be removed.
    /// </summary>
    public static (int RemovedHooks, bool Clear) DisableOverlappingSpeedupsHooks()
    {
        if (!_initialized || !_patched || _harmony == null)
            return (0, true);

        int removed = 0;
        try
        {
            MethodInfo?[] targets =
            {
                AccessTools.Method(
                    typeof(ItemFactoryCreateOperation),
                    nameof(ItemFactoryCreateOperation.CreateItemFactory),
                    new[] { typeof(IClientBackEnd<IEftSession>), typeof(ItemFactory) }),
                AccessTools.Method(
                    typeof(ItemFactoryCreateOperation),
                    nameof(ItemFactoryCreateOperation.CreateItemFactory),
                    new[] { typeof(IBackendSession), typeof(ItemFactory) }),
            };

            for (int i = 0; i < targets.Length; i++)
            {
                MethodInfo? target = targets[i];
                if (target == null)
                    continue;

                Patches? info = Harmony.GetPatchInfo(target);
                if (info == null)
                    continue;

                List<string>? toRemove = null;
                foreach (string owner in info.Owners)
                {
                    if (!ItemDatabasePolicy.IsSpeedupsHarmonyOwner(owner))
                        continue;
                    (toRemove ??= new List<string>(2)).Add(owner);
                }

                if (toRemove == null)
                    continue;

                for (int j = 0; j < toRemove.Count; j++)
                {
                    _harmony.Unpatch(target, HarmonyPatchType.All, toRemove[j]);
                    removed++;
                }

                Patches? after = Harmony.GetPatchInfo(target);
                if (after != null)
                {
                    foreach (string owner in after.Owners)
                    {
                        if (ItemDatabasePolicy.IsSpeedupsHarmonyOwner(owner))
                        {
                            _log?.LogWarning($"{LogTag} Could not remove overlapping SPT Speedups hook ({owner}) from {target.Name}; yielding to avoid conflict.");
                            YieldToSpeedups("disabled: could not unpatch SPT Speedups");
                            return (removed, false);
                        }
                    }
                }
            }

            return (removed, true);
        }
        catch (Exception ex)
        {
            _log?.LogWarning($"{LogTag} Error while removing overlapping SPT Speedups hooks; yielding to avoid conflict: {ex.Message}");
            YieldToSpeedups("disabled: could not unpatch SPT Speedups");
            return (removed, false);
        }
    }

    public static void Apply()
    {
        if (!_initialized)
            return;

        bool on = _patched
            && !_yieldedToSpeedups
            && RuntimeGate.IsGlobalFeatureOn(Settings.EnableLoadingAndSpawnOpt, Settings.ReuseUnchangedItemDatabase);

        if (!on)
        {
            // Cancel any in-flight check immediately, but keep _loadedFingerprint/_observedFingerprint so mid-raid A/B
            // toggles ("Disable all fixes" ON -> OFF) do not force a slow reload when no item database load happened while OFF.
            Interlocked.Increment(ref _disableEpoch);
            CancelActiveCheck();
        }
        else if (!_wasOn)
        {
            // Toggling OFF -> ON re-arms after a prior timeout or transient fetch failure.
            _checkStopped = false;
        }

        _wasOn = on;
        _on = on;
    }

    public static void Shutdown()
    {
        _on = false;
        _wasOn = false;
        _patched = false;
        _yieldedToSpeedups = false;
        _harmony = null;
        _fetchFingerprint = null;
        _opGeneration++;
        Interlocked.Increment(ref _disableEpoch);
        CancelActiveCheck();
        ForgetAll();
        _log = null;
        _initialized = false;
    }

    /// <summary>
    /// Called from <see cref="JsonPerfOpt"/>'s <c>HTTPTransportManager.ParseResponseToText</c> postfix on EFT's
    /// background worker thread when <c>BackendMethod == "/client/items"</c>. Captures the exact fingerprint of the
    /// payload EFT is about to deserialize without issuing a duplicate cold-boot HTTP request.
    /// </summary>
    internal static void ObserveVanillaItemsResponse(string? responseText)
    {
        int awaitingGen = Volatile.Read(ref _awaitingObservedGen);
        if (awaitingGen == 0 || !_on || string.IsNullOrEmpty(responseText))
            return;

        try
        {
            string? fp = ItemDatabasePolicy.FingerprintUtf8String(responseText);
            if (fp == null)
                return;

            lock (ObserveLock)
            {
                if (Volatile.Read(ref _awaitingObservedGen) == awaitingGen)
                {
                    _observedFingerprint = fp;
                    _observedGen = awaitingGen;
                    Volatile.Write(ref _awaitingObservedGen, 0);
                }
            }
        }
        catch
        {
            // Observation is best-effort; if it ever fails, post-raid simply reloads once and re-arms cleanly.
        }
    }

    private static void YieldToSpeedups(string reason)
    {
        _yieldedToSpeedups = true;
        _on = false;
        _wasOn = false;
        Interlocked.Increment(ref _disableEpoch);
        CancelActiveCheck();
        ForgetAll();
        RuntimeGate.MarkUnavailable(Settings.ReuseUnchangedItemDatabase, reason);
    }

    private static void CancelActiveCheck()
    {
        CancellationTokenSource? active = Interlocked.Exchange(ref _activeCheckCts, null);
        if (active != null)
        {
            try { active.Cancel(); } catch { }
        }
    }

    private static void ForgetAll()
    {
        _loadedFingerprint = null;
        _checkStopped = false;
        _missedVanillaObservation = false;
        ClearObservation();
    }

    private static void ClearObservation()
    {
        Volatile.Write(ref _awaitingObservedGen, 0);
        lock (ObserveLock)
        {
            _observedGen = 0;
            _observedFingerprint = null;
        }
    }

    private static void ClearObservationIfGen(int expectedGen)
    {
        lock (ObserveLock)
        {
            if (Volatile.Read(ref _awaitingObservedGen) == expectedGen)
                Volatile.Write(ref _awaitingObservedGen, 0);
            if (_observedGen == expectedGen)
            {
                _observedGen = 0;
                _observedFingerprint = null;
            }
        }
    }

    private static void ArmVanillaObservation(int opGen)
    {
        lock (ObserveLock)
        {
            _observedGen = 0;
            _observedFingerprint = null;
            Volatile.Write(ref _awaitingObservedGen, opGen);
        }
    }

    private static string? TryTakeObservedFingerprint(int expectedGen)
    {
        lock (ObserveLock)
        {
            if (_observedGen == expectedGen && !string.IsNullOrEmpty(_observedFingerprint))
            {
                string fp = _observedFingerprint!;
                _observedGen = 0;
                _observedFingerprint = null;
                Volatile.Write(ref _awaitingObservedGen, 0);
                return fp;
            }
        }
        return null;
    }

    private static Task<string?>? ResolveLoadedFingerprint(int prevGen)
    {
        Task<string?>? existing = _loadedFingerprint;
        if (existing != null)
            return existing;

        string? observed = TryTakeObservedFingerprint(prevGen);
        if (observed != null)
        {
            Task<string?> completed = Task.FromResult<string?>(observed);
            _loadedFingerprint = completed;
            return completed;
        }

        return null;
    }

    private static void Install(Harmony harmony)
    {
        Type[] signature = { typeof(IClientBackEnd<IEftSession>), typeof(ItemFactory) };
        MethodInfo prepare = AccessTools.Method(
                typeof(ItemFactoryCreateOperation), nameof(ItemFactoryCreateOperation.PrepareItemTemplatesForItemFactory), signature)
            ?? throw new MissingMethodException("ItemFactoryCreateOperation.PrepareItemTemplatesForItemFactory(IClientBackEnd<IEftSession>, ItemFactory)");
        MethodInfo create = AccessTools.Method(
                typeof(ItemFactoryCreateOperation), nameof(ItemFactoryCreateOperation.CreateItemFactory), signature)
            ?? throw new MissingMethodException("ItemFactoryCreateOperation.CreateItemFactory(IClientBackEnd<IEftSession>, ItemFactory)");
        FieldInfo creationTask = AccessTools.Field(typeof(ItemFactoryCreateOperation), nameof(ItemFactoryCreateOperation._itemFactoryCreationTask))
            ?? throw new MissingFieldException(nameof(ItemFactoryCreateOperation), nameof(ItemFactoryCreateOperation._itemFactoryCreationTask));

        ParameterInfo[] parameters = prepare.GetParameters();
        if (!prepare.IsStatic || prepare.ReturnType != typeof(Task)
            || parameters[0].Name != "backendSession" || parameters[1].Name != "itemFactory"
            || !create.IsStatic || create.ReturnType != typeof(Task<ItemFactory>)
            || !creationTask.IsStatic || creationTask.FieldType != typeof(Task<ItemFactory>))
        {
            throw new MissingMethodException("ItemFactoryCreateOperation item factory creation shape changed");
        }

        harmony.Patch(
            prepare,
            prefix: new HarmonyMethod(typeof(ItemDatabaseOpt), nameof(PrepareItemTemplatesPrefix)) { priority = Priority.Last });
    }

    /// <summary>
    /// Runs once on the main thread on the first item database load. SPT's HTTP client is bound here rather than in
    /// <see cref="Init"/> because <c>spt-common</c> is a plain library that loads on demand, and reading
    /// <c>RequestHandler.HttpClient</c> on the main thread guarantees <c>RequestHandler</c>'s static constructor runs
    /// safely on the main thread.
    /// </summary>
    private static bool TryArm()
    {
        try
        {
            // Defensive check in case PrepareItemTemplatesForItemFactory ever runs before Plugin.Start().
            (_, bool clear) = DisableOverlappingSpeedupsHooks();
            if (!clear)
                return false;

            _fetchFingerprint = BindStreamingFetch();
            return true;
        }
        catch (Exception ex)
        {
            _on = false;
            _patched = false;
            _log?.LogWarning($"{LogTag} SPT HTTP client unavailable, vanilla item database loading kept: {ex.Message}");
            RuntimeGate.MarkUnavailable(Settings.ReuseUnchangedItemDatabase, "disabled: SPT HTTP client not found");
            return false;
        }
    }

    private static Func<CancellationToken, Task<string?>> BindStreamingFetch()
    {
        Type handler = AccessTools.TypeByName(RequestHandlerType)
            ?? throw new TypeLoadException(RequestHandlerType);
        FieldInfo clientField = AccessTools.DeclaredField(handler, "HttpClient")
            ?? throw new MissingFieldException(RequestHandlerType, "HttpClient");
        if (!clientField.IsStatic)
            throw new MissingFieldException(RequestHandlerType, "static HttpClient");

        object sptClient = clientField.GetValue(null)
            ?? throw new InvalidOperationException("RequestHandler.HttpClient is not set");

        bool isLocal = false;
        FieldInfo? isLocalField = AccessTools.DeclaredField(handler, "IsLocal");
        if (isLocalField != null && isLocalField.IsStatic && isLocalField.FieldType == typeof(bool))
            isLocal = (bool)isLocalField.GetValue(null);

        PropertyInfo? httpClientProp = AccessTools.DeclaredProperty(clientField.FieldType, "HttpClient");
        MethodInfo? createReqMethod = AccessTools.DeclaredMethod(
            clientField.FieldType, "CreateNewHttpRequest", new[] { typeof(HttpMethod), typeof(string) });

        if (httpClientProp != null
            && httpClientProp.PropertyType == typeof(HttpClient)
            && createReqMethod != null
            && !createReqMethod.IsStatic
            && createReqMethod.ReturnType == typeof(HttpRequestMessage))
        {
            var httpClient = (HttpClient?)httpClientProp.GetValue(sptClient, null)
                ?? throw new InvalidOperationException("SPT.Common.Http.Client.HttpClient is null");
            var createRequest = (Func<HttpMethod, string, HttpRequestMessage>)Delegate.CreateDelegate(
                typeof(Func<HttpMethod, string, HttpRequestMessage>), sptClient, createReqMethod);

            return async ct =>
            {
                using HttpRequestMessage request = createRequest(HttpMethod.Post, ItemsRoute);
                request.Headers.TryAddWithoutValidation("requestcompressed", "0");
                if (isLocal)
                    request.Headers.TryAddWithoutValidation("responsecompressed", "0");
                request.Content = new ByteArrayContent(EmptyJsonBytes);

                using HttpResponseMessage response = await httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.StatusCode}");

                using Stream stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                // Mono's DeflateStream.ReadAsync falls back to blocking native ReadZStream and ignores ct;
                // disposing the response on cancellation closes the underlying socket stream immediately.
                using CancellationTokenRegistration cancelReg = ct.Register(
                    static s =>
                    {
                        try { ((IDisposable)s!).Dispose(); } catch { }
                    },
                    response);
                return await ItemDatabasePolicy.FingerprintHttpStreamAsync(stream, ct).ConfigureAwait(false);
            };
        }

        // Fallback to PostAsync(string, byte[], bool) if SPT.Common's internal Client shape ever changes.
        MethodInfo post = AccessTools.DeclaredMethod(clientField.FieldType, "PostAsync", new[] { typeof(string), typeof(byte[]), typeof(bool) })
            ?? throw new MissingMethodException(clientField.FieldType.FullName, "PostAsync(string, byte[], bool)");
        if (post.IsStatic || post.ReturnType != typeof(Task<byte[]>))
            throw new MissingMethodException("Task<byte[]> RequestHandler.HttpClient.PostAsync(string, byte[], bool)");

        var postAsync = (Func<string, byte[], bool, Task<byte[]>>)Delegate.CreateDelegate(
            typeof(Func<string, byte[], bool, Task<byte[]>>), sptClient, post);
        return async _ => ItemDatabasePolicy.Fingerprint(await postAsync(ItemsRoute, EmptyJsonBytes, true).ConfigureAwait(false));
    }

    private static bool PrepareItemTemplatesPrefix(
        IClientBackEnd<IEftSession> backendSession, ItemFactory? itemFactory, bool __runOriginal, ref Task __result)
    {
        if (!__runOriginal)
            return false;

        int prevGen = _opGeneration;
        int opGen = ++_opGeneration;
        CancelActiveCheck();

        if (!_on || _checkStopped)
        {
            // A vanilla load runs unseen here, so any previous fingerprint no longer describes the loaded factory.
            _loadedFingerprint = null;
            ClearObservation();
            return true;
        }

        if (!RuntimeGate.IsMainThread || SynchronizationContext.Current == null)
        {
            // The check must resume on the main thread; without a context back there, load unseen.
            _loadedFingerprint = null;
            ClearObservation();
            return true;
        }

        try
        {
            if (_fetchFingerprint == null && !TryArm())
            {
                _loadedFingerprint = null;
                ClearObservation();
                return true;
            }

            ItemFactory? loaded = itemFactory ?? (Singleton<ItemFactory>.Instantiated ? Singleton<ItemFactory>.Instance : null);
            Task<string?>? loadedFingerprint = ResolveLoadedFingerprint(prevGen);
            if (loaded?.ItemTemplates == null || loadedFingerprint == null)
            {
                // If we armed vanilla observation on the previous load and EFT successfully produced a loaded
                // factory without ParseResponseToText firing for /client/items (e.g. non-standard proxy or cache),
                // fall back to a bounded streaming fetch so subsequent post-raid checks still reuse cleanly.
                if (loaded?.ItemTemplates != null && prevGen > 0 && Volatile.Read(ref _awaitingObservedGen) == prevGen)
                    _missedVanillaObservation = true;

                // Nothing to compare with yet (cold boot or first load after toggling ON): let vanilla load the list.
                // When ParseResponseToText is hooked, observe EFT's own /client/items response directly (zero extra HTTP);
                // otherwise fall back to a bounded streaming fetch alongside vanilla.
                _loadedFingerprint = null;
                if (JsonPerfOpt.ParseResponseHooked && !_missedVanillaObservation)
                {
                    ArmVanillaObservation(opGen);
                }
                else
                {
                    ClearObservation();
                    _loadedFingerprint = StartBoundedFingerprintTask();
                }
                return true;
            }

            ClearObservation();
            int disableEpoch = Volatile.Read(ref _disableEpoch);
            ItemFactoryCreateOperation._itemFactoryCreationTask = ReuseOrLoadAsync(
                backendSession, loaded, itemFactory, loadedFingerprint, opGen, disableEpoch);
            __result = Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            _on = false;
            ForgetAll();
            RuntimeGate.Fail(Settings.ReuseUnchangedItemDatabase, ex, nameof(PrepareItemTemplatesPrefix));
            return true;
        }
    }

    private static async Task<ItemFactory> ReuseOrLoadAsync(
        IClientBackEnd<IEftSession> backendSession,
        ItemFactory loaded,
        ItemFactory? passed,
        Task<string?> loadedFingerprint,
        int opGen,
        int disableEpoch)
    {
        long started = Stopwatch.GetTimestamp();
        string? loadedValue = null;
        string? serverValue = null;
        string? failure = null;

        Func<CancellationToken, Task<string?>> fetch = _fetchFingerprint!;
        using var cts = new CancellationTokenSource(ItemDatabasePolicy.FingerprintTimeoutMs);
        CancellationTokenSource? prevCts = Interlocked.Exchange(ref _activeCheckCts, cts);
        if (prevCts != null)
        {
            try { prevCts.Cancel(); } catch { }
        }

        Task<string?> serverTask = Task.Run(() => fetch(cts.Token));
        Observe(serverTask);

        try
        {
            Task<string?[]> both = Task.WhenAll(loadedFingerprint, serverTask);
            Task delay = Task.Delay(ItemDatabasePolicy.FingerprintTimeoutMs, cts.Token);
            Observe(delay);
            if (await Task.WhenAny(both, delay) == both)
            {
                cts.Cancel();
                string?[] values = await both;
                loadedValue = values[0];
                serverValue = values[1];
            }
            else
            {
                cts.Cancel();
                Observe(both);
                failure = $"no answer from the server within {ItemDatabasePolicy.FingerprintTimeoutMs / 1000} s";
            }
        }
        catch (OperationCanceledException)
        {
            failure = $"no answer from the server within {ItemDatabasePolicy.FingerprintTimeoutMs / 1000} s";
        }
        catch (Exception ex)
        {
            failure = ex.GetBaseException().Message;
        }
        finally
        {
            Interlocked.CompareExchange(ref _activeCheckCts, null, cts);
        }

        // Back on the main thread: the awaits above captured Unity's synchronization context.
        // If a newer PrepareItemTemplatesForItemFactory call superseded us while awaiting, bail without touching state
        // or starting an orphan CreateItemFactory.
        if (opGen != _opGeneration)
            return loaded;

        bool stillEnabled = _on && disableEpoch == Volatile.Read(ref _disableEpoch);
        if (stillEnabled)
        {
            ItemDatabaseDecision decision = failure == null
                ? ItemDatabasePolicy.Decide(loadedValue, serverValue)
                : ItemDatabaseDecision.GiveUp;

            switch (decision)
            {
                case ItemDatabaseDecision.Reuse:
                    // Match fresh-ItemFactory parity: drop per-session cached weapon names and previous build storage.
                    loaded._cachedItemNames?.Clear();
                    loaded._weaponBuildsStorage = null;
                    _loadedFingerprint = Task.FromResult(loadedValue);
                    _log?.LogInfo($"{LogTag} Server item list unchanged; kept the loaded item database (checked in {ElapsedMs(started)} ms).");
                    return loaded;

                case ItemDatabaseDecision.Reload:
                    // Clear before awaiting so a failed CreateItemFactory never leaves _loadedFingerprint or an
                    // observed response claiming the new list.
                    _loadedFingerprint = null;
                    if (JsonPerfOpt.ParseResponseHooked && !_missedVanillaObservation)
                        ArmVanillaObservation(opGen);
                    _log?.LogInfo($"{LogTag} Server item list changed; loading the item database again.");
                    ItemFactory reloaded;
                    try
                    {
                        reloaded = await ItemFactoryCreateOperation.CreateItemFactory(backendSession, passed);
                    }
                    catch
                    {
                        ClearObservationIfGen(opGen);
                        throw;
                    }
                    if (reloaded != null
                        && reloaded.ItemTemplates != null
                        && opGen == _opGeneration
                        && _on
                        && disableEpoch == Volatile.Read(ref _disableEpoch))
                    {
                        string? finalFp = TryTakeObservedFingerprint(opGen) ?? serverValue;
                        if (finalFp != null)
                            _loadedFingerprint = Task.FromResult<string?>(finalFp);
                    }
                    else
                    {
                        ClearObservationIfGen(opGen);
                    }
                    return reloaded!;

                default:
                    ForgetAll();
                    _checkStopped = true;
                    _log?.LogWarning(
                        $"{LogTag} Could not compare the server item list ({failure ?? "the server sent no item list"}); "
                        + "the item database loads the vanilla way until the setting is toggled or the game restarts.");
                    break;
            }
        }
        else
        {
            _loadedFingerprint = null;
            ClearObservation();
        }

        return await ItemFactoryCreateOperation.CreateItemFactory(backendSession, passed);
    }

    private static Task<string?> StartBoundedFingerprintTask()
    {
        Func<CancellationToken, Task<string?>> fetch = _fetchFingerprint!;
        Task<string?> task = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(ItemDatabasePolicy.FingerprintTimeoutMs);
            return await fetch(cts.Token).ConfigureAwait(false);
        });
        Observe(task);
        return task;
    }

    /// <summary>A fingerprint nobody ends up awaiting must not surface later as an unobserved task exception.</summary>
    private static void Observe(Task task)
        => task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    private static long ElapsedMs(long startedTimestamp)
        => (Stopwatch.GetTimestamp() - startedTimestamp) * 1000 / Stopwatch.Frequency;
}
