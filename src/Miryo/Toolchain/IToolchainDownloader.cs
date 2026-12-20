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
    IReadOnlyList<string>? AdditionalSources = null,
    bool FlatSdkLayout = false,
    bool FlatMiryoLayout = false,
    string? Channel = null,
    int MaxRetries = MiryoBootstrap.DefaultMaxRetries)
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
    string? Source = null,
    bool IsPrerelease = false);

/// <summary>
/// Abstraction for inspecting, downloading, building from source manifests, and installing toolchains.
/// Supports both prebuilt package repositories (<c>index.json</c> / unpacked <c>bin/</c> layouts)
/// and runtime-agnostic source build-manifest repositories (<c>toolchain.build.json</c>) across one or multiple sources.
/// </summary>
public interface IToolchainRepository
{
    /// <summary>
    /// Lists packages, components, and bundles available in a single repository source.
    /// </summary>
    /// <param name="sourceUrlOrPath">The repository URL or local filesystem path.</param>
    /// <param name="requestedVersion">Optional version or tag filter used when querying releases.</param>
    /// <returns>The list of available package summaries discovered in the source.</returns>
    IReadOnlyList<RepositoryPackageSummary> ListAvailable(string sourceUrlOrPath, string? requestedVersion = null);

    /// <summary>
    /// Lists packages, components, and bundles available across multiple repository sources.
    /// </summary>
    /// <param name="sources">Ordered list of repository URLs or local filesystem paths.</param>
    /// <param name="requestedVersion">Optional version or tag filter used when querying releases.</param>
    /// <returns>The aggregated list of available package summaries.</returns>
    IReadOnlyList<RepositoryPackageSummary> ListAvailable(IReadOnlyList<string> sources, string? requestedVersion = null);

    /// <summary>
    /// Installs or updates the requested toolchain component or bundle according to <paramref name="request"/>.
    /// </summary>
    /// <param name="request">Installation options, source locations, and destination root.</param>
    /// <param name="progressOutput">Optional writer receiving progress messages during download and build steps.</param>
    /// <returns>The result describing success, resolved versions, installed components, and any staged self-update path.</returns>
    ToolchainInstallResult Install(ToolchainInstallRequest request, TextWriter? progressOutput = null);
}

/// <summary>
/// Legacy downloader abstraction kept for compatibility; delegates to repository primitives when needed.
/// </summary>
public interface IToolchainDownloader
{
    /// <summary>
    /// Checks whether a newer toolchain version is available relative to <paramref name="currentVersion"/>.
    /// </summary>
    /// <param name="currentVersion">The currently installed toolchain version.</param>
    /// <param name="latestVersion">When this method returns <c>true</c>, contains the latest available version.</param>
    /// <returns><c>true</c> if a newer version is available; otherwise, <c>false</c>.</returns>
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

#region Repository Index & Source Build Manifest Models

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

/// <summary>Source build manifest defining components, steps, and bundles for building a toolchain from source.</summary>
public sealed record ToolchainBuildManifest(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("layoutVersion")] string LayoutVersion,
    [property: JsonPropertyName("miryoVersion")] string? MiryoVersion,
    [property: JsonPropertyName("source")] ToolchainManifestSource? Source,
    [property: JsonPropertyName("components")] Dictionary<string, ToolchainBuildComponent> Components,
    [property: JsonPropertyName("bundles")] Dictionary<string, ToolchainBuildBundle>? Bundles);

/// <summary>Source origin metadata (type, URL, digest, git ref) for a toolchain build manifest or component.</summary>
public sealed record ToolchainManifestSource(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("sha256")] string? Sha256,
    [property: JsonPropertyName("ref")] string? Ref);

/// <summary>Component build recipe including dependencies, prerequisite checks, steps, install path, and shims.</summary>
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

/// <summary>Prerequisite tool/version check executed before building a component.</summary>
public sealed record ToolchainBuildCheck(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("args")] List<string>? Args,
    [property: JsonPropertyName("minVersion")] string? MinVersion);

/// <summary>Single command execution step inside a toolchain component build recipe.</summary>
public sealed record ToolchainBuildStep(
    [property: JsonPropertyName("command")] string Command,
    [property: JsonPropertyName("args")] List<string>? Args,
    [property: JsonPropertyName("workingDir")] string? WorkingDir,
    [property: JsonPropertyName("env")] Dictionary<string, string>? Env);

/// <summary>Manifest JSON file emitted after installing a built component or bundle.</summary>
public sealed record ToolchainBuildOutputManifest(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("content")] JsonElement Content);

/// <summary>Named bundle grouping multiple toolchain components under one install path.</summary>
public sealed record ToolchainBuildBundle(
    [property: JsonPropertyName("components")] List<string> Components,
    [property: JsonPropertyName("installPath")] string? InstallPath,
    [property: JsonPropertyName("manifest")] ToolchainBuildOutputManifest? Manifest);

#endregion
