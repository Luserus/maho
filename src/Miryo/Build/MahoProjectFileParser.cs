using System;
using System.Collections.Generic;
using System.Text;

namespace Miryo.Build;

/// <summary> Parses the Miryo domain-specific <c>.mhpr</c> (project) and <c>.mrws</c> (workspace) formats. </summary>
public sealed class MahoProjectFileParser
{
    private readonly string text;
    private int current;

    /// <summary> Initializes a new parser over the given configuration source text. </summary>
    private MahoProjectFileParser(string text) => this.text = text;

    /// <summary> Parses <c>.mhpr</c> project file text into a <see cref="MahoProjectConfiguration"/>. </summary>
    /// <param name="text">The raw <c>.mhpr</c> file contents.</param>
    /// <returns>The parsed project configuration.</returns>
    public static MahoProjectConfiguration Parse(string text)
    {
        var parser = new MahoProjectFileParser(text);
        return parser.ParseConfiguration();
    }

    /// <summary> Parses <c>.mrws</c> workspace file text into a <see cref="MiryoWorkspaceConfiguration"/>. </summary>
    /// <param name="text">The raw <c>.mrws</c> file contents.</param>
    /// <returns>The parsed workspace configuration.</returns>
    public static MiryoWorkspaceConfiguration ParseWorkspace(string text)
    {
        var parser = new MahoProjectFileParser(text);
        return parser.ParseWorkspaceConfiguration();
    }

    /// <summary> Parses top-level workspace properties into a <see cref="MiryoWorkspaceConfiguration"/>. </summary>
    private MiryoWorkspaceConfiguration ParseWorkspaceConfiguration()
    {
        string? name = null;
        bool root = false;
        string? version = null;
        string? toolchainVersion = null;
        string[] members = [];
        string[] defaultProjects = [];
        string[] exclude = [];
        MiryoWorkspaceSharedConfiguration? shared = null;
        string? binDirectory = null;
        string? objDirectory = null;
        Dictionary<string, MiryoWorkspaceSharedConfiguration> profiles = [];
        HashSet<string> seenProperties = new(StringComparer.OrdinalIgnoreCase);

        SkipWhitespace();

        while (!IsAtEnd)
        {
            string propName = ParseIdentifier("for the workspace property name");

            if (!seenProperties.Add(propName))
                throw Error($"Workspace property '{propName}' cannot be specified more than once.");

            SkipWhitespace();
            Expect(':', $"after workspace property '{propName}'");
            SkipWhitespace();

            switch (propName)
            {
                case "Name":
                    name = ParseString("for Name");
                    break;
                case "Root":
                    root = ParseBoolean("for Root");
                    break;
                case "Version":
                    version = ParseString("for Version");
                    break;
                case "ToolchainVersion":
                case "MahoVersion":
                    toolchainVersion = ParseString($"for {propName}");
                    break;
                case "Members":
                    members = ParseStringArray("for Members");
                    break;
                case "Default":
                case "DefaultProjects":
                    defaultProjects = ParseStringArray($"for {propName}");
                    break;
                case "Exclude":
                    exclude = ParseStringArray("for Exclude");
                    break;
                case "Shared":
                    shared = ParseSharedConfiguration("for Shared");
                    break;
                case "BinDirectory":
                case "BinDir":
                    binDirectory = ParseString($"for {propName}");
                    break;
                case "ObjDirectory":
                case "ObjDir":
                    objDirectory = ParseString($"for {propName}");
                    break;
                case "Profiles":
                    profiles = ParseProfilesMap("for Profiles");
                    break;
                default:
                    throw Error($"Unknown workspace property '{propName}'.");
            }

            ConsumeOptionalStatementTerminator();
        }

        return new MiryoWorkspaceConfiguration
        {
            Name = name,
            Root = root,
            Version = version,
            ToolchainVersion = toolchainVersion,
            Members = members,
            Default = defaultProjects,
            Exclude = exclude,
            Shared = shared,
            BinDirectory = binDirectory,
            ObjDirectory = objDirectory,
            Profiles = profiles
        };
    }

    /// <summary> Parses a <c>Profiles</c> brace-delimited map of profile names to shared configurations. </summary>
    private Dictionary<string, MiryoWorkspaceSharedConfiguration> ParseProfilesMap(string context)
    {
        SkipWhitespace();
        Expect('{', context);
        SkipWhitespace();

        var profiles = new Dictionary<string, MiryoWorkspaceSharedConfiguration>(StringComparer.OrdinalIgnoreCase);

        while (CurrentChar is not '}')
        {
            string profileName = CurrentChar is '"'
                ? ParseString("for profile name")
                : ParseIdentifier("for profile name");

            if (profiles.ContainsKey(profileName))
                throw Error($"Profile '{profileName}' cannot be specified more than once.");

            SkipWhitespace();
            Expect(':', $"after profile '{profileName}'");
            SkipWhitespace();

            profiles[profileName] = ParseSharedConfiguration($"for profile '{profileName}'");

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);
        return profiles;
    }

