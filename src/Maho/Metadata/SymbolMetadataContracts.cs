using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using EishoCodec;
using EishoCodec.Container;
using Maho.Resolution;

namespace Maho.Metadata;

/// <summary> Declares the structural kind of a symbol type encoded in the compiler's canonical metadata protocol. </summary>
public enum MetadataTypeKind : byte
{
    Struct,
    Class,
    Trait,
    Attribute,
    Union,
    Enum
}

/// <summary> Visibility and semantic modifiers for types exported over the metadata symbol-table protocol. </summary>
[Flags]
public enum MetadataTypeModifiers : ulong
{
    None = 0,
    Public = 1UL << 0,
    Internal = 1UL << 1,
    Private = 1UL << 2,
    Protected = 1UL << 3,
    Static = 1UL << 4,
    Sealed = 1UL << 5,
    Readonly = 1UL << 6,
    Unsafe = 1UL << 7,
    Intrinsic = 1UL << 8,
    Untagged = 1UL << 9,
    Closed = 1UL << 10,
    NonInherit = 1UL << 11,
    Const = 1UL << 12,
    ConstOnly = 1UL << 13,
    Managed = 1UL << 14
}

/// <summary> Visibility and semantic modifiers for callables exported over the metadata symbol-table protocol. </summary>
[Flags]
public enum MetadataFunctionModifiers : ulong
{
    None = 0,
    Public = 1UL << 0,
    Internal = 1UL << 1,
    Private = 1UL << 2,
    Protected = 1UL << 3,
    Static = 1UL << 4,
    Virtual = 1UL << 5,
    Override = 1UL << 6,
    Readonly = 1UL << 7,
    Unsafe = 1UL << 8,
    UnsafeOnly = 1UL << 9,
    Intrinsic = 1UL << 10,
    Const = 1UL << 11,
    ConstOnly = 1UL << 12,
    Extern = 1UL << 13
}

/// <summary> Visibility and mutability modifiers for fields, globals, and constants in protocol metadata. </summary>
[Flags]
public enum MetadataVariableModifiers : ulong
{
    None = 0,
    Public = 1UL << 0,
    Internal = 1UL << 1,
    Private = 1UL << 2,
    Protected = 1UL << 3,
    Static = 1UL << 4,
    Readonly = 1UL << 5,
    Const = 1UL << 6,
    Mut = 1UL << 8
}

/// <summary> Kind of compile-time generic parameter in protocol metadata. </summary>
public enum MetadataGenericParamKind : byte
{
    Type,
    Const,
    IntLiteral,
    FloatLiteral,
    StringLiteral,
    CharLiteral,
    Lifetime,
    Any
}

/// <summary> Primitive literal constant value kind encoded in the metadata protocol. </summary>
public enum MetadataConstantKind : byte
{
    Unit,
    Bool,
    Int,
    Float,
    Char,
    Str
}

/// <summary> Encodes an upstream dependency edge inside a metadata module header. </summary>
public sealed record MetadataDependencyRef(
    string ModuleName,
    string? Alias = null,
    bool Export = false,
    string? Fingerprint = null);

/// <summary>
/// Canonical module-level header for any metadata symbol table independent of on-disk format.
/// </summary>
public sealed record MetadataModuleHeader(
    int ProtocolVersion,
    string ProjectName,
    string ModuleName,
    bool AllowManaged = true,
    string? Fingerprint = null,
    IReadOnlyList<MetadataDependencyRef>? Dependencies = null,
    IReadOnlyDictionary<string, string>? GlobalAliases = null,
    IReadOnlyList<string>? DeriveHelperAttributes = null,
    IReadOnlyList<string>? ModuleAttributes = null);

/// <summary> Describes a generic parameter in the canonical metadata protocol. </summary>
public sealed record MetadataGenericParamDescriptor(
    string Name,
    MetadataGenericParamKind Kind = MetadataGenericParamKind.Type,
    bool IsVariadic = false,
    string? ConstantTypeName = null,
    IReadOnlyList<string>? ConstraintTypeNames = null);

