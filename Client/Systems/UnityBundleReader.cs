// The UnityFS / SerializedFile layout handling, the type-tree walking rules and the Unity type-tree common string
// table in this file follow AssetsTools.NET (https://github.com/nesrak1/AssetsTools.NET), which is licensed as follows:
//
// MIT License
//
// Copyright (c) 2020 nesrak1
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EngineFixes.Systems;

/// <summary>
/// Minimal, Unity-free reader for the one fact the streamable-texture patch needs from an EFT asset bundle: the absolute
/// file offsets of the serialized <c>m_StreamingMipmaps</c> byte of every eligible <c>Texture2D</c>.
/// Supports exactly the game's format (UnityFS 6-8, SerializedFile 22 with embedded type trees, little-endian,
/// block info stored raw or as LZ4/LZ4HC); anything else, and any malformed byte, surfaces as an exception that the
/// caller treats as "nothing to patch".
/// </summary>
internal static class UnityBundleReader
{
    private const int Texture2DClassId = 28;
    private const int MonoBehaviourClassId = 114;
    private const uint DirectorySerializedFileFlag = 4;
    private const int SerializedFileVersion = 22;
    private const int SerializedHeaderSize = 48;
    private const int TypeTreeNodeSize = 32;
    private const int MetaFlagAlign = 0x4000;
    private const int NodeFlagArray = 1;
    private const int MaxBundleHeaderBytes = 1024;
    private const int MaxMetadataBytes = 128 * 1024 * 1024;
    private const int ObjectBufferBytes = 8192;
    private const int CompressionMask = 0x3F;
    private const uint BlocksInfoAtEndFlag = 0x80;
    private const uint BlocksAndDirectoryCombinedFlag = 0x40;
    private const uint OldWebPluginCompatibilityFlag = 0x100;
    private const uint BlockInfoPaddingAtStartFlag = 0x200;

    /// <summary>
    /// Unity's type-tree common string table: type-tree string offsets with the top bit set index into this
    /// '|'-separated list (each entry is NUL-terminated in the engine's table).
    /// </summary>
    private static readonly string CommonStrings = (
        "AABB|AnimationClip|AnimationCurve|AnimationState|Array|Base|BitField|bitset|bool|char|ColorRGBA|Component|data|deque|double|"
        + "dynamic_array|FastPropertyName|first|float|Font|GameObject|Generic Mono|GradientNEW|GUID|GUIStyle|int|list|long long|map|"
        + "Matrix4x4f|MdFour|MonoBehaviour|MonoScript|m_ByteSize|m_Curve|m_EditorClassIdentifier|m_EditorHideFlags|m_Enabled|"
        + "m_ExtensionPtr|m_GameObject|m_Index|m_IsArray|m_IsStatic|m_MetaFlag|m_Name|m_ObjectHideFlags|m_PrefabInternal|"
        + "m_PrefabParentObject|m_Script|m_StaticEditorFlags|m_Type|m_Version|Object|pair|PPtr<Component>|PPtr<GameObject>|"
        + "PPtr<Material>|PPtr<MonoBehaviour>|PPtr<MonoScript>|PPtr<Object>|PPtr<Prefab>|PPtr<Sprite>|PPtr<TextAsset>|PPtr<Texture>|"
        + "PPtr<Texture2D>|PPtr<Transform>|Prefab|Quaternionf|Rectf|RectInt|RectOffset|second|set|short|size|SInt16|SInt32|SInt64|"
        + "SInt8|staticvector|string|TextAsset|TextMesh|Texture|Texture2D|Transform|TypelessData|UInt16|UInt32|UInt64|UInt8|"
        + "unsigned int|unsigned long long|unsigned short|vector|Vector2f|Vector3f|Vector4f|m_ScriptingClassIdentifier|Gradient|"
        + "Type*|int2_storage|int3_storage|BoundsInt|m_CorrespondingSourceObject|m_PrefabInstance|m_PrefabAsset|FileSize|Hash128|")
        .Replace('|', '\0');

