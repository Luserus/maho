using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Maho.Server;

/// <summary>
/// Generic Language Server Protocol (LSP 3.17) router living inside <c>MahoServer</c>.
/// Tracks open unsaved editor buffers, queries a caller-supplied project resolver callback
/// (for <c>.mhpr</c> / version discovery in Miryo), and dispatches incremental analysis and semantic
/// queries to the appropriate versioned <c>maho-server</c> daemon via <see cref="CompilerServerClient"/>.
/// </summary>
public sealed class LspStdioHost
{
    private readonly string defaultVersion;
    private readonly string? mahoHome;
    private readonly Func<string, CompilerProjectContext?> projectResolver;
    private readonly LspTransport transport;

    private readonly ConcurrentDictionary<string, string> openDocuments = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, HashSet<string>> publishedUrisByProject = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pendingDebounce = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CompilerWatchSubscription> watchSubscriptions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CompilerProjectContext> projectContextCache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim analyzeGate = new(1, 1);
    private readonly SemaphoreSlim watchGate = new(1, 1);

    private bool supportsSemanticTokensRefresh;
    private bool supportsCodeLensRefresh;
    private bool useUtf16Positions;
    private bool shutdownRequested;
    private int serverRequestCounter;
    private bool showFunctionRuntimeType = true;
    private string parameterTypeVerbosity = "full";
    private string returnTypeVerbosity = "full";

    /// <summary>
    /// Initializes an LSP stdio host using the specified fallback compiler version, optional Maho home path,
    /// project resolver callback, and JSON-RPC transport streams.
    /// </summary>
    /// <param name="defaultVersion">Default compiler version used when <paramref name="projectResolver"/> returns <see langword="null"/>.</param>
    /// <param name="mahoHome">Optional root installation directory for locating compiler server binaries.</param>
    /// <param name="projectResolver">Callback resolving a source file path to its <see cref="CompilerProjectContext"/>.</param>
    /// <param name="input">Input stream carrying incoming LSP JSON-RPC messages.</param>
    /// <param name="output">Output stream for outgoing LSP JSON-RPC responses and notifications.</param>
    public LspStdioHost(
        string defaultVersion,
        string? mahoHome,
        Func<string, CompilerProjectContext?> projectResolver,
        Stream input,
        Stream output)
    {
        this.defaultVersion = defaultVersion;
        this.mahoHome = mahoHome;
        this.projectResolver = projectResolver ?? throw new ArgumentNullException(nameof(projectResolver));
        transport = new LspTransport(input, output);
    }

    /// <summary>Runs the LSP JSON-RPC loop until client <c>exit</c> or EOF, returning standard exit code (0 on clean shutdown, 1 otherwise).</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using JsonDocument? doc = await transport.ReadMessageAsync(cancellationToken).ConfigureAwait(false);
                if (doc is null)
                    return shutdownRequested ? 0 : 1;

                var root = doc.RootElement;
                if (!root.TryGetProperty("method", out var methodProp))
                    continue; // Ignore responses to server-initiated requests (e.g. semanticTokens/refresh)

                string? method = methodProp.GetString();
                if (method is null)
                    continue;

                bool hasId = root.TryGetProperty("id", out var idElem);
                JsonElement idClone = hasId ? idElem.Clone() : default;
                JsonElement paramsElem = root.TryGetProperty("params", out var p) ? p.Clone() : default;

                if (method == "exit")
                    return shutdownRequested ? 0 : 1;

