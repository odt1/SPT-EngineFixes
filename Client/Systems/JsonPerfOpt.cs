using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Logging;
using EFT;
using EngineFixes.Config;
using EngineFixes.Core;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace EngineFixes.Systems;

/// <summary>
/// Eliminates two major Newtonsoft.Json CPU and allocation bottlenecks across backend HTTP responses
/// (<c>/client/items</c>, <c>/client/dialogue</c>, <c>/client/quest/list</c>, <c>/client/locations</c>,
/// <c>/client/locale/*</c>, flea market, traders, stash, hideout, and raid saves), gated live under
/// <see cref="Settings.FastItemDeserializer"/> (<see cref="Settings.EnableMenuAndUiOpt"/>) and
/// <see cref="Settings.DisableAllFixes"/>:
/// <list type="number">
/// <item><description><b>Cached <c>JsonSerializer.GetMatchingConverter(IList&lt;JsonConverter&gt;, Type)</c></b>:
/// replaces the uncached 54-converter linear <c>CanConvert(Type)</c> scan on every JSON property/element with
/// a 1-slot <c>[ThreadStatic]</c> + version-guarded (<c>List&lt;JsonConverter&gt;._version</c>) O(1) cache.
/// Honors <c>Newtonsoft.Json</c>'s pure <c>CanConvert(Type)</c> contract (<c>CanRead</c>/<c>CanWrite</c>
/// recursion guards such as <c>PolymorphicConverter.ShouldBeIgnored()</c> still run fresh on every call),
/// automatically tracks in-place mutations to <c>EftJsonConverters.Converters</c> (e.g. mods replacing an enum
/// converter), and invalidates any <c>JsonConverterCollection</c> immediately when <c>_version</c> changes.</description></item>
/// <item><description><b>Zero-DOM <c>JsonResponse</c> envelope slicing</b>: avoids building a throwaway
/// <c>JObject</c>/<c>JProperty</c>/<c>JValue</c> DOM tree and re-serializing it via <c>UnparsedData.ToJson()</c>
/// for local <c>JsonResponse</c> envelopes inside <c>HTTPTransportManager.ExtractResponseResult&lt;T&gt;</c>.
/// Uses strictly non-generic Harmony hooks (zero Mono <c>gshared</c> risk) and fails closed to vanilla on
/// <c>err != 0</c>, non-null <c>errmsg</c>, custom settings, unknown fields, or malformed JSON.</description></item>
/// </list>
/// Active on Solo SPT, FIKA Host/Peer, and FIKA Headless.
/// </summary>
internal static class JsonPerfOpt
{
    private sealed class PerListEntry
    {
        public int Version;
        public ConcurrentDictionary<Type, JsonConverter?>? Map;
    }

    /// <summary>
    /// Immutable snapshot of <see cref="EftJsonConverters.Converters"/> paired atomically with its
    /// cache dictionary and epoch so reader threads never observe a torn (new snapshot, old map) pair.
    /// </summary>
    private sealed class EftSnapshotState
    {
        public readonly JsonConverter[] Snapshot;
        public readonly ConcurrentDictionary<Type, JsonConverter?> Map;
        public readonly int Epoch;

        public EftSnapshotState(JsonConverter[] snapshot, int epoch)
        {
            Snapshot = snapshot;
            Map = new ConcurrentDictionary<Type, JsonConverter?>();
            Epoch = epoch;
        }
    }

    private static readonly object EnvelopeTagInstance = new();
    private static readonly JToken NonNullMarker = new JValue(true);

    private static ManualLogSource? _log;
    private static bool _initialized;
    private static bool _converterCachePatched;
    private static bool _envelopePatched;
    private static volatile bool _converterCacheOn;
    private static volatile bool _envelopeOn;
    private static int _cacheEpoch;

    // -------------------------------------------------------------------------
    // 1. GetMatchingConverter cache state
    // -------------------------------------------------------------------------

