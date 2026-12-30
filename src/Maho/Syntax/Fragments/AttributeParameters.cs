namespace Maho.Syntax;

internal sealed class AttributeParameters : CompositeSyntaxNode
{
    public Token OpenParen { get; }
    public SeparatedSyntaxList<Parameter> Parameters { get; }
    public Token CloseParen { get; }

    /// <summary> Initializes a new attribute parameter list node. </summary>
    public AttributeParameters(Token openParen, SeparatedSyntaxList<Parameter> parameters, Token closeParen)
    {
        OpenParen = openParen;
        Parameters = parameters;
        CloseParen = closeParen;
    }
}