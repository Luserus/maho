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

/// <summary>
/// CLI driver for Miryo, the Maho project system and build driver.
/// </summary>
public static class MiryoCommandLine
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

    public static string ToolchainVersion => Miryo.Toolchain.MahoPaths.NormalizeVersion(VersionString);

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

    public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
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

        switch (invocation.Command)
        {
            case "-h" or "--help" or "help":
                PrintUsage(stdout);
                return 0;

            case "-v" or "--version" or "version":
                stdout.WriteLine(VersionString);
                return 0;

            case "compile":
                return ExecuteCompile(invocation, toolchain, stdout, stderr);

            case "build":
                return ExecuteBuild(invocation.Arguments, stdout, stderr, checkOnly: false, invocation: invocation, toolchain: toolchain);

            case "run":
                return ExecuteRun(invocation.Arguments, stdout, stderr, invocation: invocation, toolchain: toolchain);

            case "test":
                return ExecuteTest(invocation, toolchain, stdout, stderr);

            case "ls":
                return ExecuteLs(invocation, toolchain, stdout, stderr);

            case "tool":
                return ExecuteTool(invocation, toolchain, stdout, stderr);

            case "update":
                return ExecuteUpdate(invocation, toolchain, stdout, stderr);

            case "new":
                return ExecuteNew(invocation.Arguments, stdout, stderr, invocation);

            case "workspace":
                return ExecuteWorkspace(invocation.Arguments, stdout, stderr, invocation);

            case "clean":
                return ExecuteClean(invocation.Arguments, stdout, stderr, invocation);

            case "compiler-server":
                return ExecuteCompilerServer(invocation.Arguments, stdout, stderr, invocation, toolchain);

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

    private static string? ExtractOptionValue(string[] args, string optionName)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == optionName && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                return args[i + 1];
            if (args[i].StartsWith(optionName + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(optionName.Length + 1)..];
        }
        return null;
    }

    private static int ExecuteNew(string[] args, TextWriter stdout, TextWriter stderr, MiryoInvocation? invocation = null)
    {
        string? sub = null;
        string? itemName = null;
        bool isRoot = false;
        bool addGitignore = false;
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
                case "--bin":
                case "--lib":
                    stderr.WriteLine($"{FormatError("error", useColors)}: options '--bin' and '--lib' have been removed. Use 'miryo new bin <Name>' or 'miryo new lib <Name>'.");
                    return 1;
                case "--root":
                    isRoot = true;
                    break;
                case "--add-gitignore":
                    addGitignore = true;
                    break;
                case "--path" or "-p":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the {arg} option requires a directory path.");
                        return 1;
                    }
                    explicitPath = args[++i];
                    break;
                case "--template":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the --template option requires a template name.");
                        return 1;
                    }
                    templatePack = args[++i];
                    break;
                case "--config":
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the --config option requires a configuration file path.");
                        return 1;
                    }
                    configPath = args[++i];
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
            stderr.WriteLine($"{FormatError("error", useColors)}: directory '{targetDir}' already exists and is not empty.");
            return 1;
        }

        try
        {
            Directory.CreateDirectory(targetDir);

            MiryoConfiguration config = MiryoConfiguration.Load(configPath);
            if (!config.IsLoadedFromDisk && !string.IsNullOrWhiteSpace(config.LoadWarning))
                stdout.WriteLine(config.LoadWarning);

            var templateVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["project_name"] = itemName,
                ["module_name"] = NormalizeModuleNameForTemplate(itemName),
                ["artifact_name"] = ToKebabCase(itemName)
            };

            string templateKey = isLib ? "lib_template" : "bin_template";
            string projectFileContent = config.GetTemplate(templateKey, templateVars, templatePack);

            string projectFilePath = Path.Combine(targetDir, $"{itemName}.mhpr");
            File.WriteAllText(projectFilePath, projectFileContent);

            string sourcePathKey = isLib ? "lib_source_path" : "bin_source_path";
            string sourceContentKey = isLib ? "lib_source" : "bin_source";

            string relSourcePath = config.GetTemplate(sourcePathKey, templateVars, templatePack);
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
                stderr.WriteLine($"{FormatError("error", useColors)}: missing workspace name. Usage: miryo new workspace <Name> [--root] [--path <dir>]");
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
            stderr.WriteLine($"{FormatError("error", useColors)}: workspace file '{wsFilePath}' already exists.");
            return 1;
        }

        if (isRoot && TryFindEnclosingWorkspace(targetDir, null, out string? enclosingPath, out string? enclosingName))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: cannot create root workspace '{effectiveName}' inside existing workspace '{enclosingName}' ({enclosingPath}).");
            return 1;
        }

        try
        {
            Directory.CreateDirectory(targetDir);

            MiryoConfiguration config = MiryoConfiguration.Load(configPath);
            if (!config.IsLoadedFromDisk && !string.IsNullOrWhiteSpace(config.LoadWarning))
                stdout.WriteLine(config.LoadWarning);

            var templateVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["workspace_name"] = effectiveName,
                ["toolchain_version"] = invocation?.TargetVersion ?? config.GetString("toolchain", "default_version") ?? "0.2"
            };

            string templateKey = isRoot ? "workspace_root_template" : "workspace_template";
            string wsContent = config.GetTemplate(templateKey, templateVars, templatePack);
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

            stdout.WriteLine($"Created Maho {(isRoot ? "root " : string.Empty)}workspace '{effectiveName}' at '{targetDir}'.");
            return 0;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to create workspace '{effectiveName}': {ex.Message}");
            return 1;
        }
    }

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
                    if (i + 1 >= args.Length || args[i + 1].StartsWith('-'))
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: the --config option requires a configuration file path.");
                        return 1;
                    }
                    configPath = args[++i];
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
            stderr.WriteLine($"{FormatError("error", useColors)}: no workspace file ('.mrws') found at '{resolvedTarget}'.");
            return 1;
        }

        string wsDir = Path.GetDirectoryName(wsFile)!;
        var parsedWs = MahoProjectFileParser.ParseWorkspace(File.ReadAllText(wsFile));
        string wsName = parsedWs.Name ?? Path.GetFileNameWithoutExtension(wsFile);

        if (TryFindEnclosingWorkspace(wsDir, wsFile, out string? parentWsPath, out string? parentWsName))
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: cannot set workspace '{wsName}' as root because it is nested by enclosing workspace '{parentWsName}' ({parentWsPath}).");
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
                    stdout.WriteLine($"Created '.gitignore' in '{wsDir}'.");
                }
            }
        }

        stdout.WriteLine($"Workspace '{wsName}' ({wsFile}) marked as root.");
        return 0;
    }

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
                        if ((targetWsFile is not null && string.Equals(fullMember, Path.GetFullPath(targetWsFile), StringComparison.OrdinalIgnoreCase)) ||
                            string.Equals(fullMember, Path.GetFullPath(targetDir), StringComparison.OrdinalIgnoreCase))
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

    private static bool ContainsWorkspaceFile(MiryoWorkspace workspace, string canonicalTargetWsFile)
    {
        foreach (var child in workspace.ChildWorkspaces)
        {
            if (string.Equals(Path.GetFullPath(child.WorkspaceFilePath), canonicalTargetWsFile, StringComparison.OrdinalIgnoreCase) ||
                ContainsWorkspaceFile(child, canonicalTargetWsFile))
                return true;
        }
        return false;
    }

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

        mahocArgs.Add("--color");
        mahocArgs.Add(useColors ? "always" : "never");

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
        stdout.WriteLine($"From: {fullTargetPath}");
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
                stderr.WriteLine($"{FormatError("error", useColors)}: input path not found: {fullTargetPath}");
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
                    stderr.WriteLine($"{FormatError("error", useColors)}: no project file ('.mhpr') found in '{fullTargetPath}'. Use --no-project to compile without a project file.");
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
                stderr.WriteLine($"{FormatError("error", useColors)}: input path not found: {fullTargetPath}");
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
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to load project '{projectFilePath}': {ex.Message}");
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

            // If there are referenced projects, build them first
            foreach (var refEntry in project.References)
            {
                string refPath = Path.IsPathRooted(refEntry.Path)
                    ? refEntry.Path
                    : Path.GetFullPath(Path.Combine(project.ProjectDirectory, refEntry.Path));

                if (!File.Exists(refPath) && !Directory.Exists(refPath))
                {
                    configurationTimer.Stop();
                    CompletePipelineStage(stdout, success: false, configurationTimer.Elapsed, useColors);
                    stdout.Flush();
                    stderr.WriteLine();
                    stderr.WriteLine("project:");
                    stderr.WriteLine($"{FormatError("error", useColors)}: referenced project not found: {refPath}");
                    stderr.Flush();
                    stdout.WriteLine();
                    stdout.WriteLine($"build {FormatFailed("failed", useColors)} in {FormatElapsed(buildTimer.Elapsed)}");
                    stdout.WriteLine();
                    stdout.WriteLine("errors: 1, warnings: 0");
                    stdout.Flush();

                    return 1;
                }

                var refArgs = new List<string> { refPath };

                if (colorMode is not null)
                {
                    refArgs.Add("--color");
                    refArgs.Add(colorMode);
                }

                int refExit = ExecuteBuild([.. refArgs], stdout, stderr, checkOnly, invocation, effectiveToolchain);

                if (refExit != 0)
                    return refExit;
            }

            if (project.EntryFile is not null)
            {
                mahocArgs.Add("--entry");
                mahocArgs.Add(project.EntryFile);
            }

            mahocArgs.Add($"--implicit-toplevel={(project.ImplicitTopLevel ? "true" : "false")}");

            if (project.WarningsAsErrors)
                mahocArgs.Add("--warnings-as-errors");

            foreach (var (aliasName, target) in project.GlobalAliases)
            {
                mahocArgs.Add("--alias");
                mahocArgs.Add($"{aliasName}={target}");
            }

            foreach (var refEntry in project.References)
            {
                string referencePath = Path.IsPathRooted(refEntry.Path)
                    ? refEntry.Path
                    : Path.GetFullPath(Path.Combine(project.ProjectDirectory, refEntry.Path));
                mahocArgs.Add("--reference-project");
                mahocArgs.Add(refEntry.Alias is not null ? $"{refEntry.Alias}={referencePath}" : referencePath);
            }

            foreach (string extraArg in project.CompilerArgs)
                mahocArgs.Add(extraArg);

            mahocArgs.Add("--project-name");
            mahocArgs.Add(project.ProjectName);
            mahocArgs.Add("--module-name");
            mahocArgs.Add(project.ModuleName);
            mahocArgs.Add("--project-directory");
            mahocArgs.Add(project.ProjectDirectory);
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
        var workspaceTimer = Stopwatch.StartNew();

        MiryoWorkspace workspace;
        try
        {
            workspace = MiryoBuildSystem.LoadWorkspace(workspaceFilePath, outputDir, profileName);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: failed to load workspace '{workspaceFilePath}': {ex.Message}");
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
        stdout.WriteLine($"From: {workspace.WorkspaceFilePath}");
        if (workspace.ChildWorkspaces.Count > 0)
        {
            stdout.WriteLine($"Target: {workspace.TargetDirectory}");
            stdout.WriteLine($"Bin: {workspace.BinDirectory}");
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
        int skippedCount = totalWorkspaceProjects - totalPlanCount;
        int succeededCount = 0;
        int failedCount = 0;
        int totalErrors = 0;
        int totalWarnings = 0;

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
                configError = $"Project directory not found: {project.ProjectDirectory}";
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
                projServer,
                projCompiler);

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
                    ? $"compiler errors in '{proj.ProjectFilePath}':"
                    : $"compiler warnings in '{proj.ProjectFilePath}':";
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

    private sealed class ProjectCompilationResult
    {
        public bool Success { get; init; }
        public TimeSpan CompileElapsed { get; init; }
        public int ExitCode { get; init; }
        public int ErrorCount { get; init; }
        public int WarningCount { get; init; }
        public string Output { get; init; } = "";
        public string Diagnostics { get; init; } = "";
        public bool LaterStagesNotImplemented { get; init; }
    }

    private static ProjectCompilationResult CompileProject(
        string mahocPath,
        MahoProject project,
        string outputDir,
        bool checkOnly,
        bool stopAtIl,
        bool useColors,
        string? serverPath,
        string? compilerPackagePath)
    {
        var mahocArgs = new List<string>
        {
            "--color",
            useColors ? "always" : "never"
        };

        if (checkOnly)
            mahocArgs.Add("--check");
        else if (stopAtIl)
            mahocArgs.Add("--emit-il");

        mahocArgs.Add("-o");
        mahocArgs.Add(outputDir);

        if (project.EntryFile is not null)
        {
            mahocArgs.Add("--entry");
            mahocArgs.Add(project.EntryFile);
        }

        mahocArgs.Add($"--implicit-toplevel={(project.ImplicitTopLevel ? "true" : "false")}");

        if (project.WarningsAsErrors)
            mahocArgs.Add("--warnings-as-errors");

        foreach (var (aliasName, target) in project.GlobalAliases)
        {
            mahocArgs.Add("--alias");
            mahocArgs.Add($"{aliasName}={target}");
        }

        foreach (var refEntry in project.References)
        {
            string referencePath = Path.IsPathRooted(refEntry.Path)
                ? refEntry.Path
                : Path.GetFullPath(Path.Combine(project.ProjectDirectory, refEntry.Path));
            mahocArgs.Add("--reference-project");
            mahocArgs.Add(refEntry.Alias is not null ? $"{refEntry.Alias}={referencePath}" : referencePath);
        }

        foreach (string extraArg in project.CompilerArgs)
            mahocArgs.Add(extraArg);

        mahocArgs.Add("--project-name");
        mahocArgs.Add(project.ProjectName);
        mahocArgs.Add("--module-name");
        mahocArgs.Add(project.ModuleName);
        mahocArgs.Add("--project-directory");
        mahocArgs.Add(project.ProjectDirectory);
        mahocArgs.Add("--source-paths-stdin");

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

        var psi = MiryoConfiguration.CreateProcessStartInfo(mahocPath, mahocArgs);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;

        string resultPipeName = $"miryo-result-{Guid.NewGuid():N}";
        psi.ArgumentList.Add("--result-pipe");
        psi.ArgumentList.Add(resultPipeName);

        var compileTimer = Stopwatch.StartNew();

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

        return new ProjectCompilationResult
        {
            Success = !hasErrors && process.ExitCode == 0,
            CompileElapsed = TimeSpan.FromTicks(elapsedTicks),
            ExitCode = process.ExitCode,
            ErrorCount = errorCount,
            WarningCount = warningCount,
            Output = compilerOutput,
            Diagnostics = diagnostics,
            LaterStagesNotImplemented = laterStagesNotImplemented
        };
    }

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

        var psi = MiryoConfiguration.CreateProcessStartInfo(mahocPath, invocation.Arguments);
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

        for (int i = 0; i < buildArgs.Length; i++)
        {
            if ((buildArgs[i] == "-p" || buildArgs[i] == "--project") && i + 1 < buildArgs.Length)
            {
                projectArg = buildArgs[i + 1];
                i++;
            }
            else if (buildArgs[i].StartsWith("--project=", StringComparison.OrdinalIgnoreCase))
            {
                projectArg = buildArgs[i][(buildArgs[i].IndexOf('=') + 1)..];
            }
            else if (!buildArgs[i].StartsWith('-') && targetPath is null)
            {
                targetPath = buildArgs[i];
            }
        }

        targetPath ??= Directory.GetCurrentDirectory();
        if (Directory.Exists(targetPath) || File.Exists(targetPath))
        {
            var wsOrProj = MiryoBuildSystem.FindWorkspaceOrProject(targetPath);
            if (wsOrProj is { IsWorkspace: true } wsInfo)
            {
                MiryoWorkspace ws;
                try
                {
                    ws = MiryoBuildSystem.LoadWorkspace(wsInfo.FilePath);
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: failed to load workspace '{wsInfo.FilePath}': {ex.Message}");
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
                        stderr.WriteLine($"{FormatError("error", useColors)}: workspace '{ws.Name}' contains multiple projects. Specify which project to run using '-p <project_name>'.");
                        return 1;
                    }

                    buildArgs = [.. buildArgs, "-p", projectArg];
                }
            }
        }

        int buildExit = ExecuteBuild(buildArgs, stdout, stderr, checkOnly: false, invocation: invocation, toolchain: toolchain);

        if (buildExit != 0)
            return buildExit;

        stderr.WriteLine($"{FormatError("error", useColors)}: run {FormatFailed("failed", useColors)}: Native code execution pipeline not implemented yet.");

        return 1;
    }

    private static int ExecuteTest(MiryoInvocation invocation, IToolchainManager toolchain, TextWriter stdout, TextWriter stderr)
    {
        stdout.WriteLine($"Running tests with toolchain v{invocation.TargetVersion}...");
        return ExecuteBuild(invocation.Arguments, stdout, stderr, checkOnly: true, invocation: invocation, toolchain: toolchain);
    }

    private static int ExecuteLs(MiryoInvocation invocation, IToolchainManager toolchain, TextWriter stdout, TextWriter stderr)
    {
        string? colorMode = invocation.ColorMode ?? ExtractColorMode(invocation.Arguments);
        bool useColors = ShouldUseColors(colorMode);
        string mahoHome = (toolchain as LocalToolchainManager)?.MahoHome ?? MahoPaths.GetMahoHome();

        bool stdio = false;
        bool jsonOutput = false;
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
                case "-h" or "--help" or "help":
                    showHelp = true;
                    break;
                case "--color" when i + 1 < invocation.Arguments.Length && !invocation.Arguments[i + 1].StartsWith('-'):
                    i++;
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    break;
                case "--config" when i + 1 < invocation.Arguments.Length:
                    i++;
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

        return ExecuteOneShotLsQuery(invocation.TargetVersion, mahoHome, positional, jsonOutput, useColors, stdout, stderr);
    }

    private static int RunLspStdioSession(string targetVersion, string mahoHome)
    {
        var watchedDirs = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        var watcherLock = new object();
        LspStdioHost? host = null;

        void EnsureDirectoryWatched(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                return;

            string fullDir = Path.GetFullPath(dir);
            lock (watcherLock)
            {
                if (watchedDirs.ContainsKey(fullDir))
                    return;

                try
                {
                    var watcher = new FileSystemWatcher(fullDir)
                    {
                        IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName,
                        EnableRaisingEvents = true
                    };

                    void OnFsChanged(object sender, FileSystemEventArgs e)
                    {
                        string ext = Path.GetExtension(e.FullPath);
                        if (!string.Equals(ext, ".mh", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(ext, ".mhpr", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(ext, ".mrws", StringComparison.OrdinalIgnoreCase))
                            return;

                        if (host is { } activeHost)
                            _ = Task.Run(() => activeHost.NotifyProjectChangedAsync());
                    }

                    watcher.Changed += OnFsChanged;
                    watcher.Created += OnFsChanged;
                    watcher.Deleted += OnFsChanged;
                    watcher.Renamed += (s, e) => OnFsChanged(s, e);
                    watchedDirs[fullDir] = watcher;
                }
                catch { }
            }
        }

        CompilerProjectContext? ResolveWithWatch(string filePath)
        {
            var ctx = ResolveProjectContextForFile(filePath, targetVersion);
            if (ctx is not null)
                EnsureDirectoryWatched(ctx.RootDirectory);
            else if (Path.GetDirectoryName(filePath) is { } dir)
                EnsureDirectoryWatched(dir);
            return ctx;
        }

        host = new LspStdioHost(
            targetVersion,
            mahoHome,
            ResolveWithWatch,
            Console.OpenStandardInput(),
            Console.OpenStandardOutput());

        try
        {
            return host.RunAsync().GetAwaiter().GetResult();
        }
        finally
        {
            lock (watcherLock)
            {
                foreach (var w in watchedDirs.Values)
                    w.Dispose();
                watchedDirs.Clear();
            }
        }
    }

    private static int ExecuteOneShotLsQuery(
        string targetVersion,
        string mahoHome,
        List<string> positional,
        bool jsonOutput,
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
            "symbols" or "document-symbols" => "textDocument/documentSymbol",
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
        string rootDir = ctx?.RootDirectory ?? (Path.GetDirectoryName(filePath) ?? Directory.GetCurrentDirectory());
        string projName = ctx?.ProjectName ?? Path.GetFileNameWithoutExtension(filePath);
        string modName = ctx?.ModuleName ?? projName;
        string[] sourcePaths = ctx?.SourcePaths ?? [filePath];
        var compOpts = ctx?.Options ?? new CompilerOptions
        {
            EntryFile = filePath,
            ImplicitTopLevel = true,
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
            CheckOnly: true);

        CompilerToolingResponse response = CompilerServerClient.QueryTooling(ctx?.TargetVersion ?? targetVersion, request, mahoHome);

        if (!response.Success)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: {response.Error ?? "tooling query failed."}");
            return 1;
        }

        var serializeOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        if (lspMethod == "tooling/analyze")
        {
            stdout.WriteLine(JsonSerializer.Serialize(response.Files ?? [], serializeOptions));
            return 0;
        }

        if (jsonOutput || response.Result is not null)
        {
            stdout.WriteLine(response.Result is { } elem
                ? JsonSerializer.Serialize(elem, serializeOptions)
                : "null");
            return 0;
        }

        stdout.WriteLine("null");
        return 0;
    }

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
                    var options = new CompilerOptions
                    {
                        EntryFile = proj.EntryFile,
                        ImplicitTopLevel = proj.ImplicitTopLevel,
                        RootDirectory = proj.ProjectDirectory,
                        ReferencedProjects = proj.ProjectsReferenced,
                        GlobalAliases = proj.GlobalAliases,
                        ProjectFilePath = proj.ProjectFilePath
                    };

                    return new CompilerProjectContext(
                        defaultVersion,
                        proj.ProjectName,
                        proj.ModuleName,
                        proj.ProjectDirectory,
                        proj.SourceFiles.ToArray(),
                        options);
                }

                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { }

        return null;
    }

    private static void PrintLsUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo ls [--stdio | <query> <file> [line column]] [options]");
        writer.WriteLine();
        writer.WriteLine("Modes:");
        writer.WriteLine("  --stdio                          Run LSP 3.17 JSON-RPC 2.0 server over stdin/stdout (routed through maho-server)");
        writer.WriteLine("  semantic-tokens <file>           Emit semantic highlighting tokens for <file>");
        writer.WriteLine("  hover <file> <line> <col>        Inspect symbol hover details at 1-based position");
        writer.WriteLine("  definition <file> <line> <col>   Resolve go-to-definition location");
        writer.WriteLine("  references <file> <line> <col>   Find all symbol references across the project");
        writer.WriteLine("  symbols <file>                   List hierarchical document outline symbols");
        writer.WriteLine("  completion <file> <line> <col>   List completions at position");
        writer.WriteLine("  signature <file> <line> <col>    Inspect call signature help at position");
        writer.WriteLine("  diagnostics <file>               Emit project diagnostics as JSON");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --json                           Force JSON formatted output");
        writer.WriteLine("  --color <mode>                   Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  -h, --help                       Show this help text");
    }

    private static int ExecuteTool(
        MiryoInvocation invocation,
        IToolchainManager toolchain,
        TextWriter stdout,
        TextWriter stderr,
        IToolchainRepository? repository = null)
    {
        string? colorMode = invocation.ColorMode;
        string? sub = null;
        string? targetArg = null;
        var fromSources = new List<string>();
        string? destRoot = null;
        string? requestedVersion = invocation.Properties.TryGetValue("v", out string? propV) ? propV : null;
        string? platformRid = null;
        string? configPath = null;
        bool availableOnly = false;
        bool buildFromSource = false;
        bool noDeps = false;
        bool force = false;
        bool showHelp = false;

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];

            switch (arg)
            {
                case "--color" when i + 1 < invocation.Arguments.Length && !invocation.Arguments[i + 1].StartsWith('-'):
                    colorMode = invocation.Arguments[++i].ToLowerInvariant();
                    break;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                case "--from" or "--repo" when i + 1 < invocation.Arguments.Length:
                    foreach (string s in invocation.Arguments[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        fromSources.Add(s);
                    break;
                case string f when f.StartsWith("--from=", StringComparison.OrdinalIgnoreCase) || f.StartsWith("--repo=", StringComparison.OrdinalIgnoreCase):
                    foreach (string s in f[(f.IndexOf('=') + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        fromSources.Add(s);
                    break;
                case "--to" or "--dest" or "--root" when i + 1 < invocation.Arguments.Length:
                    destRoot = invocation.Arguments[++i];
                    break;
                case "--version" when i + 1 < invocation.Arguments.Length:
                    requestedVersion = invocation.Arguments[++i];
                    break;
                case "--platform" when i + 1 < invocation.Arguments.Length:
                    platformRid = invocation.Arguments[++i];
                    break;
                case "--config" when i + 1 < invocation.Arguments.Length:
                    configPath = invocation.Arguments[++i];
                    break;
                case "--available":
                    availableOnly = true;
                    break;
                case "--build-from-source":
                    buildFromSource = true;
                    break;
                case "--no-deps":
                    noDeps = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "-h" or "--help":
                    showHelp = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        bool errColors = ShouldUseColors(colorMode);
                        stderr.WriteLine($"{FormatError("error", errColors)}: unknown option '{arg}' for 'miryo tool'.");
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
            PrintToolUsage(stdout);
            return 0;
        }

        sub ??= "list";
        MiryoConfiguration config = MiryoConfiguration.Load(configPath);
        var effectiveToolchain = destRoot is not null
            ? new LocalToolchainManager(destRoot, config)
            : (configPath is not null ? new LocalToolchainManager(config: config) : toolchain);
        repository ??= new ToolchainRepository();

        switch (sub)
        {
            case "list":
                if (availableOnly)
                {
                    var repoSources = config.ResolveRepositorySources(fromSources, targetArg);
                    if (repoSources.Count == 0)
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: no repository URL or path configured. Pass '--from <url|path>' or configure [repositories] default_url in miryo.config.");
                        return 1;
                    }

                    try
                    {
                        var packages = repository.ListAvailable(repoSources, requestedVersion);
                        stdout.WriteLine($"Available packages from {repoSources.Count} source(s):");
                        foreach (var pkg in packages)
                        {
                            string srcSuffix = !string.IsNullOrWhiteSpace(pkg.Source) ? $" ({pkg.Source})" : string.Empty;
                            stdout.WriteLine($"  - {pkg.Id} v{pkg.Version} ({pkg.Kind}) [{string.Join(", ", pkg.Platforms)}]{srcSuffix}");
                        }
                        return 0;
                    }
                    catch (Exception ex)
                    {
                        stderr.WriteLine($"{FormatError("error", useColors)}: failed to list repository packages: {ex.Message}");
                        return 1;
                    }
                }

                stdout.WriteLine($"Active toolchain: v{effectiveToolchain.ActiveVersion}");
                if (effectiveToolchain is LocalToolchainManager localMgr && localMgr.ToolchainRoot is not null)
                    stdout.WriteLine($"Toolchain root: {localMgr.ToolchainRoot}");
                stdout.WriteLine("Installed versions:");

                foreach (string v in effectiveToolchain.InstalledVersions)
                {
                    string marker = v == effectiveToolchain.ActiveVersion ? " (active)" : "";
                    stdout.WriteLine($"  - v{v}{marker}");
                }

                return 0;

            case "install" or "update":
                string component = targetArg ?? (sub == "update" ? "all" : string.Empty);
                if (string.IsNullOrWhiteSpace(component))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: missing component name. Usage: miryo tool {sub} <component|all> [--from <url|path>] [--to <dir>]");
                    return 1;
                }

                var resolvedRepos = config.ResolveRepositorySources(fromSources, component);
                if (resolvedRepos.Count == 0)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: no repository URL or path configured. Pass '--from <url|path>' or configure [repositories] default_url in miryo.config.");
                    return 1;
                }

                string? destination = destRoot ?? (effectiveToolchain as LocalToolchainManager)?.ToolchainRoot;
                if (string.IsNullOrWhiteSpace(destination))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: no target toolchain destination specified. Pass '--to <dir>' or configure toolchain_root in miryo.config.");
                    return 1;
                }

                bool verifyChecksums = config.GetBool("toolchain", "verify_checksums", defaultValue: true);
                var installReq = new ToolchainInstallRequest(
                    ComponentOrBundle: component,
                    SourceUrlOrPath: resolvedRepos[0],
                    DestinationRoot: Path.GetFullPath(destination),
                    RequestedVersion: requestedVersion,
                    PlatformRid: platformRid,
                    ForceBuildFromSource: buildFromSource,
                    VerifyChecksums: verifyChecksums,
                    IncludeDependencies: !noDeps,
                    Force: force,
                    AdditionalSources: resolvedRepos.Skip(1).ToList());

                var result = repository.Install(installReq, stdout);
                if (!result.Success)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: {result.ErrorMessage ?? "toolchain installation failed."}");
                    return 1;
                }

                stdout.WriteLine($"Installed [{string.Join(", ", result.InstalledComponents)}] v{result.Version} into '{Path.GetFullPath(destination)}'.");

                if (!string.IsNullOrWhiteSpace(result.StagedMiryoUpdatePath))
                    return LaunchMiryoUpdater(result.StagedMiryoUpdatePath, result.Version, useColors, stdout, stderr);

                return 0;

            case "uninstall":
                if (string.IsNullOrWhiteSpace(targetArg))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: missing component name. Usage: miryo tool uninstall <component|all> [--version <ver>] [--root <dir>]");
                    return 1;
                }

                string? uninstallRoot = destRoot ?? (effectiveToolchain as LocalToolchainManager)?.ToolchainRoot;
                if (string.IsNullOrWhiteSpace(uninstallRoot))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: no toolchain root specified. Pass '--root <dir>' or configure toolchain_root.");
                    return 1;
                }

                string normVer = MahoPaths.NormalizeVersion(requestedVersion ?? effectiveToolchain.ActiveVersion);
                string mahoSubRoot = Directory.Exists(Path.Combine(uninstallRoot, "maho")) ? Path.Combine(uninstallRoot, "maho") : uninstallRoot;
                string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";

                if (string.Equals(targetArg, "all", StringComparison.OrdinalIgnoreCase))
                {
                    string tDir = MahoPaths.GetToolDir(normVer, mahoSubRoot);
                    string cDir = MahoPaths.GetCompilerDir(normVer, mahoSubRoot);
                    if (Directory.Exists(tDir)) Directory.Delete(tDir, true);
                    if (Directory.Exists(cDir)) Directory.Delete(cDir, true);
                    stdout.WriteLine($"Uninstalled toolchain v{normVer} from '{uninstallRoot}'.");
                    return 0;
                }

                if (string.Equals(targetArg, "compiler", StringComparison.OrdinalIgnoreCase))
                {
                    string cDir = MahoPaths.GetCompilerDir(normVer, mahoSubRoot);
                    if (Directory.Exists(cDir)) Directory.Delete(cDir, true);
                    stdout.WriteLine($"Uninstalled compiler v{normVer}.");
                    return 0;
                }

                string toolBinary = Path.Combine(MahoPaths.GetToolDir(normVer, mahoSubRoot), targetArg + exeExt);
                string toolDll = Path.Combine(MahoPaths.GetToolDir(normVer, mahoSubRoot), targetArg + ".dll");
                if (File.Exists(toolBinary)) File.Delete(toolBinary);
                if (File.Exists(toolDll)) File.Delete(toolDll);
                stdout.WriteLine($"Uninstalled '{targetArg}' (v{normVer}).");
                return 0;

            case "use":
                if (string.IsNullOrWhiteSpace(targetArg))
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: missing version. Usage: miryo tool use <version> [--root <dir>]");
                    return 1;
                }

                try
                {
                    effectiveToolchain.SetActiveVersion(targetArg);
                    stdout.WriteLine($"Active toolchain set to v{MahoPaths.NormalizeVersion(targetArg)}.");
                    return 0;
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: {ex.Message}");
                    return 1;
                }

            case "doctor":
                string activeVer = requestedVersion is not null
                    ? MahoPaths.NormalizeVersion(requestedVersion)
                    : effectiveToolchain.ActiveVersion;
                var (mahocExe, serverExe, compilerDir) = ResolveCompilerToolchain(activeVer, config, effectiveToolchain);
                string? smExe = effectiveToolchain.FindTool("server-manager", activeVer) ?? config.FindTool("server_manager");

                var configuredRepos = config.ResolveRepositorySources();
                stdout.WriteLine($"Miryo version:      {VersionString}");
                stdout.WriteLine($"Config file:        {config.ConfigFilePath ?? "(built-in defaults)"}");
                stdout.WriteLine($"Default repository: {configuredRepos.FirstOrDefault() ?? "(none)"}");
                if (configuredRepos.Count > 1)
                    stdout.WriteLine($"Repositories:       {string.Join(", ", configuredRepos)}");
                stdout.WriteLine($"Active toolchain:   v{activeVer}");
                stdout.WriteLine($"Toolchain root:     {(effectiveToolchain as LocalToolchainManager)?.ToolchainRoot ?? "(not set; using path/config)"}");
                stdout.WriteLine($"mahoc:              {mahocExe ?? "(not found)"}");
                stdout.WriteLine($"maho-server:        {serverExe ?? "(not found)"}");
                stdout.WriteLine($"compiler package:   {compilerDir ?? "(not found)"}");
                stdout.WriteLine($"server-manager:     {smExe ?? "(not found)"}");
                stdout.WriteLine($"clang:              {config.FindTool("llvm_clang") ?? "(not found)"}");
                stdout.WriteLine($"opt:                {config.FindTool("llvm_opt") ?? "(not found)"}");
                return mahocExe is not null ? 0 : 1;

            case "shims" or "update-shims":
                effectiveToolchain.UpdateShims(requestedVersion ?? invocation.TargetVersion);
                stdout.WriteLine($"Updated shims for v{MahoPaths.NormalizeVersion(requestedVersion ?? invocation.TargetVersion)}.");

                return 0;

            default:
                stderr.WriteLine($"{FormatError("error", useColors)}: unknown tool command '{sub}'. Expected 'list', 'install', 'update', 'uninstall', 'use', 'doctor', or 'update-shims'.");
                return 1;
        }
    }

    private static int ExecuteUpdate(
        MiryoInvocation invocation,
        IToolchainManager toolchain,
        TextWriter stdout,
        TextWriter stderr,
        IToolchainRepository? repository = null)
    {
        string? stagedPath = null;
        var fromSources = new List<string>();
        string? configPath = null;
        string? colorMode = invocation.ColorMode;

        for (int i = 0; i < invocation.Arguments.Length; i++)
        {
            string arg = invocation.Arguments[i];

            if (arg == "--source" && i + 1 < invocation.Arguments.Length)
                stagedPath = invocation.Arguments[++i];
            else if ((arg == "--from" || arg == "--repo") && i + 1 < invocation.Arguments.Length)
            {
                foreach (string s in invocation.Arguments[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    fromSources.Add(s);
            }
            else if (arg.StartsWith("--from=", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("--repo=", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string s in arg[(arg.IndexOf('=') + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    fromSources.Add(s);
            }
            else if (arg == "--config" && i + 1 < invocation.Arguments.Length)
                configPath = invocation.Arguments[++i];
            else if (arg == "--color" && i + 1 < invocation.Arguments.Length && !invocation.Arguments[i + 1].StartsWith('-'))
                colorMode = invocation.Arguments[++i].ToLowerInvariant();
            else if (arg == "--color")
                colorMode = "always";
            else if (arg.StartsWith("--color=", StringComparison.OrdinalIgnoreCase))
                colorMode = arg[(arg.IndexOf('=') + 1)..].ToLowerInvariant();
        }

        bool useColors = ShouldUseColors(colorMode);

        if (stagedPath is not null)
        {
            if (!File.Exists(stagedPath))
            {
                stdout.WriteLine($"miryo is up to date (version {VersionString}).");
                return 0;
            }
            return LaunchMiryoUpdater(stagedPath, invocation.TargetVersion, useColors, stdout, stderr);
        }

        if (fromSources.Count > 0)
        {
            var config = MiryoConfiguration.Load(configPath);
            var repoUrlsOrPaths = config.ResolveRepositorySources(fromSources, "miryo");
            if (repoUrlsOrPaths.Count > 0)
            {
                string currentExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "miryo");
                string exeDir = Path.GetDirectoryName(Path.GetFullPath(currentExe))!;
                string installRoot = string.Equals(Path.GetFileName(exeDir), "miryo", StringComparison.OrdinalIgnoreCase)
                    ? (Path.GetDirectoryName(exeDir) ?? exeDir)
                    : exeDir;

                repository ??= new ToolchainRepository();
                var res = repository.Install(new ToolchainInstallRequest(
                    ComponentOrBundle: "miryo",
                    SourceUrlOrPath: repoUrlsOrPaths[0],
                    DestinationRoot: installRoot,
                    VerifyChecksums: config.GetBool("toolchain", "verify_checksums", defaultValue: true),
                    IncludeDependencies: false,
                    AdditionalSources: repoUrlsOrPaths.Skip(1).ToList()), stdout);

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
        }

        stdout.WriteLine($"miryo is up to date (version {VersionString}).");
        return 0;
    }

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
            "--pipe-handle", clientHandle,
            "--target", currentExe,
            "--source", stagedPath,
            "--version", targetVersion,
            "--color", useColors ? "always" : "never"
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

    private static int ExecuteCompilerServer(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        MiryoInvocation? invocation = null,
        IToolchainManager? toolchain = null)
    {
        string? colorMode = invocation?.ColorMode;
        string? sub = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--color" && i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                colorMode = args[++i].ToLowerInvariant();
            else if (arg == "--color")
                colorMode = "always";
            else if (arg.StartsWith("--color=", StringComparison.OrdinalIgnoreCase))
                colorMode = arg[(arg.IndexOf('=') + 1)..].ToLowerInvariant();
            else if (!arg.StartsWith('-') && sub is null)
                sub = arg.ToLowerInvariant();
        }

        bool useColors = ShouldUseColors(colorMode);

        if (sub != "shutdown")
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: invalid arguments for compiler-server. Usage: miryo compiler-server shutdown [--color <mode>]");
            return 1;
        }

        string? serverManager = toolchain?.FindTool("server-manager") ?? MahoPaths.FindServerManager();
        if (serverManager is null)
        {
            stderr.WriteLine($"{FormatError("error", useColors)}: could not locate 'server-manager' executable in server directory.");
            return 1;
        }

        var smArgs = new List<string> { "shutdown" };
        if (!string.IsNullOrEmpty(colorMode))
        {
            smArgs.Add("--color");
            smArgs.Add(colorMode);
        }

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

        string outText = process.StandardOutput.ReadToEnd();
        string errText = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (!string.IsNullOrWhiteSpace(outText))
            stdout.Write(outText);
        if (!string.IsNullOrWhiteSpace(errText))
            stderr.Write(errText);

        return process.ExitCode;
    }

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
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        colorMode = args[++i].ToLowerInvariant();
                    else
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
        if (wsOrProj is { IsWorkspace: true } wsInfo)
        {
            try
            {
                var ws = MiryoBuildSystem.LoadWorkspace(wsInfo.FilePath);
                int wsCleanedCount = 0;
                var cleanedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                void TryClean(string dir)
                {
                    if (Directory.Exists(dir) && cleanedDirs.Add(dir))
                    {
                        try
                        {
                            Directory.Delete(dir, true);
                            wsCleanedCount++;
                        }
                        catch (Exception ex)
                        {
                            stderr.WriteLine($"{FormatError("error", useColors)}: failed to delete '{dir}': {ex.Message}");
                        }
                    }
                }

                TryClean(ws.TargetDirectory);

                foreach (var proj in ws.Projects)
                {
                    TryClean(Path.Combine(proj.ProjectDirectory, "target"));
                    TryClean(Path.Combine(proj.ProjectDirectory, "bin"));
                    TryClean(Path.Combine(proj.ProjectDirectory, "obj"));
                }

                stdout.WriteLine($"cleaned {wsCleanedCount} build artifact directories.");
                return 0;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"{FormatError("error", useColors)}: failed to clean workspace: {ex.Message}");
                return 1;
            }
        }

        string cleanBaseDir = Directory.Exists(targetDir) ? targetDir : (Path.GetDirectoryName(targetDir) ?? targetDir);
        string[] cleanTargets = ["target", "bin", "obj"];
        int cleanedCount = 0;

        foreach (string target in cleanTargets)
        {
            string dir = Path.Combine(cleanBaseDir, target);

            if (Directory.Exists(dir))
            {
                try
                {
                    Directory.Delete(dir, true);
                    cleanedCount++;
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"{FormatError("error", useColors)}: failed to delete '{dir}': {ex.Message}");
                }
            }
        }

        stdout.WriteLine($"cleaned {cleanedCount} build artifact directories.");
        return 0;
    }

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
        writer.WriteLine("  compile [flags]          Directly invoke the compiler (mahoc)");
        writer.WriteLine("  run [path]               Build and execute the program");
        writer.WriteLine("  test [path]              Run test suite for project or directory");
        writer.WriteLine("  ls [options]             Start LSP (--stdio) or query language server via maho-server");
        writer.WriteLine("  tool [sub]               Manage toolchain components (list, install, update, uninstall, use, doctor)");
        writer.WriteLine("  update [options]         Self-update miryo toolchain manager");
        writer.WriteLine("  clean [path]             Remove build artifact directories (target/, bin/, obj/)");
        writer.WriteLine("  compiler-server shutdown Stop all compiler daemons owned by this user");
        writer.WriteLine();
        writer.WriteLine("Properties:");
        writer.WriteLine("  [v: <version>]           Specify target major.minor toolchain version (e.g. [v: 0.2])");
        writer.WriteLine();
        writer.WriteLine("General Options:");
        writer.WriteLine("  --config <path>          Specify manager configuration file (default: miryo.config)");
        writer.WriteLine("  --color <mode>           Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  -v, --version            Show Miryo version");
        writer.WriteLine("  -h, --help               Show this help message");
    }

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
        writer.WriteLine("  --path <dir>             Create project or workspace under <dir>");
        writer.WriteLine("  --add-gitignore          Generate .gitignore even inside a workspace or non-root project");
        writer.WriteLine("  --template <name>        Use a named template pack from miryo.config ([templates.<name>])");
        writer.WriteLine("  --config <path>          Specify configuration file for project templates");
        writer.WriteLine("  --color <mode>           Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  -h, --help               Show this help text");
    }

    private static void PrintWorkspaceUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo workspace <subcommand> [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  setroot [path]           Mark an existing workspace as root (fails if nested by another workspace)");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --add-gitignore          Create .gitignore in workspace directory if it does not exist");
        writer.WriteLine("  --config <path>          Specify configuration file for templates");
        writer.WriteLine("  --color <mode>           Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  -h, --help               Show this help text");
    }

    private static void PrintToolUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo tool <subcommand> [options]");
        writer.WriteLine();
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  list [--available]       List installed toolchain versions or available repository packages");
        writer.WriteLine("  install <comp|all>       Install a single component (mahoc, compiler, etc.) or full 'all' bundle");
        writer.WriteLine("  update [comp|all]        Update installed component(s) or full bundle from repository");
        writer.WriteLine("  uninstall <comp|all>     Remove installed component(s) for a version");
        writer.WriteLine("  use <version>            Switch active toolchain version and update shims");
        writer.WriteLine("  doctor                   Inspect and verify toolchain paths and external tools");
        writer.WriteLine("  update-shims             Regenerate shims for the active or target version");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --from, --repo <src>     Repository URL or local path (default from miryo.config)");
        writer.WriteLine("  --to, --dest <dir>       Destination directory for toolchain installation");
        writer.WriteLine("  --version <ver>          Target package or toolchain version");
        writer.WriteLine("  --platform <rid>         Target platform RID (e.g. linux-x64, win-x64)");
        writer.WriteLine("  --build-from-source      Force building from toolchain.build.json source manifest");
        writer.WriteLine("  --no-deps                Skip installing component dependencies");
        writer.WriteLine("  --config <path>          Specify manager configuration file");
        writer.WriteLine("  --color <mode>           Control ANSI colored output (auto, always, never)");
        writer.WriteLine("  -h, --help               Show this help text");
    }

    private static void PrintBuildUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: miryo build [path] [options]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  -p, --project <name>    Build only the specified project and its dependencies");
        writer.WriteLine("  -w, --workspace <name>  Build all projects within a specific nested workspace");
        writer.WriteLine("  --profile <name>        Apply a named profile from .mrws Profiles");
        writer.WriteLine("  --all                   Build all projects in the workspace");
        writer.WriteLine("  --exclude <name>        Exclude specific projects from being built");
        writer.WriteLine("  -np, --no-project       Compile directory source files without requiring a .mhpr file");
        writer.WriteLine("  --stop-at-il            Compile up to Maho Intermediate Language (IL) and halt");
        writer.WriteLine("  --check                 Verify syntax and semantics without code generation");
        writer.WriteLine("  -o, --output <dir>      Set output directory destination");
        writer.WriteLine("  --color <mode>          Control ANSI colored diagnostics (auto, always, never)");
        writer.WriteLine("  --config <path>         Specify toolchain configuration file (default: miryo.config)");
        writer.WriteLine("  -h, --help              Show this help text");
    }

    private const string AnsiReset = "\u001b[0m";
    private const string AnsiRed = "\u001b[31;1m";
    private const string AnsiGreen = "\u001b[32;1m";
    private const string AnsiYellow = "\u001b[33;1m";

    private static bool ShouldUseColors(string? colorMode) => colorMode switch
    {
        "never" or "false" or "off" => false,
        "always" or "true" or "on" => true,
        "auto" => (!Console.IsOutputRedirected || !Console.IsErrorRedirected) &&
                  Environment.GetEnvironmentVariable("NO_COLOR") == null,
        _ => Environment.GetEnvironmentVariable("NO_COLOR") == null
    };

    private static string FormatSuccess(string text, bool useColors) => useColors ? $"{AnsiGreen}{text}{AnsiReset}" : text;
    private static string FormatFailed(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;
    private static string FormatError(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;

    private static string FormatStatus(bool success, bool useColors)
    {
        string text = success ? "succeeded" : "failed";
        return success ? FormatSuccess(text, useColors) : FormatFailed(text, useColors);
    }

    private static void StartPipelineStage(TextWriter writer, string stage)
    {
        const int ColumnWidth = 42;
        string paddedStage = stage.PadRight(ColumnWidth);
        writer.Write(paddedStage);
        writer.Flush();
    }

    private static void CompletePipelineStage(TextWriter writer, bool success, TimeSpan elapsed, bool useColors)
    {
        string status = success
            ? FormatSuccess("succeeded", useColors)
            : $"{FormatFailed("failed", useColors)}   ";
        writer.WriteLine($"{status} | {FormatElapsed(elapsed)}");
        writer.Flush();
    }
}
