using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Miryo.Build;

/// <summary>
/// Discovers, recursively resolves, validates, and loads Miryo workspace hierarchies with option inheritance.
/// </summary>
public static class MiryoWorkspaceLoader
{
    private sealed record WorkspaceInheritanceContext(
        string? Version,
        string? ToolchainVersion,
        MahoOutputType? OutputType,
        string? TargetDirectory,
        string? BinDirectory,
        bool? ImplicitTopLevel,
        bool? AllowManaged,
        bool? GlobalUnsafeEnabled,
        bool? WarningsAsErrors,
        string? Optimization,
        string? TargetOS,
        string? TargetArch,
        IReadOnlyList<ProjectReferenceEntry> References,
        IReadOnlyList<string> Defines,
        IReadOnlyDictionary<string, string> GlobalAliases,
        IReadOnlyList<string> CompilerArgs,
        MiryoEmitConfiguration? SharedEmit,
        MiryoEmitConfiguration? ProfileEmit);

    /// <summary>
    /// Loads a Miryo workspace from disk, resolving member projects and nested sub-workspaces.
    /// </summary>
    public static MiryoWorkspace Load(string workspaceFilePath, string? customTargetDirectory = null, string? profileName = null)
    {
        string fullPath = Path.GetFullPath(workspaceFilePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Workspace file not found: {fullPath}", fullPath);

        var callStack = new HashSet<string>(StringComparer.Ordinal);
        return LoadInternal(fullPath, callStack, parentContext: null, breadcrumb: null, depth: 0, customTargetDirectory: customTargetDirectory, profileName: profileName);
    }

    /// <summary>
    /// Recursively loads a workspace and its nested child workspaces while tracking <paramref name="callStack"/>
    /// for cycle detection, enforcing root constraints, and propagating inherited configuration.
    /// </summary>
    private static MiryoWorkspace LoadInternal(
        string workspaceFilePath,
        HashSet<string> callStack,
        WorkspaceInheritanceContext? parentContext,
        string? breadcrumb,
        int depth,
        string? customTargetDirectory,
        string? profileName)
    {
        string canonicalPath = Path.GetFullPath(workspaceFilePath);
        if (!callStack.Add(canonicalPath))
        {
            var chain = callStack.Concat([canonicalPath]).Select(Path.GetFileName);
            throw new InvalidOperationException($"Cyclic workspace reference detected: {string.Join(" -> ", chain)}");
        }

        string workspaceDir = Path.GetDirectoryName(canonicalPath)!;
        string configText = File.ReadAllText(canonicalPath);
        var config = MahoProjectFileParser.ParseWorkspace(configText);

        string workspaceName = config.Name
            ?? Path.GetFileNameWithoutExtension(canonicalPath);

        if (depth > 0 && config.Root)
        {
            throw new InvalidOperationException(
                $"Nested workspace '{workspaceName}' ('{canonicalPath}') cannot declare 'Root: true'.");
        }

        string currentBreadcrumb = string.IsNullOrEmpty(breadcrumb)
            ? workspaceName
            : $"{breadcrumb} / {workspaceName}";

        var effectiveContext = MergeWorkspaceContext(parentContext, config, workspaceDir, profileName);

        var childWorkspaces = new List<MiryoWorkspace>();
        var directProjects = new List<MahoProject>();
        var projects = new Dictionary<string, MahoProject>(StringComparer.Ordinal);

        var candidatePaths = ResolveMemberPaths(workspaceDir, config.Members, config.Exclude);

        foreach (string path in candidatePaths)
        {
            if (File.Exists(path))
            {
                string ext = Path.GetExtension(path);
                if (string.Equals(ext, ".mrws", StringComparison.OrdinalIgnoreCase))
                {
                    var childWs = LoadInternal(path, callStack, effectiveContext, currentBreadcrumb, depth + 1, customTargetDirectory, profileName);
                    childWorkspaces.Add(childWs);

                    foreach (var childProj in childWs.Projects)
                        projects[Path.GetFullPath(childProj.ProjectFilePath)] = childProj;
                }
                else if (MiryoBuildSystem.IsProjectFileExtension(ext))
                {
                    var proj = LoadAndApplyInherited(path, effectiveContext, workspaceName, currentBreadcrumb);
                    directProjects.Add(proj);
                    projects[Path.GetFullPath(proj.ProjectFilePath)] = proj;
                }
            }
            else if (Directory.Exists(path))
            {
                string? wsFile = MiryoBuildSystem.FindWorkspaceFile(path);
                if (wsFile != null)
                {
                    var childWs = LoadInternal(wsFile, callStack, effectiveContext, currentBreadcrumb, depth + 1, customTargetDirectory, profileName);
                    childWorkspaces.Add(childWs);

                    foreach (var childProj in childWs.Projects)
                        projects[Path.GetFullPath(childProj.ProjectFilePath)] = childProj;
                }
                else
                {
                    string? projFile = MiryoBuildSystem.FindProjectFile(path);
                    if (projFile != null)
                    {
                        var proj = LoadAndApplyInherited(projFile, effectiveContext, workspaceName, currentBreadcrumb);
                        directProjects.Add(proj);
                        projects[Path.GetFullPath(proj.ProjectFilePath)] = proj;
                    }
                    else
                    {
                        throw new FileNotFoundException($"No '.mrws', '.mrpr', or legacy '.mhpr' file found in workspace member directory: {path}", path);
                    }
                }
            }
            else
            {
                throw new FileNotFoundException($"Workspace member not found: {path}", path);
            }
        }

        callStack.Remove(canonicalPath);

        var projectList = projects.Values.ToList();
        return new MiryoWorkspace(
            workspaceName,
            workspaceDir,
            canonicalPath,
            config,
            projectList,
            childWorkspaces,
            customTargetDirectory,
            directProjects,
            effectiveContext.Version,
            effectiveContext.ToolchainVersion,
            effectiveContext.TargetDirectory,
            effectiveContext.BinDirectory);
    }

    /// <summary>
    /// Loads a member project from <paramref name="projectFilePath"/> and applies workspace-inherited
    /// defaults where project-level settings are unspecified.
    /// </summary>
    private static MahoProject LoadAndApplyInherited(
        string projectFilePath,
        WorkspaceInheritanceContext context,
        string owningWorkspaceName,
        string owningBreadcrumb)
    {
        var project = MiryoBuildSystem.LoadProject(projectFilePath);
        var cfg = project.Configuration;

        // Project-level explicit settings override workspace inherited settings
        var mergedAliases = new Dictionary<string, string>(context.GlobalAliases, StringComparer.Ordinal);
        foreach (var (k, v) in project.GlobalAliases)
            mergedAliases[k] = v;

        var mergedDefines = MergeUnique(context.Defines, cfg.Defines);
        var mergedCompilerArgs = MergeList(context.CompilerArgs, cfg.CompilerArgs);

        bool effectiveImplicitTopLevel = cfg.ImplicitTopLevel ?? context.ImplicitTopLevel ?? false;
        bool effectiveAllowManaged = cfg.AllowManaged ?? context.AllowManaged ?? true;
        bool effectiveUnsafe = cfg.GlobalUnsafeEnabled ?? context.GlobalUnsafeEnabled ?? false;
        bool effectiveWarningsAsErrors = cfg.WarningsAsErrors ?? context.WarningsAsErrors ?? false;
        string? effectiveVersion = cfg.Version ?? context.Version;
        string? effectiveToolchain = cfg.ToolchainVersion ?? context.ToolchainVersion;
        MahoOutputType effectiveOutputType = cfg.OutputType ?? context.OutputType ?? project.OutputType;
        string? effectiveOptimization = cfg.Optimization ?? context.Optimization;
        string? effectiveTargetOS = cfg.TargetOS ?? context.TargetOS;
        string? effectiveTargetArch = cfg.TargetArch ?? context.TargetArch;
        string? effectiveTargetDir = project.TargetDirectory ?? context.TargetDirectory;
        string? effectiveBinDir = project.BinDirectory ?? context.BinDirectory;

        var mergedReferences = MergeProjectReferences(context.References, project.References, project.ProjectDirectory);
        string[] mergedRefSpecs = mergedReferences.Select(r => r.ToSpecString()).ToArray();

        // Precedence: built-in defaults -> workspace Shared -> project .mrpr -> active Profile
        var mergedEmit = MiryoEmitConfiguration.Merge(
            MiryoEmitConfiguration.Merge(context.SharedEmit, cfg.ToEmitConfiguration()),
            context.ProfileEmit);

        return new MahoProject(
            project.ProjectName,
            project.ProjectDirectory,
            project.ProjectFilePath,
            cfg,
            project.SourceFiles,
            project.EntryFile,
            effectiveImplicitTopLevel,
            effectiveUnsafe,
            mergedRefSpecs,
            mergedAliases,
            moduleName: cfg.ModuleName,
            artifactName: cfg.ArtifactName,
            version: effectiveVersion,
            toolchainVersion: effectiveToolchain,
            outputType: effectiveOutputType,
            warningsAsErrors: effectiveWarningsAsErrors,
            optimization: effectiveOptimization,
            targetDirectory: effectiveTargetDir,
            binDirectory: effectiveBinDir,
            defines: mergedDefines,
            compilerArgs: mergedCompilerArgs,
            references: mergedReferences,
            owningWorkspaceName: owningWorkspaceName,
            owningWorkspaceBreadcrumb: owningBreadcrumb,
            allowManaged: effectiveAllowManaged,
            targetOS: effectiveTargetOS,
            targetArch: effectiveTargetArch,
            emitConfiguration: mergedEmit);
    }

    /// <summary>
    /// Merges parent workspace inheritance settings with the current workspace configuration,
    /// its <c>Shared</c> block, and any active named profile.
    /// </summary>
    private static WorkspaceInheritanceContext MergeWorkspaceContext(
        WorkspaceInheritanceContext? parent,
        MiryoWorkspaceConfiguration current,
        string workspaceDir,
        string? profileName)
    {
        var shared = current.Shared;
        MiryoWorkspaceSharedConfiguration? profile = null;
        if (!string.IsNullOrWhiteSpace(profileName) && current.Profiles.TryGetValue(profileName, out var foundProfile))
            profile = foundProfile;

        string? ownTargetRaw = profile?.TargetDirectory ?? shared?.TargetDirectory ?? current.TargetDirectory;
        string? resolvedTarget = ownTargetRaw is not null
            ? ResolveDir(workspaceDir, ownTargetRaw)
            : parent?.TargetDirectory;

        string? ownBinRaw = profile?.BinDirectory ?? shared?.BinDirectory ?? current.BinDirectory;
        string? resolvedBin = ownBinRaw is not null
            ? ResolveDir(workspaceDir, ownBinRaw)
            : parent?.BinDirectory;

        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (parent is not null)
        {
            foreach (var (k, v) in parent.GlobalAliases)
                aliases[k] = v;
        }
        if (shared is not null)
        {
            foreach (var (k, v) in shared.GlobalAliases)
                aliases[k] = v;
        }
        if (profile is not null)
        {
            foreach (var (k, v) in profile.GlobalAliases)
                aliases[k] = v;
        }

        var defines = MergeUnique(parent?.Defines, shared?.Defines, profile?.Defines);
        var compilerArgs = MergeList(parent?.CompilerArgs, shared?.CompilerArgs, profile?.CompilerArgs);
        var sharedRefs = MergeWorkspaceReferences(parent?.References, shared?.References, profile?.References, workspaceDir);

        var sharedEmit = MiryoEmitConfiguration.Merge(parent?.SharedEmit, shared?.ToEmitConfiguration());
        var profileEmit = MiryoEmitConfiguration.Merge(parent?.ProfileEmit, profile?.ToEmitConfiguration());

        return new WorkspaceInheritanceContext(
            Version: profile?.Version ?? shared?.Version ?? current.Version ?? parent?.Version,
            ToolchainVersion: profile?.ToolchainVersion ?? shared?.ToolchainVersion ?? current.ToolchainVersion ?? parent?.ToolchainVersion,
            OutputType: profile?.OutputType ?? shared?.OutputType ?? parent?.OutputType,
            TargetDirectory: resolvedTarget,
            BinDirectory: resolvedBin,
            ImplicitTopLevel: profile?.ImplicitTopLevel ?? shared?.ImplicitTopLevel ?? parent?.ImplicitTopLevel,
            AllowManaged: profile?.AllowManaged ?? shared?.AllowManaged ?? parent?.AllowManaged,
            GlobalUnsafeEnabled: profile?.GlobalUnsafeEnabled ?? shared?.GlobalUnsafeEnabled ?? parent?.GlobalUnsafeEnabled,
            WarningsAsErrors: profile?.WarningsAsErrors ?? shared?.WarningsAsErrors ?? parent?.WarningsAsErrors,
            Optimization: profile?.Optimization ?? shared?.Optimization ?? parent?.Optimization,
            TargetOS: profile?.TargetOS ?? shared?.TargetOS ?? parent?.TargetOS,
            TargetArch: profile?.TargetArch ?? shared?.TargetArch ?? parent?.TargetArch,
            References: sharedRefs,
            Defines: defines,
            GlobalAliases: aliases,
            CompilerArgs: compilerArgs,
            SharedEmit: sharedEmit,
            ProfileEmit: profileEmit);
    }

    /// <summary> Resolves <paramref name="dir"/> relative to <paramref name="baseDir"/> if not already rooted. </summary>
    private static string ResolveDir(string baseDir, string dir) =>
        Path.IsPathRooted(dir) ? Path.GetFullPath(dir) : Path.GetFullPath(Path.Combine(baseDir, dir));

    /// <summary> Merges inherited workspace references, resolving local paths relative to <paramref name="workspaceDir"/>. </summary>
    private static ProjectReferenceEntry[] MergeWorkspaceReferences(
        IReadOnlyList<ProjectReferenceEntry>? parentRefs,
        IReadOnlyList<ProjectReferenceEntry>? sharedRefs,
        IReadOnlyList<ProjectReferenceEntry>? profileRefs,
        string workspaceDir)
    {
        var byPath = new Dictionary<string, ProjectReferenceEntry>(StringComparer.Ordinal);
        var order = new List<string>();

        void AddRange(IReadOnlyList<ProjectReferenceEntry>? list, bool resolveAgainstWorkspace)
        {
            if (list is null)
                return;
            foreach (var r in list)
            {
                string canonical = resolveAgainstWorkspace
                    ? MiryoBuildSystem.ResolveProjectReferencePath(workspaceDir, r.Path)
                    : Path.GetFullPath(r.Path);
                if (!byPath.ContainsKey(canonical))
                    order.Add(canonical);
                byPath[canonical] = r with { Path = canonical };
            }
        }

        AddRange(parentRefs, resolveAgainstWorkspace: false);
        AddRange(sharedRefs, resolveAgainstWorkspace: true);
        AddRange(profileRefs, resolveAgainstWorkspace: true);
        return order.Select(k => byPath[k]).ToArray();
    }

    /// <summary> Merges inherited workspace references with explicit project references, preserving project overrides. </summary>
    private static ProjectReferenceEntry[] MergeProjectReferences(
        IReadOnlyList<ProjectReferenceEntry> inheritedRefs,
        IReadOnlyList<ProjectReferenceEntry> projectRefs,
        string projectDir)
    {
        if (inheritedRefs.Count == 0)
            return [.. projectRefs];

        var byPath = new Dictionary<string, ProjectReferenceEntry>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var r in inheritedRefs)
        {
            string canonical = Path.GetFullPath(r.Path);
            if (!byPath.ContainsKey(canonical))
                order.Add(canonical);
            byPath[canonical] = r;
        }

        foreach (var r in projectRefs)
        {
            string canonical = MiryoBuildSystem.ResolveProjectReferencePath(projectDir, r.Path);
            if (!byPath.ContainsKey(canonical))
                order.Add(canonical);
            byPath[canonical] = r;
        }

        return order.Select(k => byPath[k]).ToArray();
    }

