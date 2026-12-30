namespace Maho.Syntax;

/// <summary> Represents a catch clause in a try expression: <c>catch [(var: Type | Type | _)] { ... }</c>. </summary>
internal sealed class CatchClause : CompositeSyntaxNode
{
    public Token CatchKeyword { get; }
    public Token? OpenParen { get; }
    public Token? VariableIdentifier { get; }
    public Token? ColonToken { get; }
    public TypeSyntax? Type { get; }
    public Token? CloseParen { get; }
    public BlockExpression Block { get; internal set; }

    /// <summary> Creates one catch clause syntax node. </summary>
    public CatchClause(
        Token catchKeyword,
        Token? openParen,
        TypeSyntax? type,
        Token? variableIdentifier,
        Token? closeParen,
        BlockExpression block,
        Token? colonToken = null)
    {
        CatchKeyword = catchKeyword;
        OpenParen = openParen;
        VariableIdentifier = variableIdentifier;
        ColonToken = colonToken;
        Type = type;
        CloseParen = closeParen;
        Block = block;
    }
}