    /// <summary> Parses a brace-delimited <c>Shared</c> or profile configuration block. </summary>
    private MiryoWorkspaceSharedConfiguration ParseSharedConfiguration(string context)
    {
        SkipWhitespace();
        Expect('{', context);
        SkipWhitespace();

        string? version = null;
        string? toolchainVersion = null;
        MahoOutputType? outputType = null;
        string? binDirectory = null;
        string? objDirectory = null;
        bool? implicitTopLevel = null;
        bool? allowManaged = null;
        bool? globalUnsafeEnabled = null;
        bool? warningsAsErrors = null;
        string? optimization = null;
        string? targetOS = null;
        string? targetArch = null;
        ProjectReferenceEntry[] references = [];
        string[] defines = [];
        Dictionary<string, string> globalAliases = [];
        string[] compilerArgs = [];
        MiryoEmitMode? emit = null;
        string[]? embed = null;
        string[]? split = null;
        MiryoDebugLevel? debug = null;
        MiryoMetadataConfiguration? metadata = null;
        Dictionary<string, MiryoExtensionMode>? extensions = null;
        MiryoLinkConfiguration? link = null;
        HashSet<string> seenProperties = new(StringComparer.OrdinalIgnoreCase);

        while (CurrentChar is not '}')
        {
            string key = CurrentChar is '"'
                ? ParseString("for Shared property name")
                : ParseIdentifier("for Shared property name");

            if (!seenProperties.Add(key))
                throw Error($"Property '{key}' cannot be specified more than once in Shared.");

            SkipWhitespace();
            Expect(':', $"after Shared property '{key}'");
            SkipWhitespace();

            switch (key)
            {
                case "Version":
                    version = ParseString("for Version in Shared");
                    break;
                case "ToolchainVersion":
                case "MahoVersion":
                    toolchainVersion = ParseString($"for {key} in Shared");
                    break;
                case "OutputType":
                    outputType = ParseOutputType("for OutputType in Shared");
                    break;
                case "BinDirectory":
                case "BinDir":
                    binDirectory = ParseString($"for {key} in Shared");
                    break;
                case "ObjDirectory":
                case "ObjDir":
                    objDirectory = ParseString($"for {key} in Shared");
                    break;
                case "ImplicitTopLevel":
                case "AllowImplicitTopLevel":
                    implicitTopLevel = ParseBoolean($"for {key} in Shared");
                    break;
                case "AllowManaged":
                    allowManaged = ParseBoolean("for AllowManaged in Shared");
                    break;
                case "GlobalUnsafeEnabled":
                    globalUnsafeEnabled = ParseBoolean("for GlobalUnsafeEnabled in Shared");
                    break;
                case "WarningsAsErrors":
                    warningsAsErrors = ParseBoolean("for WarningsAsErrors in Shared");
                    break;
                case "Optimization":
                    optimization = ParseOptimization("for Optimization in Shared");
                    break;
                case "Defines":
                    defines = ParseStringArray("for Defines in Shared");
                    break;
                case "GlobalAliases":
                    globalAliases = ParseStringMap("for GlobalAliases in Shared");
                    break;
                case "CompilerArgs":
                    compilerArgs = ParseStringArray("for CompilerArgs in Shared");
                    break;
                case "TargetOS":
                    targetOS = ParseString("for TargetOS in Shared");
                    break;
                case "TargetArch":
                    targetArch = ParseString("for TargetArch in Shared");
                    break;
                case "References":
                case "ProjectsReferenced":
                    if (references.Length > 0)
                        throw Error("Shared project references cannot be specified more than once.");
                    references = ParseReferencesArray($"for {key} in Shared");
                    break;
                case "Emit":
                    emit = ParseEmitMode($"for Emit in Shared");
                    break;
                case "Embed":
                    embed = ParseStringArray("for Embed in Shared");
                    break;
                case "Split":
                    split = ParseStringArray("for Split in Shared");
                    break;
                case "Debug":
                    debug = ParseDebugLevel("for Debug in Shared");
                    break;
                case "Metadata":
                    metadata = ParseMetadataConfiguration("for Metadata in Shared");
                    break;
                case "Extensions":
                    extensions = ParseExtensionsMap("for Extensions in Shared");
                    break;
                default:
                    throw Error($"Unknown property '{key}' in Shared.");
            }

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);

        return new MiryoWorkspaceSharedConfiguration
        {
            Version = version,
            ToolchainVersion = toolchainVersion,
            OutputType = outputType,
            BinDirectory = binDirectory,
            ObjDirectory = objDirectory,
            ImplicitTopLevel = implicitTopLevel,
            AllowManaged = allowManaged,
            GlobalUnsafeEnabled = globalUnsafeEnabled,
            WarningsAsErrors = warningsAsErrors,
            Optimization = optimization,
            Defines = defines,
            GlobalAliases = globalAliases,
            CompilerArgs = compilerArgs,
            TargetOS = targetOS,
            TargetArch = targetArch,
            References = references,
            Emit = emit,
            Embed = embed,
            Split = split,
            Debug = debug,
            Metadata = metadata,
            Extensions = extensions,
            Link = link
        };
    }

