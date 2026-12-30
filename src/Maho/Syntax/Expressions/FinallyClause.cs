namespace Maho.Syntax;

/// <summary> Represents a finally clause in a try expression: <c>finally { ... }</c>. </summary>
internal sealed class FinallyClause : CompositeSyntaxNode
{
    public Token FinallyKeyword { get; }
    public BlockExpression Block { get; internal set; }

    /// <summary> Creates one finally clause syntax node. </summary>
    public FinallyClause(Token finallyKeyword, BlockExpression block)
    {
        FinallyKeyword = finallyKeyword;
        Block = block;
    }
}

