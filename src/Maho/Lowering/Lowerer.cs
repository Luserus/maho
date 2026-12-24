using EishoCodec;
using Maho.Lowering.IL;
using Maho.Lowering.Metadata;
using Maho.Resolution;

namespace Maho.Lowering;

/// <summary>Output artifacts produced by <see cref="Lowerer"/>.</summary>
public sealed class LoweringResult
{
    public required byte[] MetadataBytes { get; init; }
    public byte[]? IlBytes { get; init; }
    public byte[]? DebugBytes { get; init; }
    public byte[]? BundleBytes { get; init; }
    public required EishoEmitOptions Options { get; init; }
}

/// <summary>
/// Orchestrates post-resolution lowering into Eisho binary metadata and unified EIL bytecode,
/// mirroring <see cref="Resolver"/> on the frontend.
/// </summary>
public sealed class Lowerer
{
    /// <summary>Lowers an analyzed <see cref="Compilation"/> directly into Eisho binary artifacts in memory.</summary>
    public static LoweringResult Lower(Compilation compilation, EishoEmitOptions? options = null)
    {
        return LowerMetadata(compilation.Context, options);
    }

    /// <summary>Lowers a resolved <see cref="ResolutionContext"/> directly into Eisho binary artifacts.</summary>
    internal static LoweringResult LowerMetadata(ResolutionContext resolution, EishoEmitOptions? options = null)
    {
        var effectiveOptions = options ?? EishoEmitOptions.Dev;
        var loweringContext = new LoweringContext(resolution, effectiveOptions);

        // Stage 1: Metadata tables & heaps
        new MetadataLowerer().Lower(loweringContext);

        // Stage 2: Unified EIL bytecode (concrete + open generic tail)
        IlLowerer.Lower(loweringContext);

        byte[] eim = loweringContext.Builder.BuildMetadata(effectiveOptions);
        byte[]? il = effectiveOptions.EmbedIl || effectiveOptions.SplitIl || effectiveOptions.EmitMode == EishoEmitMode.Bundle
            ? loweringContext.Builder.BuildIl(effectiveOptions.OpenGenerics != EishoFilterScope.None)
            : null;
        byte[]? debug = effectiveOptions.DebugLevel != EishoDebugLevel.None
            ? loweringContext.Builder.BuildDebug(effectiveOptions.DebugLevel)
            : null;
        byte[]? bundle = effectiveOptions.EmitMode == EishoEmitMode.Bundle
            ? loweringContext.Builder.BuildBundle(effectiveOptions)
            : null;

        return new LoweringResult
        {
            MetadataBytes = eim,
            IlBytes = il,
            DebugBytes = debug,
            BundleBytes = bundle,
            Options = effectiveOptions
        };
    }

    /// <summary>Convenience shortcut returning raw <c>.eim</c> bytes for an analyzed <see cref="Compilation"/>.</summary>
    public static byte[] LowerToMetadataBytes(Compilation compilation, EishoEmitOptions? options = null)
        => Lower(compilation, options).MetadataBytes;
}
