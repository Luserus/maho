using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Maho;

/// <summary>
/// Timing record for an individual compiler stage, pass, or sub-stage.
/// </summary>
/// <param name="Name">Stage or pass name (e.g. <c>FileRead</c>, <c>Lex</c>, <c>DeclarationResolutionPass</c>, <c>MoveAnalysis</c>).</param>
/// <param name="Elapsed">Measured duration of the stage (summed across threads for parallel stages).</param>
/// <param name="Category">High-level stage category (<c>io</c>, <c>syntax</c>, <c>macro</c>, <c>semantic</c>, <c>decl</c>, <c>ownership</c>, <c>codegen</c>).</param>
public sealed record CompilationStageTiming(string Name, TimeSpan Elapsed, string Category, long AllocatedBytes = 0);

/// <summary>
/// Measures execution duration across distinct compiler pipeline phases.
/// </summary>
public sealed record CompilationPhaseTimers(
    TimeSpan Syntax,
    TimeSpan SemanticAnalysis,
    TimeSpan Lowering,
    TimeSpan? Lexing = null,
    TimeSpan? Parsing = null,
    TimeSpan? FileIO = null,
    TimeSpan? CodeGen = null,
    IReadOnlyList<CompilationStageTiming>? Stages = null)
{
    /// <summary>
    /// Combined duration of core compilation across all phases.
    /// </summary>
    public TimeSpan Total => Syntax + SemanticAnalysis + Lowering;

    public static CompilationPhaseTimers Zero { get; } = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
}

/// <summary>
/// Lightweight, opt-in per-compilation stage profiler. Only instantiated when <see cref="CompilationOptions.Profile"/> is enabled.
/// </summary>
internal sealed class CompilationProfiler
{
    private readonly object gate = new();
    private readonly List<CompilationStageTiming> stages = [];
    private readonly Dictionary<(string Name, string Category), int> stageIndices = [];

    private long fileIoTicks;
    private long lexTicks;
    private long parseTicks;
    private long reparseTicks;
    private long fileIoAlloc;
    private long lexAlloc;
    private long parseAlloc;
    private long reparseAlloc;
    private long loweringTicks;
    private long codeGenTicks;
    private int activePassOwnerThreadId;
    private long activePassParallelAlloc;

    /// <summary>Accumulates elapsed <see cref="Stopwatch"/> ticks spent reading source files from disk.</summary>
    public void AddFileIOTicks(long stopwatchTicks) => Interlocked.Add(ref fileIoTicks, stopwatchTicks);
    /// <summary>Accumulates managed bytes allocated while reading source files from disk.</summary>
    public void AddFileIOAlloc(long bytes) { if (bytes > 0) Interlocked.Add(ref fileIoAlloc, bytes); }
    /// <summary>Accumulates elapsed <see cref="Stopwatch"/> ticks spent lexing source text.</summary>
    public void AddLexTicks(long stopwatchTicks) => Interlocked.Add(ref lexTicks, stopwatchTicks);
    /// <summary>Accumulates managed bytes allocated while lexing source text.</summary>
    public void AddLexAlloc(long bytes) { if (bytes > 0) Interlocked.Add(ref lexAlloc, bytes); }
    /// <summary>Accumulates elapsed <see cref="Stopwatch"/> ticks spent parsing token streams into syntax trees.</summary>
    public void AddParseTicks(long stopwatchTicks) => Interlocked.Add(ref parseTicks, stopwatchTicks);
    /// <summary>Accumulates managed bytes allocated while parsing token streams into syntax trees.</summary>
    public void AddParseAlloc(long bytes) { if (bytes > 0) Interlocked.Add(ref parseAlloc, bytes); }
    /// <summary>Accumulates elapsed <see cref="Stopwatch"/> ticks spent reparsing changed files incrementally.</summary>
    public void AddReparseTicks(long stopwatchTicks) => Interlocked.Add(ref reparseTicks, stopwatchTicks);
    /// <summary>Accumulates managed bytes allocated while reparsing changed files incrementally.</summary>
    public void AddReparseAlloc(long bytes) { if (bytes > 0) Interlocked.Add(ref reparseAlloc, bytes); }
    /// <summary>Starts tracking parallel worker allocations for the current pass (excluding the calling thread to avoid double-counting).</summary>
    public void BeginPass()
    {
        Volatile.Write(ref activePassOwnerThreadId, Environment.CurrentManagedThreadId);
        Interlocked.Exchange(ref activePassParallelAlloc, 0);
    }
    /// <summary>Records managed bytes allocated on a thread-pool worker during the active pass.</summary>
    public void RecordWorkerAlloc(long bytes)
    {
        if (bytes > 0 && Environment.CurrentManagedThreadId != Volatile.Read(ref activePassOwnerThreadId))
            Interlocked.Add(ref activePassParallelAlloc, bytes);
    }
    /// <summary>Reads and clears accumulated worker-thread allocations for the active pass.</summary>
    public long TakePassParallelAlloc() => Interlocked.Exchange(ref activePassParallelAlloc, 0);
    /// <summary>Accumulates elapsed <see cref="Stopwatch"/> ticks spent in future IR lowering stages.</summary>
    public void AddLoweringTicks(long stopwatchTicks) => Interlocked.Add(ref loweringTicks, stopwatchTicks);
    /// <summary>Accumulates elapsed <see cref="Stopwatch"/> ticks spent in future code generation stages.</summary>
    public void AddCodeGenTicks(long stopwatchTicks) => Interlocked.Add(ref codeGenTicks, stopwatchTicks);

