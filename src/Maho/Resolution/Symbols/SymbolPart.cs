using System;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Compact 16-byte single identifier segment carrying optional generic arity and macro hygiene context.
/// Stores either a <see cref="SourceText"/> reference with a packed UTF-8 byte offset/length or a UTF-8
/// <see cref="byte"/>[] in a single object reference slot so source-backed identifiers never allocate strings.
/// </summary>
internal readonly struct SymbolPart : IEquatable<SymbolPart>
{
    private const int SpanLengthBits = 9;                       // up to 511 UTF-8 bytes
    private const int SpanStartBits = 32 - SpanLengthBits;      // 23 bits -> up to ~8 MB source file
    private const uint SpanStartMask = (1u << SpanStartBits) - 1;
    private const uint SpanLengthMask = (1u << SpanLengthBits) - 1;

    private const int ArityBits = 10;                           // up to 1,023 generic params
    private const int SyntaxContextBits = 32 - ArityBits;       // 22 bits -> up to ~4.19M hygiene contexts
    private const uint SyntaxContextMask = (1u << SyntaxContextBits) - 1;
    private const uint ArityMask = (1u << ArityBits) - 1;

    private readonly object? backing;   // SourceText or byte[]
    private readonly uint spanPacked;   // (length << SpanStartBits) | start when backing is SourceText; 0 for byte[]
    private readonly uint metaPacked;   // (arity << SyntaxContextBits) | syntaxContext

    public int Length => backing is byte[] b ? b.Length : (int)(spanPacked >> SpanStartBits);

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

    /// <summary> Initializes a <see cref="SymbolPart"/> backed by a UTF-8 syntax <paramref name="token"/> without allocating. </summary>
    public SymbolPart(Token token, int arity = 0, SyntaxContextId syntaxContext = default)
    {
        metaPacked = PackMeta(arity, syntaxContext);
        if (token.CustomBytes is { } custom)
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
            backing = token.Source.AsSpan(token.Span).ToArray();
            spanPacked = 0;
        }
    }

    /// <summary> Initializes a <see cref="SymbolPart"/> backed by a UTF-8 string literal. </summary>
    public SymbolPart(string literal, int arity = 0, SyntaxContextId syntaxContext = default)
    {
        backing = string.IsNullOrEmpty(literal) ? Array.Empty<byte>() : SourceText.LossyUtf8.GetBytes(literal);
        spanPacked = 0;
        metaPacked = PackMeta(arity, syntaxContext);
    }

    /// <summary> Initializes a <see cref="SymbolPart"/> backed directly by UTF-8 bytes. </summary>
    public SymbolPart(byte[] utf8, int arity = 0, SyntaxContextId syntaxContext = default)
    {
        backing = utf8;
        spanPacked = 0;
        metaPacked = PackMeta(arity, syntaxContext);
    }

    /// <summary> Returns a copy of this <see cref="SymbolPart"/> with <see cref="SyntaxContext"/> reset to root. </summary>
    public SymbolPart WithoutSyntaxContext() =>
        (metaPacked & SyntaxContextMask) == 0 ? this : new SymbolPart(backing, spanPacked, metaPacked & ~SyntaxContextMask);

    /// <summary> Returns the UTF-8 byte span of this symbol part's identifier text without allocating. </summary>
    public ReadOnlySpan<byte> AsSpan() => backing switch
    {
        byte[] b => b,
        SourceText st => st.AsSpan(UnpackSpan(spanPacked)),
        _ => []
    };

    /// <summary> Returns whether this symbol part is the discard/wildcard identifier <c>_</c> without allocating. </summary>
    public bool IsWildcard => Length == 1 && AsSpan()[0] == (byte)'_';

    /// <summary> Checks whether this symbol part's identifier text matches <paramref name="other"/> regardless of arity or hygiene context. </summary>
    public bool MatchesName(SymbolPart other) => AsSpan().SequenceEqual(other.AsSpan());

    /// <summary> Checks whether this symbol part's identifier text equals UTF-8 <paramref name="utf8"/> without allocating. </summary>
    public bool MatchesText(ReadOnlySpan<byte> utf8) => AsSpan().SequenceEqual(utf8);

    /// <summary> Checks whether this symbol part's identifier text equals UTF-16 <paramref name="text"/> without allocating. </summary>
    public bool MatchesText(ReadOnlySpan<char> text) => SourceText.Utf8EqualsUtf16(AsSpan(), text);

    /// <summary> Determines whether this <see cref="SymbolPart"/> has the same arity, syntax context, and UTF-8 bytes as <paramref name="other"/>. </summary>
    public bool Equals(SymbolPart other) => metaPacked == other.metaPacked && AsSpan().SequenceEqual(other.AsSpan());

    public override bool Equals(object? obj) => obj is SymbolPart other && Equals(other);

    /// <summary> Computes a hash code combining arity, syntax context, and raw UTF-8 bytes. </summary>
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(metaPacked);
        hash.AddBytes(AsSpan());
        return hash.ToHashCode();
    }

    /// <summary> Zero-allocation equality comparer matching <see cref="SymbolPart"/> UTF-8 bytes regardless of arity or hygiene context. </summary>
    public sealed class NameOnlyComparer :
        System.Collections.Generic.IEqualityComparer<SymbolPart>,
        System.Collections.Generic.IAlternateEqualityComparer<ReadOnlySpan<byte>, SymbolPart>
    {
        public static readonly NameOnlyComparer Instance = new();
        private NameOnlyComparer() { }

        public bool Equals(SymbolPart x, SymbolPart y) => x.MatchesName(y);
        public int GetHashCode(SymbolPart obj)
        {
            var hash = new HashCode();
            hash.AddBytes(obj.AsSpan());
            return hash.ToHashCode();
        }

        public bool Equals(ReadOnlySpan<byte> alternate, SymbolPart other) => alternate.SequenceEqual(other.AsSpan());
        public int GetHashCode(ReadOnlySpan<byte> alternate)
        {
            var hash = new HashCode();
            hash.AddBytes(alternate);
            return hash.ToHashCode();
        }

        public SymbolPart Create(ReadOnlySpan<byte> alternate) => new(alternate.ToArray());
    }

    /// <summary> Decodes this symbol part's UTF-8 bytes to a UTF-16 string on demand for display/diagnostics. </summary>
    public string Text => backing switch
    {
        byte[] b => b.Length == 0 ? string.Empty : SourceText.LossyUtf8.GetString(b),
        SourceText st => st.ToString(UnpackSpan(spanPacked)),
        _ => string.Empty
    };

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

    public override string ToString() => Text;

    public static bool operator ==(SymbolPart syname, SymbolPart other) => syname.Equals(other);

    public static bool operator !=(SymbolPart syname, SymbolPart other) => !syname.Equals(other);
}
