using System;
using System.Buffers.Binary;
using System.IO;
using EishoCodec;
using EishoCodec.Container;

namespace EishoDump;

/// <summary>CLI entry point for <c>eisho-dump</c> (inspects and verifies Eisho images and native embedded sections).</summary>
internal static class Program
{
    /// <summary>Parses CLI arguments and prints or writes formatted metadata/IL output.</summary>
    public static int Main(string[] args)
    {
        var options = new EishoDumpOptions();
        string? inputPath = null;
        string? outputPath = null;
        bool verbose = false;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "-h" or "--help":
                    PrintUsage();
                    return 0;
                case "--header":
                    options.ShowHeader = true;
                    break;
                case "--sections":
                    options.ShowSections = true;
                    break;
                case "--strings":
                    options.ShowStrings = true;
                    break;
                case "--user-strings":
                    options.ShowUserStrings = true;
                    break;
                case "--blobs":
                    options.ShowBlobs = true;
                    break;
                case "--il":
                    options.ShowIl = true;
                    break;
                case "--raw-tokens":
                    options.RawTokens = true;
                    break;
                case "--verbosity" or "--table" or "--output" or "--format":
                    Console.Error.WriteLine($"Option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 2;
                case string vEq when vEq.StartsWith("--verbosity=", StringComparison.OrdinalIgnoreCase):
                    string vVal = vEq["--verbosity=".Length..];
                    if (vVal.Equals("verbose", StringComparison.OrdinalIgnoreCase)) verbose = true;
                    else if (vVal.Equals("none", StringComparison.OrdinalIgnoreCase) || vVal.Equals("quiet", StringComparison.OrdinalIgnoreCase)) verbose = false;
                    else { Console.Error.WriteLine($"Invalid value '{vVal}' for --verbosity (expected 'none' or 'verbose')."); return 2; }
                    break;
                case "--verbose":
                    verbose = true;
                    break;
                case "--quiet" or "-q":
                    verbose = false;
                    break;
                case "--verify":
                    options.Verify = true;
                    break;
                case string tEq when tEq.StartsWith("--table=", StringComparison.Ordinal):
                    options.TableFilter = tEq["--table=".Length..];
                    if (string.IsNullOrEmpty(options.TableFilter)) { Console.Error.WriteLine("Missing value for --table=."); return 2; }
                    break;
                case "-o":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for -o."); return 2; }
                    outputPath = args[++i];
                    break;
                case string oEq when oEq.StartsWith("--output=", StringComparison.Ordinal):
                    outputPath = oEq["--output=".Length..];
                    if (string.IsNullOrEmpty(outputPath)) { Console.Error.WriteLine("Missing value for --output=."); return 2; }
                    break;
                case string fEq when fEq.StartsWith("--format=", StringComparison.OrdinalIgnoreCase):
                    string fmt = fEq["--format=".Length..];
                    if (fmt.Equals("json", StringComparison.OrdinalIgnoreCase)) options.Json = true;
                    else if (fmt.Equals("text", StringComparison.OrdinalIgnoreCase)) options.Json = false;
                    else { Console.Error.WriteLine($"Unsupported format '{fmt}' (expected 'text' or 'json')."); return 2; }
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"Unknown option: {arg}");
                        return 2;
                    }
                    if (inputPath is null)
                        inputPath = arg;
                    else
                    {
                        Console.Error.WriteLine($"Unexpected extra argument: {arg} (use -o <path> or --output=<path> to specify an output file).");
                        return 2;
                    }
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            PrintUsage();
            return 2;
        }

        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"File not found: {inputPath}");
            return 1;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(inputPath);
            string fileName = Path.GetFileName(inputPath);
            string rendered;
            int exitCode = 0;
            if (bytes.Length >= 4)
            {
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(0, 4));
                if (magic == EishoFormat.MetaMagic)
                {
                    var reader = new EishoReader(bytes);
                    rendered = EishoTextFormatter.FormatMetadata(reader, options, fileName, out bool hasErrors);
                    exitCode = options.Verify && hasErrors ? 1 : 0;
                    if (verbose)
                        Console.Error.WriteLine($"info: dumped module '{fileName}' ({bytes.Length} bytes, exit={exitCode})");
                    WriteOutput(outputPath, rendered);
                    return exitCode;
                }
                if (magic == EishoFormat.ExtFileMagic || magic == EishoFormat.DebugMagic)
                {
                    var container = new ContainerReader(bytes);
                    rendered = EishoTextFormatter.FormatContainer(container, options, fileName, out bool hasErrors);
                    if (verbose)
                        Console.Error.WriteLine($"info: dumped container '{fileName}' ({bytes.Length} bytes, errors={hasErrors})");
                    WriteOutput(outputPath, rendered);
                    return options.Verify && hasErrors ? 1 : 0;
                }
            }

            if (string.Equals(Path.GetExtension(inputPath), EishoFormat.IlExtension, StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine($"'{fileName}' is human-readable Eisho IL text (.eil). Open it directly or inspect the corresponding .eim module.");
                return 1;
            }

            if (NativeBinarySectionReader.DetectFormat(bytes) != NativeBinaryKind.Unknown)
            {
                rendered = EishoTextFormatter.FormatNativeBinary(bytes, options, fileName);
                WriteOutput(outputPath, rendered);
                return 0;
            }

            Console.Error.WriteLine($"Unrecognized Eisho or native binary format: {inputPath}");
            return 1;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return 1;
        }
    }

    private static void WriteOutput(string? outputPath, string content)
    {
        if (string.IsNullOrEmpty(outputPath) || outputPath == "-")
        {
            Console.Write(content);
            return;
        }
        string full = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, content);
    }

    private static void PrintUsage()
    {
        Console.WriteLine(
            "Usage: eisho-dump <file> [options]\n" +
            "Inspects .eim (metadata + IL), .eiext, .eipdb, and ELF64/PE32+/Mach-O 64 .eisho.* sections.\n" +
            "Note: .eil files are human-readable text IL.\n\n" +
            "Options:\n" +
            "  -o <path|->, --output=<path|-> Output file path (default: stdout)\n" +
            "  --header              Show file header summary\n" +
            "  --sections            Show section directory\n" +
            "  --table=<name|0xID>   Show only the specified table\n" +
            "  --strings             Dump #Strings heap\n" +
            "  --user-strings        Dump #UserStrings heap\n" +
            "  --blobs               Dump #Blobs heap with signature previews\n" +
            "  --il                  Disassemble #IL function bodies\n" +
            "  --raw-tokens          Print Table#N instead of resolved names in --il\n" +
            "  --verify              Validate sentinels, sort order, topology, and ContentHash\n" +
            "  --format=<text|json>  Output format (default: text)\n" +
            "  --verbosity=<none|verbose> Control informational output on stderr (default: none)\n" +
            "  --verbose / --quiet, -q  Shorthand for --verbosity=verbose / none");
    }
}

