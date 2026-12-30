using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Declares a single named variant inside a <c>union</c> type body, e.g. <c>[attrs] a: Int32,</c>. </summary>
internal sealed class UnionVariantDeclaration : CompositeSyntaxNode
{
    /// <summary> Attributes attached to the union variant. </summary>
    public IReadOnlyList<AttributeListSyntax> Attributes { get; internal set; }

    /// <summary> Modifiers attached to the union variant. </summary>
    public IReadOnlyList<Token> Modifiers { get; }

    /// <summary> Declared variant name. </summary>
    public Token Name { get; }

    /// <summary> Colon separating variant name from payload type. </summary>
    public Token ColonToken { get; }

    /// <summary> Declared payload type of the union variant. </summary>
    public TypeSyntax Type { get; }

    /// <summary> Trailing comma separator or semicolon terminator token. </summary>
    public Token TerminatorToken { get; }

    /// <summary> Creates one union variant declaration node. </summary>
    public UnionVariantDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers,
        Token name,
        Token colonToken,
        TypeSyntax type,
        Token terminatorToken)
    {
        Attributes = attributes;
        Modifiers = modifiers;
        Name = name;
        ColonToken = colonToken;
        Type = type;
        TerminatorToken = terminatorToken;
    }
}

