using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class LocalAttributeSymbol : NestedAttributeSymbol
{
    /// <summary>
    /// Initializes a new <see cref="LocalAttributeSymbol"/> declared within a local scope.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="name">The attribute name part.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="parent">The handle of the enclosing function or symbol, if any.</param>
    /// <param name="syntax">The declaring attribute signature syntax, if any.</param>
    public LocalAttributeSymbol(SymbolID id, SymbolPart name, Scope enclosingScope, SymbolHandle? parent, AttributeSignature? syntax) : base(id, name, enclosingScope, parent, syntax)
    {
    }
}