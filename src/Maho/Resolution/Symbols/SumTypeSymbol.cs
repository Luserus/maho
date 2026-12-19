using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Symbol representing a tagged or untagged sum type (enum or union).</summary>
internal sealed class SumTypeSymbol : TypeSymbol, ISumTypeSymbol
{
    public bool IsUntagged { get; set; }
    public TypeRef? DiscriminantType { get; set; }
    public List<SymbolHandle> EnumVariants { get; }
    public List<SymbolHandle> UnionVariants { get; }
    public List<TypeRef> UnionConstituents { get; set; }
    public List<SymbolHandle> Methods { get; internal set; }
    public List<SymbolHandle> NestedTypes { get; internal set; }

    /// <summary> Initializes a new top-level sum type symbol (enum or union). </summary>
    public SumTypeSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, TypeKind typeKind, NamespaceTrieNode? containingNamespace, TypeDeclaration? syntax)
    : base(id, enclosingScope, name, typeKind, containingNamespace, syntax)
    {
        EnumVariants = [];
        UnionVariants = [];
        UnionConstituents = [];
        Methods = [];
        NestedTypes = [];
    }
}
