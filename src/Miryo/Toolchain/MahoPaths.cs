using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Miryo.Toolchain;

/// <summary>
/// Resolves standard layout paths across the unified Miryo/Maho home (<c>~/.miryo/{miryo,maho,shims}</c>)
/// and the frontend-independent Eisho home (<c>~/.eisho/{tools,codec,shims}</c>).
/// </summary>
public static class MahoPaths
{
    public const string DefaultFrontendVersion = "0.3";
    public const string DefaultEishoVersion = "0.1";

    /// <summary>
    /// Attempts to resolve the Miryo home directory (containing <c>miryo/</c>, <c>maho/</c>, and <c>shims/</c>).
    /// </summary>
    public static string? TryResolveMiryoHome(MiryoConfiguration? config = null, string? explicitHome = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitHome))
            return Path.GetFullPath(explicitHome);

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(baseDir);

        // Running from <miryo_home>/miryo/
        if (!string.IsNullOrEmpty(parentDir) &&
            string.Equals(Path.GetFileName(baseDir), "miryo", StringComparison.OrdinalIgnoreCase) &&
            (Directory.Exists(Path.Combine(parentDir, "maho")) ||
             Directory.Exists(Path.Combine(parentDir, "shims")) ||
             File.Exists(Path.Combine(baseDir, "miryo.config"))))
        {
            return Path.GetFullPath(parentDir);
        }

        // Running from <miryo_home>/ directly
        if (Directory.Exists(Path.Combine(baseDir, "miryo")) ||
            Directory.Exists(Path.Combine(baseDir, "maho")) ||
            File.Exists(Path.Combine(baseDir, "miryo.config")))
        {
            return Path.GetFullPath(baseDir);
        }

        string? envHome = Environment.GetEnvironmentVariable(MiryoBootstrap.MiryoHomeEnvVar);
        if (!string.IsNullOrWhiteSpace(envHome) && Directory.Exists(envHome))
            return Path.GetFullPath(envHome);

        string? configuredRoot = config?.ResolveConfiguredToolchainRoot();
        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            string full = Path.GetFullPath(configuredRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(Path.GetFileName(full), "maho", StringComparison.OrdinalIgnoreCase))
                return Path.GetDirectoryName(full) ?? full;
            return full;
        }

        return null;
    }

    /// <summary>
    /// Attempts to resolve the Maho frontend root directory (<c>&lt;miryo_home&gt;/maho</c>) from an explicit root,
    /// active <see cref="MiryoConfiguration"/>, or sibling/colocated directory layout (e.g. <c>bin/miryo</c> alongside <c>bin/maho</c>).
    /// </summary>
    public static string? TryResolveToolchainRoot(MiryoConfiguration? config = null, string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
        {
            string full = Path.GetFullPath(explicitRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string nestedMaho = Path.Combine(full, "maho");
            if (Directory.Exists(nestedMaho) &&
                (Directory.Exists(Path.Combine(nestedMaho, "tools")) ||
                 Directory.Exists(Path.Combine(nestedMaho, "compiler")) ||
                 Directory.Exists(Path.Combine(nestedMaho, "server"))))
                return nestedMaho;
            return full;
        }

        string? configured = config?.ResolveConfiguredToolchainRoot();
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string full = Path.GetFullPath(configured).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string nestedMaho = Path.Combine(full, "maho");
            if (Directory.Exists(nestedMaho) &&
                (Directory.Exists(Path.Combine(nestedMaho, "tools")) ||
                 Directory.Exists(Path.Combine(nestedMaho, "compiler")) ||
                 Directory.Exists(Path.Combine(nestedMaho, "server"))))
                return nestedMaho;
            return full;
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(baseDir);

        // Check if running from <root>/miryo with sibling <root>/maho
        if (!string.IsNullOrEmpty(parentDir))
        {
            string siblingMaho = Path.Combine(parentDir, "maho");
            if (Directory.Exists(siblingMaho) &&
                (Directory.Exists(Path.Combine(siblingMaho, "tools")) ||
                 Directory.Exists(Path.Combine(siblingMaho, "compiler")) ||
                 Directory.Exists(Path.Combine(siblingMaho, "server"))))
                return Path.GetFullPath(siblingMaho);
        }

        // Check if running inside maho layout directly
        if (Directory.Exists(Path.Combine(baseDir, "tools")) &&
            (Directory.Exists(Path.Combine(baseDir, "compiler")) ||
             Directory.Exists(Path.Combine(baseDir, "server"))))
            return Path.GetFullPath(baseDir);

        if (!string.IsNullOrEmpty(parentDir) &&
            Directory.Exists(Path.Combine(parentDir, "tools")) &&
            (Directory.Exists(Path.Combine(parentDir, "compiler")) ||
             Directory.Exists(Path.Combine(parentDir, "server"))))
            return Path.GetFullPath(parentDir);

        return null;
    }

    /// <summary>
    /// Attempts to resolve the independent Eisho home directory (<c>~/.eisho</c> or repo <c>bin/eisho</c>).
    /// </summary>
    public static string? TryResolveEishoRoot(MiryoConfiguration? config = null, string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return Path.GetFullPath(explicitRoot);

        string? configured = config?.ResolveConfiguredEishoRoot();
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);

        // Dev/repo sibling layout: <root>/miryo/ alongside <root>/eisho/
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(baseDir);
        if (!string.IsNullOrEmpty(parentDir))
        {
            string siblingEisho = Path.Combine(parentDir, "eisho");
            if (Directory.Exists(Path.Combine(siblingEisho, "tools")) || Directory.Exists(Path.Combine(siblingEisho, "shims")))
                return Path.GetFullPath(siblingEisho);
        }

        string? envEisho = Environment.GetEnvironmentVariable(MiryoBootstrap.EishoHomeEnvVar);
        if (!string.IsNullOrWhiteSpace(envEisho) && Directory.Exists(envEisho))
            return Path.GetFullPath(envEisho);

        string defaultEisho = MiryoBootstrap.GetDefaultEishoDirectory();
        if (Directory.Exists(defaultEisho) &&
            (Directory.Exists(Path.Combine(defaultEisho, "tools")) || Directory.Exists(Path.Combine(defaultEisho, "shims"))))
            return Path.GetFullPath(defaultEisho);

        return null;
    }

    /// <summary>
    /// Resolves the active Maho frontend root directory, falling back to <see cref="AppContext.BaseDirectory"/>
    /// when no explicit or configured root is present.
    /// </summary>
    public static string GetMahoHome(MiryoConfiguration? config = null, string? explicitRoot = null) =>
        TryResolveToolchainRoot(config, explicitRoot) ?? Path.GetFullPath(AppContext.BaseDirectory);

    /// <summary> Bin directory: &lt;root&gt;/bin </summary>
    public static string GetBinDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "bin");

    /// <summary> Tools root directory: &lt;maho_root&gt;/tools </summary>
    public static string GetToolsDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "tools");

    /// <summary> Specific versioned tools directory: &lt;maho_root&gt;/tools/v{version} </summary>
    public static string GetToolDir(string version, string? home = null) =>
        Path.Combine(GetToolsDir(home), FormatVersionDir(version));

    /// <summary>
    /// Unified shims directory: <c>&lt;miryo_home&gt;/shims</c> (shared by both Miryo and Maho tools).
    /// When passed a <c>&lt;miryo_home&gt;/maho</c> path, automatically resolves up to <c>&lt;miryo_home&gt;/shims</c>.
    /// </summary>
    public static string GetShimsDir(string? home = null)
    {
        string raw = (home ?? GetMahoHome()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(Path.GetFileName(raw), "maho", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(raw);
            if (!string.IsNullOrEmpty(parent))
                return Path.Combine(parent, "shims");
        }
        return Path.Combine(raw, "shims");
    }

    /// <summary> Compiler root directory: &lt;maho_root&gt;/compiler </summary>
    public static string GetCompilerDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "compiler");

    /// <summary> Specific versioned compiler directory: &lt;maho_root&gt;/compiler/v{version} </summary>
    public static string GetCompilerDir(string version, string? home = null) =>
        Path.Combine(GetCompilerDir(home), FormatVersionDir(version));

    /// <summary> Specific versioned compiler directory (alias): &lt;maho_root&gt;/compiler/v{version} </summary>
    public static string GetCompilerSdkDir(string version, string? home = null) =>
        GetCompilerDir(version, home);

    /// <summary> Optional runtime directory: &lt;maho_root&gt;/runtime </summary>
    public static string GetRuntimeDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "runtime");

    /// <summary> Server directory: &lt;maho_root&gt;/server </summary>
    public static string GetServerDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "server");

    /// <summary> Eisho tools root directory: &lt;eisho_home&gt;/tools </summary>
    public static string GetEishoToolsDir(string eishoHome) => Path.Combine(eishoHome, "tools");

    /// <summary> Specific versioned Eisho tools directory: &lt;eisho_home&gt;/tools/v{version} </summary>
    public static string GetEishoToolDir(string version, string eishoHome) =>
        Path.Combine(GetEishoToolsDir(eishoHome), FormatVersionDir(version));

    /// <summary> Specific versioned Eisho codec directory: &lt;eisho_home&gt;/codec/v{version} </summary>
    public static string GetEishoCodecDir(string version, string eishoHome) =>
        Path.Combine(eishoHome, "codec", FormatVersionDir(version));

    /// <summary> Eisho shims directory: &lt;eisho_home&gt;/shims </summary>
    public static string GetEishoShimsDir(string eishoHome) => Path.Combine(eishoHome, "shims");

    /// <summary> Eisho root manifest path: &lt;eisho_home&gt;/manifest.json </summary>
    public static string GetEishoManifestPath(string eishoHome) => Path.Combine(eishoHome, "manifest.json");

    /// <summary> Server manager executable path: &lt;maho_root&gt;/server/server-manager </summary>
    public static string? FindServerManager(string? home = null)
    {
        string serverDir = GetServerDir(home);
        string exeName = OperatingSystem.IsWindows() ? "server-manager.exe" : "server-manager";
        string exePath = Path.Combine(serverDir, exeName);

        if (File.Exists(exePath))
            return exePath;

        string dllPath = Path.Combine(serverDir, "server-manager.dll");
        if (File.Exists(dllPath))
            return dllPath;

        string baseExe = Path.Combine(AppContext.BaseDirectory, exeName);
        if (File.Exists(baseExe))
            return baseExe;

        string baseDll = Path.Combine(AppContext.BaseDirectory, "server-manager.dll");
        if (File.Exists(baseDll))
            return baseDll;

        return null;
    }

    /// <summary>
    /// Locates <c>eil2llvmir</c> from configuration, <c>&lt;eisho_home&gt;/tools/v&lt;ver&gt;</c>,
    /// <c>&lt;eisho_home&gt;/shims</c>, repo sibling <c>eisho/tools/v&lt;ver&gt;</c>, or <c>PATH</c>.
    /// </summary>
    public static string? FindEil2LlvmIr(MiryoConfiguration? config = null, string? home = null, string? eishoVersion = null)
        => FindEishoTool("eil2llvmir", config, home, eishoVersion);

    /// <summary>
    /// Locates an Eisho runtime tool (<c>eil2llvmir</c> or <c>eisho-dump</c>) from configuration,
    /// <c>&lt;eisho_home&gt;/tools/v&lt;ver&gt;</c>, <c>&lt;eisho_home&gt;/shims</c>, repo sibling, or <c>PATH</c>.
    /// </summary>
    public static string? FindEishoTool(string toolName, MiryoConfiguration? config = null, string? home = null, string? eishoVersion = null)
    {
        string exeName = OperatingSystem.IsWindows() ? toolName + ".exe" : toolName;
        string configKey = toolName.Replace('-', '_');

        if (config is not null)
        {
            var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["exe_ext"] = OperatingSystem.IsWindows() ? ".exe" : string.Empty,
                ["eisho_version"] = NormalizeVersion(eishoVersion ?? DefaultEishoVersion)
            };
            string? resolvedEisho = TryResolveEishoRoot(config, home);
            if (resolvedEisho is not null)
                vars["eisho_home"] = resolvedEisho;

            string? fromCfg = config.FindTool(configKey, vars);
            if (fromCfg is not null)
                return fromCfg;
        }

        string? eishoRoot = TryResolveEishoRoot(config, home);
        if (eishoRoot is not null)
        {
            if (!string.IsNullOrWhiteSpace(eishoVersion))
            {
                string versioned = Path.Combine(GetEishoToolDir(eishoVersion, eishoRoot), exeName);
                if (File.Exists(versioned))
                    return Path.GetFullPath(versioned);
            }

            string toolsDir = GetEishoToolsDir(eishoRoot);
            if (Directory.Exists(toolsDir))
            {
                var versionDirs = Directory.GetDirectories(toolsDir)
                    .Select(d => (Dir: d, Name: Path.GetFileName(d)))
                    .Where(x => x.Name.Length > 1 && (x.Name[0] is 'v' or 'V') && char.IsDigit(x.Name[1]))
                    .OrderByDescending(x => NormalizeVersion(x.Name), StringComparer.Ordinal)
                    .ToList();
                foreach (var vd in versionDirs)
                {
                    string candidate = Path.Combine(vd.Dir, exeName);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
            }

            string shim = Path.Combine(GetEishoShimsDir(eishoRoot), exeName);
            if (File.Exists(shim))
                return Path.GetFullPath(shim);

            // Legacy unversioned dev fallback (eisho/tools/<exe>)
            string flat = Path.Combine(toolsDir, exeName);
            if (File.Exists(flat))
                return Path.GetFullPath(flat);
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        string colocated = Path.Combine(baseDir, exeName);
        return File.Exists(colocated) ? colocated : null;
    }

    /// <summary> Finds a host <c>clang</c> driver (<c>clang</c>, <c>clang-22</c>, ..., <c>clang-19</c>) on <c>PATH</c> or <c>/usr/bin</c>. </summary>
    public static string? FindClangLinker()
    {
        string[] names = OperatingSystem.IsWindows()
            ? ["clang.exe", "clang-22.exe", "clang-21.exe", "clang-20.exe", "clang-19.exe"]
            : ["clang", "clang-22", "clang-21", "clang-20", "clang-19"];

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (string name in names)
                {
                    string candidate = Path.Combine(dir, name);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (string name in names)
            {
                string candidate = Path.Combine("/usr/bin", name);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }

    /// <summary> Server manifest path: &lt;maho_root&gt;/server/manifest.json </summary>
    public static string GetServerManifestPath(string? home = null) =>
        Path.Combine(GetServerDir(home), "manifest.json");

    /// <summary> Root/server manifest path: &lt;maho_root&gt;/server/manifest.json (with fallback to &lt;maho_root&gt;/manifest.json) </summary>
    public static string GetRootManifestPath(string? home = null)
    {
        string legacyManifest = Path.Combine(home ?? GetMahoHome(), "manifest.json");

        if (File.Exists(legacyManifest) && !File.Exists(GetServerManifestPath(home)))
            return legacyManifest;

        return GetServerManifestPath(home);
    }

    /// <summary> Bin manifest path: &lt;root&gt;/bin/manifest.json </summary>
    public static string GetBinManifestPath(string? home = null) =>
        Path.Combine(GetBinDir(home), "manifest.json");

    /// <summary> Tool manifest path: &lt;maho_root&gt;/tools/v{version}/manifest.json </summary>
    public static string GetToolManifestPath(string version, string? home = null) =>
        Path.Combine(GetToolDir(version, home), "manifest.json");

    /// <summary> Compiler manifest path: &lt;maho_root&gt;/compiler/v{version}/manifest.json </summary>
    public static string GetCompilerManifestPath(string version, string? home = null) =>
        Path.Combine(GetCompilerDir(version, home), "manifest.json");

    /// <summary> Formats a toolchain version as a <c>v</c>-prefixed directory name (e.g. <c>"0.3"</c> -&gt; <c>"v0.3"</c>). </summary>
    public static string FormatVersionDir(string version) => $"v{NormalizeVersion(version)}";

    /// <summary>
    /// Normalizes a version string to major.minor format (e.g., "0.3.0" -> "0.3", "v0.3" -> "0.3", "1.0.0" -> "1.0").
    /// </summary>
    public static string NormalizeVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return DefaultFrontendVersion;

        version = version.Trim();
        if (version.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            version = version[1..].Trim();

        if (Version.TryParse(version, out var parsed))
            return $"{parsed.Major}.{Math.Max(0, parsed.Minor)}";

        int firstDot = version.IndexOf('.');
        if (firstDot > 0)
        {
            int secondDot = version.IndexOf('.', firstDot + 1);
            if (secondDot > 0)
                return version[..secondDot];
            return version;
        }

        return $"{version}.0";
    }
}