/// <summary> Describes a field member declared on a nominal type. </summary>
public sealed record MetadataFieldDescriptor(
    string Name,
    string TypeName,
    MetadataVariableModifiers Modifiers = MetadataVariableModifiers.Public,
    bool IsVariadicPack = false);

/// <summary> Describes a type method declared on a nominal type. </summary>
public sealed record MetadataMethodDescriptor(
    string Name,
    string ReturnTypeName,
    IReadOnlyList<MetadataParamDescriptor>? Parameters = null,
    MetadataFunctionModifiers Modifiers = MetadataFunctionModifiers.Public,
    IReadOnlyList<MetadataGenericParamDescriptor>? GenericParameters = null,
    string? IntrinsicSignature = null,
    string? IntrinsicConstSignature = null);

/// <summary> Describes a callable parameter in the canonical metadata protocol. </summary>
public sealed record MetadataParamDescriptor(
    string Name,
    string TypeName,
    MetadataVariableModifiers Modifiers = MetadataVariableModifiers.None);

/// <summary> Describes a top-level or namespaced nominal type in the canonical metadata protocol. </summary>
public sealed record MetadataTypeDescriptor(
    string Name,
    MetadataTypeKind TypeKind,
    MetadataTypeModifiers Modifiers = MetadataTypeModifiers.Public,
    string? NamespacePath = null,
    IReadOnlyList<string>? BaseTypeNames = null,
    IReadOnlyList<MetadataGenericParamDescriptor>? GenericParameters = null,
    IReadOnlyList<MetadataFieldDescriptor>? Fields = null,
    IReadOnlyList<MetadataMethodDescriptor>? Methods = null);

/// <summary> Describes a top-level or namespaced function in the canonical metadata protocol. </summary>
public sealed record MetadataFunctionDescriptor(
    string Name,
    string ReturnTypeName,
    IReadOnlyList<MetadataParamDescriptor>? Parameters = null,
    MetadataFunctionModifiers Modifiers = MetadataFunctionModifiers.Public,
    string? NamespacePath = null,
    IReadOnlyList<MetadataGenericParamDescriptor>? GenericParameters = null,
    string? IntrinsicSignature = null,
    string? IntrinsicConstSignature = null);

/// <summary> Encodes a folded scalar constant value in canonical protocol form. </summary>
public sealed record MetadataConstantValue(
    MetadataConstantKind Kind,
    string? RawValue = null);

/// <summary> Describes a top-level or namespaced constant symbol in canonical protocol form. </summary>
public sealed record MetadataConstantDescriptor(
    string Name,
    string TypeName,
    MetadataConstantValue Value,
    MetadataVariableModifiers Modifiers = MetadataVariableModifiers.Public | MetadataVariableModifiers.Const,
    string? NamespacePath = null);

/// <summary> Describes a type alias exported by a metadata module. </summary>
public sealed record MetadataAliasDescriptor(
    string Name,
    string TargetTypeName,
    string? NamespacePath = null,
    bool IsPublic = true);

/// <summary> Describes an explicit trait conformance exported by a metadata module. </summary>
public sealed record MetadataTraitConformanceDescriptor(
    string TargetTypeName,
    string TraitTypeName,
    Resolution.Accessibility Accessibility = Resolution.Accessibility.Public);

/// <summary>
/// Canonical, serialization-agnostic compiler metadata symbol-table protocol.
/// External build tools (including Miryo for foreign runtime metadata formats) translate any custom
/// on-disk schema into this fixed interchange structure for consumption by <c>mahoc</c> / <c>Maho</c>.
/// </summary>
public sealed class CompilerMetadataTable
{
    public const int CurrentProtocolVersion = 1;

