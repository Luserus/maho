using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class LocalProductTypeSymbol : LocalTypeSymbol
{
    public List<SymbolHandle> Fields { get; internal set; }
    public List<SymbolHandle> Properties { get; internal set; }
    public List<SymbolHandle> Methods { get; internal set; }
    public List<SymbolHandle> NestedTypes { get; internal set; }

    /// <summary>
    /// Initializes a new <see cref="LocalProductTypeSymbol"/> declared within a local function or block scope.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The type name part.</param>
    /// <param name="typeKind">The product type kind (such as struct or class).</param>
    /// <param name="parent">The handle of the enclosing parent symbol, if any.</param>
    /// <param name="syntax">The declaring type syntax node, if any.</param>
    public LocalProductTypeSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent, TypeDeclaration? syntax) : base(id, enclosingScope, name, typeKind, parent, syntax)
    {
        Fields = [];
        Properties = [];
        Methods = [];
        NestedTypes = [];
    }
}