                if (hasId)
                {
                    JsonNode? responseResult;
                    try
                    {
                        responseResult = await HandleRequestAsync(method, paramsElem, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        try { await Console.Error.WriteLineAsync($"[maho-ls] request '{method}' failed: {ex.Message}").ConfigureAwait(false); } catch { }
                        await SendErrorAsync(idClone, -32603, ex.Message, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    await SendResponseAsync(idClone, responseResult, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        await HandleNotificationAsync(method, paramsElem, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        try { await Console.Error.WriteLineAsync($"[maho-ls] notification '{method}' failed: {ex.Message}").ConfigureAwait(false); } catch { }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return shutdownRequested ? 0 : 1;
        }
        catch (Exception ex)
        {
            try { await Console.Error.WriteLineAsync($"[maho-ls] fatal error: {ex.Message}").ConfigureAwait(false); } catch { }
            return 1;
        }
        finally
        {
            await DisposeWatchSubscriptionsAsync().ConfigureAwait(false);
        }

        return shutdownRequested ? 0 : 1;
    }

    /// <summary>Disposes all active daemon file-watch subscriptions and clears the subscription table.</summary>
    private async Task DisposeWatchSubscriptionsAsync()
    {
        foreach (var kvp in watchSubscriptions)
        {
            try { await kvp.Value.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        watchSubscriptions.Clear();
    }

    /// <summary>
    /// Called by the host wrapper (e.g. Miryo's file watcher) when project files (<c>.mhpr</c>, <c>.mh</c>)
    /// change externally so diagnostics and semantic tokens refresh automatically.
    /// </summary>
    public async Task NotifyProjectChangedAsync(CancellationToken cancellationToken = default)
    {
        foreach (string path in openDocuments.Keys.ToArray())
            await AnalyzeAndPublishAsync(path, cancellationToken).ConfigureAwait(false);

        if (supportsSemanticTokensRefresh)
        {
            int reqId = Interlocked.Increment(ref serverRequestCounter);
            await transport.WriteMessageAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = reqId,
                ["method"] = "workspace/semanticTokens/refresh"
            }, cancellationToken).ConfigureAwait(false);
        }

        await RequestCodeLensRefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a <c>workspace/codeLens/refresh</c> request if the client advertised refresh support.</summary>
    private Task RequestCodeLensRefreshAsync(CancellationToken cancellationToken)
    {
        if (!supportsCodeLensRefresh)
            return Task.CompletedTask;

        int reqId = Interlocked.Increment(ref serverRequestCounter);
        return transport.WriteMessageAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = reqId,
            ["method"] = "workspace/codeLens/refresh"
        }, cancellationToken);
    }

    /// <summary>Dispatches an incoming LSP JSON-RPC request and returns the serialized result payload.</summary>
    private async Task<JsonNode?> HandleRequestAsync(string method, JsonElement @params, CancellationToken ct)
    {
        switch (method)
        {
            case "initialize":
                useUtf16Positions = true;
                if (@params.ValueKind == JsonValueKind.Object)
                {
                    if (@params.TryGetProperty("initializationOptions", out var initOpts))
                        ApplyHoverSettings(initOpts);
                    if (@params.TryGetProperty("capabilities", out var caps))
                    {
                        if (caps.TryGetProperty("general", out var genCaps) &&
                            genCaps.TryGetProperty("positionEncodings", out var encArr) &&
                            encArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var enc in encArr.EnumerateArray())
                            {
                                if (string.Equals(enc.GetString(), "utf-8", StringComparison.OrdinalIgnoreCase))
                                {
                                    useUtf16Positions = false;
                                    break;
                                }
                            }
                        }

                        if (caps.TryGetProperty("workspace", out var wsCaps))
                        {
                            if (wsCaps.TryGetProperty("semanticTokens", out var stCaps) &&
                                stCaps.TryGetProperty("refreshSupport", out var rsProp) &&
                                rsProp.ValueKind == JsonValueKind.True)
                            {
                                supportsSemanticTokensRefresh = true;
                            }

                            if (wsCaps.TryGetProperty("codeLens", out var clCaps) &&
                                clCaps.TryGetProperty("refreshSupport", out var clRsProp) &&
                                clRsProp.ValueKind == JsonValueKind.True)
                            {
                                supportsCodeLensRefresh = true;
                            }
                        }
                    }
                }

                // Warm up the shared versioned maho-server watch stream (best-effort; also added lazily on document open)
                string[] initWatch = [];
                if (@params.ValueKind == JsonValueKind.Object &&
                    @params.TryGetProperty("rootUri", out var rootUriProp) &&
                    rootUriProp.GetString() is { } rootUri &&
                    UriToPath(rootUri) is { } initRootPath)
                {
                    initWatch = [initRootPath];
                }
                _ = EnsureWatchRegisteredAsync(defaultVersion, initWatch, ct);

                return new JsonObject
                {
                    ["capabilities"] = new JsonObject
                    {
                        ["positionEncoding"] = useUtf16Positions ? "utf-16" : "utf-8",
                        ["textDocumentSync"] = new JsonObject
                        {
                            ["openClose"] = true,
                            ["change"] = 2, // Incremental
                            ["save"] = new JsonObject { ["includeText"] = true }
                        },
                        ["semanticTokensProvider"] = new JsonObject
                        {
                            ["legend"] = new JsonObject
                            {
                                ["tokenTypes"] = ToJsonStringArray(SemanticTokensEncoder.TokenTypes),
                                ["tokenModifiers"] = ToJsonStringArray(SemanticTokensEncoder.TokenModifiers)
                            },
                            ["full"] = true,
                            ["range"] = true
                        },
                        ["hoverProvider"] = true,
                        ["definitionProvider"] = true,
                        ["referencesProvider"] = true,
                        ["renameProvider"] = new JsonObject { ["prepareProvider"] = true },
                        ["documentSymbolProvider"] = true,
                        ["codeLensProvider"] = new JsonObject { ["resolveProvider"] = false },
                        ["completionProvider"] = new JsonObject { ["triggerCharacters"] = ToJsonStringArray([".", ":", ">", "$"]) },
                        ["signatureHelpProvider"] = new JsonObject { ["triggerCharacters"] = ToJsonStringArray(["(", ","]) }
                    },
                    ["serverInfo"] = new JsonObject { ["name"] = "miryo-ls (via MahoServer)", ["version"] = defaultVersion }
                };

            case "shutdown":
                shutdownRequested = true;
                return null;

            case "textDocument/semanticTokens/full":
                {
                    string? path = ExtractTextDocumentPath(@params);
                    if (path is null) return new JsonObject { ["data"] = new JsonArray() };
                    var resp = await ExecuteToolingAsync("textDocument/semanticTokens", path, 1, 1, ct).ConfigureAwait(false);
                    var docText = useUtf16Positions ? GetDocumentText(path) : null;
                    Func<int, int, int, (int Col0, int Length)>? conv = docText is not null
                        ? (line0, col0, len) => Utf8SpanToUtf16Span(docText, line0, col0, len)
                        : null;
                    return new JsonObject { ["data"] = ToJsonIntArray(SemanticTokensEncoder.Encode(resp?.Result, utf8ToClientSpan: conv)) };
                }

            case "textDocument/semanticTokens/range":
                {
                    string? path = ExtractTextDocumentPath(@params);
                    if (path is null) return new JsonObject { ["data"] = new JsonArray() };
                    int startLine = 0, startChar = 0, endLine = int.MaxValue, endChar = int.MaxValue;
                    var docText = useUtf16Positions ? GetDocumentText(path) : null;
                    if (@params.TryGetProperty("range", out var range))
                    {
                        if (range.TryGetProperty("start", out var st))
                        {
                            startLine = st.TryGetProperty("line", out var sl) ? sl.GetInt32() : 0;
                            startChar = st.TryGetProperty("character", out var sc) ? sc.GetInt32() : 0;
                            if (docText is not null)
                                startChar = Utf16ColToUtf8Col(docText, startLine, startChar);
                        }
                        if (range.TryGetProperty("end", out var en))
                        {
                            endLine = en.TryGetProperty("line", out var el) ? el.GetInt32() : int.MaxValue;
                            endChar = en.TryGetProperty("character", out var ec) ? ec.GetInt32() : int.MaxValue;
                            if (docText is not null && endLine != int.MaxValue && endChar != int.MaxValue)
                                endChar = Utf16ColToUtf8Col(docText, endLine, endChar);
                        }
                    }
                    var resp = await ExecuteToolingAsync("textDocument/semanticTokens", path, 1, 1, ct).ConfigureAwait(false);
                    Func<int, int, int, (int Col0, int Length)>? conv = docText is not null
                        ? (line0, col0, len) => Utf8SpanToUtf16Span(docText, line0, col0, len)
                        : null;
                    return new JsonObject { ["data"] = ToJsonIntArray(SemanticTokensEncoder.Encode(resp?.Result, startLine, startChar, endLine, endChar, conv)) };
                }

            case "textDocument/hover":
                {
                    if (!TryExtractPositionParams(@params, out string? path, out int line, out int col))
                        return null;
                    var resp = await ExecuteToolingAsync("textDocument/hover", path!, line, col, ct).ConfigureAwait(false);
                    return ConvertHover(resp?.Result, useUtf16Positions ? GetDocumentText(path!) : null);
                }

            case "textDocument/definition":
                {
                    if (!TryExtractPositionParams(@params, out string? path, out int line, out int col))
                        return null;
                    var resp = await ExecuteToolingAsync("textDocument/definition", path!, line, col, ct).ConfigureAwait(false);
                    return ConvertDefinition(resp?.Result);
                }

            case "textDocument/references":
                {
                    if (!TryExtractPositionParams(@params, out string? path, out int line, out int col))
                        return new JsonArray();
                    var resp = await ExecuteToolingAsync("textDocument/references", path!, line, col, ct).ConfigureAwait(false);
                    return ConvertReferences(resp?.Result);
                }

            case "textDocument/prepareRename":
                {
                    if (!TryExtractPositionParams(@params, out string? path, out int line, out int col))
                        return null;
                    var resp = await ExecuteToolingAsync("textDocument/prepareRename", path!, line, col, ct).ConfigureAwait(false);
                    if (resp?.Result is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("span", out var span))
                        return ToLspRange(span, useUtf16Positions ? GetDocumentText(path!) : null);
                    return null;
                }

            case "textDocument/rename":
                {
                    if (!TryExtractPositionParams(@params, out string? path, out int line, out int col))
                        return null;
                    string? newName = @params.TryGetProperty("newName", out var nnProp) ? nnProp.GetString() : null;
                    if (string.IsNullOrWhiteSpace(newName))
                        return null;
                    var resp = await ExecuteToolingAsync("textDocument/rename", path!, line, col, ct).ConfigureAwait(false);
                    return ConvertRenameToWorkspaceEdit(resp?.Result, newName);
                }

            case "textDocument/documentSymbol":
                {
                    string? path = ExtractTextDocumentPath(@params);
                    if (path is null) return new JsonArray();
                    var resp = await ExecuteToolingAsync("textDocument/documentSymbol", path, 1, 1, ct).ConfigureAwait(false);
                    return ConvertDocumentSymbols(resp?.Result, useUtf16Positions ? GetDocumentText(path) : null);
                }

            case "textDocument/codeLens":
                {
                    string? path = ExtractTextDocumentPath(@params);
                    if (path is null) return new JsonArray();
                    var resp = await ExecuteToolingAsync("textDocument/codeLens", path, 1, 1, ct).ConfigureAwait(false);
                    return ConvertCodeLenses(path, resp?.Result);
                }

            case "textDocument/completion":
                {
                    if (!TryExtractPositionParams(@params, out string? path, out int line, out int col))
                        return new JsonArray();
                    var resp = await ExecuteToolingAsync("textDocument/completion", path!, line, col, ct).ConfigureAwait(false);
                    return ConvertCompletions(resp?.Result);
                }

            case "textDocument/signatureHelp":
                {
                    if (!TryExtractPositionParams(@params, out string? path, out int line, out int col))
                        return null;
                    var resp = await ExecuteToolingAsync("textDocument/signatureHelp", path!, line, col, ct).ConfigureAwait(false);
                    return ConvertSignatureHelp(resp?.Result);
                }

            default:
                return null;
        }
    }

    /// <summary>Handles incoming LSP document lifecycle notifications (<c>didOpen</c>, <c>didChange</c>, <c>didSave</c>, <c>didClose</c>).</summary>
    private async Task HandleNotificationAsync(string method, JsonElement @params, CancellationToken ct)
    {
        switch (method)
        {
            case "workspace/didChangeConfiguration":
                {
                    if (@params.ValueKind == JsonValueKind.Object &&
                        @params.TryGetProperty("settings", out var settingsElem))
                    {
                        if (settingsElem.ValueKind == JsonValueKind.Object &&
                            settingsElem.TryGetProperty("maho", out var mahoElem))
                        {
                            if (mahoElem.ValueKind == JsonValueKind.Object &&
                                mahoElem.TryGetProperty("hover", out var hoverElem))
                                ApplyHoverSettings(hoverElem);
                            else
                                ApplyHoverSettings(mahoElem);
                        }
                        else
                        {
                            ApplyHoverSettings(settingsElem);
                        }
                    }
                    break;
                }

            case "textDocument/didOpen":
                {
                    if (@params.TryGetProperty("textDocument", out var td) &&
                        td.TryGetProperty("uri", out var uriProp) &&
                        td.TryGetProperty("text", out var textProp))
                    {
                        string? path = UriToPath(uriProp.GetString());
                        if (path is not null)
                        {
                            openDocuments[path] = textProp.GetString() ?? string.Empty;
                            await AnalyzeAndPublishAsync(path, ct).ConfigureAwait(false);
                        }
                    }
                    break;
                }

            case "textDocument/didChange":
                {
                    string? path = ExtractTextDocumentPath(@params);
                    if (path is not null && @params.TryGetProperty("contentChanges", out var changes) && changes.ValueKind == JsonValueKind.Array)
                    {
                        string current = openDocuments.GetValueOrDefault(path) ?? (File.Exists(path) ? File.ReadAllText(path) : string.Empty);
                        current = ApplyContentChanges(current, changes);
                        openDocuments[path] = current;
                        ScheduleDebouncedPublish(path);
                    }
                    break;
                }

            case "textDocument/didSave":
                {
                    string? path = ExtractTextDocumentPath(@params);
                    if (path is not null)
                    {
                        if (@params.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                            openDocuments[path] = textProp.GetString() ?? string.Empty;
                        await AnalyzeAndPublishAsync(path, ct).ConfigureAwait(false);
                    }
                    break;
                }

            case "textDocument/didClose":
                {
                    string? path = ExtractTextDocumentPath(@params);
                    if (path is not null)
                    {
                        openDocuments.TryRemove(path, out _);
                        await AnalyzeAndPublishAsync(path, ct).ConfigureAwait(false);
                    }
                    break;
                }
        }
    }

    /// <summary>Schedules a 50ms debounced background analysis and diagnostic publish for <paramref name="filePath"/>, canceling any prior pending run.</summary>
    private void ScheduleDebouncedPublish(string filePath)
    {
        var cts = new CancellationTokenSource();
        pendingDebounce.AddOrUpdate(filePath, cts, (_, existing) =>
        {
            try { existing.Cancel(); } catch { }
            return cts;
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(50, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested)
                    return;

                var resp = await ExecuteToolingAsync("tooling/analyze", filePath, 1, 1, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested)
                    return;

                if (resp?.Files is { Length: > 0 } files)
                    await PublishDiagnosticsAsync(filePath, files, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                try { await Console.Error.WriteLineAsync($"[maho-ls] background publish error: {ex.Message}").ConfigureAwait(false); } catch { }
            }
            finally
            {
                cts.Dispose();
            }
        });
    }

    /// <summary>Runs <c>tooling/analyze</c> for <paramref name="filePath"/> and publishes resulting diagnostics to the client.</summary>
    private async Task AnalyzeAndPublishAsync(string filePath, CancellationToken ct)
    {
        var resp = await ExecuteToolingAsync("tooling/analyze", filePath, 1, 1, ct).ConfigureAwait(false);
        if (resp?.Files is { Length: > 0 } files)
            await PublishDiagnosticsAsync(filePath, files, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Serializes and sends a tooling or LSP query to the versioned <c>maho-server</c> daemon for <paramref name="filePath"/>.
    /// </summary>
    private async Task<CompilerToolingResponse?> ExecuteToolingAsync(string method, string filePath, int line1, int col1, CancellationToken ct)
    {
        await analyzeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var project = ResolveProject(filePath);
            var overrides = BuildProjectOverrides(project, filePath);
            string[] watchPaths = CollectWatchPaths(project, filePath);
            _ = EnsureWatchRegisteredAsync(project.TargetVersion, watchPaths, ct);

            var effectiveOptions = project.ModuleReferences is { Count: > 0 } && project.Options.ModuleReferences.Count == 0
                ? project.Options with { ModuleReferences = project.ModuleReferences }
                : project.Options;

            var request = new CompilerToolingRequest(
                CompilerProtocol.Version,
                method,
                filePath,
                line1,
                col1,
                project.ProjectName,
                project.ModuleName,
                project.RootDirectory,
                project.SourcePaths,
                effectiveOptions,
                CheckOnly: true,
                SourceOverrides: overrides,
                WatchPaths: watchPaths,
                ParameterTypeVerbosity: parameterTypeVerbosity,
                ReturnTypeVerbosity: returnTypeVerbosity);

            var response = CompilerServerClient.QueryTooling(project.TargetVersion, request, mahoHome);
            return response;
        }
        finally
        {
            analyzeGate.Release();
        }
    }

    /// <summary>Resolves the project context for <paramref name="filePath"/>, caching resolved results until a config or directory change invalidates them.</summary>
    private CompilerProjectContext ResolveProject(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        if (projectContextCache.TryGetValue(fullPath, out var cached))
            return cached;

        var resolved = projectResolver(fullPath);
        if (resolved is not null)
        {
            projectContextCache[fullPath] = resolved;
            return resolved;
        }

        string dir = Path.GetDirectoryName(fullPath) ?? Directory.GetCurrentDirectory();
        string name = Path.GetFileNameWithoutExtension(fullPath);

        return new CompilerProjectContext(
            defaultVersion,
            name,
            name,
            dir,
            [fullPath],
            new CompilerOptions
            {
                EntryFile = fullPath,
                ImplicitTopLevel = true,
                AllowManaged = true,
                RootDirectory = dir
            },
            WatchPaths: [fullPath, dir]);
    }

    /// <summary>Invalidates cached project contexts affected by a file-watcher notification.</summary>
    private void InvalidateProjectContextCache(string? changedPath)
    {
        if (string.IsNullOrWhiteSpace(changedPath))
        {
            projectContextCache.Clear();
            return;
        }

        string fullChanged = Path.GetFullPath(changedPath);
        string ext = Path.GetExtension(fullChanged);
        if (ext.Equals(".mrpr", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mhpr", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mrws", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".eim", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".eib", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mhmeta", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".mhproto", StringComparison.OrdinalIgnoreCase))
        {
            // Project/workspace/metadata edits can affect transitive dependencies or compiler options.
            projectContextCache.Clear();
            return;
        }

        // Source-file edits inside an already-known file list do not change CompilerProjectContext;
        // only evict if a file was added/deleted/renamed outside known SourcePaths.
        foreach (var (key, ctx) in projectContextCache)
        {
            bool knownSource = ctx.SourcePaths.Any(p => string.Equals(Path.GetFullPath(p), fullChanged, StringComparison.Ordinal));
            if (knownSource && File.Exists(fullChanged))
                continue;

            bool underRoot = !string.IsNullOrWhiteSpace(ctx.RootDirectory) &&
                             fullChanged.StartsWith(Path.GetFullPath(ctx.RootDirectory), StringComparison.Ordinal);
            if (underRoot || !File.Exists(fullChanged))
                projectContextCache.TryRemove(key, out _);
        }
    }

    /// <summary>Collects all watch paths, watched directories, project file, root directory, and focus file for daemon invalidation.</summary>
    private static string[] CollectWatchPaths(CompilerProjectContext project, string focusFilePath)
    {
        var paths = new List<string>();
        if (project.WatchPaths is { Count: > 0 })
            paths.AddRange(project.WatchPaths);
        if (project.WatchedDirectories is { Count: > 0 })
            paths.AddRange(project.WatchedDirectories);
        if (!string.IsNullOrWhiteSpace(project.Options.ProjectFilePath))
            paths.Add(project.Options.ProjectFilePath);
        if (!string.IsNullOrWhiteSpace(project.RootDirectory))
            paths.Add(project.RootDirectory);
        if (!string.IsNullOrWhiteSpace(focusFilePath))
            paths.Add(focusFilePath);
        CollectReferenceWatchPaths(project.ModuleReferences ?? project.Options.ModuleReferences, paths, new HashSet<string>(StringComparer.Ordinal));
        return [.. paths.Distinct(StringComparer.Ordinal)];
    }

    /// <summary> Collects watch paths from upstream module inputs recursively for LSP cache invalidation. </summary>
    private static void CollectReferenceWatchPaths(
        IReadOnlyList<CompilerModuleReference>? references,
        List<string> destination,
        HashSet<string> visitedKeys)
    {
        if (references is not { Count: > 0 })
            return;

        foreach (var r in references)
        {
            if (r.ModuleInput is not { } input || !visitedKeys.Add(input.CompilationKey))
                continue;

            if (input.WatchPaths is { Length: > 0 })
                destination.AddRange(input.WatchPaths);
            destination.AddRange(input.SourcePaths);
            if (!string.IsNullOrWhiteSpace(input.RootDirectory))
                destination.Add(input.RootDirectory);

            CollectReferenceWatchPaths(input.Options.ModuleReferences, destination, visitedKeys);
        }
    }

    private int reconnectRefreshScheduled;

    /// <summary>Ensures a shared daemon watch subscription exists for <paramref name="targetVersion"/> and registers <paramref name="watchPaths"/>.</summary>
    private async Task EnsureWatchRegisteredAsync(string targetVersion, string[] watchPaths, CancellationToken ct)
    {
        string normVersion = CompilerServerEndpoint.NormalizeVersion(targetVersion);
        await watchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (watchSubscriptions.TryGetValue(normVersion, out var existing))
            {
                if (watchPaths.Length > 0)
                    await existing.AddWatchPathsAsync(watchPaths, ct).ConfigureAwait(false);
                return;
            }

            CompilerWatchSubscription? sub = null;
            sub = await CompilerServerClient.SubscribeWatchAsync(
                normVersion,
                watchPaths,
                changedPath =>
                {
                    InvalidateProjectContextCache(changedPath);
                    _ = Task.Run(() => NotifyProjectChangedAsync());
                },
                mahoHome,
                ct,
                onDisconnected: () =>
                {
                    if (sub is not null && watchSubscriptions.TryRemove(normVersion, out var removed) && !ReferenceEquals(removed, sub))
                        watchSubscriptions.TryAdd(normVersion, removed);
                    if (Interlocked.CompareExchange(ref reconnectRefreshScheduled, 1, 0) != 0)
                        return;
                    projectContextCache.Clear();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(500).ConfigureAwait(false);
                            await NotifyProjectChangedAsync().ConfigureAwait(false);
                        }
                        catch { }
                        finally
                        {
                            Interlocked.Exchange(ref reconnectRefreshScheduled, 0);
                        }
                    });
                }).ConfigureAwait(false);
            watchSubscriptions[normVersion] = sub;
        }
        catch (FileNotFoundException) { }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        finally
        {
            watchGate.Release();
        }
    }

    /// <summary>Builds a map of unsaved open editor buffer overrides matching files in the current project, dependencies, or focus path.</summary>
    private Dictionary<string, string>? BuildProjectOverrides(CompilerProjectContext project, string focusPath)
    {
        if (openDocuments.IsEmpty)
            return null;

        Dictionary<string, string>? map = null;
        var pathSet = new HashSet<string>(project.SourcePaths.Select(Path.GetFullPath), StringComparer.Ordinal)
        {
            Path.GetFullPath(focusPath)
        };
        CollectReferenceSourcePaths(project.ModuleReferences ?? project.Options.ModuleReferences, pathSet, new HashSet<string>(StringComparer.Ordinal));

        foreach (var (docPath, text) in openDocuments)
        {
            if (pathSet.Contains(docPath))
            {
                map ??= [with(StringComparer.OrdinalIgnoreCase)];
                map[docPath] = text;
            }
        }

        return map;
    }

    /// <summary> Collects source paths from transitive referenced module inputs so unsaved dependency edits propagate cleanly. </summary>
    private static void CollectReferenceSourcePaths(
        IReadOnlyList<CompilerModuleReference>? references,
        HashSet<string> pathSet,
        HashSet<string> visitedKeys)
    {
        if (references is not { Count: > 0 })
            return;

        foreach (var r in references)
        {
            if (r.ModuleInput is not { } input || !visitedKeys.Add(input.CompilationKey))
                continue;

            foreach (string src in input.SourcePaths)
                pathSet.Add(Path.GetFullPath(src));

            CollectReferenceSourcePaths(input.Options.ModuleReferences, pathSet, visitedKeys);
        }
    }

    /// <summary>Publishes <c>textDocument/publishDiagnostics</c> for each analyzed file, clears stale URIs, and refreshes CodeLens.</summary>
    private async Task PublishDiagnosticsAsync(string anchorPath, CompilerServerFileResult[] files, CancellationToken ct)
    {
        string projectKey = projectResolver(anchorPath)?.Options.ProjectFilePath ?? Path.GetDirectoryName(anchorPath) ?? anchorPath;
        var currentUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in files)
        {
            string uri = PathToUri(file.SourcePath);
            currentUris.Add(uri);

            var diags = new JsonArray();
            string? docText = useUtf16Positions ? GetDocumentText(file.SourcePath) : null;
            foreach (var d in file.Diagnostics)
            {
                var lspDiag = new JsonObject
                {
                    ["range"] = ToLspRange(d.Span, docText),
                    ["severity"] = d.Severity switch
                    {
                        CompilerDiagnosticSeverity.Error => 1,
                        CompilerDiagnosticSeverity.Warning => 2,
                        CompilerDiagnosticSeverity.Hint => 4,
                        _ => 3
                    },
                    ["code"] = d.Code,
                    ["source"] = "maho",
                    ["message"] = d.Message
                };
                if (d.Severity == CompilerDiagnosticSeverity.Hint)
                    lspDiag["tags"] = new JsonArray { (JsonNode)JsonValue.Create(1) }; // DiagnosticTag.Unnecessary (faded text)
                diags.Add((JsonNode)lspDiag);
            }

            if (!string.IsNullOrWhiteSpace(file.AnalysisError))
            {
                diags.Add((JsonNode)new JsonObject
                {
                    ["range"] = new JsonObject
                    {
                        ["start"] = new JsonObject { ["line"] = 0, ["character"] = 0 },
                        ["end"] = new JsonObject { ["line"] = 0, ["character"] = 0 }
                    },
                    ["severity"] = 1,
                    ["code"] = "MH9001",
                    ["source"] = "maho",
                    ["message"] = file.AnalysisError
                });
            }

            await transport.WriteMessageAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "textDocument/publishDiagnostics",
                ["params"] = new JsonObject { ["uri"] = uri, ["diagnostics"] = diags }
            }, ct).ConfigureAwait(false);
        }

