namespace Maho.Syntax;

internal sealed class MemberAttributeDeclaration : Member
{
    public AttributeSignature Attribute { get; }
    public Token Semicolon { get; }

    /// <summary> Initializes a new <see cref="MemberAttributeDeclaration"/> node from a member attribute signature and its terminating semicolon. </summary>
    public MemberAttributeDeclaration(AttributeSignature attribute, Token semicolon)
    {
        Attribute = attribute;
        Semicolon = semicolon;
    }
}