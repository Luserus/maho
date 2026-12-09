using Maho.Syntax;

namespace Maho.Resolution;

internal abstract class LocalTypeSymbol : NestedTypeSymbol
{
    /// <summary> Initializes a new local type symbol declared inside a callable body. </summary>
    public LocalTypeSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, TypeKind typeKind, SymbolHandle? parent,
                        TypeDeclaration? syntax) : base(id, enclosingScope, name, typeKind, parent, syntax)
    {
        
    }
}