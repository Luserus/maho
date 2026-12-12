using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>Declares a type alias with an optional generic parameter list and constraints.</summary>
internal sealed class AliasDeclaration : SyntaxNode
{
    public Token Keyword { get; }
    public NamedSyntax Name { get; }
    public IReadOnlyList<TypeConstraintClause> Constraints { get; }
    public Token EqualsToken { get; }
    public TypeSyntax Target { get; }
    public Token Semicolon { get; }

    /// <summary>Initializes a type alias declaration syntax node.</summary>
    /// <param name="keyword">The <c>alias</c> keyword token.</param>
    /// <param name="name">The declared alias name and optional generic parameter list.</param>
    /// <param name="constraints">Any <c>where</c> type constraint clauses on the alias.</param>
    /// <param name="equals">The <c>=</c> token separating the alias signature from its target type.</param>
    /// <param name="target">The aliased target type expression.</param>
    /// <param name="semicolon">The trailing <c>;</c> terminator token.</param>
    public AliasDeclaration(Token keyword, NamedSyntax name, IReadOnlyList<TypeConstraintClause> constraints, Token equals, TypeSyntax target, Token semicolon)
    {
        Keyword = keyword;
        Name = name;
        Constraints = constraints;
        EqualsToken = equals;
        Target = target;
        Semicolon = semicolon;
    }
}