    private static AccessTools.FieldRef<Collection<JsonConverter>, IList<JsonConverter>>? _colItemsRef;
    private static AccessTools.FieldRef<List<JsonConverter>, int>? _listVersionRef;

    private static readonly object _eftSnapshotLock = new();
    private static volatile EftSnapshotState? _eftState;
    private static ConditionalWeakTable<List<JsonConverter>, PerListEntry> _perListCaches = new();

    [ThreadStatic]
    private static int _tlsEpoch;

    [ThreadStatic]
    private static List<JsonConverter>? _tlsList;

    [ThreadStatic]
    private static int _tlsVersion;

    [ThreadStatic]
    private static ConcurrentDictionary<Type, JsonConverter?>? _tlsMap;

    // -------------------------------------------------------------------------
    // 2. Zero-DOM JsonResponse envelope state
    // -------------------------------------------------------------------------

    private static ConditionalWeakTable<string, object> _taggedResponses = new();
    private static ConditionalWeakTable<UnparsedData, string> _rawSliceTable = new();
    private static readonly object _liveSlicesLock = new();
    private static readonly List<WeakReference<UnparsedData>> _liveSlices = new();

    internal static bool ParseResponseHooked => _envelopePatched;

    public static void Init(Harmony harmony, ManualLogSource log)
    {
        if (_initialized)
            return;

        _initialized = true;
        _log = log;
        _converterCachePatched = false;
        _envelopePatched = false;
        _converterCacheOn = false;
        _envelopeOn = false;
        _eftState = null;
        _perListCaches = new ConditionalWeakTable<List<JsonConverter>, PerListEntry>();
        _taggedResponses = new ConditionalWeakTable<string, object>();
        _rawSliceTable = new ConditionalWeakTable<UnparsedData, string>();
        lock (_liveSlicesLock)
            _liveSlices.Clear();
        Interlocked.Increment(ref _cacheEpoch);

        _converterCachePatched = TryInstallConverterCache(harmony, log);
        _envelopePatched = TryInstallEnvelopeFastPath(harmony, log);

        Apply();

        if (Settings.DetailedPatchLogging.Value)
        {
            log.LogInfo($"[JsonPerfOpt] Installed converterCache={_converterCachePatched}, responseEnvelope={_envelopePatched}.");
        }
    }

    public static void Apply()
    {
        if (!_initialized)
            return;

        bool want = RuntimeGate.IsGlobalFeatureOn(Settings.EnableMenuAndUiOpt, Settings.FastItemDeserializer);
        _converterCacheOn = _converterCachePatched && want;
        _envelopeOn = _envelopePatched && want;
    }

    public static void Shutdown()
    {
        _converterCacheOn = false;
        _envelopeOn = false;
        Interlocked.Increment(ref _cacheEpoch);
        _eftState = null;
        _perListCaches = new ConditionalWeakTable<List<JsonConverter>, PerListEntry>();
        _taggedResponses = new ConditionalWeakTable<string, object>();

        // Materialize real JTokens onto any still-live in-flight sliced UnparsedData instances BEFORE
        // Plugin.OnDestroy() calls Harmony.UnpatchSelf() and removes our serializer prefixes, so background
        // ExtractResponseResult<T> threads never serialize NonNullMarker ("true").
        MaterializeLiveSlices();

        _colItemsRef = null;
        _listVersionRef = null;
        _converterCachePatched = false;
        _envelopePatched = false;
        _initialized = false;
    }

    private static void MaterializeLiveSlices()
    {
        List<WeakReference<UnparsedData>> snapshot;
        lock (_liveSlicesLock)
        {
            if (_liveSlices.Count == 0)
                return;
            snapshot = new List<WeakReference<UnparsedData>>(_liveSlices);
            _liveSlices.Clear();
        }

        for (int i = 0; i < snapshot.Count; i++)
        {
            if (!snapshot[i].TryGetTarget(out UnparsedData? ud) || ud == null)
                continue;
            if (!_rawSliceTable.TryGetValue(ud, out string? rawData))
                continue;

            try
            {
                ud.JToken = JToken.Parse(rawData);
            }
            catch
            {
                // Leave as-is on corrupt payload; downstream step-2 parser will fail identically to vanilla.
            }
            _rawSliceTable.Remove(ud);
        }
    }

