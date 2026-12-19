using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Symbol representing a product or member-bearing type (struct, class, or trait).</summary>
internal sealed class ProductTypeSymbol : TypeSymbol
{
    public List<SymbolHandle> Fields { get; internal set; }
    public List<SymbolHandle> Properties { get; internal set; }
    public List<SymbolHandle> Methods { get; internal set; }
    public List<SymbolHandle> NestedTypes { get; internal set; }

    /// <summary> Initializes a new top-level product type symbol (struct, class, trait, or module-like type). </summary>
    public ProductTypeSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, TypeKind typeKind, NamespaceTrieNode? containingNamespace, TypeDeclaration? syntax)
    : base(id, enclosingScope, name, typeKind, containingNamespace, syntax)
    {
        Fields = [];
        Properties = [];
        Methods = [];
        NestedTypes = [];
    }
}