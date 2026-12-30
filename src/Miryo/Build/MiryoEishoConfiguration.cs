using System;
using System.Collections.Generic;

namespace Miryo.Build;

/// <summary>Named optimization preference for native code generation via LLVM.</summary>
public enum MiryoOptimizationPreference
{
    Blended,
    Size,
    Speed
}

/// <summary>Parses and maps build optimization preferences to Clang/LLVM optimization flags.</summary>
public static class MiryoOptimization
{
    /// <summary>Parses a named optimization preference (<c>Blended</c>, <c>Size</c>, or <c>Speed</c>), case-insensitively.</summary>
    public static bool TryParsePreference(string? raw, out MiryoOptimizationPreference preference)
    {
        preference = MiryoOptimizationPreference.Blended;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "blended":
                preference = MiryoOptimizationPreference.Blended;
                return true;
            case "size":
                preference = MiryoOptimizationPreference.Size;
                return true;
            case "speed":
                preference = MiryoOptimizationPreference.Speed;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Resolves an optional optimization setting to a Clang/LLVM optimization flag (<c>-O0</c>, <c>-O1</c>,
    /// <c>-O2</c>, <c>-O3</c>, <c>-Os</c>, or <c>-Oz</c>).
    /// Defaults to <c>-O2</c> (<see cref="MiryoOptimizationPreference.Blended"/>) for release builds and <c>-O0</c> for debug builds.
    /// </summary>
    public static bool TryResolveFlag(string? raw, bool isRelease, out string clangFlag, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            clangFlag = isRelease ? "-O2" : "-O0";
            return true;
        }

        string key = raw.Trim().ToLowerInvariant();
        if (key.StartsWith('-'))
            key = key[1..];

        clangFlag = key switch
        {
            "blended" => "-O2",
            "size" => "-Oz",
            "speed" => "-O3",
            "debug" or "none" or "o0" => "-O0",
            "o1" => "-O1",
            "o2" => "-O2",
            "o3" => "-O3",
            "os" => "-Os",
            "oz" => "-Oz",
            _ => string.Empty
        };

        if (clangFlag.Length == 0)
        {
            error = $"Invalid optimization value '{raw}'. Expected 'Blended', 'Size', 'Speed', or an LLVM level ('O0', 'O1', 'O2', 'O3', 'Os', 'Oz').";
            return false;
        }
        return true;
    }
}

/// <summary>Output packaging mode for Eisho builds.</summary>
public enum MiryoEmitMode
{
    Native,
    Split
}

/// <summary>Debug symbol emission level.</summary>
public enum MiryoDebugLevel
{
    None,
    Lines,
    Full
}

/// <summary>Scope filter for monomorphs, open generics, mangled names, and constant values.</summary>
public enum MiryoFilterScope
{
    None,
    Exported,
    All
}

/// <summary>Visibility filter for reflection metadata.</summary>
public enum MiryoVisibilityScope
{
    Public,
    Exported,
    All
}

/// <summary>Custom attribute emission filter.</summary>
public enum MiryoAttributeScope
{
    None,
    Runtime,
    All
}

/// <summary>Section compression algorithm.</summary>
public enum MiryoCompression
{
    None,
    Lz4,
    Zstd
}

/// <summary>Native library linking mode for <c>Link: { ... }</c> in <c>.mrpr</c> / <c>.mrws</c>.</summary>
public enum MiryoLinkMode
{
    Dynamic,
    Static
}

/// <summary>Native library linking configuration (<c>Link: { Default, SearchPaths, RPath, Libraries }</c>).</summary>
public sealed record MiryoLinkConfiguration
{
    public MiryoLinkMode? Default { get; init; }
    public string[]? SearchPaths { get; init; }
    public string[]? RPath { get; init; }
    public Dictionary<string, MiryoLinkMode>? Libraries { get; init; }

