using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Maho.Server;

/// <summary>
/// Version-coupled compiler server daemon. Directly links Maho.dll in-process
/// at startup, avoiding secondary IPC hops or child adapter processes.
/// </summary>
public static class MahoServerDaemon
{
    private sealed record CachedCompilationEntry(Compilation Compilation, long WatchGeneration);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedCompilationEntry> CompilationCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ServerWatchManager WatchManager = new();
    private const string AnsiReset = "\u001b[0m";
    private const string AnsiRed = "\u001b[31;1m";

    /// <summary>Determines whether ANSI colors should be enabled for server error output based on mode and <c>NO_COLOR</c>.</summary>
    private static bool ShouldUseColors(string? colorMode) => colorMode switch
    {
        "never" or "false" or "off" => false,
        "always" or "true" or "on" => true,
        "auto" => (!Console.IsOutputRedirected || !Console.IsErrorRedirected) &&
                  Environment.GetEnvironmentVariable("NO_COLOR") == null,
        _ => Environment.GetEnvironmentVariable("NO_COLOR") == null
    };

    /// <summary>Wraps <paramref name="text"/> in ANSI bold red when <paramref name="useColors"/> is enabled.</summary>
    private static string FormatError(string text, bool useColors) => useColors ? $"{AnsiRed}{text}{AnsiReset}" : text;