    /// <summary> Parses top-level project properties into a <see cref="MahoProjectConfiguration"/>. </summary>
    private MahoProjectConfiguration ParseConfiguration()
    {
        string? name = null;
        string? version = null;
        string? toolchainVersion = null;
        MahoOutputType? outputType = null;
        string? moduleName = null;
        string? artifactName = null;
        string? entryFile = null;
        bool? globalUnsafeEnabled = null;
        bool? implicitTopLevel = null;
        bool? allowManaged = null;
        bool? warningsAsErrors = null;
        string? optimization = null;
        string? targetOS = null;
        string? targetArch = null;
        string? binDirectory = null;
        string? objDirectory = null;
        ProjectReferenceEntry[] references = [];
        Dictionary<string, string> globalAliases = [];
        string[] defines = [];
        string[] compilerArgs = [];
        MahoProjectSourcesConfiguration? sources = null;
        MiryoEmitMode? emit = null;
        string[]? embed = null;
        string[]? split = null;
        MiryoDebugLevel? debug = null;
        MiryoMetadataConfiguration? metadata = null;
        Dictionary<string, MiryoExtensionMode>? extensions = null;
        MiryoLinkConfiguration? link = null;
        HashSet<string> seenProperties = new(StringComparer.OrdinalIgnoreCase);

        SkipWhitespace();

        while (!IsAtEnd)
        {
            string propName = ParseIdentifier("for the project property name");

            if (!seenProperties.Add(propName))
                throw Error($"Project property '{propName}' cannot be specified more than once.");

            SkipWhitespace();
            Expect(':', $"after project property '{propName}'");
            SkipWhitespace();

            switch (propName)
            {
                case "Name":
                    name = ParseString("for Name");
                    break;
                case "Version":
                    version = ParseString("for Version");
                    break;
                case "ToolchainVersion":
                case "MahoVersion":
                    toolchainVersion = ParseString($"for {propName}");
                    break;
                case "OutputType":
                    outputType = ParseOutputType("for OutputType");
                    break;
                case "ModuleName":
                    moduleName = ParseString("for ModuleName");
                    break;
                case "ArtifactName":
                    artifactName = ParseString("for ArtifactName");
                    break;
                case "EntryFile":
                    entryFile = ParseString("for EntryFile");
                    break;
                case "GlobalUnsafeEnabled":
                    globalUnsafeEnabled = ParseBoolean("for GlobalUnsafeEnabled");
                    break;
                case "ImplicitTopLevel":
                case "AllowImplicitTopLevel":
                    implicitTopLevel = ParseBoolean($"for {propName}");
                    break;
                case "AllowManaged":
                    allowManaged = ParseBoolean("for AllowManaged");
                    break;
                case "WarningsAsErrors":
                    warningsAsErrors = ParseBoolean("for WarningsAsErrors");
                    break;
                case "Optimization":
                    optimization = ParseOptimization("for Optimization");
                    break;
                case "BinDirectory":
                case "BinDir":
                    binDirectory = ParseString($"for {propName}");
                    break;
                case "ObjDirectory":
                case "ObjDir":
                    objDirectory = ParseString($"for {propName}");
                    break;
                case "References":
                case "ProjectsReferenced":
                    if (references.Length > 0)
                        throw Error("Project references cannot be specified more than once.");
                    references = ParseReferencesArray($"for {propName}");
                    break;
                case "GlobalAliases":
                    globalAliases = ParseStringMap("for GlobalAliases");
                    break;
                case "Defines":
                    defines = ParseStringArray("for Defines");
                    break;
                case "CompilerArgs":
                    compilerArgs = ParseStringArray("for CompilerArgs");
                    break;
                case "Sources":
                    sources = ParseSourcesConfiguration("for Sources");
                    break;
                case "TargetOS":
                    targetOS = ParseString("for TargetOS");
                    break;
                case "TargetArch":
                    targetArch = ParseString("for TargetArch");
                    break;
                case "Emit":
                    emit = ParseEmitMode("for Emit");
                    break;
                case "Embed":
                    embed = ParseStringArray("for Embed");
                    break;
                case "Split":
                    split = ParseStringArray("for Split");
                    break;
                case "Debug":
                    debug = ParseDebugLevel("for Debug");
                    break;
                case "Metadata":
                    metadata = ParseMetadataConfiguration("for Metadata");
                    break;
                case "Extensions":
                    extensions = ParseExtensionsMap("for Extensions");
                    break;
                case "Link":
                    link = ParseLinkConfiguration("for Link");
                    break;
                default:
                    throw Error($"Unknown project property '{propName}'.");
            }

            ConsumeOptionalStatementTerminator();
        }

        return new MahoProjectConfiguration
        {
            Name = name,
            Version = version,
            ToolchainVersion = toolchainVersion,
            OutputType = outputType,
            ModuleName = moduleName,
            ArtifactName = artifactName,
            EntryFile = entryFile,
            GlobalUnsafeEnabled = globalUnsafeEnabled,
            ImplicitTopLevel = implicitTopLevel,
            AllowManaged = allowManaged,
            WarningsAsErrors = warningsAsErrors,
            Optimization = optimization,
            TargetOS = targetOS,
            TargetArch = targetArch,
            BinDirectory = binDirectory,
            ObjDirectory = objDirectory,
            References = references,
            GlobalAliases = globalAliases,
            Defines = defines,
            CompilerArgs = compilerArgs,
            Sources = sources,
            Emit = emit,
            Embed = embed,
            Split = split,
            Debug = debug,
            Metadata = metadata,
            Extensions = extensions,
            Link = link
        };
    }

