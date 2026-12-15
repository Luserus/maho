using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Miryo.Build;

/// <summary>
/// Represents a loaded Miryo workspace comprising direct projects, nested sub-workspaces,
/// inherited configuration, and global dependency graph.
/// </summary>
public sealed class MiryoWorkspace
{
    /// <summary> Logical name of the workspace. </summary>
    public string Name { get; }

    /// <summary> Whether this workspace is explicitly marked as a root workspace. </summary>
    public bool IsRoot { get; }

    /// <summary> Effective version of the workspace (own or inherited). </summary>
    public string? Version { get; }

    /// <summary> Effective Maho toolchain version of the workspace (own or inherited). </summary>
    public string? ToolchainVersion { get; }

    /// <summary> Directory containing the workspace file. </summary>
    public string WorkspaceDirectory { get; }

    /// <summary> Full path to the <c>.mrws</c> workspace file. </summary>
    public string WorkspaceFilePath { get; }

    /// <summary> The parsed configuration object. </summary>
    public MiryoWorkspaceConfiguration Configuration { get; }

    /// <summary> Direct member projects owned immediately by this workspace. </summary>
    public IReadOnlyList<MahoProject> DirectProjects { get; }

    /// <summary> All flattened member projects participating in this workspace hierarchy. </summary>
    public IReadOnlyList<MahoProject> Projects { get; }

    /// <summary> Map of project names to member projects. </summary>
    public IReadOnlyDictionary<string, MahoProject> ProjectsByName { get; }

    /// <summary> Target directory for intermediate build artifacts produced within this workspace. </summary>
    public string TargetDirectory { get; }

    /// <summary> Ultimate bin directory where final compiled artifacts are collected. </summary>
    public string BinDirectory { get; }

    /// <summary> Dependency graph and topological build scheduler for member projects. </summary>
    public ProjectDependencyGraph DependencyGraph { get; }

    /// <summary> Nested child workspaces included by this workspace. </summary>
    public IReadOnlyList<MiryoWorkspace> ChildWorkspaces { get; }

    /// <summary>
    /// Initializes a <see cref="MiryoWorkspace"/> with its member projects, nested child workspaces,
    /// resolved output directories, and constructed <see cref="ProjectDependencyGraph"/>.
    /// </summary>
    public MiryoWorkspace(
        string name,
        string workspaceDirectory,
        string workspaceFilePath,
        MiryoWorkspaceConfiguration configuration,
        IReadOnlyList<MahoProject> projects,
        IReadOnlyList<MiryoWorkspace> childWorkspaces,
        string? customTargetDirectory = null,
        IReadOnlyList<MahoProject>? directProjects = null,
        string? effectiveVersion = null,
        string? effectiveToolchainVersion = null,
        string? effectiveTargetDirectory = null,
        string? effectiveBinDirectory = null)
    {
        Name = name;
        IsRoot = configuration.Root;
        Version = effectiveVersion ?? configuration.Version;
        ToolchainVersion = effectiveToolchainVersion ?? configuration.ToolchainVersion;
        WorkspaceDirectory = workspaceDirectory;
        WorkspaceFilePath = workspaceFilePath;
        Configuration = configuration;
        Projects = projects;
        DirectProjects = directProjects ?? projects;
        ChildWorkspaces = childWorkspaces;

        var byName = new Dictionary<string, MahoProject>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in projects)
            byName[p.ProjectName] = p;
        ProjectsByName = byName;

        string target = customTargetDirectory
            ?? effectiveTargetDirectory
            ?? configuration.TargetDirectory
            ?? "target";

        TargetDirectory = Path.IsPathRooted(target)
            ? Path.GetFullPath(target)
            : Path.GetFullPath(Path.Combine(workspaceDirectory, target));

        string binDir = effectiveBinDirectory
            ?? configuration.BinDirectory
            ?? "bin";

        BinDirectory = Path.IsPathRooted(binDir)
            ? Path.GetFullPath(binDir)
            : Path.GetFullPath(Path.Combine(workspaceDirectory, binDir));

        DependencyGraph = new ProjectDependencyGraph(projects, resolveExternalReferences: true);
    }

    /// <summary> Finds a direct or nested child workspace by name. </summary>
    public MiryoWorkspace? FindWorkspace(string name)
    {
        if (string.Equals(Name, name, StringComparison.OrdinalIgnoreCase))
            return this;

        foreach (var child in ChildWorkspaces)
        {
            var found = child.FindWorkspace(name);
            if (found is not null)
                return found;
        }

        return null;
    }
}
