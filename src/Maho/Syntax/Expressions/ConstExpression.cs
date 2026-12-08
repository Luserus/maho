namespace Maho.Syntax;

/// <summary>
/// Represents a compile-time <c>const { ... }</c> block expression.
/// </summary>
internal sealed class ConstExpression : Expression
{
    /// <summary> The <c>const</c> keyword introducing the compile-time block. </summary>
    public Token ConstKeyword { get; }

    /// <summary> The block body evaluated at compile time. </summary>
    public BlockExpression Body { get; }

    public ConstExpression(Token constKeyword, BlockExpression body)
    {
        ConstKeyword = constKeyword;
        Body = body;
    }
}

