namespace Maho.Syntax;

/// <summary> Represents a prefix from-end index expression (<c>^expr</c>). </summary>
internal sealed class FromEndExpression : Expression
{
    /// <summary> The prefix <c>^</c> operator token. </summary>
    public Token CaretToken { get; }
    /// <summary> The index offset expression counted from the end. </summary>
    public Expression Operand { get; internal set; }

    /// <summary> Initializes a <see cref="FromEndExpression"/> node. </summary>
    public FromEndExpression(Token caretToken, Expression operand)
    {
        CaretToken = caretToken;
        Operand = operand;
    }
}