    /// <summary> Parses a bracket-delimited array of string specs or reference objects. </summary>
    private ProjectReferenceEntry[] ParseReferencesArray(string context)
    {
        Expect('[', context);
        SkipWhitespace();
        List<ProjectReferenceEntry> entries = [];

        while (CurrentChar is not ']')
        {
            if (CurrentChar is '{')
            {
                entries.Add(ParseReferenceObject(context));
            }
            else
            {
                string spec = ParseString(context);
                entries.Add(ParseReferenceSpecString(spec));
            }

            if (!ConsumeOptionalCollectionSeparator(']'))
                break;
        }

        Expect(']', context);
        return [.. entries];
    }

    /// <summary> Parses a brace-delimited project reference object requiring a non-empty <c>Path</c>. </summary>
    private ProjectReferenceEntry ParseReferenceObject(string context)
    {
        Expect('{', context);
        SkipWhitespace();

        string? path = null;
        string? alias = null;
        bool export = false;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        while (CurrentChar is not '}')
        {
            string key = CurrentChar is '"'
                ? ParseString("for reference property")
                : ParseIdentifier("for reference property");

            if (!seen.Add(key))
                throw Error($"Property '{key}' cannot be specified more than once in reference object.");

            SkipWhitespace();
            Expect(':', $"after reference property '{key}'");
            SkipWhitespace();

            switch (key)
            {
                case "Path":
                    path = ParseString("for Path in reference");
                    break;
                case "Alias":
                    alias = ParseString("for Alias in reference");
                    break;
                case "Export":
                    export = ParseBoolean("for Export in reference");
                    break;
                default:
                    throw Error($"Unknown property '{key}' in reference object.");
            }

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);

        if (string.IsNullOrWhiteSpace(path))
            throw Error("Reference object must specify a non-empty 'Path' property.");

        return new ProjectReferenceEntry(path, string.IsNullOrWhiteSpace(alias) ? null : alias, export);
    }

    /// <summary> Parses a <c>[Alias=]Path</c> reference specification string into a <see cref="ProjectReferenceEntry"/>. </summary>
    private static ProjectReferenceEntry ParseReferenceSpecString(string spec)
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

    /// <summary> Parses a <c>Sources</c> array shorthand or configuration block. </summary>
    private MahoProjectSourcesConfiguration ParseSourcesConfiguration(string context)
    {
        SkipWhitespace();
        if (CurrentChar is '[')
        {
            return new MahoProjectSourcesConfiguration
            {
                SourceFiles = ParseStringArray(context)
            };
        }

        Expect('{', context);
        SkipWhitespace();

        string? directory = null;
        string[] sourceFiles = [];
        string? byName = null;
        string[] include = [];
        string[] exclude = [];
        HashSet<string> seenProperties = new(StringComparer.OrdinalIgnoreCase);

        while (CurrentChar is not '}')
        {
            string key = CurrentChar is '"'
                ? ParseString("for Sources property name")
                : ParseIdentifier("for Sources property name");

            if (!seenProperties.Add(key))
                throw Error($"Property '{key}' cannot be specified more than once in Sources.");

            SkipWhitespace();
            Expect(':', $"after Sources property '{key}'");
            SkipWhitespace();

            switch (key)
            {
                case "Directory":
                    directory = ParseString("for Directory in Sources");
                    break;
                case "SourceFiles":
                    sourceFiles = ParseStringArray("for SourceFiles in Sources");
                    break;
                case "ByName":
                    byName = ParseString("for ByName in Sources");
                    break;
                case "Include":
                    include = ParseStringArray("for Include in Sources");
                    break;
                case "Exclude":
                    exclude = ParseStringArray("for Exclude in Sources");
                    break;
                default:
                    throw Error($"Unknown property '{key}' in Sources.");
            }

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);

        return new MahoProjectSourcesConfiguration
        {
            Directory = directory,
            SourceFiles = sourceFiles,
            ByName = byName,
            Include = include,
            Exclude = exclude
        };
    }

