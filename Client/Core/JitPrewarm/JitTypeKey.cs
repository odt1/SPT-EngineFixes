using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace EngineFixes.Core.JitPrewarm;

internal enum JitTypeKeyKind
{
    Definition = 0,
    SzArray = 1,
    Array = 2,
    ByRef = 3,
    Pointer = 4,
}

/// <summary>
/// Stable, build-independent type identity: <c>Assembly;MVID;TypeDefToken</c> with optional generic arguments
/// <c>&lt;(arg1),(arg2)&gt;</c> and bounded CLR-valid compound suffixes (<c>[]</c>, <c>[rank]</c>, <c>*</c>, <c>&amp;</c>).
/// </summary>
internal sealed class JitTypeKey : IEquatable<JitTypeKey>
{
    internal const int MaxGenericDepth = 64;
    internal const int MaxSuffixDepth = 16;
    internal const int MaxArrayRank = 32;

    private static readonly JitTypeKey[] EmptyArguments = Array.Empty<JitTypeKey>();

    private readonly JitTypeKey[] _arguments;
    private string? _text;

    private JitTypeKey(
        JitTypeKeyKind kind,
        string assemblyName,
        Guid mvid,
        int token,
        JitTypeKey[]? arguments,
        JitTypeKey? element,
        int rank)
    {
        Kind = kind;
        AssemblyName = assemblyName;
        Mvid = mvid;
        Token = token;
        Element = element;
        Rank = rank;

        if (arguments == null || arguments.Length == 0)
        {
            _arguments = EmptyArguments;
        }
        else
        {
            var copy = new JitTypeKey[arguments.Length];
            for (int i = 0; i < arguments.Length; i++)
            {
                copy[i] = arguments[i] ?? throw new ArgumentNullException(nameof(arguments), "TypeKey argument cannot be null.");
            }
            _arguments = copy;
        }
    }

    internal JitTypeKeyKind Kind { get; }
    internal string AssemblyName { get; }
    internal Guid Mvid { get; }
    internal int Token { get; }
    internal IReadOnlyList<JitTypeKey> Arguments => _arguments;
    internal JitTypeKey? Element { get; }
    internal int Rank { get; }

    /// <summary>True when this type or any nested generic argument belongs to an assembly in <paramref name="assemblies"/>.</summary>
    internal bool ReferencesAnyAssembly(ISet<string> assemblies)
    {
        JitTypeKey cur = this;
        while (cur.Kind != JitTypeKeyKind.Definition)
            cur = cur.Element!;

        if (assemblies.Contains(cur.AssemblyName))
            return true;

        for (int i = 0; i < cur._arguments.Length; i++)
        {
            if (cur._arguments[i].ReferencesAnyAssembly(assemblies))
                return true;
        }

        return false;
    }

    internal static JitTypeKey Definition(string assemblyName, Guid mvid, int token, JitTypeKey[]? arguments = null)
    {
        if (string.IsNullOrEmpty(assemblyName))
            throw new ArgumentException("Assembly name must be non-empty.", nameof(assemblyName));
        if (token == 0)
            throw new ArgumentOutOfRangeException(nameof(token), "Metadata token must be non-zero.");
        return new JitTypeKey(JitTypeKeyKind.Definition, assemblyName, mvid, token, arguments, null, 0);
    }

    internal static JitTypeKey SzArray(JitTypeKey element)
    {
        if (element == null)
            throw new ArgumentNullException(nameof(element));
        if (element.Kind == JitTypeKeyKind.ByRef)
            throw new ArgumentException("Cannot create an array of a ByRef type.", nameof(element));
        return new JitTypeKey(JitTypeKeyKind.SzArray, string.Empty, Guid.Empty, 0, null, element, 1);
    }

    internal static JitTypeKey MultiArray(JitTypeKey element, int rank)
    {
        if (element == null)
            throw new ArgumentNullException(nameof(element));
        if (element.Kind == JitTypeKeyKind.ByRef)
            throw new ArgumentException("Cannot create an array of a ByRef type.", nameof(element));
        if (rank < 1 || rank > MaxArrayRank)
            throw new ArgumentOutOfRangeException(nameof(rank));
        return new JitTypeKey(JitTypeKeyKind.Array, string.Empty, Guid.Empty, 0, null, element, rank);
    }

    internal static JitTypeKey ByRef(JitTypeKey element)
    {
        if (element == null)
            throw new ArgumentNullException(nameof(element));
        if (element.Kind == JitTypeKeyKind.ByRef)
            throw new ArgumentException("Cannot create a ByRef of a ByRef type.", nameof(element));
        return new JitTypeKey(JitTypeKeyKind.ByRef, string.Empty, Guid.Empty, 0, null, element, 0);
    }

    internal static JitTypeKey Pointer(JitTypeKey element)
    {
        if (element == null)
            throw new ArgumentNullException(nameof(element));
        if (element.Kind == JitTypeKeyKind.ByRef)
            throw new ArgumentException("Cannot create a Pointer to a ByRef type.", nameof(element));
        return new JitTypeKey(JitTypeKeyKind.Pointer, string.Empty, Guid.Empty, 0, null, element, 0);
    }

    internal static bool TryParse(string? text, out JitTypeKey? key)
    {
        key = null;
        if (string.IsNullOrEmpty(text))
            return false;

        int pos = 0;
        if (!TryParse(text!, ref pos, 0, out JitTypeKey? parsed) || pos != text!.Length)
            return false;

        key = parsed;
        return true;
    }