        var prevUris = publishedUrisByProject.GetOrAdd(projectKey, _ => [with(StringComparer.Ordinal)]);
        foreach (string staleUri in prevUris)
        {
            if (!currentUris.Contains(staleUri))
            {
                await transport.WriteMessageAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["method"] = "textDocument/publishDiagnostics",
                    ["params"] = new JsonObject { ["uri"] = staleUri, ["diagnostics"] = new JsonArray() }
                }, ct).ConfigureAwait(false);
            }
        }
        publishedUrisByProject[projectKey] = currentUris;
        await RequestCodeLensRefreshAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Sends a JSON-RPC 2.0 response message for request <paramref name="id"/>.</summary>
    private Task SendResponseAsync(JsonElement id, JsonNode? result, CancellationToken ct) =>
        transport.WriteMessageAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(id.GetRawText()),
            ["result"] = result
        }, ct);

    /// <summary>Sends a JSON-RPC 2.0 error response message for request <paramref name="id"/> without terminating the session.</summary>
    private Task SendErrorAsync(JsonElement id, int code, string message, CancellationToken ct) =>
        transport.WriteMessageAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(id.GetRawText()),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        }, ct);

    // --- LSP Mapping Helpers ---

    /// <summary>Extracts and normalizes the local file path from <c>params.textDocument.uri</c>.</summary>
    private static string? ExtractTextDocumentPath(JsonElement @params)
    {
        if (@params.ValueKind == JsonValueKind.Object &&
            @params.TryGetProperty("textDocument", out var td) &&
            td.TryGetProperty("uri", out var uriProp))
        {
            return UriToPath(uriProp.GetString());
        }
        return null;
    }

    /// <summary>Extracts the document path and converts 0-based LSP positions (UTF-8 or UTF-16) into 1-based UTF-8 line and column numbers.</summary>
    private bool TryExtractPositionParams(JsonElement @params, out string? path, out int line1, out int col1)
    {
        path = ExtractTextDocumentPath(@params);
        line1 = 1;
        col1 = 1;
        if (path is null || !@params.TryGetProperty("position", out var pos))
            return false;

        int line0 = pos.TryGetProperty("line", out var l) ? l.GetInt32() : 0;
        int char0 = pos.TryGetProperty("character", out var c) ? c.GetInt32() : 0;
        if (useUtf16Positions && GetDocumentText(path) is { } text)
            char0 = Utf16ColToUtf8Col(text, line0, char0);

        line1 = line0 + 1;
        col1 = char0 + 1;
        return true;
    }

    private string? GetDocumentText(string path, Dictionary<string, string?>? cache = null)
    {
        if (cache is not null && cache.TryGetValue(path, out var cached))
            return cached;

        string? text = openDocuments.TryGetValue(path, out var open)
            ? open
            : (File.Exists(path) ? File.ReadAllText(path) : null);

        if (cache is not null)
            cache[path] = text;
        return text;
    }

    /// <summary>Converts a <c>file://</c> URI or raw path string into a normalized full local file path.</summary>
    private static string? UriToPath(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return null;

        if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile)
        {
            string localPath = parsed.LocalPath;
            // VS Code serializes Windows file URIs with the drive colon escaped
            // (for example, file:///d%3A/Code/file.mh). On Windows, Uri.LocalPath
            // decodes that as /d:/Code/file.mh. Remove the URI's leading slash
            // before asking Path.GetFullPath to normalize the drive path.
            if (OperatingSystem.IsWindows() && localPath.Length >= 3 &&
                (localPath[0] == Path.DirectorySeparatorChar || localPath[0] == Path.AltDirectorySeparatorChar) &&
                char.IsAsciiLetter(localPath[1]) && localPath[2] == ':')
            {
                localPath = localPath[1..];
            }

            return Path.GetFullPath(localPath);
        }

        return Path.GetFullPath(uri);
    }

    /// <summary>Converts a local file path into an absolute <c>file://</c> URI string.</summary>
    private static string PathToUri(string filePath) =>
        new Uri(Path.GetFullPath(filePath)).AbsoluteUri;

    /// <summary>Applies a sequence of LSP full or incremental <c>contentChanges</c> to <paramref name="text"/>.</summary>
    private string ApplyContentChanges(string text, JsonElement changes)
    {
        foreach (var change in changes.EnumerateArray())
        {
            string newText = change.TryGetProperty("text", out var t) ? (t.GetString() ?? string.Empty) : string.Empty;
            if (!change.TryGetProperty("range", out var range) || range.ValueKind != JsonValueKind.Object)
            {
                text = newText;
                continue;
            }

            int startLine = range.GetProperty("start").GetProperty("line").GetInt32();
            int startChar = range.GetProperty("start").GetProperty("character").GetInt32();
            int endLine = range.GetProperty("end").GetProperty("line").GetInt32();
            int endChar = range.GetProperty("end").GetProperty("character").GetInt32();

            int startOffset = useUtf16Positions
                ? GetOffsetFromUtf16Position(text, startLine, startChar)
                : GetOffsetFromUtf8Position(text, startLine, startChar);
            int endOffset = useUtf16Positions
                ? GetOffsetFromUtf16Position(text, endLine, endChar)
                : GetOffsetFromUtf8Position(text, endLine, endChar);
            if (endOffset < startOffset)
                endOffset = startOffset;

            text = string.Concat(text.AsSpan(0, startOffset), newText, text.AsSpan(endOffset));
        }
        return text;
    }

    private static int GetLineStartOffset(string text, int line0)
    {
        int curLine = 0;
        int i = 0;
        while (i < text.Length && curLine < line0)
        {
            char ch = text[i++];
            if (ch == '\r')
            {
                if (i < text.Length && text[i] == '\n')
                    i++;
                curLine++;
            }
            else if (ch == '\n')
            {
                curLine++;
            }
        }
        return i;
    }

    private static int GetOffsetFromUtf16Position(string text, int line0, int utf16Col0)
    {
        int i = GetLineStartOffset(text, line0);
        int units = 0;
        while (i < text.Length && units < utf16Col0 && text[i] is not '\r' and not '\n')
        {
            units++;
            i++;
        }
        return i;
    }

    /// <summary>Converts a 0-based LSP line and UTF-8 byte column into a string index within <paramref name="text"/>.</summary>
    private static int GetOffsetFromUtf8Position(string text, int line0, int byteCol0)
    {
        int i = GetLineStartOffset(text, line0);
        int utf8Bytes = 0;
        while (i < text.Length && utf8Bytes < byteCol0 && text[i] is not '\r' and not '\n')
        {
            if (System.Text.Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int consumed) == System.Buffers.OperationStatus.Done)
            {
                utf8Bytes += rune.Utf8SequenceLength;
                i += consumed;
            }
            else
            {
                utf8Bytes++;
                i++;
            }
        }
        return i;
    }

    private static int Utf16ColToUtf8Col(string text, int line0, int utf16Col0)
    {
        if (utf16Col0 <= 0)
            return 0;
        int i = GetLineStartOffset(text, line0);
        int units = 0;
        int utf8Bytes = 0;
        while (i < text.Length && units < utf16Col0 && text[i] is not '\r' and not '\n')
        {
            if (System.Text.Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int consumed) == System.Buffers.OperationStatus.Done)
            {
                utf8Bytes += rune.Utf8SequenceLength;
                units += consumed;
                i += consumed;
            }
            else
            {
                utf8Bytes++;
                units++;
                i++;
            }
        }
        return utf8Bytes;
    }

    private static int Utf8ColToUtf16Col(string text, int line0, int utf8Col0)
    {
        if (utf8Col0 <= 0)
            return 0;
        int i = GetLineStartOffset(text, line0);
        int utf8Bytes = 0;
        int units = 0;
        while (i < text.Length && utf8Bytes < utf8Col0 && text[i] is not '\r' and not '\n')
        {
            if (System.Text.Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int consumed) == System.Buffers.OperationStatus.Done)
            {
                utf8Bytes += rune.Utf8SequenceLength;
                units += consumed;
                i += consumed;
            }
            else
            {
                utf8Bytes++;
                units++;
                i++;
            }
        }
        return units;
    }

    private static (int Col0, int Length) Utf8SpanToUtf16Span(string text, int line0, int utf8Col0, int utf8Len)
    {
        int i = GetLineStartOffset(text, line0);
        int utf8Bytes = 0;
        int units = 0;
        while (i < text.Length && utf8Bytes < utf8Col0 && text[i] is not '\r' and not '\n')
        {
            if (System.Text.Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int consumed) == System.Buffers.OperationStatus.Done)
            {
                utf8Bytes += rune.Utf8SequenceLength;
                units += consumed;
                i += consumed;
            }
            else
            {
                utf8Bytes++;
                units++;
                i++;
            }
        }
        int startUnits = units;
        int endBytes = utf8Col0 + utf8Len;
        while (i < text.Length && utf8Bytes < endBytes && text[i] is not '\r' and not '\n')
        {
            if (System.Text.Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out int consumed) == System.Buffers.OperationStatus.Done)
            {
                utf8Bytes += rune.Utf8SequenceLength;
                units += consumed;
                i += consumed;
            }
            else
            {
                utf8Bytes++;
                units++;
                i++;
            }
        }
        return (startUnits, units - startUnits);
    }

    private static JsonArray ToJsonStringArray(IReadOnlyList<string> items)
    {
        var arr = new JsonArray();
        foreach (string item in items)
            arr.Add((JsonNode)JsonValue.Create(item));
        return arr;
    }

    private static JsonArray ToJsonIntArray(IReadOnlyList<int> items)
    {
        var arr = new JsonArray();
        foreach (int item in items)
            arr.Add((JsonNode)JsonValue.Create(item));
        return arr;
    }

    /// <summary>Converts a 1-based <see cref="CompilerTextSpan"/> into a 0-based LSP range object.</summary>
    private static JsonObject ToLspRange(CompilerTextSpan span, string? docText = null)
    {
        int sl0 = Math.Max(0, span.StartLocation.Line - 1);
        int sc0 = Math.Max(0, span.StartLocation.Column - 1);
        int el0 = Math.Max(0, span.EndLocation.Line - 1);
        int ec0 = Math.Max(0, span.EndLocation.Column - 1);
        if (docText is not null)
        {
            sc0 = Utf8ColToUtf16Col(docText, sl0, sc0);
            ec0 = Utf8ColToUtf16Col(docText, el0, ec0);
        }
        return new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = sl0, ["character"] = sc0 },
            ["end"] = new JsonObject { ["line"] = el0, ["character"] = ec0 }
        };
    }

    /// <summary>Converts a 1-based serialized span JSON element into a 0-based LSP range object.</summary>
    private static JsonObject ToLspRange(JsonElement span, string? docText = null)
    {
        int sl0 = Math.Max(0, span.GetProperty("startLocation").GetProperty("line").GetInt32() - 1);
        int sc0 = Math.Max(0, span.GetProperty("startLocation").GetProperty("column").GetInt32() - 1);
        int el0 = Math.Max(0, span.GetProperty("endLocation").GetProperty("line").GetInt32() - 1);
        int ec0 = Math.Max(0, span.GetProperty("endLocation").GetProperty("column").GetInt32() - 1);
        if (docText is not null)
        {
            sc0 = Utf8ColToUtf16Col(docText, sl0, sc0);
            ec0 = Utf8ColToUtf16Col(docText, el0, ec0);
        }
        return new JsonObject
        {
            ["start"] = new JsonObject { ["line"] = sl0, ["character"] = sc0 },
            ["end"] = new JsonObject { ["line"] = el0, ["character"] = ec0 }
        };
    }

    /// <summary>
    /// Ensures a document symbol's selection span falls within its outer range so LSP clients do not reject it.
    /// </summary>
    private static bool IsSpanContainedIn(JsonElement inner, JsonElement outer)
    {
        var (isl, isc, iel, iec) = ReadSpanBounds(inner);
        var (osl, osc, oel, oec) = ReadSpanBounds(outer);
        bool startsAfter = isl > osl || (isl == osl && isc >= osc);
        bool endsBefore = iel < oel || (iel == oel && iec <= oec);
        return startsAfter && endsBefore;
    }

    /// <summary>Reads the 1-based start and end line/column bounds from a serialized span JSON element.</summary>
    private static (int sl, int sc, int el, int ec) ReadSpanBounds(JsonElement span) =>
        (
            span.GetProperty("startLocation").GetProperty("line").GetInt32(),
            span.GetProperty("startLocation").GetProperty("column").GetInt32(),
            span.GetProperty("endLocation").GetProperty("line").GetInt32(),
            span.GetProperty("endLocation").GetProperty("column").GetInt32()
        );

    private void ApplyHoverSettings(JsonElement elem)
    {
        if (elem.ValueKind != JsonValueKind.Object)
            return;

        if (elem.TryGetProperty("hover", out var nested) && nested.ValueKind == JsonValueKind.Object)
            elem = nested;

        if (elem.TryGetProperty("showFunctionRuntimeType", out var showRt) &&
            showRt.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            showFunctionRuntimeType = showRt.GetBoolean();
        }
        if (elem.TryGetProperty("parameterTypeVerbosity", out var pv) &&
            pv.GetString() is { } pvStr &&
            pvStr is "short" or "qualified" or "full")
        {
            parameterTypeVerbosity = pvStr;
        }
        if (elem.TryGetProperty("returnTypeVerbosity", out var rv) &&
            rv.GetString() is { } rvStr &&
            rvStr is "short" or "qualified" or "full")
        {
            returnTypeVerbosity = rvStr;
        }
    }

    /// <summary>Converts a compiler hover JSON payload into an LSP Markdown hover object.</summary>
    private JsonObject? ConvertHover(JsonElement? elem, string? docText = null)
    {
        if (elem is not { ValueKind: JsonValueKind.Object } obj)
            return null;

        string display = obj.TryGetProperty("displayString", out var d) ? (d.GetString() ?? string.Empty) : string.Empty;
        string? qualifiedType = obj.TryGetProperty("qualifiedType", out var qt) ? qt.GetString() : null;
        string? doc = obj.TryGetProperty("documentation", out var docProp) ? docProp.GetString() : null;

        var sb = new StringBuilder();
        sb.Append("```maho\n").Append(display);
        bool showFirstClassType = showFunctionRuntimeType &&
            !string.IsNullOrWhiteSpace(qualifiedType) &&
            !string.Equals(qualifiedType, display, StringComparison.Ordinal) &&
            (display.StartsWith("func ", StringComparison.Ordinal) ||
             display.Contains("func(", StringComparison.Ordinal) ||
             (display.Contains("Method<", StringComparison.Ordinal) && !display.Contains(qualifiedType, StringComparison.Ordinal)));
        if (showFirstClassType)
            sb.Append("\n(type) ").Append(qualifiedType);
        sb.Append("\n```");
        if (!string.IsNullOrWhiteSpace(doc))
            sb.Append("\n\n").Append(doc);

        var res = new JsonObject
        {
            ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = sb.ToString() }
        };
        if (obj.TryGetProperty("span", out var span))
            res["range"] = ToLspRange(span, docText);
        return res;
    }

    /// <summary>Converts a compiler definition JSON payload into an LSP <c>Location</c> object.</summary>
    private JsonObject? ConvertDefinition(JsonElement? elem)
    {
        if (elem is not { ValueKind: JsonValueKind.Object } obj ||
            !obj.TryGetProperty("filePath", out var fp) ||
            fp.GetString() is not { } path)
            return null;

        var spanProp = obj.TryGetProperty("selectionSpan", out var sel) ? sel : obj.GetProperty("span");
        return new JsonObject
        {
            ["uri"] = PathToUri(path),
            ["range"] = ToLspRange(spanProp, useUtf16Positions ? GetDocumentText(path) : null)
        };
    }

    /// <summary>Converts a compiler references JSON array into an array of LSP <c>Location</c> objects.</summary>
    private JsonArray ConvertReferences(JsonElement? elem, Dictionary<string, string?>? textCache = null)
    {
        var list = new JsonArray();
        if (elem is not { ValueKind: JsonValueKind.Array } arr)
            return list;

        if (useUtf16Positions)
            textCache ??= new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in arr.EnumerateArray())
        {
            if (item.TryGetProperty("filePath", out var fp) && fp.GetString() is { } path && item.TryGetProperty("span", out var span))
                list.Add((JsonNode)new JsonObject { ["uri"] = PathToUri(path), ["range"] = ToLspRange(span, useUtf16Positions ? GetDocumentText(path, textCache) : null) });
        }
        return list;
    }

    /// <summary>Converts a compiler references JSON array into an LSP <c>WorkspaceEdit</c> replacing each unique span with <paramref name="newName"/>.</summary>
    private JsonObject ConvertRenameToWorkspaceEdit(JsonElement? elem, string newName)
    {
        var changes = new JsonObject();
        if (elem is not { ValueKind: JsonValueKind.Array } arr)
            return new JsonObject { ["changes"] = changes };

        var textCache = useUtf16Positions ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) : null;
        var seen = new HashSet<(string Uri, int Start, int Length)>();
        foreach (var item in arr.EnumerateArray())
        {
            if (!item.TryGetProperty("filePath", out var fp) || fp.GetString() is not { } path || !item.TryGetProperty("span", out var span))
                continue;
            string uri = PathToUri(path);
            int start = span.TryGetProperty("start", out var sp) ? sp.GetInt32() : -1;
            int length = span.TryGetProperty("length", out var lp) ? lp.GetInt32() : -1;
            if (!seen.Add((uri, start, length)))
                continue;

            if (changes[uri] is not JsonArray edits)
            {
                edits = new JsonArray();
                changes[uri] = edits;
            }
            edits.Add((JsonNode)new JsonObject
            {
                ["range"] = ToLspRange(span, useUtf16Positions ? GetDocumentText(path, textCache) : null),
                ["newText"] = newName
            });
        }

        return new JsonObject { ["changes"] = changes };
    }

    /// <summary>Converts a compiler CodeLens JSON array into LSP <c>CodeLens</c> items bound to <c>maho.showReferences</c>.</summary>
    private JsonArray ConvertCodeLenses(string documentPath, JsonElement? elem)
    {
        var list = new JsonArray();
        if (elem is not { ValueKind: JsonValueKind.Array } arr)
            return list;

        string docUri = PathToUri(documentPath);
        var textCache = useUtf16Positions ? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) : null;
        string? docText = useUtf16Positions ? GetDocumentText(documentPath, textCache) : null;

        foreach (var item in arr.EnumerateArray())
        {
            if (!item.TryGetProperty("span", out var span) ||
                !item.TryGetProperty("title", out var titleProp) ||
                titleProp.GetString() is not { } title)
                continue;

            var targetSpan = item.TryGetProperty("targetSpan", out var ts) ? ts : span;
            var targetStart = targetSpan.GetProperty("startLocation");
            int targetLine0 = Math.Max(0, targetStart.GetProperty("line").GetInt32() - 1);
            int targetCol0 = Math.Max(0, targetStart.GetProperty("column").GetInt32() - 1);
            if (docText is not null)
                targetCol0 = Utf8ColToUtf16Col(docText, targetLine0, targetCol0);
            var targetPos = new JsonObject
            {
                ["line"] = targetLine0,
                ["character"] = targetCol0
            };

            JsonArray locations = item.TryGetProperty("locations", out var locs)
                ? ConvertReferences(locs, textCache)
                : new JsonArray();

            list.Add((JsonNode)new JsonObject
            {
                ["range"] = ToLspRange(span, docText),
                ["command"] = new JsonObject
                {
                    ["title"] = title,
                    ["command"] = "maho.showReferences",
                    ["arguments"] = new JsonArray { (JsonNode)JsonValue.Create(docUri), (JsonNode)targetPos, (JsonNode)locations }
                }
            });
        }

        return list;
    }

    /// <summary>Converts a compiler document-symbol JSON array into LSP <c>DocumentSymbol</c> objects.</summary>
    private static JsonArray ConvertDocumentSymbols(JsonElement? elem, string? docText = null)
    {
        var list = new JsonArray();
        if (elem is not { ValueKind: JsonValueKind.Array } arr)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            if (ConvertOneDocumentSymbol(item, docText) is { } sym)
                list.Add((JsonNode)sym);
        }
        return list;
    }

    /// <summary>Converts a single compiler document-symbol JSON entry and its children into an LSP <c>DocumentSymbol</c>.</summary>
    private static JsonObject? ConvertOneDocumentSymbol(JsonElement item, string? docText = null)
    {
        string name = item.TryGetProperty("name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;
        JsonArray? children = item.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array
            ? ConvertDocumentSymbols(ch, docText)
            : null;
        if (string.IsNullOrWhiteSpace(name))
        {
            if (children is not { Count: > 0 })
                return null;
            name = "<unnamed>";
        }

        string kindStr = item.TryGetProperty("kind", out var k) ? (k.GetString() ?? "variable") : "variable";
        string? detail = item.TryGetProperty("detail", out var det) ? det.GetString() : null;
        if (!item.TryGetProperty("span", out var spanElem) || spanElem.ValueKind != JsonValueKind.Object)
            return null;

        var selElem = item.TryGetProperty("selectionSpan", out var sel) && sel.ValueKind == JsonValueKind.Object ? sel : spanElem;
        var range = ToLspRange(spanElem, docText);
        var selRange = IsSpanContainedIn(selElem, spanElem) ? ToLspRange(selElem, docText) : range.DeepClone();

        int lspKind = kindStr switch
        {
            "namespace" => 3,
            "class" => 5,
            "method" => 6,
            "property" => 7,
            "field" => 8,
            "enum" => 10,
            "trait" or "interface" => 11,
            "function" or "macro" => 12,
            "variable" => 13,
            "constant" => 14,
            "enumMember" => 22,
            "struct" or "union" => 23,
            _ => 13
        };

        var obj = new JsonObject
        {
            ["name"] = name,
            ["kind"] = lspKind,
            ["range"] = range,
            ["selectionRange"] = selRange
        };
        if (!string.IsNullOrEmpty(detail))
            obj["detail"] = detail;
        if (children is not null)
            obj["children"] = children;
        return obj;
    }

    /// <summary>Converts a compiler completion JSON array into LSP <c>CompletionItem</c> objects.</summary>
    private static JsonArray ConvertCompletions(JsonElement? elem)
    {
        var list = new JsonArray();
        if (elem is not { ValueKind: JsonValueKind.Array } arr)
            return list;

        foreach (var item in arr.EnumerateArray())
        {
            string label = item.TryGetProperty("label", out var l) ? (l.GetString() ?? string.Empty) : string.Empty;
            string kindStr = item.TryGetProperty("kind", out var k) ? (k.GetString() ?? "text") : "text";
            string? detail = item.TryGetProperty("detail", out var det) ? det.GetString() : null;
            string? documentation = item.TryGetProperty("documentation", out var docProp) ? docProp.GetString() : null;
            string? insertText = item.TryGetProperty("insertText", out var ins) ? ins.GetString() : null;
            string? sortText = item.TryGetProperty("sortText", out var st) ? st.GetString() : null;

            int lspKind = kindStr switch
            {
                "method" => 2,
                "function" => 3,
                "constructor" => 4,
                "field" => 5,
                "variable" => 6,
                "class" or "type" => 7,
                "trait" or "interface" => 8,
                "namespace" or "module" => 9,
                "property" => 10,
                "enum" => 13,
                "keyword" => 14,
                "macro" => 15,
                "enumMember" => 20,
                "constant" => 21,
                "struct" or "union" => 22,
                "typeParameter" => 25,
                _ => 6
            };

            string sortTier = kindStr switch
            {
                "variable" => "0",
                "keyword" when label == "this" => "0",
                "field" or "property" => "1",
                "method" => "2",
                "function" or "constructor" => "3",
                "constant" or "macro" => "4",
                "enumMember" => "5",
                "typeParameter" or "type" or "class" or "struct" or "union" or "trait" or "interface" or "enum" => "6",
                "namespace" or "module" => "7",
                "keyword" => "8",
                _ => "9"
            };

            var entry = new JsonObject
            {
                ["label"] = label,
                ["kind"] = lspKind,
                ["sortText"] = !string.IsNullOrEmpty(sortText) ? sortText : $"{sortTier}_{label}"
            };
            if (!string.IsNullOrEmpty(detail))
                entry["detail"] = detail;
            if (!string.IsNullOrEmpty(documentation))
                entry["documentation"] = documentation;
            if (!string.IsNullOrEmpty(insertText))
                entry["insertText"] = insertText;

            list.Add((JsonNode)entry);
        }
        return list;
    }

    /// <summary>Converts a compiler signature-help JSON payload into an LSP <c>SignatureHelp</c> object.</summary>
    private static JsonObject? ConvertSignatureHelp(JsonElement? elem)
    {
        if (elem is not { ValueKind: JsonValueKind.Object } obj)
            return null;

        var sigs = new JsonArray();
        if (obj.TryGetProperty("signatures", out var sigArr) && sigArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var sig in sigArr.EnumerateArray())
            {
                string label = sig.TryGetProperty("label", out var l) ? (l.GetString() ?? string.Empty) : string.Empty;
                var paramList = new JsonArray();
                if (sig.TryGetProperty("parameters", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pArr.EnumerateArray())
                    {
                        paramList.Add((JsonNode)new JsonObject { ["label"] = p.TryGetProperty("label", out var pl) ? (pl.GetString() ?? string.Empty) : string.Empty });
                    }
                }
                sigs.Add((JsonNode)new JsonObject { ["label"] = label, ["parameters"] = paramList });
            }
        }

        int activeSignature = obj.TryGetProperty("activeSignature", out var aSig) ? aSig.GetInt32() : 0;
        int activeParameter = obj.TryGetProperty("activeParameter", out var aPar) ? aPar.GetInt32() : 0;
        return new JsonObject { ["signatures"] = sigs, ["activeSignature"] = activeSignature, ["activeParameter"] = activeParameter };
    }
}

