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
        bool Verbose = false,
        string? ModuleVersion = null,
        CompilerBackendOptions? BackendOptions = null);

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

    private sealed class LiveStatusLine : IDisposable
    {
        private readonly TextWriter _writer;
        private readonly bool _enabled;
        private readonly string _label;
        private readonly object _lock = new();
        private System.Diagnostics.Stopwatch? _stopwatch;
        private System.Threading.Timer? _timer;
        private bool _hasActiveLine;
        private bool _stopped;

        public LiveStatusLine(TextWriter writer, bool enabled, string label)
        {
            _writer = writer;
            _enabled = enabled;
            _label = label;
        }

        public void Start()
        {
            if (!_enabled)
                return;

            lock (_lock)
            {
                if (_stopped || _timer is not null)
                    return;
                _stopwatch = System.Diagnostics.Stopwatch.StartNew();
                RenderLocked();
                _timer = new System.Threading.Timer(_ =>
                {
                    lock (_lock)
                    {
                        if (_stopped)
                            return;
                        RenderLocked();
                    }
                }, null, dueTime: 100, period: 100);
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _stopped = true;
                _timer?.Dispose();
                _timer = null;
                if (!_hasActiveLine)
                    return;
                _writer.Write("\r\u001b[2K");
                _writer.Flush();
                _hasActiveLine = false;
            }
        }

        private void RenderLocked()
        {
            TimeSpan elapsed = _stopwatch?.Elapsed ?? TimeSpan.Zero;
            string formatted = elapsed.TotalSeconds >= 60
                ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s"
                : $"{elapsed.TotalSeconds:0.0}s";
            _writer.Write($"\r\u001b[2K{_label} ({formatted})");
            _writer.Flush();
            _hasActiveLine = true;
        }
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

        if (args[0] == "--batch")
            return RunBatch(args);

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
            using var status = new LiveStatusLine(
                Console.Error,
                enabled: options.ResultPipeName is null && !options.Verbose && !Console.IsErrorRedirected,
                label: "Compiling");
            status.Start();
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
        bool hasEishoEmit = options.EmitMetaPath is not null || options.EmitIlPath is not null;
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
        if (options.Verbose && options.ResultPipeName is null)
            Console.Error.WriteLine($"info: compiled '{primaryInput}' ({(hasErrors ? "failed" : "succeeded")}) in {FormatDuration(analysis.Elapsed.Ticks)}");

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
            ModuleVersion = cliOptions.ModuleVersion,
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
            cliOptions.BackendOptions);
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

    private sealed record BatchJobRequest(int Id, string[] Args, string[] SourcePaths);

    private sealed record BatchJobResponse(int Id, PipeAnalysisSummary Summary, string Diagnostics, int ExitCode);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(PipeAnalysisSummary))]
    [JsonSerializable(typeof(BatchJobRequest))]
    [JsonSerializable(typeof(BatchJobResponse))]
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
    private static PipeAnalysisSummary BuildPipeAnalysisSummary(CompilerProjectAnalysisResult analysis, string? pipelineError)
    {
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

        return new PipeAnalysisSummary(
            analysis.Elapsed.Ticks,
            analysis.HasErrors,
            errorCount,
            warningCount,
            pipelineError,
            analysis.CompilationKey,
            analysis.Profile,
            infoCount);
    }

    /// <summary>
    /// Runs a persistent batch driver over stdin and a single named result pipe.
    /// Each incoming job carries its own module identity, arguments, and source paths and
    /// compiles as an isolated <see cref="CompilerServerRequest"/>.
    /// </summary>
    private static int RunBatch(string[] args)
    {
        string? resultPipeName = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].StartsWith("--result-pipe=", StringComparison.OrdinalIgnoreCase))
                resultPipeName = args[i]["--result-pipe=".Length..];
        }

        if (string.IsNullOrWhiteSpace(resultPipeName))
        {
            Console.Error.WriteLine("error: --batch requires --result-pipe=<name>.");
            return 1;
        }

        using var pipe = new NamedPipeClientStream(".", resultPipeName, PipeDirection.Out);
        pipe.Connect(5000);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        var writeLock = new System.Threading.Lock();
        var inFlight = new List<System.Threading.Tasks.Task>();

        void WriteResponse(BatchJobResponse resp)
        {
            string json = JsonSerializer.Serialize(resp, PipeSummaryJsonContext.Default.BatchJobResponse);
            lock (writeLock)
                writer.WriteLine(json);
        }

        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            BatchJobRequest? job;
            try
            {
                job = JsonSerializer.Deserialize(line, PipeSummaryJsonContext.Default.BatchJobRequest);
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine($"error: invalid batch job JSON: {ex.Message}");
                continue;
            }

            if (job is null)
                continue;

            var capturedJob = job;
            inFlight.Add(System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (!TryParseArguments(capturedJob.Args, out CliOptions options, out string? argError))
                    {
                        WriteResponse(new BatchJobResponse(
                            capturedJob.Id,
                            new PipeAnalysisSummary(0, true, 1, 0, argError, null),
                            $"error: {argError}",
                            1));
                        return;
                    }

                    options = options with
                    {
                        SourceInputs = capturedJob.SourcePaths,
                        SourcePathsStdin = false,
                        ResultPipeName = resultPipeName
                    };

                    CompilerProjectAnalysisResult analysis = Compile(options);
                    bool hasEishoEmit = options.EmitMetaPath is not null || options.EmitIlPath is not null;
                    string? pipelineError = options.EmitIl && !hasEishoEmit && !options.CheckOnly && !analysis.HasErrors
                        ? "The lowering and code-generation pipeline has not been implemented."
                        : null;

                    var summary = BuildPipeAnalysisSummary(analysis, pipelineError);
                    string primaryInput = options.SourceInputs.Count > 0 ? options.SourceInputs[0] : Directory.GetCurrentDirectory();
                    string diagnosticsOutput = options.DiagnosticsFormat switch
                    {
                        DiagnosticsFormat.Json => BuildDiagnosticsJsonOutput(primaryInput, analysis, null),
                        DiagnosticsFormat.Text => BuildDiagnosticsTextOutput(primaryInput, analysis, null, options.PathStyle, options.WarningsAsErrors, includeSummary: false),
                        _ => BuildDiagnosticsPrettyOutput(primaryInput, analysis, null, options.ColorMode, options.PathStyle, options.WarningsAsErrors, includeSummary: false)
                    };

                    bool hasErrors = analysis.HasErrors ||
                        (options.WarningsAsErrors && summary.WarningCount > 0);
                    int exitCode = hasErrors || pipelineError is not null ? 1 : 0;
                    WriteResponse(new BatchJobResponse(capturedJob.Id, summary, diagnosticsOutput, exitCode));
                }
                catch (Exception ex)
                {
                    WriteResponse(new BatchJobResponse(
                        capturedJob.Id,
                        new PipeAnalysisSummary(0, true, 1, 0, ex.Message, null),
                        $"error: {ex.Message}",
                        1));
                }
            }));
        }

        System.Threading.Tasks.Task.WhenAll(inFlight).GetAwaiter().GetResult();
        return 0;
    }

    private static void WriteResultPipe(string pipeName, CompilerProjectAnalysisResult analysis, string? pipelineError)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
        pipe.Connect(5000);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
        writer.WriteLine(JsonSerializer.Serialize(
            BuildPipeAnalysisSummary(analysis, pipelineError),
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
        }
        if (profile.LoweringTicks > 0 || profile.CodeGenTicks > 0)
        {
            headerRows.Add(("lowering", FormatDuration(profile.LoweringTicks), null));
            headerRows.Add(("codegen", FormatDuration(profile.CodeGenTicks), null));
        }
        headerRows.Add(("server total", FormatDuration(profile.ServerTotalTicks), $"refs: {FormatDuration(profile.RefResolutionTicks)}"));
        if (profile.AllocatedBytes > 0 || profile.Gen0Collections > 0 || profile.Gen1Collections > 0 || profile.Gen2Collections > 0)
            headerRows.Add(("managed alloc", FormatBytes(profile.AllocatedBytes), $"GC gen0: {profile.Gen0Collections}, gen1: {profile.Gen1Collections}, gen2: {profile.Gen2Collections}"));
        headerRows.Add(("ipc round-trip", FormatDuration(profile.IpcRoundTripTicks), $"connect: {FormatDuration(profile.IpcConnectTicks)}"));

        var groups = new List<(string Label, CompilerStageTiming[] Stages)>();
        if (profile.Stages.Length > 0)
        {
            if (!profile.CacheHit)
            {
                AddStageGroup(groups, "macro / passes", profile.Stages, "macro", "semantic");
                AddStageGroup(groups, "decl checks", profile.Stages, "decl");
                AddStageGroup(groups, "ownership", profile.Stages, "ownership");
            }
            AddStageGroup(groups, "lowering", profile.Stages, "lowering");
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
            {
                string allocSuffix = stage.AllocatedBytes > 0 ? $"  (alloc: {FormatBytes(stage.AllocatedBytes)})" : string.Empty;
                sb.AppendLine($"    {stage.Name.PadRight(labelWidth - 2)} : {FormatDuration(stage.ElapsedTicks),10}{allocSuffix}");
            }
        }

        return sb.ToString();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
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
        bool emitMeta = false;
        CompilerEmitOptions? emitOptions = null;
        bool checkOnly = false;
        bool profile = false;
        bool verbose = false;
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
        string? moduleVersion = null;
        string? projectDirectory = null;
        bool sourcePathsStdin = false;
        string? serverPath = null;
        string? compilerPackagePath = null;
        var watchPaths = new List<string>();
        CompilerBackendMode backendMode = CompilerBackendMode.Auto;
        string? backendPluginPath = null;
        string? backendOutputPath = null;
        string? backendRtOutputPath = null;
        CompilerBackendOutputKind backendOutputKind = CompilerBackendOutputKind.Object;
        bool backendInternalize = false;
        bool backendVerifyIr = true;
        bool backendEmitRt = false;
        bool backendEmitReflection = false;
        bool backendNoReflection = false;
        var backendArgs = new Dictionary<string, string>(StringComparer.Ordinal);
        bool hasBackendFlag = false;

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
                    if (generalOutput is not null)
                    {
                        options = default;
                        errorMessage = "The -o/--output option can only be specified once.";
                        return false;
                    }

                    if (index + 1 >= args.Length || (args[index + 1] != "-" && args[index + 1].StartsWith('-')))
                    {
                        options = default;
                        errorMessage = "The -o option requires a destination path or '-'.";
                        return false;
                    }

                    index++;
                    generalOutput = ParseDestination(args[index]);
                    break;

                case "--output":
                case "--diagnostic-paths":
                case "--pattern":
                case "--entry":
                case "--emit":
                case "--emit-preset":
                case "--debug-info":
                case "--meta-visibility":
                case "--meta-monomorphs":
                case "--meta-open-generics":
                case "--meta-attrs":
                case "--meta-mangled-names":
                case "--meta-const-values":
                case "--meta-compress":
                case "--verbosity":
                case "--result-pipe":
                case "--project-name":
                case "--module-name":
                case "--module-version":
                case "--project-directory":
                case "--reference-project":
                case "--reference-compilation":
                case "--reference-protocol":
                case "--reference":
                case "--define":
                case "--output-type":
                case "--optimization":
                case "--target-os":
                case "--target-arch":
                case "--server-path":
                case "--compiler-server-path":
                case "--compiler-package":
                case "--compiler-package-path":
                case "--watch":
                case "--watch-path":
                case "--alias":
                case "--global-alias":
                case "--backend":
                case "--backend-plugin":
                case "--backend-arg":
                case "--backend-output":
                case "--backend-output-kind":
                case "--backend-rt-output":
                case "--emit-obj":
                    options = default;
                    errorMessage = $"Option '{argument}' requires '=' syntax (use {argument}=<value>).";
                    return false;

                case string outEq when outEq.StartsWith("--output=", StringComparison.OrdinalIgnoreCase):
                    if (generalOutput is not null)
                    {
                        options = default;
                        errorMessage = "The -o/--output option can only be specified once.";
                        return false;
                    }
                    string outVal = outEq["--output=".Length..];
                    if (string.IsNullOrEmpty(outVal))
                    {
                        options = default;
                        errorMessage = "The --output= option requires a destination path or '-'.";
                        return false;
                    }
                    generalOutput = ParseDestination(outVal);
                    break;

                case "--diagnostics":
                    if (diagnosticsRequested)
                    {
                        options = default;
                        errorMessage = "The --diagnostics option can only be specified once.";
                        return false;
                    }
                    diagnosticsFormat = DiagnosticsFormat.Pretty;
                    diagnosticsRequested = true;
                    break;

                case string diagEq when diagEq.StartsWith("--diagnostics=", StringComparison.OrdinalIgnoreCase):
                    if (diagnosticsRequested)
                    {
                        options = default;
                        errorMessage = "The --diagnostics option can only be specified once.";
                        return false;
                    }
                    string diagVal = diagEq["--diagnostics=".Length..].ToLowerInvariant();
                    switch (diagVal)
                    {
                        case "pretty":
                            diagnosticsFormat = DiagnosticsFormat.Pretty;
                            break;
                        case "text":
                            diagnosticsFormat = DiagnosticsFormat.Text;
                            break;
                        case "json":
                            diagnosticsFormat = DiagnosticsFormat.Json;
                            break;
                        default:
                            options = default;
                            errorMessage = $"Unknown diagnostics format '{diagVal}'. Expected 'pretty', 'text', or 'json'.";
                            return false;
                    }
                    diagnosticsRequested = true;
                    break;

                case "--color":
                    colorMode = DiagnosticColorMode.Always;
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

                case string dpEq when dpEq.StartsWith("--diagnostic-paths=", StringComparison.OrdinalIgnoreCase):
                    string dpVal = dpEq["--diagnostic-paths=".Length..];
                    var parsedStyle = dpVal.ToLowerInvariant() switch
                    {
                        "relative" or "cwd" => DiagnosticPathStyle.Relative,
                        "project" or "project-relative" => DiagnosticPathStyle.ProjectRelative,
                        "full" or "absolute" => DiagnosticPathStyle.Full,
                        _ => (DiagnosticPathStyle?)null
                    };
                    if (parsedStyle is null)
                    {
                        options = default;
                        errorMessage = $"Invalid path style '{dpVal}'. Expected relative, project, or full.";
                        return false;
                    }
                    pathStyle = parsedStyle.Value;
                    break;

                case "-Werror":
                case "--warnings-as-errors":
                    warningsAsErrors = true;
                    break;

                case string patEq when patEq.StartsWith("--pattern=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(patEq, out pattern, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string entryEq when entryEq.StartsWith("--entry=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(entryEq, out entryFile, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "--emit-il":
                    emitIl = true;
                    break;

                case "--emit-meta":
                    emitMeta = true;
                    break;

                case string bmEq when bmEq.StartsWith("--backend=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(bmEq, out string? bmVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    backendMode = bmVal!.Trim().ToLowerInvariant() switch
                    {
                        "auto" => CompilerBackendMode.Auto,
                        "plugin" => CompilerBackendMode.Plugin,
                        "cli" => CompilerBackendMode.Cli,
                        _ => CompilerBackendMode.Auto
                    };
                    if (bmVal.Trim().ToLowerInvariant() is not ("auto" or "plugin" or "cli"))
                    {
                        options = default;
                        errorMessage = $"Invalid value '{bmVal}' for --backend= (expected auto, plugin, or cli).";
                        return false;
                    }
                    hasBackendFlag = true;
                    break;

                case string bpEq when bpEq.StartsWith("--backend-plugin=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(bpEq, out backendPluginPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    hasBackendFlag = true;
                    break;

                case string baEq when baEq.StartsWith("--backend-arg=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(baEq, out string? baPair, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    int eqPos = baPair!.IndexOf('=');
                    if (eqPos <= 0)
                    {
                        options = default;
                        errorMessage = $"Invalid --backend-arg='{baPair}' (expected key=value).";
                        return false;
                    }
                    backendArgs[baPair[..eqPos].Trim()] = baPair[(eqPos + 1)..];
                    hasBackendFlag = true;
                    break;

                case string boEq when boEq.StartsWith("--backend-output=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(boEq, out backendOutputPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    hasBackendFlag = true;
                    break;

                case string eoEq when eoEq.StartsWith("--emit-obj=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(eoEq, out backendOutputPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    backendOutputKind = CompilerBackendOutputKind.Object;
                    hasBackendFlag = true;
                    break;

                case string brtEq when brtEq.StartsWith("--backend-rt-output=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(brtEq, out backendRtOutputPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    backendEmitRt = true;
                    hasBackendFlag = true;
                    break;

                case string bokEq when bokEq.StartsWith("--backend-output-kind=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(bokEq, out string? bokVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    switch (bokVal!.Trim().ToLowerInvariant())
                    {
                        case "object" or "obj": backendOutputKind = CompilerBackendOutputKind.Object; break;
                        case "bitcode" or "bc": backendOutputKind = CompilerBackendOutputKind.Bitcode; break;
                        case "ir" or "text": backendOutputKind = CompilerBackendOutputKind.IrText; break;
                        default:
                            options = default;
                            errorMessage = $"Invalid value '{bokVal}' for --backend-output-kind= (expected object, bitcode, or ir).";
                            return false;
                    }
                    hasBackendFlag = true;
                    break;

                case "--backend-internalize":
                    backendInternalize = true;
                    hasBackendFlag = true;
                    break;

                case "--backend-no-verify":
                    backendVerifyIr = false;
                    hasBackendFlag = true;
                    break;

                case "--backend-emit-rt":
                    backendEmitRt = true;
                    hasBackendFlag = true;
                    break;

                case "--backend-emit-reflection":
                    backendEmitReflection = true;
                    hasBackendFlag = true;
                    break;

                case "--backend-no-reflection":
                    backendNoReflection = true;
                    hasBackendFlag = true;
                    break;

                case string emitEq when emitEq.StartsWith("--emit=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(emitEq, out string? emitModeVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { EmitMode = emitModeVal };
                    break;

                case string presetEq when presetEq.StartsWith("--emit-preset=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(presetEq, out string? presetVal, out errorMessage))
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

                case "--split-debug":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { SplitDebug = true };
                    break;

                case "--split-ext":
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { SplitExtensions = true };
                    break;

                case string dbgEq when dbgEq.StartsWith("--debug-info=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(dbgEq, out string? debugInfoVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { DebugLevel = debugInfoVal };
                    break;

                case string mvEq when mvEq.StartsWith("--meta-visibility=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mvEq, out string? visVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Visibility = visVal };
                    break;

                case string mmEq when mmEq.StartsWith("--meta-monomorphs=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mmEq, out string? monoVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Monomorphs = monoVal };
                    break;

                case string mogEq when mogEq.StartsWith("--meta-open-generics=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mogEq, out string? openGenVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { OpenGenerics = openGenVal };
                    break;

                case string maEq when maEq.StartsWith("--meta-attrs=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(maEq, out string? attrsVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { Attributes = attrsVal };
                    break;

                case string mmnEq when mmnEq.StartsWith("--meta-mangled-names=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mmnEq, out string? mangledVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { MangledNames = mangledVal };
                    break;

                case string mcvEq when mcvEq.StartsWith("--meta-const-values=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mcvEq, out string? constVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    emitOptions = (emitOptions ?? new CompilerEmitOptions()) with { ConstValues = constVal };
                    break;

                case string mcEq when mcEq.StartsWith("--meta-compress=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mcEq, out string? compressVal, out errorMessage))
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

                case string vf when vf.StartsWith("--verbosity=", StringComparison.OrdinalIgnoreCase):
                    string vEq = vf["--verbosity=".Length..];
                    if (vEq.Equals("verbose", StringComparison.OrdinalIgnoreCase))
                        verbose = true;
                    else if (vEq.Equals("none", StringComparison.OrdinalIgnoreCase) || vEq.Equals("quiet", StringComparison.OrdinalIgnoreCase))
                        verbose = false;
                    else
                    {
                        options = default;
                        errorMessage = $"Invalid value '{vEq}' for --verbosity. Expected 'none' or 'verbose'.";
                        return false;
                    }
                    break;

                case "--verbose":
                    verbose = true;
                    break;

                case "--quiet" or "-q":
                    verbose = false;
                    break;

                case "--no-recurse":
                    noRecurse = true;
                    break;

                case "--source-paths-stdin":
                    sourcePathsStdin = true;
                    break;

                case string rpEq when rpEq.StartsWith("--result-pipe=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(rpEq, out resultPipeName, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string pnEq when pnEq.StartsWith("--project-name=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(pnEq, out projectName, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string mnEq when mnEq.StartsWith("--module-name=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mnEq, out moduleName, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string mvEq when mvEq.StartsWith("--module-version=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(mvEq, out moduleVersion, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string pdEq when pdEq.StartsWith("--project-directory=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(pdEq, out projectDirectory, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string refProjEq when refProjEq.StartsWith("--reference-project=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(refProjEq, out string? referenceProject, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    referencedProjects.Add(referenceProject!);
                    break;

                case string refCompEq when refCompEq.StartsWith("--reference-compilation=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(refCompEq, out string? compRefSpec, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    CompilerModuleReference.ParseSpec(compRefSpec!, out bool compExport, out string? compAlias, out string compKey);
                    moduleReferences.Add(new CompilerModuleReference(CompilerReferenceKind.CachedCompilation, compKey, compAlias, compExport));
                    break;

                case string refProtoEq when refProtoEq.StartsWith("--reference-protocol=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(refProtoEq, out string? protoRefSpec, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    CompilerModuleReference.ParseSpec(protoRefSpec!, out bool protoExport, out string? protoAlias, out string protoPath);
                    moduleReferences.Add(new CompilerModuleReference(CompilerReferenceKind.ProtocolMetadata, protoPath, protoAlias, protoExport));
                    break;

                case "-r":
                    if (!TryReadValue(args, ref index, argument, out string? metaRefSpec, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    CompilerModuleReference.ParseSpec(metaRefSpec!, out bool metaExport, out string? metaAlias, out string metaPath);
                    moduleReferences.Add(new CompilerModuleReference(CompilerReferenceKind.NativeMetadata, metaPath, metaAlias, metaExport));
                    break;

                case string refEq when refEq.StartsWith("--reference=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(refEq, out string? metaRefSpecEq, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    CompilerModuleReference.ParseSpec(metaRefSpecEq!, out bool metaExportEq, out string? metaAliasEq, out string metaPathEq);
                    moduleReferences.Add(new CompilerModuleReference(CompilerReferenceKind.NativeMetadata, metaPathEq, metaAliasEq, metaExportEq));
                    break;

                case string arg when arg.StartsWith("--define=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(arg, out string? defVal, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    defines.Add(defVal!);
                    break;

                case string otEq when otEq.StartsWith("--output-type=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(otEq, out outputType, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string optEq when optEq.StartsWith("--optimization=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(optEq, out optimization, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case "-O0" or "-O1" or "-O2" or "-O3" or "-Os" or "-Oz":
                    optimization = argument[1..];
                    break;

                case string osEq when osEq.StartsWith("--target-os=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(osEq, out targetOS, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string archEq when archEq.StartsWith("--target-arch=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(archEq, out targetArch, out errorMessage))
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

                case string srvEq when srvEq.StartsWith("--server-path=", StringComparison.OrdinalIgnoreCase) ||
                                       srvEq.StartsWith("--compiler-server-path=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(srvEq, out serverPath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
                    break;

                case string pkgEq when pkgEq.StartsWith("--compiler-package=", StringComparison.OrdinalIgnoreCase) ||
                                       pkgEq.StartsWith("--compiler-package-path=", StringComparison.OrdinalIgnoreCase):
                    if (!TryGetEqValue(pkgEq, out compilerPackagePath, out errorMessage))
                    {
                        options = default;
                        return false;
                    }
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

        string? emitOutDir = emitMeta || emitIl
            ? (string.IsNullOrWhiteSpace(generalOutput) ? "." : generalOutput)
            : null;
        string? emitMetaPath = emitMeta ? emitOutDir : null;
        string? emitIlPath = emitIl ? emitOutDir : null;

        CompilerBackendOptions? backendOptions = null;
        if (hasBackendFlag && backendMode != CompilerBackendMode.Cli && !string.IsNullOrWhiteSpace(backendPluginPath))
        {
            byte optLvl = (optimization?.Trim().ToLowerInvariant()) switch
            {
                "o1" or "1" => 1,
                "o2" or "2" or "blended" or "release" => 2,
                "o3" or "3" or "speed" => 3,
                "os" => 4,
                "oz" or "size" => 5,
                _ => 0
            };
            backendOptions = new CompilerBackendOptions
            {
                Mode = backendMode,
                PluginPath = Path.GetFullPath(backendPluginPath!),
                OutputPath = string.IsNullOrWhiteSpace(backendOutputPath) ? null : Path.GetFullPath(backendOutputPath!),
                RtOutputPath = string.IsNullOrWhiteSpace(backendRtOutputPath) ? null : Path.GetFullPath(backendRtOutputPath!),
                OutputKind = backendOutputKind,
                OptLevel = optLvl,
                VerifyIr = backendVerifyIr,
                Internalize = backendInternalize,
                EmitReflection = backendEmitReflection,
                NoReflection = backendNoReflection,
                IsLibraryBuild = string.Equals(outputType, "lib", StringComparison.OrdinalIgnoreCase),
                EmitRuntime = backendEmitRt,
                Options = backendArgs
            };
        }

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
            verbose,
            moduleVersion,
            backendOptions);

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

    /// <summary>Extracts a non-empty value from a <c>--flag=value</c> token.</summary>
    private static bool TryGetEqValue(string optionToken, out string? value, out string? errorMessage)
    {
        int eq = optionToken.IndexOf('=');
        string name = optionToken[..eq];
        string val = optionToken[(eq + 1)..];
        if (string.IsNullOrEmpty(val))
        {
            value = null;
            errorMessage = $"The {name}= option requires a value.";
            return false;
        }
        value = val;
        errorMessage = null;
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
        writer.WriteLine("  --emit-meta                                               Emit unified Eisho module (.eim: metadata + binary IL) to -o/--output=.");
        writer.WriteLine("  --emit-il                                                 Emit human-readable Eisho IL text (.eil) to -o/--output=.");
        writer.WriteLine("  --backend=<auto|plugin|cli>                               Select backend execution mode (default: isolated unless --backend-plugin= is given).");
        writer.WriteLine("  --backend-plugin=<path>                                   Path to a C-ABI codegen backend plugin shared library.");
        writer.WriteLine("  --backend-arg=<key=value>                                 Opaque option forwarded verbatim to the backend plugin (repeatable).");
        writer.WriteLine("  --emit-obj=<path>                                         Emit native object file directly via the configured backend plugin.");
        writer.WriteLine("  --backend-output=<path>                                   Destination path for backend plugin output.");
        writer.WriteLine("  --backend-output-kind=<object|bitcode|ir>                 Output artifact kind requested from the backend plugin.");
        writer.WriteLine("  --check                                                     Verify syntax and semantics without code generation.");
        writer.WriteLine("  --profile                                                   Print detailed per-stage timing breakdown (I/O, lex, parse, passes, IPC).");
        writer.WriteLine("  --pattern=<pattern>                                         File search pattern for directory inputs (default: '*.mh').");
        writer.WriteLine("  --no-recurse                                                Do not search subdirectories recursively when directory is passed.");
        writer.WriteLine("  --source-paths-stdin                                        Read explicit source paths, one per line, from standard input.");
        writer.WriteLine("  --project-name=<PascalCase>                                 Project identity supplied by the build system.");
        writer.WriteLine("  --module-name=<PascalCase>                                  Symbolic module identity supplied by the build system.");
        writer.WriteLine("  --module-version=<semver>                                   Optional semantic module version emitted into metadata.");
        writer.WriteLine("  --project-directory=<path>                                  Directory watched by the compiler server.");
        writer.WriteLine("  --watch=<path>                                              Arbitrary file or directory watched for cache invalidation (repeatable).");
        writer.WriteLine("  --server-path=<path>                                        Compiler server executable; defaults beside mahoc.");
        writer.WriteLine("  --compiler-package=<path>                                   Compiler package directory or compiler.json manifest.");
        writer.WriteLine("  --shutdown-servers                                          Stop all compiler daemons owned by this user.");
        writer.WriteLine("  -r <spec>, --reference=[export:][Alias=]<path>              Native metadata symbol-table reference.");
        writer.WriteLine("  --reference-protocol=[export:][Alias=]<path>                Canonical compiler protocol metadata table reference.");
        writer.WriteLine("  --reference-compilation=[export:][Alias=]<key>              Upstream cached compilation key owned by maho-server.");
        writer.WriteLine("  --define=<KEY[=VAL]>                                        Define a conditional compilation symbol.");
        writer.WriteLine("  --output-type=<bin|lib>                                     Output artifact kind hint.");
        writer.WriteLine("  --optimization=<level>, -O0..-O3                            Optimization level hint.");
        writer.WriteLine("  --target-os=<os>                                            Optional target OS hint (linux|windows|macos|host).");
        writer.WriteLine("  --target-arch=<arch>                                        Optional target CPU architecture hint (x64|arm64|host).");
        writer.WriteLine("  --global-unsafe[=true|false]                                Allow unsafe operations module-wide.");
        writer.WriteLine("  --entry=<file>                                              Specify the explicit entry point source file.");
        writer.WriteLine("  --alias=<name=target>                                       Define a global type alias (e.g. 'int32=Std.Int32').");
        writer.WriteLine("  --diagnostics[=pretty|text|json]                            Write diagnostics to -o/--output=<file|-> (default: pretty).");
        writer.WriteLine("  -o <file|->, --output=<file|->                              Output destination path (or '-' for stdout).");
        writer.WriteLine("  --color[=auto|always|never]                                 Control ANSI colored diagnostics (bare --color means always).");
        writer.WriteLine("  --verbosity=<none|verbose>                                  Control CLI status output (default: none).");
        writer.WriteLine("  --verbose / --quiet, -q                                     Shorthand for --verbosity=verbose / none.");
        writer.WriteLine("  --diagnostic-paths=<relative|project|full>                  Choose relative (CWD), project-relative, or full paths in diagnostics.");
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