    // -------------------------------------------------------------------------
    // Entry point
    // -------------------------------------------------------------------------

    /// <summary>
    /// Absolute file offsets (ascending) of <c>m_StreamingMipmaps</c> for eligible textures: 2D, more than one mip level,
    /// pixels in an external stream (non-empty path, size above 0), not CPU-readable, not exempt from the mipmap limit, not
    /// Crunch-compressed, a single image, and not yet streamable. Bundles whose data blocks are compressed, and serialized
    /// files stored without type trees, have none.
    /// </summary>
    /// <exception cref="InvalidDataException">The stream is not a bundle this reader understands.</exception>
    internal static long[] FindStreamableFlagOffsets(Stream stream)
    {
        BundleLayout? bundle = ReadBundleLayout(stream);
        if (bundle == null)
            return Array.Empty<long>();

        var result = new List<long>();
        foreach (DirectoryEntry entry in bundle.Entries)
        {
            // Directory flag 4 marks a serialized assets file (as opposed to a .resS stream).
            if ((entry.Flags & DirectorySerializedFileFlag) == 0)
                continue;
            ScanSerializedFile(stream, bundle.DataStart + entry.Offset, entry.Size, result);
        }

        result.Sort();
        return result.ToArray();
    }

    // -------------------------------------------------------------------------
    // LZ4
    // -------------------------------------------------------------------------

    /// <summary>
    /// Decodes one LZ4 block (also the LZ4HC output) into <paramref name="destination"/> and returns the number of bytes written.
    /// </summary>
    /// <exception cref="InvalidDataException">The block is truncated, references data before its start or overflows the destination.</exception>
    internal static int DecodeLz4Block(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        int s = 0;
        int d = 0;
        while (s < source.Length)
        {
            int token = source[s++];
            long literal = token >> 4;
            if (literal == 15)
                literal += ReadLz4Extension(source, ref s);

            if (literal > source.Length - s || literal > destination.Length - d)
                throw new InvalidDataException("LZ4 literal run exceeds the block.");
            source.Slice(s, (int)literal).CopyTo(destination.Slice(d));
            s += (int)literal;
            d += (int)literal;

            // The last sequence of a block carries literals only.
            if (s >= source.Length)
                break;

            if (source.Length - s < 2)
                throw new InvalidDataException("LZ4 match offset is truncated.");
            int offset = source[s] | (source[s + 1] << 8);
            s += 2;
            if (offset == 0 || offset > d)
                throw new InvalidDataException("LZ4 match offset points before the start of the output.");

            long match = token & 15;
            if (match == 15)
                match += ReadLz4Extension(source, ref s);
            match += 4;
            if (match > destination.Length - d)
                throw new InvalidDataException("LZ4 match exceeds the destination.");

            int length = (int)match;
            int from = d - offset;
            if (offset >= length)
            {
                destination.Slice(from, length).CopyTo(destination.Slice(d));
            }
            else
            {
                // Overlapping match: bytes written by this copy are read again, so replicate forward.
                for (int i = 0; i < length; i++)
                    destination[d + i] = destination[from + i];
            }

            d += length;
        }

        return d;
    }

    private static long ReadLz4Extension(ReadOnlySpan<byte> source, ref int s)
    {
        long total = 0;
        int value;
        do
        {
            if (s >= source.Length)
                throw new InvalidDataException("LZ4 length extension is truncated.");
            value = source[s++];
            total += value;
        }
        while (value == 255);
        return total;
    }

    // -------------------------------------------------------------------------
    // UnityFS container
    // -------------------------------------------------------------------------

    private sealed class DirectoryEntry
    {
        internal long Offset;
        internal long Size;
        internal uint Flags;
    }

    private sealed class BundleLayout
    {
        internal long DataStart;
        internal List<DirectoryEntry> Entries = new();
    }

