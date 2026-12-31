using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> One optional named variant element of a structural union type: <c>name: Type</c> or <c>Type</c>. </summary>
internal readonly record struct UnionTypeElement(Token? Name, Token? Colon, TypeSyntax Type);

/// <summary> Represents an anonymous structural union type syntax, e.g. <c>(A | B)</c> or <c>(a: A | b: B)</c>. </summary>
internal sealed class UnionType : TypeSyntax
{
    public Token OpenParen { get; }
    public SeparatedSyntaxList<TypeSyntax> Variants { get; }
    public IReadOnlyList<UnionTypeElement> NamedElements { get; }
    public Token CloseParen { get; }

    /// <summary> Creates one union type node. </summary>
    public UnionType(Token openParen, SeparatedSyntaxList<TypeSyntax> variants, Token closeParen, IReadOnlyList<UnionTypeElement>? namedElements = null)
    {
        OpenParen = openParen;
        Variants = variants;
        CloseParen = closeParen;
        NamedElements = namedElements ?? [];
    }
}
