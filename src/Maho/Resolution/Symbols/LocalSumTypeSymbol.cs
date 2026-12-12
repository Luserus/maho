using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class LocalSumTypeSymbol : LocalTypeSymbol, ISumTypeSymbol
{
    public bool IsUntagged { get; set; }
    public TypeRef? DiscriminantType { get; set; }
    public List<SymbolHandle> EnumVariants { get; }
    public List<SymbolHandle> UnionVariants { get; }
    public List<TypeRef> UnionConstituents { get; set; }
    public List<SymbolHandle> Methods { get; internal set; }
    public List<SymbolHandle> NestedTypes { get; internal set; }

    /// <summary> Initializes a new local sum type symbol (enum or union) declared inside a callable body. </summary>
    public LocalSumTypeSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent, TypeDeclaration? syntax)
        : base(id, enclosingScope, name, typeKind, parent, syntax)
    {
        EnumVariants = [];
        UnionVariants = [];
        UnionConstituents = [];
        Methods = [];
        NestedTypes = [];
    }
}
