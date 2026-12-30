using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> One accessor declared inside a property body. </summary>
internal sealed class PropertyAccessorDeclaration : CompositeSyntaxNode
{
    /// <summary> Attributes attached directly to the accessor. </summary>
    public IReadOnlyList<AttributeListSyntax> Attributes { get; }
    /// <summary> Modifiers attached directly to the accessor. </summary>
    public IReadOnlyList<Token> Modifiers { get; }
    /// <summary> Accessor keyword token. </summary>
    public Token Keyword { get; }
    /// <summary> Normalized accessor kind. </summary>
    public PropertyAccessorKind Kind { get; }
    /// <summary> Optional opening parenthesis for an explicit receiver override. </summary>
    public Token? OpenParen { get; }
    /// <summary> Optional explicit <c>this</c> receiver parameter overriding the accessor's default receiver mode. </summary>
    public Parameter? Receiver { get; }
    /// <summary> Optional closing parenthesis for an explicit receiver override. </summary>
    public Token? CloseParen { get; }
    /// <summary> Accessor body, using the same body forms as functions. </summary>
    public FunctionBody Body { get; }

    /// <summary> Creates one property accessor declaration. </summary>
    public PropertyAccessorDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers,
        Token keyword,
        PropertyAccessorKind kind,
        FunctionBody body,
        Token? openParen = null,
        Parameter? receiver = null,
        Token? closeParen = null)
    {
        Attributes = attributes;
        Modifiers = modifiers;
        Keyword = keyword;
        Kind = kind;
        OpenParen = openParen;
        Receiver = receiver;
        CloseParen = closeParen;
        Body = body;
    }
}