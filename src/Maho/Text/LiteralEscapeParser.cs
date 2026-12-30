using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using Maho.Syntax;

namespace Maho.Text;

/// <summary> Classifies escape validation errors discovered while parsing quoted literals. </summary>
internal enum LiteralEscapeErrorKind : byte
{
    InvalidEscape,
    InvalidUnicodeEscape
}

/// <summary> Records an invalid escape sequence together with its exact UTF-8 byte source span. </summary>
internal readonly record struct LiteralEscapeError(TextSpan Span, LiteralEscapeErrorKind Kind, string Detail);

/// <summary> Decoded payload, Unicode scalar count, escape spans, and escape errors for a quoted literal. </summary>
internal sealed record ResolvedLiteralInfo(
    string DecodedValue,
    int ScalarCount,
    IReadOnlyList<TextSpan> EscapeSpans,
    IReadOnlyList<LiteralEscapeError> Errors)
{
    /// <summary> Gets whether escape parsing encountered one or more invalid escape sequences. </summary>
    public bool HasErrors => Errors.Count > 0;
}

/// <summary>
/// Shared escape decoder and validator for Maho string and character literals (unsuffixed and suffixed).
/// Operates directly on UTF-8 bytes, validates escape syntax, rejects surrogates and out-of-range scalars,
/// counts <see cref="Rune"/> scalars, and preserves exact UTF-8 byte <see cref="TextSpan"/> coordinates.
/// </summary>
internal static class LiteralEscapeParser
{
    /// <summary> Parses and validates escape sequences in a quoted literal <see cref="Token"/>. </summary>
    public static ResolvedLiteralInfo Parse(Token token)
    {
        if (token.Kind is not (TokenKind.String or TokenKind.SuffixedString or TokenKind.Char or TokenKind.SuffixedChar))
            return new ResolvedLiteralInfo(token.ValueWithoutSuffix, 0, Array.Empty<TextSpan>(), Array.Empty<LiteralEscapeError>());

        byte quote = token.Kind is TokenKind.Char or TokenKind.SuffixedChar ? (byte)'\'' : (byte)'"';
        ReadOnlySpan<byte> tokenBytes = token.AsSpan();
        ReadOnlySpan<byte> sourceBytes = token.Span.End <= token.Source.Length
            ? token.Source.AsSpan(token.Span)
            : [];

        bool hasExactSourceSpans = !sourceBytes.IsEmpty && sourceBytes.SequenceEqual(tokenBytes);
        ReadOnlySpan<byte> rawWithoutSuffix = hasExactSourceSpans
            ? StripSuffix(sourceBytes, token.HasSuffix, quote)
            : StripSuffix(tokenBytes, token.HasSuffix, quote);

        // Strip enclosing quotes (tolerating unterminated recovery tokens).
        int openOffset = rawWithoutSuffix.Length > 0 && rawWithoutSuffix[0] == quote ? 1 : 0;
        int closeLength = rawWithoutSuffix.Length > openOffset && rawWithoutSuffix[^1] == quote
            ? rawWithoutSuffix.Length - 1
            : rawWithoutSuffix.Length;

        ReadOnlySpan<byte> content = rawWithoutSuffix[openOffset..closeLength];
        int contentStartOffset = hasExactSourceSpans ? token.Span.Start + openOffset : 0;

        return ParseContent(content, contentStartOffset, hasExactSourceSpans);
    }

    /// <summary> Strips a trailing literal suffix after the closing quote when <paramref name="hasSuffix"/> is set. </summary>
    private static ReadOnlySpan<byte> StripSuffix(ReadOnlySpan<byte> raw, bool hasSuffix, byte quote)
    {
        if (!hasSuffix)
            return raw;

        int lastQuote = raw.LastIndexOf(quote);
        return lastQuote > 0 ? raw[..(lastQuote + 1)] : raw;
    }

