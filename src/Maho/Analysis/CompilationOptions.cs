using System;
using System.Collections.Generic;
using System.Text;

namespace Maho;

/// <summary>
/// Controls whether ANSI color formatting is applied to terminal diagnostic rendering.
/// </summary>
public enum DiagnosticColorMode : byte
{
    Auto,
    Always,
    Never
}

/// <summary>
/// Controls whether source file paths are printed relative to the working directory, relative to project root, or as full paths.
/// </summary>
public enum DiagnosticPathStyle : byte
{
    Relative,
    ProjectRelative,
    Full
}

/// <summary>
/// Controls the output format of diagnostics rendered to the terminal or stdout.
/// </summary>
public enum DiagnosticFormat : byte
{
    Pretty,
    Short,
    Json
}

/// <summary>
/// Specifies the target operating system ABI for compilation and lowering.
/// </summary>
public enum TargetOS : byte
{
    Host,
    Linux,
    Windows,
    MacOS
}

/// <summary>
/// Specifies the target CPU architecture for compilation and lowering.
/// </summary>
public enum TargetArch : byte
{
    Host,
    X64,
    Arm64
}

/// <summary>
/// Configuration options controlling compilation behavior, diagnostic output, and project directives.
/// </summary>
public sealed record CompilationOptions
{
    /// <summary> Terminal color mode for diagnostics. </summary>
    public DiagnosticColorMode ColorMode { get; init; } = DiagnosticColorMode.Auto;

    /// <summary> Path style (relative or full) for diagnostics. </summary>
    public DiagnosticPathStyle PathStyle { get; init; } = DiagnosticPathStyle.Relative;

    /// <summary> Output format (pretty rust-style, short msbuild, or json) for diagnostics. </summary>
    public DiagnosticFormat OutputFormat { get; init; } = DiagnosticFormat.Pretty;

    /// <summary> Whether warnings should be treated as errors. </summary>
    public bool WarningsAsErrors { get; init; } = false;

    /// <summary> Optional explicit entry-point source file. </summary>
    public string? EntryFile { get; init; }

    /// <summary> Whether implicit top-level statements are allowed for the project's entry file. </summary>
    public bool ImplicitTopLevel { get; init; } = false;

    /// <summary> Whether managed types (<c>class</c>, <c>managed</c>) and GC allocation/boxing are permitted. </summary>
    public bool AllowManaged { get; init; } = true;

    /// <summary> Whether unsafe operations are enabled across this module. </summary>
    public bool GlobalUnsafeEnabled { get; init; } = false;

    /// <summary> Optional output artifact kind hint (<c>bin</c> or <c>lib</c>). </summary>
    public string? OutputType { get; init; }

    /// <summary> Optional optimization level hint (e.g. <c>O0</c>, <c>O2</c>, <c>debug</c>). </summary>
    public string? Optimization { get; init; }

    /// <summary> Conditional compilation defines forwarded to macro/const preprocessing. </summary>
    public IReadOnlyList<string> Defines { get; init; } = [];

    /// <summary> Root directory used for resolving relative paths. </summary>
    public string? RootDirectory { get; init; }

    /// <summary> Canonical PascalCase symbolic module name (used for <c>Module::Symbol</c> resolution). </summary>
    public string? ModuleName { get; init; }

    /// <summary> Optional semantic module version (inherited from <c>.mrws</c> or set in <c>.mrpr</c>), emitted into <c>ModuleDef.ModuleVersionStr</c>. </summary>
    public string? ModuleVersion { get; init; }

    /// <summary> Legacy positional project reference specs. </summary>
    public IReadOnlyList<string> ReferencedProjects { get; init; } = [];

    /// <summary>
    /// Positional compiler-provided aliases corresponding to <c>referencedCompilations</c>
    /// when passing duplicate module names for <c>extern alias &lt;Alias&gt;;</c> disambiguation.
    /// </summary>
    public IReadOnlyList<string?> ReferencedAliases { get; init; } = [];

    /// <summary>
    /// Positional transitive re-export flags corresponding to <c>referencedCompilations</c>.
    /// Defaults to <see langword="false"/> (non-transitive dependencies).
    /// </summary>
    public IReadOnlyList<bool> ReferencedExports { get; init; } = [];

    /// <summary> Project-wide alias definitions. </summary>
    public IReadOnlyDictionary<string, string> GlobalAliases { get; init; } = new Dictionary<string, string>();

    /// <summary> Full path to the project file if loaded from disk. </summary>
    public string? ProjectFilePath { get; init; }

    /// <summary>
    /// Maximum recursion depth allowed during macro expansion.
    /// Defaults to 128. A value of 0 indicates unbounded recursion.
    /// </summary>
    public ulong MacroRecursionLimit { get; init; } = 128;

    /// <summary> Target operating system for lowering and syscall/runtime mapping. </summary>
    public TargetOS TargetOS { get; init; } = TargetOS.Host;

