using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>Declares a type alias or associated type with optional attributes, modifiers, generic parameters, and constraints.</summary>
internal sealed class AliasDeclaration : CompositeSyntaxNode
{
    public IReadOnlyList<AttributeListSyntax> Attributes { get; }
    public IReadOnlyList<Token> Modifiers { get; }
    public Token Keyword { get; }
    public NamedSyntax Name { get; }
    public TypeBaseClause? Bounds { get; }
    public IReadOnlyList<TypeConstraintClause> Constraints { get; }
    public Token? EqualsToken { get; }
    public TypeSyntax? Target { get; }
    public Token Semicolon { get; }
    public bool IsGlobal
    {
        get
        {
            foreach (var mod in Modifiers)
            {
                if (mod.MatchingKind is MatchingKeywordKind.Global)
                    return true;
            }
            return false;
        }
    }

    /// <summary>Initializes a type alias or associated type declaration syntax node.</summary>
    public AliasDeclaration(
        Token keyword,
        NamedSyntax name,
        IReadOnlyList<TypeConstraintClause> constraints,
        Token? equals,
        TypeSyntax? target,
        Token semicolon,
        IReadOnlyList<AttributeListSyntax>? attributes = null,
        IReadOnlyList<Token>? modifiers = null,
        TypeBaseClause? bounds = null)
    {
        Attributes = attributes ?? [];
        Modifiers = modifiers ?? [];
        Keyword = keyword;
        Name = name;
        Bounds = bounds;
        Constraints = constraints;
        EqualsToken = equals;
        Target = target;
        Semicolon = semicolon;
    }
}