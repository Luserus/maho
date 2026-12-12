namespace Maho.Syntax;

/// <summary> Generic compile-time indexing expression (<c>expr&lt;Args...&gt;</c> or <c>expr::&lt;Args...&gt;</c>). </summary>
internal sealed class GenericIndexExpression : Expression
{
    /// <summary> Receiver expression being indexed. </summary>
    public Expression Expression { get; internal set; }
    /// <summary> Optional turbofish <c>::</c> token. </summary>
    public Token? ColonColonToken { get; }
    /// <summary> Opening <c>&lt;</c> token. </summary>
    public Token LessThanToken { get; }
    /// <summary> Compile-time generic key arguments. </summary>
    public SeparatedSyntaxList<TypeSyntax> Arguments { get; internal set; }
    /// <summary> Closing <c>&gt;</c> token. </summary>
    public Token GreaterThanToken { get; }

    /// <summary> Creates a generic index operator expression node. </summary>
    public GenericIndexExpression(
        Expression expression,
        Token? colonColonToken,
        Token lessThanToken,
        SeparatedSyntaxList<TypeSyntax> arguments,
        Token greaterThanToken)
    {
        Expression = expression;
        ColonColonToken = colonColonToken;
        LessThanToken = lessThanToken;
        Arguments = arguments;
        GreaterThanToken = greaterThanToken;
    }
}