    public static MiryoLinkConfiguration? Merge(
        MiryoLinkConfiguration? lower,
        MiryoLinkConfiguration? higher)
    {
        if (lower is null) return higher;
        if (higher is null) return lower;

        Dictionary<string, MiryoLinkMode>? libs = null;
        if (lower.Libraries is not null || higher.Libraries is not null)
        {
            libs = new Dictionary<string, MiryoLinkMode>(StringComparer.OrdinalIgnoreCase);
            if (lower.Libraries is not null)
                foreach (var (k, v) in lower.Libraries) libs[k] = v;
            if (higher.Libraries is not null)
                foreach (var (k, v) in higher.Libraries) libs[k] = v;
        }

        return new MiryoLinkConfiguration
        {
            Default = higher.Default ?? lower.Default,
            SearchPaths = higher.SearchPaths ?? lower.SearchPaths,
            RPath = higher.RPath ?? lower.RPath,
            Libraries = libs
        };
    }
}

/// <summary>Placement mode for <c>EXT\0</c> extension sections.</summary>
public enum MiryoExtensionMode
{
    None,
    Split,
    Embed
}

/// <summary>Named metadata emission preset.</summary>
public enum MiryoMetadataPreset
{
    Minimal,
    AotReflect,
    AotJit,
    Portable,
    Dev
}

/// <summary>
/// Tier 3 precomputed accelerator table toggles (<c>0x25..0x2A</c>).
/// Nullable fields allow clean layered merging across workspace <c>Shared</c>, project <c>.mrpr</c>, and <c>Profiles</c>.
/// </summary>
public sealed record MiryoAcceleratorsConfiguration
{
    public bool? NamespaceIndex { get; init; }
    public bool? LinearizedBases { get; init; }
    public bool? TypeLayouts { get; init; }
    public bool? FieldLayouts { get; init; }
    public bool? VTables { get; init; }
    public bool? OwnershipSummaries { get; init; }

    public static MiryoAcceleratorsConfiguration? Merge(
        MiryoAcceleratorsConfiguration? lower,
        MiryoAcceleratorsConfiguration? higher)
    {
        if (lower is null) return higher;
        if (higher is null) return lower;
        return new MiryoAcceleratorsConfiguration
        {
            NamespaceIndex = higher.NamespaceIndex ?? lower.NamespaceIndex,
            LinearizedBases = higher.LinearizedBases ?? lower.LinearizedBases,
            TypeLayouts = higher.TypeLayouts ?? lower.TypeLayouts,
            FieldLayouts = higher.FieldLayouts ?? lower.FieldLayouts,
            VTables = higher.VTables ?? lower.VTables,
            OwnershipSummaries = higher.OwnershipSummaries ?? lower.OwnershipSummaries
        };
    }
}

/// <summary>
/// Fine-grained <c>Metadata: { ... }</c> configuration block shared by <c>.mrpr</c> and <c>.mrws</c>.
/// </summary>
public sealed record MiryoMetadataConfiguration
{
    public MiryoMetadataPreset? Preset { get; init; }
    public bool? Deterministic { get; init; }
    public MiryoVisibilityScope? Visibility { get; init; }
    public MiryoFilterScope? Monomorphs { get; init; }
    public MiryoFilterScope? OpenGenerics { get; init; }
    public MiryoAcceleratorsConfiguration? Accelerators { get; init; }
    public bool? Intrinsics { get; init; }
    public MiryoAttributeScope? Attributes { get; init; }
    public bool? ParamNames { get; init; }
    public MiryoFilterScope? MangledNames { get; init; }
    public MiryoFilterScope? ConstValues { get; init; }
    public MiryoCompression? Compression { get; init; }

    public static MiryoMetadataConfiguration? Merge(
        MiryoMetadataConfiguration? lower,
        MiryoMetadataConfiguration? higher)
    {
        if (lower is null) return higher;
        if (higher is null) return lower;
        return new MiryoMetadataConfiguration
        {
            Preset = higher.Preset ?? lower.Preset,
            Deterministic = higher.Deterministic ?? lower.Deterministic,
            Visibility = higher.Visibility ?? lower.Visibility,
            Monomorphs = higher.Monomorphs ?? lower.Monomorphs,
            OpenGenerics = higher.OpenGenerics ?? lower.OpenGenerics,
            Accelerators = MiryoAcceleratorsConfiguration.Merge(lower.Accelerators, higher.Accelerators),
            Intrinsics = higher.Intrinsics ?? lower.Intrinsics,
            Attributes = higher.Attributes ?? lower.Attributes,
            ParamNames = higher.ParamNames ?? lower.ParamNames,
            MangledNames = higher.MangledNames ?? lower.MangledNames,
            ConstValues = higher.ConstValues ?? lower.ConstValues,
            Compression = higher.Compression ?? lower.Compression
        };
    }
}

/// <summary>
/// Combined Eisho emission, embedding, companion split, debug, metadata, and extension settings.
/// </summary>
public sealed record MiryoEmitConfiguration
{
    public MiryoEmitMode? Emit { get; init; }
    public string[]? Embed { get; init; }
    public string[]? Split { get; init; }
    public MiryoDebugLevel? Debug { get; init; }
    public MiryoMetadataConfiguration? Metadata { get; init; }
    public Dictionary<string, MiryoExtensionMode>? Extensions { get; init; }

