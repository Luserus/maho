using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Miryo.Protocol;
using Miryo.Build;
using Miryo.Toolchain;

namespace Miryo;


public static partial class MiryoCommandLine
{
    private sealed record MiryoProjectTimings(
        long ConfigTicks,
        long ToolchainTicks,
        long ArgBuildTicks,
        long SpawnTicks,
        long WaitForPipeTicks,
        long PipeReadTicks,
        long ExitWaitTicks,
        long ParseResultTicks,
        long WallTicks);

    private sealed class ProjectCompilationResult
    {
        public bool Success { get; init; }
        public TimeSpan CompileElapsed { get; init; }
        public int ExitCode { get; init; }
        public int ErrorCount { get; init; }
        public int WarningCount { get; init; }
        public int InfoCount { get; init; }
        public string Output { get; init; } = "";
        public string Diagnostics { get; init; } = "";
        public bool LaterStagesNotImplemented { get; init; }
        public string? CompilationKey { get; init; }
        public CompilerProfileReport? Profile { get; init; }
        public MiryoProjectTimings? MiryoTimings { get; init; }
    }

    /// <summary>
    /// Appends compiler CLI options, defines, target hints, global aliases, and resolved upstream module references
    /// for <paramref name="project"/> into <paramref name="mahocArgs"/>.
    /// </summary>
    private static void AppendProjectCompilerArgs(
        List<string> mahocArgs,
        MahoProject project,
        IReadOnlyDictionary<string, string>? compiledKeysByProjectFile = null,
        IReadOnlyDictionary<string, MahoProject>? knownProjects = null,
        string? emitMetaPath = null,
        string? emitIlPath = null)
    {
        if (project.EntryFile is not null)
            mahocArgs.Add($"--entry={project.EntryFile}");

        mahocArgs.Add($"--implicit-toplevel={(project.ImplicitTopLevel ? "true" : "false")}");
        mahocArgs.Add($"--allow-managed={(project.AllowManaged ? "true" : "false")}");

        if (project.GlobalUnsafeEnabled)
            mahocArgs.Add("--global-unsafe=true");

        if (project.WarningsAsErrors)
            mahocArgs.Add("--warnings-as-errors");

        mahocArgs.Add($"--output-type={(project.OutputType == MahoOutputType.Lib ? "lib" : "bin")}");

        if (!string.IsNullOrWhiteSpace(project.Optimization))
            mahocArgs.Add($"--optimization={project.Optimization}");

        if (!string.IsNullOrWhiteSpace(project.TargetOS))
            mahocArgs.Add($"--target-os={project.TargetOS}");

        if (!string.IsNullOrWhiteSpace(project.TargetArch))
            mahocArgs.Add($"--target-arch={project.TargetArch}");

        foreach (string def in project.Defines)
        {
            if (!string.IsNullOrWhiteSpace(def))
                mahocArgs.Add($"--define={def}");
        }

        foreach (var (aliasName, target) in project.GlobalAliases)
            mahocArgs.Add($"--alias={aliasName}={target}");

        foreach (var refEntry in EnumerateEffectiveReferences(project))
        {
            string resolvedPath = MiryoBuildSystem.ResolveProjectReferencePath(project.ProjectDirectory, refEntry.Path);
            if (compiledKeysByProjectFile is not null && compiledKeysByProjectFile.TryGetValue(resolvedPath, out string? compKey))
            {
                mahocArgs.Add($"--reference-compilation={new CompilerModuleReference(CompilerReferenceKind.CachedCompilation, compKey, refEntry.Alias, refEntry.Export).FormatSpec()}");
            }
            else if (string.Equals(Path.GetExtension(resolvedPath), ".mhmeta", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Path.GetExtension(resolvedPath), ".eim", StringComparison.OrdinalIgnoreCase))
            {
                mahocArgs.Add($"--reference={new CompilerModuleReference(CompilerReferenceKind.NativeMetadata, resolvedPath, refEntry.Alias, refEntry.Export).FormatSpec()}");
            }
            else if (string.Equals(Path.GetExtension(resolvedPath), ".mhproto", StringComparison.OrdinalIgnoreCase))
            {
                mahocArgs.Add($"--reference-protocol={new CompilerModuleReference(CompilerReferenceKind.ProtocolMetadata, resolvedPath, refEntry.Alias, refEntry.Export).FormatSpec()}");
            }
        }

        foreach (string extraArg in project.CompilerArgs)
            mahocArgs.Add(extraArg);

        AppendProjectEmitArgs(mahocArgs, project);

        mahocArgs.Add($"--project-name={project.ProjectName}");
        mahocArgs.Add($"--module-name={project.ProjectName}");
        if (!string.IsNullOrWhiteSpace(project.Version))
            mahocArgs.Add($"--module-version={project.Version}");
        mahocArgs.Add($"--project-directory={project.ProjectDirectory}");
        foreach (string watchPath in CollectProjectWatchPaths(project, knownProjects))
            mahocArgs.Add($"--watch={watchPath}");
    }

    /// <summary>Forwards explicitly configured Eisho emit/metadata/accelerator manifest options to <c>mahoc</c>.</summary>
    private static void AppendProjectEmitArgs(List<string> mahocArgs, MahoProject project)
    {
        var cfg = project.EmitConfiguration;
        if (cfg.Emit is null && cfg.Embed is null && cfg.Split is null && cfg.Debug is null && cfg.Metadata is null)
            return;

        if (cfg.Metadata?.Preset is { } preset)
        {
            string presetStr = preset switch
            {
                MiryoMetadataPreset.Minimal => "minimal",
                MiryoMetadataPreset.AotReflect => "aot-reflect",
                MiryoMetadataPreset.AotJit => "aot-jit",
                MiryoMetadataPreset.Portable => "portable",
                MiryoMetadataPreset.Dev => "dev",
                _ => "dev"
            };
            mahocArgs.Add($"--emit-preset={presetStr}");
        }

        if (cfg.Emit is { } emit)
            mahocArgs.Add($"--emit={emit.ToString().ToLowerInvariant()}");

        var resolved = project.EmitOptions;
        if (cfg.Embed is not null)
        {
            if (resolved.EmbedMeta) mahocArgs.Add("--embed-meta");
            if (resolved.EmbedIl) mahocArgs.Add("--embed-il");
            if (resolved.EmbedDebug) mahocArgs.Add("--embed-debug");
        }
        if (cfg.Split is not null)
        {
            if (resolved.SplitDebug) mahocArgs.Add("--split-debug");
            if (resolved.SplitExtensions) mahocArgs.Add("--split-ext");
        }
        if (cfg.Debug is { } dbg)
            mahocArgs.Add($"--debug-info={dbg.ToString().ToLowerInvariant()}");

        if (cfg.Metadata is { } meta)
        {
            if (meta.Visibility is { } vis) mahocArgs.Add($"--meta-visibility={vis.ToString().ToLowerInvariant()}");
            if (meta.Monomorphs is { } mono) mahocArgs.Add($"--meta-monomorphs={mono.ToString().ToLowerInvariant()}");
            if (meta.OpenGenerics is { } openGen) mahocArgs.Add($"--meta-open-generics={openGen.ToString().ToLowerInvariant()}");
            if (meta.Attributes is { } attrs) mahocArgs.Add($"--meta-attrs={attrs.ToString().ToLowerInvariant()}");
            if (meta.MangledNames is { } mangled) mahocArgs.Add($"--meta-mangled-names={mangled.ToString().ToLowerInvariant()}");
            if (meta.ConstValues is { } consts) mahocArgs.Add($"--meta-const-values={consts.ToString().ToLowerInvariant()}");
            if (meta.Compression is { } comp) mahocArgs.Add($"--meta-compress={comp.ToString().ToLowerInvariant()}");
            if (meta.ParamNames is { } paramNames) mahocArgs.Add($"--meta-param-names={(paramNames ? "true" : "false")}");
            if (meta.Intrinsics is { } intrinsics) mahocArgs.Add($"--meta-intrinsics={(intrinsics ? "true" : "false")}");
            if (meta.Deterministic is { } det) mahocArgs.Add($"--meta-deterministic={(det ? "true" : "false")}");
            if (meta.Accelerators is { } acc)
            {
                if (acc.NamespaceIndex is { } ns) mahocArgs.Add($"--meta-ns-index={(ns ? "true" : "false")}");
                if (acc.LinearizedBases is { } lb) mahocArgs.Add($"--meta-linearized-bases={(lb ? "true" : "false")}");
                if (acc.TypeLayouts is { } tl) mahocArgs.Add($"--meta-type-layouts={(tl ? "true" : "false")}");
                if (acc.FieldLayouts is { } fl) mahocArgs.Add($"--meta-field-layouts={(fl ? "true" : "false")}");
                if (acc.VTables is { } vt) mahocArgs.Add($"--meta-vtables={(vt ? "true" : "false")}");
                if (acc.OwnershipSummaries is { } os) mahocArgs.Add($"--meta-ownership={(os ? "true" : "false")}");
            }
        }
    }

    private readonly record struct BatchSessionKey(
        string MahocPath,
        string? ServerPath,
        string? CompilerPackagePath,
        string ToolchainVersion,
        string CompilerArgsKey,
        bool CheckOnly,
        bool StopAtIl,
        bool ShowTimings,
        bool UseColors,
        bool UseRelativePaths,
        bool AllowManaged,
        bool GlobalUnsafeEnabled,
        bool WarningsAsErrors,
        string? TargetOS,
        string? TargetArch,
        string? Optimization,
        string DefinesKey)
    {
        public static BatchSessionKey Create(
            string mahocPath,
            string? serverPath,
            string? compilerPackagePath,
            string toolchainVersion,
            MahoProject project,
            bool checkOnly,
            bool stopAtIl,
            bool showTimings,
            bool useColors,
            bool useRelativePaths) => new(
                mahocPath,
                serverPath,
                compilerPackagePath,
                toolchainVersion,
                string.Join('\0', project.CompilerArgs),
                checkOnly,
                stopAtIl,
                showTimings,
                useColors,
                useRelativePaths,
                project.AllowManaged,
                project.GlobalUnsafeEnabled,
                project.WarningsAsErrors,
                project.TargetOS,
                project.TargetArch,
                project.Optimization,
                string.Join('\0', project.Defines));
    }

    private sealed class MahocBatchSession : IDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly Process process;
        private readonly StreamWriter stdinWriter;
        private readonly StreamReader pipeReader;
        private readonly Task<string> stderrTask;
        private readonly Task readLoop;
        private readonly object writeLock = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource<MahocBatchJobResponse>> pending = new();
        private int nextJobId;
        private int disposed;

        private MahocBatchSession(NamedPipeServerStream pipe, Process process, StreamReader pipeReader)
        {
            this.pipe = pipe;
            this.process = process;
            stdinWriter = process.StandardInput;
            this.pipeReader = pipeReader;
            stderrTask = process.StandardError.ReadToEndAsync();
            readLoop = Task.Run(ReadResponsesLoop);
        }

        public static MahocBatchSession? TryStart(string mahocPath)
        {
            string pipeName = $"miryo-batch-{Guid.NewGuid():N}";
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            try
            {
                var psi = MiryoConfiguration.CreateProcessStartInfo(mahocPath, ["--batch", $"--result-pipe={pipeName}"]);
                psi.RedirectStandardInput = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                var proc = Process.Start(psi);
                if (proc is null)
                {
                    pipe.Dispose();
                    return null;
                }

                // Drain stdout asynchronously so it can never block the batch process.
                _ = proc.StandardOutput.ReadToEndAsync();

                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                Task connect = pipe.WaitForConnectionAsync(cts.Token);
                Task exit = proc.WaitForExitAsync();
                if (Task.WhenAny(connect, exit).GetAwaiter().GetResult() == exit)
                {
                    proc.Dispose();
                    pipe.Dispose();
                    return null;
                }
                connect.GetAwaiter().GetResult();
                var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                return new MahocBatchSession(pipe, proc, reader);
            }
            catch
            {
                pipe.Dispose();
                return null;
            }
        }