    /// <summary>
    /// Decodes and validates escape sequences in unquoted UTF-8 literal body bytes, counting Unicode scalars and tracking byte escape spans.
    /// </summary>
    private static ResolvedLiteralInfo ParseContent(ReadOnlySpan<byte> content, int contentStartOffset, bool trackSourceSpans)
    {
        var sb = new StringBuilder(content.Length);
        var escapeSpans = new List<TextSpan>();
        List<LiteralEscapeError>? errors = null;
        int scalarCount = 0;

        int i = 0;
        while (i < content.Length)
        {
            if (content[i] != (byte)'\\')
            {
                if (content[i] < 0x80)
                {
                    sb.Append((char)content[i]);
                    scalarCount++;
                    i++;
                    continue;
                }

                if (Rune.DecodeFromUtf8(content[i..], out var rune, out int consumed) == OperationStatus.Done)
                {
                    sb.Append(rune.ToString());
                }
                else
                {
                    sb.Append('\uFFFD');
                }

                scalarCount++;
                i += Math.Max(1, consumed);
                continue;
            }

            int escStart = i;
            if (i + 1 >= content.Length)
            {
                var errSpan = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, 1) : default;
                (errors ??= []).Add(new LiteralEscapeError(errSpan, LiteralEscapeErrorKind.InvalidEscape, "trailing '\\' escape sequence"));
                i++;
                break;
            }

            byte escByte = content[i + 1];
            char? simpleChar = escByte switch
            {
                (byte)'\'' => '\'',
                (byte)'"' => '"',
                (byte)'\\' => '\\',
                (byte)'0' => '\0',
                (byte)'a' => '\a',
                (byte)'b' => '\b',
                (byte)'f' => '\f',
                (byte)'n' => '\n',
                (byte)'r' => '\r',
                (byte)'t' => '\t',
                (byte)'v' => '\v',
                _ => null
            };

            if (simpleChar is { } decoded)
            {
                sb.Append(decoded);
                if (trackSourceSpans)
                    escapeSpans.Add(new TextSpan(contentStartOffset + escStart, 2));
                scalarCount++;
                i += 2;
                continue;
            }

            if (escByte == (byte)'x')
            {
                if (i + 3 < content.Length && TryParseFixedHex(content.Slice(i + 2, 2), out uint byteVal))
                {
                    sb.Append((char)byteVal);
                    if (trackSourceSpans)
                        escapeSpans.Add(new TextSpan(contentStartOffset + escStart, 4));
                    scalarCount++;
                    i += 4;
                }
                else
                {
                    int len = 2;
                    while (len < 4 && i + len < content.Length && IsAsciiHexDigit(content[i + len]))
                        len++;
                    var errSpan = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, len) : default;
                    (errors ??= []).Add(new LiteralEscapeError(errSpan, LiteralEscapeErrorKind.InvalidEscape, "'\\x' escape sequence requires two hexadecimal digits"));
                    sb.Append(SourceText.LossyUtf8.GetString(content.Slice(escStart, len)));
                    scalarCount++;
                    i += len;
                }
                continue;
            }

            if (escByte == (byte)'u')
            {
                if (i + 2 < content.Length && content[i + 2] == (byte)'{')
                {
                    int closeBraceRel = content[(i + 3)..].IndexOf((byte)'}');
                    if (closeBraceRel < 0)
                    {
                        var errSpan = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, content.Length - escStart) : default;
                        (errors ??= []).Add(new LiteralEscapeError(errSpan, LiteralEscapeErrorKind.InvalidEscape, "unterminated '\\u{...}' Unicode escape sequence"));
                        sb.Append(SourceText.LossyUtf8.GetString(content[escStart..]));
                        scalarCount++;
                        break;
                    }

                    var hexBody = content.Slice(i + 3, closeBraceRel);
                    int totalLen = 3 + closeBraceRel + 1;
                    var span = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, totalLen) : default;

                    if (hexBody.IsEmpty || !AreAllHexDigits(hexBody))
                    {
                        (errors ??= []).Add(new LiteralEscapeError(span, LiteralEscapeErrorKind.InvalidEscape, "Unicode escape '\\u{...}' must contain 1 to 6 hexadecimal digits"));
                    }
                    else if (hexBody.Length > 6 || !TryParseHexUInt64(hexBody, out ulong scalar) || scalar > 0x10FFFF || !Rune.TryCreate((uint)scalar, out var rune))
                    {
                        (errors ??= []).Add(new LiteralEscapeError(span, LiteralEscapeErrorKind.InvalidUnicodeEscape, "invalid Unicode scalar value in '\\u{...}' (must be U+0000..U+10FFFF excluding surrogates U+D800..U+DFFF)"));
                    }
                    else
                    {
                        sb.Append(rune.ToString());
                        if (trackSourceSpans)
                            escapeSpans.Add(span);
                    }

