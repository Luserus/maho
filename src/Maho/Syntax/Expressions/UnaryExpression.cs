namespace Maho.Syntax;

/// <summary> Represents a unary expression node. </summary>
internal sealed class UnaryExpression : Expression
{
    /// <summary> Represents a unary expression node. </summary>
    public Token OperatorToken { get; }
    /// <summary> Optional <c>mut</c> keyword when parsing <c>&amp;mut</c>. </summary>
    public Token? MutToken { get; }
    /// <summary> The expression on which the unary operator acts on. </summary>
    public Expression Operand { get; internal set; }
    public UnaryPosition Position { get; }
    public bool IsMutableAddressOf => OperatorToken.Kind is TokenKind.Ampersand && MutToken is not null;
    public bool IsManagedReference => OperatorToken.Kind is TokenKind.Identifier && OperatorToken.MatchingKind is MatchingKeywordKind.Ref;
    public bool IsMutableManagedReference => IsManagedReference && MutToken is not null;

    /// <summary> Initializes the UnaryExpressionSyntax class. </summary>
    /// <param name="operatorToken"> The unary operator. </param>
    /// <param name="operand"> The expression on which the unary operator acts on. </param>
    public UnaryExpression(Token operatorToken, Expression operand, UnaryPosition position, Token? mutToken = null)
    {
        OperatorToken = operatorToken;
        MutToken = mutToken;
        Operand = operand;
        Position = position;
    }
}