using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Miryo;

/// <summary>
/// Represents the parsed INI-style configuration for the Miryo manager itself,
/// controlling toolchain discovery paths, repositories, build defaults, and project/workspace templates.
/// </summary>
public sealed class MiryoConfiguration
{
    private sealed record ConfigEntry(ConfigValue Value, string SourceDirectory);

    private readonly Dictionary<string, Dictionary<string, ConfigEntry>> sections = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Directory where the highest-priority configuration file was loaded from, or base directory. </summary>
    public string ConfigDirectory { get; private set; }

    /// <summary> Explicit file path of the highest-priority config loaded from disk, or null. </summary>
    public string? ConfigFilePath { get; private set; }

    /// <summary> Whether at least one configuration file was loaded from disk. </summary>
    public bool IsLoadedFromDisk { get; private set; }

    /// <summary> Informative warning message if a configuration file was not found and defaults are being used. </summary>
    public string? LoadWarning { get; private set; }

    /// <summary>
    /// Initializes a new <see cref="MiryoConfiguration"/> with metadata describing where it was loaded from.
    /// </summary>
    /// <param name="configDirectory">Directory of the highest-priority configuration file or base directory.</param>
    /// <param name="configFilePath">Explicit path of the highest-priority loaded config file, if any.</param>
    /// <param name="isLoadedFromDisk">Whether at least one configuration file was loaded from disk.</param>
    /// <param name="loadWarning">Optional warning produced while loading configuration.</param>
    public MiryoConfiguration(
        string configDirectory,
        string? configFilePath = null,
        bool isLoadedFromDisk = false,
        string? loadWarning = null)
    {
        ConfigDirectory = configDirectory;
        ConfigFilePath = configFilePath;
        IsLoadedFromDisk = isLoadedFromDisk;
        LoadWarning = loadWarning;
    }

    /// <summary> Creates the built-in default configuration. </summary>
    public static MiryoConfiguration CreateDefault(
        string? baseDir = null,
        bool isLoadedFromDisk = false,
        string? loadWarning = null)
    {
        string dir = baseDir ?? AppContext.BaseDirectory;
        var config = new MiryoConfiguration(dir, configFilePath: null, isLoadedFromDisk: isLoadedFromDisk, loadWarning: loadWarning);

        config.SetRaw("toolchain", "default_version", new ConfigValue.StringLiteral("0.2"), dir);
        config.SetRaw("toolchain", "channel", new ConfigValue.StringLiteral("stable"), dir);
        config.SetRaw("toolchain", "verify_checksums", new ConfigValue.StringLiteral("true"), dir);
        config.SetRaw("toolchain", "allow_colocated_tool_binaries", new ConfigValue.StringLiteral("false"), dir);

        config.SetRaw("repositories", "default_url", new ConfigValue.StringLiteral("https://github.com/Luserus/maho/releases"), dir);
        config.SetRaw("repositories", "github", new ConfigValue.StringLiteral("https://github.com/Luserus/maho/releases"), dir);

        config.SetRaw("tools", "mahoc", new ConfigValue.ArrayValue([
            "{toolchain_root}/tools/{version}/mahoc{exe_ext}",
            "../maho/tools/{version}/mahoc{exe_ext}",
            "../maho/shims/mahoc{exe_ext}",
            "mahoc"
        ]), dir);
        config.SetRaw("tools", "mahoc_server", new ConfigValue.ArrayValue([
            "{toolchain_root}/tools/{version}/maho-server{exe_ext}",
            "../maho/tools/{version}/maho-server{exe_ext}",
            "../maho/shims/maho-server{exe_ext}",
            "maho-server"
        ]), dir);
        config.SetRaw("tools", "mahoc_compiler", new ConfigValue.ArrayValue([
            "{toolchain_root}/compiler/{version}",
            "../maho/compiler/{version}",
            "./compiler/{version}"
        ]), dir);
        config.SetRaw("tools", "server_manager", new ConfigValue.ArrayValue([
            "{toolchain_root}/server/server-manager{exe_ext}",
            "../maho/server/server-manager{exe_ext}",
            "server-manager"
        ]), dir);
        config.SetRaw("tools", "il2llvmir", new ConfigValue.ArrayValue(["./il2llvmir", "il2llvmir"]), dir);
        config.SetRaw("tools", "llvm_opt", new ConfigValue.ArrayValue(["opt", "/usr/bin/opt"]), dir);
        config.SetRaw("tools", "llvm_clang", new ConfigValue.ArrayValue(["clang", "/usr/bin/clang"]), dir);

        config.SetRaw("build", "default_target_dir", new ConfigValue.StringLiteral("target"), dir);
        config.SetRaw("build", "default_bin_dir", new ConfigValue.StringLiteral("bin"), dir);
        config.SetRaw("build", "use_compiler_server", new ConfigValue.StringLiteral("true"), dir);

        config.SetRaw("templates", "bin_template", new ConfigValue.StringLiteral(
            "Name: \"{project_name}\"\nOutputType: bin\nEntryFile: \"src/Program.mh\"\nImplicitTopLevel: true\n"), dir);
        config.SetRaw("templates", "lib_template", new ConfigValue.StringLiteral(
            "Name: \"{project_name}\"\nOutputType: lib\nEntryFile: \"src/Lib.mh\"\nImplicitTopLevel: false\n"), dir);
        config.SetRaw("templates", "bin_source_path", new ConfigValue.StringLiteral("src/Program.mh"), dir);
        config.SetRaw("templates", "bin_source", new ConfigValue.StringLiteral("println(\"Hello from {project_name}!\");\n"), dir);
        config.SetRaw("templates", "lib_source_path", new ConfigValue.StringLiteral("src/Lib.mh"), dir);
        config.SetRaw("templates", "lib_source", new ConfigValue.StringLiteral("public struct {module_name};\n"), dir);
        config.SetRaw("templates", "workspace_template", new ConfigValue.StringLiteral(
            "Name: \"{workspace_name}\"\nVersion: \"0.1.0\"\nToolchainVersion: \"{toolchain_version}\"\n\nMembers: []\n"), dir);
        config.SetRaw("templates", "workspace_root_template", new ConfigValue.StringLiteral(
            "Name: \"{workspace_name}\"\nRoot: true\nVersion: \"0.1.0\"\nToolchainVersion: \"{toolchain_version}\"\n\nMembers: []\nTargetDirectory: \"target\"\nBinDirectory: \"bin\"\n"), dir);
        config.SetRaw("templates", "gitignore", new ConfigValue.StringLiteral("target/\nbin/\nobj/\n"), dir);

        return config;
    }

