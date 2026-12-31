using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Text.RegularExpressions;
using Maho;

var options = ParseArgs(args);
if (options.ShowHelp)
{
    PrintHelp();
    return 0;
}

string workspaceDir = Path.GetFullPath(options.WorkspacePath);
if (!Directory.Exists(workspaceDir))
{
    Console.Error.WriteLine($"Error: workspace directory not found: {workspaceDir}");
    return 1;
}

string? mrwsPath = Directory.GetFiles(workspaceDir, "*.mrws", SearchOption.TopDirectoryOnly).FirstOrDefault();
if (mrwsPath is null)
{
    Console.Error.WriteLine($"Error: no .mrws workspace manifest found in {workspaceDir}");
    return 1;
}

var projects = LoadWorkspaceProjects(workspaceDir, mrwsPath);
if (projects.Count == 0)
{
    Console.Error.WriteLine($"Error: no projects discovered in {mrwsPath}");
    return 1;
}

// Compute source files excluding nested member project directories (e.g. src/Runtime/Platform under src/Runtime).
var allDirs = projects.Select(p => NormalizeDir(p.Dir)).ToArray();
foreach (var p in projects)
{
    string pDir = NormalizeDir(p.Dir);
    var nested = allDirs.Where(d => d.Length > pDir.Length && d.StartsWith(pDir, StringComparison.Ordinal)).ToArray();
    p.Files = Directory.GetFiles(p.Dir, "*.mh", SearchOption.AllDirectories)
        .Where(f =>
        {
            string full = Path.GetFullPath(f);
            foreach (var n in nested)
            {
                if (full.StartsWith(n, StringComparison.Ordinal))
                    return false;
            }
            return true;
        })
        .OrderBy(f => f, StringComparer.Ordinal)
        .ToArray();
    p.Loc = p.Files.Sum(CountLines);
}

var ordered = TopologicalSort(projects);
var compOpts = CompilationOptions.Default with
{
    Profile = options.EnableProfile,
    AllowManaged = options.AllowManaged,
    RootDirectory = workspaceDir
};

// Light JIT warmup so cold measurements reflect compiler work instead of first-call class loading.
if (options.Warmup)
{
    _ = MahoCompiler.CompileSource("func _warmup(x: Int32) -> Int32 { return x + 1; }", "warmup.mh", compOpts);
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
}

using var listener = options.EnableAllocEvents ? new AllocTickListener() : null;

Console.WriteLine($"Workspace: {Path.GetFileName(mrwsPath)} ({ordered.Count} projects, {ordered.Sum(p => p.Files.Length)} files, {ordered.Sum(p => p.Loc):N0} LOC)");
Console.WriteLine($"Mode: profile={options.EnableProfile}, alloc-events={options.EnableAllocEvents}, allow-managed={options.AllowManaged}, repeat={options.Repeat}");
if (options.ProjectFilter is not null)
    Console.WriteLine($"Filter: {options.ProjectFilter}");

for (int run = 1; run <= options.Repeat; run++)
{
    if (options.Repeat > 1)
        Console.WriteLine($"\n================ RUN {run}/{options.Repeat} ================");

    var compiled = new Dictionary<string, Compilation>(StringComparer.Ordinal);
    double totalWallMs = 0;
    long totalAllocBytes = 0;
    int totalLoc = 0;
    int totalGen0 = 0, totalGen1 = 0, totalGen2 = 0;

    foreach (var proj in ordered)
    {
        var depList = new List<Compilation>(proj.References.Count);
        foreach (var depDir in proj.References)
        {
            if (compiled.TryGetValue(depDir, out var depComp))
                depList.Add(depComp);
        }

        bool showDetails = options.ProjectFilter is null
            ? options.ShowAllProjects
            : string.Equals(proj.Name, options.ProjectFilter, StringComparison.OrdinalIgnoreCase);

        bool trackThis = showDetails || options.ProjectFilter is null;
        if (trackThis && showDetails)
            listener?.Start();

        int g0Before = GC.CollectionCount(0);
        int g1Before = GC.CollectionCount(1);
        int g2Before = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();

        var comp = MahoCompiler.AnalyzeFiles(
            proj.Files,
            workspaceDir,
            compOpts,
            projectName: proj.Name,
            referencedCompilations: depList.Count > 0 ? depList : null);

        sw.Stop();
        long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
        int g0 = GC.CollectionCount(0) - g0Before;
        int g1 = GC.CollectionCount(1) - g1Before;
        int g2 = GC.CollectionCount(2) - g2Before;

        compiled[proj.NormalizedDir] = comp;

        double ms = sw.Elapsed.TotalMilliseconds;
        double klocPerSec = ms > 0 ? proj.Loc / ms : 0;

        if (options.ProjectFilter is null || showDetails)
        {
            totalWallMs += ms;
            totalAllocBytes += allocDelta;
            totalLoc += proj.Loc;
            totalGen0 += g0;
            totalGen1 += g1;
            totalGen2 += g2;

            Console.WriteLine(
                $"\n[{proj.Name}] {proj.Files.Length} files, {proj.Loc:N0} LOC | " +
                $"{ms:F2} ms ({klocPerSec:F1} kLOC/s) | " +
                $"alloc: {FormatBytes(allocDelta)} (GC {g0}/{g1}/{g2}) | " +
                $"errors: {comp.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)}");
        }

        if (showDetails)
        {
            listener?.StopAndPrint(options.Top);
            if (options.EnableProfile && comp.PhaseTimers?.Stages is { Count: > 0 } stages)
            {
                Console.WriteLine($"  Top {options.Top} stages by alloc:");
                foreach (var s in stages.OrderByDescending(x => x.AllocatedBytes).Take(options.Top))
                    Console.WriteLine($"    {s.Name,-46} {s.Elapsed.TotalMilliseconds,7:F2} ms  {FormatBytes(s.AllocatedBytes),10}  [{s.Category}]");

                Console.WriteLine($"  Top {Math.Min(options.Top, 10)} stages by time:");
                foreach (var s in stages.OrderByDescending(x => x.Elapsed).Take(Math.Min(options.Top, 10)))
                    Console.WriteLine($"    {s.Name,-46} {s.Elapsed.TotalMilliseconds,7:F2} ms  {FormatBytes(s.AllocatedBytes),10}  [{s.Category}]");
            }
        }
    }

    double sumKlocPerSec = totalWallMs > 0 ? totalLoc / totalWallMs : 0;
    Console.WriteLine(
        $"\n--- TOTAL: {totalLoc:N0} LOC | {totalWallMs:F2} ms ({sumKlocPerSec:F1} kLOC/s) | " +
        $"alloc: {FormatBytes(totalAllocBytes)} (GC {totalGen0}/{totalGen1}/{totalGen2}) ---");
}

