namespace Maho.Syntax;

/// <summary>An <c>await expr</c> expression suspending an <c>async</c> function on a <c>Future</c>.</summary>
internal sealed class AwaitExpression : Expression
{
    public Token AwaitKeyword { get; }
    public Expression Operand { get; }

    public AwaitExpression(Token awaitKeyword, Expression operand)
    {
        AwaitKeyword = awaitKeyword;
        Operand = operand;
    }
}

