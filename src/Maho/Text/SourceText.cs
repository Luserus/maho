using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace Maho.Text;
/// <summary>
/// Represents the source text of the program.
/// Supports two load modes:
///   Eager       — file is decoded immediately into a string at construction time.
///   LazyCached  — file is decoded into a string on first access then cached.
/// </summary>
internal sealed class SourceText : IDisposable
{
    private string? cachedText;                         // decoded string, null until loaded in LazyCached mode
    private readonly MemoryMappedFile? mmf;             // memory-mapped file, kept open for LazyCached lazy decode
    private readonly MemoryMappedViewAccessor? accessor;
    private readonly long fileLength;                   // raw byte length of the file
    private readonly SourceTextLoadMode loadMode;
    private TextLine[]? lazyLines;                      // line table, parsed on first access

    // --- Public properties ---

    /// <summary> All lines in the source text. Parsed lazily on first access. </summary>
    public TextLine[] Lines => lazyLines ?? ParseLines();

    /// <summary> Character length of the source text. </summary>
    public int Length => EnsureText().Length;

    /// <summary> Character at the given position. </summary>
    public char this[int position] => EnsureText()[position];

    /// <summary> Optional file path this source was loaded from. </summary>
    public string? FilePath { get; }

    /// <summary> File write time recorded when loaded from disk, or null for in-memory text. </summary>
    public DateTime? LastWriteTimeUtc { get; set; }

    /// <summary> File size in bytes recorded when loaded from disk, or null for in-memory text. </summary>
    public long? FileLength { get; set; }

    private string? lazyHash;
    /// <summary> SHA256 content hash of the source text. </summary>
    public string ContentHash => lazyHash ??= ComputeHash();

