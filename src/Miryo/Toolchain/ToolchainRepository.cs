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
using System.Text.RegularExpressions;

namespace Miryo.Toolchain;

/// <summary>
/// Implements <see cref="IToolchainRepository"/> for both HTTP(S) URLs (including GitHub Releases)
/// and local filesystem paths, supporting prebuilt package indices (<c>index.json</c> / unpacked <c>bin/</c>)
/// and runtime-agnostic source build manifests (<c>toolchain.build.json</c>).
/// </summary>
public sealed class ToolchainRepository : IToolchainRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private readonly HttpMessageInvoker? httpOverride;

    /// <summary>
    /// Initializes a new <see cref="ToolchainRepository"/> with an optional HTTP invoker override for testing.
    /// </summary>
    /// <param name="httpOverride">Optional custom <see cref="HttpMessageInvoker"/> used instead of the shared HTTP client.</param>
    public ToolchainRepository(HttpMessageInvoker? httpOverride = null)
    {
        this.httpOverride = httpOverride;
    }

    /// <summary> Creates the shared <see cref="HttpClient"/> configured with default timeout and user-agent headers. </summary>
    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("miryo", "1.0"));
        return client;
    }

    private sealed record ResolvedSource(
        ToolchainRepositoryIndex? Index,
        ToolchainBuildManifest? BuildManifest,
        string? BaseDirectory,
        string? BaseUrl,
        string? ExtractedSourceRoot,
        string? FallbackArchiveUrl,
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
                resolved = ResolveSource(src, requestedVersion, forceBuildFromSource: false, progressOutput: null, parsedChannel);
                if (resolved.Index?.Packages is { } pkgs)
                {
                    foreach (var pkg in pkgs)
                    {
                        var platforms = pkg.Artifacts?.Keys.ToList() ?? [];
                        results.Add(new RepositoryPackageSummary(pkg.Id, pkg.Kind, pkg.Version, pkg.LayoutVersion, platforms, src, resolved.IsPrerelease));
                    }
                }
                else if (resolved.BuildManifest is { } bm)
                {
                    foreach (var (id, comp) in bm.Components)
                    {
                        results.Add(new RepositoryPackageSummary(
                            id,
                            "source-component",
                            comp.Version ?? bm.Version,
                            bm.LayoutVersion,
                            ["source"],
                            src,
                            resolved.IsPrerelease));
                    }

                    if (bm.Bundles is not null)
                    {
                        foreach (var bundleName in bm.Bundles.Keys)
                        {
                            results.Add(new RepositoryPackageSummary(
                                bundleName,
                                "bundle",
                                bm.Version,
                                bm.LayoutVersion,
                                ["source"],
                                src,
                                resolved.IsPrerelease));
                        }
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
        ToolchainIndexPackage? IndexPackage,
        ToolchainBuildComponent? BuildComponent,
        ToolchainBuildManifest? BuildManifest);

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
                "0.2",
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
                    var resolved = ResolveSource(src, request.RequestedVersion, request.ForceBuildFromSource, progressOutput, channel, maxRetries);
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
                    "0.2",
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
                "0.2",
                [],
                ErrorMessage: ex.Message);
        }
        finally
        {
            var allCleanups = resolvedSources.SelectMany(r => r.Source.CleanupTempDirs).Prepend(stagingRoot);
            CleanupDirectories(allCleanups);
        }
    }

    /// <summary>
    /// Resolves bundle expansions and cross-source dependencies, then installs or builds each component into <paramref name="request"/>.
    /// </summary>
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
                if (src.Index is not null && !request.ForceBuildFromSource)
                {
                    var pkg = SelectIndexPackage(src.Index.Packages ?? [], id, request.RequestedVersion);
                    if (pkg is not null)
                        return new ComponentCandidate(pkg.Id, srcUrl, src, pkg, null, null);
                }

                if (src.BuildManifest is { } bm && bm.Components.TryGetValue(id, out var comp))
                    return new ComponentCandidate(id, srcUrl, src, null, comp, bm);
            }

            return null;
        }

        IReadOnlyList<string>? FindBundleExpansion(string id)
        {
            foreach (var (_, src) in resolvedSources)
            {
                if (src.Index is not null && !request.ForceBuildFromSource &&
                    src.Index.Bundles?.TryGetValue(id, out var idxBundle) == true)
                    return idxBundle;

                if (src.BuildManifest?.Bundles?.TryGetValue(id, out var bmBundle) == true)
                    return ExpandBuildManifestComponents(src.BuildManifest, id, includeDependencies: false);
            }
            return null;
        }

        // Determine initial component targets (expanding bundles across sources)
        var initialIds = new List<string>();
        bool isAll = string.Equals(request.ComponentOrBundle, "all", StringComparison.OrdinalIgnoreCase);

        if (isAll)
        {
            foreach (var (_, src) in resolvedSources)
            {
                if (src.Index is not null && !request.ForceBuildFromSource)
                {
                    foreach (string id in ExpandIndexBundle(src.Index, "all"))
                        initialIds.Add(id);
                }
                else if (src.BuildManifest is { } bm)
                {
                    foreach (string id in ExpandBuildManifestComponents(bm, "all", includeDependencies: false))
                        initialIds.Add(id);
                }
            }
        }
        else
        {
            bool expandedBundle = false;
            foreach (var (_, src) in resolvedSources)
            {
                if (src.Index is not null && !request.ForceBuildFromSource &&
                    src.Index.Bundles?.TryGetValue(request.ComponentOrBundle, out var idxBundle) == true)
                {
                    initialIds.AddRange(idxBundle);
                    expandedBundle = true;
                    break;
                }

                if (src.BuildManifest?.Bundles?.TryGetValue(request.ComponentOrBundle, out var bmBundle) == true)
                {
                    initialIds.AddRange(ExpandBuildManifestComponents(src.BuildManifest, request.ComponentOrBundle, includeDependencies: false));
                    expandedBundle = true;
                    break;
                }
            }

            if (!expandedBundle)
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

            if (request.IncludeDependencies)
            {
                IEnumerable<string>? deps = candidate.IndexPackage?.DependsOn?.Select(d => d.Contains('@') ? d[..d.IndexOf('@')] : d)
                    ?? candidate.BuildComponent?.DependsOn;
                if (deps is not null)
                {
                    foreach (string depId in deps)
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
        var installed = new List<string>();
        var pendingCommits = new List<(string ComponentId, string StagedDir, string TargetDir)>();
        var shimsToWrite = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var extractedSrcCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? effectiveVersion = request.RequestedVersion;
        string? effectiveLayoutVersion = null;
        string? stagedMiryoExe = null;
        int buildStepCounter = 0;

        foreach (var item in orderedPlan)
        {
            if (item.IndexPackage is { } pkg)
            {
                effectiveVersion ??= pkg.Version;
                effectiveLayoutVersion ??= pkg.LayoutVersion;

                if (pkg.Artifacts is null ||
                    (!pkg.Artifacts.TryGetValue(rid, out var artifact) &&
                     !pkg.Artifacts.TryGetValue("any", out artifact)))
                {
                    return new ToolchainInstallResult(
                        false,
                        pkg.Version,
                        pkg.LayoutVersion,
                        installed,
                        ErrorMessage: $"Component '{pkg.Id}' from '{item.SourceUrlOrPath}' has no artifact for platform '{rid}'.");
                }

                progress?.WriteLine($"Installing '{pkg.Id}' v{pkg.Version} ({rid}) from '{item.SourceUrlOrPath}'...");

                string targetDir = ResolveLayoutDestination(destRoot, destMahoRoot, artifact.Layout, request.FlatMiryoLayout);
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
                        ExtractOrCopyFile(srcPath, componentStage, pkg.Id);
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

                    ExtractOrCopyFile(downloadPath, componentStage, pkg.Id);
                }

                pendingCommits.Add((pkg.Id, componentStage, targetDir));
                installed.Add(pkg.Id);
            }
            else if (item.BuildComponent is { } comp && item.BuildManifest is { } bm)
            {
                string compVersion = !string.IsNullOrWhiteSpace(request.RequestedVersion)
                    ? request.RequestedVersion.TrimStart('v', 'V')
                    : (comp.Version ?? bm.Version);
                string compLayoutVersion = MahoPaths.NormalizeVersion(compVersion);
                if (string.IsNullOrWhiteSpace(request.RequestedVersion) && !string.IsNullOrWhiteSpace(bm.LayoutVersion))
                    compLayoutVersion = MahoPaths.NormalizeVersion(bm.LayoutVersion);

                effectiveVersion ??= compVersion;
                effectiveLayoutVersion ??= compLayoutVersion;

                var effectiveSourceSpec = comp.Source ?? bm.Source;
                string cacheKey = $"{item.SourceUrlOrPath}::{effectiveSourceSpec?.Url ?? "(inline)"}";
                if (!extractedSrcCache.TryGetValue(cacheKey, out string? srcRoot))
                {
                    string srcStage = Path.Combine(stagingRoot, $"src-{buildStepCounter++}");
                    Directory.CreateDirectory(srcStage);
                    srcRoot = EnsureExtractedSourceRoot(item.Source, bm, comp.Source, srcStage, request.VerifyChecksums, progress);
                    extractedSrcCache[cacheKey] = srcRoot;
                }

                string buildStage = Path.Combine(stagingRoot, $"build-out-{buildStepCounter++}");
                Directory.CreateDirectory(buildStage);

                var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["version"] = compVersion,
                    ["layoutVersion"] = compLayoutVersion,
                    ["miryoVersion"] = bm.MiryoVersion ?? "1.0.0",
                    ["rid"] = rid,
                    ["config"] = request.Configuration,
                    ["configuration"] = request.Configuration,
                    ["stage"] = buildStage,
                    ["src"] = srcRoot,
                    ["exeExt"] = OperatingSystem.IsWindows() ? ".exe" : string.Empty,
                    ["exe_ext"] = OperatingSystem.IsWindows() ? ".exe" : string.Empty
                };

                progress?.WriteLine($"Building component '{item.Id}' ({rid}) from '{item.SourceUrlOrPath}'...");

                if (comp.Checks is not null)
                {
                    foreach (var check in comp.Checks)
                        RunBuildCheck(check, srcRoot, vars);
                }

                foreach (var step in comp.Steps)
                    RunBuildStep(step, srcRoot, vars, progress);

                string stagedCompDir = ResolveLayoutDestination(buildStage, Path.Combine(buildStage, "maho"), Substitute(comp.InstallPath, vars));
                if (!Directory.Exists(stagedCompDir))
                {
                    return new ToolchainInstallResult(
                        false,
                        compVersion,
                        compLayoutVersion,
                        installed,
                        ErrorMessage: $"Build steps for '{item.Id}' did not produce expected output directory '{stagedCompDir}'.");
                }

                if (comp.CleanupPatterns is not null)
                    ApplyCleanupPatterns(stagedCompDir, comp.CleanupPatterns);

                if (comp.Manifest is not null)
                    WriteManifestFile(stagedCompDir, comp.Manifest, vars);

                string targetDir = ResolveLayoutDestination(destRoot, destMahoRoot, Substitute(comp.InstallPath, vars), request.FlatMiryoLayout);
                pendingCommits.Add((item.Id, stagedCompDir, targetDir));

                if (comp.Shims is not null)
                {
                    foreach (string s in comp.Shims)
                        shimsToWrite.Add(s);
                }

                installed.Add(item.Id);
            }
        }

        // Two-phase commit: write nothing to destRoot until every component built/verified cleanly.
        bool destExistedBefore = Directory.Exists(destRoot);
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
                File.Copy(file, destFile, overwrite: true);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
                CopyDirectoryWithRollback(subDir, Path.Combine(targetDir, Path.GetFileName(subDir)));
        }

        try
        {
            if (destExistedBefore && effectiveLayoutVersion is not null)
                TryShutdownServerViaManager(effectiveLayoutVersion);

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

            // Write bundle-level manifests for matching build-manifest bundles
            foreach (var (_, src) in resolvedSources)
            {
                if (src.BuildManifest?.Bundles is not { } bundles)
                    continue;

                var bVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["version"] = effectiveVersion ?? src.BuildManifest.Version,
                    ["layoutVersion"] = effectiveLayoutVersion ?? src.BuildManifest.LayoutVersion,
                    ["miryoVersion"] = src.BuildManifest.MiryoVersion ?? "1.0.0",
                    ["rid"] = rid,
                    ["config"] = request.Configuration,
                    ["configuration"] = request.Configuration,
                    ["exeExt"] = OperatingSystem.IsWindows() ? ".exe" : string.Empty,
                    ["exe_ext"] = OperatingSystem.IsWindows() ? ".exe" : string.Empty
                };

                foreach (var (bundleName, bundle) in bundles)
                {
                    bool matchesBundle = string.Equals(bundleName, request.ComponentOrBundle, StringComparison.OrdinalIgnoreCase) || isAll;
                    if (matchesBundle && bundle.Manifest is not null && !string.IsNullOrWhiteSpace(bundle.InstallPath))
                    {
                        string bundleTargetDir = ResolveLayoutDestination(destRoot, destMahoRoot, Substitute(bundle.InstallPath, bVars), request.FlatMiryoLayout);
                        if (Directory.Exists(bundleTargetDir))
                            WriteManifestFile(bundleTargetDir, bundle.Manifest, bVars);
                    }
                }
            }

            UpdateManifestsAndShims(destMahoRoot, effectiveVersion ?? "0.2.0", effectiveLayoutVersion ?? "0.2", installed, shimsToWrite);
        }
        catch
        {
            // Roll back partially committed files/directories so we never leave a corrupted SDK behind.
            for (int i = fileBackups.Count - 1; i >= 0; i--)
            {
                var (destFile, backupFile) = fileBackups[i];
                try
                {
                    if (backupFile is not null && File.Exists(backupFile))
                        File.Copy(backupFile, destFile, overwrite: true);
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

            throw;
        }

        return new ToolchainInstallResult(
            true,
            effectiveVersion ?? "0.2.0",
            effectiveLayoutVersion ?? "0.2",
            installed,
            StagedMiryoUpdatePath: stagedMiryoExe);
    }

    /// <summary>
    /// Resolves a GitHub Releases URL, direct HTTP(S) URL, archive, manifest file, or local directory into a <see cref="ResolvedSource"/>.
    /// </summary>
    private ResolvedSource ResolveSource(
        string sourceUrlOrPath,
        string? requestedVersion,
        bool forceBuildFromSource,
        TextWriter? progressOutput,
        ReleaseChannel channel = ReleaseChannel.Stable,
        int maxRetries = MiryoBootstrap.DefaultMaxRetries)
    {
        var cleanupDirs = new List<string>();

        // 1. GitHub Releases URL: https://github.com/<owner>/<repo>/releases[/tag/<tag>|/latest]
        if (TryParseGitHubReleasesUrl(sourceUrlOrPath, out string owner, out string repo, out string? urlTag))
        {
            string? effectiveTag = !string.IsNullOrWhiteSpace(requestedVersion) ? NormalizeGitHubTag(requestedVersion) : urlTag;
            string? tagName;
            bool isPrerelease;
            string? tarballUrl;
            string? zipballUrl;
            string? indexAssetUrl;
            string? buildManifestAssetUrl;

            if (!string.IsNullOrWhiteSpace(effectiveTag))
            {
                string apiUrl = $"https://api.github.com/repos/{owner}/{repo}/releases/tags/{effectiveTag}";
                progressOutput?.WriteLine($"Querying release metadata from {apiUrl}...");
                string releaseJson = DownloadString(apiUrl, maxRetries, progressOutput);
                using var doc = JsonDocument.Parse(releaseJson);
                var root = doc.RootElement;

                tagName = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : effectiveTag;
                isPrerelease = root.TryGetProperty("prerelease", out var preProp) && preProp.ValueKind == JsonValueKind.True;
                tarballUrl = root.TryGetProperty("tarball_url", out var tarProp) ? tarProp.GetString() : null;
                zipballUrl = root.TryGetProperty("zipball_url", out var zipProp) ? zipProp.GetString() : null;
                indexAssetUrl = null;
                buildManifestAssetUrl = null;

                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string? assetName = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                        string? downloadUrl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                        if (string.IsNullOrWhiteSpace(assetName) || string.IsNullOrWhiteSpace(downloadUrl))
                            continue;

                        if (string.Equals(assetName, "index.json", StringComparison.OrdinalIgnoreCase))
                            indexAssetUrl = downloadUrl;
                        else if (string.Equals(assetName, "toolchain.build.json", StringComparison.OrdinalIgnoreCase))
                            buildManifestAssetUrl = downloadUrl;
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
                        ? " If only pre-release versions are published, retry with '--channel beta' or '--channel alpha'."
                        : string.Empty;
                    throw new InvalidOperationException($"No {MiryoBootstrap.FormatChannelName(channel)} release found for '{owner}/{repo}'.{hint}");
                }

                tagName = rel.TagName;
                isPrerelease = rel.IsPrerelease;
                tarballUrl = rel.TarballUrl;
                zipballUrl = rel.ZipballUrl;
                indexAssetUrl = rel.FindAssetUrl("index.json");
                buildManifestAssetUrl = rel.FindAssetUrl("toolchain.build.json");
            }

            string? fallbackArchive = tarballUrl ?? zipballUrl;

            if (!forceBuildFromSource && indexAssetUrl is not null)
            {
                var idx = JsonSerializer.Deserialize(DownloadString(indexAssetUrl, maxRetries, progressOutput), MiryoJsonContext.Default.ToolchainRepositoryIndex);
                return new ResolvedSource(idx, null, null, GetUrlParent(indexAssetUrl), null, fallbackArchive, cleanupDirs, isPrerelease);
            }

            if (buildManifestAssetUrl is not null)
            {
                var bm = JsonSerializer.Deserialize(DownloadString(buildManifestAssetUrl, maxRetries, progressOutput), MiryoJsonContext.Default.ToolchainBuildManifest);
                if (bm is not null && !string.IsNullOrWhiteSpace(tagName) && string.IsNullOrWhiteSpace(bm.Version))
                    bm = bm with { Version = tagName.TrimStart('v', 'V') };
                return new ResolvedSource(null, bm, null, GetUrlParent(buildManifestAssetUrl), null, fallbackArchive, cleanupDirs, isPrerelease);
            }

            if (!string.IsNullOrWhiteSpace(fallbackArchive))
            {
                string extractDir = Path.Combine(Path.GetTempPath(), "miryo-src-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(extractDir);
                cleanupDirs.Add(extractDir);

                string archivePath = Path.Combine(extractDir, tarballUrl is not null ? "source.tar.gz" : "source.zip");
                progressOutput?.WriteLine($"Downloading source bundle from {fallbackArchive}...");
                DownloadFile(fallbackArchive, archivePath, maxRetries, progressOutput);
                string srcRoot = ExtractArchiveUnwrappingSingleRoot(archivePath, extractDir);

                string manifestPath = Path.Combine(srcRoot, "toolchain.build.json");
                if (File.Exists(manifestPath))
                {
                    var bm = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), MiryoJsonContext.Default.ToolchainBuildManifest);
                    return new ResolvedSource(null, bm, srcRoot, null, srcRoot, fallbackArchive, cleanupDirs, isPrerelease);
                }
            }

            throw new InvalidOperationException($"GitHub release '{sourceUrlOrPath}' does not contain index.json or toolchain.build.json.");
        }

        // 2. HTTP(S) direct URL (json, archive, or base directory URL)
        if (sourceUrlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            sourceUrlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (sourceUrlOrPath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                sourceUrlOrPath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
                sourceUrlOrPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string extractDir = Path.Combine(Path.GetTempPath(), "miryo-src-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(extractDir);
                cleanupDirs.Add(extractDir);

                string archivePath = Path.Combine(extractDir, Path.GetFileName(new Uri(sourceUrlOrPath).AbsolutePath));
                DownloadFile(sourceUrlOrPath, archivePath, maxRetries, progressOutput);
                string srcRoot = ExtractArchiveUnwrappingSingleRoot(archivePath, extractDir);
                return ResolveLocalDirectory(srcRoot, forceBuildFromSource, cleanupDirs);
            }

            if (sourceUrlOrPath.EndsWith("toolchain.build.json", StringComparison.OrdinalIgnoreCase))
            {
                var bm = JsonSerializer.Deserialize(DownloadString(sourceUrlOrPath, maxRetries, progressOutput), MiryoJsonContext.Default.ToolchainBuildManifest);
                return new ResolvedSource(null, bm, null, GetUrlParent(sourceUrlOrPath), null, null, cleanupDirs);
            }

            if (sourceUrlOrPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var idx = JsonSerializer.Deserialize(DownloadString(sourceUrlOrPath, maxRetries, progressOutput), MiryoJsonContext.Default.ToolchainRepositoryIndex);
                return new ResolvedSource(idx, null, null, GetUrlParent(sourceUrlOrPath), null, null, cleanupDirs);
            }

            // Probe <url>/index.json, then <url>/toolchain.build.json
            if (!forceBuildFromSource && TryDownloadString(CombineUrl(sourceUrlOrPath, "index.json"), out string? idxJson, maxRetries, progressOutput))
            {
                var idx = JsonSerializer.Deserialize(idxJson!, MiryoJsonContext.Default.ToolchainRepositoryIndex);
                return new ResolvedSource(idx, null, null, sourceUrlOrPath.TrimEnd('/'), null, null, cleanupDirs);
            }

            if (TryDownloadString(CombineUrl(sourceUrlOrPath, "toolchain.build.json"), out string? bmJson, maxRetries, progressOutput))
            {
                var bm = JsonSerializer.Deserialize(bmJson!, MiryoJsonContext.Default.ToolchainBuildManifest);
                return new ResolvedSource(null, bm, null, sourceUrlOrPath.TrimEnd('/'), null, null, cleanupDirs);
            }

            throw new InvalidOperationException($"No index.json or toolchain.build.json found at '{sourceUrlOrPath}'.");
        }

        // 3. Local filesystem path (file://, archive, manifest file, or directory)
        string localPath = sourceUrlOrPath.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            ? new Uri(sourceUrlOrPath).LocalPath
            : Path.GetFullPath(sourceUrlOrPath);

        if (File.Exists(localPath))
        {
            if (localPath.EndsWith("toolchain.build.json", StringComparison.OrdinalIgnoreCase))
            {
                var bm = JsonSerializer.Deserialize(File.ReadAllText(localPath), MiryoJsonContext.Default.ToolchainBuildManifest);
                string dir = Path.GetDirectoryName(localPath)!;
                string? existingSrc = Directory.Exists(Path.Combine(dir, "src")) ? dir : null;
                return new ResolvedSource(null, bm, dir, null, existingSrc, null, cleanupDirs);
            }

            if (localPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var idx = JsonSerializer.Deserialize(File.ReadAllText(localPath), MiryoJsonContext.Default.ToolchainRepositoryIndex);
                return new ResolvedSource(idx, null, Path.GetDirectoryName(localPath)!, null, null, null, cleanupDirs);
            }

            string extractDir = Path.Combine(Path.GetTempPath(), "miryo-src-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(extractDir);
            cleanupDirs.Add(extractDir);
            string srcRoot = ExtractArchiveUnwrappingSingleRoot(localPath, extractDir);
            return ResolveLocalDirectory(srcRoot, forceBuildFromSource, cleanupDirs);
        }

        if (Directory.Exists(localPath))
            return ResolveLocalDirectory(localPath, forceBuildFromSource, cleanupDirs);

        throw new DirectoryNotFoundException($"Repository path not found: {localPath}");
    }

    /// <summary> Resolves a local directory containing <c>index.json</c>, <c>toolchain.build.json</c>, or a standard toolchain layout. </summary>
    private static ResolvedSource ResolveLocalDirectory(string dirPath, bool forceBuildFromSource, List<string> cleanupDirs)
    {
        string indexPath = Path.Combine(dirPath, "index.json");
        if (!forceBuildFromSource && File.Exists(indexPath))
        {
            var idx = JsonSerializer.Deserialize(File.ReadAllText(indexPath), MiryoJsonContext.Default.ToolchainRepositoryIndex);
            return new ResolvedSource(idx, null, dirPath, null, null, null, cleanupDirs);
        }

        string buildManifestPath = Path.Combine(dirPath, "toolchain.build.json");
        if (File.Exists(buildManifestPath))
        {
            var bm = JsonSerializer.Deserialize(File.ReadAllText(buildManifestPath), MiryoJsonContext.Default.ToolchainBuildManifest);
            string? srcRoot = Directory.Exists(Path.Combine(dirPath, "src")) ? dirPath : null;
            return new ResolvedSource(null, bm, dirPath, null, srcRoot, null, cleanupDirs);
        }

        if (!forceBuildFromSource && TrySynthesizeIndexFromLayout(dirPath, out var synthesized))
            return new ResolvedSource(synthesized, null, dirPath, null, null, null, cleanupDirs);

        throw new InvalidOperationException($"Directory '{dirPath}' does not contain index.json, toolchain.build.json, or a recognized bin/ toolchain layout.");
    }

    /// <summary> Synthesizes a <see cref="ToolchainRepositoryIndex"/> by inspecting an unpacked <c>maho/</c> and <c>miryo/</c> directory tree. </summary>
    private static bool TrySynthesizeIndexFromLayout(string rootDir, out ToolchainRepositoryIndex? index)
    {
        string mahoSub = Directory.Exists(Path.Combine(rootDir, "maho")) ? Path.Combine(rootDir, "maho") : rootDir;
        string miryoSub = Path.Combine(rootDir, "miryo");
        bool hasMahoLayout = Directory.Exists(Path.Combine(mahoSub, "tools")) ||
                             Directory.Exists(Path.Combine(mahoSub, "compiler")) ||
                             Directory.Exists(Path.Combine(mahoSub, "server"));

        if (!hasMahoLayout && !Directory.Exists(miryoSub))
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
                bm.Version,
                null,
                new Dictionary<string, ToolchainIndexArtifact>
                {
                    [rid] = new ToolchainIndexArtifact("miryo", null, "miryo")
                }));
        }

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
                        ["any"] = new ToolchainIndexArtifact(Path.GetRelativePath(rootDir, verDir), null, $"compiler/{MahoPaths.FormatVersionDir(layoutVer)}")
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
                rm.ActiveCompilerVersion,
                null,
                new Dictionary<string, ToolchainIndexArtifact>
                {
                    [rid] = new ToolchainIndexArtifact(Path.GetRelativePath(rootDir, serverDir), null, "server")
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
                        [rid] = new ToolchainIndexArtifact(relDir, null, $"tools/{MahoPaths.FormatVersionDir(layoutVer)}")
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
                                [rid] = new ToolchainIndexArtifact(relTarget, null, $"tools/{MahoPaths.FormatVersionDir(layoutVer)}")
                            }));
                    }
                }
            }
        }

        string runtimeDir = Path.Combine(mahoSub, "runtime");
        if (Directory.Exists(runtimeDir))
        {
            packages.Add(new ToolchainIndexPackage(
                "runtime",
                "runtime",
                "1.0.0",
                "0.2",
                null,
                new Dictionary<string, ToolchainIndexArtifact>
                {
                    [rid] = new ToolchainIndexArtifact(Path.GetRelativePath(rootDir, runtimeDir), null, "runtime")
                }));
        }

        var bundleMembers = packages
            .Select(p => p.Id)
            .Where(id => id is "miryo" or "compiler" or "server" or "tools" or "runtime")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        index = new ToolchainRepositoryIndex(
            1,
            null,
            packages,
            new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["all"] = bundleMembers
            });
        return true;
    }

    /// <summary> Downloads or locates and extracts the source tree required to build a component from a build manifest. </summary>
    private string EnsureExtractedSourceRoot(
        ResolvedSource resolved,
        ToolchainBuildManifest manifest,
        ToolchainManifestSource? componentSource,
        string stagingRoot,
        bool verifyChecksums,
        TextWriter? progress)
    {
        if (componentSource is null && !string.IsNullOrWhiteSpace(resolved.ExtractedSourceRoot) && Directory.Exists(resolved.ExtractedSourceRoot))
            return resolved.ExtractedSourceRoot;

        var effectiveSource = componentSource ?? manifest.Source;
        var vars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["version"] = manifest.Version,
            ["layoutVersion"] = manifest.LayoutVersion
        };

        string? sourceUrl = effectiveSource?.Url is not null ? Substitute(effectiveSource.Url, vars) : resolved.FallbackArchiveUrl;
        if (string.IsNullOrWhiteSpace(sourceUrl))
            throw new InvalidOperationException("toolchain.build.json does not specify a source URL and no local source directory is available.");

        string extractDir = Path.Combine(stagingRoot, "src");
        Directory.CreateDirectory(extractDir);

        if (sourceUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            sourceUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            string ext = sourceUrl.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz";
            string archivePath = Path.Combine(stagingRoot, "source" + ext);
            progress?.WriteLine($"Downloading source archive from {sourceUrl}...");
            DownloadFile(sourceUrl, archivePath, MiryoBootstrap.DefaultMaxRetries, progress);

            if (verifyChecksums && !string.IsNullOrWhiteSpace(effectiveSource?.Sha256))
                VerifySha256(archivePath, effectiveSource.Sha256);

            return ExtractArchiveUnwrappingSingleRoot(archivePath, extractDir);
        }

        string localSrc = sourceUrl.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            ? new Uri(sourceUrl).LocalPath
            : Path.GetFullPath(Path.Combine(resolved.BaseDirectory ?? Directory.GetCurrentDirectory(), sourceUrl));

        if (Directory.Exists(localSrc))
            return localSrc;

        if (File.Exists(localSrc))
        {
            if (verifyChecksums && !string.IsNullOrWhiteSpace(effectiveSource?.Sha256))
                VerifySha256(localSrc, effectiveSource.Sha256);

            return ExtractArchiveUnwrappingSingleRoot(localSrc, extractDir);
        }

        throw new FileNotFoundException($"Source path not found: {localSrc}", localSrc);
    }

    /// <summary> Expands a component or bundle name against a prebuilt <see cref="ToolchainRepositoryIndex"/>. </summary>
    private static List<string> ExpandIndexBundle(ToolchainRepositoryIndex index, string componentOrBundle)
    {
        if (index.Bundles is not null &&
            index.Bundles.TryGetValue(componentOrBundle, out var bundleItems))
            return [.. bundleItems];

        if (string.Equals(componentOrBundle, "all", StringComparison.OrdinalIgnoreCase))
            return (index.Packages ?? []).Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        return [componentOrBundle];
    }

    /// <summary> Expands a component or bundle name in a <see cref="ToolchainBuildManifest"/>, optionally ordering dependencies topologically. </summary>
    private static List<string> ExpandBuildManifestComponents(
        ToolchainBuildManifest manifest,
        string componentOrBundle,
        bool includeDependencies)
    {
        var initial = new List<string>();
        if (manifest.Bundles is not null && manifest.Bundles.TryGetValue(componentOrBundle, out var bundle))
            initial.AddRange(bundle.Components);
        else if (string.Equals(componentOrBundle, "all", StringComparison.OrdinalIgnoreCase))
            initial.AddRange(manifest.Components.Keys);
        else
            initial.Add(componentOrBundle);

        // Expand nested bundle names (e.g. bundle "all" containing bundle "tools")
        var expanded = new List<string>();
        foreach (string item in initial)
        {
            if (manifest.Bundles is not null && manifest.Bundles.TryGetValue(item, out var nested))
                expanded.AddRange(nested.Components);
            else
                expanded.Add(item);
        }

        if (!includeDependencies)
            return expanded.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var ordered = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string id)
        {
            if (!visited.Add(id)) return;
            if (manifest.Components.TryGetValue(id, out var comp) && comp.DependsOn is not null)
            {
                foreach (string dep in comp.DependsOn)
                    Visit(dep);
            }
            ordered.Add(id);
        }

        foreach (string id in expanded)
            Visit(id);

        return ordered;
    }

    /// <summary> Selects the best matching <see cref="ToolchainIndexPackage"/> for <paramref name="id"/> and <paramref name="requestedVersion"/>. </summary>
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

    /// <summary> Executes a prerequisite command check and validates its minimum version if specified. </summary>
    private static void RunBuildCheck(ToolchainBuildCheck check, string workingDir, IReadOnlyDictionary<string, string> vars)
    {
        var psi = new ProcessStartInfo(Substitute(check.Command, vars))
        {
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (check.Args is not null)
        {
            foreach (string arg in check.Args)
                psi.ArgumentList.Add(Substitute(arg, vars));
        }

        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex) when (string.Equals(check.Command, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Building from source requires the .NET SDK ({check.MinVersion ?? "latest"}), but 'dotnet' could not be found: {ex.Message}");
        }
        using var started = proc
            ?? throw new InvalidOperationException($"Failed to execute build prerequisite check '{check.Command}'.");
        string stdout = started.StandardOutput.ReadToEnd();
        string stderr = started.StandardError.ReadToEnd();
        started.WaitForExit();

        if (started.ExitCode != 0)
            throw new InvalidOperationException($"Build prerequisite '{check.Command}' failed (exit {started.ExitCode}): {stderr}".Trim());

        if (!string.IsNullOrWhiteSpace(check.MinVersion))
        {
            var match = Regex.Match(stdout, @"\d+(\.\d+)+");
            if (match.Success && Version.TryParse(NormalizeToComparableVersion(match.Value), out var actual) &&
                Version.TryParse(NormalizeToComparableVersion(check.MinVersion), out var minVer) &&
                actual < minVer)
            {
                throw new InvalidOperationException($"Prerequisite '{check.Command}' version {actual} is below required {minVer}.");
            }
        }
    }

    /// <summary> Ensures a version string has at least a major.minor format for <c>Version.TryParse</c>. </summary>
    private static string NormalizeToComparableVersion(string v)
    {
        int dotCount = v.Count(c => c == '.');
        return dotCount == 0 ? v + ".0" : v;
    }

    /// <summary> Executes a single build step process with substituted arguments, working directory, and environment variables. </summary>
    private static void RunBuildStep(
        ToolchainBuildStep step,
        string srcRoot,
        IReadOnlyDictionary<string, string> vars,
        TextWriter? progress)
    {
        string cmd = Substitute(step.Command, vars);
        string workDir = !string.IsNullOrWhiteSpace(step.WorkingDir)
            ? Path.GetFullPath(Path.Combine(srcRoot, Substitute(step.WorkingDir, vars)))
            : srcRoot;

        var psi = new ProcessStartInfo(cmd)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (step.Args is not null)
        {
            foreach (string arg in step.Args)
                psi.ArgumentList.Add(Substitute(arg, vars));
        }

        if (step.Env is not null)
        {
            foreach (var (k, v) in step.Env)
                psi.Environment[k] = Substitute(v, vars);
        }

        progress?.WriteLine($"  > {cmd} {string.Join(" ", psi.ArgumentList)}");

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start build step command '{cmd}'.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
        {
            string details = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
            throw new InvalidOperationException($"Build step '{cmd}' failed with exit code {proc.ExitCode}: {details.Trim()}");
        }
    }

    /// <summary> Deletes files matching any glob pattern in <paramref name="patterns"/> under <paramref name="dir"/>. </summary>
    private static void ApplyCleanupPatterns(string dir, IEnumerable<string> patterns)
    {
        foreach (string pattern in patterns)
        {
            foreach (string file in Directory.GetFiles(dir, pattern, SearchOption.AllDirectories))
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    /// <summary> Substitutes variables into <paramref name="outputManifest"/> JSON content and writes the formatted manifest file. </summary>
    private static void WriteManifestFile(string targetDir, ToolchainBuildOutputManifest outputManifest, IReadOnlyDictionary<string, string> vars)
    {
        Directory.CreateDirectory(targetDir);
        string rawJson = outputManifest.Content.GetRawText();
        string substituted = Substitute(rawJson, vars);
        using var doc = JsonDocument.Parse(substituted);
        string formatted = JsonSerializer.Serialize(doc.RootElement, MiryoJsonContext.Default.JsonElement);
        File.WriteAllText(Path.Combine(targetDir, outputManifest.File), formatted);
    }

    /// <summary> Resolves the <c>maho</c> toolchain subroot directory within <paramref name="destRoot"/>. </summary>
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

    /// <summary> Maps a manifest layout path (such as <c>maho/...</c> or <c>miryo/...</c>) to its destination directory. </summary>
    private static string ResolveLayoutDestination(string destRoot, string destMahoRoot, string layout, bool flatMiryoLayout = false)
    {
        string normalized = layout.Replace('\\', '/').Trim('/');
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

    /// <summary> Updates root and tool manifests under <paramref name="mahoRoot"/> and refreshes shims after installation. </summary>
    private static void UpdateManifestsAndShims(
        string mahoRoot,
        string version,
        string layoutVersion,
        IReadOnlyList<string> installed,
        IReadOnlySet<string>? explicitShims = null)
    {
        bool installedTools = installed.Any(i => i is "tools" or "mahoc" or "maho-server");
        bool installedCompiler = installed.Any(i => i is "compiler" or "maho-compiler");

        if (installedTools || installedCompiler)
        {
            string rootManifestPath = MahoPaths.GetServerManifestPath(mahoRoot);
            var existing = ToolchainRootManifest.Load(rootManifestPath);
            var toolsList = (existing.InstalledTools ?? []).ToList();
            if (installedTools && !toolsList.Contains(layoutVersion, StringComparer.OrdinalIgnoreCase))
                toolsList.Add(layoutVersion);

            var compilersList = (existing.InstalledCompilers ?? []).ToList();
            if (installedCompiler && !compilersList.Contains(layoutVersion, StringComparer.OrdinalIgnoreCase))
                compilersList.Add(layoutVersion);

            new ToolchainRootManifest(layoutVersion, toolsList, compilersList).Save(rootManifestPath);
        }

        if (installedTools)
        {
            string toolManifestPath = MahoPaths.GetToolManifestPath(layoutVersion, mahoRoot);
            if (!File.Exists(toolManifestPath))
            {
                var toolsMap = new Dictionary<string, string>();
                string toolDir = MahoPaths.GetToolDir(layoutVersion, mahoRoot);
                string exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
                foreach (string name in new[] { "mahoc", "maho-server" })
                {
                    if (File.Exists(Path.Combine(toolDir, name + exeExt)) || File.Exists(Path.Combine(toolDir, name + ".dll")))
                        toolsMap[name] = name;
                }
                new ToolManifest(version, layoutVersion, toolsMap).Save(toolManifestPath);
            }

            var mgr = new LocalToolchainManager(mahoRoot);
            mgr.UpdateShims(layoutVersion);
        }
        else if (explicitShims is { Count: > 0 })
        {
            var mgr = new LocalToolchainManager(mahoRoot);
            mgr.UpdateShims(layoutVersion);
        }
    }

    /// <summary> Determines whether installing <paramref name="componentId"/> would overwrite the currently running <c>miryo</c> executable. </summary>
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

    /// <summary> Copies supporting files to <paramref name="targetDir"/> and stages the running <c>miryo</c> executable to a temp file for deferred replacement. </summary>
    private static string StageMiryoUpdate(string stagedDir, string targetDir, string exeName)
    {
        Directory.CreateDirectory(targetDir);
        string stagedExe = Path.Combine(stagedDir, exeName);

        // Copy supporting files except the active miryo binary itself
        foreach (string file in Directory.GetFiles(stagedDir, "*", SearchOption.TopDirectoryOnly))
        {
            string name = Path.GetFileName(file);
            if (string.Equals(name, exeName, StringComparison.OrdinalIgnoreCase))
                continue;
            File.Copy(file, Path.Combine(targetDir, name), overwrite: true);
        }

        string pendingExe = Path.Combine(Path.GetTempPath(), $"miryo-staged-{Guid.NewGuid():N}-{exeName}");
        if (File.Exists(stagedExe))
            File.Copy(stagedExe, pendingExe, overwrite: true);
        return pendingExe;
    }

    /// <summary> Parses a GitHub Releases URL into repository owner, name, and optional release tag. </summary>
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

    /// <summary> Ensures a version string is prefixed with <c>v</c> for GitHub release tag lookups. </summary>
    private static string NormalizeGitHubTag(string version) =>
        version.StartsWith('v') || version.StartsWith('V') ? version : "v" + version;

    /// <summary> Downloads the response body from <paramref name="url"/> as a UTF-8 string with retry logic. </summary>
    private string DownloadString(string url, int maxRetries = MiryoBootstrap.DefaultMaxRetries, TextWriter? progressOutput = null)
    {
        using var resp = MiryoBootstrap.SendWithRetry(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("miryo", "1.0"));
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

    /// <summary> Attempts to download <paramref name="url"/> as a string, returning <c>false</c> on HTTP or network failure. </summary>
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

    /// <summary> Streams the contents of <paramref name="url"/> to <paramref name="destinationPath"/> with retry logic. </summary>
    private void DownloadFile(string url, string destinationPath, int maxRetries = MiryoBootstrap.DefaultMaxRetries, TextWriter? progressOutput = null)
    {
        using var resp = MiryoBootstrap.SendWithRetry(
            () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("miryo", "1.0"));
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

    /// <summary> Extracts a <c>.zip</c>, <c>.tar.gz</c>, <c>.tgz</c>, or <c>.tar</c> archive, unwrapping a single top-level directory if present. </summary>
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

    /// <summary> Extracts <paramref name="filePath"/> into <paramref name="destDir"/> if it is a supported archive, or copies it directly otherwise. </summary>
    private static void ExtractOrCopyFile(string filePath, string destDir, string id)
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
            File.Copy(filePath, destFile, overwrite: true);
        }
    }

    /// <summary> Verifies that the SHA-256 hash of <paramref name="filePath"/> matches <paramref name="expectedSha256"/>. </summary>
    private static void VerifySha256(string filePath, string expectedSha256)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        string actual = Convert.ToHexString(hash);
        if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"SHA-256 checksum mismatch for '{Path.GetFileName(filePath)}': expected {expectedSha256}, got {actual}.");
        }
    }

    /// <summary> Recursively copies files and subdirectories from <paramref name="sourceDir"/> into <paramref name="destDir"/>. </summary>
    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);

        foreach (string sub in Directory.GetDirectories(sourceDir))
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }

    /// <summary> Replaces case-insensitive <c>{key}</c> placeholders in <paramref name="input"/> using <paramref name="vars"/>. </summary>
    private static string Substitute(string input, IReadOnlyDictionary<string, string> vars)
    {
        string result = input;
        foreach (var (k, v) in vars)
            result = result.Replace("{" + k + "}", v, StringComparison.OrdinalIgnoreCase);
        return result;
    }

    /// <summary> Combines a base URL with a relative path segment. </summary>
    private static string CombineUrl(string baseUrl, string relative) =>
        baseUrl.TrimEnd('/') + "/" + relative.TrimStart('/');

    /// <summary> Returns the parent URL prefix before the final slash. </summary>
    private static string GetUrlParent(string url)
    {
        int lastSlash = url.LastIndexOf('/');
        return lastSlash > 0 ? url[..lastSlash] : url;
    }

    /// <summary>Invokes <c>server-manager shutdown &lt;version&gt;</c> best-effort so Miryo does not link MahoServer.</summary>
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

    /// <summary> Best-effort recursive deletion of temporary staging directories. </summary>
    private static void CleanupDirectories(IEnumerable<string> dirs)
    {
        foreach (string dir in dirs)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }
    }
}