    /// <summary>Records or accumulates elapsed <see cref="Stopwatch"/> ticks and managed bytes allocated for a named stage.</summary>
    public void Record(string name, string category, long stopwatchTicks, long allocatedBytes = 0)
    {
        if (stopwatchTicks < 0)
            stopwatchTicks = 0;
        if (allocatedBytes < 0)
            allocatedBytes = 0;

        TimeSpan elapsed = Stopwatch.GetElapsedTime(0, stopwatchTicks);
        lock (gate)
        {
            var key = (name, category);
            if (stageIndices.TryGetValue(key, out int idx))
            {
                stages[idx] = stages[idx] with
                {
                    Elapsed = stages[idx].Elapsed + elapsed,
                    AllocatedBytes = stages[idx].AllocatedBytes + allocatedBytes
                };
            }
            else
            {
                stageIndices[key] = stages.Count;
                stages.Add(new CompilationStageTiming(name, elapsed, category, allocatedBytes));
            }
        }
    }

    /// <summary>Runs <paramref name="action"/> and records its elapsed duration and current-thread managed allocations under <paramref name="name"/>/<paramref name="category"/>.</summary>
    public void Measure(string name, string category, Action action)
    {
        long allocStart = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        try
        {
            action();
        }
        finally
        {
            long alloc = GC.GetAllocatedBytesForCurrentThread() - allocStart;
            Record(name, category, Stopwatch.GetTimestamp() - start, alloc);
            // If this sub-stage ran on a Parallel.Invoke worker off the pass owner thread, include its alloc in the enclosing pass total.
            RecordWorkerAlloc(alloc);
        }
    }

    /// <summary>Materializes a <see cref="CompilationPhaseTimers"/> snapshot including parallel I/O, lex, parse, pass, and future codegen timings.</summary>
    public CompilationPhaseTimers BuildTimers(TimeSpan syntaxWall, TimeSpan semanticWall, TimeSpan? loweringOverride = null)
    {
        TimeSpan io = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref fileIoTicks));
        TimeSpan lex = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref lexTicks));
        TimeSpan parse = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref parseTicks));
        TimeSpan reparse = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref reparseTicks));
        TimeSpan lowering = loweringOverride ?? Stopwatch.GetElapsedTime(0, Interlocked.Read(ref loweringTicks));
        TimeSpan codeGen = Stopwatch.GetElapsedTime(0, Interlocked.Read(ref codeGenTicks));

        var allStages = new List<CompilationStageTiming>(stages.Count + 4);
        if (io > TimeSpan.Zero)
            allStages.Add(new CompilationStageTiming("FileRead", io, "io", Interlocked.Read(ref fileIoAlloc)));
        if (lex > TimeSpan.Zero)
            allStages.Add(new CompilationStageTiming("Lex", lex, "syntax", Interlocked.Read(ref lexAlloc)));
        if (parse > TimeSpan.Zero)
            allStages.Add(new CompilationStageTiming("Parse", parse, "syntax", Interlocked.Read(ref parseAlloc)));
        if (reparse > TimeSpan.Zero)
            allStages.Add(new CompilationStageTiming("Reparse", reparse, "syntax", Interlocked.Read(ref reparseAlloc)));

        lock (gate)
        {
            allStages.AddRange(stages);
        }

        if (lowering > TimeSpan.Zero)
            allStages.Add(new CompilationStageTiming("Lowering", lowering, "codegen"));
        if (codeGen > TimeSpan.Zero)
            allStages.Add(new CompilationStageTiming("CodeGen", codeGen, "codegen"));

        return new CompilationPhaseTimers(
            Syntax: syntaxWall,
            SemanticAnalysis: semanticWall,
            Lowering: lowering,
            Lexing: lex,
            Parsing: parse,
            FileIO: io,
            CodeGen: codeGen,
            Stages: allStages);
    }
}
