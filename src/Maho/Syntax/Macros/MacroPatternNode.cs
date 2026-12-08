using System.Collections.Generic;

namespace Maho.Syntax;

internal enum MacroRepeatKind : byte
{
    ZeroOrMore,
    OneOrMore,
    Optional
}

/// <summary> Base node for structured declarative macro pattern matchers. </summary>
internal abstract class MacroPatternNode : SyntaxNode
{
}

/// <summary> Binds a typed macro fragment capture such as <c>$x: expr</c> or legacy <c>$rest: expr...</c>. </summary>
internal sealed class MacroPatternBindNode : MacroPatternNode
{
    public MacroPatternParameter Parameter { get; }

    public MacroPatternBindNode(MacroPatternParameter parameter)
    {
        Parameter = parameter;
    }
}

/// <summary> Matches a literal punctuation, keyword, or scalar literal token in a macro pattern. </summary>
internal sealed class MacroPatternTokenNode : MacroPatternNode
{
    public Token Token { get; }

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

