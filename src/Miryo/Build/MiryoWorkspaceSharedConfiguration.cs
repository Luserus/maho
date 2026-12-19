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

    /// <summary> Default intermediate target directory inherited by inner workspaces and projects. </summary>
    public string? TargetDirectory { get; init; }

    /// <summary> Default ultimate bin directory inherited by inner workspaces and projects. </summary>
    public string? BinDirectory { get; init; }

    /// <summary> Default implicit top-level setting for member projects. </summary>
    public bool? ImplicitTopLevel { get; init; }

    /// <summary> Default allow-managed setting for member projects. </summary>
    public bool? AllowManaged { get; init; }

    /// <summary> Default project-wide unsafe permission for member projects that do not explicitly set it. </summary>
    public bool? GlobalUnsafeEnabled { get; init; }

    /// <summary> Default warnings-as-errors flag for member projects. </summary>
    public bool? WarningsAsErrors { get; init; }

    /// <summary> Default optimization level for member projects. </summary>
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
}
