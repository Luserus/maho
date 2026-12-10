using System;
using System.Runtime.CompilerServices;

namespace Maho.Syntax;

/// <summary>
/// Allocation-free stack cursor for sequentially scanning, peeking, and slicing a <see cref="TokenStream"/>.
/// </summary>
internal ref struct TokenCursor
{
    private readonly TokenStream stream;
    private readonly ReadOnlySpan<Token> span;
    private int position;

    /// <summary>Initializes a cursor positioned at index <paramref name="startPosition"/> of <paramref name="stream"/>.</summary>
    public TokenCursor(TokenStream stream, int startPosition = 0)
    {
        this.stream = stream;
        span = stream.AsSpan();
        position = Math.Clamp(startPosition, 0, span.Length);
    }

    /// <summary>Gets the underlying <see cref="TokenStream"/> being traversed.</summary>
    public TokenStream Stream => stream;

    /// <summary>Gets or sets the current zero-based cursor offset within <see cref="Stream"/>.</summary>
    public int Position
    {
        get => position;
        set => position = Math.Clamp(value, 0, span.Length);
    }

    /// <summary>Gets the total token count of the underlying stream.</summary>
    public readonly int Length => span.Length;

    /// <summary>Gets the number of unread tokens remaining from <see cref="Position"/> to the end.</summary>
    public readonly int Remaining => span.Length - position;

    /// <summary>Gets whether the cursor has reached the end of the stream.</summary>
    public readonly bool IsAtEnd => position >= span.Length;

    /// <summary>Gets the token at the current cursor position, or <c>null</c> when at end.</summary>
    public readonly Token? Current => (uint)position < (uint)span.Length ? span[position] : null;

    /// <summary>Peeks ahead (or behind) relative to <see cref="Position"/> without advancing, returning <c>null</c> out of bounds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Token? Peek(int offset = 1)
    {
        int idx = position + offset;
        return (uint)idx < (uint)span.Length ? span[idx] : null;
    }

    /// <summary>Advances the cursor by <paramref name="count"/> tokens, clamped at stream end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Advance(int count = 1) =>
        position = Math.Clamp(position + count, 0, span.Length);

    /// <summary>Consumes the current token if its kind matches <paramref name="kind"/>.</summary>
    public bool TryConsume(TokenKind kind, out Token token)
    {
        if ((uint)position < (uint)span.Length && span[position].Kind == kind)
        {
            token = span[position++];
            return true;
        }

        token = null!;
        return false;
    }

    /// <summary>Returns a zero-copy slice starting at <paramref name="startPosition"/> up to the current cursor position.</summary>
    public readonly TokenStream SliceFrom(int startPosition)
    {
        int clamped = Math.Clamp(startPosition, 0, position);
        return stream.Slice(clamped, position - clamped);
    }

    /// <summary>Returns a zero-copy slice of all unread tokens from the current cursor position onward.</summary>
    public readonly TokenStream SliceRemaining() =>
        stream.Slice(position, span.Length - position);

    /// <summary>
    /// Reads a balanced delimiter group (<c>()</c>, <c>[]</c>, or <c>{}</c>) starting at <see cref="Position"/>,
    /// returning the inner tokens without copying and advancing past the closing delimiter.
    /// </summary>
    public bool TryReadBalancedGroup(
        TokenKind openKind,
        out TokenStream inner,
        out Token openToken,
        out Token closeToken)
    {
        if ((uint)position < (uint)span.Length &&
            span[position].Kind == openKind &&
            stream.TryFindMatchingDelimiter(position, out int closeIndex))
        {
            openToken = span[position];
            closeToken = span[closeIndex];
            inner = stream.Slice(position + 1, closeIndex - position - 1);
            position = closeIndex + 1;
            return true;
        }

        inner = TokenStream.Empty;
        openToken = null!;
        closeToken = null!;
        return false;
    }
}
