using EishoCodec;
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

        // Stage 1: Metadata tables & heaps
        new MetadataLowerer().Lower(loweringContext);

        // Stage 2: Unified EIL bytecode (concrete + open generic tail)
        IlLowerer.Lower(loweringContext);

        byte[] eim = loweringContext.Builder.BuildMetadata(effectiveOptions);
        string? ilText = null;
        if (emitIlText)
        {
            var scopes = new System.Collections.Generic.List<EishoCodec.Tables.LocalScopeRow>(loweringContext.Builder.LocalScopes.Count);
            for (int i = 0; i < loweringContext.Builder.LocalScopes.Count; i++)
                scopes.Add(loweringContext.Builder.LocalScopes[i]);
            ilText = EishoBuilder.FormatIlText(new EishoReader(eim, verifyCrc: false), localScopes: scopes);
        }
        byte[]? debug = effectiveOptions.DebugLevel != EishoDebugLevel.None
            ? loweringContext.Builder.BuildDebug(effectiveOptions.DebugLevel)
            : null;

        return new LoweringResult
        {
            MetadataBytes = eim,
            IlText = ilText,
            DebugBytes = debug,
            Options = effectiveOptions
        };
    }

    /// <summary>Convenience shortcut returning unified <c>.eim</c> bytes for an analyzed <see cref="Compilation"/>.</summary>
    public static byte[] LowerToMetadataBytes(Compilation compilation, EishoEmitOptions? options = null)
        => Lower(compilation, options).MetadataBytes;
}
