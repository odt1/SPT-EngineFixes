using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EngineFixes.Systems;
#if HAS_MONOMOD
using Mono.Cecil;
using Mono.Cecil.Cil;
#endif

namespace EngineFixes.Tests;

/// <summary>Offline tests for the item database reuse decisions, streaming hashers, and the game code they rely on.</summary>
internal static class ItemDatabaseTests
{
    private static void Check(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    internal static void TestFingerprint()
    {
        byte[] list = Body(4096, seed: 1);
        string? fingerprint = ItemDatabasePolicy.Fingerprint(list);
        Check(fingerprint == "4096:" + Convert.ToBase64String(SHA1.HashData(list)), "a fingerprint is the body length and its SHA-1");
        Check(fingerprint == ItemDatabasePolicy.Fingerprint((byte[])list.Clone()), "identical bodies share a fingerprint");

        byte[] flipped = (byte[])list.Clone();
        flipped[^1] ^= 1;
        Check(fingerprint != ItemDatabasePolicy.Fingerprint(flipped), "one changed byte changes the fingerprint");

        byte[] longer = new byte[list.Length + 1];
        Array.Copy(list, longer, list.Length);
        Check(fingerprint != ItemDatabasePolicy.Fingerprint(longer), "one more byte changes the fingerprint");

        // An error reply is short; it must never stand in for an item list.
        Check(ItemDatabasePolicy.Fingerprint(null) == null, "no body has no fingerprint");
        Check(ItemDatabasePolicy.Fingerprint(Array.Empty<byte>()) == null, "an empty body has no fingerprint");
        Check(ItemDatabasePolicy.Fingerprint(new byte[ItemDatabasePolicy.MinItemListBytes - 1]) == null, "a body below the minimum has no fingerprint");
        Check(ItemDatabasePolicy.Fingerprint(new byte[ItemDatabasePolicy.MinItemListBytes]) != null, "the smallest accepted body has a fingerprint");
    }

    internal static void TestStreamingAndUtf8Fingerprints()
    {
        // RFC 1950 zlib header validation
        Check(ItemDatabasePolicy.IsZlibHeader(0x78, 0x01), "0x78 0x01 (no/fastest) is valid zlib");
        Check(ItemDatabasePolicy.IsZlibHeader(0x78, 0x5E), "0x78 0x5E (fast) is valid zlib");
        Check(ItemDatabasePolicy.IsZlibHeader(0x78, 0x9C), "0x78 0x9C (default) is valid zlib");
        Check(ItemDatabasePolicy.IsZlibHeader(0x78, 0xDA), "0x78 0xDA (best/SmallestSize) is valid zlib");
        Check(!ItemDatabasePolicy.IsZlibHeader((byte)'{', (byte)'"'), "JSON object start is not zlib");
        Check(!ItemDatabasePolicy.IsZlibHeader((byte)'[', (byte)'{'), "JSON array start is not zlib");
        Check(!ItemDatabasePolicy.IsZlibHeader(0xEF, 0xBB), "UTF-8 BOM is not zlib");
        Check(!ItemDatabasePolicy.IsZlibHeader(0x78, 0xBB), "preset dictionary flag (FDICT=1) rejected");
        Check(!ItemDatabasePolicy.IsZlibHeader(0x78, 0x00), "invalid FCHECK rejected");

        // Multi-chunk UTF-8 string with ASCII, Cyrillic, CJK, and a surrogate pair straddling the 16,384-char boundary.
        var sb = new StringBuilder(40_000);
        sb.Append("{\"err\":0,\"errmsg\":null,\"data\":{");
        while (sb.Length < 16_383)
            sb.Append("\"k\":\"Тушонка_中文_item\",");
        // Trim to exact 16,383 chars so the surrogate pair splits high surrogate at 16,383 and low surrogate at 16,384.
        sb.Length = 16_383;
        sb.Append("\U0001F52B");
        for (int i = 0; i < 600; i++)
            sb.Append(",\"i" + i + "\":\"АК-74М_テスト_\U0001F4E6\"");
        sb.Append("}}");

        string payloadText = sb.ToString();
        byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadText);
        string expected = ItemDatabasePolicy.Fingerprint(payloadBytes)!;
        Check(expected != null, "non-empty test JSON produces a fingerprint");

        // 1. Streaming UTF-8 string hasher matches byte[] hasher bit-for-bit across chunk and surrogate boundaries.
        Check(ItemDatabasePolicy.FingerprintUtf8String(payloadText) == expected,
            "FingerprintUtf8String must match Fingerprint(UTF8 bytes) across surrogate-pair chunk boundary");
        Check(ItemDatabasePolicy.FingerprintUtf8String(null) == null, "null string returns null");
        Check(ItemDatabasePolicy.FingerprintUtf8String(string.Empty) == null, "empty string returns null");
        Check(ItemDatabasePolicy.FingerprintUtf8String("{\"err\":201}") == null, "short error string returns null");

        // 2. Plain HTTP stream with tiny 1-byte reads (tests partial 2-byte header read loop) matches expected.
        using (var plainTrickle = new TrickleStream(payloadBytes, maxChunk: 1))
        {
            string? fp = ItemDatabasePolicy.FingerprintHttpStreamAsync(plainTrickle, CancellationToken.None).GetAwaiter().GetResult();
            Check(fp == expected, "plain UTF-8 stream (1-byte reads) must match byte[] fingerprint");
        }

        // 3. RFC 1950 ZLibStream across all compression levels matches the exact same uncompressed fingerprint.
        foreach (CompressionLevel level in new[] { CompressionLevel.SmallestSize, CompressionLevel.Optimal, CompressionLevel.Fastest, CompressionLevel.NoCompression })
        {
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var zs = new ZLibStream(ms, level, leaveOpen: true))
                    zs.Write(payloadBytes, 0, payloadBytes.Length);
                compressed = ms.ToArray();
            }

