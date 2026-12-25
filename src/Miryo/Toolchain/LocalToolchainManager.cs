using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Miryo.Toolchain;

/// <summary>
/// Manages local toolchain resolution and shims using explicit roots, miryo.config paths,
/// and configurable environment variables without assuming a fixed ecosystem home directory.
/// </summary>
public sealed class LocalToolchainManager : IToolchainManager
{
    private readonly MiryoConfiguration? config;
    private readonly bool allowColocatedFallback;

    /// <summary> Resolved toolchain root directory if configured or discovered, otherwise null. </summary>
    public string? ToolchainRoot { get; }

    /// <summary> Effective home directory for layout operations (ToolchainRoot or BaseDirectory). </summary>
    public string MahoHome => ToolchainRoot ?? AppContext.BaseDirectory;

    /// <summary>
    /// Initializes a new <see cref="LocalToolchainManager"/> using an optional root override, configuration, and fallback setting.
    /// </summary>
    /// <param name="toolchainRoot">Explicit toolchain root directory override, if any.</param>
    /// <param name="config">Loaded Miryo configuration used to resolve tool and compiler paths.</param>
    /// <param name="allowColocatedFallback">Whether to fall back to binaries colocated in the application base directory.</param>
    public LocalToolchainManager(string? toolchainRoot = null, MiryoConfiguration? config = null, bool? allowColocatedFallback = null)
    {
        this.config = config;
        ToolchainRoot = MahoPaths.TryResolveToolchainRoot(config, toolchainRoot);
        this.allowColocatedFallback = allowColocatedFallback
            ?? config?.GetBool("toolchain", "allow_colocated_tool_binaries", defaultValue: false)
            ?? false;
    }

    public string ActiveVersion
    {
        get
        {
            if (ToolchainRoot is not null)
            {
                string rootManifestPath = MahoPaths.GetRootManifestPath(ToolchainRoot);
                if (File.Exists(rootManifestPath))
                {
                    var manifest = ToolchainRootManifest.Load(rootManifestPath);
                    if (!string.IsNullOrWhiteSpace(manifest.ActiveCompilerVersion))
                        return MahoPaths.NormalizeVersion(manifest.ActiveCompilerVersion);
                }

                var installed = InstalledVersions;
                if (installed.Count > 0)
                    return installed[^1];
            }

            string? cfgVer = config?.GetString("toolchain", "default_version");
            if (!string.IsNullOrWhiteSpace(cfgVer))
                return MahoPaths.NormalizeVersion(cfgVer);

            return MahoPaths.DefaultFrontendVersion;
        }
    }

    public IReadOnlyList<string> InstalledVersions
    {
        get
        {
            if (ToolchainRoot is null)
                return [ActiveVersionFallback()];

            string toolsDir = MahoPaths.GetToolsDir(ToolchainRoot);
            if (!Directory.Exists(toolsDir))
                return [ActiveVersionFallback()];

            var list = new List<string>();
            foreach (string dir in Directory.GetDirectories(toolsDir))
            {
                string name = Path.GetFileName(dir);
                bool isVersionDir = name.Length > 0 &&
                    (char.IsDigit(name[0]) || (name.Length > 1 && (name[0] is 'v' or 'V') && char.IsDigit(name[1])));
                if (isVersionDir)
                    list.Add(MahoPaths.NormalizeVersion(name));
            }

            list.Sort(StringComparer.Ordinal);
            return list.Count > 0 ? list : [ActiveVersionFallback()];
        }
    }

    /// <summary> Returns the normalized fallback toolchain version from configuration or the built-in default. </summary>
    private string ActiveVersionFallback()
    {
        string? cfgVer = config?.GetString("toolchain", "default_version");
        return !string.IsNullOrWhiteSpace(cfgVer) ? MahoPaths.NormalizeVersion(cfgVer) : MahoPaths.DefaultFrontendVersion;
    }

