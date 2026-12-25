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

    /// <summary>Environment variable pointing to the unified Miryo/Maho home directory (<c>~/.miryo</c>).</summary>
    public const string MiryoHomeEnvVar = "MIRYO_HOME";

    /// <summary>Environment variable pointing to the frontend-independent Eisho home directory (<c>~/.eisho</c>).</summary>
    public const string EishoHomeEnvVar = "EISHO_HOME";

    /// <summary>Default maximum retry attempts for transient network/download failures.</summary>
    public const int DefaultMaxRetries = 3;

    /// <summary>Default per-attempt timeout in seconds when waiting to connect / receive response headers.</summary>
    public const int DefaultConnectTimeoutSeconds = 30;

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("miryo", "0.3"));
        return client;
    }

    /// <summary>
    /// Executes an HTTP request with retry logic for transient connection errors, timeouts, HTTP 429, and 5xx responses.
    /// Reports retry progress as <c>Couldn't connect to '...' (...). Retrying [N/Max]...</c>.
    /// </summary>
    internal static HttpResponseMessage SendWithRetry(
        Func<HttpRequestMessage> requestFactory,
        string displayUrl,
        HttpMessageInvoker? httpOverride = null,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead,
        int maxRetries = DefaultMaxRetries,
        int timeoutSeconds = DefaultConnectTimeoutSeconds,
        TextWriter? progressOutput = null,
        int retryDelayMs = 1000,
        System.Threading.CancellationToken cancellationToken = default)
    {
        var invoker = httpOverride ?? SharedHttpClient;
        int clampedRetries = Math.Max(0, maxRetries);

        for (int attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var attemptCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (timeoutSeconds > 0)
                attemptCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            using var req = requestFactory();
            HttpResponseMessage? resp = null;
            string? failureReason = null;
            Exception? capturedEx = null;

            try
            {
                resp = invoker is HttpClient client
                    ? client.SendAsync(req, completionOption, attemptCts.Token).GetAwaiter().GetResult()
                    : invoker.SendAsync(req, attemptCts.Token).GetAwaiter().GetResult();

                if (IsTransientStatusCode(resp.StatusCode) && attempt < clampedRetries)
                {
                    failureReason = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}".Trim();
                    resp.Dispose();
                    resp = null;
                }
                else
                {
                    return resp;
                }
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                capturedEx = new TimeoutException($"Timed out after {timeoutSeconds}s connecting to '{displayUrl}'.", ex);
                failureReason = $"timed out after {timeoutSeconds}s";
            }
            catch (HttpRequestException ex)
            {
                capturedEx = ex;
                failureReason = ex.Message;
            }

            if (attempt >= clampedRetries)
            {
                if (capturedEx is not null)
                    throw capturedEx;
                return resp!;
            }

            progressOutput?.WriteLine($"Couldn't connect to '{displayUrl}' ({failureReason}). Retrying [{attempt + 1}/{clampedRetries}]...");
            if (retryDelayMs > 0)
            {
                int delay = retryDelayMs * (attempt + 1);
                System.Threading.Thread.Sleep(delay);
            }
        }
    }

    private static bool IsTransientStatusCode(System.Net.HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return code == 408 || code == 429 || code >= 500;
    }

    /// <summary>Returns the configured HTTP retry limit from <c>[network] max_retries</c> or <see cref="DefaultMaxRetries"/>.</summary>
    public static int ResolveMaxRetries(MiryoConfiguration? config)
    {
        int configured = config?.GetInt("network", "max_retries", DefaultMaxRetries) ?? DefaultMaxRetries;
        return Math.Max(0, configured);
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

    /// <summary>Returns Miryo's own root directory (the directory containing the real <c>miryo</c> binary, following symlinks).</summary>
    public static string GetMiryoInstallDirectory()
    {
        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath))
        {
            string fullProc = Path.GetFullPath(procPath);
            try
            {
                var target = File.ResolveLinkTarget(fullProc, returnFinalTarget: true);
                if (target is not null)
                    fullProc = target.FullName;
            }
            catch { }

            string? dir = Path.GetDirectoryName(fullProc);
            if (!string.IsNullOrWhiteSpace(dir))
                return dir;
        }
        return Path.GetFullPath(AppContext.BaseDirectory);
    }

    /// <summary>
    /// Returns the colocated <c>miryo.config</c> path for a Miryo installation (<c>&lt;miryo_home&gt;/miryo/miryo.config</c>).
    /// </summary>
    public static string GetMiryoConfigPath(string miryoDir)
    {
        string full = Path.GetFullPath(miryoDir).TrimEnd('/', '\\');
        string homeRoot = GetMiryoHomeRoot(full);
        return Path.Combine(homeRoot, "miryo", "miryo.config");
    }

    /// <summary>
    /// Returns the unified Miryo home root (<c>~/.miryo</c>) for a binary directory (stepping up one level when running inside <c>&lt;home&gt;/miryo/</c>).
    /// </summary>
    public static string GetMiryoHomeRoot(string miryoBinDir)
    {
        string full = Path.GetFullPath(miryoBinDir).TrimEnd('/', '\\');
        if (string.Equals(Path.GetFileName(full), "miryo", StringComparison.OrdinalIgnoreCase))
        {
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent))
                return parent;
        }
        return full;
    }

    /// <summary>Returns <see langword="true"/> if a <c>miryo.config</c> exists at <paramref name="explicitConfigPath"/> or beside <c>miryo</c> (in <paramref name="miryoDir"/> or <c>&lt;miryoDir&gt;/miryo/</c>).</summary>
    public static bool IsMiryoInitialized(string miryoDir, string? explicitConfigPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitConfigPath))
            return File.Exists(Path.GetFullPath(explicitConfigPath));

        if (string.IsNullOrWhiteSpace(miryoDir))
            return false;

        string full = Path.GetFullPath(miryoDir).TrimEnd('/', '\\');
        return File.Exists(Path.Combine(full, "miryo.config")) ||
               File.Exists(Path.Combine(full, "miryo", "miryo.config"));
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="miryoDir"/> is already inside the canonical Miryo home
    /// (e.g., <c>~/.miryo</c> / <c>~/.miryo/miryo</c>) or already contains an initialized <c>miryo.config</c>.
    /// Extracted release archives that only contain <c>miryo-update</c> / <c>manifest.json</c> return <see langword="false"/>
    /// so <c>miryo init</c> still prompts to relocate into <c>~/.miryo</c>.
    /// </summary>
    public static bool IsAlreadyInValidMiryoLocation(string miryoDir, string? homeDirOverride = null)
    {
        if (string.IsNullOrWhiteSpace(miryoDir))
            return false;

        string fullDir = Path.GetFullPath(miryoDir).TrimEnd('/', '\\');
        string canonicalDefault = !string.IsNullOrWhiteSpace(homeDirOverride) && !OperatingSystem.IsWindows()
            ? Path.GetFullPath(Path.Combine(homeDirOverride, ".miryo")).TrimEnd('/', '\\')
            : Path.GetFullPath(GetDefaultMiryoDirectory()).TrimEnd('/', '\\');
        string canonicalBin = Path.Combine(canonicalDefault, "miryo");

        if (string.Equals(fullDir, canonicalDefault, StringComparison.Ordinal) ||
            string.Equals(fullDir, canonicalBin, StringComparison.Ordinal))
            return true;

        return File.Exists(Path.Combine(fullDir, "miryo.config")) ||
               File.Exists(Path.Combine(fullDir, "miryo", "miryo.config"));
    }

    /// <summary>Returns the default unified Miryo/Maho home directory (<c>~/.miryo</c> / <c>%LOCALAPPDATA%\Miryo</c>).</summary>
    public static string GetDefaultMiryoDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                return Path.Combine(localAppData, "Miryo");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrWhiteSpace(home) ? Directory.GetCurrentDirectory() : home, ".miryo");
    }

    /// <summary>Returns the default independent Eisho home directory (<c>~/.eisho</c> / <c>%LOCALAPPDATA%\Eisho</c>).</summary>
    public static string GetDefaultEishoDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
                return Path.Combine(localAppData, "Eisho");
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(string.IsNullOrWhiteSpace(home) ? Directory.GetCurrentDirectory() : home, ".eisho");
    }

    /// <summary>
    /// Copies <c>miryo</c> (plus <c>miryo-update</c>, its companion manifest, and <c>miryo.config</c> when present)
    /// from <paramref name="sourceDir"/> into <c>&lt;targetDir&gt;/miryo/</c>, preserving Unix execute permissions.
    /// Removes the original files immediately when permitted by the OS, or reports locked running executables in
    /// <see cref="MiryoRelocationResult.DeferredDeletePaths"/> for post-exit cleanup.
    /// </summary>
    public static MiryoRelocationResult RelocateMiryo(
        string sourceDir,
        string targetDir,
        string? currentExePath = null,
        string? configPath = null,
        bool deleteOldFiles = true,
        bool? isWindowsOverride = null)
    {
        string fullSource = Path.GetFullPath(sourceDir).TrimEnd('/', '\\');
        string fullTargetHome = GetMiryoHomeRoot(targetDir);
        string fullTargetMiryoDir = Path.Combine(fullTargetHome, "miryo");
        string targetConfigPath = Path.Combine(fullTargetMiryoDir, "miryo.config");
        bool isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        string exeExt = isWindows ? ".exe" : string.Empty;
        string canonicalExeName = "miryo" + exeExt;

        string? resolvedExe = !string.IsNullOrWhiteSpace(currentExePath) ? Path.GetFullPath(currentExePath) : Environment.ProcessPath;
        bool isSameDir = string.Equals(fullSource, fullTargetMiryoDir, StringComparison.Ordinal);
        bool needsRenameInPlace = isSameDir &&
            !string.IsNullOrWhiteSpace(resolvedExe) &&
            IsMiryoExecutableName(Path.GetFileNameWithoutExtension(resolvedExe)) &&
            !string.Equals(Path.GetFileName(resolvedExe), canonicalExeName, StringComparison.Ordinal);

        if (isSameDir && !needsRenameInPlace)
        {
            return new MiryoRelocationResult(
                Moved: false,
                TargetDir: fullTargetHome,
                TargetExePath: currentExePath,
                TargetConfigPath: File.Exists(targetConfigPath) ? targetConfigPath : null,
                DeferredDeletePaths: []);
        }

        Directory.CreateDirectory(fullTargetMiryoDir);

        var oldFilesToRemove = new List<string>();
        string? copiedExePath = null;
        string? copiedConfigPath = null;

        // 1. Copy and normalize the running miryo* executable (e.g., miryo-linux-x64 -> miryo,
        //    miryo-win-x64.exe -> miryo.exe); skip if hosted under dotnet.exe / dotnet during dev/tests.
        string targetExe = Path.Combine(fullTargetMiryoDir, canonicalExeName);
        if (!string.IsNullOrWhiteSpace(resolvedExe) && File.Exists(resolvedExe))
        {
            string exeBaseName = Path.GetFileNameWithoutExtension(resolvedExe);
            if (IsMiryoExecutableName(exeBaseName))
            {
                if (!string.Equals(resolvedExe, targetExe, StringComparison.Ordinal))
                {
                    CopyFileWithMode(resolvedExe, targetExe, isWindows);
                    oldFilesToRemove.Add(resolvedExe);
                }
                copiedExePath = targetExe;
            }
        }
        else if (!isSameDir)
        {
            string candidateExe = Path.Combine(fullSource, canonicalExeName);
            if (File.Exists(candidateExe))
            {
                CopyFileWithMode(candidateExe, targetExe, isWindows);
                copiedExePath = targetExe;
                oldFilesToRemove.Add(candidateExe);
            }
        }

        // 2. Copy miryo-update (and its manifest.json only when miryo-update is co-located) if present.
        if (!isSameDir)
        {
            string updaterSource = Path.Combine(fullSource, "miryo-update" + exeExt);
            if (File.Exists(updaterSource))
            {
                string updaterTarget = Path.Combine(fullTargetMiryoDir, Path.GetFileName(updaterSource));
                if (!string.Equals(updaterSource, updaterTarget, StringComparison.Ordinal))
                {
                    CopyFileWithMode(updaterSource, updaterTarget, isWindows);
                    oldFilesToRemove.Add(updaterSource);
                }

                string manifestSource = Path.Combine(fullSource, "manifest.json");
                if (File.Exists(manifestSource))
                {
                    string manifestTarget = Path.Combine(fullTargetMiryoDir, "manifest.json");
                    if (!string.Equals(manifestSource, manifestTarget, StringComparison.Ordinal))
                    {
                        CopyFileWithMode(manifestSource, manifestTarget, isWindows);
                        oldFilesToRemove.Add(manifestSource);
                    }
                }
            }

            // 3. Copy miryo.config into <miryo_home>/miryo/miryo.config if present.
            string sourceConfig = !string.IsNullOrWhiteSpace(configPath)
                ? Path.GetFullPath(configPath)
                : Path.Combine(fullSource, "miryo.config");
            if (File.Exists(sourceConfig))
            {
                if (!string.Equals(sourceConfig, targetConfigPath, StringComparison.Ordinal))
                {
                    CopyFileWithMode(sourceConfig, targetConfigPath, isWindows);
                    copiedConfigPath = targetConfigPath;
                    if (string.Equals(Path.GetDirectoryName(sourceConfig)?.TrimEnd('/', '\\'), fullSource, StringComparison.Ordinal))
                        oldFilesToRemove.Add(sourceConfig);
                }
                else
                {
                    copiedConfigPath = targetConfigPath;
                }
            }
        }
        else
        {
            if (File.Exists(targetConfigPath))
                copiedConfigPath = targetConfigPath;
        }

        // 4. Delete originals. Never delete sourceDir itself (it may be ~/Downloads or a shared folder).
        var deferredDeletes = new List<string>();
        if (deleteOldFiles)
        {
            foreach (string oldFile in oldFilesToRemove)
            {
                if (!File.Exists(oldFile))
                    continue;

                bool isRunningExe = isWindows &&
                    !string.IsNullOrWhiteSpace(resolvedExe) &&
                    string.Equals(Path.GetFullPath(oldFile), Path.GetFullPath(resolvedExe), StringComparison.OrdinalIgnoreCase);

                if (isRunningExe)
                {
                    deferredDeletes.Add(oldFile);
                    continue;
                }

                try
                {
                    File.Delete(oldFile);
                }
                catch (IOException)
                {
                    deferredDeletes.Add(oldFile);
                }
                catch (UnauthorizedAccessException)
                {
                    deferredDeletes.Add(oldFile);
                }
            }
        }

        return new MiryoRelocationResult(
            Moved: true,
            TargetDir: fullTargetHome,
            TargetExePath: copiedExePath,
            TargetConfigPath: copiedConfigPath,
            DeferredDeletePaths: deferredDeletes);
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="dir"/> appears to contain an existing Maho frontend layout (<c>tools/</c>, <c>compiler/</c>, <c>server/</c>).</summary>
    public static bool HasMahoSdkLayout(string dir)
    {
        if (!Directory.Exists(dir))
            return false;

        string layout = Directory.Exists(Path.Combine(dir, "maho")) ? Path.Combine(dir, "maho") : dir;
        if (File.Exists(Path.Combine(layout, "server", "manifest.json")) ||
            File.Exists(Path.Combine(layout, "manifest.json")))
        {
            return true;
        }

        int markerDirs = 0;
        if (Directory.Exists(Path.Combine(layout, "tools"))) markerDirs++;
        if (Directory.Exists(Path.Combine(layout, "compiler"))) markerDirs++;
        if (Directory.Exists(Path.Combine(layout, "server"))) markerDirs++;
        return markerDirs >= 2;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="dir"/> appears to contain an existing Eisho layout (<c>tools/</c>, <c>codec/</c>, <c>shims/</c>).</summary>
    public static bool HasEishoLayout(string dir)
    {
        if (!Directory.Exists(dir))
            return false;

        if (File.Exists(Path.Combine(dir, "manifest.json")))
            return true;

        int markerDirs = 0;
        if (Directory.Exists(Path.Combine(dir, "tools"))) markerDirs++;
        if (Directory.Exists(Path.Combine(dir, "codec"))) markerDirs++;
        if (Directory.Exists(Path.Combine(dir, "shims"))) markerDirs++;
        return markerDirs >= 1;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="dir"/> appears to contain an existing Miryo installation.</summary>
    public static bool HasMiryoLayout(string dir)
    {
        if (!Directory.Exists(dir))
            return false;

        if (Directory.Exists(Path.Combine(dir, "miryo")) ||
            Directory.Exists(Path.Combine(dir, "maho")) ||
            Directory.Exists(Path.Combine(dir, "shims")) ||
            File.Exists(Path.Combine(dir, "miryo")) ||
            File.Exists(Path.Combine(dir, "miryo.exe")) ||
            File.Exists(Path.Combine(dir, "miryo.config")) ||
            File.Exists(Path.Combine(dir, "miryo-update")) ||
            File.Exists(Path.Combine(dir, "miryo-update.exe")))
        {
            return true;
        }

        foreach (string file in Directory.EnumerateFiles(dir, "miryo-*"))
        {
            if (IsMiryoExecutableName(Path.GetFileNameWithoutExtension(file)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Removes known Maho frontend layout entries (<c>tools</c>, <c>compiler</c>, <c>server</c>, <c>manifest.json</c>)
    /// and Maho shims from unified <c>shims/</c>, leaving <c>miryo/</c> intact.
    /// </summary>
    public static MiryoCleanupResult CleanupSdkDirectory(string sdkRoot)
    {
        string fullRoot = Path.GetFullPath(sdkRoot).TrimEnd('/', '\\');
        var removed = new List<string>();
        var deferred = new List<string>();
        if (!Directory.Exists(fullRoot))
            return new MiryoCleanupResult(removed, deferred, RemovedDirectory: false);

        string nestedMaho = Path.Combine(fullRoot, "maho");
        string layoutRoot = Directory.Exists(nestedMaho) ? nestedMaho : fullRoot;

        foreach (string subDir in new[] { "tools", "compiler", "server" })
        {
            string path = Path.Combine(layoutRoot, subDir);
            if (!Directory.Exists(path))
                continue;
            try
            {
                Directory.Delete(path, recursive: true);
                removed.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                deferred.Add(path);
            }
        }

        string manifestPath = Path.Combine(layoutRoot, "manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                File.Delete(manifestPath);
                removed.Add(manifestPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                deferred.Add(manifestPath);
            }
        }

        // Remove Maho tool shims from unified shims/ without removing miryo/miryo-update shims.
        // Note: use FileOrSymlinkExists because deleting maho/tools first turns Unix shims into dangling symlinks,
        // for which File.Exists() returns false.
        string shimsDir = MahoPaths.GetShimsDir(fullRoot);
        if (Directory.Exists(shimsDir))
        {
            foreach (string shimName in new[] { "mahoc", "mahoc.cmd", "maho-server", "maho-server.cmd", "server-manager", "server-manager.cmd" })
            {
                string shimPath = Path.Combine(shimsDir, shimName);
                if (!FileOrSymlinkExists(shimPath))
                    continue;
                try
                {
                    File.Delete(shimPath);
                    removed.Add(shimPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    deferred.Add(shimPath);
                }
            }
            TryDeleteIfEmpty(shimsDir, removed);
        }

        if (!string.Equals(layoutRoot, fullRoot, StringComparison.Ordinal))
            TryDeleteIfEmpty(layoutRoot, removed);

        bool removedRoot = TryDeleteIfEmpty(fullRoot, removed);
        return new MiryoCleanupResult(removed, deferred, removedRoot);
    }

    /// <summary>
    /// Removes known Eisho layout entries (<c>tools</c>, <c>codec</c>, <c>shims</c>, <c>manifest.json</c>)
    /// from <paramref name="eishoRoot"/> and deletes <paramref name="eishoRoot"/> itself only if empty afterward.
    /// </summary>
    public static MiryoCleanupResult CleanupEishoDirectory(string eishoRoot)
    {
        string fullRoot = Path.GetFullPath(eishoRoot).TrimEnd('/', '\\');
        var removed = new List<string>();
        var deferred = new List<string>();
        if (!Directory.Exists(fullRoot))
            return new MiryoCleanupResult(removed, deferred, RemovedDirectory: false);

        foreach (string subDir in new[] { "tools", "codec", "shims" })
        {
            string path = Path.Combine(fullRoot, subDir);
            if (!Directory.Exists(path))
                continue;
            try
            {
                Directory.Delete(path, recursive: true);
                removed.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                deferred.Add(path);
            }
        }

        string manifestPath = Path.Combine(fullRoot, "manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                File.Delete(manifestPath);
                removed.Add(manifestPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                deferred.Add(manifestPath);
            }
        }

        bool removedRoot = TryDeleteIfEmpty(fullRoot, removed);
        return new MiryoCleanupResult(removed, deferred, removedRoot);
    }

    /// <summary>
    /// Removes known Miryo files from <paramref name="miryoDir"/> (handling both <c>&lt;miryo_home&gt;/miryo/</c> and flat layouts,
    /// never deleting unrelated files) and removes Miryo shims from unified <c>shims/</c>. Deletes empty directories afterward.
    /// On Windows, a locked running <c>miryo*.exe</c> is returned in <see cref="MiryoCleanupResult.DeferredDeletePaths"/>.
    /// </summary>
    public static MiryoCleanupResult CleanupMiryoDirectory(
        string miryoDir,
        string? currentExePath = null,
        bool? isWindowsOverride = null)
    {
        string fullDir = Path.GetFullPath(miryoDir).TrimEnd('/', '\\');
        bool isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        var removed = new List<string>();
        var deferred = new List<string>();
        if (!Directory.Exists(fullDir))
            return new MiryoCleanupResult(removed, deferred, RemovedDirectory: false);

        string exeExt = isWindows ? ".exe" : string.Empty;
        string? resolvedExe = !string.IsNullOrWhiteSpace(currentExePath) ? Path.GetFullPath(currentExePath) : Environment.ProcessPath;

        string homeRoot = GetMiryoHomeRoot(fullDir);
        string binSubDir = Path.Combine(homeRoot, "miryo");
        var searchDirs = new List<string>();
        if (Directory.Exists(binSubDir))
            searchDirs.Add(binSubDir);
        searchDirs.Add(homeRoot);

        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (string dir in searchDirs.Distinct(StringComparer.Ordinal))
        {
            bool hasUpdater = File.Exists(Path.Combine(dir, "miryo-update" + exeExt));
            foreach (string name in new[] { "miryo", "miryo.exe", "miryo-update", "miryo-update.exe", "miryo.config" })
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p))
                    candidates.Add(p);
            }

            if (hasUpdater)
            {
                string manifestPath = Path.Combine(dir, "manifest.json");
                if (File.Exists(manifestPath))
                    candidates.Add(manifestPath);
            }

            foreach (string file in Directory.EnumerateFiles(dir, "miryo-*"))
            {
                if (IsMiryoExecutableName(Path.GetFileNameWithoutExtension(file)))
                    candidates.Add(Path.GetFullPath(file));
            }
        }

        string shimsDir = Path.Combine(homeRoot, "shims");
        if (Directory.Exists(shimsDir))
        {
            foreach (string shimName in new[] { "miryo", "miryo.cmd", "miryo-update", "miryo-update.cmd" })
            {
                string shimPath = Path.Combine(shimsDir, shimName);
                if (FileOrSymlinkExists(shimPath))
                    candidates.Add(shimPath);
            }
        }

        foreach (string file in candidates)
        {
            bool isRunningExe = isWindows &&
                !string.IsNullOrWhiteSpace(resolvedExe) &&
                string.Equals(Path.GetFullPath(file), resolvedExe, StringComparison.OrdinalIgnoreCase);

            if (isRunningExe)
            {
                deferred.Add(file);
                continue;
            }

            try
            {
                File.Delete(file);
                removed.Add(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                deferred.Add(file);
            }
        }

        if (Directory.Exists(binSubDir))
            TryDeleteIfEmpty(binSubDir, removed);
        if (Directory.Exists(shimsDir))
            TryDeleteIfEmpty(shimsDir, removed);

        bool removedDir = TryDeleteIfEmpty(homeRoot, removed);
        return new MiryoCleanupResult(removed, deferred, removedDir);
    }

    private static bool FileOrSymlinkExists(string path)
    {
        if (File.Exists(path))
            return true;
        try
        {
            return new FileInfo(path).LinkTarget is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDeleteIfEmpty(string dir, List<string> removed)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
            {
                Directory.Delete(dir, recursive: false);
                removed.Add(dir);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return false;
    }

    private static bool IsMiryoExecutableName(string baseName) =>
        string.Equals(baseName, "miryo", StringComparison.OrdinalIgnoreCase) ||
        (baseName.StartsWith("miryo-", StringComparison.OrdinalIgnoreCase) &&
         !string.Equals(baseName, "miryo-update", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Ensures <c>miryo-update</c> is installed inside <c>&lt;miryo_home&gt;/miryo/</c> by downloading it
    /// from the configured repository if missing. Failures are non-fatal and return <see langword="false"/>.
    /// </summary>
    public static bool EnsureMiryoUpdaterInstalled(
        string miryoDir,
        MiryoConfiguration config,
        IToolchainRepository repository,
        TextWriter? stdout = null,
        string? platformRid = null,
        string? channelOverride = null)
    {
        if (string.IsNullOrWhiteSpace(miryoDir))
            return false;

        string homeRoot = GetMiryoHomeRoot(miryoDir);
        string fullMiryoSubDir = Path.Combine(homeRoot, "miryo");
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : string.Empty;
        string updaterPath = Path.Combine(fullMiryoSubDir, "miryo-update" + exeExt);
        if (File.Exists(updaterPath))
            return true;

        var repoSources = config.ResolveRepositorySources();
        if (repoSources.Count == 0)
            return false;

        try
        {
            var res = repository.Install(new ToolchainInstallRequest(
                ComponentOrBundle: "miryo-update",
                SourceUrlOrPath: repoSources[0],
                DestinationRoot: homeRoot,
                PlatformRid: platformRid,
                VerifyChecksums: config.GetBool("toolchain", "verify_checksums", defaultValue: true),
                IncludeDependencies: false,
                AdditionalSources: repoSources.Skip(1).ToList(),
                FlatMiryoLayout: false,
                Channel: FormatChannelName(ResolveReleaseChannel(config, channelOverride)),
                MaxRetries: ResolveMaxRetries(config)), stdout);

            if (res.Success && File.Exists(updaterPath))
            {
                stdout?.WriteLine($"Installed 'miryo-update' into '{fullMiryoSubDir}'.");
                return true;
            }
        }
        catch
        {
            // Best-effort helper installation; never fail the primary command if offline or unavailable.
        }

        return File.Exists(updaterPath);
    }

    /// <summary>Parses a release channel name (<c>stable</c>, <c>beta</c>, or <c>alpha</c>).</summary>
    public static bool TryParseReleaseChannel(string? value, out ReleaseChannel channel)
    {
        channel = ReleaseChannel.Stable;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        switch (value.Trim().ToLowerInvariant())
        {
            case "stable":
                channel = ReleaseChannel.Stable;
                return true;
            case "beta":
                channel = ReleaseChannel.Beta;
                return true;
            case "alpha":
                channel = ReleaseChannel.Alpha;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Formats a <see cref="ReleaseChannel"/> as its canonical lowercase config/CLI string.</summary>
    public static string FormatChannelName(ReleaseChannel channel) => channel switch
    {
        ReleaseChannel.Alpha => "alpha",
        ReleaseChannel.Beta => "beta",
        _ => "stable"
    };

    /// <summary>Resolves the effective release channel from an explicit override or <c>[toolchain] channel</c> in <paramref name="config"/>.</summary>
    public static ReleaseChannel ResolveReleaseChannel(MiryoConfiguration? config, string? explicitChannel = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitChannel) && TryParseReleaseChannel(explicitChannel, out var parsedExplicit))
            return parsedExplicit;

        string? cfgChannel = config?.GetString("toolchain", "channel");
        if (TryParseReleaseChannel(cfgChannel, out var parsedCfg))
            return parsedCfg;

        return ReleaseChannel.Stable;
    }

    /// <summary>
    /// Returns <see langword="true"/> if a release tag and prerelease flag match <paramref name="channel"/>
    /// using cumulative SemVer semantics (<c>alpha</c> ⊇ <c>beta</c> ⊇ <c>stable</c>).
    /// </summary>
    public static bool MatchesChannel(string tagName, bool isPrerelease, ReleaseChannel channel)
    {
        if (!isPrerelease)
            return true;

        if (channel == ReleaseChannel.Stable)
            return false;

        string lower = tagName.ToLowerInvariant();
        bool isAlpha = lower.Contains("-alpha", StringComparison.Ordinal);
        bool isBeta = lower.Contains("-beta", StringComparison.Ordinal);

        return channel switch
        {
            ReleaseChannel.Beta => isBeta,
            ReleaseChannel.Alpha => isAlpha || isBeta,
            _ => false
        };
    }

    /// <summary>
    /// Queries GitHub Releases for the highest-version non-draft release matching <paramref name="channel"/>.
    /// Uses <c>/releases/latest</c> for <see cref="ReleaseChannel.Stable"/> and <c>/releases?per_page=30</c> for prerelease channels.
    /// </summary>
    public static GitHubReleaseInfo? ResolveLatestGitHubRelease(
        string owner,
        string repo,
        ReleaseChannel channel,
        HttpMessageInvoker? httpOverride = null,
        int timeoutSeconds = 5,
        int maxRetries = DefaultMaxRetries,
        TextWriter? progressOutput = null,
        int retryDelayMs = 1000)
    {
        string apiUrl = channel == ReleaseChannel.Stable
            ? $"https://api.github.com/repos/{owner}/{repo}/releases/latest"
            : $"https://api.github.com/repos/{owner}/{repo}/releases?per_page=30";

        using var resp = SendWithRetry(
            () =>
            {
                var r = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                r.Headers.Accept.ParseAdd("application/vnd.github+json");
                return r;
            },
            apiUrl,
            httpOverride,
            HttpCompletionOption.ResponseContentRead,
            maxRetries,
            timeoutSeconds,
            progressOutput,
            retryDelayMs);
        if (!resp.IsSuccessStatusCode)
            return null;

        string json = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        using var doc = System.Text.Json.JsonDocument.Parse(json);

        if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            var single = ParseGitHubReleaseElement(doc.RootElement);
            return single is not null && !single.IsDraft && MatchesChannel(single.TagName, single.IsPrerelease, channel)
                ? single
                : null;
        }

        if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            return null;

        GitHubReleaseInfo? best = null;
        foreach (var elem in doc.RootElement.EnumerateArray())
        {
            var candidate = ParseGitHubReleaseElement(elem);
            if (candidate is null || candidate.IsDraft || !MatchesChannel(candidate.TagName, candidate.IsPrerelease, channel))
                continue;

            if (best is null || IsNewerVersion(candidate.TagName, best.TagName))
                best = candidate;
        }

        return best;
    }

    private static GitHubReleaseInfo? ParseGitHubReleaseElement(System.Text.Json.JsonElement elem)
    {
        if (elem.ValueKind != System.Text.Json.JsonValueKind.Object)
            return null;

        string? tagName = elem.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == System.Text.Json.JsonValueKind.String
            ? tagProp.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(tagName))
            return null;

        bool isDraft = elem.TryGetProperty("draft", out var draftProp) && draftProp.ValueKind == System.Text.Json.JsonValueKind.True;
        bool isPrerelease = elem.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == System.Text.Json.JsonValueKind.True;
        string? tarballUrl = elem.TryGetProperty("tarball_url", out var tarProp) && tarProp.ValueKind == System.Text.Json.JsonValueKind.String
            ? tarProp.GetString()
            : null;
        string? zipballUrl = elem.TryGetProperty("zipball_url", out var zipProp) && zipProp.ValueKind == System.Text.Json.JsonValueKind.String
            ? zipProp.GetString()
            : null;

        var assets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (elem.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var asset in assetsProp.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString() : null;
                string? url = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == System.Text.Json.JsonValueKind.String ? u.GetString() : null;
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(url))
                    assets[name] = url;
            }
        }

        return new GitHubReleaseInfo(tagName, isDraft, isPrerelease, tarballUrl, zipballUrl, assets);
    }

    /// <summary>
    /// Queries the configured GitHub Releases repository for the latest release version matching <paramref name="channel"/>
    /// (best-effort, short timeout). Returns the version string without a leading <c>v</c>, or <see langword="null"/> if unavailable.
    /// </summary>
    public static string? CheckLatestReleaseVersion(
        MiryoConfiguration config,
        HttpMessageInvoker? httpOverride = null,
        string? channelOverride = null)
    {
        var repoSources = config.ResolveRepositorySources();
        if (repoSources.Count == 0)
            return null;

        ReleaseChannel channel = ResolveReleaseChannel(config, channelOverride);
        foreach (string src in repoSources)
        {
            if (!ToolchainRepository.TryParseGitHubReleasesUrl(src, out string owner, out string repo, out _))
                continue;

            try
            {
                var rel = ResolveLatestGitHubRelease(owner, repo, channel, httpOverride, timeoutSeconds: 5, maxRetries: ResolveMaxRetries(config));
                if (rel is not null)
                    return rel.TagName.TrimStart('v', 'V');
            }
            catch
            {
                // Non-fatal network / parse failure during background update check.
            }
            break;
        }

        return null;
    }

    /// <summary>
    /// Returns a user-facing hint when a newer release exists than <paramref name="currentVersion"/>,
    /// or <see langword="null"/> if already up to date or unable to check.
    /// </summary>
    public static string? FormatUpdateHintIfAvailable(
        string currentVersion,
        MiryoConfiguration config,
        HttpMessageInvoker? httpOverride = null,
        string? channelOverride = null)
    {
        ReleaseChannel channel = ResolveReleaseChannel(config, channelOverride);
        string? latest = CheckLatestReleaseVersion(config, httpOverride, channelOverride);
        if (string.IsNullOrWhiteSpace(latest) || !IsNewerVersion(latest, currentVersion))
            return null;

        string cleanCurrent = currentVersion.Trim().TrimStart('v', 'V');
        string channelLabel = channel == ReleaseChannel.Stable ? string.Empty : $"{FormatChannelName(channel)} ";
        return $"hint: A newer {channelLabel}version (v{latest}) is available (current: v{cleanCurrent}). Run 'miryo update' to update.";
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="candidate"/> is strictly newer than <paramref name="current"/> using SemVer-style comparison.</summary>
    public static bool IsNewerVersion(string candidate, string current)
    {
        var (candCore, candPre) = SplitVersionParts(candidate);
        var (curCore, curPre) = SplitVersionParts(current);
        if (candCore is null || curCore is null)
            return false;

        int maxLen = Math.Max(candCore.Length, curCore.Length);
        for (int i = 0; i < maxLen; i++)
        {
            int c1 = i < candCore.Length ? candCore[i] : 0;
            int c2 = i < curCore.Length ? curCore[i] : 0;
            if (c1 != c2)
                return c1 > c2;
        }

        bool candHasPre = !string.IsNullOrEmpty(candPre);
        bool curHasPre = !string.IsNullOrEmpty(curPre);
        if (candHasPre != curHasPre)
            return !candHasPre; // Stable release > prerelease of the same core version.
        if (candHasPre)
            return ComparePreReleaseIdentifiers(candPre!, curPre!) > 0;
        return false;
    }

    private static int ComparePreReleaseIdentifiers(string a, string b)
    {
        string[] aParts = a.Split('.');
        string[] bParts = b.Split('.');
        int minLen = Math.Min(aParts.Length, bParts.Length);
        for (int i = 0; i < minLen; i++)
        {
            bool aIsNum = int.TryParse(aParts[i], out int aNum);
            bool bIsNum = int.TryParse(bParts[i], out int bNum);
            if (aIsNum && bIsNum)
            {
                if (aNum != bNum)
                    return aNum.CompareTo(bNum);
                continue;
            }
            if (aIsNum != bIsNum)
                return aIsNum ? -1 : 1; // SemVer: numeric identifiers have lower precedence than non-numeric.
            int cmp = string.Compare(aParts[i], bParts[i], StringComparison.OrdinalIgnoreCase);
            if (cmp != 0)
                return cmp;
        }
        return aParts.Length.CompareTo(bParts.Length);
    }

    private static (int[]? Core, string? PreRelease) SplitVersionParts(string version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return (null, null);

        string cleaned = version.Trim().TrimStart('v', 'V');
        int plusIdx = cleaned.IndexOf('+');
        if (plusIdx >= 0)
            cleaned = cleaned[..plusIdx];

        int dashIdx = cleaned.IndexOf('-');
        string coreText = dashIdx >= 0 ? cleaned[..dashIdx] : cleaned;
        string? pre = dashIdx >= 0 ? cleaned[(dashIdx + 1)..] : null;

        string[] segs = coreText.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 0)
            return (null, null);

        var nums = new int[segs.Length];
        for (int i = 0; i < segs.Length; i++)
        {
            if (!int.TryParse(segs[i], out nums[i]) || nums[i] < 0)
                return (null, null);
        }

        return (nums, pre);
    }

    private static void CopyFileWithMode(string sourcePath, string destinationPath, bool isWindows)
    {
        File.Copy(sourcePath, destinationPath, overwrite: true);
        if (!isWindows && !OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(destinationPath, File.GetUnixFileMode(sourcePath));
            }
            catch
            {
                // Best-effort mode preservation on filesystems that don't expose POSIX modes.
            }
        }
    }

    /// <summary>Downloads (or reads from disk) and validates a <c>miryo.config</c> document.</summary>
    public static (string RawContent, MiryoConfiguration Parsed, string SourceUrlOrPath) FetchConfig(
        string? explicitUrl = null,
        HttpMessageInvoker? httpOverride = null,
        ReleaseChannel? channel = null,
        int maxRetries = DefaultMaxRetries,
        TextWriter? progressOutput = null,
        int retryDelayMs = 1000)
    {
        string source = ResolveConfigUrl(explicitUrl);
        string raw;

        // When targeting a prerelease channel without an explicit custom URL, resolve miryo.config from
        // the latest matching GitHub release instead of /releases/latest/download/miryo.config (which ignores prereleases).
        if (channel is ReleaseChannel.Alpha or ReleaseChannel.Beta &&
            string.IsNullOrWhiteSpace(explicitUrl) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConfigUrlEnvVar)) &&
            TryParseGitHubLatestConfigAsset(source, out string owner, out string repo))
        {
            var rel = ResolveLatestGitHubRelease(owner, repo, channel.Value, httpOverride, timeoutSeconds: DefaultConnectTimeoutSeconds, maxRetries: maxRetries, progressOutput: progressOutput, retryDelayMs: retryDelayMs);
            if (rel is null)
                throw new InvalidOperationException($"No {FormatChannelName(channel.Value)} release found in '{owner}/{repo}'.");

            string? cfgAssetUrl = rel.FindAssetUrl("miryo.config");
            if (string.IsNullOrWhiteSpace(cfgAssetUrl))
                throw new InvalidOperationException($"Release '{rel.TagName}' does not contain a 'miryo.config' asset.");

            source = cfgAssetUrl;
        }

        if (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            using var resp = SendWithRetry(
                () => new HttpRequestMessage(HttpMethod.Get, source),
                source,
                httpOverride,
                HttpCompletionOption.ResponseContentRead,
                maxRetries,
                DefaultConnectTimeoutSeconds,
                progressOutput,
                retryDelayMs);
            if (!resp.IsSuccessStatusCode)
            {
                string hint = resp.StatusCode == System.Net.HttpStatusCode.NotFound &&
                              (channel is null || channel == ReleaseChannel.Stable) &&
                              TryParseGitHubLatestConfigAsset(source, out _, out _)
                    ? " If only pre-release versions are published, retry with '--channel beta' or '--channel alpha'."
                    : string.Empty;
                throw new InvalidOperationException($"Failed to download miryo.config from '{source}' (HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}).{hint}");
            }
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

    private static bool TryParseGitHubLatestConfigAsset(string url, out string owner, out string repo)
    {
        owner = string.Empty;
        repo = string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        string[] segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length == 5 &&
            string.Equals(segs[2], "releases", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segs[3], "latest", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segs[4], "download", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (segs.Length == 6 &&
            string.Equals(segs[2], "releases", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segs[3], "latest", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segs[4], "download", StringComparison.OrdinalIgnoreCase))
        {
            owner = segs[0];
            repo = segs[1];
            return true;
        }
        return false;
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

/// <summary>Outcome of relocating <c>miryo</c> and its companion files into a new directory.</summary>
/// <param name="Moved">Whether files were copied into a different destination directory.</param>
/// <param name="TargetDir">Resolved destination directory.</param>
/// <param name="TargetExePath">Path to the relocated <c>miryo</c> executable, if one was copied.</param>
/// <param name="TargetConfigPath">Path to the relocated <c>miryo.config</c>, if one was present.</param>
/// <param name="DeferredDeletePaths">Original file paths that could not be removed while running and require post-exit cleanup.</param>
public sealed record MiryoRelocationResult(
    bool Moved,
    string TargetDir,
    string? TargetExePath,
    string? TargetConfigPath,
    IReadOnlyList<string> DeferredDeletePaths);

/// <summary>Release channel controlling which GitHub release tags are considered.</summary>
public enum ReleaseChannel
{
    /// <summary>Non-prerelease releases only.</summary>
    Stable = 0,
    /// <summary>Stable and <c>-beta</c> prereleases.</summary>
    Beta = 1,
    /// <summary>Stable, <c>-beta</c>, and <c>-alpha</c> prereleases.</summary>
    Alpha = 2
}

/// <summary>Metadata parsed from a GitHub Releases API entry.</summary>
public sealed record GitHubReleaseInfo(
    string TagName,
    bool IsDraft,
    bool IsPrerelease,
    string? TarballUrl,
    string? ZipballUrl,
    IReadOnlyDictionary<string, string> Assets)
{
    /// <summary>Returns the browser download URL for <paramref name="assetName"/>, or <see langword="null"/> if missing.</summary>
    public string? FindAssetUrl(string assetName) =>
        Assets.TryGetValue(assetName, out string? url) ? url : null;
}

/// <summary>Outcome of cleaning up a Maho SDK or Miryo directory.</summary>
/// <param name="RemovedPaths">Files or directories that were deleted immediately.</param>
/// <param name="DeferredDeletePaths">Files or directories that could not be removed immediately (e.g., locked executable on Windows).</param>
/// <param name="RemovedDirectory">Whether the root directory itself was empty and deleted.</param>
public sealed record MiryoCleanupResult(
    IReadOnlyList<string> RemovedPaths,
    IReadOnlyList<string> DeferredDeletePaths,
    bool RemovedDirectory);

/// <summary>
/// Manages idempotent, reversible user-level <c>PATH</c> and environment variable updates for
/// <c>MIRYO_HOME</c> / <c>&lt;miryo-home&gt;/shims</c> and <c>EISHO_HOME</c> / <c>&lt;eisho-home&gt;/shims</c>.
/// </summary>
public static class EnvironmentUpdater
{
    private const string MiryoStartMarker = "# >>> miryo initialize >>>";
    private const string MiryoEndMarker = "# <<< miryo initialize <<<";
    private const string EishoStartMarker = "# >>> eisho initialize >>>";
    private const string EishoEndMarker = "# <<< eisho initialize <<<";

    /// <summary>Applies or removes <c>MIRYO_HOME</c> and <c>&lt;miryo-home&gt;/shims</c> on user <c>PATH</c>.</summary>
    public static string ConfigureMiryoEnvironment(
        string miryoHome,
        bool remove = false,
        string? homeDirOverride = null,
        string? shellOverride = null,
        bool? isWindowsOverride = null)
    {
        string fullHome = Path.GetFullPath(miryoHome);
        string shimsDir = MahoPaths.GetShimsDir(fullHome);
        bool isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (isWindows && homeDirOverride is null)
            return UpdateWindowsUserEnv(MiryoBootstrap.MiryoHomeEnvVar, fullHome, shimsDir, remove);

        var targets = GetUnixShellProfiles(homeDirOverride, shellOverride);
        string block = BuildUnixBlock(MiryoStartMarker, MiryoEndMarker, MiryoBootstrap.MiryoHomeEnvVar, fullHome, shimsDir, shellOverride, homeDirOverride);
        foreach (string profile in targets)
            UpdateMarkedBlock(profile, MiryoStartMarker, MiryoEndMarker, remove ? null : block);

        return targets.Count > 0
            ? (remove ? $"Removed MIRYO_HOME/PATH entries from {string.Join(", ", targets)}." : $"Updated MIRYO_HOME and PATH ({shimsDir}) in {string.Join(", ", targets)}. Run 'source {targets[0]}' or open a new terminal to apply changes.")
            : "No shell profile found to update.";
    }

    /// <summary>Applies or removes <c>EISHO_HOME</c> and <c>&lt;eisho-home&gt;/shims</c> on user <c>PATH</c>.</summary>
    public static string ConfigureEishoEnvironment(
        string eishoHome,
        bool remove = false,
        string? homeDirOverride = null,
        string? shellOverride = null,
        bool? isWindowsOverride = null)
    {
        string fullEisho = Path.GetFullPath(eishoHome);
        string shimsDir = MahoPaths.GetEishoShimsDir(fullEisho);
        bool isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        if (isWindows && homeDirOverride is null)
            return UpdateWindowsUserEnv(MiryoBootstrap.EishoHomeEnvVar, fullEisho, shimsDir, remove);

        var targets = GetUnixShellProfiles(homeDirOverride, shellOverride);
        string block = BuildUnixBlock(EishoStartMarker, EishoEndMarker, MiryoBootstrap.EishoHomeEnvVar, fullEisho, shimsDir, shellOverride, homeDirOverride);
        foreach (string profile in targets)
            UpdateMarkedBlock(profile, EishoStartMarker, EishoEndMarker, remove ? null : block);

        return targets.Count > 0
            ? (remove ? $"Removed EISHO_HOME/PATH entries from {string.Join(", ", targets)}." : $"Updated EISHO_HOME and PATH ({shimsDir}) in {string.Join(", ", targets)}. Run 'source {targets[0]}' or open a new terminal to apply changes.")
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

