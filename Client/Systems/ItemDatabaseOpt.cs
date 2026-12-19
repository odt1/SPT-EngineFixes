using System;
using System.Diagnostics;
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
/// (<see cref="Settings.ReuseUnchangedItemDatabase"/>), ported from SPT Speedups.
/// <para>After every raid <c>TarkovApplication.PrepareGameJob</c> asks for a new <c>ItemFactory</c>:
/// <c>ItemFactoryCreateOperation.PrepareItemTemplatesForItemFactory</c> starts <c>CreateItemFactory(backend, null)</c>, which
/// downloads and parses the whole <c>/client/items</c> list again. <c>CreateItemFactory</c> hands back the factory it was
/// given when the backend answers from its cache, but SPT never answers that way and the post-raid call passes no
/// factory.</para>
/// <para>A skipping prefix on <c>PrepareItemTemplatesForItemFactory</c> fingerprints the server's list (length + SHA-1 of the
/// raw response, fetched on a worker thread through SPT's own HTTP client) whenever the game is about to load it. The next
/// call compares that fingerprint with a fresh one and, when they match, completes the creation task with the factory the
/// game already holds. Anything else (a different list, no loaded factory, a call off the main thread) starts the game's
/// own <c>CreateItemFactory</c> exactly as vanilla does. A failed or late fingerprint also stops the check until the
/// setting is switched again or the game restarts, so a slow server costs one wait at most.</para>
/// Yields when SPT Speedups already patches <c>CreateItemFactory</c> for the same purpose.
/// </summary>
internal static class ItemDatabaseOpt
{
    /// <summary>BepInEx GUID and Harmony id of SPT Speedups.</summary>
    internal const string SptSpeedupsGuid = "com.kaz.speedups";

    private const string LogTag = "[ItemDatabaseOpt]";
    private const string RequestHandlerType = "SPT.Common.Http.RequestHandler";
    private const string ItemsRoute = "/client/items";

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _patched;
    private static volatile bool _on;

    private static Func<Task<byte[]>>? _fetchItems;

    // Fingerprint of the list behind the factory the game holds. Compared and replaced on the main thread only; a load
    // started anywhere else just clears it.
    private static volatile Task<string?>? _loadedFingerprint;
    private static volatile bool _checkStopped;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _initialized = true;
        _log = log;
        _patched = false;
        _fetchItems = null;
        ForgetLoadedList();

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

    public static void Apply()
    {
        if (!_initialized)
            return;

        bool on = _patched && RuntimeGate.IsGlobalFeatureOn(Settings.EnableLoadingAndSpawnOpt, Settings.ReuseUnchangedItemDatabase);

        // A list the game loads while this is off is not fingerprinted, so the old fingerprint no longer describes it.
        if (!on)
            ForgetLoadedList();
        _on = on;
    }

    public static void Shutdown()
    {
        _on = false;
        _patched = false;
        _fetchItems = null;
        ForgetLoadedList();
        _initialized = false;
    }

