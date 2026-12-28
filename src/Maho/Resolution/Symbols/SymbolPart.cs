using System;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>Single identifier segment carrying optional generic arity and macro hygiene context.</summary>
internal readonly struct SymbolPart : IEquatable<SymbolPart>
{
    private readonly SourceText? source;
    private readonly TextSpan span;
    private readonly string? literal;

    public int Length => literal?.Length ?? span.Length;

    public int Arity { get; }

    public SyntaxContextId SyntaxContext { get; }

    /// <summary>Initializes a <see cref="SymbolPart"/> from either a source span or literal string with arity and hygiene context.</summary>
    private SymbolPart(SourceText? source, TextSpan span, string? literal, int arity, SyntaxContextId syntaxContext)
    {
        this.source = source;
        this.span = span;
        this.literal = literal;
        Arity = arity;
        SyntaxContext = syntaxContext;
    }

    /// <summary>Initializes a <see cref="SymbolPart"/> backed by a syntax <paramref name="token"/>.</summary>
    public SymbolPart(Token token, int arity = 0, SyntaxContextId syntaxContext = default) : this(token.Source, token.Span, null, arity, syntaxContext) { }

    /// <summary>Initializes a <see cref="SymbolPart"/> backed by a string <paramref name="literal"/>.</summary>
    public SymbolPart(string literal, int arity = 0, SyntaxContextId syntaxContext = default) : this(null, default, literal, arity, syntaxContext) { }

    /// <summary>Returns a copy of this <see cref="SymbolPart"/> with <see cref="SyntaxContext"/> reset to <see cref="SyntaxContextId.Root"/>.</summary>
    public SymbolPart WithoutSyntaxContext() =>
        SyntaxContext.IsRoot ? this : new SymbolPart(source, span, literal, Arity, SyntaxContextId.Root);

    /// <summary>Returns the character span of this symbol part's identifier text without allocating.</summary>
    public ReadOnlySpan<char> AsSpan() => literal is not null ? literal.AsSpan() : source!.AsSpan(span);

    /// <summary>Returns whether this symbol part is the discard/wildcard identifier <c>_</c> without allocating.</summary>
    public bool IsWildcard => Length == 1 && AsSpan()[0] == '_';

    /// <summary>Checks whether this symbol part's identifier text matches <paramref name="other"/> regardless of arity or hygiene context, without allocating.</summary>
    public bool MatchesName(SymbolPart other) => AsSpan().SequenceEqual(other.AsSpan());

    /// <summary>Checks whether this symbol part's identifier text equals <paramref name="text"/> without allocating.</summary>
    public bool MatchesText(ReadOnlySpan<char> text) => AsSpan().SequenceEqual(text);

    /// <summary>Determines whether this <see cref="SymbolPart"/> has the same arity, syntax context, and text as <paramref name="other"/>.</summary>
    public bool Equals(SymbolPart other) => Arity == other.Arity && SyntaxContext == other.SyntaxContext && AsSpan().SequenceEqual(other.AsSpan());

    /// <summary>Determines whether the specified object is an equal <see cref="SymbolPart"/>.</summary>
    public override bool Equals(object? obj) => obj is SymbolPart other && Equals(other);

    /// <summary>Computes a hash code combining arity, syntax context, and identifier characters.</summary>
    public override int GetHashCode() =>
        HashCode.Combine(Arity, SyntaxContext, string.GetHashCode(AsSpan(), StringComparison.Ordinal));

    /// <summary>Zero-allocation equality comparer matching <see cref="SymbolPart"/> identifier text regardless of arity or hygiene context.</summary>
    public sealed class NameOnlyComparer : System.Collections.Generic.IEqualityComparer<SymbolPart>
    {
        public static readonly NameOnlyComparer Instance = new();
        private NameOnlyComparer() { }

        public bool Equals(SymbolPart x, SymbolPart y) => x.MatchesName(y);
        public int GetHashCode(SymbolPart obj) => string.GetHashCode(obj.AsSpan(), StringComparison.Ordinal);
    }

    public string Text => literal ?? source!.ToString(span);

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