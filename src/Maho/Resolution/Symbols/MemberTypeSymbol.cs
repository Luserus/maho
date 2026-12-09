using Maho.Syntax;

namespace Maho.Resolution;

internal abstract class MemberTypeSymbol : NestedTypeSymbol
{
    /// <summary> Initializes a new member type symbol nested inside a containing type or symbol. </summary>
    public MemberTypeSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent,
                                TypeDeclaration? syntax) : base(id, enclosingScope, name, typeKind, parent, syntax)
    {
        
    }
}