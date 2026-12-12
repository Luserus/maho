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
    public TokenStream BodyTokens { get; }

    /// <summary> The closing delimiter (')', ']', or '}'), or null if parameterless invocation. </summary>
    public Token? CloseDelimiter { get; }

    /// <summary> Legacy alias for the closing delimiter token. </summary>
    public Token? RightParen => CloseDelimiter;

    /// <summary>
    /// Initializes a <see cref="MacroInvocationExpression"/>, flattening argument tokens into <see cref="BodyTokens"/> when raw tokens are omitted.
    /// </summary>
    /// <param name="dollarToken">The leading <c>$</c> token.</param>
    /// <param name="name">The macro name (simple or qualified).</param>
    /// <param name="openDelimiter">The opening delimiter token, or <c>null</c> for parameterless invocations.</param>
    /// <param name="arguments">The comma-split argument slices inside the delimiters.</param>
    /// <param name="closeDelimiter">The closing delimiter token, or <c>null</c> for parameterless invocations.</param>
    /// <param name="bodyTokens">Optional raw inner tokens; synthesized from <paramref name="arguments"/> with comma separators when <c>null</c>.</param>
    public MacroInvocationExpression(
        Token dollarToken,
        NamedSyntax name,
        Token? openDelimiter,
        IReadOnlyList<MacroArgumentSyntax> arguments,
        Token? closeDelimiter,
        TokenStream? bodyTokens = null)
    {
        DollarToken = dollarToken;
        Name = name;
        OpenDelimiter = openDelimiter;
        Arguments = arguments;
        CloseDelimiter = closeDelimiter;
        if (bodyTokens is { } rawBody)
        {
            BodyTokens = rawBody;
        }
        else if (arguments.Count == 0)
        {
            BodyTokens = TokenStream.Empty;
        }
        else
        {
            var flat = new TokenStreamBuilder();
            for (int i = 0; i < arguments.Count; i++)
            {
                if (i > 0)
                    flat.Add(new Token(dollarToken.Source, default, TokenKind.Comma, [], []));
                flat.AddRange(arguments[i].Tokens);
            }
            BodyTokens = flat.ToTokenStream(transferOwnership: true);
        }
    }

    /// <summary>
    /// Initializes a <see cref="MacroInvocationExpression"/> from an unqualified macro name token.
    /// </summary>
    /// <param name="dollarToken">The leading <c>$</c> token.</param>
    /// <param name="name">The unqualified macro identifier token.</param>
    /// <param name="openDelimiter">The opening delimiter token, or <c>null</c> for parameterless invocations.</param>
    /// <param name="arguments">The comma-split argument slices inside the delimiters.</param>
    /// <param name="closeDelimiter">The closing delimiter token, or <c>null</c> for parameterless invocations.</param>
    /// <param name="bodyTokens">Optional raw inner tokens; synthesized from <paramref name="arguments"/> when <c>null</c>.</param>
    public MacroInvocationExpression(
        Token dollarToken,
        Token name,
        Token? openDelimiter,
        IReadOnlyList<MacroArgumentSyntax> arguments,
        Token? closeDelimiter,
        TokenStream? bodyTokens = null)
        : this(dollarToken, new SimpleName(name), openDelimiter, arguments, closeDelimiter, bodyTokens)
    {
    }
}
