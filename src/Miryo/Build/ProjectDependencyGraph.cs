using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Miryo.Build;

/// <summary>
/// Represents a dependency graph (DAG) of workspace projects with cycle detection and topological tier scheduling.
/// </summary>
public sealed class ProjectDependencyGraph
{
    private readonly Dictionary<string, MahoProject> projectsByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MahoProject> projectsByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<MahoProject, HashSet<MahoProject>> directDependencies = [];
    private readonly Dictionary<MahoProject, HashSet<MahoProject>> directDependents = [];

    /// <summary> All projects participating in this dependency graph. </summary>
    public IReadOnlyList<MahoProject> AllProjects { get; }

    /// <summary> Projects partitioned into topological execution tiers. </summary>
    public IReadOnlyList<IReadOnlyList<MahoProject>> Tiers { get; }

    /// <summary>
    /// Builds the dependency graph for <paramref name="projects"/>, optionally loading out-of-workspace
    /// referenced <c>.mhpr</c> projects from disk, validates acyclicity, and computes topological tiers.
    /// </summary>
    public ProjectDependencyGraph(IEnumerable<MahoProject> projects, bool resolveExternalReferences = false)
    {
        var all = new List<MahoProject>(projects);

        foreach (var project in all)
        {
            string canonicalPath = Path.GetFullPath(project.ProjectFilePath);
            projectsByPath[canonicalPath] = project;
            projectsByName.TryAdd(project.ProjectName, project);
        }

        if (resolveExternalReferences)
            ExpandExternalDependencies(all);

        AllProjects = all;

        foreach (var project in AllProjects)
        {
            directDependencies[project] = [];
            directDependents[project] = [];
        }

        foreach (var project in AllProjects)
        {
            foreach (string resolvedPath in EnumerateResolvedReferencePaths(project))
            {
                if (projectsByPath.TryGetValue(resolvedPath, out var referencedProject))
                {
                    if (directDependencies[project].Add(referencedProject))
                        directDependents[referencedProject].Add(project);
                }
            }
        }

        DetectCycles();
        Tiers = ComputeTiers(AllProjects);
    }

    /// <summary>
    /// Builds a complete dependency graph rooted at a single project by recursively loading
    /// all referenced <c>.mhpr</c> dependencies on disk, validating acyclicity, and computing tiers.
    /// </summary>
    public static ProjectDependencyGraph BuildFromRoot(MahoProject rootProject)
    {
        ArgumentNullException.ThrowIfNull(rootProject);
        var loaded = new Dictionary<string, MahoProject>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<MahoProject>();

        string rootPath = Path.GetFullPath(rootProject.ProjectFilePath);
        loaded[rootPath] = rootProject;
        queue.Enqueue(rootProject);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (string resolvedPath in EnumerateResolvedReferencePaths(current))
            {
                if (loaded.ContainsKey(resolvedPath))
                    continue;

                if (!File.Exists(resolvedPath))
                    throw new FileNotFoundException($"Referenced project not found: {resolvedPath}", resolvedPath);

                var depProject = MiryoBuildSystem.LoadProject(resolvedPath);
                loaded[resolvedPath] = depProject;
                queue.Enqueue(depProject);
            }
        }

