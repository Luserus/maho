using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Miryo.Build;

/// <summary>
/// Represents a loaded project with its effective configuration and discovered source files.
/// </summary>
public sealed class MahoProject
{
    public string ProjectName { get; }
    /// <summary> Canonical PascalCase module symbol identity passed to <c>mahoc --module-name</c>. </summary>
    public string ModuleName { get; }
    /// <summary> Output binary/artifact filename on disk handled by Miryo. </summary>
    public string ArtifactName { get; }
    public string ProjectDirectory { get; }
    public string ProjectFilePath { get; }
    public MahoProjectConfiguration Configuration { get; }
    public IReadOnlyList<string> SourceFiles { get; }
    public string? EntryFile { get; }
    public bool ImplicitTopLevel { get; }
    public bool AllowManaged { get; }
    public bool GlobalUnsafeEnabled { get; }
    public bool WarningsAsErrors { get; }
    public string? Version { get; }
    public string? ToolchainVersion { get; }
    public MahoOutputType OutputType { get; }
    public string? Optimization { get; }
    public string? TargetOS { get; }
    public string? TargetArch { get; }
    public string? BinDirectory { get; }
    public string? ObjDirectory { get; }
    public IReadOnlyList<string> Defines { get; }
    public IReadOnlyList<string> CompilerArgs { get; }
    public IReadOnlyList<string> ProjectsReferenced { get; }
    public IReadOnlyList<ProjectReferenceEntry> References { get; }
    public IReadOnlyDictionary<string, string> GlobalAliases { get; }
    public MiryoEmitConfiguration EmitConfiguration { get; }
    public MiryoResolvedEmitOptions EmitOptions { get; }
    public string? OwningWorkspaceName { get; }
    public string? OwningWorkspaceBreadcrumb { get; }

    /// <summary>
    /// Initializes a <see cref="MahoProject"/> with its resolved paths, effective compiler options,
    /// references, and optional owning workspace metadata.
    /// </summary>
    public MahoProject(
        string projectName,
        string projectDirectory,
        string projectFilePath,
        MahoProjectConfiguration configuration,
        IReadOnlyList<string> sourceFiles,
        string? entryFile,
        bool implicitTopLevel,
        bool globalUnsafeEnabled,
        IReadOnlyList<string> projectsReferenced,
        IReadOnlyDictionary<string, string> globalAliases,
        string? moduleName = null,
        string? artifactName = null,
        string? version = null,
        string? toolchainVersion = null,
        MahoOutputType? outputType = null,
        bool warningsAsErrors = false,
        string? optimization = null,
        string? binDirectory = null,
        string? objDirectory = null,
        IReadOnlyList<string>? defines = null,
        IReadOnlyList<string>? compilerArgs = null,
        IReadOnlyList<ProjectReferenceEntry>? references = null,
        string? owningWorkspaceName = null,
        string? owningWorkspaceBreadcrumb = null,
        bool allowManaged = true,
        string? targetOS = null,
        string? targetArch = null,
        MiryoEmitConfiguration? emitConfiguration = null)
    {
        ProjectName = !string.IsNullOrWhiteSpace(configuration.Name) ? configuration.Name! : projectName;
        ModuleName = NormalizeModuleIdentifier(moduleName ?? configuration.ModuleName ?? ProjectName);
        ArtifactName = !string.IsNullOrWhiteSpace(artifactName ?? configuration.ArtifactName)
            ? (artifactName ?? configuration.ArtifactName)!
            : ToKebabCase(ProjectName);
        ProjectDirectory = projectDirectory;
        ProjectFilePath = projectFilePath;
        Configuration = configuration;
        SourceFiles = sourceFiles;
        EntryFile = entryFile;
        ImplicitTopLevel = implicitTopLevel;
        AllowManaged = allowManaged;
        GlobalUnsafeEnabled = globalUnsafeEnabled;
        WarningsAsErrors = warningsAsErrors;
        Version = version ?? configuration.Version;
        ToolchainVersion = toolchainVersion ?? configuration.ToolchainVersion;
        OutputType = outputType ?? configuration.OutputType ?? (!string.IsNullOrWhiteSpace(entryFile) || implicitTopLevel ? MahoOutputType.Bin : MahoOutputType.Lib);
        Optimization = optimization ?? configuration.Optimization;
        TargetOS = targetOS ?? configuration.TargetOS;
        TargetArch = targetArch ?? configuration.TargetArch;
        BinDirectory = binDirectory ?? configuration.BinDirectory;
        ObjDirectory = objDirectory ?? configuration.ObjDirectory;
        Defines = defines ?? configuration.Defines;
        CompilerArgs = compilerArgs ?? configuration.CompilerArgs;
        ProjectsReferenced = projectsReferenced;
        References = references ?? configuration.References;
        GlobalAliases = globalAliases;
        EmitConfiguration = emitConfiguration ?? configuration.ToEmitConfiguration();
        EmitOptions = EmitConfiguration.Resolve();
        OwningWorkspaceName = owningWorkspaceName;
        OwningWorkspaceBreadcrumb = owningWorkspaceBreadcrumb;
    }