    /// <summary>
    /// Loads and layers Miryo manager configuration in ascending precedence:
    /// 1. Built-in defaults
    /// 2. Colocated miryo.config beside the miryo executable
    /// 3. Optional CWD ./miryo.config (if distinct from exeDir)
    /// 4. Explicit --config &lt;path&gt; (highest priority)
    /// </summary>
    public static MiryoConfiguration Load(string? explicitConfigPath = null)
    {
        string exeDir = AppContext.BaseDirectory;
        var config = CreateDefault(exeDir, isLoadedFromDisk: false);

        string exeConfig = Path.GetFullPath(Path.Combine(exeDir, "miryo.config"));
        if (File.Exists(exeConfig))
            config.MergeFile(exeConfig);

        string cwd = Directory.GetCurrentDirectory();
        string cwdConfig = Path.GetFullPath(Path.Combine(cwd, "miryo.config"));
        if (File.Exists(cwdConfig) && !string.Equals(cwdConfig, exeConfig, StringComparison.OrdinalIgnoreCase))
            config.MergeFile(cwdConfig);

        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
        {
            string fullPath = Path.GetFullPath(explicitConfigPath);
            if (File.Exists(fullPath))
            {
                config.MergeFile(fullPath);
                config.LoadWarning = null;
                return config;
            }

            config.LoadWarning = $"Configuration file '{explicitConfigPath}' not found. Using default built-in template.";
            return config;
        }

        if (!config.IsLoadedFromDisk)
            config.LoadWarning = "Configuration file not found. Using default built-in template.";

        return config;
    }

    /// <summary> Parses INI-style configuration text layered on top of built-in defaults. </summary>
    public static MiryoConfiguration Parse(string content, string configDirectory, string? configFilePath = null, bool isLoadedFromDisk = true)
    {
        var config = CreateDefault(configDirectory, isLoadedFromDisk: isLoadedFromDisk);
        config.ConfigDirectory = configDirectory;
        config.ConfigFilePath = configFilePath;
        var parser = new ConfigParser(content);
        parser.ParseInto(config, configDirectory);
        return config;
    }

    /// <summary> Reads an INI-style configuration file from disk and merges its entries into this instance. </summary>
    private void MergeFile(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        string dir = Path.GetDirectoryName(fullPath)!;
        string content = File.ReadAllText(fullPath);
        var parser = new ConfigParser(content);
        parser.ParseInto(this, dir);
        ConfigDirectory = dir;
        ConfigFilePath = fullPath;
        IsLoadedFromDisk = true;
    }

    /// <summary>
    /// Stores a raw <see cref="ConfigValue"/> in the specified section and key, recording its source directory.
    /// </summary>
    /// <param name="section">Configuration section name (case-insensitive).</param>
    /// <param name="key">Configuration key name (case-insensitive).</param>
    /// <param name="value">Parsed configuration value.</param>
    /// <param name="sourceDirectory">Optional directory used as the base for relative paths in this entry.</param>
    public void SetRaw(string section, string key, ConfigValue value, string? sourceDirectory = null)
    {
        if (!sections.TryGetValue(section, out var dict))
        {
            dict = new Dictionary<string, ConfigEntry>(StringComparer.OrdinalIgnoreCase);
            sections[section] = dict;
        }
        dict[key] = new ConfigEntry(value, sourceDirectory ?? ConfigDirectory);
    }

