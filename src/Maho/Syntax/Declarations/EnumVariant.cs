using System.Collections.Generic;

namespace Maho.Syntax;

internal abstract class EnumVariant : CompositeSyntaxNode
{
    public IReadOnlyList<AttributeListSyntax> Attributes { get; }
    public NamedSyntax Name { get; }
    public EnumVariantKind Kind { get; }
    public Token? EqualsToken { get; }
    public Expression? ExplicitValue { get; }

    /// <summary> Initializes the base state for an enum variant syntax node. </summary>
    protected EnumVariant(IReadOnlyList<AttributeListSyntax> attributes, NamedSyntax name, EnumVariantKind kind, Token? equalsToken, Expression? explicitValue)
    {
        Attributes = attributes;
        Name = name;
        Kind = kind;
        EqualsToken = equalsToken;
        ExplicitValue = explicitValue;
    }
}

