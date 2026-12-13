using System;

namespace EngineFixes.Core;

internal readonly struct JsonEnvelopeResult
{
    public readonly int Err;
    public readonly uint Crc;
    public readonly bool HasNonNullData;
    public readonly int DataStart;
    public readonly int DataLength;

    public JsonEnvelopeResult(int err, uint crc, bool hasNonNullData, int dataStart, int dataLength)
    {
        Err = err;
        Crc = crc;
        HasNonNullData = hasNonNullData;
        DataStart = dataStart;
        DataLength = dataLength;
    }
}

/// <summary>
/// Strict, zero-DOM RFC 8259 scanner for EFT's top-level <c>JsonResponse</c> envelope
/// (<c>{"err":0,"errmsg":null,"crc":...,"data":...}</c>).
///
/// Validates the top-level object structure, reads <c>err</c>, <c>errmsg</c>, and <c>crc</c>,
/// and locates the exact character slice <c>[DataStart, DataStart + DataLength)</c> of <c>"data"</c>
/// without constructing an intermediate <c>JObject</c>/<c>JProperty</c>/<c>JValue</c> DOM tree.
///
/// Fails closed (returns <see langword="false"/> so vanilla Newtonsoft.Json runs unchanged) on:
///   - <c>err != 0</c> or non-null <c>errmsg</c>,
///   - any unknown top-level property name or duplicate known property,
///   - non-standard JSON syntax, malformed strings/escapes, mismatched <c>{}</c>/<c>[]</c>,
///     excessive nesting depth (&gt; 1024), or trailing non-whitespace characters.
/// </summary>
internal static class JsonEnvelopeScanner
{
    private const int MaxNestingDepth = 1024;

    private const int SeenErr = 1;
    private const int SeenErrMsg = 2;
    private const int SeenData = 4;
    private const int SeenCrc = 8;

    public static bool TryParseSuccessEnvelope(string json, out JsonEnvelopeResult result)
    {
        result = default;
        if (string.IsNullOrEmpty(json))
            return false;

        int len = json.Length;
        int pos = 0;
        SkipWhitespace(json, ref pos, len);
        if (pos >= len || json[pos] != '{')
            return false;
        pos++;

        int seen = 0;
        int err = 0;
        uint crc = 0;
        bool hasNonNullData = false;
        int dataStart = 0;
        int dataLength = 0;

        SkipWhitespace(json, ref pos, len);
        if (pos >= len)
            return false;

        if (json[pos] != '}')
        {
            while (true)
            {
                if (pos >= len || json[pos] != '"')
                    return false;

                int keyStart = pos + 1;
                if (!SkipSimpleAsciiKey(json, ref pos, len, out int keyLen))
                    return false;

                SkipWhitespace(json, ref pos, len);
                if (pos >= len || json[pos] != ':')
                    return false;
                pos++;
                SkipWhitespace(json, ref pos, len);
                if (pos >= len)
                    return false;

                if (EqualsKey(json, keyStart, keyLen, "err"))
                {
                    if ((seen & SeenErr) != 0)
                        return false;
                    seen |= SeenErr;
                    if (!TryReadInt32(json, ref pos, len, out err) || err != 0)
                        return false;
                }
                else if (EqualsKey(json, keyStart, keyLen, "errmsg"))
                {
                    if ((seen & SeenErrMsg) != 0)
                        return false;
                    seen |= SeenErrMsg;
                    // Only fast-path when errmsg is JSON null; any non-null message falls back to vanilla.
                    if (!TryConsumeLiteral(json, ref pos, len, "null"))
                        return false;
                }
                else if (EqualsKey(json, keyStart, keyLen, "crc"))
                {
                    if ((seen & SeenCrc) != 0)
                        return false;
                    seen |= SeenCrc;
                    if (!TryReadUInt32(json, ref pos, len, out crc))
                        return false;
                }
                else if (EqualsKey(json, keyStart, keyLen, "data"))
                {
                    if ((seen & SeenData) != 0)
                        return false;
                    seen |= SeenData;

                    int valStart = pos;
                    if (json[pos] == 'n')
                    {
                        if (!TryConsumeLiteral(json, ref pos, len, "null"))
                            return false;
                        hasNonNullData = false;
                    }
                    else
                    {
                        if (!SkipJsonValue(json, ref pos, len))
                            return false;
                        hasNonNullData = true;
                        dataStart = valStart;
                        dataLength = pos - valStart;
                    }
                }
                else
                {
                    // Unknown top-level key: fail closed to vanilla.
                    return false;
                }

                SkipWhitespace(json, ref pos, len);
                if (pos >= len)
                    return false;

                char sep = json[pos];
                if (sep == ',')
                {
                    pos++;
                    SkipWhitespace(json, ref pos, len);
                    continue;
                }
                if (sep == '}')
                    break;

                return false;
            }
        }

        // Consume closing '}' and ensure only whitespace remains.
        pos++;
        SkipWhitespace(json, ref pos, len);
        if (pos != len)
            return false;

        result = new JsonEnvelopeResult(err, crc, hasNonNullData, dataStart, dataLength);
        return true;
    }

