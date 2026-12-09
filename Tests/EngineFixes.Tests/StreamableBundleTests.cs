using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using EngineFixes.Systems;

namespace EngineFixes.Tests;

/// <summary>
/// Offline coverage for the streamable-bundle system: the LZ4 block decoder, the UnityFS/SerializedFile reader on
/// synthetic bundles built in the test, the read-only flag-patching stream, and the index file format, staleness and scan rules.
/// </summary>
internal static class StreamableBundleTests
{
    // Offsets into Unity's type-tree common string table (independent of the reader's copy of the table).
    private const uint CommonArray = 0x80000000u | 49;
    private const uint CommonBool = 0x80000000u | 76;
    private const uint CommonChar = 0x80000000u | 81;
    private const uint CommonInt = 0x80000000u | 222;
    private const uint CommonName = 0x80000000u | 427;
    private const uint CommonSize = 0x80000000u | 795;
    private const uint CommonString = 0x80000000u | 840;
    private const uint CommonTexture2D = 0x80000000u | 874;
    private const uint CommonTypelessData = 0x80000000u | 894;
    private const uint CommonUInt32 = 0x80000000u | 914;
    private const uint CommonUInt64 = 0x80000000u | 921;
    private const uint CommonUInt8 = 0x80000000u | 928;

    private const uint DirectorySerialized = 4;

    private static void Assert(bool cond, string message)
    {
        if (!cond)
            throw new Exception("ASSERT FAILED: " + message);
    }

    private static void AssertThrows(Action action, string message)
    {
        try
        {
            action();
        }
        catch
        {
            return;
        }

        throw new Exception("ASSERT FAILED: expected an exception: " + message);
    }

