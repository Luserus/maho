using System;
using System.IO;

namespace Miryo.Toolchain;

/// <summary>
/// Resolves standard layout paths within a toolchain root directory without hardcoding
/// unfinalized ecosystem environment variables or home directory assumptions.
/// </summary>
public static class MahoPaths
{
    /// <summary>
    /// Attempts to resolve a toolchain root directory from an explicit root, active <see cref="MiryoConfiguration"/>,
    /// or sibling/colocated directory layout (e.g. <c>bin/miryo</c> alongside <c>bin/maho</c>).
    /// Returns <see langword="null"/> if no toolchain root is configured or detected.
    /// </summary>
    public static string? TryResolveToolchainRoot(MiryoConfiguration? config = null, string? explicitRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRoot))
            return Path.GetFullPath(explicitRoot);

        string? configured = config?.ResolveConfiguredToolchainRoot();
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);

        string baseDir = AppContext.BaseDirectory;
        string parentDir = Path.GetDirectoryName(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? baseDir;

        // Check if running from <root>/miryo with sibling <root>/maho
        string siblingMaho = Path.Combine(parentDir, "maho");
        if (Directory.Exists(siblingMaho) &&
            (Directory.Exists(Path.Combine(siblingMaho, "tools")) ||
             Directory.Exists(Path.Combine(siblingMaho, "compiler")) ||
             Directory.Exists(Path.Combine(siblingMaho, "server"))))
            return Path.GetFullPath(siblingMaho);

        // Check if running inside maho layout directly
        if (Directory.Exists(Path.Combine(baseDir, "tools")) &&
            (Directory.Exists(Path.Combine(baseDir, "compiler")) ||
             Directory.Exists(Path.Combine(baseDir, "server"))))
            return Path.GetFullPath(baseDir);

        if (Directory.Exists(Path.Combine(parentDir, "tools")) &&
            (Directory.Exists(Path.Combine(parentDir, "compiler")) ||
             Directory.Exists(Path.Combine(parentDir, "server"))))
            return Path.GetFullPath(parentDir);

        return null;
    }

    /// <summary>
    /// Resolves the active toolchain root directory, falling back to <see cref="AppContext.BaseDirectory"/>
    /// when no explicit or configured root is present.
    /// </summary>
    public static string GetMahoHome(MiryoConfiguration? config = null, string? explicitRoot = null) =>
        TryResolveToolchainRoot(config, explicitRoot) ?? Path.GetFullPath(AppContext.BaseDirectory);

    /// <summary> Bin directory: &lt;root&gt;/bin </summary>
    public static string GetBinDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "bin");

    /// <summary> Tools root directory: &lt;root&gt;/tools </summary>
    public static string GetToolsDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "tools");

    /// <summary> Specific versioned tools directory: &lt;root&gt;/tools/v{version} </summary>
    public static string GetToolDir(string version, string? home = null) =>
        Path.Combine(GetToolsDir(home), FormatVersionDir(version));

    /// <summary> Shims directory: &lt;root&gt;/shims </summary>
    public static string GetShimsDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "shims");

    /// <summary> Compiler root directory: &lt;root&gt;/compiler </summary>
    public static string GetCompilerDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "compiler");

    /// <summary> Specific versioned compiler directory: &lt;root&gt;/compiler/v{version} </summary>
    public static string GetCompilerDir(string version, string? home = null) =>
        Path.Combine(GetCompilerDir(home), FormatVersionDir(version));

    /// <summary> Specific versioned compiler directory (alias): &lt;root&gt;/compiler/{version} </summary>
    public static string GetCompilerSdkDir(string version, string? home = null) =>
        GetCompilerDir(version, home);

    /// <summary> Optional runtime directory: &lt;root&gt;/runtime </summary>
    public static string GetRuntimeDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "runtime");

    /// <summary> Server directory: &lt;root&gt;/server </summary>
    public static string GetServerDir(string? home = null) => Path.Combine(home ?? GetMahoHome(), "server");

    /// <summary> Server manager executable path: &lt;root&gt;/server/server-manager </summary>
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

    /// <summary> Locates <c>eil2llvmir</c> inside sibling <c>eisho/tools/</c> or next to <c>miryo</c>. </summary>
    public static string? FindEil2LlvmIr(MiryoConfiguration? config = null, string? home = null)
    {
        string exeName = OperatingSystem.IsWindows() ? "eil2llvmir.exe" : "eil2llvmir";

        if (config is not null)
        {
            foreach (string candidate in config.GetToolCandidates("eil2llvmir"))
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
        }

        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string? parentDir = Path.GetDirectoryName(baseDir);
        if (!string.IsNullOrEmpty(parentDir))
        {
            string sibling = Path.Combine(parentDir, "eisho", "tools", exeName);
            if (File.Exists(sibling))
                return Path.GetFullPath(sibling);
        }

        if (!string.IsNullOrEmpty(home))
        {
            string? homeParent = Path.GetDirectoryName(home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(homeParent))
            {
                string underRoot = Path.Combine(homeParent, "eisho", "tools", exeName);
                if (File.Exists(underRoot))
                    return Path.GetFullPath(underRoot);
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

    /// <summary> Server manifest path: &lt;root&gt;/server/manifest.json </summary>
    public static string GetServerManifestPath(string? home = null) =>
        Path.Combine(GetServerDir(home), "manifest.json");

    /// <summary> Root/server manifest path: &lt;root&gt;/server/manifest.json (with fallback to &lt;root&gt;/manifest.json) </summary>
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

    /// <summary> Tool manifest path: &lt;root&gt;/tools/{version}/manifest.json </summary>
    public static string GetToolManifestPath(string version, string? home = null) =>
        Path.Combine(GetToolDir(version, home), "manifest.json");

    /// <summary> Compiler manifest path: &lt;root&gt;/compiler/{version}/manifest.json </summary>
    public static string GetCompilerManifestPath(string version, string? home = null) =>
        Path.Combine(GetCompilerDir(version, home), "manifest.json");

    /// <summary> Formats a toolchain version as a <c>v</c>-prefixed directory name (e.g. <c>"0.2"</c> -&gt; <c>"v0.2"</c>). </summary>
    public static string FormatVersionDir(string version) => $"v{NormalizeVersion(version)}";

    /// <summary>
    /// Normalizes a version string to major.minor format (e.g., "0.2.0" -> "0.2", "v0.2" -> "0.2", "1.0.0" -> "1.0").
    /// </summary>
    public static string NormalizeVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return "0.2";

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