    private static void SkipWhitespace(string s, ref int pos, int len)
    {
        while (pos < len)
        {
            char c = s[pos];
            if (c == ' ' || c == '\t' || c == '\r' || c == '\n')
                pos++;
            else
                return;
        }
    }

    /// <summary>
    /// Reads a top-level key containing only unescaped ASCII letters (since all 4 known keys are
    /// <c>err</c>, <c>errmsg</c>, <c>crc</c>, <c>data</c>). Escaped keys fail closed to vanilla.
    /// </summary>
    private static bool SkipSimpleAsciiKey(string s, ref int pos, int len, out int keyLen)
    {
        keyLen = 0;
        pos++; // skip opening '"'
        int start = pos;
        while (pos < len)
        {
            char c = s[pos];
            if (c == '"')
            {
                keyLen = pos - start;
                pos++;
                return keyLen > 0;
            }
            if (c == '\\' || c < 0x20 || c > 0x7E)
                return false;
            pos++;
        }
        return false;
    }

    private static bool EqualsKey(string s, int start, int len, string expected)
    {
        if (len != expected.Length)
            return false;
        for (int i = 0; i < len; i++)
        {
            if (s[start + i] != expected[i])
                return false;
        }
        return true;
    }

    private static bool TryConsumeLiteral(string s, ref int pos, int len, string literal)
    {
        int litLen = literal.Length;
        if (pos + litLen > len)
            return false;
        for (int i = 0; i < litLen; i++)
        {
            if (s[pos + i] != literal[i])
                return false;
        }
        pos += litLen;
        return true;
    }

    private static bool TryReadInt32(string s, ref int pos, int len, out int value)
    {
        value = 0;
        if (pos >= len)
            return false;

        bool neg = false;
        if (s[pos] == '-')
        {
            neg = true;
            pos++;
            if (pos >= len)
                return false;
        }

        char first = s[pos];
        if (first < '0' || first > '9')
            return false;

        // RFC 8259 forbids leading zeros like 01.
        if (first == '0')
        {
            pos++;
            if (pos < len && IsNumberContinuationChar(s[pos]))
                return false;
            value = 0;
            return !neg;
        }

        long acc = 0;
        while (pos < len)
        {
            char c = s[pos];
            if (c >= '0' && c <= '9')
            {
                acc = acc * 10 + (c - '0');
                if (acc > (long)int.MaxValue + 1L)
                    return false;
                pos++;
            }
            else if (c == '.' || c == 'e' || c == 'E')
            {
                return false;
            }
            else
            {
                break;
            }
        }

        if (neg)
        {
            if (acc > (long)int.MaxValue + 1L)
                return false;
            value = unchecked((int)(-acc));
        }
        else
        {
            if (acc > int.MaxValue)
                return false;
            value = (int)acc;
        }

        return true;
    }

