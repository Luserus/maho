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

    /// <summary> Optional optimization preference (<c>Blended</c>, <c>Size</c>, <c>Speed</c>) or explicit LLVM level (<c>O0</c>–<c>O3</c>, <c>Os</c>, <c>Oz</c>). </summary>
    public string? Optimization { get; init; }

    /// <summary> Optional unified bin directory where final outputs are staged (defaults to <c>bin</c>). </summary>
    public string? BinDirectory { get; init; }

    /// <summary> Optional intermediate object/cache directory (defaults to <c>obj</c>). </summary>
    public string? ObjDirectory { get; init; }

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

    /// <summary> Optional output packaging mode (<c>native</c>, <c>split</c>, or <c>bundle</c>). </summary>
    public MiryoEmitMode? Emit { get; init; }

    /// <summary> Optional list of sections to embed into a native binary (e.g. <c>["meta", "il", "debug"]</c>). </summary>
    public string[]? Embed { get; init; }

    /// <summary> Optional list of companion split artifacts to emit next to a native binary. </summary>
    public string[]? Split { get; init; }

    /// <summary> Optional debug symbol level (<c>none</c>, <c>lines</c>, or <c>full</c>). </summary>
    public MiryoDebugLevel? Debug { get; init; }

    /// <summary> Optional fine-grained Eisho metadata emission configuration. </summary>
    public MiryoMetadataConfiguration? Metadata { get; init; }

    /// <summary> Optional <c>EXT\0</c> extension section modes keyed by role or vendor tag. </summary>
    public Dictionary<string, MiryoExtensionMode>? Extensions { get; init; }

    /// <summary> Optional native library linking configuration (<c>Default</c>, <c>SearchPaths</c>, <c>RPath</c>, <c>Libraries</c>). </summary>
    public MiryoLinkConfiguration? Link { get; init; }

    /// <summary> Returns the combined Eisho emission configuration declared directly on this project. </summary>
    public MiryoEmitConfiguration ToEmitConfiguration() => new()
    {
        Emit = Emit,
        Embed = Embed,
        Split = Split,
        Debug = Debug,
        Metadata = Metadata,
        Extensions = Extensions
    };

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
