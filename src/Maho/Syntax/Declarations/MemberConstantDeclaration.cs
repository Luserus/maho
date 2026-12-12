namespace Maho.Syntax;

/// <summary>
/// Member declaration introducing a constant within a type.
/// </summary>
internal sealed class MemberConstantDeclaration : Member
{
    public ConstantDeclaration Declaration { get; }
    public Token Semicolon { get; }

    /// <summary> Initializes a new <see cref="MemberConstantDeclaration"/> wrapper from a constant declaration and its terminating semicolon. </summary>
    public MemberConstantDeclaration(ConstantDeclaration declaration, Token semicolon)
    {
        Declaration = declaration;
        Semicolon = semicolon;
    }
}
