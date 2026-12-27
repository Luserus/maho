using System.Collections.Generic;

namespace Miryo.Build;

/// <summary>
/// Configuration parsed from a Miryo workspace file (<c>.mrws</c>).
/// </summary>
public sealed class MiryoWorkspaceConfiguration
{
    /// <summary> Optional logical name of the workspace. </summary>
    public string? Name { get; init; }

    /// <summary> Whether this workspace is explicitly declared as a repository root workspace. </summary>
    public bool Root { get; init; }

    /// <summary> Optional workspace version (also acts as fallback shared version). </summary>
    public string? Version { get; init; }

    /// <summary> Optional workspace Maho toolchain version (inherited by inner workspaces/projects). </summary>
    public string? ToolchainVersion { get; init; }

    /// <summary>
    /// Relative paths or glob patterns specifying member projects (<c>.mhpr</c>), project directories, or nested workspaces (<c>.mrws</c>).
    /// </summary>
    public string[] Members { get; init; } = [];

    /// <summary>
    /// Names of projects or workspace patterns to build by default when no specific project is targeted on the command line.
    /// </summary>
    public string[] Default { get; init; } = [];

    /// <summary> Relative path glob patterns to exclude from member discovery. </summary>
    public string[] Exclude { get; init; } = [];

    /// <summary> Workspace-wide shared configuration inherited by nested workspaces and member projects. </summary>
    public MiryoWorkspaceSharedConfiguration? Shared { get; init; }

    /// <summary> Optional ultimate bin directory where final compiled outputs are staged (defaults to <c>bin</c>). </summary>
    public string? BinDirectory { get; init; }

    /// <summary> Optional intermediate object/cache directory (defaults to <c>obj</c>). </summary>
    public string? ObjDirectory { get; init; }

    /// <summary> Optional named build profiles (e.g. debug, release). </summary>
    public Dictionary<string, MiryoWorkspaceSharedConfiguration> Profiles { get; init; } = [];
}