    /// <summary>
    /// Resolves the executable or assembly path for <paramref name="toolName"/> by checking configuration,
    /// the toolchain root layout, <c>PATH</c>, and optional colocated test/dev binaries.
    /// </summary>
    /// <param name="toolName">Logical tool name (for example, <c>mahoc</c>, <c>maho-server</c>, or <c>server-manager</c>).</param>
    /// <param name="version">Optional toolchain version override; defaults to <see cref="ActiveVersion"/>.</param>
    /// <returns>The resolved file path, or <c>null</c> if the tool cannot be found.</returns>
    public string? FindTool(string toolName, string? version = null)
    {
        string normVersion = MahoPaths.NormalizeVersion(version ?? ActiveVersion);
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";

        // 1. Check miryo.config [tools] first if config was supplied
        if (config is not null)
        {
            string configKey = toolName switch
            {
                "maho-server" => "mahoc_server",
                "server-manager" => "server_manager",
                _ => toolName
            };
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["version"] = normVersion,
                ["exe_ext"] = exeExt
            };
            if (ToolchainRoot is not null)
                vars["toolchain_root"] = ToolchainRoot;

            string? fromConfig = config.FindTool(configKey, vars);
            if (fromConfig is not null)
                return fromConfig;
        }

        // 2. Check explicit/discovered toolchain root layout
        if (ToolchainRoot is not null)
        {
            if (string.Equals(toolName, "server-manager", StringComparison.OrdinalIgnoreCase))
            {
                string? sm = MahoPaths.FindServerManager(ToolchainRoot);
                if (sm is not null)
                    return sm;
            }

            string toolDir = MahoPaths.GetToolDir(normVersion, ToolchainRoot);
            string toolPath = Path.Combine(toolDir, toolName + exeExt);
            if (File.Exists(toolPath))
                return toolPath;

            string dllPath = Path.Combine(toolDir, toolName + ".dll");
            if (File.Exists(dllPath))
                return dllPath;

            string shimPath = Path.Combine(MahoPaths.GetShimsDir(ToolchainRoot), toolName + exeExt);
            if (File.Exists(shimPath))
                return shimPath;
        }

        // 3. PATH lookup for independently installed tools
        string? fromPath = FindOnPath(toolName, exeExt);
        if (fromPath is not null)
            return fromPath;

        // 4. Dev/test convenience fallback ONLY (not expected in final releases)
        if (allowColocatedFallback || IsTestHostEnvironment())
        {
            string baseDir = AppContext.BaseDirectory;
            string colocated = Path.Combine(baseDir, toolName + exeExt);
            if (File.Exists(colocated))
                return colocated;

            string colocatedDll = Path.Combine(baseDir, toolName + ".dll");
            if (File.Exists(colocatedDll))
                return colocatedDll;
        }

