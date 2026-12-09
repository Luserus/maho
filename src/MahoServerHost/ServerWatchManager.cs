using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Maho.Server;

/// <summary>
/// Centralizes arbitrary file and directory watching inside <c>maho-server</c> across all
/// editors and CLI clients, deduplicating OS <see cref="FileSystemWatcher"/> instances per directory,
/// tracking per-compilation cache generations, and pushing change notifications to subscribers.
/// </summary>
public sealed class ServerWatchManager : IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, DirectoryWatchEntry> directoryWatchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CacheWatchState> cacheStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, WatchSubscriber> subscribers = new();
    private long nextSubscriberId;
    private long globalGeneration;
    private bool disposed;

    private sealed class DirectoryWatchEntry
    {
        public required FileSystemWatcher Watcher { get; init; }
        public HashSet<string> CacheKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<long> SubscriberIds { get; } = [];
    }

    private sealed class CacheWatchState
    {
        public long Generation { get; set; }
        public Dictionary<string, DateTime?> TrackedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> TrackedDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class WatchSubscriber
    {
        public long Id { get; init; }
        public StreamWriter Writer { get; }
        public JsonSerializerOptions JsonOptions { get; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public HashSet<string> FileTargets { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> DirectoryTargets { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DateTime> RecentEvents { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary> Initializes a new watch subscriber with its output stream and JSON serializer options. </summary>
        public WatchSubscriber(long id, StreamWriter writer, JsonSerializerOptions jsonOptions)
        {
            Id = id;
            Writer = writer;
            JsonOptions = jsonOptions;
        }
    }

    public int ActiveSubscriberCount => subscribers.Count;

    /// <summary>
    /// Registers arbitrary <paramref name="watchPaths"/> for <paramref name="cacheKey"/> and returns the
    /// up-to-date watch generation (advancing whenever a tracked file timestamp or directory changes).
    /// </summary>
    public long UpdateAndGetCacheGeneration(string cacheKey, IReadOnlyList<string>? watchPaths)
    {
        lock (gate)
        {
            if (disposed)
                return 0;

            if (!cacheStates.TryGetValue(cacheKey, out var state))
            {
                state = new CacheWatchState { Generation = 1 };
                cacheStates[cacheKey] = state;
            }

            if (watchPaths is { Count: > 0 })
            {
                foreach (string rawPath in watchPaths)
                {
                    if (string.IsNullOrWhiteSpace(rawPath))
                        continue;

                    string fullPath = NormalizePath(rawPath);
                    if (Directory.Exists(fullPath))
                    {
                        if (state.TrackedDirectories.Add(fullPath))
                            EnsureDirectoryWatchedLocked(fullPath, cacheKey: cacheKey, subscriberId: null);
                    }
                    else
                    {
                        DateTime? stamp = TryGetFileStamp(fullPath);
                        if (!state.TrackedFiles.TryGetValue(fullPath, out var existingStamp))
                        {
                            state.TrackedFiles[fullPath] = stamp;
                            if (Path.GetDirectoryName(fullPath) is { } parentDir && Directory.Exists(parentDir))
                                EnsureDirectoryWatchedLocked(parentDir, cacheKey: cacheKey, subscriberId: null);
                        }
                        else if (existingStamp != stamp)
                        {
                            state.TrackedFiles[fullPath] = stamp;
                            state.Generation = ++globalGeneration + 1;
                        }
                    }
                }
            }

            // Re-verify exact file timestamps so rapid CLI calls cannot miss sub-interval writes
            bool fileChanged = false;
            foreach (string trackedFile in state.TrackedFiles.Keys.ToArray())
            {
                DateTime? currentStamp = TryGetFileStamp(trackedFile);
                if (state.TrackedFiles[trackedFile] != currentStamp)
                {
                    state.TrackedFiles[trackedFile] = currentStamp;
                    fileChanged = true;
                }
            }
            if (fileChanged)
                state.Generation = ++globalGeneration + 1;

            return state.Generation;
        }
    }

    /// <summary>
    /// Serves a persistent watch-subscription stream until the client disconnects or <paramref name="cancellationToken"/> fires.
    /// Accepts <c>watch/subscribe</c> and <c>watch/update</c> messages with arbitrary file or directory paths.
    /// </summary>
    public async Task HandleSubscriptionAsync(
        StreamReader reader,
        StreamWriter writer,
        string initialJsonLine,
        JsonSerializerOptions jsonOptions,
        CancellationToken cancellationToken)
    {
        long subId = Interlocked.Increment(ref nextSubscriberId);
        var subscriber = new WatchSubscriber(subId, writer, jsonOptions);
        subscribers[subId] = subscriber;

        try
        {
            ApplyWatchMessage(subscriber, initialJsonLine, jsonOptions);
            await SendAckAsync(subscriber, cancellationToken).ConfigureAwait(false);

            while (!cancellationToken.IsCancellationRequested)
            {
                string? nextLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (nextLine is null)
                    break;

                if (string.IsNullOrWhiteSpace(nextLine))
                    continue;

                if (!ApplyWatchMessage(subscriber, nextLine, jsonOptions))
                    break;

                await SendAckAsync(subscriber, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            subscribers.TryRemove(subId, out _);
            RemoveSubscriberWatches(subId);
            subscriber.WriteLock.Dispose();
        }
    }

    /// <summary> Parses a watch subscription or update message and registers the requested paths for <paramref name="subscriber"/>. </summary>
    private bool ApplyWatchMessage(WatchSubscriber subscriber, string rawJson, JsonSerializerOptions jsonOptions)
    {
        var req = JsonSerializer.Deserialize<CompilerWatchRequest>(rawJson, jsonOptions);
        if (req is null)
            return false;

        if (string.Equals(req.Method, "watch/unsubscribe", StringComparison.OrdinalIgnoreCase))
            return false;

        if (req.WatchPaths is { Length: > 0 })
        {
            lock (gate)
            {
                if (disposed)
                    return false;

                foreach (string rawPath in req.WatchPaths)
                {
                    if (string.IsNullOrWhiteSpace(rawPath))
                        continue;

                    string fullPath = NormalizePath(rawPath);
                    if (Directory.Exists(fullPath))
                    {
                        subscriber.DirectoryTargets.Add(fullPath);
                        EnsureDirectoryWatchedLocked(fullPath, cacheKey: null, subscriberId: subscriber.Id);
                    }
                    else
                    {
                        subscriber.FileTargets.Add(fullPath);
                        if (Path.GetDirectoryName(fullPath) is { } parentDir && Directory.Exists(parentDir))
                            EnsureDirectoryWatchedLocked(parentDir, cacheKey: null, subscriberId: subscriber.Id);
                    }
                }
            }
        }

        return true;
    }

    /// <summary> Sends an acknowledgment response to the watch subscriber over its stream. </summary>
    private static async Task SendAckAsync(WatchSubscriber subscriber, CancellationToken ct)
    {
        await subscriber.WriteLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ack = new CompilerServerControlResponse(true, "Watching.");
            await subscriber.Writer.WriteLineAsync(JsonSerializer.Serialize(ack, subscriber.JsonOptions)).ConfigureAwait(false);
        }
        finally
        {
            subscriber.WriteLock.Release();
        }
    }

    /// <summary>
    /// Ensures a single <see cref="FileSystemWatcher"/> exists for <paramref name="dirPath"/> and associates
    /// <paramref name="cacheKey"/> or <paramref name="subscriberId"/> with it. Must be called while holding <see cref="gate"/>.
    /// </summary>
    private void EnsureDirectoryWatchedLocked(string dirPath, string? cacheKey, long? subscriberId)
    {
        if (!directoryWatchers.TryGetValue(dirPath, out var entry))
        {
            var watcher = new FileSystemWatcher(dirPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };

            void Handler(object sender, FileSystemEventArgs e) => OnFileSystemEvent(e.FullPath);
            void RenameHandler(object sender, RenamedEventArgs e)
            {
                OnFileSystemEvent(e.OldFullPath);
                OnFileSystemEvent(e.FullPath);
            }

            watcher.Changed += Handler;
            watcher.Created += Handler;
            watcher.Deleted += Handler;
            watcher.Renamed += RenameHandler;

            entry = new DirectoryWatchEntry { Watcher = watcher };
            directoryWatchers[dirPath] = entry;
        }

        if (cacheKey is not null)
            entry.CacheKeys.Add(cacheKey);
        if (subscriberId is { } id)
            entry.SubscriberIds.Add(id);
    }

    /// <summary>
    /// Handles a file system change notification, advancing affected cache generations and
    /// dispatching debounced change events to matching subscribers.
    /// </summary>
    private void OnFileSystemEvent(string rawChangedPath)
    {
        if (string.IsNullOrWhiteSpace(rawChangedPath))
            return;

        string changedPath = NormalizePath(rawChangedPath);
        long gen;
        List<WatchSubscriber> targets = [];

        lock (gate)
        {
            if (disposed)
                return;

            gen = ++globalGeneration + 1;

            foreach (var state in cacheStates.Values)
            {
                if (state.TrackedFiles.ContainsKey(changedPath))
                {
                    state.TrackedFiles[changedPath] = TryGetFileStamp(changedPath);
                    state.Generation = gen;
                    continue;
                }

                if (MatchesAnyDirectory(changedPath, state.TrackedDirectories))
                {
                    state.Generation = gen;
                }
            }

            DateTime now = DateTime.UtcNow;
            foreach (var sub in subscribers.Values)
            {
                if (sub.FileTargets.Contains(changedPath) || MatchesAnyDirectory(changedPath, sub.DirectoryTargets))
                {
                    if (sub.RecentEvents.TryGetValue(changedPath, out var prevTime) && (now - prevTime).TotalMilliseconds < 40)
                        continue;

                    sub.RecentEvents[changedPath] = now;
                    targets.Add(sub);
                }
            }
        }

        if (targets.Count == 0)
            return;

        string payload = JsonSerializer.Serialize(new CompilerWatchEvent("watch/changed", changedPath, gen), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        foreach (var target in targets)
        {
            _ = PushEventAsync(target, payload);
        }
    }

    /// <summary> Asynchronously writes a serialized watch event line to a subscriber stream. </summary>
    private static async Task PushEventAsync(WatchSubscriber target, string payload)
    {
        try
        {
            await target.WriteLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await target.Writer.WriteLineAsync(payload).ConfigureAwait(false);
            }
            finally
            {
                target.WriteLock.Release();
            }
        }
        catch { }
    }

    /// <summary> Removes a disconnected subscriber from directory watchers and disposes watchers with no remaining consumers. </summary>
    private void RemoveSubscriberWatches(long subscriberId)
    {
        lock (gate)
        {
            foreach (var dir in directoryWatchers.Keys.ToArray())
            {
                var entry = directoryWatchers[dir];
                entry.SubscriberIds.Remove(subscriberId);
                if (entry.SubscriberIds.Count == 0 && entry.CacheKeys.Count == 0)
                {
                    directoryWatchers.Remove(dir);
                    entry.Watcher.Dispose();
                }
            }
        }
    }

    /// <summary> Returns whether <paramref name="filePath"/> equals or resides inside any directory in <paramref name="directories"/>. </summary>
    private static bool MatchesAnyDirectory(string filePath, HashSet<string> directories)
    {
        foreach (string dir in directories)
        {
            if (string.Equals(filePath, dir, StringComparison.OrdinalIgnoreCase))
                return true;

            string prefix = dir.EndsWith(Path.DirectorySeparatorChar) ? dir : dir + Path.DirectorySeparatorChar;
            if (filePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary> Returns the UTC last-write timestamp of <paramref name="path"/>, or <c>null</c> if missing or inaccessible. </summary>
    private static DateTime? TryGetFileStamp(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary> Normalizes a file or directory path to its full path without trailing directory separators. </summary>
    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return path;
        }
    }

    /// <summary> Disposes all active directory watchers and clears tracked watch state. </summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;
            disposed = true;
            foreach (var entry in directoryWatchers.Values)
                entry.Watcher.Dispose();
            directoryWatchers.Clear();
            cacheStates.Clear();
        }
    }
}

