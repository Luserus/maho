namespace Maho.Syntax;

/// <summary>
/// A parameter in a lambda expression, with an identifier and an optional type annotation.
/// Examples: <c>x</c>, or <c>x: T</c>.
/// </summary>
internal sealed class LambdaParameterSyntax : CompositeSyntaxNode
{
    public NamedSyntax Identifier { get; }
    public Token? ColonToken { get; }
    public TypeSyntax? Type { get; }

    /// <summary> Creates one lambda parameter syntax node. </summary>
    public LambdaParameterSyntax(NamedSyntax identifier, TypeSyntax? type = null, Token? colonToken = null)
    {
        Identifier = identifier;
        ColonToken = colonToken;
        Type = type;
    }
}
