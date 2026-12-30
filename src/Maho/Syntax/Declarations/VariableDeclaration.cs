using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Parsed variable declaration shared by top-level variables, fields, and local variables. </summary>
internal sealed class VariableDeclaration : CompositeSyntaxNode
{
    /// <summary> Attributes attached to the variable declaration. </summary>
    public IReadOnlyList<AttributeListSyntax> Attributes { get; internal set; }
    /// <summary> Modifiers attached to the declaration. </summary>
    public IReadOnlyList<Token> Modifiers { get; }
    /// <summary> Optional <c>let</c> keyword for local and global variable declarations. </summary>
    public Token? LetKeyword { get; }
    /// <summary> Declared variable declarator. </summary>
    public VariableDeclarator Declarator { get; }
    /// <summary> Optional colon separating the declarator from the trailing type. </summary>
    public Token? ColonToken { get; }
    /// <summary> Optional explicit type of the variable (<c>null</c> when type-inferred). </summary>
    public TypeSyntax? Type { get; }

    /// <summary> Creates one variable declaration. </summary>
    public VariableDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers,
        TypeSyntax? type,
        VariableDeclarator declarator,
        Token? letKeyword = null,
        Token? colonToken = null)
    {
        Attributes = attributes;
        Modifiers = modifiers;
        LetKeyword = letKeyword;
        Declarator = declarator;
        ColonToken = colonToken;
        Type = type;
    }
}