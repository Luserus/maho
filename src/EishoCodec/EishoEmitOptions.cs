using System.Collections.Generic;

namespace EishoCodec;

public enum EishoEmitMode : byte
{
    Native = 0,
    Split = 1,
    Bundle = 2
}

public enum EishoFilterScope : byte
{
    None = 0,
    Exported = 1,
    All = 2
}

public enum EishoVisibilityScope : byte
{
    Public = 0,
    Exported = 1,
    All = 2
}

public enum EishoAttributeScope : byte
{
    None = 0,
    Runtime = 1,
    All = 2
}

public enum EishoDebugLevel : byte
{
    None = 0,
    Lines = 1,
    Full = 2
}

public enum EishoCompression : byte
{
    None = 0,
    Lz4 = 1,
    Zstd = 2
}

public enum EishoExtensionMode : byte
{
    None = 0,
    Split = 1,
    Embed = 2
}

/// <summary>
/// Granular emission, stripping, accelerator, debug, extension, and packaging options for Eisho output.
/// </summary>
public sealed record EishoEmitOptions
{
    public EishoEmitMode EmitMode { get; init; } = EishoEmitMode.Native;

    // Native embedding flags (default minimal AOT: all false)
    public bool EmbedMeta { get; init; }
    public bool EmbedIl { get; init; }
    public bool EmbedDebug { get; init; }
    public List<string> EmbedExtensions { get; init; } = [];

    // Companion split files next to a native binary
    public bool SplitMeta { get; init; }
    public bool SplitIl { get; init; }
    public bool SplitDebug { get; init; }
    public bool SplitExtensions { get; init; }

    // Tier 3 precomputed accelerator tables
    public bool IncludeNamespaceIndex { get; init; }
    public bool IncludeLinearizedBases { get; init; }
    public bool IncludeTypeLayouts { get; init; }
    public bool IncludeFieldLayouts { get; init; }
    public bool IncludeVTables { get; init; }
    public bool IncludeOwnershipSummaries { get; init; }

    // Generics & metadata detail
    public EishoFilterScope Monomorphs { get; init; } = EishoFilterScope.Exported;
    public EishoFilterScope OpenGenerics { get; init; } = EishoFilterScope.Exported;
    public EishoVisibilityScope Visibility { get; init; } = EishoVisibilityScope.Exported;
    public bool IncludeParamNames { get; init; } = true;
    public EishoFilterScope MangledNames { get; init; } = EishoFilterScope.Exported;
    public EishoAttributeScope Attributes { get; init; } = EishoAttributeScope.Runtime;
    public bool IncludeIntrinsics { get; init; } = true;
    public EishoFilterScope ConstValues { get; init; } = EishoFilterScope.Exported;

    // Debug, compression, determinism
    public EishoDebugLevel DebugLevel { get; init; } = EishoDebugLevel.None;
    public EishoCompression Compression { get; init; } = EishoCompression.None;
    public bool Deterministic { get; init; } = true;

    /// <summary>Effective flag indicating metadata must be embedded (<see cref="EmbedIl"/> implies <see cref="EmbedMeta"/>).</summary>
    public bool EffectiveEmbedMeta => EmbedMeta || EmbedIl;

    /// <summary>Minimal lean AOT preset (no embedded metadata, IL, debug, or extensions).</summary>
    public static EishoEmitOptions Minimal => new();

    /// <summary>AOT native binary with embedded reflection metadata (no IL).</summary>
    public static EishoEmitOptions AotReflect => new()
    {
        EmitMode = EishoEmitMode.Native,
        EmbedMeta = true,
        Visibility = EishoVisibilityScope.Exported,
        IncludeTypeLayouts = true,
        IncludeVTables = true,
        Monomorphs = EishoFilterScope.Exported,
        OpenGenerics = EishoFilterScope.None,
        Attributes = EishoAttributeScope.Runtime
    };

    /// <summary>AOT native binary with reflection, open generic IL tail, and cross-platform EIL support.</summary>
    public static EishoEmitOptions AotJit => new()
    {
        EmitMode = EishoEmitMode.Native,
        EmbedMeta = true,
        EmbedIl = true,
        Visibility = EishoVisibilityScope.Exported,
        IncludeTypeLayouts = true,
        IncludeVTables = true,
        IncludeOwnershipSummaries = true,
        Monomorphs = EishoFilterScope.All,
        OpenGenerics = EishoFilterScope.All,
        Attributes = EishoAttributeScope.Runtime
    };

    /// <summary>Portable single-file <c>.eib</c> bundle (metadata + EIL, no native machine code).</summary>
    public static EishoEmitOptions Portable => new()
    {
        EmitMode = EishoEmitMode.Bundle,
        EmbedMeta = true,
        EmbedIl = true,
        IncludeNamespaceIndex = true,
        IncludeLinearizedBases = true,
        IncludeTypeLayouts = true,
        IncludeVTables = true,
        IncludeOwnershipSummaries = true,
        Monomorphs = EishoFilterScope.All,
        OpenGenerics = EishoFilterScope.All,
        Attributes = EishoAttributeScope.Runtime
    };

    /// <summary>Incremental development preset: split files, all accelerators, full debug info, deterministic.</summary>
    public static EishoEmitOptions Dev => new()
    {
        EmitMode = EishoEmitMode.Split,
        IncludeNamespaceIndex = true,
        IncludeLinearizedBases = true,
        IncludeTypeLayouts = true,
        IncludeFieldLayouts = true,
        IncludeVTables = true,
        IncludeOwnershipSummaries = true,
        Monomorphs = EishoFilterScope.All,
        OpenGenerics = EishoFilterScope.All,
        Visibility = EishoVisibilityScope.All,
        IncludeParamNames = true,
        MangledNames = EishoFilterScope.All,
        Attributes = EishoAttributeScope.All,
        IncludeIntrinsics = true,
        ConstValues = EishoFilterScope.All,
        DebugLevel = EishoDebugLevel.Full,
        Deterministic = true
    };
}

