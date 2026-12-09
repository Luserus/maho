using System.Collections.Generic;
using System.Linq;
using Maho.Diagnostics;
using Maho.Text;

namespace Maho.Syntax;

/// <summary>The parsed representation of one source file.</summary>
public sealed class SyntaxTree
{
    public string FilePath { get; }
    internal SourceText SourceText { get; }
    internal CompilationUnit Root { get; }
    /// <summary>Immutable diagnostics emitted during lexing and parsing of this file.</summary>
    internal DiagnosticsManager SyntaxDiagnostics { get; }
    /// <summary>Resolution and macro-expansion diagnostics scoped to this compilation snapshot.</summary>
    internal IReadOnlyList<Diagnostic> ResolutionDiagnostics { get; }
    internal List<Token>? Tokens { get; }
    internal bool AllowImplicitTopLevel { get; }
    internal bool WasMacroExpanded { get; set; }
    internal bool IsInMemoryOverride { get; }
    internal bool ContainsMacroSyntax => Root.ContainsMacroSyntax;

    /// <summary>Diagnostics associated with this source file only.</summary>
    public IReadOnlyList<DiagnosticInfo> Diagnostics
    {
        get
        {
            var diagnostics = new List<DiagnosticInfo>(SyntaxDiagnostics.Diagnostics.Count + ResolutionDiagnostics.Count);
            foreach (var diagnostic in SyntaxDiagnostics.Diagnostics)
                diagnostics.Add(DiagnosticInfo.FromDiagnostic(diagnostic, SourceText, FilePath));
            foreach (var diagnostic in ResolutionDiagnostics)
                diagnostics.Add(DiagnosticInfo.FromDiagnostic(diagnostic, SourceText, FilePath));
            return DiagnosticInfo.OrderDiagnostics(diagnostics);
        }
    }

    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary> SHA256 content hash of the underlying source text. </summary>
    public string ContentHash => SourceText.ContentHash;

    /// <summary> Timestamp when the file was last written on disk, or null for in-memory text. </summary>
    public System.DateTime? LastWriteTimeUtc
    {
        get => SourceText.LastWriteTimeUtc;
        set => SourceText.LastWriteTimeUtc = value;
    }

    /// <summary> File size in bytes recorded when loaded from disk, or null for in-memory text. </summary>
    public long? FileLength
    {
        get => SourceText.FileLength;
        set => SourceText.FileLength = value;
    }

    /// <summary>
    /// Checks whether this syntax tree matches the current file on disk, or an explicit in-memory override buffer.
    /// Fast-checks file metadata (last modification time and file size) first without reading file content or hashing.
    /// </summary>
    /// <param name="currentDiskPath">The file path on disk to check against.</param>
    /// <param name="overrideText">Optional unsaved buffer contents overriding disk state.</param>
    /// <returns><see langword="true"/> if the content matches this syntax tree; otherwise <see langword="false"/>.</returns>
    public bool IsEquivalent(string currentDiskPath, string? overrideText = null)
    {
        if (!string.Equals(FilePath, currentDiskPath, System.StringComparison.OrdinalIgnoreCase))
            return false;

        if (overrideText is not null)
            return string.Equals(SourceText.ToString(), overrideText, System.StringComparison.Ordinal);

        if (IsInMemoryOverride)
            return false;

        try
        {
            var fi = new System.IO.FileInfo(currentDiskPath);
            if (!fi.Exists)
                return false;

            // 1. Fast path: If file metadata (last modification time and size) did not change, ignore and reuse directly.
            if (LastWriteTimeUtc.HasValue && LastWriteTimeUtc.Value == fi.LastWriteTimeUtc &&
                (!FileLength.HasValue || FileLength.Value == fi.Length))
            {
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Checks whether this syntax tree has identical source content as another syntax tree.
    /// </summary>
    /// <param name="other">The other syntax tree to compare content hashes with.</param>
    /// <returns><see langword="true"/> if both trees have matching content hashes; otherwise <see langword="false"/>.</returns>
    public bool IsEquivalent(SyntaxTree other) =>
        other != null && string.Equals(ContentHash, other.ContentHash, System.StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new <see cref="SyntaxTree"/> from a parsed compilation unit and its associated source and diagnostics.
    /// </summary>
    /// <param name="root">The root compilation unit node.</param>
    /// <param name="sourceText">The underlying source text buffer.</param>
    /// <param name="syntaxDiagnostics">Diagnostics produced during lexing and parsing.</param>
    /// <param name="filePath">The file path associated with the syntax tree.</param>
    /// <param name="resolutionDiagnostics">Optional resolution and macro-expansion diagnostics.</param>
    /// <param name="tokens">Optional cached token stream for the tree.</param>
    /// <param name="allowImplicitTopLevel">Whether implicit top-level statements are permitted.</param>
    /// <param name="wasMacroExpanded">Whether macro expansion has already been applied to this tree.</param>
    /// <param name="isInMemoryOverride">Whether the tree reflects an unsaved in-memory buffer override.</param>
    internal SyntaxTree(
        CompilationUnit root,
        SourceText sourceText,
        DiagnosticsManager syntaxDiagnostics,
        string filePath,
        IReadOnlyList<Diagnostic>? resolutionDiagnostics = null,
        List<Token>? tokens = null,
        bool allowImplicitTopLevel = false,
        bool wasMacroExpanded = false,
        bool isInMemoryOverride = false)
    {
        Root = root;
        SourceText = sourceText;
        SyntaxDiagnostics = syntaxDiagnostics;
        ResolutionDiagnostics = resolutionDiagnostics ?? [];
        FilePath = filePath;
        Tokens = tokens;
        AllowImplicitTopLevel = allowImplicitTopLevel;
        WasMacroExpanded = wasMacroExpanded;
        IsInMemoryOverride = isInMemoryOverride;
    }

    /// <summary>Wraps an already-constructed <see cref="CompilationUnit"/> in a synthetic <see cref="SyntaxTree"/>.</summary>
    internal static SyntaxTree CreateSingleRoot(CompilationUnit root, string name = "<single-file>")
    {
        var source = new SourceText(string.Empty, name);
        return new SyntaxTree(root, source, new DiagnosticsManager(source), name);
    }
}
