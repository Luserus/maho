using System.Collections.Generic;
using System.Text.Json;

namespace Miryo.Protocol;

/// <summary>Stable wire contract version shared with <c>maho-server</c> / <c>server-manager</c>.</summary>
public static class CompilerProtocol
{
    /// <summary>Current protocol schema version number.</summary>
    public const int Version = 1;
}

/// <summary>ANSI color output policy sent across the compiler wire protocol.</summary>
public enum CompilerDiagnosticColorMode : byte { Auto, Always, Never }
/// <summary>Path formatting mode applied to diagnostic source locations.</summary>
public enum CompilerDiagnosticPathStyle : byte { Relative, ProjectRelative, Full }
/// <summary>Diagnostic output format requested from the compiler driver.</summary>
public enum CompilerDiagnosticFormat : byte { Pretty, Short, Json }
/// <summary>Wire severity classification matching <c>DiagnosticSeverity</c>.</summary>
public enum CompilerDiagnosticSeverity : byte { Info, Warning, Error, Hint }
/// <summary>Label visual style attached to diagnostic source spans.</summary>
public enum CompilerDiagnosticLabelStyle : byte { Primary, Secondary, Context }

/// <summary>Kind of upstream module reference passed to the compiler or daemon.</summary>
public enum CompilerReferenceKind : byte
{
    CachedCompilation,
    ModuleInputs,
    ProtocolMetadata,
    NativeMetadata
}

/// <summary>Self-contained module compilation inputs supplied by Miryo to the server protocol.</summary>
public sealed record CompilerModuleInput(
    string CompilationKey,
    string ProjectName,
    string ModuleName,
    string RootDirectory,
    string[] SourcePaths,
    CompilerOptions Options,
    string[]? WatchPaths = null);

/// <summary>Reference edge pointing to an upstream compilation, module input, or metadata file.</summary>
public sealed record CompilerModuleReference(
    CompilerReferenceKind Kind,
    string IdentifierOrPath,
    string? Alias = null,
    bool Export = false,
    CompilerModuleInput? ModuleInput = null)
{
    /// <summary>Formats a CLI reference spec preserving optional <c>export:</c> and <c>Alias=</c> qualifiers.</summary>
    public string FormatSpec()
    {
        string body = string.IsNullOrWhiteSpace(Alias) ? IdentifierOrPath : $"{Alias}={IdentifierOrPath}";
        return Export ? $"export:{body}" : body;
    }
}

/// <summary>Serializable compiler configuration options sent from Miryo to <c>server-manager</c> / <c>maho-server</c>.</summary>
public sealed record CompilerOptions
{
    public CompilerDiagnosticColorMode ColorMode { get; init; } = CompilerDiagnosticColorMode.Auto;
    public CompilerDiagnosticPathStyle PathStyle { get; init; } = CompilerDiagnosticPathStyle.Relative;
    public CompilerDiagnosticFormat OutputFormat { get; init; } = CompilerDiagnosticFormat.Pretty;
    public bool WarningsAsErrors { get; init; }
    public string? EntryFile { get; init; }
    public bool ImplicitTopLevel { get; init; }
    public bool AllowManaged { get; init; } = true;
    public bool GlobalUnsafeEnabled { get; init; }
    public string? OutputType { get; init; }
    public string? Optimization { get; init; }
    public string? TargetOS { get; init; }
    public string? TargetArch { get; init; }
    public IReadOnlyList<string> Defines { get; init; } = [];
    public string? RootDirectory { get; init; }
    public string? ModuleVersion { get; init; }
    public IReadOnlyList<string> ReferencedProjects { get; init; } = [];
    public IReadOnlyList<CompilerModuleReference> ModuleReferences { get; init; } = [];
    public IReadOnlyDictionary<string, string> GlobalAliases { get; init; } = new Dictionary<string, string>();
    public string? ProjectFilePath { get; init; }
    public ulong MacroRecursionLimit { get; init; } = 128;
    public bool Profile { get; init; }
}

/// <summary>Wire DTO representing elapsed <see cref="System.TimeSpan"/> ticks and managed allocations for a single compiler stage or pass.</summary>
public sealed record CompilerStageTiming(string Name, long ElapsedTicks, string Category, long AllocatedBytes = 0);

/// <summary>Wire DTO aggregating I/O, syntax, semantic, sub-stage, codegen, GC allocation, and IPC timings.</summary>
public sealed record CompilerProfileReport(
    long FileIOTicks,
    long LexingTicks,
    long ParsingTicks,
    long SyntaxTicks,
    long SemanticTicks,
    long LoweringTicks,
    long CodeGenTicks,
    long ServerTotalTicks,
    long RefResolutionTicks,
    long IpcConnectTicks,
    long IpcRoundTripTicks,
    long ResultPipeTicks,
    bool CacheHit,
    CompilerStageTiming[] Stages,
    long AllocatedBytes = 0,
    int Gen0Collections = 0,
    int Gen1Collections = 0,
    int Gen2Collections = 0);