return 0;

static ProfilerOptions ParseArgs(string[] args)
{
    string workspace = "Samples/TestStd";
    string? project = null;
    int top = 15;
    int repeat = 1;
    bool profile = true;
    bool allocEvents = true;
    bool allowManaged = false;
    bool warmup = true;
    bool showAll = false;
    bool help = false;

    foreach (var arg in args)
    {
        if (arg is "-h" or "--help") help = true;
        else if (arg == "--no-profile") profile = false;
        else if (arg == "--no-alloc-events") allocEvents = false;
        else if (arg == "--no-warmup") warmup = false;
        else if (arg == "--allow-managed") allowManaged = true;
        else if (arg == "--all-details") showAll = true;
        else if (arg.StartsWith("--workspace=", StringComparison.Ordinal)) workspace = arg["--workspace=".Length..];
        else if (arg.StartsWith("--project=", StringComparison.Ordinal)) project = arg["--project=".Length..];
        else if (arg.StartsWith("--top=", StringComparison.Ordinal) && int.TryParse(arg["--top=".Length..], out int t) && t > 0) top = t;
        else if (arg.StartsWith("--repeat=", StringComparison.Ordinal) && int.TryParse(arg["--repeat=".Length..], out int r) && r > 0) repeat = r;
        else if (!arg.StartsWith('-')) workspace = arg;
        else
        {
            Console.Error.WriteLine($"Warning: ignoring unknown option '{arg}'");
        }
    }

    // When no single project is requested and details weren't asked for, show concise per-project summaries + details only with --all-details or --project.
    return new ProfilerOptions(workspace, project, top, repeat, profile, allocEvents, allowManaged, warmup, showAll, help);
}

static void PrintHelp()
{
    Console.WriteLine("""
        MahoProfiler - Lightweight in-process compiler profiler (zero extra NuGet dependencies)

        Usage:
          dotnet run -c Release --project tools/MahoProfiler -- [options] [workspace-path]

        Options:
          --workspace=<path>   Workspace directory containing a .mrws file (default: Samples/TestStd)
          --project=<name>     Show detailed GCAllocationTick types & stages for one project (e.g. Std.Core)
          --all-details        Show detailed types & stages for every project
          --top=<N>            Number of top types/stages to display (default: 15)
          --repeat=<N>         Run N iterations (default: 1)
          --no-profile         Disable CompilationOptions.Profile stage timers (pure wall time)
          --no-alloc-events    Disable GCAllocationTick EventListener
          --no-warmup          Skip initial JIT warmup compile
          --allow-managed      Compile with AllowManaged = true
          -h, --help           Show this help message
        """);
}

static string NormalizeDir(string path)
{
    string full = Path.GetFullPath(path);
    return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
}

static int CountLines(string path)
{
    int count = 0;
    using var reader = new StreamReader(path);
    while (reader.ReadLine() is not null)
        count++;
    return count;
}

