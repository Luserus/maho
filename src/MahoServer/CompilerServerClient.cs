using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Maho.Server;

/// <summary>
/// Active watch subscription stream connected to a versioned <c>maho-server</c> daemon.
/// </summary>
public sealed class CompilerWatchSubscription : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly NamedPipeClientStream pipe;
    private readonly StreamWriter writer;
    private readonly StreamReader reader;
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly HashSet<string> registeredPaths = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource cts = new();
    private readonly Task readLoopTask;
    private readonly Action<string> onChanged;
    private int disposed;

    /// <summary>
    /// Initializes a watch subscription over an established named-pipe stream and starts the background read loop.
    /// </summary>
    internal CompilerWatchSubscription(
        NamedPipeClientStream pipe,
        StreamWriter writer,
        StreamReader reader,
        IEnumerable<string> initialPaths,
        Action<string> onChanged)
    {
        this.pipe = pipe;
        this.writer = writer;
        this.reader = reader;
        this.onChanged = onChanged;
        foreach (string p in initialPaths)
            registeredPaths.Add(p);

        readLoopTask = Task.Run(ReadLoopAsync);
    }

    /// <summary>
    /// Registers additional file or directory paths on the active daemon watch subscription, skipping already-registered paths.
    /// </summary>
    /// <param name="watchPaths">File or directory paths to add to the daemon watcher.</param>
    /// <param name="cancellationToken">Token used to cancel waiting on the send lock.</param>
    public async Task AddWatchPathsAsync(IEnumerable<string> watchPaths, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref disposed) != 0)
            return;

        List<string>? toAdd = null;
        await sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (string raw in watchPaths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                string full = Path.GetFullPath(raw);
                if (registeredPaths.Add(full))
                {
                    toAdd ??= [];
                    toAdd.Add(full);
                }
            }

            if (toAdd is not { Count: > 0 })
                return;

            var req = new CompilerWatchRequest(CompilerProtocol.Version, "watch/update", [.. toAdd]);
            await writer.WriteLineAsync(JsonSerializer.Serialize(req, MahoServerJsonContext.Default.CompilerWatchRequest)).ConfigureAwait(false);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            sendLock.Release();
        }
    }

    /// <summary>Continuously reads newline-delimited <c>watch/changed</c> events from the daemon pipe and invokes the callback.</summary>
    private async Task ReadLoopAsync()
    {
        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (line is null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try
                {
                    using JsonDocument doc = JsonDocument.Parse(line);
                    if (doc.RootElement.TryGetProperty("method", out var mProp) &&
                        string.Equals(mProp.GetString(), "watch/changed", StringComparison.Ordinal) &&
                        doc.RootElement.TryGetProperty("changedPath", out var pProp) &&
                        pProp.GetString() is { } changedPath)
                    {
                        onChanged(changedPath);
                    }
                }
                catch (JsonException) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>Cancels the watch read loop and disposes the underlying pipe and synchronization primitives.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;

        cts.Cancel();
        try { writer.Dispose(); } catch { }
        try { reader.Dispose(); } catch { }
        try { pipe.Dispose(); } catch { }
        sendLock.Dispose();
        cts.Dispose();
    }

    /// <summary>Disposes the subscription and awaits completion of the background read loop.</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        try { await readLoopTask.ConfigureAwait(false); } catch { }
    }
}