    /// <returns>The directory of an uncompressed bundle, or <c>null</c> when any data block is compressed.</returns>
    private static BundleLayout? ReadBundleLayout(Stream stream)
    {
        long length = stream.Length;
        int headLength = (int)Math.Min(MaxBundleHeaderBytes, length);
        byte[] head = new byte[headLength];
        ReadAt(stream, 0, head, headLength);

        var header = new ByteReader(head, bigEndian: true, baseOffset: 0);
        if (header.ReadCString() != "UnityFS")
            throw new InvalidDataException("Not a UnityFS bundle.");
        uint version = header.ReadUInt32();
        if (version < 6 || version > 8)
            throw new NotSupportedException("Unsupported UnityFS version " + version + ".");
        header.ReadCString(); // player version ("5.x.x")
        header.ReadCString(); // engine version
        long totalSize = header.ReadInt64();
        uint compressedInfoSize = header.ReadUInt32();
        uint uncompressedInfoSize = header.ReadUInt32();
        uint flags = header.ReadUInt32();
        if (totalSize != length)
            throw new InvalidDataException("Bundle size does not match its header.");
        if ((flags & OldWebPluginCompatibilityFlag) != 0)
            throw new NotSupportedException("Bundle uses the old web plugin header layout.");
        if ((flags & BlocksAndDirectoryCombinedFlag) == 0)
            throw new NotSupportedException("Bundle stores block and directory info separately.");
        if (compressedInfoSize > MaxMetadataBytes || uncompressedInfoSize > MaxMetadataBytes)
            throw new InvalidDataException("Bundle block info is implausibly large.");

        // The data section starts right after the block info (or at the aligned header when the info is at the end);
        // UnityFS 7+ aligns the header to 16, and the padding flag aligns the data start to 16 as well.
        long headerEnd = header.Position;
        long aligned = version >= 7 ? (headerEnd + 15) & ~15L : headerEnd;
        long infoOffset;
        long dataStart;
        if ((flags & BlocksInfoAtEndFlag) != 0)
        {
            infoOffset = length - compressedInfoSize;
            dataStart = aligned;
        }
        else
        {
            infoOffset = aligned;
            dataStart = infoOffset + compressedInfoSize;
        }

        if ((flags & BlockInfoPaddingAtStartFlag) != 0)
            dataStart = (dataStart + 15) & ~15L;

        if (infoOffset < headerEnd || infoOffset + compressedInfoSize > length)
            throw new InvalidDataException("Bundle block info lies outside the file.");

        byte[] compressed = new byte[compressedInfoSize];
        ReadAt(stream, infoOffset, compressed, compressed.Length);
        byte[] info;
        switch ((int)(flags & CompressionMask))
        {
            case 0:
                if (uncompressedInfoSize != compressedInfoSize)
                    throw new InvalidDataException("Raw block info sizes differ.");
                info = compressed;
                break;
            case 2:
            case 3:
                info = new byte[uncompressedInfoSize];
                if (DecodeLz4Block(compressed, info) != info.Length)
                    throw new InvalidDataException("LZ4 block info decoded to an unexpected size.");
                break;
            default:
                throw new NotSupportedException("Unsupported block info compression " + (flags & CompressionMask) + ".");
        }

        var reader = new ByteReader(info, bigEndian: true, baseOffset: 0);
        reader.Skip(16); // block info hash
        int blockCount = reader.ReadInt32();
        if (blockCount < 0 || blockCount > reader.Remaining / 10)
            throw new InvalidDataException("Bundle block count is invalid.");
        bool compressedData = false;
        long dataSize = 0;
        for (int i = 0; i < blockCount; i++)
        {
            uint uncompressedSize = reader.ReadUInt32();
            uint compressedSize = reader.ReadUInt32();
            if ((reader.ReadUInt16() & CompressionMask) != 0)
                compressedData = true;
            else if (uncompressedSize != compressedSize)
                throw new InvalidDataException("Raw data block sizes differ.");
            dataSize += uncompressedSize;
        }

        if (compressedData)
            return null;

        // The blocks are raw, so directory offsets map straight to file offsets; they must fit the file.
        long dataLimit = (flags & BlocksInfoAtEndFlag) != 0 ? infoOffset : length;
        if (dataStart > dataLimit || dataSize > dataLimit - dataStart)
            throw new InvalidDataException("Bundle data blocks lie outside the file.");

        int entryCount = reader.ReadInt32();
        if (entryCount < 0 || entryCount > reader.Remaining / 21)
            throw new InvalidDataException("Bundle directory count is invalid.");
        var layout = new BundleLayout { DataStart = dataStart };
        for (int i = 0; i < entryCount; i++)
        {
            var entry = new DirectoryEntry
            {
                Offset = reader.ReadInt64(),
                Size = reader.ReadInt64(),
                Flags = reader.ReadUInt32(),
            };
            reader.ReadCString(); // entry name
            if (entry.Offset < 0 || entry.Size < 0 || entry.Offset > dataSize || entry.Size > dataSize - entry.Offset)
                throw new InvalidDataException("Bundle directory entry lies outside the data blocks.");
            layout.Entries.Add(entry);
        }

        return layout;
    }

