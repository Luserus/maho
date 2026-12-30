using Maho.Syntax;

namespace Maho.Syntax;

/// <summary> Represents the template body of a macro arm, preserving token structure for hygiene and substitution. </summary>
internal sealed class MacroTemplateSyntax : CompositeSyntaxNode
{
    /// <summary> The token stream comprising the macro template. </summary>
    public TokenStream Tokens { get; }

    /// <summary> True if defined with an expression arrow '=> expr;' rather than a block '{ ... }'. </summary>
    public bool IsExpression { get; }

    /// <summary> Initializes a <see cref="MacroTemplateSyntax"/> with its raw template tokens and body form. </summary>
    public MacroTemplateSyntax(TokenStream tokens, bool isExpression)
    {
        Tokens = tokens;
        IsExpression = isExpression;
    }
}