    /// <summary> Target CPU architecture for lowering and runtime ABI selection. </summary>
    public TargetArch TargetArch { get; init; } = TargetArch.Host;

    /// <summary> Enables opt-in stage-level compilation profiling (I/O, lexing, parsing, passes, and future codegen). </summary>
    public bool Profile { get; init; } = false;

    /// <summary> Default options with user-friendly out-of-the-box settings. </summary>
    public static CompilationOptions Default => new();

    /// <summary>
    /// Splits a reference spec formatted as <c>Alias=Path</c> or <c>Path</c>.
    /// </summary>
    public static void ParseProjectReferenceSpec(string spec, out string? alias, out string path)
    {
        int eqIndex = spec.IndexOf('=');
        if (eqIndex > 0)
        {
            string candidate = spec[..eqIndex].Trim();
            if (candidate.Length > 0 && !candidate.Contains('/') && !candidate.Contains('\\') && IsValidIdentifier(candidate))
            {
                alias = candidate;
                path = spec[(eqIndex + 1)..].Trim();
                return;
            }
        }

        alias = null;
        path = spec;
    }

    /// <summary> Returns whether <paramref name="s"/> is a valid non-empty identifier starting with a letter or underscore. </summary>
    private static bool IsValidIdentifier(string s)
    {
        if (string.IsNullOrEmpty(s))
            return false;
        if (!char.IsLetter(s[0]) && s[0] != '_')
            return false;
        for (int i = 1; i < s.Length; i++)
        {
            if (!char.IsLetterOrDigit(s[i]) && s[i] != '_')
                return false;
        }
        return true;
    }

    /// <summary>
    /// Normalizes a project name into a valid PascalCase symbolic module identifier suitable for <c>::</c>.
    /// </summary>
    public static string NormalizeModuleIdentifier(string? rawName, string fallback = "App")
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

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
            return fallback;

        if (char.IsDigit(sb[0]))
            sb.Insert(0, '_');

        return sb.ToString();
    }

    /// <summary>
    /// Checks whether changing from this options instance to <paramref name="other"/> requires re-analyzing the AST and semantics.
    /// Non-destructive options such as formatting, color mode, or WarningsAsErrors return false.
    /// </summary>
    /// <param name="other">The compilation options instance to compare against.</param>
    /// <returns><see langword="true"/> if semantic re-analysis is required; otherwise <see langword="false"/>.</returns>
    public bool RequiresReanalysis(CompilationOptions? other)
    {
        if (other is null) return true;
        if (ImplicitTopLevel != other.ImplicitTopLevel) return true;
        if (AllowManaged != other.AllowManaged) return true;
        if (GlobalUnsafeEnabled != other.GlobalUnsafeEnabled) return true;
        if (MacroRecursionLimit != other.MacroRecursionLimit) return true;
        if (TargetOS != other.TargetOS) return true;
        if (TargetArch != other.TargetArch) return true;
        if (!string.Equals(EntryFile, other.EntryFile, StringComparison.Ordinal)) return true;
        if (!string.Equals(RootDirectory, other.RootDirectory, StringComparison.Ordinal)) return true;
        if (!string.Equals(ProjectFilePath, other.ProjectFilePath, StringComparison.Ordinal)) return true;
        if (!string.Equals(ModuleName, other.ModuleName, StringComparison.Ordinal)) return true;
        if (!string.Equals(ModuleVersion, other.ModuleVersion, StringComparison.Ordinal)) return true;

        if (Defines.Count != other.Defines.Count) return true;
        for (int i = 0; i < Defines.Count; i++)
        {
            if (!string.Equals(Defines[i], other.Defines[i], StringComparison.Ordinal))
                return true;
        }

        if (ReferencedProjects.Count != other.ReferencedProjects.Count) return true;
        for (int i = 0; i < ReferencedProjects.Count; i++)
        {
            if (!string.Equals(ReferencedProjects[i], other.ReferencedProjects[i], StringComparison.Ordinal))
                return true;
        }

        if (ReferencedAliases.Count != other.ReferencedAliases.Count) return true;
        for (int i = 0; i < ReferencedAliases.Count; i++)
        {
            if (!string.Equals(ReferencedAliases[i], other.ReferencedAliases[i], StringComparison.Ordinal))
                return true;
        }

        if (ReferencedExports.Count != other.ReferencedExports.Count) return true;
        for (int i = 0; i < ReferencedExports.Count; i++)
        {
            if (ReferencedExports[i] != other.ReferencedExports[i])
                return true;
        }

        if (GlobalAliases.Count != other.GlobalAliases.Count) return true;
        foreach (var (k, v) in GlobalAliases)
        {
            if (!other.GlobalAliases.TryGetValue(k, out var otherVal) || !string.Equals(v, otherVal, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