        return null;
    }

    /// <summary>
    /// Resolves the compiler package directory for the specified or active toolchain version.
    /// </summary>
    /// <param name="version">Optional toolchain version override; defaults to <see cref="ActiveVersion"/>.</param>
    /// <returns>The existing compiler directory path, or <c>null</c> if not found.</returns>
    public string? FindCompilerDirectory(string? version = null)
    {
        string normVersion = MahoPaths.NormalizeVersion(version ?? ActiveVersion);

        if (config is not null)
        {
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["version"] = normVersion
            };
            if (ToolchainRoot is not null)
                vars["toolchain_root"] = ToolchainRoot;

            string? fromConfig = config.FindDirectory("mahoc_compiler", vars);
            if (fromConfig is not null)
                return fromConfig;
        }

        if (ToolchainRoot is not null)
        {
            string compilerDir = MahoPaths.GetCompilerDir(normVersion, ToolchainRoot);
            if (Directory.Exists(compilerDir))
                return compilerDir;
        }

        return null;
    }

    /// <summary>
    /// Sets the active toolchain version in the root manifest, registers it if absent, and refreshes tool shims.
    /// </summary>
    /// <param name="version">Target toolchain version to activate.</param>
    /// <exception cref="InvalidOperationException">Thrown when no toolchain root directory is configured or resolved.</exception>
    public void SetActiveVersion(string version)
    {
        string root = ToolchainRoot ?? throw new InvalidOperationException("No toolchain root directory is configured or resolved.");
        string normVersion = MahoPaths.NormalizeVersion(version);
        string manifestPath = MahoPaths.GetRootManifestPath(root);
        var current = ToolchainRootManifest.Load(manifestPath);

        var tools = current.InstalledTools.Contains(normVersion, StringComparer.OrdinalIgnoreCase)
            ? current.InstalledTools
            : [.. current.InstalledTools, normVersion];
        var compilers = current.InstalledCompilers.Contains(normVersion, StringComparer.OrdinalIgnoreCase)
            ? current.InstalledCompilers
            : [.. current.InstalledCompilers, normVersion];

        var updated = new ToolchainRootManifest(normVersion, tools, compilers);
        updated.Save(manifestPath);
        UpdateShims(normVersion);
    }

    /// <summary>
    /// Creates or updates unified platform shims (symlinks, shell wrappers, or <c>.cmd</c> scripts)
    /// inside <c>&lt;miryo_home&gt;/shims/</c> for both Miryo and Maho tools.
    /// </summary>
    /// <param name="version">Optional toolchain version to target; defaults to <see cref="ActiveVersion"/>.</param>
    public void UpdateShims(string? version = null)
    {
        string targetVersion = MahoPaths.NormalizeVersion(version ?? ActiveVersion);
        string mahoRoot = MahoHome;
        string miryoHome = MahoPaths.GetShimsDir(mahoRoot);
        string shimsDir = miryoHome;
        string homeRoot = Path.GetDirectoryName(shimsDir) ?? mahoRoot;
        Directory.CreateDirectory(shimsDir);

        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string toolDir = MahoPaths.GetToolDir(targetVersion, mahoRoot);
        string serverDir = MahoPaths.GetServerDir(mahoRoot);
        string miryoBinDir = Path.Combine(homeRoot, "miryo");

        var targets = new List<(string Name, string Path)>
        {
            ("mahoc", Path.Combine(toolDir, "mahoc" + exeExt)),
            ("maho-server", Path.Combine(toolDir, "maho-server" + exeExt)),
            ("server-manager", Path.Combine(serverDir, "server-manager" + exeExt)),
            ("miryo", Path.Combine(miryoBinDir, "miryo" + exeExt)),
            ("miryo-update", Path.Combine(miryoBinDir, "miryo-update" + exeExt))
        };

        foreach (var (name, targetBinary) in targets)
        {
            // Keep existing shim targets if a sibling binary hasn't been installed yet.
            if (!File.Exists(targetBinary) && name is "miryo" or "miryo-update" or "server-manager")
                continue;
            WriteShim(shimsDir, name, targetBinary);
        }
    }

    /// <summary>
    /// Creates or updates platform shims inside <c>&lt;eisho_home&gt;/shims/</c> for <c>eil2llvmir</c> and <c>eisho-dump</c>.
    /// </summary>
    public static void UpdateEishoShims(string eishoHome, string version)
    {
        string normVer = MahoPaths.NormalizeVersion(version);
        string shimsDir = MahoPaths.GetEishoShimsDir(eishoHome);
        string toolDir = MahoPaths.GetEishoToolDir(normVer, eishoHome);
        Directory.CreateDirectory(shimsDir);

        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        foreach (string tool in new[] { "eil2llvmir", "eisho-dump" })
        {
            string targetBinary = Path.Combine(toolDir, tool + exeExt);
            if (!File.Exists(targetBinary))
                continue;
            WriteShim(shimsDir, tool, targetBinary);
        }
    }

    private static void WriteShim(string shimsDir, string tool, string targetBinary)
    {
        if (OperatingSystem.IsWindows())
        {
            string cmdPath = Path.Combine(shimsDir, tool + ".cmd");
            File.WriteAllText(cmdPath, $"@\"{targetBinary}\" %*\n");
            return;
        }

        string shimPath = Path.Combine(shimsDir, tool);
        try
        {
            if (File.Exists(shimPath) || File.ResolveLinkTarget(shimPath, returnFinalTarget: false) is not null)
                File.Delete(shimPath);
        }
        catch { }

        try
        {
            string relTarget = Path.GetRelativePath(shimsDir, targetBinary);
            File.CreateSymbolicLink(shimPath, relTarget);
        }
        catch
        {
            string script = $"#!/usr/bin/env sh\nexec \"{targetBinary}\" \"$@\"\n";
            File.WriteAllText(shimPath, script);
            try
            {
                File.SetUnixFileMode(shimPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                              UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                              UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch { }
        }
    }

    /// <summary> Searches directories in the <c>PATH</c> environment variable for the specified tool binary. </summary>
    private static string? FindOnPath(string toolName, string exeExt)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return null;

        char sep = OperatingSystem.IsWindows() ? ';' : ':';
        foreach (string dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, toolName + exeExt);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary> Returns whether the process is running from a test host output directory. </summary>
    private static bool IsTestHostEnvironment()
    {
        string baseDir = AppContext.BaseDirectory;
        return File.Exists(Path.Combine(baseDir, "Maho.Tests.dll")) ||
               File.Exists(Path.Combine(baseDir, "testhost.dll"));
    }
}
