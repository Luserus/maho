using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class UnionVariantSymbol : Symbol
{
    public int VariantIndex { get; }
    public SymbolHandle ContainingType { get; }
    public UnionVariantDeclaration? Syntax { get; }
    public TypeRef Type { get; internal set; }
    public List<SymbolHandle> Attributes { get; internal set; }

    /// <summary>
    /// Initializes a new <see cref="UnionVariantSymbol"/> belonging to a nominal <c>union</c> type.
    /// </summary>
    public UnionVariantSymbol(
        SymbolID id,
        Scope enclosingScope,
        SymbolPart name,
        int variantIndex,
        SymbolHandle containingType,
        UnionVariantDeclaration? syntax)
        : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.UnionVariant;
        VariantIndex = variantIndex;
        ContainingType = containingType;
        Syntax = syntax;
        Type = TypeRef.Unresolved;
        Attributes = [];
    }
}

