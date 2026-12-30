using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Maho.Text;

/// <summary>
/// Represents UTF-8 encoded Maho source text backed by an immutable eager byte buffer.
/// Leading UTF-8 BOMs (<c>EF BB BF</c>) are stripped on load so all <see cref="TextSpan"/>
/// offsets are zero-based UTF-8 byte indices into the post-BOM content.
/// </summary>
internal sealed class SourceText
{
    internal static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    internal static readonly UTF8Encoding LossyUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private readonly byte[] bytes;
    private TextLine[]? lazyLines;
    private string? lazyHash;
    private Maho.Syntax.SyntaxTrivia[]? triviaBuffer;

    /// <summary> Attaches the flat per-file trivia buffer produced by the lexer (idempotent across concurrent re-lexes). </summary>
    internal Maho.Syntax.SyntaxTrivia[] AttachTriviaBuffer(Maho.Syntax.SyntaxTrivia[] buffer) =>
        Interlocked.CompareExchange(ref triviaBuffer, buffer, null) ?? buffer;

    /// <summary> Returns a zero-allocation span over a slice of the attached flat trivia buffer. </summary>
    internal ReadOnlySpan<Maho.Syntax.SyntaxTrivia> GetTriviaSpan(int start, int length)
    {
        var buf = Volatile.Read(ref triviaBuffer);
        if (buf is null || length <= 0 || (uint)start >= (uint)buf.Length || start + length > buf.Length)
            return [];
        return buf.AsSpan(start, length);
    }

    /// <summary> Materializes a <see cref="Maho.Syntax.SyntaxTrivia"/> array slice from the attached flat trivia buffer. </summary>
    internal Maho.Syntax.SyntaxTrivia[] GetTriviaSlice(int start, int length)
    {
        var span = GetTriviaSpan(start, length);
        return span.IsEmpty ? [] : span.ToArray();
    }

    // --- Public properties ---

    /// <summary> All lines in the source text (byte-offset spans). Parsed lazily on first access. </summary>
    public TextLine[] Lines => lazyLines ??= ParseLines();

    /// <summary> Length of the post-BOM source text in UTF-8 bytes. </summary>
    public int Length => bytes.Length;

    /// <summary> UTF-8 byte at the given zero-based byte offset. </summary>
    public byte this[int position] => bytes[position];

    /// <summary> Optional file path this source was loaded from. </summary>
    public string? FilePath { get; }

    /// <summary> File write time recorded when loaded from disk, or null for in-memory text. </summary>
    public DateTime? LastWriteTimeUtc { get; set; }

    /// <summary> Original file size in bytes recorded when loaded from disk, or null for in-memory text. </summary>
    public long? FileLength { get; set; }

    /// <summary> Whether a leading UTF-8 BOM (<c>EF BB BF</c>) was present and stripped on load. </summary>
    public bool HadUtf8Bom { get; }

    /// <summary> SHA-256 hex content hash of the post-BOM UTF-8 bytes. </summary>
    public string ContentHash => lazyHash ??= Convert.ToHexString(SHA256.HashData(bytes));

    // --- Constructors ---

    /// <summary> Eagerly loads a source file into an immutable UTF-8 byte buffer, stripping any leading UTF-8 BOM. </summary>
    public SourceText(SourceFile sourceFile)
    {
        FilePath = sourceFile.FilePath;

        var fi = new FileInfo(sourceFile.FilePath);
        if (!fi.Exists)
            throw new FileNotFoundException("Source file not found", sourceFile.FilePath);

        FileLength = fi.Length;
        LastWriteTimeUtc = fi.LastWriteTimeUtc;

        if (fi.Length == 0)
        {
            bytes = [];
            lazyLines = [];
            return;
        }

        byte[] raw = File.ReadAllBytes(sourceFile.FilePath);
        if (HasUtf8Bom(raw))
        {
            HadUtf8Bom = true;
            bytes = raw.AsSpan(3).ToArray();
        }
        else
        {
            bytes = raw;
        }
    }

