namespace Maho.Syntax;

/// <summary> Base type for postfix type modifiers such as arrays, pointers, references, and optionals. </summary>
internal abstract class PostfixTypeModifier : CompositeSyntaxNode
{
    /// <summary> Modifier kind value. </summary>
    public PostfixTypeModifierKind Kind { get; }

    /// <summary> Initializes a new postfix type modifier with the given kind. </summary>
    public PostfixTypeModifier(PostfixTypeModifierKind kind) => Kind = kind;
}