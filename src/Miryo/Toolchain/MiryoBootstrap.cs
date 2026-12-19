using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;

namespace Miryo.Toolchain;

/// <summary>
/// Handles single-file <c>miryo</c> bootstrapping: fetching <c>miryo.config</c> from the single
/// hardcoded default URL (or override), persisting <c>toolchain_root</c>, and updating
/// user-scoped <c>PATH</c> / environment variables cleanly across platforms.
/// </summary>
public static class MiryoBootstrap
{
    /// <summary>
    /// The only URL hardcoded into a <c>miryo</c> binary. Everything else (repositories,
    /// component mappings, channels, and build recipes) is loaded from <c>miryo.config</c>.
    /// </summary>
    public const string DefaultConfigUrl =
        "https://github.com/Luserus/maho/releases/latest/download/miryo.config";

    /// <summary>Environment variable overriding <see cref="DefaultConfigUrl"/>.</summary>
    public const string ConfigUrlEnvVar = "MIRYO_CONFIG_URL";

    /// <summary>Environment variable pointing to Miryo's own install directory.</summary>
    public const string MiryoHomeEnvVar = "MIRYO_HOME";

    /// <summary>Environment variable pointing to the installed Maho SDK root directory.</summary>
    public const string MahoHomeEnvVar = "MAHO_HOME";

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("miryo", "1.0"));
        return client;
    }

    /// <summary>Resolves the bootstrap <c>miryo.config</c> URL from explicit CLI override, <c>MIRYO_CONFIG_URL</c>, or <see cref="DefaultConfigUrl"/>.</summary>
    public static string ResolveConfigUrl(string? explicitUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitUrl))
            return explicitUrl.Trim();

        string? envUrl = Environment.GetEnvironmentVariable(ConfigUrlEnvVar);
        if (!string.IsNullOrWhiteSpace(envUrl))
            return envUrl.Trim();

        return DefaultConfigUrl;
    }

    /// <summary>Returns Miryo's own root directory (the directory containing the running <c>miryo</c> binary).</summary>
    public static string GetMiryoInstallDirectory()
    {
        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath))
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(procPath));
            if (!string.IsNullOrWhiteSpace(dir))
                return dir;
        }
        return Path.GetFullPath(AppContext.BaseDirectory);
    }

    /// <summary>Returns the default Maho SDK installation directory suggested during interactive setup.</summary>
    public static string GetDefaultSdkDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                return Path.Combine(localAppData, "Maho");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrWhiteSpace(home) ? Directory.GetCurrentDirectory() : home, ".maho");
    }

    /// <summary>Downloads (or reads from disk) and validates a <c>miryo.config</c> document.</summary>
    public static (string RawContent, MiryoConfiguration Parsed, string SourceUrlOrPath) FetchConfig(
        string? explicitUrl = null,
        HttpMessageInvoker? httpOverride = null)
    {
        string source = ResolveConfigUrl(explicitUrl);
        string raw;

        if (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var invoker = httpOverride ?? SharedHttpClient;
            using var req = new HttpRequestMessage(HttpMethod.Get, source);
            using var resp = invoker.SendAsync(req, default).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Failed to download miryo.config from '{source}' (HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}).");
            raw = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
        else
        {
            string localPath = source.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? new Uri(source).LocalPath
                : Path.GetFullPath(source);
            if (!File.Exists(localPath))
                throw new FileNotFoundException($"Bootstrap miryo.config not found at '{localPath}'.", localPath);
            raw = File.ReadAllText(localPath);
            source = localPath;
        }

        if (string.IsNullOrWhiteSpace(raw))
            throw new InvalidOperationException($"Downloaded miryo.config from '{source}' is empty.");

        string parseDir = GetMiryoInstallDirectory();
        var parsed = MiryoConfiguration.Parse(raw, parseDir, configFilePath: null, isLoadedFromDisk: false);
        return (raw, parsed, source);
    }

    /// <summary>
    /// Idempotently writes or updates a string setting (<c>key = "value"</c>) inside <paramref name="section"/>
    /// in <paramref name="configPath"/> while preserving unrelated sections and comments.
    /// </summary>
    public static void PersistConfigString(string configPath, string section, string key, string value)
    {
        string escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
        string assignment = $"{key} = \"{escaped}\"";
        string dir = Path.GetDirectoryName(Path.GetFullPath(configPath))!;
        Directory.CreateDirectory(dir);

        if (!File.Exists(configPath))
        {
            File.WriteAllText(configPath, $"[{section}]\n{assignment}\n");
            return;
        }

        var lines = File.ReadAllLines(configPath).ToList();
        string sectionHeader = $"[{section}]";
        int sectionIdx = -1;
        int nextSectionIdx = lines.Count;
        var keyPattern = new Regex($@"^\s*{Regex.Escape(key)}\s*=", RegexOptions.IgnoreCase);

        for (int i = 0; i < lines.Count; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (sectionIdx >= 0)
                {
                    nextSectionIdx = i;
                    break;
                }
                if (string.Equals(trimmed, sectionHeader, StringComparison.OrdinalIgnoreCase))
                    sectionIdx = i;
            }
            else if (sectionIdx >= 0 && keyPattern.IsMatch(lines[i]))
            {
                lines[i] = assignment;
                File.WriteAllLines(configPath, lines);
                return;
            }
        }

        if (sectionIdx >= 0)
        {
            int insertAt = nextSectionIdx;
            while (insertAt > sectionIdx + 1 && string.IsNullOrWhiteSpace(lines[insertAt - 1]))
                insertAt--;
            lines.Insert(insertAt, assignment);
        }
        else
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
                lines.Add(string.Empty);
            lines.Add(sectionHeader);
            lines.Add(assignment);
        }

        File.WriteAllLines(configPath, lines);
    }
}