    internal static bool TryParse(string text, ref int pos, int depth, out JitTypeKey? key)
    {
        key = null;
        if (depth > MaxGenericDepth || pos >= text.Length)
            return false;

        if (!TryParseDefinition(text, ref pos, depth, out JitTypeKey? current) || current == null)
            return false;

        int suffixCount = 0;
        while (pos < text.Length)
        {
            char c = text[pos];
            if (c == '&')
            {
                if (current.Kind == JitTypeKeyKind.ByRef || suffixCount >= MaxSuffixDepth)
                    return false;
                pos++;
                current = ByRef(current);
                suffixCount++;
            }
            else if (c == '*')
            {
                if (current.Kind == JitTypeKeyKind.ByRef || suffixCount >= MaxSuffixDepth)
                    return false;
                pos++;
                current = Pointer(current);
                suffixCount++;
            }
            else if (c == '[')
            {
                if (current.Kind == JitTypeKeyKind.ByRef || suffixCount >= MaxSuffixDepth)
                    return false;
                pos++;
                if (pos < text.Length && text[pos] == ']')
                {
                    pos++;
                    current = SzArray(current);
                    suffixCount++;
                    continue;
                }

                int rankStart = pos;
                while (pos < text.Length && text[pos] >= '0' && text[pos] <= '9')
                    pos++;

                int rankLen = pos - rankStart;
                if (rankLen == 0 || rankLen > 2 || pos >= text.Length || text[pos] != ']')
                    return false;

                if (!int.TryParse(text.Substring(rankStart, rankLen), NumberStyles.None, CultureInfo.InvariantCulture, out int rank)
                    || rank < 1 || rank > MaxArrayRank)
                    return false;

                pos++;
                current = MultiArray(current, rank);
                suffixCount++;
            }
            else
            {
                break;
            }
        }

        key = current;
        return true;
    }

    internal static bool TryParseArgumentList(string text, ref int pos, int depth, out JitTypeKey[]? arguments)
    {
        arguments = null;
        if (depth > MaxGenericDepth || pos >= text.Length || text[pos] != '<')
            return false;
        pos++;

        var list = new List<JitTypeKey>(2);
        while (true)
        {
            if (!TryParse(text, ref pos, depth + 1, out JitTypeKey? arg) || arg == null)
                return false;

            list.Add(arg);

            if (pos >= text.Length)
                return false;

            if (text[pos] == ',')
            {
                pos++;
                continue;
            }

            if (text[pos] == '>')
            {
                pos++;
                arguments = list.ToArray();
                return true;
            }

            return false;
        }
    }

    private static bool TryParseDefinition(string text, ref int pos, int depth, out JitTypeKey? key)
    {
        key = null;
        if (pos >= text.Length || text[pos] != '(')
            return false;
        int cursor = pos + 1;

        int semi1 = text.IndexOf(';', cursor);
        if (semi1 <= cursor)
            return false;
        if (!JitKeyText.TryUnescape(text, cursor, semi1 - cursor, out string assemblyName))
            return false;

        int mvidStart = semi1 + 1;
        int semi2 = text.IndexOf(';', mvidStart);
        if (semi2 - mvidStart != 32)
            return false;
        if (!JitKeyText.TryParseMvid(text, mvidStart, 32, out Guid mvid))
            return false;

        int tokStart = semi2 + 1;
        if (!JitKeyText.TryParseToken(text, tokStart, 8, out int token))
            return false;

        cursor = tokStart + 8;
        JitTypeKey[]? arguments = null;
        if (cursor < text.Length && text[cursor] == '<')
        {
            if (!TryParseArgumentList(text, ref cursor, depth, out arguments))
                return false;
        }

        if (cursor >= text.Length || text[cursor] != ')')
            return false;

        pos = cursor + 1;
        key = new JitTypeKey(JitTypeKeyKind.Definition, assemblyName, mvid, token, arguments, null, 0);
        return true;
    }

    internal static void AppendArgumentList(StringBuilder builder, IReadOnlyList<JitTypeKey> arguments)
    {
        builder.Append('<');
        for (int i = 0; i < arguments.Count; i++)
        {
            if (i > 0)
                builder.Append(',');
            arguments[i].AppendTo(builder);
        }
        builder.Append('>');
    }

    internal void AppendTo(StringBuilder builder)
    {
        if (Kind == JitTypeKeyKind.Definition)
        {
            builder.Append('(');
            JitKeyText.AppendEscaped(builder, AssemblyName);
            builder.Append(';');
            JitKeyText.AppendMvid(builder, Mvid);
            builder.Append(';');
            JitKeyText.AppendToken(builder, Token);
            if (_arguments.Length > 0)
                AppendArgumentList(builder, _arguments);
            builder.Append(')');
            return;
        }

        // Iterative suffix unwind avoids deep recursion even for maximum wrapper chains.
        var wrappers = new Stack<JitTypeKey>(4);
        JitTypeKey cur = this;
        while (cur.Kind != JitTypeKeyKind.Definition)
        {
            wrappers.Push(cur);
            cur = cur.Element!;
        }

        cur.AppendTo(builder);
        while (wrappers.Count > 0)
        {
            JitTypeKey w = wrappers.Pop();
            switch (w.Kind)
            {
                case JitTypeKeyKind.SzArray:
                    builder.Append("[]");
                    break;
                case JitTypeKeyKind.Array:
                    builder.Append('[');
                    builder.Append(w.Rank.ToString(CultureInfo.InvariantCulture));
                    builder.Append(']');
                    break;
                case JitTypeKeyKind.ByRef:
                    builder.Append('&');
                    break;
                case JitTypeKeyKind.Pointer:
                    builder.Append('*');
                    break;
            }
        }
    }

    public override string ToString()
    {
        if (_text != null)
            return _text;
        var sb = new StringBuilder(64);
        AppendTo(sb);
        _text = sb.ToString();
        return _text;
    }

    public bool Equals(JitTypeKey? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;
        return string.Equals(ToString(), other.ToString(), StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as JitTypeKey);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ToString());
}