    /// <summary>Computes the uppercase hex SHA-256 hash of the UTF-8 encoded source text.</summary>
    private string ComputeHash()
    {
        var bytes = Encoding.UTF8.GetBytes(EnsureText());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    // --- Constructors ---

    /// <summary> Loads source text from a file. </summary>
    public SourceText(SourceFile sourceFile)
    {
        FilePath = sourceFile.FilePath;

        if (!File.Exists(sourceFile.FilePath))
            throw new FileNotFoundException("Source file not found", sourceFile.FilePath);

        loadMode = sourceFile.LoadMode;

        var fi = new FileInfo(sourceFile.FilePath);
        fileLength = fi.Length;
        FileLength = fi.Length;
        LastWriteTimeUtc = fi.LastWriteTimeUtc;

        if (fileLength == 0)
        {
            // Empty files bypass the memory-mapped path entirely so downstream code still sees a
            // fully initialized text object with a consistent empty-line table.
            cachedText = string.Empty;
            lazyLines = [];
            return;
        }

        mmf = MemoryMappedFile.CreateFromFile(
            sourceFile.FilePath, FileMode.Open, null, 0L, MemoryMappedFileAccess.Read);
        accessor = mmf.CreateViewAccessor(0, fileLength, MemoryMappedFileAccess.Read);

        if (loadMode is SourceTextLoadMode.Eager)
        {
            // Eager mode pays the decode cost once up front and immediately releases the OS-backed
            // mapping so the rest of analysis works against a normal managed string.
            cachedText = DecodeFromAccessor();
            lazyLines = ParseLines();
            accessor.Dispose();
            mmf.Dispose();
        }
        // LazyCached keeps the mapping alive until somebody actually asks for decoded characters.
    }

    /// <summary> Wraps an already-decoded in-memory string. Always eager. </summary>
    public SourceText(string text, string? filePath = null)
    {
        FilePath = filePath;
        if (filePath != null && File.Exists(filePath))
        {
            try
            {
                var fi = new FileInfo(filePath);
                LastWriteTimeUtc = fi.LastWriteTimeUtc;
                FileLength = fi.Length;
            }
            catch { }
        }
        cachedText = text ?? string.Empty;
        loadMode = SourceTextLoadMode.Eager;
        lazyLines = ParseLines();
    }

    /// <summary> Returns a non-allocating character view over one source span. </summary>
    public ReadOnlySpan<char> AsSpan(TextSpan span)
    {
        if (span.Length == 0)
            return [];

        return EnsureText().AsSpan(span.Start, span.Length);
    }

    /// <summary>Returns the full decoded source text.</summary>
    public override string ToString() => EnsureText();

    /// <summary>Returns the substring of the source text covered by <paramref name="span"/>.</summary>
    public string ToString(TextSpan span)
    {
        if (span.Length == 0)
            return string.Empty;

        return EnsureText().Substring(span.Start, span.Length);
    }

    // --- Private helpers ---

    /// <summary>
    /// Returns the decoded text, decoding from the memory-mapped file if this is
    /// LazyCached and the text hasn't been decoded yet.
    /// </summary>
    private string EnsureText()
    {
        if (cachedText is not null)
            return cachedText;

        // The first text read in LazyCached mode flips the object into a normal cached-string view.
        cachedText = DecodeFromAccessor();
        return cachedText;
    }

    /// <summary> Reads the entire file from the memory-mapped accessor and decodes as UTF-8. </summary>
    private string DecodeFromAccessor()
    {
        var buffer = new byte[fileLength];
        accessor!.ReadArray(0, buffer, 0, (int)fileLength);
        return Encoding.UTF8.GetString(buffer);
    }

    // --- Line parsing ---

    /// <summary>Builds and caches the line table for the decoded source text, preserving a trailing empty line if needed.</summary>
    private TextLine[] ParseLines()
    {
        var text = EnsureText();
        int lineCount = CountLines(text);
        TextLine[] lines = new TextLine[lineCount];
        int position = 0;
        int lineStart = 0;
        int lineIndex = 0;

        while (position < text.Length)
        {
            int breakWidth = GetLineBreakWidth(text, position);

            if (breakWidth == 0)
            {
                position++;
                continue;
            }

            AddLine(lines, ref lineIndex, position, lineStart, breakWidth);
            position += breakWidth;
            lineStart = position;
        }

        // Keep the trailing unterminated line addressable; diagnostics rely on this behavior
        if (position >= lineStart)
            AddLine(lines, ref lineIndex, position, lineStart, 0);

        lazyLines = lines;
        return lazyLines;
    }

    /// <summary>Counts the number of lines in <paramref name="text"/> using the same line-break rules as <see cref="ParseLines"/>.</summary>
    private static int CountLines(string text)
    {
        int position = 0;
        int lineStart = 0;
        int lineCount = 0;

        while (position < text.Length)
        {
            int breakWidth = GetLineBreakWidth(text, position);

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

    /// <summary>Populates the next <see cref="TextLine"/> entry in <paramref name="lines"/> and advances <paramref name="lineIndex"/>.</summary>
    private void AddLine(TextLine[] lines, ref int lineIndex, int position, int start, int breakWidth)
    {
        int length = position - start;
        int lengthIncludingBreak = length + breakWidth;
        lines[lineIndex++] = new TextLine(this, start, length, lengthIncludingBreak);
    }

    /// <summary>Returns the character width of a line break at <paramref name="position"/> (2 for CRLF, 1 for CR/LF, or 0).</summary>
    private static int GetLineBreakWidth(string text, int position)
    {
        char ch = text[position];
        char next = position + 1 < text.Length ? text[position + 1] : '\0';

        if (ch == '\r' && next == '\n') return 2;  // CRLF
        if (ch == '\r' || ch == '\n') return 1;    // CR or LF

        return 0;
    }

    // --- Line index lookup ---

    /// <summary>
    /// Returns the zero-based line index for the given character position
    /// using binary search over the line table.
    /// </summary>
    public int GetLineIndex(int position)
    {
        var lines = Lines; // Forces line parsing once, then reuses the cached table for all lookups.

        int lower = 0;
        int upper = lines.Length - 1;

        // Offset-to-line lookup is on hot paths for diagnostics and spans, so use binary search
        // rather than scanning the line table from the start.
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

    /// <summary>Releases any open memory-mapped file view and handle held for lazy decoding.</summary>
    void IDisposable.Dispose()
    {
        accessor?.Dispose();
        mmf?.Dispose();
    }
}
