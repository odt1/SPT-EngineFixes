using System;
using System.Collections.Generic;
using System.Text;

namespace EngineFixes.Core.JitPrewarm;

/// <summary>
/// Stable, build-independent method identity:
/// <c>Assembly;MVID;MethodDefToken[&lt;(typeArg1),...&gt;][!&lt;(methodArg1),...&gt;]</c>.
/// Wire-compatible with <c>SPT-FuckThisJIT</c> format v1 (<c>#ftj-methods\t1</c>).
/// </summary>
internal sealed class JitMethodKey : IEquatable<JitMethodKey>
{
    private static readonly JitTypeKey[] EmptyArguments = Array.Empty<JitTypeKey>();

    private readonly JitTypeKey[] _typeArguments;
    private readonly JitTypeKey[] _methodArguments;
    private string? _text;

    internal JitMethodKey(
        string assemblyName,
        Guid mvid,
        int token,
        JitTypeKey[]? typeArguments = null,
        JitTypeKey[]? methodArguments = null)
    {
        if (string.IsNullOrEmpty(assemblyName))
            throw new ArgumentException("Assembly name must be non-empty.", nameof(assemblyName));
        if (token == 0)
            throw new ArgumentOutOfRangeException(nameof(token), "Metadata token must be non-zero.");

        AssemblyName = assemblyName;
        Mvid = mvid;
        Token = token;
        _typeArguments = CopyArgs(typeArguments, nameof(typeArguments));
        _methodArguments = CopyArgs(methodArguments, nameof(methodArguments));
    }

    internal string AssemblyName { get; }
    internal Guid Mvid { get; }
    internal int Token { get; }
    internal IReadOnlyList<JitTypeKey> TypeArguments => _typeArguments;
    internal IReadOnlyList<JitTypeKey> MethodArguments => _methodArguments;

    /// <summary>True when this method or any declaring/method generic argument belongs to an assembly in <paramref name="assemblies"/>.</summary>
    internal bool ReferencesAnyAssembly(ISet<string> assemblies)
    {
        if (assemblies.Contains(AssemblyName))
            return true;

        for (int i = 0; i < _typeArguments.Length; i++)
        {
            if (_typeArguments[i].ReferencesAnyAssembly(assemblies))
                return true;
        }

        for (int i = 0; i < _methodArguments.Length; i++)
        {
            if (_methodArguments[i].ReferencesAnyAssembly(assemblies))
                return true;
        }

        return false;
    }

    private static JitTypeKey[] CopyArgs(JitTypeKey[]? args, string paramName)
    {
        if (args == null || args.Length == 0)
            return EmptyArguments;

        var copy = new JitTypeKey[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            copy[i] = args[i] ?? throw new ArgumentNullException(paramName, "Generic argument cannot be null.");
        }
        return copy;
    }

    internal static bool TryParse(string? text, out JitMethodKey? key)
    {
        key = null;
        if (string.IsNullOrEmpty(text))
            return false;

        string s = text!;
        int semi1 = s.IndexOf(';');
        if (semi1 <= 0)
            return false;
        if (!JitKeyText.TryUnescape(s, 0, semi1, out string assemblyName))
            return false;

        int mvidStart = semi1 + 1;
        int semi2 = s.IndexOf(';', mvidStart);
        if (semi2 - mvidStart != 32)
            return false;
        if (!JitKeyText.TryParseMvid(s, mvidStart, 32, out Guid mvid))
            return false;

        int tokStart = semi2 + 1;
        if (!JitKeyText.TryParseToken(s, tokStart, 8, out int token))
            return false;

        int pos = tokStart + 8;
        JitTypeKey[]? typeArguments = null;
        if (pos < s.Length && s[pos] == '<')
        {
            if (!JitTypeKey.TryParseArgumentList(s, ref pos, 0, out typeArguments))
                return false;
        }

        JitTypeKey[]? methodArguments = null;
        if (pos < s.Length && s[pos] == '!')
        {
            pos++;
            if (!JitTypeKey.TryParseArgumentList(s, ref pos, 0, out methodArguments))
                return false;
        }

        if (pos != s.Length)
            return false;

        key = new JitMethodKey(assemblyName, mvid, token, typeArguments, methodArguments);
        return true;
    }

    public override string ToString()
    {
        if (_text != null)
            return _text;

        var sb = new StringBuilder(96);
        JitKeyText.AppendEscaped(sb, AssemblyName);
        sb.Append(';');
        JitKeyText.AppendMvid(sb, Mvid);
        sb.Append(';');
        JitKeyText.AppendToken(sb, Token);
        if (_typeArguments.Length > 0)
            JitTypeKey.AppendArgumentList(sb, _typeArguments);
        if (_methodArguments.Length > 0)
        {
            sb.Append('!');
            JitTypeKey.AppendArgumentList(sb, _methodArguments);
        }

        _text = sb.ToString();
        return _text;
    }

    public bool Equals(JitMethodKey? other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (other is null)
            return false;
        return string.Equals(ToString(), other.ToString(), StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) => Equals(obj as JitMethodKey);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(ToString());
}
