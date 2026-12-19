using System.Collections.Generic;
using System.Text.Json;

namespace Miryo.Protocol;

/// <summary>Stable wire contract version shared with <c>maho-server</c> / <c>server-manager</c>.</summary>
public static class CompilerProtocol
{
    public const int Version = 1;
}

public enum CompilerDiagnosticColorMode : byte { Auto, Always, Never }
public enum CompilerDiagnosticPathStyle : byte { Relative, ProjectRelative, Full }
public enum CompilerDiagnosticFormat : byte { Pretty, Short, Json }
public enum CompilerDiagnosticSeverity : byte { Info, Warning, Error, Hint }
public enum CompilerDiagnosticLabelStyle : byte { Primary, Secondary, Context }

public enum CompilerReferenceKind : byte
{
    CachedCompilation,
    ModuleInputs,
    ProtocolMetadata,
    NativeMetadata
}

public sealed record CompilerModuleInput(
    string CompilationKey,
    string ProjectName,
    string ModuleName,
    string RootDirectory,
    string[] SourcePaths,
    CompilerOptions Options,
    string[]? WatchPaths = null);

public sealed record CompilerModuleReference(
    CompilerReferenceKind Kind,
    string IdentifierOrPath,
    string? Alias = null,
    bool Export = false,
    CompilerModuleInput? ModuleInput = null)
{
    public string FormatSpec()
    {
        string body = string.IsNullOrWhiteSpace(Alias) ? IdentifierOrPath : $"{Alias}={IdentifierOrPath}";
        return Export ? $"export:{body}" : body;
    }
}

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
    public IReadOnlyList<string> ReferencedProjects { get; init; } = [];
    public IReadOnlyList<CompilerModuleReference> ModuleReferences { get; init; } = [];
    public IReadOnlyDictionary<string, string> GlobalAliases { get; init; } = new Dictionary<string, string>();
    public string? ProjectFilePath { get; init; }
    public ulong MacroRecursionLimit { get; init; } = 128;
    public bool Profile { get; init; }
}

public sealed record CompilerStageTiming(string Name, long ElapsedTicks, string Category);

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
    CompilerStageTiming[] Stages);

public readonly record struct CompilerTextLocation(int Line, int Column);
public readonly record struct CompilerTextSpan(int Start, int Length, int End, CompilerTextLocation StartLocation, CompilerTextLocation EndLocation);
public readonly record struct CompilerDiagnosticLabel(CompilerTextSpan Span, string? Message, CompilerDiagnosticLabelStyle Style, string? FilePath = null);
public readonly record struct CompilerDiagnosticNote(string Message, string? FilePath = null, CompilerTextSpan? Span = null);
public readonly record struct CompilerDiagnosticHelp(string Message, string? FilePath = null, CompilerTextSpan? Span = null);
public readonly record struct CompilerTextEdit(CompilerTextSpan Span, string NewText, string? FilePath = null);
public sealed record CompilerDiagnosticSuggestion(string Description, IReadOnlyList<CompilerTextEdit> Edits);
public sealed record CompilerMacroTrace(string MacroName, CompilerTextSpan InvocationSpan, string? InvocationFilePath, CompilerTextSpan? DefinitionSpan = null, string? DefinitionFilePath = null, CompilerMacroTrace? Parent = null);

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

public sealed record CompilerServerFileResult(
    string SourcePath,
    IReadOnlyList<CompilerDiagnostic> Diagnostics,
    string? AnalysisError,
    bool IsInternalError);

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

public sealed record CompilerToolingResponse(
    bool Success,
    JsonElement? Result = null,
    CompilerServerFileResult[]? Files = null,
    string? Error = null);
