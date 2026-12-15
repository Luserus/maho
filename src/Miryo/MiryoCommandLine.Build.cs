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
using Maho.Server;
using Miryo.Build;
using Miryo.Toolchain;

namespace Miryo;


public static partial class MiryoCommandLine
{
    /// <summary>
    /// Executes the <c>miryo build</c> (or <c>--check</c>) command for a project, workspace, or directory target.
    /// </summary>
    /// <param name="args">Command-line arguments following the command verb.</param>
    /// <param name="stdout">Standard output writer.</param>
    /// <param name="stderr">Standard error writer.</param>
    /// <param name="checkOnly">Whether to run semantic checking only without emitting binaries.</param>
    /// <param name="invocation">Optional parsed CLI invocation metadata.</param>
    /// <param name="toolchain">Optional toolchain manager override.</param>
    /// <returns>Zero if the build succeeds; otherwise 1.</returns>
    private static int ExecuteBuild(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        bool checkOnly = false,
        MiryoInvocation? invocation = null,
        IToolchainManager? toolchain = null)
    {
        string? targetPath = null;
        string? configPath = null;
        string? profileName = null;
        bool noProject = false;
        bool stopAtIl = false;
        string? outputDir = null;
        string? colorMode = null;
        bool buildAll = false;
        var targetProjects = new List<string>();
        var targetWorkspaces = new List<string>();
        var excludedProjects = new List<string>();
        bool useColors = ShouldUseColors(colorMode);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            switch (arg)
            {
                case "--config":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the --config option requires a configuration file path.");
                        return 1;
                    }

                    configPath = args[++i];
                    break;
                case "--profile":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the --profile option requires a profile name.");
                        return 1;
                    }
                    profileName = args[++i];
                    break;
                case string prof when prof.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase):
                    profileName = prof[(prof.IndexOf('=') + 1)..];
                    break;
                case "-np" or "--no-project" or "--allow-no-project":
                    noProject = true;
                    break;
                case "--stop-at-il" or "--emit-il":
                    stopAtIl = true;
                    break;
                case "--check":
                    checkOnly = true;
                    break;
                case "-p" or "--project":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the -p/--project option requires a project name.");
                        return 1;
                    }

                    string projArg = args[++i];
                    foreach (var p in projArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        targetProjects.Add(p);
                    break;
                case string p when p.StartsWith("--project=", StringComparison.OrdinalIgnoreCase):
                    string pVal = p[(p.IndexOf('=') + 1)..];
                    foreach (var proj in pVal.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        targetProjects.Add(proj);
                    break;
                case "-w" or "--workspace":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the -w/--workspace option requires a workspace name.");
                        return 1;
                    }
                    string wsArg = args[++i];
                    foreach (var w in wsArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        targetWorkspaces.Add(w);
                    break;
                case string w when w.StartsWith("--workspace=", StringComparison.OrdinalIgnoreCase):
                    string wVal = w[(w.IndexOf('=') + 1)..];
                    foreach (var wsName in wVal.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        targetWorkspaces.Add(wsName);
                    break;
                case "--all":
                    buildAll = true;
                    break;
                case "--exclude":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the --exclude option requires a project name.");
                        return 1;
                    }

                    string exclArg = args[++i];
                    foreach (var p in exclArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        excludedProjects.Add(p);
                    break;
                case string e when e.StartsWith("--exclude=", StringComparison.OrdinalIgnoreCase):
                    string eVal = e[(e.IndexOf('=') + 1)..];
                    foreach (var proj in eVal.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        excludedProjects.Add(proj);
                    break;
                case "--color":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        colorMode = args[++i].ToLowerInvariant();
                    else
                        colorMode = "always";

                    useColors = ShouldUseColors(colorMode);
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    useColors = ShouldUseColors(colorMode);
                    break;
                case "-o" or "--output":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the -o/--output option requires a destination path.");
                        return 1;
                    }

                    outputDir = args[++i];
                    break;
                case "-h" or "--help":
                    PrintBuildUsage(stdout);
                    return 0;
                default:
                    if (arg.StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: unknown option '{arg}' for 'miryo build'.");
                        return 1;
                    }
                    if (targetPath is not null)
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: only one target directory or project file can be specified.");
                        return 1;
                    }

                    targetPath = arg;
                    break;
            }
        }

        targetPath ??= Directory.GetCurrentDirectory();
        string fullTargetPath = Path.GetFullPath(targetPath);
        var buildTimer = Stopwatch.StartNew();

        MiryoConfiguration config;
        try
        {
            config = MiryoConfiguration.Load(configPath);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to load configuration: {ex.Message}");
            return 1;
        }

        var effectiveToolchain = configPath is not null
            ? new LocalToolchainManager(config: config)
            : (toolchain ?? new LocalToolchainManager(config: config));

        if (!noProject)
        {
            var wsOrProj = MiryoBuildSystem.FindWorkspaceOrProject(fullTargetPath);
            if (wsOrProj is { IsWorkspace: true } wsInfo)
            {
                return ExecuteWorkspaceBuild(
                    wsInfo.FilePath,
                    targetProjects,
                    targetWorkspaces,
                    buildAll,
                    excludedProjects,
                    outputDir,
                    profileName,
                    checkOnly,
                    stopAtIl,
                    colorMode,
                    config,
                    effectiveToolchain,
                    invocation,
                    stdout,
                    stderr);
            }

            if (targetProjects.Count > 0 || targetWorkspaces.Count > 0 || buildAll || excludedProjects.Count > 0)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: options -p/--project, -w/--workspace, --all, and --exclude can only be used when building a workspace.");
                return 1;
            }
        }

        bool hasExplicitCliVersion = invocation is not null &&
            (invocation.Properties.ContainsKey("v") || invocation.Properties.ContainsKey("version"));
        string baseVersion = hasExplicitCliVersion ? invocation!.TargetVersion : effectiveToolchain.ActiveVersion;

        var mahocArgs = new List<string>();
        string displayProjectName = Path.GetFileNameWithoutExtension(fullTargetPath);

        if (!noProject && Directory.Exists(fullTargetPath))
        {
            string? foundProject = MiryoBuildSystem.FindProjectFile(fullTargetPath);

            if (foundProject is not null)
                displayProjectName = Path.GetFileNameWithoutExtension(foundProject);
        }

        string[]? explicitSourcePaths = null;
        useColors = ShouldUseColors(colorMode);
        bool useRelativePaths = invocation?.RelativePaths ?? true;

        mahocArgs.Add("--color");
        mahocArgs.Add(useColors ? "always" : "never");
        mahocArgs.Add("--diagnostic-paths");
        mahocArgs.Add(useRelativePaths ? "relative" : "full");

        if (checkOnly)
            mahocArgs.Add("--check");
        else if (stopAtIl)
            mahocArgs.Add("--emit-il");

        if (outputDir is not null)
        {
            mahocArgs.Add("-o");
            mahocArgs.Add(outputDir);
        }

        stdout.WriteLine($"Building '{displayProjectName}'");
        stdout.WriteLine($"From: {FormatDisplayPath(fullTargetPath, useRelativePaths)}");
        stdout.WriteLine();
        StartPipelineStage(stdout, "Analyzing project configuration...");
        var configurationTimer = Stopwatch.StartNew();

        string effectiveVersion = baseVersion;

        if (noProject)
        {
            if (File.Exists(fullTargetPath) || Directory.Exists(fullTargetPath))
                mahocArgs.Add(fullTargetPath);
            else
            {
                configurationTimer.Stop();
                CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("project:");
                stderr.WriteLine($"{FormatError("error", useColors)}: input path not found: {FormatDisplayPath(fullTargetPath, useRelativePaths)}");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0");
                stdout.Flush();
                return 1;
            }
        }
        else
        {
            string projectFilePath;

            if (File.Exists(fullTargetPath) && string.Equals(Path.GetExtension(fullTargetPath), ".mhpr", StringComparison.OrdinalIgnoreCase))
                projectFilePath = fullTargetPath;
            else if (Directory.Exists(fullTargetPath))
            {
                string? found = MiryoBuildSystem.FindProjectFile(fullTargetPath);

                if (found is null)
                {
                    configurationTimer.Stop();
                    CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                    stdout.Flush();
                    stderr.WriteLine();
                    stderr.WriteLine("project:");
                    stderr.WriteLine($"{FormatError("error", useColors)}: no project file ('.mhpr') found in '{FormatDisplayPath(fullTargetPath, useRelativePaths)}'. Use --no-project to compile without a project file.");
                    stderr.Flush();
                    stdout.WriteLine();
                    stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                    stdout.WriteLine();
                    stdout.WriteLine("errors: 1, warnings: 0");
                    stdout.Flush();
                    return 1;
                }

                projectFilePath = found;
            }
            else
            {
                configurationTimer.Stop();
                CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("project:");
                stderr.WriteLine($"{FormatError("error", useColors)}: input path not found: {FormatDisplayPath(fullTargetPath, useRelativePaths)}");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0");
                stdout.Flush();

                return 1;
            }

            MahoProject project;
            try
            {
                project = MiryoBuildSystem.LoadProject(projectFilePath);
            }
            catch (Exception ex)
            {
                configurationTimer.Stop();
                CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("project:");
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to load project '{FormatDisplayPath(projectFilePath, useRelativePaths)}': {ex.Message}");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0");
                stdout.Flush();

                return 1;
            }

            if (!hasExplicitCliVersion && !string.IsNullOrWhiteSpace(project.ToolchainVersion))
                effectiveVersion = MahoPaths.NormalizeVersion(project.ToolchainVersion);

            if (outputDir is null && project.TargetDirectory is not null)
            {
                mahocArgs.Add("-o");
                mahocArgs.Add(project.TargetDirectory);
            }

            var compiledKeysByProjectFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // Build upstream dependencies in topological order and collect maho-server CompilationKeys
            if (project.References.Count > 0 || project.ProjectsReferenced.Count > 0)
            {
                ProjectDependencyGraph graph;
                try
                {
                    graph = ProjectDependencyGraph.BuildFromRoot(project);
                }
                catch (Exception ex)
                {
                    configurationTimer.Stop();
                    CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                    stdout.Flush();
                    stderr.WriteLine();
                    stderr.WriteLine("project:");
                    stderr.WriteLine($"{FormatError("error", useColors)}: {ex.Message}");
                    stderr.Flush();
                    stdout.WriteLine();
                    stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                    stdout.WriteLine();
                    stdout.WriteLine("errors: 1, warnings: 0");
                    stdout.Flush();
                    return 1;
                }

                string canonicalRootPath = Path.GetFullPath(project.ProjectFilePath);
                foreach (var tier in graph.Tiers)
                {
                    foreach (var depProj in tier)
                    {
                        string canonicalDepPath = Path.GetFullPath(depProj.ProjectFilePath);
                        if (string.Equals(canonicalDepPath, canonicalRootPath, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string depVersion = hasExplicitCliVersion
                            ? invocation!.TargetVersion
                            : (depProj.ToolchainVersion is not null ? MahoPaths.NormalizeVersion(depProj.ToolchainVersion) : baseVersion);
                        var (depMahoc, depServer, depPackage) = ResolveCompilerToolchain(depVersion, config, effectiveToolchain);
                        if (depMahoc is null)
                        {
                            configurationTimer.Stop();
                            CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                            stdout.Flush();
                            stderr.WriteLine($"{FormatError("error", useColors)}: could not locate 'mahoc' compiler executable for dependency '{depProj.ProjectName}' (toolchain v{depVersion}).");
                            stderr.Flush();
                            return 1;
                        }

                        string depOutDir = depProj.TargetDirectory ?? outputDir ?? Path.Combine(depProj.ProjectDirectory, "target");
                        var depResult = CompileProject(
                            depMahoc,
                            depProj,
                            depOutDir,
                            checkOnly,
                            stopAtIl,
                            useColors,
                            useRelativePaths,
                            depServer,
                            depPackage,
                            compiledKeysByProjectFile);

                        if (!depResult.Success)
                        {
                            configurationTimer.Stop();
                            CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                            stdout.Flush();
                            if (!string.IsNullOrWhiteSpace(depResult.Diagnostics))
                            {
                                stderr.WriteLine();
                                stderr.WriteLine($"compiler errors in dependency '{FormatDisplayPath(depProj.ProjectFilePath, useRelativePaths)}':");
                                stderr.WriteLine(depResult.Diagnostics.TrimEnd());
                                stderr.Flush();
                            }
                            stdout.WriteLine();
                            stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                            stdout.WriteLine();
                            stdout.WriteLine($"errors: {depResult.ErrorCount}, warnings: {depResult.WarningCount}");
                            stdout.Flush();
                            return 1;
                        }

                        compiledKeysByProjectFile[canonicalDepPath] = depResult.CompilationKey ?? canonicalDepPath;
                    }
                }
            }

            AppendProjectCompilerArgs(mahocArgs, project, compiledKeysByProjectFile);

            mahocArgs.Add("--source-paths-stdin");
            explicitSourcePaths = [.. project.SourceFiles];
        }

        var (mahocPath, serverPath, compilerPackagePath) = ResolveCompilerToolchain(effectiveVersion, config, effectiveToolchain);

        if (mahocPath is null)
        {
            configurationTimer.Stop();
            CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
            stderr.WriteLine($"{FormatError("error", useColors)}: Could not locate 'mahoc' compiler executable for toolchain v{effectiveVersion}.");
            stderr.WriteLine($"searched candidates: {string.Join(", ", config.GetToolCandidates("mahoc"))}");
            stderr.WriteLine("configure its path in miryo.config or install it with 'miryo tool install mahoc'.");
            return 1;
        }

        if (serverPath is not null)
        {
            mahocArgs.Add("--server-path");
            mahocArgs.Add(serverPath);
        }

        if (compilerPackagePath is not null)
        {
            mahocArgs.Add("--compiler-package");
            mahocArgs.Add(compilerPackagePath);
        }

        configurationTimer.Stop();
        CompletePipelineStage(stdout, success: true, configurationTimer.Elapsed, useColors);

        StartPipelineStage(stdout, "Executing core compile...");
        var compileTimer = Stopwatch.StartNew();

        try
        {
            var psi = MiryoConfiguration.CreateProcessStartInfo(mahocPath, mahocArgs);
            psi.RedirectStandardInput = explicitSourcePaths is not null;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            string resultPipeName = $"miryo-result-{Guid.NewGuid():N}";
            psi.ArgumentList.Add("--result-pipe");
            psi.ArgumentList.Add(resultPipeName);

            using var resultPipe = new NamedPipeServerStream(resultPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var process = Process.Start(psi);

            if (process is null)
            {
                compileTimer.Stop();
                CompletePipelineStage(stdout, success: false, compileTimer.Elapsed, useColors);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("compiler:");
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to launch 'mahoc' process.");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0");
                stdout.Flush();
                return 1;
            }

            if (explicitSourcePaths is not null)
            {
                foreach (string sourcePath in explicitSourcePaths)
                    process.StandardInput.WriteLine(sourcePath);

                process.StandardInput.Close();
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var diagnosticsTask = process.StandardError.ReadToEndAsync();
            using var pipeTimeout = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
            Task pipeConnection = resultPipe.WaitForConnectionAsync(pipeTimeout.Token);
            Task processExit = process.WaitForExitAsync();

            if (Task.WhenAny(pipeConnection, processExit).GetAwaiter().GetResult() == processExit)
            {
                string compilerDiagnostics = diagnosticsTask.GetAwaiter().GetResult();
                throw new InvalidDataException($"{FormatError("error", useColors)}: mahoc exited before writing its result pipe (exit code {process.ExitCode}). {compilerDiagnostics}".TrimEnd());
            }

            pipeConnection.GetAwaiter().GetResult();
            using var resultReader = new StreamReader(resultPipe, Encoding.UTF8, leaveOpen: true);
            string resultJson = resultReader.ReadToEnd();
            process.WaitForExit();

            compileTimer.Stop();
            string compilerOutput = outputTask.GetAwaiter().GetResult();
            string diagnostics = diagnosticsTask.GetAwaiter().GetResult();

            long elapsedTicks = compileTimer.Elapsed.Ticks;
            bool hasErrors = process.ExitCode != 0;
            int errorCount = hasErrors ? 1 : 0;
            int warningCount = 0;
            bool laterStagesNotImplemented = false;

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

                laterStagesNotImplemented = root.TryGetProperty("pipelineError", out JsonElement pipeline) &&
                    pipeline.ValueKind == JsonValueKind.String &&
                    pipeline.GetString()?.Contains("lowering and code-generation", StringComparison.OrdinalIgnoreCase) == true;
            }

            TimeSpan compileElapsed = TimeSpan.FromTicks(elapsedTicks);
            CompletePipelineStage(stdout, success: !hasErrors, compileElapsed, useColors);

            if (!string.IsNullOrEmpty(compilerOutput))
            {
                stdout.Write(compilerOutput);
                stdout.Flush();
            }

            if (!string.IsNullOrWhiteSpace(diagnostics))
            {
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("compiler:");
                stderr.WriteLine(diagnostics.TrimEnd());
                stderr.Flush();
            }

            if (laterStagesNotImplemented)
                stdout.WriteLine($"build {FormatFailed("failed", useColors)} due to later stages not being implemented");

            bool buildSuccessful = process.ExitCode == 0 && !laterStagesNotImplemented;
            stdout.WriteLine();
            stdout.WriteLine($"build {FormatStatus(buildSuccessful, useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
            stdout.WriteLine();
            stdout.WriteLine($"errors: {errorCount}, warnings: {warningCount}");
            stdout.Flush();

            return buildSuccessful ? 0 : 1;
        }
        catch (Exception ex)
        {
            compileTimer.Stop();
            CompletePipelineStage(stdout, success: false, compileTimer.Elapsed, useColors);
            stdout.Flush();
            stderr.WriteLine();
            stderr.WriteLine("compiler:");
            stderr.WriteLine($"{FormatError("error", useColors)}: failed launching compiler: {ex.Message}");
            stderr.Flush();
            stdout.WriteLine();
            stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
            stdout.WriteLine();
            stdout.WriteLine("errors: 1, warnings: 0");
            stdout.Flush();

            return 1;
        }
    }

    /// <summary> Converts a PascalCase or camelCase string into lowercase kebab-case. </summary>
    private static string ToKebabCase(string value)
    {
        var result = new StringBuilder(value.Length + 8);

        for (int i = 0; i < value.Length; i++)
        {
            if (i > 0 && char.IsUpper(value[i]) && (char.IsLower(value[i - 1]) || char.IsDigit(value[i - 1])))
                result.Append('-');

            result.Append(char.ToLowerInvariant(value[i]));
        }

        return result.ToString();
    }

    /// <summary> Formats a duration using the largest unit (<c>s</c>, <c>ms</c>, <c>µs</c>, or <c>ns</c>) with non-breaking spaces. </summary>
    private static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalSeconds >= 1)
            return $"{elapsed.TotalSeconds:0.##}\u00A0s";
        if (elapsed.TotalMilliseconds >= 1)
            return $"{elapsed.TotalMilliseconds:0.##}\u00A0ms";
        if (elapsed.TotalMicroseconds >= 1)
            return $"{elapsed.TotalMicroseconds:0.##}\u00A0µs";

        return $"{elapsed.Ticks * 100:n0}\u00A0ns";
    }

    /// <summary> Extracts the <c>--color</c> option value from raw command-line arguments, if present. </summary>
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

    /// <summary>
    /// Resolves paths to the <c>mahoc</c> compiler, <c>maho-server</c> daemon, and compiler package directory
    /// for <paramref name="effectiveVersion"/> using the toolchain manager and configuration fallbacks.
    /// </summary>
    private static (string? MahocPath, string? ServerPath, string? CompilerPackagePath) ResolveCompilerToolchain(
        string effectiveVersion,
        MiryoConfiguration config,
        IToolchainManager toolchain)
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["version"] = MahoPaths.NormalizeVersion(effectiveVersion)
        };
        if (toolchain is LocalToolchainManager local && local.ToolchainRoot is not null)
            vars["toolchain_root"] = local.ToolchainRoot;

        string? mahocPath = toolchain.FindTool("mahoc", effectiveVersion) ?? config.FindTool("mahoc", vars);
        string? serverPath = toolchain.FindTool("maho-server", effectiveVersion) ?? config.FindTool("mahoc_server", vars);
        string? compilerPackagePath = toolchain.FindCompilerDirectory(effectiveVersion) ?? config.FindDirectory("mahoc_compiler", vars);
        return (mahocPath, serverPath, compilerPackagePath);
    }

    /// <summary> Recursively prints nested child workspaces and project counts as an indented tree. </summary>
    private static void PrintWorkspaceTree(MiryoWorkspace ws, TextWriter stdout, string indent = "  ")
    {
        foreach (var child in ws.ChildWorkspaces)
        {
            string verPart = !string.IsNullOrWhiteSpace(child.Version) ? $" v{child.Version}" : string.Empty;
            string tcPart = !string.IsNullOrWhiteSpace(child.ToolchainVersion) ? $", toolchain v{child.ToolchainVersion}" : string.Empty;
            stdout.WriteLine($"{indent}├── Workspace '{child.Name}'{verPart} ({child.DirectProjects.Count} direct, {child.Projects.Count} total{tcPart})");
            if (child.ChildWorkspaces.Count > 0)
                PrintWorkspaceTree(child, stdout, indent + "│   ");
        }
    }

    /// <summary>
    /// Loads a <c>.mrws</c> workspace, computes the pruned topological build plan, compiles each tier
    /// while skipping dependents of failed projects, and prints per-workspace and overall summaries.
    /// </summary>
    /// <returns>Zero if every built project succeeds; otherwise 1.</returns>
    private static int ExecuteWorkspaceBuild(
        string workspaceFilePath,
        List<string> targetProjects,
        List<string> targetWorkspaces,
        bool buildAll,
        List<string> excludedProjects,
        string? outputDir,
        string? profileName,
        bool checkOnly,
        bool stopAtIl,
        string? colorMode,
        MiryoConfiguration config,
        IToolchainManager toolchain,
        MiryoInvocation? invocation,
        TextWriter stdout,
        TextWriter stderr)
    {
        bool useColors = ShouldUseColors(colorMode);
        bool useRelativePaths = invocation?.RelativePaths ?? true;
        var workspaceTimer = Stopwatch.StartNew();

        MiryoWorkspace workspace;
        try
        {
            workspace = MiryoBuildSystem.LoadWorkspace(workspaceFilePath, outputDir, profileName);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to load workspace '{FormatDisplayPath(workspaceFilePath, useRelativePaths)}': {ex.Message}");
            return 1;
        }

        bool hasExplicitCliVersion = invocation is not null &&
            (invocation.Properties.ContainsKey("v") || invocation.Properties.ContainsKey("version"));
        string defaultVersion = hasExplicitCliVersion
            ? invocation!.TargetVersion
            : (workspace.ToolchainVersion is not null ? MahoPaths.NormalizeVersion(workspace.ToolchainVersion) : toolchain.ActiveVersion);

        var (defaultMahoc, _, _) = ResolveCompilerToolchain(defaultVersion, config, toolchain);
        if (defaultMahoc is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: Could not locate 'mahoc' compiler executable for toolchain v{defaultVersion}.");
            stderr.WriteLine($"searched candidates: {string.Join(", ", config.GetToolCandidates("mahoc"))}");
            stderr.WriteLine("configure its path in miryo.config or install it with 'miryo tool install mahoc'.");
            return 1;
        }

        string rootTag = workspace.IsRoot ? " [root]" : string.Empty;
        string wsSummaryCount = workspace.ChildWorkspaces.Count > 0
            ? $"{workspace.ChildWorkspaces.Count} nested workspaces, {workspace.Projects.Count} projects"
            : $"{workspace.Projects.Count} projects";
        stdout.WriteLine($"Building workspace '{workspace.Name}'{rootTag} ({wsSummaryCount})");
        stdout.WriteLine($"From: {FormatDisplayPath(workspace.WorkspaceFilePath, useRelativePaths)}");
        if (workspace.ChildWorkspaces.Count > 0)
        {
            stdout.WriteLine($"Target: {FormatDisplayPath(workspace.TargetDirectory, useRelativePaths)}");
            stdout.WriteLine($"Bin: {FormatDisplayPath(workspace.BinDirectory, useRelativePaths)}");
            PrintWorkspaceTree(workspace, stdout);
        }
        stdout.WriteLine();

        // Expand -w / --workspace targets into workspace wildcard targets
        var combinedTargets = new List<string>(targetProjects);
        foreach (string wsTargetName in targetWorkspaces)
        {
            var foundWs = workspace.FindWorkspace(wsTargetName);
            if (foundWs is null)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: nested workspace '{wsTargetName}' not found in workspace '{workspace.Name}'.");
                return 1;
            }
            foreach (var p in foundWs.Projects)
                combinedTargets.Add(p.ProjectName);
        }

        // Validate explicit target projects exist
        var missingTargets = new List<string>();
        foreach (var name in combinedTargets)
        {
            if (workspace.DependencyGraph.ResolveTargets(name).Count == 0)
                missingTargets.Add(name);
        }

        if (missingTargets.Count > 0)
        {
            string available = string.Join(", ", workspace.Projects.Select(p => p.ProjectName));
            stderr.WriteLine($"{FormatError("error", useColors)}: project{(missingTargets.Count == 1 ? string.Empty : "s")} '{string.Join("', '", missingTargets)}' not found in workspace '{workspace.Name}'. Available projects: {available}");
            return 1;
        }

        // Determine targets to build
        List<string> targets;
        if (combinedTargets.Count > 0)
        {
            targets = combinedTargets;
        }
        else if (buildAll)
        {
            targets = workspace.Projects.Select(p => p.ProjectName).ToList();
        }
        else if (workspace.Configuration.Default.Length > 0)
        {
            targets = workspace.Configuration.Default.ToList();
        }
        else
        {
            targets = workspace.Projects.Select(p => p.ProjectName).ToList();
        }

        var excludedSet = new HashSet<string>(excludedProjects, StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<IReadOnlyList<MahoProject>> tiers;
        try
        {
            tiers = workspace.DependencyGraph.GetExecutionPlan(targets);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: {ex.Message}");
            return 1;
        }

        if (excludedSet.Count > 0)
        {
            tiers = tiers
                .Select(tier => (IReadOnlyList<MahoProject>)tier.Where(p => !excludedSet.Contains(p.ProjectName)).ToList())
                .Where(tier => tier.Count > 0)
                .ToList();
        }

        var plan = new List<(MahoProject Project, int TierIndex)>();
        for (int t = 0; t < tiers.Count; t++)
        {
            foreach (var proj in tiers[t])
                plan.Add((proj, t));
        }

        int totalPlanCount = plan.Count;
        int totalWorkspaceProjects = workspace.Projects.Count;
        var workspaceMemberSet = new HashSet<MahoProject>(workspace.Projects);
        int plannedMemberCount = plan.Count(x => workspaceMemberSet.Contains(x.Project));
        int skippedCount = Math.Max(0, totalWorkspaceProjects - plannedMemberCount);
        int succeededCount = 0;
        int failedCount = 0;
        int totalErrors = 0;
        int totalWarnings = 0;
        var compiledKeysByProjectFile = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var perWorkspaceStats = new Dictionary<string, (int Succeeded, int Skipped, int Failed)>(StringComparer.OrdinalIgnoreCase);
        void RecordWorkspaceStat(MahoProject proj, int succDelta, int skipDelta, int failDelta)
        {
            string wsKey = proj.OwningWorkspaceBreadcrumb ?? workspace.Name;
            perWorkspaceStats.TryGetValue(wsKey, out var cur);
            perWorkspaceStats[wsKey] = (cur.Succeeded + succDelta, cur.Skipped + skipDelta, cur.Failed + failDelta);
        }

        var failedProjects = new HashSet<MahoProject>();
        var projectDiagnostics = new List<(MahoProject Project, string Diagnostics, int Errors, int Warnings)>();
        string? currentWorkspaceScope = null;
        bool hasNestedWorkspaces = workspace.ChildWorkspaces.Count > 0;

        for (int i = 0; i < plan.Count; i++)
        {
            int step = i + 1;
            var (project, tierIdx) = plan[i];
            string wsBreadcrumb = project.OwningWorkspaceBreadcrumb ?? workspace.Name;

            if (hasNestedWorkspaces && !string.Equals(currentWorkspaceScope, wsBreadcrumb, StringComparison.OrdinalIgnoreCase))
            {
                currentWorkspaceScope = wsBreadcrumb;
                stdout.WriteLine($"== Workspace '{wsBreadcrumb}' ==");
            }

            string wsPrefix = hasNestedWorkspaces ? $"[{wsBreadcrumb}] " : string.Empty;

            var deps = workspace.DependencyGraph.GetTransitiveDependencies(project);
            var failedDep = deps.FirstOrDefault(d => failedProjects.Contains(d));
            if (failedDep != null)
            {
                stdout.WriteLine($"[{step}/{totalPlanCount}] {wsPrefix}Skipping '{project.ProjectName}' (Tier {tierIdx}) due to failure in '{failedDep.ProjectName}'");
                stdout.WriteLine();
                skippedCount++;
                RecordWorkspaceStat(project, 0, 1, 0);
                failedProjects.Add(project);
                continue;
            }

            stdout.WriteLine($"[{step}/{totalPlanCount}] {wsPrefix}Building '{project.ProjectName}' (Tier {tierIdx})...");
            StartPipelineStage(stdout, "Analyzing project configuration...");
            var configTimer = Stopwatch.StartNew();
            bool configValid = true;
            string? configError = null;

            if (!Directory.Exists(project.ProjectDirectory))
            {
                configValid = false;
                configError = $"Project directory not found: {FormatDisplayPath(project.ProjectDirectory, useRelativePaths)}";
            }
            else
            {
                foreach (var file in project.SourceFiles)
                {
                    if (!File.Exists(file))
                    {
                        configValid = false;
                        configError = $"Source file not found: {file}";
                        break;
                    }
                }
            }

            configTimer.Stop();
            CompletePipelineStage(stdout, success: configValid, configTimer.Elapsed, useColors);

            if (!configValid)
            {
                stdout.WriteLine($"Errors: {FormatFailed("1", useColors)}, Warnings: 0");
                stdout.WriteLine();
                failedCount++;
                totalErrors++;
                RecordWorkspaceStat(project, 0, 0, 1);
                failedProjects.Add(project);
                projectDiagnostics.Add((project, $"error: {configError}", 1, 0));
                continue;
            }

            string projToolchainVersion = hasExplicitCliVersion
                ? invocation!.TargetVersion
                : (project.ToolchainVersion is not null ? MahoPaths.NormalizeVersion(project.ToolchainVersion) : defaultVersion);
            var (projMahoc, projServer, projCompiler) = ResolveCompilerToolchain(projToolchainVersion, config, toolchain);

            if (projMahoc is null)
            {
                stdout.WriteLine($"Errors: {FormatFailed("1", useColors)}, Warnings: 0");
                stdout.WriteLine();
                failedCount++;
                totalErrors++;
                RecordWorkspaceStat(project, 0, 0, 1);
                failedProjects.Add(project);
                projectDiagnostics.Add((project, $"error: could not locate 'mahoc' for toolchain v{projToolchainVersion}", 1, 0));
                continue;
            }

            StartPipelineStage(stdout, "Executing core compile...");
            var compileResult = CompileProject(
                projMahoc,
                project,
                project.TargetDirectory ?? workspace.TargetDirectory,
                checkOnly,
                stopAtIl,
                useColors,
                useRelativePaths,
                projServer,
                projCompiler,
                compiledKeysByProjectFile);

            CompletePipelineStage(stdout, success: compileResult.Success, compileResult.CompileElapsed, useColors);

            string errorText = compileResult.ErrorCount > 0 ? FormatFailed(compileResult.ErrorCount.ToString(), useColors) : "0";
            string warnText = compileResult.WarningCount > 0 ? (useColors ? $"{AnsiYellow}{compileResult.WarningCount}{AnsiReset}" : compileResult.WarningCount.ToString()) : "0";
            stdout.WriteLine($"Errors: {errorText}, Warnings: {warnText}");
            stdout.WriteLine();

            totalErrors += compileResult.ErrorCount;
            totalWarnings += compileResult.WarningCount;

            if (!compileResult.Success)
            {
                failedCount++;
                RecordWorkspaceStat(project, 0, 0, 1);
                failedProjects.Add(project);
            }
            else
            {
                succeededCount++;
                RecordWorkspaceStat(project, 1, 0, 0);
                compiledKeysByProjectFile[Path.GetFullPath(project.ProjectFilePath)] =
                    compileResult.CompilationKey ?? Path.GetFullPath(project.ProjectFilePath);
            }

            if (!string.IsNullOrWhiteSpace(compileResult.Diagnostics))
            {
                projectDiagnostics.Add((project, compileResult.Diagnostics, compileResult.ErrorCount, compileResult.WarningCount));
            }
        }

        if (projectDiagnostics.Count > 0)
        {
            stdout.Flush();
            foreach (var (proj, diags, errCount, warnCount) in projectDiagnostics)
            {
                stderr.WriteLine();
                string header = errCount > 0
                    ? $"compiler errors in '{FormatDisplayPath(proj.ProjectFilePath, useRelativePaths)}':"
                    : $"compiler warnings in '{FormatDisplayPath(proj.ProjectFilePath, useRelativePaths)}':";
                stderr.WriteLine(header);
                stderr.WriteLine(diags.TrimEnd());
            }
            stderr.Flush();
        }

        bool allSuccess = failedCount == 0;
        string statusText = allSuccess ? "succeeded" : "failed";
        string statusFormatted = allSuccess ? FormatSuccess(statusText, useColors) : FormatFailed(statusText, useColors);

        stdout.WriteLine();
        if (hasNestedWorkspaces && perWorkspaceStats.Count > 0)
        {
            stdout.WriteLine("workspace summary:");
            foreach (var (wsName, stats) in perWorkspaceStats)
            {
                stdout.WriteLine($"  - {wsName}: succeeded: {stats.Succeeded}, skipped: {stats.Skipped}, failed: {stats.Failed}");
            }
            stdout.WriteLine();
        }
        stdout.WriteLine($"workspace build {statusFormatted} in {FormatElapsed(workspaceTimer.Elapsed)}");
        stdout.WriteLine();
        stdout.WriteLine($"succeeded: {succeededCount}, skipped: {skippedCount}, failed: {failedCount}");
        stdout.WriteLine($"errors: {totalErrors}, warnings: {totalWarnings}");
        stdout.Flush();

        return allSuccess ? 0 : 1;
    }

}
