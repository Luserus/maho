using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.IO.Pipes;
using Maho.Server;
using DiagnosticColorMode = Maho.Server.CompilerDiagnosticColorMode;
using DiagnosticFormat = Maho.Server.CompilerDiagnosticFormat;
using DiagnosticInfo = Maho.Server.CompilerDiagnostic;
using DiagnosticPathStyle = Maho.Server.CompilerDiagnosticPathStyle;
using DiagnosticSeverity = Maho.Server.CompilerDiagnosticSeverity;

namespace Maho;

/// <summary> Owns the terminal-facing compiler workflow and explicit debug/diagnostics routing. </summary>
public static partial class CommandLine
{
    public static string VersionString
    {
        get
        {
            var informational = typeof(CommandLine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(informational))
            {
                int plusIndex = informational.IndexOf('+');
                return plusIndex >= 0 ? informational[..plusIndex] : informational;
            }
            var ver = typeof(CommandLine).Assembly.GetName().Version ?? new Version(0, 2, 0);
            return ver.ToString(3);
        }
    }

    public static string ToolchainVersion
    {
        get
        {
            var ver = VersionString;
            int firstDot = ver.IndexOf('.');
            if (firstDot > 0)
            {
                int secondDot = ver.IndexOf('.', firstDot + 1);
                if (secondDot > 0)
                    return ver[..secondDot];
                return ver;
            }
            return ver;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private enum DiagnosticsFormat : byte
    {
        Pretty,
        Text,
        Json
    }

    private readonly record struct CliOptions(
        bool DiagnosticsRequested,
        DiagnosticsFormat DiagnosticsFormat,
        string? DiagnosticsDestination,
        DiagnosticColorMode ColorMode,
        DiagnosticPathStyle PathStyle,
        bool WarningsAsErrors,
        bool ShowHelp,
        bool ShowVersion,
        bool ShutdownServers,
        string? OutputDestination,
        IReadOnlyList<string> SourceInputs,
        string? Pattern,
        string? EntryFile,
        bool? ImplicitTopLevel = null,
        bool? AllowManaged = null,
        bool EmitIl = false,
        bool CheckOnly = false,
        bool NoRecurse = false,
        IReadOnlyDictionary<string, string>? GlobalAliases = null,
        IReadOnlyList<string>? ReferencedProjects = null,
        string? ResultPipeName = null,
        string? ProjectName = null,
        string? ModuleName = null,
        string? ProjectDirectory = null,
        bool SourcePathsStdin = false,
        string? ServerPath = null,
        string? CompilerPackagePath = null,
        IReadOnlyList<string>? WatchPaths = null,
        bool GlobalUnsafeEnabled = false,
        string? OutputType = null,
        string? Optimization = null,
        string? TargetOS = null,
        string? TargetArch = null,
        IReadOnlyList<string>? Defines = null,
        IReadOnlyList<CompilerModuleReference>? ModuleReferences = null,
        bool Profile = false,
        string? EmitMetaPath = null,
        CompilerEmitOptions? EmitOptions = null,
        string? EmitIlPath = null,
        string? EmitBundlePath = null);

    // Terminal views contain protocol data only, so mahoc does not load a
    // particular compiler assembly merely to render its response.
    private sealed record CompilerBatchFileResult(string SourcePath, IReadOnlyList<DiagnosticInfo> Diagnostics, string? AnalysisError, bool IsInternalError);

    private sealed class CompilerProjectAnalysisResult(string projectName, CompilerBatchFileResult[] files, string? entryFile, long elapsedTicks, bool hasErrors, string? compilationKey = null, CompilerProfileReport? profile = null)
    {
        public string ProjectName { get; } = projectName;
        public CompilerBatchFileResult[] Files { get; } = files;
        public string? EntryFile { get; } = entryFile;
        public TimeSpan Elapsed { get; } = TimeSpan.FromTicks(elapsedTicks);
        public bool HasErrors { get; } = hasErrors;
        public string? CompilationKey { get; } = compilationKey;
        public CompilerProfileReport? Profile { get; } = profile;
    }

    private const string AnsiReset = "\u001b[0m";
    private const string AnsiRed = "\u001b[31;1m";

    /// <summary>Wraps <paramref name="text"/> in ANSI bold red when <paramref name="useColors"/> is enabled.</summary>
    private static string FormatError(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;

    /// <summary>Scans <paramref name="args"/> for a <c>--color</c> flag so argument parse errors can use the requested color mode.</summary>
    private static string? ExtractColorMode(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--color" && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                return args[i + 1].ToLowerInvariant();
            if (args[i] == "--color")
                return "always";
            if (args[i].StartsWith("--color=", StringComparison.OrdinalIgnoreCase))
                return args[i][(args[i].IndexOf('=') + 1)..].ToLowerInvariant();
        }
        return null;
    }

    /// <summary>Determines whether ANSI color output should be enabled for the given color-mode string and environment.</summary>
    private static bool ShouldUseColors(string? colorMode) => colorMode switch
    {
        "never" or "false" or "off" => false,
        "always" or "true" or "on" => true,
        "auto" => (!Console.IsOutputRedirected || !Console.IsErrorRedirected) &&
                  Environment.GetEnvironmentVariable("NO_COLOR") == null,
        _ => Environment.GetEnvironmentVariable("NO_COLOR") == null
    };

    /// <summary> Executes the compiler driver and returns a process exit code. </summary>
    public static int Run(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // Ignore if console output encoding cannot be changed
        }

        if (args.Length == 0)
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (!TryParseArguments(args, out CliOptions options, out string? argumentError))
        {
            bool useColors = ShouldUseColors(ExtractColorMode(args));
            Console.Error.WriteLine($"{FormatError("error", useColors)}: {argumentError}");
            Console.Error.WriteLine();
            PrintUsage(Console.Error);
            return 1;
        }

        if (options.ShowHelp)
        {
            PrintUsage(Console.Out);
            return 0;
        }

        if (options.ShowVersion)
        {
            PrintVersion(Console.Out);
            return 0;
        }

        if (options.ShutdownServers)
        {
            int stopped = CompilerServerClient.ShutdownAllServers();
            Console.Out.WriteLine($"stopped {stopped} compiler server{(stopped == 1 ? string.Empty : "s")}.");
            return 0;
        }

        string primaryInput = options.SourceInputs.Count > 0 ? options.SourceInputs[0] : Directory.GetCurrentDirectory();
        CompilerProjectAnalysisResult analysis;
        string? pipelineError;

        try
        {
            analysis = Compile(options);
        }

        catch (Exception ex) when (IsUserFacingError(ex))
        {
            bool useColors = TerminalDiagnosticRenderer.ShouldEnableColors(options.ColorMode);
            Console.Error.WriteLine($"{FormatError("error", useColors)}: Failed to compile '{primaryInput}': {FormatPathOrIoError(ex, primaryInput, "compile the input")}");
            return 1;
        }

        // Only the build protocol reaches the later-stage boundary. A direct
        // mahoc invocation reports the analysis compilation it actually ran.
        bool hasEishoEmit = options.EmitMetaPath is not null || options.EmitIlPath is not null || options.EmitBundlePath is not null;
        pipelineError = (options.ResultPipeName is not null || options.EmitIl) && !hasEishoEmit && !options.CheckOnly && !analysis.HasErrors
            ? "The lowering and code-generation pipeline has not been implemented."
            : null;

        if (options.ResultPipeName is not null)
        {
            try
            {
                WriteResultPipe(options.ResultPipeName, analysis, pipelineError);
            }
            catch (Exception ex)
            {
                bool useColors = TerminalDiagnosticRenderer.ShouldEnableColors(options.ColorMode);
                Console.Error.WriteLine($"{FormatError("error", useColors)}: Failed to write compiler result pipe: {ex.Message}");
                return 1;
            }
        }

        bool writeFailed = false;

        // Miryo receives pipeline state through its result pipe and owns the final build-stage
        // message. Source diagnostics remain on stderr in both direct and build invocations.
        string? renderedPipelineError = options.ResultPipeName is null ? pipelineError : null;
        bool includeSummary = options.ResultPipeName is null;
        string diagnosticsOutput = options.DiagnosticsFormat switch
        {
            DiagnosticsFormat.Json => BuildDiagnosticsJsonOutput(primaryInput, analysis, renderedPipelineError),
            DiagnosticsFormat.Text => BuildDiagnosticsTextOutput(primaryInput, analysis, renderedPipelineError, options.PathStyle, options.WarningsAsErrors, includeSummary),
            _ => BuildDiagnosticsPrettyOutput(primaryInput, analysis, renderedPipelineError, options.ColorMode, options.PathStyle, options.WarningsAsErrors, includeSummary)
        };

        if (options.DiagnosticsRequested || !string.IsNullOrEmpty(diagnosticsOutput))
            writeFailed |= !WriteOutput(options.DiagnosticsDestination, diagnosticsOutput, Console.Error, "diagnostics");

        if (options.Profile && options.ResultPipeName is null && analysis.Profile is not null)
            Console.Error.Write(RenderProfileReport(analysis.ProjectName, analysis.Profile));

        bool hasErrors = analysis.HasErrors ||
            (options.WarningsAsErrors && analysis.Files.Any(f => f.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Warning)));

        bool failed = hasErrors || pipelineError is not null || writeFailed;
        return failed ? 1 : 0;
    }

