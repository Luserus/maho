using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Maho.Server.Manager;

internal static class Program
{
    private const string AnsiReset = "\u001b[0m";
    private const string AnsiRed = "\u001b[31;1m";

    private static bool ShouldUseColors(string? colorMode) => colorMode switch
    {
        "never" or "false" or "off" => false,
        "always" or "true" or "on" => true,
        "auto" => (!Console.IsOutputRedirected || !Console.IsErrorRedirected) &&
                  Environment.GetEnvironmentVariable("NO_COLOR") == null,
        _ => Environment.GetEnvironmentVariable("NO_COLOR") == null
    };

    private static string FormatError(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;

    /// <summary>
    /// Entry point for <c>server-manager</c>, owning compiler daemon shutdown, LSP stdio hosting,
    /// and one-shot tooling queries so <c>miryo</c> does not need to link <c>MahoServer</c>.
    /// </summary>
    public static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch { }

        string? colorMode = null;
        string? command = null;
        string? targetVersion = null;
        string? mahoHome = null;
        string? contextCmd = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                case "--version" or "--maho-home" or "--context-cmd":
                    Console.Error.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: option '{arg}' requires '=' syntax (use {arg}=<value>).");
                    return 1;
                case string v when v.StartsWith("--version=", StringComparison.OrdinalIgnoreCase):
                    targetVersion = v[(v.IndexOf('=') + 1)..];
                    break;
                case string h when h.StartsWith("--maho-home=", StringComparison.OrdinalIgnoreCase):
                    mahoHome = h[(h.IndexOf('=') + 1)..];
                    break;
                case string cc when cc.StartsWith("--context-cmd=", StringComparison.OrdinalIgnoreCase):
                    contextCmd = cc[(cc.IndexOf('=') + 1)..];
                    break;
                case "-h" or "--help" or "help":
                    PrintUsage(Console.Out);
                    return 0;
                default:
                    if (arg.StartsWith('-'))
                    {
                        Console.Error.WriteLine($"{FormatError("error", ShouldUseColors(colorMode))}: unknown option '{arg}' for server-manager.");
                        return 1;
                    }
                    if (command is null)
                        command = arg.ToLowerInvariant();
                    else
                        targetVersion ??= arg;
                    break;
            }
        }

        bool useColors = ShouldUseColors(colorMode);

        if (string.IsNullOrWhiteSpace(command))
        {
            PrintUsage(Console.Out);
            return 0;
        }

        return command switch
        {
            "shutdown" => RunShutdown(targetVersion, useColors),
            "restart" => RunRestart(targetVersion, mahoHome, useColors),
            "lsp" => RunLsp(targetVersion ?? "0.3", mahoHome, contextCmd),
            "query" => RunQuery(targetVersion ?? "0.3", mahoHome, useColors),
            _ => UnknownCommand(command, useColors)
        };
    }

    private static int RunShutdown(string? targetVersion, bool useColors)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(targetVersion))
            {
                bool success = CompilerServerClient.ShutdownServer(targetVersion);
                Console.WriteLine(success
                    ? $"stopped compiler server daemon for version {targetVersion}."
                    : $"no running compiler server daemon found for version {targetVersion}.");
                return 0;
            }

            int stopped = CompilerServerClient.ShutdownAllServers();
            Console.WriteLine($"stopped {stopped} compiler server{(stopped == 1 ? "" : "s")}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{FormatError("error", useColors)}: failed to shutdown compiler servers: {ex.Message}");
            return 1;
        }
    }

    private static int RunRestart(string? targetVersion, string? mahoHome, bool useColors)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(targetVersion))
            {
                bool ok = CompilerServerClient.RestartServer(targetVersion, mahoHome);
                if (!ok)
                {
                    Console.Error.WriteLine($"{FormatError("error", useColors)}: failed to restart compiler server daemon for version {targetVersion}.");
                    return 1;
                }
                Console.WriteLine($"restarted compiler server daemon for version {targetVersion}.");
                return 0;
            }

            int restarted = CompilerServerClient.RestartAllServers("0.3", mahoHome);
            Console.WriteLine($"restarted {restarted} compiler server{(restarted == 1 ? "" : "s")}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{FormatError("error", useColors)}: failed to restart compiler servers: {ex.Message}");
            return 1;
        }
    }

    private static int RunLsp(string version, string? mahoHome, string? contextCmd)
    {
        Func<string, CompilerProjectContext?> resolver = string.IsNullOrWhiteSpace(contextCmd)
            ? _ => null
            : filePath => InvokeContextResolver(contextCmd, filePath, version);

        var host = new LspStdioHost(
            version,
            mahoHome,
            resolver,
            Console.OpenStandardInput(),
            Console.OpenStandardOutput());

        return host.RunAsync().GetAwaiter().GetResult();
    }

    private static int RunQuery(string version, string? mahoHome, bool useColors)
    {
        try
        {
            string? line = Console.In.ReadLine();
            if (string.IsNullOrWhiteSpace(line))
            {
                Console.Error.WriteLine($"{FormatError("error", useColors)}: expected a JSON CompilerToolingRequest on stdin.");
                return 1;
            }

            var req = JsonSerializer.Deserialize(line, MahoServerJsonContext.Default.CompilerToolingRequest);
            if (req is null)
            {
                Console.Error.WriteLine($"{FormatError("error", useColors)}: invalid CompilerToolingRequest payload.");
                return 1;
            }

            var response = CompilerServerClient.QueryTooling(version, req, mahoHome);
            Console.Out.WriteLine(JsonSerializer.Serialize(response, MahoServerJsonContext.Default.CompilerToolingResponse));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{FormatError("error", useColors)}: tooling query failed: {ex.Message}");
            return 1;
        }
    }

    private static CompilerProjectContext? InvokeContextResolver(string contextCmd, string filePath, string defaultVersion)
    {
        try
        {
            var psi = new ProcessStartInfo(contextCmd)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("resolve-context");
            psi.ArgumentList.Add(filePath);
            psi.ArgumentList.Add($"--version={defaultVersion}");

            using var proc = Process.Start(psi);
            if (proc is null)
                return null;

            string json = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize(json.Trim(), MahoServerJsonContext.Default.CompilerProjectContext);
        }
        catch
        {
            return null;
        }
    }

    private static int UnknownCommand(string command, bool useColors)
    {
        Console.Error.WriteLine($"{FormatError("error", useColors)}: unknown command '{command}'. Usage: server-manager <shutdown|restart|lsp|query> [options]");
        return 1;
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: server-manager <command> [options]");
        writer.WriteLine();
        writer.WriteLine("Commands:");
        writer.WriteLine("  shutdown [version]                                          Stop one or all running compiler server daemons.");
        writer.WriteLine("  restart [version] [--maho-home=<dir>]                       Stop and respawn one or all compiler server daemons from disk.");
        writer.WriteLine("  lsp --version=<ver> [--maho-home=<dir>] [--context-cmd=<c>] Run an LSP 3.17 stdio session routed to maho-server.");
        writer.WriteLine("  query --version=<ver> [--maho-home=<dir>]                   Execute one JSON tooling query from stdin.");
    }
}
