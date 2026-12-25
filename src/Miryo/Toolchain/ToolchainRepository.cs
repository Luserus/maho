using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Miryo.Toolchain;

/// <summary>
/// Implements <see cref="IToolchainRepository"/> for HTTP(S) URLs (including GitHub Releases)
/// and local filesystem paths containing prebuilt <c>index.json</c> package repositories or unpacked toolchain layouts.
/// </summary>
public sealed class ToolchainRepository : IToolchainRepository
{
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private readonly HttpMessageInvoker? httpOverride;

    /// <summary>
    /// Initializes a new <see cref="ToolchainRepository"/> with an optional HTTP invoker override for testing.
    /// </summary>
    public ToolchainRepository(HttpMessageInvoker? httpOverride = null)
    {
        this.httpOverride = httpOverride;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("miryo", MahoPaths.DefaultFrontendVersion));
        return client;
    }

    private sealed record ResolvedSource(
        ToolchainRepositoryIndex Index,
        string? BaseDirectory,
        string? BaseUrl,
        IReadOnlyList<string> CleanupTempDirs,
        bool IsPrerelease = false);

    /// <inheritdoc />
    public IReadOnlyList<RepositoryPackageSummary> ListAvailable(string sourceUrlOrPath, string? requestedVersion = null) =>
        ListAvailable([sourceUrlOrPath], requestedVersion, channel: null);

    /// <inheritdoc />
    public IReadOnlyList<RepositoryPackageSummary> ListAvailable(IReadOnlyList<string> sources, string? requestedVersion = null) =>
        ListAvailable(sources, requestedVersion, channel: null);

    /// <summary>Lists packages, components, and bundles available across multiple sources filtered by <paramref name="channel"/>.</summary>
    public IReadOnlyList<RepositoryPackageSummary> ListAvailable(IReadOnlyList<string> sources, string? requestedVersion, string? channel)
    {
        var results = new List<RepositoryPackageSummary>();
        var errors = new List<string>();
        ReleaseChannel parsedChannel = MiryoBootstrap.ResolveReleaseChannel(config: null, channel);

        foreach (string src in sources)
        {
            ResolvedSource? resolved = null;
            try
            {
                resolved = ResolveSource(src, requestedVersion, progressOutput: null, parsedChannel);
                if (resolved.Index.Packages is { } pkgs)
                {
                    foreach (var pkg in pkgs)
                    {
                        var platforms = pkg.Artifacts?.Keys.ToList() ?? [];
                        results.Add(new RepositoryPackageSummary(pkg.Id, pkg.Kind, pkg.Version, pkg.LayoutVersion, platforms, src, resolved.IsPrerelease));
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add($"'{src}': {ex.Message}");
            }
            finally
            {
                if (resolved is not null)
                    CleanupDirectories(resolved.CleanupTempDirs);
            }
        }

        if (results.Count == 0 && errors.Count > 0)
            throw new InvalidOperationException(string.Join("; ", errors));

        return results;
    }

    private sealed record ComponentCandidate(
        string Id,
        string SourceUrlOrPath,
        ResolvedSource Source,
        ToolchainIndexPackage IndexPackage);

    /// <inheritdoc />
    public ToolchainInstallResult Install(ToolchainInstallRequest request, TextWriter? progressOutput = null)
    {
        int maxRetries = Math.Max(0, request.MaxRetries);
        string rid = string.IsNullOrWhiteSpace(request.PlatformRid)
            ? MiryoConfiguration.GetHostRid()
            : request.PlatformRid;

        var sources = request.AllSources;
        if (sources.Count == 0)
        {
            return new ToolchainInstallResult(
                false,
                request.RequestedVersion ?? "unknown",
                MahoPaths.DefaultFrontendVersion,
                [],
                ErrorMessage: "No repository URL or path specified.");
        }

        string stagingRoot = Path.Combine(Path.GetTempPath(), "miryo-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);
        var resolvedSources = new List<(string UrlOrPath, ResolvedSource Source)>();
        var sourceErrors = new List<string>();

        ReleaseChannel channel = MiryoBootstrap.ResolveReleaseChannel(config: null, request.Channel);
        try
        {
            foreach (string src in sources)
            {
                try
                {
                    var resolved = ResolveSource(src, request.RequestedVersion, progressOutput, channel, maxRetries);
                    resolvedSources.Add((src, resolved));
                }
                catch (Exception ex)
                {
                    sourceErrors.Add($"'{src}': {ex.Message}");
                }
            }

            if (resolvedSources.Count == 0)
            {
                return new ToolchainInstallResult(
                    false,
                    request.RequestedVersion ?? "unknown",
                    MahoPaths.DefaultFrontendVersion,
                    [],
                    ErrorMessage: string.Join("; ", sourceErrors));
            }

            return InstallFromMultipleSources(resolvedSources, sourceErrors, request, rid, stagingRoot, progressOutput);
        }
        catch (Exception ex)
        {
            return new ToolchainInstallResult(
                false,
                request.RequestedVersion ?? "unknown",
                MahoPaths.DefaultFrontendVersion,
                [],
                ErrorMessage: ex.Message);
        }
        finally
        {
            var allCleanups = resolvedSources.SelectMany(r => r.Source.CleanupTempDirs).Prepend(stagingRoot);
            CleanupDirectories(allCleanups);
        }
    }

    private ToolchainInstallResult InstallFromMultipleSources(
        List<(string UrlOrPath, ResolvedSource Source)> resolvedSources,
        List<string> sourceErrors,
        ToolchainInstallRequest request,
        string rid,
        string stagingRoot,
        TextWriter? progress)
    {
        ComponentCandidate? FindCandidate(string id)
        {
            foreach (var (srcUrl, src) in resolvedSources)
            {
                var pkg = SelectIndexPackage(src.Index.Packages ?? [], id, request.RequestedVersion);
                if (pkg is not null)
                    return new ComponentCandidate(pkg.Id, srcUrl, src, pkg);
            }

            return null;
        }

        IReadOnlyList<string>? FindBundleExpansion(string id)
        {
            foreach (var (_, src) in resolvedSources)
            {
                if (src.Index.Bundles?.TryGetValue(id, out var idxBundle) == true)
                    return idxBundle;
            }
            return null;
        }

        var initialIds = new List<string>();
        bool isAll = string.Equals(request.ComponentOrBundle, "all", StringComparison.OrdinalIgnoreCase);

        if (isAll)
        {
            foreach (var (_, src) in resolvedSources)
            {
                foreach (string id in ExpandIndexBundle(src.Index, "all"))
                    initialIds.Add(id);
            }
        }
        else
        {
            var bundle = FindBundleExpansion(request.ComponentOrBundle);
            if (bundle is not null)
                initialIds.AddRange(bundle);
            else
                initialIds.Add(request.ComponentOrBundle);
        }

        // Order topologically with cross-repository dependency resolution
        var orderedPlan = new List<ComponentCandidate>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inProgress = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string id)
        {
            if (visited.Contains(id))
                return;

            if (!inProgress.Add(id))
                throw new InvalidOperationException($"Cyclic component dependency detected involving '{id}'.");

            var candidate = FindCandidate(id);
            if (candidate is null)
            {
                var nestedBundle = FindBundleExpansion(id);
                if (nestedBundle is not null)
                {
                    inProgress.Remove(id);
                    visited.Add(id);
                    foreach (string subId in nestedBundle)
                        Visit(subId);
                    return;
                }

                string extra = sourceErrors.Count > 0 ? $" (unreachable sources: {string.Join("; ", sourceErrors)})" : string.Empty;
                throw new InvalidOperationException($"Component '{id}' was not found in any configured repository{extra}.");
            }

            if (request.IncludeDependencies && candidate.IndexPackage.DependsOn is { } deps)
            {
                foreach (string rawDep in deps)
                {
                    string depId = rawDep.Contains('@') ? rawDep[..rawDep.IndexOf('@')] : rawDep;
                    Visit(depId);
                }
            }

            inProgress.Remove(id);
            visited.Add(id);
            orderedPlan.Add(candidate);
        }

        foreach (string id in initialIds.Distinct(StringComparer.OrdinalIgnoreCase))
            Visit(id);

        string destRoot = Path.GetFullPath(request.DestinationRoot);
        string destMahoRoot = request.FlatSdkLayout ? destRoot : ResolveMahoSubroot(destRoot);
        string destEishoRoot = !string.IsNullOrWhiteSpace(request.EishoDestinationRoot)
            ? Path.GetFullPath(request.EishoDestinationRoot)
            : MiryoBootstrap.GetDefaultEishoDirectory();

        var installed = new List<string>();
        var pendingCommits = new List<(string ComponentId, string StagedDir, string TargetDir)>();
        string? effectiveFrontendVersion = request.RequestedVersion;
        string? effectiveFrontendLayoutVersion = null;
        string? effectiveEishoVersion = null;
        string? effectiveEishoLayoutVersion = null;
        string? stagedMiryoExe = null;

        foreach (var item in orderedPlan)
        {
            var pkg = item.IndexPackage;
            bool isEisho = IsEishoPackage(pkg);

            if (isEisho)
            {
                effectiveEishoVersion ??= pkg.Version;
                effectiveEishoLayoutVersion ??= pkg.LayoutVersion;
            }
            else
            {
                effectiveFrontendVersion ??= pkg.Version;
                effectiveFrontendLayoutVersion ??= pkg.LayoutVersion;
            }

            if (pkg.Artifacts is null ||
                (!pkg.Artifacts.TryGetValue(rid, out var artifact) &&
                 !pkg.Artifacts.TryGetValue("any", out artifact)))
            {
                return new ToolchainInstallResult(
                    false,
                    pkg.Version,
                    pkg.LayoutVersion,
                    installed,
                    ErrorMessage: $"Component '{pkg.Id}' from '{item.SourceUrlOrPath}' has no prebuilt artifact for platform '{rid}'.");
            }

            progress?.WriteLine($"Installing '{pkg.Id}' v{pkg.Version} ({rid}) from '{item.SourceUrlOrPath}'...");

            string targetDir = ResolveLayoutDestination(destRoot, destMahoRoot, destEishoRoot, artifact.Layout, isEisho, request.FlatMiryoLayout);
            string componentStage = Path.Combine(stagingRoot, "pkg-" + pkg.Id);
            Directory.CreateDirectory(componentStage);

            if (item.Source.BaseDirectory is not null)
            {
                string srcPath = Path.IsPathRooted(artifact.Path)
                    ? artifact.Path
                    : Path.GetFullPath(Path.Combine(item.Source.BaseDirectory, artifact.Path));

                if (Directory.Exists(srcPath))
                {
                    CopyDirectoryRecursive(srcPath, componentStage);
                }
                else if (File.Exists(srcPath))
                {
                    if (request.VerifyChecksums && !string.IsNullOrWhiteSpace(artifact.Sha256))
                        VerifySha256(srcPath, artifact.Sha256);
                    ExtractOrCopyFile(srcPath, componentStage);
                }
                else
                {
                    return new ToolchainInstallResult(false, pkg.Version, pkg.LayoutVersion, installed,
                        ErrorMessage: $"Artifact path not found: {srcPath}");
                }
            }
            else if (item.Source.BaseUrl is not null)
            {
                string artifactUrl = Uri.TryCreate(artifact.Path, UriKind.Absolute, out _)
                    ? artifact.Path
                    : CombineUrl(item.Source.BaseUrl, artifact.Path);

                string fileName = Path.GetFileName(new Uri(artifactUrl).AbsolutePath);
                if (string.IsNullOrWhiteSpace(fileName))
                    fileName = $"{pkg.Id}.tar.gz";

                string downloadPath = Path.Combine(stagingRoot, fileName);
                DownloadFile(artifactUrl, downloadPath, request.MaxRetries, progress);

                if (request.VerifyChecksums && !string.IsNullOrWhiteSpace(artifact.Sha256))
                    VerifySha256(downloadPath, artifact.Sha256);

                ExtractOrCopyFile(downloadPath, componentStage);
            }

            pendingCommits.Add((pkg.Id, componentStage, targetDir));
            installed.Add(pkg.Id);
        }

        // Two-phase commit: write nothing to destination roots until every component downloaded and verified cleanly.
        bool destExistedBefore = Directory.Exists(destRoot);
        bool eishoExistedBefore = Directory.Exists(destEishoRoot);
        var backupRoot = Path.Combine(stagingRoot, "rollback-backup");
        var fileBackups = new List<(string DestFile, string? BackupFile)>();
        var createdDirs = new List<string>();
        int backupCounter = 0;

        void EnsureTrackedDirectory(string dir)
        {
            var toCreate = new Stack<string>();
            string? cur = Path.GetFullPath(dir);
            while (!string.IsNullOrEmpty(cur) && !Directory.Exists(cur))
            {
                toCreate.Push(cur);
                cur = Path.GetDirectoryName(cur);
            }
            while (toCreate.Count > 0)
            {
                string next = toCreate.Pop();
                Directory.CreateDirectory(next);
                createdDirs.Add(next);
            }
        }

        void CopyDirectoryWithRollback(string sourceDir, string targetDir)
        {
            EnsureTrackedDirectory(targetDir);
            foreach (string file in Directory.GetFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
            {
                string destFile = Path.Combine(targetDir, Path.GetFileName(file));
                string? backupFile = null;
                if (File.Exists(destFile))
                {
                    Directory.CreateDirectory(backupRoot);
                    backupFile = Path.Combine(backupRoot, $"bkp-{backupCounter++}");
                    File.Copy(destFile, backupFile, overwrite: true);
                }
                fileBackups.Add((destFile, backupFile));
                CopyFilePreservingMode(file, destFile);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
                CopyDirectoryWithRollback(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }

        string effectiveVersion = effectiveFrontendVersion ?? effectiveEishoVersion ?? MahoPaths.DefaultFrontendVersion + ".0";
        string effectiveLayoutVersion = effectiveFrontendLayoutVersion ?? effectiveEishoLayoutVersion ?? MahoPaths.DefaultFrontendVersion;

        try
        {
            if (destExistedBefore && effectiveFrontendLayoutVersion is not null)
                TryShutdownServerViaManager(effectiveFrontendLayoutVersion);

            foreach (var commit in pendingCommits)
            {
                if (IsRunningMiryoSelfOverwrite(commit.ComponentId, commit.TargetDir, out string? selfExeName))
                {
                    stagedMiryoExe = StageMiryoUpdate(commit.StagedDir, commit.TargetDir, selfExeName!);
                }
                else
                {
                    CopyDirectoryWithRollback(commit.StagedDir, commit.TargetDir);
                }
            }

            UpdateManifestsAndShims(
                destRoot,
                destMahoRoot,
                destEishoRoot,
                effectiveFrontendVersion ?? MahoPaths.DefaultFrontendVersion + ".0",
                effectiveFrontendLayoutVersion ?? MahoPaths.DefaultFrontendVersion,
                effectiveEishoVersion ?? MahoPaths.DefaultEishoVersion + ".0",
                effectiveEishoLayoutVersion ?? MahoPaths.DefaultEishoVersion,
                installed);
        }
        catch
        {
            for (int i = fileBackups.Count - 1; i >= 0; i--)
            {
                var (destFile, backupFile) = fileBackups[i];
                try
                {
                    if (backupFile is not null && File.Exists(backupFile))
                        CopyFilePreservingMode(backupFile, destFile);
                    else if (File.Exists(destFile))
                        File.Delete(destFile);
                }
                catch { }
            }

            for (int i = createdDirs.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Directory.Exists(createdDirs[i]) && !Directory.EnumerateFileSystemEntries(createdDirs[i]).Any())
                        Directory.Delete(createdDirs[i]);
                }
                catch { }
            }

            if (!destExistedBefore && Directory.Exists(destRoot))
            {
                try { Directory.Delete(destRoot, recursive: true); } catch { }
            }
            if (!eishoExistedBefore && Directory.Exists(destEishoRoot))
            {
                try { Directory.Delete(destEishoRoot, recursive: true); } catch { }
            }

            throw;
        }

        return new ToolchainInstallResult(
            true,
            effectiveVersion,
            effectiveLayoutVersion,
            installed,
            StagedMiryoUpdatePath: stagedMiryoExe);
    }

    private ResolvedSource ResolveSource(
        string sourceUrlOrPath,
        string? requestedVersion,
        TextWriter? progressOutput,
        ReleaseChannel channel = ReleaseChannel.Stable,
        int maxRetries = MiryoBootstrap.DefaultMaxRetries)
    {
        var cleanupDirs = new List<string>();

        // 1. GitHub Releases URL: https://github.com/<owner>/<repo>/releases[/tag/<tag>|/latest]
        if (TryParseGitHubReleasesUrl(sourceUrlOrPath, out string owner, out string repo, out string? urlTag))
        {
            string? effectiveTag = !string.IsNullOrWhiteSpace(requestedVersion) ? NormalizeGitHubTag(requestedVersion) : urlTag;
            string? indexAssetUrl = null;
            bool isPrerelease = false;

            if (!string.IsNullOrWhiteSpace(effectiveTag))
            {
                string apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/tags/{effectiveTag}";
                progressOutput?.WriteLine($"Querying release metadata from {apiUrl}...");
                string releaseJson = DownloadString(apiUrl, maxRetries, progressOutput);
                using var doc = JsonDocument.Parse(releaseJson);
                var root = doc.RootElement;

                isPrerelease = root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string? assetName = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                        string? downloadUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        if (string.Equals(assetName, "index.json", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(downloadUrl))
                        {
                            indexAssetUrl = downloadUrl;
                            break;
                        }
                    }
                }
            }
            else
            {
                string apiUrl = channel == ReleaseChannel.Stable
                    ? $"https://api.github.com/repos/{owner}/{repo}/releases/latest"
                    : $"https://api.github.com/repos/{owner}/{repo}/releases?per_page=30";
                progressOutput?.WriteLine($"Querying {MiryoBootstrap.FormatChannelName(channel)} release metadata from {apiUrl}...");
                var rel = MiryoBootstrap.ResolveLatestGitHubRelease(owner, repo, channel, httpOverride, timeoutSeconds: MiryoBootstrap.DefaultConnectTimeoutSeconds, maxRetries: maxRetries, progressOutput: progressOutput);
                if (rel is null)
                {
                    string hint = channel == ReleaseChannel.Stable
                        ? " If only pre-release versions are published, retry with '--channel=beta' or '--channel=alpha'."
                        : string.Empty;
                    throw new InvalidOperationException($"No {MiryoBootstrap.FormatChannelName(channel)} release found for '{owner}/{repo}'.{hint}");
                }

                isPrerelease = rel.IsPrerelease;
                indexAssetUrl = rel.FindAssetUrl("index.json");
            }

            if (indexAssetUrl is null)
                throw new InvalidOperationException($"GitHub release '{sourceUrlOrPath}' does not contain a prebuilt 'index.json' asset.");

            var idx = JsonSerializer.Deserialize(DownloadString(indexAssetUrl, maxRetries, progressOutput), MiryoJsonContext.Default.ToolchainRepositoryIndex)
                ?? throw new InvalidDataException($"Failed to parse index.json from '{indexAssetUrl}'.");
            return new ResolvedSource(idx, null, GetUrlParent(indexAssetUrl), cleanupDirs, isPrerelease);
        }

        // 2. HTTP(S) direct URL (index.json, archive, or base directory URL)
        if (sourceUrlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            sourceUrlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (sourceUrlOrPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                sourceUrlOrPath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
                sourceUrlOrPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string extractDir = Path.Combine(Path.GetTempPath(), "miryo-pkg-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(extractDir);
                cleanupDirs.Add(extractDir);

                string archivePath = Path.Combine(extractDir, Path.GetFileName(new Uri(sourceUrlOrPath).AbsolutePath));
                DownloadFile(sourceUrlOrPath, archivePath, maxRetries, progressOutput);
                string unpackedRoot = ExtractArchiveUnwrappingSingleRoot(archivePath, extractDir);
                return ResolveLocalDirectory(unpackedRoot, cleanupDirs);
            }

            if (sourceUrlOrPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var idx = JsonSerializer.Deserialize(DownloadString(sourceUrlOrPath, maxRetries, progressOutput), MiryoJsonContext.Default.ToolchainRepositoryIndex)
                    ?? throw new InvalidDataException($"Failed to parse index.json from '{sourceUrlOrPath}'.");
                return new ResolvedSource(idx, null, GetUrlParent(sourceUrlOrPath), cleanupDirs);
            }

            string probeUrl = CombineUrl(sourceUrlOrPath, "index.json");
            if (TryDownloadString(probeUrl, out string? idxJson, maxRetries, progressOutput))
            {
                var idx = JsonSerializer.Deserialize(idxJson!, MiryoJsonContext.Default.ToolchainRepositoryIndex)
                    ?? throw new InvalidDataException($"Failed to parse index.json from '{probeUrl}'.");
                return new ResolvedSource(idx, null, sourceUrlOrPath.TrimEnd('/'), cleanupDirs);
            }

            throw new InvalidOperationException($"No prebuilt index.json found at '{sourceUrlOrPath}'.");
        }

        // 3. Local filesystem path (file://, archive, index.json, or directory)
        string localPath = sourceUrlOrPath.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            ? new Uri(sourceUrlOrPath).LocalPath
            : Path.GetFullPath(sourceUrlOrPath);

        if (File.Exists(localPath))
        {
            if (localPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var idx = JsonSerializer.Deserialize(File.ReadAllText(localPath), MiryoJsonContext.Default.ToolchainRepositoryIndex)
                    ?? throw new InvalidDataException($"Failed to parse index.json from '{localPath}'.");
                return new ResolvedSource(idx, Path.GetDirectoryName(localPath)!, null, cleanupDirs);
            }

            string extractDir = Path.Combine(Path.GetTempPath(), "miryo-pkg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(extractDir);
            cleanupDirs.Add(extractDir);
            string unpackedRoot = ExtractArchiveUnwrappingSingleRoot(localPath, extractDir);
            return ResolveLocalDirectory(unpackedRoot, cleanupDirs);
        }

        if (Directory.Exists(localPath))
            return ResolveLocalDirectory(localPath, cleanupDirs);

        throw new DirectoryNotFoundException($"Repository path not found: {localPath}");
    }

    private static ResolvedSource ResolveLocalDirectory(string dirPath, List<string> cleanupDirs)
    {
        string indexPath = Path.Combine(dirPath, "index.json");
        if (File.Exists(indexPath))
        {
            var idx = JsonSerializer.Deserialize(File.ReadAllText(indexPath), MiryoJsonContext.Default.ToolchainRepositoryIndex)
                ?? throw new InvalidDataException($"Failed to parse index.json at '{indexPath}'.");
            return new ResolvedSource(idx, dirPath, null, cleanupDirs);
        }

        if (TrySynthesizeIndexFromLayout(dirPath, out var synthesized) && synthesized is not null)
            return new ResolvedSource(synthesized, dirPath, null, cleanupDirs);

        throw new InvalidOperationException($"Directory '{dirPath}' does not contain index.json or a recognized prebuilt toolchain layout.");
    }

    /// <summary>
    /// Synthesizes a <see cref="ToolchainRepositoryIndex"/> by inspecting an unpacked
    /// <c>{miryo/, maho/{tools/v*, compiler/v*, server/}, eisho/{tools/v*, codec/v*}}</c> tree.
    /// </summary>
    private static bool TrySynthesizeIndexFromLayout(string rootDir, out ToolchainRepositoryIndex? index)
    {
        string mahoSub = Directory.Exists(Path.Combine(rootDir, "maho")) ? Path.Combine(rootDir, "maho") : rootDir;
        string miryoSub = Path.Combine(rootDir, "miryo");
        string eishoSub = Path.Combine(rootDir, "eisho");
        bool hasMahoLayout = Directory.Exists(Path.Combine(mahoSub, "tools")) ||
                             Directory.Exists(Path.Combine(mahoSub, "compiler")) ||
                             Directory.Exists(Path.Combine(mahoSub, "server"));
        bool hasEishoLayout = Directory.Exists(Path.Combine(eishoSub, "tools")) ||
                              Directory.Exists(Path.Combine(eishoSub, "codec"));

        if (!hasMahoLayout && !Directory.Exists(miryoSub) && !hasEishoLayout)
        {
            index = null;
            return false;
        }

        string rid = MiryoConfiguration.GetHostRid();
        var packages = new List<ToolchainIndexPackage>();
        string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";

        if (Directory.Exists(miryoSub))
        {
            var bm = BinManifest.Load(Path.Combine(miryoSub, "manifest.json"));
            packages.Add(new ToolchainIndexPackage(
                "miryo",
                "manager",
                bm.Version,
                MahoPaths.NormalizeVersion(bm.Version),
                null,
                new Dictionary<string, ToolchainIndexArtifact>
                {
                    [rid] = new ToolchainIndexArtifact("miryo", null, "miryo")
                }));
        }

        if (hasMahoLayout)
        {
            string compilerRoot = Path.Combine(mahoSub, "compiler");
            if (Directory.Exists(compilerRoot))
            {
                foreach (string verDir in Directory.GetDirectories(compilerRoot))
                {
                    string layoutVer = MahoPaths.NormalizeVersion(Path.GetFileName(verDir));
                    var cm = CompilerManifest.Load(Path.Combine(verDir, "manifest.json"));
                    packages.Add(new ToolchainIndexPackage(
                        "compiler",
                        "compiler",
                        cm.Version,
                        layoutVer,
                        null,
                        new Dictionary<string, ToolchainIndexArtifact>
                        {
                            ["any"] = new ToolchainIndexArtifact(Path.GetRelativePath(rootDir, verDir), null, $"maho/compiler/{MahoPaths.FormatVersionDir(layoutVer)}")
                        }));
                }
            }

            string serverDir = Path.Combine(mahoSub, "server");
            if (Directory.Exists(serverDir))
            {
                var rm = ToolchainRootManifest.Load(Path.Combine(serverDir, "manifest.json"));
                packages.Add(new ToolchainIndexPackage(
                    "server",
                    "server",
                    rm.ActiveCompilerVersion,
                    MahoPaths.NormalizeVersion(rm.ActiveCompilerVersion),
                    null,
                    new Dictionary<string, ToolchainIndexArtifact>
                    {
                        [rid] = new ToolchainIndexArtifact(Path.GetRelativePath(rootDir, serverDir), null, "maho/server")
                    }));
            }

            string toolsRoot = Path.Combine(mahoSub, "tools");
            if (Directory.Exists(toolsRoot))
            {
                foreach (string verDir in Directory.GetDirectories(toolsRoot))
                {
                    string layoutVer = MahoPaths.NormalizeVersion(Path.GetFileName(verDir));
                    var tm = ToolManifest.Load(Path.Combine(verDir, "manifest.json"));
                    string relDir = Path.GetRelativePath(rootDir, verDir);

                    packages.Add(new ToolchainIndexPackage(
                        "tools",
                        "tools",
                        tm.Version,
                        layoutVer,
                        ["compiler", "server"],
                        new Dictionary<string, ToolchainIndexArtifact>
                        {
                            [rid] = new ToolchainIndexArtifact(relDir, null, $"maho/tools/{MahoPaths.FormatVersionDir(layoutVer)}")
                        }));

                    foreach (var toolName in new[] { "mahoc", "maho-server" })
                    {
                        string candidateExe = Path.Combine(verDir, toolName + exeExt);
                        string candidateDll = Path.Combine(verDir, toolName + ".dll");
                        if (File.Exists(candidateExe) || File.Exists(candidateDll))
                        {
                            string relTarget = File.Exists(candidateExe)
                                ? Path.GetRelativePath(rootDir, candidateExe)
                                : Path.GetRelativePath(rootDir, candidateDll);
                            packages.Add(new ToolchainIndexPackage(
                                toolName,
                                "tool",
                                tm.Version,
                                layoutVer,
                                ["compiler", "server"],
                                new Dictionary<string, ToolchainIndexArtifact>
                                {
                                    [rid] = new ToolchainIndexArtifact(relTarget, null, $"maho/tools/{MahoPaths.FormatVersionDir(layoutVer)}")
                                }));
                        }
                    }
                }
            }
        }

        if (hasEishoLayout)
        {
            var em = EishoRootManifest.Load(Path.Combine(eishoSub, "manifest.json"));
            string eishoLayoutVer = MahoPaths.NormalizeVersion(em.ActiveVersion);
            packages.Add(new ToolchainIndexPackage(
                "eisho-runtime",
                "runtime",
                eishoLayoutVer + ".0",
                eishoLayoutVer,
                null,
                new Dictionary<string, ToolchainIndexArtifact>
                {
                    [rid] = new ToolchainIndexArtifact("eisho", null, "eisho")
                }));
        }

        var frontendMembers = packages
            .Select(p => p.Id)
            .Where(id => id is "compiler" or "server" or "tools" or "maho-frontend")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var allMembers = packages
            .Select(p => p.Id)
            .Where(id => id is "miryo" or "compiler" or "server" or "tools" or "maho-frontend" or "eisho-runtime")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var bundles = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["all"] = allMembers
        };
        if (frontendMembers.Count > 0)
            bundles["frontend"] = frontendMembers;
        if (hasEishoLayout)
            bundles["eisho"] = ["eisho-runtime"];
        if (frontendMembers.Count > 0 || hasEishoLayout)
            bundles["sdk"] = frontendMembers.Concat(hasEishoLayout ? ["eisho-runtime"] : []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        index = new ToolchainRepositoryIndex(1, null, packages, bundles);
        return true;
    }

    private static bool IsEishoPackage(ToolchainIndexPackage pkg) =>
        string.Equals(pkg.Id, "eisho-runtime", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(pkg.Id, "eisho", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(pkg.Id, "eil2llvmir", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(pkg.Id, "eisho-dump", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(pkg.Id, "eisho-codec", StringComparison.OrdinalIgnoreCase) ||
        (pkg.Artifacts?.Values.Any(a => a.Layout.Replace('\\', '/').Trim('/').StartsWith("eisho", StringComparison.OrdinalIgnoreCase)) ?? false);

    private static List<string> ExpandIndexBundle(ToolchainRepositoryIndex index, string componentOrBundle)
    {
        if (index.Bundles is not null &&
            index.Bundles.TryGetValue(componentOrBundle, out var bundleItems))
            return [.. bundleItems];

        if (string.Equals(componentOrBundle, "all", StringComparison.OrdinalIgnoreCase))
            return (index.Packages ?? []).Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return [componentOrBundle];
    }

    private static ToolchainIndexPackage? SelectIndexPackage(List<ToolchainIndexPackage> packages, string id, string? requestedVersion)
    {
        var matching = packages.Where(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matching.Count == 0)
            return null;

        if (string.IsNullOrWhiteSpace(requestedVersion))
            return matching[^1];

        string norm = MahoPaths.NormalizeVersion(requestedVersion);
        return matching.FirstOrDefault(p =>
                   string.Equals(p.Version, requestedVersion, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(p.LayoutVersion, norm, StringComparison.OrdinalIgnoreCase))
               ?? matching.FirstOrDefault();
    }

    private static string ResolveMahoSubroot(string destRoot)
    {
        if (Directory.Exists(Path.Combine(destRoot, "maho")) || Directory.Exists(Path.Combine(destRoot, "miryo")))
            return Path.Combine(destRoot, "maho");

        if (Directory.Exists(Path.Combine(destRoot, "tools")) ||
            Directory.Exists(Path.Combine(destRoot, "compiler")) ||
            Directory.Exists(Path.Combine(destRoot, "server")))
            return destRoot;

        return Path.Combine(destRoot, "maho");
    }

    private static string ResolveLayoutDestination(
        string destRoot,
        string destMahoRoot,
        string destEishoRoot,
        string layout,
        bool isEisho,
        bool flatMiryoLayout = false)
    {
        string normalized = layout.Replace('\\', '/').Trim('/');
        if (isEisho || normalized.StartsWith("eisho/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, "eisho", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(normalized, "eisho", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(normalized))
                return destEishoRoot;
            if (normalized.StartsWith("eisho/", StringComparison.OrdinalIgnoreCase))
                return Path.Combine(destEishoRoot, normalized["eisho/".Length..]);
            return Path.Combine(destEishoRoot, normalized);
        }

        if (normalized.StartsWith("maho/", StringComparison.OrdinalIgnoreCase))
            return Path.Combine(destMahoRoot, normalized["maho/".Length..]);
        if (string.Equals(normalized, "maho", StringComparison.OrdinalIgnoreCase))
            return destMahoRoot;
        if (string.Equals(normalized, "miryo", StringComparison.OrdinalIgnoreCase))
            return flatMiryoLayout ? destRoot : Path.Combine(destRoot, normalized);
        if (normalized.StartsWith("miryo/", StringComparison.OrdinalIgnoreCase))
            return flatMiryoLayout ? Path.Combine(destRoot, normalized["miryo/".Length..]) : Path.Combine(destRoot, normalized);

        return Path.Combine(destMahoRoot, normalized);
    }

    private static void UpdateManifestsAndShims(
        string destRoot,
        string mahoRoot,
        string eishoRoot,
        string frontendVersion,
        string frontendLayoutVersion,
        string eishoVersion,
        string eishoLayoutVersion,
        IReadOnlyList<string> installed)
    {
        bool installedFrontendBundle = installed.Any(i => i is "maho-frontend" or "maho");
        bool installedTools = installedFrontendBundle || installed.Any(i => i is "tools" or "mahoc" or "maho-server");
        bool installedCompiler = installedFrontendBundle || installed.Any(i => i is "compiler" or "maho-compiler");
        bool installedMiryo = installed.Any(i => i is "miryo" or "miryo-update");
        bool installedEisho = installed.Any(i => i is "eisho-runtime" or "eisho" or "eil2llvmir" or "eisho-dump" or "eisho-codec");

        if (installedTools || installedCompiler)
        {
            string rootManifestPath = MahoPaths.GetServerManifestPath(mahoRoot);
            var existing = ToolchainRootManifest.Load(rootManifestPath);
            var toolsList = (existing.InstalledTools ?? []).ToList();
            if (installedTools && !toolsList.Contains(frontendLayoutVersion, StringComparer.OrdinalIgnoreCase))
                toolsList.Add(frontendLayoutVersion);

            var compilersList = (existing.InstalledCompilers ?? []).ToList();
            if (installedCompiler && !compilersList.Contains(frontendLayoutVersion, StringComparer.OrdinalIgnoreCase))
                compilersList.Add(frontendLayoutVersion);

            new ToolchainRootManifest(frontendLayoutVersion, toolsList, compilersList).Save(rootManifestPath);
        }

        if (installedTools)
        {
            string toolManifestPath = MahoPaths.GetToolManifestPath(frontendLayoutVersion, mahoRoot);
            if (!File.Exists(toolManifestPath))
            {
                var toolsMap = new Dictionary<string, string>();
                string toolDir = MahoPaths.GetToolDir(frontendLayoutVersion, mahoRoot);
                string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
                foreach (string name in new[] { "mahoc", "maho-server" })
                {
                    if (File.Exists(Path.Combine(toolDir, name + exeExt)) || File.Exists(Path.Combine(toolDir, name + ".dll")))
                        toolsMap[name] = name;
                }
                new ToolManifest(frontendVersion, frontendLayoutVersion, toolsMap).Save(toolManifestPath);
            }
        }

        if (installedTools || installedMiryo || installed.Any(i => i is "server" or "server-manager"))
        {
            var mgr = new LocalToolchainManager(mahoRoot);
            mgr.UpdateShims(frontendLayoutVersion);
        }

        if (installedEisho && Directory.Exists(eishoRoot))
        {
            string eishoManifestPath = MahoPaths.GetEishoManifestPath(eishoRoot);
            var existing = EishoRootManifest.Load(eishoManifestPath);
            var versions = (existing.InstalledVersions ?? []).ToList();
            if (!versions.Contains(eishoLayoutVersion, StringComparer.OrdinalIgnoreCase))
                versions.Add(eishoLayoutVersion);

            new EishoRootManifest(eishoLayoutVersion, versions).Save(eishoManifestPath);
            LocalToolchainManager.UpdateEishoShims(eishoRoot, eishoLayoutVersion);
        }
    }

    private static bool IsRunningMiryoSelfOverwrite(string componentId, string targetDir, out string? currentExeName)
    {
        currentExeName = null;
        if (!string.Equals(componentId, "miryo", StringComparison.OrdinalIgnoreCase))
            return false;

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe))
            return false;

        string currentDir = Path.GetFullPath(Path.GetDirectoryName(currentExe)!);
        string destFull = Path.GetFullPath(targetDir);
        if (!string.Equals(currentDir, destFull, StringComparison.Ordinal))
            return false;

        currentExeName = Path.GetFileName(currentExe);
        return true;
    }

    private static string StageMiryoUpdate(string stagedDir, string targetDir, string exeName)
    {
        Directory.CreateDirectory(targetDir);
        string stagedExe = Path.Combine(stagedDir, exeName);

        foreach (string file in Directory.GetFiles(stagedDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (string.Equals(name, exeName, StringComparison.OrdinalIgnoreCase))
                continue;
            CopyFilePreservingMode(file, Path.Combine(targetDir, name));
        }

        string pendingExe = Path.Combine(Path.GetTempPath(), $"miryo-staged-{Guid.NewGuid():N}-{exeName}");
        if (File.Exists(stagedExe))
            CopyFilePreservingMode(stagedExe, pendingExe);
        return pendingExe;
    }

    internal static bool TryParseGitHubReleasesUrl(string url, out string owner, out string repo, out string? tag)
    {
        owner = string.Empty;
        repo = string.Empty;
        tag = null;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return false;

        string[] segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || !string.Equals(segments[2], "releases", StringComparison.OrdinalIgnoreCase))
            return false;

        owner = segments[0];
        repo = segments[1];
        if (segments.Length >= 5 && string.Equals(segments[3], "tag", StringComparison.OrdinalIgnoreCase))
            tag = segments[4];

        return true;
    }

    private static string NormalizeGitHubTag(string version) =>
        version.StartsWith('v') || version.StartsWith('V') ? version : "v" + version;

    private string DownloadString(string url, int maxRetries = MiryoBootstrap.DefaultMaxRetries, TextWriter? progressOutput = null)
    {
        using var resp = MiryoBootstrap.SendWithRetry(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("miryo", MahoPaths.DefaultFrontendVersion));
                return req;
            },
            url,
            httpOverride,
            HttpCompletionOption.ResponseContentRead,
            maxRetries,
            MiryoBootstrap.DefaultConnectTimeoutSeconds,
            progressOutput);
        resp.EnsureSuccessStatusCode();
        return resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
    }

    private bool TryDownloadString(string url, out string? content, int maxRetries = MiryoBootstrap.DefaultMaxRetries, TextWriter? progressOutput = null)
    {
        try
        {
            content = DownloadString(url, maxRetries, progressOutput);
            return true;
        }
        catch
        {
            content = null;
            return false;
        }
    }

    private void DownloadFile(string url, string destinationPath, int maxRetries = MiryoBootstrap.DefaultMaxRetries, TextWriter? progressOutput = null)
    {
        using var resp = MiryoBootstrap.SendWithRetry(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("miryo", MahoPaths.DefaultFrontendVersion));
                return req;
            },
            url,
            httpOverride,
            HttpCompletionOption.ResponseHeadersRead,
            maxRetries,
            MiryoBootstrap.DefaultConnectTimeoutSeconds,
            progressOutput);
        resp.EnsureSuccessStatusCode();
        using var src = resp.Content.ReadAsStream();
        using var dst = File.Create(destinationPath);
        src.CopyTo(dst);
    }

    private static string ExtractArchiveUnwrappingSingleRoot(string archivePath, string extractDir)
    {
        Directory.CreateDirectory(extractDir);
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, extractDir, overwriteFiles: true);
        }
        else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                 archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            using var fs = File.OpenRead(archivePath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gz, extractDir, overwriteFiles: true);
        }
        else if (archivePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            TarFile.ExtractToDirectory(archivePath, extractDir, overwriteFiles: true);
        }
        else
        {
            throw new NotSupportedException($"Unsupported archive format: {archivePath}");
        }

        string[] topDirs = Directory.GetDirectories(extractDir);
        string[] topFiles = Directory.GetFiles(extractDir);
        if (topDirs.Length == 1 && topFiles.Length == 0)
            return topDirs[0];

        return extractDir;
    }

    private static void ExtractOrCopyFile(string filePath, string destDir)
    {
        if (filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase))
        {
            string extracted = ExtractArchiveUnwrappingSingleRoot(filePath, destDir);
            if (!string.Equals(extracted, destDir, StringComparison.Ordinal))
            {
                CopyDirectoryRecursive(extracted, destDir);
                Directory.Delete(extracted, recursive: true);
            }
        }
        else
        {
            string destFile = Path.Combine(destDir, Path.GetFileName(filePath));
            CopyFilePreservingMode(filePath, destFile);
        }
    }

    private static void VerifySha256(string filePath, string expectedSha256)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        string actual = Convert.ToHexString(hash);
        if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"SHA-256 checksum mismatch for '{Path.GetFileName(filePath)}': expected {expectedSha256}, got {actual}.");
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
            CopyFilePreservingMode(file, Path.Combine(destDir, Path.GetFileName(file)));

        foreach (string sub in Directory.GetDirectories(sourceDir))
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }

    private static void CopyFilePreservingMode(string sourceFile, string destFile)
    {
        File.Copy(sourceFile, destFile, overwrite: true);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                var mode = File.GetUnixFileMode(sourceFile);
                File.SetUnixFileMode(destFile, mode);
            }
            catch { }
        }
    }

    private static string CombineUrl(string baseUrl, string relative) =>
        baseUrl.TrimEnd('/') + "/" + relative.TrimStart('/');

    private static string GetUrlParent(string url)
    {
        int lastSlash = url.LastIndexOf('/');
        return lastSlash > 0 ? url[..lastSlash] : url;
    }

    private static void TryShutdownServerViaManager(string layoutVersion)
    {
        try
        {
            string? serverManager = MahoPaths.FindServerManager();
            if (serverManager is null)
                return;

            var psi = MiryoConfiguration.CreateProcessStartInfo(serverManager, ["shutdown", layoutVersion]);
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
        }
        catch { }
    }

    private static void CleanupDirectories(IEnumerable<string> dirs)
    {
        foreach (string dir in dirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }
    }
}
