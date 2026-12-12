namespace Maho.Syntax;

/// <summary>
/// Local constant declaration statement inside a function or method.
/// </summary>
internal sealed class LocalConstantDeclaration : LocalDeclaration
{
    public ConstantDeclaration Declaration { get; }
    public Token Semicolon { get; }

    /// <summary> Initializes a new <see cref="LocalConstantDeclaration"/> wrapper from a constant declaration and its terminating semicolon. </summary>
    public LocalConstantDeclaration(ConstantDeclaration declaration, Token semicolon)
    {
        Declaration = declaration;
        Semicolon = semicolon;
    }
}
