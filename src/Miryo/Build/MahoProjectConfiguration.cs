using System.Collections.Generic;
using System.Linq;

namespace Miryo.Build;

/// <summary> Output artifact kind for a Maho project. </summary>
public enum MahoOutputType
{
    Bin,
    Lib
}

/// <summary> Structured project reference entry parsed from <c>References</c> or <c>ProjectsReferenced</c>. </summary>
public sealed record ProjectReferenceEntry(string Path, string? Alias = null, bool Export = false)
{
    /// <summary> Formats this reference entry as <c>Alias=Path</c> when an alias is present, or <c>Path</c> otherwise. </summary>
    public string ToSpecString() =>
        string.IsNullOrWhiteSpace(Alias) ? Path : $"{Alias}={Path}";
}

/// <summary> Configuration read from one domain-specific <c>.mhpr</c> project file. </summary>
public sealed class MahoProjectConfiguration
{
    private readonly string[] projectsReferenced = [];
    private readonly ProjectReferenceEntry[] references = [];

    /// <summary> Optional display/logical name of the project. </summary>
    public string? Name { get; init; }

    /// <summary> Optional semantic version of the project. </summary>
    public string? Version { get; init; }

    /// <summary> Optional Maho toolchain major.minor version required by this project. </summary>
    public string? ToolchainVersion { get; init; }

    /// <summary> Optional output artifact type (<c>bin</c> or <c>lib</c>). </summary>
    public MahoOutputType? OutputType { get; init; }

    /// <summary> Optional canonical PascalCase module symbol name (defaults to ProjectName). </summary>
    public string? ModuleName { get; init; }

    /// <summary> Optional binary output artifact filename on disk (defaults to kebab-case of ProjectName). </summary>
    public string? ArtifactName { get; init; }

    /// <summary> Optional source file selected as the project's explicit entry point. </summary>
    public string? EntryFile { get; init; }

    /// <summary> Whether unsafe operations are enabled project-wide (nullable so workspace defaults can be overridden). </summary>
    public bool? GlobalUnsafeEnabled { get; init; }

    /// <summary> Whether implicit top-level statements are allowed for the project's entry file. </summary>
    public bool? ImplicitTopLevel { get; init; }

    /// <summary> Whether managed types and GC runtime usage are permitted. </summary>
    public bool? AllowManaged { get; init; }

    /// <summary> Whether compiler warnings are treated as errors. </summary>
    public bool? WarningsAsErrors { get; init; }

    /// <summary> Optional optimization level (e.g. none, debug, O2, O3). </summary>
    public string? Optimization { get; init; }

    /// <summary> Optional intermediate artifact target directory. </summary>
    public string? TargetDirectory { get; init; }

    /// <summary> Optional ultimate bin directory where final outputs are staged. </summary>
    public string? BinDirectory { get; init; }

    /// <summary> Optional target OS hint (for future IL lowering / target-dependent layout). </summary>
    public string? TargetOS { get; init; }

    /// <summary> Optional target CPU architecture hint (for future IL lowering / target-dependent layout). </summary>
    public string? TargetArch { get; init; }

    /// <summary> Structured project references with optional extern alias and export flag. </summary>
    public ProjectReferenceEntry[] References
    {
        get => references.Length > 0
            ? references
            : projectsReferenced.Select(ParseLegacyReference).ToArray();
        init => references = value;
    }

    /// <summary> Referenced project specs in <c>[Alias=]Path</c> form for compiler/graph compatibility. </summary>
    public string[] ProjectsReferenced
    {
        get => projectsReferenced.Length > 0
            ? projectsReferenced
            : references.Select(r => r.ToSpecString()).ToArray();
        init => projectsReferenced = value;
    }

    /// <summary> Project-wide alias declarations, retained for alias resolution. </summary>
    public Dictionary<string, string> GlobalAliases { get; init; } = [];

    /// <summary> Conditional compilation defines. </summary>
    public string[] Defines { get; init; } = [];

    /// <summary> Additional raw compiler arguments forwarded to mahoc. </summary>
    public string[] CompilerArgs { get; init; } = [];

    /// <summary> Optional configuration specifying how project source files are discovered and selected. </summary>
    public MahoProjectSourcesConfiguration? Sources { get; init; }

    /// <summary> Parses a legacy <c>[Alias=]Path</c> reference string into a <see cref="ProjectReferenceEntry"/>. </summary>
    private static ProjectReferenceEntry ParseLegacyReference(string spec)
    {
        int eqIndex = spec.IndexOf('=');
        if (eqIndex > 0)
        {
            string candidate = spec[..eqIndex].Trim();
            if (candidate.Length > 0 && !candidate.Contains('/') && !candidate.Contains('\\'))
                return new ProjectReferenceEntry(spec[(eqIndex + 1)..].Trim(), candidate);
        }
        return new ProjectReferenceEntry(spec);
    }
}