    private static bool TryReadUInt32(string s, ref int pos, int len, out uint value)
    {
        value = 0;
        if (pos >= len)
            return false;

        char first = s[pos];
        if (first < '0' || first > '9')
            return false;

        if (first == '0')
        {
            pos++;
            if (pos < len && IsNumberContinuationChar(s[pos]))
                return false;
            value = 0;
            return true;
        }

        ulong acc = 0;
        while (pos < len)
        {
            char c = s[pos];
            if (c >= '0' && c <= '9')
            {
                acc = acc * 10UL + (ulong)(c - '0');
                if (acc > uint.MaxValue)
                    return false;
                pos++;
            }
            else if (c == '.' || c == 'e' || c == 'E')
            {
                return false;
            }
            else
            {
                break;
            }
        }

        value = (uint)acc;
        return true;
    }

    private static bool IsNumberContinuationChar(char c)
        => (c >= '0' && c <= '9') || c == '.' || c == 'e' || c == 'E';

    // Per-frame grammar states for strict non-recursive RFC 8259 validation inside SkipJsonValue.
    private const byte StateObjStart = 0;    // after '{': expects '}' or '"'
    private const byte StateObjKey = 1;      // after ',' in object: expects '"'
    private const byte StateObjColon = 2;    // after key string: expects ':'
    private const byte StateObjVal = 3;      // after ':': expects any JSON value
    private const byte StateObjAfterVal = 4; // after object value: expects ',' or '}'
    private const byte StateArrStart = 5;    // after '[': expects ']' or any JSON value
    private const byte StateArrVal = 6;      // after ',' in array: expects any JSON value
    private const byte StateArrAfterVal = 7; // after array value: expects ',' or ']'

    /// <summary>
    /// Fast, non-recursive strict RFC 8259 JSON value skipper with per-frame container grammar validation
    /// (rejecting adjacent tokens, missing colons/commas, trailing commas, mismatched <c>{}</c>/<c>[]</c>,
    /// and malformed strings/numbers). Allocates nothing for nesting depths up to 256 (stackalloc).
    /// </summary>
    private static bool SkipJsonValue(string s, ref int pos, int len)
    {
        if (pos >= len)
            return false;

        char first = s[pos];
        if (first != '{' && first != '[')
            return SkipPrimitiveOrString(s, ref pos, len);

        Span<byte> stackBuf = stackalloc byte[256];
        byte[]? heapBuf = null;
        int depth = 0;

        stackBuf[depth++] = first == '{' ? StateObjStart : StateArrStart;
        pos++;

        while (depth > 0)
        {
            while (pos < len)
            {
                char ws = s[pos];
                if (ws == ' ' || ws == '\t' || ws == '\r' || ws == '\n')
                    pos++;
                else
                    break;
            }
            if (pos >= len)
                return false;

            int topIdx = depth - 1;
            byte state = heapBuf != null ? heapBuf[topIdx] : stackBuf[topIdx];
            char c = s[pos];

            if (state == StateObjAfterVal)
            {
                if (c == ',')
                {
                    pos++;
                    if (heapBuf != null) heapBuf[topIdx] = StateObjKey;
                    else stackBuf[topIdx] = StateObjKey;
                    continue;
                }
                if (c == '}')
                {
                    pos++;
                    depth--;
                    continue;
                }
                return false;
            }

            if (state == StateArrAfterVal)
            {
                if (c == ',')
                {
                    pos++;
                    if (heapBuf != null) heapBuf[topIdx] = StateArrVal;
                    else stackBuf[topIdx] = StateArrVal;
                    continue;
                }
                if (c == ']')
                {
                    pos++;
                    depth--;
                    continue;
                }
                return false;
            }

            if (state == StateObjColon)
            {
                if (c != ':')
                    return false;
                pos++;
                if (heapBuf != null) heapBuf[topIdx] = StateObjVal;
                else stackBuf[topIdx] = StateObjVal;
                continue;
            }

            if (state == StateObjStart || state == StateObjKey)
            {
                if (c == '"')
                {
                    if (!SkipString(s, ref pos, len))
                        return false;
                    if (heapBuf != null) heapBuf[topIdx] = StateObjColon;
                    else stackBuf[topIdx] = StateObjColon;
                    continue;
                }
                if (state == StateObjStart && c == '}')
                {
                    pos++;
                    depth--;
                    continue;
                }
                return false;
            }

            // Remaining states: StateObjVal, StateArrStart, StateArrVal.
            if (state == StateArrStart && c == ']')
            {
                pos++;
                depth--;
                continue;
            }

            byte nextState = state == StateObjVal ? StateObjAfterVal : StateArrAfterVal;

            if (c == '"')
            {
                if (!SkipString(s, ref pos, len))
                    return false;
                if (heapBuf != null) heapBuf[topIdx] = nextState;
                else stackBuf[topIdx] = nextState;
                continue;
            }

            if (c == '{' || c == '[')
            {
                if (heapBuf != null) heapBuf[topIdx] = nextState;
                else stackBuf[topIdx] = nextState;

                if (depth >= MaxNestingDepth)
                    return false;
                if (heapBuf == null && depth >= stackBuf.Length)
                {
                    heapBuf = new byte[MaxNestingDepth];
                    stackBuf.CopyTo(heapBuf);
                }

                byte childState = c == '{' ? StateObjStart : StateArrStart;
                if (heapBuf != null) heapBuf[depth++] = childState;
                else stackBuf[depth++] = childState;
                pos++;
                continue;
            }

            if (!SkipPrimitive(s, ref pos, len))
                return false;
            if (heapBuf != null) heapBuf[topIdx] = nextState;
            else stackBuf[topIdx] = nextState;
        }

        return true;
    }