    /// <summary>
    /// Expands file and directory inputs into a sorted list of source file paths and determines the root directory.
    /// </summary>
    /// <param name="inputs">Input file or directory paths; defaults to the current directory if empty.</param>
    /// <param name="pattern">Glob search pattern applied to directory inputs.</param>
    /// <param name="noRecurse">Whether directory searches should stay in the top-level directory.</param>
    /// <returns>The sorted unique source file paths and the resolved root directory.</returns>
    private static (List<string> Files, string RootPath) ResolveFiles(IReadOnlyList<string> inputs, string pattern, bool noRecurse)
    {
        var inputList = inputs.Count == 0 ? ["."] : inputs;
        var files = new HashSet<string>(StringComparer.Ordinal);
        string? rootDir = null;
        var searchOption = noRecurse ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories;

        foreach (string input in inputList)
        {
            if (Directory.Exists(input))
            {
                string fullDir = Path.GetFullPath(input);
                rootDir ??= fullDir;
                string[] matching = Directory.GetFiles(fullDir, pattern, searchOption);
                if (matching.Length == 0)
                    throw new FileNotFoundException($"No source files found in directory: {input}");

                foreach (string m in matching)
                    files.Add(Path.GetFullPath(m));
            }
            else if (File.Exists(input))
            {
                string fullFile = Path.GetFullPath(input);
                rootDir ??= Path.GetDirectoryName(fullFile);
                files.Add(fullFile);
            }
            else
            {
                throw new FileNotFoundException($"Input path not found: {input}", input);
            }
        }

        if (files.Count == 0)
            throw new FileNotFoundException("No source files found to compile.");

        var sortedFiles = files.ToList();
        sortedFiles.Sort(StringComparer.Ordinal);
        return (sortedFiles, rootDir ?? Directory.GetCurrentDirectory());
    }