    private static void ForgetLoadedList()
    {
        _loadedFingerprint = null;
        _checkStopped = false;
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
    /// Runs once, on the first item database load. SPT's HTTP client is bound here rather than in <see cref="Init"/>
    /// because spt-common is a plain library that loads on demand. By now every plugin has also installed its patches, so
    /// SPT Speedups is recognised by its patch on <c>CreateItemFactory</c> without a load-order dependency.
    /// </summary>
    private static bool TryArm()
    {
        try
        {
            MethodInfo? create = AccessTools.Method(
                typeof(ItemFactoryCreateOperation),
                nameof(ItemFactoryCreateOperation.CreateItemFactory),
                new[] { typeof(IClientBackEnd<IEftSession>), typeof(ItemFactory) });
            if (create != null && Harmony.GetPatchInfo(create)?.Owners.Contains(SptSpeedupsGuid) == true)
            {
                _on = false;
                RuntimeGate.MarkUnavailable(Settings.ReuseUnchangedItemDatabase, "disabled: SPT Speedups is installed");
                return false;
            }

            _fetchItems = BindItemsFetch();
            return true;
        }
        catch (Exception ex)
        {
            _on = false;
            _log?.LogWarning($"{LogTag} SPT HTTP client unavailable, vanilla item database loading kept: {ex.Message}");
            RuntimeGate.MarkUnavailable(Settings.ReuseUnchangedItemDatabase, "disabled: SPT HTTP client not found");
            return false;
        }
    }

    private static Func<Task<byte[]>> BindItemsFetch()
    {
        Type handler = AccessTools.TypeByName(RequestHandlerType)
            ?? throw new TypeLoadException(RequestHandlerType);
        FieldInfo clientField = AccessTools.DeclaredField(handler, "HttpClient")
            ?? throw new MissingFieldException(RequestHandlerType, "HttpClient");
        MethodInfo post = AccessTools.DeclaredMethod(clientField.FieldType, "PostAsync", new[] { typeof(string), typeof(byte[]), typeof(bool) })
            ?? throw new MissingMethodException(clientField.FieldType.FullName, "PostAsync(string, byte[], bool)");
        if (!clientField.IsStatic || post.IsStatic || post.ReturnType != typeof(Task<byte[]>))
            throw new MissingMethodException("Task<byte[]> RequestHandler.HttpClient.PostAsync(string, byte[], bool)");

        return () =>
        {
            object client = clientField.GetValue(null)
                ?? throw new InvalidOperationException("RequestHandler.HttpClient is not set");
            return (Task<byte[]>)post.Invoke(client, new object[] { ItemsRoute, Encoding.UTF8.GetBytes("{}"), true })!;
        };
    }

    private static bool PrepareItemTemplatesPrefix(
        IClientBackEnd<IEftSession> backendSession, ItemFactory? itemFactory, bool __runOriginal, ref Task __result)
    {
        if (!__runOriginal)
            return false;
        if (!_on || _checkStopped)
            return true;
        if (!RuntimeGate.IsMainThread || SynchronizationContext.Current == null)
        {
            // The check has to resume on the main thread. Without a way back there the game loads the list unseen.
            _loadedFingerprint = null;
            return true;
        }

        try
        {
            if (_fetchItems == null && !TryArm())
                return true;

            ItemFactory? loaded = itemFactory ?? (Singleton<ItemFactory>.Instantiated ? Singleton<ItemFactory>.Instance : null);
            Task<string?>? loadedFingerprint = _loadedFingerprint;
            if (loaded?.ItemTemplates == null || loadedFingerprint == null)
            {
                // Nothing to compare with yet: the game loads the list, and the server's copy is fingerprinted alongside.
                _loadedFingerprint = FingerprintServerList();
                return true;
            }

            ItemFactoryCreateOperation._itemFactoryCreationTask = ReuseOrLoadAsync(backendSession, loaded, itemFactory, loadedFingerprint);
            __result = Task.CompletedTask;
            return false;
        }
        catch (Exception ex)
        {
            _on = false;
            ForgetLoadedList();
            RuntimeGate.Fail(Settings.ReuseUnchangedItemDatabase, ex, nameof(PrepareItemTemplatesPrefix));
            return true;
        }
    }

    private static async Task<ItemFactory> ReuseOrLoadAsync(
        IClientBackEnd<IEftSession> backendSession, ItemFactory loaded, ItemFactory? passed, Task<string?> loadedFingerprint)
    {
        long started = Stopwatch.GetTimestamp();
        string? loadedValue = null;
        string? serverValue = null;
        string? failure = null;
        try
        {
            Task<string?[]> both = Task.WhenAll(loadedFingerprint, FingerprintServerList());
            if (await Task.WhenAny(both, Task.Delay(ItemDatabasePolicy.FingerprintTimeoutMs)) == both)
            {
                string?[] values = await both;
                loadedValue = values[0];
                serverValue = values[1];
            }
            else
            {
                Observe(both);
                failure = $"no answer from the server within {ItemDatabasePolicy.FingerprintTimeoutMs / 1000} s";
            }
        }
        catch (Exception ex)
        {
            failure = ex.GetBaseException().Message;
        }

        // Back on the main thread: the awaits above captured Unity's synchronization context.
        if (_on)
        {
            ItemDatabaseDecision decision = failure == null
                ? ItemDatabasePolicy.Decide(loadedValue, serverValue)
                : ItemDatabaseDecision.GiveUp;
            switch (decision)
            {
                case ItemDatabaseDecision.Reuse:
                    _log?.LogInfo($"{LogTag} Server item list unchanged; kept the loaded item database (checked in {ElapsedMs(started)} ms).");
                    return loaded;

                case ItemDatabaseDecision.Reload:
                    _loadedFingerprint = Task.FromResult(serverValue);
                    _log?.LogInfo($"{LogTag} Server item list changed; loading the item database again.");
                    break;

                default:
                    ForgetLoadedList();
                    _checkStopped = true;
                    _log?.LogWarning(
                        $"{LogTag} Could not compare the server item list ({failure ?? "the server sent no item list"}); "
                        + "the item database loads the vanilla way until the game restarts.");
                    break;
            }
        }

        return await ItemFactoryCreateOperation.CreateItemFactory(backendSession, passed);
    }

    private static Task<string?> FingerprintServerList()
    {
        Func<Task<byte[]>> fetch = _fetchItems!;
        Task<string?> fingerprint = Task.Run(async () => ItemDatabasePolicy.Fingerprint(await fetch().ConfigureAwait(false)));
        Observe(fingerprint);
        return fingerprint;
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