    /// <summary> Normalizes a raw project or module name into a valid PascalCase Maho identifier. </summary>
    private static string NormalizeModuleIdentifier(string rawName)
    {
        var sb = new StringBuilder(rawName.Length);
        bool capitalizeNext = true;
        foreach (char c in rawName)
        {
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                sb.Append(capitalizeNext ? char.ToUpperInvariant(c) : c);
                capitalizeNext = false;
            }
            else
            {
                capitalizeNext = true;
            }
        }
        if (sb.Length == 0)
            return "App";
        if (char.IsDigit(sb[0]))
            sb.Insert(0, '_');
        return sb.ToString();
    }

    /// <summary> Converts a PascalCase or camelCase identifier into kebab-case for artifact naming. </summary>
    private static string ToKebabCase(string value)
    {
        var output = new StringBuilder(value.Length + 8);
        for (int i = 0; i < value.Length; i++)
        {
            if (i > 0 && char.IsUpper(value[i]) && (char.IsLower(value[i - 1]) || char.IsDigit(value[i - 1])))
                output.Append('-');
            output.Append(char.ToLowerInvariant(value[i]));
        }
        return output.ToString();
    }
}

/// <summary>
/// Build system services for project loading, source discovery, and dependency management.
/// Fully decoupled from the compiler library; compilation execution is performed via the CLI compiler.
/// </summary>
public static class MiryoBuildSystem
{
    /// <summary>
    /// Splits a project reference specification of the form <c>[Alias=]Path</c> into its optional
    /// extern alias and target path.
    /// </summary>
    public static void ParseReferenceSpec(string spec, out string? alias, out string path)
    {
        int eqIndex = spec.IndexOf('=');
        if (eqIndex > 0)
        {
            string candidate = spec[..eqIndex].Trim();
            if (candidate.Length > 0 && !candidate.Contains('/') && !candidate.Contains('\\'))
            {
                alias = candidate;
                path = spec[(eqIndex + 1)..].Trim();
                return;
            }
        }
        alias = null;
        path = spec;
    }

    /// <summary>
    /// Resolves a project reference target string against <paramref name="baseDirectory"/>, unwrapping
    /// unique <c>.mhpr</c> manifests when the target resolves to a directory.
    /// </summary>
    public static string ResolveProjectReferencePath(string baseDirectory, string referencePath)
    {
        string resolved = Path.IsPathRooted(referencePath)
            ? Path.GetFullPath(referencePath)
            : Path.GetFullPath(Path.Combine(baseDirectory, referencePath));

        if (Directory.Exists(resolved))
        {
            string? innerFile = FindProjectFile(resolved);
            if (innerFile is not null)
                return Path.GetFullPath(innerFile);
        }

        return resolved;
    }

