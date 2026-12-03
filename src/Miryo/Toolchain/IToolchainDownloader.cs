using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Miryo.Toolchain;

/// <summary>
/// Options for installing or updating toolchain components from a repository URL or local path.
/// </summary>
public sealed record ToolchainInstallRequest(
    string ComponentOrBundle,
    string SourceUrlOrPath,
    string DestinationRoot,
    string? RequestedVersion = null,
    string? PlatformRid = null,
    string Configuration = "Release",
    bool ForceBuildFromSource = false,
    bool VerifyChecksums = true,
    bool IncludeDependencies = true,
    bool Force = false,
    IReadOnlyList<string>? AdditionalSources = null)
{
    /// <summary> Ordered, deduplicated list of all repository sources to search. </summary>
    public IReadOnlyList<string> AllSources
    {
        get
        {
            var list = new List<string>();
            if (!string.IsNullOrWhiteSpace(SourceUrlOrPath))
                list.Add(SourceUrlOrPath);
            if (AdditionalSources is not null)
            {
                foreach (string src in AdditionalSources)
                {
                    if (!string.IsNullOrWhiteSpace(src) && !list.Contains(src, System.StringComparer.OrdinalIgnoreCase))
                        list.Add(src);
                }
            }
            return list;
        }
    }
}

/// <summary>
/// Result of installing or updating one or more toolchain components.
/// </summary>
public sealed record ToolchainInstallResult(
    bool Success,
    string Version,
    string LayoutVersion,
    IReadOnlyList<string> InstalledComponents,
    string? StagedMiryoUpdatePath = null,
    string? ErrorMessage = null);

/// <summary>
/// Summary of an available package or component from a repository.
/// </summary>
public sealed record RepositoryPackageSummary(
    string Id,
    string Kind,
    string Version,
    string LayoutVersion,
    IReadOnlyList<string> Platforms,
    string? Source = null);

/// <summary>
/// Abstraction for inspecting, downloading, building from source manifests, and installing toolchains.
/// Supports both prebuilt package repositories (<c>index.json</c> / unpacked <c>bin/</c> layouts)
/// and runtime-agnostic source build-manifest repositories (<c>toolchain.build.json</c>) across one or multiple sources.
/// </summary>
public interface IToolchainRepository
{
    IReadOnlyList<RepositoryPackageSummary> ListAvailable(string sourceUrlOrPath, string? requestedVersion = null);

    IReadOnlyList<RepositoryPackageSummary> ListAvailable(IReadOnlyList<string> sources, string? requestedVersion = null);

    ToolchainInstallResult Install(ToolchainInstallRequest request, TextWriter? progressOutput = null);
}

/// <summary>
/// Legacy downloader abstraction kept for compatibility; delegates to repository primitives when needed.
/// </summary>
public interface IToolchainDownloader
{
    bool CheckForUpdates(string currentVersion, out string? latestVersion);
    string? DownloadToolchain(string version);
    string? DownloadLibrary(string name, string version);
}

/// <summary>
/// Local/offline implementation of <see cref="IToolchainDownloader"/>.
/// </summary>
public sealed class LocalToolchainDownloader : IToolchainDownloader
{
    public bool CheckForUpdates(string currentVersion, out string? latestVersion)
    {
        latestVersion = null;
        return false;
    }

    public string? DownloadToolchain(string version) => null;

    public string? DownloadLibrary(string name, string version) => null;
}

#region Repository Index & Source Build Manifest Models

public sealed record ToolchainRepositoryIndex(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("channels")] Dictionary<string, Dictionary<string, string>>? Channels,
    [property: JsonPropertyName("packages")] List<ToolchainIndexPackage>? Packages,
    [property: JsonPropertyName("bundles")] Dictionary<string, List<string>>? Bundles);

public sealed record ToolchainIndexPackage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("layoutVersion")] string LayoutVersion,
    [property: JsonPropertyName("dependsOn")] List<string>? DependsOn,
    [property: JsonPropertyName("artifacts")] Dictionary<string, ToolchainIndexArtifact>? Artifacts);

public sealed record ToolchainIndexArtifact(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("layout")] string Layout);

public sealed record ToolchainBuildManifest(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("layoutVersion")] string LayoutVersion,
    [property: JsonPropertyName("miryoVersion")] string? MiryoVersion,
    [property: JsonPropertyName("source")] ToolchainManifestSource? Source,
    [property: JsonPropertyName("components")] Dictionary<string, ToolchainBuildComponent> Components,
    [property: JsonPropertyName("bundles")] Dictionary<string, ToolchainBuildBundle>? Bundles);

public sealed record ToolchainManifestSource(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("ref")] string? Ref);

public sealed record ToolchainBuildComponent(
    [property: JsonPropertyName("version")] string? Version,
    [property: JsonPropertyName("dependsOn")] List<string>? DependsOn,
    [property: JsonPropertyName("checks")] List<ToolchainBuildCheck>? Checks,
    [property: JsonPropertyName("steps")] List<ToolchainBuildStep> Steps,
    [property: JsonPropertyName("installPath")] string InstallPath,
    [property: JsonPropertyName("cleanupPatterns")] List<string>? CleanupPatterns,
    [property: JsonPropertyName("shims")] List<string>? Shims,
    [property: JsonPropertyName("manifest")] ToolchainBuildOutputManifest? Manifest,
    [property: JsonPropertyName("source")] ToolchainManifestSource? Source = null);

public sealed record ToolchainBuildCheck(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("args")] List<string>? Args,
    [property: JsonPropertyName("minVersion")] string? MinVersion);

public sealed record ToolchainBuildStep(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("args")] List<string>? Args,
    [property: JsonPropertyName("workingDir")] string? WorkingDir,
    [property: JsonPropertyName("env")] Dictionary<string, string>? Env);

public sealed record ToolchainBuildOutputManifest(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("content")] JsonElement Content);

public sealed record ToolchainBuildBundle(
    [property: JsonPropertyName("components")] List<string> Components,
    [property: JsonPropertyName("installPath")] string? InstallPath,
    [property: JsonPropertyName("manifest")] ToolchainBuildOutputManifest? Manifest);

#endregion
