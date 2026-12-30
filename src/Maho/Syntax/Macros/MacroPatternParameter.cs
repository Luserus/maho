namespace Maho.Syntax;

/// <summary> Represents a single parameter within a macro pattern, such as '$item: expr' or '$rest: expr...'. </summary>
internal sealed class MacroPatternParameter : CompositeSyntaxNode
{
    /// <summary> The '$' symbol token if this is a named parameter. </summary>
    public Token? DollarToken { get; }

    /// <summary> The parameter name token (or literal token if constant literal match). </summary>
    public Token Name { get; }

    /// <summary> The colon separator token between parameter name and kind classifier. </summary>
    public Token? ColonToken { get; }

    /// <summary> The syntactic category of this parameter. </summary>
    public MacroParameterKind Kind { get; }

    /// <summary> Indicates whether this parameter matches a variadic pack ('...'). </summary>
    public bool IsVariadic { get; }

    /// <summary> The constant literal expression if this is a literal pattern (e.g. 0). </summary>
    public Expression? LiteralExpression { get; }

    /// <summary>
    /// Initializes a <see cref="MacroPatternParameter"/> representing a named capture or literal match in a macro pattern.
    /// </summary>
    /// <param name="dollarToken">The leading <c>$</c> token, or <c>null</c> for literal matches.</param>
    /// <param name="name">The parameter identifier token or literal token.</param>
    /// <param name="colonToken">The colon separating the name and fragment specifier, if present.</param>
    /// <param name="kind">The syntactic fragment kind matched by this parameter.</param>
    /// <param name="isVariadic">Whether the parameter accepts a variadic pack (<c>...</c>).</param>
    /// <param name="literalExpression">The parsed constant expression when matching a literal pattern.</param>
    public MacroPatternParameter(
        Token? dollarToken,
        Token name,
        Token? colonToken,
        MacroParameterKind kind,
        bool isVariadic,
        Expression? literalExpression = null)
    {
        DollarToken = dollarToken;
        Name = name;
        ColonToken = colonToken;
        Kind = kind;
        IsVariadic = isVariadic;
        LiteralExpression = literalExpression;
    }
}
