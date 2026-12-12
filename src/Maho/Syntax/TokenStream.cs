using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using Maho.Text;

namespace Maho.Syntax;

/// <summary>
/// Structural flags tracked on a <see cref="TokenStream"/> to enable O(1) fast paths
/// for bad-token filtering and end-token sentinel guarantees.
/// </summary>
[Flags]
internal enum TokenStreamFlags : byte
{
    /// <summary>No special stream invariants are recorded.</summary>
    None = 0,
    /// <summary>The stream may contain one or more <see cref="TokenKind.BadToken"/> elements.</summary>
    HasBadTokens = 1 << 0,
    /// <summary>The final element of the stream is a <see cref="TokenKind.EndToken"/>.</summary>
    EndsWithEndToken = 1 << 1
}

/// <summary>
/// Immutable, zero-copy sliceable sequence of <see cref="Token"/>s backed by a shared token array segment.
/// Provides fast span/raw-buffer access for <see cref="Parser"/> alongside centralized delimiter, span,
/// concatenation, and source-rendering queries for macro expansion and CTFE.
/// </summary>
internal readonly struct TokenStream : IReadOnlyList<Token>, IEquatable<TokenStream>
{
    /// <summary>Canonical empty token stream instance.</summary>
    public static readonly TokenStream Empty = default;

    private readonly Token[]? buffer;
    private readonly int start;
    private readonly int length;
    private readonly TokenStreamFlags flags;

    /// <summary>
    /// Initializes a <see cref="TokenStream"/> over an existing immutable token segment without copying.
    /// Callers must ensure <paramref name="buffer"/> is never mutated after wrapping.
    /// </summary>
    internal TokenStream(Token[] buffer, int start, int length, TokenStreamFlags flags)
    {
        if (length == 0)
        {
            this.buffer = null;
            this.start = 0;
            this.length = 0;
            this.flags = TokenStreamFlags.None;
            return;
        }

        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (start + length > buffer.Length)
            throw new ArgumentOutOfRangeException(nameof(length), "Slice exceeds backing token array bounds.");

        this.buffer = buffer;
        this.start = start;
        this.length = length;
        this.flags = flags;
    }

    /// <summary>Initializes an immutable <see cref="TokenStream"/> by copying the specified token span.</summary>
    public TokenStream(ReadOnlySpan<Token> tokens)
    {
        if (tokens.IsEmpty)
        {
            buffer = null;
            start = 0;
            length = 0;
            flags = TokenStreamFlags.None;
            return;
        }

        var copy = tokens.ToArray();
        buffer = copy;
        start = 0;
        length = copy.Length;
        flags = ComputeFlags(copy);
    }

    /// <summary>Initializes a <see cref="TokenStream"/> from an existing token list, reusing the slice if already a <see cref="TokenStream"/>.</summary>
    public TokenStream(IReadOnlyList<Token> tokens)
    {
        if (tokens is TokenStream existing)
        {
            this = existing;
            return;
        }

        if (tokens.Count == 0)
        {
            buffer = null;
            start = 0;
            length = 0;
            flags = TokenStreamFlags.None;
            return;
        }

        var copy = new Token[tokens.Count];
        for (int i = 0; i < copy.Length; i++)
            copy[i] = tokens[i];

        buffer = copy;
        start = 0;
        length = copy.Length;
        flags = ComputeFlags(copy);
    }

    /// <summary>Creates a single-token stream wrapping <paramref name="token"/>.</summary>
    public static TokenStream Single(Token token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var arr = new[] { token };
        var tokenFlags = token.Kind switch
        {
            TokenKind.BadToken => TokenStreamFlags.HasBadTokens,
            TokenKind.EndToken => TokenStreamFlags.EndsWithEndToken,
            _ => TokenStreamFlags.None
        };
        return new TokenStream(arr, 0, 1, tokenFlags);
    }

    /// <summary>Gets the number of tokens in this stream slice.</summary>
    public int Count => length;

    /// <summary>Gets whether the stream contains zero tokens.</summary>
    public bool IsEmpty => length == 0;

    /// <summary>Gets whether the backing slice may contain <see cref="TokenKind.BadToken"/> elements.</summary>
    public bool HasBadTokens => (flags & TokenStreamFlags.HasBadTokens) != 0;

    /// <summary>Gets whether the final token of this slice is a <see cref="TokenKind.EndToken"/>.</summary>
    public bool EndsWithEndToken => (flags & TokenStreamFlags.EndsWithEndToken) != 0;

    /// <summary>Gets the token at the specified zero-based index within this stream slice.</summary>
    public Token this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)length)
                throw new ArgumentOutOfRangeException(nameof(index));
            return buffer![start + index];
        }
    }

    /// <summary>Returns a zero-copy <see cref="ReadOnlySpan{Token}"/> over this stream slice.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<Token> AsSpan() =>
        buffer is null ? [] : buffer.AsSpan(start, length);

    /// <summary>
    /// Exposes the backing buffer and segment bounds for internal hot-loop consumers such as <see cref="Parser"/>.
    /// Callers must treat <paramref name="rawBuffer"/> as strictly read-only.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void DeconstructRaw(
        out Token[] rawBuffer,
        out int rawStart,
        out int rawLength,
        out TokenStreamFlags rawFlags)
    {
        rawBuffer = buffer ?? [];
        rawStart = start;
        rawLength = length;
        rawFlags = flags;
    }

    /// <summary>Returns a zero-copy sub-stream starting at <paramref name="sliceStart"/> through the end of this stream.</summary>
    public TokenStream Slice(int sliceStart) =>
        Slice(sliceStart, length - sliceStart);

    /// <summary>Returns a zero-copy sub-stream covering <paramref name="sliceLength"/> tokens starting at <paramref name="sliceStart"/>.</summary>
    public TokenStream Slice(int sliceStart, int sliceLength)
    {
        if ((uint)sliceStart > (uint)length || (uint)sliceLength > (uint)(length - sliceStart))
            throw new ArgumentOutOfRangeException(nameof(sliceLength));

        if (sliceLength == 0)
            return Empty;

        if (sliceStart == 0 && sliceLength == length)
            return this;

        var sliceFlags = flags & TokenStreamFlags.HasBadTokens;
        if (buffer![start + sliceStart + sliceLength - 1].Kind is TokenKind.EndToken)
            sliceFlags |= TokenStreamFlags.EndsWithEndToken;

        return new TokenStream(buffer, start + sliceStart, sliceLength, sliceFlags);
    }

    /// <summary>
    /// Returns a stream with all <see cref="TokenKind.BadToken"/> elements removed.
    /// Operates in O(1) with zero allocation when <see cref="HasBadTokens"/> is false.
    /// </summary>
    public TokenStream WithoutBadTokens()
    {
        if (!HasBadTokens || length == 0)
            return this;

        var builder = new TokenStreamBuilder(length);
        var span = AsSpan();
        for (int i = 0; i < span.Length; i++)
        {
            if (span[i].Kind is not TokenKind.BadToken)
                builder.Add(span[i]);
        }

        return builder.ToTokenStream(transferOwnership: true);
    }

    /// <summary>
    /// Returns a zero-copy slice excluding a trailing <see cref="TokenKind.EndToken"/> if present.
    /// </summary>
    public TokenStream WithoutTrailingEndToken()
    {
        if (length == 0)
            return Empty;

        if (buffer![start + length - 1].Kind is TokenKind.EndToken)
            return Slice(0, length - 1);

        return this;
    }

    /// <summary>
    /// Returns a clean stream guaranteed to contain no <see cref="TokenKind.BadToken"/> elements and to terminate with a <see cref="TokenKind.EndToken"/>.
    /// Returns <c>this</c> in O(1) when both invariants already hold.
    /// </summary>
    public TokenStream EnsureEndToken(SourceText fallbackSource)
    {
        var clean = WithoutBadTokens();
        if (clean.length > 0 && clean.EndsWithEndToken)
            return clean;

        var builder = new TokenStreamBuilder(clean.length + 1);
        builder.AddRange(clean);

        SourceText endSource;
        TextSpan endSpan;
        if (clean.length > 0)
        {
            var last = clean[^1];
            endSource = last.Source ?? fallbackSource;
            endSpan = new TextSpan(last.Span.End, 0);
        }
        else
        {
            endSource = fallbackSource;
            endSpan = new TextSpan(endSource.Length, 0);
        }

        builder.Add(new Token(endSource, endSpan, TokenKind.EndToken, [], []));
        return builder.ToTokenStream(transferOwnership: true);
    }

    /// <summary>
    /// Computes the combined source <see cref="TextSpan"/> covering all non-end tokens in this stream,
    /// or <c>null</c> when the stream contains no content tokens.
    /// </summary>
    public TextSpan? GetSpan()
    {
        Token? first = null;
        Token? last = null;
        var span = AsSpan();

        for (int i = 0; i < span.Length; i++)
        {
            if (span[i].Kind is not TokenKind.EndToken)
            {
                first = span[i];
                break;
            }
        }

        if (first is null)
            return null;

        for (int i = span.Length - 1; i >= 0; i--)
        {
            if (span[i].Kind is not TokenKind.EndToken)
            {
                last = span[i];
                break;
            }
        }

        if (last is null || !ReferenceEquals(first.Source, last.Source))
            return first.Span;

        int minStart = Math.Min(first.Span.Start, last.Span.Start);
        int maxEnd = Math.Max(first.Span.End, last.Span.End);
        return TextSpan.FromBounds(minStart, maxEnd);
    }

    /// <summary>
    /// Finds the index of the closing delimiter balancing the opening delimiter at <paramref name="openIndex"/>
    /// (<c>()</c>, <c>[]</c>, or <c>{}</c>).
    /// </summary>
    public bool TryFindMatchingDelimiter(int openIndex, out int closeIndex)
    {
        closeIndex = -1;
        if ((uint)openIndex >= (uint)length)
            return false;

        var span = AsSpan();
        var openKind = span[openIndex].Kind;
        TokenKind closeKind;
        if (openKind is TokenKind.LeftParen)
            closeKind = TokenKind.RightParen;
        else if (openKind is TokenKind.LeftBracket)
            closeKind = TokenKind.RightBracket;
        else if (openKind is TokenKind.LeftBrace)
            closeKind = TokenKind.RightBrace;
        else
            return false;

        int depth = 1;
        for (int i = openIndex + 1; i < span.Length; i++)
        {
            var kind = span[i].Kind;
            if (kind == openKind)
            {
                depth++;
            }
            else if (kind == closeKind)
            {
                depth--;
                if (depth == 0)
                {
                    closeIndex = i;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Searches from <paramref name="startIndex"/> for the first occurrence of <paramref name="kind"/>
    /// at delimiter depth zero (not enclosed within <c>()</c>, <c>[]</c>, or <c>{}</c>), returning <c>-1</c> if absent.
    /// </summary>
    public int FindTopLevel(TokenKind kind, int startIndex = 0)
    {
        if (startIndex < 0)
            startIndex = 0;

        var span = AsSpan();
        int paren = 0;
        int bracket = 0;
        int brace = 0;

        for (int i = startIndex; i < span.Length; i++)
        {
            var current = span[i].Kind;
            if (current == kind && paren == 0 && bracket == 0 && brace == 0)
                return i;

            switch (current)
            {
                case TokenKind.LeftParen: paren++; break;
                case TokenKind.RightParen when paren > 0: paren--; break;
                case TokenKind.LeftBracket: bracket++; break;
                case TokenKind.RightBracket when bracket > 0: bracket--; break;
                case TokenKind.LeftBrace: brace++; break;
                case TokenKind.RightBrace when brace > 0: brace--; break;
            }
        }

        return -1;
    }

    /// <summary>Concatenates this stream with <paramref name="other"/> without modifying either stream.</summary>
    public TokenStream Concat(TokenStream other)
    {
        if (length == 0)
            return other;
        if (other.length == 0)
            return this;

        var combined = new Token[length + other.length];
        Array.Copy(buffer!, start, combined, 0, length);
        Array.Copy(other.buffer!, other.start, combined, length, other.length);

        var combinedFlags = ((flags | other.flags) & TokenStreamFlags.HasBadTokens)
            | (other.EndsWithEndToken ? TokenStreamFlags.EndsWithEndToken : TokenStreamFlags.None);
        return new TokenStream(combined, 0, combined.Length, combinedFlags);
    }

    /// <summary>Concatenates a sequence of token streams into one immutable <see cref="TokenStream"/>.</summary>
    public static TokenStream Concat(ReadOnlySpan<TokenStream> streams)
    {
        int totalLength = 0;
        TokenStream? singleNonEmpty = null;
        int nonEmptyCount = 0;
        TokenStreamFlags badFlag = TokenStreamFlags.None;
        bool lastEndsWithEnd = false;

        for (int i = 0; i < streams.Length; i++)
        {
            var s = streams[i];
            if (s.length == 0)
                continue;

            totalLength += s.length;
            singleNonEmpty = s;
            nonEmptyCount++;
            badFlag |= s.flags & TokenStreamFlags.HasBadTokens;
            lastEndsWithEnd = s.EndsWithEndToken;
        }

        if (totalLength == 0)
            return Empty;
        if (nonEmptyCount == 1)
            return singleNonEmpty!.Value;

        var combined = new Token[totalLength];
        int offset = 0;
        for (int i = 0; i < streams.Length; i++)
        {
            var s = streams[i];
            if (s.length == 0)
                continue;

            Array.Copy(s.buffer!, s.start, combined, offset, s.length);
            offset += s.length;
        }

        var combinedFlags = badFlag | (lastEndsWithEnd ? TokenStreamFlags.EndsWithEndToken : TokenStreamFlags.None);
        return new TokenStream(combined, 0, combined.Length, combinedFlags);
    }

    /// <summary>
    /// Renders the tokens back into readable text, inserting single-space separators where trivia existed.
    /// </summary>
    public string ToSourceString()
    {
        if (length == 0)
            return string.Empty;

        var span = AsSpan();
        var sb = new StringBuilder();
        for (int i = 0; i < span.Length; i++)
        {
            if (i > 0 && (span[i - 1].TrailingTrivia.Length > 0 || span[i].LeadingTrivia.Length > 0))
                sb.Append(' ');
            sb.Append(span[i].Value);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Compares two tokens by kind and (for identifiers and literals) ordinal text value.
    /// </summary>
    public static bool TokensEqual(Token expected, Token actual)
    {
        if (expected.Kind != actual.Kind)
            return false;

        if (expected.Kind is TokenKind.Identifier or TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char
            or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedString or TokenKind.SuffixedChar)
        {
            return string.Equals(expected.Value, actual.Value, StringComparison.Ordinal);
        }

        return true;
    }

    /// <summary>Computes stream invariant flags by scanning a freshly materialized token array.</summary>
    private static TokenStreamFlags ComputeFlags(Token[] tokens)
    {
        var computed = TokenStreamFlags.None;
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind is TokenKind.BadToken)
            {
                computed |= TokenStreamFlags.HasBadTokens;
                break;
            }
        }

        if (tokens.Length > 0 && tokens[^1].Kind is TokenKind.EndToken)
            computed |= TokenStreamFlags.EndsWithEndToken;

        return computed;
    }

    /// <summary>Returns a zero-allocation value enumerator over the tokens in this stream.</summary>
    public Enumerator GetEnumerator() => new(buffer, start, length);

    /// <inheritdoc/>
    IEnumerator<Token> IEnumerable<Token>.GetEnumerator() => GetEnumerator();

    /// <inheritdoc/>
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <inheritdoc/>
    public bool Equals(TokenStream other) =>
        ReferenceEquals(buffer, other.buffer) && start == other.start && length == other.length;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is TokenStream other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(buffer, start, length);

    /// <summary>Determines whether two <see cref="TokenStream"/> values refer to the exact same slice.</summary>
    public static bool operator ==(TokenStream left, TokenStream right) => left.Equals(right);

    /// <summary>Determines whether two <see cref="TokenStream"/> values refer to different slices.</summary>
    public static bool operator !=(TokenStream left, TokenStream right) => !left.Equals(right);

    /// <summary>Non-boxing value enumerator over a <see cref="TokenStream"/>.</summary>
    public struct Enumerator : IEnumerator<Token>
    {
        private readonly Token[]? buffer;
        private readonly int start;
        private readonly int length;
        private int index;

        /// <summary>Initializes an enumerator over the specified token segment.</summary>
        internal Enumerator(Token[]? buffer, int start, int length)
        {
            this.buffer = buffer;
            this.start = start;
            this.length = length;
            index = -1;
        }

        /// <inheritdoc/>
        public readonly Token Current => buffer![start + index];

        /// <inheritdoc/>
        readonly object IEnumerator.Current => Current;

        /// <inheritdoc/>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            int next = index + 1;
            if (next >= length)
                return false;

            index = next;
            return true;
        }

        /// <inheritdoc/>
        public void Reset() => index = -1;

        /// <inheritdoc/>
        public readonly void Dispose() { }
    }
}
