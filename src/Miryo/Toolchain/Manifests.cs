using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Miryo.Toolchain;

/// <summary>
/// Server/root manifest (server/manifest.json) describing active versions and installed toolchains.
/// Managed by Miryo as the standard toolchain manager.
/// </summary>
public sealed record ToolchainRootManifest(
    [property: JsonPropertyName("activeCompilerVersion")] string ActiveCompilerVersion,
    [property: JsonPropertyName("installedTools")] IReadOnlyList<string> InstalledTools,
    [property: JsonPropertyName("installedCompilers")] IReadOnlyList<string> InstalledCompilers)
{
    [JsonIgnore]
    public IReadOnlyList<string> InstalledSdkCompilers => InstalledCompilers;

    /// <summary>
    /// Loads a <see cref="ToolchainRootManifest"/> from <paramref name="path"/>, returning defaults if missing or invalid.
    /// </summary>
    /// <param name="path">Path to the root manifest JSON file.</param>
    /// <returns>The deserialized manifest or a default instance.</returns>
    public static ToolchainRootManifest Load(string path)
    {
        if (!File.Exists(path))
            return new ToolchainRootManifest("0.3", [], []);
        try
        {
            string json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize(json, MiryoManifestJsonContext.Default.ToolchainRootManifest);
            if (parsed is null)
                return new ToolchainRootManifest("0.3", [], []);
            return new ToolchainRootManifest(
                string.IsNullOrWhiteSpace(parsed.ActiveCompilerVersion) ? "0.3" : parsed.ActiveCompilerVersion,
                parsed.InstalledTools ?? [],
                parsed.InstalledCompilers ?? []);
        }
        catch (JsonException)
        {
            return new ToolchainRootManifest("0.3", [], []);
        }
    }

    /// <summary>
    /// Saves this root manifest as indented JSON to <paramref name="path"/>, creating parent directories if needed.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, MiryoManifestJsonContext.Default.ToolchainRootManifest));
    }
}

/// <summary>
/// Binary manifest (miryo/manifest.json) describing miryo and updater utilities.
/// </summary>
public sealed record BinManifest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("miryo")] string Miryo,
    [property: JsonPropertyName("miryoUpdate")] string MiryoUpdate,
    [property: JsonPropertyName("channel")] string Channel)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// Loads a <see cref="BinManifest"/> from <paramref name="path"/>, returning defaults if missing or invalid.
    /// </summary>
    /// <param name="path">Path to the binary manifest JSON file.</param>
    /// <returns>The deserialized manifest or a default instance.</returns>
    public static BinManifest Load(string path)
    {
        if (!File.Exists(path))
            return new BinManifest("0.3.0", "miryo", "miryo-update", "stable");
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize(json, MiryoManifestJsonContext.Default.BinManifest)
            ?? new BinManifest("0.3.0", "miryo", "miryo-update", "stable");
    }

    /// <summary>
    /// Saves this binary manifest as indented JSON to <paramref name="path"/>, creating parent directories if needed.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, MiryoManifestJsonContext.Default.BinManifest));
    }
}

/// <summary>
/// Tool manifest (tools/{version}/manifest.json) declaring tool metadata.
/// </summary>
public sealed record ToolManifest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("targetCompilerVersion")] string TargetCompilerVersion,
    [property: JsonPropertyName("tools")] IReadOnlyDictionary<string, string> Tools)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// Loads a <see cref="ToolManifest"/> from <paramref name="path"/>, returning defaults if missing or invalid.
    /// </summary>
    /// <param name="path">Path to the tool manifest JSON file.</param>
    /// <returns>The deserialized manifest or a default instance.</returns>
    public static ToolManifest Load(string path)
    {
        if (!File.Exists(path))
        {
            return new ToolManifest("0.3.0", "0.3", new Dictionary<string, string>
            {
                ["mahoc"] = "mahoc",
                ["maho-server"] = "maho-server"
            });
        }
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize(json, MiryoManifestJsonContext.Default.ToolManifest)
            ?? new ToolManifest("0.3.0", "0.3", new Dictionary<string, string>());
    }

    /// <summary>
    /// Saves this tool manifest as indented JSON to <paramref name="path"/>, creating parent directories if needed.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, MiryoManifestJsonContext.Default.ToolManifest));
    }
}

/// <summary>
/// Compiler manifest (compiler/{version}/manifest.json).
/// </summary>
public sealed record CompilerManifest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("assembly")] string Assembly)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// Loads a <see cref="CompilerManifest"/> from <paramref name="path"/>, returning defaults if missing or invalid.
    /// </summary>
    /// <param name="path">Path to the compiler manifest JSON file.</param>
    /// <returns>The deserialized manifest or a default instance.</returns>
    public static CompilerManifest Load(string path)
    {
        if (!File.Exists(path))
            return new CompilerManifest("0.3.0", "Maho.dll");
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize(json, MiryoManifestJsonContext.Default.CompilerManifest)
            ?? new CompilerManifest("0.3.0", "Maho.dll");
    }

    /// <summary>
    /// Saves this compiler manifest as indented JSON to <paramref name="path"/>, creating parent directories if needed.
    /// </summary>
    /// <param name="path">Destination file path.</param>
    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, MiryoManifestJsonContext.Default.CompilerManifest));
    }
}

/// <summary>
/// Eisho runtime root manifest (&lt;eisho_home&gt;/manifest.json) describing active and installed Eisho versions.
/// </summary>
public sealed record EishoRootManifest(
    [property: JsonPropertyName("activeVersion")] string ActiveVersion,
    [property: JsonPropertyName("installedVersions")] IReadOnlyList<string> InstalledVersions)
{
    public static EishoRootManifest Load(string path)
    {
        if (!File.Exists(path))
            return new EishoRootManifest(MahoPaths.DefaultEishoVersion, []);
        try
        {
            string json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize(json, MiryoManifestJsonContext.Default.EishoRootManifest);
            if (parsed is null)
                return new EishoRootManifest(MahoPaths.DefaultEishoVersion, []);
            return new EishoRootManifest(
                string.IsNullOrWhiteSpace(parsed.ActiveVersion) ? MahoPaths.DefaultEishoVersion : parsed.ActiveVersion,
                parsed.InstalledVersions ?? []);
        }
        catch (JsonException)
        {
            return new EishoRootManifest(MahoPaths.DefaultEishoVersion, []);
        }
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, MiryoManifestJsonContext.Default.EishoRootManifest));
    }
}