                    scalarCount++;
                    i += totalLen;
                    continue;
                }

                if (i + 5 < content.Length && TryParseFixedHex(content.Slice(i + 2, 4), out uint u16Code))
                {
                    var span = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, 6) : default;
                    if (Rune.TryCreate(u16Code, out var rune))
                    {
                        sb.Append(rune.ToString());
                        if (trackSourceSpans)
                            escapeSpans.Add(span);
                    }
                    else
                    {
                        (errors ??= []).Add(new LiteralEscapeError(span, LiteralEscapeErrorKind.InvalidUnicodeEscape, $"invalid Unicode scalar value 'U+{u16Code:X4}' (surrogate code points U+D800..U+DFFF are not allowed)"));
                    }
                    scalarCount++;
                    i += 6;
                }
                else
                {
                    int len = 2;
                    while (len < 6 && i + len < content.Length && IsAsciiHexDigit(content[i + len]))
                        len++;
                    var errSpan = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, len) : default;
                    (errors ??= []).Add(new LiteralEscapeError(errSpan, LiteralEscapeErrorKind.InvalidEscape, "'\\u' escape sequence requires four hexadecimal digits or braced '\\u{...}'"));
                    sb.Append(SourceText.LossyUtf8.GetString(content.Slice(escStart, len)));
                    scalarCount++;
                    i += len;
                }
                continue;
            }

            if (Rune.DecodeFromUtf8(content[(i + 1)..], out var unkRune, out int unkConsumed) == OperationStatus.Done)
            {
                var unkSpan = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, 1 + unkConsumed) : default;
                string unkStr = unkRune.ToString();
                (errors ??= []).Add(new LiteralEscapeError(unkSpan, LiteralEscapeErrorKind.InvalidEscape, $"unrecognized escape sequence '\\{unkStr}'"));
                sb.Append(unkStr);
                scalarCount++;
                i += 1 + unkConsumed;
            }
            else
            {
                int adv = Math.Max(1, unkConsumed);
                var unkSpan = trackSourceSpans ? new TextSpan(contentStartOffset + escStart, 1 + adv) : default;
                (errors ??= []).Add(new LiteralEscapeError(unkSpan, LiteralEscapeErrorKind.InvalidEscape, "unrecognized escape sequence"));
                sb.Append('\uFFFD');
                scalarCount++;
                i += 1 + adv;
            }
        }

        return new ResolvedLiteralInfo(
            sb.ToString(),
            scalarCount,
            escapeSpans.Count == 0 ? Array.Empty<TextSpan>() : escapeSpans,
            errors is null ? Array.Empty<LiteralEscapeError>() : errors);
    }

    private static bool IsAsciiHexDigit(byte b) =>
        (b >= (byte)'0' && b <= (byte)'9') ||
        (b >= (byte)'a' && b <= (byte)'f') ||
        (b >= (byte)'A' && b <= (byte)'F');

    private static bool AreAllHexDigits(ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes)
        {
            if (!IsAsciiHexDigit(b))
                return false;
        }
        return true;
    }

    private static bool TryParseFixedHex(ReadOnlySpan<byte> digits, out uint value)
    {
        value = 0;
        foreach (byte b in digits)
        {
            if (!TryHexDigit(b, out uint digit))
                return false;
            value = (value << 4) | digit;
        }
        return true;
    }

    private static bool TryParseHexUInt64(ReadOnlySpan<byte> digits, out ulong value)
    {
        value = 0;
        foreach (byte b in digits)
        {
            if (!TryHexDigit(b, out uint digit))
                return false;
            value = (value << 4) | digit;
        }
        return true;
    }

    private static bool TryHexDigit(byte b, out uint digit)
    {
        if (b >= (byte)'0' && b <= (byte)'9') { digit = (uint)(b - (byte)'0'); return true; }
        if (b >= (byte)'a' && b <= (byte)'f') { digit = (uint)(b - (byte)'a' + 10); return true; }
        if (b >= (byte)'A' && b <= (byte)'F') { digit = (uint)(b - (byte)'A' + 10); return true; }
        digit = 0;
        return false;
    }
}