    /// <summary>
    /// Entry point for the <c>maho-server</c> daemon; registers the named-pipe endpoint, services compilation,
    /// watch, and tooling connections, and exits on shutdown or idle timeout.
    /// </summary>
    /// <param name="args">Command-line arguments configuring pipe name, version, idle timeout, and color mode.</param>
    /// <returns>Process exit code (<c>0</c> on clean exit, <c>1</c> on argument or fatal runtime error).</returns>
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                System.Runtime.InteropServices.PosixSignalRegistration.Create(
                    System.Runtime.InteropServices.PosixSignal.SIGHUP, ctx => ctx.Cancel = true);
            }
            catch { }
        }

        if (!TryParseArguments(args, out string pipeName, out string version, out TimeSpan? idleTimeout, out bool oneShot, out bool useColors))
            return 1;

        var identity = CompilerIdentity.ForVersion(version);
        string normVersion = identity.Version;

        using var shutdown = new CancellationTokenSource();
        var connections = new List<Task>();
        DateTimeOffset lastActivityUtc = DateTimeOffset.UtcNow;
        bool servedRequest = false;
        bool hadConnections = false;

        CompilerServerRegistry.Register(new CompilerServerRegistration(pipeName, identity.Version, identity.Fingerprint));

        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                connections.RemoveAll(c => c.IsCompleted);
                if (hadConnections && connections.Count == 0)
                    lastActivityUtc = DateTimeOffset.UtcNow;
                hadConnections = connections.Count > 0;

                // Check idle timeout (suppressed while any watch subscriber or request connection is active)
                if (idleTimeout is { } timeout && servedRequest && connections.Count == 0 && WatchManager.ActiveSubscriberCount == 0)
                {
                    if (DateTimeOffset.UtcNow - lastActivityUtc >= timeout)
                        return 0;
                }

                CancellationTokenSource acceptCts;
                if (idleTimeout is { } t && connections.Count == 0 && WatchManager.ActiveSubscriberCount == 0)
                {
                    TimeSpan remaining = servedRequest
                        ? (lastActivityUtc + t) - DateTimeOffset.UtcNow
                        : t;
                    acceptCts = new CancellationTokenSource(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                }
                else
                    acceptCts = new CancellationTokenSource();

                var pipe = new NamedPipeServerStream(
                    pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(acceptCts.Token, shutdown.Token);
                    pipe.WaitForConnectionAsync(linked.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
                {
                    pipe.Dispose();
                    return 0;
                }
                catch (OperationCanceledException)
                {
                    pipe.Dispose();

                    if (servedRequest && connections.Count == 0)
                        return 0;

                    continue;
                }
                finally
                {
                    acceptCts.Dispose();
                }

                Task connection = Task.Run(() =>
                {
                    HandleConnection(pipe, identity, shutdown, useColors);
                });

                connections.Add(connection);
                lastActivityUtc = DateTimeOffset.UtcNow;
                servedRequest = true;

                if (oneShot)
                {
                    connection.GetAwaiter().GetResult();
                    return 0;
                }
            }

            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{FormatError("error", useColors)}: {ex.Message}");
            return 1;
        }
        finally
        {
            CompilerServerRegistry.Unregister(pipeName);
        }
    }

    /// <summary>
    /// Handles a single named-pipe client connection, dispatching control, watch subscription, tooling query,
    /// or project compilation requests.
    /// </summary>
    private static void HandleConnection(NamedPipeServerStream pipe, CompilerIdentity identity, CancellationTokenSource shutdown, bool useColors)
    {
        using (pipe)
        using (var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true))
        using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true })
        {
            try
            {
                string? line = reader.ReadLine();

                if (string.IsNullOrWhiteSpace(line))
                    return;

                using JsonDocument doc = JsonDocument.Parse(line);

                if (doc.RootElement.TryGetProperty("method", out var methodProp))
                {
                    string? method = methodProp.GetString();
                    if (string.Equals(method, "shutdown", StringComparison.OrdinalIgnoreCase))
                    {
                        var controlResponse = new CompilerServerControlResponse(true, "Shutdown requested.");
                        writer.WriteLine(JsonSerializer.Serialize(controlResponse, JsonOptions));
                        shutdown.Cancel();
                        return;
                    }

                    if (string.Equals(method, "watch/subscribe", StringComparison.Ordinal))
                    {
                        WatchManager.HandleSubscriptionAsync(reader, writer, line, JsonOptions, shutdown.Token).GetAwaiter().GetResult();
                        return;
                    }

                    if (method != null && (method.StartsWith("textDocument/", StringComparison.Ordinal) ||
                                           string.Equals(method, "tooling/analyze", StringComparison.Ordinal)))
                    {
                        HandleToolingQuery(line, method, writer);
                        return;
                    }
                }

                var request = JsonSerializer.Deserialize<CompilerServerRequest>(line, JsonOptions);

                if (request is null)
                    return;

                var compilationOptions = BuildCompilationOptions(request.Options, request.ModuleName);

                string cacheKey = GetCacheKey(request.Options, request.ProjectName, request.SourcePaths);
                long watchGen = WatchManager.UpdateAndGetCacheGeneration(cacheKey, request.WatchPaths);
                Compilation? cachedComp = null;
                if (CompilationCache.TryGetValue(cacheKey, out var cachedEntry) && cachedEntry.WatchGeneration == watchGen)
                    cachedComp = cachedEntry.Compilation;

                var compilation = MahoCompiler.AnalyzeFiles(
                    request.SourcePaths,
                    request.RootDirectory,
                    compilationOptions,
                    request.ProjectName,
                    cachedCompilation: cachedComp);

                CompilationCache[cacheKey] = new CachedCompilationEntry(compilation, watchGen);

                var filesList = BuildFileResults(compilation);

                var response = new CompilerServerResponse(
                    request.ProjectName ?? compilation.ProjectName,
                    filesList,
                    compilation.EntryFile,
                    ReferenceEquals(compilation, cachedComp) ? 0 : compilation.Elapsed.Ticks,
                    compilation.HasErrors,
                    !request.CheckOnly && !compilation.HasErrors,
                    identity.Version,
                    identity.Fingerprint);

                writer.WriteLine(JsonSerializer.Serialize(response, JsonOptions));
            }
            catch (Exception ex)
            {
                var errResponse = new CompilerServerResponse(
                    "<error>",
                    [],
                    null,
                    0,
                    true,
                    false,
                    identity.Version,
                    identity.Fingerprint);

                writer.WriteLine(JsonSerializer.Serialize(errResponse, JsonOptions));
                Console.Error.WriteLine($"{FormatError("error", useColors)}: connection error: {ex.Message}");
            }
        }
    }

    /// <summary>Converts wire <see cref="CompilerOptions"/> and module identity into compiler-internal <see cref="CompilationOptions"/>.</summary>
    private static CompilationOptions BuildCompilationOptions(CompilerOptions opts, string? moduleName) => new()
    {
        ColorMode = (DiagnosticColorMode)opts.ColorMode,
        PathStyle = (DiagnosticPathStyle)opts.PathStyle,
        OutputFormat = (DiagnosticFormat)opts.OutputFormat,
        WarningsAsErrors = opts.WarningsAsErrors,
        EntryFile = opts.EntryFile,
        ImplicitTopLevel = opts.ImplicitTopLevel,
        AllowManaged = opts.AllowManaged,
        RootDirectory = opts.RootDirectory,
        ModuleName = string.IsNullOrWhiteSpace(moduleName) ? null : moduleName,
        ReferencedProjects = opts.ReferencedProjects,
        GlobalAliases = opts.GlobalAliases,
        ProjectFilePath = opts.ProjectFilePath,
        MacroRecursionLimit = opts.MacroRecursionLimit
    };

    /// <summary>Computes the compilation cache key from project file, root directory, project name, or first source path.</summary>
    private static string GetCacheKey(CompilerOptions opts, string? projectName, string[] sourcePaths) =>
        opts.ProjectFilePath ?? opts.RootDirectory ?? projectName ?? (sourcePaths.Length > 0 ? sourcePaths[0] : "default");

    /// <summary>Collects per-file wire diagnostics and file-level analysis errors from <paramref name="compilation"/>.</summary>
    private static CompilerServerFileResult[] BuildFileResults(Compilation compilation)
    {
        var filesList = compilation.SyntaxTrees.Select(tree => new CompilerServerFileResult(
            tree.FilePath,
            tree.Diagnostics.Select(DiagnosticWireMapper.ToWireDiagnostic).ToArray(),
            null,
            false)).ToList();

        foreach (var (path, (errorMsg, isInternal)) in compilation.FileErrors)
            filesList.Add(new CompilerServerFileResult(path, [], errorMsg, isInternal));

        return filesList.ToArray();
    }

    /// <summary>
    /// Executes an editor tooling or LSP query against a cached or freshly analyzed compilation (including unsaved buffer overrides)
    /// and writes a <see cref="CompilerToolingResponse"/> to <paramref name="writer"/>.
    /// </summary>
    private static void HandleToolingQuery(string rawJson, string method, StreamWriter writer)
    {
        var req = JsonSerializer.Deserialize<CompilerToolingRequest>(rawJson, JsonOptions);
        if (req is null || string.IsNullOrWhiteSpace(req.FilePath))
        {
            writer.WriteLine(JsonSerializer.Serialize(new CompilerToolingResponse(false, Error: "Invalid tooling request."), JsonOptions));
            return;
        }

        string filePath = Path.GetFullPath(req.FilePath);
        int line = req.Line <= 0 ? 1 : req.Line;
        int column = req.Column <= 0 ? 1 : req.Column;
        bool hasOverrides = req.SourceOverrides is { Count: > 0 };

        Compilation? comp = null;

        if (req.SourcePaths is { Length: > 0 })
        {
            var opts = req.Options ?? new CompilerOptions();
            var compilationOptions = BuildCompilationOptions(opts, req.ModuleName);
            string diskKey = GetCacheKey(opts, req.ProjectName, req.SourcePaths);
            string activeKey = hasOverrides ? "editor:" + diskKey : diskKey;

            long watchGen = WatchManager.UpdateAndGetCacheGeneration(diskKey, req.WatchPaths);
            Compilation? cachedComp = null;
            if (CompilationCache.TryGetValue(activeKey, out var activeEntry) && activeEntry.WatchGeneration == watchGen)
                cachedComp = activeEntry.Compilation;
            else if (hasOverrides && CompilationCache.TryGetValue(diskKey, out var diskEntry) && diskEntry.WatchGeneration == watchGen)
                cachedComp = diskEntry.Compilation;

            comp = MahoCompiler.AnalyzeFiles(
                req.SourcePaths,
                req.RootDirectory ?? opts.RootDirectory,
                compilationOptions,
                req.ProjectName,
                cachedCompilation: cachedComp,
                sourceOverrides: req.SourceOverrides);

            CompilationCache[activeKey] = new CachedCompilationEntry(comp, watchGen);
        }
        else
        {
            foreach (var kvp in CompilationCache)
            {
                if (kvp.Value.Compilation.GetSyntaxTree(filePath) != null)
                {
                    comp = kvp.Value.Compilation;
                    break;
                }
            }

            if (comp is null && File.Exists(filePath))
            {
                long watchGen = WatchManager.UpdateAndGetCacheGeneration(filePath, req.WatchPaths);
                comp = MahoCompiler.AnalyzeFiles([filePath], Path.GetDirectoryName(filePath));
                CompilationCache[filePath] = new CachedCompilationEntry(comp, watchGen);
            }
        }

        if (comp is null)
        {
            writer.WriteLine(JsonSerializer.Serialize(new CompilerToolingResponse(false, Error: "No active compilation found for file."), JsonOptions));
            return;
        }

        object? result = method switch
        {
            "textDocument/definition" => comp.FindDefinition(filePath, line, column),
            "textDocument/references" => comp.FindReferences(filePath, line, column),
            "textDocument/hover" => comp.GetHover(filePath, line, column),
            "textDocument/documentSymbol" => comp.GetDocumentSymbols(filePath),
            "textDocument/codeLens" => comp.GetCodeLenses(filePath),
            "textDocument/completion" => comp.GetCompletions(filePath, line, column),
            "textDocument/signatureHelp" => comp.GetSignatureHelp(filePath, line, column),
            "textDocument/semanticTokens" => comp.GetSemanticTokens(filePath),
            "tooling/analyze" => null,
            _ => null
        };

        JsonElement? resultElem = result is null
            ? null
            : JsonSerializer.SerializeToElement(result, JsonOptions);

        var files = BuildFileResults(comp);
        writer.WriteLine(JsonSerializer.Serialize(new CompilerToolingResponse(true, resultElem, files), JsonOptions));
    }

    /// <summary>Parses daemon CLI options for pipe name, compiler version, idle timeout, and diagnostic color mode.</summary>
    private static bool TryParseArguments(string[] args, out string pipeName, out string version, out TimeSpan? idleTimeout, out bool oneShot, out bool useColors)
    {
        pipeName = string.Empty;
        version = "1.0";
        idleTimeout = TimeSpan.FromMinutes(5);
        oneShot = false;
        string? colorMode = null;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--pipe" when i + 1 < args.Length:
                    pipeName = args[++i];
                    break;
                case "--version" when i + 1 < args.Length:
                    version = args[++i];
                    break;
                case "--idle-timeout" when i + 1 < args.Length && int.TryParse(args[++i], out int seconds) && seconds >= 0:
                    oneShot = seconds == 0;
                    idleTimeout = oneShot ? null : TimeSpan.FromSeconds(seconds);
                    break;
                case "--no-timeout":
                    idleTimeout = null;
                    oneShot = false;
                    break;
                case "--color" when i + 1 < args.Length && !args[i + 1].StartsWith('-'):
                    colorMode = args[++i].ToLowerInvariant();
                    break;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                default:
                    useColors = ShouldUseColors(colorMode);
                    Console.Error.WriteLine($"{FormatError("error", useColors)}: invalid arguments. Usage: maho-server --pipe <name> [--version <major.minor>] [--idle-timeout <seconds>|--no-timeout] [--color <mode>]");
                    return false;
            }
        }

        useColors = ShouldUseColors(colorMode);

        if (string.IsNullOrWhiteSpace(pipeName))
            pipeName = CompilerServerEndpoint.CreatePipeName(version);

        return true;
    }
}
