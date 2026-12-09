namespace Maho.Syntax;

internal sealed class LocalAttributeDeclaration : LocalDeclaration
{
    public AttributeSignature Attribute { get; }
    public Token Semicolon { get; }

    /// <summary> Initializes a new <see cref="LocalAttributeDeclaration"/> node from a local attribute signature and its terminating semicolon. </summary>
    public LocalAttributeDeclaration(AttributeSignature attribute, Token semicolon)
    {
        Attribute = attribute;
        Semicolon = semicolon;
    }
}