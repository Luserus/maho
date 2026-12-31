using System.Collections.Generic;
using System.Diagnostics;
using EishoCodec;
using Maho.Diagnostics;
using Maho.Lowering.IL;
using Maho.Lowering.Metadata;
using Maho.Resolution;

namespace Maho.Lowering;

/// <summary>Output artifacts produced by <see cref="Lowerer"/>.</summary>
public sealed class LoweringResult
{
    /// <summary>Unified Eisho module image (<c>.eim</c>) containing both metadata tables and binary <c>#IL</c>.</summary>
    public required byte[] MetadataBytes { get; init; }
    /// <summary>Human-readable Eisho IL text (<c>.eil</c>) formatted from the module's <c>#IL</c> section.</summary>
    public string? IlText { get; init; }
    public byte[]? DebugBytes { get; init; }
    public required EishoEmitOptions Options { get; init; }
    /// <summary>Diagnostics emitted during metadata/IL lowering.</summary>
    public IReadOnlyList<DiagnosticInfo> Diagnostics { get; init; } = [];
    public long MetadataLowerTicks { get; init; }
    public long IlLowerTicks { get; init; }
    public long BuildMetadataTicks { get; init; }
    public long FormatIlTextTicks { get; init; }
    public long BuildDebugTicks { get; init; }
    public long MetadataLowerAllocBytes { get; init; }
    public long IlLowerAllocBytes { get; init; }
    public long BuildMetadataAllocBytes { get; init; }
    public long FormatIlTextAllocBytes { get; init; }
    public long BuildDebugAllocBytes { get; init; }
    public long TotalTicks => MetadataLowerTicks + IlLowerTicks + BuildMetadataTicks + FormatIlTextTicks + BuildDebugTicks;
}

/// <summary>
/// Orchestrates post-resolution lowering into unified Eisho modules (<c>.eim</c>: metadata + binary EIL)
/// and optional human-readable IL text (<c>.eil</c>), mirroring <see cref="Resolver"/> on the frontend.
/// </summary>
public sealed class Lowerer
{
    /// <summary>Lowers an analyzed <see cref="Compilation"/> directly into Eisho artifacts in memory.</summary>
    public static LoweringResult Lower(Compilation compilation, EishoEmitOptions? options = null, bool emitIlText = false)
    {
        return LowerMetadata(compilation.Context, options, emitIlText);
    }

    /// <summary>Lowers a resolved <see cref="ResolutionContext"/> directly into Eisho artifacts.</summary>
    internal static LoweringResult LowerMetadata(ResolutionContext resolution, EishoEmitOptions? options = null, bool emitIlText = false)
    {
        var effectiveOptions = options ?? EishoEmitOptions.Dev;
        var loweringContext = new LoweringContext(resolution, effectiveOptions);
        int diagStart = loweringContext.Diagnostics.Diagnostics.Count;

        // Stage 1: Metadata tables & heaps
        long a0 = System.GC.GetAllocatedBytesForCurrentThread();
        long t0 = Stopwatch.GetTimestamp();
        new MetadataLowerer().Lower(loweringContext);
        long metaLowerTicks = Stopwatch.GetElapsedTime(t0).Ticks;
        long metaLowerAlloc = System.GC.GetAllocatedBytesForCurrentThread() - a0;

        // Stage 2: Unified EIL bytecode (concrete + open generic tail)
        long a1 = System.GC.GetAllocatedBytesForCurrentThread();
        long t1 = Stopwatch.GetTimestamp();
        IlLowerer.Lower(loweringContext);
        long ilLowerTicks = Stopwatch.GetElapsedTime(t1).Ticks;
        long ilLowerAlloc = System.GC.GetAllocatedBytesForCurrentThread() - a1;

        long a2 = System.GC.GetAllocatedBytesForCurrentThread();
        long t2 = Stopwatch.GetTimestamp();
        byte[] eim = loweringContext.Builder.BuildMetadata(effectiveOptions);
        long buildMetaTicks = Stopwatch.GetElapsedTime(t2).Ticks;
        long buildMetaAlloc = System.GC.GetAllocatedBytesForCurrentThread() - a2;

        string? ilText = null;
        long formatIlTicks = 0;
        long formatIlAlloc = 0;
        if (emitIlText)
        {
            long a3 = System.GC.GetAllocatedBytesForCurrentThread();
            long t3 = Stopwatch.GetTimestamp();
            var scopes = new System.Collections.Generic.List<EishoCodec.Tables.LocalScopeRow>(loweringContext.Builder.LocalScopes.Count);
            for (int i = 0; i < loweringContext.Builder.LocalScopes.Count; i++)
                scopes.Add(loweringContext.Builder.LocalScopes[i]);
            ilText = EishoBuilder.FormatIlText(new EishoReader(eim, verifyCrc: false), localScopes: scopes);
            formatIlTicks = Stopwatch.GetElapsedTime(t3).Ticks;
            formatIlAlloc = System.GC.GetAllocatedBytesForCurrentThread() - a3;
        }

        long debugTicks = 0;
        long debugAlloc = 0;
        byte[]? debug = null;
        if (effectiveOptions.DebugLevel != EishoDebugLevel.None)
        {
            long a4 = System.GC.GetAllocatedBytesForCurrentThread();
            long t4 = Stopwatch.GetTimestamp();
            debug = loweringContext.Builder.BuildDebug(effectiveOptions.DebugLevel);
            debugTicks = Stopwatch.GetElapsedTime(t4).Ticks;
            debugAlloc = System.GC.GetAllocatedBytesForCurrentThread() - a4;
        }

        IReadOnlyList<DiagnosticInfo> lowerDiagnostics = [];
        int diagEnd = loweringContext.Diagnostics.Diagnostics.Count;
        if (diagEnd > diagStart)
        {
            var list = new List<DiagnosticInfo>(diagEnd - diagStart);
            var allDiags = loweringContext.Diagnostics.Diagnostics;
            for (int i = diagStart; i < diagEnd; i++)
                list.Add(DiagnosticInfo.FromDiagnostic(allDiags[i]));
            lowerDiagnostics = list;
        }

        return new LoweringResult
        {
            MetadataBytes = eim,
            IlText = ilText,
            DebugBytes = debug,
            Options = effectiveOptions,
            Diagnostics = lowerDiagnostics,
            MetadataLowerTicks = metaLowerTicks,
            IlLowerTicks = ilLowerTicks,
            BuildMetadataTicks = buildMetaTicks,
            FormatIlTextTicks = formatIlTicks,
            BuildDebugTicks = debugTicks,
            MetadataLowerAllocBytes = metaLowerAlloc,
            IlLowerAllocBytes = ilLowerAlloc,
            BuildMetadataAllocBytes = buildMetaAlloc,
            FormatIlTextAllocBytes = formatIlAlloc,
            BuildDebugAllocBytes = debugAlloc
        };
    }

    /// <summary>Convenience shortcut returning unified <c>.eim</c> bytes for an analyzed <see cref="Compilation"/>.</summary>
    public static byte[] LowerToMetadataBytes(Compilation compilation, EishoEmitOptions? options = null)
        => Lower(compilation, options).MetadataBytes;
}