    /// <summary>
    /// Resolves source files for compilation from a file or directory path.
    /// Filters for <c>*.mh</c> files in directories unless instructed otherwise by <paramref name="config"/>.
    /// </summary>
    public static string[] ResolveSourceFiles(string path, MahoProjectConfiguration? config = null)
    {
        if (File.Exists(path))
            return [Path.GetFullPath(path)];

        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"Input path not found: {path}");

        string projectDir = Path.GetFullPath(path);
        string baseDir = projectDir;

        if (config?.Sources?.Directory is { } configuredDir && !string.IsNullOrWhiteSpace(configuredDir))
        {
            if (configuredDir == "$")
                baseDir = projectDir;
            else if (configuredDir.StartsWith("$/", StringComparison.Ordinal) || configuredDir.StartsWith("$\\", StringComparison.Ordinal))
                baseDir = Path.GetFullPath(Path.Combine(projectDir, configuredDir[2..]));
            else if (Path.IsPathRooted(configuredDir))
                baseDir = Path.GetFullPath(configuredDir);
            else
                baseDir = Path.GetFullPath(Path.Combine(projectDir, configuredDir));

            if (!Directory.Exists(baseDir))
                throw new DirectoryNotFoundException($"Source directory not found: {baseDir}");
        }

        var files = new HashSet<string>(StringComparer.Ordinal);
        var explicitFilesSet = new HashSet<string>(StringComparer.Ordinal);

        if (config?.Sources?.SourceFiles is { Length: > 0 } explicitFiles)
        {
            foreach (string file in explicitFiles)
            {
                string filePath;
                if (file.StartsWith("$/", StringComparison.Ordinal) || file.StartsWith("$\\", StringComparison.Ordinal))
                    filePath = Path.GetFullPath(Path.Combine(projectDir, file[2..]));
                else if (Path.IsPathRooted(file))
                    filePath = Path.GetFullPath(file);
                else
                    filePath = Path.GetFullPath(Path.Combine(baseDir, file));

                if (!File.Exists(filePath))
                    throw new FileNotFoundException($"Configured source file not found: {filePath}", filePath);

                files.Add(filePath);
                explicitFilesSet.Add(filePath);
            }
        }

        if (config?.Sources?.ByName is { } byNamePattern)
        {
            string[] matchingFiles = Directory.GetFiles(baseDir, byNamePattern, SearchOption.AllDirectories);
            foreach (string match in matchingFiles)
            {
                string full = Path.GetFullPath(match);
                if (explicitFilesSet.Contains(full) || !IsInIgnoredBuildDirectory(full, baseDir, projectDir, config))
                    files.Add(full);
            }
        }

        if (config?.Sources?.Include is { Length: > 0 } includePatterns)
        {
            foreach (string candidate in Directory.GetFiles(baseDir, "*", SearchOption.AllDirectories))
            {
                string full = Path.GetFullPath(candidate);
                if (!explicitFilesSet.Contains(full) && IsInIgnoredBuildDirectory(full, baseDir, projectDir, config))
                    continue;
                string rel = Path.GetRelativePath(baseDir, candidate).Replace('\\', '/');
                if (includePatterns.Any(p => GlobMatcher.MatchesRelativeOrName(rel, Path.GetFileName(candidate), p)))
                    files.Add(full);
            }
        }
        else if (config?.Sources?.ByName is null && config?.Sources?.SourceFiles is not { Length: > 0 })
        {
            string[] defaultFiles = Directory.GetFiles(baseDir, "*.mh", SearchOption.AllDirectories);
            foreach (string file in defaultFiles)
            {
                string full = Path.GetFullPath(file);
                if (!IsInIgnoredBuildDirectory(full, baseDir, projectDir, config))
                    files.Add(full);
            }
        }

