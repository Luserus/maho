using System.Collections.Generic;

namespace Miryo.Build;

/// <summary>
/// Workspace-level configuration properties that nested workspaces and member projects can inherit.
/// Also reused for named workspace profiles.
/// </summary>
public sealed class MiryoWorkspaceSharedConfiguration
{
    /// <summary> Default version inherited by member projects that do not specify one. </summary>
    public string? Version { get; init; }

    /// <summary> Default toolchain major.minor version inherited by inner workspaces and projects. </summary>
    public string? ToolchainVersion { get; init; }

    /// <summary> Default output type (<c>bin</c> or <c>lib</c>) inherited by member projects. </summary>
    public MahoOutputType? OutputType { get; init; }

    /// <summary> Default unified bin directory inherited by inner workspaces and projects. </summary>
    public string? BinDirectory { get; init; }

    /// <summary> Default intermediate object/cache directory inherited by inner workspaces and projects. </summary>
    public string? ObjDirectory { get; init; }

    /// <summary> Default implicit top-level setting for member projects. </summary>
    public bool? ImplicitTopLevel { get; init; }

    /// <summary> Default allow-managed setting for member projects. </summary>
    public bool? AllowManaged { get; init; }

    /// <summary> Default project-wide unsafe permission for member projects that do not explicitly set it. </summary>
    public bool? GlobalUnsafeEnabled { get; init; }

    /// <summary> Default warnings-as-errors flag for member projects. </summary>
    public bool? WarningsAsErrors { get; init; }

    /// <summary> Default optimization preference (<c>Blended</c>, <c>Size</c>, <c>Speed</c>) or explicit LLVM level (<c>O0</c>–<c>O3</c>, <c>Os</c>, <c>Oz</c>) for member projects. </summary>
    public string? Optimization { get; init; }

    /// <summary> Shared conditional compilation defines merged into member projects. </summary>
    public string[] Defines { get; init; } = [];

    /// <summary> Shared global type aliases applied across all member projects. </summary>
    public Dictionary<string, string> GlobalAliases { get; init; } = [];

    /// <summary> Additional compiler arguments merged into member projects. </summary>
    public string[] CompilerArgs { get; init; } = [];

    /// <summary> Optional target OS hint inherited by member projects. </summary>
    public string? TargetOS { get; init; }

    /// <summary> Optional target CPU architecture hint inherited by member projects. </summary>
    public string? TargetArch { get; init; }

    /// <summary> Shared project references inherited by member projects. </summary>
    public ProjectReferenceEntry[] References { get; init; } = [];

    /// <summary> Optional output packaging mode (<c>native</c>, <c>split</c>, or <c>bundle</c>). </summary>
    public MiryoEmitMode? Emit { get; init; }

    /// <summary> Optional list of sections to embed into a native binary. </summary>
    public string[]? Embed { get; init; }

    /// <summary> Optional list of companion split artifacts to emit next to a native binary. </summary>
    public string[]? Split { get; init; }

    /// <summary> Optional debug symbol level (<c>none</c>, <c>lines</c>, or <c>full</c>). </summary>
    public MiryoDebugLevel? Debug { get; init; }

    /// <summary> Optional fine-grained Eisho metadata emission configuration. </summary>
    public MiryoMetadataConfiguration? Metadata { get; init; }

    /// <summary> Optional <c>EXT\0</c> extension section modes keyed by role or vendor tag. </summary>
    public Dictionary<string, MiryoExtensionMode>? Extensions { get; init; }
    public MiryoLinkConfiguration? Link { get; init; }

    /// <summary> Returns the combined Eisho emission configuration declared on this shared/profile block. </summary>
    public MiryoEmitConfiguration ToEmitConfiguration() => new()
    {
        Emit = Emit,
        Embed = Embed,
        Split = Split,
        Debug = Debug,
        Metadata = Metadata,
        Extensions = Extensions
    };
}
