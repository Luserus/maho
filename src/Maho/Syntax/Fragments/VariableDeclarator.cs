using System.Collections.Generic;

namespace Maho.Syntax;

internal sealed class VariableDeclarator : CompositeSyntaxNode
{
    public NamedSyntax Identifier { get; }
    public IReadOnlyList<Token>? Ellipsis { get; }
    public AssignmentClause? Initializer { get; }
    public bool IsVariadic => Ellipsis is { Count: 3 };

    /// <summary> Initializes a new variable declarator node. </summary>
    public VariableDeclarator(NamedSyntax identifier, AssignmentClause? initializer, IReadOnlyList<Token>? ellipsis = null)
    {
        Identifier = identifier;
        Initializer = initializer;
        Ellipsis = ellipsis;
    }
}