            Check(ItemDatabasePolicy.IsZlibHeader(compressed[0], compressed[1]), $"ZLibStream({level}) header recognized");
            using var trickleZlib = new TrickleStream(compressed, maxChunk: 137);
            string? fp = ItemDatabasePolicy.FingerprintHttpStreamAsync(trickleZlib, CancellationToken.None).GetAwaiter().GetResult();
            Check(fp == expected, $"ZLibStream({level}) streaming inflate must match plain UTF-8 fingerprint");
        }

        // 4. Short plain and short zlib streams return null.
        using (var emptyStream = new MemoryStream(Array.Empty<byte>()))
            Check(ItemDatabasePolicy.FingerprintHttpStreamAsync(emptyStream, CancellationToken.None).GetAwaiter().GetResult() == null, "empty stream returns null");
        using (var oneByte = new MemoryStream(new byte[] { (byte)'{' }))
            Check(ItemDatabasePolicy.FingerprintHttpStreamAsync(oneByte, CancellationToken.None).GetAwaiter().GetResult() == null, "1-byte stream returns null");

        byte[] shortZlib;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                byte[] err = Encoding.UTF8.GetBytes("{\"err\":201,\"errmsg\":\"not authorized\"}");
                zs.Write(err, 0, err.Length);
            }
            shortZlib = ms.ToArray();
        }
        using (var shortZlibStream = new MemoryStream(shortZlib))
            Check(ItemDatabasePolicy.FingerprintHttpStreamAsync(shortZlibStream, CancellationToken.None).GetAwaiter().GetResult() == null, "short compressed error returns null");

        // 5. Pre-canceled token cancels cleanly.
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            bool canceled = false;
            try
            {
                using var ms = new MemoryStream(payloadBytes);
                _ = ItemDatabasePolicy.FingerprintHttpStreamAsync(ms, cts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }
            Check(canceled, "canceled token must abort FingerprintHttpStreamAsync with OperationCanceledException");
        }
    }

    internal static void TestReuseDecision()
    {
        string loaded = ItemDatabasePolicy.Fingerprint(Body(4096, seed: 1))!;
        string same = ItemDatabasePolicy.Fingerprint(Body(4096, seed: 1))!;
        string other = ItemDatabasePolicy.Fingerprint(Body(4096, seed: 2))!;

        Check(ItemDatabasePolicy.Decide(loaded, same) == ItemDatabaseDecision.Reuse, "equal fingerprints keep the loaded database");
        Check(ItemDatabasePolicy.Decide(loaded, other) == ItemDatabaseDecision.Reload, "different fingerprints load the list again");
        Check(ItemDatabasePolicy.Decide(loaded, loaded.ToLowerInvariant()) == ItemDatabaseDecision.Reload, "fingerprints compare case-sensitively");

        // A missing fingerprint is never a match, not even against another missing one.
        Check(ItemDatabasePolicy.Decide(null, loaded) == ItemDatabaseDecision.GiveUp, "no loaded fingerprint gives up");
        Check(ItemDatabasePolicy.Decide(loaded, null) == ItemDatabaseDecision.GiveUp, "no server fingerprint gives up");
        Check(ItemDatabasePolicy.Decide(null, null) == ItemDatabaseDecision.GiveUp, "two missing fingerprints give up");
        Check(ItemDatabasePolicy.Decide(string.Empty, string.Empty) == ItemDatabaseDecision.GiveUp, "two empty fingerprints give up");

        Check(ItemDatabasePolicy.FingerprintTimeoutMs > 0, "the check must be bounded");

        Check(ItemDatabasePolicy.IsSpeedupsHarmonyOwner("com.kaz.speedups"), "current SPT Speedups GUID matched");
        Check(ItemDatabasePolicy.IsSpeedupsHarmonyOwner("COM.KAZ.SPEEDUPS"), "GUID match is case-insensitive");
        Check(ItemDatabasePolicy.IsSpeedupsHarmonyOwner("com.local.speedups"), "legacy SPT Speedups 1.0.0 GUID matched");
        Check(ItemDatabasePolicy.IsSpeedupsHarmonyOwner("com.local.postraidspeedup"), "legacy Post-Raid Speedup GUID matched");
        Check(!ItemDatabasePolicy.IsSpeedupsHarmonyOwner(null), "null owner rejected");
        Check(!ItemDatabasePolicy.IsSpeedupsHarmonyOwner(string.Empty), "empty owner rejected");
        Check(!ItemDatabasePolicy.IsSpeedupsHarmonyOwner("com.odt.enginefixes"), "unrelated owner rejected");
    }

    private static byte[] Body(int length, int seed)
    {
        byte[] body = new byte[length];
        new Random(seed).NextBytes(body);
        return body;
    }

    private sealed class TrickleStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _maxChunk;
        private int _pos;

        public TrickleStream(byte[] data, int maxChunk)
        {
            _data = data;
            _maxChunk = maxChunk;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _data.Length;
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int take = Math.Min(Math.Min(count, _maxChunk), _data.Length - _pos);
            if (take <= 0)
                return 0;
            Array.Copy(_data, _pos, buffer, offset, take);
            _pos += take;
            return take;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Read(buffer, offset, count));
        }
    }

    internal static void TestSourceInvariants()
    {
        string? dir = AppContext.BaseDirectory;
        string? repoRoot = null;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            if (File.Exists(Path.Combine(dir, "Client", "Systems", "ItemDatabaseOpt.cs")))
            {
                repoRoot = dir;
                break;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        Check(repoRoot != null, "Could not locate Client/Systems/ItemDatabaseOpt.cs");

        string itemDbSrc = File.ReadAllText(Path.Combine(repoRoot!, "Client", "Systems", "ItemDatabaseOpt.cs"));
        Check(itemDbSrc.Contains("_activeCheckCts", StringComparison.Ordinal)
            && itemDbSrc.Contains("CancelActiveCheck()", StringComparison.Ordinal)
            && itemDbSrc.Contains("ct.Register(", StringComparison.Ordinal)
            && itemDbSrc.Contains("ClearObservationIfGen(", StringComparison.Ordinal)
            && itemDbSrc.Contains("_missedVanillaObservation", StringComparison.Ordinal),
            "ItemDatabaseOpt must cancel in-flight checks with response disposal on Mono DeflateStream, guard observation clears by opGen, and support missed-observation streaming fallback");

        string jsonSrc = File.ReadAllText(Path.Combine(repoRoot!, "Client", "Systems", "JsonPerfOpt.cs"));
        Check(jsonSrc.Contains("EndsWith(\"/client/items\", StringComparison.Ordinal)", StringComparison.Ordinal),
            "JsonPerfOpt must match /client/items by suffix for reverse-proxied WAN FIKA backends");
    }

#if HAS_MONOMOD
    /// <summary>
    /// ItemDatabaseOpt replaces <c>PrepareItemTemplatesForItemFactory</c> with "store a task that ends in the loaded factory
    /// or in <c>CreateItemFactory</c>". That is only equivalent while the vanilla method does nothing but store
    /// <c>CreateItemFactory(backendSession, itemFactory)</c> in <c>_itemFactoryCreationTask</c>.
    /// </summary>
    internal static void TestItemFactoryCreationShapeLiveGame()
    {
        string managed = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
        if (!File.Exists(managed))
        {
            Console.WriteLine("       [SKIP] Live Assembly-CSharp.dll item factory creation check (SPT Managed dir not found)");
            return;
        }

        using AssemblyDefinition game = AssemblyDefinition.ReadAssembly(managed);
        TypeDefinition operation = One(game.MainModule.GetTypes().Where(t => t.FullName == "EFT.ItemFactoryCreateOperation"), "ItemFactoryCreateOperation");

        MethodDefinition prepare = One(operation.Methods.Where(m => m.Name == "PrepareItemTemplatesForItemFactory"), "PrepareItemTemplatesForItemFactory");
        Check(prepare.IsStatic && prepare.ReturnType.FullName == "System.Threading.Tasks.Task", "PrepareItemTemplatesForItemFactory must be a static Task method");
        Check(prepare.Parameters.Count == 2
                && prepare.Parameters[0].Name == "backendSession" && prepare.Parameters[0].ParameterType.FullName == "IClientBackEnd`1<EFT.IEftSession>"
                && prepare.Parameters[1].Name == "itemFactory" && prepare.Parameters[1].ParameterType.FullName == "EFT.ItemFactory",
            "PrepareItemTemplatesForItemFactory must take (IClientBackEnd<IEftSession> backendSession, ItemFactory itemFactory)");

        MethodDefinition moveNext = One(
            One(operation.NestedTypes.Where(t => t.Name == "CG_PrepareItemTemplatesForItemFactory"), "PrepareItemTemplatesForItemFactory state machine")
                .Methods.Where(m => m.Name == "MoveNext"),
            "PrepareItemTemplatesForItemFactory MoveNext");
        List<Instruction> body = moveNext.Body.Instructions.ToList();

        MethodReference create = One(
            body.Where(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.DeclaringType.FullName == operation.FullName)
                .Select(i => (MethodReference)i.Operand),
            "ItemFactoryCreateOperation call in PrepareItemTemplatesForItemFactory");
        Check(create.Name == "CreateItemFactory"
                && create.Parameters.Count == 2
                && create.Parameters[0].ParameterType.FullName == "IClientBackEnd`1<EFT.IEftSession>"
                && create.ReturnType.FullName == "System.Threading.Tasks.Task`1<EFT.ItemFactory>",
            "PrepareItemTemplatesForItemFactory must call CreateItemFactory(IClientBackEnd<IEftSession>, ItemFactory)");

        List<Instruction> stores = body
            .Where(i => i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference fr && fr.DeclaringType.FullName == operation.FullName)
            .ToList();
        Check(stores.Count == 2 && stores.All(i => ((FieldReference)i.Operand).Name == "_itemFactoryCreationTask"),
            "PrepareItemTemplatesForItemFactory must only clear and set _itemFactoryCreationTask");
        Check(body[body.IndexOf(stores[1]) - 1].Operand == create, "the CreateItemFactory task must be what is stored");

        // No await: the method has finished by the time it returns, so a prefix that skips it can hand back a completed task.
        Check(!body.Any(i => i.Operand is MethodReference mr && mr.Name.StartsWith("Await", StringComparison.Ordinal)),
            "PrepareItemTemplatesForItemFactory must not await anything");

        MethodDefinition getTask = One(operation.Methods.Where(m => m.Name == "GetItemFactoryCreationTask"), "GetItemFactoryCreationTask");
        Check(getTask.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == prepare.Name)
                && getTask.Body.Instructions.Count(i => i.OpCode == OpCodes.Ldsfld && i.Operand is FieldReference fr && fr.Name == "_itemFactoryCreationTask") == 2,
            "GetItemFactoryCreationTask must go through PrepareItemTemplatesForItemFactory and return _itemFactoryCreationTask");

        Console.WriteLine("       Verified the item factory creation task flow against live Assembly-CSharp.dll");
    }

    private static T One<T>(IEnumerable<T> items, string what)
    {
        List<T> list = items.ToList();
        Check(list.Count == 1, $"expected exactly one {what}, found {list.Count}");
        return list[0];
    }

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(ItemDatabaseTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }
#endif
}
