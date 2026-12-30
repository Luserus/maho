using System;
using System.Runtime.CompilerServices;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Token of the program backed by UTF-8 byte spans in <see cref="SourceText"/>. </summary>
internal class Token : SyntaxNode
{
    private const byte FlagEscapedIdentifier = 1 << 0;
    private const int TriviaStartBits = 22;
    private const int TriviaLenBits = 10;
    private const int TriviaStartMask = (1 << TriviaStartBits) - 1;
    private const int TriviaLenMask = (1 << TriviaLenBits) - 1;
    internal const int MaxPackedTriviaStart = TriviaStartMask;
    internal const int MaxPackedTriviaLength = TriviaLenMask;

    // 48-byte hot layout on 64-bit (fieldless SyntaxNode base): 16B header + 8B Source + 8B Span + 8B triviaRanges + 4B kind/matching/flags + 4B pad.
    private readonly ulong triviaRanges;
    private byte kindByte;
    private readonly MatchingKeywordKind matchingKind;
    private readonly byte flags;

    internal SourceText Source { get; }
    /// <inheritdoc />
    public override TextSpan? GetSpan() => Span;
    /// <inheritdoc />
    public override SourceText? GetSource() => Source;
    internal virtual string? CustomValue => null;
    internal virtual byte[]? CustomBytes => null;
    /// <summary> Decoded UTF-16 string value of the token (materialized on demand for display/diagnostics). </summary>
    public string Value => CustomValue ?? Source.ToString(Span);
    /// <summary> UTF-8 byte span of the token within <see cref="Source"/>. </summary>
    public TextSpan Span { get; set; }
    /// <summary> Token kind of the Token. </summary>
    public TokenKind Kind
    {
        get => (TokenKind)kindByte;
        set => kindByte = (byte)value;
    }

    internal int LeadingTriviaLength => (int)((triviaRanges >> TriviaStartBits) & TriviaLenMask);
    internal int TrailingTriviaLength => (int)((triviaRanges >> (32 + TriviaStartBits)) & TriviaLenMask);

    /// <summary> Whether this token has any leading trivia (zero-allocation check). </summary>
    public virtual bool HasLeadingTrivia => LeadingTriviaLength > 0;
    /// <summary> Whether this token has any trailing trivia (zero-allocation check). </summary>
    public virtual bool HasTrailingTrivia => TrailingTriviaLength > 0;

    /// <summary> Zero-allocation view over this token's leading trivia. </summary>
    public virtual ReadOnlySpan<SyntaxTrivia> GetLeadingTriviaSpan()
    {
        int len = LeadingTriviaLength;
        if (len == 0) return [];
        int start = (int)(triviaRanges & TriviaStartMask);
        return Source.GetTriviaSpan(start, len);
    }

    /// <summary> Zero-allocation view over this token's trailing trivia. </summary>
    public virtual ReadOnlySpan<SyntaxTrivia> GetTrailingTriviaSpan()
    {
        int len = TrailingTriviaLength;
        if (len == 0) return [];
        int start = (int)((triviaRanges >> 32) & TriviaStartMask);
        return Source.GetTriviaSpan(start, len);
    }

    /// <summary> Leading trivia of the Token (materialized from flat source buffer on demand). </summary>
    public virtual SyntaxTrivia[] LeadingTrivia
    {
        get
        {
            int len = LeadingTriviaLength;
            if (len == 0) return [];
            int start = (int)(triviaRanges & TriviaStartMask);
            return Source.GetTriviaSlice(start, len);
        }
        set => throw new NotSupportedException("Packed tokens have immutable trivia; use Token.Create for custom trivia.");
    }

    /// <summary> Trailing trivia of the Token (materialized from flat source buffer on demand). </summary>
    public virtual SyntaxTrivia[] TrailingTrivia
    {
        get
        {
            int len = TrailingTriviaLength;
            if (len == 0) return [];
            int start = (int)((triviaRanges >> 32) & TriviaStartMask);
            return Source.GetTriviaSlice(start, len);
        }
        set => throw new NotSupportedException("Packed tokens have immutable trivia; use Token.Create for custom trivia.");
    }

    public MatchingKeywordKind MatchingKind => matchingKind;
    /// <summary> Whether this identifier token was written with a leading <c>@</c> escape prefix. </summary>
    public bool IsEscapedIdentifier => (flags & FlagEscapedIdentifier) != 0;

    /// <summary> Whether this token is a suffixed literal. </summary>
    public bool HasSuffix => Kind is TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedChar or TokenKind.SuffixedString;

    /// <summary> Returns the UTF-8 byte span of this token's text without allocating. </summary>
    public ReadOnlySpan<byte> AsSpan() => CustomBytes is { } cb ? cb : Source.AsSpan(Span);

    /// <summary> Checks whether this token's UTF-8 text equals <paramref name="utf8"/> without allocating. </summary>
    public bool Matches(ReadOnlySpan<byte> utf8) => AsSpan().SequenceEqual(utf8);