    /// <summary> Parses a bracket-delimited array of string literals. </summary>
    private string[] ParseStringArray(string context)
    {
        Expect('[', context);
        SkipWhitespace();
        List<string> values = [];

        while (CurrentChar is not ']')
        {
            values.Add(ParseString(context));
            if (!ConsumeOptionalCollectionSeparator(']'))
                break;
        }

        Expect(']', context);
        return [.. values];
    }

    /// <summary> Parses a brace-delimited map of unique keys to string values. </summary>
    private Dictionary<string, string> ParseStringMap(string context)
    {
        Expect('{', context);
        SkipWhitespace();
        Dictionary<string, string> values = [];

        while (CurrentChar is not '}')
        {
            string key = CurrentChar is '"' ? ParseString(context) : ParseIdentifier(context);
            SkipWhitespace();
            Expect(':', $"after alias '{key}'");
            SkipWhitespace();

            if (!values.TryAdd(key, ParseString(context)))
                throw Error($"Alias '{key}' cannot be specified more than once.");

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);
        return values;
    }

    /// <summary> Parses an output type identifier (<c>bin</c> or <c>lib</c>). </summary>
    private MahoOutputType ParseOutputType(string context)
    {
        string value = ParseIdentifier(context);

        return value switch
        {
            "bin" => MahoOutputType.Bin,
            "lib" => MahoOutputType.Lib,
            _ => throw Error($"Expected 'bin' or 'lib' {context}.")
        };
    }

    private string ParseOptimization(string context)
    {
        string value = ParseEnumToken(context);
        if (!MiryoOptimization.TryResolveFlag(value, isRelease: true, out _, out string? error))
            throw Error($"{error} ({context}).");
        return value;
    }

