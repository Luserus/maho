using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Maho.Syntax;

/// <summary>
/// Growable mutable builder for assembling <see cref="TokenStream"/> instances with minimal allocations.
/// Supports ownership transfer for zero-copy freezing at the end of lexing or expansion.
/// </summary>
internal sealed class TokenStreamBuilder
{
    private Token[] buffer;
    private int count;
    private bool hasBadTokens;

    /// <summary>Initializes an empty <see cref="TokenStreamBuilder"/> with default initial capacity.</summary>
    public TokenStreamBuilder()
    {
        buffer = [];
    }

    /// <summary>Initializes a <see cref="TokenStreamBuilder"/> pre-sized for <paramref name="initialCapacity"/> tokens.</summary>
    public TokenStreamBuilder(int initialCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialCapacity);
        buffer = initialCapacity == 0 ? [] : new Token[initialCapacity];
    }

    /// <summary>Gets the number of tokens currently accumulated in this builder.</summary>
    public int Count => count;

    /// <summary>Appends a single token to the builder.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(Token token)
    {
        if (count == buffer.Length)
            Grow(count + 1);

        if (token.Kind is TokenKind.BadToken)
            hasBadTokens = true;

        buffer[count++] = token;
    }

    /// <summary>Appends all tokens from an immutable <see cref="TokenStream"/>.</summary>
    public void AddRange(TokenStream stream)
    {
        if (stream.IsEmpty)
            return;

        stream.DeconstructRaw(out var srcBuffer, out int srcStart, out int srcLength, out var srcFlags);
        EnsureCapacity(count + srcLength);
        Array.Copy(srcBuffer, srcStart, buffer, count, srcLength);
        count += srcLength;
        if ((srcFlags & TokenStreamFlags.HasBadTokens) != 0)
            hasBadTokens = true;
    }

    /// <summary>Appends a span of tokens to the builder.</summary>
    public void AddRange(ReadOnlySpan<Token> tokens)
    {
        if (tokens.IsEmpty)
            return;

        EnsureCapacity(count + tokens.Length);
        tokens.CopyTo(buffer.AsSpan(count));
        for (int i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].Kind is TokenKind.BadToken)
            {
                hasBadTokens = true;
                break;
            }
        }
        count += tokens.Length;
    }

    /// <summary>Appends tokens from an arbitrary <see cref="IReadOnlyList{Token}"/>.</summary>
    public void AddRange(IReadOnlyList<Token> tokens)
    {
        if (tokens is TokenStream stream)
        {
            AddRange(stream);
            return;
        }

        if (tokens.Count == 0)
            return;

        EnsureCapacity(count + tokens.Count);
        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind is TokenKind.BadToken)
                hasBadTokens = true;
            buffer[count++] = tok;
        }
    }

    /// <summary>
    /// Creates an immutable <see cref="TokenStream"/> containing the builder's current tokens.
    /// When <paramref name="transferOwnership"/> is <c>true</c>, transfers the backing buffer directly
    /// with zero copy and resets this builder to empty.
    /// </summary>
    public TokenStream ToTokenStream(bool transferOwnership = false)
    {
        if (count == 0)
        {
            if (transferOwnership)
                hasBadTokens = false;
            return TokenStream.Empty;
        }

        var flags = hasBadTokens ? TokenStreamFlags.HasBadTokens : TokenStreamFlags.None;
        if (buffer[count - 1].Kind is TokenKind.EndToken)
            flags |= TokenStreamFlags.EndsWithEndToken;

        if (transferOwnership)
        {
            var ownedBuffer = buffer;
            int ownedCount = count;
            buffer = [];
            count = 0;
            hasBadTokens = false;
            return new TokenStream(ownedBuffer, 0, ownedCount, flags);
        }

        var exact = new Token[count];
        Array.Copy(buffer, 0, exact, 0, count);
        return new TokenStream(exact, 0, exact.Length, flags);
    }

    /// <summary>Clears all accumulated tokens while retaining allocated array capacity for reuse.</summary>
    public void Clear()
    {
        if (count > 0)
            Array.Clear(buffer, 0, count);
        count = 0;
        hasBadTokens = false;
    }

    /// <summary>Returns a copy of all accumulated tokens inside a fresh <see cref="TokenStreamBuilder"/>.</summary>
    public TokenStreamBuilder Clone()
    {
        var copy = new TokenStreamBuilder(count);
        if (count > 0)
        {
            Array.Copy(buffer, 0, copy.buffer, 0, count);
            copy.count = count;
            copy.hasBadTokens = hasBadTokens;
        }
        return copy;
    }

    /// <summary>Ensures internal storage can hold at least <paramref name="requiredCapacity"/> tokens.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureCapacity(int requiredCapacity)
    {
        if (requiredCapacity > buffer.Length)
            Grow(requiredCapacity);
    }

    /// <summary>Expands the backing token array geometrically to meet <paramref name="minCapacity"/>.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int minCapacity)
    {
        int next = buffer.Length == 0 ? 16 : buffer.Length * 2;
        if (next < minCapacity)
            next = minCapacity;

        Array.Resize(ref buffer, next);
    }
}

