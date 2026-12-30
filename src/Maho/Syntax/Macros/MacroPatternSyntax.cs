using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Represents a pattern matching arm's delimited pattern: <c>($a: expr, $b: type)</c> or <c>[...]</c>. </summary>
internal sealed class MacroPatternSyntax : CompositeSyntaxNode
{
    /// <summary> The opening delimiter token ('(', '[', or '{'). </summary>
    public Token? LeftParen { get; }

    /// <summary> Flattened parameter captures in this pattern. </summary>
    public IReadOnlyList<MacroPatternParameter> Parameters { get; }

    /// <summary> Full hierarchical token-tree pattern items (captures, tokens, groups, repetitions). </summary>
    public IReadOnlyList<MacroPatternNode> Nodes { get; }

    /// <summary> The closing delimiter token (')', ']', or '}'). </summary>
    public Token? RightParen { get; }

    /// <summary>
    /// Initializes a <see cref="MacroPatternSyntax"/> node with its delimiters, flattened parameters, and optional tree nodes.
    /// </summary>
    /// <param name="leftParen">The opening delimiter token, if present.</param>
    /// <param name="parameters">The flattened parameter captures in pattern order.</param>
    /// <param name="rightParen">The closing delimiter token, if present.</param>
    /// <param name="nodes">The hierarchical pattern nodes; defaults to an empty list when <c>null</c>.</param>
    public MacroPatternSyntax(
        Token? leftParen,
        IReadOnlyList<MacroPatternParameter> parameters,
        Token? rightParen,
        IReadOnlyList<MacroPatternNode>? nodes = null)
    {
        LeftParen = leftParen;
        Parameters = parameters;
        Nodes = nodes ?? [];
        RightParen = rightParen;
    }
}
