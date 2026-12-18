using System;
using System.Security.Cryptography;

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
/// Pure decisions for keeping the loaded item database while the server's item list is unchanged. Compiled into both
/// EngineFixes.Client (netstandard2.1) and EngineFixes.Tests (net10.0).
/// </summary>
public static class ItemDatabasePolicy
{
    /// <summary>A shorter response body is an error reply, not an item list.</summary>
    public const int MinItemListBytes = 1024;

    /// <summary>How long a check may wait for its fingerprints before the game loads the list the vanilla way.</summary>
    public const int FingerprintTimeoutMs = 20_000;

    /// <summary>
    /// Fingerprint of a raw <c>/client/items</c> response body: its length and SHA-1. SHA-1 only has to tell two server
    /// responses apart here, nothing relies on it for security. Returns <see langword="null"/> for a body that cannot be an
    /// item list.
    /// </summary>
    public static string? Fingerprint(byte[]? body)
    {
        if (body == null || body.Length < MinItemListBytes)
            return null;

        using SHA1 sha = SHA1.Create();
        return body.Length + ":" + Convert.ToBase64String(sha.ComputeHash(body));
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