    public required MetadataModuleHeader Header { get; init; }
    public IReadOnlyList<MetadataTypeDescriptor> Types { get; init; } = [];
    public IReadOnlyList<MetadataFunctionDescriptor> Functions { get; init; } = [];
    public IReadOnlyList<MetadataConstantDescriptor> Constants { get; init; } = [];
    public IReadOnlyList<MetadataAliasDescriptor> Aliases { get; init; } = [];
    public IReadOnlyList<MetadataTraitConformanceDescriptor> Conformances { get; init; } = [];

    /// <summary> Serializes this protocol table to UTF-8 JSON for build-system interchange (<c>.mhproto</c>). </summary>
    public string ToJson(bool indented = false) =>
        indented
            ? JsonSerializer.Serialize(this, MetadataIndentedJsonContext.Default.CompilerMetadataTable)
            : JsonSerializer.Serialize(this, MetadataJsonContext.Default.CompilerMetadataTable);

    /// <summary> Deserializes a canonical protocol table from UTF-8 JSON (<c>.mhproto</c>). </summary>
    public static CompilerMetadataTable FromJson(string json)
    {
        var table = JsonSerializer.Deserialize(json, MetadataJsonContext.Default.CompilerMetadataTable)
            ?? throw new InvalidDataException("Invalid protocol metadata table: JSON root evaluated to null.");
        if (table.Header is null)
            throw new InvalidDataException("Invalid protocol metadata table: missing 'header'.");
        if (table.Header.ProtocolVersion != CurrentProtocolVersion)
            throw new InvalidDataException($"Unsupported protocol metadata version {table.Header.ProtocolVersion} (expected {CurrentProtocolVersion}).");
        return table;
    }
}

/// <summary>
/// Abstraction supplying a module's canonical metadata symbol table (in-memory, protocol stream, or future binary format).
/// </summary>
public interface ISymbolMetadataProvider
{
    /// <summary> Unique canonical identity of the referenced metadata artifact or module. </summary>
    string CanonicalIdentity { get; }

    /// <summary> Reads the lightweight module header without hydrating full symbol tables. </summary>
    MetadataModuleHeader ReadHeader();

    /// <summary> Returns the canonical compiler metadata symbol table for hydration into a <see cref="Compilation"/>. </summary>
    CompilerMetadataTable ReadTable();
}

/// <summary>
/// Optional lazy payload provider for deferred generic bodies, <c>const fn</c> evaluators, inline bodies,
/// and macro templates stored alongside metadata symbols.
/// </summary>
public interface IMetadataBodyProvider
{
    /// <summary> Attempts to read deferred AST/IR/token payload bytes for the symbol identified by <paramref name="symbolKey"/>. </summary>
    bool TryGetBodyPayload(string symbolKey, out ReadOnlyMemory<byte> payload);
}

/// <summary>
/// Optional source-location companion provider for mapping metadata symbols back to source spans during tooling queries.
/// </summary>
public interface ISourceSpanMetadataProvider
{
    /// <summary> Attempts to resolve original declaring location metadata for <paramref name="symbolKey"/>. </summary>
    bool TryGetSourceSpan(string symbolKey, out string? filePath, out int line, out int column);
}

/// <summary> Reader factory capable of opening on-disk metadata artifacts into an <see cref="ISymbolMetadataProvider"/>. </summary>
public interface IMetadataFormatReader
{
    /// <summary> Returns whether this reader supports the artifact at <paramref name="path"/> (or its header magic bytes). </summary>
    bool CanRead(string path, ReadOnlySpan<byte> headerBytes);

    /// <summary> Opens <paramref name="path"/> into an <see cref="ISymbolMetadataProvider"/>. </summary>
    ISymbolMetadataProvider Open(string path);
}

/// <summary> In-memory provider wrapping a preconstructed <see cref="CompilerMetadataTable"/>. </summary>
public sealed class InMemorySymbolMetadataProvider : ISymbolMetadataProvider
{
    private readonly CompilerMetadataTable table;

