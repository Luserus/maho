using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Braced union body holding <c>name: Type</c> variant declarations and optional trailing members. </summary>
internal sealed class TypeUnionBody : TypeBody
{
    /// <summary> Opening brace token. </summary>
    public Token OpenBrace { get; }

    /// <summary> Declared variants inside the union body. </summary>
    public IReadOnlyList<UnionVariantDeclaration> Variants { get; }

    /// <summary> Members declared after the variant section. </summary>
    public IReadOnlyList<Member> Members { get; }

    /// <summary> Closing brace token. </summary>
    public Token CloseBrace { get; }

    /// <summary> Creates one union type block body node. </summary>
    public TypeUnionBody(Token openBrace, IReadOnlyList<UnionVariantDeclaration> variants, IReadOnlyList<Member> members, Token closeBrace)
    {
        OpenBrace = openBrace;
        Variants = variants;
        Members = members;
        CloseBrace = closeBrace;
    }
}