        return new ProjectDependencyGraph(loaded.Values, resolveExternalReferences: false);
    }

    /// <summary> Recursively loads referenced <c>.mhpr</c> files outside the initial workspace project list when present on disk. </summary>
    private void ExpandExternalDependencies(List<MahoProject> all)
    {
        var queue = new Queue<MahoProject>(all);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (string resolvedPath in EnumerateResolvedReferencePaths(current))
            {
                if (projectsByPath.ContainsKey(resolvedPath))
                    continue;

                if (!File.Exists(resolvedPath))
                    continue;

                var externalProject = MiryoBuildSystem.LoadProject(resolvedPath);
                projectsByPath[resolvedPath] = externalProject;
                projectsByName.TryAdd(externalProject.ProjectName, externalProject);
                all.Add(externalProject);
                queue.Enqueue(externalProject);
            }
        }
    }

    /// <summary> Enumerates resolved canonical target paths for all project references declared on <paramref name="project"/>. </summary>
    private static IEnumerable<string> EnumerateResolvedReferencePaths(MahoProject project)
    {
        if (project.References.Count > 0)
        {
            foreach (var refEntry in project.References)
            {
                if (!string.IsNullOrWhiteSpace(refEntry.Path))
                    yield return MiryoBuildSystem.ResolveProjectReferencePath(project.ProjectDirectory, refEntry.Path);
            }
            yield break;
        }

        foreach (string refSpec in project.ProjectsReferenced)
        {
            MiryoBuildSystem.ParseReferenceSpec(refSpec, out _, out string refPath);
            if (!string.IsNullOrWhiteSpace(refPath))
                yield return MiryoBuildSystem.ResolveProjectReferencePath(project.ProjectDirectory, refPath);
        }
    }

    /// <summary>
    /// Finds a workspace project by its logical name, <c>Workspace/Project</c> qualifier, or project file path.
    /// </summary>
    public MahoProject? FindProject(string nameOrPath)
    {
        if (projectsByName.TryGetValue(nameOrPath, out var proj))
            return proj;

        int slashIdx = nameOrPath.LastIndexOf('/');
        if (slashIdx > 0 && slashIdx < nameOrPath.Length - 1)
        {
            string wsPart = nameOrPath[..slashIdx].Trim();
            string projPart = nameOrPath[(slashIdx + 1)..].Trim();
            var qualified = AllProjects.FirstOrDefault(p =>
                string.Equals(p.ProjectName, projPart, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(p.OwningWorkspaceName, wsPart, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(p.OwningWorkspaceBreadcrumb?.Replace(" / ", "/", StringComparison.Ordinal), wsPart, StringComparison.OrdinalIgnoreCase)));
            if (qualified is not null)
                return qualified;
        }

        string fullPath = Path.GetFullPath(nameOrPath);
        if (projectsByPath.TryGetValue(fullPath, out proj))
            return proj;

        return null;
    }

    /// <summary> Resolves a project name or workspace wildcard (e.g. <c>Tools/*</c>) to matching workspace projects. </summary>
    public IReadOnlyList<MahoProject> ResolveTargets(string spec)
    {
        if (spec.EndsWith("/*", StringComparison.Ordinal))
        {
            string wsName = spec[..^2].Trim();
            return AllProjects
                .Where(p => string.Equals(p.OwningWorkspaceName, wsName, StringComparison.OrdinalIgnoreCase) ||
                            (p.OwningWorkspaceBreadcrumb?.Split(" / ", StringSplitOptions.TrimEntries)
                                .Contains(wsName, StringComparer.OrdinalIgnoreCase) == true))
                .ToList();
        }

        var single = FindProject(spec);
        return single is not null ? [single] : [];
    }

    /// <summary> Returns direct workspace dependencies of the given project. </summary>
    public IReadOnlySet<MahoProject> GetDirectDependencies(MahoProject project) =>
        directDependencies.TryGetValue(project, out var deps) ? deps : new HashSet<MahoProject>();

    /// <summary> Returns all transitive workspace dependencies of the given project. </summary>
    public IReadOnlySet<MahoProject> GetTransitiveDependencies(MahoProject project)
    {
        var visited = new HashSet<MahoProject>();
        TraverseDependencies(project, visited);
        visited.Remove(project);
        return visited;
    }

    /// <summary> Recursively collects <paramref name="current"/> and all of its transitive dependencies into <paramref name="visited"/>. </summary>
    private void TraverseDependencies(MahoProject current, HashSet<MahoProject> visited)
    {
        if (!visited.Add(current))
            return;

        if (directDependencies.TryGetValue(current, out var deps))
        {
            foreach (var dep in deps)
                TraverseDependencies(dep, visited);
        }
    }

    /// <summary>
    /// Computes a pruned topological execution plan containing only the targeted projects and their required transitive dependencies.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<MahoProject>> GetExecutionPlan(IEnumerable<string> targetProjectNames)
    {
        var targets = new HashSet<MahoProject>();
        var missing = new List<string>();

        foreach (string name in targetProjectNames)
        {
            var resolved = ResolveTargets(name);
            if (resolved.Count > 0)
            {
                foreach (var p in resolved)
                    targets.Add(p);
            }
            else
            {
                missing.Add(name);
            }
        }

        if (missing.Count > 0)
        {
            string available = string.Join(", ", projectsByName.Keys.OrderBy(k => k));
            throw new InvalidOperationException(
                $"Project{(missing.Count == 1 ? string.Empty : "s")} '{string.Join("', '", missing)}' not found in workspace.\n" +
                $"Available projects: {available}");
        }

        var requiredProjects = new HashSet<MahoProject>();
        foreach (var target in targets)
        {
            requiredProjects.Add(target);
            foreach (var dep in GetTransitiveDependencies(target))
                requiredProjects.Add(dep);
        }

        return ComputeTiers(requiredProjects);
    }

    /// <summary> Traverses the graph to verify there are no cyclic project dependencies, throwing if a cycle is found. </summary>
    private void DetectCycles()
    {
        var visited = new HashSet<MahoProject>();
        var inStack = new HashSet<MahoProject>();
        var path = new List<MahoProject>();

        foreach (var project in AllProjects)
        {
            if (!visited.Contains(project))
            {
                if (DfsCycleCheck(project, visited, inStack, path, out var cyclePath))
                {
                    string cycleTrace = string.Join(" -> ", cyclePath.Select(p => $"'{p.ProjectName}'"));
                    throw new InvalidOperationException($"Cyclic project dependency detected in workspace: {cycleTrace}");
                }
            }
        }
    }

    /// <summary> Performs a depth-first cycle check from <paramref name="current"/> and returns the cycle trace if one is found. </summary>
    private bool DfsCycleCheck(
        MahoProject current,
        HashSet<MahoProject> visited,
        HashSet<MahoProject> inStack,
        List<MahoProject> path,
        out List<MahoProject> cyclePath)
    {
        visited.Add(current);
        inStack.Add(current);
        path.Add(current);

        if (directDependencies.TryGetValue(current, out var deps))
        {
            foreach (var dep in deps)
            {
                if (!visited.Contains(dep))
                {
                    if (DfsCycleCheck(dep, visited, inStack, path, out cyclePath))
                        return true;
                }
                else if (inStack.Contains(dep))
                {
                    int startIndex = path.IndexOf(dep);
                    cyclePath = path.Skip(startIndex).Concat([dep]).ToList();
                    return true;
                }
            }
        }

        path.RemoveAt(path.Count - 1);
        inStack.Remove(current);
        cyclePath = [];
        return false;
    }

    /// <summary>
    /// Partitions <paramref name="candidateProjects"/> into ordered topological tiers using Kahn's algorithm,
    /// sorting projects alphabetically within each tier.
    /// </summary>
    private IReadOnlyList<IReadOnlyList<MahoProject>> ComputeTiers(IEnumerable<MahoProject> candidateProjects)
    {
        var subset = new HashSet<MahoProject>(candidateProjects);
        var inDegree = new Dictionary<MahoProject, int>();

        foreach (var p in subset)
        {
            int internalDeps = directDependencies[p].Count(dep => subset.Contains(dep));
            inDegree[p] = internalDeps;
        }

        var tiers = new List<IReadOnlyList<MahoProject>>();
        var resolved = new HashSet<MahoProject>();

        while (resolved.Count < subset.Count)
        {
            var currentTier = new List<MahoProject>();

            foreach (var p in subset)
            {
                if (!resolved.Contains(p) && inDegree[p] == 0)
                    currentTier.Add(p);
            }

            if (currentTier.Count == 0)
            {
                var remaining = subset.Where(p => !resolved.Contains(p)).Select(p => p.ProjectName);
                throw new InvalidOperationException($"Unresolvable dependency cycle among projects: {string.Join(", ", remaining)}");
            }

            currentTier.Sort((a, b) => string.Compare(a.ProjectName, b.ProjectName, StringComparison.Ordinal));
            tiers.Add(currentTier);

            foreach (var p in currentTier)
            {
                resolved.Add(p);

                foreach (var dep in directDependents[p])
                {
                    if (subset.Contains(dep) && inDegree.ContainsKey(dep))
                        inDegree[dep]--;
                }
            }
        }

        return tiers;
    }
}
