using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Maho.Server;

/// <summary>Version of the stable client/server wire contract.</summary>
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

/// <summary> Self-contained module compilation inputs supplied by a build system without exposing project files. </summary>
public sealed record CompilerModuleInput(
    string CompilationKey,
    string ProjectName,
    string ModuleName,
    string RootDirectory,
    string[] SourcePaths,
    CompilerOptions Options,
    string[]? WatchPaths = null);

/// <summary> Reference edge passed to the compiler or daemon pointing to an upstream compilation, module input, or metadata table. </summary>
public sealed record CompilerModuleReference(
    CompilerReferenceKind Kind,
    string IdentifierOrPath,
    string? Alias = null,
    bool Export = false,
    CompilerModuleInput? ModuleInput = null)
{
    /// <summary> Formats a CLI reference spec preserving optional <c>export:</c> and <c>Alias=</c> qualifiers. </summary>
    public string FormatSpec()
    {
        string body = string.IsNullOrWhiteSpace(Alias) ? IdentifierOrPath : $"{Alias}={IdentifierOrPath}";
        return Export ? $"export:{body}" : body;
    }

    /// <summary> Parses a reference spec formatted as <c>[export:][Alias=]&lt;target&gt;</c>. </summary>
    public static void ParseSpec(string spec, out bool export, out string? alias, out string target)
    {
        string remaining = spec.Trim();
        export = false;
        if (remaining.StartsWith("export:", StringComparison.OrdinalIgnoreCase))
        {
            export = true;
            remaining = remaining["export:".Length..].Trim();
        }

        int eqIndex = remaining.IndexOf('=');
        if (eqIndex > 0)
        {
            string candidate = remaining[..eqIndex].Trim();
            if (candidate.Length > 0 && !candidate.Contains('/') && !candidate.Contains('\\'))
            {
                alias = candidate;
                target = remaining[(eqIndex + 1)..].Trim();
                return;
            }
        }

        alias = null;
        target = remaining;
    }
}

/// <summary>Serializable compiler configuration options sent to <c>maho-server</c>.</summary>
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

/// <summary>Client-side named-pipe timing measurements captured during one server exchange.</summary>
public readonly record struct CompilerIpcTimings(long ConnectTicks, long RoundTripTicks);

/// <summary>Wire DTO representing elapsed <see cref="TimeSpan"/> ticks and managed allocations for a single compiler stage or pass.</summary>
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

/// <summary>Diagnostics are wire DTOs so CLI and editor clients do not need to directly reference the compiler assembly.</summary>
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

/// <summary>Optional Eisho emission, stripping, accelerator, and debug settings forwarded to <c>maho-server</c>.</summary>
public sealed record CompilerEmitOptions(
    string? Preset = null,
    string? EmitMode = null,
    bool? EmbedMeta = null,
    bool? EmbedIl = null,
    bool? EmbedDebug = null,
    bool? SplitDebug = null,
    bool? SplitExtensions = null,
    bool? IncludeNamespaceIndex = null,
    bool? IncludeLinearizedBases = null,
    bool? IncludeTypeLayouts = null,
    bool? IncludeFieldLayouts = null,
    bool? IncludeVTables = null,
    bool? IncludeOwnershipSummaries = null,
    string? Monomorphs = null,
    string? OpenGenerics = null,
    string? Visibility = null,
    bool? IncludeParamNames = null,
    string? MangledNames = null,
    string? Attributes = null,
    bool? IncludeIntrinsics = null,
    string? ConstValues = null,
    string? DebugLevel = null,
    string? Compression = null,
    bool? Deterministic = null);

/// <summary>Compilation request sent from <c>mahoc</c> to a persistent <c>maho-server</c> daemon.</summary>
public sealed record CompilerServerRequest(
    int ProtocolVersion,
    string ProjectName,
    string ModuleName,
    string RootDirectory,
    string[] SourcePaths,
    CompilerOptions Options,
    bool CheckOnly,
    string[]? WatchPaths = null,
    string? EmitMetaPath = null,
    CompilerEmitOptions? EmitOptions = null,
    string? EmitIlPath = null,
    CompilerBackendOptions? BackendOptions = null);