    private static void AssertThrows<T>(Action action, string message)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new Exception($"ASSERT FAILED: expected {typeof(T).Name} but got {ex.GetType().Name} ({ex.Message}): {message}");
        }

        throw new Exception($"ASSERT FAILED: expected {typeof(T).Name}: {message}");
    }

    // -------------------------------------------------------------------------
    // Byte builders
    // -------------------------------------------------------------------------

    private sealed class Bytes
    {
        private readonly List<byte> _data = new();

        internal int Length => _data.Count;

        internal byte[] ToArray() => _data.ToArray();

        internal Bytes U8(int value)
        {
            _data.Add((byte)value);
            return this;
        }

        internal Bytes Raw(byte[] bytes)
        {
            _data.AddRange(bytes);
            return this;
        }

        internal Bytes Zeros(int count)
        {
            for (int i = 0; i < count; i++)
                _data.Add(0);
            return this;
        }

        internal Bytes U16Le(int value) => Raw(BitConverter.GetBytes((ushort)value));

        internal Bytes I32Le(int value) => Raw(BitConverter.GetBytes(value));

        internal Bytes U32Le(uint value) => Raw(BitConverter.GetBytes(value));

        internal Bytes I64Le(long value) => Raw(BitConverter.GetBytes(value));

        internal Bytes U16Be(int value) => Raw(new[] { (byte)(value >> 8), (byte)value });

        internal Bytes U32Be(uint value) => Raw(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });

        internal Bytes I64Be(long value)
        {
            for (int shift = 56; shift >= 0; shift -= 8)
                _data.Add((byte)(value >> shift));
            return this;
        }

        internal Bytes CString(string text) => Raw(Encoding.UTF8.GetBytes(text)).U8(0);

        /// <summary>Pads with zeros so that <c>origin + Length</c> is a multiple of <paramref name="alignment"/>.</summary>
        internal Bytes Align(int alignment, int origin = 0)
        {
            while ((origin + _data.Count) % alignment != 0)
                _data.Add(0);
            return this;
        }
    }

    /// <summary>Flat type tree serialized the way Unity stores it (32-byte nodes + string buffer).</summary>
    private sealed class TreeBuilder
    {
        private readonly Bytes _strings = new();
        private readonly List<byte[]> _nodes = new();

        internal uint Local(string text)
        {
            uint at = (uint)_strings.Length;
            _strings.CString(text);
            return at;
        }

        internal TreeBuilder Node(int level, uint type, uint name, int byteSize, int metaFlags = 0, bool isArray = false)
        {
            _nodes.Add(new Bytes()
                .U16Le(1).U8(level).U8(isArray ? 1 : 0)
                .U32Le(type).U32Le(name)
                .I32Le(byteSize).I32Le(_nodes.Count).I32Le(metaFlags)
                .Raw(new byte[8])
                .ToArray());
            return this;
        }

        internal byte[] Serialize()
        {
            var blob = new Bytes().I32Le(_nodes.Count).I32Le(_strings.Length);
            foreach (byte[] node in _nodes)
                blob.Raw(node);
            return blob.Raw(_strings.ToArray()).ToArray();
        }
    }

    private static TreeBuilder BuildTextureTree()
    {
        var t = new TreeBuilder();
        uint asString(string s) => t.Local(s);
        t.Node(0, CommonTexture2D, asString("Base"), -1, 0x8000)
            .Node(1, CommonString, CommonName, -1, 0x8000)
            .Node(2, CommonArray, CommonArray, -1, 0x4000, isArray: true)
            .Node(3, CommonInt, CommonSize, 4)
            .Node(3, CommonChar, asString("data"), 1)
            .Node(1, CommonInt, asString("m_TextureFormat"), 4)
            .Node(1, CommonInt, asString("m_MipCount"), 4)
            .Node(1, CommonBool, asString("m_IsReadable"), 1, 0x4000)
            .Node(1, CommonBool, asString("m_IgnoreMipmapLimit"), 1, 0x4000)
            .Node(1, CommonBool, asString("m_StreamingMipmaps"), 1, 0x4000)
            .Node(1, CommonInt, asString("m_ImageCount"), 4)
            .Node(1, CommonInt, asString("m_TextureDimension"), 4)
            .Node(1, CommonTypelessData, asString("image data"), -1, 0x4000)
            .Node(2, CommonInt, CommonSize, 4)
            .Node(2, CommonUInt8, asString("data"), 1)
            .Node(1, asString("StreamingInfo"), asString("m_StreamData"), -1)
            .Node(2, CommonUInt64, asString("offset"), 8)
            .Node(2, CommonUInt32, CommonSize, 4)
            .Node(2, CommonString, asString("path"), -1)
            .Node(3, CommonArray, CommonArray, -1, 0x4000, isArray: true)
            .Node(4, CommonInt, CommonSize, 4)
            .Node(4, CommonChar, asString("data"), 1);
        return t;
    }

    private sealed class TextureSpec
    {
        internal string Name = "tex";
        internal int Mips = 5;
        internal bool Readable;
        internal bool IgnoreLimit;
        internal bool Streaming;
        internal int Dimension = 2;
        internal uint ExternalSize = 4096;
        internal int InlineImageBytes;
        internal int Format = 10;
        internal int ImageCount = 1;
        internal string StreamPath = "archive:/CAB-test/CAB-test.resS";
    }

    /// <summary>Serializes a Texture2D in type-tree order; returns the offset of its m_StreamingMipmaps byte inside the object.</summary>
    private static byte[] SerializeTexture(TextureSpec spec, out int flagOffset)
    {
        var w = new Bytes();
        byte[] name = Encoding.UTF8.GetBytes(spec.Name);
        w.I32Le(name.Length).Raw(name).Align(4);
        w.I32Le(spec.Format);
        w.I32Le(spec.Mips);
        w.U8(spec.Readable ? 1 : 0).Align(4);
        w.U8(spec.IgnoreLimit ? 1 : 0).Align(4);
        flagOffset = w.Length;
        w.U8(spec.Streaming ? 1 : 0).Align(4);
        w.I32Le(spec.ImageCount);
        w.I32Le(spec.Dimension);
        w.I32Le(spec.InlineImageBytes).Zeros(spec.InlineImageBytes).Align(4);
        byte[] path = Encoding.UTF8.GetBytes(spec.StreamPath);
        w.I64Le(0).U32Le(spec.ExternalSize).I32Le(path.Length).Raw(path).Align(4);
        w.Zeros(8);
        return w.ToArray();
    }

    private sealed class BuiltSerialized
    {
        internal byte[] Bytes = Array.Empty<byte>();

        /// <summary>m_StreamingMipmaps position of each object passed as a texture, relative to the serialized file start.</summary>
        internal List<long> FlagPositions = new();
    }

    /// <summary>
    /// One object: texture (type 0), Material-like (type 1, empty tree) or MonoBehaviour-like (type 2).
    /// <paramref name="hasTypeTree"/> false stores the file without type trees (and so without dependency lists);
    /// <paramref name="materialScriptIndex"/> other than -1 (0xFFFF) makes type 1 script-backed, which adds a script id hash;
    /// <paramref name="corruptByteStart"/> replaces the first object's byte start in the object table.
    /// </summary>
    private static BuiltSerialized BuildSerializedFile(
        IReadOnlyList<(int TypeIndex, TextureSpec? Texture)> objects,
        uint version = 22,
        bool hasTypeTree = true,
        int materialScriptIndex = 0xFFFF,
        long? corruptByteStart = null)
    {
        var meta = new Bytes();
        meta.CString("5.x.x").I32Le(19).U8(hasTypeTree ? 1 : 0).I32Le(3);

        void WriteType(int classId, int scriptIndex, byte[] tree)
        {
            meta.I32Le(classId).U8(0).U16Le(scriptIndex);
            if (classId == 114 || scriptIndex != 0xFFFF)
                meta.Zeros(16); // script id hash
            meta.Zeros(16); // type hash
            if (hasTypeTree)
                meta.Raw(tree).I32Le(0); // type tree + empty dependency list
        }

        byte[] emptyTree = new Bytes().I32Le(0).I32Le(0).ToArray();
        WriteType(28, 0xFFFF, BuildTextureTree().Serialize());
        WriteType(21, materialScriptIndex, emptyTree);
        WriteType(114, 0, emptyTree);

        var datas = new List<byte[]>();
        var flagOffsets = new List<int>();
        foreach ((int typeIndex, TextureSpec? texture) in objects)
        {
            if (texture != null)
            {
                datas.Add(SerializeTexture(texture, out int flagOffset));
                flagOffsets.Add(flagOffset);
            }
            else
            {
                datas.Add(new byte[24]);
                flagOffsets.Add(-1);
            }
        }

        // Object table: int32 count, then per object (aligned to 4 in the file frame): path id, byte start, byte size, type index.
        const int headerSize = 48;
        meta.I32Le(objects.Count);
        long byteStart = 0;
        var starts = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            meta.Align(4, headerSize);
            byteStart = (byteStart + 7) & ~7L;
            starts.Add(byteStart);
            meta.I64Le(i + 1).I64Le(i == 0 && corruptByteStart.HasValue ? corruptByteStart.Value : byteStart).U32Le((uint)datas[i].Length).I32Le(objects[i].TypeIndex);
            byteStart += datas[i].Length;
        }

        meta.I32Le(0).I32Le(0).I32Le(0);
        long dataOffset = (headerSize + meta.Length + 15) & ~15L;
        var data = new Bytes();
        for (int i = 0; i < objects.Count; i++)
        {
            data.Align(8);
            Assert(data.Length == starts[i], "builder byte start");
            data.Raw(datas[i]);
        }

        long fileSize = dataOffset + data.Length;
        var file = new Bytes()
            .U32Be((uint)meta.Length).U32Be(0).U32Be(version).U32Be(0)
            .U8(0).Zeros(3)
            .U32Be((uint)meta.Length).I64Be(fileSize).I64Be(dataOffset).I64Be(0);
        Assert(file.Length == headerSize, "serialized header size");
        file.Raw(meta.ToArray()).Zeros((int)(dataOffset - headerSize - meta.Length)).Raw(data.ToArray());

        var built = new BuiltSerialized { Bytes = file.ToArray() };
        for (int i = 0; i < objects.Count; i++)
        {
            if (flagOffsets[i] >= 0)
                built.FlagPositions.Add(dataOffset + starts[i] + flagOffsets[i]);
        }

        return built;
    }

    private sealed class BuiltBundle
    {
        internal byte[] Bytes = Array.Empty<byte>();
        internal long DataStart;
        internal long[] EntryOffsets = Array.Empty<long>();
    }

    private static byte[] Lz4LiteralOnly(byte[] data)
    {
        var block = new Bytes();
        int length = data.Length;
        block.U8(Math.Min(length, 15) << 4);
        if (length >= 15)
        {
            int rest = length - 15;
            while (rest >= 255)
            {
                block.U8(255);
                rest -= 255;
            }

            block.U8(rest);
        }

        return block.Raw(data).ToArray();
    }

    /// <summary>
    /// Builds an uncompressed (or LZ4 block info) UnityFS 8 bundle. <paramref name="blockInfoPadding"/> sets flag 0x200
    /// (data start aligned to 16 after the block info); <paramref name="extraFlags"/> are or-ed into the header flags;
    /// <paramref name="rawSizeSkew"/> makes the raw block's compressed size differ from its uncompressed size;
    /// <paramref name="blockSizeInflate"/> makes the blocks claim more data than the file holds;
    /// <paramref name="corruptEntryOffset"/> replaces the first directory entry's offset.
    /// </summary>
    private static BuiltBundle BuildBundle(
        IReadOnlyList<(string Name, uint Flags, byte[] Data)> entries,
        bool lz4Info = false,
        bool compressedBlocks = false,
        bool infoAtEnd = false,
        bool blockInfoPadding = true,
        uint extraFlags = 0,
        int rawSizeSkew = 0,
        int blockSizeInflate = 0,
        long? corruptEntryOffset = null)
    {
        var data = new Bytes();
        var offsets = new long[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            data.Align(16);
            offsets[i] = data.Length;
            data.Raw(entries[i].Data);
        }

        var info = new Bytes().Zeros(16).U32Be(1)
            .U32Be((uint)(data.Length + blockSizeInflate)).U32Be((uint)(data.Length + blockSizeInflate + rawSizeSkew))
            .U16Be(compressedBlocks ? 3 : 0x40);
        info.U32Be((uint)entries.Count);
        for (int i = 0; i < entries.Count; i++)
            info.I64Be(i == 0 && corruptEntryOffset.HasValue ? corruptEntryOffset.Value : offsets[i]).I64Be(entries[i].Data.Length).U32Be(entries[i].Flags).CString(entries[i].Name);

        byte[] rawInfo = info.ToArray();
        byte[] storedInfo = lz4Info ? Lz4LiteralOnly(rawInfo) : rawInfo;
        uint flags = 0x40 | (blockInfoPadding ? 0x200u : 0u) | extraFlags | (lz4Info ? 3u : 0u) | (infoAtEnd ? 0x80u : 0u);

        Bytes Header(long totalSize) => new Bytes()
            .CString("UnityFS").U32Be(8).CString("5.x.x").CString("2022.3.43f1")
            .I64Be(totalSize).U32Be((uint)storedInfo.Length).U32Be((uint)rawInfo.Length).U32Be(flags);

        // Header length does not depend on the total size, so measure it first.
        int headerLength = Header(0).Length;
        long dataStart;
        var file = Header(0);
        file.Align(16);
        if (infoAtEnd)
        {
            dataStart = file.Length;
            file.Raw(data.ToArray()).Raw(storedInfo);
        }
        else
        {
            file.Raw(storedInfo);
            if (blockInfoPadding)
                file.Align(16);
            dataStart = file.Length;
            file.Raw(data.ToArray());
        }

        byte[] bytes = file.ToArray();
        byte[] patched = Header(bytes.Length).ToArray();
        Buffer.BlockCopy(patched, 0, bytes, 0, headerLength);
        return new BuiltBundle { Bytes = bytes, DataStart = dataStart, EntryOffsets = offsets };
    }

    private static long[] Scan(byte[] bundle)
    {
        using var stream = new MemoryStream(bundle);
        return UnityBundleReader.FindStreamableFlagOffsets(stream);
    }

    // -------------------------------------------------------------------------
    // LZ4
    // -------------------------------------------------------------------------

    internal static void TestLz4DecoderKnownVectors()
    {
        byte[] Decode(byte[] block, int outputLength)
        {
            var output = new byte[outputLength];
            int written = UnityBundleReader.DecodeLz4Block(block, output);
            Assert(written == outputLength, $"decoded length {written} != {outputLength}");
            return output;
        }

        // Literals only.
        Assert(Decode(new byte[] { 0x50, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o' }, 5).SequenceEqual("hello"u8.ToArray()), "literals");

        // "abc" then a 9-byte match at distance 3 (token 3|5, bias 4).
        Assert(Decode(new byte[] { 0x35, (byte)'a', (byte)'b', (byte)'c', 3, 0 }, 12).SequenceEqual("abcabcabcabc"u8.ToArray()), "match");

        // Overlapping match: "a" then 7 bytes at distance 1 replicates forward.
        Assert(Decode(new byte[] { 0x13, (byte)'a', 1, 0 }, 8).SequenceEqual("aaaaaaaa"u8.ToArray()), "overlap");

        // Literal length extension: 15 + 5 = 20 literals.
        byte[] twenty = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();
        Assert(Decode(new byte[] { 0xF0, 5 }.Concat(twenty).ToArray(), 20).SequenceEqual(twenty), "literal extension");

        // Match length extension: "ab" + (4 + 15 + 10) bytes at distance 2.
        byte[] expected = "ab"u8.ToArray().Concat(Enumerable.Range(0, 29).Select(i => (byte)(i % 2 == 0 ? 'a' : 'b'))).ToArray();
        Assert(Decode(new byte[] { 0x2F, (byte)'a', (byte)'b', 2, 0, 10 }, 31).SequenceEqual(expected), "match extension");

        // Multi-byte extension (255 + remainder): 15 + 255 + 3 = 273 literals.
        byte[] long273 = Enumerable.Range(0, 273).Select(i => (byte)(i * 7)).ToArray();
        Assert(Decode(new byte[] { 0xF0, 255, 3 }.Concat(long273).ToArray(), 273).SequenceEqual(long273), "255 extension");

        // The encoder used for the synthetic bundles round-trips.
        Assert(Decode(Lz4LiteralOnly(long273), 273).SequenceEqual(long273), "literal-only encoder");
    }

    internal static void TestLz4DecoderRejectsMalformedBlocks()
    {
        var output = new byte[64];
        AssertThrows(() => UnityBundleReader.DecodeLz4Block(new byte[] { 0x50, 1, 2 }, output), "truncated literals");
        AssertThrows(() => UnityBundleReader.DecodeLz4Block(new byte[] { 0x11, (byte)'a', 0, 0 }, output), "zero match offset");
        AssertThrows(() => UnityBundleReader.DecodeLz4Block(new byte[] { 0x11, (byte)'a', 2, 0 }, output), "match before output start");
        AssertThrows(() => UnityBundleReader.DecodeLz4Block(new byte[] { 0x10, (byte)'a', 1 }, output), "truncated offset");
        AssertThrows(() => UnityBundleReader.DecodeLz4Block(new byte[] { 0xF0 }, output), "truncated length extension");
        AssertThrows(() => UnityBundleReader.DecodeLz4Block(new byte[] { 0x5F, 1, 2, 3, 4, 5, 1, 0, 255, 255, 0 }, output), "match overflows destination");
        AssertThrows(() => UnityBundleReader.DecodeLz4Block(new byte[] { 0x50, 1, 2, 3, 4, 5 }, new byte[4]), "literals overflow destination");
    }

    // -------------------------------------------------------------------------
    // UnityBundleReader
    // -------------------------------------------------------------------------

    internal static void TestBundleReaderFindsFlagOffsets()
    {
        // Name lengths exercise string padding; the flag position inside the object is
        // align4(4 + length) + format (4) + mip count (4) + readable (4) + ignore limit (4), independent of the builder.
        for (int length = 0; length <= 9; length++)
        {
            var spec = new TextureSpec { Name = new string('x', length) };
            BuiltSerialized file = BuildSerializedFile(new[] { (0, (TextureSpec?)spec) });
            BuiltBundle bundle = BuildBundle(new[] { ("CAB-test", DirectorySerialized, file.Bytes) });

            long[] found = Scan(bundle.Bytes);

            long objectStart = file.FlagPositions[0] - (((4 + length + 3) & ~3) + 16);
            long expected = bundle.DataStart + bundle.EntryOffsets[0] + file.FlagPositions[0];
            Assert(found.Length == 1 && found[0] == expected, $"name length {length}: expected {expected}, got [{string.Join(",", found)}]");
            Assert(bundle.Bytes[found[0]] == 0, $"flag byte at {found[0]} must hold 0");
            Assert(objectStart % 8 == 0, "object alignment sanity");
        }

        // Several entries and objects: textures and non-textures interleaved, a .resS entry ignored, offsets ascending
        // even when the second serialized file precedes the first in the directory.
        BuiltSerialized first = BuildSerializedFile(new (int, TextureSpec?)[]
        {
            (1, null),
            (0, new TextureSpec { Name = "a" }),
            (2, null),
            (0, new TextureSpec { Name = "bb", InlineImageBytes = 0 }),
        });
        BuiltSerialized second = BuildSerializedFile(new (int, TextureSpec?)[] { (0, new TextureSpec { Name = "ccc", Mips = 2 }) });
        byte[] resS = new byte[4096];
        BuiltBundle multi = BuildBundle(new[]
        {
            ("second.assets", DirectorySerialized, second.Bytes),
            ("CAB.resS", 0u, resS),
            ("first.assets", DirectorySerialized, first.Bytes),
        });

        long[] all = Scan(multi.Bytes);
        long[] want = new[]
        {
            multi.DataStart + multi.EntryOffsets[0] + second.FlagPositions[0],
            multi.DataStart + multi.EntryOffsets[2] + first.FlagPositions[0],
            multi.DataStart + multi.EntryOffsets[2] + first.FlagPositions[1],
        }.OrderBy(x => x).ToArray();
        Assert(all.SequenceEqual(want), $"multi-entry offsets [{string.Join(",", all)}] != [{string.Join(",", want)}]");
        Assert(all.All(o => multi.Bytes[o] == 0), "every reported byte holds 0");

        // Inline pixel data before m_StreamData is skipped (with its padding) without losing the stream size.
        BuiltSerialized inline = BuildSerializedFile(new (int, TextureSpec?)[]
        {
            (0, new TextureSpec { Name = "i", InlineImageBytes = 7, ExternalSize = 100 }),
        });
        BuiltBundle inlineBundle = BuildBundle(new[] { ("i", DirectorySerialized, inline.Bytes) });
        Assert(Scan(inlineBundle.Bytes).Length == 1, "texture with a flagged inline blob and a stream is eligible");
    }

    internal static void TestBundleReaderEligibilityRules()
    {
        void Expect(string label, TextureSpec spec, bool eligible)
        {
            BuiltSerialized file = BuildSerializedFile(new (int, TextureSpec?)[] { (0, spec) });
            BuiltBundle bundle = BuildBundle(new[] { ("f", DirectorySerialized, file.Bytes) });
            int count = Scan(bundle.Bytes).Length;
            Assert(count == (eligible ? 1 : 0), $"{label}: expected eligible={eligible}, found {count}");
        }

        Expect("baseline", new TextureSpec(), true);
        Expect("two mips", new TextureSpec { Mips = 2 }, true);
        Expect("single mip", new TextureSpec { Mips = 1 }, false);
        Expect("no mips", new TextureSpec { Mips = 0 }, false);
        Expect("readable", new TextureSpec { Readable = true }, false);
        Expect("ignores mipmap limit", new TextureSpec { IgnoreLimit = true }, false);
        Expect("already streaming", new TextureSpec { Streaming = true }, false);
        Expect("cube map", new TextureSpec { Dimension = 4 }, false);
        Expect("3D texture", new TextureSpec { Dimension = 3 }, false);
        Expect("no external stream", new TextureSpec { ExternalSize = 0 }, false);
        Expect("1-byte external stream", new TextureSpec { ExternalSize = 1 }, true);
        Expect("stream without a file", new TextureSpec { StreamPath = string.Empty }, false);
        Expect("single image", new TextureSpec { ImageCount = 1 }, true);
        Expect("several images", new TextureSpec { ImageCount = 6 }, false);
        Expect("BC7", new TextureSpec { Format = 25 }, true);
        foreach (int crunch in new[] { 28, 29, 64, 65 })
            Expect($"crunch format {crunch}", new TextureSpec { Format = crunch }, false);
    }

    internal static void TestBundleReaderBlockInfoLayouts()
    {
        BuiltSerialized file = BuildSerializedFile(new (int, TextureSpec?)[] { (0, new TextureSpec { Name = "n" }), (0, new TextureSpec { Name = "m" }) });
        var entries = new[] { ("CAB-x", DirectorySerialized, file.Bytes) };

        foreach (bool lz4 in new[] { false, true })
        {
            foreach (bool atEnd in new[] { false, true })
            {
                // Flag 0x200 (padding after the block info) on, as EFT ships, and off: then the data starts right after the info.
                foreach (bool padding in new[] { true, false })
                {
                    BuiltBundle bundle = BuildBundle(entries, lz4Info: lz4, infoAtEnd: atEnd, blockInfoPadding: padding);
                    if (!padding && !atEnd)
                        Assert(bundle.DataStart % 16 != 0, "precondition: without the flag the data start is unaligned");
                    long[] found = Scan(bundle.Bytes);
                    long[] want = file.FlagPositions.Select(p => bundle.DataStart + bundle.EntryOffsets[0] + p).ToArray();
                    Assert(found.SequenceEqual(want), $"lz4={lz4} infoAtEnd={atEnd} padding={padding}: [{string.Join(",", found)}] != [{string.Join(",", want)}]");
                    Assert(found.All(o => bundle.Bytes[o] == 0), $"lz4={lz4} infoAtEnd={atEnd} padding={padding}: every reported byte holds 0");
                }
            }
        }
    }

    internal static void TestBundleReaderStoredTypeTreesAndScriptTypes()
    {
        var objects = new (int, TextureSpec?)[]
        {
            (1, null),
            (0, new TextureSpec { Name = "a" }),
            (2, null),
            (0, new TextureSpec { Name = "bb" }),
        };

        BuiltSerialized withTrees = BuildSerializedFile(objects);
        BuiltBundle control = BuildBundle(new[] { ("CAB-x", DirectorySerialized, withTrees.Bytes) });
        Assert(Scan(control.Bytes).Length == 2, "control: both textures found");

        // A file stored without type trees has no dependency lists either; it still parses (to nothing: no tree, no offsets),
        // and a second file in the same bundle is unaffected.
        BuiltSerialized withoutTrees = BuildSerializedFile(objects, hasTypeTree: false);
        BuiltBundle mixed = BuildBundle(new[]
        {
            ("stripped.assets", DirectorySerialized, withoutTrees.Bytes),
            ("full.assets", DirectorySerialized, withTrees.Bytes),
        });
        long[] found = Scan(mixed.Bytes);
        long[] want = withTrees.FlagPositions.Select(p => mixed.DataStart + mixed.EntryOffsets[1] + p).ToArray();
        Assert(found.SequenceEqual(want), $"stripped file yields nothing, the full one is found: [{string.Join(",", found)}] != [{string.Join(",", want)}]");
        Assert(Scan(BuildBundle(new[] { ("CAB-x", DirectorySerialized, withoutTrees.Bytes) }).Bytes).Length == 0, "a file without type trees yields nothing and does not throw");

        // A script-backed type that is not MonoBehaviour carries a script id hash as well.
        BuiltSerialized scripted = BuildSerializedFile(objects, materialScriptIndex: 0);
        BuiltBundle scriptedBundle = BuildBundle(new[] { ("CAB-x", DirectorySerialized, scripted.Bytes) });
        long[] scriptedFound = Scan(scriptedBundle.Bytes);
        Assert(scriptedFound.SequenceEqual(scripted.FlagPositions.Select(p => scriptedBundle.DataStart + scriptedBundle.EntryOffsets[0] + p)),
            "script-backed type does not shift the rest of the type table");
    }

    internal static void TestBundleReaderRejectsWhatItCannotRead()
    {
        BuiltSerialized file = BuildSerializedFile(new (int, TextureSpec?)[] { (0, new TextureSpec()) });
        var entries = new[] { ("CAB-x", DirectorySerialized, file.Bytes) };

        // Compressed data blocks are never patched: no offsets, no error.
        Assert(Scan(BuildBundle(entries, compressedBlocks: true).Bytes).Length == 0, "compressed data blocks yield nothing");

        byte[] good = BuildBundle(entries).Bytes;
        Assert(Scan(good).Length == 1, "control bundle parses");

        byte[] badSignature = (byte[])good.Clone();
        badSignature[0] = (byte)'X';
        AssertThrows(() => Scan(badSignature), "bad signature");

        byte[] truncated = good.Take(good.Length - 100).ToArray();
        AssertThrows(() => Scan(truncated), "truncated bundle (size mismatch)");

        AssertThrows(() => Scan(Array.Empty<byte>()), "empty file");
        AssertThrows(() => Scan(new byte[3]), "tiny file");

        BuiltSerialized oldVersion = BuildSerializedFile(new (int, TextureSpec?)[] { (0, new TextureSpec()) }, version: 17);
        AssertThrows(() => Scan(BuildBundle(new[] { ("CAB-x", DirectorySerialized, oldVersion.Bytes) }).Bytes), "unsupported serialized version");

        // An object that claims to lie beyond the file is malformed, not silently skipped.
        byte[] corrupt = (byte[])BuildBundle(entries).Bytes.Clone();
        BuiltBundle reference = BuildBundle(entries);
        long fileStart = reference.DataStart + reference.EntryOffsets[0];
        // Serialized header: data offset (int64, big-endian) at +32 -> point it past the end of the entry.
        for (int i = 0; i < 8; i++)
            corrupt[fileStart + 32 + i] = i == 7 ? (byte)0xFF : (byte)0;
        corrupt[fileStart + 32 + 5] = 0x7F;
        AssertThrows(() => Scan(corrupt), "data offset outside the serialized file");

        // Layout facts the reader cannot work from are reported as such, not guessed.
        AssertThrows<NotSupportedException>(() => Scan(BuildBundle(entries, extraFlags: 0x100).Bytes), "old web plugin header layout");
        AssertThrows<InvalidDataException>(() => Scan(BuildBundle(entries, rawSizeSkew: 1).Bytes), "raw block with different compressed and uncompressed size");
        AssertThrows<InvalidDataException>(() => Scan(BuildBundle(entries, blockSizeInflate: 4096).Bytes), "data blocks larger than the file");

        // Values read from the file never wrap around the bounds checks.
        AssertThrows<InvalidDataException>(() => Scan(BuildBundle(entries, corruptEntryOffset: long.MaxValue - 1).Bytes), "directory entry offset near long.MaxValue");
        BuiltSerialized hugeStart = BuildSerializedFile(new (int, TextureSpec?)[] { (0, new TextureSpec()) }, corruptByteStart: long.MaxValue - 4);
        AssertThrows<InvalidDataException>(() => Scan(BuildBundle(new[] { ("CAB-x", DirectorySerialized, hugeStart.Bytes) }).Bytes), "object byte start near long.MaxValue");
    }

    // -------------------------------------------------------------------------
    // FlagPatchStream
    // -------------------------------------------------------------------------

    internal static void TestFlagPatchStreamOnlyTurnsZeroIntoOne()
    {
        byte[] source = new byte[64];
        for (int i = 0; i < source.Length; i++)
            source[i] = (byte)(i % 3 == 0 ? 0 : 200);
        source[10] = 0;
        source[11] = 7;
        source[40] = 0;
        byte[] original = (byte[])source.Clone();
        long[] flags = { 10, 11, 40, 63 };
        source[63] = 0;
        original[63] = 0;

        byte[] expected = (byte[])original.Clone();
        expected[10] = 1;
        expected[40] = 1;
        expected[63] = 1;
        Assert(expected[11] == 7, "non-zero flag byte is left alone");

        using var stream = new FlagPatchStream(new MemoryStream(source), flags);
        Assert(stream.CanRead && stream.CanSeek && !stream.CanWrite && stream.Length == 64, "stream capabilities");

        byte[] whole = new byte[64];
        Assert(stream.Read(whole, 0, 64) == 64, "whole read");
        Assert(whole.SequenceEqual(expected), "whole read patches only zero flag bytes");
        Assert(source.SequenceEqual(original), "underlying data is never modified");
        Assert(stream.Position == 64 && stream.Read(whole, 0, 1) == 0, "end of stream");

        // Chunked reads of every size give the same bytes, including reads that begin or end on a flag.
        for (int chunk = 1; chunk <= 13; chunk++)
        {
            stream.Position = 0;
            var assembled = new List<byte>();
            var buffer = new byte[chunk + 2];
            int read;
            while ((read = stream.Read(buffer, 1, chunk)) > 0)
                assembled.AddRange(buffer.Skip(1).Take(read));
            Assert(assembled.SequenceEqual(expected), $"chunk size {chunk}");
        }

        // Boundaries around a single flag.
        var one = new byte[1];
        stream.Seek(10, SeekOrigin.Begin);
        Assert(stream.Read(one, 0, 1) == 1 && one[0] == 1, "read starting on the flag");
        stream.Seek(9, SeekOrigin.Begin);
        var two = new byte[2];
        Assert(stream.Read(two, 0, 2) == 2 && two[0] == original[9] && two[1] == 1, "read ending on the flag");
        stream.Seek(11, SeekOrigin.Begin);
        Assert(stream.Read(one, 0, 1) == 1 && one[0] == 7, "read of a non-zero flag byte");
        stream.Seek(-1, SeekOrigin.End);
        Assert(stream.Read(one, 0, 1) == 1 && one[0] == 1, "last byte via SeekOrigin.End");
        stream.Seek(-5, SeekOrigin.Current);
        Assert(stream.Position == 59, "relative seek");

        // Reading at a stale offset past the data never fabricates bytes.
        stream.Seek(1000, SeekOrigin.Begin);
        Assert(stream.Read(whole, 0, 8) == 0, "read past end");

        AssertThrows(() => stream.Seek(-1, SeekOrigin.Begin), "negative seek");
        AssertThrows(() => stream.Write(whole, 0, 1), "write");
        AssertThrows(() => stream.SetLength(1), "set length");
    }

    /// <summary>Records every set of the inner position, to prove the patch stream seeks its inner stream only when needed.</summary>
    private sealed class PositionCountingStream : MemoryStream
    {
        internal PositionCountingStream(byte[] data)
            : base(data)
        {
        }

        internal int PositionSets { get; private set; }

        public override long Position
        {
            get => base.Position;
            set
            {
                PositionSets++;
                base.Position = value;
            }
        }
    }

    internal static void TestFlagPatchStreamSeeksInnerStreamOnlyWhenNeeded()
    {
        var inner = new PositionCountingStream(new byte[64]);
        using var stream = new FlagPatchStream(inner, new long[] { 9, 40 });
        var buffer = new byte[8];

        // Unity reads a bundle front to back in blocks: the inner file's read buffer must survive those reads.
        for (int i = 0; i < 8; i++)
            Assert(stream.Read(buffer, 0, 8) == 8, "sequential read");
        Assert(inner.PositionSets == 0, $"sequential reads never reposition the inner stream (sets={inner.PositionSets})");

        // A seek that does not move the logical position changes nothing either.
        stream.Seek(0, SeekOrigin.Current);
        Assert(stream.Read(buffer, 0, 8) == 0 && inner.PositionSets == 0, "re-seek to the same place is free");

        // A real jump repositions exactly once, and the read after it is correct.
        stream.Seek(8, SeekOrigin.Begin);
        Assert(stream.Read(buffer, 0, 8) == 8 && buffer[1] == 1, "read after a jump sees the flag at 9");
        Assert(inner.PositionSets == 1, $"one jump, one reposition (sets={inner.PositionSets})");
        Assert(stream.Read(buffer, 0, 8) == 8 && inner.PositionSets == 1, "continuing after the jump is sequential again");

        // Argument and range hardening.
        AssertThrows<ArgumentNullException>(() => ReadOnce(stream, null!, 0, 1), "null buffer");
        AssertThrows<ArgumentOutOfRangeException>(() => ReadOnce(stream, buffer, 4, 8), "count beyond the buffer");
        AssertThrows<ArgumentOutOfRangeException>(() => ReadOnce(stream, buffer, -1, 1), "negative offset");
        AssertThrows<ArgumentException>(() => stream.Seek(0, (SeekOrigin)7), "unknown seek origin");
        stream.Seek(long.MaxValue, SeekOrigin.Begin);
        AssertThrows<IOException>(() => stream.Seek(1, SeekOrigin.Current), "seek past the supported range");
        Assert(stream.Position == long.MaxValue, "a failed seek leaves the position alone");
    }

    private static int ReadOnce(Stream stream, byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);

    // -------------------------------------------------------------------------
    // Index
    // -------------------------------------------------------------------------

    internal static void TestIndexLineRoundTripAndMalformedLines()
    {
        var entry = new StreamableBundleIndex.Entry(948432, 639212565733383503, new long[] { 38220, 39300, 39716 });
        string line = StreamableBundleIndex.FormatLine("assets/content/items/ammo/boxes/item_ammo_box_127x33.bundle", entry);
        Assert(line == "assets/content/items/ammo/boxes/item_ammo_box_127x33.bundle|948432|639212565733383503|38220,39300,39716", "line format: " + line);

        Assert(StreamableBundleIndex.TryParseLine(line, out string key, out StreamableBundleIndex.Entry parsed), "round trip parses");
        Assert(key == "assets/content/items/ammo/boxes/item_ammo_box_127x33.bundle" && parsed.Length == 948432 && parsed.Ticks == 639212565733383503
            && parsed.Offsets.SequenceEqual(entry.Offsets), "round trip values");

        // A bundle with nothing to patch keeps an empty (not missing) offset list.
        Assert(StreamableBundleIndex.TryParseLine("a/b.bundle|10|20|", out _, out StreamableBundleIndex.Entry empty) && empty.Offsets.Length == 0, "empty offsets");
        Assert(StreamableBundleIndex.FormatLine("a/b.bundle", empty) == "a/b.bundle|10|20|", "empty offsets format");

        // Offsets are sorted on load because the patch stream binary-searches them.
        Assert(StreamableBundleIndex.TryParseLine("k|1|2|30,10,20", out _, out StreamableBundleIndex.Entry unsorted)
            && unsorted.Offsets.SequenceEqual(new long[] { 10, 20, 30 }), "offsets sorted");

        foreach (string bad in new[] { "", "garbage", "k|x|1|2", "k|1|y|2", "k|1|2|3,x", "|1|2|3", "k|1|2", "k|1|2|3|4", "k|-1|2|3", "k|1|2|-3" })
            Assert(!StreamableBundleIndex.TryParseLine(bad, out _, out _), $"malformed line rejected: '{bad}'");
    }

    internal static void TestIndexScopeStalenessAndPersistence()
    {
        string root = Path.Combine(Path.GetTempPath(), "ef-streamable-" + Guid.NewGuid().ToString("N"));
        try
        {
            string items = Path.Combine(root, "assets", "content", "items");
            string weapons = Path.Combine(root, "assets", "content", "weapons", "sub");
            string other = Path.Combine(root, "assets", "content", "other");
            Directory.CreateDirectory(items);
            Directory.CreateDirectory(weapons);
            Directory.CreateDirectory(other);
            string a = Path.Combine(items, "A.bundle");
            string b = Path.Combine(weapons, "b.bundle");
            string c = Path.Combine(other, "c.bundle");
            File.WriteAllBytes(a, new byte[100]);
            File.WriteAllBytes(b, new byte[200]);
            File.WriteAllBytes(c, new byte[300]);
            File.WriteAllText(Path.Combine(items, "note.txt"), "x");

            var folders = new[] { "assets/content/items", "assets/content/weapons" };
            var index = new StreamableBundleIndex(root, folders);

            Assert(index.Key(a) == "assets/content/items/a.bundle", "key is relative and normalized: " + index.Key(a));
            Assert(index.Key(b) == "assets/content/weapons/sub/b.bundle", "nested key");
            Assert(index.Key(c) == null, "outside the folders");
            Assert(index.FindOffsets(c) == null, "out of scope has no offsets");

            List<string> files = index.EnumerateBundles();
            Assert(files.Count == 2 && files.Any(f => f.EndsWith("A.bundle")) && files.Any(f => f.EndsWith("b.bundle")), "enumerates in-scope bundles only");
            Assert(index.FindPending(files).Count == 2, "everything pending at first");

            var infoA = new FileInfo(a);
            index.Set("assets/content/items/a.bundle", infoA.Length, infoA.LastWriteTimeUtc.Ticks, new long[] { 5, 9 });
            long[]? offsets = index.FindOffsets(a);
            Assert(offsets != null && offsets.SequenceEqual(new long[] { 5, 9 }), "indexed bundle returns its offsets");
            Assert(index.FindPending(files).Count == 1, "only the unindexed bundle is pending");

            // Persist, reload into a fresh index, and the entry is still valid.
            string cache = Path.Combine(root, "cache", "ODT", "index.txt");
            var infoB = new FileInfo(b);
            index.Set("assets/content/weapons/sub/b.bundle", infoB.Length, infoB.LastWriteTimeUtc.Ticks, Array.Empty<long>());
            index.Save(cache);
            index.Save(cache);
            Assert(!Directory.GetFiles(Path.GetDirectoryName(cache)!, "*.tmp").Any(), "no temporary file is left behind");
            string[] saved = File.ReadAllLines(cache);
            Assert(saved.Length == 2 && string.CompareOrdinal(saved[0], saved[1]) < 0, "lines are sorted");

            var reloaded = new StreamableBundleIndex(root, folders);
            Assert(reloaded.Load(cache) == 2, "both entries load");
            Assert(reloaded.FindOffsets(a)!.SequenceEqual(new long[] { 5, 9 }), "reloaded offsets");
            long[]? none = reloaded.FindOffsets(b);
            Assert(none != null && none.Length == 0, "nothing-to-patch bundle stays indexed as empty, not as missing");
            reloaded.Count(out int bundles, out int textures);
            Assert(bundles == 1 && textures == 2, "counts only bundles with eligible textures");
            Assert(new StreamableBundleIndex(root, folders).Load(Path.Combine(root, "missing.txt")) == 0, "missing cache file is empty");

            // A changed timestamp or length invalidates the entry: the load then goes native until it is rescanned.
            File.SetLastWriteTimeUtc(a, infoA.LastWriteTimeUtc.AddSeconds(5));
            Assert(reloaded.FindOffsets(a) == null, "newer timestamp makes the entry stale");
            File.SetLastWriteTimeUtc(a, infoA.LastWriteTimeUtc);
            Assert(reloaded.FindOffsets(a) != null, "restored timestamp is current again");
            File.WriteAllBytes(b, new byte[201]);
            File.SetLastWriteTimeUtc(b, infoB.LastWriteTimeUtc);
            Assert(reloaded.FindOffsets(b) == null, "different length makes the entry stale");
            Assert(reloaded.FindPending(files).Count == 1, "only the changed bundle is pending");
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch
            {
                // Best-effort cleanup of the temp tree.
            }
        }
    }

    internal static void TestIndexScanRules()
    {
        string root = Path.Combine(Path.GetTempPath(), "ef-streamable-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            string items = Path.Combine(root, "assets", "content", "items");
            Directory.CreateDirectory(items);
            var paths = new List<string>();
            for (int i = 0; i < 24; i++)
            {
                string path = Path.Combine(items, $"b{i:D2}.bundle");
                File.WriteAllBytes(path, new byte[10 + i]);
                paths.Add(path);
            }

            var index = new StreamableBundleIndex(root, new[] { "assets/content/items" });
            int calls = 0;
            long[] Finder(string path)
            {
                Interlocked.Increment(ref calls);
                string name = Path.GetFileName(path);
                if (name == "b03.bundle")
                    throw new InvalidDataException("unreadable");
                return new long[] { name.Length };
            }

            int progressMax = 0;
            int scanned = index.IndexFiles(paths, CancellationToken.None, 3, Finder, done => progressMax = Math.Max(progressMax, done), out int failed);
            Assert(scanned == 24 && calls == 24, $"every pending bundle scanned exactly once (scanned={scanned}, calls={calls})");
            Assert(failed == 1 && progressMax == 24, $"failed={failed}, progress={progressMax}");
            Assert(index.FindOffsets(paths[3])!.Length == 0, "an unreadable bundle is indexed as having nothing to patch");
            Assert(index.FindOffsets(paths[4])!.Length == 1, "a scanned bundle keeps its offsets");

            // A second pass over the same files does no work.
            calls = 0;
            Assert(index.IndexFiles(paths, CancellationToken.None, 2, Finder, null, out _) == 0 && calls == 0, "current entries are not rescanned");

            // Only the changed bundle is rescanned.
            File.SetLastWriteTimeUtc(paths[7], File.GetLastWriteTimeUtc(paths[7]).AddMinutes(1));
            Assert(index.IndexFiles(paths, CancellationToken.None, 2, Finder, null, out _) == 1 && calls == 1, "only the changed bundle is rescanned");

            // Cancellation stops the scan before it starts any bundle.
            var fresh = new StreamableBundleIndex(root, new[] { "assets/content/items" });
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            calls = 0;
            Assert(fresh.IndexFiles(paths, cancelled.Token, 3, Finder, null, out _) == 0 && calls == 0, "cancelled scan does no work");

            // Cancelling mid-scan keeps what was scanned and stops early.
            using var midway = new CancellationTokenSource();
            calls = 0;
            int partial = fresh.IndexFiles(paths, midway.Token, 1, path =>
            {
                if (Interlocked.Increment(ref calls) == 5)
                    midway.Cancel();
                return Array.Empty<long>();
            }, null, out _);
            Assert(partial == 5 && fresh.FindPending(paths).Count == 19, $"partial scan keeps its entries (scanned={partial})");

            Assert(StreamableBundleIndex.ScanWorkers >= 1 && StreamableBundleIndex.ScanWorkers <= 8, "scan worker count is clamped to 1-8");
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch
            {
                // Best-effort cleanup of the temp tree.
            }
        }
    }

    internal static void TestIndexKeyAndLookupRejectUnusablePaths()
    {
        string root = Path.Combine(Path.GetTempPath(), "ef-streamable-keys-" + Guid.NewGuid().ToString("N"));
        try
        {
            string items = Path.Combine(root, "assets", "content", "items");
            Directory.CreateDirectory(items);
            string a = Path.Combine(items, "A.bundle");
            File.WriteAllBytes(a, new byte[10]);
            var folders = new[] { "assets/content/items" };
            var index = new StreamableBundleIndex(root, folders);

            // The game hands LoadFromFileAsync any string: none of these may throw, they are simply not ours.
            foreach (string bad in new[] { "", " ", "\t", "bad\0name.bundle", "http://host/assets/content/items/a.bundle", "file:///assets/content/items/a.bundle" })
            {
                Assert(index.Key(bad) == null, $"unusable path has no key: '{bad.Replace("\0", "\\0")}'");
                Assert(index.FindOffsets(bad) == null, $"unusable path has no offsets: '{bad.Replace("\0", "\\0")}'");
            }

            // A source root spelled with a trailing separator keys the same way.
            var slashed = new StreamableBundleIndex(root + Path.DirectorySeparatorChar, new[] { "assets/content/items/" });
            Assert(slashed.Key(a) == "assets/content/items/a.bundle", "trailing separators do not change the key: " + slashed.Key(a));

            // An entry whose bundle was removed behaves as not indexed instead of throwing.
            index.Set("assets/content/items/a.bundle", 10, File.GetLastWriteTimeUtc(a).Ticks, new long[] { 3 });
            Assert(index.FindOffsets(a) != null, "control: present bundle is found");
            File.Delete(a);
            Assert(index.FindOffsets(a) == null, "a removed bundle has no offsets");
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch
            {
                // Best-effort cleanup of the temp tree.
            }
        }
    }

    internal static void TestIndexScanToleratesVanishedFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), "ef-streamable-vanish-" + Guid.NewGuid().ToString("N"));
        try
        {
            string items = Path.Combine(root, "assets", "content", "items");
            Directory.CreateDirectory(items);
            var paths = new List<string>();
            for (int i = 0; i < 6; i++)
            {
                string path = Path.Combine(items, $"v{i}.bundle");
                File.WriteAllBytes(path, new byte[10 + i]);
                paths.Add(path);
            }

            var index = new StreamableBundleIndex(root, new[] { "assets/content/items" });
            File.Delete(paths[2]);

            Assert(index.FindPending(paths).Count == 5, "a vanished bundle is not pending");
            int scanned = index.IndexFiles(paths, CancellationToken.None, 2, _ => new long[] { 1 }, null, out int failed);
            Assert(scanned == 5 && failed == 0, $"the other bundles are still scanned (scanned={scanned}, failed={failed})");
            Assert(index.FindOffsets(paths[2]) == null && index.FindOffsets(paths[3])!.Length == 1, "only the vanished bundle stays unindexed");
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch
            {
                // Best-effort cleanup of the temp tree.
            }
        }
    }

    internal static void TestIndexSynchronizeNeverReplacesAValidCacheWithLess()
    {
        string root = Path.Combine(Path.GetTempPath(), "ef-streamable-sync-" + Guid.NewGuid().ToString("N"));
        try
        {
            string items = Path.Combine(root, "assets", "content", "items");
            Directory.CreateDirectory(items);
            string a = Path.Combine(items, "a.bundle");
            string b = Path.Combine(items, "b.bundle");
            File.WriteAllBytes(a, new byte[100]);
            File.WriteAllBytes(b, new byte[200]);
            string cache = Path.Combine(root, "cache", "index.txt");
            var folders = new[] { "assets/content/items" };
            long[] Finder(string path) => new long[] { 5 };

            StreamableBundleIndex.SyncStats first = new StreamableBundleIndex(root, folders).Synchronize(cache, CancellationToken.None, 2, Finder, null, null);
            Assert(first.Files == 2 && first.Scanned == 2 && first.FromCache == 0 && first.Pruned == 0, "first run scans everything");
            byte[] saved = File.ReadAllBytes(cache);
            Assert(File.ReadAllLines(cache).Length == 2, "both bundles are saved");

            // Nothing changed: nothing scanned, cache untouched.
            StreamableBundleIndex.SyncStats second = new StreamableBundleIndex(root, folders).Synchronize(cache, CancellationToken.None, 2, Finder, null, null);
            Assert(second.FromCache == 2 && second.Scanned == 0 && second.Pending == 0 && second.Pruned == 0, "second run is a no-op");
            Assert(File.ReadAllBytes(cache).SequenceEqual(saved), "unchanged index is not rewritten differently");

            // A listing that finds no bundle at all (folders missing) must not prune the cache away.
            StreamableBundleIndex.SyncStats missing = new StreamableBundleIndex(root, new[] { "assets/content/gone" }).Synchronize(cache, CancellationToken.None, 2, Finder, null, null);
            Assert(missing.Files == 0 && missing.Pruned == 0, "an empty listing prunes nothing");
            Assert(File.ReadAllBytes(cache).SequenceEqual(saved), "an empty listing leaves the cache alone");

            // A cache that cannot be read fails the run before anything is written.
            using (new FileStream(cache, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                AssertThrows<IOException>(() => new StreamableBundleIndex(root, folders).Synchronize(cache, CancellationToken.None, 2, Finder, null, null), "locked cache fails the load");
            }

            Assert(File.ReadAllBytes(cache).SequenceEqual(saved), "a failed load never rewrites the cache");

            // A deleted bundle's entry is dropped and the drop is persisted.
            File.Delete(b);
            StreamableBundleIndex.SyncStats pruned = new StreamableBundleIndex(root, folders).Synchronize(cache, CancellationToken.None, 2, Finder, null, null);
            Assert(pruned.Files == 1 && pruned.Pruned == 1 && pruned.Scanned == 0, "stale entry is pruned");
            string[] lines = File.ReadAllLines(cache);
            Assert(lines.Length == 1 && lines[0].StartsWith("assets/content/items/a.bundle|", StringComparison.Ordinal), "stale key is no longer persisted");
            Assert(!Directory.GetFiles(Path.GetDirectoryName(cache)!, "*.tmp").Any(), "no temporary file is left behind");

            // A scan that fails part-way keeps what it finished, then reports the failure.
            string root2 = Path.Combine(root, "second");
            string items2 = Path.Combine(root2, "assets", "content", "items");
            Directory.CreateDirectory(items2);
            for (int i = 0; i < 4; i++)
                File.WriteAllBytes(Path.Combine(items2, $"p{i}.bundle"), new byte[10 + i]);
            string cache2 = Path.Combine(root2, "cache", "index.txt");
            AssertThrows<AggregateException>(() => new StreamableBundleIndex(root2, folders).Synchronize(cache2, CancellationToken.None, 1, Finder, null,
                (done, total) =>
                {
                    if (done == 2)
                        throw new InvalidOperationException("progress fault");
                }), "a faulting scan reports the failure");
            var reloaded = new StreamableBundleIndex(root2, folders);
            Assert(File.Exists(cache2) && reloaded.Load(cache2) >= 2, "the finished part of a failed scan is saved");
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch
            {
                // Best-effort cleanup of the temp tree.
            }
        }
    }

    internal static void TestIndexSaveLeavesNoTemporaryFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "ef-streamable-save-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var index = new StreamableBundleIndex(root, new[] { "assets/content/items" });
            index.Set("assets/content/items/a.bundle", 1, 2, new long[] { 3 });

            // A swap that fails (the target is a directory) must not leave its uniquely named temporary file behind.
            string blocked = Path.Combine(root, "blocked.txt");
            Directory.CreateDirectory(blocked);
            AssertThrows(() => index.Save(blocked), "save onto a directory fails");
            Assert(!Directory.GetFiles(root, "*.tmp").Any(), "a failed save cleans up its temporary file");

            // Successive saves use distinct temporary names and leave only the index.
            string target = Path.Combine(root, "index.txt");
            index.Save(target);
            index.Save(target);
            Assert(File.ReadAllLines(target).Length == 1 && !Directory.GetFiles(root, "*.tmp").Any(), "repeated saves leave only the index");

            // Temporaries a killed process left behind are removed once stale; a fresh one (another instance mid-save) is kept.
            string stale = target + ".dead.tmp";
            string fresh = target + ".live.tmp";
            File.WriteAllText(stale, "x");
            File.WriteAllText(fresh, "x");
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow - TimeSpan.FromHours(1));
            index.Save(target);
            Assert(!File.Exists(stale) && File.Exists(fresh), "save removes only stale temporaries");
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch
            {
                // Best-effort cleanup of the temp tree.
            }
        }
    }

    // -------------------------------------------------------------------------
    // Live bundles
    // -------------------------------------------------------------------------

    private static string ResolveSptPath()
    {
        string? envPath = Environment.GetEnvironmentVariable("SPT_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
            return envPath;

        foreach (AssemblyMetadataAttribute attr in typeof(StreamableBundleTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (attr.Key == "SptRoot" && !string.IsNullOrWhiteSpace(attr.Value))
                return attr.Value;
        }

        return @"C:\Games\SPT";
    }

    /// <summary>An evenly spread sample of <paramref name="count"/> bundles from a sorted listing of <paramref name="folder"/>.</summary>
    private static List<string> Sample(string folder, int count)
    {
        List<string> all = Directory.EnumerateFiles(folder, "*.bundle", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToList();
        int step = Math.Max(1, all.Count / count);
        return all.Where((_, i) => i % step == 0).Take(count).ToList();
    }

    internal static void TestLiveItemBundlesReportOnlyZeroFlagBytes()
    {
        string streaming = Path.Combine(ResolveSptPath(), "EscapeFromTarkov_Data", "StreamingAssets", "Windows", "assets", "content");
        string items = Path.Combine(streaming, "items");
        string weapons = Path.Combine(streaming, "weapons");
        if (!Directory.Exists(items))
        {
            Console.WriteLine("       (skipped: no item bundles under SptRoot)");
            return;
        }

        // A spread sample of both patched folders (items and weapons), kept short: the whole-file patched read only runs
        // for small bundles, larger ones are checked at their flag offsets.
        var bundles = new List<string>(Sample(items, 120));
        int itemCount = bundles.Count;
        if (Directory.Exists(weapons))
            bundles.AddRange(Sample(weapons, 80));

        int withOffsets = 0;
        int weaponsWithOffsets = 0;
        for (int b = 0; b < bundles.Count; b++)
        {
            string path = bundles[b];
            long[] offsets = StreamableBundleIndex.ScanBundle(path);
            if (offsets.Length == 0)
                continue;
            withOffsets++;
            if (b >= itemCount)
                weaponsWithOffsets++;

            Assert(offsets.SequenceEqual(offsets.OrderBy(o => o)), $"{Path.GetFileName(path)}: offsets ascending");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            foreach (long offset in offsets)
            {
                Assert(offset > 0 && offset < stream.Length, $"{Path.GetFileName(path)}: offset {offset} inside the file");
                stream.Position = offset;
                Assert(stream.ReadByte() == 0, $"{Path.GetFileName(path)}: flag byte at {offset} must hold 0");
            }

            // The patch stream turns exactly those bytes into 1 and nothing else.
            using var patched = FlagPatchStream.Open(path, offsets);
            if (stream.Length <= 8 * 1024 * 1024)
            {
                var all = new byte[stream.Length];
                int total = 0;
                while (total < all.Length)
                {
                    int read = patched.Read(all, total, all.Length - total);
                    if (read <= 0)
                        break;
                    total += read;
                }

                Assert(total == all.Length, "patched stream reads the whole file");
                Assert(offsets.All(o => all[o] == 1), "patched stream returns 1 at each offset");

                stream.Position = 0;
                var native = new byte[all.Length];
                int nativeTotal = 0;
                while (nativeTotal < native.Length)
                    nativeTotal += stream.Read(native, nativeTotal, native.Length - nativeTotal);
                var flagSet = new HashSet<long>(offsets);
                for (int i = 0; i < all.Length; i++)
                {
                    if (!flagSet.Contains(i) && all[i] != native[i])
                        Assert(false, $"{Path.GetFileName(path)}: byte {i} differs outside the flag offsets");
                }
            }
            else
            {
                var one = new byte[1];
                foreach (long offset in offsets)
                {
                    patched.Seek(offset, SeekOrigin.Begin);
                    Assert(patched.Read(one, 0, 1) == 1 && one[0] == 1, $"{Path.GetFileName(path)}: patched stream returns 1 at {offset}");
                }
            }
        }

        Console.WriteLine($"       ({bundles.Count} bundles scanned: {itemCount} items, {bundles.Count - itemCount} weapons; {withOffsets} with eligible textures, {weaponsWithOffsets} of them weapons)");
        Assert(withOffsets > 0, "at least one real bundle has eligible textures");
    }
}
