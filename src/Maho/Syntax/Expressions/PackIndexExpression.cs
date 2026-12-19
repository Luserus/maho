using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Variadic member pack indexing expression (<c>expr.items...[N]</c>). </summary>
internal sealed class PackIndexExpression : Expression
{
    /// <summary> Pack target expression (typically a <see cref="MemberAccessExpression"/>). </summary>
    public Expression Expression { get; internal set; }
    /// <summary> The three ellipsis tokens forming <c>...</c>. </summary>
    public IReadOnlyList<Token> Ellipsis { get; }
    /// <summary> Opening bracket token. </summary>
    public Token OpenBracketToken { get; }
    /// <summary> Compile-time index expression. </summary>
    public Expression IndexExpression { get; internal set; }
    /// <summary> Closing bracket token. </summary>
    public Token CloseBracketToken { get; }

    /// <summary> Creates a variadic member pack index expression node. </summary>
    public PackIndexExpression(
        Expression expression,
        IReadOnlyList<Token> ellipsis,
        Token openBracketToken,
        Expression indexExpression,
        Token closeBracketToken)
    {
        Expression = expression;
        Ellipsis = ellipsis;
        OpenBracketToken = openBracketToken;
        IndexExpression = indexExpression;
        CloseBracketToken = closeBracketToken;
    }
}