/// <summary>
/// Manages idempotent, reversible user-level <c>PATH</c> and environment variable updates for
/// <c>MIRYO_HOME</c> / <c>&lt;miryo-dir&gt;</c> and <c>MAHO_HOME</c> / <c>&lt;sdk-dir&gt;/shims</c>.
/// </summary>
public static class EnvironmentUpdater
{
    private const string MiryoStartMarker = "# >>> miryo initialize >>>";
    private const string MiryoEndMarker = "# <<< miryo initialize <<<";
    private const string MahoStartMarker = "# >>> maho sdk initialize >>>";
    private const string MahoEndMarker = "# <<< maho sdk initialize <<<";

    /// <summary>Applies or removes <c>MIRYO_HOME</c> and <c>&lt;miryo-dir&gt;</c> on user <c>PATH</c>.</summary>
    public static string ConfigureMiryoEnvironment(
        string miryoDir,
        bool remove = false,
        string? homeDirOverride = null,
        string? shellOverride = null,
        bool? isWindowsOverride = null)
    {
        string fullDir = Path.GetFullPath(miryoDir);
        bool isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (isWindows && homeDirOverride is null)
            return UpdateWindowsUserEnv(MiryoBootstrap.MiryoHomeEnvVar, fullDir, fullDir, remove);

        var targets = GetUnixShellProfiles(homeDirOverride, shellOverride);
        string block = BuildUnixBlock(MiryoStartMarker, MiryoEndMarker, MiryoBootstrap.MiryoHomeEnvVar, fullDir, fullDir, shellOverride, homeDirOverride);
        foreach (string profile in targets)
            UpdateMarkedBlock(profile, MiryoStartMarker, MiryoEndMarker, remove ? null : block);

        return targets.Count > 0
            ? (remove ? $"Removed MIRYO_HOME/PATH entries from {string.Join(", ", targets)}." : $"Updated MIRYO_HOME and PATH in {string.Join(", ", targets)}. Run 'source {targets[0]}' or open a new terminal to apply changes.")
            : "No shell profile found to update.";
    }

