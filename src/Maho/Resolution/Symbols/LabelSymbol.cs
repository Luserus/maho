using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class LabelSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.Label;
    public SymbolHandle? ContainingFunction { get; }

    public SyntaxNode? Syntax { get; }

    /// <summary>
    /// Initializes a new <see cref="LabelSymbol"/> for a control-flow label inside a function or method.
    /// </summary>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The label name part.</param>
    /// <param name="containingFunction">The handle of the containing function or method, if any.</param>
    /// <param name="syntax">The declaring label syntax node, if any.</param>
    public LabelSymbol(Scope enclosingScope, SymbolPart name, SymbolHandle? containingFunction, SyntaxNode? syntax) : base(name, enclosingScope)
    {
        ContainingFunction = containingFunction;
        Syntax = syntax;
    }
}