static List<ProjectEntry> LoadWorkspaceProjects(string workspaceDir, string mrwsPath)
{
    string mrwsText = File.ReadAllText(mrwsPath);
    var membersMatch = Regex.Match(mrwsText, @"Members\s*:\s*\[([^\]]*)\]", RegexOptions.Singleline);
    if (!membersMatch.Success)
        return [];

    var result = new List<ProjectEntry>();
    foreach (Match m in Regex.Matches(membersMatch.Groups[1].Value, "\"([^\"]+)\""))
    {
        string rel = m.Groups[1].Value;
        string projDir = Path.GetFullPath(Path.Combine(workspaceDir, rel));
        if (!Directory.Exists(projDir))
            continue;

        string? mrpr = Directory.GetFiles(projDir, "*.mrpr", SearchOption.TopDirectoryOnly).FirstOrDefault();
        string name = Path.GetFileName(projDir);
        var refs = new List<string>();
        if (mrpr is not null)
        {
            string text = File.ReadAllText(mrpr);
            var nameMatch = Regex.Match(text, @"Name\s*:\s*""([^""]+)""");
            if (nameMatch.Success)
                name = nameMatch.Groups[1].Value;

            var refsMatch = Regex.Match(text, @"References\s*:\s*\[([^\]]*)\]", RegexOptions.Singleline);
            if (refsMatch.Success)
            {
                foreach (Match rm in Regex.Matches(refsMatch.Groups[1].Value, "\"([^\"]+)\""))
                    refs.Add(NormalizeDir(Path.Combine(projDir, rm.Groups[1].Value)));
            }
        }

        result.Add(new ProjectEntry(name, projDir, NormalizeDir(projDir), refs));
    }
    return result;
}

static List<ProjectEntry> TopologicalSort(List<ProjectEntry> projects)
{
    var byDir = projects.ToDictionary(p => p.NormalizedDir, StringComparer.Ordinal);
    var visited = new HashSet<string>(StringComparer.Ordinal);
    var ordered = new List<ProjectEntry>(projects.Count);

    void Visit(ProjectEntry p)
    {
        if (!visited.Add(p.NormalizedDir))
            return;
        foreach (var dep in p.References)
        {
            if (byDir.TryGetValue(dep, out var depProj))
                Visit(depProj);
        }
        ordered.Add(p);
    }

    foreach (var p in projects)
        Visit(p);
    return ordered;
}

static string FormatBytes(long bytes)
{
    if (bytes >= 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F2} MB";
    if (bytes >= 1024) return $"{bytes / 1024.0:F1} KB";
    return $"{bytes} B";
}

sealed record ProfilerOptions(
    string WorkspacePath,
    string? ProjectFilter,
    int Top,
    int Repeat,
    bool EnableProfile,
    bool EnableAllocEvents,
    bool AllowManaged,
    bool Warmup,
    bool ShowAllProjects,
    bool ShowHelp);

sealed class ProjectEntry(string name, string dir, string normalizedDir, List<string> references)
{
    public string Name { get; } = name;
    public string Dir { get; } = dir;
    public string NormalizedDir { get; } = normalizedDir;
    public List<string> References { get; } = references;
    public string[] Files { get; set; } = [];
    public int Loc { get; set; }
}

sealed class AllocTickListener : EventListener
{
    private readonly ConcurrentDictionary<string, (long Ticks, long Bytes)> byType = new();
    private volatile bool active;

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Microsoft-Windows-DotNETRuntime")
            EnableEvents(eventSource, EventLevel.Verbose, (EventKeywords)0x1); // GCKeyword
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (!active || eventData.EventId != 10 || eventData.Payload is null) // GCAllocationTick
            return;
        try
        {
            string? typeName = eventData.Payload.Count > 5 ? eventData.Payload[5]?.ToString() : null;
            if (string.IsNullOrEmpty(typeName))
                typeName = "<unknown>";
            long amount = 0;
            if (eventData.Payload.Count > 3 && eventData.Payload[3] is ulong u)
                amount = (long)u;
            else if (eventData.Payload.Count > 0 && eventData.Payload[0] is uint a)
                amount = a;

            byType.AddOrUpdate(typeName, (1, amount), (_, cur) => (cur.Ticks + 1, cur.Bytes + amount));
        }
        catch { }
    }

    public void Start()
    {
        byType.Clear();
        active = true;
    }

    public void StopAndPrint(int top)
    {
        active = false;
        long total = byType.Values.Sum(v => v.Bytes);
        long ticks = byType.Values.Sum(v => v.Ticks);
        if (ticks == 0)
            return;

        Console.WriteLine($"  Top {top} allocated types (sampled {total / (1024.0 * 1024.0):F2} MB across {ticks} ticks):");
        foreach (var (typeName, (t, bytes)) in byType.OrderByDescending(kv => kv.Value.Bytes).Take(top))
        {
            double pct = total > 0 ? bytes * 100.0 / total : 0;
            Console.WriteLine($"    {bytes / (1024.0 * 1024.0),6:F2} MB ({pct,4:F1}%)  [{t,4}]  {typeName}");
        }
    }
}