    /// <summary> Checks whether this token's text equals UTF-16 <paramref name="text"/> without allocating. </summary>
    public bool Matches(ReadOnlySpan<char> text) => SourceText.Utf8EqualsUtf16(AsSpan(), text);

    /// <summary> Checks whether this token's UTF-8 text equals <paramref name="other"/>'s text without allocating. </summary>
    public bool Matches(Token other) => AsSpan().SequenceEqual(other.AsSpan());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiDigit(byte b) => (uint)(b - (byte)'0') <= 9u;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAsciiHexDigit(byte b) =>
        (uint)(b - (byte)'0') <= 9u || (uint)((b | 0x20) - (byte)'a') <= 5u;

    /// <summary> Gets the UTF-8 byte span of the suffix within the token, or an empty span if not a suffixed literal. </summary>
    public ReadOnlySpan<byte> GetSuffixSpan()
    {
        if (!HasSuffix)
            return [];

        ReadOnlySpan<byte> text = AsSpan();

        if (Kind is TokenKind.SuffixedChar or TokenKind.SuffixedString)
        {
            byte quote = Kind is TokenKind.SuffixedChar ? (byte)'\'' : (byte)'"';
            int lastQuote = text.LastIndexOf(quote);
            if (lastQuote >= 0 && lastQuote + 1 < text.Length)
                return text[(lastQuote + 1)..];
            return [];
        }

        if (text.Length >= 3 && text[0] == (byte)'0' && (text[1] is (byte)'b' or (byte)'B') &&
            (text[2] is (byte)'0' or (byte)'1' || (text[2] == (byte)'_' && text.Length >= 4 && text[3] is (byte)'0' or (byte)'1')))
        {
            int i = 2;
            while (i < text.Length && (text[i] is (byte)'0' or (byte)'1' or (byte)'_'))
                i++;
            return text[i..];
        }

        if (text.Length >= 3 && text[0] == (byte)'0' && (text[1] is (byte)'x' or (byte)'X') &&
            (IsAsciiHexDigit(text[2]) || (text[2] == (byte)'_' && text.Length >= 4 && IsAsciiHexDigit(text[3]))))
        {
            int i = 2;
            while (i < text.Length && (IsAsciiHexDigit(text[i]) || text[i] == (byte)'_'))
                i++;
            return text[i..];
        }

        {
            int i = 0;
            while (i < text.Length && (IsAsciiDigit(text[i]) || text[i] == (byte)'_'))
                i++;

            if (i < text.Length && text[i] == (byte)'.' && i + 1 < text.Length && IsAsciiDigit(text[i + 1]))
            {
                i++;
                while (i < text.Length && (IsAsciiDigit(text[i]) || text[i] == (byte)'_'))
                    i++;
            }

            if (i < text.Length && (text[i] is (byte)'e' or (byte)'E'))
            {
                int next = i + 1;
                if (next < text.Length && (text[next] is (byte)'+' or (byte)'-'))
                    next++;

                if (next < text.Length && (IsAsciiDigit(text[next]) || (text[next] == (byte)'_' && next + 1 < text.Length && IsAsciiDigit(text[next + 1]))))
                {
                    i = next;
                    while (i < text.Length && (IsAsciiDigit(text[i]) || text[i] == (byte)'_'))
                        i++;
                }
            }

            return text[i..];
        }
    }

    /// <summary> Suffix attached to the literal token, or <c>null</c> if none. </summary>
    public string? Suffix
    {
        get
        {
            var suffixSpan = GetSuffixSpan();
            return suffixSpan.IsEmpty ? null : SourceText.LossyUtf8.GetString(suffixSpan);
        }
    }