    private MiryoEmitMode ParseEmitMode(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "native" => MiryoEmitMode.Native,
            "split" => MiryoEmitMode.Split,
            _ => throw Error($"Expected 'native' or 'split' {context}.")
        };
    }

    private MiryoDebugLevel ParseDebugLevel(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "none" => MiryoDebugLevel.None,
            "lines" => MiryoDebugLevel.Lines,
            "full" => MiryoDebugLevel.Full,
            _ => throw Error($"Expected 'none', 'lines', or 'full' {context}.")
        };
    }

    private MiryoFilterScope ParseFilterScope(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "none" => MiryoFilterScope.None,
            "exported" => MiryoFilterScope.Exported,
            "all" => MiryoFilterScope.All,
            _ => throw Error($"Expected 'none', 'exported', or 'all' {context}.")
        };
    }

    private MiryoVisibilityScope ParseVisibilityScope(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "public" => MiryoVisibilityScope.Public,
            "exported" => MiryoVisibilityScope.Exported,
            "all" => MiryoVisibilityScope.All,
            _ => throw Error($"Expected 'public', 'exported', or 'all' {context}.")
        };
    }

    private MiryoAttributeScope ParseAttributeScope(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "none" => MiryoAttributeScope.None,
            "runtime" => MiryoAttributeScope.Runtime,
            "all" => MiryoAttributeScope.All,
            _ => throw Error($"Expected 'none', 'runtime', or 'all' {context}.")
        };
    }

    private MiryoCompression ParseCompression(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "none" => MiryoCompression.None,
            "lz4" => MiryoCompression.Lz4,
            "zstd" => MiryoCompression.Zstd,
            _ => throw Error($"Expected 'none', 'lz4', or 'zstd' {context}.")
        };
    }

    private MiryoExtensionMode ParseExtensionMode(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "none" => MiryoExtensionMode.None,
            "split" => MiryoExtensionMode.Split,
            "embed" => MiryoExtensionMode.Embed,
            _ => throw Error($"Expected 'none', 'split', or 'embed' {context}.")
        };
    }

    private MiryoMetadataPreset ParseMetadataPreset(string context)
    {
        string value = ParseEnumToken(context);
        return value.ToLowerInvariant() switch
        {
            "minimal" => MiryoMetadataPreset.Minimal,
            "aot-reflect" or "aotreflect" => MiryoMetadataPreset.AotReflect,
            "aot-jit" or "aotjit" => MiryoMetadataPreset.AotJit,
            "portable" => MiryoMetadataPreset.Portable,
            "dev" => MiryoMetadataPreset.Dev,
            _ => throw Error($"Expected 'minimal', 'aot-reflect', 'aot-jit', 'portable', or 'dev' {context}.")
        };
    }

    private string ParseEnumToken(string context)
    {
        if (CurrentChar is '"')
            return ParseString(context);

        if (!CanStartIdentifier(CurrentChar))
            throw Error($"Expected an identifier or string {context}.");

        int start = current++;
        while (!IsAtEnd && (char.IsLetterOrDigit(CurrentChar) || CurrentChar is '_' or '-'))
            current++;

        return text[start..current];
    }

    private MiryoMetadataConfiguration ParseMetadataConfiguration(string context)
    {
        Expect('{', context);
        SkipWhitespace();

        MiryoMetadataPreset? preset = null;
        bool? deterministic = null;
        MiryoVisibilityScope? visibility = null;
        MiryoFilterScope? monomorphs = null;
        MiryoFilterScope? openGenerics = null;
        MiryoAcceleratorsConfiguration? accelerators = null;
        bool? intrinsics = null;
        MiryoAttributeScope? attributes = null;
        bool? paramNames = null;
        MiryoFilterScope? mangledNames = null;
        MiryoFilterScope? constValues = null;
        MiryoCompression? compression = null;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        while (CurrentChar is not '}')
        {
            string key = CurrentChar is '"' ? ParseString("for Metadata property") : ParseIdentifier("for Metadata property");
            if (!seen.Add(key))
                throw Error($"Property '{key}' cannot be specified more than once in Metadata.");

            SkipWhitespace();
            Expect(':', $"after Metadata property '{key}'");
            SkipWhitespace();

            switch (key)
            {
                case "Preset":
                    preset = ParseMetadataPreset("for Preset in Metadata");
                    break;
                case "Deterministic":
                    deterministic = ParseBoolean("for Deterministic in Metadata");
                    break;
                case "Visibility":
                    visibility = ParseVisibilityScope("for Visibility in Metadata");
                    break;
                case "Monomorphs":
                    monomorphs = ParseFilterScope("for Monomorphs in Metadata");
                    break;
                case "OpenGenerics":
                    openGenerics = ParseFilterScope("for OpenGenerics in Metadata");
                    break;
                case "Accelerators":
                    accelerators = ParseAcceleratorsConfiguration("for Accelerators in Metadata");
                    break;
                case "Intrinsics":
                    intrinsics = ParseBoolean("for Intrinsics in Metadata");
                    break;
                case "Attributes":
                    attributes = ParseAttributeScope("for Attributes in Metadata");
                    break;
                case "ParamNames":
                    paramNames = ParseBoolean("for ParamNames in Metadata");
                    break;
                case "MangledNames":
                    mangledNames = ParseFilterScope("for MangledNames in Metadata");
                    break;
                case "ConstValues":
                    constValues = ParseFilterScope("for ConstValues in Metadata");
                    break;
                case "Compression":
                    compression = ParseCompression("for Compression in Metadata");
                    break;
                default:
                    throw Error($"Unknown property '{key}' in Metadata.");
            }

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);
        return new MiryoMetadataConfiguration
        {
            Preset = preset,
            Deterministic = deterministic,
            Visibility = visibility,
            Monomorphs = monomorphs,
            OpenGenerics = openGenerics,
            Accelerators = accelerators,
            Intrinsics = intrinsics,
            Attributes = attributes,
            ParamNames = paramNames,
            MangledNames = mangledNames,
            ConstValues = constValues,
            Compression = compression
        };
    }

    private MiryoAcceleratorsConfiguration ParseAcceleratorsConfiguration(string context)
    {
        if (CurrentChar is not '{')
        {
            string mode = ParseEnumToken(context).ToLowerInvariant();
            return mode switch
            {
                "all" => new MiryoAcceleratorsConfiguration
                {
                    NamespaceIndex = true,
                    LinearizedBases = true,
                    TypeLayouts = true,
                    FieldLayouts = true,
                    VTables = true,
                    OwnershipSummaries = true
                },
                "none" => new MiryoAcceleratorsConfiguration
                {
                    NamespaceIndex = false,
                    LinearizedBases = false,
                    TypeLayouts = false,
                    FieldLayouts = false,
                    VTables = false,
                    OwnershipSummaries = false
                },
                _ => throw Error($"Expected accelerator block '{{ ... }}', 'all', or 'none' {context}.")
            };
        }

        Expect('{', context);
        SkipWhitespace();

        bool? namespaceIndex = null;
        bool? linearizedBases = null;
        bool? typeLayouts = null;
        bool? fieldLayouts = null;
        bool? vTables = null;
        bool? ownershipSummaries = null;
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);

        while (CurrentChar is not '}')
        {
            string key = CurrentChar is '"' ? ParseString("for Accelerators property") : ParseIdentifier("for Accelerators property");
            if (!seen.Add(key))
                throw Error($"Property '{key}' cannot be specified more than once in Accelerators.");

            SkipWhitespace();
            Expect(':', $"after Accelerators property '{key}'");
            SkipWhitespace();

            switch (key)
            {
                case "NamespaceIndex":
                    namespaceIndex = ParseBoolean("for NamespaceIndex in Accelerators");
                    break;
                case "LinearizedBases":
                    linearizedBases = ParseBoolean("for LinearizedBases in Accelerators");
                    break;
                case "TypeLayouts":
                    typeLayouts = ParseBoolean("for TypeLayouts in Accelerators");
                    break;
                case "FieldLayouts":
                    fieldLayouts = ParseBoolean("for FieldLayouts in Accelerators");
                    break;
                case "VTables":
                    vTables = ParseBoolean("for VTables in Accelerators");
                    break;
                case "OwnershipSummaries":
                    ownershipSummaries = ParseBoolean("for OwnershipSummaries in Accelerators");
                    break;
                default:
                    throw Error($"Unknown property '{key}' in Accelerators.");
            }

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);
        return new MiryoAcceleratorsConfiguration
        {
            NamespaceIndex = namespaceIndex,
            LinearizedBases = linearizedBases,
            TypeLayouts = typeLayouts,
            FieldLayouts = fieldLayouts,
            VTables = vTables,
            OwnershipSummaries = ownershipSummaries
        };
    }

    private Dictionary<string, MiryoExtensionMode> ParseExtensionsMap(string context)
    {
        Expect('{', context);
        SkipWhitespace();

        var values = new Dictionary<string, MiryoExtensionMode>(StringComparer.OrdinalIgnoreCase);
        while (CurrentChar is not '}')
        {
            string key = CurrentChar is '"' ? ParseString("for Extensions key") : ParseIdentifier("for Extensions key");
            SkipWhitespace();
            Expect(':', $"after Extensions key '{key}'");
            SkipWhitespace();

            if (!values.TryAdd(key, ParseExtensionMode($"for Extensions.{key}")))
                throw Error($"Extension '{key}' cannot be specified more than once.");

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);
        return values;
    }

    private MiryoLinkMode ParseLinkMode(string context)
    {
        string token = ParseEnumToken(context);
        return token.ToLowerInvariant() switch
        {
            "dynamic" => MiryoLinkMode.Dynamic,
            "static" => MiryoLinkMode.Static,
            _ => throw Error($"Invalid link mode '{token}' {context}. Expected 'dynamic' or 'static'.")
        };
    }

    private MiryoLinkConfiguration ParseLinkConfiguration(string context)
    {
        Expect('{', context);
        SkipWhitespace();

        MiryoLinkMode? defaultMode = null;
        string[]? searchPaths = null;
        string[]? rpath = null;
        Dictionary<string, MiryoLinkMode>? libraries = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (CurrentChar is not '}')
        {
            string key = ParseIdentifier("for Link property name");
            if (!seen.Add(key))
                throw Error($"Link property '{key}' cannot be specified more than once.");
            SkipWhitespace();
            Expect(':', $"after Link property '{key}'");
            SkipWhitespace();

            switch (key)
            {
                case "Default":
                    defaultMode = ParseLinkMode("for Link.Default");
                    break;
                case "SearchPaths":
                    searchPaths = ParseStringArray("for Link.SearchPaths");
                    break;
                case "RPath":
                    rpath = ParseStringArray("for Link.RPath");
                    break;
                case "Libraries":
                    Expect('{', "for Link.Libraries");
                    SkipWhitespace();
                    libraries = new Dictionary<string, MiryoLinkMode>(StringComparer.OrdinalIgnoreCase);
                    while (CurrentChar is not '}')
                    {
                        string libName = CurrentChar is '"' ? ParseString("for Link.Libraries key") : ParseIdentifier("for Link.Libraries key");
                        SkipWhitespace();
                        Expect(':', $"after Link.Libraries key '{libName}'");
                        SkipWhitespace();
                        if (!libraries.TryAdd(libName, ParseLinkMode($"for Link.Libraries.{libName}")))
                            throw Error($"Library '{libName}' cannot be specified more than once.");
                        if (!ConsumeOptionalCollectionSeparator('}'))
                            break;
                    }
                    Expect('}', "for Link.Libraries");
                    break;
                default:
                    throw Error($"Unknown Link property '{key}'.");
            }

            if (!ConsumeOptionalCollectionSeparator('}'))
                break;
        }

        Expect('}', context);
        return new MiryoLinkConfiguration
        {
            Default = defaultMode,
            SearchPaths = searchPaths,
            RPath = rpath,
            Libraries = libraries
        };
    }

    /// <summary> Parses a boolean literal identifier (<c>true</c> or <c>false</c>). </summary>
    private bool ParseBoolean(string context)
    {
        string value = ParseIdentifier(context);

        return value switch
        {
            "true" => true,
            "false" => false,
            _ => throw Error($"Expected 'true' or 'false' {context}.")
        };
    }

    /// <summary> Parses a double-quoted string literal with escape sequence handling. </summary>
    private string ParseString(string context)
    {
        Expect('"', context);
        var value = new StringBuilder();

        while (true)
        {
            if (IsAtEnd)
                throw Error($"Unterminated string {context}.");

            char character = text[current++];

            if (character is '"')
                return value.ToString();

            if (character is not '\\')
            {
                value.Append(character);
                continue;
            }

            if (IsAtEnd)
                throw Error($"Unterminated escape sequence {context}.");

            value.Append(text[current++] switch
            {
                '"' => '"',
                '\\' => '\\',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                _ => throw Error($"Unsupported escape sequence {context}.")
            });
        }
    }

    /// <summary> Parses an identifier starting with a letter or underscore. </summary>
    private string ParseIdentifier(string context)
    {
        if (!CanStartIdentifier(CurrentChar))
            throw Error($"Expected an identifier {context}.");

        int start = current++;

        while (!IsAtEnd && (char.IsLetterOrDigit(CurrentChar) || CurrentChar is '_'))
            current++;

        return text[start..current];
    }

    /// <summary> Skips whitespace and consumes an optional trailing semicolon statement terminator. </summary>
    private void ConsumeOptionalStatementTerminator()
    {
        SkipWhitespace();
        if (CurrentChar is ';')
        {
            current++;
            SkipWhitespace();
        }
    }

    /// <summary>
    /// Consumes an optional comma separator or relies on whitespace/newlines inside a collection.
    /// Returns false only when the closing delimiter is reached or no more items can follow on the same line without a comma.
    /// </summary>
    private bool ConsumeOptionalCollectionSeparator(char closingDelimiter)
    {
        bool sawNewline = SkipWhitespaceTrackingNewline();

        if (CurrentChar == closingDelimiter)
            return false;

        if (CurrentChar is ',')
        {
            current++;
            SkipWhitespace();
            return CurrentChar != closingDelimiter;
        }

        return sawNewline;
    }

    /// <summary> Consumes the expected character <paramref name="expected"/> or throws a parse error. </summary>
    private void Expect(char expected, string context)
    {
        if (CurrentChar != expected)
            throw Error($"Expected '{expected}' {context}.");

        current++;
    }

    /// <summary> Advances past whitespace and comments without reporting whether a newline was seen. </summary>
    private void SkipWhitespace() => _ = SkipWhitespaceTrackingNewline();

    /// <summary> Advances past whitespace and <c>#</c>, <c>//</c>, and <c>/* ... */</c> comments, returning whether a newline was encountered. </summary>
    private bool SkipWhitespaceTrackingNewline()
    {
        bool sawNewline = false;

        while (!IsAtEnd)
        {
            char ch = CurrentChar;

            if (char.IsWhiteSpace(ch))
            {
                if (ch == '\n')
                    sawNewline = true;
                current++;
                continue;
            }

            if (ch == '#')
            {
                while (!IsAtEnd && CurrentChar != '\n')
                    current++;
                continue;
            }

            if (ch == '/' && current + 1 < text.Length)
            {
                char next = text[current + 1];
                if (next == '/')
                {
                    current += 2;
                    while (!IsAtEnd && CurrentChar != '\n')
                        current++;
                    continue;
                }
                if (next == '*')
                {
                    current += 2;
                    while (!IsAtEnd)
                    {
                        if (CurrentChar == '\n')
                            sawNewline = true;
                        if (CurrentChar == '*' && current + 1 < text.Length && text[current + 1] == '/')
                        {
                            current += 2;
                            break;
                        }
                        current++;
                    }
                    continue;
                }
            }

            break;
        }

        return sawNewline;
    }

    private bool IsAtEnd => current >= text.Length;
    private char CurrentChar => IsAtEnd ? '\0' : text[current];

    /// <summary> Returns whether <paramref name="character"/> can begin an identifier. </summary>
    private static bool CanStartIdentifier(char character) => char.IsLetter(character) || character is '_';

    /// <summary> Creates a <see cref="MahoProjectParseException"/> anchored at the current cursor offset. </summary>
    private MahoProjectParseException Error(string message)
    {
        int line = 1;
        int col = 1;
        int limit = Math.Min(current, text.Length);
        for (int i = 0; i < limit; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                col = 1;
            }
            else if (text[i] != '\r')
            {
                col++;
            }
        }
        return new(message, current, line, col);
    }
}

/// <summary>Exception thrown when parsing a <c>.mhpr</c> project or <c>.mrws</c> workspace file fails.</summary>
public sealed class MahoProjectParseException : Exception
{
    public int Position { get; }
    public int Line { get; }
    public int Column { get; }

    /// <summary> Initializes a parse exception with a diagnostic message and source position. </summary>
    public MahoProjectParseException(string message, int position, int line = 1, int column = 1)
        : base($"{message} (line {line}, column {column}, at character {position}).")
    {
        Position = position;
        Line = line;
        Column = column;
    }
}
