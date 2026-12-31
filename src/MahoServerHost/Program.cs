using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    private sealed record CachedMetadataEntry(Compilation Compilation, byte[] Bytes, string ModuleName, long WatchGeneration);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedCompilationEntry> CompilationCache = new(System.StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedMetadataEntry> MetadataCache = new(System.StringComparer.Ordinal);
    private static readonly ServerWatchManager WatchManager = new();

    private static Compilation? TryGetReusableCompilation(string cacheKey, long watchGen, CompilationOptions options)
    {
        if (CompilationCache.TryGetValue(cacheKey, out var entry) &&
            entry.WatchGeneration == watchGen &&
            !entry.Compilation.Options.RequiresReanalysis(options))
        {
            return entry.Compilation;
        }
        return null;
    }

    private static void StoreCompilation(string cacheKey, Compilation compilation, long watchGen)
    {
        if (CompilationCache.TryGetValue(cacheKey, out var prev) &&
            (!ReferenceEquals(prev.Compilation, compilation) || prev.WatchGeneration != watchGen))
        {
            MetadataCache.TryRemove(cacheKey, out _);
        }
        CompilationCache[cacheKey] = new CachedCompilationEntry(compilation, watchGen);
    }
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

        // Enforce a single live daemon per pipe name at the OS level so concurrent clients
        // can never overwrite each other's Unix socket or leak orphaned daemons.
        FileStream? instanceLock = null;
        if (!oneShot)
        {
            string lockPath = CompilerServerRegistry.GetLockFilePath(pipeName);
            try
            {
                instanceLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return 0;
            }
        }

        var identity = CompilerIdentity.ForVersion(version);
        string normVersion = identity.Version;

        using var _lock = instanceLock;
        using var shutdown = new CancellationTokenSource();
        var connections = new List<Task>();
        DateTimeOffset lastActivityUtc = DateTimeOffset.UtcNow;
        bool hadConnections = false;

        string? binaryPath = null;
        long binTicks = 0;
        try
        {
            string? processPath = Environment.ProcessPath;
            string? resolved = null;
            if (!string.IsNullOrEmpty(processPath) &&
                Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string asmPath = Path.Combine(AppContext.BaseDirectory, "maho-server.dll");
                if (File.Exists(asmPath))
                    resolved = Path.GetFullPath(asmPath);
            }
            else if (!string.IsNullOrEmpty(processPath) && File.Exists(processPath))
            {
                resolved = Path.GetFullPath(processPath);
            }

            if (resolved is not null)
            {
                binaryPath = resolved;
                binTicks = File.GetLastWriteTimeUtc(resolved).Ticks;
            }
        }
        catch { }
        CompilerServerRegistry.Register(new CompilerServerRegistration(pipeName, identity.Version, identity.Fingerprint, binTicks, binaryPath, Environment.ProcessId));

        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                connections.RemoveAll(c => c.IsCompleted);
                if (hadConnections && connections.Count == 0)
                    lastActivityUtc = DateTimeOffset.UtcNow;
                hadConnections = connections.Count > 0;

                // Check idle timeout (suppressed while any watch subscriber or request connection is active)
                if (idleTimeout is { } timeout && connections.Count == 0 && WatchManager.ActiveSubscriberCount == 0)
                {
                    if (DateTimeOffset.UtcNow - lastActivityUtc >= timeout)
                        return 0;
                }

                CancellationTokenSource acceptCts;
                if (idleTimeout is { } t && connections.Count == 0 && WatchManager.ActiveSubscriberCount == 0)
                {
                    TimeSpan remaining = (lastActivityUtc + t) - DateTimeOffset.UtcNow;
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

                    if (connections.Count == 0 && WatchManager.ActiveSubscriberCount == 0)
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
            CompilerServerRegistry.UnregisterIfOwned(pipeName, Environment.ProcessId);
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
                        writer.WriteLine(JsonSerializer.Serialize(controlResponse, MahoServerJsonContext.Default.CompilerServerControlResponse));
                        shutdown.Cancel();
                        return;
                    }

                    if (string.Equals(method, "watch/subscribe", StringComparison.Ordinal))
                    {
                        WatchManager.HandleSubscriptionAsync(reader, writer, line, shutdown.Token).GetAwaiter().GetResult();
                        return;
                    }

                    if (method != null && (method.StartsWith("textDocument/", StringComparison.Ordinal) ||
                                           string.Equals(method, "tooling/analyze", StringComparison.Ordinal)))
                    {
                        HandleToolingQuery(line, method, writer);
                        return;
                    }
                }

                var request = JsonSerializer.Deserialize(line, MahoServerJsonContext.Default.CompilerServerRequest);

                if (request is null)
                    return;

                long serverStart = request.Options.Profile ? Stopwatch.GetTimestamp() : 0;
                int gen0Start = request.Options.Profile ? GC.CollectionCount(0) : 0;
                int gen1Start = request.Options.Profile ? GC.CollectionCount(1) : 0;
                int gen2Start = request.Options.Profile ? GC.CollectionCount(2) : 0;
                var compilationOptions = BuildCompilationOptions(request.Options, request.ModuleName);

                string cacheKey = GetCacheKey(request.Options, request.ProjectName, request.SourcePaths);
                long watchGen = WatchManager.UpdateAndGetCacheGeneration(cacheKey, request.WatchPaths);

                long refStart = request.Options.Profile ? Stopwatch.GetTimestamp() : 0;
                var resolvedRefs = ResolveModuleReferences(
                    request.Options.ModuleReferences,
                    sourceOverrides: null,
                    cacheKey: cacheKey);
                long refResolutionTicks = request.Options.Profile ? Stopwatch.GetElapsedTime(refStart).Ticks : 0;

                compilationOptions = ApplyResolvedEdgeMetadata(compilationOptions, resolvedRefs);

                Compilation? cachedComp = resolvedRefs.Errors.Count == 0
                    ? TryGetReusableCompilation(cacheKey, watchGen, compilationOptions)
                    : null;

                var compilation = MahoCompiler.AnalyzeFiles(
                    request.SourcePaths,
                    request.RootDirectory,
                    compilationOptions,
                    request.ProjectName,
                    referencedCompilations: resolvedRefs.Compilations,
                    cachedCompilation: cachedComp);

                StoreCompilation(cacheKey, compilation, watchGen);

                var filesList = new List<CompilerServerFileResult>();
                foreach (string errMsg in resolvedRefs.Errors)
                    filesList.Add(new CompilerServerFileResult(request.SourcePaths.Length > 0 ? request.SourcePaths[0] : cacheKey, [], errMsg, false));

                var backendReq = request.BackendOptions;
                bool wantsPlugin = backendReq is not null &&
                                   backendReq.Mode != CompilerBackendMode.Cli &&
                                   !string.IsNullOrWhiteSpace(backendReq.PluginPath) &&
                                   !string.IsNullOrWhiteSpace(backendReq.OutputPath);
                bool wantsEmit = wantsPlugin ||
                                 !string.IsNullOrWhiteSpace(request.EmitMetaPath) ||
                                 !string.IsNullOrWhiteSpace(request.EmitIlPath);
                long emitLoweringTicks = 0;
                long emitCodegenTicks = 0;
                bool hasLoweringErrors = false;
                var emitStages = request.Options.Profile ? new List<CompilerStageTiming>() : null;
                if (wantsEmit && !compilation.HasErrors && resolvedRefs.Errors.Count == 0)
                {
                    try
                    {
                        string projName = request.ProjectName ?? compilation.ProjectName;
                        var emitOpts = ResolveEishoEmitOptions(request.EmitOptions);
                        bool emitIlText = !string.IsNullOrWhiteSpace(request.EmitIlPath);

                        var lowered = Lowering.Lowerer.Lower(compilation, emitOpts, emitIlText);
                        emitLoweringTicks += lowered.TotalTicks;
                        if (lowered.Diagnostics.Count > 0)
                        {
                            var fallbackPath = request.SourcePaths.Length > 0 ? request.SourcePaths[0] : cacheKey;
                            foreach (var group in lowered.Diagnostics.GroupBy(d => string.IsNullOrWhiteSpace(d.SourcePath) ? fallbackPath : d.SourcePath))
                            {
                                var wireDiags = group.Select(DiagnosticWireMapper.ToWireDiagnostic).ToArray();
                                if (wireDiags.Any(d => d.Severity == CompilerDiagnosticSeverity.Error))
                                    hasLoweringErrors = true;
                                filesList.Add(new CompilerServerFileResult(group.Key, wireDiags, null, false));
                            }
                        }
                        if (emitStages is not null)
                        {
                            if (lowered.MetadataLowerTicks > 0) emitStages.Add(new CompilerStageTiming("Lowering.Metadata", lowered.MetadataLowerTicks, "lowering", lowered.MetadataLowerAllocBytes));
                            if (lowered.IlLowerTicks > 0) emitStages.Add(new CompilerStageTiming("Lowering.Il", lowered.IlLowerTicks, "lowering", lowered.IlLowerAllocBytes));
                            if (lowered.BuildMetadataTicks > 0) emitStages.Add(new CompilerStageTiming("Lowering.BuildMetadata", lowered.BuildMetadataTicks, "lowering", lowered.BuildMetadataAllocBytes));
                            if (lowered.FormatIlTextTicks > 0) emitStages.Add(new CompilerStageTiming("Lowering.FormatIlText", lowered.FormatIlTextTicks, "lowering", lowered.FormatIlTextAllocBytes));
                            if (lowered.BuildDebugTicks > 0) emitStages.Add(new CompilerStageTiming("Lowering.BuildDebug", lowered.BuildDebugTicks, "lowering", lowered.BuildDebugAllocBytes));
                        }
                        if (!hasLoweringErrors)
                        {
                        MetadataCache[cacheKey] = new CachedMetadataEntry(compilation, lowered.MetadataBytes, compilation.ModuleName ?? string.Empty, watchGen);

                        long writeAllocStart = emitStages is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
                        long writeStart = emitStages is not null ? Stopwatch.GetTimestamp() : 0;
                        if (!string.IsNullOrWhiteSpace(request.EmitMetaPath))
                            WriteEmitArtifact(request.EmitMetaPath, projName, EishoCodec.EishoFormat.MetadataExtension, lowered.MetadataBytes);
                        if (emitIlText && lowered.IlText is not null)
                            WriteEmitArtifact(request.EmitIlPath!, projName, EishoCodec.EishoFormat.IlExtension, Encoding.UTF8.GetBytes(lowered.IlText));
                        if (emitStages is not null)
                        {
                            long writeTicks = Stopwatch.GetElapsedTime(writeStart).Ticks;
                            long writeAlloc = GC.GetAllocatedBytesForCurrentThread() - writeAllocStart;
                            if (writeTicks > 0)
                            {
                                emitLoweringTicks += writeTicks;
                                emitStages.Add(new CompilerStageTiming("Lowering.WriteArtifacts", writeTicks, "lowering", writeAlloc));
                            }
                        }

                        if (wantsPlugin && backendReq is not null)
                        {
                            // Pass already-cached dependency .eim byte buffers directly from memory (zero disk reads).
                            long depsAllocStart = emitStages is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
                            long depsStart = emitStages is not null ? Stopwatch.GetTimestamp() : 0;
                            var depBuffers = new List<(string Name, byte[]? Bytes, string? Path)>();
                            var seenDepMods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            CollectInMemoryDependencies(request.Options.ModuleReferences, emitOpts, depBuffers, seenDepMods);
                            long depsTicks = emitStages is not null ? Stopwatch.GetElapsedTime(depsStart).Ticks : 0;
                            long depsAlloc = emitStages is not null ? GC.GetAllocatedBytesForCurrentThread() - depsAllocStart : 0;

                            var effectiveBackendOpts = backendReq with
                            {
                                SearchPath = backendReq.SearchPath ?? request.EmitMetaPath
                            };

                            long pluginAllocStart = emitStages is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
                            long pluginStart = Stopwatch.GetTimestamp();
                            var pluginRes = BackendPluginHost.Compile(
                                backendReq.PluginPath!,
                                lowered.MetadataBytes,
                                depBuffers,
                                request.Options.Defines,
                                effectiveBackendOpts);
                            long pluginWallTicks = Stopwatch.GetElapsedTime(pluginStart).Ticks;
                            long pluginAlloc = emitStages is not null ? GC.GetAllocatedBytesForCurrentThread() - pluginAllocStart : 0;
                            emitCodegenTicks += depsTicks + pluginWallTicks;
                            if (emitStages is not null)
                            {
                                if (depsTicks > 0) emitStages.Add(new CompilerStageTiming("Backend.CollectDeps", depsTicks, "codegen", depsAlloc));
                                if (pluginRes.LoweringTicks > 0) emitStages.Add(new CompilerStageTiming("Backend.Lowering", pluginRes.LoweringTicks, "codegen"));
                                if (pluginRes.BackendOptTicks > 0) emitStages.Add(new CompilerStageTiming("Backend.Optimize", pluginRes.BackendOptTicks, "codegen"));
                                if (pluginRes.CodegenTicks > 0) emitStages.Add(new CompilerStageTiming("Backend.Codegen", pluginRes.CodegenTicks, "codegen"));
                                long overheadTicks = pluginWallTicks - (pluginRes.LoweringTicks + pluginRes.BackendOptTicks + pluginRes.CodegenTicks);
                                if (overheadTicks > 0) emitStages.Add(new CompilerStageTiming("Backend.Overhead", overheadTicks, "codegen", pluginAlloc));
                            }

                            foreach (var d in pluginRes.Diagnostics)
                            {
                                if (d.Severity >= 2)
                                {
                                    filesList.Add(new CompilerServerFileResult(
                                        request.SourcePaths.Length > 0 ? request.SourcePaths[0] : cacheKey,
                                        [],
                                        $"{d.Code}: {d.Message}{(string.IsNullOrEmpty(d.Context) ? "" : $" [{d.Context}]")}",
                                        false));
                                }
                            }
                            if (!pluginRes.Success && !pluginRes.Diagnostics.Any(d => d.Severity >= 2))
                            {
                                filesList.Add(new CompilerServerFileResult(
                                    request.SourcePaths.Length > 0 ? request.SourcePaths[0] : cacheKey,
                                    [],
                                    $"Backend plugin failed with status code {pluginRes.StatusCode}.",
                                    false));
                            }
                        }
                        }
                    }
                    catch (Exception emitEx)
                    {
                        filesList.Add(new CompilerServerFileResult(
                            request.SourcePaths.Length > 0 ? request.SourcePaths[0] : cacheKey,
                            [],
                            $"Failed to emit output: {emitEx.Message}",
                            false));
                    }
                }

                filesList.InsertRange(0, BuildFileResults(compilation));

                bool cacheHit = ReferenceEquals(compilation, cachedComp) && resolvedRefs.Errors.Count == 0;
                CompilerProfileReport? profileReport = null;
                if (request.Options.Profile)
                {
                    long serverTotalTicks = Stopwatch.GetElapsedTime(serverStart).Ticks;
                    int gen0 = Math.Max(0, GC.CollectionCount(0) - gen0Start);
                    int gen1 = Math.Max(0, GC.CollectionCount(1) - gen1Start);
                    int gen2 = Math.Max(0, GC.CollectionCount(2) - gen2Start);
                    if (cacheHit)
                    {
                        long hitAlloc = 0;
                        if (emitStages is { Count: > 0 })
                        {
                            foreach (var es in emitStages)
                                hitAlloc += es.AllocatedBytes;
                        }
                        profileReport = new CompilerProfileReport(
                            FileIOTicks: 0,
                            LexingTicks: 0,
                            ParsingTicks: 0,
                            SyntaxTicks: 0,
                            SemanticTicks: 0,
                            LoweringTicks: emitLoweringTicks,
                            CodeGenTicks: emitCodegenTicks,
                            ServerTotalTicks: serverTotalTicks,
                            RefResolutionTicks: refResolutionTicks,
                            IpcConnectTicks: 0,
                            IpcRoundTripTicks: 0,
                            ResultPipeTicks: 0,
                            CacheHit: true,
                            Stages: emitStages is { Count: > 0 } ? emitStages.ToArray() : [],
                            AllocatedBytes: hitAlloc,
                            Gen0Collections: gen0,
                            Gen1Collections: gen1,
                            Gen2Collections: gen2);
                    }
                    else
                    {
                        var timers = compilation.PhaseTimers;
                        var stageList = new List<CompilerStageTiming>((timers.Stages?.Count ?? 0) + (emitStages?.Count ?? 0));
                        long projectAlloc = 0;
                        if (timers.Stages is { Count: > 0 })
                        {
                            foreach (var s in timers.Stages)
                            {
                                stageList.Add(new CompilerStageTiming(s.Name, s.Elapsed.Ticks, s.Category, s.AllocatedBytes));
                                // Sum only non-overlapping top-level categories (decl/ownership are sub-stages of passes).
                                if (s.Category is "io" or "syntax" or "macro" or "semantic")
                                    projectAlloc += s.AllocatedBytes;
                            }
                        }
                        if (emitStages is { Count: > 0 })
                        {
                            foreach (var es in emitStages)
                            {
                                stageList.Add(es);
                                projectAlloc += es.AllocatedBytes;
                            }
                        }
                        profileReport = new CompilerProfileReport(
                            FileIOTicks: (timers.FileIO ?? TimeSpan.Zero).Ticks,
                            LexingTicks: (timers.Lexing ?? TimeSpan.Zero).Ticks,
                            ParsingTicks: (timers.Parsing ?? TimeSpan.Zero).Ticks,
                            SyntaxTicks: timers.Syntax.Ticks,
                            SemanticTicks: timers.SemanticAnalysis.Ticks,
                            LoweringTicks: timers.Lowering.Ticks + emitLoweringTicks,
                            CodeGenTicks: (timers.CodeGen ?? TimeSpan.Zero).Ticks + emitCodegenTicks,
                            ServerTotalTicks: serverTotalTicks,
                            RefResolutionTicks: refResolutionTicks,
                            IpcConnectTicks: 0,
                            IpcRoundTripTicks: 0,
                            ResultPipeTicks: 0,
                            CacheHit: false,
                            Stages: stageList.ToArray(),
                            AllocatedBytes: projectAlloc,
                            Gen0Collections: gen0,
                            Gen1Collections: gen1,
                            Gen2Collections: gen2);
                    }
                }

                bool anyErrors = compilation.HasErrors || resolvedRefs.Errors.Count > 0 || hasLoweringErrors;
                var response = new CompilerServerResponse(
                    request.ProjectName ?? compilation.ProjectName,
                    filesList.ToArray(),
                    compilation.EntryFile,
                    cacheHit ? 0 : compilation.Elapsed.Ticks,
                    anyErrors,
                    !request.CheckOnly && !anyErrors,
                    identity.Version,
                    identity.Fingerprint,
                    cacheKey,
                    profileReport);

                writer.WriteLine(JsonSerializer.Serialize(response, MahoServerJsonContext.Default.CompilerServerResponse));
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

                writer.WriteLine(JsonSerializer.Serialize(errResponse, MahoServerJsonContext.Default.CompilerServerResponse));
                Console.Error.WriteLine($"{FormatError("error", useColors)}: connection error: {ex.Message}");
            }
        }
    }

    /// <summary>Resolves protocol <see cref="CompilerEmitOptions"/> into <see cref="EishoCodec.EishoEmitOptions"/>.</summary>
    private static EishoCodec.EishoEmitOptions ResolveEishoEmitOptions(CompilerEmitOptions? dto)
    {
        if (dto is null)
            return EishoCodec.EishoEmitOptions.Dev;

        var opts = (dto.Preset?.Trim().ToLowerInvariant()) switch
        {
            "minimal" => EishoCodec.EishoEmitOptions.Minimal,
            "aot-reflect" or "aotreflect" => EishoCodec.EishoEmitOptions.AotReflect,
            "aot-jit" or "aotjit" => EishoCodec.EishoEmitOptions.AotJit,
            "portable" => EishoCodec.EishoEmitOptions.Portable,
            "dev" => EishoCodec.EishoEmitOptions.Dev,
            _ => EishoCodec.EishoEmitOptions.Dev
        };

        var emitMode = dto.EmitMode?.Trim().ToLowerInvariant() switch
        {
            "native" => EishoCodec.EishoEmitMode.Native,
            "split" => EishoCodec.EishoEmitMode.Split,
            _ => opts.EmitMode
        };

        static EishoCodec.EishoFilterScope ParseFilter(string? s, EishoCodec.EishoFilterScope fallback) =>
            s?.Trim().ToLowerInvariant() switch
            {
                "none" => EishoCodec.EishoFilterScope.None,
                "exported" => EishoCodec.EishoFilterScope.Exported,
                "all" => EishoCodec.EishoFilterScope.All,
                _ => fallback
            };

        var visibility = dto.Visibility?.Trim().ToLowerInvariant() switch
        {
            "public" => EishoCodec.EishoVisibilityScope.Public,
            "exported" => EishoCodec.EishoVisibilityScope.Exported,
            "all" => EishoCodec.EishoVisibilityScope.All,
            _ => opts.Visibility
        };

        var attrs = dto.Attributes?.Trim().ToLowerInvariant() switch
        {
            "none" => EishoCodec.EishoAttributeScope.None,
            "runtime" => EishoCodec.EishoAttributeScope.Runtime,
            "all" => EishoCodec.EishoAttributeScope.All,
            _ => opts.Attributes
        };

        var debug = dto.DebugLevel?.Trim().ToLowerInvariant() switch
        {
            "none" => EishoCodec.EishoDebugLevel.None,
            "lines" => EishoCodec.EishoDebugLevel.Lines,
            "full" => EishoCodec.EishoDebugLevel.Full,
            _ => opts.DebugLevel
        };

        var compression = dto.Compression?.Trim().ToLowerInvariant() switch
        {
            "none" => EishoCodec.EishoCompression.None,
            "lz4" => EishoCodec.EishoCompression.Lz4,
            "zstd" => EishoCodec.EishoCompression.Zstd,
            _ => opts.Compression
        };

        bool embedIl = dto.EmbedIl ?? opts.EmbedIl;
        return opts with
        {
            EmitMode = emitMode,
            EmbedMeta = (dto.EmbedMeta ?? opts.EmbedMeta) || embedIl,
            EmbedIl = embedIl,
            EmbedDebug = dto.EmbedDebug ?? opts.EmbedDebug,
            SplitDebug = dto.SplitDebug ?? opts.SplitDebug,
            SplitExtensions = dto.SplitExtensions ?? opts.SplitExtensions,
            IncludeNamespaceIndex = dto.IncludeNamespaceIndex ?? opts.IncludeNamespaceIndex,
            IncludeLinearizedBases = dto.IncludeLinearizedBases ?? opts.IncludeLinearizedBases,
            IncludeTypeLayouts = dto.IncludeTypeLayouts ?? opts.IncludeTypeLayouts,
            IncludeFieldLayouts = dto.IncludeFieldLayouts ?? opts.IncludeFieldLayouts,
            IncludeVTables = dto.IncludeVTables ?? opts.IncludeVTables,
            IncludeOwnershipSummaries = dto.IncludeOwnershipSummaries ?? opts.IncludeOwnershipSummaries,
            Monomorphs = ParseFilter(dto.Monomorphs, opts.Monomorphs),
            OpenGenerics = ParseFilter(dto.OpenGenerics, opts.OpenGenerics),
            Visibility = visibility,
            IncludeParamNames = dto.IncludeParamNames ?? opts.IncludeParamNames,
            MangledNames = ParseFilter(dto.MangledNames, opts.MangledNames),
            Attributes = attrs,
            IncludeIntrinsics = dto.IncludeIntrinsics ?? opts.IncludeIntrinsics,
            ConstValues = ParseFilter(dto.ConstValues, opts.ConstValues),
            DebugLevel = debug,
            Compression = compression,
            Deterministic = dto.Deterministic ?? opts.Deterministic
        };
    }

    private static void WriteEmitArtifact(string rawPath, string projectName, string defaultExtension, byte[] bytes)
    {
        string target = ResolveEmitTargetPath(rawPath, projectName, defaultExtension);
        string? dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(target, bytes);
    }

    private static string ResolveEmitTargetPath(string rawPath, string projectName, string defaultExtension)
    {
        string full = Path.GetFullPath(rawPath);
        bool looksLikeDir = Directory.Exists(full)
            || rawPath.EndsWith(Path.DirectorySeparatorChar)
            || rawPath.EndsWith(Path.AltDirectorySeparatorChar)
            || rawPath is "." or ".."
            || string.IsNullOrEmpty(Path.GetExtension(full));

        if (looksLikeDir)
        {
            string safeName = string.IsNullOrWhiteSpace(projectName) ? "module" : projectName;
            return Path.Combine(full, safeName + defaultExtension);
        }
        return full;
    }

    /// <summary>Collects transitive dependency <c>.eim</c> buffers directly from in-memory server caches.</summary>
    private static void CollectInMemoryDependencies(
        IReadOnlyList<CompilerModuleReference> refs,
        EishoCodec.EishoEmitOptions emitOpts,
        List<(string Name, byte[]? Bytes, string? Path)> dest,
        HashSet<string> seen)
    {
        for (int i = 0; i < refs.Count; i++)
        {
            var r = refs[i];
            if (r.Kind == CompilerReferenceKind.CachedCompilation)
            {
                string key = r.IdentifierOrPath;
                if (!seen.Add(key))
                    continue;
                if (CompilationCache.TryGetValue(key, out var compEntry))
                {
                    if (MetadataCache.TryGetValue(key, out var metaEntry) &&
                        metaEntry.WatchGeneration == compEntry.WatchGeneration &&
                        ReferenceEquals(metaEntry.Compilation, compEntry.Compilation))
                    {
                        dest.Add((metaEntry.ModuleName, metaEntry.Bytes, null));
                    }
                    else
                    {
                        var lowered = Maho.Lowering.Lowerer.Lower(compEntry.Compilation, emitOpts, emitIlText: false);
                        MetadataCache[key] = new CachedMetadataEntry(compEntry.Compilation, lowered.MetadataBytes, compEntry.Compilation.ModuleName ?? string.Empty, compEntry.WatchGeneration);
                        dest.Add((compEntry.Compilation.ModuleName ?? string.Empty, lowered.MetadataBytes, null));
                    }
                }
            }
            else if (r.Kind is CompilerReferenceKind.NativeMetadata or CompilerReferenceKind.ProtocolMetadata)
            {
                string p = r.IdentifierOrPath;
                if (!string.IsNullOrWhiteSpace(p) && seen.Add(p))
                    dest.Add((Path.GetFileNameWithoutExtension(p), null, p));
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
        GlobalUnsafeEnabled = opts.GlobalUnsafeEnabled,
        OutputType = opts.OutputType,
        Optimization = opts.Optimization,
        Defines = opts.Defines,
        TargetOS = ParseTargetOS(opts.TargetOS),
        TargetArch = ParseTargetArch(opts.TargetArch),
        RootDirectory = opts.RootDirectory,
        ModuleName = string.IsNullOrWhiteSpace(moduleName) ? null : moduleName,
        ModuleVersion = string.IsNullOrWhiteSpace(opts.ModuleVersion) ? null : opts.ModuleVersion,
        ReferencedProjects = opts.ReferencedProjects,
        GlobalAliases = opts.GlobalAliases,
        ProjectFilePath = opts.ProjectFilePath,
        MacroRecursionLimit = opts.MacroRecursionLimit,
        Profile = opts.Profile
    };

    private static TargetOS ParseTargetOS(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "linux" => TargetOS.Linux,
        "windows" or "win" => TargetOS.Windows,
        "macos" or "darwin" or "osx" => TargetOS.MacOS,
        _ => TargetOS.Host
    };

    private static TargetArch ParseTargetArch(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "x64" or "x86_64" or "amd64" => TargetArch.X64,
        "arm64" or "aarch64" => TargetArch.Arm64,
        _ => TargetArch.Host
    };

    private sealed record ResolvedReferencesResult(
        IReadOnlyList<Compilation> Compilations,
        IReadOnlyList<string?> Aliases,
        IReadOnlyList<bool> Exports,
        IReadOnlyList<string> Errors);

    private static CompilationOptions ApplyResolvedEdgeMetadata(CompilationOptions options, ResolvedReferencesResult resolved) =>
        resolved.Compilations.Count == 0
            ? options
            : options with
            {
                ReferencedAliases = resolved.Aliases,
                ReferencedExports = resolved.Exports
            };

    /// <summary>
    /// Resolves structured <see cref="CompilerModuleReference"/> entries into live <see cref="Compilation"/> instances
    /// from <see cref="CompilationCache"/> or inline <see cref="CompilerModuleInput"/> graphs (with cycle and diamond guards).
    /// </summary>
    private static ResolvedReferencesResult ResolveModuleReferences(
        IReadOnlyList<CompilerModuleReference> references,
        IReadOnlyDictionary<string, string>? sourceOverrides,
        string cacheKey)
    {
        if (references.Count == 0)
            return new ResolvedReferencesResult([], [], [], []);

        var compilations = new List<Compilation>(references.Count);
        var aliases = new List<string?>(references.Count);
        var exports = new List<bool>(references.Count);
        var errors = new List<string>();
        var visiting = new HashSet<string>(System.StringComparer.Ordinal) { cacheKey };
        var compiledInGraph = new Dictionary<string, Compilation>(StringComparer.OrdinalIgnoreCase);

        foreach (var refEntry in references)
        {
            var depComp = ResolveSingleModuleReference(refEntry, sourceOverrides, visiting, compiledInGraph, errors);
            if (depComp is null)
                continue;

            compilations.Add(depComp);
            aliases.Add(refEntry.Alias);
            exports.Add(refEntry.Export);
        }

        return new ResolvedReferencesResult(compilations, aliases, exports, errors);
    }

    private static Compilation? ResolveSingleModuleReference(
        CompilerModuleReference refEntry,
        IReadOnlyDictionary<string, string>? sourceOverrides,
        HashSet<string> visiting,
        Dictionary<string, Compilation> compiledInGraph,
        List<string> errors)
    {
        switch (refEntry.Kind)
        {
            case CompilerReferenceKind.CachedCompilation:
                {
                    if (compiledInGraph.TryGetValue(refEntry.IdentifierOrPath, out var already))
                        return already;

                    long currentGen = WatchManager.UpdateAndGetCacheGeneration(refEntry.IdentifierOrPath, null);
                    if (CompilationCache.TryGetValue(refEntry.IdentifierOrPath, out var cached) && cached.WatchGeneration == currentGen)
                    {
                        compiledInGraph[refEntry.IdentifierOrPath] = cached.Compilation;
                        return cached.Compilation;
                    }

                    if (refEntry.ModuleInput is not null)
                        return ResolveModuleFromInputs(refEntry.ModuleInput, sourceOverrides, visiting, compiledInGraph, errors);

                    errors.Add($"Referenced compilation '{refEntry.IdentifierOrPath}' is missing or stale in maho-server cache.");
                    return null;
                }
            case CompilerReferenceKind.ModuleInputs:
                {
                    if (refEntry.ModuleInput is null)
                    {
                        errors.Add($"Module reference '{refEntry.IdentifierOrPath}' did not include module inputs.");
                        return null;
                    }
                    return ResolveModuleFromInputs(refEntry.ModuleInput, sourceOverrides, visiting, compiledInGraph, errors);
                }
            case CompilerReferenceKind.ProtocolMetadata:
            case CompilerReferenceKind.NativeMetadata:
                {
                    string fullPath = Path.GetFullPath(refEntry.IdentifierOrPath);
                    if (compiledInGraph.TryGetValue(fullPath, out var existingMeta))
                        return existingMeta;

                    string metaCacheKey = "meta:" + fullPath;
                    long metaGen = WatchManager.UpdateAndGetCacheGeneration(metaCacheKey, [fullPath]);
                    if (CompilationCache.TryGetValue(metaCacheKey, out var cachedMeta) && cachedMeta.WatchGeneration == metaGen)
                    {
                        compiledInGraph[fullPath] = cachedMeta.Compilation;
                        return cachedMeta.Compilation;
                    }

                    try
                    {
                        var provider = Maho.Metadata.MetadataReaderRegistry.Default.Open(fullPath);
                        var depSnapshot = compiledInGraph.Values.ToList();
                        var metaComp = Compilation.FromMetadata(provider, depSnapshot);
                        CompilationCache[metaCacheKey] = new CachedCompilationEntry(metaComp, metaGen);
                        compiledInGraph[fullPath] = metaComp;
                        return metaComp;
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or NotSupportedException or InvalidDataException or System.Text.Json.JsonException)
                    {
                        errors.Add(ex.Message);
                        return null;
                    }
                }
            default:
                return null;
        }
    }

    private static Compilation? ResolveModuleFromInputs(
        CompilerModuleInput input,
        IReadOnlyDictionary<string, string>? sourceOverrides,
        HashSet<string> visiting,
        Dictionary<string, Compilation> compiledInGraph,
        List<string> errors)
    {
        if (compiledInGraph.TryGetValue(input.CompilationKey, out var existing))
            return existing;

        if (!visiting.Add(input.CompilationKey))
        {
            errors.Add($"Cyclic module reference detected involving '{input.CompilationKey}'.");
            return null;
        }

        try
        {
            var depComps = new List<Compilation>();
            var depAliases = new List<string?>();
            var depExports = new List<bool>();
            foreach (var subRef in input.Options.ModuleReferences)
            {
                var subComp = ResolveSingleModuleReference(subRef, sourceOverrides, visiting, compiledInGraph, errors);
                if (subComp is not null)
                {
                    depComps.Add(subComp);
                    depAliases.Add(subRef.Alias);
                    depExports.Add(subRef.Export);
                }
            }

            Dictionary<string, string>? modOverrides = FilterOverridesForPaths(sourceOverrides, input.SourcePaths);
            bool hasModOverrides = modOverrides is { Count: > 0 };
            string activeKey = hasModOverrides ? "editor:" + input.CompilationKey : input.CompilationKey;

            var compOpts = BuildCompilationOptions(input.Options, input.ModuleName);
            if (depComps.Count > 0)
            {
                compOpts = compOpts with
                {
                    ReferencedAliases = depAliases,
                    ReferencedExports = depExports
                };
            }

            long watchGen = WatchManager.UpdateAndGetCacheGeneration(input.CompilationKey, input.WatchPaths);
            Compilation? cachedComp = TryGetReusableCompilation(activeKey, watchGen, compOpts);
            if (cachedComp is null && hasModOverrides)
                cachedComp = TryGetReusableCompilation(input.CompilationKey, watchGen, compOpts);

            var comp = MahoCompiler.AnalyzeFiles(
                input.SourcePaths,
                input.RootDirectory,
                compOpts,
                input.ProjectName,
                referencedCompilations: depComps,
                cachedCompilation: cachedComp,
                sourceOverrides: modOverrides);

            StoreCompilation(activeKey, comp, watchGen);
            compiledInGraph[input.CompilationKey] = comp;
            return comp;
        }
        finally
        {
            visiting.Remove(input.CompilationKey);
        }
    }

    private static Dictionary<string, string>? FilterOverridesForPaths(
        IReadOnlyDictionary<string, string>? sourceOverrides,
        string[] sourcePaths)
    {
        if (sourceOverrides is not { Count: > 0 } || sourcePaths.Length == 0)
            return null;

        var set = new HashSet<string>(sourcePaths.Select(Path.GetFullPath), StringComparer.Ordinal);
        Dictionary<string, string>? filtered = null;
        foreach (var (k, v) in sourceOverrides)
        {
            string full = Path.GetFullPath(k);
            if (set.Contains(full))
            {
                filtered ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                filtered[full] = v;
            }
        }
        return filtered;
    }

    /// <summary>Computes the compilation cache key from project file, root directory, project name, or first source path.</summary>
    private static string GetCacheKey(CompilerOptions opts, string? projectName, string[] sourcePaths) =>
        opts.ProjectFilePath ?? opts.RootDirectory ?? projectName ?? (sourcePaths.Length > 0 ? sourcePaths[0] : "default");

    /// <summary>Collects per-file wire diagnostics and file-level analysis errors from <paramref name="compilation"/>.</summary>
    private static List<CompilerServerFileResult> BuildFileResults(Compilation compilation)
    {
        var filesList = compilation.SyntaxTrees.Select(tree => new CompilerServerFileResult(
            tree.FilePath ?? string.Empty,
            tree.Diagnostics.Select(DiagnosticWireMapper.ToWireDiagnostic).ToArray(),
            null,
            false)).ToList();

        foreach (var (path, (errorMsg, isInternal)) in compilation.FileErrors)
            filesList.Add(new CompilerServerFileResult(path, [], errorMsg, isInternal));

        return filesList;
    }

    /// <summary>
    /// Executes an editor tooling or LSP query against a cached or freshly analyzed compilation (including unsaved buffer overrides)
    /// and writes a <see cref="CompilerToolingResponse"/> to <paramref name="writer"/>.
    /// </summary>
    private static void HandleToolingQuery(string rawJson, string method, StreamWriter writer)
    {
        var req = JsonSerializer.Deserialize(rawJson, MahoServerJsonContext.Default.CompilerToolingRequest);
        if (req is null || string.IsNullOrWhiteSpace(req.FilePath))
        {
            writer.WriteLine(JsonSerializer.Serialize(new CompilerToolingResponse(false, Error: "Invalid tooling request."), MahoServerJsonContext.Default.CompilerToolingResponse));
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
            var resolvedRefs = ResolveModuleReferences(
                opts.ModuleReferences,
                sourceOverrides: req.SourceOverrides,
                cacheKey: diskKey);

            compilationOptions = ApplyResolvedEdgeMetadata(compilationOptions, resolvedRefs);

            Compilation? cachedComp = null;
            if (resolvedRefs.Errors.Count == 0)
            {
                cachedComp = TryGetReusableCompilation(activeKey, watchGen, compilationOptions);
                if (cachedComp is null && hasOverrides)
                    cachedComp = TryGetReusableCompilation(diskKey, watchGen, compilationOptions);
            }

            comp = MahoCompiler.AnalyzeFiles(
                req.SourcePaths,
                req.RootDirectory ?? opts.RootDirectory,
                compilationOptions,
                req.ProjectName,
                referencedCompilations: resolvedRefs.Compilations,
                cachedCompilation: cachedComp,
                sourceOverrides: req.SourceOverrides);

            StoreCompilation(activeKey, comp, watchGen);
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
            writer.WriteLine(JsonSerializer.Serialize(new CompilerToolingResponse(false, Error: "No active compilation found for file."), MahoServerJsonContext.Default.CompilerToolingResponse));
            return;
        }

        JsonElement? resultElem = method switch
        {
            "textDocument/definition" when comp.FindDefinition(filePath, line, column) is { } def =>
                JsonSerializer.SerializeToElement(def, MahoWebJsonContext.Default.DefinitionLocation),
            "textDocument/references" =>
                JsonSerializer.SerializeToElement(comp.FindReferences(filePath, line, column), MahoWebJsonContext.Default.IReadOnlyListReferenceLocation),
            "textDocument/prepareRename" =>
                comp.FindReferences(filePath, line, column) is { Count: > 0 } prepRefs &&
                prepRefs.FirstOrDefault(r => r.FilePath is not null && string.Equals(Path.GetFullPath(r.FilePath), filePath, StringComparison.OrdinalIgnoreCase) &&
                    r.Span.StartLocation.Line <= line && r.Span.EndLocation.Line >= line &&
                    (r.Span.StartLocation.Line != line || r.Span.StartLocation.Column <= column) &&
                    (r.Span.EndLocation.Line != line || r.Span.EndLocation.Column >= column)) is { } hitRef
                    ? JsonSerializer.SerializeToElement(hitRef, MahoWebJsonContext.Default.ReferenceLocation)
                    : (comp.FindDefinition(filePath, line, column) is { } prepDef
                        ? JsonSerializer.SerializeToElement(new Maho.Tooling.ReferenceLocation(prepDef.FilePath, prepDef.SelectionSpan, true), MahoWebJsonContext.Default.ReferenceLocation)
                        : null),
            "textDocument/rename" =>
                JsonSerializer.SerializeToElement(comp.FindReferences(filePath, line, column), MahoWebJsonContext.Default.IReadOnlyListReferenceLocation),
            "textDocument/hover" when comp.GetHover(filePath, line, column, ParseHoverVerbosity(req.ParameterTypeVerbosity), ParseHoverVerbosity(req.ReturnTypeVerbosity)) is { } hover =>
                JsonSerializer.SerializeToElement(hover, MahoWebJsonContext.Default.HoverInfo),
            "textDocument/documentSymbol" =>
                JsonSerializer.SerializeToElement(comp.GetDocumentSymbols(filePath), MahoWebJsonContext.Default.IReadOnlyListDocumentSymbolInfo),
            "textDocument/codeLens" =>
                JsonSerializer.SerializeToElement(comp.GetCodeLenses(filePath), MahoWebJsonContext.Default.IReadOnlyListCodeLensInfo),
            "textDocument/completion" =>
                JsonSerializer.SerializeToElement(comp.GetCompletions(filePath, line, column), MahoWebJsonContext.Default.IReadOnlyListCompletionItemInfo),
            "textDocument/signatureHelp" when comp.GetSignatureHelp(filePath, line, column) is { } sig =>
                JsonSerializer.SerializeToElement(sig, MahoWebJsonContext.Default.SignatureHelpInfo),
            "textDocument/semanticTokens" =>
                JsonSerializer.SerializeToElement(comp.GetSemanticTokens(filePath), MahoWebJsonContext.Default.IReadOnlyListSemanticTokenInfo),
            _ => null
        };

        var files = BuildFileResults(comp).ToArray();
        writer.WriteLine(JsonSerializer.Serialize(new CompilerToolingResponse(true, resultElem, files), MahoServerJsonContext.Default.CompilerToolingResponse));
    }

    /// <summary>Parses daemon CLI options for pipe name, compiler version, idle timeout, and diagnostic color mode.</summary>
    private static Maho.Tooling.HoverTypeVerbosity ParseHoverVerbosity(string? raw) => raw?.ToLowerInvariant() switch
    {
        "short" => Maho.Tooling.HoverTypeVerbosity.Short,
        "qualified" => Maho.Tooling.HoverTypeVerbosity.Qualified,
        _ => Maho.Tooling.HoverTypeVerbosity.Full
    };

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
                case "--pipe" or "--version" or "--idle-timeout":
                    useColors = ShouldUseColors(colorMode);
                    Console.Error.WriteLine($"{FormatError("error", useColors)}: option '{args[i]}' requires '=' syntax (use {args[i]}=<value>).");
                    return false;
                case string p when p.StartsWith("--pipe=", StringComparison.OrdinalIgnoreCase):
                    pipeName = p[(p.IndexOf('=') + 1)..];
                    if (string.IsNullOrEmpty(pipeName))
                    {
                        useColors = ShouldUseColors(colorMode);
                        Console.Error.WriteLine($"{FormatError("error", useColors)}: missing value for --pipe=.");
                        return false;
                    }
                    break;
                case string v when v.StartsWith("--version=", StringComparison.OrdinalIgnoreCase):
                    version = v[(v.IndexOf('=') + 1)..];
                    if (string.IsNullOrEmpty(version))
                    {
                        useColors = ShouldUseColors(colorMode);
                        Console.Error.WriteLine($"{FormatError("error", useColors)}: missing value for --version=.");
                        return false;
                    }
                    break;
                case string t when t.StartsWith("--idle-timeout=", StringComparison.OrdinalIgnoreCase):
                    string timeoutStr = t[(t.IndexOf('=') + 1)..];
                    if (!int.TryParse(timeoutStr, out int seconds) || seconds < 0)
                    {
                        useColors = ShouldUseColors(colorMode);
                        Console.Error.WriteLine($"{FormatError("error", useColors)}: invalid value '{timeoutStr}' for --idle-timeout= (expected non-negative integer seconds).");
                        return false;
                    }
                    oneShot = seconds == 0;
                    idleTimeout = oneShot ? null : TimeSpan.FromSeconds(seconds);
                    break;
                case "--no-timeout":
                    idleTimeout = null;
                    oneShot = false;
                    break;
                case "--color":
                    colorMode = "always";
                    break;
                case string c when c.StartsWith("--color=", StringComparison.OrdinalIgnoreCase):
                    colorMode = c[(c.IndexOf('=') + 1)..].ToLowerInvariant();
                    break;
                default:
                    useColors = ShouldUseColors(colorMode);
                    Console.Error.WriteLine($"{FormatError("error", useColors)}: invalid arguments. Usage: maho-server --pipe=<name> [--version=<major.minor>] [--idle-timeout=<seconds>|--no-timeout] [--color[=<mode>]]");
                    return false;
            }
        }

        useColors = ShouldUseColors(colorMode);

        if (string.IsNullOrWhiteSpace(pipeName))
            pipeName = CompilerServerEndpoint.CreatePipeName(version);

        return true;
    }
}