    // -------------------------------------------------------------------------
    // SerializedFile
    // -------------------------------------------------------------------------

    /// <summary>One entry of a serialized type tree (flattened, depth in <see cref="Level"/>).</summary>
    private struct TypeTreeNode
    {
        internal byte Level;
        internal byte Flags;
        internal int ByteSize;
        internal int MetaFlags;
    }

    private sealed class TypeTree
    {
        internal TypeTreeNode[] Nodes = Array.Empty<TypeTreeNode>();
        internal string[] TypeNames = Array.Empty<string>();
        internal string[] Names = Array.Empty<string>();

        /// <summary>For each node, the index of the first node after its subtree.</summary>
        internal int[] SubtreeEnd = Array.Empty<int>();
    }

    private static void ScanSerializedFile(Stream stream, long entryStart, long entrySize, List<long> result)
    {
        if (entrySize < SerializedHeaderSize)
            throw new InvalidDataException("Serialized file is too small.");

        byte[] headerBytes = new byte[SerializedHeaderSize];
        ReadAt(stream, entryStart, headerBytes, headerBytes.Length);

        // The header is always big-endian; the metadata that follows uses the file's own endianness.
        var header = new ByteReader(headerBytes, bigEndian: true, baseOffset: 0);
        header.Skip(8); // legacy metadata size + legacy file size
        uint version = header.ReadUInt32();
        if (version != SerializedFileVersion)
            throw new NotSupportedException("Unsupported serialized file version " + version + ".");
        header.Skip(4); // legacy data offset
        byte endianness = header.ReadByte();
        header.Skip(3);
        if (endianness != 0)
            throw new NotSupportedException("Big-endian serialized files are not supported.");
        header.Skip(4); // metadata size
        header.ReadInt64(); // file size
        long dataOffset = header.ReadInt64();
        if (dataOffset < SerializedHeaderSize || dataOffset > entrySize || dataOffset - SerializedHeaderSize > MaxMetadataBytes)
            throw new InvalidDataException("Serialized file data offset is invalid.");

        byte[] metadata = new byte[dataOffset - SerializedHeaderSize];
        ReadAt(stream, entryStart + SerializedHeaderSize, metadata, metadata.Length);
        var reader = new ByteReader(metadata, bigEndian: false, baseOffset: SerializedHeaderSize);

        reader.ReadCString(); // engine version (stripped to 5.x.x or empty)
        reader.Skip(4); // target platform
        bool hasTypeTree = reader.ReadByte() != 0;
        int typeCount = reader.ReadInt32();
        if (typeCount < 0 || typeCount > reader.Remaining / 22)
            throw new InvalidDataException("Serialized file type count is invalid.");

        var classIds = new int[typeCount];
        var trees = new TypeTree?[typeCount];
        for (int i = 0; i < typeCount; i++)
        {
            int classId = reader.ReadInt32();
            reader.Skip(1); // is stripped
            short scriptTypeIndex = unchecked((short)reader.ReadUInt16());

            // A script id hash precedes the type hash for MonoBehaviour, for an unknown class id and for any script-backed type.
            if (classId == MonoBehaviourClassId || classId == -1 || scriptTypeIndex >= 0)
                reader.Skip(16);
            reader.Skip(16); // type hash
            classIds[i] = classId;

            // The type tree and the dependency list that follows it exist only together: a file stored without type
            // trees has neither, and reading a dependency count there would shift every later field.
            if (hasTypeTree)
            {
                trees[i] = ReadTypeTree(reader, keep: classId == Texture2DClassId);
                int dependencies = reader.ReadInt32();
                if (dependencies < 0 || dependencies > reader.Remaining / 4)
                    throw new InvalidDataException("Serialized type dependency count is invalid.");
                reader.Skip(dependencies * 4);
            }
        }

        int objectCount = reader.ReadInt32();
        if (objectCount < 0 || objectCount > reader.Remaining / 20)
            throw new InvalidDataException("Serialized file object count is invalid.");

        ObjectReader? objectReader = null;
        for (int i = 0; i < objectCount; i++)
        {
            reader.Align(4);
            reader.ReadInt64(); // path id
            long byteStart = reader.ReadInt64();
            uint byteSize = reader.ReadUInt32();
            int typeIndex = reader.ReadInt32();
            if (typeIndex < 0 || typeIndex >= typeCount)
                throw new InvalidDataException("Serialized object type index is invalid.");

            TypeTree? tree = trees[typeIndex];
            if (classIds[typeIndex] != Texture2DClassId || tree == null)
                continue;

            // byteStart comes from the file: compare against the remaining size instead of adding, so it cannot overflow.
            long dataSize = entrySize - dataOffset;
            if (byteStart < 0 || byteStart > dataSize || byteSize > dataSize - byteStart)
                throw new InvalidDataException("Serialized object lies outside the file.");

            long start = dataOffset + byteStart;
            long end = start + byteSize;

            objectReader ??= new ObjectReader(stream, entryStart);
            objectReader.Begin(start, end);
            if (TryFindFlag(objectReader, tree, out long flagPosition))
                result.Add(entryStart + flagPosition);
        }
    }