        if (config?.Sources?.Exclude is { Length: > 0 } excludePatterns)
        {
            files.RemoveWhere(filePath =>
            {
                string rel = Path.GetRelativePath(baseDir, filePath).Replace('\\', '/');
                return GlobMatcher.IsExcluded(filePath, baseDir, excludePatterns) ||
                       excludePatterns.Any(p => GlobMatcher.MatchesRelativeOrName(rel, Path.GetFileName(filePath), p));
            });
        }

        if (config?.EntryFile is { } configuredEntry && !string.IsNullOrWhiteSpace(configuredEntry))
        {
            string entryPath = Path.IsPathRooted(configuredEntry)
                ? Path.GetFullPath(configuredEntry)
                : Path.GetFullPath(Path.Combine(projectDir, configuredEntry));

            if (!File.Exists(entryPath))
                throw new FileNotFoundException($"Configured EntryFile not found: {entryPath}", entryPath);

            files.Add(entryPath);
        }

        if (files.Count == 0)
            throw new FileNotFoundException($"No source files found in directory: {baseDir}", baseDir);

        string[] sourceFiles = [.. files];
        Array.Sort(sourceFiles, StringComparer.Ordinal);

        return sourceFiles;
    }

    /// <summary> Returns whether <paramref name="fullFilePath"/> sits inside a generated build or VCS directory. </summary>
    private static bool IsInIgnoredBuildDirectory(
        string fullFilePath,
        string baseDir,
        string projectDir,
        MahoProjectConfiguration? config)
    {
        if (config?.BinDirectory is { } binDir && !string.IsNullOrWhiteSpace(binDir))
        {
            string fullBin = Path.IsPathRooted(binDir)
                ? Path.GetFullPath(binDir)
                : Path.GetFullPath(Path.Combine(projectDir, binDir));
            if (IsPathUnderDirectory(fullFilePath, fullBin))
                return true;
        }

        string rel = Path.GetRelativePath(baseDir, fullFilePath).Replace('\\', '/');
        foreach (string segment in rel.Split('/'))
        {
            if (segment.Length == 0 || segment == "..")
                continue;
            // Only directory segments matter (the last segment is the file name)
            if (ReferenceEquals(segment, rel.Split('/').Last()))
                continue;
        }

        int lastSlash = rel.LastIndexOf('/');
        if (lastSlash > 0)
        {
            string dirRel = rel[..lastSlash];
            foreach (string segment in dirRel.Split('/'))
            {
                if (string.Equals(segment, "target", StringComparison.Ordinal) ||
                    string.Equals(segment, "bin", StringComparison.Ordinal) ||
                    string.Equals(segment, ".git", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            // Exclude source files owned by a nested sub-project (any intermediate directory containing its own .mrpr/.mhpr).
            string normalizedProjectDir = Path.GetFullPath(projectDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string? curDir = Path.GetDirectoryName(fullFilePath);
            while (!string.IsNullOrEmpty(curDir))
            {
                string normCur = Path.GetFullPath(curDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(normCur, normalizedProjectDir, StringComparison.Ordinal))
                    break;
                if (Directory.EnumerateFiles(normCur, "*.mhpr", SearchOption.TopDirectoryOnly).Any() ||
                    Directory.EnumerateFiles(normCur, "*.mrpr", SearchOption.TopDirectoryOnly).Any())
                {
                    return true;
                }
                string? parent = Path.GetDirectoryName(normCur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, normCur, StringComparison.Ordinal))
                    break;
                curDir = parent;
            }
        }

        return false;
    }

    /// <summary> Returns whether <paramref name="filePath"/> resides inside <paramref name="directoryPath"/>. </summary>
    private static bool IsPathUnderDirectory(string filePath, string directoryPath)
    {
        string normalizedDir = directoryPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return filePath.StartsWith(normalizedDir, StringComparison.Ordinal);
    }

    /// <summary> Returns whether <paramref name="extension"/> is a Miryo project manifest (<c>.mrpr</c> or legacy <c>.mhpr</c>). </summary>
    public static bool IsProjectFileExtension(string? extension) =>
        string.Equals(extension, ".mrpr", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(extension, ".mhpr", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Searches a directory for a unique <c>.mrpr</c> (or legacy <c>.mhpr</c>) project file.
    /// </summary>
    public static string? FindProjectFile(string directoryPath)
    {
        string fullDirPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullDirPath))
            return null;

        string[] mrprFiles = Directory.GetFiles(fullDirPath, "*.mrpr");
        string[] mhprFiles = Directory.GetFiles(fullDirPath, "*.mhpr");
        string[] projectFiles = [.. mrprFiles, .. mhprFiles];
        if (projectFiles.Length == 1)
            return projectFiles[0];

        if (projectFiles.Length > 1)
        {
            var fileNames = string.Join(", ", projectFiles.Select(Path.GetFileName));
            throw new InvalidOperationException($"Multiple project files found in '{directoryPath}': {fileNames}. Specify which project file to compile.");
        }

        return null;
    }

    /// <summary>
    /// Searches a directory for a unique <c>.mrws</c> workspace file.
    /// </summary>
    public static string? FindWorkspaceFile(string directoryPath)
    {
        string fullDirPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(fullDirPath))
            return null;

        string[] wsFiles = Directory.GetFiles(fullDirPath, "*.mrws");
        if (wsFiles.Length == 1)
            return wsFiles[0];

        if (wsFiles.Length > 1)
        {
            var fileNames = string.Join(", ", wsFiles.Select(Path.GetFileName));
            throw new InvalidOperationException($"Multiple workspace files found in '{directoryPath}': {fileNames}. Specify which workspace file to compile.");
        }

        return null;
    }

    /// <summary>
    /// Loads a domain-specific <c>.mrws</c> workspace file, parsing configuration, loading members,
    /// and building the topological dependency graph.
    /// </summary>
    public static MiryoWorkspace LoadWorkspace(string workspaceFilePath, string? profileName = null)
    {
        return MiryoWorkspaceLoader.Load(workspaceFilePath, profileName);
    }

    /// <summary>
    /// Discovers whether a target path refers to a workspace or project file (directly or within a directory).
    /// </summary>
    public static (string FilePath, bool IsWorkspace)? FindWorkspaceOrProject(string targetPath)
    {
        string fullPath = Path.GetFullPath(targetPath);
        if (File.Exists(fullPath))
        {
            string ext = Path.GetExtension(fullPath);
            if (string.Equals(ext, ".mrws", StringComparison.OrdinalIgnoreCase))
                return (fullPath, true);
            if (IsProjectFileExtension(ext))
                return (fullPath, false);
            return null;
        }

        if (Directory.Exists(fullPath))
        {
            string? wsFile = FindWorkspaceFile(fullPath);
            if (wsFile != null)
                return (wsFile, true);

            string? projFile = FindProjectFile(fullPath);
            if (projFile != null)
                return (projFile, false);
        }

        return null;
    }

    /// <summary>
    /// Loads a domain-specific <c>.mhpr</c> project file, parses its configuration, and discovers source files.
    /// </summary>
    public static MahoProject LoadProject(string projectFilePath)
    {
        string fullProjectPath = Path.GetFullPath(projectFilePath);
        string projectText = File.ReadAllText(fullProjectPath);
        var config = MahoProjectFileParser.Parse(projectText);

        string projectDir = Path.GetDirectoryName(fullProjectPath)!;
        string[] sourceFiles = ResolveSourceFiles(projectDir, config);
        string projectName = !string.IsNullOrWhiteSpace(config.Name)
            ? config.Name!
            : Path.GetFileNameWithoutExtension(fullProjectPath);

        string? resolvedEntry = config.EntryFile is not null
            ? (Path.IsPathRooted(config.EntryFile) ? config.EntryFile : Path.GetFullPath(Path.Combine(projectDir, config.EntryFile)))
            : null;

        string? resolvedBin = config.BinDirectory is not null
            ? (Path.IsPathRooted(config.BinDirectory) ? Path.GetFullPath(config.BinDirectory) : Path.GetFullPath(Path.Combine(projectDir, config.BinDirectory)))
            : null;

        string? resolvedObj = config.ObjDirectory is not null
            ? (Path.IsPathRooted(config.ObjDirectory) ? Path.GetFullPath(config.ObjDirectory) : Path.GetFullPath(Path.Combine(projectDir, config.ObjDirectory)))
            : null;

        return new MahoProject(
            projectName,
            projectDir,
            fullProjectPath,
            config,
            sourceFiles,
            resolvedEntry,
            config.ImplicitTopLevel ?? false,
            config.GlobalUnsafeEnabled ?? false,
            config.ProjectsReferenced,
            config.GlobalAliases,
            version: config.Version,
            toolchainVersion: config.ToolchainVersion,
            outputType: config.OutputType,
            warningsAsErrors: config.WarningsAsErrors ?? false,
            optimization: config.Optimization,
            binDirectory: resolvedBin,
            objDirectory: resolvedObj,
            defines: config.Defines,
            compilerArgs: config.CompilerArgs,
            references: config.References,
            allowManaged: config.AllowManaged ?? true);
    }
}

/// <summary> Shared glob matching helpers used for workspace member discovery and project source filtering. </summary>
internal static class GlobMatcher
{
    /// <summary> Returns whether <paramref name="path"/> matches any pattern or directory prefix in <paramref name="excludePatterns"/>. </summary>
    public static bool IsExcluded(string path, string baseDir, string[] excludePatterns)
    {
        string relPath = Path.GetRelativePath(baseDir, path).Replace('\\', '/');
        string fileName = Path.GetFileName(path);

        foreach (string rawEx in excludePatterns)
        {
            string ex = rawEx.Trim().Replace('\\', '/').TrimEnd('/');
            if (MatchesRelativeOrName(relPath, fileName, ex) || relPath.StartsWith(ex + "/", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    /// <summary> Matches a glob <paramref name="pattern"/> against either the relative path or the file name. </summary>
    public static bool MatchesRelativeOrName(string relPath, string fileName, string pattern)
    {
        string normalized = pattern.Trim().Replace('\\', '/');
        if (normalized.StartsWith("**/", StringComparison.Ordinal))
            return WildcardMatch(relPath, normalized) || WildcardMatch(fileName, normalized[3..]);

        return WildcardMatch(relPath, normalized) || (!normalized.Contains('/') && WildcardMatch(fileName, normalized));
    }

    /// <summary> Performs case-insensitive wildcard matching supporting <c>*</c> and <c>?</c>. </summary>
    public static bool WildcardMatch(string text, string pattern)
    {
        if (pattern == "*" || pattern == "**")
            return true;

        return SimpleWildcardMatch(text, pattern, 0, 0);
    }

    /// <summary> Recursively evaluates wildcard pattern <paramref name="pattern"/> against <paramref name="text"/> from the given indices. </summary>
    private static bool SimpleWildcardMatch(string text, string pattern, int tIdx, int pIdx)
    {
        while (pIdx < pattern.Length && tIdx < text.Length)
        {
            if (pattern[pIdx] == '*')
            {
                while (pIdx < pattern.Length && pattern[pIdx] == '*')
                    pIdx++;

                if (pIdx == pattern.Length)
                    return true;

                for (int i = tIdx; i < text.Length; i++)
                {
                    if (SimpleWildcardMatch(text, pattern, i, pIdx))
                        return true;
                }

                return false;
            }

            if (pattern[pIdx] == '?' || char.ToLowerInvariant(pattern[pIdx]) == char.ToLowerInvariant(text[tIdx]))
            {
                pIdx++;
                tIdx++;
            }
            else
            {
                return false;
            }
        }

        while (pIdx < pattern.Length && pattern[pIdx] == '*')
            pIdx++;

        return pIdx == pattern.Length && tIdx == text.Length;
    }
}
