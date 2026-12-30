namespace Maho.Syntax;

/// <summary> Represents a single argument passed to a macro invocation. </summary>
internal sealed class MacroArgumentSyntax : CompositeSyntaxNode
{
    /// <summary> The token slice comprising the argument. </summary>
    public TokenStream Tokens { get; }

    /// <summary> The pre-parsed expression representation if available. </summary>
    public Expression? ParsedExpression { get; }

    /// <summary> Initializes a new macro argument syntax node. </summary>
    public MacroArgumentSyntax(TokenStream tokens, Expression? parsedExpression = null)
    {
        Tokens = tokens;
        ParsedExpression = parsedExpression;
    }
}