/// <summary>Per-file analysis result payload carrying diagnostics and any fatal analysis error.</summary>
public sealed record CompilerServerFileResult(string SourcePath,
    IReadOnlyList<CompilerDiagnostic> Diagnostics, string? AnalysisError, bool IsInternalError);

/// <summary>Compilation response returned by <c>maho-server</c> with per-file diagnostics and optional profiling data.</summary>
public sealed record CompilerServerResponse(string ProjectName, CompilerServerFileResult[] Files, string? EntryFile,
    long ElapsedTicks, bool HasErrors, bool LaterStagesNotImplemented, string CompilerVersion, string CompilerFingerprint,
    string? CompilationKey = null, CompilerProfileReport? Profile = null);

/// <summary>Generic project/compilation input supplied by a higher-level orchestrator (such as Miryo) to the server router.</summary>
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

/// <summary>Tooling or LSP query routed to a versioned compiler daemon, optionally carrying unsaved buffer overrides.</summary>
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
    string[]? WatchPaths = null,
    string? ParameterTypeVerbosity = null,
    string? ReturnTypeVerbosity = null);

/// <summary>Response envelope for tooling queries, carrying optional updated file diagnostics.</summary>
public sealed record CompilerToolingResponse(
    bool Success,
    JsonElement? Result = null,
    CompilerServerFileResult[]? Files = null,
    string? Error = null);

/// <summary>Control message carried over a compiler daemon pipe.</summary>
public sealed record CompilerServerControlRequest(int ProtocolVersion, string Method);
/// <summary>Response returned for a daemon control request such as ping or shutdown.</summary>
public sealed record CompilerServerControlResponse(bool Success, string? Message = null);

/// <summary>Watch subscription or update message sent by a client to register arbitrary watched files/directories on the daemon.</summary>
public sealed record CompilerWatchRequest(
    int ProtocolVersion,
    string Method,
    string[]? WatchPaths = null);

/// <summary>Server-pushed change notification emitted over a <c>watch/subscribe</c> daemon stream.</summary>
public sealed record CompilerWatchEvent(
    string Method,
    string ChangedPath,
    long Generation);

/// <summary>
/// Tracks live daemon endpoints for the current user.
/// </summary>
public sealed record CompilerServerRegistration(
    string PipeName,
    string CompilerVersion,
    string CompilerFingerprint,
    long BinaryWriteTimeTicks = 0,
    string? BinaryPath = null,
    int ProcessId = 0);