    /// <summary> Token text without the suffix (and stripping any separator underscore before the suffix for numbers). </summary>
    public string ValueWithoutSuffix
    {
        get
        {
            var suffixSpan = GetSuffixSpan();
            if (suffixSpan.IsEmpty)
                return Value;

            ReadOnlySpan<byte> without = AsSpan()[..^suffixSpan.Length];
            if (Kind is TokenKind.SuffixedInteger or TokenKind.SuffixedFloat)
                without = without.TrimEnd((byte)'_');

            return SourceText.LossyUtf8.GetString(without);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong PackTrivia(int leadStart, int leadLen, int trailStart, int trailLen)
    {
        ulong lead = ((ulong)(uint)leadStart & TriviaStartMask) | (((ulong)(uint)leadLen & TriviaLenMask) << TriviaStartBits);
        ulong trail = ((ulong)(uint)trailStart & TriviaStartMask) | (((ulong)(uint)trailLen & TriviaLenMask) << TriviaStartBits);
        return lead | (trail << 32);
    }

    internal static Token FromPackedTrivia(
        SourceText sourceText,
        TextSpan span,
        TokenKind kind,
        ulong packedTrivia,
        MatchingKeywordKind matchingKind = MatchingKeywordKind.None,
        bool isEscapedIdentifier = false) =>
        new(sourceText, span, kind, packedTrivia, matchingKind, isEscapedIdentifier);

    public static Token Create(
        SourceText sourceText,
        TextSpan span,
        TokenKind kind,
        SyntaxTrivia[] leadingTrivia,
        SyntaxTrivia[] trailingTrivia,
        MatchingKeywordKind matchingKind = MatchingKeywordKind.None,
        string? customValue = null,
        bool isEscapedIdentifier = false)
    {
        if (customValue is null && leadingTrivia.Length == 0 && trailingTrivia.Length == 0)
            return new Token(sourceText, span, kind, 0UL, matchingKind, isEscapedIdentifier);
        return new CustomToken(sourceText, span, kind, leadingTrivia, trailingTrivia, matchingKind, customValue, isEscapedIdentifier);
    }

    /// <summary> Creates a token spanning <paramref name="span"/> that inherits leading trivia from <paramref name="leadingFrom"/> and trailing trivia from <paramref name="trailingFrom"/> without allocating when both are packed. </summary>
    internal static Token CreateMerged(
        SourceText sourceText,
        TextSpan span,
        TokenKind kind,
        Token leadingFrom,
        Token trailingFrom,
        MatchingKeywordKind matchingKind = MatchingKeywordKind.None,
        string? customValue = null,
        bool isEscapedIdentifier = false)
    {
        if (customValue is null &&
            leadingFrom is not CustomToken &&
            trailingFrom is not CustomToken &&
            ReferenceEquals(leadingFrom.Source, sourceText) &&
            ReferenceEquals(trailingFrom.Source, sourceText))
        {
            ulong merged = (leadingFrom.triviaRanges & 0xFFFFFFFFUL) | (trailingFrom.triviaRanges & 0xFFFFFFFF00000000UL);
            return new Token(sourceText, span, kind, merged, matchingKind, isEscapedIdentifier);
        }
        return Create(sourceText, span, kind, leadingFrom.LeadingTrivia, trailingFrom.TrailingTrivia, matchingKind, customValue, isEscapedIdentifier);
    }

    /// <summary> Clones this token without materializing trivia arrays for packed tokens. </summary>
    internal Token Clone()
    {
        if (this is CustomToken ct)
            return new CustomToken(Source, Span, Kind, ct.LeadingTrivia, ct.TrailingTrivia, matchingKind, ct.CustomValue, IsEscapedIdentifier);
        return new Token(Source, Span, Kind, triviaRanges, matchingKind, IsEscapedIdentifier);
    }

    private Token(SourceText sourceText, TextSpan span, TokenKind kind, ulong packedTrivia, MatchingKeywordKind matchingKind, bool isEscapedIdentifier)
    {
        Source = sourceText;
        Span = span;
        kindByte = (byte)kind;
        triviaRanges = packedTrivia;
        this.matchingKind = matchingKind;
        flags = isEscapedIdentifier ? FlagEscapedIdentifier : (byte)0;
    }

    public Token(SourceText sourceText, TextSpan span, TokenKind kind, SyntaxTrivia[] leadingTrivia, SyntaxTrivia[] trailingTrivia)
        : this(sourceText, span, kind, 0UL, MatchingKeywordKind.None, isEscapedIdentifier: false) { }

    public Token(SourceText sourceText, TextSpan span, TokenKind kind, SyntaxTrivia[] leadingTrivia, SyntaxTrivia[] trailingTrivia, MatchingKeywordKind matchingKind, bool isEscapedIdentifier = false)
        : this(sourceText, span, kind, 0UL, matchingKind, isEscapedIdentifier) { }

    private sealed class CustomToken : Token
    {
        private readonly string? customValue;
        private readonly byte[]? customBytes;
        private SyntaxTrivia[] leadingTrivia;
        private SyntaxTrivia[] trailingTrivia;

        internal override string? CustomValue => customValue;
        internal override byte[]? CustomBytes => customBytes;
        public override bool HasLeadingTrivia => leadingTrivia.Length > 0;
        public override bool HasTrailingTrivia => trailingTrivia.Length > 0;
        public override ReadOnlySpan<SyntaxTrivia> GetLeadingTriviaSpan() => leadingTrivia;
        public override ReadOnlySpan<SyntaxTrivia> GetTrailingTriviaSpan() => trailingTrivia;
        public override SyntaxTrivia[] LeadingTrivia
        {
            get => leadingTrivia;
            set => leadingTrivia = value;
        }
        public override SyntaxTrivia[] TrailingTrivia
        {
            get => trailingTrivia;
            set => trailingTrivia = value;
        }

        public CustomToken(
            SourceText sourceText,
            TextSpan span,
            TokenKind kind,
            SyntaxTrivia[] leadingTrivia,
            SyntaxTrivia[] trailingTrivia,
            MatchingKeywordKind matchingKind,
            string? customValue,
            bool isEscapedIdentifier)
            : base(sourceText, span, kind, 0UL, matchingKind, isEscapedIdentifier)
        {
            this.leadingTrivia = leadingTrivia;
            this.trailingTrivia = trailingTrivia;
            this.customValue = customValue;
            customBytes = customValue is not null ? SourceText.LossyUtf8.GetBytes(customValue) : null;
        }
    }
}
