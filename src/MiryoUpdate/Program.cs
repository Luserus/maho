using System;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Miryo.Update;

internal static class Program
{
    private const string AnsiReset = "\u001b[0m";
    private const string AnsiRed = "\u001b[31;1m";

    /// <summary> Determines whether ANSI color formatting should be used for error output. </summary>
    private static bool ShouldUseColors(string? colorMode) => colorMode switch
    {
        "never" or "false" or "off" => false,
        "always" or "true" or "on" => true,
        "auto" => (!Console.IsOutputRedirected || !Console.IsErrorRedirected) &&
                  Environment.GetEnvironmentVariable("NO_COLOR") == null,
        _ => Environment.GetEnvironmentVariable("NO_COLOR") == null
    };

    /// <summary> Formats an error label with ANSI red styling when color output is enabled. </summary>
    private static string FormatError(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;

    /// <summary>
    /// Entry point for the Miryo updater helper; waits for the parent <c>miryo</c> process to exit via pipe,
    /// replaces the target binary with the staged binary, updates the bin manifest, and removes the staged file.
    /// </summary>
    private static int Main(string[] args)
    {
        string? pipeHandle = null;
        string? targetPath = null;
        string? sourcePath = null;
        string? newVersion = null;
        string? colorMode = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe-handle" or "--target" or "--source" or "--version":
                    Console.Error.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: option '{args[i]}' requires '=' syntax (use {args[i]}=<value>).");
                    return 1;
                case string ph when ph.StartsWith("--pipe-handle=", StringComparison.OrdinalIgnoreCase):
                    pipeHandle = ph[(ph.IndexOf('=') + 1)..];
                    break;
                case string tgt when tgt.StartsWith("--target=", StringComparison.OrdinalIgnoreCase):
                    targetPath = tgt[(tgt.IndexOf('=') + 1)..];
                    break;
                case string src when src.StartsWith("--source=", StringComparison.OrdinalIgnoreCase):
                    sourcePath = src[(src.IndexOf('=') + 1)..];
                    break;
                case string ver when ver.StartsWith("--version=", StringComparison.OrdinalIgnoreCase):
                    newVersion = ver[(ver.IndexOf('=') + 1)..];
                    break;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                default:
                    Console.Error.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: unknown option '{args[i]}' for miryo-update.");
                    return 1;
            }
        }

        bool useColors = ShouldUseColors(colorMode);

        if (string.IsNullOrWhiteSpace(pipeHandle) || string.IsNullOrWhiteSpace(targetPath) || string.IsNullOrWhiteSpace(sourcePath))
        {
            Console.Error.WriteLine($"{FormatError("error", useColors)}: missing required arguments (--pipe-handle, --target, --source).");
            return 1;
        }

        try
        {
            // Connect to anonymous pipe passed from miryo
            using (var pipe = new AnonymousPipeClientStream(PipeDirection.In, pipeHandle))
            {
                // This read blocks until miryo exits and closes the write end of the pipe
                int _ = pipe.ReadByte();
            }

            // miryo has now exited. Safely overwrite target binary on disk.
            if (!File.Exists(sourcePath))
            {
                Console.Error.WriteLine($"{FormatError("error", useColors)}: source binary not found at '{sourcePath}'.");
                return 1;
            }

            bool updated = false;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    File.Copy(sourcePath, targetPath, overwrite: true);
                    updated = true;
                    break;
                }
                catch (IOException)
                {
                    Thread.Sleep(100);
                }
                catch (UnauthorizedAccessException)
                {
                    Thread.Sleep(100);
                }
            }

            if (!updated)
            {
                Console.Error.WriteLine($"{FormatError("error", useColors)}: failed to replace '{targetPath}'.");
                return 1;
            }

            // Update bin manifest if present
            try
            {
                string binDir = Path.GetDirectoryName(Path.GetFullPath(targetPath))!;
                string binManifestPath = Path.Combine(binDir, "manifest.json");
                var manifest = BinManifest.Load(binManifestPath);
                if (!string.IsNullOrWhiteSpace(newVersion))
                {
                    manifest = manifest with { Version = newVersion };
                }
                manifest.Save(binManifestPath);
            }
            catch
            {
            }

            // Clean up temporary staged source
            try
            {
                if (File.Exists(sourcePath))
                    File.Delete(sourcePath);
            }
            catch
            {
            }

            Console.Out.WriteLine("miryo updated successfully.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{FormatError("error", useColors)}: {ex.Message}");
            return 1;
        }
    }
}

/// <summary>
/// Binary manifest (~/.maho/bin/manifest.json) describing miryo and updater utilities.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(BinManifest))]
internal partial class MiryoUpdateJsonContext : JsonSerializerContext
{
}

/// <summary>Binary manifest recording installed <c>miryo</c> and <c>miryo-update</c> versions and release channel.</summary>
public sealed record BinManifest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("miryo")] string Miryo,
    [property: JsonPropertyName("miryoUpdate")] string MiryoUpdate,
    [property: JsonPropertyName("channel")] string Channel)
{
    /// <summary>
    /// Loads a <see cref="BinManifest"/> from <paramref name="path"/>, returning defaults if missing or invalid.
    /// </summary>
    /// <param name="path">Path to the binary manifest JSON file.</param>
    /// <returns>The deserialized manifest or a default instance.</returns>
    public static BinManifest Load(string path)
    {
        if (!File.Exists(path))
            return new BinManifest("1.0.0", "miryo", "miryo-update", "stable");
        string json = File.ReadAllText(path);
        return JsonSerializer.Deserialize(json, MiryoUpdateJsonContext.Default.BinManifest)
            ?? new BinManifest("1.0.0", "miryo", "miryo-update", "stable");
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
        File.WriteAllText(path, JsonSerializer.Serialize(this, MiryoUpdateJsonContext.Default.BinManifest));
    }
}
