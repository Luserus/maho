using System;
using Maho.Metadata;

namespace Maho;

/// <summary>
/// Base abstraction unifying live source-backed <see cref="Compilation"/> references and
/// serialized metadata symbol-table references passed into a <see cref="Compilation"/>.
/// </summary>
public abstract class MetadataOrProjectReference
{
    /// <summary> Optional compiler-provided extern alias spec (e.g. <c>"LibA"</c> or <c>"global,LibA"</c>). </summary>
    public string? AliasSpec { get; init; }

    /// <summary>
    /// Whether this module reference transitively re-exports its public declarations and conformances
    /// to downstream consumers. Defaults to <see langword="false"/> (non-transitive).
    /// </summary>
    public bool Export { get; init; }

    /// <summary> Stable canonical identity used for cache matching and diamond deduplication. </summary>
    public abstract string CanonicalIdentity { get; }
}

/// <summary> Reference backed by a live analyzed <see cref="Maho.Compilation"/> instance. </summary>
public sealed class CompilationReference : MetadataOrProjectReference
{
    /// <summary> Creates a reference wrapping <paramref name="compilation"/>. </summary>
    public CompilationReference(Compilation compilation, string? aliasSpec = null, bool export = false)
    {
        Compilation = compilation ?? throw new ArgumentNullException(nameof(compilation));
        AliasSpec = aliasSpec;
        Export = export;
    }

    /// <summary> The referenced live <see cref="Maho.Compilation"/>. </summary>
    public Compilation Compilation { get; }

    /// <inheritdoc />
    public override string CanonicalIdentity =>
        Compilation.Options.ProjectFilePath
        ?? Compilation.Options.RootDirectory
        ?? $"comp:{Compilation.ModuleName}:{Compilation.ProjectName}";
}

/// <summary> Reference backed by an external or serialized symbol table via <see cref="ISymbolMetadataProvider"/>. </summary>
public sealed class SymbolMetadataReference : MetadataOrProjectReference
{
    /// <summary> Creates a reference backed by <paramref name="metadataProvider"/>. </summary>
    public SymbolMetadataReference(ISymbolMetadataProvider metadataProvider, string? aliasSpec = null, bool export = false)
    {
        MetadataProvider = metadataProvider ?? throw new ArgumentNullException(nameof(metadataProvider));
        AliasSpec = aliasSpec;
        Export = export;
    }

    /// <summary> Provider capable of hydrating the module's symbol table. </summary>
    public ISymbolMetadataProvider MetadataProvider { get; }

    /// <inheritdoc />
    public override string CanonicalIdentity => MetadataProvider.CanonicalIdentity;
}