    /// <summary> Wraps an in-memory string by encoding it as UTF-8 and stripping any leading U+FEFF BOM. </summary>
    public SourceText(string text, string? filePath = null)
    {
        FilePath = filePath;
        if (filePath is not null)
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (fi.Exists)
                {
                    LastWriteTimeUtc = fi.LastWriteTimeUtc;
                    FileLength = fi.Length;
                }
            }
            catch { }
        }

        if (string.IsNullOrEmpty(text))
        {
            bytes = [];
            lazyLines = [];
            return;
        }

        if (text[0] == '\uFEFF')
        {
            HadUtf8Bom = true;
            text = text[1..];
        }

        bytes = LossyUtf8.GetBytes(text);
    }

    /// <summary> Wraps an already-read UTF-8 byte buffer, stripping any leading UTF-8 BOM. </summary>
    public SourceText(byte[] utf8Bytes, string? filePath = null)
    {
        FilePath = filePath;
        if (HasUtf8Bom(utf8Bytes))
        {
            HadUtf8Bom = true;
            bytes = utf8Bytes.AsSpan(3).ToArray();
        }
        else
        {
            bytes = utf8Bytes;
        }
    }

    /// <summary> Returns <see langword="true"/> when <paramref name="data"/> begins with the 3-byte UTF-8 BOM (<c>EF BB BF</c>). </summary>
    public static bool HasUtf8Bom(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;

    /// <summary> Returns a non-allocating UTF-8 byte view over the entire post-BOM source text. </summary>
    public ReadOnlySpan<byte> AsBytes() => bytes;

    /// <summary> Returns a non-allocating UTF-8 byte view over one source span. </summary>
    public ReadOnlySpan<byte> AsSpan(TextSpan span) =>
        span.Length == 0 ? [] : bytes.AsSpan(span.Start, span.Length);

    /// <summary> Returns a non-allocating UTF-8 byte view over <paramref name="length"/> bytes starting at <paramref name="start"/>. </summary>
    public ReadOnlySpan<byte> AsSpan(int start, int length) =>
        length == 0 ? [] : bytes.AsSpan(start, length);

    /// <summary> Decodes the full UTF-8 source buffer into a UTF-16 <see cref="string"/> on demand (replacing invalid bytes with U+FFFD for display). </summary>
    public override string ToString() => bytes.Length == 0 ? string.Empty : LossyUtf8.GetString(bytes);

    /// <summary> Decodes the UTF-8 byte slice covered by <paramref name="span"/> into a UTF-16 <see cref="string"/>. </summary>
    public string ToString(TextSpan span)
    {
        if (span.Length == 0)
            return string.Empty;

        return LossyUtf8.GetString(bytes.AsSpan(span.Start, span.Length));
    }

    // --- Line parsing (UTF-8 byte offsets) ---

    /// <summary> Builds the line table directly over UTF-8 bytes, preserving a trailing empty line. </summary>
    private TextLine[] ParseLines()
    {
        ReadOnlySpan<byte> span = bytes;
        int lineCount = CountLines(span);
        TextLine[] lines = new TextLine[lineCount];
        int position = 0;
        int lineStart = 0;
        int lineIndex = 0;

        while (position < span.Length)
        {
            int breakWidth = GetLineBreakWidth(span, position);
            if (breakWidth == 0)
            {
                position++;
                continue;
            }

            lines[lineIndex++] = new TextLine(this, lineStart, position - lineStart, position - lineStart + breakWidth);
            position += breakWidth;
            lineStart = position;
        }

        if (position >= lineStart)
            lines[lineIndex] = new TextLine(this, lineStart, position - lineStart, position - lineStart);

        return lines;
    }

    private static int CountLines(ReadOnlySpan<byte> span)
    {
        int position = 0;
        int lineStart = 0;
        int lineCount = 0;

        while (position < span.Length)
        {
            int breakWidth = GetLineBreakWidth(span, position);
            if (breakWidth == 0)
            {
                position++;
                continue;
            }

            lineCount++;
            position += breakWidth;
            lineStart = position;
        }

        if (position >= lineStart)
            lineCount++;

        return lineCount;
    }

    private static int GetLineBreakWidth(ReadOnlySpan<byte> span, int position)
    {
        byte b = span[position];
        if (b == (byte)'\n')
            return 1;
        if (b == (byte)'\r')
            return position + 1 < span.Length && span[position + 1] == (byte)'\n' ? 2 : 1;
        return 0;
    }

    // --- Line index lookup ---

    /// <summary> Returns the zero-based line index for the given UTF-8 byte offset using binary search. </summary>
    public int GetLineIndex(int position)
    {
        var lines = Lines;
        int lower = 0;
        int upper = lines.Length - 1;

        while (lower <= upper)
        {
            int index = lower + ((upper - lower) >> 1);
            int start = lines[index].Start;

            if (position == start) return index;
            if (position < start) upper = index - 1;
            else lower = index + 1;
        }

        return Math.Max(0, lower - 1);
    }

    // --- Encoding conversion helpers (for LSP UTF-16 fallback & diagnostics) ---

    /// <summary> Compares a UTF-8 byte span with a UTF-16 char span for exact Unicode equality without allocating. </summary>
    public static bool Utf8EqualsUtf16(ReadOnlySpan<byte> utf8, ReadOnlySpan<char> utf16)
    {
        int i = 0;
        int j = 0;
        while (i < utf8.Length && j < utf16.Length)
        {
            byte b = utf8[i];
            if (b < 0x80)
            {
                if (b != utf16[j])
                    return false;
                i++;
                j++;
                continue;
            }

            if (Rune.DecodeFromUtf8(utf8[i..], out var r8, out int c8) != OperationStatus.Done ||
                Rune.DecodeFromUtf16(utf16[j..], out var r16, out int c16) != OperationStatus.Done ||
                r8 != r16)
                return false;

            i += c8;
            j += c16;
        }
        return i == utf8.Length && j == utf16.Length;
    }
}
