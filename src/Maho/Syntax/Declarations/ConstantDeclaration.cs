using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>
/// Parsed constant declaration (<c>const Identifier [: Type]? = Expression;</c>).
/// </summary>
internal sealed class ConstantDeclaration : CompositeSyntaxNode
{
    public IReadOnlyList<AttributeListSyntax> Attributes { get; internal set; }
    public IReadOnlyList<Token> Modifiers { get; }
    public Token ConstKeyword { get; }
    public NamedSyntax Identifier { get; }
    public Token? ColonToken { get; }
    public TypeSyntax? Type { get; }
    public Token? EqualsToken { get; }
    public Expression? Value { get; internal set; }

    /// <summary> Initializes a new <see cref="ConstantDeclaration"/> syntax node from its parsed tokens, identifier, optional type, and optional value expression. </summary>
    public ConstantDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers,
        Token constKeyword,
        TypeSyntax? type,
        NamedSyntax identifier,
        Token? equalsToken,
        Expression? value,
        Token? colonToken = null)
    {
        Attributes = attributes;
        Modifiers = modifiers;
        ConstKeyword = constKeyword;
        Identifier = identifier;
        ColonToken = colonToken;
        Type = type;
        EqualsToken = equalsToken;
        Value = value;
    }
}
