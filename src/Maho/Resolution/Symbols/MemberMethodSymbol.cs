using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class MemberMethodSymbol : MethodSymbol
{
    /// <summary> Initializes a new member method symbol belonging to a containing type or symbol. </summary>
    public MemberMethodSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, SymbolHandle? parent, FunctionDeclaration? syntax)
    : base(id, enclosingScope, name, parent, syntax)
    {

    }
}