namespace Maho.Syntax;

/// <summary> Variadic pack indexing type syntax (<c>TElements...[N]</c>). </summary>
internal sealed class PackIndexTypeSyntax : TypeSyntax
{
    /// <summary> The variadic pack type being indexed. </summary>
    public TypeSyntax PackType { get; }
    /// <summary> Opening bracket token. </summary>
    public Token OpenBracketToken { get; }
    /// <summary> Compile-time index expression. </summary>
    public Expression IndexExpression { get; }
    /// <summary> Closing bracket token. </summary>
    public Token CloseBracketToken { get; }

    /// <summary> Creates a variadic pack index type node. </summary>
    public PackIndexTypeSyntax(TypeSyntax packType, Token openBracketToken, Expression indexExpression, Token closeBracketToken)
    {
        PackType = packType;
        OpenBracketToken = openBracketToken;
        IndexExpression = indexExpression;
        CloseBracketToken = closeBracketToken;
    }
}

