using System;
using System.Buffers.Binary;
using System.IO;
using EishoCodec;
using EishoCodec.Container;

namespace EishoDump;

internal static class Program
{
    public static int Main(string[] args)
    {
        var options = new EishoDumpOptions();
        string? inputPath = null;
        string? outputPath = null;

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
                case "--verify":
                    options.Verify = true;
                    break;
                case "--table":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for --table."); return 2; }
                    options.TableFilter = args[++i];
                    break;
                case "-o" or "--output":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for -o/--output."); return 2; }
                    outputPath = args[++i];
                    break;
                case "--format":
                    if (i + 1 >= args.Length) { Console.Error.WriteLine("Missing value for --format."); return 2; }
                    string fmt = args[++i];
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
                        Console.Error.WriteLine($"Unexpected extra argument: {arg} (use -o/--output <path> to specify an output file).");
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
                    rendered = EishoTextFormatter.FormatMetadata(reader, options, fileName);
                    exitCode = options.Verify && reader.Validate().Count > 0 ? 1 : 0;
                    WriteOutput(outputPath, rendered);
                    return exitCode;
                }
                if (magic == EishoFormat.IlMagic || magic == EishoFormat.BundleMagic ||
                    magic == EishoFormat.ExtFileMagic || magic == EishoFormat.DebugMagic)
                {
                    var container = new ContainerReader(bytes);
                    rendered = EishoTextFormatter.FormatContainer(container, options, fileName, out bool hasErrors);
                    WriteOutput(outputPath, rendered);
                    return options.Verify && hasErrors ? 1 : 0;
                }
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
            "Inspects .eim, .eil, .eib, .eiext, .eipdb, and ELF64/PE32+/Mach-O 64 .eisho.* sections.\n\n" +
            "Options:\n" +
            "  -o, --output <path|-> Output file path (default: stdout)\n" +
            "  --header              Show file header summary\n" +
            "  --sections            Show section directory\n" +
            "  --table <name|0xID>   Show only the specified table\n" +
            "  --strings             Dump #Strings heap\n" +
            "  --user-strings        Dump #UserStrings heap\n" +
            "  --blobs               Dump #Blobs heap with signature previews\n" +
            "  --il                  Disassemble #IL function bodies\n" +
            "  --raw-tokens          Print Table#N instead of resolved names in --il\n" +
            "  --verify              Validate sentinels, sort order, topology, and ContentHash\n" +
            "  --format <text|json>  Output format (default: text)");
    }
}

