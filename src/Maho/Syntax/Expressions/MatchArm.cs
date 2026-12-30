namespace Maho.Syntax;

/// <summary> Represents a single arm in a match expression: <c>pattern =&gt; expression</c>. </summary>
internal sealed class MatchArm : CompositeSyntaxNode
{
    public PatternSyntax Pattern { get; }
    public Token ArrowToken { get; }
    public Expression Expression { get; internal set; }
    public Token? CommaToken { get; }

    /// <summary> Creates one match arm syntax node. </summary>
    public MatchArm(PatternSyntax pattern, Token arrowToken, Expression expression, Token? commaToken = null)
    {
        Pattern = pattern;
        ArrowToken = arrowToken;
        Expression = expression;
        CommaToken = commaToken;
    }
}

