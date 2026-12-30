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
using System.Threading;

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
        IToolchainManager? toolchain = null,
        MiryoVerbosity defaultVerbosity = MiryoVerbosity.Verbose)
    {
        string? targetPath = null;
        string? configPath = null;
        string? profileName = null;
        bool noProject = false;
        bool stopAtIl = false;
        bool emitMeta = false;
        bool emitIl = false;
        bool emitLl = false;
        bool trimExecutable = false;
        MiryoProfileMode profileMode = invocation?.ProfileMode ?? MiryoProfileMode.None;
        bool showTimings = profileMode != MiryoProfileMode.None;
        bool? explicitRelease = null;
        string? explicitOptimize = null;
        string? explicitBackendMode = null;
        MiryoVerbosity? explicitVerbosity = invocation?.Verbosity;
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
                case "--config" or "--verbosity" or "--project" or "--workspace" or "--exclude" or "--output" or "--optimize":
                    stderr.WriteLine($"{FormatError("error", useColors)}: option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 1;
                case string opt when opt.StartsWith("--optimize=", StringComparison.OrdinalIgnoreCase):
                    explicitOptimize = opt[(opt.IndexOf('=') + 1)..];
                    if (!MiryoOptimization.TryResolveFlag(explicitOptimize, isRelease: true, out _, out string? optErr))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: {optErr}");
                        return 1;
                    }
                    break;
                case string cfg when cfg.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    configPath = cfg[(cfg.IndexOf('=') + 1)..];
                    break;
                case string prof when prof.StartsWith("--profile=", StringComparison.OrdinalIgnoreCase):
                    profileName = prof[(prof.IndexOf('=') + 1)..];
                    break;
                case "-np" or "--no-project" or "--allow-no-project":
                    noProject = true;
                    break;
                case "--stop-at-il" or "--emit-il":
                    stopAtIl = true;
                    if (arg == "--emit-il")
                        emitIl = true;
                    break;
                case "--emit-meta":
                    emitMeta = true;
                    break;
                case "--emit-ll":
                    emitLl = true;
                    break;
                case string bm when bm.StartsWith("--backend=", StringComparison.OrdinalIgnoreCase):
                    explicitBackendMode = bm[(bm.IndexOf('=') + 1)..].Trim().ToLowerInvariant();
                    if (explicitBackendMode is not ("auto" or "plugin" or "cli"))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: invalid value '{explicitBackendMode}' for --backend= (expected auto, plugin, or cli).");
                        return 1;
                    }
                    break;
                case "--trim":
                    trimExecutable = true;
                    break;
                case "--check":
                    checkOnly = true;
                    break;
                case "--release":
                    explicitRelease = true;
                    break;
                case "--debug":
                    explicitRelease = false;
                    break;
                case string vFlag when vFlag.StartsWith("--verbosity=", StringComparison.OrdinalIgnoreCase):
                    string vRaw = vFlag[(vFlag.IndexOf('=') + 1)..];
                    if (!MiryoInvocation.TryParseVerbosity(vRaw, out var parsedEqVerb))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: invalid value '{vRaw}' for --verbosity. Expected 'none' or 'verbose'.");
                        return 1;
                    }
                    explicitVerbosity = parsedEqVerb;
                    break;
                case "--verbose":
                    explicitVerbosity = MiryoVerbosity.Verbose;
                    break;
                case "--quiet" or "-q":
                    explicitVerbosity = MiryoVerbosity.None;
                    break;
                case "--profile":
                    stderr.WriteLine($"{FormatError("error", useColors)}: profiling is now a Miryo bracketed property. Use 'miryo [--profile=concise|verbose] build ...' (or '--profile=<name>' for a .mrws build profile).");
                    return 1;
                case "-p":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the -p option requires a project name.");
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
                case "-w":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the -w option requires a workspace name.");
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
                case string e when e.StartsWith("--exclude=", StringComparison.OrdinalIgnoreCase):
                    string eVal = e[(e.IndexOf('=') + 1)..];
                    foreach (var proj in eVal.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        excludedProjects.Add(proj);
                    break;
                case "--color":
                    colorMode = "always";
                    useColors = ShouldUseColors(colorMode);
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    useColors = ShouldUseColors(colorMode);
                    break;
                case "-o":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the -o option requires a destination path.");
                        return 1;
                    }

                    outputDir = args[++i];
                    break;
                case string o when o.StartsWith("--output=", StringComparison.OrdinalIgnoreCase):
                    outputDir = o[(o.IndexOf('=') + 1)..];
                    break;
                case "-h" or "--help":
                    PrintBuildUsage(stdout);
                    return 0;
                default:
                    if (arg.StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: unknown option '{arg}' for 'miryo {(checkOnly ? "check" : "build")}'.");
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
        long configLoadStart = Stopwatch.GetTimestamp();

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
        long miryoConfigLoadTicks = showTimings ? Stopwatch.GetElapsedTime(configLoadStart).Ticks : 0;

        MiryoVerbosity effectiveVerbosity = explicitVerbosity ?? defaultVerbosity;
        bool isInteractive = ReferenceEquals(stdout, Console.Out) && !Console.IsOutputRedirected;
        using var progress = new MiryoBuildProgress(stdout, effectiveVerbosity, isInteractive);
        progress.Start();
        TextWriter buildOut = progress.IsVerbose ? stdout : TextWriter.Null;

        bool isRelease = explicitRelease ?? string.Equals(profileName, "release", StringComparison.OrdinalIgnoreCase);
        bool wantsNativeBuild = !checkOnly && !stopAtIl && !emitMeta && !emitIl;
        bool needsModuleDir = wantsNativeBuild || emitLl;
        string? effectiveEmitDir = outputDir is null ? null : Path.GetFullPath(outputDir);
        string targetRootDir = Directory.Exists(fullTargetPath) ? fullTargetPath : (Path.GetDirectoryName(fullTargetPath) ?? Directory.GetCurrentDirectory());
        string defaultObjConfigSubdir = GetBuildBinSubdir(isRelease);
        string defaultObjRoot = Path.Combine(targetRootDir, "obj");
        string defaultObjConfigDir = Path.Combine(defaultObjRoot, defaultObjConfigSubdir);
        string defaultMetaDir = Path.Combine(defaultObjConfigDir, "meta");
        string defaultIlDir = Path.Combine(defaultObjConfigDir, "il");
        string defaultLlDir = Path.Combine(defaultObjConfigDir, "llvm");
        string? tempMetaDir = null;
        bool createdMetaDir = false;
        if (needsModuleDir && !emitMeta)
        {
            // Stage temporary .eim modules under obj/ so explicit --emit-ll -o <dir> stays free of temp .eim files.
            createdMetaDir = !Directory.Exists(defaultMetaDir);
            tempMetaDir = defaultMetaDir;
            Directory.CreateDirectory(tempMetaDir);
        }

        string? emitMetaPath = emitMeta ? (effectiveEmitDir ?? defaultMetaDir) : tempMetaDir;
        string? emitIlPath = emitIl ? (effectiveEmitDir ?? defaultIlDir) : null;
        string? keepLlDir = emitLl ? (effectiveEmitDir ?? defaultLlDir) : null;
        HashSet<string>? preExistingModules = tempMetaDir is not null
            ? new HashSet<string>(Directory.EnumerateFiles(tempMetaDir, "*.eim"), StringComparer.OrdinalIgnoreCase)
            : null;

        try
        {
            if (!noProject)
            {
                long discoverStart = showTimings ? Stopwatch.GetTimestamp() : 0;
                var wsOrProj = MiryoBuildSystem.FindWorkspaceOrProject(fullTargetPath);
                long discoverTicks = showTimings ? Stopwatch.GetElapsedTime(discoverStart).Ticks : 0;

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
                        showTimings,
                        colorMode,
                        config,
                        effectiveToolchain,
                        invocation,
                        buildOut,
                        stderr,
                        miryoConfigLoadTicks,
                        discoverTicks,
                        emitMetaPath,
                        emitIlPath,
                        keepLlDir,
                        emitLlOnly: emitLl,
                        runNativeLink: wantsNativeBuild && !emitLl,
                        isRelease: isRelease,
                        explicitOptimize: explicitOptimize,
                        progress: progress,
                        trimExecutable: trimExecutable);
                }
            }

            return ExecuteSingleBuildCore(
                targetPath, fullTargetPath, configPath, profileName, noProject, checkOnly, stopAtIl,
                emitMeta, emitIl, emitLl, wantsNativeBuild, tempMetaDir,
                emitMetaPath, emitIlPath, keepLlDir,
                showTimings, outputDir, colorMode, targetProjects, targetWorkspaces, excludedProjects, buildAll,
                useColors, invocation?.RelativePaths ?? true, effectiveToolchain, config, invocation, buildOut, stderr,
                buildTimer, miryoConfigLoadTicks, isRelease, explicitOptimize, progress, trimExecutable, explicitBackendMode);
        }
        finally
        {
            progress.Clear();
            if (tempMetaDir is not null && preExistingModules is not null && Directory.Exists(tempMetaDir))
            {
                foreach (string eim in Directory.EnumerateFiles(tempMetaDir, "*.eim"))
                {
                    if (preExistingModules.Contains(eim))
                        continue;
                    try { File.Delete(eim); }
                    catch (IOException) { }
                }

                // Clean up temporary obj/<config>/meta/ if nothing was explicitly emitted into it.
                if (createdMetaDir && !emitMeta && !emitIl && !emitLl &&
                    !Directory.EnumerateFileSystemEntries(tempMetaDir).Any())
                {
                    try { Directory.Delete(tempMetaDir); }
                    catch (IOException) { }
                    if (Directory.Exists(defaultObjConfigDir) && !Directory.EnumerateFileSystemEntries(defaultObjConfigDir).Any())
                    {
                        try { Directory.Delete(defaultObjConfigDir); }
                        catch (IOException) { }
                    }
                    if (Directory.Exists(defaultObjRoot) && !Directory.EnumerateFileSystemEntries(defaultObjRoot).Any())
                    {
                        try { Directory.Delete(defaultObjRoot); }
                        catch (IOException) { }
                    }
                }
            }
        }
    }

    private static int ExecuteSingleBuildCore(
        string? targetPath,
        string fullTargetPath,
        string? configPath,
        string? profileName,
        bool noProject,
        bool checkOnly,
        bool stopAtIl,
        bool emitMeta,
        bool emitIl,
        bool emitLl,
        bool wantsNativeBuild,
        string? tempMetaDir,
        string? emitMetaPath,
        string? emitIlPath,
        string? keepLlDir,
        bool showTimings,
        string? outputDir,
        string? colorMode,
        List<string> targetProjects,
        List<string> targetWorkspaces,
        List<string> excludedProjects,
        bool buildAll,
        bool useColors,
        bool useRelativePaths,
        IToolchainManager effectiveToolchain,
        MiryoConfiguration config,
        MiryoInvocation? invocation,
        TextWriter stdout,
        TextWriter stderr,
        Stopwatch buildTimer,
        long miryoConfigLoadTicks,
        bool isRelease = false,
        string? explicitOptimize = null,
        MiryoBuildProgress? progress = null,
        bool trimExecutable = false,
        string? explicitBackendMode = null)
    {
        if (!noProject)
        {
            var wsOrProj = MiryoBuildSystem.FindWorkspaceOrProject(fullTargetPath);
            if (wsOrProj is { IsWorkspace: true })
                return 1; // unreachable; handled in caller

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
        var depProfiles = showTimings ? new List<(string Name, CompilerProfileReport Profile, MiryoProjectTimings? Miryo)>() : null;
        useColors = ShouldUseColors(colorMode);
        MahoProject? loadedSingleProject = null;

        mahocArgs.Add($"--color={(useColors ? "always" : "never")}");
        mahocArgs.Add($"--diagnostic-paths={(useRelativePaths ? "relative" : "full")}");

        if (checkOnly)
            mahocArgs.Add("--check");
        else if (emitIlPath is not null || emitIl || stopAtIl)
            mahocArgs.Add("--emit-il");

        if (emitMetaPath is not null || emitMeta)
            mahocArgs.Add("--emit-meta");

        if (showTimings)
            mahocArgs.Add("--profile");

        string? effectiveMahocOutDir = emitMetaPath ?? emitIlPath ?? outputDir;
        if (effectiveMahocOutDir is not null)
        {
            mahocArgs.Add("-o");
            mahocArgs.Add(effectiveMahocOutDir);
        }

        bool isStageTty = progress is { IsVerbose: true, IsInteractive: true };

        string actionVerb = checkOnly ? "check" : "build";
        string actionIng = checkOnly ? "Checking" : "Building";
        stdout.WriteLine($"{actionIng} '{displayProjectName}'");
        stdout.WriteLine($"From: {FormatDisplayPath(fullTargetPath, useRelativePaths)}");
        stdout.WriteLine();
        using var configStage = BeginPipelineStage(stdout, "Loading project...", "Loaded project", useColors, isStageTty);
        var configurationTimer = Stopwatch.StartNew();

        string effectiveVersion = baseVersion;
        List<MahoProject>? depProjectsToBuild = null;
        MahoProject? rootProjectForDeps = null;

        if (noProject)
        {
            if (File.Exists(fullTargetPath) || Directory.Exists(fullTargetPath))
                mahocArgs.Add(fullTargetPath);
            else
            {
                configurationTimer.Stop();
                configStage.Complete(success: false, configurationTimer.Elapsed);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("project:");
                stderr.WriteLine($"{FormatError("error", useColors)}: input path not found: {FormatDisplayPath(fullTargetPath, useRelativePaths)}");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0, info: 0");
                stdout.Flush();
                return 1;
            }
        }
        else
        {
            string projectFilePath;

            if (File.Exists(fullTargetPath) && MiryoBuildSystem.IsProjectFileExtension(Path.GetExtension(fullTargetPath)))
                projectFilePath = fullTargetPath;
            else if (Directory.Exists(fullTargetPath))
            {
                string? found = MiryoBuildSystem.FindProjectFile(fullTargetPath);

                if (found is null)
                {
                    configurationTimer.Stop();
                    configStage.Complete(success: false, configurationTimer.Elapsed);
                    stdout.Flush();
                    stderr.WriteLine();
                    stderr.WriteLine("project:");
                    stderr.WriteLine($"{FormatError("error", useColors)}: no project file ('.mrpr' or '.mhpr') found in '{FormatDisplayPath(fullTargetPath, useRelativePaths)}'. Use --no-project to compile without a project file.");
                    stderr.Flush();
                    stdout.WriteLine();
                    stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                    stdout.WriteLine();
                    stdout.WriteLine("errors: 1, warnings: 0, info: 0");
                    stdout.Flush();
                    return 1;
                }

                projectFilePath = found;
            }
            else
            {
                configurationTimer.Stop();
                configStage.Complete(success: false, configurationTimer.Elapsed);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("project:");
                stderr.WriteLine($"{FormatError("error", useColors)}: input path not found: {FormatDisplayPath(fullTargetPath, useRelativePaths)}");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0, info: 0");
                stdout.Flush();

                return 1;
            }

            MahoProject project;
            try
            {
                project = MiryoBuildSystem.LoadProject(projectFilePath);
                loadedSingleProject = project;
                rootProjectForDeps = project;
            }
            catch (Exception ex)
            {
                configurationTimer.Stop();
                configStage.Complete(success: false, configurationTimer.Elapsed);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("project:");
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to load project '{FormatDisplayPath(projectFilePath, useRelativePaths)}': {ex.Message}");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0, info: 0");
                stdout.Flush();

                return 1;
            }

            if (!hasExplicitCliVersion && !string.IsNullOrWhiteSpace(project.ToolchainVersion))
                effectiveVersion = MahoPaths.NormalizeVersion(project.ToolchainVersion);

            // Collect upstream dependencies during configuration, but compile them in their own timed stage.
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
                    configStage.Complete(success: false, configurationTimer.Elapsed);
                    stdout.Flush();
                    stderr.WriteLine();
                    stderr.WriteLine("project:");
                    stderr.WriteLine($"{FormatError("error", useColors)}: {ex.Message}");
                    stderr.Flush();
                    stdout.WriteLine();
                    stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                    stdout.WriteLine();
                    stdout.WriteLine("errors: 1, warnings: 0, info: 0");
                    stdout.Flush();
                    return 1;
                }

                string canonicalRootPath = Path.GetFullPath(project.ProjectFilePath);
                depProjectsToBuild = [];
                foreach (var tier in graph.Tiers)
                {
                    foreach (var depProj in tier)
                    {
                        string canonicalDepPath = Path.GetFullPath(depProj.ProjectFilePath);
                        if (!string.Equals(canonicalDepPath, canonicalRootPath, StringComparison.Ordinal))
                            depProjectsToBuild.Add(depProj);
                    }
                }
            }
        }

        var (mahocPath, serverPath, compilerPackagePath) = ResolveCompilerToolchain(effectiveVersion, config, effectiveToolchain);

        if (mahocPath is null)
        {
            configurationTimer.Stop();
            configStage.Complete(success: false, configurationTimer.Elapsed);
            stderr.WriteLine($"{FormatError("error", useColors)}: Could not locate 'mahoc' compiler executable for toolchain v{effectiveVersion}.");
            stderr.WriteLine($"searched candidates: {string.Join(", ", config.GetToolCandidates("mahoc"))}");
            stderr.WriteLine("configure its path in miryo.config or install it with 'miryo sdk install'.");
            return 1;
        }

        if (serverPath is not null)
            mahocArgs.Add($"--server-path={serverPath}");

        if (compilerPackagePath is not null)
            mahocArgs.Add($"--compiler-package={compilerPackagePath}");

        configurationTimer.Stop();
        configStage.Complete(success: true, configurationTimer.Elapsed);

        if (rootProjectForDeps is not null)
        {
            var compiledKeysByProjectFile = new Dictionary<string, string>(StringComparer.Ordinal);
            var knownProjectsByFile = new Dictionary<string, MahoProject>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(rootProjectForDeps.ProjectFilePath))
                knownProjectsByFile[Path.GetFullPath(rootProjectForDeps.ProjectFilePath)] = rootProjectForDeps;

            if (depProjectsToBuild is { Count: > 0 })
            {
                string depsActive = $"Resolving dependencies ({depProjectsToBuild.Count})...";
                string depsCompleted = $"Resolved dependencies ({depProjectsToBuild.Count})";
                PipelineStageScope? depsStage = null;
                if (showTimings)
                    stdout.WriteLine(depsActive);
                else
                    depsStage = BeginPipelineStage(stdout, depsActive, depsCompleted, useColors, isStageTty);

                try
                {
                    foreach (var depProj in depProjectsToBuild)
                    {
                        string canonicalDepPath = Path.GetFullPath(depProj.ProjectFilePath);
                        using var perDepStage = showTimings
                            ? BeginPipelineStage(stdout, $"  {depProj.ProjectName}...", $"  {depProj.ProjectName}", useColors, isStageTty)
                            : null;

                        string depVersion = hasExplicitCliVersion
                            ? invocation!.TargetVersion
                            : (depProj.ToolchainVersion is not null ? MahoPaths.NormalizeVersion(depProj.ToolchainVersion) : baseVersion);
                        var (depMahoc, depServer, depPackage) = ResolveCompilerToolchain(depVersion, config, effectiveToolchain);
                        if (depMahoc is null)
                        {
                            perDepStage?.Complete(success: false);
                            depsStage?.Complete(success: false);
                            stdout.Flush();
                            stderr.WriteLine($"{FormatError("error", useColors)}: could not locate 'mahoc' compiler executable for dependency '{depProj.ProjectName}' (toolchain v{depVersion}).");
                            stderr.Flush();
                            return 1;
                        }

                        string depConfigSubdir = GetBuildBinSubdir(isRelease);
                        string depOutDir = outputDir ?? Path.Combine(depProj.ObjDirectory ?? Path.Combine(depProj.ProjectDirectory, "obj"), depConfigSubdir, "meta");
                        var depResult = CompileProject(
                            depMahoc,
                            depProj,
                            depOutDir,
                            checkOnly,
                            stopAtIl,
                            showTimings,
                            useColors,
                            useRelativePaths,
                            depServer,
                            depPackage,
                            compiledKeysByProjectFile,
                            knownProjectsByFile,
                            emitMetaPath,
                            emitIlPath);

                        if (showTimings && depResult.Profile is not null)
                            depProfiles!.Add((depProj.ProjectName, depResult.Profile, depResult.MiryoTimings));

                        if (!depResult.Success)
                        {
                            perDepStage?.Complete(success: false);
                            depsStage?.Complete(success: false);
                            stdout.Flush();
                            if (!string.IsNullOrWhiteSpace(depResult.Diagnostics))
                            {
                                stderr.WriteLine();
                                stderr.WriteLine($"compiler errors in dependency '{FormatDisplayPath(depProj.ProjectFilePath, useRelativePaths)}':");
                                stderr.WriteLine(depResult.Diagnostics.TrimEnd());
                                stderr.Flush();
                            }
                            stdout.WriteLine();
                            stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                            stdout.WriteLine();
                            stdout.WriteLine($"errors: {depResult.ErrorCount}, warnings: {depResult.WarningCount}, info: {depResult.InfoCount}");
                            stdout.Flush();
                            return 1;
                        }

                        perDepStage?.Complete(success: true);
                        compiledKeysByProjectFile[canonicalDepPath] = depResult.CompilationKey ?? canonicalDepPath;
                        knownProjectsByFile[canonicalDepPath] = depProj;
                    }

                    depsStage?.Complete(success: true);
                }
                finally
                {
                    depsStage?.Dispose();
                }
            }

            AppendProjectCompilerArgs(mahocArgs, rootProjectForDeps, compiledKeysByProjectFile, knownProjectsByFile);

            mahocArgs.Add("--source-paths-stdin");
            explicitSourcePaths = [.. rootProjectForDeps.SourceFiles];
        }

        // Select backend plugin when configured (auto/plugin) for single binary builds without --emit-ll.
        string? pluginObjPath = null;
        string effBackendMode = explicitBackendMode ?? config.ResolveBackendMode();
        bool wantsPluginBackend = wantsNativeBuild && !emitLl &&
                                  loadedSingleProject is { OutputType: MahoOutputType.Bin } &&
                                  effBackendMode is "auto" or "plugin";
        string? configuredPluginPath = wantsPluginBackend ? config.ResolveBackendPluginPath() : null;
        if (wantsPluginBackend && !string.IsNullOrWhiteSpace(configuredPluginPath) && File.Exists(configuredPluginPath))
        {
            string projDirForObj = loadedSingleProject!.ProjectDirectory;
            string objDir = Path.Combine(loadedSingleProject.ObjDirectory ?? Path.Combine(projDirForObj, "obj"), GetBuildBinSubdir(isRelease), "obj");
            Directory.CreateDirectory(objDir);
            string baseObjName = !string.IsNullOrWhiteSpace(loadedSingleProject.Configuration.ArtifactName)
                ? loadedSingleProject.Configuration.ArtifactName!
                : MiryoNativeLinker.ToKebabCase(loadedSingleProject.ProjectName);
            pluginObjPath = Path.Combine(objDir, baseObjName + (OperatingSystem.IsWindows() ? ".obj" : ".o"));
            string? rawOptForPlugin = explicitOptimize ?? loadedSingleProject.Configuration.Optimization;
            MiryoOptimization.TryResolveFlag(rawOptForPlugin, isRelease, out string pluginOptFlag, out _);
            mahocArgs.Add(pluginOptFlag);
            mahocArgs.Add("--backend=plugin");
            mahocArgs.Add($"--backend-plugin={configuredPluginPath}");
            mahocArgs.Add($"--emit-obj={pluginObjPath}");
            if (trimExecutable)
                mahocArgs.Add("--backend-internalize");
            foreach (var (bk, bv) in config.GetBackendOptions())
                mahocArgs.Add($"--backend-arg={bk}={bv}");
        }
        else if (effBackendMode == "plugin")
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: --backend=plugin requested, but backend plugin not found ('{configuredPluginPath ?? "(unset)"}').");
            return 1;
        }

        using var compileStage = BeginPipelineStage(stdout, "Compiling project...", "Compiled project", useColors, isStageTty);
        var compileTimer = Stopwatch.StartNew();

        try
        {
            var stepTimer = Stopwatch.StartNew();
            var psi = MiryoConfiguration.CreateProcessStartInfo(mahocPath, mahocArgs);
            psi.RedirectStandardInput = explicitSourcePaths is not null;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;

            string resultPipeName = $"miryo-result-{Guid.NewGuid():N}";
            psi.ArgumentList.Add($"--result-pipe={resultPipeName}");
            long argBuildTicks = stepTimer.Elapsed.Ticks;

            stepTimer.Restart();
            using var resultPipe = new NamedPipeServerStream(resultPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            using var process = Process.Start(psi);

            if (process is null)
            {
                compileTimer.Stop();
                compileStage.Complete(success: false, compileTimer.Elapsed);
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("compiler:");
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to launch 'mahoc' process.");
                stderr.Flush();
                stdout.WriteLine();
                stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                stdout.WriteLine();
                stdout.WriteLine("errors: 1, warnings: 0, info: 0");
                stdout.Flush();
                return 1;
            }

            if (explicitSourcePaths is not null)
            {
                foreach (string sourcePath in explicitSourcePaths)
                    process.StandardInput.WriteLine(sourcePath);

                process.StandardInput.Close();
            }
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
                throw new InvalidDataException($"{FormatError("error", useColors)}: mahoc exited before writing its result pipe (exit code {process.ExitCode}). {compilerDiagnostics}".TrimEnd());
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

            TimeSpan compileElapsed = TimeSpan.FromTicks(elapsedTicks);
            compileStage.Complete(success: !hasErrors, compileElapsed);

            if (showTimings && (depProfiles is { Count: > 0 } || profileReport is not null))
            {
                bool verboseProfile = (invocation?.ProfileMode ?? MiryoProfileMode.Concise) == MiryoProfileMode.Verbose;
                if (verboseProfile && depProfiles is { Count: > 0 })
                {
                    foreach (var (depName, depProfile, depMiryo) in depProfiles)
                    {
                        stdout.WriteLine($"  dependency '{depName}':");
                        WriteProfileReport(stdout, depName, depProfile, depMiryo, verbose: true);
                    }
                }
                if (profileReport is not null)
                {
                    var miryoTimings = new MiryoProjectTimings(
                        ConfigTicks: configurationTimer.Elapsed.Ticks,
                        ToolchainTicks: 0,
                        ArgBuildTicks: argBuildTicks,
                        SpawnTicks: spawnTicks,
                        WaitForPipeTicks: waitForPipeTicks,
                        PipeReadTicks: pipeReadTicks,
                        ExitWaitTicks: exitWaitTicks,
                        ParseResultTicks: parseResultTicks,
                        WallTicks: miryoConfigLoadTicks + configurationTimer.Elapsed.Ticks + compileTimer.Elapsed.Ticks);
                    WriteProfileReport(stdout, displayProjectName, profileReport, miryoTimings, miryoConfigLoadTicks, verbose: verboseProfile);
                }
            }

            if (!string.IsNullOrEmpty(compilerOutput))
            {
                stdout.Write(compilerOutput);
                stdout.Flush();
            }

            if (!string.IsNullOrWhiteSpace(diagnostics))
            {
                progress?.Clear();
                stdout.Flush();
                stderr.WriteLine();
                stderr.WriteLine("compiler:");
                stderr.WriteLine(diagnostics.TrimEnd());
                stderr.Flush();
            }

            if (laterStagesNotImplemented)
                stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} due to later stages not being implemented");

            bool buildSuccessful = process.ExitCode == 0 && !laterStagesNotImplemented;

            if (buildSuccessful && pluginObjPath is not null && File.Exists(pluginObjPath) && loadedSingleProject is { OutputType: MahoOutputType.Bin })
            {
                string projName = loadedSingleProject.ProjectName;
                string projDir = loadedSingleProject.ProjectDirectory;
                string baseBinDir = loadedSingleProject.BinDirectory ?? Path.Combine(projDir, "bin");
                string configSubdir = GetBuildBinSubdir(isRelease);
                string finalOutDir = outputDir is not null ? Path.GetFullPath(outputDir) : Path.Combine(baseBinDir, configSubdir);
                string? rawOpt = explicitOptimize ?? loadedSingleProject.Configuration.Optimization;
                MiryoOptimization.TryResolveFlag(rawOpt, isRelease, out string optFlag, out _);

                using var linkStage = BeginPipelineStage(stdout, "Linking object...", "Linked object", useColors, isStageTty);
                var linkResult = MiryoNativeLinker.LinkObjectExecutable(
                    pluginObjPath,
                    finalOutDir,
                    projName,
                    loadedSingleProject.Configuration.ArtifactName,
                    projDir,
                    loadedSingleProject.Configuration.Link,
                    keepObjectFile: false,
                    onComplete: (ok, elapsed, _) => linkStage.Complete(ok, elapsed),
                    optimizationFlag: optFlag,
                    trim: trimExecutable);
                if (!string.IsNullOrWhiteSpace(linkResult.Diagnostics))
                {
                    progress?.Clear();
                    stdout.Flush();
                    stderr.WriteLine(linkResult.Diagnostics);
                    stderr.Flush();
                }
                if (!linkResult.Success)
                {
                    buildSuccessful = false;
                    errorCount++;
                }
            }
            else if (buildSuccessful && (emitLl || (wantsNativeBuild && loadedSingleProject is { OutputType: MahoOutputType.Bin })) && emitMetaPath is not null)
            {
                string projName = loadedSingleProject?.ProjectName ?? displayProjectName;
                string? rootModule = MiryoNativeLinker.FindBundlePath(emitMetaPath, projName);
                if (rootModule is not null)
                {
                    string fallbackProjDir = Directory.Exists(fullTargetPath)
                        ? fullTargetPath
                        : (Path.GetDirectoryName(fullTargetPath) ?? Directory.GetCurrentDirectory());
                    string projDir = loadedSingleProject?.ProjectDirectory ?? fallbackProjDir;
                    string baseBinDir = loadedSingleProject?.BinDirectory ?? Path.Combine(projDir, "bin");
                    string baseObjDir = loadedSingleProject?.ObjDirectory ?? Path.Combine(projDir, "obj");
                    string configSubdir = GetBuildBinSubdir(isRelease);
                    string finalOutDir = outputDir is not null
                        ? Path.GetFullPath(outputDir)
                        : Path.Combine(baseBinDir, configSubdir);
                    string? cacheDir = outputDir is null ? Path.Combine(baseObjDir, configSubdir, ".cache") : null;
                    string workDir = keepLlDir is not null ? Path.GetFullPath(keepLlDir) : Path.GetFullPath(emitMetaPath);
                    bool keepLl = keepLlDir is not null;
                    string? rawOpt = explicitOptimize ?? loadedSingleProject?.Configuration.Optimization;
                    if (!MiryoOptimization.TryResolveFlag(rawOpt, isRelease, out string optFlag, out string? optErr))
                    {
                        progress?.Clear();
                        stdout.Flush();
                        stderr.WriteLine($"{FormatError("error", useColors)}: {optErr}");
                        stderr.Flush();
                        buildSuccessful = false;
                        errorCount++;
                        optFlag = isRelease ? "-O2" : "-O0";
                    }
                    bool linkCacheHit = !emitLl && !keepLl && MiryoNativeLinker.IsLinkCacheValid(
                        rootModule, emitMetaPath, finalOutDir, projName, loadedSingleProject?.Configuration.ArtifactName,
                        projDir, loadedSingleProject?.Configuration.Link, config, cacheDir, configSubdir, optFlag, loadedSingleProject?.Defines,
                        toolchainVersion: effectiveVersion, trim: trimExecutable);

                    var depModulePaths = new List<string>();
                    if (Directory.Exists(emitMetaPath))
                    {
                        foreach (string eim in Directory.EnumerateFiles(emitMetaPath, "*.eim"))
                        {
                            if (!string.Equals(Path.GetFullPath(eim), Path.GetFullPath(rootModule), StringComparison.OrdinalIgnoreCase))
                                depModulePaths.Add(eim);
                        }
                    }

                    using var lowerStage = BeginPipelineStage(
                        stdout,
                        emitLl ? "Emitting LLVM IR..." : "Lowering...",
                        emitLl ? "Emitted LLVM IR" : "Lowered",
                        useColors,
                        isStageTty);
                    var lowerTimer = Stopwatch.StartNew();
                    var lowerResult = MiryoNativeLinker.LowerBundle(
                        rootModule,
                        emitMetaPath,
                        depModulePaths,
                        workDir,
                        projName,
                        loadedSingleProject?.Configuration.ArtifactName,
                        config,
                        emitRt: true,
                        keepLlFiles: keepLl,
                        cacheDir: cacheDir,
                        cacheConfigTag: configSubdir,
                        forceRun: !emitLl && !linkCacheHit,
                        defines: loadedSingleProject?.Defines,
                        toolchainVersion: effectiveVersion,
                        trim: trimExecutable);
                    lowerTimer.Stop();
                    lowerStage.Complete(lowerResult.Success, lowerTimer.Elapsed);

                    if (!string.IsNullOrWhiteSpace(lowerResult.Diagnostics))
                    {
                        progress?.Clear();
                        stdout.Flush();
                        stderr.WriteLine(lowerResult.Diagnostics);
                        stderr.Flush();
                    }

                    if (!lowerResult.Success)
                    {
                        buildSuccessful = false;
                        errorCount++;
                    }
                    else if (!emitLl)
                    {
                        using var linkStage = BeginPipelineStage(stdout, "Linking modules...", "Linked modules", useColors, isStageTty);
                        var linkResult = MiryoNativeLinker.LinkExecutable(
                            lowerResult.ModuleLlPath,
                            lowerResult.RtLlPath,
                            rootModule,
                            emitMetaPath,
                            finalOutDir,
                            projName,
                            loadedSingleProject?.Configuration.ArtifactName,
                            projDir,
                            loadedSingleProject?.Configuration.Link,
                            config,
                            keepLl,
                            cacheDir: cacheDir,
                            cacheConfigTag: configSubdir,
                            onComplete: (ok, elapsed, _) => linkStage.Complete(ok, elapsed),
                            optimizationFlag: optFlag,
                            defines: loadedSingleProject?.Defines,
                            toolchainVersion: effectiveVersion,
                            trim: trimExecutable);
                        if (!string.IsNullOrWhiteSpace(linkResult.Diagnostics))
                        {
                            progress?.Clear();
                            stdout.Flush();
                            stderr.WriteLine(linkResult.Diagnostics);
                            stderr.Flush();
                        }
                        if (!linkResult.Success)
                        {
                            buildSuccessful = false;
                            errorCount++;
                        }
                    }
                }
            }

            stdout.WriteLine();
            stdout.WriteLine($"{actionVerb} {FormatStatus(buildSuccessful, useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
            stdout.WriteLine();
            stdout.WriteLine($"errors: {errorCount}, warnings: {warningCount}, info: {infoCount}");
            stdout.Flush();

            return buildSuccessful ? 0 : 1;
        }
        catch (Exception ex)
        {
            compileTimer.Stop();
            compileStage.Complete(success: false, compileTimer.Elapsed);
            stdout.Flush();
            stderr.WriteLine();
            stderr.WriteLine("compiler:");
            stderr.WriteLine($"{FormatError("error", useColors)}: failed launching compiler: {ex.Message}");
            stderr.Flush();
            stdout.WriteLine();
            stdout.WriteLine($"{actionVerb} {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
            stdout.WriteLine();
            stdout.WriteLine("errors: 1, warnings: 0, info: 0");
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
        bool showTimings,
        string? colorMode,
        MiryoConfiguration config,
        IToolchainManager toolchain,
        MiryoInvocation? invocation,
        TextWriter stdout,
        TextWriter stderr,
        long miryoConfigLoadTicks = 0,
        long workspaceDiscoveryTicks = 0,
        string? emitMetaPath = null,
        string? emitIlPath = null,
        string? keepLlDir = null,
        bool emitLlOnly = false,
        bool runNativeLink = false,
        bool isRelease = false,
        string? explicitOptimize = null,
        MiryoBuildProgress? progress = null,
        bool trimExecutable = false,
        string? explicitBackendMode = null)
    {
        bool useColors = ShouldUseColors(colorMode);
        bool useRelativePaths = invocation?.RelativePaths ?? true;
        var workspaceTimer = Stopwatch.StartNew();

        long loadWsStart = showTimings ? Stopwatch.GetTimestamp() : 0;
        MiryoWorkspace workspace;
        try
        {
            workspace = MiryoBuildSystem.LoadWorkspace(workspaceFilePath, profileName);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to load workspace '{FormatDisplayPath(workspaceFilePath, useRelativePaths)}': {ex.Message}");
            return 1;
        }
        long loadWorkspaceTicks = showTimings ? Stopwatch.GetElapsedTime(loadWsStart).Ticks : 0;

        bool hasExplicitCliVersion = invocation is not null &&
            (invocation.Properties.ContainsKey("v") || invocation.Properties.ContainsKey("version"));
        string defaultVersion = hasExplicitCliVersion
            ? invocation!.TargetVersion
            : (workspace.ToolchainVersion is not null ? MahoPaths.NormalizeVersion(workspace.ToolchainVersion) : toolchain.ActiveVersion);

        long defaultTcStart = showTimings ? Stopwatch.GetTimestamp() : 0;
        var (defaultMahoc, _, _) = ResolveCompilerToolchain(defaultVersion, config, toolchain);
        long defaultToolchainTicks = showTimings ? Stopwatch.GetElapsedTime(defaultTcStart).Ticks : 0;
        if (defaultMahoc is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: Could not locate 'mahoc' compiler executable for toolchain v{defaultVersion}.");
            stderr.WriteLine($"searched candidates: {string.Join(", ", config.GetToolCandidates("mahoc"))}");
            stderr.WriteLine("configure its path in miryo.config or install it with 'miryo sdk install'.");
            return 1;
        }

        string rootTag = workspace.IsRoot ? " [root]" : string.Empty;
        string wsSummaryCount = workspace.ChildWorkspaces.Count > 0
            ? $"{workspace.ChildWorkspaces.Count} nested workspaces, {workspace.Projects.Count} projects"
            : $"{workspace.Projects.Count} projects";
        string wsActionVerb = checkOnly ? "check" : "build";
        string wsActionIng = checkOnly ? "Checking" : "Building";
        stdout.WriteLine($"{wsActionIng} workspace '{workspace.Name}'{rootTag} ({wsSummaryCount})");
        stdout.WriteLine($"From: {FormatDisplayPath(workspace.WorkspaceFilePath, useRelativePaths)}");
        if (workspace.ChildWorkspaces.Count > 0)
        {
            stdout.WriteLine($"Bin: {FormatDisplayPath(workspace.BinDirectory, useRelativePaths)}");
            PrintWorkspaceTree(workspace, stdout);
        }
        stdout.WriteLine();

        long planningStart = showTimings ? Stopwatch.GetTimestamp() : 0;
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
            tiers = [.. tiers
                .Select(tier => (IReadOnlyList<MahoProject>)tier.Where(p => !excludedSet.Contains(p.ProjectName)).ToList())
                .Where(tier => tier.Count > 0)];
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
        int totalInfos = 0;
        var compiledKeysByProjectFile = new Dictionary<string, string>(StringComparer.Ordinal);
        var knownProjectsByFile = new Dictionary<string, MahoProject>(StringComparer.Ordinal);
        foreach (var wp in workspace.Projects)
        {
            if (!string.IsNullOrWhiteSpace(wp.ProjectFilePath))
                knownProjectsByFile[Path.GetFullPath(wp.ProjectFilePath)] = wp;
        }

        var perWorkspaceStats = new Dictionary<string, (int Succeeded, int Skipped, int Failed)>(StringComparer.OrdinalIgnoreCase);
        void RecordWorkspaceStat(MahoProject proj, int succDelta, int skipDelta, int failDelta)
        {
            string wsKey = proj.OwningWorkspaceBreadcrumb ?? workspace.Name;
            perWorkspaceStats.TryGetValue(wsKey, out var cur);
            perWorkspaceStats[wsKey] = (cur.Succeeded + succDelta, cur.Skipped + skipDelta, cur.Failed + failDelta);
        }

        var failedProjects = new HashSet<MahoProject>();
        var projectDiagnostics = new List<(MahoProject Project, string Diagnostics, int Errors, int Warnings, int Infos)>();
        var loweredBins = new Dictionary<MahoProject, (string RootBundle, string? ModuleLlPath, string? RtLlPath, string FinalOutDir, string? CacheDir, string ConfigSubdir, string ToolchainVersion)>();
        var tempLlFiles = new List<string>();
        var collectedProfiles = showTimings ? new List<(CompilerProfileReport Profile, MiryoProjectTimings? Miryo)>() : null;
        long planningTicks = showTimings ? Stopwatch.GetElapsedTime(planningStart).Ticks : 0;
        long printTimingsTicks = 0;
        string? currentWorkspaceScope = null;
        bool hasNestedWorkspaces = workspace.ChildWorkspaces.Count > 0;
        bool allSuccess = false;
        var batchSessions = new Dictionary<BatchSessionKey, MahocBatchSession?>();
        var batchSessionLock = new Lock();

        MahocBatchSession? GetOrStartBatchSession(BatchSessionKey key)
        {
            lock (batchSessionLock)
            {
                if (!batchSessions.TryGetValue(key, out var session))
                {
                    session = MahocBatchSession.TryStart(key.MahocPath);
                    batchSessions[key] = session;
                }
                return session;
            }
        }

        try
        {
            // DAG ready-queue scheduler: start each project as soon as all of its direct
            // dependencies complete rather than waiting for an entire tier barrier.
            if (totalPlanCount > 0)
            {
                var planIndexByProject = new Dictionary<MahoProject, int>(totalPlanCount);
                for (int i = 0; i < totalPlanCount; i++)
                    planIndexByProject[plan[i].Project] = i;

                var allDeps = new IReadOnlySet<MahoProject>[totalPlanCount];
                var remainingDeps = new int[totalPlanCount];
                var dependents = new List<int>[totalPlanCount];
                var outputs = new StringWriter[totalPlanCount];
                var outcomes = new (bool Success, bool LowerFailed, int ErrorCount, int WarningCount, int InfoCount, string CombinedDiag, string? CompilationKey,
                    bool StoreBin, string? RootModule, string? ModuleLlPath, string? RtLlPath, string FinalOutDir, string? CacheDir, string ConfigSubdir, string ProjRuntimeVer,
                    bool KeepLl, CompilerProfileReport? Profile, MiryoProjectTimings? MergedMiryo)[totalPlanCount];
                var completed = new bool[totalPlanCount];
                var skippedFlags = new MahoProject?[totalPlanCount];

                for (int i = 0; i < totalPlanCount; i++)
                    dependents[i] = [];

                for (int i = 0; i < totalPlanCount; i++)
                {
                    var proj = plan[i].Project;
                    allDeps[i] = workspace.DependencyGraph.GetTransitiveDependencies(proj);
                    outputs[i] = new StringWriter();
                    foreach (var dep in workspace.DependencyGraph.GetDirectDependencies(proj))
                    {
                        if (planIndexByProject.TryGetValue(dep, out int depIdx))
                        {
                            remainingDeps[i]++;
                            dependents[depIdx].Add(i);
                        }
                    }
                }

                var completedQueue = new System.Collections.Concurrent.BlockingCollection<int>();
                int pending = 0;
                int nextPrintIdx = 0;

                void FlushCompletedOutput()
                {
                    while (nextPrintIdx < totalPlanCount && completed[nextPrintIdx])
                    {
                        int idx = nextPrintIdx++;
                        int step = idx + 1;
                        var (project, tierIdx) = plan[idx];
                        string wsBreadcrumb = project.OwningWorkspaceBreadcrumb ?? workspace.Name;

                        if (hasNestedWorkspaces && !string.Equals(currentWorkspaceScope, wsBreadcrumb, StringComparison.OrdinalIgnoreCase))
                        {
                            currentWorkspaceScope = wsBreadcrumb;
                            stdout.WriteLine($"== Workspace '{wsBreadcrumb}' ==");
                        }

                        string wsPrefix = hasNestedWorkspaces ? $"[{wsBreadcrumb}] " : string.Empty;

                        if (skippedFlags[idx] is { } failedDep)
                        {
                            stdout.WriteLine($"[{step}/{totalPlanCount}] {wsPrefix}Skipping '{project.ProjectName}' (Tier {tierIdx}) due to failure in '{failedDep.ProjectName}'");
                            stdout.WriteLine();
                        }
                        else
                        {
                            stdout.WriteLine($"[{step}/{totalPlanCount}] {wsPrefix}{wsActionIng} '{project.ProjectName}' (Tier {tierIdx})...");
                            stdout.Write(outputs[idx].ToString());
                        }
                    }
                }

                void ScheduleIndex(int idx)
                {
                    var proj = plan[idx].Project;
                    var failedDep = allDeps[idx].FirstOrDefault(d => failedProjects.Contains(d));
                    if (failedDep is not null)
                    {
                        skippedFlags[idx] = failedDep;
                        skippedCount++;
                        RecordWorkspaceStat(proj, 0, 1, 0);
                        failedProjects.Add(proj);
                        completed[idx] = true;
                        FlushCompletedOutput();
                        foreach (int nextIdx in dependents[idx])
                        {
                            if (--remainingDeps[nextIdx] == 0)
                                ScheduleIndex(nextIdx);
                        }
                        return;
                    }

                    var keysSnapshot = new Dictionary<string, string>(compiledKeysByProjectFile, StringComparer.Ordinal);
                    pending++;
                    var projDeps = allDeps[idx];
                    var projOut = outputs[idx];
                    System.Threading.Tasks.Task.Run(() =>
                    {
                        try
                        {
                            outcomes[idx] = BuildWorkspaceProjectItem(proj, projDeps, projOut, isStageTty: false, keysSnapshot);
                        }
                        finally
                        {
                            completedQueue.Add(idx);
                        }
                    });
                }

                for (int i = 0; i < totalPlanCount; i++)
                {
                    if (remainingDeps[i] == 0)
                        ScheduleIndex(i);
                }

                while (pending > 0)
                {
                    int doneIdx = completedQueue.Take();
                    pending--;
                    var doneProj = plan[doneIdx].Project;
                    ApplyWorkspaceProjectOutcome(doneProj, outcomes[doneIdx], outputs[doneIdx]);
                    completed[doneIdx] = true;
                    FlushCompletedOutput();

                    foreach (int nextIdx in dependents[doneIdx])
                    {
                        if (--remainingDeps[nextIdx] == 0)
                            ScheduleIndex(nextIdx);
                    }
                }

                FlushCompletedOutput();
            }

            (bool Success, bool LowerFailed, int ErrorCount, int WarningCount, int InfoCount, string CombinedDiag, string? CompilationKey,
                bool StoreBin, string? RootModule, string? ModuleLlPath, string? RtLlPath, string FinalOutDir, string? CacheDir, string ConfigSubdir, string ProjRuntimeVer,
                bool KeepLl, CompilerProfileReport? Profile, MiryoProjectTimings? MergedMiryo)
                BuildWorkspaceProjectItem(
                    MahoProject project,
                    IReadOnlySet<MahoProject> deps,
                    TextWriter projOut,
                    bool isStageTty,
                    Dictionary<string, string> keysSnapshot)
            {
                using var configStage = BeginPipelineStage(projOut, "Loading project...", "Loaded project", useColors, isStageTty);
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
                configStage.Complete(success: configValid, configTimer.Elapsed);

                if (!configValid)
                    return (false, false, 1, 0, 0, $"error: {configError}", null, false, null, null, null, string.Empty, null, string.Empty, string.Empty, false, null, null);

                string projToolchainVersion = hasExplicitCliVersion
                    ? invocation!.TargetVersion
                    : (project.ToolchainVersion is not null ? MahoPaths.NormalizeVersion(project.ToolchainVersion) : defaultVersion);
                long projTcStart = showTimings ? Stopwatch.GetTimestamp() : 0;
                var (projMahoc, projServer, projCompiler) = ResolveCompilerToolchain(projToolchainVersion, config, toolchain);
                long projToolchainTicks = showTimings ? Stopwatch.GetElapsedTime(projTcStart).Ticks : 0;

                if (projMahoc is null)
                    return (false, false, 1, 0, 0, $"error: could not locate 'mahoc' for toolchain v{projToolchainVersion}", null, false, null, null, null, string.Empty, null, string.Empty, string.Empty, false, null, null);

                string projRuntimeVer = hasExplicitCliVersion
                    ? invocation!.TargetVersion
                    : (project.ToolchainVersion is not null ? MahoPaths.NormalizeVersion(project.ToolchainVersion) : defaultVersion);
                string configSubdir = GetBuildBinSubdir(isRelease);
                string baseObjDir = project.ObjDirectory ?? workspace.ObjDirectory;

                using var compileStage = BeginPipelineStage(projOut, "Compiling project...", "Compiled project", useColors, isStageTty);
                string resolvedOutDir = outputDir ?? Path.Combine(baseObjDir, configSubdir, "meta");
                var batchKey = BatchSessionKey.Create(
                    projMahoc,
                    projServer,
                    projCompiler,
                    projToolchainVersion,
                    project,
                    checkOnly,
                    stopAtIl,
                    showTimings,
                    useColors,
                    useRelativePaths);
                var batchSession = totalPlanCount > 1 ? GetOrStartBatchSession(batchKey) : null;
                ProjectCompilationResult compileResult;
                if (batchSession is not null)
                {
                    try
                    {
                        compileResult = CompileProjectInBatch(
                            batchSession,
                            project,
                            resolvedOutDir,
                            checkOnly,
                            stopAtIl,
                            showTimings,
                            useColors,
                            useRelativePaths,
                            projServer,
                            projCompiler,
                            keysSnapshot,
                            knownProjectsByFile,
                            emitMetaPath,
                            emitIlPath);
                    }
                    catch
                    {
                        // If a batch session dies mid-run, fall back cleanly to a standalone invocation.
                        compileResult = CompileProject(
                            projMahoc,
                            project,
                            resolvedOutDir,
                            checkOnly,
                            stopAtIl,
                            showTimings,
                            useColors,
                            useRelativePaths,
                            projServer,
                            projCompiler,
                            keysSnapshot,
                            knownProjectsByFile,
                            emitMetaPath,
                            emitIlPath);
                    }
                }
                else
                {
                    compileResult = CompileProject(
                        projMahoc,
                        project,
                        resolvedOutDir,
                        checkOnly,
                        stopAtIl,
                        showTimings,
                        useColors,
                        useRelativePaths,
                        projServer,
                        projCompiler,
                        keysSnapshot,
                        knownProjectsByFile,
                        emitMetaPath,
                        emitIlPath);
                }

                compileStage.Complete(success: compileResult.Success, compileResult.CompileElapsed);

                bool lowerFailed = false;
                bool storeBin = false;
                string? rootModuleOut = null;
                string? moduleLlOut = null;
                string? rtLlOut = null;
                string finalOutDirOut = string.Empty;
                string? cacheDirOut = null;
                bool keepLlOut = keepLlDir is not null;
                int lowerErrorCount = 0;
                string? lowerDiag = null;
                if (compileResult.Success && (emitLlOnly || runNativeLink) && emitMetaPath is not null)
                {
                    string? rootModule = MiryoNativeLinker.FindBundlePath(emitMetaPath, project.ProjectName);
                    if (rootModule is not null)
                    {
                        var depModulePaths = new List<string>();
                        foreach (var dep in deps)
                        {
                            string? depMod = MiryoNativeLinker.FindBundlePath(emitMetaPath, dep.ProjectName);
                            if (depMod is not null)
                                depModulePaths.Add(depMod);
                        }

                        bool isBin = project.OutputType == MahoOutputType.Bin;
                        bool keepLl = keepLlDir is not null;
                        string baseBinDir = project.BinDirectory ?? workspace.BinDirectory;
                        string finalOutDir = outputDir is not null
                            ? Path.GetFullPath(outputDir)
                            : Path.Combine(baseBinDir, configSubdir);
                        string? cacheDir = outputDir is null ? Path.Combine(baseObjDir, configSubdir, ".cache") : null;
                        string workDir = keepLl ? Path.GetFullPath(keepLlDir!) : Path.GetFullPath(emitMetaPath);

                        string? rawOpt = explicitOptimize ?? project.Configuration.Optimization;
                        if (!MiryoOptimization.TryResolveFlag(rawOpt, isRelease, out string optFlag, out string? optErr))
                        {
                            lowerFailed = true;
                            lowerErrorCount = 1;
                            lowerDiag = $"{FormatError("error", useColors)}: {optErr}";
                            optFlag = isRelease ? "-O2" : "-O0";
                        }
                        bool forceRun = false;
                        if (isBin && !emitLlOnly && !keepLl)
                        {
                            forceRun = !MiryoNativeLinker.IsLinkCacheValid(
                                rootModule, emitMetaPath, finalOutDir, project.ProjectName, project.Configuration.ArtifactName,
                                project.ProjectDirectory, project.Configuration.Link, config, cacheDir, configSubdir, optFlag, project.Defines,
                                toolchainVersion: projRuntimeVer, trim: trimExecutable);
                        }

                        using var lowerStage = BeginPipelineStage(
                            projOut,
                            emitLlOnly ? "Emitting LLVM IR..." : "Lowering...",
                            emitLlOnly ? "Emitted LLVM IR" : "Lowered",
                            useColors,
                            isStageTty);
                        var lowerTimer = Stopwatch.StartNew();
                        var lowerResult = MiryoNativeLinker.LowerBundle(
                            rootModule,
                            emitMetaPath,
                            depModulePaths,
                            workDir,
                            project.ProjectName,
                            project.Configuration.ArtifactName,
                            config,
                            emitRt: isBin,
                            keepLlFiles: keepLl,
                            cacheDir: cacheDir,
                            cacheConfigTag: configSubdir,
                            forceRun: forceRun,
                            defines: project.Defines,
                            toolchainVersion: projRuntimeVer,
                            trim: trimExecutable);
                        lowerTimer.Stop();
                        lowerStage.Complete(lowerResult.Success, lowerTimer.Elapsed);

                        if (!lowerResult.Success)
                        {
                            lowerFailed = true;
                            lowerErrorCount = 1;
                            lowerDiag = lowerResult.Diagnostics;
                        }
                        else if (isBin && runNativeLink)
                        {
                            storeBin = true;
                            rootModuleOut = rootModule;
                            moduleLlOut = lowerResult.ModuleLlPath;
                            rtLlOut = lowerResult.RtLlPath;
                            finalOutDirOut = finalOutDir;
                            cacheDirOut = cacheDir;
                            keepLlOut = keepLl;
                        }
                        else if (!keepLl)
                        {
                            if (!string.IsNullOrEmpty(lowerResult.ModuleLlPath))
                                MiryoNativeLinker.TryDeleteTempFile(lowerResult.ModuleLlPath);
                            if (!string.IsNullOrEmpty(lowerResult.RtLlPath))
                                MiryoNativeLinker.TryDeleteTempFile(lowerResult.RtLlPath);
                        }

                        if (lowerResult.Success && !string.IsNullOrWhiteSpace(lowerResult.Diagnostics))
                            lowerDiag = lowerResult.Diagnostics;
                    }
                }

                MiryoProjectTimings? mergedMiryo = null;
                if (showTimings && compileResult.Profile is not null && compileResult.MiryoTimings is not null)
                {
                    mergedMiryo = compileResult.MiryoTimings with
                    {
                        ConfigTicks = configTimer.Elapsed.Ticks,
                        ToolchainTicks = projToolchainTicks,
                        WallTicks = configTimer.Elapsed.Ticks + projToolchainTicks + compileResult.MiryoTimings.WallTicks
                    };
                }

                int projErrors = compileResult.ErrorCount + lowerErrorCount;
                string combinedDiag = string.IsNullOrWhiteSpace(compileResult.Diagnostics)
                    ? (lowerDiag ?? string.Empty)
                    : (string.IsNullOrWhiteSpace(lowerDiag)
                        ? compileResult.Diagnostics
                        : compileResult.Diagnostics.TrimEnd() + Environment.NewLine + lowerDiag);

                return (
                    compileResult.Success,
                    lowerFailed,
                    projErrors,
                    compileResult.WarningCount,
                    compileResult.InfoCount,
                    combinedDiag,
                    compileResult.CompilationKey,
                    storeBin,
                    rootModuleOut,
                    moduleLlOut,
                    rtLlOut,
                    finalOutDirOut,
                    cacheDirOut,
                    configSubdir,
                    projRuntimeVer,
                    keepLlOut,
                    showTimings ? compileResult.Profile : null,
                    mergedMiryo);
            }

            void ApplyWorkspaceProjectOutcome(
                MahoProject project,
                (bool Success, bool LowerFailed, int ErrorCount, int WarningCount, int InfoCount, string CombinedDiag, string? CompilationKey,
                    bool StoreBin, string? RootModule, string? ModuleLlPath, string? RtLlPath, string FinalOutDir, string? CacheDir, string ConfigSubdir, string ProjRuntimeVer,
                    bool KeepLl, CompilerProfileReport? Profile, MiryoProjectTimings? MergedMiryo) outcome,
                TextWriter targetOut)
            {
                if (outcome.StoreBin && outcome.RootModule is not null)
                {
                    loweredBins[project] = (outcome.RootModule, outcome.ModuleLlPath, outcome.RtLlPath, outcome.FinalOutDir, outcome.CacheDir, outcome.ConfigSubdir, outcome.ProjRuntimeVer);
                    if (!outcome.KeepLl)
                    {
                        if (!string.IsNullOrEmpty(outcome.ModuleLlPath))
                            tempLlFiles.Add(outcome.ModuleLlPath);
                        if (!string.IsNullOrEmpty(outcome.RtLlPath))
                            tempLlFiles.Add(outcome.RtLlPath);
                    }
                }

                if (showTimings && outcome.Profile is not null)
                {
                    collectedProfiles!.Add((outcome.Profile, outcome.MergedMiryo));
                    if ((invocation?.ProfileMode ?? MiryoProfileMode.Concise) == MiryoProfileMode.Verbose)
                    {
                        long printStart = Stopwatch.GetTimestamp();
                        WriteProfileReport(targetOut, project.ProjectName, outcome.Profile, outcome.MergedMiryo, verbose: true);
                        printTimingsTicks += Stopwatch.GetElapsedTime(printStart).Ticks;
                    }
                }

                string errorText = outcome.ErrorCount > 0 ? FormatFailed(outcome.ErrorCount.ToString(), useColors) : "0";
                string warnText = outcome.WarningCount > 0 ? (useColors ? $"{AnsiYellow}{outcome.WarningCount}{AnsiReset}" : outcome.WarningCount.ToString()) : "0";
                string infoText = outcome.InfoCount > 0 ? (useColors ? $"{AnsiCyan}{outcome.InfoCount}{AnsiReset}" : outcome.InfoCount.ToString()) : "0";
                targetOut.WriteLine($"Errors: {errorText}, Warnings: {warnText}, Info: {infoText}");
                targetOut.WriteLine();

                totalErrors += outcome.ErrorCount;
                totalWarnings += outcome.WarningCount;
                totalInfos += outcome.InfoCount;

                if (!outcome.Success || outcome.LowerFailed)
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
                        outcome.CompilationKey ?? Path.GetFullPath(project.ProjectFilePath);
                }

                if (!string.IsNullOrWhiteSpace(outcome.CombinedDiag))
                {
                    projectDiagnostics.Add((project, outcome.CombinedDiag, outcome.ErrorCount, outcome.WarningCount, outcome.InfoCount));
                }
            }

            if (projectDiagnostics.Count > 0)
            {
                progress?.Clear();
                stdout.Flush();
                foreach (var (proj, diags, errCount, warnCount, _) in projectDiagnostics)
                {
                    stderr.WriteLine();
                    string displayPath = FormatDisplayPath(proj.ProjectFilePath, useRelativePaths);
                    string header = errCount > 0
                        ? $"compiler errors in '{displayPath}':"
                        : warnCount > 0
                            ? $"compiler warnings in '{displayPath}':"
                            : $"compiler info in '{displayPath}':";
                    stderr.WriteLine(header);
                    stderr.WriteLine(diags.TrimEnd());
                }
                stderr.Flush();
            }

            allSuccess = failedCount == 0;

            if (allSuccess && runNativeLink && emitMetaPath is not null)
            {
                bool isLinkStageTty = progress is { IsVerbose: true, IsInteractive: true };
                int binCount = loweredBins.Count;
                foreach (var (project, _) in plan)
                {
                    if (!loweredBins.TryGetValue(project, out var entry))
                        continue;

                    string? rawOpt = explicitOptimize ?? project.Configuration.Optimization;
                    MiryoOptimization.TryResolveFlag(rawOpt, isRelease, out string optFlag, out _);
                    string linkActive = binCount > 1 ? $"Linking modules ({project.ProjectName})..." : "Linking modules...";
                    string linkCompleted = binCount > 1 ? $"Linked modules ({project.ProjectName})" : "Linked modules";
                    using var linkStage = BeginPipelineStage(stdout, linkActive, linkCompleted, useColors, isLinkStageTty);
                    var linkResult = MiryoNativeLinker.LinkExecutable(
                        entry.ModuleLlPath,
                        entry.RtLlPath,
                        entry.RootBundle,
                        emitMetaPath,
                        entry.FinalOutDir,
                        project.ProjectName,
                        project.Configuration.ArtifactName,
                        project.ProjectDirectory,
                        project.Configuration.Link,
                        config,
                        keepLlFiles: keepLlDir is not null,
                        cacheDir: entry.CacheDir,
                        cacheConfigTag: entry.ConfigSubdir,
                        onComplete: (ok, elapsed, _) => linkStage.Complete(ok, elapsed),
                        optimizationFlag: optFlag,
                        defines: project.Defines,
                        toolchainVersion: entry.ToolchainVersion,
                        trim: trimExecutable);
                    if (!string.IsNullOrWhiteSpace(linkResult.Diagnostics))
                    {
                        progress?.Clear();
                        stdout.Flush();
                        stderr.WriteLine(linkResult.Diagnostics);
                        stderr.Flush();
                    }
                    if (!linkResult.Success)
                    {
                        allSuccess = false;
                        failedCount++;
                        totalErrors++;
                    }
                }
            }
        }
        finally
        {
            foreach (var session in batchSessions.Values)
                session?.Dispose();
            foreach (string tmpLl in tempLlFiles)
                MiryoNativeLinker.TryDeleteTempFile(tmpLl);
        }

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
        if (collectedProfiles is { Count: > 0 })
        {
            WriteWorkspaceProfileSummary(
                stdout,
                collectedProfiles,
                miryoConfigLoadTicks,
                workspaceDiscoveryTicks,
                loadWorkspaceTicks,
                defaultToolchainTicks,
                planningTicks,
                printTimingsTicks,
                workspaceTimer.Elapsed.Ticks);
        }
        stdout.WriteLine($"workspace {wsActionVerb} {statusFormatted} in {FormatElapsed(workspaceTimer.Elapsed)}");
        stdout.WriteLine();
        stdout.WriteLine($"succeeded: {succeededCount}, skipped: {skippedCount}, failed: {failedCount}");
        stdout.WriteLine($"errors: {totalErrors}, warnings: {totalWarnings}, info: {totalInfos}");
        stdout.Flush();

        return allSuccess ? 0 : 1;
    }

    private static void WriteProfileReport(
        TextWriter writer,
        string projectName,
        CompilerProfileReport profile,
        MiryoProjectTimings? miryo = null,
        long miryoConfigLoadTicks = 0,
        bool verbose = true)
    {
        writer.WriteLine($"  timings{(profile.CacheHit ? " (cache hit)" : string.Empty)}:");

        var sections = new List<(string? Title, List<(string Label, string Value, string? Note)> Rows)>();

        if (miryo is not null)
        {
            long mahocNonIpcTicks = Math.Max(0, miryo.WaitForPipeTicks - (profile.IpcConnectTicks + profile.IpcRoundTripTicks));
            var miryoRows = new List<(string, string, string?)>();
            if (miryoConfigLoadTicks > 0)
                miryoRows.Add(("miryo config load", FormatElapsed(TimeSpan.FromTicks(miryoConfigLoadTicks)), null));
            miryoRows.Add(("config validation", FormatElapsed(TimeSpan.FromTicks(miryo.ConfigTicks)), null));
            if (miryo.ToolchainTicks > 0)
                miryoRows.Add(("toolchain lookup", FormatElapsed(TimeSpan.FromTicks(miryo.ToolchainTicks)), null));
            miryoRows.Add(("args + psi build", FormatElapsed(TimeSpan.FromTicks(miryo.ArgBuildTicks)), null));
            miryoRows.Add(("mahoc spawn + stdin", FormatElapsed(TimeSpan.FromTicks(miryo.SpawnTicks)), null));
            miryoRows.Add(("mahoc wait", FormatElapsed(TimeSpan.FromTicks(miryo.WaitForPipeTicks)), $"non-ipc: {FormatElapsed(TimeSpan.FromTicks(mahocNonIpcTicks))}"));
            miryoRows.Add(("result pipe read", FormatElapsed(TimeSpan.FromTicks(miryo.PipeReadTicks)), null));
            miryoRows.Add(("exit + io drain", FormatElapsed(TimeSpan.FromTicks(miryo.ExitWaitTicks)), null));
            miryoRows.Add(("result json parse", FormatElapsed(TimeSpan.FromTicks(miryo.ParseResultTicks)), null));
            miryoRows.Add(("project total", FormatElapsed(TimeSpan.FromTicks(miryo.WallTicks)), null));
            sections.Add(("miryo", miryoRows));
        }

        var compilerRows = new List<(string, string, string?)>();
        if (!profile.CacheHit)
        {
            compilerRows.Add(("io (sum)", FormatElapsed(TimeSpan.FromTicks(profile.FileIOTicks)), null));
            compilerRows.Add(("lex (sum)", FormatElapsed(TimeSpan.FromTicks(profile.LexingTicks)), null));
            compilerRows.Add(("parse (sum)", FormatElapsed(TimeSpan.FromTicks(profile.ParsingTicks)), null));
            compilerRows.Add(("syntax (wall)", FormatElapsed(TimeSpan.FromTicks(profile.SyntaxTicks)), null));
            compilerRows.Add(("semantic", FormatElapsed(TimeSpan.FromTicks(profile.SemanticTicks)), null));
        }
        if (profile.LoweringTicks > 0 || profile.CodeGenTicks > 0)
        {
            compilerRows.Add(("lowering", FormatElapsed(TimeSpan.FromTicks(profile.LoweringTicks)), null));
            compilerRows.Add(("codegen", FormatElapsed(TimeSpan.FromTicks(profile.CodeGenTicks)), null));
        }
        compilerRows.Add(("server total", FormatElapsed(TimeSpan.FromTicks(profile.ServerTotalTicks)), $"refs: {FormatElapsed(TimeSpan.FromTicks(profile.RefResolutionTicks))}"));
        if (profile.AllocatedBytes > 0 || profile.Gen0Collections > 0 || profile.Gen1Collections > 0 || profile.Gen2Collections > 0)
            compilerRows.Add(("managed alloc", FormatBytes(profile.AllocatedBytes), $"GC gen0: {profile.Gen0Collections}, gen1: {profile.Gen1Collections}, gen2: {profile.Gen2Collections}"));
        compilerRows.Add(("ipc round-trip", FormatElapsed(TimeSpan.FromTicks(profile.IpcRoundTripTicks)), $"connect: {FormatElapsed(TimeSpan.FromTicks(profile.IpcConnectTicks))}, pipe: {FormatElapsed(TimeSpan.FromTicks(profile.ResultPipeTicks))}"));
        sections.Add(("compiler", compilerRows));

        if (verbose && profile.Stages.Length > 0)
        {
            if (!profile.CacheHit)
            {
                AddStageSection(sections, "macro / passes", profile.Stages, "macro", "semantic");
                AddStageSection(sections, "decl checks", profile.Stages, "decl");
                AddStageSection(sections, "ownership", profile.Stages, "ownership");
            }
            AddStageSection(sections, "lowering", profile.Stages, "lowering");
            AddStageSection(sections, "codegen", profile.Stages, "codegen");
        }

        WriteAlignedSections(writer, "    ", sections);
    }

    private static void AddStageSection(
        List<(string? Title, List<(string Label, string Value, string? Note)> Rows)> sections,
        string title,
        CompilerStageTiming[] stages,
        params string[] categories)
    {
        var matched = stages
            .Where(s => s.ElapsedTicks > 0 && categories.Contains(s.Category, StringComparer.Ordinal))
            .OrderByDescending(s => s.ElapsedTicks)
            .Select(s => (s.Name, FormatElapsed(TimeSpan.FromTicks(s.ElapsedTicks)), s.AllocatedBytes > 0 ? $"alloc: {FormatBytes(s.AllocatedBytes)}" : null))
            .ToList();
        if (matched.Count > 0)
            sections.Add((title, matched));
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    private static void WriteAlignedSections(
        TextWriter writer,
        string baseIndent,
        List<(string? Title, List<(string Label, string Value, string? Note)> Rows)> sections)
    {
        int labelWidth = 0;
        foreach (var (_, rows) in sections)
        {
            foreach (var (label, _, _) in rows)
                labelWidth = Math.Max(labelWidth, label.Length);
        }

        foreach (var (title, rows) in sections)
        {
            if (title is not null)
                writer.WriteLine($"{baseIndent}[{title}]");
            string rowIndent = title is not null ? baseIndent + "  " : baseIndent;
            foreach (var (label, value, note) in rows)
            {
                string suffix = note is not null ? $"  ({note})" : string.Empty;
                writer.WriteLine($"{rowIndent}{label.PadRight(labelWidth)} : {value,10}{suffix}");
            }
        }
    }

    private static void WriteWorkspaceProfileSummary(
        TextWriter writer,
        IReadOnlyList<(CompilerProfileReport Profile, MiryoProjectTimings? Miryo)> entries,
        long miryoConfigLoadTicks,
        long workspaceDiscoveryTicks,
        long loadWorkspaceTicks,
        long defaultToolchainTicks,
        long planningTicks,
        long printTimingsTicks,
        long workspaceWallTicks)
    {
        long io = 0, lex = 0, parse = 0, syntax = 0, semantic = 0, lowering = 0, codegen = 0;
        long serverTotal = 0, refs = 0, connect = 0, roundTrip = 0, pipe = 0;
        long totalAlloc = 0;
        int totalGen0 = 0, totalGen1 = 0, totalGen2 = 0;
        long projConfig = 0, projTc = 0, argBuild = 0, spawn = 0, waitForPipe = 0, pipeRead = 0, exitWait = 0, parseResult = 0, projWall = 0;
        int cacheHits = 0;
        var stageTotals = new Dictionary<(string Name, string Category), (long Ticks, long Alloc)>();

        foreach (var (p, m) in entries)
        {
            if (p.CacheHit)
                cacheHits++;
            io += p.FileIOTicks;
            lex += p.LexingTicks;
            parse += p.ParsingTicks;
            syntax += p.SyntaxTicks;
            semantic += p.SemanticTicks;
            lowering += p.LoweringTicks;
            codegen += p.CodeGenTicks;
            serverTotal += p.ServerTotalTicks;
            refs += p.RefResolutionTicks;
            totalAlloc += p.AllocatedBytes;
            totalGen0 += p.Gen0Collections;
            totalGen1 += p.Gen1Collections;
            totalGen2 += p.Gen2Collections;
            connect += p.IpcConnectTicks;
            roundTrip += p.IpcRoundTripTicks;
            pipe += p.ResultPipeTicks;

            if (m is not null)
            {
                projConfig += m.ConfigTicks;
                projTc += m.ToolchainTicks;
                argBuild += m.ArgBuildTicks;
                spawn += m.SpawnTicks;
                waitForPipe += m.WaitForPipeTicks;
                pipeRead += m.PipeReadTicks;
                exitWait += m.ExitWaitTicks;
                parseResult += m.ParseResultTicks;
                projWall += m.WallTicks;
            }

            if (!p.CacheHit)
            {
                foreach (var s in p.Stages)
                {
                    var key = (s.Name, s.Category);
                    var prev = stageTotals.GetValueOrDefault(key);
                    stageTotals[key] = (prev.Ticks + s.ElapsedTicks, prev.Alloc + s.AllocatedBytes);
                }
            }
        }

        long mahocNonIpc = Math.Max(0, waitForPipe - (connect + roundTrip));
        long accounted = loadWorkspaceTicks + defaultToolchainTicks + planningTicks + projWall + printTimingsTicks;
        long otherTicks = Math.Max(0, workspaceWallTicks - accounted);

        var sections = new List<(string? Title, List<(string Label, string Value, string? Note)> Rows)>();

        var miryoRows = new List<(string, string, string?)>();
        if (miryoConfigLoadTicks > 0)
            miryoRows.Add(("miryo config load (pre-ws)", FormatElapsed(TimeSpan.FromTicks(miryoConfigLoadTicks)), "before workspace timer"));
        if (workspaceDiscoveryTicks > 0)
            miryoRows.Add(("workspace discovery (pre-ws)", FormatElapsed(TimeSpan.FromTicks(workspaceDiscoveryTicks)), "before workspace timer"));
        miryoRows.Add(("workspace load (.mrws/.mrpr)", FormatElapsed(TimeSpan.FromTicks(loadWorkspaceTicks)), null));
        miryoRows.Add(("default toolchain lookup", FormatElapsed(TimeSpan.FromTicks(defaultToolchainTicks)), null));
        miryoRows.Add(("dependency planning", FormatElapsed(TimeSpan.FromTicks(planningTicks)), null));
        miryoRows.Add(("per-project config checks (sum)", FormatElapsed(TimeSpan.FromTicks(projConfig)), null));
        miryoRows.Add(("per-project toolchain lookup (sum)", FormatElapsed(TimeSpan.FromTicks(projTc)), null));
        miryoRows.Add(("args + psi build (sum)", FormatElapsed(TimeSpan.FromTicks(argBuild)), null));
        miryoRows.Add(("mahoc spawn + stdin (sum)", FormatElapsed(TimeSpan.FromTicks(spawn)), null));
        miryoRows.Add(("mahoc wait (non-ipc, sum)", FormatElapsed(TimeSpan.FromTicks(mahocNonIpc)), "mahoc startup/driver/pipe write"));
        miryoRows.Add(("daemon ipc (connect + rt, sum)", FormatElapsed(TimeSpan.FromTicks(connect + roundTrip)), $"connect: {FormatElapsed(TimeSpan.FromTicks(connect))}, rt: {FormatElapsed(TimeSpan.FromTicks(roundTrip))}"));
        miryoRows.Add(("result pipe read (sum)", FormatElapsed(TimeSpan.FromTicks(pipeRead)), null));
        miryoRows.Add(("mahoc exit + io drain (sum)", FormatElapsed(TimeSpan.FromTicks(exitWait)), null));
        miryoRows.Add(("result json parse (sum)", FormatElapsed(TimeSpan.FromTicks(parseResult)), null));
        if (printTimingsTicks > 0)
            miryoRows.Add(("timings output formatting", FormatElapsed(TimeSpan.FromTicks(printTimingsTicks)), null));
        miryoRows.Add(("other (console/ui/loop)", FormatElapsed(TimeSpan.FromTicks(otherTicks)), null));
        miryoRows.Add(("workspace total (wall)", FormatElapsed(TimeSpan.FromTicks(workspaceWallTicks)), null));
        sections.Add(("miryo + subprocess breakdown", miryoRows));

        var compilerRows = new List<(string, string, string?)>
        {
            ("io (sum)", FormatElapsed(TimeSpan.FromTicks(io)), null),
            ("lex (sum)", FormatElapsed(TimeSpan.FromTicks(lex)), null),
            ("parse (sum)", FormatElapsed(TimeSpan.FromTicks(parse)), null),
            ("syntax (sum)", FormatElapsed(TimeSpan.FromTicks(syntax)), null),
            ("semantic (sum)", FormatElapsed(TimeSpan.FromTicks(semantic)), null)
        };
        if (lowering > 0 || codegen > 0)
        {
            compilerRows.Add(("lowering (sum)", FormatElapsed(TimeSpan.FromTicks(lowering)), null));
            compilerRows.Add(("codegen (sum)", FormatElapsed(TimeSpan.FromTicks(codegen)), null));
        }
        compilerRows.Add(("server total (sum)", FormatElapsed(TimeSpan.FromTicks(serverTotal)), $"refs: {FormatElapsed(TimeSpan.FromTicks(refs))}"));
        if (totalAlloc > 0 || totalGen0 > 0 || totalGen1 > 0 || totalGen2 > 0)
            compilerRows.Add(("managed alloc (sum)", FormatBytes(totalAlloc), $"GC gen0: {totalGen0}, gen1: {totalGen1}, gen2: {totalGen2}"));
        sections.Add(("compiler total (inside daemon)", compilerRows));

        if (stageTotals.Count > 0)
        {
            var top = stageTotals
                .OrderByDescending(kv => kv.Value.Ticks)
                .Take(10)
                .Select(kv => (kv.Key.Name, FormatElapsed(TimeSpan.FromTicks(kv.Value.Ticks)), kv.Value.Alloc > 0 ? $"alloc: {FormatBytes(kv.Value.Alloc)}" : null))
                .ToList();
            sections.Add(("top compiler stages (sum)", top));
        }

        writer.WriteLine($"profile summary ({entries.Count} projects, {cacheHits} cache hits):");
        WriteAlignedSections(writer, "  ", sections);
        writer.WriteLine();
    }

}