    /// <summary> Initializes an in-memory symbol metadata provider over <paramref name="table"/>. </summary>
    public InMemorySymbolMetadataProvider(CompilerMetadataTable table, string? canonicalIdentity = null)
    {
        this.table = table ?? throw new ArgumentNullException(nameof(table));
        CanonicalIdentity = canonicalIdentity ?? $"mem:{table.Header.ModuleName}:{table.Header.Fingerprint ?? table.Header.ProjectName}";
    }

    /// <inheritdoc />
    public string CanonicalIdentity { get; }

    /// <inheritdoc />
    public MetadataModuleHeader ReadHeader() => table.Header;

    /// <inheritdoc />
    public CompilerMetadataTable ReadTable() => table;
}

/// <summary> Reader for canonical compiler protocol interchange tables (<c>.mhproto</c>). </summary>
public sealed class ProtocolMetadataTableReader : IMetadataFormatReader
{
    /// <inheritdoc />
    public bool CanRead(string path, ReadOnlySpan<byte> headerBytes)
    {
        if (string.Equals(Path.GetExtension(path), ".mhproto", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (byte b in headerBytes)
        {
            if (b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                continue;
            return b == (byte)'{';
        }
        return false;
    }

    /// <inheritdoc />
    public ISymbolMetadataProvider Open(string path)
    {
        string fullPath = Path.GetFullPath(path);
        string text = File.ReadAllText(fullPath);
        var table = CompilerMetadataTable.FromJson(text);
        return new InMemorySymbolMetadataProvider(table, fullPath);
    }
}

/// <summary>
/// Provider backed by a zero-copy Eisho binary metadata image (<c>.eim</c>) or portable bundle (<c>.eib</c>).
/// </summary>
public sealed class EishoSymbolMetadataProvider : ISymbolMetadataProvider
{
    private readonly EishoReader reader;

    public EishoReader Reader => reader;

    public EishoSymbolMetadataProvider(byte[] rawBytes, string? canonicalIdentity = null)
    {
        ArgumentNullException.ThrowIfNull(rawBytes);
        if (rawBytes.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(rawBytes.AsSpan(0, 4)) == EishoFormat.BundleMagic)
        {
            var container = new ContainerReader(rawBytes);
            if (!container.TryGetSection(EishoFormat.SectionMeta, out var metaBytes))
                throw new InvalidDataException("Eisho bundle (.eib) does not contain a required META section.");
            reader = new EishoReader(metaBytes.ToArray());
        }
        else
        {
            reader = new EishoReader(rawBytes);
        }

        string modName = reader.ModuleDefs.Length > 0 ? reader.Strings.GetString(reader.ModuleDefs[0].NameStr) : "Unknown";
        CanonicalIdentity = canonicalIdentity ?? $"eisho:{modName}:{reader.Header.ContentHashLo:X16}{reader.Header.ContentHashHi:X16}";
    }

    public string CanonicalIdentity { get; }

    public MetadataModuleHeader ReadHeader()
    {
        var mod = reader.ModuleDefs.Length > 0 ? reader.ModuleDefs[0] : default;
        string modName = mod.NameStr != 0 ? reader.Strings.GetString(mod.NameStr) : "Unknown";
        string projName = mod.ProjectNameStr != 0 ? reader.Strings.GetString(mod.ProjectNameStr) : modName;
        var deps = new List<MetadataDependencyRef>(reader.ModuleRefs.Length);
        for (int i = 0; i < reader.ModuleRefs.Length; i++)
        {
            var mr = reader.ModuleRefs[i];
            deps.Add(new MetadataDependencyRef(
                reader.Strings.GetString(mr.CanonicalNameStr),
                mr.AliasStr != 0 ? reader.Strings.GetString(mr.AliasStr) : null,
                mr.Flags.HasFlag(ModuleRefFlags.Export)));
        }

        return new MetadataModuleHeader(
            ProtocolVersion: CompilerMetadataTable.CurrentProtocolVersion,
            ProjectName: projName,
            ModuleName: modName,
            AllowManaged: mod.Flags.HasFlag(ModuleDefFlags.AllowManaged),
            Fingerprint: $"{reader.Header.ContentHashLo:X16}{reader.Header.ContentHashHi:X16}",
            Dependencies: deps);
    }

    public CompilerMetadataTable ReadTable() => new() { Header = ReadHeader() };
}

/// <summary>Reader for Eisho binary metadata (<c>.eim</c>) and portable bundle (<c>.eib</c>) artifacts.</summary>
public sealed class EishoMetadataReader : IMetadataFormatReader
{
    public bool CanRead(string path, ReadOnlySpan<byte> headerBytes)
    {
        string ext = Path.GetExtension(path);
        if (string.Equals(ext, EishoFormat.MetadataExtension, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(ext, EishoFormat.BundleExtension, StringComparison.OrdinalIgnoreCase))
            return true;

        if (headerBytes.Length >= 4)
        {
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes[..4]);
            return magic == EishoFormat.MetaMagic || magic == EishoFormat.BundleMagic;
        }
        return false;
    }

    public ISymbolMetadataProvider Open(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return new EishoSymbolMetadataProvider(File.ReadAllBytes(fullPath), fullPath);
    }
}

/// <summary>
/// Placeholder reader for legacy <c>.mhmeta</c> files (use <c>.eim</c>/<c>.eib</c> via <see cref="EishoMetadataReader"/>).
/// </summary>
public sealed class StubNativeMetadataReader : IMetadataFormatReader
{
    /// <inheritdoc />
    public bool CanRead(string path, ReadOnlySpan<byte> headerBytes) =>
        string.Equals(Path.GetExtension(path), ".mhmeta", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public ISymbolMetadataProvider Open(string path) =>
        throw new NotSupportedException(
            $"Native binary metadata symbol tables ('{Path.GetFileName(path)}') are not yet implemented because the on-disk schema has not been finalized. " +
            "Pass an Eisho metadata artifact (.eim/.eib), a canonical protocol table (.mhproto), or an analyzed Compilation instead.");
}

/// <summary>
/// Central registry mapping metadata artifact formats to <see cref="IMetadataFormatReader"/> implementations.
/// Allows future binary/archive schemas to plug in without altering semantic resolution.
/// </summary>
public sealed class MetadataReaderRegistry
{
    private readonly List<IMetadataFormatReader> readers = [];

    /// <summary> Default registry containing the canonical protocol reader and native metadata stub. </summary>
    public static MetadataReaderRegistry Default { get; } = CreateDefault();

    private static MetadataReaderRegistry CreateDefault()
    {
        var registry = new MetadataReaderRegistry();
        registry.Register(new ProtocolMetadataTableReader());
        registry.Register(new StubNativeMetadataReader());
        registry.Register(new EishoMetadataReader());
        return registry;
    }

    /// <summary> Registers a metadata format reader with highest precedence. </summary>
    public void Register(IMetadataFormatReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        readers.Insert(0, reader);
    }

    /// <summary> Opens a metadata file using the first matching <see cref="IMetadataFormatReader"/>. </summary>
    public ISymbolMetadataProvider Open(string path)
    {
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"Referenced metadata file not found: {fullPath}", fullPath);

        Span<byte> header = stackalloc byte[32];
        int bytesRead = 0;
        using (var fs = File.OpenRead(fullPath))
            bytesRead = fs.Read(header);

        ReadOnlySpan<byte> headerSlice = header[..bytesRead];
        foreach (var reader in readers)
        {
            if (reader.CanRead(fullPath, headerSlice))
                return reader.Open(fullPath);
        }

        throw new NotSupportedException(
            $"Unrecognized metadata format for '{fullPath}'. Register an IMetadataFormatReader or supply a canonical .mhproto protocol table.");
    }
}