    // -------------------------------------------------------------------------
    // Installation
    // -------------------------------------------------------------------------

    private static bool TryInstallConverterCache(Harmony harmony, ManualLogSource log)
    {
        try
        {
            FieldInfo? fItems = AccessTools.Field(typeof(Collection<JsonConverter>), "items");
            FieldInfo? fVersion = AccessTools.Field(typeof(List<JsonConverter>), "_version");
            MethodInfo? mGetMatching = AccessTools.DeclaredMethod(
                typeof(JsonSerializer),
                "GetMatchingConverter",
                new[] { typeof(IList<JsonConverter>), typeof(Type) });

            if (fItems == null || fItems.FieldType != typeof(IList<JsonConverter>)
                || fVersion == null || fVersion.FieldType != typeof(int)
                || mGetMatching == null || !mGetMatching.IsStatic || mGetMatching.ReturnType != typeof(JsonConverter))
            {
                log.LogWarning("[JsonPerfOpt] GetMatchingConverter cache skipped: Newtonsoft/mscorlib target shape changed.");
                return false;
            }

            JsonConverter[]? eftConverters = EftJsonConverters.Converters;
            if (eftConverters == null || eftConverters.Length == 0)
            {
                log.LogWarning("[JsonPerfOpt] GetMatchingConverter cache skipped: EftJsonConverters.Converters is empty.");
                return false;
            }

            _colItemsRef = AccessTools.FieldRefAccess<Collection<JsonConverter>, IList<JsonConverter>>(fItems);
            _listVersionRef = AccessTools.FieldRefAccess<List<JsonConverter>, int>(fVersion);
            _eftState = new EftSnapshotState((JsonConverter[])eftConverters.Clone(), Volatile.Read(ref _cacheEpoch));

            harmony.Patch(
                mGetMatching,
                prefix: new HarmonyMethod(typeof(JsonPerfOpt), nameof(GetMatchingConverterPrefix)) { priority = Priority.First });
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"[JsonPerfOpt] GetMatchingConverter cache unavailable: {ex.Message}");
            return false;
        }
    }

    private static bool TryInstallEnvelopeFastPath(Harmony harmony, ManualLogSource log)
    {
        try
        {
            MethodInfo? mParseResponseToText = AccessTools.DeclaredMethod(
                typeof(HTTPTransportManager),
                nameof(HTTPTransportManager.ParseResponseToText),
                new[] { typeof(BackendRequestParams), typeof(ResponseData) });

            MethodInfo? mDeserialize = AccessTools.DeclaredMethod(
                typeof(JsonConvert),
                nameof(JsonConvert.DeserializeObject),
                new[] { typeof(string), typeof(Type), typeof(JsonSerializerSettings) });

            MethodInfo? mSerializeParams = AccessTools.DeclaredMethod(
                typeof(JsonConvert),
                nameof(JsonConvert.SerializeObject),
                new[] { typeof(object), typeof(JsonConverter[]) });

            // Fallback consumer for JsonConvert.SerializeObject(object, JsonConverter[]) (32 IL bytes) in case
            // Mono JIT already inlined that wrapper into JsonExtensions.ToJson<T> before EngineFixes.Awake().
            MethodInfo? mSerializeInternal = AccessTools.DeclaredMethod(
                typeof(JsonConvert),
                "SerializeObjectInternal",
                new[] { typeof(object), typeof(Type), typeof(JsonSerializer) });

            MethodInfo? mWriteUnparsed = AccessTools.DeclaredMethod(
                typeof(UnparsedDataConverter),
                nameof(UnparsedDataConverter.WriteJson),
                new[] { typeof(JsonWriter), typeof(object), typeof(JsonSerializer) });

            if (mParseResponseToText == null || mParseResponseToText.ReturnType != typeof(string)
                || mDeserialize == null || !mDeserialize.IsStatic
                || mSerializeParams == null || !mSerializeParams.IsStatic || mSerializeParams.ReturnType != typeof(string)
                || mWriteUnparsed == null)
            {
                log.LogWarning("[JsonPerfOpt] Zero-DOM response envelope skipped: expected target signatures not found.");
                return false;
            }

            // Install consumers before producers so no tagged UnparsedData can exist unconsumed.
            harmony.Patch(
                mWriteUnparsed,
                prefix: new HarmonyMethod(typeof(JsonPerfOpt), nameof(UnparsedDataWriteJsonPrefix)) { priority = Priority.First });
            if (mSerializeInternal != null && mSerializeInternal.IsStatic && mSerializeInternal.ReturnType == typeof(string))
            {
                harmony.Patch(
                    mSerializeInternal,
                    prefix: new HarmonyMethod(typeof(JsonPerfOpt), nameof(SerializeObjectInternalPrefix)) { priority = Priority.First });
            }
            harmony.Patch(
                mSerializeParams,
                prefix: new HarmonyMethod(typeof(JsonPerfOpt), nameof(SerializeObjectConvertersPrefix)) { priority = Priority.First });
            harmony.Patch(
                mDeserialize,
                prefix: new HarmonyMethod(typeof(JsonPerfOpt), nameof(DeserializeJsonResponsePrefix)) { priority = Priority.First });
            harmony.Patch(
                mParseResponseToText,
                postfix: new HarmonyMethod(typeof(JsonPerfOpt), nameof(ParseResponseToTextPostfix)) { priority = Priority.Last });
            return true;
        }
        catch (Exception ex)
        {
            log.LogWarning($"[JsonPerfOpt] Zero-DOM response envelope unavailable: {ex.Message}");
            return false;
        }
    }

    // -------------------------------------------------------------------------
    // 1. GetMatchingConverter O(1) Cache
    // -------------------------------------------------------------------------

    private static bool GetMatchingConverterPrefix(IList<JsonConverter>? converters, Type? objectType, ref JsonConverter? __result)
    {
        if (!_converterCacheOn || objectType == null)
            return true;

        if (converters == null || converters.Count == 0)
        {
            __result = null;
            return false;
        }

        if (converters.GetType() == typeof(JsonConverterCollection))
        {
            var col = (JsonConverterCollection)converters;
            AccessTools.FieldRef<Collection<JsonConverter>, IList<JsonConverter>>? colRef = _colItemsRef;
            AccessTools.FieldRef<List<JsonConverter>, int>? verRef = _listVersionRef;
            if (colRef == null || verRef == null)
                return true;

            if (colRef(col) is not List<JsonConverter> list)
                return true;

            int ver = verRef(list);
            int epoch = Volatile.Read(ref _cacheEpoch);

            ConcurrentDictionary<Type, JsonConverter?>? map;
            if (_tlsEpoch == epoch && ReferenceEquals(list, _tlsList) && ver == _tlsVersion)
            {
                map = _tlsMap;
            }
            else
            {
                map = ResolveMapForList(list, ver, out int resolvedEpoch);
                _tlsEpoch = resolvedEpoch;
                _tlsList = list;
                _tlsVersion = ver;
                _tlsMap = map;
            }

            if (map == null)
                return true;

            if (map.TryGetValue(objectType, out JsonConverter? hit))
            {
                __result = hit;
                return false;
            }

            if (!TryComputeAndStore(list, ver, verRef, map, objectType, out JsonConverter? computed))
            {
                // Concurrent mutation detected mid-scan: invalidate TLS slot and let vanilla execute cleanly.
                _tlsList = null;
                return true;
            }

            __result = computed;
            return false;
        }

        if (converters is JsonConverter[] arr)
        {
            EftSnapshotState? state = GetCurrentEftSnapshot(out JsonConverter[]? live);
            if (state != null && (ReferenceEquals(arr, live) || MatchesSnapshotArray(arr, state.Snapshot)))
            {
                if (state.Map.TryGetValue(objectType, out JsonConverter? hit))
                {
                    __result = hit;
                    return false;
                }

                JsonConverter? matched = ScanArray(state.Snapshot, objectType);
                state.Map.TryAdd(objectType, matched);
                __result = matched;
                return false;
            }
        }

        return true;
    }

    private static EftSnapshotState? GetCurrentEftSnapshot(out JsonConverter[]? live)
    {
        EftSnapshotState? state = _eftState;
        live = EftJsonConverters.Converters;
        if (live == null || live.Length == 0)
            return state;

        if (state != null && MatchesSnapshotArray(live, state.Snapshot))
            return state;

        // A mod mutated EftJsonConverters.Converters in place after Init(): atomically re-snapshot and reset map.
        lock (_eftSnapshotLock)
        {
            state = _eftState;
            live = EftJsonConverters.Converters;
            if (live == null || live.Length == 0)
                return state;
            if (state != null && MatchesSnapshotArray(live, state.Snapshot))
                return state;

            int newEpoch = Interlocked.Increment(ref _cacheEpoch);
            var fresh = new EftSnapshotState((JsonConverter[])live.Clone(), newEpoch);
            _eftState = fresh;
            return fresh;
        }
    }

    private static ConcurrentDictionary<Type, JsonConverter?>? ResolveMapForList(List<JsonConverter> list, int ver, out int resolvedEpoch)
    {
        EftSnapshotState? state = GetCurrentEftSnapshot(out _);
        resolvedEpoch = Volatile.Read(ref _cacheEpoch);
        if (state != null && MatchesSnapshotList(list, state.Snapshot))
            return state.Map;

        PerListEntry entry = _perListCaches.GetValue(list, static _ => new PerListEntry { Version = int.MinValue });
        lock (entry)
        {
            if (entry.Version == ver)
                return entry.Map;

            entry.Map = new ConcurrentDictionary<Type, JsonConverter?>();
            entry.Version = ver;
            return entry.Map;
        }
    }

    private static bool TryComputeAndStore(
        List<JsonConverter> list,
        int ver,
        AccessTools.FieldRef<List<JsonConverter>, int> verRef,
        ConcurrentDictionary<Type, JsonConverter?> map,
        Type objectType,
        out JsonConverter? result)
    {
        result = null;
        int count = list.Count;
        try
        {
            for (int i = 0; i < count; i++)
            {
                if (verRef(list) != ver)
                    return false;

                JsonConverter? conv = list[i];
                if (conv != null && conv.CanConvert(objectType))
                {
                    result = conv;
                    break;
                }
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        if (verRef(list) != ver)
            return false;

        map.TryAdd(objectType, result);
        return true;
    }

    private static JsonConverter? ScanArray(JsonConverter[] converters, Type objectType)
    {
        for (int i = 0; i < converters.Length; i++)
        {
            JsonConverter? conv = converters[i];
            if (conv != null && conv.CanConvert(objectType))
                return conv;
        }
        return null;
    }

    private static bool MatchesSnapshotList(List<JsonConverter> list, JsonConverter[] snapshot)
    {
        int n = snapshot.Length;
        if (list.Count != n)
            return false;
        try
        {
            for (int i = 0; i < n; i++)
            {
                if (!ReferenceEquals(list[i], snapshot[i]))
                    return false;
            }
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool MatchesSnapshotArray(JsonConverter[] arr, JsonConverter[] snapshot)
    {
        int n = snapshot.Length;
        if (arr.Length != n)
            return false;
        for (int i = 0; i < n; i++)
        {
            if (!ReferenceEquals(arr[i], snapshot[i]))
                return false;
        }
        return true;
    }

    // -------------------------------------------------------------------------
    // 2. Zero-DOM JsonResponse Envelope Slicing
    // -------------------------------------------------------------------------

    private static void ParseResponseToTextPostfix(BackendRequestParams? __0, string? __result)
    {
        if (string.IsNullOrEmpty(__result))
            return;

        if (__0 != null && __0.BackendMethod != null && __0.BackendMethod.EndsWith("/client/items", StringComparison.Ordinal))
            ItemDatabaseOpt.ObserveVanillaItemsResponse(__result);

        if (!_envelopeOn || __result!.Length < 32)
            return;

        _taggedResponses.GetValue(__result, static _ => EnvelopeTagInstance);
    }

    private static bool DeserializeJsonResponsePrefix(string? value, Type? type, JsonSerializerSettings? settings, ref object? __result)
    {
        if (!_envelopeOn || type != typeof(JsonResponse) || string.IsNullOrEmpty(value))
            return true;

        // Only handle strings just produced by HTTPTransportManager.ParseResponseToText (consumed once).
        if (!_taggedResponses.Remove(value!))
            return true;

        if (JsonConvert.DefaultSettings != null)
            return true;

        if (settings == null || !IsStandardJsonResponseSettings(settings))
            return true;

        if (!JsonEnvelopeScanner.TryParseSuccessEnvelope(value!, out JsonEnvelopeResult env))
            return true;

        UnparsedData? data = null;
        if (env.HasNonNullData)
        {
            string rawData = value!.Substring(env.DataStart, env.DataLength);
            data = new UnparsedData { JToken = NonNullMarker };
            _rawSliceTable.Add(data, rawData);
            TrackLiveSlice(data);
        }

        __result = new JsonResponse
        {
            err = env.Err,
            errmsg = null,
            crc = env.Crc,
            data = data,
        };
        return false;
    }

    private static void TrackLiveSlice(UnparsedData data)
    {
        lock (_liveSlicesLock)
        {
            if (_liveSlices.Count >= 64)
            {
                int write = 0;
                for (int i = 0; i < _liveSlices.Count; i++)
                {
                    WeakReference<UnparsedData> wr = _liveSlices[i];
                    if (wr.TryGetTarget(out _))
                        _liveSlices[write++] = wr;
                }
                if (write < _liveSlices.Count)
                    _liveSlices.RemoveRange(write, _liveSlices.Count - write);
            }
            _liveSlices.Add(new WeakReference<UnparsedData>(data));
        }
    }

    private static bool IsStandardJsonResponseSettings(JsonSerializerSettings settings)
    {
        if (settings.Error != null
            || settings.ContractResolver != null
            || settings.TraceWriter != null
            || settings.SerializationBinder != null
            || settings.Context.Context != null
            || settings.MaxDepth != null
            || settings.ReferenceResolverProvider != null
            || settings.TypeNameHandling != TypeNameHandling.None
            || settings.PreserveReferencesHandling != PreserveReferencesHandling.None
            || settings.MetadataPropertyHandling != MetadataPropertyHandling.Default
            || settings.EqualityComparer != null)
        {
            return false;
        }

        IList<JsonConverter>? convs = settings.Converters;
        if (convs == null || convs.Count == 0)
            return false;

        // Verify exact converter precedence (respecting any in-place mod replacements):
        // no converter may intercept JsonResponse itself, and UnparsedData must resolve to UnparsedDataConverter.
        if (FindFirstMatchingConverter(convs, typeof(JsonResponse)) != null)
            return false;

        return FindFirstMatchingConverter(convs, typeof(UnparsedData)) is UnparsedDataConverter;
    }

    /// <summary>
    /// Intentionally does NOT gate draining on <see cref="_envelopeOn"/> so any in-flight
    /// <see cref="UnparsedData"/> created before a live toggle-off still serializes its exact raw JSON slice.
    /// </summary>
    private static bool SerializeObjectConvertersPrefix(object? value, JsonConverter[]? converters, ref string? __result)
    {
        if (value is not UnparsedData ud)
            return true;

        if (JsonConvert.DefaultSettings != null)
            return true;

        if (!_rawSliceTable.TryGetValue(ud, out string? rawData))
            return true;

        if (!HasUnparsedDataConverter(converters))
            return true;

        __result = rawData;
        return false;
    }

    /// <summary>
    /// Non-inlineable (68 IL bytes + try/finally) fallback consumer for <c>JsonConvert.SerializeObjectInternal</c>,
    /// preserving zero-copy raw-slice return even if Mono JIT inlined <c>SerializeObject(object, JsonConverter[])</c>
    /// into <c>JsonExtensions.ToJson&lt;T&gt;</c> before <c>EngineFixes.Awake()</c>.
    /// </summary>
    private static bool SerializeObjectInternalPrefix(object? value, Type? type, JsonSerializer? jsonSerializer, ref string? __result)
    {
        if (value is not UnparsedData ud)
            return true;

        if (type != null && type != typeof(UnparsedData))
            return true;

        if (jsonSerializer == null
            || jsonSerializer.Formatting != Formatting.None
            || jsonSerializer.TraceWriter != null)
        {
            return true;
        }

        if (!_rawSliceTable.TryGetValue(ud, out string? rawData))
            return true;

        if (!HasUnparsedDataConverter(jsonSerializer.Converters))
            return true;

        __result = rawData;
        return false;
    }

    /// <summary>
    /// Belt-and-suspenders consumer for any serialization path that routes through
    /// <see cref="UnparsedDataConverter.WriteJson"/> directly (e.g. formatted, <c>JTokenWriter</c>, or nested).
    /// </summary>
    private static bool UnparsedDataWriteJsonPrefix(JsonWriter writer, object? value)
    {
        if (value is not UnparsedData ud)
            return true;

        if (!_rawSliceTable.TryGetValue(ud, out string? rawData))
            return true;

        if (writer is JsonTextWriter && writer.Formatting == Formatting.None)
        {
            writer.WriteRawValue(rawData);
            return false;
        }

        JToken.Parse(rawData).WriteTo(writer);
        return false;
    }

    private static bool HasUnparsedDataConverter(IList<JsonConverter>? converters)
    {
        if (converters == null || converters.Count == 0)
            return false;
        return FindFirstMatchingConverter(converters, typeof(UnparsedData)) is UnparsedDataConverter;
    }

    private static JsonConverter? FindFirstMatchingConverter(IList<JsonConverter> converters, Type objectType)
    {
        if (converters is JsonConverter[] arr)
        {
            EftSnapshotState? state = GetCurrentEftSnapshot(out JsonConverter[]? live);
            if (state != null && (ReferenceEquals(arr, live) || MatchesSnapshotArray(arr, state.Snapshot)))
            {
                if (state.Map.TryGetValue(objectType, out JsonConverter? hit))
                    return hit;
                JsonConverter? matched = ScanArray(state.Snapshot, objectType);
                state.Map.TryAdd(objectType, matched);
                return matched;
            }
            return ScanArray(arr, objectType);
        }

        if (converters.GetType() == typeof(JsonConverterCollection))
        {
            AccessTools.FieldRef<Collection<JsonConverter>, IList<JsonConverter>>? colRef = _colItemsRef;
            AccessTools.FieldRef<List<JsonConverter>, int>? verRef = _listVersionRef;
            if (colRef != null && verRef != null && colRef((JsonConverterCollection)converters) is List<JsonConverter> list)
            {
                int ver = verRef(list);
                ConcurrentDictionary<Type, JsonConverter?>? map = ResolveMapForList(list, ver, out _);
                if (map != null)
                {
                    if (map.TryGetValue(objectType, out JsonConverter? hit))
                        return hit;
                    if (TryComputeAndStore(list, ver, verRef, map, objectType, out JsonConverter? computed))
                        return computed;
                }
            }
        }

        for (int i = 0; i < converters.Count; i++)
        {
            JsonConverter? conv = converters[i];
            if (conv != null && conv.CanConvert(objectType))
                return conv;
        }
        return null;
    }
}