    /// <summary> Concatenates string lists while preserving order and deduplicating entries. </summary>
    private static string[] MergeUnique(params IReadOnlyList<string>?[] lists)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var list in lists)
        {
            if (list is null) continue;
            foreach (string item in list)
            {
                if (seen.Add(item))
                    result.Add(item);
            }
        }
        return [.. result];
    }

    /// <summary> Concatenates non-null string lists in order while preserving all entries. </summary>
    private static string[] MergeList(params IReadOnlyList<string>?[] lists)
    {
        var result = new List<string>();
        foreach (var list in lists)
        {
            if (list is null) continue;
            result.AddRange(list);
        }
        return [.. result];
    }

    /// <summary>
    /// Expands workspace member patterns and applies <paramref name="excludePatterns"/> relative to
    /// <paramref name="baseDir"/>, returning sorted canonical member paths.
    /// </summary>
    internal static List<string> ResolveMemberPaths(string baseDir, string[] memberPatterns, string[] excludePatterns)
    {
        var results = new HashSet<string>(StringComparer.Ordinal);

        foreach (string rawPattern in memberPatterns)
        {
            string pattern = rawPattern.Trim();
            if (string.IsNullOrEmpty(pattern))
                continue;

            if (pattern.Contains('*') || pattern.Contains('?'))
            {
                var matches = ExpandGlob(baseDir, pattern);
                foreach (string m in matches)
                    results.Add(Path.GetFullPath(m));
            }
            else
            {
                string resolved = Path.IsPathRooted(pattern)
                    ? Path.GetFullPath(pattern)
                    : Path.GetFullPath(Path.Combine(baseDir, pattern));
                results.Add(resolved);
            }
        }

        if (excludePatterns.Length > 0)
        {
            var toRemove = new List<string>();
            foreach (string path in results)
            {
                if (GlobMatcher.IsExcluded(path, baseDir, excludePatterns))
                    toRemove.Add(path);
            }
            foreach (string rem in toRemove)
                results.Remove(rem);
        }

        return results.OrderBy(p => p, StringComparer.Ordinal).ToList();
    }

    /// <summary> Expands a single member glob pattern into matching directories and <c>.mhpr</c>/<c>.mrws</c> files. </summary>
    private static List<string> ExpandGlob(string baseDir, string pattern)
    {
        string normalized = pattern.Replace('\\', '/');
        int firstWildcard = normalized.IndexOfAny(['*', '?']);
        string fixedPrefix = normalized[..firstWildcard];
        int lastSlash = fixedPrefix.LastIndexOf('/');

        string searchRoot;
        string subPattern;

        if (lastSlash >= 0)
        {
            string rootPart = fixedPrefix[..lastSlash];
            searchRoot = Path.IsPathRooted(rootPart) ? Path.GetFullPath(rootPart) : Path.GetFullPath(Path.Combine(baseDir, rootPart));
            subPattern = normalized[(lastSlash + 1)..];
        }
        else
        {
            searchRoot = baseDir;
            subPattern = normalized;
        }

        if (!Directory.Exists(searchRoot))
            return [];

        bool recursive = subPattern.Contains("**/");
        var searchOption = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

        string fileSearchPattern = subPattern.Replace("**/", "");
        if (fileSearchPattern.Contains('/'))
            fileSearchPattern = Path.GetFileName(fileSearchPattern);

        if (string.IsNullOrWhiteSpace(fileSearchPattern))
            fileSearchPattern = "*";

        var matches = new List<string>();

        foreach (string dir in Directory.GetDirectories(searchRoot, "*", searchOption))
        {
            string rel = Path.GetRelativePath(baseDir, dir).Replace('\\', '/');
            if (GlobMatcher.WildcardMatch(rel, normalized) || GlobMatcher.WildcardMatch(Path.GetFileName(dir), fileSearchPattern))
                matches.Add(dir);
        }

        foreach (string file in Directory.GetFiles(searchRoot, "*", searchOption))
        {
            string ext = Path.GetExtension(file);
            if (MiryoBuildSystem.IsProjectFileExtension(ext) ||
                string.Equals(ext, ".mrws", StringComparison.OrdinalIgnoreCase))
            {
                string rel = Path.GetRelativePath(baseDir, file).Replace('\\', '/');
                if (GlobMatcher.WildcardMatch(rel, normalized) || GlobMatcher.WildcardMatch(Path.GetFileName(file), fileSearchPattern))
                    matches.Add(file);
            }
        }

        return matches;
    }
}