    public static MiryoEmitConfiguration Merge(
        MiryoEmitConfiguration? lower,
        MiryoEmitConfiguration? higher)
    {
        if (lower is null) return higher ?? new MiryoEmitConfiguration();
        if (higher is null) return lower;

        Dictionary<string, MiryoExtensionMode>? mergedExtensions = null;
        if (lower.Extensions is not null || higher.Extensions is not null)
        {
            mergedExtensions = new Dictionary<string, MiryoExtensionMode>(StringComparer.OrdinalIgnoreCase);
            if (lower.Extensions is not null)
            {
                foreach (var (k, v) in lower.Extensions)
                    mergedExtensions[k] = v;
            }
            if (higher.Extensions is not null)
            {
                foreach (var (k, v) in higher.Extensions)
                    mergedExtensions[k] = v;
            }
        }

        return new MiryoEmitConfiguration
        {
            Emit = higher.Emit ?? lower.Emit,
            Embed = higher.Embed ?? lower.Embed,
            Split = higher.Split ?? lower.Split,
            Debug = higher.Debug ?? lower.Debug,
            Metadata = MiryoMetadataConfiguration.Merge(lower.Metadata, higher.Metadata),
            Extensions = mergedExtensions
        };
    }

    /// <summary>Expands any <c>Preset</c> and computes effective concrete emission settings.</summary>
    public MiryoResolvedEmitOptions Resolve()
    {
        var preset = Metadata?.Preset ?? MiryoMetadataPreset.Minimal;
        var resolved = preset switch
        {
            MiryoMetadataPreset.AotReflect => new MiryoResolvedEmitOptions
            {
                Emit = MiryoEmitMode.Native,
                EmbedMeta = true,
                Visibility = MiryoVisibilityScope.Exported,
                IncludeTypeLayouts = true,
                IncludeVTables = true,
                Monomorphs = MiryoFilterScope.Exported,
                OpenGenerics = MiryoFilterScope.None,
                Attributes = MiryoAttributeScope.Runtime
            },
            MiryoMetadataPreset.AotJit => new MiryoResolvedEmitOptions
            {
                Emit = MiryoEmitMode.Native,
                EmbedMeta = true,
                EmbedIl = true,
                Visibility = MiryoVisibilityScope.Exported,
                IncludeTypeLayouts = true,
                IncludeVTables = true,
                IncludeOwnershipSummaries = true,
                Monomorphs = MiryoFilterScope.All,
                OpenGenerics = MiryoFilterScope.All,
                Attributes = MiryoAttributeScope.Runtime
            },
            MiryoMetadataPreset.Portable => new MiryoResolvedEmitOptions
            {
                Emit = MiryoEmitMode.Split,
                EmbedMeta = true,
                EmbedIl = true,
                IncludeNamespaceIndex = true,
                IncludeLinearizedBases = true,
                IncludeTypeLayouts = true,
                IncludeVTables = true,
                IncludeOwnershipSummaries = true,
                Monomorphs = MiryoFilterScope.All,
                OpenGenerics = MiryoFilterScope.All,
                Attributes = MiryoAttributeScope.Runtime
            },
            MiryoMetadataPreset.Dev => new MiryoResolvedEmitOptions
            {
                Emit = MiryoEmitMode.Split,
                IncludeNamespaceIndex = true,
                IncludeLinearizedBases = true,
                IncludeTypeLayouts = true,
                IncludeFieldLayouts = true,
                IncludeVTables = true,
                IncludeOwnershipSummaries = true,
                Monomorphs = MiryoFilterScope.All,
                OpenGenerics = MiryoFilterScope.All,
                Visibility = MiryoVisibilityScope.All,
                IncludeParamNames = true,
                MangledNames = MiryoFilterScope.All,
                Attributes = MiryoAttributeScope.All,
                IncludeIntrinsics = true,
                ConstValues = MiryoFilterScope.All,
                Debug = MiryoDebugLevel.Full,
                Deterministic = true
            },
            _ => new MiryoResolvedEmitOptions()
        };

        var emitMode = Emit ?? resolved.Emit;
        bool embedMeta = resolved.EmbedMeta;
        bool embedIl = resolved.EmbedIl;
        bool embedDebug = resolved.EmbedDebug;
        var embedExtensions = new List<string>(resolved.EmbedExtensions);
        if (Embed is not null)
        {
            embedMeta = false;
            embedIl = false;
            embedDebug = false;
            embedExtensions.Clear();
            foreach (string raw in Embed)
            {
                switch (raw.Trim().ToLowerInvariant())
                {
                    case "all":
                        embedMeta = true;
                        embedIl = true;
                        embedDebug = true;
                        break;
                    case "meta":
                    case "metadata":
                        embedMeta = true;
                        break;
                    case "il":
                    case "eil":
                        embedIl = true;
                        embedMeta = true;
                        break;
                    case "debug":
                    case "dbg":
                        embedDebug = true;
                        break;
                    default:
                        if (!string.IsNullOrWhiteSpace(raw))
                            embedExtensions.Add(raw.Trim());
                        break;
                }
            }
        }

        bool splitDebug = resolved.SplitDebug;
        bool splitExtensions = resolved.SplitExtensions;
        if (Split is not null)
        {
            splitDebug = false;
            splitExtensions = false;
            foreach (string raw in Split)
            {
                switch (raw.Trim().ToLowerInvariant())
                {
                    case "all":
                        splitDebug = true;
                        splitExtensions = true;
                        break;
                    case "debug":
                    case "dbg":
                        splitDebug = true;
                        break;
                    case "ext":
                    case "extensions":
                        splitExtensions = true;
                        break;
                }
            }
        }

        var meta = Metadata;
        var acc = meta?.Accelerators;
        var extensions = Extensions is not null
            ? new Dictionary<string, MiryoExtensionMode>(Extensions, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, MiryoExtensionMode>(StringComparer.OrdinalIgnoreCase);

        return resolved with
        {
            Emit = emitMode,
            EmbedMeta = embedMeta || embedIl,
            EmbedIl = embedIl,
            EmbedDebug = embedDebug,
            EmbedExtensions = [.. embedExtensions],
            SplitDebug = splitDebug,
            SplitExtensions = splitExtensions,
            Debug = Debug ?? resolved.Debug,
            Deterministic = meta?.Deterministic ?? resolved.Deterministic,
            Visibility = meta?.Visibility ?? resolved.Visibility,
            Monomorphs = meta?.Monomorphs ?? resolved.Monomorphs,
            OpenGenerics = meta?.OpenGenerics ?? resolved.OpenGenerics,
            IncludeNamespaceIndex = acc?.NamespaceIndex ?? resolved.IncludeNamespaceIndex,
            IncludeLinearizedBases = acc?.LinearizedBases ?? resolved.IncludeLinearizedBases,
            IncludeTypeLayouts = acc?.TypeLayouts ?? resolved.IncludeTypeLayouts,
            IncludeFieldLayouts = acc?.FieldLayouts ?? resolved.IncludeFieldLayouts,
            IncludeVTables = acc?.VTables ?? resolved.IncludeVTables,
            IncludeOwnershipSummaries = acc?.OwnershipSummaries ?? resolved.IncludeOwnershipSummaries,
            IncludeIntrinsics = meta?.Intrinsics ?? resolved.IncludeIntrinsics,
            Attributes = meta?.Attributes ?? resolved.Attributes,
            IncludeParamNames = meta?.ParamNames ?? resolved.IncludeParamNames,
            MangledNames = meta?.MangledNames ?? resolved.MangledNames,
            ConstValues = meta?.ConstValues ?? resolved.ConstValues,
            Compression = meta?.Compression ?? resolved.Compression,
            Extensions = extensions
        };
    }
}

/// <summary>Concrete resolved emission settings after applying preset expansion and layered overrides.</summary>
public sealed record MiryoResolvedEmitOptions
{
    public MiryoEmitMode Emit { get; init; } = MiryoEmitMode.Native;
    public bool EmbedMeta { get; init; }
    public bool EmbedIl { get; init; }
    public bool EmbedDebug { get; init; }
    public string[] EmbedExtensions { get; init; } = [];
    public bool SplitDebug { get; init; }
    public bool SplitExtensions { get; init; }
    public bool IncludeNamespaceIndex { get; init; }
    public bool IncludeLinearizedBases { get; init; }
    public bool IncludeTypeLayouts { get; init; }
    public bool IncludeFieldLayouts { get; init; }
    public bool IncludeVTables { get; init; }
    public bool IncludeOwnershipSummaries { get; init; }
    public MiryoFilterScope Monomorphs { get; init; } = MiryoFilterScope.Exported;
    public MiryoFilterScope OpenGenerics { get; init; } = MiryoFilterScope.Exported;
    public MiryoVisibilityScope Visibility { get; init; } = MiryoVisibilityScope.Exported;
    public bool IncludeParamNames { get; init; } = true;
    public MiryoFilterScope MangledNames { get; init; } = MiryoFilterScope.Exported;
    public MiryoAttributeScope Attributes { get; init; } = MiryoAttributeScope.Runtime;
    public bool IncludeIntrinsics { get; init; } = true;
    public MiryoFilterScope ConstValues { get; init; } = MiryoFilterScope.Exported;
    public MiryoDebugLevel Debug { get; init; } = MiryoDebugLevel.None;
    public MiryoCompression Compression { get; init; } = MiryoCompression.None;
    public bool Deterministic { get; init; } = true;
    public IReadOnlyDictionary<string, MiryoExtensionMode> Extensions { get; init; } =
        new Dictionary<string, MiryoExtensionMode>(StringComparer.OrdinalIgnoreCase);
}