    /// <summary>Applies or removes <c>MAHO_HOME</c> and <c>&lt;sdk-dir&gt;/shims</c> on user <c>PATH</c>.</summary>
    public static string ConfigureMahoSdkEnvironment(
        string sdkDir,
        bool remove = false,
        string? homeDirOverride = null,
        string? shellOverride = null,
        bool? isWindowsOverride = null)
    {
        string fullSdk = Path.GetFullPath(sdkDir);
        string shimsDir = MahoPaths.GetShimsDir(fullSdk);
        bool isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (isWindows && homeDirOverride is null)
            return UpdateWindowsUserEnv(MiryoBootstrap.MahoHomeEnvVar, fullSdk, shimsDir, remove);

        var targets = GetUnixShellProfiles(homeDirOverride, shellOverride);
        string block = BuildUnixBlock(MahoStartMarker, MahoEndMarker, MiryoBootstrap.MahoHomeEnvVar, fullSdk, shimsDir, shellOverride, homeDirOverride);
        foreach (string profile in targets)
            UpdateMarkedBlock(profile, MahoStartMarker, MahoEndMarker, remove ? null : block);

        return targets.Count > 0
            ? (remove ? $"Removed MAHO_HOME/PATH entries from {string.Join(", ", targets)}." : $"Updated MAHO_HOME and PATH in {string.Join(", ", targets)}. Run 'source {targets[0]}' or open a new terminal to apply changes.")
            : "No shell profile found to update.";
    }

    /// <summary>Returns shell profile file paths matching the user's login shell.</summary>
    public static IReadOnlyList<string> GetUnixShellProfiles(string? homeDirOverride = null, string? shellOverride = null)
    {
        string home = homeDirOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return [];

        string shell = (shellOverride ?? Environment.GetEnvironmentVariable("SHELL") ?? string.Empty).ToLowerInvariant();
        var profiles = new List<string>();

        if (shell.Contains("fish"))
        {
            profiles.Add(Path.Combine(home, ".config", "fish", "config.fish"));
            return profiles;
        }

        if (shell.Contains("zsh"))
        {
            profiles.Add(Path.Combine(home, ".zshrc"));
            return profiles;
        }

        if (shell.Contains("bash"))
        {
            string bashrc = Path.Combine(home, ".bashrc");
            profiles.Add(bashrc);
            string profile = Path.Combine(home, ".profile");
            // Avoid duplicating blocks in ~/.profile when it already sources ~/.bashrc (standard on Ubuntu/Debian/Mint).
            if (File.Exists(profile) && !File.ReadAllText(profile).Contains(".bashrc", StringComparison.Ordinal))
                profiles.Add(profile);
            return profiles;
        }

        profiles.Add(Path.Combine(home, ".profile"));
        return profiles;
    }

    /// <summary>Formats manual instructions to add a directory and environment variable without modifying disk.</summary>
    public static string FormatManualInstructions(string envVarName, string homeDir, string pathDir)
    {
        if (OperatingSystem.IsWindows())
            return $"  setx {envVarName} \"{homeDir}\"\n  Add \"{pathDir}\" to your user PATH.";

        string homeExpr = FormatHomeExpression(homeDir, homeDirOverride: null);
        string pathExpr = FormatPathExpression(envVarName, homeDir, pathDir, homeDirOverride: null);
        string shell = (Environment.GetEnvironmentVariable("SHELL") ?? string.Empty).ToLowerInvariant();
        if (shell.Contains("fish"))
            return $"  set -gx {envVarName} \"{homeExpr}\"\n  fish_add_path -g -a \"{pathExpr}\"";

        return $"  export {envVarName}=\"{homeExpr}\"\n  export PATH=\"$PATH:{pathExpr}\"";
    }

    private static string BuildUnixBlock(string startMarker, string endMarker, string envVar, string homeDir, string pathDir, string? shellOverride, string? homeDirOverride = null)
    {
        string shell = (shellOverride ?? Environment.GetEnvironmentVariable("SHELL") ?? string.Empty).ToLowerInvariant();
        string homeExpr = FormatHomeExpression(homeDir, homeDirOverride);
        string pathExpr = FormatPathExpression(envVar, homeDir, pathDir, homeDirOverride);
        var sb = new StringBuilder();
        sb.AppendLine(startMarker);
        if (shell.Contains("fish"))
        {
            sb.AppendLine($"set -gx {envVar} \"{pathEscape(homeExpr)}\"");
            sb.AppendLine($"fish_add_path -g -a \"{pathEscape(pathExpr)}\"");
        }
        else
        {
            sb.AppendLine($"export {envVar}=\"{pathEscape(homeExpr)}\"");
            sb.AppendLine($"export PATH=\"$PATH:{pathEscape(pathExpr)}\"");
        }
        sb.Append(endMarker);
        return sb.ToString();

        static string pathEscape(string p) => p.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }

