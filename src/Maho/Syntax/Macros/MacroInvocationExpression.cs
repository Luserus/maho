using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary>
/// Represents a macro invocation expression, e.g. <c>$fact(5)</c>, <c>$vec[1, 2]</c>,
/// <c>$block{ a; b }</c>, <c>$Std::log("hi")</c>, or parameterless <c>$here</c>.
/// </summary>
internal sealed class MacroInvocationExpression : Expression
{
    /// <summary> The '$' symbol token prefixing the macro name. </summary>
    public Token DollarToken { get; }

    /// <summary> The macro name (simple or namespace/module-qualified). </summary>
    public NamedSyntax Name { get; }

    /// <summary> The opening delimiter ('(', '[', or '{'), or null if parameterless invocation. </summary>
    public Token? OpenDelimiter { get; }

    /// <summary> Legacy alias for the opening delimiter token. </summary>
    public Token? LeftParen => OpenDelimiter;

    /// <summary> Comma-split arguments inside the invocation delimiter. </summary>
    public IReadOnlyList<MacroArgumentSyntax> Arguments { get; }

    /// <summary> All raw tokens inside the invocation delimiter (excluding the outer delimiters themselves). </summary>
    public IReadOnlyList<Token> BodyTokens { get; }

    /// <summary> The closing delimiter (')', ']', or '}'), or null if parameterless invocation. </summary>
    public Token? CloseDelimiter { get; }

    /// <summary> Legacy alias for the closing delimiter token. </summary>
    public Token? RightParen => CloseDelimiter;

    public MacroInvocationExpression(
        Token dollarToken,
        NamedSyntax name,
        Token? openDelimiter,
        IReadOnlyList<MacroArgumentSyntax> arguments,
        Token? closeDelimiter,
        IReadOnlyList<Token>? bodyTokens = null)
    {
        DollarToken = dollarToken;
        Name = name;
        OpenDelimiter = openDelimiter;
        Arguments = arguments;
        CloseDelimiter = closeDelimiter;
        if (bodyTokens is not null)
        {
            BodyTokens = bodyTokens;
        }
        else if (arguments.Count == 0)
        {
            BodyTokens = [];
        }
        else
        {
            var flat = new List<Token>();
            for (int i = 0; i < arguments.Count; i++)
            {
                if (i > 0)
                    flat.Add(new Token(dollarToken.Source, default, TokenKind.Comma, [], []));
                flat.AddRange(arguments[i].Tokens);
            }
            BodyTokens = flat;
        }
    }

    public MacroInvocationExpression(
        Token dollarToken,
        Token name,
        Token? openDelimiter,
        IReadOnlyList<MacroArgumentSyntax> arguments,
        Token? closeDelimiter,
        IReadOnlyList<Token>? bodyTokens = null)
        : this(dollarToken, new SimpleName(name), openDelimiter, arguments, closeDelimiter, bodyTokens)
    {
    }
}
