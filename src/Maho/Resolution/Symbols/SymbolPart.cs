using System;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Compact 16-byte single identifier segment carrying optional generic arity and macro hygiene context.
/// Stores either a <see cref="SourceText"/> reference with a packed offset/length or a <see cref="string"/>
/// in a single object reference slot so source-backed identifiers never allocate strings.
/// </summary>
internal readonly struct SymbolPart : IEquatable<SymbolPart>
{
    private const int SpanLengthBits = 9;                       // up to 511 chars
    private const int SpanStartBits = 32 - SpanLengthBits;      // 23 bits -> up to ~8 MB source file
    private const uint SpanStartMask = (1u << SpanStartBits) - 1;
    private const uint SpanLengthMask = (1u << SpanLengthBits) - 1;

    private const int ArityBits = 10;                           // up to 1,023 generic params
    private const int SyntaxContextBits = 32 - ArityBits;       // 22 bits -> up to ~4.19M hygiene contexts
    private const uint SyntaxContextMask = (1u << SyntaxContextBits) - 1;
    private const uint ArityMask = (1u << ArityBits) - 1;

    private readonly object? backing;   // SourceText or string
    private readonly uint spanPacked;   // (length << SpanStartBits) | start when backing is SourceText; 0 for string
    private readonly uint metaPacked;   // (arity << SyntaxContextBits) | syntaxContext

    public int Length => backing is string s ? s.Length : (int)(spanPacked >> SpanStartBits);

    public int Arity => (int)(metaPacked >> SyntaxContextBits);

    public SyntaxContextId SyntaxContext => new((int)(metaPacked & SyntaxContextMask));

    private SymbolPart(object? backing, uint spanPacked, uint metaPacked)
    {
        this.backing = backing;
        this.spanPacked = spanPacked;
        this.metaPacked = metaPacked;
    }

    private static uint PackMeta(int arity, SyntaxContextId syntaxContext)
    {
        if ((uint)arity > ArityMask)
            throw new ArgumentOutOfRangeException(nameof(arity), arity, $"Generic arity exceeds packed limit ({ArityMask}).");
        if ((uint)syntaxContext.Value > SyntaxContextMask)
            throw new ArgumentOutOfRangeException(nameof(syntaxContext), syntaxContext.Value, $"Syntax context ID exceeds packed limit ({SyntaxContextMask}).");
        return ((uint)arity << SyntaxContextBits) | (uint)syntaxContext.Value;
    }

    private static TextSpan UnpackSpan(uint packed) =>
        new((int)(packed & SpanStartMask), (int)(packed >> SpanStartBits));

    /// <summary>Initializes a <see cref="SymbolPart"/> backed by a syntax <paramref name="token"/> without allocating strings for normal source spans.</summary>
    public SymbolPart(Token token, int arity = 0, SyntaxContextId syntaxContext = default)
    {
        metaPacked = PackMeta(arity, syntaxContext);
        if (token.CustomValue is { } custom)
        {
            backing = custom;
            spanPacked = 0;
        }
        else if ((uint)token.Span.Start <= SpanStartMask && (uint)token.Span.Length <= SpanLengthMask)
        {
            backing = token.Source;
            spanPacked = ((uint)token.Span.Length << SpanStartBits) | (uint)token.Span.Start;
        }
        else
        {
            // Rare fallback only when a file exceeds 8 MB or an identifier exceeds 511 chars.
            backing = token.Source.ToString(token.Span);
            spanPacked = 0;
        }
    }

    /// <summary>Initializes a <see cref="SymbolPart"/> backed by a string <paramref name="literal"/>.</summary>
    public SymbolPart(string literal, int arity = 0, SyntaxContextId syntaxContext = default)
    {
        backing = literal;
        spanPacked = 0;
        metaPacked = PackMeta(arity, syntaxContext);
    }

    /// <summary>Returns a copy of this <see cref="SymbolPart"/> with <see cref="SyntaxContext"/> reset to <see cref="SyntaxContextId.Root"/>.</summary>
    public SymbolPart WithoutSyntaxContext() =>
        (metaPacked & SyntaxContextMask) == 0 ? this : new SymbolPart(backing, spanPacked, metaPacked & ~SyntaxContextMask);

    /// <summary>Returns the character span of this symbol part's identifier text without allocating.</summary>
    public ReadOnlySpan<char> AsSpan() => backing switch
    {
        string s => s.AsSpan(),
        SourceText st => st.AsSpan(UnpackSpan(spanPacked)),
        _ => []
    };

    /// <summary>Returns whether this symbol part is the discard/wildcard identifier <c>_</c> without allocating.</summary>
    public bool IsWildcard => Length == 1 && AsSpan()[0] == '_';

    /// <summary>Checks whether this symbol part's identifier text matches <paramref name="other"/> regardless of arity or hygiene context, without allocating.</summary>
    public bool MatchesName(SymbolPart other) => AsSpan().SequenceEqual(other.AsSpan());

    /// <summary>Checks whether this symbol part's identifier text equals <paramref name="text"/> without allocating.</summary>
    public bool MatchesText(ReadOnlySpan<char> text) => AsSpan().SequenceEqual(text);

    /// <summary>Determines whether this <see cref="SymbolPart"/> has the same arity, syntax context, and text as <paramref name="other"/>.</summary>
    public bool Equals(SymbolPart other) => metaPacked == other.metaPacked && AsSpan().SequenceEqual(other.AsSpan());

    /// <summary>Determines whether the specified object is an equal <see cref="SymbolPart"/>.</summary>
    public override bool Equals(object? obj) => obj is SymbolPart other && Equals(other);

    /// <summary>Computes a hash code combining arity, syntax context, and identifier characters.</summary>
    public override int GetHashCode() =>
        HashCode.Combine(metaPacked, string.GetHashCode(AsSpan(), StringComparison.Ordinal));

    /// <summary>Zero-allocation equality comparer matching <see cref="SymbolPart"/> identifier text regardless of arity or hygiene context.</summary>
    public sealed class NameOnlyComparer : System.Collections.Generic.IEqualityComparer<SymbolPart>
    {
        public static readonly NameOnlyComparer Instance = new();
        private NameOnlyComparer() { }

        public bool Equals(SymbolPart x, SymbolPart y) => x.MatchesName(y);
        public int GetHashCode(SymbolPart obj) => string.GetHashCode(obj.AsSpan(), StringComparison.Ordinal);
    }

    public string Text => backing switch
    {
        string s => s,
        SourceText st => st.ToString(UnpackSpan(spanPacked)),
        _ => string.Empty
    };

    /// <summary>Formats this symbol part with placeholder generic parameters when <see cref="Arity"/> is non-zero.</summary>
    public string ToDisplayString()
    {
        string text = Text;
        if (Arity == 0)
            return text;

        if (Arity == 1)
            return $"{text}<T>";

        var args = Enumerable.Range(1, Arity).Select(i => $"T{i}");
        return $"{text}<{string.Join(", ", args)}>";
    }

    /// <summary>Returns the raw identifier text of this symbol part.</summary>
    public override string ToString() => Text;

    /// <summary>Checks whether two <see cref="SymbolPart"/> instances are equal.</summary>
    public static bool operator ==(SymbolPart syname, SymbolPart other) => syname.Equals(other);

    /// <summary>Checks whether two <see cref="SymbolPart"/> instances are not equal.</summary>
    public static bool operator !=(SymbolPart syname, SymbolPart other) => !syname.Equals(other);
}