        private void ReadResponsesLoop()
        {
            try
            {
                string? line;
                while ((line = pipeReader.ReadLine()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    var resp = JsonSerializer.Deserialize(line, MiryoCompactJsonContext.Default.MahocBatchJobResponse);
                    if (resp is not null && pending.TryRemove(resp.Id, out var tcs))
                        tcs.TrySetResult(resp);
                }
            }
            catch (Exception ex)
            {
                FailAllPending(ex);
                return;
            }

            FailAllPending(new IOException("mahoc --batch exited unexpectedly before completing all jobs."));
        }

        private void FailAllPending(Exception ex)
        {
            foreach (var kv in pending)
            {
                if (pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(ex);
            }
        }

        public MahocBatchJobResponse Execute(string[] args, string[] sourcePaths)
        {
            int id = System.Threading.Interlocked.Increment(ref nextJobId);
            var tcs = new TaskCompletionSource<MahocBatchJobResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = tcs;

            string json = JsonSerializer.Serialize(new MahocBatchJobRequest(id, args, sourcePaths), MiryoCompactJsonContext.Default.MahocBatchJobRequest);
            try
            {
                lock (writeLock)
                {
                    stdinWriter.WriteLine(json);
                    stdinWriter.Flush();
                }
            }
            catch (Exception ex)
            {
                pending.TryRemove(id, out _);
                throw new IOException($"Failed to submit job to mahoc --batch: {ex.Message}", ex);
            }

            return tcs.Task.GetAwaiter().GetResult();
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0)
                return;

            try { stdinWriter.Close(); } catch { }
            try { readLoop.Wait(5000); } catch { }
            try { process.WaitForExit(5000); } catch { }
            try { pipeReader.Dispose(); } catch { }
            try { pipe.Dispose(); } catch { }
            try { process.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Submits a single isolated project job to a running <see cref="MahocBatchSession"/>.
    /// </summary>
    private static ProjectCompilationResult CompileProjectInBatch(
        MahocBatchSession session,
        MahoProject project,
        string outputDir,
        bool checkOnly,
        bool stopAtIl,
        bool showTimings,
        bool useColors,
        bool useRelativePaths,
        string? serverPath,
        string? compilerPackagePath,
        IReadOnlyDictionary<string, string>? compiledKeysByProjectFile = null,
        IReadOnlyDictionary<string, MahoProject>? knownProjects = null,
        string? emitMetaPath = null,
        string? emitIlPath = null)
    {
        var compileTimer = Stopwatch.StartNew();
        var mahocArgs = new List<string>
        {
            $"--color={(useColors ? "always" : "never")}",
            $"--diagnostic-paths={(useRelativePaths ? "relative" : "full")}"
        };

        if (checkOnly)
            mahocArgs.Add("--check");
        else if (emitIlPath is not null || stopAtIl)
            mahocArgs.Add("--emit-il");

        if (emitMetaPath is not null)
            mahocArgs.Add("--emit-meta");

        if (showTimings)
            mahocArgs.Add("--profile");

        string effectiveOutputDir = emitMetaPath ?? emitIlPath ?? outputDir;
        mahocArgs.Add("-o");
        mahocArgs.Add(effectiveOutputDir);

        AppendProjectCompilerArgs(mahocArgs, project, compiledKeysByProjectFile, knownProjects);

        if (serverPath is not null)
            mahocArgs.Add($"--server-path={serverPath}");

        if (compilerPackagePath is not null)
            mahocArgs.Add($"--compiler-package={compilerPackagePath}");

        long argBuildTicks = compileTimer.Elapsed.Ticks;
        var stepTimer = Stopwatch.StartNew();
        MahocBatchJobResponse response = session.Execute([.. mahocArgs], [.. project.SourceFiles]);
        long waitTicks = stepTimer.Elapsed.Ticks;
        compileTimer.Stop();

        var s = response.Summary;
        bool laterStagesNotImplemented = s.PipelineError?.Contains("lowering and code-generation", StringComparison.OrdinalIgnoreCase) == true;
        MiryoProjectTimings? miryoTimings = showTimings
            ? new MiryoProjectTimings(
                ConfigTicks: 0,
                ToolchainTicks: 0,
                ArgBuildTicks: argBuildTicks,
                SpawnTicks: 0,
                WaitForPipeTicks: waitTicks,
                PipeReadTicks: 0,
                ExitWaitTicks: 0,
                ParseResultTicks: 0,
                WallTicks: compileTimer.Elapsed.Ticks)
            : null;

        return new ProjectCompilationResult
        {
            Success = !s.HasErrors && response.ExitCode == 0,
            CompileElapsed = TimeSpan.FromTicks(s.ElapsedTicks),
            ExitCode = response.ExitCode,
            ErrorCount = s.ErrorCount,
            WarningCount = s.WarningCount,
            InfoCount = s.InfoCount,
            Output = string.Empty,
            Diagnostics = response.Diagnostics,
            LaterStagesNotImplemented = laterStagesNotImplemented,
            CompilationKey = s.CompilationKey,
            Profile = s.Profile,
            MiryoTimings = miryoTimings
        };
    }

    /// <summary>
    /// Invokes <c>mahoc</c> for a single workspace project, streaming source paths via stdin and reading
    /// structured compilation metrics from a named result pipe.
    /// </summary>
    private static ProjectCompilationResult CompileProject(
        string mahocPath,
        MahoProject project,
        string outputDir,
        bool checkOnly,
        bool stopAtIl,
        bool showTimings,
        bool useColors,
        bool useRelativePaths,
        string? serverPath,
        string? compilerPackagePath,
        IReadOnlyDictionary<string, string>? compiledKeysByProjectFile = null,
        IReadOnlyDictionary<string, MahoProject>? knownProjects = null,
        string? emitMetaPath = null,
        string? emitIlPath = null)
    {
        var compileTimer = Stopwatch.StartNew();
        long argBuildTicks = 0;

        var mahocArgs = new List<string>
        {
            $"--color={(useColors ? "always" : "never")}",
            $"--diagnostic-paths={(useRelativePaths ? "relative" : "full")}"
        };

        if (checkOnly)
            mahocArgs.Add("--check");
        else if (emitIlPath is not null || stopAtIl)
            mahocArgs.Add("--emit-il");

        if (emitMetaPath is not null)
            mahocArgs.Add("--emit-meta");

        if (showTimings)
            mahocArgs.Add("--profile");

        string effectiveOutputDir = emitMetaPath ?? emitIlPath ?? outputDir;
        mahocArgs.Add("-o");
        mahocArgs.Add(effectiveOutputDir);

        AppendProjectCompilerArgs(mahocArgs, project, compiledKeysByProjectFile, knownProjects);
        mahocArgs.Add("--source-paths-stdin");

        if (serverPath is not null)
            mahocArgs.Add($"--server-path={serverPath}");

        if (compilerPackagePath is not null)
            mahocArgs.Add($"--compiler-package={compilerPackagePath}");

        var psi = MiryoConfiguration.CreateProcessStartInfo(mahocPath, mahocArgs);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;

        string resultPipeName = $"miryo-result-{Guid.NewGuid():N}";
        psi.ArgumentList.Add($"--result-pipe={resultPipeName}");
        argBuildTicks = compileTimer.Elapsed.Ticks;

        var stepTimer = Stopwatch.StartNew();

        using var resultPipe = new NamedPipeServerStream(resultPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var process = Process.Start(psi);

        if (process is null)
        {
            compileTimer.Stop();
            return new ProjectCompilationResult
            {
                Success = false,
                CompileElapsed = compileTimer.Elapsed,
                ExitCode = 1,
                ErrorCount = 1,
                Diagnostics = "error: failed to launch 'mahoc' process."
            };
        }

        foreach (string sourcePath in project.SourceFiles)
            process.StandardInput.WriteLine(sourcePath);
        process.StandardInput.Close();
        long spawnTicks = stepTimer.Elapsed.Ticks;

        stepTimer.Restart();
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var diagnosticsTask = process.StandardError.ReadToEndAsync();
        using var pipeTimeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
        Task pipeConnection = resultPipe.WaitForConnectionAsync(pipeTimeout.Token);
        Task processExit = process.WaitForExitAsync();

        if (Task.WhenAny(pipeConnection, processExit).GetAwaiter().GetResult() == processExit)
        {
            string compilerDiagnostics = diagnosticsTask.GetAwaiter().GetResult();
            return new ProjectCompilationResult
            {
                Success = false,
                CompileElapsed = compileTimer.Elapsed,
                ExitCode = process.ExitCode != 0 ? process.ExitCode : 1,
                ErrorCount = 1,
                Diagnostics = $"error: mahoc exited before writing its result pipe (exit code {process.ExitCode}). {compilerDiagnostics}".TrimEnd()
            };
        }
        long waitForPipeTicks = stepTimer.Elapsed.Ticks;

        stepTimer.Restart();
        pipeConnection.GetAwaiter().GetResult();
        using var resultReader = new StreamReader(resultPipe, Encoding.UTF8, leaveOpen: true);
        string resultJson = resultReader.ReadToEnd();
        long pipeReadTicks = stepTimer.Elapsed.Ticks;

        stepTimer.Restart();
        process.WaitForExit();
        string compilerOutput = outputTask.GetAwaiter().GetResult();
        string diagnostics = diagnosticsTask.GetAwaiter().GetResult();
        long exitWaitTicks = stepTimer.Elapsed.Ticks;

        stepTimer.Restart();
        long elapsedTicks = compileTimer.Elapsed.Ticks;
        bool hasErrors = process.ExitCode != 0;
        int errorCount = hasErrors ? 1 : 0;
        int warningCount = 0;
        int infoCount = 0;
        bool laterStagesNotImplemented = false;
        string? compilationKey = null;
        CompilerProfileReport? profileReport = null;

        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            using JsonDocument result = JsonDocument.Parse(resultJson);
            var root = result.RootElement;

            if (root.TryGetProperty("elapsedTicks", out JsonElement ticks))
                elapsedTicks = ticks.GetInt64();

            if (root.TryGetProperty("hasErrors", out JsonElement errors))
                hasErrors = errors.GetBoolean();

            if (root.TryGetProperty("errorCount", out JsonElement ec))
                errorCount = ec.GetInt32();
            else if (hasErrors)
                errorCount = Math.Max(1, errorCount);

            if (root.TryGetProperty("warningCount", out JsonElement wc))
                warningCount = wc.GetInt32();

            if (root.TryGetProperty("infoCount", out JsonElement ic))
                infoCount = ic.GetInt32();

            if (root.TryGetProperty("compilationKey", out JsonElement ck) && ck.ValueKind == JsonValueKind.String)
                compilationKey = ck.GetString();

            laterStagesNotImplemented = root.TryGetProperty("pipelineError", out JsonElement pipeline) &&
                pipeline.ValueKind == JsonValueKind.String &&
                pipeline.GetString()?.Contains("lowering and code-generation", StringComparison.OrdinalIgnoreCase) == true;

            if (root.TryGetProperty("profile", out JsonElement profElem) && profElem.ValueKind == JsonValueKind.Object)
            {
                var parsed = JsonSerializer.Deserialize(profElem.GetRawText(), MiryoJsonContext.Default.CompilerProfileReport);
                if (parsed is not null)
                    profileReport = parsed with { ResultPipeTicks = pipeReadTicks };
            }
        }
        long parseResultTicks = stepTimer.Elapsed.Ticks;
        compileTimer.Stop();

        MiryoProjectTimings? miryoTimings = showTimings
            ? new MiryoProjectTimings(
                ConfigTicks: 0,
                ToolchainTicks: 0,
                ArgBuildTicks: argBuildTicks,
                SpawnTicks: spawnTicks,
                WaitForPipeTicks: waitForPipeTicks,
                PipeReadTicks: pipeReadTicks,
                ExitWaitTicks: exitWaitTicks,
                ParseResultTicks: parseResultTicks,
                WallTicks: compileTimer.Elapsed.Ticks)
            : null;

        return new ProjectCompilationResult
        {
            Success = !hasErrors && process.ExitCode == 0,
            CompileElapsed = TimeSpan.FromTicks(elapsedTicks),
            ExitCode = process.ExitCode,
            ErrorCount = errorCount,
            WarningCount = warningCount,
            InfoCount = infoCount,
            Output = compilerOutput,
            Diagnostics = diagnostics,
            LaterStagesNotImplemented = laterStagesNotImplemented,
            CompilationKey = compilationKey,
            Profile = profileReport,
            MiryoTimings = miryoTimings
        };
    }

    /// <summary> Executes the <c>miryo compile</c> command by forwarding raw arguments directly to <c>mahoc</c>. </summary>
    private static int ExecuteCompile(MiryoInvocation invocation, IToolchainManager toolchain, TextWriter stdout, TextWriter stderr)
    {
        string? colorMode = invocation.ColorMode ?? ExtractColorMode(invocation.Arguments);
        bool useColors = ShouldUseColors(colorMode);
        string? mahocPath = toolchain.FindTool("mahoc", invocation.TargetVersion);

        if (mahocPath is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: could not locate 'mahoc' compiler executable for version {invocation.TargetVersion}.");
            return 1;
        }

        string[] mahocArgs = invocation.Arguments;
        if (invocation.ProfileMode != MiryoProfileMode.None && !mahocArgs.Contains("--profile", StringComparer.OrdinalIgnoreCase))
            mahocArgs = [.. mahocArgs, "--profile"];

        var psi = MiryoConfiguration.CreateProcessStartInfo(mahocPath, mahocArgs);
        psi.RedirectStandardOutput = false;
        psi.RedirectStandardError = false;

        using var process = Process.Start(psi);

        if (process is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to start mahoc process.");
            return 1;
        }

        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary> Executes the <c>miryo run</c> command, building the target project before attempting execution. </summary>
    private static int ExecuteRun(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        MiryoInvocation? invocation = null,
        IToolchainManager? toolchain = null)
    {
        // Split args before and after "--"
        string[] buildArgs;
        string[] runtimeArgs;

        int dashDashIdx = Array.IndexOf(args, "--");

        if (dashDashIdx >= 0)
        {
            buildArgs = args[..dashDashIdx];
            runtimeArgs = args[(dashDashIdx + 1)..];
        }
        else
        {
            buildArgs = args;
            runtimeArgs = [];
        }

        string? colorMode = invocation?.ColorMode ?? ExtractColorMode(args);
        bool useColors = ShouldUseColors(colorMode);

        string? targetPath = null;
        string? projectArg = null;
        string? profileArg = null;
        string? outputDir = null;
        bool? explicitRelease = null;

        for (int i = 0; i < buildArgs.Length; i++)
        {
            if (buildArgs[i] is "--project" or "--profile" or "--output")
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: option '{buildArgs[i]}' requires '=' syntax (use {buildArgs[i]}=<value>).");
                return 1;
            }
            if (buildArgs[i] == "-p" && i + 1 < buildArgs.Length)
            {
                projectArg = buildArgs[i + 1];
                i++;
            }
            else if (buildArgs[i].StartsWith("--project=", StringComparison.OrdinalIgnoreCase))
            {
                projectArg = buildArgs[i][(buildArgs[i].IndexOf('=') + 1)..];
            }
            else if (buildArgs[i].StartsWith("--profile=", StringComparison.OrdinalIgnoreCase))
            {
                profileArg = buildArgs[i][(buildArgs[i].IndexOf('=') + 1)..];
            }
            else if (buildArgs[i] == "-o" && i + 1 < buildArgs.Length)
            {
                outputDir = buildArgs[i + 1];
                i++;
            }
            else if (buildArgs[i].StartsWith("--output=", StringComparison.OrdinalIgnoreCase))
            {
                outputDir = buildArgs[i][(buildArgs[i].IndexOf('=') + 1)..];
            }
            else if (buildArgs[i] == "--release")
            {
                explicitRelease = true;
            }
            else if (buildArgs[i] == "--debug")
            {
                explicitRelease = false;
            }
            else if (!buildArgs[i].StartsWith('-') && targetPath is null)
            {
                targetPath = buildArgs[i];
            }
        }

        bool isRelease = explicitRelease ?? string.Equals(profileArg, "release", StringComparison.OrdinalIgnoreCase);
        bool hasExplicitCliVersion = invocation is not null &&
            (invocation.Properties.ContainsKey("v") || invocation.Properties.ContainsKey("version"));
        string defaultRuntimeVer = hasExplicitCliVersion
            ? invocation!.TargetVersion
            : (toolchain?.ActiveVersion ?? ToolchainVersion);

        MahoProject? runProject = null;
        MiryoWorkspace? runWorkspace = null;

        targetPath ??= Directory.GetCurrentDirectory();
        if (Directory.Exists(targetPath) || File.Exists(targetPath))
        {
            var wsOrProj = MiryoBuildSystem.FindWorkspaceOrProject(targetPath);
            if (wsOrProj is { IsWorkspace: true } wsInfo)
            {
                MiryoWorkspace ws;
                try
                {
                    ws = MiryoBuildSystem.LoadWorkspace(wsInfo.FilePath, profileArg);
                    runWorkspace = ws;
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: failed to load workspace '{FormatDisplayPath(wsInfo.FilePath, invocation)}': {ex.Message}");
                    return 1;
                }

                if (string.IsNullOrWhiteSpace(projectArg))
                {
                    if (ws.Configuration.Default.Length == 1)
                    {
                        projectArg = ws.Configuration.Default[0];
                    }
                    else if (ws.Projects.Count == 1)
                    {
                        projectArg = ws.Projects[0].ProjectName;
                    }
                    else
                    {
                        var binProjects = ws.Projects.Where(p => p.OutputType == MahoOutputType.Bin).ToList();
                        if (binProjects.Count == 1)
                        {
                            projectArg = binProjects[0].ProjectName;
                        }
                        else if (binProjects.Count == 0)
                        {
                            stderr.WriteLine($"{FormatError("error", useColors)}: workspace '{ws.Name}' contains no executable ('OutputType: bin') projects to run.");
                            return 1;
                        }
                        else
                        {
                            stderr.WriteLine($"{FormatError("error", useColors)}: workspace '{ws.Name}' contains multiple executable projects ({string.Join(", ", binProjects.Select(p => p.ProjectName))}). Specify which project to run using '-p <project_name>'.");
                            return 1;
                        }
                    }

                    buildArgs = [.. buildArgs, "-p", projectArg];
                }

                ws.ProjectsByName.TryGetValue(projectArg, out runProject);
            }
            else if (wsOrProj is { IsWorkspace: false } projInfo)
            {
                try
                {
                    runProject = MiryoBuildSystem.LoadProject(projInfo.FilePath);
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: failed to load project '{FormatDisplayPath(projInfo.FilePath, invocation)}': {ex.Message}");
                    return 1;
                }
            }
        }

        int buildExit = ExecuteBuild(buildArgs, stdout, stderr, checkOnly: false, invocation: invocation, toolchain: toolchain, defaultVerbosity: MiryoVerbosity.None);

        if (buildExit != 0)
            return buildExit;

        if (runProject is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: run {FormatFailed("failed", useColors)}: could not locate built executable project.");
            return 1;
        }

        if (runProject.OutputType != MahoOutputType.Bin)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: project '{runProject.ProjectName}' is a library and cannot be executed.");
            return 1;
        }

        string baseBinDir = runProject.BinDirectory ?? runWorkspace?.BinDirectory ?? Path.Combine(runProject.ProjectDirectory, "bin");
        string artifactDir = outputDir is not null
            ? Path.GetFullPath(outputDir)
            : Path.Combine(baseBinDir, GetBuildBinSubdir(isRelease));
        string exePath = MiryoNativeLinker.GetArtifactPath(artifactDir, runProject.ProjectName, runProject.Configuration.ArtifactName);

        if (!File.Exists(exePath))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: run {FormatFailed("failed", useColors)}: compiled binary not found at '{FormatDisplayPath(exePath, invocation)}'.");
            return 1;
        }

        if (invocation?.Verbosity == MiryoVerbosity.Verbose)
            stdout.WriteLine();
        stdout.Flush();

        try
        {
            bool inheritStdIo = ReferenceEquals(stdout, Console.Out) && ReferenceEquals(stderr, Console.Error);
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = Directory.GetCurrentDirectory(),
                UseShellExecute = false,
                RedirectStandardOutput = !inheritStdIo,
                RedirectStandardError = !inheritStdIo
            };
            foreach (string rArg in runtimeArgs)
                psi.ArgumentList.Add(rArg);

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to start '{FormatDisplayPath(exePath, invocation)}'.");
                return 1;
            }

            if (!inheritStdIo)
            {
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                Task.WhenAll(outTask, errTask).GetAwaiter().GetResult();
                stdout.Write(outTask.GetAwaiter().GetResult());
                stderr.Write(errTask.GetAwaiter().GetResult());
                stdout.Flush();
                stderr.Flush();
            }

            proc.WaitForExit();
            return proc.ExitCode;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed executing '{FormatDisplayPath(exePath, invocation)}': {ex.Message}");
            return 1;
        }
    }

    /// <summary> Executes the <c>miryo test</c> command by running a check-only build for the target. </summary>
    private static int ExecuteTest(MiryoInvocation invocation, IToolchainManager toolchain, TextWriter stdout, TextWriter stderr)
    {
        if (invocation.Verbosity == MiryoVerbosity.Verbose)
            stdout.WriteLine($"Running tests with toolchain v{invocation.TargetVersion}...");
        return ExecuteBuild(invocation.Arguments, stdout, stderr, checkOnly: true, invocation: invocation, toolchain: toolchain, defaultVerbosity: MiryoVerbosity.None);
    }

    /// <summary> Executes the <c>miryo ls</c> command in either stdio LSP server mode or one-shot query mode. </summary>
    private static int ExecuteLs(MiryoInvocation invocation, IToolchainManager toolchain, TextWriter stdout, TextWriter stderr)
    {
        string? colorMode = invocation.ColorMode ?? ExtractColorMode(invocation.Arguments);
        bool useColors = ShouldUseColors(colorMode);
        string mahoHome = (toolchain as LocalToolchainManager)?.MahoHome ?? MahoPaths.GetMahoHome();

        bool stdio = false;
        bool jsonOutput = false;
        bool applyEdits = false;
        bool showHelp = false;
        var positional = new List<string>();

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];
            switch (arg)
            {
                case "--stdio":
                    stdio = true;
                    break;
                case "--json":
                    jsonOutput = true;
                    break;
                case "--apply":
                    applyEdits = true;
                    break;
                case "-h" or "--help" or "help":
                    showHelp = true;
                    break;
                case "--color":
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    break;
                case "--config":
                    stderr.WriteLine($"{FormatError("error", useColors)}: option '--config' requires '=' syntax (use --config=<path>).");
                    return 1;
                case string cfg when cfg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: unknown option '{arg}' for 'miryo ls'.");
                        return 1;
                    }
                    positional.Add(arg);
                    break;
            }
        }

        if (showHelp)
        {
            PrintLsUsage(stdout);
            return 0;
        }

        if (stdio || (positional.Count == 0 && Console.IsInputRedirected))
            return RunLspStdioSession(invocation.TargetVersion, mahoHome);

        if (positional.Count == 0)
        {
            PrintLsUsage(stdout);
            return 0;
        }

        string first = positional[0].ToLowerInvariant();
        if (first is "shutdown" or "restart")
        {
            string? ver = positional.Count >= 2 ? positional[1] : null;
            return ExecuteServerLifecycle(first, ver, colorMode, stdout, stderr, toolchain);
        }
        if (first == "stdio")
            return RunLspStdioSession(invocation.TargetVersion, mahoHome);

        return ExecuteOneShotLsQuery(invocation.TargetVersion, mahoHome, positional, jsonOutput, applyEdits, useColors, stdout, stderr);
    }

    /// <summary> Resolves a source file's project context and prints compact JSON to stdout for <c>server-manager lsp</c>. </summary>
    private static int ExecuteResolveContext(string[] args, string defaultVersion, TextWriter stdout)
    {
        string? filePath = null;
        string version = defaultVersion;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--version=", StringComparison.OrdinalIgnoreCase))
                version = args[i][(args[i].IndexOf('=') + 1)..];
            else if (!args[i].StartsWith('-') && filePath is null)
                filePath = args[i];
        }

        if (string.IsNullOrWhiteSpace(filePath))
            return 1;

        var ctx = ResolveProjectContextForFile(filePath, version);
        if (ctx is not null)
            stdout.WriteLine(JsonSerializer.Serialize(ctx, Miryo.Toolchain.MiryoCompactJsonContext.Default.CompilerProjectContext));
        return 0;
    }

    /// <summary> Runs the JSON-RPC 2.0 LSP stdio session through <c>server-manager</c>. </summary>
    private static int RunLspStdioSession(string targetVersion, string mahoHome)
    {
        string? serverManager = MahoPaths.FindServerManager();
        if (serverManager is null)
            return 1;

        var smArgs = new List<string> { "lsp", $"--version={targetVersion}" };
        if (!string.IsNullOrWhiteSpace(mahoHome))
            smArgs.Add($"--maho-home={mahoHome}");
        if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
            smArgs.Add($"--context-cmd={Environment.ProcessPath}");

        var psi = MiryoConfiguration.CreateProcessStartInfo(serverManager, smArgs);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = false;
        psi.RedirectStandardOutput = false;
        psi.RedirectStandardError = false;

        using var process = Process.Start(psi);
        if (process is null)
            return 1;

        process.WaitForExit();
        return process.ExitCode;
    }

    /// <summary>
    /// Dispatches a single CLI language-server query (such as hover, definition, or diagnostics)
    /// to <c>maho-server</c> and writes the JSON result to <paramref name="stdout"/>.
    /// </summary>
    private static int ExecuteOneShotLsQuery(
        string targetVersion,
        string mahoHome,
        List<string> positional,
        bool jsonOutput,
        bool applyEdits,
        bool useColors,
        TextWriter stdout,
        TextWriter stderr)
    {
        string sub = positional[0].ToLowerInvariant();
        string? lspMethod = sub switch
        {
            "semantic-tokens" or "tokens" => "textDocument/semanticTokens",
            "hover" => "textDocument/hover",
            "definition" or "def" => "textDocument/definition",
            "references" or "refs" => "textDocument/references",
            "prepare-rename" => "textDocument/prepareRename",
            "rename" => "textDocument/rename",
            "symbols" or "document-symbols" => "textDocument/documentSymbol",
            "codelens" or "code-lens" => "textDocument/codeLens",
            "completion" or "completions" => "textDocument/completion",
            "signature" or "signature-help" => "textDocument/signatureHelp",
            "diagnostics" or "check" => "tooling/analyze",
            _ => null
        };

        if (lspMethod is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: unknown ls subcommand '{positional[0]}'.");
            PrintLsUsage(stderr);
            return 1;
        }

        if (positional.Count < 2)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: '{positional[0]}' requires a <file> argument.");
            return 1;
        }

        string filePath = Path.GetFullPath(positional[1]);
        if (!File.Exists(filePath))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: source file not found: {filePath}");
            return 1;
        }

        int line = 1;
        int col = 1;
        if (positional.Count >= 4)
        {
            if (!int.TryParse(positional[2], out line) || line < 1 ||
                !int.TryParse(positional[3], out col) || col < 1)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: line and column must be positive 1-based integers.");
                return 1;
            }
        }

        var ctx = ResolveProjectContextForFile(filePath, targetVersion);
        string rootDir = ctx?.RootDirectory ?? Path.GetDirectoryName(filePath) ?? Directory.GetCurrentDirectory();
        string projName = ctx?.ProjectName ?? Path.GetFileNameWithoutExtension(filePath);
        string modName = ctx?.ModuleName ?? projName;
        string[] sourcePaths = ctx?.SourcePaths ?? [filePath];
        var compOpts = ctx?.Options ?? new CompilerOptions
        {
            EntryFile = filePath,
            ImplicitTopLevel = true,
            AllowManaged = true,
            RootDirectory = rootDir
        };

        var request = new CompilerToolingRequest(
            CompilerProtocol.Version,
            lspMethod,
            filePath,
            line,
            col,
            projName,
            modName,
            rootDir,
            sourcePaths,
            compOpts,
            CheckOnly: true,
            WatchPaths: ctx?.WatchPaths?.ToArray() ?? [filePath, rootDir]);

        string queryVersion = ctx?.TargetVersion ?? targetVersion;
        string? serverManager = MahoPaths.FindServerManager();
        if (serverManager is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: could not locate 'server-manager' executable in server directory.");
            return 1;
        }

        var smArgs = new List<string> { "query", $"--version={queryVersion}" };
        if (!string.IsNullOrWhiteSpace(mahoHome))
            smArgs.Add($"--maho-home={mahoHome}");

        var psi = MiryoConfiguration.CreateProcessStartInfo(serverManager, smArgs);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to launch 'server-manager' for tooling query.");
            return 1;
        }

        proc.StandardInput.WriteLine(JsonSerializer.Serialize(request, Miryo.Toolchain.MiryoCompactJsonContext.Default.CompilerToolingRequest));
        proc.StandardInput.Close();
        var respTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        Task.WhenAll(respTask, errTask).GetAwaiter().GetResult();
        string respLine = respTask.GetAwaiter().GetResult();
        string errText = errTask.GetAwaiter().GetResult();
        proc.WaitForExit();

        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(respLine))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: {(!string.IsNullOrWhiteSpace(errText) ? errText.Trim() : "tooling query failed.")}");
            return 1;
        }

        CompilerToolingResponse? response = JsonSerializer.Deserialize(respLine.Trim(), Miryo.Toolchain.MiryoCompactJsonContext.Default.CompilerToolingResponse);
        if (response is null || !response.Success)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: {response?.Error ?? "tooling query failed."}");
            return 1;
        }

        if (lspMethod == "tooling/analyze")
        {
            stdout.WriteLine(JsonSerializer.Serialize(response.Files ?? [], Miryo.Toolchain.MiryoJsonContext.Default.CompilerServerFileResultArray));
            return 0;
        }

        if (lspMethod == "textDocument/rename")
        {
            if (positional.Count < 5 || string.IsNullOrWhiteSpace(positional[4]))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: 'rename' requires <file> <line> <col> <newName> [--apply].");
                return 1;
            }
            string newName = positional[4];
            if (response.Result is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() == 0)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: no symbol found to rename at {filePath}:{line}:{col}.");
                return 1;
            }

            var editsByFile = new Dictionary<string, List<(int Start, int Length)>>(StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<(string File, int Start, int Length)>();
            int totalEdits = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (!item.TryGetProperty("filePath", out var fp) || fp.GetString() is not { } fpStr || !item.TryGetProperty("span", out var span))
                    continue;
                string full = Path.GetFullPath(fpStr);
                int start = span.TryGetProperty("start", out var sp) ? sp.GetInt32() : -1;
                int length = span.TryGetProperty("length", out var lp) ? lp.GetInt32() : -1;
                if (start < 0 || length < 0 || !seen.Add((full, start, length)))
                    continue;
                if (!editsByFile.TryGetValue(full, out var list))
                {
                    list = [];
                    editsByFile[full] = list;
                }
                list.Add((start, length));
                totalEdits++;
            }

            if (applyEdits)
            {
                foreach (var (editFile, edits) in editsByFile)
                {
                    string text = File.ReadAllText(editFile);
                    edits.Sort(static (a, b) => b.Start.CompareTo(a.Start));
                    foreach (var (start, length) in edits)
                    {
                        if (start >= 0 && start + length <= text.Length)
                            text = string.Concat(text.AsSpan(0, start), newName, text.AsSpan(start + length));
                    }
                    File.WriteAllText(editFile, text);
                }
                stdout.WriteLine($"renamed {totalEdits} occurrence(s) across {editsByFile.Count} file(s) to '{newName}'.");
                return 0;
            }

            stdout.WriteLine(JsonSerializer.Serialize(response.Result.Value, Miryo.Toolchain.MiryoJsonContext.Default.JsonElement));
            return 0;
        }

        if (jsonOutput || response.Result is not null)
        {
            stdout.WriteLine(response.Result is { } elem
                ? JsonSerializer.Serialize(elem, Miryo.Toolchain.MiryoJsonContext.Default.JsonElement)
                : "null");
            return 0;
        }

        stdout.WriteLine("null");
        return 0;
    }

    /// <summary>
    /// Walks ancestor directories from <paramref name="filePath"/> to locate an owning <c>.mrpr</c>
    /// project and construct its <see cref="CompilerProjectContext"/>, or returns <c>null</c> if none is found.
    /// </summary>
    public static CompilerProjectContext? ResolveProjectContextForFile(string filePath, string defaultVersion)
    {
        try
        {
            string fullPath = Path.GetFullPath(filePath);
            string? dir = File.Exists(fullPath) ? Path.GetDirectoryName(fullPath) : fullPath;

            while (!string.IsNullOrWhiteSpace(dir))
            {
                string? projFile = null;
                try { projFile = MiryoBuildSystem.FindProjectFile(dir); }
                catch { }

                if (projFile is not null)
                {
                    var proj = MiryoBuildSystem.LoadProject(projFile);
                    var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        Path.GetFullPath(proj.ProjectFilePath)
                    };
                    var moduleRefs = BuildModuleReferenceDescriptors(proj, visiting);
                    var options = BuildCompilerOptionsForProject(proj, moduleRefs);

                    return new CompilerProjectContext(
                        defaultVersion,
                        proj.ProjectName,
                        proj.ProjectName,
                        proj.ProjectDirectory,
                        proj.SourceFiles.ToArray(),
                        options,
                        WatchPaths: CollectProjectWatchPaths(proj),
                        ModuleReferences: moduleRefs);
                }

                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }

        return null;
    }

    /// <summary> Constructs a protocol <see cref="CompilerOptions"/> instance for a loaded <see cref="MahoProject"/>. </summary>
    private static CompilerOptions BuildCompilerOptionsForProject(MahoProject proj, IReadOnlyList<CompilerModuleReference> moduleRefs) => new()
    {
        EntryFile = proj.EntryFile,
        ImplicitTopLevel = proj.ImplicitTopLevel,
        AllowManaged = proj.AllowManaged,
        GlobalUnsafeEnabled = proj.GlobalUnsafeEnabled,
        OutputType = proj.OutputType == MahoOutputType.Lib ? "lib" : "bin",
        Optimization = proj.Optimization,
        TargetOS = proj.TargetOS,
        TargetArch = proj.TargetArch,
        Defines = proj.Defines,
        RootDirectory = proj.ProjectDirectory,
        ModuleVersion = proj.Version,
        ReferencedProjects = proj.ProjectsReferenced,
        ModuleReferences = moduleRefs,
        GlobalAliases = proj.GlobalAliases,
        ProjectFilePath = proj.ProjectFilePath
    };

    /// <summary> Recursively expands a project's references into pure module input descriptors without exposing <c>.mhpr</c> to the daemon. </summary>
    private static IReadOnlyList<CompilerModuleReference> BuildModuleReferenceDescriptors(MahoProject project, HashSet<string> visiting)
    {
        var list = new List<CompilerModuleReference>();
        foreach (var refEntry in EnumerateEffectiveReferences(project))
        {
            if (string.IsNullOrWhiteSpace(refEntry.Path))
                continue;

            string resolvedPath = MiryoBuildSystem.ResolveProjectReferencePath(project.ProjectDirectory, refEntry.Path);
            if (string.Equals(Path.GetExtension(resolvedPath), ".mhmeta", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new CompilerModuleReference(CompilerReferenceKind.NativeMetadata, resolvedPath, refEntry.Alias, refEntry.Export));
                continue;
            }
            if (string.Equals(Path.GetExtension(resolvedPath), ".mhproto", StringComparison.OrdinalIgnoreCase))
            {
                list.Add(new CompilerModuleReference(CompilerReferenceKind.ProtocolMetadata, resolvedPath, refEntry.Alias, refEntry.Export));
                continue;
            }

            if (!File.Exists(resolvedPath) || !visiting.Add(resolvedPath))
                continue;

            try
            {
                var depProj = MiryoBuildSystem.LoadProject(resolvedPath);
                var depSubRefs = BuildModuleReferenceDescriptors(depProj, visiting);
                string depKey = Path.GetFullPath(depProj.ProjectFilePath);
                var depOpts = BuildCompilerOptionsForProject(depProj, depSubRefs);
                var moduleInput = new CompilerModuleInput(
                    depKey,
                    depProj.ProjectName,
                    depProj.ProjectName,
                    depProj.ProjectDirectory,
                    [.. depProj.SourceFiles],
                    depOpts,
                    CollectProjectWatchPaths(depProj));

                list.Add(new CompilerModuleReference(
                    CompilerReferenceKind.ModuleInputs,
                    depKey,
                    refEntry.Alias,
                    refEntry.Export,
                    moduleInput));
            }
            catch
            {
                // Skip malformed external reference project while editing
            }
            finally
            {
                visiting.Remove(resolvedPath);
            }
        }
        return list;
    }

    /// <summary> Collects the project file, project directory, and transitive referenced project files to watch for changes. </summary>
    private static string[] CollectProjectWatchPaths(MahoProject project, IReadOnlyDictionary<string, MahoProject>? knownProjects = null)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var visitedProjects = new HashSet<string>(StringComparer.Ordinal);
        Dictionary<string, MahoProject>? loadedCache = null;
        CollectRecursive(project);
        return [.. paths];

        void CollectRecursive(MahoProject current)
        {
            string? canonicalProj = !string.IsNullOrWhiteSpace(current.ProjectFilePath)
                ? Path.GetFullPath(current.ProjectFilePath)
                : null;
            if (canonicalProj is not null && !visitedProjects.Add(canonicalProj))
                return;

            if (canonicalProj is not null)
                paths.Add(canonicalProj);
            if (!string.IsNullOrWhiteSpace(current.ProjectDirectory))
            {
                string fullProjDir = Path.GetFullPath(current.ProjectDirectory);
                paths.Add(fullProjDir);

                // Include owning workspace .mrws files so Shared/Profiles edits invalidate cached builds and LSP contexts.
                string? dir = fullProjDir;
                while (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    try
                    {
                        foreach (string wsFile in Directory.GetFiles(dir, "*.mrws", SearchOption.TopDirectoryOnly))
                            paths.Add(Path.GetFullPath(wsFile));
                    }
                    catch { }
                    dir = Path.GetDirectoryName(dir);
                }
            }

            foreach (string src in current.SourceFiles)
            {
                if (!string.IsNullOrWhiteSpace(src))
                    paths.Add(Path.GetFullPath(src));
            }
            if (!string.IsNullOrWhiteSpace(current.EntryFile))
                paths.Add(Path.GetFullPath(current.EntryFile));

            foreach (var refEntry in EnumerateEffectiveReferences(current))
            {
                string resolved = MiryoBuildSystem.ResolveProjectReferencePath(current.ProjectDirectory, refEntry.Path);
                paths.Add(resolved);
                if (File.Exists(resolved) && MiryoBuildSystem.IsProjectFileExtension(Path.GetExtension(resolved)))
                {
                    if (knownProjects is not null && knownProjects.TryGetValue(resolved, out var knownDep))
                    {
                        CollectRecursive(knownDep);
                        continue;
                    }

                    loadedCache ??= new Dictionary<string, MahoProject>(StringComparer.Ordinal);
                    if (loadedCache.TryGetValue(resolved, out var cachedDep))
                    {
                        CollectRecursive(cachedDep);
                        continue;
                    }

                    try
                    {
                        var depProj = MiryoBuildSystem.LoadProject(resolved);
                        loadedCache[resolved] = depProj;
                        CollectRecursive(depProj);
                    }
                    catch
                    {
                        // Leave resolved path watched even if a referenced .mhpr has temporary syntax errors
                    }
                }
            }
        }
    }

    /// <summary> Enumerates structured references for <paramref name="project"/>, falling back to parsed legacy strings. </summary>
    private static IEnumerable<ProjectReferenceEntry> EnumerateEffectiveReferences(MahoProject project)
    {
        if (project.References.Count > 0)
            return project.References;

        var list = new List<ProjectReferenceEntry>();
        foreach (string spec in project.ProjectsReferenced)
        {
            if (string.IsNullOrWhiteSpace(spec))
                continue;
            MiryoBuildSystem.ParseReferenceSpec(spec, out string? alias, out string path);
            list.Add(new ProjectReferenceEntry(path, alias));
        }
        return list;
    }

    /// <summary> Writes CLI usage information for <c>miryo ls</c> to <paramref name="writer"/>. </summary>
    private static void PrintLsUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo ls [--stdio | stdio | shutdown | restart | <query> <file> [line col [args]]] [options]");
        writer.WriteLine();
        writer.WriteLine("Server lifecycle:");
        writer.WriteLine("  --stdio, stdio                        Run LSP 3.17 JSON-RPC 2.0 server over stdin/stdout");
        writer.WriteLine("  shutdown [version]                    Stop all language/compiler daemons owned by this user");
        writer.WriteLine("  restart [version]                     Restart language/compiler daemon(s) from the current executable");
        writer.WriteLine();
        writer.WriteLine("Queries & refactoring:");
        writer.WriteLine("  semantic-tokens <file>                Emit semantic highlighting tokens for <file>");
        writer.WriteLine("  hover <file> <line> <col>             Inspect symbol hover details at 1-based position");
        writer.WriteLine("  definition|def <file> <line> <col>    Resolve go-to-definition location");
        writer.WriteLine("  references|refs <file> <line> <col>   Find all symbol references across the project");
        writer.WriteLine("  symbols <file>                        List hierarchical document outline symbols");
        writer.WriteLine("  codelens <file>                       List CodeLens reference summaries for <file>");
        writer.WriteLine("  completion <file> <line> <col>        List completions at position");
        writer.WriteLine("  signature <file> <line> <col>         Inspect call signature help at position");
        writer.WriteLine("  prepare-rename <file> <line> <col>    Check if symbol at position is renameable and return its span");
        writer.WriteLine("  rename <file> <line> <col> <newName>  Preview rename edits (pass --apply to write changes to disk)");
        writer.WriteLine("  diagnostics|check <file>              Emit project diagnostics as JSON");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --apply                               Apply edits for 'rename' directly to disk");
        writer.WriteLine("  --json                                Force JSON formatted output");
        writer.WriteLine("  --color[=<mode>]                      Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  -h, --help                            Show this help text");
    }

    /// <summary>
    /// Executes the <c>miryo sdk</c> subcommands (<c>list</c>, <c>install</c>, <c>update</c>,
    /// <c>uninstall</c>, <c>use</c>, <c>doctor</c>, and <c>update-shims</c>).
    /// </summary>
    internal static int ExecuteSdk(
        MiryoInvocation invocation,
        IToolchainManager toolchain,
        TextWriter stdout,
        TextWriter stderr,
        IToolchainRepository? repository = null,
        TextReader? stdin = null,
        System.Net.Http.HttpMessageInvoker? httpOverride = null,
        string? homeDirOverride = null,
        string? currentExeOverride = null)
    {
        string? colorMode = invocation.ColorMode;
        string? sub = null;
        string? targetArg = null;
        var fromSources = new List<string>();
        string? destRoot = null;
        string? eishoRootArg = null;
        string? requestedVersion = invocation.Properties.TryGetValue("v", out string? propV) ? propV : null;
        bool explicitVersion = requestedVersion is not null;
        bool versionAll = false;
        string? platformRid = null;
        string? configPath = null;
        string? configUrl = null;
        string? channelArg = null;
        bool availableOnly = false;
        bool noDeps = false;
        bool force = false;
        bool assumeYes = false;
        bool? modifyPath = null;
        bool removePath = false;
        bool cleanupSdk = false;
        bool showHelp = false;

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];

            switch (arg)
            {
                case "--from" or "--repo" or "--config-url" or "--channel" or "--to" or "--dest" or "--root" or "--eisho-root" or "--version" or "--platform" or "--config":
                    stderr.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 1;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                case string f when f.StartsWith("--from=", StringComparison.OrdinalIgnoreCase) || f.StartsWith("--repo=", StringComparison.OrdinalIgnoreCase):
                    foreach (string s in f[(f.IndexOf('=') + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        fromSources.Add(s);
                    break;
                case string cu when cu.StartsWith("--config-url=", StringComparison.OrdinalIgnoreCase):
                    configUrl = cu[(cu.IndexOf('=') + 1)..];
                    break;
                case string ch when ch.StartsWith("--channel=", StringComparison.OrdinalIgnoreCase):
                    channelArg = ch[(ch.IndexOf('=') + 1)..];
                    break;
                case string dst when dst.StartsWith("--to=", StringComparison.OrdinalIgnoreCase) ||
                                     dst.StartsWith("--dest=", StringComparison.OrdinalIgnoreCase) ||
                                     dst.StartsWith("--root=", StringComparison.OrdinalIgnoreCase):
                    destRoot = dst[(dst.IndexOf('=') + 1)..];
                    break;
                case string er when er.StartsWith("--eisho-root=", StringComparison.OrdinalIgnoreCase):
                    eishoRootArg = er[(er.IndexOf('=') + 1)..];
                    break;
                case string ver when ver.StartsWith("--version=", StringComparison.OrdinalIgnoreCase):
                    requestedVersion = ver[(ver.IndexOf('=') + 1)..];
                    explicitVersion = true;
                    break;
                case "--version-all":
                    versionAll = true;
                    break;
                case string plat when plat.StartsWith("--platform=", StringComparison.OrdinalIgnoreCase):
                    platformRid = plat[(plat.IndexOf('=') + 1)..];
                    break;
                case string cfg when cfg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    configPath = cfg[(cfg.IndexOf('=') + 1)..];
                    break;
                case "--available":
                    availableOnly = true;
                    break;
                case "--no-deps":
                    noDeps = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "-y" or "--yes":
                    assumeYes = true;
                    break;
                case "--modify-path":
                    modifyPath = true;
                    break;
                case "--no-modify-path":
                    modifyPath = false;
                    break;
                case "--remove-path":
                    removePath = true;
                    break;
                case "--cleanup":
                    cleanupSdk = true;
                    break;
                case "-h" or "--help":
                    showHelp = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        bool errColors = ShouldUseColors(colorMode);
                        stderr.WriteLine($"{FormatError("error", errColors)}: unknown option '{arg}' for 'miryo sdk'.");
                        return 1;
                    }
                    if (sub is null)
                        sub = arg.ToLowerInvariant();
                    else if (targetArg is null)
                        targetArg = arg;
                    break;
            }
        }

        bool useColors = ShouldUseColors(colorMode);
        if (showHelp)
        {
            PrintSdkUsage(stdout);
            return 0;
        }

        if (channelArg is not null && !MiryoBootstrap.TryParseReleaseChannel(channelArg, out _))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid channel '{channelArg}'. Expected 'stable', 'beta', or 'alpha'.");
            return 1;
        }

        sub ??= "list";
        if (versionAll && explicitVersion)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: cannot combine '--version' and '--version-all'.");
            return 1;
        }
        if (versionAll && sub is not ("update" or "uninstall"))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: '--version-all' is only supported with 'miryo sdk update' and 'miryo sdk uninstall'.");
            return 1;
        }
        bool isInteractive = stdin is not null || (!Console.IsInputRedirected && !Console.IsOutputRedirected && ReferenceEquals(stdout, Console.Out));
        TextReader inputReader = stdin ?? Console.In;
        string? effectiveCurrentExe = !string.IsNullOrWhiteSpace(currentExeOverride)
            ? Path.GetFullPath(currentExeOverride)
            : Environment.ProcessPath;
        string miryoDir = !string.IsNullOrWhiteSpace(currentExeOverride)
            ? Path.GetDirectoryName(Path.GetFullPath(currentExeOverride))!
            : MiryoBootstrap.GetMiryoInstallDirectory();
        string managedConfigPath = configPath is not null
            ? Path.GetFullPath(configPath)
            : Path.Combine(miryoDir, "miryo.config");

        MiryoConfiguration config = MiryoConfiguration.Load(configPath);
        repository ??= new ToolchainRepository(httpOverride);

        LocalToolchainManager ResolveEffectiveToolchain(MiryoConfiguration cfg) =>
            destRoot is not null
                ? new LocalToolchainManager(destRoot, cfg)
                : new LocalToolchainManager(config: cfg);

        switch (sub)
        {
            case "list":
                var listToolchain = configPath is not null || destRoot is not null ? ResolveEffectiveToolchain(config) : toolchain;
                if (availableOnly)
                {
                    var repoSources = config.ResolveRepositorySources(fromSources, targetArg);
                    if (repoSources.Count == 0)
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: no repository URL or path configured. Pass '--from=<url|path>' or configure [repositories] default_url in miryo.config.");
                        return 1;
                    }

                    try
                    {
                        ReleaseChannel listChannel = MiryoBootstrap.ResolveReleaseChannel(config, channelArg);
                        string listChannelName = MiryoBootstrap.FormatChannelName(listChannel);
                        var packages = repository is ToolchainRepository concreteRepo
                            ? concreteRepo.ListAvailable(repoSources, requestedVersion, listChannelName)
                            : repository.ListAvailable(repoSources, requestedVersion);
                        stdout.WriteLine($"Available packages from {repoSources.Count} source(s) (channel: {listChannelName}):");
                        foreach (var pkg in packages)
                        {
                            string preSuffix = pkg.IsPrerelease ? " [prerelease]" : string.Empty;
                            string srcSuffix = !string.IsNullOrWhiteSpace(pkg.Source) ? $" ({pkg.Source})" : string.Empty;
                            stdout.WriteLine($"  - {pkg.Id} v{pkg.Version} ({pkg.Kind}){preSuffix} [{string.Join(", ", pkg.Platforms)}]{srcSuffix}");
                        }
                        return 0;
                    }
                    catch (Exception ex)
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: failed to list repository packages: {ex.Message}");
                        return 1;
                    }
                }

                stdout.WriteLine($"Active SDK: v{listToolchain.ActiveVersion}");
                if (listToolchain is LocalToolchainManager localMgr && localMgr.ToolchainRoot is not null)
                    stdout.WriteLine($"SDK root:   {localMgr.ToolchainRoot}");
                stdout.WriteLine("Installed versions:");

                foreach (string v in listToolchain.InstalledVersions)
                {
                    string marker = v == listToolchain.ActiveVersion ? " (active)" : "";
                    stdout.WriteLine($"  - v{v}{marker}");
                }

                return 0;

            case "install" or "update":
                {
                    bool isInstall = sub == "install";

                    // 1. Download miryo.config only when explicitly requested via --config-url.
                    //    First-run Miryo initialization belongs to 'miryo init'.
                    if (isInstall && !string.IsNullOrWhiteSpace(configUrl))
                    {
                        try
                        {
                            string resolvedUrl = MiryoBootstrap.ResolveConfigUrl(configUrl);
                            ReleaseChannel fetchChannel = MiryoBootstrap.ResolveReleaseChannel(config, channelArg);
                            string downloadLabel = fetchChannel is ReleaseChannel.Alpha or ReleaseChannel.Beta && string.IsNullOrWhiteSpace(configUrl)
                                ? $"Downloading miryo.config (channel: {MiryoBootstrap.FormatChannelName(fetchChannel)})..."
                                : $"Downloading miryo.config from '{resolvedUrl}'...";
                            stdout.WriteLine(downloadLabel);
                            var (rawCfg, _, fetchedFrom) = MiryoBootstrap.FetchConfig(configUrl, httpOverride, fetchChannel, MiryoBootstrap.ResolveMaxRetries(config), stdout);
                            string? cfgDir = Path.GetDirectoryName(managedConfigPath);
                            if (!string.IsNullOrWhiteSpace(cfgDir))
                                Directory.CreateDirectory(cfgDir);
                            if (!File.Exists(managedConfigPath) || force || !string.IsNullOrWhiteSpace(configUrl))
                                File.WriteAllText(managedConfigPath, rawCfg);
                            if (!string.IsNullOrWhiteSpace(channelArg))
                                MiryoBootstrap.PersistConfigString(managedConfigPath, "toolchain", "channel", MiryoBootstrap.FormatChannelName(fetchChannel));
                            stdout.WriteLine($"Saved configuration to '{managedConfigPath}' (source: {fetchedFrom}).");
                            config = MiryoConfiguration.Load(managedConfigPath);
                        }
                        catch (Exception ex)
                        {
                            if (fromSources.Count == 0)
                            {
                                stderr.WriteLine($"{FormatError("error", useColors)}: failed to fetch miryo.config: {ex.Message}");
                                return 1;
                            }
                        }
                    }

                    // 2. Resolve component/bundle (default to 'sdk' for interactive install)
                    string component = targetArg ?? (isInstall ? "sdk" : "all");
                    if (isInstall && targetArg is null && isInteractive && !assumeYes)
                    {
                        stdout.WriteLine();
                        stdout.WriteLine("Press Enter to accept the default shown in brackets or parentheses.");
                        stdout.WriteLine("Available bundles: sdk (frontend + eisho), frontend, eisho, all.");
                        stdout.WriteLine();
                        stdout.Write($"Component or bundle to install [{component}] (Enter for default): ");
                        stdout.Flush();
                        string? answer = inputReader.ReadLine();
                        if (!string.IsNullOrWhiteSpace(answer))
                            component = answer.Trim();
                        stdout.WriteLine($"Selected: {component}");
                        stdout.WriteLine();
                    }

                    bool targetsFrontend = !string.Equals(component, "eisho", StringComparison.OrdinalIgnoreCase) &&
                                           !string.Equals(component, "eisho-runtime", StringComparison.OrdinalIgnoreCase) &&
                                           !string.Equals(component, "eil2llvmir", StringComparison.OrdinalIgnoreCase) &&
                                           !string.Equals(component, "eisho-dump", StringComparison.OrdinalIgnoreCase) &&
                                           !string.Equals(component, "eisho-codec", StringComparison.OrdinalIgnoreCase);
                    bool targetsEisho = string.Equals(component, "sdk", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(component, "all", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(component, "eisho", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(component, "eisho-runtime", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(component, "eil2llvmir", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(component, "eisho-dump", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(component, "eisho-codec", StringComparison.OrdinalIgnoreCase);

                    var resolvedRepos = config.ResolveRepositorySources(fromSources, component);
                    if (resolvedRepos.Count == 0)
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: no repository URL or path configured. Run 'miryo init' first, pass '--from=<url|path>', or configure [repositories] default_url in miryo.config.");
                        return 1;
                    }

                    // 3. Resolve unified Miryo/Maho home (default ~/.miryo) and independent Eisho home (default ~/.eisho)
                    string? destination = destRoot ?? config.ResolveConfiguredToolchainRoot();
                    if (string.IsNullOrWhiteSpace(destination))
                    {
                        string suggestedHome = !string.IsNullOrWhiteSpace(homeDirOverride) && !OperatingSystem.IsWindows()
                            ? Path.Combine(homeDirOverride, ".miryo")
                            : MiryoBootstrap.GetDefaultMiryoDirectory();
                        if (isInstall && targetsFrontend && isInteractive && !assumeYes)
                        {
                            destination = PromptInstallDirectory(
                                inputReader,
                                stdout,
                                "Miryo/Maho home directory (contains maho/ and shims/)",
                                suggestedHome,
                                "Miryo/Maho",
                                dir => MiryoBootstrap.HasMiryoLayout(dir) || MiryoBootstrap.HasMahoSdkLayout(dir),
                                useColors: useColors);
                        }
                        else if (isInstall && assumeYes)
                        {
                            destination = suggestedHome;
                        }
                        else
                        {
                            destination = (ResolveEffectiveToolchain(config) as LocalToolchainManager)?.ToolchainRoot ?? suggestedHome;
                        }
                    }

                    if (string.IsNullOrWhiteSpace(destination))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: no target Miryo/Maho home directory specified. Pass '--to=<dir>' or configure toolchain_root in miryo.config.");
                        return 1;
                    }

                    string fullDestination = Path.GetFullPath(destination);
                    string fullHomeRoot = MiryoBootstrap.GetMiryoHomeRoot(fullDestination);
                    if (string.Equals(Path.GetFileName(fullDestination.TrimEnd('/', '\\')), "maho", StringComparison.OrdinalIgnoreCase))
                        fullHomeRoot = Path.GetDirectoryName(fullDestination.TrimEnd('/', '\\')) ?? fullDestination;

                    string? eishoDestination = eishoRootArg ?? config.ResolveConfiguredEishoRoot();
                    if (string.IsNullOrWhiteSpace(eishoDestination))
                    {
                        string suggestedEisho = !string.IsNullOrWhiteSpace(homeDirOverride) && !OperatingSystem.IsWindows()
                            ? Path.Combine(homeDirOverride, ".eisho")
                            : MiryoBootstrap.GetDefaultEishoDirectory();
                        if (isInstall && targetsEisho && isInteractive && !assumeYes)
                        {
                            eishoDestination = PromptInstallDirectory(
                                inputReader,
                                stdout,
                                "Eisho runtime directory (independent of Maho; contains tools/, codec/, shims/)",
                                suggestedEisho,
                                "Eisho",
                                MiryoBootstrap.HasEishoLayout,
                                useColors: useColors);
                        }
                        else
                        {
                            eishoDestination = suggestedEisho;
                        }
                    }

                    string fullEishoRoot = Path.GetFullPath(eishoDestination ?? MiryoBootstrap.GetDefaultEishoDirectory());
                    bool isBundleSdk = string.Equals(component, "sdk", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(component, "frontend", StringComparison.OrdinalIgnoreCase) ||
                                       string.Equals(component, "all", StringComparison.OrdinalIgnoreCase);

                    if (isInstall && isInteractive && !assumeYes)
                        stdout.WriteLine();

                    string effectiveChannelName = MiryoBootstrap.FormatChannelName(MiryoBootstrap.ResolveReleaseChannel(config, channelArg));
                    int maxRetries = MiryoBootstrap.ResolveMaxRetries(config);
                    bool verifyChecksums = config.GetBool("toolchain", "verify_checksums", defaultValue: true);
                    if (!isInstall && versionAll)
                    {
                        var installedVersions = EnumerateInstalledLayoutVersions(fullHomeRoot);
                        if (installedVersions.Count == 0)
                        {
                            stderr.WriteLine($"{FormatError("error", useColors)}: no installed SDK versions found in '{fullHomeRoot}'.");
                            return 1;
                        }

                        bool anyFailed = false;
                        string? lastStagedUpdater = null;
                        string lastUpdatedVersion = string.Empty;
                        foreach (string ver in installedVersions)
                        {
                            var perVerReq = new ToolchainInstallRequest(
                                ComponentOrBundle: component,
                                SourceUrlOrPath: resolvedRepos[0],
                                DestinationRoot: fullHomeRoot,
                                RequestedVersion: ver,
                                PlatformRid: platformRid,
                                VerifyChecksums: verifyChecksums,
                                IncludeDependencies: !noDeps,
                                Force: force,
                                AdditionalSources: resolvedRepos.Skip(1).ToList(),
                                FlatSdkLayout: false,
                                Channel: effectiveChannelName,
                                MaxRetries: maxRetries,
                                EishoDestinationRoot: fullEishoRoot);

                            var verResult = repository.Install(perVerReq, stdout);
                            if (!verResult.Success)
                            {
                                anyFailed = true;
                                stderr.WriteLine($"{FormatError("error", useColors)}: failed to update v{ver}: {verResult.ErrorMessage ?? "SDK update failed."}");
                                continue;
                            }

                            stdout.WriteLine($"Updated [{string.Join(", ", verResult.InstalledComponents)}] v{verResult.Version}.");
                            if (!string.IsNullOrWhiteSpace(verResult.StagedMiryoUpdatePath))
                            {
                                lastStagedUpdater = verResult.StagedMiryoUpdatePath;
                                lastUpdatedVersion = verResult.Version;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(lastStagedUpdater))
                            return LaunchMiryoUpdater(lastStagedUpdater, lastUpdatedVersion, useColors, stdout, stderr);

                        PrintUpdateHintIfAvailable(VersionString, config, stdout, httpOverride, effectiveChannelName);
                        return anyFailed ? 1 : 0;
                    }

                    var installReq = new ToolchainInstallRequest(
                        ComponentOrBundle: component,
                        SourceUrlOrPath: resolvedRepos[0],
                        DestinationRoot: fullHomeRoot,
                        RequestedVersion: requestedVersion,
                        PlatformRid: platformRid,
                        VerifyChecksums: verifyChecksums,
                        IncludeDependencies: !noDeps,
                        Force: force,
                        AdditionalSources: resolvedRepos.Skip(1).ToList(),
                        FlatSdkLayout: false,
                        Channel: effectiveChannelName,
                        MaxRetries: maxRetries,
                        EishoDestinationRoot: fullEishoRoot);

                    var result = repository.Install(installReq, stdout);
                    if (!result.Success)
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: {result.ErrorMessage ?? "SDK installation failed."}");
                        return 1;
                    }

                    string installedTargets = targetsFrontend && targetsEisho
                        ? $"Maho: '{Path.Combine(fullHomeRoot, "maho")}', Eisho: '{fullEishoRoot}'"
                        : targetsEisho ? $"Eisho: '{fullEishoRoot}'" : $"Maho: '{Path.Combine(fullHomeRoot, "maho")}'";
                    stdout.WriteLine($"Installed [{string.Join(", ", result.InstalledComponents)}] v{result.Version} ({installedTargets}).");

                    // 4. Persist toolchain_root / eisho_root into existing miryo.config
                    string targetConfigToPersist = config.ConfigFilePath ?? managedConfigPath;
                    if (isInstall && (config.IsLoadedFromDisk || File.Exists(targetConfigToPersist)))
                    {
                        if (targetsFrontend && isBundleSdk)
                        {
                            string mahoRoot = Path.Combine(fullHomeRoot, "maho");
                            MiryoBootstrap.PersistConfigString(targetConfigToPersist, "toolchain", "toolchain_root", mahoRoot);
                            stdout.WriteLine($"Recorded toolchain_root = \"{mahoRoot}\" in '{targetConfigToPersist}'.");
                        }
                        if (targetsEisho)
                        {
                            MiryoBootstrap.PersistConfigString(targetConfigToPersist, "toolchain", "eisho_root", fullEishoRoot);
                            stdout.WriteLine($"Recorded eisho_root = \"{fullEishoRoot}\" in '{targetConfigToPersist}'.");
                        }
                    }

                    // 5. Optional PATH / environment updates for MIRYO_HOME (~/.miryo/shims) and EISHO_HOME (~/.eisho/shims)
                    if (isInstall && (modifyPath.HasValue || (isInteractive && (assumeYes || targetArg is null || isBundleSdk || targetsEisho))))
                    {
                        bool shouldAsk = !modifyPath.HasValue && !assumeYes && isInteractive;

                        if (targetsFrontend)
                        {
                            bool updateMiryo = modifyPath ?? assumeYes;
                            string miryoShims = MahoPaths.GetShimsDir(fullHomeRoot);
                            if (shouldAsk)
                            {
                                stdout.WriteLine();
                                updateMiryo = PromptYesNo(
                                    inputReader,
                                    stdout,
                                    $"Add unified Miryo/Maho shims '{miryoShims}' (and {MiryoBootstrap.MiryoHomeEnvVar}) to PATH/environment?");
                                stdout.WriteLine(updateMiryo
                                    ? $"Selected: add '{miryoShims}' to PATH"
                                    : "Selected: skip Miryo/Maho PATH update");
                            }

                            if (updateMiryo)
                                stdout.WriteLine(EnvironmentUpdater.ConfigureMiryoEnvironment(fullHomeRoot, remove: false, homeDirOverride: homeDirOverride));
                            else if (shouldAsk)
                                stdout.WriteLine($"To add manually:\n{EnvironmentUpdater.FormatManualInstructions(MiryoBootstrap.MiryoHomeEnvVar, fullHomeRoot, miryoShims)}");
                        }

                        if (targetsEisho)
                        {
                            bool updateEisho = modifyPath ?? assumeYes;
                            string eishoShims = MahoPaths.GetEishoShimsDir(fullEishoRoot);
                            if (shouldAsk)
                            {
                                stdout.WriteLine();
                                updateEisho = PromptYesNo(
                                    inputReader,
                                    stdout,
                                    $"Add Eisho shims '{eishoShims}' (and {MiryoBootstrap.EishoHomeEnvVar}) to PATH/environment?");
                                stdout.WriteLine(updateEisho
                                    ? $"Selected: add '{eishoShims}' to PATH"
                                    : "Selected: skip Eisho PATH update");
                            }

                            if (updateEisho)
                                stdout.WriteLine(EnvironmentUpdater.ConfigureEishoEnvironment(fullEishoRoot, remove: false, homeDirOverride: homeDirOverride));
                            else if (shouldAsk)
                                stdout.WriteLine($"To add manually:\n{EnvironmentUpdater.FormatManualInstructions(MiryoBootstrap.EishoHomeEnvVar, fullEishoRoot, eishoShims)}");
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(result.StagedMiryoUpdatePath))
                        return LaunchMiryoUpdater(result.StagedMiryoUpdatePath, result.Version, useColors, stdout, stderr);

                    PrintUpdateHintIfAvailable(VersionString, config, stdout, httpOverride, effectiveChannelName);
                    return 0;
                }

            case "uninstall":
                var uninstallToolchain = configPath is not null || destRoot is not null ? ResolveEffectiveToolchain(config) : toolchain;
                string? uninstallRoot = destRoot ?? config.ResolveConfiguredToolchainRoot() ?? (uninstallToolchain as LocalToolchainManager)?.ToolchainRoot;
                string uninstallEishoRoot = eishoRootArg ?? config.ResolveConfiguredEishoRoot() ?? MiryoBootstrap.GetDefaultEishoDirectory();
                bool isUninstallEisho = string.Equals(targetArg, "eisho", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(targetArg, "eisho-runtime", StringComparison.OrdinalIgnoreCase);

                if (removePath || cleanupSdk)
                {
                    if (isUninstallEisho || string.Equals(targetArg, "all", StringComparison.OrdinalIgnoreCase))
                        stdout.WriteLine(EnvironmentUpdater.ConfigureEishoEnvironment(uninstallEishoRoot, remove: true, homeDirOverride: homeDirOverride));
                    if (!isUninstallEisho && !string.IsNullOrWhiteSpace(uninstallRoot))
                        stdout.WriteLine(EnvironmentUpdater.ConfigureMiryoEnvironment(MiryoBootstrap.GetMiryoHomeRoot(uninstallRoot), remove: true, homeDirOverride: homeDirOverride));
                }

                if (cleanupSdk)
                {
                    if ((isUninstallEisho || string.Equals(targetArg, "all", StringComparison.OrdinalIgnoreCase)) && Directory.Exists(uninstallEishoRoot))
                    {
                        var eishoClean = MiryoBootstrap.CleanupEishoDirectory(uninstallEishoRoot);
                        if (eishoClean.RemovedDirectory)
                            stdout.WriteLine($"Removed Eisho directory '{uninstallEishoRoot}'.");
                        else if (eishoClean.RemovedPaths.Count > 0)
                            stdout.WriteLine($"Removed Eisho files from '{uninstallEishoRoot}' (directory kept because other files remain).");
                    }

                    if (!isUninstallEisho && !string.IsNullOrWhiteSpace(uninstallRoot) && Directory.Exists(uninstallRoot))
                    {
                        var sdkClean = MiryoBootstrap.CleanupSdkDirectory(uninstallRoot);
                        if (sdkClean.RemovedDirectory)
                            stdout.WriteLine($"Removed Maho frontend directory '{uninstallRoot}'.");
                        else if (sdkClean.RemovedPaths.Count > 0)
                            stdout.WriteLine($"Removed Maho frontend files from '{uninstallRoot}' (directory kept because other files remain).");
                        if (sdkClean.DeferredDeletePaths.Count > 0)
                            stderr.WriteLine($"{FormatError("warning", useColors)}: could not remove {sdkClean.DeferredDeletePaths.Count} locked SDK item(s) under '{uninstallRoot}'.");
                    }

                    if (string.IsNullOrWhiteSpace(targetArg) || isUninstallEisho || string.Equals(targetArg, "all", StringComparison.OrdinalIgnoreCase))
                        return 0;
                }

                if (removePath && string.IsNullOrWhiteSpace(targetArg))
                    return 0;

                if (string.IsNullOrWhiteSpace(targetArg))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: missing component name. Usage: miryo sdk uninstall <component|frontend|eisho|all> [--version=<ver>|--version-all] [--root=<dir>] [--eisho-root=<dir>] [--remove-path] [--cleanup]");
                    return 1;
                }

                if (isUninstallEisho)
                {
                    if (Directory.Exists(uninstallEishoRoot))
                    {
                        MiryoBootstrap.CleanupEishoDirectory(uninstallEishoRoot);
                        stdout.WriteLine($"Uninstalled Eisho from '{uninstallEishoRoot}'.");
                    }
                    else
                    {
                        stdout.WriteLine($"Eisho directory '{uninstallEishoRoot}' does not exist.");
                    }
                    return 0;
                }

                if (string.IsNullOrWhiteSpace(uninstallRoot))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: no SDK root specified. Pass '--root=<dir>' or configure toolchain_root.");
                    return 1;
                }

                var targetVersions = versionAll
                    ? EnumerateInstalledLayoutVersions(uninstallRoot)
                    : [MahoPaths.NormalizeVersion(requestedVersion ?? uninstallToolchain.ActiveVersion)];
                string mahoSubRoot = Directory.Exists(Path.Combine(uninstallRoot, "maho")) ? Path.Combine(uninstallRoot, "maho") : uninstallRoot;
                string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";

                if (versionAll && targetVersions.Count == 0)
                {
                    stdout.WriteLine($"No installed SDK versions found in '{uninstallRoot}'.");
                    return 0;
                }

                foreach (string normVer in targetVersions)
                {
                    if (string.Equals(targetArg, "all", StringComparison.OrdinalIgnoreCase))
                    {
                        string tDir = MahoPaths.GetToolDir(normVer, mahoSubRoot);
                        string cDir = MahoPaths.GetCompilerDir(normVer, mahoSubRoot);
                        if (Directory.Exists(tDir)) Directory.Delete(tDir, true);
                        if (Directory.Exists(cDir)) Directory.Delete(cDir, true);
                        stdout.WriteLine($"Uninstalled SDK v{normVer} from '{uninstallRoot}'.");
                        continue;
                    }

                    if (string.Equals(targetArg, "compiler", StringComparison.OrdinalIgnoreCase))
                    {
                        string cDir = MahoPaths.GetCompilerDir(normVer, mahoSubRoot);
                        if (Directory.Exists(cDir)) Directory.Delete(cDir, true);
                        stdout.WriteLine($"Uninstalled compiler v{normVer}.");
                        continue;
                    }

                    string toolBinary = Path.Combine(MahoPaths.GetToolDir(normVer, mahoSubRoot), targetArg + exeExt);
                    string toolDll = Path.Combine(MahoPaths.GetToolDir(normVer, mahoSubRoot), targetArg + ".dll");
                    if (File.Exists(toolBinary)) File.Delete(toolBinary);
                    if (File.Exists(toolDll)) File.Delete(toolDll);
                    stdout.WriteLine($"Uninstalled '{targetArg}' (v{normVer}).");
                }
                return 0;

            case "use":
                if (string.IsNullOrWhiteSpace(targetArg))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: missing version. Usage: miryo sdk use <version> [--root=<dir>]");
                    return 1;
                }

                try
                {
                    var useToolchain = configPath is not null || destRoot is not null ? ResolveEffectiveToolchain(config) : toolchain;
                    useToolchain.SetActiveVersion(targetArg);
                    stdout.WriteLine($"Active SDK set to v{MahoPaths.NormalizeVersion(targetArg)}.");
                    return 0;
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: {ex.Message}");
                    return 1;
                }

            case "doctor":
                var docToolchain = configPath is not null || destRoot is not null ? ResolveEffectiveToolchain(config) : toolchain;
                string activeVer = requestedVersion is not null
                    ? MahoPaths.NormalizeVersion(requestedVersion)
                    : docToolchain.ActiveVersion;
                string? miryoHomeDir = MahoPaths.TryResolveMiryoHome(config, destRoot);
                string? mahoRootDir = (docToolchain as LocalToolchainManager)?.ToolchainRoot;
                string? eishoHomeDir = MahoPaths.TryResolveEishoRoot(config, eishoRootArg);
                var (mahocExe, serverExe, compilerDir) = ResolveCompilerToolchain(activeVer, config, docToolchain);
                string? smExe = docToolchain.FindTool("server-manager", activeVer) ?? config.FindTool("server_manager");
                string? eilExe = MahoPaths.FindEil2LlvmIr(config, eishoHomeDir);
                string? dumpExe = MahoPaths.FindEishoTool("eisho-dump", config, eishoHomeDir);

                var configuredRepos = config.ResolveRepositorySources();
                stdout.WriteLine($"Miryo version:      {VersionString}");
                stdout.WriteLine($"Miryo home:         {miryoHomeDir ?? "(not set)"}");
                stdout.WriteLine($"Miryo dir:          {miryoDir}");
                stdout.WriteLine($"Config file:        {config.ConfigFilePath ?? "(built-in defaults)"}");
                stdout.WriteLine($"Release channel:    {MiryoBootstrap.FormatChannelName(MiryoBootstrap.ResolveReleaseChannel(config, channelArg))}");
                stdout.WriteLine($"Bootstrap URL:      {MiryoBootstrap.ResolveConfigUrl()}");
                stdout.WriteLine($"Default repository: {configuredRepos.FirstOrDefault() ?? "(none)"}");
                if (configuredRepos.Count > 1)
                    stdout.WriteLine($"Repositories:       {string.Join(", ", configuredRepos)}");
                stdout.WriteLine($"Active SDK:         v{activeVer}");
                stdout.WriteLine($"Maho root:          {mahoRootDir ?? "(not set; using path/config)"}");
                stdout.WriteLine($"Shims:              {(miryoHomeDir is not null ? MahoPaths.GetShimsDir(miryoHomeDir) : "(not set)")}");
                stdout.WriteLine($"Eisho home:         {eishoHomeDir ?? "(not set)"}");
                stdout.WriteLine($"mahoc:              {mahocExe ?? "(not found)"}");
                stdout.WriteLine($"maho-server:        {serverExe ?? "(not found)"}");
                stdout.WriteLine($"compiler package:   {compilerDir ?? "(not found)"}");
                stdout.WriteLine($"server-manager:     {smExe ?? "(not found)"}");
                stdout.WriteLine($"eil2llvmir:         {eilExe ?? "(not found)"}");
                stdout.WriteLine($"eisho-dump:         {dumpExe ?? "(not found)"}");
                stdout.WriteLine($"clang:              {config.FindTool("llvm_clang") ?? "(not found)"}");
                stdout.WriteLine($"opt:                {config.FindTool("llvm_opt") ?? "(not found)"}");
                return mahocExe is not null ? 0 : 1;

            case "shims" or "update-shims":
                var shimToolchain = configPath is not null || destRoot is not null ? ResolveEffectiveToolchain(config) : toolchain;
                shimToolchain.UpdateShims(requestedVersion ?? invocation.TargetVersion);
                stdout.WriteLine($"Updated shims for v{MahoPaths.NormalizeVersion(requestedVersion ?? invocation.TargetVersion)}.");
                return 0;

            default:
                stderr.WriteLine($"{FormatError("error", useColors)}: unknown sdk command '{sub}'. Expected 'list', 'install', 'update', 'uninstall', 'use', 'doctor', or 'update-shims'.");
                return 1;
        }
    }

    /// <summary>Executes <c>miryo config</c> subcommands (<c>refresh</c>, <c>channel</c>).</summary>
    internal static int ExecuteConfig(
        MiryoInvocation invocation,
        TextWriter stdout,
        TextWriter stderr,
        System.Net.Http.HttpMessageInvoker? httpOverride = null,
        IToolchainRepository? repository = null,
        string? miryoDirOverride = null)
    {
        string? sub = null;
        string? subArg = null;
        string? configUrl = null;
        string? configPath = null;
        string? channelArg = null;
        bool showHelp = false;
        string? colorMode = invocation.ColorMode;

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];
            switch (arg)
            {
                case "--config-url" or "--channel" or "--config":
                    stderr.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 1;
                case string cu when cu.StartsWith("--config-url=", StringComparison.OrdinalIgnoreCase):
                    configUrl = cu[(cu.IndexOf('=') + 1)..];
                    break;
                case string ch when ch.StartsWith("--channel=", StringComparison.OrdinalIgnoreCase):
                    channelArg = ch[(ch.IndexOf('=') + 1)..];
                    break;
                case string cfg when cfg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    configPath = cfg[(cfg.IndexOf('=') + 1)..];
                    break;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                case "-h" or "--help":
                    showHelp = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        bool errColors = ShouldUseColors(colorMode);
                        stderr.WriteLine($"{FormatError("error", errColors)}: unknown option '{arg}' for 'miryo config'.");
                        return 1;
                    }
                    if (sub is null)
                        sub = arg.ToLowerInvariant();
                    else if (subArg is null)
                        subArg = arg;
                    break;
            }
        }

        if (showHelp || sub is null)
        {
            PrintConfigUsage(stdout);
            return 0;
        }

        bool useColors = ShouldUseColors(colorMode);
        if (channelArg is not null && !MiryoBootstrap.TryParseReleaseChannel(channelArg, out _))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid channel '{channelArg}'. Expected 'stable', 'beta', or 'alpha'.");
            return 1;
        }

        string effectiveMiryoDir = !string.IsNullOrWhiteSpace(miryoDirOverride)
            ? Path.GetFullPath(miryoDirOverride)
            : MiryoBootstrap.GetMiryoInstallDirectory();
        string destPath = configPath is not null
            ? Path.GetFullPath(configPath)
            : Path.Combine(effectiveMiryoDir, "miryo.config");

        if (string.Equals(sub, "channel", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(subArg))
            {
                MiryoConfiguration currentCfg = File.Exists(destPath)
                    ? MiryoConfiguration.Load(destPath)
                    : MiryoConfiguration.CreateDefault();
                stdout.WriteLine(MiryoBootstrap.FormatChannelName(MiryoBootstrap.ResolveReleaseChannel(currentCfg)));
                return 0;
            }

            if (!MiryoBootstrap.TryParseReleaseChannel(subArg, out var newChannel))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: invalid channel '{subArg}'. Expected 'stable', 'beta', or 'alpha'.");
                return 1;
            }

            string canonicalChannel = MiryoBootstrap.FormatChannelName(newChannel);
            MiryoBootstrap.PersistConfigString(destPath, "toolchain", "channel", canonicalChannel);
            stdout.WriteLine($"Default release channel set to '{canonicalChannel}' in '{destPath}'.");
            return 0;
        }

        if (!string.Equals(sub, "refresh", StringComparison.OrdinalIgnoreCase))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: unknown config subcommand '{sub}'. Expected 'refresh' or 'channel'.");
            return 1;
        }

        try
        {
            MiryoConfiguration existing = File.Exists(destPath)
                ? MiryoConfiguration.Load(destPath)
                : MiryoConfiguration.CreateDefault();
            string? existingRoot = existing.ResolveConfiguredToolchainRoot();
            string? existingChannel = existing.GetString("toolchain", "channel");
            ReleaseChannel fetchChannel = MiryoBootstrap.ResolveReleaseChannel(existing, channelArg);

            var (rawCfg, _, source) = MiryoBootstrap.FetchConfig(configUrl, httpOverride, fetchChannel, MiryoBootstrap.ResolveMaxRetries(existing), stdout);

            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(destPath, rawCfg);

            if (!string.IsNullOrWhiteSpace(existingRoot))
                MiryoBootstrap.PersistConfigString(destPath, "toolchain", "toolchain_root", existingRoot);
            if (!string.IsNullOrWhiteSpace(channelArg))
                MiryoBootstrap.PersistConfigString(destPath, "toolchain", "channel", MiryoBootstrap.FormatChannelName(fetchChannel));
            else if (!string.IsNullOrWhiteSpace(existingChannel) && MiryoBootstrap.TryParseReleaseChannel(existingChannel, out var prevCh) && prevCh != ReleaseChannel.Stable)
                MiryoBootstrap.PersistConfigString(destPath, "toolchain", "channel", MiryoBootstrap.FormatChannelName(prevCh));

            stdout.WriteLine($"Refreshed '{destPath}' from '{source}'.");

            MiryoConfiguration refreshedConfig = MiryoConfiguration.Load(destPath);
            MiryoBootstrap.EnsureMiryoUpdaterInstalled(effectiveMiryoDir, refreshedConfig, repository ?? new ToolchainRepository(httpOverride), stdout, channelOverride: channelArg);
            PrintUpdateHintIfAvailable(VersionString, refreshedConfig, stdout, httpOverride, channelArg);
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to refresh miryo.config: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Enumerates all distinct installed layout versions across <c>tools/</c> and <c>compiler/</c> under <paramref name="sdkRoot"/>.</summary>
    private static IReadOnlyList<string> EnumerateInstalledLayoutVersions(string sdkRoot)
    {
        string mahoSubRoot = Directory.Exists(Path.Combine(sdkRoot, "maho")) ? Path.Combine(sdkRoot, "maho") : sdkRoot;
        var versions = new HashSet<string>(StringComparer.Ordinal);
        foreach (string subDir in new[] { "tools", "compiler" })
        {
            string parent = Path.Combine(mahoSubRoot, subDir);
            if (!Directory.Exists(parent))
                continue;
            foreach (string dir in Directory.GetDirectories(parent))
            {
                string name = Path.GetFileName(dir);
                bool isVersionDir = name.Length > 0 &&
                    (char.IsDigit(name[0]) || (name.Length > 1 && (name[0] is 'v' or 'V') && char.IsDigit(name[1])));
                if (isVersionDir)
                    versions.Add(MahoPaths.NormalizeVersion(name));
            }
        }
        return versions.OrderBy(v => v, StringComparer.Ordinal).ToList();
    }

    private static bool PromptYesNo(TextReader reader, TextWriter writer, string question, bool defaultYes = false) =>
        ReadYesNo(reader, writer, question, defaultYes) ?? defaultYes;

    private static bool? ReadYesNo(TextReader reader, TextWriter writer, string question, bool defaultYes)
    {
        string defaultLabel = defaultYes ? "y" : "n";
        writer.Write($"{question} [y/n] (default: {defaultLabel}): ");
        writer.Flush();
        string? raw = reader.ReadLine();
        if (raw is null)
            return null;
        string trimmed = raw.Trim();
        if (trimmed.Length == 0)
            return defaultYes;
        return string.Equals(trimmed, "y", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Prompts for an installation directory and validates whether it exists, is empty, or matches an expected toolchain layout.
    /// Returns <see langword="null"/> if input reaches EOF before a valid path is confirmed.
    /// </summary>
    internal static string? PromptInstallDirectory(
        TextReader reader,
        TextWriter writer,
        string promptLabel,
        string suggestedDir,
        string layoutLabel,
        Func<string, bool> hasKnownLayout,
        string? currentSourceDir = null,
        bool useColors = false)
    {
        while (true)
        {
            writer.Write($"{promptLabel} [{suggestedDir}] (Enter for default): ");
            writer.Flush();
            string? raw = reader.ReadLine();
            if (raw is null)
                return null;

            string candidate = string.IsNullOrWhiteSpace(raw) ? suggestedDir : raw.Trim();
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(candidate);
            }
            catch (Exception ex)
            {
                writer.WriteLine($"{FormatError("error", useColors)}: invalid path '{candidate}': {ex.Message}. Please enter a different path.");
                writer.WriteLine();
                continue;
            }

            if (File.Exists(fullPath))
            {
                writer.WriteLine($"{FormatError("error", useColors)}: '{fullPath}' is an existing file, not a directory. Please enter a different path.");
                writer.WriteLine();
                continue;
            }

            if (!Directory.Exists(fullPath))
            {
                bool? create = ReadYesNo(
                    reader,
                    writer,
                    $"Directory '{fullPath}' does not exist. A new directory will be created at this path. Continue?",
                    defaultYes: true);
                if (create is null)
                    return null;
                if (create.Value)
                {
                    writer.WriteLine($"Selected: {fullPath} (will be created)");
                    return fullPath;
                }
                writer.WriteLine("Selected: choose a different path");
                writer.WriteLine();
                continue;
            }

            bool isEmpty = !Directory.EnumerateFileSystemEntries(fullPath).Any();
            if (isEmpty)
            {
                writer.WriteLine($"Selected: {fullPath}");
                return fullPath;
            }

            if (!string.IsNullOrWhiteSpace(currentSourceDir) &&
                string.Equals(fullPath.TrimEnd('/', '\\'), Path.GetFullPath(currentSourceDir).TrimEnd('/', '\\'), StringComparison.Ordinal))
            {
                writer.WriteLine($"Selected: {fullPath}");
                return fullPath;
            }

            if (hasKnownLayout(fullPath))
            {
                writer.WriteLine($"Selected: {fullPath}");
                return fullPath;
            }

            writer.WriteLine($"warning: Directory '{fullPath}' is not empty and does not have a known {layoutLabel} layout. Proceeding may overwrite existing files.");
            bool? chooseAnother = ReadYesNo(
                reader,
                writer,
                "Enter a different path instead?",
                defaultYes: true);
            if (chooseAnother is null)
                return null;
            if (!chooseAnother.Value)
            {
                writer.WriteLine($"Selected: {fullPath} (overwrite existing files)");
                return fullPath;
            }
            writer.WriteLine("Selected: choose a different path");
            writer.WriteLine();
        }
    }

    /// <summary> Executes the <c>miryo update</c> command to self-update the Miryo toolchain manager. </summary>
    internal static int ExecuteUpdate(
        MiryoInvocation invocation,
        IToolchainManager toolchain,
        TextWriter stdout,
        TextWriter stderr,
        IToolchainRepository? repository = null,
        System.Net.Http.HttpMessageInvoker? httpOverride = null,
        string? miryoDirOverride = null,
        string? currentVersionOverride = null)
    {
        string? stagedPath = null;
        var fromSources = new List<string>();
        string? configPath = null;
        string? channelArg = null;
        string? colorMode = invocation.ColorMode;

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];

            if (arg is "--source" or "--from" or "--repo" or "--channel" or "--config")
            {
                stderr.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: option '{arg}' requires '=' syntax (use {arg}=<value>).");
                return 1;
            }
            if (arg.StartsWith("--source=", StringComparison.OrdinalIgnoreCase))
                stagedPath = arg[(arg.IndexOf('=') + 1)..];
            else if (arg.StartsWith("--from=", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("--repo=", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string s in arg[(arg.IndexOf('=') + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    fromSources.Add(s);
            }
            else if (arg.StartsWith("--channel=", StringComparison.OrdinalIgnoreCase))
                channelArg = arg[(arg.IndexOf('=') + 1)..];
            else if (arg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase))
                configPath = arg[(arg.IndexOf('=') + 1)..];
            else if (arg == "--color")
                colorMode = "always";
            else if (arg.StartsWith("--color=", StringComparison.OrdinalIgnoreCase))
                colorMode = arg[(arg.IndexOf('=') + 1)..].ToLowerInvariant();
        }

        bool useColors = ShouldUseColors(colorMode);
        if (channelArg is not null && !MiryoBootstrap.TryParseReleaseChannel(channelArg, out _))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid channel '{channelArg}'. Expected 'stable', 'beta', or 'alpha'.");
            return 1;
        }
        string currentVersion = currentVersionOverride ?? VersionString;

        if (stagedPath is not null)
        {
            if (!File.Exists(stagedPath))
            {
                stdout.WriteLine($"miryo is up to date (version {currentVersion}).");
                return 0;
            }
            return LaunchMiryoUpdater(stagedPath, invocation.TargetVersion, useColors, stdout, stderr);
        }

        var config = MiryoConfiguration.Load(configPath);
        string effectiveChannelName = MiryoBootstrap.FormatChannelName(MiryoBootstrap.ResolveReleaseChannel(config, channelArg));
        string miryoDir = !string.IsNullOrWhiteSpace(miryoDirOverride)
            ? Path.GetFullPath(miryoDirOverride)
            : MiryoBootstrap.GetMiryoInstallDirectory();
        repository ??= new ToolchainRepository(httpOverride);

        MiryoBootstrap.EnsureMiryoUpdaterInstalled(miryoDir, config, repository, stdout, channelOverride: effectiveChannelName);

        var repoUrlsOrPaths = config.ResolveRepositorySources(fromSources, "miryo");
        if (repoUrlsOrPaths.Count > 0)
        {
            if (fromSources.Count == 0)
            {
                string? latest = MiryoBootstrap.CheckLatestReleaseVersion(config, httpOverride, effectiveChannelName);
                if (!string.IsNullOrWhiteSpace(latest) && !MiryoBootstrap.IsNewerVersion(latest, currentVersion))
                {
                    stdout.WriteLine($"miryo is up to date (version {currentVersion}).");
                    return 0;
                }
            }

            var res = repository.Install(new ToolchainInstallRequest(
                ComponentOrBundle: "miryo",
                SourceUrlOrPath: repoUrlsOrPaths[0],
                DestinationRoot: MiryoBootstrap.GetMiryoHomeRoot(miryoDir),
                VerifyChecksums: config.GetBool("toolchain", "verify_checksums", defaultValue: true),
                IncludeDependencies: false,
                AdditionalSources: repoUrlsOrPaths.Skip(1).ToList(),
                FlatMiryoLayout: false,
                Channel: effectiveChannelName,
                MaxRetries: MiryoBootstrap.ResolveMaxRetries(config)), stdout);

            if (!res.Success)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: {res.ErrorMessage ?? "failed to update miryo."}");
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(res.StagedMiryoUpdatePath))
                return LaunchMiryoUpdater(res.StagedMiryoUpdatePath, res.Version, useColors, stdout, stderr);

            stdout.WriteLine($"miryo updated (version {res.Version}).");
            return 0;
        }

        stdout.WriteLine($"miryo is up to date (version {currentVersion}).");
        return 0;
    }

    private static void PrintUpdateHintIfAvailable(
        string currentVersion,
        MiryoConfiguration config,
        TextWriter stdout,
        System.Net.Http.HttpMessageInvoker? httpOverride,
        string? channelOverride = null)
    {
        string? hint = MiryoBootstrap.FormatUpdateHintIfAvailable(currentVersion, config, httpOverride, channelOverride);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            stdout.WriteLine();
            stdout.WriteLine(hint);
        }
    }

    /// <summary> Executes the top-level <c>miryo init</c> command to initialize Miryo itself (relocation, config, updater, PATH). </summary>
    internal static int ExecuteInit(
        MiryoInvocation invocation,
        TextWriter stdout,
        TextWriter stderr,
        IToolchainRepository? repository = null,
        TextReader? stdin = null,
        System.Net.Http.HttpMessageInvoker? httpOverride = null,
        string? homeDirOverride = null,
        string? currentExeOverride = null)
    {
        string? configUrl = null;
        string? configPath = null;
        string? destDir = null;
        string? channelArg = null;
        bool? modifyPath = null;
        bool assumeYes = false;
        bool force = false;
        bool showHelp = false;
        string? colorMode = invocation.ColorMode;

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];
            switch (arg)
            {
                case "--config-url" or "--channel" or "--config" or "--to" or "--dest":
                    stderr.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 1;
                case string cu when cu.StartsWith("--config-url=", StringComparison.OrdinalIgnoreCase):
                    configUrl = cu[(cu.IndexOf('=') + 1)..];
                    break;
                case string ch when ch.StartsWith("--channel=", StringComparison.OrdinalIgnoreCase):
                    channelArg = ch[(ch.IndexOf('=') + 1)..];
                    break;
                case string cfg when cfg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    configPath = cfg[(cfg.IndexOf('=') + 1)..];
                    break;
                case string dst when dst.StartsWith("--to=", StringComparison.OrdinalIgnoreCase) || dst.StartsWith("--dest=", StringComparison.OrdinalIgnoreCase):
                    destDir = dst[(dst.IndexOf('=') + 1)..];
                    break;
                case "--modify-path":
                    modifyPath = true;
                    break;
                case "--no-modify-path":
                    modifyPath = false;
                    break;
                case "-y" or "--yes":
                    assumeYes = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                case "-h" or "--help":
                    showHelp = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        bool errColors = ShouldUseColors(colorMode);
                        stderr.WriteLine($"{FormatError("error", errColors)}: unknown option '{arg}' for 'miryo init'.");
                        return 1;
                    }
                    break;
            }
        }

        if (showHelp)
        {
            stdout.WriteLine("Usage: miryo init [options]");
            stdout.WriteLine();
            stdout.WriteLine("Initializes Miryo under ~/.miryo (miryo/, miryo/miryo.config, shims/), installs miryo-update, and updates MIRYO_HOME/PATH.");
            stdout.WriteLine();
            stdout.WriteLine("Options:");
            stdout.WriteLine("  --to=<dir>, --dest=<dir> Relocate Miryo into <dir> without prompting");
            stdout.WriteLine("  --channel=<ch>           Release channel (stable, beta, alpha; persisted to miryo.config)");
            stdout.WriteLine("  --config-url=<url|path>  Override bootstrap URL used to download miryo.config");
            stdout.WriteLine("  --config=<path>          Specify configuration file destination");
            stdout.WriteLine("  --modify-path            Automatically update MIRYO_HOME and PATH without prompting");
            stdout.WriteLine("  --no-modify-path         Skip updating MIRYO_HOME and PATH");
            stdout.WriteLine("  --force                  Overwrite existing miryo.config");
            stdout.WriteLine("  -y, --yes                Accept defaults non-interactively");
            stdout.WriteLine("  --color[=<mode>]         Control ANSI colored output (auto, always, never)");
            stdout.WriteLine("  -h, --help               Show this help text");
            return 0;
        }

        bool useColors = ShouldUseColors(colorMode);
        if (channelArg is not null && !MiryoBootstrap.TryParseReleaseChannel(channelArg, out _))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid channel '{channelArg}'. Expected 'stable', 'beta', or 'alpha'.");
            return 1;
        }
        bool isInteractive = stdin is not null || (!Console.IsInputRedirected && !Console.IsOutputRedirected && ReferenceEquals(stdout, Console.Out));
        TextReader inputReader = stdin ?? Console.In;

        var res = RunInitCore(
            configUrl,
            configPath,
            destDir,
            modifyPath,
            assumeYes,
            force,
            useColors,
            isInteractive,
            inputReader,
            stdout,
            stderr,
            repository,
            httpOverride,
            homeDirOverride,
            currentExeOverride,
            allowRelocation: true,
            channelOverride: channelArg);
        return res.ExitCode;
    }

    private sealed record MiryoInitResult(int ExitCode, string EffectiveMiryoDir, string ConfigPath);

    private static MiryoInitResult RunInitCore(
        string? configUrl,
        string? explicitConfigPath,
        string? explicitDestDir,
        bool? modifyPath,
        bool assumeYes,
        bool force,
        bool useColors,
        bool isInteractive,
        TextReader inputReader,
        TextWriter stdout,
        TextWriter stderr,
        IToolchainRepository? repository,
        System.Net.Http.HttpMessageInvoker? httpOverride,
        string? homeDirOverride,
        string? currentExeOverride,
        bool allowRelocation,
        string? channelOverride = null)
    {
        string? effectiveCurrentExe = !string.IsNullOrWhiteSpace(currentExeOverride)
            ? Path.GetFullPath(currentExeOverride)
            : Environment.ProcessPath;
        string miryoDir = !string.IsNullOrWhiteSpace(currentExeOverride)
            ? Path.GetDirectoryName(Path.GetFullPath(currentExeOverride))!
            : MiryoBootstrap.GetMiryoInstallDirectory();

        string effectiveMiryoHome = MiryoBootstrap.GetMiryoHomeRoot(miryoDir);
        string effectiveMiryoBinDir = miryoDir;
        string targetConfigPath = !string.IsNullOrWhiteSpace(explicitConfigPath)
            ? Path.GetFullPath(explicitConfigPath)
            : Path.Combine(effectiveMiryoBinDir, "miryo.config");
        MiryoRelocationResult? relocation = null;

        // 1. Validate channel and fetch miryo.config into memory BEFORE moving the binary,
        //    so a failed download (e.g. 404 on stable channel) never relocates Miryo out from under the user.
        ReleaseChannel? requestedChannel = null;
        if (!string.IsNullOrWhiteSpace(channelOverride))
        {
            if (!MiryoBootstrap.TryParseReleaseChannel(channelOverride, out var parsedCh))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: invalid channel '{channelOverride}'. Expected 'stable', 'beta', or 'alpha'.");
                return new MiryoInitResult(1, effectiveMiryoHome, targetConfigPath);
            }
            requestedChannel = parsedCh;
        }

        string? downloadedRawConfig = null;
        string? downloadedFrom = null;
        bool needConfigDownload = !File.Exists(targetConfigPath) || force || !string.IsNullOrWhiteSpace(configUrl);
        if (needConfigDownload)
        {
            try
            {
                int fetchRetries = File.Exists(targetConfigPath)
                    ? MiryoBootstrap.ResolveMaxRetries(MiryoConfiguration.Load(targetConfigPath))
                    : MiryoBootstrap.DefaultMaxRetries;
                string resolvedUrl = MiryoBootstrap.ResolveConfigUrl(configUrl);
                string downloadLabel = requestedChannel is ReleaseChannel.Alpha or ReleaseChannel.Beta && string.IsNullOrWhiteSpace(configUrl)
                    ? $"Downloading miryo.config (channel: {MiryoBootstrap.FormatChannelName(requestedChannel.Value)})..."
                    : $"Downloading miryo.config from '{resolvedUrl}'...";
                stdout.WriteLine(downloadLabel);
                (downloadedRawConfig, _, downloadedFrom) = MiryoBootstrap.FetchConfig(configUrl, httpOverride, requestedChannel, fetchRetries, stdout);
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to fetch miryo.config: {ex.Message}");
                return new MiryoInitResult(1, effectiveMiryoHome, targetConfigPath);
            }
        }

        // 2. Optional relocation (skip prompt when already in ~/.miryo / %LOCALAPPDATA%\Miryo or an initialized Miryo directory)
        if (allowRelocation)
        {
            string? chosenMiryoDir = explicitDestDir;
            bool alreadyInstalled = MiryoBootstrap.IsAlreadyInValidMiryoLocation(miryoDir, homeDirOverride);
            if (string.IsNullOrWhiteSpace(chosenMiryoDir) && !alreadyInstalled && isInteractive && !assumeYes)
            {
                bool shouldMove = PromptYesNo(
                    inputReader,
                    stdout,
                    $"Move Miryo from '{miryoDir}' into unified home layout ('~/.miryo/miryo/' with shims in '~/.miryo/shims/')?");
                stdout.WriteLine(shouldMove
                    ? "Selected: move Miryo"
                    : $"Selected: keep Miryo in '{miryoDir}'");
                stdout.WriteLine();

                if (shouldMove)
                {
                    string suggestedMiryoDir = !string.IsNullOrWhiteSpace(homeDirOverride) && !OperatingSystem.IsWindows()
                        ? Path.Combine(homeDirOverride, ".miryo")
                        : MiryoBootstrap.GetDefaultMiryoDirectory();
                    chosenMiryoDir = PromptInstallDirectory(
                        inputReader,
                        stdout,
                        "Miryo/Maho home directory (will place miryo/ and shims/ inside)",
                        suggestedMiryoDir,
                        "Miryo/Maho",
                        MiryoBootstrap.HasMiryoLayout,
                        currentSourceDir: miryoDir,
                        useColors: useColors);
                    stdout.WriteLine();
                }
            }

            if (!string.IsNullOrWhiteSpace(chosenMiryoDir))
            {
                try
                {
                    relocation = MiryoBootstrap.RelocateMiryo(
                        miryoDir,
                        chosenMiryoDir,
                        currentExePath: effectiveCurrentExe,
                        configPath: targetConfigPath);

                    if (relocation.Moved)
                    {
                        effectiveMiryoHome = relocation.TargetDir;
                        effectiveMiryoBinDir = Path.Combine(effectiveMiryoHome, "miryo");
                        if (string.IsNullOrWhiteSpace(explicitConfigPath))
                            targetConfigPath = relocation.TargetConfigPath ?? Path.Combine(effectiveMiryoBinDir, "miryo.config");
                        stdout.WriteLine($"Moved Miryo to '{effectiveMiryoBinDir}'.");
                    }
                    else
                    {
                        stdout.WriteLine($"Miryo is already located in '{effectiveMiryoBinDir}'.");
                    }
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"{FormatError("warning", useColors)}: failed to move Miryo to '{chosenMiryoDir}': {ex.Message}");
                }
            }
        }

        // 3. Write miryo.config (in miryo/ subdir alongside the binary) or update channel on existing config
        if (downloadedRawConfig is not null)
        {
            string? cfgDir = Path.GetDirectoryName(targetConfigPath);
            if (!string.IsNullOrWhiteSpace(cfgDir))
                Directory.CreateDirectory(cfgDir);

            string? existingRoot = File.Exists(targetConfigPath)
                ? MiryoConfiguration.Load(targetConfigPath).ResolveConfiguredToolchainRoot()
                : null;

            File.WriteAllText(targetConfigPath, downloadedRawConfig);
            if (!string.IsNullOrWhiteSpace(existingRoot))
                MiryoBootstrap.PersistConfigString(targetConfigPath, "toolchain", "toolchain_root", existingRoot);
            if (requestedChannel.HasValue)
                MiryoBootstrap.PersistConfigString(targetConfigPath, "toolchain", "channel", MiryoBootstrap.FormatChannelName(requestedChannel.Value));

            stdout.WriteLine($"Saved configuration to '{targetConfigPath}' (source: {downloadedFrom}).");
        }
        else
        {
            if (requestedChannel.HasValue)
                MiryoBootstrap.PersistConfigString(targetConfigPath, "toolchain", "channel", MiryoBootstrap.FormatChannelName(requestedChannel.Value));
            stdout.WriteLine($"Using existing configuration at '{targetConfigPath}'.");
        }

        MiryoConfiguration loadedConfig = MiryoConfiguration.Load(targetConfigPath);
        repository ??= new ToolchainRepository(httpOverride);

        // 4. Download/install miryo-update, write manifest.json in miryo/, and create unified shims in <miryo_home>/shims/
        MiryoBootstrap.EnsureMiryoUpdaterInstalled(effectiveMiryoHome, loadedConfig, repository, stdout, channelOverride: channelOverride);
        Directory.CreateDirectory(effectiveMiryoBinDir);
        string binManifestPath = Path.Combine(effectiveMiryoBinDir, "manifest.json");
        if (!File.Exists(binManifestPath))
        {
            string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
            string channel = loadedConfig.GetString("toolchain", "channel") ?? "stable";
            new BinManifest(VersionString, "miryo" + exeExt, "miryo-update" + exeExt, channel).Save(binManifestPath);
            stdout.WriteLine($"Created '{binManifestPath}'.");
        }
        new LocalToolchainManager(Path.Combine(effectiveMiryoHome, "maho"), loadedConfig).UpdateShims(MahoPaths.DefaultFrontendVersion);

        // 5. Optional MIRYO_HOME / unified shims PATH prompt
        string shimsDir = MahoPaths.GetShimsDir(effectiveMiryoHome);
        bool shouldAskPath = !modifyPath.HasValue && !assumeYes && isInteractive;
        bool updateMiryoPath = modifyPath ?? assumeYes;
        if (shouldAskPath)
        {
            stdout.WriteLine();
            updateMiryoPath = PromptYesNo(
                inputReader,
                stdout,
                $"Add unified shims directory '{shimsDir}' (and {MiryoBootstrap.MiryoHomeEnvVar}='{effectiveMiryoHome}') to PATH/environment?");
            stdout.WriteLine(updateMiryoPath
                ? $"Selected: add '{shimsDir}' to PATH"
                : "Selected: skip Miryo PATH update");
        }

        if (updateMiryoPath)
            stdout.WriteLine(EnvironmentUpdater.ConfigureMiryoEnvironment(effectiveMiryoHome, remove: false, homeDirOverride: homeDirOverride));
        else if (shouldAskPath)
            stdout.WriteLine($"To add manually:\n{EnvironmentUpdater.FormatManualInstructions(MiryoBootstrap.MiryoHomeEnvVar, effectiveMiryoHome, shimsDir)}");

        // 6. Check for newer release version (best-effort)
        PrintUpdateHintIfAvailable(VersionString, loadedConfig, stdout, httpOverride, channelOverride);

        if (relocation is { DeferredDeletePaths.Count: > 0, TargetExePath: not null })
            LaunchMovedCleanup(relocation.TargetExePath, relocation.DeferredDeletePaths);

        return new MiryoInitResult(0, effectiveMiryoHome, targetConfigPath);
    }

    /// <summary> Executes the top-level <c>miryo uninstall</c> command to remove Miryo and optionally purge the SDK and PATH entries. </summary>
    internal static int ExecuteUninstall(
        MiryoInvocation invocation,
        IToolchainManager toolchain,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin = null,
        string? homeDirOverride = null,
        string? currentExeOverride = null)
    {
        string? configPath = null;
        string? colorMode = invocation.ColorMode;
        bool? purgeEishoOpt = null;
        bool? removePathOpt = null;
        bool assumeYes = false;
        bool showHelp = false;

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];
            switch (arg)
            {
                case "--config":
                    stderr.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: option '--config' requires '=' syntax (use --config=<path>).");
                    return 1;
                case string cfg when cfg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    configPath = cfg[(cfg.IndexOf('=') + 1)..];
                    break;
                case "--purge-eisho":
                    purgeEishoOpt = true;
                    break;
                case "--no-purge-eisho":
                    purgeEishoOpt = false;
                    break;
                case "--remove-path":
                    removePathOpt = true;
                    break;
                case "--no-remove-path":
                    removePathOpt = false;
                    break;
                case "-y" or "--yes":
                    assumeYes = true;
                    break;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                case "-h" or "--help":
                    showHelp = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        bool errColors = ShouldUseColors(colorMode);
                        stderr.WriteLine($"{FormatError("error", errColors)}: unknown option '{arg}' for 'miryo uninstall'.");
                        return 1;
                    }
                    break;
            }
        }

        if (showHelp)
        {
            stdout.WriteLine("Usage: miryo uninstall [options]");
            stdout.WriteLine();
            stdout.WriteLine("Uninstalls Miryo and its managed Maho toolchain (~/.miryo/), and optionally removes Eisho (~/.eisho/).");
            stdout.WriteLine();
            stdout.WriteLine("Options:");
            stdout.WriteLine("  --purge-eisho            Remove the independent Eisho runtime directory without prompting");
            stdout.WriteLine("  --no-purge-eisho         Keep the independent Eisho runtime directory");
            stdout.WriteLine("  --remove-path            Remove PATH and environment entries without prompting");
            stdout.WriteLine("  --no-remove-path         Keep PATH and environment entries");
            stdout.WriteLine("  -y, --yes                Accept defaults non-interactively");
            stdout.WriteLine("  --config=<path>          Specify configuration file (default: miryo.config)");
            stdout.WriteLine("  --color[=<mode>]         Control ANSI colored output (auto, always, never)");
            stdout.WriteLine("  -h, --help               Show this help text");
            return 0;
        }

        bool useColors = ShouldUseColors(colorMode);
        bool isInteractive = stdin is not null || (!Console.IsInputRedirected && !Console.IsOutputRedirected && ReferenceEquals(stdout, Console.Out));
        TextReader inputReader = stdin ?? Console.In;

        string? effectiveCurrentExe = !string.IsNullOrWhiteSpace(currentExeOverride)
            ? Path.GetFullPath(currentExeOverride)
            : Environment.ProcessPath;
        string miryoDir = !string.IsNullOrWhiteSpace(currentExeOverride)
            ? Path.GetDirectoryName(Path.GetFullPath(currentExeOverride))!
            : MiryoBootstrap.GetMiryoInstallDirectory();

        // Load config before deleting miryo.config so we still know where Maho and Eisho are installed.
        MiryoConfiguration config = MiryoConfiguration.Load(configPath);
        string miryoHomeRoot = MiryoBootstrap.GetMiryoHomeRoot(miryoDir);
        string? eishoRoot = config.ResolveConfiguredEishoRoot() ?? MahoPaths.TryResolveEishoRoot(config);
        bool hasEishoDir = !string.IsNullOrWhiteSpace(eishoRoot) && Directory.Exists(eishoRoot);
        bool hasEishoRoot = !string.IsNullOrWhiteSpace(eishoRoot);

        bool removeMiryoPath = removePathOpt ?? false;
        if (!removePathOpt.HasValue && isInteractive && !assumeYes)
        {
            removeMiryoPath = PromptYesNo(
                inputReader,
                stdout,
                $"Clean up {MiryoBootstrap.MiryoHomeEnvVar} ('{MahoPaths.GetShimsDir(miryoHomeRoot)}') PATH and environment entries?");
            stdout.WriteLine(removeMiryoPath
                ? $"Selected: clean up {MiryoBootstrap.MiryoHomeEnvVar} PATH and environment entries"
                : $"Selected: keep {MiryoBootstrap.MiryoHomeEnvVar} PATH and environment entries");
            stdout.WriteLine();
        }

        bool purgeEisho = purgeEishoOpt ?? false;
        if (!purgeEishoOpt.HasValue && hasEishoDir && isInteractive && !assumeYes)
        {
            stdout.WriteLine($"{FormatError("warning", useColors)}: Existing applications and toolchains that depend on Eisho will stop working after uninstalling it.");
            purgeEisho = PromptYesNo(
                inputReader,
                stdout,
                $"Remove independent Eisho runtime directory '{eishoRoot}'?");
            stdout.WriteLine(purgeEisho
                ? $"Selected: remove '{eishoRoot}'"
                : $"Selected: keep '{eishoRoot}'");
            stdout.WriteLine();
        }

        bool removeEishoPath = removePathOpt ?? false;
        if (!removePathOpt.HasValue && purgeEisho && hasEishoRoot && isInteractive && !assumeYes)
        {
            removeEishoPath = PromptYesNo(
                inputReader,
                stdout,
                $"Clean up {MiryoBootstrap.EishoHomeEnvVar} ('{MahoPaths.GetEishoShimsDir(eishoRoot!)}') PATH and environment entries?");
            stdout.WriteLine(removeEishoPath
                ? $"Selected: clean up {MiryoBootstrap.EishoHomeEnvVar} PATH and environment entries"
                : $"Selected: keep {MiryoBootstrap.EishoHomeEnvVar} PATH and environment entries");
            stdout.WriteLine();
        }

        if (isInteractive && !assumeYes)
        {
            string scope = purgeEisho ? "Miryo, Maho, and Eisho" : "Miryo and its managed Maho toolchain";
            bool confirmed = PromptYesNo(
                inputReader,
                stdout,
                $"This command is destructive and will remove {scope}. Do you want to proceed?",
                defaultYes: true);
            stdout.WriteLine();
            if (!confirmed)
            {
                stdout.WriteLine("Uninstall cancelled.");
                return 0;
            }
        }

        if (removeMiryoPath)
            stdout.WriteLine(EnvironmentUpdater.ConfigureMiryoEnvironment(miryoHomeRoot, remove: true, homeDirOverride: homeDirOverride));

        // Always remove the Maho toolchain managed under ~/.miryo (maho/ + Maho shims) without asking separately.
        if (Directory.Exists(Path.Combine(miryoHomeRoot, "maho")) || Directory.Exists(Path.Combine(miryoHomeRoot, "shims")))
        {
            var sdkClean = MiryoBootstrap.CleanupSdkDirectory(miryoHomeRoot);
            if (sdkClean.RemovedPaths.Count > 0)
                stdout.WriteLine($"Removed managed Maho toolchain from '{Path.Combine(miryoHomeRoot, "maho")}'.");
            if (sdkClean.DeferredDeletePaths.Count > 0)
                stderr.WriteLine($"{FormatError("warning", useColors)}: could not remove {sdkClean.DeferredDeletePaths.Count} locked Maho item(s) under '{miryoHomeRoot}'.");
        }

        if (purgeEisho && hasEishoDir)
        {
            var eishoClean = MiryoBootstrap.CleanupEishoDirectory(eishoRoot!);
            if (eishoClean.RemovedDirectory)
                stdout.WriteLine($"Removed Eisho directory '{eishoRoot}'.");
            else if (eishoClean.RemovedPaths.Count > 0)
                stdout.WriteLine($"Removed Eisho files from '{eishoRoot}' (directory kept because other files remain).");
            if (eishoClean.DeferredDeletePaths.Count > 0)
                stderr.WriteLine($"{FormatError("warning", useColors)}: could not remove {eishoClean.DeferredDeletePaths.Count} locked Eisho item(s) under '{eishoRoot}'.");
        }

        if (removeEishoPath && hasEishoRoot)
            stdout.WriteLine(EnvironmentUpdater.ConfigureEishoEnvironment(eishoRoot!, remove: true, homeDirOverride: homeDirOverride));

        if (Directory.Exists(miryoDir) || Directory.Exists(miryoHomeRoot))
        {
            var miryoClean = MiryoBootstrap.CleanupMiryoDirectory(miryoDir, effectiveCurrentExe);
            if (miryoClean.RemovedDirectory)
                stdout.WriteLine($"Removed Miryo directory '{miryoHomeRoot}'.");
            else if (miryoClean.RemovedPaths.Count > 0 || miryoClean.DeferredDeletePaths.Count > 0)
                stdout.WriteLine($"Removed Miryo files from '{miryoHomeRoot}' (directory kept if other files remain).");
            if (miryoClean.DeferredDeletePaths.Count > 0)
                LaunchDeferredSelfCleanupWindows(miryoClean.DeferredDeletePaths, miryoDir);
        }

        return 0;
    }

    /// <summary>
    /// Spawns <c>miryo-update</c> with an inherited anonymous pipe handle so the updater can replace
    /// the running Miryo binary after this process exits.
    /// </summary>
    private static int LaunchMiryoUpdater(string stagedPath, string targetVersion, bool useColors, TextWriter stdout, TextWriter stderr)
    {
        string currentExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "miryo");
        string binDir = Path.GetDirectoryName(Path.GetFullPath(currentExe))!;
        string updaterName = OperatingSystem.IsWindows() ? "miryo-update.exe" : "miryo-update";
        string updaterPath = Path.Combine(binDir, updaterName);

        if (!File.Exists(updaterPath))
            updaterPath = Path.Combine(AppContext.BaseDirectory, updaterName);

        if (!File.Exists(stagedPath) || !File.Exists(updaterPath))
        {
            stdout.WriteLine($"miryo is up to date (version {VersionString}).");
            return 0;
        }

        stdout.WriteLine("Applying miryo update...");
        using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        string clientHandle = pipeServer.GetClientHandleAsString();

        var psi = MiryoConfiguration.CreateProcessStartInfo(updaterPath, [
            $"--pipe-handle={clientHandle}",
            $"--target={currentExe}",
            $"--source={stagedPath}",
            $"--version={targetVersion}",
            $"--color={(useColors ? "always" : "never")}"
        ]);

        using var updateProc = Process.Start(psi);
        if (updateProc is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to start miryo-update process.");
            return 1;
        }

        pipeServer.DisposeLocalCopyOfClientHandle();
        stdout.WriteLine("Spawning miryo-update and exiting to apply update.");

        return 0;
    }

    /// <summary>
    /// On Windows, schedules delayed deletion of locked Miryo executable(s) and attempts a non-recursive
    /// <c>rmdir</c> (succeeds only when the directory is empty) after the current process exits.
    /// </summary>
    private static void LaunchDeferredSelfCleanupWindows(IReadOnlyList<string> pathsToDelete, string miryoDir)
    {
        if (!OperatingSystem.IsWindows() || pathsToDelete.Count == 0)
            return;

        try
        {
            var commands = new List<string> { "ping -n 2 127.0.0.1 >nul" };
            foreach (string path in pathsToDelete)
                commands.Add($"del /f /q \"{path}\" >nul 2>nul");
            commands.Add($"rmdir \"{miryoDir}\" >nul 2>nul");

            var psi = new ProcessStartInfo("cmd.exe", $"/c \"{string.Join(" & ", commands)}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };
            using var _ = Process.Start(psi);
        }
        catch
        {
            // Best-effort post-exit cleanup on Windows.
        }
    }

    /// <summary>
    /// Spawns the relocated <c>miryo</c> executable with an inherited anonymous pipe handle so it can
    /// delete locked original files (e.g., running <c>miryo.exe</c> on Windows) immediately after this process exits.
    /// </summary>
    private static void LaunchMovedCleanup(string targetExePath, IReadOnlyList<string> pathsToDelete)
    {
        try
        {
            if (!File.Exists(targetExePath) || pathsToDelete.Count == 0)
                return;

            using var pipeServer = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            string clientHandle = pipeServer.GetClientHandleAsString();
            var args = new List<string> { "cleanup-moved", $"--pipe-handle={clientHandle}" };
            foreach (string path in pathsToDelete)
                args.Add($"--delete={path}");

            var psi = MiryoConfiguration.CreateProcessStartInfo(targetExePath, args);
            psi.CreateNoWindow = true;
            using var proc = Process.Start(psi);
            pipeServer.DisposeLocalCopyOfClientHandle();
        }
        catch
        {
            // Best-effort cleanup; the relocated binary is already in place.
        }
    }

    /// <summary>
    /// Internal helper invoked by a relocated <c>miryo</c> binary to remove original files once the
    /// parent process exits and closes the inherited anonymous pipe handle.
    /// </summary>
    internal static int ExecuteCleanupMoved(string[] args)
    {
        string? pipeHandle = null;
        var paths = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--pipe-handle=", StringComparison.OrdinalIgnoreCase))
                pipeHandle = args[i][(args[i].IndexOf('=') + 1)..];
            else if (args[i].StartsWith("--delete=", StringComparison.OrdinalIgnoreCase))
                paths.Add(args[i][(args[i].IndexOf('=') + 1)..]);
        }

        if (string.IsNullOrWhiteSpace(pipeHandle) || paths.Count == 0)
            return 0;

        try
        {
            using var pipe = new AnonymousPipeClientStream(PipeDirection.In, pipeHandle);
            _ = pipe.ReadByte();
        }
        catch
        {
            return 0;
        }

        foreach (string path in paths)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                        break;
                    File.Delete(path);
                    break;
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    System.Threading.Thread.Sleep(100);
                }
            }
        }

        return 0;
    }
}