    /// <summary>
    /// Resolves inputs and options from <paramref name="cliOptions"/> and submits a compilation request to the compiler server daemon.
    /// </summary>
    /// <param name="cliOptions">Parsed command-line options.</param>
    /// <returns>The project analysis result returned by the compiler server.</returns>
    private static CompilerProjectAnalysisResult Compile(CliOptions cliOptions)
    {
        var inputs = cliOptions.SourcePathsStdin
            ? Console.In.ReadToEnd().Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [.. cliOptions.SourceInputs];
        var (files, rootPath) = ResolveFiles(inputs, cliOptions.Pattern ?? "*.mh", cliOptions.NoRecurse);

        string? resolvedEntry = null;
        if (cliOptions.EntryFile is not null)
        {
            resolvedEntry = Path.IsPathRooted(cliOptions.EntryFile)
                ? Path.GetFullPath(cliOptions.EntryFile)
                : Path.GetFullPath(Path.Combine(rootPath, cliOptions.EntryFile));

            if (!File.Exists(resolvedEntry))
                throw new FileNotFoundException($"Configured EntryFile not found: {resolvedEntry}", resolvedEntry);
        }

        var compOptions = new CompilerOptions
        {
            ColorMode = cliOptions.ColorMode,
            PathStyle = cliOptions.PathStyle,
            WarningsAsErrors = cliOptions.WarningsAsErrors,
            OutputFormat = cliOptions.DiagnosticsFormat switch
            {
                DiagnosticsFormat.Json => DiagnosticFormat.Json,
                DiagnosticsFormat.Text => DiagnosticFormat.Short,
                _ => DiagnosticFormat.Pretty
            },
            ImplicitTopLevel = cliOptions.ImplicitTopLevel ?? true,
            AllowManaged = cliOptions.AllowManaged ?? true,
            GlobalUnsafeEnabled = cliOptions.GlobalUnsafeEnabled,
            OutputType = cliOptions.OutputType,
            Optimization = cliOptions.Optimization,
            TargetOS = cliOptions.TargetOS,
            TargetArch = cliOptions.TargetArch,
            Defines = cliOptions.Defines ?? [],
            EntryFile = resolvedEntry,
            RootDirectory = rootPath,
            ReferencedProjects = cliOptions.ReferencedProjects ?? [],
            ModuleReferences = cliOptions.ModuleReferences ?? [],
            GlobalAliases = cliOptions.GlobalAliases ?? new Dictionary<string, string>(),
            Profile = cliOptions.Profile
        };

        string projectDirectory = cliOptions.ProjectDirectory ?? rootPath;
        string projectName = cliOptions.ProjectName ?? Path.GetFileName(projectDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string moduleName = !string.IsNullOrWhiteSpace(cliOptions.ModuleName)
            ? NormalizeModuleIdentifier(cliOptions.ModuleName)
            : NormalizeModuleIdentifier(projectName);
        var requestWatchPaths = new HashSet<string>(StringComparer.Ordinal);
        if (cliOptions.WatchPaths is { Count: > 0 })
        {
            foreach (string w in cliOptions.WatchPaths)
            {
                if (!string.IsNullOrWhiteSpace(w))
                    requestWatchPaths.Add(Path.GetFullPath(w));
            }
        }
        if (!string.IsNullOrWhiteSpace(cliOptions.ProjectDirectory))
            requestWatchPaths.Add(Path.GetFullPath(cliOptions.ProjectDirectory));

        var request = new CompilerServerRequest(
            CompilerProtocol.Version,
            projectName,
            moduleName,
            projectDirectory,
            [.. files],
            compOptions,
            cliOptions.CheckOnly,
            requestWatchPaths.Count > 0 ? [.. requestWatchPaths] : null,
            string.IsNullOrWhiteSpace(cliOptions.EmitMetaPath) ? null : Path.GetFullPath(cliOptions.EmitMetaPath),
            cliOptions.EmitOptions,
            string.IsNullOrWhiteSpace(cliOptions.EmitIlPath) ? null : Path.GetFullPath(cliOptions.EmitIlPath),
            string.IsNullOrWhiteSpace(cliOptions.EmitBundlePath) ? null : Path.GetFullPath(cliOptions.EmitBundlePath));
        CompilerServerResponse response = CompilerServerClient.Compile(ToolchainVersion, request, out CompilerIpcTimings ipcTimings);

        CompilerProfileReport? profile = response.Profile is null
            ? null
            : response.Profile with
            {
                IpcConnectTicks = ipcTimings.ConnectTicks,
                IpcRoundTripTicks = ipcTimings.RoundTripTicks
            };

        var batch = response.Files.Select(file => new CompilerBatchFileResult(
            file.SourcePath,
            file.Diagnostics,
            file.AnalysisError,
            file.IsInternalError)).ToArray();
        return new CompilerProjectAnalysisResult(response.ProjectName, batch, response.EntryFile, response.ElapsedTicks, response.HasErrors, response.CompilationKey, profile);
    }

    /// <summary>Converts an arbitrary project or module name into a valid PascalCase Maho identifier.</summary>
    private static string NormalizeModuleIdentifier(string? rawName, string fallback = "App")
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

        var sb = new StringBuilder(rawName.Length);
        bool capitalizeNext = true;
        foreach (char c in rawName)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(capitalizeNext ? char.ToUpperInvariant(c) : c);
                capitalizeNext = false;
            }
            else
            {
                capitalizeNext = true;
            }
        }
        if (sb.Length == 0)
            return fallback;
        if (char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }

    private sealed record PipeAnalysisSummary(
        long ElapsedTicks,
        bool HasErrors,
        int ErrorCount,
        int WarningCount,
        string? PipelineError,
        string? CompilationKey,
        CompilerProfileReport? Profile = null,
        int InfoCount = 0);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(PipeAnalysisSummary))]
    [JsonSerializable(typeof(CompilerProfileReport))]
    [JsonSerializable(typeof(CompilerStageTiming))]
    [JsonSerializable(typeof(CompilerStageTiming[]))]
    private partial class PipeSummaryJsonContext : JsonSerializerContext { }

    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(IReadOnlyList<DiagnosticInfo>))]
    private partial class DiagnosticsOutputJsonContext : JsonSerializerContext { }

    /// <summary>
    /// Writes a JSON summary of compilation timing, diagnostic counts, and pipeline status to the named result pipe.
    /// </summary>
    /// <param name="pipeName">Named pipe created by the build orchestrator.</param>
    /// <param name="analysis">Completed compilation analysis result.</param>
    /// <param name="pipelineError">Optional post-analysis pipeline error message.</param>
    private static void WriteResultPipe(string pipeName, CompilerProjectAnalysisResult analysis, string? pipelineError)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
        pipe.Connect(5000);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };

        int errorCount = 0;
        int warningCount = 0;
        int infoCount = 0;

        foreach (CompilerBatchFileResult file in analysis.Files)
        {
            foreach (DiagnosticInfo diagnostic in file.Diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                    errorCount++;
                else if (diagnostic.Severity == DiagnosticSeverity.Warning)
                    warningCount++;
                else if (diagnostic.Severity == DiagnosticSeverity.Info)
                    infoCount++;
            }

            if (file.AnalysisError is not null)
                errorCount++;
        }

        if (pipelineError is not null)
            errorCount++;

        writer.WriteLine(JsonSerializer.Serialize(
            new PipeAnalysisSummary(
                analysis.Elapsed.Ticks,
                analysis.HasErrors,
                errorCount,
                warningCount,
                pipelineError,
                analysis.CompilationKey,
                analysis.Profile,
                infoCount),
            PipeSummaryJsonContext.Default.PipeAnalysisSummary));
    }

    private static string FormatDuration(long timeSpanTicks)
    {
        TimeSpan elapsed = TimeSpan.FromTicks(timeSpanTicks);
        if (elapsed.TotalSeconds >= 1)
            return $"{elapsed.TotalSeconds:0.##} s";
        if (elapsed.TotalMilliseconds >= 1)
            return $"{elapsed.TotalMilliseconds:0.##} ms";
        if (elapsed.TotalMicroseconds >= 1)
            return $"{elapsed.TotalMicroseconds:0.##} µs";
        return $"{elapsed.Ticks * 100:n0} ns";
    }

    private static string RenderProfileReport(string projectName, CompilerProfileReport profile)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"timings for '{projectName}'{(profile.CacheHit ? " (cache hit)" : string.Empty)}:");

        var headerRows = new List<(string Label, string Value, string? Note)>();
        if (!profile.CacheHit)
        {
            headerRows.Add(("io (sum)", FormatDuration(profile.FileIOTicks), null));
            headerRows.Add(("lex (sum)", FormatDuration(profile.LexingTicks), null));
            headerRows.Add(("parse (sum)", FormatDuration(profile.ParsingTicks), null));
            headerRows.Add(("syntax (wall)", FormatDuration(profile.SyntaxTicks), null));
            headerRows.Add(("semantic", FormatDuration(profile.SemanticTicks), null));
            if (profile.LoweringTicks > 0 || profile.CodeGenTicks > 0)
            {
                headerRows.Add(("lowering", FormatDuration(profile.LoweringTicks), null));
                headerRows.Add(("codegen", FormatDuration(profile.CodeGenTicks), null));
            }
        }
        headerRows.Add(("server total", FormatDuration(profile.ServerTotalTicks), $"refs: {FormatDuration(profile.RefResolutionTicks)}"));
        headerRows.Add(("ipc round-trip", FormatDuration(profile.IpcRoundTripTicks), $"connect: {FormatDuration(profile.IpcConnectTicks)}"));

        var groups = new List<(string Label, CompilerStageTiming[] Stages)>();
        if (!profile.CacheHit && profile.Stages.Length > 0)
        {
            AddStageGroup(groups, "macro / passes", profile.Stages, "macro", "semantic");
            AddStageGroup(groups, "decl checks", profile.Stages, "decl");
            AddStageGroup(groups, "ownership", profile.Stages, "ownership");
            AddStageGroup(groups, "codegen", profile.Stages, "codegen");
        }

        int labelWidth = headerRows.Max(r => r.Label.Length);
        foreach (var (_, stages) in groups)
            labelWidth = Math.Max(labelWidth, stages.Max(s => s.Name.Length) + 2);

        foreach (var (label, value, note) in headerRows)
        {
            string suffix = note is not null ? $"  ({note})" : string.Empty;
            sb.AppendLine($"  {label.PadRight(labelWidth)} : {value,10}{suffix}");
        }

        foreach (var (groupLabel, stages) in groups)
        {
            sb.AppendLine($"  [{groupLabel}]");
            foreach (var stage in stages)
                sb.AppendLine($"    {stage.Name.PadRight(labelWidth - 2)} : {FormatDuration(stage.ElapsedTicks),10}");
        }

        return sb.ToString();
    }

    private static void AddStageGroup(List<(string Label, CompilerStageTiming[] Stages)> groups, string label, CompilerStageTiming[] stages, params string[] categories)
    {
        var matched = stages
            .Where(s => s.ElapsedTicks > 0 && categories.Contains(s.Category, StringComparer.Ordinal))
            .OrderByDescending(s => s.ElapsedTicks)
            .ToArray();
        if (matched.Length > 0)
            groups.Add((label, matched));
    }

    /// <summary>Determines the base directory used when rendering project-relative diagnostic paths.</summary>
    private static string GetDisplayRoot(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            return Directory.GetCurrentDirectory();

        try
        {
            string ext = Path.GetExtension(inputPath);
            if (string.Equals(ext, ".mrpr", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".mhpr", StringComparison.OrdinalIgnoreCase))
                return Path.GetDirectoryName(Path.GetFullPath(inputPath)) ?? Directory.GetCurrentDirectory();

            if (Directory.Exists(inputPath))
                return Path.GetFullPath(inputPath);

            return Path.GetDirectoryName(Path.GetFullPath(inputPath)) ?? Directory.GetCurrentDirectory();
        }
        catch
        {
            return Directory.GetCurrentDirectory();
        }
    }

    /// <summary>Formats all compilation diagnostics, analysis errors, and optional summary into plain line-oriented text.</summary>
    private static string BuildDiagnosticsTextOutput(
        string inputPath,
        CompilerProjectAnalysisResult analysis,
        string? pipelineError,
        DiagnosticPathStyle pathStyle = DiagnosticPathStyle.Relative,
        bool warningsAsErrors = false,
        bool includeSummary = true)
    {
        StringBuilder output = new();
        string displayRoot = pathStyle switch
        {
            DiagnosticPathStyle.ProjectRelative => GetDisplayRoot(inputPath),
            _ => Directory.GetCurrentDirectory()
        };

        int errorCount = 0;
        int warningCount = 0;

        foreach (CompilerBatchFileResult file in analysis.Files)
        {
            string displayPath = pathStyle switch
            {
                DiagnosticPathStyle.Full => Path.GetFullPath(file.SourcePath),
                _ => Path.GetRelativePath(displayRoot, file.SourcePath)
            };

            foreach (DiagnosticInfo diagnostic in file.Diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Hint)
                    continue;

                if (diagnostic.Severity == DiagnosticSeverity.Error || (warningsAsErrors && diagnostic.Severity == DiagnosticSeverity.Warning))
                    errorCount++;
                else if (diagnostic.Severity == DiagnosticSeverity.Warning)
                    warningCount++;

                output.Append(displayPath);
                output.Append('(');
                output.Append(diagnostic.Span.StartLocation.Line);
                output.Append(',');
                output.Append(diagnostic.Span.StartLocation.Column);
                output.Append("): ");
                output.Append(diagnostic.Severity.ToString().ToLowerInvariant());
                output.Append(' ');
                output.Append(diagnostic.Code);
                output.Append(": ");
                output.AppendLine(diagnostic.Message);
            }

            if (file.AnalysisError is string analysisError)
            {
                errorCount++;
                output.Append(displayPath);
                output.Append(": error MH9001: ");
                output.AppendLine(analysisError);
            }
        }

        if (pipelineError is not null)
        {
            errorCount++;
            output.AppendLine($"error MH9000: {pipelineError}");
        }

        if (includeSummary && errorCount > 0)
        {
            output.AppendLine($"compilation failed due to {errorCount} {(errorCount == 1 ? "error" : "errors")}");
        }

        return output.ToString();
    }

    /// <summary>Formats all compilation diagnostics, analysis errors, and optional summary using <see cref="TerminalDiagnosticRenderer"/>.</summary>
    private static string BuildDiagnosticsPrettyOutput(
        string inputPath,
        CompilerProjectAnalysisResult analysis,
        string? pipelineError,
        DiagnosticColorMode colorMode,
        DiagnosticPathStyle pathStyle,
        bool warningsAsErrors = false,
        bool includeSummary = true)
    {
        string projectRoot = GetDisplayRoot(inputPath);
        var renderer = new TerminalDiagnosticRenderer(
            colorMode,
            pathStyle,
            rootDirectory: Directory.GetCurrentDirectory(),
            projectDirectory: projectRoot);
        var sb = new StringBuilder();

        int errorCount = 0;
        int warningCount = 0;

        foreach (CompilerBatchFileResult file in analysis.Files)
        {
            foreach (DiagnosticInfo diagnostic in file.Diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Hint)
                    continue;

                if (diagnostic.Severity == DiagnosticSeverity.Error || (warningsAsErrors && diagnostic.Severity == DiagnosticSeverity.Warning))
                    errorCount++;
                else if (diagnostic.Severity == DiagnosticSeverity.Warning)
                    warningCount++;

                sb.Append(renderer.Render(diagnostic));
            }

            if (file.AnalysisError is string analysisError)
            {
                errorCount++;
                sb.AppendLine($"error[MH9001]: {analysisError}");
            }
        }

        if (pipelineError is not null)
        {
            errorCount++;
            sb.AppendLine($"error[MH9000]: {pipelineError}");
        }

        if (includeSummary && errorCount > 0)
        {
            bool useColors = TerminalDiagnosticRenderer.ShouldEnableColors(colorMode);
            string failedText = useColors ? $"{TerminalDiagnosticRenderer.Red}failed{TerminalDiagnosticRenderer.Reset}" : "failed";
            sb.AppendLine($"compilation {failedText} due to {errorCount} {(errorCount == 1 ? "error" : "errors")}");
        }

        return sb.ToString();
    }

    /// <summary>Serializes per-file diagnostics, analysis errors, and optional pipeline error into indented JSON.</summary>
    private static string BuildDiagnosticsJsonOutput(string inputPath, CompilerProjectAnalysisResult analysis, string? pipelineError)
    {
        JsonArray files = [];

        foreach (CompilerBatchFileResult file in analysis.Files)
        {
            JsonObject fileOutput = new()
            {
                ["filePath"] = file.SourcePath,
                ["diagnostics"] = JsonSerializer.SerializeToNode(file.Diagnostics, DiagnosticsOutputJsonContext.Default.IReadOnlyListCompilerDiagnostic)
            };

            if (file.AnalysisError is string analysisError)
                fileOutput["analysisError"] = analysisError;

            files.Add((JsonNode)fileOutput);
        }

        JsonObject output = new()
        {
            ["inputPath"] = inputPath,
            ["files"] = files
        };

        if (pipelineError is not null)
            output["pipelineDiagnostic"] = new JsonObject
            {
                ["code"] = "MH0003",
                ["message"] = pipelineError
            };

        return output.ToJsonString(JsonOptions);
    }

    /// <summary>Writes <paramref name="output"/> to <paramref name="destination"/> file or <paramref name="standardStream"/> if <see langword="null"/>.</summary>
    private static bool WriteOutput(string? destination, string output, TextWriter standardStream, string outputName)
    {
        if (destination is null)
        {
            standardStream.Write(output);
            return true;
        }

        try
        {
            string fullPath = Path.GetFullPath(destination);
            string? directory = Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllText(fullPath, output);
            return true;
        }
        catch (Exception ex)
        {
            bool useColors = ShouldUseColors(null);
            Console.Error.WriteLine($"{FormatError("error", useColors)}: Failed to write {outputName} to '{destination}': {FormatPathOrIoError(ex, destination, "write the output")}");
            return false;
        }
    }



    /// <summary>Returns whether <paramref name="arg"/> is the output flag (<c>-o</c> or <c>--output</c>).</summary>
    private static bool IsOutputOption(string arg) => arg is "-o" or "--output";

    /// <summary>
    /// Parses CLI arguments into a <see cref="CliOptions"/> value, reporting any syntax or validation error.
    /// </summary>
    /// <param name="args">Command-line arguments passed to <c>mahoc</c>.</param>
    /// <param name="options">Receives the parsed options when parsing succeeds.</param>
    /// <param name="errorMessage">Receives a user-facing error message when parsing fails.</param>
    /// <returns><see langword="true"/> if all arguments are valid; otherwise <see langword="false"/>.</returns>
    private static bool TryParseArguments(string[] args, out CliOptions options, out string? errorMessage)
    {
        bool diagnosticsRequested = false;
        DiagnosticsFormat diagnosticsFormat = DiagnosticsFormat.Pretty;
        string? diagnosticsDestination = null;
        DiagnosticColorMode colorMode = DiagnosticColorMode.Auto;
        DiagnosticPathStyle pathStyle = DiagnosticPathStyle.Relative;
        bool warningsAsErrors = false;
        bool showHelp = false;
        bool showVersion = false;
        bool shutdownServers = false;
        string? generalOutput = null;
        var sourceInputs = new List<string>();
        string? pattern = null;
        string? entryFile = null;
        bool? implicitTopLevel = null;
        bool? allowManaged = null;
        bool emitIl = false;
        string? emitMetaPath = null;
        string? emitIlPath = null;
        string? emitBundlePath = null;
        CompilerEmitOptions? emitOptions = null;
        bool checkOnly = false;
        bool profile = false;
        bool noRecurse = false;
        var globalAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var referencedProjects = new List<string>();
        var moduleReferences = new List<CompilerModuleReference>();
        var defines = new List<string>();
        bool globalUnsafeEnabled = false;
        string? outputType = null;
        string? optimization = null;
        string? targetOS = null;
        string? targetArch = null;
        string? resultPipeName = null;
        string? projectName = null;
        string? moduleName = null;
        string? projectDirectory = null;
        bool sourcePathsStdin = false;
        string? serverPath = null;
        string? compilerPackagePath = null;
        var watchPaths = new List<string>();

        for (int index = 0; index < args.Length; index++)
        {
            string argument = args[index];

            switch (argument)
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    break;

                case "-v":
                case "--version":
                    showVersion = true;
                    break;

                case "--shutdown-servers":
                    shutdownServers = true;
                    break;

                case "-o":
                case "--output":
                    if (generalOutput is not null)
                    {
                        options = default;
                        errorMessage = "The -o/--output option can only be specified once.";
                        return false;
                    }

                    if (index + 1 >= args.Length || (args[index + 1] != "-" && args[index + 1].StartsWith('-')))
                    {
                        options = default;
                        errorMessage = "The -o/--output option requires a destination path or '-'.";
                        return false;
                    }

                    index++;
                    generalOutput = ParseDestination(args[index]);
                    break;

                case "--diagnostics":
                    if (diagnosticsRequested)
                    {
                        options = default;
                        errorMessage = "The --diagnostics option can only be specified once.";
                        return false;
                    }

                    if (!TryReadDiagnosticsRequest(args, ref index, out diagnosticsFormat, out diagnosticsDestination, out errorMessage))
                    {
                        options = default;
                        return false;
                    }

                    diagnosticsRequested = true;
                    break;

                case "--color":
                    if (index + 1 < args.Length && !args[index + 1].StartsWith('-'))
                    {
                        index++;
                        colorMode = args[index].ToLowerInvariant() switch
                        {
                            "auto" => DiagnosticColorMode.Auto,
                            "always" => DiagnosticColorMode.Always,
                            "never" => DiagnosticColorMode.Never,
                            _ => (DiagnosticColorMode?)null
                        } ?? throw new ArgumentException($"Invalid color mode '{args[index]}'. Expected auto, always, or never.");
                    }
                    else
                    {
                        colorMode = DiagnosticColorMode.Always;
                    }
                    break;

                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    string modeStr = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    colorMode = modeStr switch
                    {
                        "auto" => DiagnosticColorMode.Auto,
                        "always" => DiagnosticColorMode.Always,
                        "never" => DiagnosticColorMode.Never,
                        _ => (DiagnosticColorMode?)null
                    } ?? throw new ArgumentException($"Invalid color mode '{modeStr}'. Expected auto, always, or never.");
                    break;

                case "--diagnostic-paths":
                    if (index + 1 >= args.Length || (args[index + 1] != "-" && args[index + 1].StartsWith('-')))
                    {
                        options = default;
                        errorMessage = "The --diagnostic-paths option requires 'relative', 'project', or 'full'.";
                        return false;
                    }
                    index++;
                    var parsedStyle = args[index].ToLowerInvariant() switch
                    {
                        "relative" or "cwd" => DiagnosticPathStyle.Relative,
                        "project" or "project-relative" => DiagnosticPathStyle.ProjectRelative,
                        "full" or "absolute" => DiagnosticPathStyle.Full,
                        _ => (DiagnosticPathStyle?)null
                    };
                    if (parsedStyle is null)
                    {
                        options = default;
                        errorMessage = $"Invalid path style '{args[index]}'. Expected relative, project, or full.";
                        return false;
                    }
                    pathStyle = parsedStyle.Value;
                    break;

                case "-Werror":
                case "--warnings-as-errors":
                    warningsAsErrors = true;
                    break;

                case "--pattern":
                    if (index + 1 >= args.Length || (args[index + 1] != "-" && args[index + 1].StartsWith('-')))
                    {
                        options = default;
                        errorMessage = "The --pattern option requires a search pattern (e.g. '*.mh').";
                        return false;
                    }
                    index++;
                    pattern = args[index];
                    break;

                case "--entry":
                    if (index + 1 >= args.Length || (args[index + 1] != "-" && args[index + 1].StartsWith('-')))
                    {
                        options = default;
                        errorMessage = "The --entry option requires a source file path.";
                        return false;
                    }
                    index++;
                    entryFile = args[index];
                    break;

                case "--emit-il":
                    emitIl = true;
                    if (index + 1 < args.Length && !args[index + 1].StartsWith('-') && !args[index + 1].EndsWith(".mh", StringComparison.OrdinalIgnoreCase))
                    {
                        index++;
                        emitIlPath = args[index];
                    }
                    break;

                case "--emit-meta":
                    if (!TryReadValue(args, ref index, argument, out emitMetaPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--emit-bundle":
                    if (!TryReadValue(args, ref index, argument, out emitBundlePath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--emit":
                    if (!TryReadValue(args, ref index, argument, out string? emitModeVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { EmitMode = emitModeVal };
                    break;

                case "--emit-preset":
                    if (!TryReadValue(args, ref index, argument, out string? presetVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Preset = presetVal };
                    break;

                case "--embed-meta":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { EmbedMeta = true };
                    break;

                case "--embed-il":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { EmbedIl = true, EmbedMeta = true };
                    break;

                case "--embed-debug":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { EmbedDebug = true };
                    break;

                case "--split-meta":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { SplitMeta = true };
                    break;

                case "--split-il":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { SplitIl = true };
                    break;

                case "--split-debug":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { SplitDebug = true };
                    break;

                case "--split-ext":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { SplitExtensions = true };
                    break;

                case "--debug-info":
                    if (!TryReadValue(args, ref index, argument, out string? debugInfoVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { DebugLevel = debugInfoVal };
                    break;

                case "--meta-visibility":
                    if (!TryReadValue(args, ref index, argument, out string? visVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Visibility = visVal };
                    break;

                case "--meta-monomorphs":
                    if (!TryReadValue(args, ref index, argument, out string? monoVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Monomorphs = monoVal };
                    break;

                case "--meta-open-generics":
                    if (!TryReadValue(args, ref index, argument, out string? openGenVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { OpenGenerics = openGenVal };
                    break;

                case "--meta-attrs":
                    if (!TryReadValue(args, ref index, argument, out string? attrsVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Attributes = attrsVal };
                    break;

                case "--meta-mangled-names":
                    if (!TryReadValue(args, ref index, argument, out string? mangledVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { MangledNames = mangledVal };
                    break;

                case "--meta-const-values":
                    if (!TryReadValue(args, ref index, argument, out string? constVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { ConstValues = constVal };
                    break;

                case "--meta-compress":
                    if (!TryReadValue(args, ref index, argument, out string? compressVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Compression = compressVal };
                    break;

                case string f when f.StartsWith("--meta-param-names=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeParamNames = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-intrinsics=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeIntrinsics = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-deterministic=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Deterministic = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-ns-index=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeNamespaceIndex = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-linearized-bases=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeLinearizedBases = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-type-layouts=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeTypeLayouts = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-field-layouts=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeFieldLayouts = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-vtables=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeVTables = ParseSimpleBoolFlag(f) };
                    break;

                case string f when f.StartsWith("--meta-ownership=", StringComparison.OrdinalIgnoreCase):
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { IncludeOwnershipSummaries = ParseSimpleBoolFlag(f) };
                    break;

                case "--check":
                    checkOnly = true;
                    break;

                case "--profile":
                    profile = true;
                    break;

                case "--no-recurse":
                    noRecurse = true;
                    break;

                case "--source-paths-stdin":
                    sourcePathsStdin = true;
                    break;

                case "--result-pipe":
                    if (!TryReadValue(args, ref index, argument, out resultPipeName, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--project-name":
                    if (!TryReadValue(args, ref index, argument, out projectName, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--module-name":
                    if (!TryReadValue(args, ref index, argument, out moduleName, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--project-directory":
                    if (!TryReadValue(args, ref index, argument, out projectDirectory, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--reference-project":
                    if (!TryReadValue(args, ref index, argument, out string? referenceProject, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    referencedProjects.Add(referenceProject!);
                    break;

                case "--reference-compilation":
                    if (!TryReadValue(args, ref index, argument, out string? compRefSpec, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    CompilerModuleReference.ParseSpec(compRefSpec!, out bool compExport, out string? compAlias, out string compKey);
                    moduleReferences.Add(new CompilerModuleReference(CompilerReferenceKind.CachedCompilation, compKey, compAlias, compExport));
                    break;

                case "--reference-protocol":
                    if (!TryReadValue(args, ref index, argument, out string? protoRefSpec, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    CompilerModuleReference.ParseSpec(protoRefSpec!, out bool protoExport, out string? protoAlias, out string protoPath);
                    moduleReferences.Add(new CompilerModuleReference(CompilerReferenceKind.ProtocolMetadata, protoPath, protoAlias, protoExport));
                    break;

                case "--reference":
                case "-r":
                    if (!TryReadValue(args, ref index, argument, out string? metaRefSpec, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    CompilerModuleReference.ParseSpec(metaRefSpec!, out bool metaExport, out string? metaAlias, out string metaPath);
                    moduleReferences.Add(new CompilerModuleReference(CompilerReferenceKind.NativeMetadata, metaPath, metaAlias, metaExport));
                    break;

                case "--define":
                    if (!TryReadValue(args, ref index, argument, out string? defVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    defines.Add(defVal!);
                    break;

                case string arg when arg.StartsWith("--define=", StringComparison.OrdinalIgnoreCase):
                    defines.Add(arg["--define=".Length..]);
                    break;

                case "--output-type":
                    if (!TryReadValue(args, ref index, argument, out outputType, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--optimization":
                    if (!TryReadValue(args, ref index, argument, out optimization, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "-O0" or "-O1" or "-O2" or "-O3" or "-Os" or "-Oz":
                    optimization = argument[1..];
                    break;

                case "--target-os":
                    if (!TryReadValue(args, ref index, argument, out targetOS, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--target-arch":
                    if (!TryReadValue(args, ref index, argument, out targetArch, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--global-unsafe":
                    globalUnsafeEnabled = true;
                    break;

                case string arg when arg.StartsWith("--global-unsafe=", StringComparison.OrdinalIgnoreCase):
                    string unsafeStr = arg[(arg.IndexOf('=') + 1)..];
                    if (bool.TryParse(unsafeStr, out bool parsedUnsafe))
                    {
                        globalUnsafeEnabled = parsedUnsafe;
                    }
                    else
                    {
                        options = default;
                        errorMessage = $"Invalid value '{unsafeStr}' for --global-unsafe. Expected 'true' or 'false'.";
                        return false;
                    }
                    break;

                case "--server-path":
                case "--compiler-server-path":
                    if (!TryReadValue(args, ref index, argument, out serverPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--compiler-package":
                case "--compiler-package-path":
                    if (!TryReadValue(args, ref index, argument, out compilerPackagePath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--watch":
                case "--watch-path":
                    if (!TryReadValue(args, ref index, argument, out string? watchPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    if (!string.IsNullOrWhiteSpace(watchPath))
                        watchPaths.Add(watchPath);
                    break;

                case string arg when arg.StartsWith("--watch=", StringComparison.OrdinalIgnoreCase) ||
                                     arg.StartsWith("--watch-path=", StringComparison.OrdinalIgnoreCase):
                    string watchVal = arg[(arg.IndexOf('=') + 1)..];
                    if (string.IsNullOrWhiteSpace(watchVal))
                    {
                        options = default;
                        errorMessage = "The --watch option requires a non-empty file or directory path.";
                        return false;
                    }
                    watchPaths.Add(watchVal);
                    break;

                case string arg when arg.StartsWith("--implicit-toplevel=", StringComparison.OrdinalIgnoreCase):
                    string boolStr = arg[(arg.IndexOf('=') + 1)..];
                    if (bool.TryParse(boolStr, out bool parsedBool))
                    {
                        implicitTopLevel = parsedBool;
                    }
                    else
                    {
                        options = default;
                        errorMessage = $"Invalid value '{boolStr}' for --implicit-toplevel. Expected 'true' or 'false'.";
                        return false;
                    }
                    break;

                case "--implicit-toplevel":
                    implicitTopLevel = true;
                    break;

                case string arg when arg.StartsWith("--allow-managed=", StringComparison.OrdinalIgnoreCase):
                    string managedStr = arg[(arg.IndexOf('=') + 1)..];
                    if (bool.TryParse(managedStr, out bool parsedManaged))
                    {
                        allowManaged = parsedManaged;
                    }
                    else
                    {
                        options = default;
                        errorMessage = $"Invalid value '{managedStr}' for --allow-managed. Expected 'true' or 'false'.";
                        return false;
                    }
                    break;

                case "--allow-managed":
                    allowManaged = true;
                    break;

                case "--alias":
                case "--global-alias":
                    if (index + 1 >= args.Length || (args[index + 1] != "-" && args[index + 1].StartsWith('-')))
                    {
                        options = default;
                        errorMessage = $"The {argument} option requires an alias declaration in the format 'alias=target' (e.g. 'int32=Std.Int32').";
                        return false;
                    }
                    index++;
                    if (!TryParseAlias(args[index], globalAliases, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string arg when arg.StartsWith("--alias=", StringComparison.OrdinalIgnoreCase) ||
                                     arg.StartsWith("--global-alias=", StringComparison.OrdinalIgnoreCase):
                    string aliasVal = arg[(arg.IndexOf('=') + 1)..];
                    if (!TryParseAlias(aliasVal, globalAliases, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                default:
                    if (argument.Length > 0 && argument[0] == '-')
                    {
                        options = default;
                        errorMessage = $"Unknown option '{argument}'.";
                        return false;
                    }

                    sourceInputs.Add(argument);
                    break;
            }
        }

        if (resultPipeName is null && projectDirectory is null && !sourcePathsStdin)
            diagnosticsDestination ??= generalOutput;

        options = new CliOptions(
            diagnosticsRequested,
            diagnosticsFormat,
            diagnosticsDestination,
            colorMode,
            pathStyle,
            warningsAsErrors,
            showHelp,
            showVersion,
            shutdownServers,
            generalOutput,
            sourceInputs,
            pattern,
            entryFile,
            implicitTopLevel,
            allowManaged,
            emitIl,
            checkOnly,
            noRecurse,
            globalAliases.Count > 0 ? globalAliases : null,
            referencedProjects,
            resultPipeName,
            projectName,
            moduleName,
            projectDirectory,
            sourcePathsStdin,
            serverPath,
            compilerPackagePath,
            watchPaths.Count > 0 ? watchPaths : null,
            globalUnsafeEnabled,
            outputType,
            optimization,
            targetOS,
            targetArch,
            defines.Count > 0 ? defines : null,
            moduleReferences.Count > 0 ? moduleReferences : null,
            profile,
            emitMetaPath,
            emitOptions,
            emitIlPath,
            emitBundlePath);

        errorMessage = null;
        return true;
    }

    private static bool ParseSimpleBoolFlag(string flag)
    {
        int eq = flag.IndexOf('=');
        if (eq < 0) return true;
        string val = flag[(eq + 1)..].Trim();
        return !string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) && val != "0";
    }

    /// <summary>Parses comma-separated <c>alias=target</c> (or <c>alias:target</c>) global type alias entries into <paramref name="target"/>.</summary>
    private static bool TryParseAlias(string input, Dictionary<string, string> target, out string? errorMessage)
    {
        errorMessage = null;
        string[] entries = input.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            errorMessage = "Expected an alias in the format 'alias=target' (e.g. 'int32=Std.Int32').";
            return false;
        }

        foreach (string entry in entries)
        {
            int sepIdx = entry.IndexOfAny(['=', ':']);
            if (sepIdx <= 0 || sepIdx == entry.Length - 1)
            {
                errorMessage = $"Invalid alias format '{entry}'. Expected 'alias=target' (e.g. 'int32=Std.Int32').";
                return false;
            }

            string aliasName = entry[..sepIdx].Trim();
            string targetType = entry[(sepIdx + 1)..].Trim();

            if (string.IsNullOrWhiteSpace(aliasName) || string.IsNullOrWhiteSpace(targetType))
            {
                errorMessage = $"Invalid alias format '{entry}'. Alias name and target type cannot be empty.";
                return false;
            }

            target[aliasName] = targetType;
        }

        return true;
    }

    /// <summary>Reads the required value argument following <paramref name="option"/> and advances <paramref name="index"/>.</summary>
    private static bool TryReadValue(string[] args, ref int index, string option, out string? value, out string? errorMessage)
    {
        if (index + 1 >= args.Length || args[index + 1].StartsWith('-'))
        {
            value = null;
            errorMessage = $"The {option} option requires a value.";
            return false;
        }
        value = args[++index];
        errorMessage = null;
        return true;
    }

    /// <summary>Parses the <c>--diagnostics</c> format selectors and required <c>-o/--output</c> destination.</summary>
    private static bool TryReadDiagnosticsRequest(string[] args, ref int index, out DiagnosticsFormat format, out string? destination, out string? errorMessage)
    {
        format = DiagnosticsFormat.Pretty;
        destination = null;

        while (++index < args.Length && !IsOutputOption(args[index]))
        {
            switch (args[index].ToLowerInvariant())
            {
                case "pretty":
                    format = DiagnosticsFormat.Pretty;
                    break;
                case "text":
                    format = DiagnosticsFormat.Text;
                    break;
                case "json":
                    format = DiagnosticsFormat.Json;
                    break;
                default:
                    errorMessage = $"Unknown diagnostics selector '{args[index]}'.";
                    return false;
            }
        }

        if (index >= args.Length)
        {
            errorMessage = "The --diagnostics option requires -o or --output followed by a destination path or '-'.";
            return false;
        }

        if (++index >= args.Length || (args[index] != "-" && args[index].StartsWith('-')))
        {
            errorMessage = "The --diagnostics option requires a destination path or '-' after -o or --output.";
            return false;
        }

        destination = ParseDestination(args[index]);
        errorMessage = null;
        return true;
    }

    /// <summary>Normalizes the output destination argument, mapping <c>-</c> to <see langword="null"/> for standard stream output.</summary>
    private static string? ParseDestination(string value) => value is "-" ? null : value;

    /// <summary>Returns whether <paramref name="exception"/> represents an expected I/O, path, or argument failure rather than an internal bug.</summary>
    private static bool IsUserFacingError(Exception exception) =>
        exception is ArgumentException
            or UnauthorizedAccessException
            or PathTooLongException
            or DirectoryNotFoundException
            or FileNotFoundException
            or IOException
            or NotSupportedException
            or InvalidOperationException;

    /// <summary>Formats a user-facing path, I/O, or argument exception into a concise CLI error message.</summary>
    private static string FormatPathOrIoError(Exception exception, string? path, string action)
    {
        return exception switch
        {
            FileNotFoundException fnf when !string.IsNullOrWhiteSpace(fnf.Message) && !fnf.Message.StartsWith("Could not find file", StringComparison.OrdinalIgnoreCase) => fnf.Message,
            FileNotFoundException => $"source file not found: {path}.",
            DirectoryNotFoundException dnf when !string.IsNullOrWhiteSpace(dnf.Message) && !dnf.Message.StartsWith("Could not find a part of the path", StringComparison.OrdinalIgnoreCase) => dnf.Message,
            DirectoryNotFoundException => $"directory not found: {path}.",
            UnauthorizedAccessException => $"access denied while trying to {action}: {path}.",
            PathTooLongException => $"path is too long: {path}.",
            NotSupportedException => $"path format is not supported: {path}.",
            ArgumentException => exception.Message,
            IOException => $"I/O error while trying to {action}: {exception.Message}",
            _ => exception.Message
        };
    }

    /// <summary>Writes the compiler version string to <paramref name="writer"/>.</summary>
    private static void PrintVersion(TextWriter writer)
    {
        writer.WriteLine(VersionString);
    }

    /// <summary>Writes CLI usage instructions and available options to <paramref name="writer"/>.</summary>
    private static void PrintUsage(TextWriter writer)
    {
        PrintVersion(writer);
        writer.WriteLine("A compiler frontend for the Maho programming language.");
        writer.WriteLine();
        writer.WriteLine("Usage: mahoc [options] [source-paths...]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --emit-il [file|dir]                                      Emit Eisho binary IL (.eil) for the module.");
        writer.WriteLine("  --emit-meta <file|dir>                                      Emit Eisho binary metadata (.eim) for the module.");
        writer.WriteLine("  --emit-bundle <file|dir>                                    Emit portable Eisho bundle (.eib) with META + #IL.");
        writer.WriteLine("  --check                                                     Verify syntax and semantics without code generation.");
        writer.WriteLine("  --profile                                                   Print detailed per-stage timing breakdown (I/O, lex, parse, passes, IPC).");
        writer.WriteLine("  --pattern <pattern>                                         File search pattern for directory inputs (default: '*.mh').");
        writer.WriteLine("  --no-recurse                                                Do not search subdirectories recursively when directory is passed.");
        writer.WriteLine("  --source-paths-stdin                                        Read explicit source paths, one per line, from standard input.");
        writer.WriteLine("  --project-name <PascalCase>                                 Project identity supplied by the build system.");
        writer.WriteLine("  --module-name <PascalCase>                                  Symbolic module identity supplied by the build system.");
        writer.WriteLine("  --project-directory <path>                                  Directory watched by the compiler server.");
        writer.WriteLine("  --watch <path>                                              Arbitrary file or directory watched for cache invalidation (repeatable).");
        writer.WriteLine("  --server-path <path>                                        Compiler server executable; defaults beside mahoc.");
        writer.WriteLine("  --compiler-package <path>                                   Compiler package directory or compiler.json manifest.");
        writer.WriteLine("  --shutdown-servers                                          Stop all compiler daemons owned by this user.");
        writer.WriteLine("  -r, --reference [export:][Alias=]<path>                    Native metadata symbol-table reference.");
        writer.WriteLine("  --reference-protocol [export:][Alias=]<path>               Canonical compiler protocol metadata table reference.");
        writer.WriteLine("  --reference-compilation [export:][Alias=]<key>              Upstream cached compilation key owned by maho-server.");
        writer.WriteLine("  --define <KEY[=VAL]>                                        Define a conditional compilation symbol.");
        writer.WriteLine("  --output-type <bin|lib>                                     Output artifact kind hint.");
        writer.WriteLine("  --optimization <level>, -O0..-O3                            Optimization level hint.");
        writer.WriteLine("  --target-os <os>                                            Optional target OS hint (linux|windows|macos|host).");
        writer.WriteLine("  --target-arch <arch>                                        Optional target CPU architecture hint (x64|arm64|host).");
        writer.WriteLine("  --global-unsafe[=true|false]                                Allow unsafe operations module-wide.");
        writer.WriteLine("  --entry <file>                                              Specify the explicit entry point source file.");
        writer.WriteLine("  --alias <name=target>                                       Define a global type alias (e.g. 'int32=Std.Int32').");
        writer.WriteLine("  --diagnostics [pretty|text|json] (-o|--output) <file|->     Write diagnostics to a file or stderr (default: pretty).");
        writer.WriteLine("  -o, --output <file|->                                       Output destination path (or '-' for stdout).");
        writer.WriteLine("  --color [auto|always|never]                                 Control ANSI colored diagnostics.");
        writer.WriteLine("  --diagnostic-paths (relative|project|full)                  Choose relative (CWD), project-relative, or full paths in diagnostics.");
        writer.WriteLine("  --implicit-toplevel[=true|false]                            Allow implicit top-level statements for entry files.");
        writer.WriteLine("  --allow-managed[=true|false]                                Allow managed types and GC runtime usage (default: true).");
        writer.WriteLine("  -Werror, --warnings-as-errors                               Treat compiler warnings as errors.");
        writer.WriteLine("  -v, --version                                               Show compiler version.");
        writer.WriteLine("  -h, --help                                                  Show this help text.");
        writer.WriteLine();
        writer.WriteLine("Source paths can be one or more '.mh' files or directories.");
        writer.WriteLine("Directories are searched recursively for matching files. '-' selects stderr for diagnostics.");
    }
}