    private static bool SkipPrimitiveOrString(string s, ref int pos, int len)
    {
        char c = s[pos];
        if (c == '"')
            return SkipString(s, ref pos, len);
        return SkipPrimitive(s, ref pos, len);
    }

    private static bool SkipString(string s, ref int pos, int len)
    {
        pos++; // skip opening '"'
        while (pos < len)
        {
            char c = s[pos++];
            if (c == '"')
                return true;
            if (c == '\\')
            {
                if (pos >= len)
                    return false;
                char esc = s[pos++];
                if (esc == 'u')
                {
                    if (pos + 4 > len)
                        return false;
                    if (!IsHex(s[pos]) || !IsHex(s[pos + 1]) || !IsHex(s[pos + 2]) || !IsHex(s[pos + 3]))
                        return false;
                    pos += 4;
                }
                else if (esc != '"' && esc != '\\' && esc != '/' && esc != 'b'
                    && esc != 'f' && esc != 'n' && esc != 'r' && esc != 't')
                {
                    return false;
                }
                continue;
            }
            if (c < 0x20)
                return false;
        }
        return false;
    }

    private static bool SkipPrimitive(string s, ref int pos, int len)
    {
        char c = s[pos];
        if (c == 't')
            return TryConsumeLiteral(s, ref pos, len, "true");
        if (c == 'f')
            return TryConsumeLiteral(s, ref pos, len, "false");
        if (c == 'n')
            return TryConsumeLiteral(s, ref pos, len, "null");
        if (c == '-' || (c >= '0' && c <= '9'))
            return SkipNumber(s, ref pos, len);
        return false;
    }

    private static bool SkipNumber(string s, ref int pos, int len)
    {
        if (s[pos] == '-')
        {
            pos++;
            if (pos >= len)
                return false;
        }

        char c = s[pos];
        if (c == '0')
        {
            pos++;
        }
        else if (c >= '1' && c <= '9')
        {
            pos++;
            while (pos < len && s[pos] >= '0' && s[pos] <= '9')
                pos++;
        }
        else
        {
            return false;
        }

        if (pos < len && s[pos] == '.')
        {
            pos++;
            if (pos >= len || s[pos] < '0' || s[pos] > '9')
                return false;
            while (pos < len && s[pos] >= '0' && s[pos] <= '9')
                pos++;
        }

        if (pos < len && (s[pos] == 'e' || s[pos] == 'E'))
        {
            pos++;
            if (pos < len && (s[pos] == '+' || s[pos] == '-'))
                pos++;
            if (pos >= len || s[pos] < '0' || s[pos] > '9')
                return false;
            while (pos < len && s[pos] >= '0' && s[pos] <= '9')
                pos++;
        }

        return true;
    }

    private static bool IsHex(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
}
