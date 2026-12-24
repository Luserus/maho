using EishoCodec;
using Maho.Lowering.Metadata;
using Maho.Resolution;

namespace Maho.Lowering;

/// <summary>Output artifacts produced by <see cref="Lowerer"/>.</summary>
public sealed class LoweringResult
{
    public required byte[] MetadataBytes { get; init; }
    public byte[]? DebugBytes { get; init; }
    public byte[]? BundleBytes { get; init; }
    public required EishoEmitOptions Options { get; init; }
}

/// <summary>
/// Orchestrates post-resolution lowering into Eisho binary metadata (and future EIL / native stages),
/// mirroring <see cref="Resolver"/> on the frontend.
/// </summary>
public sealed class Lowerer
{
    /// <summary>Lowers an analyzed <see cref="Compilation"/> directly into Eisho <c>.eim</c> metadata in memory.</summary>
    public static LoweringResult Lower(Compilation compilation, EishoEmitOptions? options = null)
    {
        return LowerMetadata(compilation.Context, options);
    }

    /// <summary>Lowers a resolved <see cref="ResolutionContext"/> directly into Eisho binary artifacts.</summary>
    internal static LoweringResult LowerMetadata(ResolutionContext resolution, EishoEmitOptions? options = null)
    {
        var effectiveOptions = options ?? EishoEmitOptions.Dev;
        var loweringContext = new LoweringContext(resolution, effectiveOptions);
        new MetadataLowerer().Lower(loweringContext);

        byte[] eim = loweringContext.Builder.BuildMetadata(effectiveOptions);
        byte[]? debug = effectiveOptions.DebugLevel != EishoDebugLevel.None
            ? loweringContext.Builder.BuildDebug(effectiveOptions.DebugLevel)
            : null;
        byte[]? bundle = effectiveOptions.EmitMode == EishoEmitMode.Bundle
            ? loweringContext.Builder.BuildBundle(effectiveOptions)
            : null;

        return new LoweringResult
        {
            MetadataBytes = eim,
            DebugBytes = debug,
            BundleBytes = bundle,
            Options = effectiveOptions
        };
    }

    /// <summary>Convenience shortcut returning raw <c>.eim</c> bytes for an analyzed <see cref="Compilation"/>.</summary>
    public static byte[] LowerToMetadataBytes(Compilation compilation, EishoEmitOptions? options = null)
        => Lower(compilation, options).MetadataBytes;
}
