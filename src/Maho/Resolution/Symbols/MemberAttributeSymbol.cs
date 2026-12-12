using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class MemberAttributeSymbol : NestedAttributeSymbol
{
    /// <summary> Initializes a new member attribute symbol nested inside a containing type or symbol. </summary>
    public MemberAttributeSymbol(SymbolID id, SymbolPart name, Scope enclosingScope, SymbolHandle? parent, AttributeSignature? syntax) : base(id, name, enclosingScope, parent, syntax)
    {

    }
}