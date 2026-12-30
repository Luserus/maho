namespace Maho.Resolution;

/// <summary>
/// A synthetic storage root for a materialized statement-scoped temporary value.
/// </summary>
internal sealed class TemporaryStorageSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Variable;
    public TypeRef Type { get; }

    /// <summary>Initializes a new synthetic temporary storage variable symbol with the given <paramref name="type"/>.</summary>
    public TemporaryStorageSymbol(Scope enclosingScope, TypeRef type)
        : base(new SymbolPart("$temp"), enclosingScope)
    {
        Type = type;
    }
}

