using System.Collections.Generic;

namespace Maho.Syntax;

internal enum MacroRepeatKind : byte
{
    ZeroOrMore,
    OneOrMore,
    Optional
}

/// <summary> Base node for structured declarative macro pattern matchers. </summary>
internal abstract class MacroPatternNode : CompositeSyntaxNode
{
}

/// <summary> Binds a typed macro fragment capture such as <c>$x: expr</c> or legacy <c>$rest: expr...</c>. </summary>
internal sealed class MacroPatternBindNode : MacroPatternNode
{
    public MacroPatternParameter Parameter { get; }

    /// <summary> Initializes a <see cref="MacroPatternBindNode"/> for the specified parameter capture. </summary>
    public MacroPatternBindNode(MacroPatternParameter parameter)
    {
        Parameter = parameter;
    }
}

/// <summary> Matches a literal punctuation, keyword, or scalar literal token in a macro pattern. </summary>
internal sealed class MacroPatternTokenNode : MacroPatternNode
{
    public Token Token { get; }

    /// <summary> Initializes a <see cref="MacroPatternTokenNode"/> for a literal pattern token. </summary>
    public MacroPatternTokenNode(Token token)
    {
        Token = token;
    }
}

/// <summary> Matches a delimited group <c>(...)</c>, <c>[...]</c>, or <c>{...}</c> inside a macro pattern. </summary>
internal sealed class MacroPatternGroupNode : MacroPatternNode
{
    public Token OpenDelimiter { get; }
    public IReadOnlyList<MacroPatternNode> Inner { get; }
    public Token CloseDelimiter { get; }

    /// <summary> Initializes a <see cref="MacroPatternGroupNode"/> for a delimited sub-pattern. </summary>
    public MacroPatternGroupNode(Token openDelimiter, IReadOnlyList<MacroPatternNode> inner, Token closeDelimiter)
    {
        OpenDelimiter = openDelimiter;
        Inner = inner;
        CloseDelimiter = closeDelimiter;
    }
}

/// <summary> Matches a repetition pattern such as <c>$( $x: expr ),*</c>, <c>$( $x: ident )+</c>, or <c>$( , )?</c>. </summary>
internal sealed class MacroPatternRepeatNode : MacroPatternNode
{
    public Token DollarToken { get; }
    public Token OpenParen { get; }
    public IReadOnlyList<MacroPatternNode> Inner { get; }
    public Token CloseParen { get; }
    public Token? SeparatorToken { get; }
    public Token QuantifierToken { get; }
    public MacroRepeatKind Quantifier { get; }

    /// <summary>
    /// Initializes a <see cref="MacroPatternRepeatNode"/> representing a quantified repetition sub-pattern.
    /// </summary>
    /// <param name="dollarToken">The leading <c>$</c> token of the repetition.</param>
    /// <param name="openParen">The opening <c>(</c> token enclosing the repeated pattern.</param>
    /// <param name="inner">The pattern nodes matched on each repetition.</param>
    /// <param name="closeParen">The closing <c>)</c> token.</param>
    /// <param name="separatorToken">Optional separator token required between repetitions.</param>
    /// <param name="quantifierToken">The quantifier token (<c>*</c>, <c>+</c>, or <c>?</c>).</param>
    /// <param name="quantifier">The parsed repetition quantifier kind.</param>
    public MacroPatternRepeatNode(
        Token dollarToken,
        Token openParen,
        IReadOnlyList<MacroPatternNode> inner,
        Token closeParen,
        Token? separatorToken,
        Token quantifierToken,
        MacroRepeatKind quantifier)
    {
        DollarToken = dollarToken;
        OpenParen = openParen;
        Inner = inner;
        CloseParen = closeParen;
        SeparatorToken = separatorToken;
        QuantifierToken = quantifierToken;
        Quantifier = quantifier;
    }
}