    private static TypeTree? ReadTypeTree(ByteReader reader, bool keep)
    {
        int nodeCount = reader.ReadInt32();
        int stringBufferSize = reader.ReadInt32();
        if (nodeCount < 0 || stringBufferSize < 0 || (long)nodeCount * TypeTreeNodeSize + stringBufferSize > reader.Remaining)
            throw new InvalidDataException("Type tree size is invalid.");

        int nodeStart = reader.Index;
        reader.Skip(nodeCount * TypeTreeNodeSize);
        int stringStart = reader.Index;
        reader.Skip(stringBufferSize);
        if (!keep)
            return null;
        if (nodeCount == 0)
            throw new InvalidDataException("Texture2D type tree is empty.");

        ReadOnlySpan<byte> nodeBytes = reader.Slice(nodeStart, nodeCount * TypeTreeNodeSize);
        ReadOnlySpan<byte> strings = reader.Slice(stringStart, stringBufferSize);
        var tree = new TypeTree
        {
            Nodes = new TypeTreeNode[nodeCount],
            TypeNames = new string[nodeCount],
            Names = new string[nodeCount],
            SubtreeEnd = new int[nodeCount],
        };
        for (int i = 0; i < nodeCount; i++)
        {
            ReadOnlySpan<byte> raw = nodeBytes.Slice(i * TypeTreeNodeSize, TypeTreeNodeSize);
            tree.Nodes[i] = new TypeTreeNode
            {
                Level = raw[2],
                Flags = raw[3],
                ByteSize = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(12)),
                MetaFlags = BinaryPrimitives.ReadInt32LittleEndian(raw.Slice(20)),
            };
            tree.TypeNames[i] = ReadTypeString(BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(4)), strings);
            tree.Names[i] = ReadTypeString(BinaryPrimitives.ReadUInt32LittleEndian(raw.Slice(8)), strings);
        }

        if (tree.Nodes[0].Level != 0)
            throw new InvalidDataException("Type tree root is not at level 0.");
        for (int i = nodeCount - 1; i >= 0; i--)
        {
            int end = i + 1;
            while (end < nodeCount && tree.Nodes[end].Level > tree.Nodes[i].Level)
                end = tree.SubtreeEnd[end];
            tree.SubtreeEnd[i] = end;
        }

        return tree;
    }

    private static string ReadTypeString(uint offset, ReadOnlySpan<byte> localStrings)
    {
        if ((offset & 0x80000000u) != 0)
        {
            int at = (int)(offset & 0x7FFFFFFFu);
            if (at >= CommonStrings.Length)
                return string.Empty;
            int stop = CommonStrings.IndexOf('\0', at);
            return CommonStrings.Substring(at, (stop < 0 ? CommonStrings.Length : stop) - at);
        }

        if (offset >= localStrings.Length)
            return string.Empty;
        ReadOnlySpan<byte> tail = localStrings.Slice((int)offset);
        int length = tail.IndexOf((byte)0);
        if (length < 0)
            length = tail.Length;
        return Encoding.UTF8.GetString(tail.Slice(0, length));
    }

    // -------------------------------------------------------------------------
    // Texture2D walking
    // -------------------------------------------------------------------------

    /// <summary>
    /// Reads one <c>Texture2D</c> in type-tree order up to and including <c>m_StreamData</c>; true when it is eligible,
    /// with the serialized-file-relative position of its <c>m_StreamingMipmaps</c> byte.
    /// </summary>
    private static bool TryFindFlag(ObjectReader reader, TypeTree tree, out long flagPosition)
    {
        long flag = -1;
        bool streaming = true;
        bool readable = true;
        bool ignoreLimit = false;
        long mips = 0;
        long dimension = 0;
        long external = 0;
        long format = 0;
        long imageCount = 1;
        long pathLength = 0;

        int count = tree.Nodes.Length;
        int index = 1;
        while (index < count && tree.Nodes[index].Level == 1)
        {
            string name = tree.Names[index];
            if (name == "m_StreamingMipmaps")
                flag = reader.Position;

            if (name == "m_StreamData")
            {
                int streamEnd = tree.SubtreeEnd[index];
                int child = index + 1;
                while (child < streamEnd)
                {
                    string childName = tree.Names[child];
                    child = Walk(reader, tree, child);

                    // After a string or array the last scalar is its length.
                    if (childName == "size")
                        external = reader.LastScalar;
                    else if (childName == "path")
                        pathLength = reader.LastScalar;
                }

                break;
            }

            index = Walk(reader, tree, index);
            switch (name)
            {
                case "m_MipCount":
                    mips = reader.LastScalar;
                    break;
                case "m_IsReadable":
                    readable = reader.LastScalar != 0;
                    break;
                case "m_IgnoreMipmapLimit":
                    ignoreLimit = reader.LastScalar != 0;
                    break;
                case "m_StreamingMipmaps":
                    streaming = reader.LastScalar != 0;
                    break;
                case "m_TextureDimension":
                    dimension = reader.LastScalar;
                    break;
                case "m_TextureFormat":
                    format = reader.LastScalar;
                    break;
                case "m_ImageCount":
                    imageCount = reader.LastScalar;
                    break;
            }
        }

        flagPosition = flag;

        // Crunch-compressed textures, several images per texture and a stream without a file are never marked: the
        // streaming system cannot serve them from a .resS stream (conservative; none of EFT's item and weapon bundles has any).
        return !(flag < 0 || streaming || readable || ignoreLimit || mips <= 1 || dimension != 2 || external <= 0
            || IsCrunchFormat(format) || imageCount > 1 || pathLength <= 0);
    }

    /// <summary>TextureFormat DXT1Crunched, DXT5Crunched, ETC_RGB4Crunched and ETC2_RGBA8Crunched.</summary>
    private static bool IsCrunchFormat(long format) => format is 28 or 29 or 64 or 65;

    /// <summary>Reads (skips) the value of the node at <paramref name="index"/> and returns the index after its subtree.</summary>
    private static int Walk(ObjectReader reader, TypeTree tree, int index)
    {
        TypeTreeNode node = tree.Nodes[index];
        int end = tree.SubtreeEnd[index];

        if (tree.TypeNames[index] == "TypelessData")
        {
            // Declared as { int size; byte data } but serialized as size followed by size raw bytes.
            reader.Skip(reader.ReadScalar(4));
        }
        else if ((node.Flags & NodeFlagArray) != 0)
        {
            int sizeNode = index + 1;
            if (sizeNode >= end)
                throw new InvalidDataException("Array node has no children.");
            int element = tree.SubtreeEnd[sizeNode];
            if (element >= end)
                throw new InvalidDataException("Array node has no element template.");

            long length = reader.ReadScalar(4);
            if (length < 0 || length > reader.Remaining)
                throw new InvalidDataException("Array length is invalid.");
            TypeTreeNode elementNode = tree.Nodes[element];
            if (tree.SubtreeEnd[element] == element + 1
                && elementNode.ByteSize > 0
                && (elementNode.MetaFlags & MetaFlagAlign) == 0)
            {
                if (length > reader.Remaining / elementNode.ByteSize)
                    throw new InvalidDataException("Array payload exceeds remaining object bytes.");
                reader.Skip(length * elementNode.ByteSize);
            }
            else
            {
                for (long i = 0; i < length; i++)
                    Walk(reader, tree, element);
            }
        }
        else if (end == index + 1)
        {
            int size = node.ByteSize;
            if (size == 1 || size == 2 || size == 4 || size == 8)
                reader.ReadScalar(size);
            else if (size > 0)
                reader.Skip(size);
            else
                throw new InvalidDataException("Primitive type-tree node has no size.");
        }
        else
        {
            int child = index + 1;
            while (child < end)
                child = Walk(reader, tree, child);
        }

        if ((node.MetaFlags & MetaFlagAlign) != 0)
            reader.Align4();
        return end;
    }

    /// <summary>
    /// Cursor over one serialized object read straight from the bundle file. Positions are relative to the start of the
    /// serialized file, which is the frame Unity aligns in; reads are confined to the object.
    /// </summary>
    private sealed class ObjectReader
    {
        private readonly Stream _stream;
        private readonly long _fileStart;
        private readonly byte[] _buffer = new byte[ObjectBufferBytes];
        private long _bufferStart;
        private int _bufferLength;
        private long _position;
        private long _end;

        internal ObjectReader(Stream stream, long fileStart)
        {
            _stream = stream;
            _fileStart = fileStart;
        }

        /// <summary>Value of the most recent primitive read.</summary>
        internal long LastScalar { get; private set; }

        internal long Position => _position;

        internal long Remaining => _end - _position;

        internal void Begin(long start, long end)
        {
            _position = start;
            _end = end;
            _bufferLength = 0;
            LastScalar = 0;
        }

        internal void Skip(long count)
        {
            if (count < 0 || count > _end - _position)
                throw new InvalidDataException("Skip leaves the serialized object.");
            _position += count;
        }

        internal void Align4()
        {
            _position = (_position + 3) & ~3L;
        }

        /// <summary>Reads a little-endian primitive of 1, 2, 4 or 8 bytes (4 and 8 sign-extended).</summary>
        internal long ReadScalar(int size)
        {
            if (size > _end - _position)
                throw new InvalidDataException("Read leaves the serialized object.");
            if (_position < _bufferStart || _position + size > _bufferStart + _bufferLength)
            {
                int count = (int)Math.Min(ObjectBufferBytes, _end - _position);
                ReadAt(_stream, _fileStart + _position, _buffer, count);
                _bufferStart = _position;
                _bufferLength = count;
            }

            int at = (int)(_position - _bufferStart);
            long value = size switch
            {
                1 => _buffer[at],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(_buffer.AsSpan(at)),
                4 => BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(at)),
                8 => BinaryPrimitives.ReadInt64LittleEndian(_buffer.AsSpan(at)),
                _ => throw new InvalidDataException("Unsupported primitive size."),
            };
            _position += size;
            LastScalar = value;
            return value;
        }
    }

    // -------------------------------------------------------------------------
    // Byte access
    // -------------------------------------------------------------------------

    private static void ReadAt(Stream stream, long position, byte[] buffer, int count)
    {
        stream.Seek(position, SeekOrigin.Begin);
        int total = 0;
        while (total < count)
        {
            int read = stream.Read(buffer, total, count - total);
            if (read <= 0)
                throw new EndOfStreamException();
            total += read;
        }
    }

    /// <summary>Bounds-checked sequential reader over an in-memory region; throws <see cref="InvalidDataException"/> past the end.</summary>
    private sealed class ByteReader
    {
        private readonly byte[] _data;
        private readonly bool _bigEndian;
        private readonly int _baseOffset;
        private int _index;

        internal ByteReader(byte[] data, bool bigEndian, int baseOffset)
        {
            _data = data;
            _bigEndian = bigEndian;
            _baseOffset = baseOffset;
        }

        internal int Index => _index;

        /// <summary>Position in the frame the region was cut from (alignment is relative to that frame).</summary>
        internal long Position => _baseOffset + _index;

        internal int Remaining => _data.Length - _index;

        internal ReadOnlySpan<byte> Slice(int start, int length) => new(_data, start, length);

        internal void Skip(int count)
        {
            if (count < 0 || count > Remaining)
                throw new InvalidDataException("Skip leaves the region.");
            _index += count;
        }

        internal void Align(int alignment)
        {
            int misalignment = (int)((_baseOffset + _index) % alignment);
            if (misalignment != 0)
                Skip(alignment - misalignment);
        }

        internal byte ReadByte()
        {
            Skip(1);
            return _data[_index - 1];
        }

        internal ushort ReadUInt16()
        {
            Skip(2);
            ReadOnlySpan<byte> span = _data.AsSpan(_index - 2, 2);
            return _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(span) : BinaryPrimitives.ReadUInt16LittleEndian(span);
        }

        internal uint ReadUInt32()
        {
            Skip(4);
            ReadOnlySpan<byte> span = _data.AsSpan(_index - 4, 4);
            return _bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(span) : BinaryPrimitives.ReadUInt32LittleEndian(span);
        }

        internal int ReadInt32() => unchecked((int)ReadUInt32());

        internal long ReadInt64()
        {
            Skip(8);
            ReadOnlySpan<byte> span = _data.AsSpan(_index - 8, 8);
            return _bigEndian ? BinaryPrimitives.ReadInt64BigEndian(span) : BinaryPrimitives.ReadInt64LittleEndian(span);
        }

        internal string ReadCString()
        {
            int stop = Array.IndexOf(_data, (byte)0, _index);
            if (stop < 0)
                throw new InvalidDataException("Unterminated string.");
            string text = Encoding.UTF8.GetString(_data, _index, stop - _index);
            _index = stop + 1;
            return text;
        }
    }
}