    /// <summary> Returns the raw <see cref="ConfigValue"/> for <paramref name="section"/> and <paramref name="key"/>, or <c>null</c> if absent. </summary>
    public ConfigValue? GetRaw(string section, string key)
    {
        if (sections.TryGetValue(section, out var dict) && dict.TryGetValue(key, out var entry))
            return entry.Value;
        return null;
    }

    /// <summary> Returns the internal entry (value and source directory) for <paramref name="section"/> and <paramref name="key"/>, or <c>null</c>. </summary>
    private ConfigEntry? GetEntry(string section, string key)
    {
        if (sections.TryGetValue(section, out var dict) && dict.TryGetValue(key, out var entry))
            return entry;
        return null;
    }

    /// <summary> Returns a case-insensitive copy of all key-value entries in <paramref name="section"/>. </summary>
    public IReadOnlyDictionary<string, ConfigValue> GetSection(string section)
    {
        if (!sections.TryGetValue(section, out var dict))
            return new Dictionary<string, ConfigValue>(StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<string, ConfigValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, entry) in dict)
            result[k] = entry.Value;
        return result;
    }

    /// <summary> Evaluates the entry in <paramref name="section"/> and <paramref name="key"/> as an interpolated string, or <c>null</c> if absent. </summary>
    public string? GetString(string section, string key, IReadOnlyDictionary<string, string>? variables = null)
    {
        var raw = GetRaw(section, key);
        return raw?.EvaluateString(variables ?? new Dictionary<string, string>());
    }

    /// <summary>
    /// Evaluates the entry in <paramref name="section"/> and <paramref name="key"/> as a boolean,
    /// supporting <c>true</c>/<c>false</c>, <c>1</c>/<c>0</c>, <c>yes</c>/<c>no</c>, and <c>on</c>/<c>off</c>.
    /// </summary>
    public bool GetBool(string section, string key, bool defaultValue = false)
    {
        string? raw = GetString(section, key);
        if (string.IsNullOrWhiteSpace(raw))
            return defaultValue;

        if (bool.TryParse(raw.Trim(), out bool parsed))
            return parsed;

        return raw.Trim().ToLowerInvariant() switch
        {
            "1" or "yes" or "on" => true,
            "0" or "no" or "off" => false,
            _ => defaultValue
        };
    }

    /// <summary>
    /// Resolves the configured toolchain root directory (if any) from [toolchain] toolchain_root
    /// or the configured environment variable named in toolchain_root_env.
    /// </summary>
    public string? ResolveConfiguredToolchainRoot()
    {
        string? explicitRoot = GetString("toolchain", "toolchain_root");
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            string expanded = Environment.ExpandEnvironmentVariables(explicitRoot);
            string baseDir = GetEntry("toolchain", "toolchain_root")?.SourceDirectory ?? ConfigDirectory;
            return Path.IsPathRooted(expanded)
                ? Path.GetFullPath(expanded)
                : Path.GetFullPath(Path.Combine(baseDir, expanded));
        }

        string? envName = GetString("toolchain", "toolchain_root_env");
        if (!string.IsNullOrWhiteSpace(envName))
        {
            string? envVal = Environment.GetEnvironmentVariable(envName.Trim());
            if (!string.IsNullOrWhiteSpace(envVal))
                return Path.GetFullPath(envVal);
        }

        return null;
    }

    /// <summary>
    /// Resolves the primary configured repository URL or path from [repositories].
    /// </summary>
    public string? ResolveRepositorySource(string? explicitFrom = null) =>
        ResolveRepositorySources(string.IsNullOrWhiteSpace(explicitFrom) ? null : [explicitFrom]).FirstOrDefault();

    /// <summary>
    /// Resolves an ordered, deduplicated list of repository URLs or paths.
    /// Supports CLI --from overrides, [repositories.components] per-component mappings,
    /// array or string values for default / default_url / sources, and named entries in [repositories].
    /// </summary>
    public IReadOnlyList<string> ResolveRepositorySources(IReadOnlyList<string>? explicitFrom = null, string? component = null)
    {
        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddResolved(string raw, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            var namedEntry = GetEntry("repositories", raw.Trim());
            if (namedEntry is not null &&
                !string.Equals(raw.Trim(), "default", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(raw.Trim(), "default_url", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(raw.Trim(), "sources", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string item in namedEntry.Value.EvaluateList(new Dictionary<string, string>()))
                    AddDirect(item, namedEntry.SourceDirectory);
                return;
            }

            AddDirect(raw, baseDir);
        }

        void AddDirect(string raw, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;

            string resolved = ResolveRepositoryValue(raw.Trim(), baseDir);
            if (seen.Add(resolved))
                results.Add(resolved);
        }

        void AddEntryList(ConfigEntry? entry)
        {
            if (entry is null) return;
            foreach (string item in entry.Value.EvaluateList(new Dictionary<string, string>()))
                AddResolved(item, entry.SourceDirectory);
        }

        if (explicitFrom is { Count: > 0 })
        {
            string cwd = Directory.GetCurrentDirectory();
            foreach (string item in explicitFrom)
                AddResolved(item, cwd);
            return results;
        }

        if (!string.IsNullOrWhiteSpace(component) &&
            !string.Equals(component, "all", StringComparison.OrdinalIgnoreCase))
        {
            AddEntryList(GetEntry("repositories.components", component));
        }

        AddEntryList(GetEntry("repositories", "default"));
        AddEntryList(GetEntry("repositories", "sources"));
        AddEntryList(GetEntry("repositories", "default_url"));

        if (sections.TryGetValue("repositories.components", out var compEntries) &&
            (string.IsNullOrWhiteSpace(component) || string.Equals(component, "all", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var (_, entry) in compEntries)
            {
                foreach (string item in entry.Value.EvaluateList(new Dictionary<string, string>()))
                    AddResolved(item, entry.SourceDirectory);
            }
        }

        return results;
    }

    /// <summary> Resolves a repository value, keeping HTTP(S)/file URLs intact and normalizing local paths against <paramref name="baseDir"/>. </summary>
    private static string ResolveRepositoryValue(string raw, string baseDir)
    {
        if (raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return raw;

        string expanded = Environment.ExpandEnvironmentVariables(raw);
        return Path.IsPathRooted(expanded)
            ? Path.GetFullPath(expanded)
            : Path.GetFullPath(Path.Combine(baseDir, expanded));
    }

    /// <summary> Returns tool candidate paths for the specified tool name. </summary>
    public IReadOnlyList<string> GetToolCandidates(string toolName, IReadOnlyDictionary<string, string>? variables = null)
    {
        var val = GetRaw("tools", toolName);
        if (val is null)
            return [];

        var effectiveVars = BuildDefaultVariables(variables, GetEntry("tools", toolName)?.SourceDirectory ?? ConfigDirectory);
        return val.EvaluateList(effectiveVars)
            .Where(c => !string.IsNullOrWhiteSpace(c) && !c.Contains("{toolchain_root}", StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>
    /// Searches for an existing executable for the given tool, checking candidates in order.
    /// Returns the resolved path or null if none found.
    /// </summary>
    public string? FindTool(string toolName, IReadOnlyDictionary<string, string>? variables = null)
    {
        var entry = GetEntry("tools", toolName);
        if (entry is null)
            return null;

        string sourceDir = entry.SourceDirectory;
        var effectiveVars = BuildDefaultVariables(variables, sourceDir);
        var candidates = entry.Value.EvaluateList(effectiveVars);

        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains("{toolchain_root}", StringComparison.Ordinal))
                continue;

            string expanded = Environment.ExpandEnvironmentVariables(candidate);
            if (TryResolveExecutable(expanded, sourceDir, out string? resolved))
                return resolved;
        }

        return null;
    }

    /// <summary>
    /// Resolves a configured directory relative to the configuration file that defined it.
    /// Compiler packages are deliberately not searched on PATH: the toolchain configuration
    /// chooses the exact compiler package path.
    /// </summary>
    public string? FindDirectory(string name, IReadOnlyDictionary<string, string>? variables = null)
    {
        var entry = GetEntry("tools", name);
        if (entry is null)
            return null;

        string sourceDir = entry.SourceDirectory;
        var effectiveVars = BuildDefaultVariables(variables, sourceDir);

        foreach (string candidate in entry.Value.EvaluateList(effectiveVars))
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains("{toolchain_root}", StringComparison.Ordinal))
                continue;

            string expanded = Environment.ExpandEnvironmentVariables(candidate);
            string path = Path.IsPathRooted(expanded)
                ? expanded
                : Path.GetFullPath(Path.Combine(sourceDir, expanded));
            if (Directory.Exists(path))
                return path;
        }
        return null;
    }

    /// <summary>
    /// Evaluates a template string with variable substitutions (e.g. project_name).
    /// Supports [templates] keys as well as named sub-sections [templates.&lt;pack&gt;].
    /// </summary>
    public string GetTemplate(string templateName, IReadOnlyDictionary<string, string>? variables = null, string? templatePack = null)
    {
        ConfigEntry? entry = null;

        if (!string.IsNullOrWhiteSpace(templatePack))
            entry = GetEntry($"templates.{templatePack}", templateName);

        entry ??= GetEntry("templates", templateName);

        if (entry is null)
        {
            if (templateName == "bin_source") entry = GetEntry("templates", "bin_source_template");
            else if (templateName == "lib_source") entry = GetEntry("templates", "lib_source_template");
            else if (templateName == "gitignore") entry = GetEntry("templates", "gitignore_template");
        }

        var effectiveVars = BuildDefaultVariables(variables, entry?.SourceDirectory ?? ConfigDirectory);

        if (entry is null)
        {
            string fallback = templateName switch
            {
                "lib_template" => "Name: \"{project_name}\"\nOutputType: lib\nEntryFile: \"src/Lib.mh\"\nImplicitTopLevel: false\n",
                "bin_template" => "Name: \"{project_name}\"\nOutputType: bin\nEntryFile: \"src/Program.mh\"\nImplicitTopLevel: true\n",
                "bin_source_path" => "src/Program.mh",
                "bin_source" or "bin_source_template" => "println(\"Hello from {project_name}!\");\n",
                "lib_source_path" => "src/Lib.mh",
                "lib_source" or "lib_source_template" => "public struct {module_name};\n",
                "workspace_template" => "Name: \"{workspace_name}\"\nVersion: \"0.1.0\"\nToolchainVersion: \"{toolchain_version}\"\n\nMembers: []\n",
                "workspace_root_template" => "Name: \"{workspace_name}\"\nRoot: true\nVersion: \"0.1.0\"\nToolchainVersion: \"{toolchain_version}\"\n\nMembers: []\nTargetDirectory: \"target\"\nBinDirectory: \"bin\"\n",
                "gitignore" or "gitignore_template" => "target/\nbin/\nobj/\n",
                _ => string.Empty
            };
            return ConfigValue.EvaluateStringTemplate(fallback, effectiveVars);
        }

        return entry.Value.EvaluateString(effectiveVars);
    }

    /// <summary>
    /// Evaluates extra files configured for a template pack (e.g. [templates.root_extra_files] or [templates.&lt;pack&gt;.files]).
    /// </summary>
    public IReadOnlyDictionary<string, string> GetTemplateExtraFiles(string sectionName, IReadOnlyDictionary<string, string>? variables = null)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!sections.TryGetValue(sectionName, out var entries))
            return dict;

        foreach (var (relPath, entry) in entries)
        {
            var effectiveVars = BuildDefaultVariables(variables, entry.SourceDirectory);
            dict[relPath] = entry.Value.EvaluateString(effectiveVars);
        }

        return dict;
    }

    /// <summary> Builds the default template/tool interpolation variable dictionary merged with optional overrides. </summary>
    private IReadOnlyDictionary<string, string> BuildDefaultVariables(IReadOnlyDictionary<string, string>? overrides, string configDir)
    {
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["config_dir"] = configDir,
            ["exe_ext"] = OperatingSystem.IsWindows() ? ".exe" : string.Empty,
            ["rid"] = GetHostRid(),
            ["toolchain_version"] = GetString("toolchain", "default_version") ?? "0.2",
            ["version"] = GetString("toolchain", "default_version") ?? "0.2"
        };

        string? root = ResolveConfiguredToolchainRoot();
        if (!string.IsNullOrWhiteSpace(root))
            vars["toolchain_root"] = root;

        if (overrides is not null)
        {
            foreach (var (k, v) in overrides)
                vars[k] = v;
        }

        return vars;
    }

    /// <summary> Returns the .NET-style runtime identifier (RID) for the current host OS and architecture. </summary>
    public static string GetHostRid()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return $"{os}-{arch}";
    }

    /// <summary> Attempts to resolve an executable candidate as a relative path, rooted path, or command on <c>PATH</c>. </summary>
    private static bool TryResolveExecutable(string candidate, string baseDir, out string? resolvedPath)
    {
        bool isWindows = OperatingSystem.IsWindows();

        // 1. Relative path starting with ./ or ../ or directory separator
        if (candidate.StartsWith("./", StringComparison.Ordinal) ||
            candidate.StartsWith(".\\", StringComparison.Ordinal) ||
            candidate.StartsWith("../", StringComparison.Ordinal) ||
            candidate.StartsWith("..\\", StringComparison.Ordinal))
        {
            string fullPath = Path.GetFullPath(Path.Combine(baseDir, candidate));
            if (FileExistsWithExt(fullPath, isWindows, out resolvedPath))
                return true;
        }

        // 2. Absolute or rooted path
        if (Path.IsPathRooted(candidate))
        {
            if (FileExistsWithExt(candidate, isWindows, out resolvedPath))
                return true;
        }

        // 3. Relative path without leading ./
        if (candidate.Contains('/') || candidate.Contains('\\'))
        {
            string localPath = Path.GetFullPath(Path.Combine(baseDir, candidate));
            if (FileExistsWithExt(localPath, isWindows, out resolvedPath))
                return true;
        }

        // 4. PATH lookup for bare commands
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            var separator = isWindows ? ';' : ':';
            foreach (string entry in pathEnv.Split(separator, StringSplitOptions.RemoveEmptyEntries))
            {
                string combined = Path.Combine(entry, candidate);
                if (FileExistsWithExt(combined, isWindows, out resolvedPath))
                    return true;
            }
        }

        resolvedPath = null;
        return false;
    }

    /// <summary>
    /// Creates a ProcessStartInfo configured to execute the tool.
    /// Executes native binaries directly; supports managed .dll host fallback only when the target is a .dll.
    /// </summary>
    public static ProcessStartInfo CreateProcessStartInfo(string toolExecutablePath, IEnumerable<string> arguments, string? hostRunner = null)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        if (!string.IsNullOrWhiteSpace(hostRunner))
        {
            psi.FileName = hostRunner;
            psi.ArgumentList.Add(toolExecutablePath);
        }
        else if (toolExecutablePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "dotnet";
            psi.ArgumentList.Add(toolExecutablePath);
        }
        else
        {
            psi.FileName = toolExecutablePath;
        }

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        return psi;
    }

    /// <summary> Checks whether <paramref name="path"/> exists directly or with an <c>.exe</c> (on Windows) or <c>.dll</c> suffix. </summary>
    private static bool FileExistsWithExt(string path, bool isWindows, out string? resolved)
    {
        if (File.Exists(path))
        {
            resolved = Path.GetFullPath(path);
            return true;
        }

        if (isWindows && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string exe = path + ".exe";
            if (File.Exists(exe))
            {
                resolved = Path.GetFullPath(exe);
                return true;
            }
        }

        if (!path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            string dll = path + ".dll";
            if (File.Exists(dll))
            {
                resolved = Path.GetFullPath(dll);
                return true;
            }
        }

        resolved = null;
        return false;
    }

    /// <summary>Base AST node representing a parsed <c>miryo.config</c> expression value.</summary>
    public abstract record ConfigValue
    {
        /// <summary> Evaluates this value as a single interpolated string using <paramref name="variables"/>. </summary>
        public abstract string EvaluateString(IReadOnlyDictionary<string, string> variables);

        /// <summary> Evaluates this value as an ordered list of interpolated strings using <paramref name="variables"/>. </summary>
        public abstract IReadOnlyList<string> EvaluateList(IReadOnlyDictionary<string, string> variables);

        /// <summary> Expands <c>${var}</c> and <c>{var}</c> placeholders in <paramref name="template"/>. </summary>
        public static string EvaluateStringTemplate(string template, IReadOnlyDictionary<string, string> variables) =>
            EvaluateInterpolation(template, variables);

        /// <summary>Literal string value supporting placeholder interpolation.</summary>
        public sealed record StringLiteral(string Value) : ConfigValue
        {
            /// <inheritdoc />
            public override string EvaluateString(IReadOnlyDictionary<string, string> variables) =>
                EvaluateInterpolation(Value, variables);

            /// <inheritdoc />
            public override IReadOnlyList<string> EvaluateList(IReadOnlyDictionary<string, string> variables) =>
                [EvaluateString(variables)];
        }

        /// <summary>Variable lookup expression resolved against configuration variables.</summary>
        public sealed record VariableReference(string Name) : ConfigValue
        {
            /// <inheritdoc />
            public override string EvaluateString(IReadOnlyDictionary<string, string> variables) =>
                variables.TryGetValue(Name, out string? val) ? val : $"${{{Name}}}";

            /// <inheritdoc />
            public override IReadOnlyList<string> EvaluateList(IReadOnlyDictionary<string, string> variables) =>
                [EvaluateString(variables)];
        }

        /// <summary>Sequential concatenation of multiple configuration value expressions.</summary>
        public sealed record Concatenation(IReadOnlyList<ConfigValue> Parts) : ConfigValue
        {
            /// <inheritdoc />
            public override string EvaluateString(IReadOnlyDictionary<string, string> variables)
            {
                var sb = new StringBuilder();

                foreach (var part in Parts)
                    sb.Append(part.EvaluateString(variables));

                return sb.ToString();
            }

            /// <inheritdoc />
            public override IReadOnlyList<string> EvaluateList(IReadOnlyDictionary<string, string> variables) =>
                [EvaluateString(variables)];
        }

        /// <summary>Ordered array of configuration values.</summary>
        public sealed record ArrayValue(IReadOnlyList<ConfigValue> Items) : ConfigValue
        {
            /// <summary> Initializes an array configuration value from raw string literals. </summary>
            public ArrayValue(IEnumerable<string> literals)
                : this(literals.Select(l => (ConfigValue)new StringLiteral(l)).ToList())
            {
            }

            /// <inheritdoc />
            public override string EvaluateString(IReadOnlyDictionary<string, string> variables) =>
                Items.Count > 0 ? Items[0].EvaluateString(variables) : string.Empty;

            /// <inheritdoc />
            public override IReadOnlyList<string> EvaluateList(IReadOnlyDictionary<string, string> variables) =>
                Items.Select(item => item.EvaluateString(variables)).ToList();
        }

        /// <summary>String-keyed map of configuration values.</summary>
        public sealed record MapValue(IReadOnlyDictionary<string, ConfigValue> Items) : ConfigValue
        {
            /// <inheritdoc />
            public override string EvaluateString(IReadOnlyDictionary<string, string> variables) =>
                Items.Count > 0 ? Items.Values.First().EvaluateString(variables) : string.Empty;

            /// <inheritdoc />
            public override IReadOnlyList<string> EvaluateList(IReadOnlyDictionary<string, string> variables) =>
                Items.Values.Select(v => v.EvaluateString(variables)).ToList();
        }

        /// <summary> Substitutes <c>${name}</c> and <c>{name}</c> placeholders in <paramref name="template"/> from <paramref name="variables"/>. </summary>
        protected static string EvaluateInterpolation(string template, IReadOnlyDictionary<string, string> variables)
        {
            if (string.IsNullOrEmpty(template))
                return string.Empty;

            var sb = new StringBuilder(template.Length);
            for (int i = 0; i < template.Length; i++)
            {
                if (template[i] == '$' && i + 1 < template.Length && template[i + 1] == '{')
                {
                    int close = template.IndexOf('}', i + 2);
                    if (close > i + 1)
                    {
                        string varName = template.Substring(i + 2, close - (i + 2));
                        if (variables.TryGetValue(varName, out string? val))
                            sb.Append(val);
                        else
                            sb.Append("${").Append(varName).Append('}');
                        i = close;
                        continue;
                    }
                }
                else if (template[i] == '{' && i + 1 < template.Length)
                {
                    int close = template.IndexOf('}', i + 1);

                    if (close > i + 1)
                    {
                        string varName = template.Substring(i + 1, close - (i + 1));

                        if (variables.TryGetValue(varName, out string? val))
                        {
                            sb.Append(val);
                            i = close;
                            continue;
                        }
                    }
                }

                sb.Append(template[i]);
            }

            return sb.ToString();
        }
    }

    private sealed class ConfigParser
    {
        private readonly string text;
        private int current;

        /// <summary> Initializes a new parser over the given configuration text. </summary>
        public ConfigParser(string text) => this.text = text;

        /// <summary> Parses sections and key-value assignments into <paramref name="config"/> using <paramref name="sourceDirectory"/>. </summary>
        public void ParseInto(MiryoConfiguration config, string sourceDirectory)
        {
            string currentSection = "general";

            while (!IsAtEnd)
            {
                SkipWhitespaceAndComments();

                if (IsAtEnd)
                    break;

                char ch = Peek();

                if (ch == '[')
                {
                    currentSection = ParseSectionHeader();
                    continue;
                }

                string key = ch is '"' or '\'' ? ParseStringLiteral() : ParseIdentifier();
                SkipWhitespaceOnly();
                if (!Match('='))
                    throw new FormatException($"Expected '=' after key '{key}' at position {current}.");

                SkipWhitespaceOnly();
                var value = ParseExpression();
                config.SetRaw(currentSection, key, value, sourceDirectory);

                SkipWhitespaceAndComments();
            }
        }

        /// <summary> Parses a bracketed <c>[section]</c> header and returns its section name. </summary>
        private string ParseSectionHeader()
        {
            Advance(); // skip '['
            SkipWhitespaceOnly();
            string name = ParseSectionName();
            SkipWhitespaceOnly();

            if (!Match(']'))
                throw new FormatException($"Expected ']' after section name '{name}' at position {current}.");

            return name;
        }

        /// <summary> Reads a section identifier composed of letters, digits, <c>_</c>, <c>-</c>, or <c>.</c>. </summary>
        private string ParseSectionName()
        {
            int start = current;
            while (!IsAtEnd && (char.IsLetterOrDigit(Peek()) || Peek() is '_' or '-' or '.'))
                Advance();

            if (start == current)
                throw new FormatException($"Expected section name at position {current}.");

            return text.Substring(start, current - start);
        }

        /// <summary> Parses a configuration value expression (array, map, primary, or <c>+</c>-concatenation). </summary>
        private ConfigValue ParseExpression()
        {
            SkipWhitespaceOnly();

            if (Match('['))
                return ParseArray();

            if (Match('{'))
                return ParseMap();

            var parts = new List<ConfigValue> { ParsePrimary() };

            while (true)
            {
                SkipWhitespaceOnly();
                if (Match('+'))
                {
                    SkipWhitespaceOnly();
                    parts.Add(ParsePrimary());
                }
                else
                {
                    break;
                }
            }

            return parts.Count == 1 ? parts[0] : new ConfigValue.Concatenation(parts);
        }

        /// <summary> Parses a bracketed comma-separated array of configuration expressions. </summary>
        private ConfigValue ParseArray()
        {
            var items = new List<ConfigValue>();
            SkipWhitespaceAndComments();

            if (Match(']'))
                return new ConfigValue.ArrayValue(items);

            while (!IsAtEnd)
            {
                SkipWhitespaceAndComments();
                if (Match(']'))
                    break;

                items.Add(ParseExpression());
                SkipWhitespaceAndComments();

                if (Match(','))
                    continue;

                if (Match(']'))
                    break;
            }

            return new ConfigValue.ArrayValue(items);
        }

        /// <summary> Parses a brace-delimited map of key-value configuration expressions. </summary>
        private ConfigValue ParseMap()
        {
            var items = new Dictionary<string, ConfigValue>(StringComparer.OrdinalIgnoreCase);
            SkipWhitespaceAndComments();

            if (Match('}'))
                return new ConfigValue.MapValue(items);

            while (!IsAtEnd)
            {
                SkipWhitespaceAndComments();
                if (Match('}'))
                    break;

                string key = Peek() is '"' or '\'' ? ParseStringLiteral() : ParseIdentifier();
                SkipWhitespaceOnly();
                if (!Match('=') && !Match(':'))
                    throw new FormatException($"Expected '=' or ':' after map key '{key}' at position {current}.");

                SkipWhitespaceOnly();
                items[key] = ParseExpression();
                SkipWhitespaceAndComments();

                if (Match(','))
                    continue;

                if (Match('}'))
                    break;
            }

            return new ConfigValue.MapValue(items);
        }

        /// <summary> Parses a primary value: single/multiline string literal, boolean literal, or variable reference. </summary>
        private ConfigValue ParsePrimary()
        {
            char ch = Peek();
            if (ch is '"' or '\'')
            {
                if (ch == '"' && current + 2 < text.Length && text[current + 1] == '"' && text[current + 2] == '"')
                    return new ConfigValue.StringLiteral(ParseMultilineStringLiteral());

                return new ConfigValue.StringLiteral(ParseStringLiteral());
            }

            if (char.IsLetter(ch) || ch == '_')
            {
                string ident = ParseIdentifier();
                if (string.Equals(ident, "true", StringComparison.OrdinalIgnoreCase))
                    return new ConfigValue.StringLiteral("true");
                if (string.Equals(ident, "false", StringComparison.OrdinalIgnoreCase))
                    return new ConfigValue.StringLiteral("false");

                return new ConfigValue.VariableReference(ident);
            }

            throw new FormatException($"Unexpected character '{ch}' at position {current} while parsing config value.");
        }

        /// <summary> Parses a triple-quoted multiline string literal. </summary>
        private string ParseMultilineStringLiteral()
        {
            current += 3; // skip opening """

            if (!IsAtEnd && text[current] == '\r')
                current++;
            if (!IsAtEnd && text[current] == '\n')
                current++;

            int closeIdx = text.IndexOf("\"\"\"", current, StringComparison.Ordinal);
            if (closeIdx < 0)
                throw new FormatException("Unterminated multiline string literal in configuration.");

            string body = text[current..closeIdx];
            current = closeIdx + 3;
            return body;
        }

        /// <summary> Parses a single- or double-quoted string literal with backslash escape sequences. </summary>
        private string ParseStringLiteral()
        {
            char quote = Advance();
            var sb = new StringBuilder();

            while (!IsAtEnd)
            {
                char ch = Advance();
                if (ch == quote)
                    return sb.ToString();

                if (ch == '\\' && !IsAtEnd)
                {
                    char esc = Advance();
                    switch (esc)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case '\\': sb.Append('\\'); break;
                        case '"': sb.Append('"'); break;
                        case '\'': sb.Append('\''); break;
                        default: sb.Append(esc); break;
                    }
                }
                else
                {
                    sb.Append(ch);
                }
            }

            throw new FormatException("Unterminated string literal in configuration.");
        }

        /// <summary> Parses an identifier token composed of letters, digits, <c>_</c>, <c>-</c>, or <c>.</c>. </summary>
        private string ParseIdentifier()
        {
            int start = current;
            while (!IsAtEnd && (char.IsLetterOrDigit(Peek()) || Peek() is '_' or '-' or '.'))
                Advance();

            if (start == current)
                throw new FormatException($"Expected identifier at position {current}.");

            return text.Substring(start, current - start);
        }

        /// <summary> Advances past whitespace and <c>#</c> or <c>;</c> line comments. </summary>
        private void SkipWhitespaceAndComments()
        {
            while (!IsAtEnd)
            {
                char ch = Peek();
                if (char.IsWhiteSpace(ch))
                {
                    Advance();
                }
                else if (ch is '#' or ';')
                {
                    while (!IsAtEnd && Peek() != '\n')
                        Advance();
                }
                else
                {
                    break;
                }
            }
        }

        /// <summary> Advances past horizontal spaces and tabs without crossing line boundaries. </summary>
        private void SkipWhitespaceOnly()
        {
            while (!IsAtEnd && (Peek() == ' ' || Peek() == '\t'))
                Advance();
        }

        private bool IsAtEnd => current >= text.Length;
        /// <summary> Returns the current character without advancing, or <c>\0</c> at end of input. </summary>
        private char Peek() => IsAtEnd ? '\0' : text[current];
        /// <summary> Returns the current character and advances the cursor by one. </summary>
        private char Advance() => text[current++];
        /// <summary> Consumes <paramref name="expected"/> if it matches the current character. </summary>
        private bool Match(char expected)
        {
            if (Peek() == expected)
            {
                Advance();
                return true;
            }
            return false;
        }
    }
}
