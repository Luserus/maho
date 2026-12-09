namespace Maho.Resolution;

/// <summary> Represents a compiled module imported automatically or bound via <c>extern using</c>. </summary>
internal sealed class ModuleSymbol : Symbol
{
    /// <summary> Canonical PascalCase module name of the referenced compilation. </summary>
    public string CanonicalModuleName { get; }

    /// <summary> Optional compiler-assigned alias for disambiguating duplicate module names. </summary>
    public string? CompilerAlias { get; }

    /// <summary> The semantic resolution context owned by the referenced module. </summary>
    public ResolutionContext SourceContext { get; }

    /// <summary> Project identifier of the referenced module. </summary>
    public int TargetProjectId => SourceContext.ProjectId;

    /// <summary> Initializes a new module symbol bound to <paramref name="sourceContext"/>. </summary>
    /// <param name="id">The symbol identifier within the enclosing context.</param>
    /// <param name="enclosingScope">The scope in which the module binding is declared.</param>
    /// <param name="canonicalModuleName">The canonical PascalCase module name of the referenced compilation.</param>
    /// <param name="compilerAlias">An optional compiler-assigned alias for disambiguating duplicate module names.</param>
    /// <param name="sourceContext">The semantic resolution context owned by the referenced module.</param>
    public ModuleSymbol(
        SymbolID id,
        Scope enclosingScope,
        string canonicalModuleName,
        string? compilerAlias,
        ResolutionContext sourceContext)
        : base(id, new SymbolPart(canonicalModuleName), enclosingScope)
    {
        Kind = SymbolKind.Module;
        CanonicalModuleName = canonicalModuleName;
        CompilerAlias = compilerAlias;
        SourceContext = sourceContext;
        ProjectId = sourceContext.ProjectId;
    }
}

