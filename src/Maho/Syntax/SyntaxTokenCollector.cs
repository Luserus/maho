using System;
using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>
/// Collects all leaf <see cref="Token"/>s under a <see cref="SyntaxNode"/> in source order
/// without re-lexing raw source text, preserving spans, sources, and expansion provenance.
/// </summary>
internal static class SyntaxTokenCollector
{
    public static List<Token> CollectTokens(SyntaxNode root, Func<SyntaxNode, bool>? shouldSkip = null)
    {
        var tokens = new List<Token>();
        var visited = new HashSet<Token>(ReferenceEqualityComparer.Instance);
        Visit(root, tokens, visited, shouldSkip);
        return tokens;
    }

    private static void Visit(
        SyntaxNode? node,
        List<Token> tokens,
        HashSet<Token> visited,
        Func<SyntaxNode, bool>? shouldSkip)
    {
        if (node is null || (shouldSkip is not null && shouldSkip(node)))
            return;

        if (node is Token token)
        {
            if (token.Kind is not TokenKind.EndToken && visited.Add(token))
                tokens.Add(token);
            return;
        }

        if (node is UnaryExpression unary && unary.Position == UnaryPosition.Postfix)
        {
            Visit(unary.Operand, tokens, visited, shouldSkip);
            Visit(unary.OperatorToken, tokens, visited, shouldSkip);
            return;
        }

        foreach ((_, SyntaxNode child) in SyntaxSpan.GetChildren(node))
            Visit(child, tokens, visited, shouldSkip);
    }
}

