using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Miryo.Build;
using Miryo.Toolchain;

namespace Miryo;

/// <summary>
/// CLI driver for Miryo, the Maho project system and build driver.
/// </summary>
public static partial class MiryoCommandLine
{
    public static string VersionString
    {
        get
        {
            var informational = typeof(MiryoCommandLine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

            if (!string.IsNullOrWhiteSpace(informational))
            {
                int plusIndex = informational.IndexOf('+');
                return plusIndex >= 0 ? informational[..plusIndex] : informational;
            }

            var ver = typeof(MiryoCommandLine).Assembly.GetName().Version ?? new Version(1, 0, 0);
            return ver.ToString(3);
        }
    }

    public static string ToolchainVersion => MahoPaths.NormalizeVersion(VersionString);

    /// <summary> Executes the Miryo CLI using standard console streams after configuring UTF-8 output. </summary>
    /// <param name="args">Command-line arguments passed to Miryo.</param>
    /// <returns>The process exit code.</returns>
    public static int Run(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
        }
        return Run(args, Console.Out, Console.Error);
    }

    /// <summary> Parses CLI arguments and dispatches the requested Miryo command. </summary>
    /// <param name="args">Command-line arguments passed to Miryo.</param>
    /// <param name="stdout">Writer for standard output.</param>
    /// <param name="stderr">Writer for standard error diagnostics.</param>
    /// <returns>The process exit code.</returns>
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr) =>
        RunInternal(args, stdout, stderr, stdin: null, httpOverride: null, homeDirOverride: null, currentExeOverride: null);

    internal static int RunInternal(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        TextReader? stdin,
        System.Net.Http.HttpMessageInvoker? httpOverride,
        string? homeDirOverride,
        string? currentExeOverride,
        IToolchainRepository? repository = null)
    {
        if (args.Length == 0)
        {
            PrintUsage(stdout);
            return 0;
        }

        string? explicitConfigPath = ExtractOptionValue(args, "--config");
        MiryoConfiguration? preloadedConfig = null;
        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            try { preloadedConfig = MiryoConfiguration.Load(explicitConfigPath); } catch { }
        }
        else
        {
            try { preloadedConfig = MiryoConfiguration.Load(null); } catch { }
        }

        var toolchain = new LocalToolchainManager(config: preloadedConfig);
        var invocation = MiryoInvocation.Parse(args, defaultVersion: toolchain.ActiveVersion);

        if (!string.IsNullOrWhiteSpace(invocation.OptionError))
        {
            bool errColors = ShouldUseColors(invocation.ColorMode);
            stderr.WriteLine($"{FormatError("error", errColors)}: {invocation.OptionError}");
            return 1;
        }

        bool isInteractive = stdin is not null ||
            (!Console.IsInputRedirected && !Console.IsOutputRedirected && ReferenceEquals(stdout, Console.Out));
        string miryoDir = !string.IsNullOrWhiteSpace(currentExeOverride)
            ? Path.GetDirectoryName(Path.GetFullPath(currentExeOverride))!
            : MiryoBootstrap.GetMiryoInstallDirectory();

        if (ShouldPromptForInit(invocation, preloadedConfig, explicitConfigPath, miryoDir, isInteractive))
        {
            bool useColors = ShouldUseColors(invocation.ColorMode);
            TextReader inputReader = stdin ?? Console.In;
            stdout.WriteLine($"Miryo is not initialized yet (no miryo.config found in '{miryoDir}').");
            bool proceed = PromptYesNo(inputReader, stdout, "Do you want to proceed with initialization?", defaultYes: true);
            stdout.WriteLine();
            if (!proceed)
            {
                stdout.WriteLine("Initialization skipped. Run 'miryo init' when you are ready.");
                return 0;
            }

            var initResult = RunInitCore(
                configUrl: null,
                explicitConfigPath: explicitConfigPath,
                explicitDestDir: null,
                modifyPath: null,
                assumeYes: false,
                force: false,
                useColors: useColors,
                isInteractive: true,
                inputReader: inputReader,
                stdout: stdout,
                stderr: stderr,
                repository: repository,
                httpOverride: httpOverride,
                homeDirOverride: homeDirOverride,
                currentExeOverride: currentExeOverride,
                allowRelocation: true,
                channelOverride: ExtractOptionValue(args, "--channel"));

            if (initResult.ExitCode != 0)
                return initResult.ExitCode;

            stdout.WriteLine();
            if (!string.IsNullOrWhiteSpace(initResult.ConfigPath) && File.Exists(initResult.ConfigPath))
            {
                preloadedConfig = MiryoConfiguration.Load(initResult.ConfigPath);
                toolchain = new LocalToolchainManager(config: preloadedConfig);
                if (string.IsNullOrWhiteSpace(explicitConfigPath))
                {
                    invocation = new MiryoInvocation(
                        invocation.Command,
                        invocation.Properties,
                        [.. invocation.Arguments, $"--config={initResult.ConfigPath}"],
                        invocation.TargetVersion,
                        invocation.ColorMode,
                        invocation.RelativePaths,
                        invocation.OptionError,
                        invocation.Verbosity,
                        invocation.ProfileMode);
                }
            }
        }

        switch (invocation.Command)
        {
            case "-h" or "--help" or "help":
                PrintUsage(stdout);
                return 0;

            case "-v" or "--version" or "version":
                stdout.WriteLine(VersionString);
                return 0;

            case "init":
                return ExecuteInit(invocation, stdout, stderr, repository, stdin, httpOverride, homeDirOverride, currentExeOverride);

            case "compile":
                return ExecuteCompile(invocation, toolchain, stdout, stderr);

            case "build":
                return ExecuteBuild(invocation.Arguments, stdout, stderr, checkOnly: false, invocation: invocation, toolchain: toolchain);

            case "check":
                return ExecuteBuild(invocation.Arguments, stdout, stderr, checkOnly: true, invocation: invocation, toolchain: toolchain);

            case "run":
                return ExecuteRun(invocation.Arguments, stdout, stderr, invocation: invocation, toolchain: toolchain);

            case "test":
                return ExecuteTest(invocation, toolchain, stdout, stderr);

            case "ls":
                return ExecuteLs(invocation, toolchain, stdout, stderr);

            case "sdk":
                return ExecuteSdk(invocation, toolchain, stdout, stderr);

            case "config":
                return ExecuteConfig(invocation, stdout, stderr);

            case "update":
                return ExecuteUpdate(invocation, toolchain, stdout, stderr);

            case "uninstall":
                return ExecuteUninstall(invocation, toolchain, stdout, stderr);

            case "new":
                return ExecuteNew(invocation.Arguments, stdout, stderr, invocation);

            case "workspace":
                return ExecuteWorkspace(invocation.Arguments, stdout, stderr, invocation);

            case "clean":
                return ExecuteClean(invocation.Arguments, stdout, stderr, invocation);

            case "resolve-context":
                return ExecuteResolveContext(invocation.Arguments, invocation.TargetVersion, stdout);

            case "cleanup-moved":
                return ExecuteCleanupMoved(invocation.Arguments);

            default:
                bool useColors = ShouldUseColors(invocation.ColorMode);

                if (invocation.Command.StartsWith('-'))
                    stderr.WriteLine($"{FormatError("error", useColors)}: unknown option '{invocation.Command}'.");
                else
                    stderr.WriteLine($"{FormatError("error", useColors)}: unknown command '{invocation.Command}'. Expected a command keyword.");

                stderr.WriteLine();
                PrintUsage(stderr);

                return 1;
        }
    }

    private static bool ShouldPromptForInit(
        MiryoInvocation invocation,
        MiryoConfiguration? preloadedConfig,
        string? explicitConfigPath,
        string miryoDir,
        bool isInteractive)
    {
        if (!isInteractive)
            return false;

        if (invocation.Command is "-h" or "--help" or "help" or "-v" or "--version" or "version" or "init" or "uninstall" or "cleanup-moved" or "resolve-context")
            return false;

        if (invocation.Arguments.Any(a => a is "-h" or "--help"))
            return false;

        if (string.Equals(invocation.Command, "ls", StringComparison.Ordinal) &&
            invocation.Arguments.Contains("--stdio", StringComparer.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
            return false;

        if (preloadedConfig?.IsLoadedFromDisk == true)
            return false;

        return !MiryoBootstrap.IsMiryoInitialized(miryoDir, explicitConfigPath);
    }

    /// <summary> Extracts the value of a named CLI option from <paramref name="args"/> in <c>--opt=val</c> form. </summary>
    private static string? ExtractOptionValue(string[] args, string optionName)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(optionName.Length + 1)..];
        }
        return null;
    }

    /// <summary> Executes the <c>miryo new</c> command to scaffold a new binary, library, or workspace. </summary>
    private static int ExecuteNew(string[] args, TextWriter stdout, TextWriter stderr, MiryoInvocation? invocation = null)
    {
        string? sub = null;
        string? itemName = null;
        bool isRoot = false;
        bool addGitignore = false;
        bool withSrc = false;
        string? explicitPath = null;
        string? templatePack = null;
        string? configPath = null;
        string? colorMode = invocation?.ColorMode;
        bool useColors = ShouldUseColors(colorMode);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            switch (arg)
            {
                case "--root":
                    isRoot = true;
                    break;
                case "--add-gitignore":
                    addGitignore = true;
                    break;
                case "--with-src":
                    withSrc = true;
                    break;
                case "-p":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the -p option requires a directory path.");
                        return 1;
                    }
                    explicitPath = args[++i];
                    break;
                case "--path" or "--template" or "--config":
                    stderr.WriteLine($"{FormatError("error", useColors)}: option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 1;
                case string pe when pe.StartsWith("--path=", StringComparison.OrdinalIgnoreCase):
                    explicitPath = pe[(pe.IndexOf('=') + 1)..];
                    break;
                case string te when te.StartsWith("--template=", StringComparison.OrdinalIgnoreCase):
                    templatePack = te[(te.IndexOf('=') + 1)..];
                    break;
                case string ce when ce.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    configPath = ce[(ce.IndexOf('=') + 1)..];
                    break;
                case "--color":
                    colorMode = "always";
                    useColors = ShouldUseColors(colorMode);
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    useColors = ShouldUseColors(colorMode);
                    break;
                case "-h" or "--help":
                    PrintNewUsage(stdout);
                    return 0;
                default:
                    if (arg.StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: unknown option '{arg}' for 'miryo new'.");
                        return 1;
                    }
                    if (sub is null)
                    {
                        string lower = arg.ToLowerInvariant();
                        if (lower is "bin" or "executable" or "lib" or "library" or "workspace")
                        {
                            sub = lower switch
                            {
                                "executable" => "bin",
                                "library" => "lib",
                                _ => lower
                            };
                        }
                        else
                        {
                            stderr.WriteLine($"{FormatError("error", useColors)}: expected subcommand 'bin', 'lib', or 'workspace' for 'miryo new', got '{arg}'.");
                            PrintNewUsage(stderr);
                            return 1;
                        }
                    }
                    else if (itemName is null)
                    {
                        itemName = arg;
                    }
                    else
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: unexpected extra argument '{arg}' for 'miryo new'.");
                        return 1;
                    }
                    break;
            }
        }

        if (sub is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: missing subcommand. Usage: miryo new <bin|lib|workspace> <Name> [options]");
            return 1;
        }

        if (sub == "workspace")
            return CreateNewWorkspace(itemName, isRoot, addGitignore, explicitPath, templatePack, configPath, invocation, useColors, stdout, stderr);

        if (string.IsNullOrWhiteSpace(itemName))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: missing project name. Usage: miryo new {sub} <ProjectName> [options]");
            return 1;
        }

        if (!char.IsLetter(itemName[0]) && itemName[0] != '_')
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid project name '{itemName}'. Project name must start with a letter or underscore.");
            return 1;
        }

        bool isLib = sub == "lib";
        string baseDir = explicitPath is not null ? Path.GetFullPath(explicitPath) : Directory.GetCurrentDirectory();
        string targetDir = Path.Combine(baseDir, itemName);

        if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: directory '{FormatDisplayPath(targetDir, invocation)}' already exists and is not empty.");
            return 1;
        }

        try
        {
            MiryoConfiguration config = MiryoConfiguration.Load(configPath);
            if (!config.IsLoadedFromDisk || !string.IsNullOrWhiteSpace(config.LoadWarning))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: {config.LoadWarning ?? "Configuration file 'miryo.config' not found. Run 'miryo sdk install' or 'miryo config refresh' to download it."}");
                return 1;
            }

            var templateVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["project_name"] = itemName,
                ["module_name"] = NormalizeModuleNameForTemplate(itemName),
                ["artifact_name"] = ToKebabCase(itemName)
            };

            string sourcePathKey = isLib ? "lib_source_path" : "bin_source_path";
            string sourceContentKey = isLib ? "lib_source" : "bin_source";
            string templateKey = isLib ? "lib_template" : "bin_template";

            string relSourcePath = config.GetTemplate(sourcePathKey, templateVars, templatePack);
            if (string.IsNullOrWhiteSpace(relSourcePath))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: template '{sourcePathKey}' is missing from miryo.config. Run 'miryo config refresh' to update it.");
                return 1;
            }
            if (withSrc && !relSourcePath.Replace('\\', '/').StartsWith("src/", StringComparison.OrdinalIgnoreCase))
                relSourcePath = "src/" + relSourcePath.TrimStart('/', '\\');
            else if (!withSrc && relSourcePath.Replace('\\', '/').StartsWith("src/", StringComparison.OrdinalIgnoreCase) && !config.HasCustomTemplate(sourcePathKey, templatePack))
                relSourcePath = relSourcePath[4..];

            templateVars["entry_file"] = relSourcePath.Replace('\\', '/');

            string projectFileContent = config.GetTemplate(templateKey, templateVars, templatePack);
            if (string.IsNullOrEmpty(projectFileContent))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: template '{templateKey}' is missing from miryo.config. Run 'miryo config refresh' to update it.");
                return 1;
            }

            Directory.CreateDirectory(targetDir);
            string projectFilePath = Path.Combine(targetDir, $"{itemName}.mrpr");
            File.WriteAllText(projectFilePath, projectFileContent);

            string sourceContent = config.GetTemplate(sourceContentKey, templateVars, templatePack);

            string fullSourcePath = Path.Combine(targetDir, relSourcePath);
            string? sourceDir = Path.GetDirectoryName(fullSourcePath);
            if (!string.IsNullOrEmpty(sourceDir))
                Directory.CreateDirectory(sourceDir);
            File.WriteAllText(fullSourcePath, sourceContent);

            // Avoid creating redundant .gitignore inside workspaces unless explicitly requested
            bool insideWorkspace = HasAncestorWorkspace(targetDir);
            if (addGitignore || !insideWorkspace)
            {
                string gitignoreContent = config.GetTemplate("gitignore", templateVars, templatePack);
                if (!string.IsNullOrEmpty(gitignoreContent))
                    File.WriteAllText(Path.Combine(targetDir, ".gitignore"), gitignoreContent);
            }

            if (!string.IsNullOrWhiteSpace(templatePack))
                WriteExtraTemplateFiles(config, $"templates.{templatePack}.files", targetDir, templateVars);

            stdout.WriteLine($"Created Maho {(isLib ? "library" : "application")} project '{itemName}' successfully.");
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to create project '{itemName}': {ex.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Scaffolds a new <c>.mrws</c> workspace (optionally marked <c>Root: true</c>), rejecting root
    /// workspaces nested inside an existing enclosing workspace.
    /// </summary>
    private static int CreateNewWorkspace(
        string? workspaceName,
        bool isRoot,
        bool addGitignore,
        string? explicitPath,
        string? templatePack,
        string? configPath,
        MiryoInvocation? invocation,
        bool useColors,
        TextWriter stdout,
        TextWriter stderr)
    {
        string cwd = Directory.GetCurrentDirectory();
        string targetDir;
        string effectiveName;

        if (isRoot)
        {
            // --root makes CWD the root workspace unless a path is explicitly provided
            targetDir = explicitPath is not null ? Path.GetFullPath(explicitPath) : cwd;
            effectiveName = !string.IsNullOrWhiteSpace(workspaceName)
                ? workspaceName!
                : new DirectoryInfo(targetDir).Name;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(workspaceName))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: missing workspace name. Usage: miryo new workspace <Name> [--root] [--path=<dir>]");
                return 1;
            }

            effectiveName = workspaceName;
            string baseDir = explicitPath is not null ? Path.GetFullPath(explicitPath) : cwd;
            targetDir = Path.Combine(baseDir, effectiveName);
        }

        if (!char.IsLetter(effectiveName[0]) && effectiveName[0] != '_')
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid workspace name '{effectiveName}'. Workspace name must start with a letter or underscore.");
            return 1;
        }

        string wsFilePath = Path.Combine(targetDir, $"{effectiveName}.mrws");
        if (File.Exists(wsFilePath))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: workspace file '{FormatDisplayPath(wsFilePath, invocation)}' already exists.");
            return 1;
        }

        if (isRoot && TryFindEnclosingWorkspace(targetDir, null, out string? enclosingPath, out string? enclosingName))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: cannot create root workspace '{effectiveName}' inside existing workspace '{enclosingName}' ({FormatDisplayPath(enclosingPath ?? string.Empty, invocation)}).");
            return 1;
        }

        try
        {
            MiryoConfiguration config = MiryoConfiguration.Load(configPath);
            if (!config.IsLoadedFromDisk || !string.IsNullOrWhiteSpace(config.LoadWarning))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: {config.LoadWarning ?? "Configuration file 'miryo.config' not found. Run 'miryo sdk install' or 'miryo config refresh' to download it."}");
                return 1;
            }

            var templateVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["workspace_name"] = effectiveName,
                ["toolchain_version"] = invocation?.TargetVersion ?? config.GetString("toolchain", "default_version") ?? MahoPaths.DefaultFrontendVersion
            };

            string templateKey = isRoot ? "workspace_root_template" : "workspace_template";
            string wsContent = config.GetTemplate(templateKey, templateVars, templatePack);
            if (string.IsNullOrEmpty(wsContent))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: template '{templateKey}' is missing from miryo.config. Run 'miryo config refresh' to update it.");
                return 1;
            }

            Directory.CreateDirectory(targetDir);
            Directory.CreateDirectory(Path.Combine(targetDir, "src"));
            File.WriteAllText(wsFilePath, wsContent);

            if (isRoot || addGitignore)
            {
                string gitignorePath = Path.Combine(targetDir, ".gitignore");
                if (!File.Exists(gitignorePath))
                {
                    string gitignoreContent = config.GetTemplate("gitignore", templateVars, templatePack);
                    if (!string.IsNullOrEmpty(gitignoreContent))
                        File.WriteAllText(gitignorePath, gitignoreContent);
                }
            }

            if (isRoot)
                WriteExtraTemplateFiles(config, "templates.root_extra_files", targetDir, templateVars);

            stdout.WriteLine($"Created Maho {(isRoot ? "root " : string.Empty)}workspace '{effectiveName}' at '{FormatDisplayPath(targetDir, invocation)}'.");
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to create workspace '{effectiveName}': {ex.Message}");
            return 1;
        }
    }

    /// <summary> Executes the <c>miryo workspace</c> management command (currently <c>setroot</c>). </summary>
    private static int ExecuteWorkspace(string[] args, TextWriter stdout, TextWriter stderr, MiryoInvocation? invocation = null)
    {
        string? sub = null;
        string? targetPath = null;
        bool addGitignore = false;
        string? configPath = null;
        string? colorMode = invocation?.ColorMode;
        bool useColors = ShouldUseColors(colorMode);

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--add-gitignore":
                    addGitignore = true;
                    break;
                case "--config":
                    stderr.WriteLine($"{FormatError("error", useColors)}: option '--config' requires '=' syntax (use --config=<path>).");
                    return 1;
                case string ce when ce.StartsWith("--config=", StringComparison.OrdinalIgnoreCase):
                    configPath = ce[(ce.IndexOf('=') + 1)..];
                    break;
                case "--color":
                    colorMode = "always";
                    useColors = ShouldUseColors(colorMode);
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    useColors = ShouldUseColors(colorMode);
                    break;
                case "-h" or "--help":
                    PrintWorkspaceUsage(stdout);
                    return 0;
                default:
                    if (arg.StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: unknown option '{arg}' for 'miryo workspace'.");
                        return 1;
                    }
                    if (sub is null)
                        sub = arg.ToLowerInvariant();
                    else if (targetPath is null)
                        targetPath = arg;
                    else
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: unexpected argument '{arg}' for 'miryo workspace'.");
                        return 1;
                    }
                    break;
            }
        }

        if (sub != "setroot")
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: unknown workspace command '{sub ?? string.Empty}'. Usage: miryo workspace setroot [path] [--add-gitignore]");
            return 1;
        }

        string resolvedTarget = Path.GetFullPath(targetPath ?? Directory.GetCurrentDirectory());
        string? wsFile = null;

        if (File.Exists(resolvedTarget) && string.Equals(Path.GetExtension(resolvedTarget), ".mrws", StringComparison.OrdinalIgnoreCase))
        {
            wsFile = resolvedTarget;
        }
        else if (Directory.Exists(resolvedTarget))
        {
            wsFile = MiryoBuildSystem.FindWorkspaceFile(resolvedTarget);
        }

        if (wsFile is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: no workspace file ('.mrws') found at '{FormatDisplayPath(resolvedTarget, invocation)}'.");
            return 1;
        }

        string wsDir = Path.GetDirectoryName(wsFile)!;
        var parsedWs = MahoProjectFileParser.ParseWorkspace(File.ReadAllText(wsFile));
        string wsName = parsedWs.Name ?? Path.GetFileNameWithoutExtension(wsFile);

        if (TryFindEnclosingWorkspace(wsDir, wsFile, out string? parentWsPath, out string? parentWsName))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: cannot set workspace '{wsName}' as root because it is nested by enclosing workspace '{parentWsName}' ({FormatDisplayPath(parentWsPath ?? string.Empty, invocation)}).");
            return 1;
        }

        string updatedContent = SetWorkspaceRootProperty(File.ReadAllText(wsFile));
        File.WriteAllText(wsFile, updatedContent);

        if (addGitignore)
        {
            string gitignorePath = Path.Combine(wsDir, ".gitignore");
            if (!File.Exists(gitignorePath))
            {
                var config = MiryoConfiguration.Load(configPath);
                string gitignoreContent = config.GetTemplate("gitignore", new Dictionary<string, string>
                {
                    ["workspace_name"] = wsName
                });
                if (!string.IsNullOrEmpty(gitignoreContent))
                {
                    File.WriteAllText(gitignorePath, gitignoreContent);
                    stdout.WriteLine($"Created '.gitignore' in '{FormatDisplayPath(wsDir, invocation)}'.");
                }
            }
        }

        stdout.WriteLine($"Workspace '{wsName}' ({FormatDisplayPath(wsFile, invocation)}) marked as root.");
        return 0;
    }

    /// <summary> Updates or inserts <c>Root: true</c> in a <c>.mrws</c> workspace file text. </summary>
    private static string SetWorkspaceRootProperty(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("Root", StringComparison.Ordinal) &&
                trimmed.Length > 4 &&
                (trimmed[4] == ':' || char.IsWhiteSpace(trimmed[4])))
            {
                int colon = trimmed.IndexOf(':');
                if (colon > 0)
                {
                    string indent = lines[i][..(lines[i].Length - trimmed.Length)];
                    lines[i] = $"{indent}Root: true";
                    return string.Join(Environment.NewLine, lines);
                }
            }
        }

        int insertIndex = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("Name", StringComparison.Ordinal) && trimmed.Contains(':'))
            {
                insertIndex = i + 1;
                break;
            }
        }

        lines.Insert(insertIndex, "Root: true");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary> Returns whether <paramref name="directoryPath"/> or any ancestor directory contains a <c>.mrws</c> file. </summary>
    private static bool HasAncestorWorkspace(string directoryPath)
    {
        string? current = Path.GetFullPath(directoryPath);
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (MiryoBuildSystem.FindWorkspaceFile(current) is not null)
                return true;
            current = Path.GetDirectoryName(current);
        }
        return false;
    }

    /// <summary>
    /// Searches parent directories for an enclosing workspace whose members directly or transitively
    /// include <paramref name="targetDir"/> or <paramref name="targetWsFile"/>.
    /// </summary>
    private static bool TryFindEnclosingWorkspace(string targetDir, string? targetWsFile, out string? parentWsPath, out string? parentWsName)
    {
        string? parentDir = Path.GetDirectoryName(Path.GetFullPath(targetDir));
        while (!string.IsNullOrWhiteSpace(parentDir))
        {
            string[] wsFiles = Directory.GetFiles(parentDir, "*.mrws");
            foreach (string candidateWs in wsFiles)
            {
                try
                {
                    var cfg = MahoProjectFileParser.ParseWorkspace(File.ReadAllText(candidateWs));
                    var members = MiryoWorkspaceLoader.ResolveMemberPaths(parentDir, cfg.Members, cfg.Exclude);
                    foreach (string memberPath in members)
                    {
                        string fullMember = Path.GetFullPath(memberPath);
                        if ((targetWsFile is not null && string.Equals(fullMember, Path.GetFullPath(targetWsFile), StringComparison.Ordinal)) ||
                            string.Equals(fullMember, Path.GetFullPath(targetDir), StringComparison.Ordinal))
                        {
                            parentWsPath = candidateWs;
                            parentWsName = cfg.Name ?? Path.GetFileNameWithoutExtension(candidateWs);
                            return true;
                        }
                    }

                    // Also check recursive load in case a nested sub-workspace indirectly references targetWsFile
                    if (targetWsFile is not null)
                    {
                        var loaded = MiryoWorkspaceLoader.Load(candidateWs);
                        if (ContainsWorkspaceFile(loaded, Path.GetFullPath(targetWsFile)))
                        {
                            parentWsPath = candidateWs;
                            parentWsName = loaded.Name;
                            return true;
                        }
                    }
                }
                catch
                {
                }
            }

            parentDir = Path.GetDirectoryName(parentDir);
        }

        parentWsPath = null;
        parentWsName = null;
        return false;
    }

    /// <summary> Recursively checks whether <paramref name="workspace"/> contains a child workspace matching <paramref name="canonicalTargetWsFile"/>. </summary>
    private static bool ContainsWorkspaceFile(MiryoWorkspace workspace, string canonicalTargetWsFile)
    {
        foreach (var child in workspace.ChildWorkspaces)
        {
            if (string.Equals(Path.GetFullPath(child.WorkspaceFilePath), canonicalTargetWsFile, StringComparison.Ordinal) ||
                ContainsWorkspaceFile(child, canonicalTargetWsFile))
                return true;
        }
        return false;
    }

    /// <summary> Writes any configured extra template files into <paramref name="targetDir"/> without overwriting existing files. </summary>
    private static void WriteExtraTemplateFiles(
        MiryoConfiguration config,
        string sectionName,
        string targetDir,
        IReadOnlyDictionary<string, string> vars)
    {
        var extras = config.GetTemplateExtraFiles(sectionName, vars);
        foreach (var (relPath, content) in extras)
        {
            string fullPath = Path.GetFullPath(Path.Combine(targetDir, relPath));
            string? parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            if (!File.Exists(fullPath))
                File.WriteAllText(fullPath, content);
        }
    }

    /// <summary> Normalizes a raw project name into a PascalCase module identifier for template substitution. </summary>
    private static string NormalizeModuleNameForTemplate(string rawName)
    {
        var sb = new StringBuilder(rawName.Length);
        bool cap = true;
        foreach (char c in rawName)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(cap ? char.ToUpperInvariant(c) : c);
                cap = false;
            }
            else
            {
                cap = true;
            }
        }
        if (sb.Length == 0) return "App";
        if (char.IsDigit(sb[0])) sb.Insert(0, '_');
        return sb.ToString();
    }


    /// <summary> Executes a server lifecycle action (<c>shutdown</c> or <c>restart</c>) via <c>server-manager</c>. </summary>
    private static int ExecuteServerLifecycle(
        string sub,
        string? targetVersion,
        string? colorMode,
        TextWriter stdout,
        TextWriter stderr,
        IToolchainManager? toolchain = null)
    {
        bool useColors = ShouldUseColors(colorMode);
        if (sub is not ("shutdown" or "restart"))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid server command '{sub}'. Usage: miryo ls <shutdown|restart> [version] [--color[=<mode>]]");
            return 1;
        }

        string? serverManager = toolchain?.FindTool("server-manager") ?? MahoPaths.FindServerManager();
        if (serverManager is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: could not locate 'server-manager' executable in server directory.");
            return 1;
        }

        var smArgs = new List<string> { sub };
        if (!string.IsNullOrWhiteSpace(targetVersion))
            smArgs.Add(targetVersion);
        if (!string.IsNullOrEmpty(colorMode))
            smArgs.Add($"--color={colorMode}");

        var startInfo = MiryoConfiguration.CreateProcessStartInfo(serverManager, smArgs);
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        using Process? process = Process.Start(startInfo);
        if (process is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to execute server-manager.");
            return 1;
        }

        var outTask = process.StandardOutput.ReadToEndAsync();
        var errTask = process.StandardError.ReadToEndAsync();
        System.Threading.Tasks.Task.WhenAll(outTask, errTask).GetAwaiter().GetResult();
        string outText = outTask.GetAwaiter().GetResult();
        string errText = errTask.GetAwaiter().GetResult();
        process.WaitForExit();

        if (!string.IsNullOrWhiteSpace(outText))
            stdout.Write(outText);
        if (!string.IsNullOrWhiteSpace(errText))
            stderr.Write(errText);

        return process.ExitCode;
    }

    /// <summary> Executes the <c>miryo clean</c> command to delete build artifact directories for a Maho workspace or project. </summary>
    private static int ExecuteClean(string[] args, TextWriter stdout, TextWriter stderr, MiryoInvocation? invocation = null)
    {
        string? targetDir = null;
        string? colorMode = invocation?.ColorMode;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];

            switch (arg)
            {
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                default:
                    if (!arg.StartsWith('-') && targetDir is null)
                        targetDir = Path.GetFullPath(arg);

                    break;
            }
        }

        bool useColors = ShouldUseColors(colorMode);
        targetDir ??= Directory.GetCurrentDirectory();

        if (!Directory.Exists(targetDir) && !File.Exists(targetDir))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: directory not found: {targetDir}");
            return 1;
        }

        var wsOrProj = MiryoBuildSystem.FindWorkspaceOrProject(targetDir);
        if (wsOrProj is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: no Maho project or workspace found in '{FormatDisplayPath(targetDir, invocation)}'.");
            return 1;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string NormalizeDir(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        bool IsSameOrAncestor(string candidate, string protectedPath)
        {
            string c = NormalizeDir(candidate);
            string p = NormalizeDir(protectedPath);
            if (string.Equals(c, p, comparison))
                return true;
            string prefix = c + Path.DirectorySeparatorChar;
            return p.StartsWith(prefix, comparison);
        }

        string miryoInstallDir = MiryoBootstrap.GetMiryoInstallDirectory();
        string[] protectedRoots =
        [
            miryoInstallDir,
            MiryoBootstrap.GetMiryoHomeRoot(miryoInstallDir),
            AppContext.BaseDirectory
        ];

        var cleanedDirs = new HashSet<string>(comparer);
        int cleanedCount = 0;
        bool hadError = false;

        void TryClean(string? dir, string ownerRoot)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;

            string fullDir = NormalizeDir(dir);
            if (!Directory.Exists(fullDir) || !cleanedDirs.Add(fullDir))
                return;

            if (string.Equals(fullDir, NormalizeDir(ownerRoot), comparison))
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: refusing to delete project/workspace root '{FormatDisplayPath(fullDir, invocation)}'.");
                hadError = true;
                return;
            }

            foreach (string protectedRoot in protectedRoots)
            {
                if (!string.IsNullOrWhiteSpace(protectedRoot) && IsSameOrAncestor(fullDir, protectedRoot))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: refusing to delete '{FormatDisplayPath(fullDir, invocation)}' because it contains the running Miryo/toolchain installation.");
                    hadError = true;
                    return;
                }
            }

            try
            {
                Directory.Delete(fullDir, true);
                cleanedCount++;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to delete '{FormatDisplayPath(fullDir, invocation)}': {ex.Message}");
                hadError = true;
            }
        }

        if (wsOrProj is { IsWorkspace: true } wsInfo)
        {
            try
            {
                var ws = MiryoBuildSystem.LoadWorkspace(wsInfo.FilePath);
                TryClean(ws.BinDirectory, ws.WorkspaceDirectory);
                TryClean(ws.ObjDirectory, ws.WorkspaceDirectory);

                foreach (var proj in ws.Projects)
                {
                    TryClean(Path.Combine(proj.ProjectDirectory, "bin"), proj.ProjectDirectory);
                    TryClean(Path.Combine(proj.ProjectDirectory, "obj"), proj.ProjectDirectory);
                    TryClean(proj.BinDirectory, proj.ProjectDirectory);
                    TryClean(proj.ObjDirectory, proj.ProjectDirectory);
                }

                stdout.WriteLine($"cleaned {cleanedCount} build artifact directories.");
                return hadError ? 1 : 0;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to clean workspace: {ex.Message}");
                return 1;
            }
        }

        try
        {
            var project = MiryoBuildSystem.LoadProject(wsOrProj.Value.FilePath);
            TryClean(Path.Combine(project.ProjectDirectory, "bin"), project.ProjectDirectory);
            TryClean(Path.Combine(project.ProjectDirectory, "obj"), project.ProjectDirectory);
            TryClean(project.BinDirectory, project.ProjectDirectory);
            TryClean(project.ObjDirectory, project.ProjectDirectory);

            stdout.WriteLine($"cleaned {cleanedCount} build artifact directories.");
            return hadError ? 1 : 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to clean project: {ex.Message}");
            return 1;
        }
    }

    /// <summary> Writes top-level CLI usage information for Miryo to <paramref name="writer"/>. </summary>
    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine(VersionString);
        writer.WriteLine("The project system and toolchain manager for the Maho programming language.");
        writer.WriteLine();
        writer.WriteLine("Usage: miryo [props] <command> [options]");
        writer.WriteLine();
        writer.WriteLine("Commands:");
        writer.WriteLine("  new <bin|lib|workspace>  Create a new Maho application, library, or workspace");
        writer.WriteLine("  workspace <subcommand>   Manage workspaces (setroot)");
        writer.WriteLine("  build [path]             Compile the project, workspace, or directory");
        writer.WriteLine("  check [path]             Verify syntax and semantics without code generation (alias for build --check)");
        writer.WriteLine("  compile [flags]          Directly invoke the compiler (mahoc)");
        writer.WriteLine("  run [path]               Build and execute the program");
        writer.WriteLine("  test [path]              Run test suite for project or directory");
        writer.WriteLine("  ls [subcommand|options]  Unified language/compiler server (stdio, shutdown, restart, query, rename)");
        writer.WriteLine("  init [options]           Initialize Miryo (move binary, fetch config, install updater, set PATH)");
        writer.WriteLine("  sdk [sub]                Manage Maho SDK installation (install, list, update, uninstall, use, doctor)");
        writer.WriteLine("  config <subcommand>      Manage Miryo configuration (refresh, channel)");
        writer.WriteLine("  update [options]         Self-update miryo toolchain manager");
        writer.WriteLine("  uninstall [options]      Uninstall miryo (optionally purge SDK and PATH entries)");
        writer.WriteLine("  clean [path]             Remove build artifact directories (target/, bin/, obj/)");
        writer.WriteLine();
        writer.WriteLine("Properties:");
        writer.WriteLine("  [--v=<version>]               Specify target major.minor toolchain version (e.g. [--v=0.3])");
        writer.WriteLine("  [--profile[=concise|verbose]] Profile Miryo and toolchain stages (default: concise)");
        writer.WriteLine("  [--color[=<mode>]]            Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  [--relative-paths[=bool]]     Print relative file paths in output and diagnostics (default: true)");
        writer.WriteLine();
        writer.WriteLine("General Options:");
        writer.WriteLine("  --config=<path>          Specify manager configuration file (default: miryo.config)");
        writer.WriteLine("  --color[=<mode>]         Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  --verbosity=<lvl>        Output verbosity: none or verbose (default: verbose for build, none otherwise)");
        writer.WriteLine("  --verbose / --quiet, -q  Shorthand for --verbosity=verbose / --verbosity=none");
        writer.WriteLine("  --relative-paths[=bool]  Print relative file paths in output and diagnostics (default: true)");
        writer.WriteLine("  --full-paths             Print full file paths (alias for --relative-paths=false)");
        writer.WriteLine("  -v, --version            Show Miryo version");
        writer.WriteLine("  -h, --help               Show this help message");
    }

    /// <summary> Writes CLI usage information for <c>miryo new</c> to <paramref name="writer"/>. </summary>
    private static void PrintNewUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo new <bin|lib|workspace> [Name] [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  bin <Name>               Create a new executable application project");
        writer.WriteLine("  lib <Name>               Create a new library project");
        writer.WriteLine("  workspace [<Name>]       Create a new workspace (--root initializes in CWD with root files)");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --root                   (workspace) Mark as root workspace at CWD (or --path) and add .gitignore");
        writer.WriteLine("  -p <dir>, --path=<dir>   Create project or workspace under <dir>");
        writer.WriteLine("  --with-src               (bin/lib) Place source files under a src/ subdirectory");
        writer.WriteLine("  --add-gitignore          Generate .gitignore even inside a workspace or non-root project");
        writer.WriteLine("  --template=<name>        Use a named template pack from miryo.config ([templates.<name>])");
        writer.WriteLine("  --config=<path>          Specify configuration file for project templates");
        writer.WriteLine("  --color[=<mode>]         Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  --verbosity=<lvl>        Output verbosity: none or verbose (default: verbose for build, none otherwise)");
        writer.WriteLine("  --verbose / --quiet, -q  Shorthand for --verbosity=verbose / --verbosity=none");
        writer.WriteLine("  -h, --help               Show this help text");
    }

    /// <summary> Writes CLI usage information for <c>miryo workspace</c> to <paramref name="writer"/>. </summary>
    private static void PrintWorkspaceUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo workspace <subcommand> [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  setroot [path]           Mark an existing workspace as root (fails if nested by another workspace)");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --add-gitignore          Create .gitignore in workspace directory if it does not exist");
        writer.WriteLine("  --config=<path>          Specify configuration file for templates");
        writer.WriteLine("  --color[=<mode>]         Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  --verbosity=<lvl>        Output verbosity: none or verbose (default: verbose for build, none otherwise)");
        writer.WriteLine("  --verbose / --quiet, -q  Shorthand for --verbosity=verbose / --verbosity=none");
        writer.WriteLine("  -h, --help               Show this help text");
    }

    /// <summary> Writes CLI usage information for <c>miryo sdk</c> to <paramref name="writer"/>. </summary>
    private static void PrintSdkUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo sdk <subcommand> [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  list [--available]       List installed SDK versions or available repository packages");
        writer.WriteLine("  install [comp|frontend|eisho|sdk|all]");
        writer.WriteLine("                           Install Maho frontend and/or Eisho runtime (default: sdk)");
        writer.WriteLine("  update [comp|frontend|eisho|sdk|all]");
        writer.WriteLine("                           Update installed component(s) or bundle from repository");
        writer.WriteLine("  uninstall [comp|eisho|frontend|all]");
        writer.WriteLine("                           Remove installed component(s) (defaults to active --version)");
        writer.WriteLine("  use <version>            Switch active frontend SDK version and update shims");
        writer.WriteLine("  doctor                   Inspect and verify Miryo, Maho, Eisho paths, and external tools");
        writer.WriteLine("  update-shims             Regenerate shims for the active or target version");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --from=<src>, --repo=<src>  Repository URL or local path (default from miryo.config)");
        writer.WriteLine("  --config-url=<url|path>  Override bootstrap URL used to download miryo.config");
        writer.WriteLine("  --to=<dir>, --dest=<dir> Target Miryo/Maho home directory (default: ~/.miryo)");
        writer.WriteLine("  --root=<dir>             Alias for --to=<dir>");
        writer.WriteLine("  --eisho-root=<dir>       Target independent Eisho directory (default: ~/.eisho)");
        writer.WriteLine("  --version=<ver>          Target package or SDK version");
        writer.WriteLine("  --version-all            With 'update' or 'uninstall', apply to every installed version");
        writer.WriteLine("  --channel=<ch>           Release channel (stable, beta, alpha; default from miryo.config)");
        writer.WriteLine("  --platform=<rid>         Target platform RID (e.g. linux-x64, win-x64)");
        writer.WriteLine("  --modify-path            Automatically update PATH and environment variables without prompting");
        writer.WriteLine("  --no-modify-path         Skip updating PATH and environment variables");
        writer.WriteLine("  -y, --yes                Accept defaults non-interactively");
        writer.WriteLine("  --no-deps                Skip installing component dependencies");
        writer.WriteLine("  --force                  Overwrite existing config/components");
        writer.WriteLine("  --remove-path            With 'uninstall', remove PATH and environment entries");
        writer.WriteLine("  --cleanup                With 'uninstall', remove PATH entries and clean installed directories");
        writer.WriteLine("  --config=<path>          Specify manager configuration file");
        writer.WriteLine("  --color[=<mode>]         Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  --verbosity=<lvl>        Output verbosity: none or verbose (default: verbose for build, none otherwise)");
        writer.WriteLine("  --verbose / --quiet, -q  Shorthand for --verbosity=verbose / --verbosity=none");
        writer.WriteLine("  -h, --help               Show this help text");
    }

    /// <summary> Writes CLI usage information for <c>miryo config</c> to <paramref name="writer"/>. </summary>
    private static void PrintConfigUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo config <subcommand> [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  refresh                  Download or refresh miryo.config from the bootstrap URL");
        writer.WriteLine("  channel [stable|beta|alpha]");
        writer.WriteLine("                           Show or set the default release channel in miryo.config");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --channel=<ch>           Release channel override (stable, beta, alpha)");
        writer.WriteLine("  --config-url=<url|path>  Override bootstrap URL used to download miryo.config");
        writer.WriteLine("  --config=<path>          Specify manager configuration file");
        writer.WriteLine("  --color[=<mode>]         Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  --verbosity=<lvl>        Output verbosity: none or verbose (default: verbose for build, none otherwise)");
        writer.WriteLine("  --verbose / --quiet, -q  Shorthand for --verbosity=verbose / --verbosity=none");
        writer.WriteLine("  -h, --help               Show this help text");
    }

    /// <summary> Writes CLI usage information for <c>miryo build</c> to <paramref name="writer"/>. </summary>
    private static void PrintBuildUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo build [path] [options]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  -p <name>, --project=<name>     Build only the specified project and its dependencies");
        writer.WriteLine("  -w <name>, --workspace=<name>   Build all projects within a specific nested workspace");
        writer.WriteLine("  --profile=<name>        Apply a named profile from .mrws Profiles");
        writer.WriteLine("  --debug                 Build debug binaries into bin/debug/ (default, -O0)");
        writer.WriteLine("  --release               Build release binaries into bin/release/ (default: Blended/-O2)");
        writer.WriteLine("  --optimize=<pref>       Optimization preference: blended (-O2), size (-Oz), speed (-O3), or O0..O3/Os/Oz");
        writer.WriteLine("  --trim                  Internalize non-entry functions, gc unused sections, and strip symbols from the final executable");
        writer.WriteLine("  --all                   Build all projects in the workspace");
        writer.WriteLine("  --exclude=<name>        Exclude specific projects from being built");
        writer.WriteLine("  -np, --no-project       Compile directory source files without requiring a .mrpr file");
        writer.WriteLine("  --stop-at-il            Compile up to Maho Intermediate Language (IL) and halt");
        writer.WriteLine("  --emit-meta             Emit unified Eisho module (.eim: metadata + binary IL) into obj/<config>/meta/ (or -o/--output=)");
        writer.WriteLine("  --emit-il               Emit human-readable Eisho IL text (.eil) into obj/<config>/il/ (or -o/--output=)");
        writer.WriteLine("  --emit-ll               Emit LLVM IR (.ll + eirt.ll) into obj/<config>/llvm/ (or -o/--output=, skipping native link)");
        writer.WriteLine("  --check                 Verify syntax and semantics without code generation");
        writer.WriteLine("  -o <dir>, --output=<dir> Set output directory destination");
        writer.WriteLine("  --color[=<mode>]        Control ANSI colored diagnostics (auto, always, never)");
        writer.WriteLine("  --verbosity=<lvl>       Output verbosity: none or verbose (default: verbose)");
        writer.WriteLine("  --verbose / --quiet, -q Shorthand for --verbosity=verbose / --verbosity=none");
        writer.WriteLine("  --relative-paths[=bool] Print relative file paths in output and diagnostics (default: true)");
        writer.WriteLine("  --full-paths            Print full file paths (alias for --relative-paths=false)");
        writer.WriteLine("  --config=<path>         Specify toolchain configuration file (default: miryo.config)");
        writer.WriteLine("  -h, --help              Show this help text");
    }

    /// <summary>
    /// Formats <paramref name="path"/> relative to the current working directory when relative-path printing
    /// is active, avoiding leaking absolute user home directories in CLI output.
    /// </summary>
    private static string FormatDisplayPath(string path, MiryoInvocation? invocation) =>
        FormatDisplayPath(path, invocation?.RelativePaths ?? true);

    /// <summary>
    /// Formats <paramref name="path"/> relative to the current working directory when <paramref name="useRelativePaths"/> is <see langword="true"/>.
    /// </summary>
    private static string FormatDisplayPath(string path, bool useRelativePaths)
    {
        if (!useRelativePaths || string.IsNullOrWhiteSpace(path))
            return path;

        try
        {
            string full = Path.GetFullPath(path);
            string rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), full);
            return string.IsNullOrEmpty(rel) ? "." : rel;
        }
        catch
        {
            return path;
        }
    }

    private const string AnsiReset = "\u001b[0m";
    private const string AnsiRed = "\u001b[31;1m";
    private const string AnsiGreen = "\u001b[32;1m";
    private const string AnsiYellow = "\u001b[33;1m";
    private const string AnsiCyan = "\u001b[36;1m";

    /// <summary> Determines whether ANSI color formatting is enabled based on <paramref name="colorMode"/>, stream redirection, and <c>NO_COLOR</c>. </summary>
    private static bool ShouldUseColors(string? colorMode) => colorMode switch
    {
        "never" or "false" or "off" => false,
        "always" or "true" or "on" => true,
        "auto" => (!Console.IsOutputRedirected || !Console.IsErrorRedirected) &&
                  Environment.GetEnvironmentVariable("NO_COLOR") == null,
        _ => Environment.GetEnvironmentVariable("NO_COLOR") == null
    };

    /// <summary> Wraps <paramref name="text"/> in ANSI green formatting when <paramref name="useColors"/> is enabled. </summary>
    private static string FormatSuccess(string text, bool useColors) => useColors ? $"{AnsiGreen}{text}{AnsiReset}" : text;
    /// <summary> Wraps <paramref name="text"/> in ANSI red formatting when <paramref name="useColors"/> is enabled. </summary>
    private static string FormatFailed(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;
    /// <summary> Wraps an error label in ANSI red formatting when <paramref name="useColors"/> is enabled. </summary>
    private static string FormatError(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;

    /// <summary> Formats a <c>succeeded</c> or <c>failed</c> status label with optional ANSI color. </summary>
    private static string FormatStatus(bool success, bool useColors)
    {
        string text = success ? "succeeded" : "failed";
        return success ? FormatSuccess(text, useColors) : FormatFailed(text, useColors);
    }

    /// <summary> Returns the unified bin/obj output subdirectory for a build configuration (<c>debug</c> or <c>release</c>). </summary>
    private static string GetBuildBinSubdir(bool isRelease) =>
        isRelease ? "release" : "debug";

    private const int PipelineStageColumnWidth = 42;

    /// <summary> Begins a pipeline stage, rendering live elapsed updates in interactive TTYs and printing past-tense completion on finish. </summary>
    private static PipelineStageScope BeginPipelineStage(
        TextWriter writer,
        string activeLabel,
        string completedLabel,
        bool useColors,
        bool isInteractive)
    {
        var scope = new PipelineStageScope(writer, activeLabel, completedLabel, useColors, isInteractive);
        scope.Start();
        return scope;
    }

    private sealed class PipelineStageScope : IDisposable
    {
        private readonly TextWriter writer;
        private readonly string activeLabel;
        private readonly string completedLabel;
        private readonly bool useColors;
        private readonly bool isInteractive;
        private readonly Lock @lock = new();
        private readonly Stopwatch stopwatch = Stopwatch.StartNew();
        private Timer? timer;
        private bool hasActiveLine;
        private bool completed;

        public TimeSpan Elapsed => stopwatch.Elapsed;

        public PipelineStageScope(
            TextWriter writer,
            string activeLabel,
            string completedLabel,
            bool useColors,
            bool isInteractive)
        {
            this.writer = writer;
            this.activeLabel = activeLabel;
            this.completedLabel = completedLabel;
            this.useColors = useColors;
            this.isInteractive = isInteractive;
        }

        public void Start()
        {
            if (!isInteractive)
                return;

            lock (@lock)
            {
                if (completed || timer is not null)
                    return;
                RenderActiveLocked();
                timer = new Timer(_ =>
                {
                    lock (@lock)
                    {
                        if (completed)
                            return;
                        RenderActiveLocked();
                    }
                }, null, dueTime: 100, period: 100);
            }
        }

        public void Complete(bool success, TimeSpan? elapsedOverride = null)
        {
            lock (@lock)
            {
                if (completed)
                    return;
                completed = true;
                stopwatch.Stop();
                timer?.Dispose();
                timer = null;

                TimeSpan elapsed = elapsedOverride ?? stopwatch.Elapsed;
                string status = success
                    ? FormatSuccess("succeeded", useColors)
                    : $"{FormatFailed("failed", useColors)}   ";

                if (hasActiveLine)
                {
                    writer.Write("\r\u001b[2K");
                    hasActiveLine = false;
                }

                writer.WriteLine($"{completedLabel.PadRight(PipelineStageColumnWidth)}{status} | {FormatElapsed(elapsed)}");
                writer.Flush();
            }
        }

        public void Dispose()
        {
            lock (@lock)
            {
                if (completed)
                    return;
                completed = true;
                stopwatch.Stop();
                timer?.Dispose();
                timer = null;
                if (hasActiveLine)
                {
                    writer.Write("\r\u001b[2K");
                    writer.Flush();
                    hasActiveLine = false;
                }
            }
        }

        private void RenderActiveLocked()
        {
            string paddedStage = activeLabel.PadRight(PipelineStageColumnWidth);
            writer.Write($"\r\u001b[2K{paddedStage}({FormatLiveElapsed(stopwatch.Elapsed)})");
            writer.Flush();
            hasActiveLine = true;
        }

        private static string FormatLiveElapsed(TimeSpan elapsed) =>
            elapsed.TotalSeconds >= 60
                ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s"
                : $"{elapsed.TotalSeconds:0.0}s";
    }

    private sealed class MiryoBuildProgress : IDisposable
    {
        private readonly TextWriter stdout;
        private readonly MiryoVerbosity verbosity;
        private readonly bool isInteractive;
        private readonly string label;
        private readonly Lock @lock = new();
        private Stopwatch? stopwatch;
        private Timer? timer;
        private bool hasActiveLine;
        private bool stopped;

        public bool IsVerbose => verbosity == MiryoVerbosity.Verbose;
        public bool IsInteractive => isInteractive;

        public MiryoBuildProgress(TextWriter stdout, MiryoVerbosity verbosity, bool isInteractive, string label = "Building")
        {
            this.stdout = stdout;
            this.verbosity = verbosity;
            this.isInteractive = isInteractive;
            this.label = label;
        }

        public void Start()
        {
            if (IsVerbose || !isInteractive)
                return;

            lock (@lock)
            {
                if (stopped || timer is not null)
                    return;
                stopwatch = Stopwatch.StartNew();
                RenderLocked();
                timer = new Timer(_ =>
                {
                    lock (@lock)
                    {
                        if (stopped)
                            return;
                        RenderLocked();
                    }
                }, null, dueTime: 100, period: 100);
            }
        }

        public void Clear()
        {
            lock (@lock)
            {
                stopped = true;
                timer?.Dispose();
                timer = null;
                if (!hasActiveLine)
                    return;
                stdout.Write("\r\u001b[2K");
                stdout.Flush();
                hasActiveLine = false;
            }
        }

        public void Dispose() => Clear();

        private void RenderLocked()
        {
            TimeSpan elapsed = stopwatch?.Elapsed ?? TimeSpan.Zero;
            stdout.Write($"\r\u001b[2K{label} ({FormatLiveElapsed(elapsed)})");
            stdout.Flush();
            hasActiveLine = true;
        }

        private static string FormatLiveElapsed(TimeSpan elapsed) =>
            elapsed.TotalSeconds >= 60
                ? $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds:00}s"
                : $"{elapsed.TotalSeconds:0.0}s";
    }
}