/// <summary>One-based line and column coordinates within a source file.</summary>
public readonly record struct CompilerTextLocation(int Line, int Column);
/// <summary>Absolute offset range paired with one-based start and end line/column locations.</summary>
public readonly record struct CompilerTextSpan(int Start, int Length, int End, CompilerTextLocation StartLocation, CompilerTextLocation EndLocation);
/// <summary>Annotated source span attached to a diagnostic.</summary>
public readonly record struct CompilerDiagnosticLabel(CompilerTextSpan Span, string? Message, CompilerDiagnosticLabelStyle Style, string? FilePath = null);
/// <summary>Informational note attached to a diagnostic.</summary>
public readonly record struct CompilerDiagnosticNote(string Message, string? FilePath = null, CompilerTextSpan? Span = null);
/// <summary>Actionable remediation help message attached to a diagnostic.</summary>
public readonly record struct CompilerDiagnosticHelp(string Message, string? FilePath = null, CompilerTextSpan? Span = null);
/// <summary>Single text replacement edit proposed as part of a diagnostic suggestion.</summary>
public readonly record struct CompilerTextEdit(CompilerTextSpan Span, string NewText, string? FilePath = null);
/// <summary>Grouped text edits describing a suggested fix for a diagnostic.</summary>
public sealed record CompilerDiagnosticSuggestion(string Description, IReadOnlyList<CompilerTextEdit> Edits);
/// <summary>Macro invocation traceback frame attached to diagnostics emitted during expansion.</summary>
public sealed record CompilerMacroTrace(string MacroName, CompilerTextSpan InvocationSpan, string? InvocationFilePath, CompilerTextSpan? DefinitionSpan = null, string? DefinitionFilePath = null, CompilerMacroTrace? Parent = null);

/// <summary>Serializable diagnostic DTO exchanged between Miryo, <c>maho-server</c>, and LSP clients.</summary>
public sealed record CompilerDiagnostic(
    string Code,
    string Message,
    CompilerDiagnosticSeverity Severity,
    CompilerTextSpan Span,
    string? SourcePath = null,
    IReadOnlyList<CompilerDiagnosticLabel>? Labels = null,
    IReadOnlyList<CompilerDiagnosticNote>? Notes = null,
    IReadOnlyList<CompilerDiagnosticHelp>? HelpMessages = null,
    IReadOnlyList<CompilerDiagnosticSuggestion>? Suggestions = null,
    CompilerMacroTrace? MacroTrace = null)
{
    public IReadOnlyList<CompilerDiagnosticLabel> Labels { get; init; } = Labels ?? [];
    public IReadOnlyList<CompilerDiagnosticNote> Notes { get; init; } = Notes ?? [];
    public IReadOnlyList<CompilerDiagnosticHelp> HelpMessages { get; init; } = HelpMessages ?? [];
    public IReadOnlyList<CompilerDiagnosticSuggestion> Suggestions { get; init; } = Suggestions ?? [];
}

/// <summary>Per-file analysis result payload carrying diagnostics and any fatal analysis error.</summary>
public sealed record CompilerServerFileResult(
    string SourcePath,
    IReadOnlyList<CompilerDiagnostic> Diagnostics,
    string? AnalysisError,
    bool IsInternalError);

/// <summary>Resolved project/workspace compilation context serialized by <c>miryo resolve-context</c>.</summary>
public sealed record CompilerProjectContext(
    string TargetVersion,
    string ProjectName,
    string ModuleName,
    string RootDirectory,
    string[] SourcePaths,
    CompilerOptions Options,
    IReadOnlyList<string>? WatchedDirectories = null,
    IReadOnlyList<string>? WatchPaths = null,
    IReadOnlyList<CompilerModuleReference>? ModuleReferences = null);

/// <summary>Tooling or LSP query envelope routed to a versioned compiler daemon.</summary>
public sealed record CompilerToolingRequest(
    int ProtocolVersion,
    string Method,
    string FilePath,
    int Line = 1,
    int Column = 1,
    string? ProjectName = null,
    string? ModuleName = null,
    string? RootDirectory = null,
    string[]? SourcePaths = null,
    CompilerOptions? Options = null,
    bool CheckOnly = true,
    IReadOnlyDictionary<string, string>? SourceOverrides = null,
    string[]? WatchPaths = null);

/// <summary>Response envelope returned for tooling or LSP queries.</summary>
public sealed record CompilerToolingResponse(
    bool Success,
    JsonElement? Result = null,
    CompilerServerFileResult[]? Files = null,
    string? Error = null);

/// <summary>Single isolated project job submitted to a persistent <c>mahoc --batch</c> process.</summary>
public sealed record MahocBatchJobRequest(int Id, string[] Args, string[] SourcePaths);

/// <summary>Summary payload returned per project by <c>mahoc</c> over the result pipe.</summary>
public sealed record MahocPipeAnalysisSummary(
    long ElapsedTicks,
    bool HasErrors,
    int ErrorCount,
    int WarningCount,
    string? PipelineError,
    string? CompilationKey,
    CompilerProfileReport? Profile = null,
    int InfoCount = 0);

/// <summary>Per-project response line streamed back by <c>mahoc --batch</c>.</summary>
public sealed record MahocBatchJobResponse(int Id, MahocPipeAnalysisSummary Summary, string Diagnostics, int ExitCode);
