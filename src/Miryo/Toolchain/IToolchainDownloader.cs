using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;

namespace Miryo.Toolchain;

/// <summary>
/// Options for installing or updating prebuilt toolchain components from a repository URL or local path.
/// </summary>
public sealed record ToolchainInstallRequest(
    string ComponentOrBundle,
    string SourceUrlOrPath,
    string DestinationRoot,
    string? RequestedVersion = null,
    string? PlatformRid = null,
    string Configuration = "Release",
    bool VerifyChecksums = true,
    bool IncludeDependencies = true,
    bool Force = false,
    IReadOnlyList<string>? AdditionalSources = null,
    bool FlatSdkLayout = false,
    bool FlatMiryoLayout = false,
    string? Channel = null,
    int MaxRetries = MiryoBootstrap.DefaultMaxRetries,
    string? EishoDestinationRoot = null)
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
                    if (!string.IsNullOrWhiteSpace(src) && !list.Contains(src, StringComparer.OrdinalIgnoreCase))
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
    string? Source = null,
    bool IsPrerelease = false);

/// <summary>
/// Abstraction for inspecting, downloading, and installing prebuilt toolchains from
/// <c>index.json</c> package repositories or unpacked local toolchain layouts.
/// </summary>
public interface IToolchainRepository
{
    /// <summary>
    /// Lists packages, components, and bundles available in a single repository source.
    /// </summary>
    IReadOnlyList<RepositoryPackageSummary> ListAvailable(string sourceUrlOrPath, string? requestedVersion = null);

    /// <summary>
    /// Lists packages, components, and bundles available across multiple repository sources.
    /// </summary>
    IReadOnlyList<RepositoryPackageSummary> ListAvailable(IReadOnlyList<string> sources, string? requestedVersion = null);

    /// <summary>
    /// Installs or updates the requested prebuilt toolchain component or bundle according to <paramref name="request"/>.
    /// </summary>
    ToolchainInstallResult Install(ToolchainInstallRequest request, TextWriter? progressOutput = null);
}

/// <summary>
/// Legacy downloader abstraction kept for compatibility; delegates to repository primitives when needed.
/// </summary>
public interface IToolchainDownloader
{
    /// <summary> Checks whether a newer toolchain version is available relative to <paramref name="currentVersion"/>. </summary>
    bool CheckForUpdates(string currentVersion, out string? latestVersion);

    /// <summary> Downloads the specified toolchain version and returns the local path if available. </summary>
    string? DownloadToolchain(string version);

    /// <summary> Downloads the specified library package version and returns the local path if available. </summary>
    string? DownloadLibrary(string name, string version);
}

/// <summary>
/// Local/offline implementation of <see cref="IToolchainDownloader"/>.
/// </summary>
public sealed class LocalToolchainDownloader : IToolchainDownloader
{
    /// <inheritdoc />
    public bool CheckForUpdates(string currentVersion, out string? latestVersion)
    {
        latestVersion = null;
        return false;
    }

    /// <inheritdoc />
    public string? DownloadToolchain(string version) => null;

    /// <inheritdoc />
    public string? DownloadLibrary(string name, string version) => null;
}

#region Repository Index Models

/// <summary>Root index document listing channels, packages, and bundles available in a toolchain repository.</summary>
public sealed record ToolchainRepositoryIndex(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("channels")] Dictionary<string, Dictionary<string, string>>? Channels,
    [property: JsonPropertyName("packages")] List<ToolchainIndexPackage>? Packages,
    [property: JsonPropertyName("bundles")] Dictionary<string, List<string>>? Bundles);

/// <summary>Package entry describing version, layout compatibility, dependencies, and downloadable artifacts.</summary>
public sealed record ToolchainIndexPackage(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("layoutVersion")] string LayoutVersion,
    [property: JsonPropertyName("dependsOn")] List<string>? DependsOn,
    [property: JsonPropertyName("artifacts")] Dictionary<string, ToolchainIndexArtifact>? Artifacts);

/// <summary>Downloadable artifact location, optional SHA-256 digest, and layout kind.</summary>
public sealed record ToolchainIndexArtifact(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("layout")] string Layout);

#endregion