/// <summary>Manages per-user temporary registration files for live compiler daemon endpoints.</summary>
public static class CompilerServerRegistry
{
    private static string DirectoryPath
    {
        get
        {
            string userHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(Environment.UserName))).ToLowerInvariant()[..16];
            return Path.Combine(Path.GetTempPath(), "maho", "compiler-servers", userHash);
        }
    }

    /// <summary>Returns the per-pipe OS lock file path used to enforce a single live daemon instance per pipe.</summary>
    public static string GetLockFilePath(string pipeName)
    {
        Directory.CreateDirectory(DirectoryPath);
        return Path.Combine(DirectoryPath, $"{pipeName}.lock");
    }

    /// <summary>Persists a daemon registration entry under the current user's temporary registry directory.</summary>
    public static void Register(CompilerServerRegistration registration)
    {
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(Path.Combine(DirectoryPath, registration.PipeName + ".json"), JsonSerializer.Serialize(registration, MahoServerJsonContext.Default.CompilerServerRegistration));
    }

    /// <summary>Returns whether a registration file currently exists for <paramref name="pipeName"/>.</summary>
    public static bool IsRegistered(string pipeName) =>
        File.Exists(Path.Combine(DirectoryPath, pipeName + ".json"));

    /// <summary>Removes the daemon registration file for <paramref name="pipeName"/> if it exists.</summary>
    public static void Unregister(string pipeName)
    {
        string path = Path.Combine(DirectoryPath, pipeName + ".json");

        if (File.Exists(path))
            File.Delete(path);
    }

    /// <summary>Removes the daemon registration file for <paramref name="pipeName"/> only if it belongs to <paramref name="processId"/>.</summary>
    public static void UnregisterIfOwned(string pipeName, int processId)
    {
        string path = Path.Combine(DirectoryPath, pipeName + ".json");
        if (!File.Exists(path))
            return;

        try
        {
            var reg = JsonSerializer.Deserialize(File.ReadAllText(path), MahoServerJsonContext.Default.CompilerServerRegistration);
            if (reg is null || reg.ProcessId == processId || reg.ProcessId <= 0)
                File.Delete(path);
        }
        catch (IOException) { }
        catch (JsonException) { try { File.Delete(path); } catch { } }
    }

    /// <summary>Reads the registration for <paramref name="pipeName"/> if present and valid.</summary>
    public static CompilerServerRegistration? TryGetRegistration(string pipeName)
    {
        string path = Path.Combine(DirectoryPath, pipeName + ".json");
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), MahoServerJsonContext.Default.CompilerServerRegistration);
        }
        catch (IOException) { return null; }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads all valid daemon registrations for the current user, deleting any corrupted JSON entries.</summary>
    public static IReadOnlyList<CompilerServerRegistration> GetRegistrations()
    {
        if (!Directory.Exists(DirectoryPath))
            return [];

        var registrations = new List<CompilerServerRegistration>();

        foreach (string path in Directory.GetFiles(DirectoryPath, "*.json", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var registration = JsonSerializer.Deserialize(File.ReadAllText(path), MahoServerJsonContext.Default.CompilerServerRegistration);

                if (registration is not null && !string.IsNullOrWhiteSpace(registration.PipeName))
                    registrations.Add(registration);
            }
            catch (JsonException)
            {
                File.Delete(path);
            }
        }
        return registrations;
    }
}

/// <summary>Identity of the compiler package hosting a server daemon.</summary>
public sealed record CompilerIdentity(string Version, string Fingerprint)
{
    /// <summary>Creates a <see cref="CompilerIdentity"/> from a version string using its normalized major.minor form and SHA-256 fingerprint.</summary>
    public static CompilerIdentity ForVersion(string version)
    {
        string norm = CompilerServerEndpoint.NormalizeVersion(version);
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(norm))).ToLowerInvariant()[..16];

        return new CompilerIdentity(norm, hash);
    }
}

/// <summary>Builds user- and compiler-specific daemon endpoints.</summary>
public static class CompilerServerEndpoint
{
    /// <summary>Normalizes a version string (with optional <c>v</c> prefix) to <c>major.minor</c> form.</summary>
    public static string NormalizeVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return "0.3";

        version = version.Trim();

        if (version.StartsWith("v", StringComparison.OrdinalIgnoreCase)) version = version[1..].Trim();

        if (Version.TryParse(version, out var parsed))
        {
            return $"{parsed.Major}.{Math.Max(0, parsed.Minor)}";
        }

        int firstDot = version.IndexOf('.');

        if (firstDot > 0)
        {
            int secondDot = version.IndexOf('.', firstDot + 1);
            if (secondDot > 0) return version[..secondDot];
            return version;
        }

        return $"{version}.0";
    }

    /// <summary>Creates a deterministic, user- and version-scoped named pipe identifier.</summary>
    public static string CreatePipeName(string version)
    {
        string norm = NormalizeVersion(version);
        string user = Environment.UserName;
        string identity = $"{CompilerProtocol.Version}|{user}|{norm}";
        string suffix = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()[..16];

        return $"maho-server-{norm}-{suffix}";
    }

    /// <summary>Creates a deterministic named pipe identifier for <paramref name="compiler"/>.</summary>
    public static string CreatePipeName(CompilerIdentity compiler) => CreatePipeName(compiler.Version);
}