    private static string FormatHomeExpression(string targetDir, string? homeDirOverride)
    {
        string userHome = (homeDirOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).TrimEnd('/', '\\');
        string normTarget = targetDir.TrimEnd('/', '\\');
        if (!string.IsNullOrEmpty(userHome))
        {
            if (string.Equals(normTarget, userHome, StringComparison.Ordinal))
                return "$HOME";
            if (normTarget.StartsWith(userHome + "/", StringComparison.Ordinal) ||
                normTarget.StartsWith(userHome + "\\", StringComparison.Ordinal))
            {
                string suffix = normTarget[(userHome.Length + 1)..].Replace('\\', '/');
                return $"$HOME/{suffix}";
            }
        }
        return targetDir;
    }

    private static string FormatPathExpression(string envVar, string homeDir, string pathDir, string? homeDirOverride)
    {
        string normHome = homeDir.TrimEnd('/', '\\');
        string normPath = pathDir.TrimEnd('/', '\\');
        if (string.Equals(normHome, normPath, StringComparison.Ordinal))
            return $"${envVar}";
        if (normPath.StartsWith(normHome + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            normPath.StartsWith(normHome + "/", StringComparison.Ordinal))
        {
            string suffix = normPath[(normHome.Length + 1)..].Replace('\\', '/');
            return $"${envVar}/{suffix}";
        }
        return FormatHomeExpression(pathDir, homeDirOverride);
    }

    private static void UpdateMarkedBlock(string profilePath, string startMarker, string endMarker, string? newBlock)
    {
        string? dir = Path.GetDirectoryName(profilePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string existing = File.Exists(profilePath) ? File.ReadAllText(profilePath) : string.Empty;
        int start = existing.IndexOf(startMarker, StringComparison.Ordinal);
        int end = start >= 0 ? existing.IndexOf(endMarker, start, StringComparison.Ordinal) : -1;

        string updated;
        if (start >= 0 && end >= 0)
        {
            int afterEnd = end + endMarker.Length;
            while (afterEnd < existing.Length && (existing[afterEnd] == '\r' || existing[afterEnd] == '\n'))
                afterEnd++;

            string prefix = existing[..start];
            string suffix = existing[afterEnd..];
            updated = newBlock is null
                ? prefix + suffix
                : prefix + newBlock + Environment.NewLine + suffix;
        }
        else if (newBlock is null)
        {
            return;
        }
        else
        {
            string sep = existing.Length == 0 || existing.EndsWith('\n') ? Environment.NewLine : Environment.NewLine + Environment.NewLine;
            updated = existing + sep + newBlock + Environment.NewLine;
        }

        File.WriteAllText(profilePath, updated);
    }

    private static string UpdateWindowsUserEnv(string envVar, string homeDir, string pathDir, bool remove)
    {
        if (remove)
        {
            string? curHome = Environment.GetEnvironmentVariable(envVar, EnvironmentVariableTarget.User);
            if (string.Equals(curHome, homeDir, StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable(envVar, null, EnvironmentVariableTarget.User);
        }
        else
        {
            Environment.SetEnvironmentVariable(envVar, homeDir, EnvironmentVariableTarget.User);
        }

        string currentPath = Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? string.Empty;
        var entries = currentPath
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (remove)
        {
            entries.RemoveAll(e => string.Equals(e.TrimEnd('\\'), pathDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        }
        else if (!entries.Any(e => string.Equals(e.TrimEnd('\\'), pathDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
        {
            entries.Add(pathDir);
        }

        Environment.SetEnvironmentVariable("PATH", string.Join(';', entries), EnvironmentVariableTarget.User);
        return remove
            ? $"Removed {envVar} and '{pathDir}' from user PATH."
            : $"Set user {envVar}='{homeDir}' and updated user PATH with '{pathDir}'. Restart open terminals to pick up changes.";
    }
}

