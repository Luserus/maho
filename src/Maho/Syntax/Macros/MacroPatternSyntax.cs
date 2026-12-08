using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Represents a pattern matching arm's delimited pattern: <c>($a: expr, $b: type)</c> or <c>[...]</c>. </summary>
internal sealed class MacroPatternSyntax : SyntaxNode
{
    /// <summary> The opening delimiter token ('(', '[', or '{'). </summary>
    public Token? LeftParen { get; }

    /// <summary> Flattened parameter captures in this pattern. </summary>
    public IReadOnlyList<MacroPatternParameter> Parameters { get; }

    /// <summary> Full hierarchical token-tree pattern items (captures, tokens, groups, repetitions). </summary>
    public IReadOnlyList<MacroPatternNode> Nodes { get; }

    /// <summary> The closing delimiter token (')', ']', or '}'). </summary>
    public Token? RightParen { get; }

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