/// <summary>
/// Client trait for interacting with versioned compiler server daemons.
/// Tools like mahoc, maho-ls, and miryo use this to delegate compilation to the appropriate daemon.
/// </summary>
public static class CompilerServerClient
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Executes a compilation request using the compiler daemon for the specified version.
    /// Spawns the daemon process if it is not already running.
    /// </summary>
    public static CompilerServerResponse Compile(string version, CompilerServerRequest request, string? mahoHome = null)
        => Compile(version, request, out _, mahoHome);

    /// <summary>
    /// Executes a compilation request using the compiler daemon for the specified version and returns
    /// client-side IPC pipe connect and round-trip timings.
    /// </summary>
    public static CompilerServerResponse Compile(string version, CompilerServerRequest request, out CompilerIpcTimings ipcTimings, string? mahoHome = null)
    {
        if (request.ProtocolVersion != CompilerProtocol.Version)
            throw new InvalidOperationException("The client used an unsupported compiler-server protocol version.");

        return SendWithAutoStart<CompilerServerRequest, CompilerServerResponse>(version, request, mahoHome, out ipcTimings);
    }

    /// <summary>
    /// Routes a tooling or LSP query request to the compiler daemon for the specified version,
    /// starting the daemon automatically if not already running.
    /// </summary>
    public static CompilerToolingResponse QueryTooling(string version, CompilerToolingRequest request, string? mahoHome = null)
    {
        if (request.ProtocolVersion != CompilerProtocol.Version)
            throw new InvalidOperationException("The client used an unsupported compiler-server protocol version.");

        return SendWithAutoStart<CompilerToolingRequest, CompilerToolingResponse>(version, request, mahoHome, out _);
    }

    /// <summary>
    /// Opens a persistent <c>watch/subscribe</c> stream to the versioned <c>maho-server</c> daemon
    /// (auto-starting it if needed) so all editors and tools share a single watcher per daemon.
    /// </summary>
    public static async Task<CompilerWatchSubscription> SubscribeWatchAsync(
        string version,
        IReadOnlyList<string>? initialWatchPaths,
        Action<string> onChanged,
        string? mahoHome = null,
        CancellationToken cancellationToken = default)
    {
        string normVersion = CompilerServerEndpoint.NormalizeVersion(version);
        string pipeName = CompilerServerEndpoint.CreatePipeName(normVersion);
        string[] normalized = NormalizeWatchPaths(initialWatchPaths);

        NamedPipeClientStream? pipe = CompilerServerRegistry.IsRegistered(pipeName)
            ? TryConnectPipe(pipeName, 500)
            : null;
        if (pipe is null)
        {
            using var launchGate = new Mutex(initiallyOwned: false, $"{pipeName}-launch", out _);
            try { launchGate.WaitOne(); } catch (AbandonedMutexException) { }
            try
            {
                pipe = CompilerServerRegistry.IsRegistered(pipeName)
                    ? TryConnectPipe(pipeName, 50)
                    : null;
                if (pipe is null)
                {
                    CompilerServerRegistry.Unregister(pipeName);
                    StartServer(pipeName, normVersion, mahoHome);
                    pipe = TryConnectPipe(pipeName, 5000)
                        ?? throw new IOException($"Could not connect to the compiler server for version {normVersion} after starting it.");
                }
            }
            finally
            {
                try { launchGate.ReleaseMutex(); } catch (ApplicationException) { }
            }
        }

        var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);

        try
        {
            var req = new CompilerWatchRequest(CompilerProtocol.Version, "watch/subscribe", normalized);
            await writer.WriteLineAsync(JsonSerializer.Serialize(req, MahoServerJsonContext.Default.CompilerWatchRequest)).ConfigureAwait(false);
            string? ackLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(ackLine))
                throw new IOException("Compiler server closed the watch subscription before acknowledging.");

            return new CompilerWatchSubscription(pipe, writer, reader, normalized, onChanged);
        }
        catch
        {
            writer.Dispose();
            reader.Dispose();
            pipe.Dispose();
            throw;
        }
    }

    /// <summary>Normalizes and deduplicates non-empty watch paths into full paths.</summary>
    private static string[] NormalizeWatchPaths(IReadOnlyList<string>? paths)
    {
        if (paths is not { Count: > 0 })
            return [];

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            try { set.Add(Path.GetFullPath(raw)); } catch { }
        }
        return [.. set];
    }

    /// <summary>Attempts to connect an asynchronous named-pipe client to <paramref name="pipeName"/> within <paramref name="timeoutMs"/>.</summary>
    private static NamedPipeClientStream? TryConnectPipe(string pipeName, int timeoutMs)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            pipe.Connect(timeoutMs);
            return pipe;
        }
        catch (IOException) { pipe.Dispose(); return null; }
        catch (SocketException) { pipe.Dispose(); return null; }
        catch (UnauthorizedAccessException) { pipe.Dispose(); return null; }
        catch (TimeoutException) { pipe.Dispose(); return null; }
    }

    /// <summary>Sends a request to the daemon for <paramref name="version"/>, auto-starting the server if no daemon is listening.</summary>
    private static TResponse SendWithAutoStart<TRequest, TResponse>(string version, TRequest request, string? mahoHome, out CompilerIpcTimings ipcTimings)
        where TResponse : class
    {
        string normVersion = CompilerServerEndpoint.NormalizeVersion(version);
        string pipeName = CompilerServerEndpoint.CreatePipeName(normVersion);

        if (!CompilerServerRegistry.IsRegistered(pipeName) || !TrySend(pipeName, request, 500, out TResponse? response, out ipcTimings))
            response = StartOrFindServer<TRequest, TResponse>(pipeName, normVersion, request, mahoHome, out ipcTimings);

        return response!;
    }

    /// <summary>
    /// Requests shutdown of every live daemon registered for this user.
    /// </summary>
    public static int ShutdownAllServers()
    {
        int stopped = 0;

        foreach (CompilerServerRegistration registration in CompilerServerRegistry.GetRegistrations())
        {
            if (TryShutdown(registration.PipeName))
                stopped++;

            CompilerServerRegistry.Unregister(registration.PipeName);
        }

        return stopped;
    }

    /// <summary>
    /// Requests shutdown of a specific compiler server daemon by version.
    /// </summary>
    public static bool ShutdownServer(string version)
    {
        string pipeName = CompilerServerEndpoint.CreatePipeName(version);
        bool success = TryShutdown(pipeName);
        CompilerServerRegistry.Unregister(pipeName);

        return success;
    }

    /// <summary>Synchronizes daemon startup via a named mutex, rechecks for an existing server, and sends <paramref name="request"/>.</summary>
    private static TResponse StartOrFindServer<TRequest, TResponse>(string pipeName, string version, TRequest request, string? mahoHome, out CompilerIpcTimings ipcTimings)
        where TResponse : class
    {
        using var launchGate = new Mutex(initiallyOwned: false, $"{pipeName}-launch", out bool createdNew);

        try
        {
            launchGate.WaitOne();
        }
        catch (AbandonedMutexException)
        {
        }

        try
        {
            if (CompilerServerRegistry.IsRegistered(pipeName) && TrySend(pipeName, request, 50, out TResponse? existing, out ipcTimings))
                return existing!;

            CompilerServerRegistry.Unregister(pipeName);
            StartServer(pipeName, version, mahoHome);

            if (!TrySend(pipeName, request, 5000, out TResponse? started, out ipcTimings))
                throw new IOException($"Could not connect to the compiler server for version {version} after starting it.");

            return started!;
        }
        finally
        {
            try { launchGate.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
    }

    /// <summary>Spawns the <c>maho-server</c> daemon process bound to <paramref name="pipeName"/> and <paramref name="version"/>.</summary>
    private static void StartServer(string pipeName, string version, string? mahoHome)
    {
        string serverExe = FindServerExecutable(version, mahoHome);

        var startInfo = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (serverExe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            string? home = ResolveMahoHome(mahoHome);
            string? runtimeDotNet = home is not null
                ? Path.Combine(home, "runtime", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet")
                : null;
            startInfo.FileName = runtimeDotNet is not null && File.Exists(runtimeDotNet) ? runtimeDotNet : "dotnet";
            startInfo.ArgumentList.Add(serverExe);
        }
        else
            startInfo.FileName = serverExe;

        startInfo.ArgumentList.Add($"--pipe={pipeName}");
        startInfo.ArgumentList.Add($"--version={version}");

        using Process process = Process.Start(startInfo) ?? throw new IOException($"Failed to launch maho-server for version {version}.");
    }

    /// <summary>Resolves the root Maho installation directory from an explicit override or relative to the running binary.</summary>
    private static string? ResolveMahoHome(string? mahoHome)
    {
        if (!string.IsNullOrWhiteSpace(mahoHome))
            return Path.GetFullPath(mahoHome);

        string baseDir = AppContext.BaseDirectory;
        string parentDir = Path.GetDirectoryName(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? baseDir;
        string grandparent = Path.GetDirectoryName(parentDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? parentDir;
        if (Directory.Exists(Path.Combine(grandparent, "tools")) &&
            (Directory.Exists(Path.Combine(grandparent, "server")) || Directory.Exists(Path.Combine(grandparent, "compiler")) || Directory.Exists(Path.Combine(grandparent, "runtime"))))
            return Path.GetFullPath(grandparent);

        if (Directory.Exists(Path.Combine(parentDir, "tools")) &&
            (Directory.Exists(Path.Combine(parentDir, "server")) || Directory.Exists(Path.Combine(parentDir, "compiler")) || Directory.Exists(Path.Combine(parentDir, "runtime"))))
            return Path.GetFullPath(parentDir);

        // Support layout where miryo lives in bin/miryo/ alongside bin/maho/tools/
        string siblingMaho = Path.Combine(parentDir, "maho");
        if (Directory.Exists(Path.Combine(siblingMaho, "tools")))
            return Path.GetFullPath(siblingMaho);

        if (Directory.Exists(Path.Combine(baseDir, "tools")))
            return Path.GetFullPath(baseDir);

        return null;
    }

    /// <summary>Locates the <c>maho-server</c> native executable or managed assembly for <paramref name="version"/>.</summary>
    private static string FindServerExecutable(string version, string? mahoHome)
    {
        string normVersion = CompilerServerEndpoint.NormalizeVersion(version);
        string? home = ResolveMahoHome(mahoHome);
        string exeName = OperatingSystem.IsWindows() ? "maho-server.exe" : "maho-server";
        string versionDir = $"v{normVersion}";
        string toolDir = home is not null ? Path.Combine(home, "tools", versionDir) : AppContext.BaseDirectory;

        if (home is not null)
        {
            string[] candidateDirs = [toolDir, Path.Combine(home, "tools", normVersion)];
            foreach (string dir in candidateDirs)
            {
                string toolPath = Path.Combine(dir, exeName);
                if (File.Exists(toolPath))
                    return toolPath;

                string dllPath = Path.Combine(dir, "maho-server.dll");
                if (File.Exists(dllPath))
                    return dllPath;
            }
        }

        // Check PATH for independently installed maho-server
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            char sep = OperatingSystem.IsWindows() ? ';' : ':';
            foreach (string entry in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
            {
                string pathCandidate = Path.Combine(entry, exeName);
                if (File.Exists(pathCandidate))
                    return pathCandidate;
            }
        }

        // Fallback for development / co-located test output ONLY
        string baseDir = AppContext.BaseDirectory;
        string colocatedExe = Path.Combine(baseDir, exeName);
        if (File.Exists(colocatedExe))
            return colocatedExe;

        string colocatedDll = Path.Combine(baseDir, "maho-server.dll");
        if (File.Exists(colocatedDll))
            return colocatedDll;

        // Also check mahoc-server names during migration
        string oldExe = OperatingSystem.IsWindows() ? "mahoc-server.exe" : "mahoc-server";
        if (File.Exists(Path.Combine(baseDir, oldExe)))
            return Path.Combine(baseDir, oldExe);

        throw new FileNotFoundException($"Compiler server executable '{exeName}' was not found for version {version} in '{toolDir}'.", Path.Combine(toolDir, exeName));
    }

    /// <summary>Attempts one synchronous JSON request/response exchange over <paramref name="pipeName"/>.</summary>
    private static bool TrySend<TRequest, TResponse>(string pipeName, TRequest request, int timeoutMs, out TResponse? response, out CompilerIpcTimings ipcTimings)
        where TResponse : class
    {
        response = null;
        ipcTimings = default;

        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            long connectStart = Stopwatch.GetTimestamp();
            pipe.Connect(timeoutMs);
            long connectTicks = Stopwatch.GetElapsedTime(connectStart).Ticks;

            long roundTripStart = Stopwatch.GetTimestamp();
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            writer.WriteLine(JsonSerializer.Serialize(request, MahoServerJsonContext.Default.GetTypeInfo(typeof(TRequest))!));
            string? line = reader.ReadLine();

            if (string.IsNullOrWhiteSpace(line))
                return false;

            response = JsonSerializer.Deserialize(line, MahoServerJsonContext.Default.GetTypeInfo(typeof(TResponse))!) as TResponse;
            long roundTripTicks = Stopwatch.GetElapsedTime(roundTripStart).Ticks;
            ipcTimings = new CompilerIpcTimings(connectTicks, roundTripTicks);

            return response is not null;
        }
        catch (IOException) { return false; }
        catch (SocketException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (TimeoutException) { return false; }
    }

    /// <summary>Sends a <c>shutdown</c> control request to the daemon at <paramref name="pipeName"/> and returns whether it acknowledged.</summary>
    private static bool TryShutdown(string pipeName)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(500);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            writer.WriteLine(JsonSerializer.Serialize(new CompilerServerControlRequest(CompilerProtocol.Version, "shutdown"), MahoServerJsonContext.Default.CompilerServerControlRequest));
            var response = JsonSerializer.Deserialize(reader.ReadLine() ?? string.Empty, MahoServerJsonContext.Default.CompilerServerControlResponse);

            return response?.Success == true;
        }
        catch (IOException) { return false; }
        catch (SocketException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (TimeoutException) { return false; }
    }
}
