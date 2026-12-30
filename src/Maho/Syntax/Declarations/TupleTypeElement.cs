namespace Maho.Syntax;

/// <summary> Represents one element in a tuple type, consisting of a type and an optional element name. </summary>
internal sealed class TupleTypeElement : CompositeSyntaxNode
{
    /// <summary> Optional identifier name for this tuple element. </summary>
    public Token? Name { get; }

    /// <summary> Optional colon separating element name and type. </summary>
    public Token? ColonToken { get; }

    /// <summary> The type of this tuple element. </summary>
    public TypeSyntax Type { get; }

    /// <summary> Creates one tuple type element node. </summary>
    public TupleTypeElement(TypeSyntax type, Token? name = null, Token? colonToken = null)
    {
        Name = name;
        ColonToken = colonToken;
        Type = type;
    }
}
