using System;
using System.Globalization;
using System.Text;

namespace EngineFixes.Core.JitPrewarm;

/// <summary>
/// Escaping and primitive token/MVID formatting shared by <see cref="JitTypeKey"/> and <see cref="JitMethodKey"/>.
/// Guarantees TSV-safe, locale-invariant, injective canonical text.
/// </summary>
internal static class JitKeyText
{
    private const string HexUpper = "0123456789ABCDEF";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static void AppendEscaped(StringBuilder builder, string value)
    {
        if (string.IsNullOrEmpty(value))
            return;

        // Fast path: pure safe ASCII (nearly all assembly simple names) with zero byte[] allocation.
        bool allSafe = true;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c > 0x7F || !IsSafeAscii((byte)c))
            {
                allSafe = false;
                break;
            }
        }

        if (allSafe)
        {
            builder.Append(value);
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(value);
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (IsSafeAscii(b))
            {
                builder.Append((char)b);
            }
            else
            {
                builder.Append('%');
                builder.Append(HexUpper[b >> 4]);
                builder.Append(HexUpper[b & 0xF]);
            }
        }
    }

    internal static bool TryUnescape(string? text, int start, int length, out string value)
    {
        value = string.Empty;
        if (text == null || length <= 0 || start < 0 || start > text.Length || length > text.Length - start)
            return false;

        int end = start + length;
        bool hasPercent = false;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (c == '%')
            {
                hasPercent = true;
                break;
            }
            if (c > 0x7F || !IsSafeAscii((byte)c))
                return false;
        }

        if (!hasPercent)
        {
            value = text.Substring(start, length);
            return true;
        }

        byte[] buffer = new byte[length];
        int count = 0;
        for (int i = start; i < end; i++)
        {
            char c = text[i];
            if (c == '%')
            {
                if (i + 2 >= end)
                    return false;
                int hi = HexValue(text[i + 1]);
                int lo = HexValue(text[i + 2]);
                if (hi < 0 || lo < 0)
                    return false;
                buffer[count++] = (byte)((hi << 4) | lo);
                i += 2;
            }
            else if (c <= 0x7F && IsSafeAscii((byte)c))
            {
                buffer[count++] = (byte)c;
            }
            else
            {
                return false;
            }
        }

        try
        {
            value = StrictUtf8.GetString(buffer, 0, count);
            return value.Length > 0;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal static void AppendMvid(StringBuilder builder, Guid mvid) => builder.Append(mvid.ToString("N"));

    internal static bool TryParseMvid(string? text, int start, int length, out Guid mvid)
    {
        mvid = Guid.Empty;
        if (text == null || length != 32 || start < 0 || start > text.Length || length > text.Length - start)
            return false;

        for (int i = 0; i < 32; i++)
        {
            if (HexValue(text[start + i]) < 0)
                return false;
        }

        return Guid.TryParseExact(text.Substring(start, 32), "N", out mvid);
    }

    internal static void AppendToken(StringBuilder builder, int token)
        => builder.Append(unchecked((uint)token).ToString("x8", CultureInfo.InvariantCulture));

    internal static bool TryParseToken(string? text, int start, int length, out int token)
    {
        token = 0;
        if (text == null || length != 8 || start < 0 || start > text.Length || length > text.Length - start)
            return false;

        uint parsed = 0u;
        for (int i = 0; i < 8; i++)
        {
            int d = HexValue(text[start + i]);
            if (d < 0)
                return false;
            parsed = (parsed << 4) | (uint)d;
        }

        if (parsed == 0u)
            return false;

        token = unchecked((int)parsed);
        return true;
    }

    private static bool IsSafeAscii(byte b)
        => (b >= (byte)'A' && b <= (byte)'Z')
            || (b >= (byte)'a' && b <= (byte)'z')
            || (b >= (byte)'0' && b <= (byte)'9')
            || b == (byte)'.'
            || b == (byte)'_'
            || b == (byte)'-';

    private static int HexValue(char c)
    {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    }
}
