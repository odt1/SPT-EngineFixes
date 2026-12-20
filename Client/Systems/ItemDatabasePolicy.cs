using System;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EngineFixes.Systems;

/// <summary>What to do with the loaded item database once both fingerprints are in.</summary>
public enum ItemDatabaseDecision : byte
{
    /// <summary>The server's list differs from the loaded one: the game loads it again.</summary>
    Reload = 0,

    /// <summary>The server's list is the one already loaded: the loaded database is kept.</summary>
    Reuse = 1,

    /// <summary>A fingerprint is missing, so nothing can be compared: the game loads the list and the check stops.</summary>
    GiveUp = 2,
}

/// <summary>
/// Pure decisions and zero-LOH streaming SHA-1 fingerprinting for keeping the loaded item database while the
/// server's item list is unchanged. Compiled into both EngineFixes.Client (netstandard2.1) and
/// EngineFixes.Tests (net10.0).
/// </summary>
public static class ItemDatabasePolicy
{
    /// <summary>A shorter response body is an error reply, not an item list.</summary>
    public const int MinItemListBytes = 1024;

    /// <summary>How long a check may wait for its fingerprints before the game loads the list the vanilla way.</summary>
    public const int FingerprintTimeoutMs = 20_000;

    /// <summary>Known BepInEx GUIDs / Harmony IDs of SPT Speedups and its legacy standalone predecessor.</summary>
    public static readonly string[] SpeedupsHarmonyOwners =
    {
        "com.kaz.speedups",
        "com.local.speedups",
        "com.local.postraidspeedup",
    };

    /// <summary>True when <paramref name="owner"/> matches SPT Speedups (current or legacy GUID).</summary>
    public static bool IsSpeedupsHarmonyOwner(string? owner)
    {
        if (string.IsNullOrEmpty(owner))
            return false;

        for (int i = 0; i < SpeedupsHarmonyOwners.Length; i++)
        {
            if (string.Equals(owner, SpeedupsHarmonyOwners[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private const int StreamBufferBytes = 65_536;
    private const int StringChunkChars = 16_384;

    /// <summary>
    /// RFC 1950 zlib stream header check (CM == 8 deflate, CINFO &lt;= 7, no preset dictionary, FCHECK divisible by 31).
    /// Matches all standard zlib compression levels (e.g. 0x78 0x01 / 0x5E / 0x9C / 0xDA) and never matches UTF-8 JSON.
    /// </summary>
    public static bool IsZlibHeader(byte cmf, byte flg)
        => (cmf & 0x0F) == 8
        && (cmf >> 4) <= 7
        && (flg & 0x20) == 0
        && ((cmf * 256 + flg) % 31) == 0;

    /// <summary>
    /// Fingerprint of a raw <c>/client/items</c> response body: its byte length and SHA-1. SHA-1 only has to tell two
    /// server responses apart here, nothing relies on it for security. Returns <see langword="null"/> for a body that
    /// cannot be an item list.
    /// </summary>
    public static string? Fingerprint(byte[]? body)
    {
        if (body == null || body.Length < MinItemListBytes)
            return null;

        using SHA1 sha = SHA1.Create();
        return body.Length + ":" + Convert.ToBase64String(sha.ComputeHash(body));
    }

    /// <summary>
    /// Streaming UTF-8 byte-length + SHA-1 fingerprint of a decoded JSON string with zero LOH allocations.
    /// Produces the exact same fingerprint as <see cref="Fingerprint(byte[]?)"/> over <c>Encoding.UTF8.GetBytes(text)</c>,
    /// including multi-byte characters and surrogate pairs crossing chunk boundaries.
    /// </summary>
    public static string? FingerprintUtf8String(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;

        // Every UTF-16 char encodes to at most 3 UTF-8 bytes (surrogate pair = 2 chars -> 4 bytes = 2 bytes/char),
        // so a single 64 KB byte buffer always holds an entire 16,384-char chunk with zero LOH allocation.
        char[] charBuf = new char[StringChunkChars];
        byte[] byteBuf = new byte[StreamBufferBytes];
        Encoder encoder = Encoding.UTF8.GetEncoder();

        using SHA1 sha = SHA1.Create();
        long totalBytes = 0;
        int len = text!.Length;
        int pos = 0;

        while (pos < len)
        {
            int count = Math.Min(StringChunkChars, len - pos);
            text.CopyTo(pos, charBuf, 0, count);
            pos += count;
            bool isLast = pos == len;

            int charOffset = 0;
            int remaining = count;
            while (true)
            {
                encoder.Convert(
                    charBuf,
                    charOffset,
                    remaining,
                    byteBuf,
                    0,
                    byteBuf.Length,
                    flush: isLast,
                    out int charsUsed,
                    out int bytesUsed,
                    out bool completed);

                if (bytesUsed > 0)
                {
                    sha.TransformBlock(byteBuf, 0, bytesUsed, null, 0);
                    totalBytes += bytesUsed;
                }

                charOffset += charsUsed;
                remaining -= charsUsed;
                if (completed && remaining == 0)
                    break;
            }
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        if (totalBytes < MinItemListBytes)
            return null;

        return totalBytes + ":" + Convert.ToBase64String(sha.Hash!);
    }

    /// <summary>
    /// Streaming fingerprint of an HTTP response stream (plain UTF-8 JSON or RFC 1950 zlib-compressed UTF-8 JSON)
    /// using a single 64 KB buffer (zero LOH allocations). Automatically detects a zlib header and inflates via
    /// <see cref="DeflateStream"/> so compressed remote responses and uncompressed loopback responses produce the
    /// exact same fingerprint.
    /// </summary>
    public static async Task<string?> FingerprintHttpStreamAsync(Stream stream, CancellationToken cancellationToken)
    {
        if (stream == null)
            return null;

        byte[] header = new byte[2];
        int headerRead = 0;
        while (headerRead < 2)
        {
            int n = await stream.ReadAsync(header, headerRead, 2 - headerRead, cancellationToken).ConfigureAwait(false);
            if (n == 0)
                return null;
            headerRead += n;
        }

        byte[] buffer = new byte[StreamBufferBytes];
        using SHA1 sha = SHA1.Create();
        long totalBytes = 0;

        if (IsZlibHeader(header[0], header[1]))
        {
            using var deflate = new DeflateStream(stream, CompressionMode.Decompress, leaveOpen: true);
            while (true)
            {
                int n = await deflate.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                    break;
                sha.TransformBlock(buffer, 0, n, null, 0);
                totalBytes += n;
            }
        }
        else
        {
            sha.TransformBlock(header, 0, 2, null, 0);
            totalBytes = 2;
            while (true)
            {
                int n = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false);
                if (n <= 0)
                    break;
                sha.TransformBlock(buffer, 0, n, null, 0);
                totalBytes += n;
            }
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        if (totalBytes < MinItemListBytes)
            return null;

        return totalBytes + ":" + Convert.ToBase64String(sha.Hash!);
    }

    /// <summary>
    /// The loaded database is kept only when both fingerprints are known and equal. A missing fingerprint never counts as a
    /// match, including two missing ones.
    /// </summary>
    public static ItemDatabaseDecision Decide(string? loadedFingerprint, string? serverFingerprint)
    {
        if (string.IsNullOrEmpty(loadedFingerprint) || string.IsNullOrEmpty(serverFingerprint))
            return ItemDatabaseDecision.GiveUp;

        return string.Equals(loadedFingerprint, serverFingerprint, StringComparison.Ordinal)
            ? ItemDatabaseDecision.Reuse
            : ItemDatabaseDecision.Reload;
    }
}
