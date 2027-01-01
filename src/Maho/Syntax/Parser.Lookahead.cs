using System.Collections.Generic;
using Maho.Text;

namespace Maho.Syntax;

/// <summary> Lookahead helpers used by the parser to disambiguate grammar shapes without committing input. </summary>
internal sealed partial class Parser
{
    /// <summary> Independent cursor used while speculative parsing walks ahead of the real parser position. </summary>
    private int lookaheadCurrent;
    /// <summary> Token currently under the speculative lookahead cursor. </summary>
    private Token LookaheadCurrentToken => TokenAt(lookaheadCurrent);

    /// <summary> Explains why a speculative parse succeeded or failed while disambiguating grammar. </summary>
    private enum LookaheadResultContext : byte
    {
        Success,
        MissingDelimeter,
        MissingSeparator,
        FailedParseTypeSyntax,
        FailedParseNamedSyntax,
        IsBinaryOperator
    }

    /// <summary> Checks whether the upcoming '(' tokens form allocation arguments followed by a target type and constructor arguments. </summary>
    private bool LooksLikeAllocationArguments()
    {
        if (CurrentToken.Kind is not TokenKind.LeftParen)
            return false;

        lookaheadCurrent = current;
        var saved = lookaheadCurrent;

        LookaheadConsume(); // consume '('
        int depth = 1;

        while (depth > 0 && LookaheadCurrentToken.Kind is not TokenKind.EndToken)
        {
            if (LookaheadCurrentToken.Kind is TokenKind.LeftParen)
                depth++;
            else if (LookaheadCurrentToken.Kind is TokenKind.RightParen)
                depth--;

            LookaheadConsume();
        }

        if (depth != 0)
        {
            lookaheadCurrent = saved;
            return false;
        }

        var (type, success, _) = LookaheadParseTypeSyntax();
        if (!success || type is null)
        {
            lookaheadCurrent = saved;
            return false;
        }

        bool result = LookaheadCurrentToken.Kind is TokenKind.LeftParen or TokenKind.LeftBrace;
        lookaheadCurrent = saved;
        return result;
    }

    /// <summary> Checks whether the upcoming tokens form a plausible generic type-argument clause. </summary>
    private (bool Success, LookaheadResultContext Context) LooksLikeGenericArguments(bool fromLookahead = false)
    {
        if (!fromLookahead)
            lookaheadCurrent = current;

        var saved = lookaheadCurrent;

        LookaheadConsume(); // less than '<'

        while (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
        {
            if (IsLiteralTokenKind(LookaheadCurrentToken.Kind) ||
                LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False ||
                LookaheadCurrentToken.Kind is TokenKind.Lifetime)
                LookaheadConsume();
            else if (LookaheadCurrentToken.Kind is TokenKind.Minus &&
                     LookaheadPeek().Kind is TokenKind.Integer or TokenKind.Float or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat)
            {
                LookaheadConsume();
                LookaheadConsume();
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.Identifier &&
                     LookaheadCurrentToken.MatchingKind is not MatchingKeywordKind.Self &&
                     LookaheadPeek().Kind is TokenKind.Equals)
            {
                LookaheadConsume();
                LookaheadConsume();
                var (_, boundOk, _) = LookaheadParseTypeSyntax();
                if (!boundOk)
                {
                    lookaheadCurrent = saved;
                    return (false, LookaheadResultContext.FailedParseTypeSyntax);
                }
            }
            else
            {
                var (_, success, _) = LookaheadParseTypeSyntax();

                if (!success)
                {
                    lookaheadCurrent = saved;
                    return (false, LookaheadResultContext.FailedParseTypeSyntax);
                }

                if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.As)
                {
                    LookaheadConsume();
                    var (_, ifaceSuccess, _) = LookaheadParseTypeSyntax();
                    if (!ifaceSuccess)
                    {
                        lookaheadCurrent = saved;
                        return (false, LookaheadResultContext.FailedParseTypeSyntax);
                    }
                }
            }

            if (LookaheadCurrentToken.Kind is TokenKind.GreaterThanSign)
                break;

            if (LookaheadCurrentToken.Kind is not TokenKind.Comma)
            {
                lookaheadCurrent = saved;
                return (false, LookaheadResultContext.MissingSeparator);
            }

            LookaheadConsume(); // comma ','
        }

        if (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign)
        {
            lookaheadCurrent = saved;
            return (false, LookaheadResultContext.MissingDelimeter);
        }

        lookaheadCurrent = saved;
        return (true, LookaheadResultContext.Success);
    }

    /// <summary> Checks whether the upcoming tokens form a generic argument clause in expression context, distinguishing binary comparisons from calls/generics. </summary>
    private (bool ShouldParseAsGenerics, bool Success) LooksLikeExpressionGenerics()
    {
        lookaheadCurrent = current;
        var saved = lookaheadCurrent;

        LookaheadConsume(); // less than '<'
        int argumentCount = 0;

        while (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
        {
            argumentCount++;
            if (IsLiteralTokenKind(LookaheadCurrentToken.Kind) ||
                LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False ||
                LookaheadCurrentToken.Kind is TokenKind.Lifetime)
                LookaheadConsume();
            else if (LookaheadCurrentToken.Kind is TokenKind.Minus &&
                     LookaheadPeek().Kind is TokenKind.Integer or TokenKind.Float or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat)
            {
                LookaheadConsume();
                LookaheadConsume();
            }
            else
            {
                var (_, success, _) = LookaheadParseTypeSyntax();
                if (!success)
                {
                    lookaheadCurrent = saved;
                    return (false, false);
                }

                if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.As)
                {
                    LookaheadConsume();
                    var (_, ifaceSuccess, _) = LookaheadParseTypeSyntax();
                    if (!ifaceSuccess)
                    {
                        lookaheadCurrent = saved;
                        return (false, false);
                    }
                }
            }

            if (LookaheadCurrentToken.Kind is TokenKind.GreaterThanSign)
                break;

            if (LookaheadCurrentToken.Kind is not TokenKind.Comma)
            {
                lookaheadCurrent = saved;
                return (false, false);
            }

            LookaheadConsume(); // comma ','
        }

        if (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign)
        {
            lookaheadCurrent = saved;
            return (false, false);
        }

        LookaheadConsume(); // '>'

        if (argumentCount == 0)
        {
            lookaheadCurrent = saved;
            return (false, true);
        }

        // If it has multiple arguments: A<B, C> is unambiguous generics
        if (argumentCount >= 2)
        {
            lookaheadCurrent = saved;
            return (true, true);
        }

        // If single argument A<B>: parse as generics if followed by '(' with named argument (p: x)
        if (LookaheadCurrentToken.Kind is TokenKind.LeftParen &&
            LookaheadPeek(1).Kind is TokenKind.Identifier &&
            LookaheadPeek(2).Kind is TokenKind.Colon)
        {
            lookaheadCurrent = saved;
            return (true, true);
        }

        // If what follows '>' cannot start a valid RHS expression for binary '>' comparison,
        // turbofish '::' is unnecessary (e.g. A<B>.Foo, A<B>->Bar, A<B>;, A<B> / C, A<B> as T).
        if (!LookaheadCanStartComparisonRhs())
        {
            lookaheadCurrent = saved;
            return (true, true);
        }

        lookaheadCurrent = saved;
        return (false, true);
    }

    /// <summary>
    /// Checks whether the token(s) immediately following a candidate closing <c>&gt;</c> can begin
    /// a valid right-hand-side expression for a <c>&gt;</c> binary comparison.
    /// Excludes <c>(</c>, <c>{</c>, and <c>[</c> from omitting turbofish because they can start tuple,
    /// block, or collection expressions on the right-hand side of <c>&gt;</c>.
    /// </summary>
    private bool LookaheadCanStartComparisonRhs()
    {
        int saved = lookaheadCurrent;
        try
        {
            for (int depth = 0; depth < 8; depth++)
            {
                if (LookaheadCurrentToken.Kind is TokenKind.Dollar or TokenKind.LeftParen or TokenKind.LeftBrace or TokenKind.LeftBracket)
                    return true;

                if (IsLiteralTokenKind(LookaheadCurrentToken.Kind))
                    return true;

                if (LookaheadCurrentToken.Kind is TokenKind.Identifier)
                {
                    if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.As or MatchingKeywordKind.Catch or MatchingKeywordKind.Finally or MatchingKeywordKind.Else)
                        return false;

                    if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.With &&
                        LookaheadPeek().Kind is TokenKind.LeftBrace)
                        return false;

                    return true;
                }

                var (opKind, opLength) = LookaheadGetCombinedOperatorData();
                if (opKind is TokenKind.LessThanSign)
                    return true;

                if (opLength > 0 && operatorTable.TryGetValue(opKind, out var opEntry) && opEntry.IsPrefix)
                {
                    for (int i = 0; i < opLength; i++)
                        LookaheadConsume();

                    if (opKind is TokenKind.Ampersand && LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut)
                        LookaheadConsume();

                    continue;
                }

                return false;
            }

            return false;
        }
        finally
        {
            lookaheadCurrent = saved;
        }
    }

    /// <summary> Checks whether the upcoming tokens form a plausible generic type-parameter clause. </summary>
    private (bool Success, LookaheadResultContext Context) LooksLikeGenericParameters(bool fromLookahead = false)
    {
        if (!fromLookahead)
            lookaheadCurrent = current;

        var saved = lookaheadCurrent;

        LookaheadConsume(); // less than '<'

        while (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
        {
            if (LookaheadCurrentToken.Kind is TokenKind.Lifetime)
            {
                LookaheadConsume();
                if (LookaheadCurrentToken.Kind is TokenKind.Colon)
                {
                    LookaheadConsume();
                    if (LookaheadCurrentToken.Kind is not TokenKind.Lifetime)
                    {
                        lookaheadCurrent = saved;
                        return (false, LookaheadResultContext.FailedParseTypeSyntax);
                    }
                    while (LookaheadCurrentToken.Kind is TokenKind.Lifetime)
                    {
                        LookaheadConsume();
                        if (LookaheadCurrentToken.Kind is TokenKind.Plus)
                            LookaheadConsume();
                        else
                            break;
                    }
                }

                if (LookaheadCurrentToken.Kind is TokenKind.GreaterThanSign)
                    break;
                if (LookaheadCurrentToken.Kind is not TokenKind.Comma)
                {
                    lookaheadCurrent = saved;
                    return (false, LookaheadResultContext.MissingSeparator);
                }
                LookaheadConsume();
                continue;
            }

            if (LookaheadCurrentToken.Kind is not TokenKind.Identifier)
            {
                lookaheadCurrent = saved;
                return (false, LookaheadResultContext.FailedParseTypeSyntax);
            }

            LookaheadConsume(); // identifier

            if (LookaheadCurrentToken.Kind is TokenKind.Dot)
            {
                LookaheadConsume();
                if (LookaheadCurrentToken.Kind is not TokenKind.Dot)
                {
                    lookaheadCurrent = saved;
                    return (false, LookaheadResultContext.MissingDelimeter);
                }
                LookaheadConsume();
                if (LookaheadCurrentToken.Kind is not TokenKind.Dot)
                {
                    lookaheadCurrent = saved;
                    return (false, LookaheadResultContext.MissingDelimeter);
                }
                LookaheadConsume();
            }

            if (LookaheadCurrentToken.Kind is TokenKind.Colon)
            {
                LookaheadConsume();
                if (LookaheadCurrentToken.Kind is not TokenKind.Identifier)
                {
                    lookaheadCurrent = saved;
                    return (false, LookaheadResultContext.FailedParseTypeSyntax);
                }
                if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Const)
                {
                    LookaheadConsume();
                    var (_, ctOk, _) = LookaheadParseTypeSyntax();
                    if (!ctOk)
                    {
                        lookaheadCurrent = saved;
                        return (false, LookaheadResultContext.FailedParseTypeSyntax);
                    }
                }
                else
                {
                    LookaheadConsume();
                }
            }

            if (LookaheadCurrentToken.Kind is TokenKind.Equals)
            {
                LookaheadConsume();
                if (IsLiteralTokenKind(LookaheadCurrentToken.Kind) ||
                    LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False)
                {
                    LookaheadConsume();
                }
                else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.This)
                {
                    LookaheadConsume();
                }
                else
                {
                    var (_, dtOk, _) = LookaheadParseTypeSyntax();
                    if (!dtOk)
                    {
                        lookaheadCurrent = saved;
                        return (false, LookaheadResultContext.FailedParseTypeSyntax);
                    }
                }
            }

            if (LookaheadCurrentToken.Kind is TokenKind.GreaterThanSign)
                break;

            if (LookaheadCurrentToken.Kind is not TokenKind.Comma)
            {
                lookaheadCurrent = saved;
                return (false, LookaheadResultContext.MissingSeparator);
            }

            LookaheadConsume(); // comma ','
        }

        if (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign)
        {
            lookaheadCurrent = saved;
            return (false, LookaheadResultContext.MissingDelimeter);
        }

        lookaheadCurrent = saved;
        return (true, LookaheadResultContext.Success);
    }

    /// <summary> Checks whether the upcoming tokens look like a variable declaration. </summary>
    private (bool Success, LookaheadResultContext Context) LooksLikeVariableDeclaration()
    {
        if (CurrentToken.MatchingKind is MatchingKeywordKind.Let)
            return (true, LookaheadResultContext.Success);

        lookaheadCurrent = current;
        LookaheadParseModifiers();
        return LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Let
            ? (true, LookaheadResultContext.Success)
            : (false, LookaheadResultContext.FailedParseNamedSyntax);
    }

    /// <summary> Checks whether the upcoming tokens in a 'for' loop header look like a variable declaration (<c>let ...</c>). </summary>
    private bool LooksLikeForVariableDeclaration()
    {
        if (CurrentToken.MatchingKind is MatchingKeywordKind.Let)
            return true;

        lookaheadCurrent = current;
        LookaheadParseModifiers();
        return LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Let;
    }

    /// <summary> Consumes the current speculative token and advances the lookahead cursor. </summary>
    private Token LookaheadConsume()
    {
        var currentToken = LookaheadCurrentToken;
        lookaheadCurrent++;
        return currentToken;
    }

    /// <summary> Peeks ahead in the speculative token stream without advancing the cursor. </summary>
    private Token LookaheadPeek(int offset = 1) => TokenAt(lookaheadCurrent + offset);

    /// <summary> Reads the longest combined operator sequence visible from the lookahead cursor. </summary>
    private (TokenKind Kind, int Length) LookaheadGetCombinedOperatorData()
    {
        var node = operatorTrie;
        int length = 0;
        TokenKind? foundKind = null;
        Token? prevToken = null;

        // Read ahead using Peek(i), character by character
        for (int i = 0; ; i++)
        {
            var token = LookaheadPeek(i);

            if (token.Kind is TokenKind.EndToken)
                break; // end of tokens

            var tokenSource = token.Source ?? text;

            if (prevToken is not null && ((prevToken.Source ?? text) != tokenSource ||
                                          prevToken.Span.End != token.Span.Start ||
                                          prevToken.HasTrailingTrivia ||
                                          token.HasLeadingTrivia))
                break; // trivia or source boundary between operator characters

            if (!TryStepOperatorTrie(token, text, node, out node))
                break; // no further match

            length = i + 1;
            foundKind = node.Kind;
            prevToken = token;
        }

        return (foundKind ?? TokenKind.NullToken, length);
    }

    /// <summary> Consumes one logical operator token from the speculative stream, combining raw tokens when needed. </summary>
    private Token LookaheadConsumeOperator()
    {
        var (kind, length) = LookaheadGetCombinedOperatorData();

        Token first = default!;
        Token token = default!;

        if (length == 0)
            return new Token(LookaheadCurrentToken.Source ?? text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.NullToken, [], []);

        for (int i = 0; i < length; i++)
        {
            token = LookaheadConsume();

            if (i == 0)
                first = token;
        }

        Token last = token;

        return Token.CreateMerged(first.Source ?? text, new TextSpan(first.Span.Start, last.Span.End - first.Span.Start), kind, first, last);
    }

    /// <summary> Parses a speculative generic type-argument list without mutating real parser state. </summary>
    private (SeparatedSyntaxList<TypeSyntax> GenericArguments, bool Success) LookaheadParseGenericArgumentList()
    {
        var nodesAndSeparators = new List<SyntaxNode>();

        while (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
        {
            if (IsLiteralTokenKind(LookaheadCurrentToken.Kind) ||
                LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False)
                nodesAndSeparators.Add(new LiteralGenericArgument(new LiteralExpression(LookaheadConsume())));
            else if (LookaheadCurrentToken.Kind is TokenKind.Minus &&
                     LookaheadPeek().Kind is TokenKind.Integer or TokenKind.Float or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat)
            {
                var minusTok = LookaheadConsume();
                var litTok = LookaheadConsume();
                var combinedSpan = new TextSpan(minusTok.Span.Start, litTok.Span.End - minusTok.Span.Start);
                var negTok = Token.Create(litTok.Source, combinedSpan, litTok.Kind, minusTok.LeadingTrivia, litTok.TrailingTrivia, litTok.MatchingKind, "-" + litTok.Value, litTok.IsEscapedIdentifier);
                nodesAndSeparators.Add(new LiteralGenericArgument(new LiteralExpression(negTok)));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Const && LookaheadPeek().Kind is TokenKind.LeftBrace)
            {
                var constKw = LookaheadConsume();
                var openBrace = LookaheadConsume();
                int depth = 1;
                while (depth > 0 && LookaheadCurrentToken.Kind is not TokenKind.EndToken)
                {
                    var tok = LookaheadConsume();
                    if (tok.Kind is TokenKind.LeftBrace) depth++;
                    else if (tok.Kind is TokenKind.RightBrace) depth--;
                }
                var emptyBlock = new BlockExpression(openBrace, [], null, new Token(openBrace.Source, default, TokenKind.RightBrace, [], []));
                nodesAndSeparators.Add(new ConstGenericArgument(new ConstExpression(constKw, emptyBlock)));
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.Lifetime)
                nodesAndSeparators.Add(new LifetimeTypeSyntax(LookaheadConsume()));
            else if (LookaheadCurrentToken.Kind is TokenKind.Identifier &&
                     LookaheadCurrentToken.MatchingKind is not MatchingKeywordKind.Self &&
                     LookaheadPeek().Kind is TokenKind.Equals)
            {
                var name = LookaheadConsume();
                var eq = LookaheadConsume();
                var (boundType, bOk, _) = LookaheadParseTypeSyntax();
                if (!bOk)
                    return (new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators), false);
                nodesAndSeparators.Add(new AssociatedTypeBindingSyntax(name, eq, boundType));
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.Identifier &&
                     LookaheadCurrentToken.MatchingKind is not MatchingKeywordKind.Self &&
                     LookaheadPeek().Kind is TokenKind.Comma or TokenKind.GreaterThanSign)
                nodesAndSeparators.Add(new NamedExpressionGenericArgument(new IdentifierNameExpression(LookaheadConsume())));
            else
            {
                var (type, success, _) = LookaheadParseTypeSyntax();

                if (!success)
                    return (new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators), false);

                if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.As)
                {
                    var asKeyword = LookaheadConsume();
                    var (ifaceType, ifaceSuccess, _) = LookaheadParseTypeSyntax();
                    if (!ifaceSuccess)
                        return (new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators), false);
                    type = new ConformanceQualifiedType(type, asKeyword, ifaceType);
                }

                nodesAndSeparators.Add(type);
            }
            if (LookaheadCurrentToken.Kind is TokenKind.Comma)
            {
                nodesAndSeparators.Add(LookaheadConsume());
            }
            else
                break;
        }

        return (new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators), true);
    }

    /// <summary> Parses one complete speculative generic argument clause, including its angle brackets. </summary>
    private (Token LessThan, SeparatedSyntaxList<TypeSyntax> GenericArguments, Token GreaterThan, bool Success) LookaheadParseGenerics()
    {
        var lessThan = LookaheadConsume();
        var (genericArguments, success) = LookaheadParseGenericArgumentList();

        if (!success)
        {
            return (lessThan, genericArguments, new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], []), false);
        }

        Token greaterThan;

        if (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign)
        {
            return (lessThan, genericArguments, new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], []), false);
        }
        else
            greaterThan = LookaheadConsume();

        return (lessThan, genericArguments, greaterThan, true);
    }

    /// <summary> Speculatively parses a <c>func(T1, T2) -&gt; R</c> function type. </summary>
    private (TypeSyntax Type, bool Success, LookaheadResultContext Context) LookaheadParseFunctionType()
    {
        var funcKeyword = LookaheadConsume();
        if (LookaheadCurrentToken.Kind is not TokenKind.LeftParen)
            return (new SimpleType(funcKeyword), false, LookaheadResultContext.MissingDelimeter);
        var openParen = LookaheadConsume();

        var nodesAndSeparators = new List<SyntaxNode>();
        while (LookaheadCurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
        {
            var (paramType, success, ctx) = LookaheadParseTypeSyntax();
            if (!success)
                return (new SimpleType(funcKeyword), false, ctx);
            nodesAndSeparators.Add(paramType);

            if (LookaheadCurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(LookaheadConsume());
            else
                break;
        }

        if (LookaheadCurrentToken.Kind is not TokenKind.RightParen)
            return (new SimpleType(funcKeyword), false, LookaheadResultContext.MissingDelimeter);
        var closeParen = LookaheadConsume();

        Token? arrowToken = null;
        TypeSyntax returnType;
        if (LookaheadGetCombinedOperatorData().Kind is TokenKind.MinusGreaterThan)
        {
            arrowToken = LookaheadConsumeOperator();
            var (retType, retSuccess, retCtx) = LookaheadParseTypeSyntax();
            if (!retSuccess)
                return (new SimpleType(funcKeyword), false, retCtx);
            returnType = retType;
        }
        else
        {
            returnType = new SimpleType(Token.Create(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.Identifier, [], [], MatchingKeywordKind.None, "Unit"));
        }

        return (new FunctionTypeSyntax(funcKeyword, openParen, new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators), closeParen, arrowToken, returnType), true, LookaheadResultContext.Success);
    }

    /// <summary> Speculatively parses type syntax, including postfix modifiers and qualification chains. </summary>
    private (TypeSyntax Type, bool Success, LookaheadResultContext Context) LookaheadParseTypeSyntax()
    {
        if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Func && LookaheadPeek().Kind is TokenKind.LeftParen)
            return LookaheadParseFunctionType();

        List<PrefixTypeModifier> prefixModifiers = [];
        while (true)
        {
            if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut &&
                (LookaheadPeek().Kind is TokenKind.AmpersandAmpersand ||
                 (LookaheadPeek().Kind is TokenKind.Ampersand && LookaheadPeek(2).Kind is TokenKind.Ampersand)))
            {
                var mut = LookaheadConsume();
                var amp1 = LookaheadConsume();
                if (amp1.Kind is TokenKind.Ampersand)
                    LookaheadConsume();
                Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp1, mut, lifetime, isRValue: true));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut && LookaheadPeek().Kind is TokenKind.Asterisk && LookaheadPeek(2).Kind is TokenKind.Asterisk)
            {
                var mut = LookaheadConsume();
                var star1 = LookaheadConsume();
                var star2 = LookaheadConsume();
                prefixModifiers.Add(new UnsafeAliasTypeModifier(star1, mut, isRValue: true, secondAsteriskToken: star2));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut && LookaheadPeek().Kind is TokenKind.Ampersand)
            {
                var mut = LookaheadConsume();
                var amp = LookaheadConsume();
                Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp, mut, lifetime));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut && LookaheadPeek().Kind is TokenKind.Asterisk)
            {
                var mut = LookaheadConsume();
                var star = LookaheadConsume();
                prefixModifiers.Add(new UnsafeAliasTypeModifier(star, mut));
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.AmpersandAmpersand ||
                     (LookaheadCurrentToken.Kind is TokenKind.Ampersand && LookaheadPeek().Kind is TokenKind.Ampersand))
            {
                var amp1 = LookaheadConsume();
                if (amp1.Kind is TokenKind.Ampersand)
                    LookaheadConsume();
                Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp1, lifetime: lifetime, isRValue: true));
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.Asterisk && LookaheadPeek().Kind is TokenKind.Asterisk)
            {
                var star1 = LookaheadConsume();
                var star2 = LookaheadConsume();
                prefixModifiers.Add(new UnsafeAliasTypeModifier(star1, isRValue: true, secondAsteriskToken: star2));
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.Ampersand)
            {
                var amp = LookaheadConsume();
                Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp, lifetime: lifetime));
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.Asterisk)
            {
                prefixModifiers.Add(new UnsafeAliasTypeModifier(LookaheadConsume()));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Untagged)
            {
                prefixModifiers.Add(new UntaggedTypeModifier(LookaheadConsume()));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Dyn)
            {
                prefixModifiers.Add(new DynTypeModifier(LookaheadConsume()));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Some && LookaheadIsSomeTypeModifierStart())
            {
                prefixModifiers.Add(new SomeTypeModifier(LookaheadConsume()));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Out && LookaheadPeek().Kind is TokenKind.Ampersand)
            {
                var outTok = LookaheadConsume();
                var amp = LookaheadConsume();
                Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp, lifetime: lifetime, outToken: outTok));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Out && LookaheadIsOutTypeModifierStart())
            {
                var outTok = LookaheadConsume();
                prefixModifiers.Add(new ManagedReferenceTypeModifier(outTok, outToken: outTok));
            }
            else if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Ref && LookaheadIsRefTypeModifierStart())
            {
                var refTok = LookaheadConsume();
                Token? mutTok = LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut ? LookaheadConsume() : null;
                prefixModifiers.Add(new ManagedReferenceTypeModifier(refTok, mutTok));
            }
            else
            {
                break;
            }
        }

        var (type, success) = LookaheadParseUnmodifiedType();

        if (!success)
            return (type, false, LookaheadResultContext.FailedParseTypeSyntax);

        if (LookaheadCurrentToken.Kind is TokenKind.LeftBracket or TokenKind.QuestionMark or TokenKind.Asterisk or TokenKind.Ampersand ||
            (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut && (LookaheadPeek().Kind is TokenKind.Ampersand || LookaheadPeek().Kind is TokenKind.Asterisk)) ||
            (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Out && LookaheadPeek().Kind is TokenKind.Ampersand) ||
            (LookaheadCurrentToken.Kind is TokenKind.Dot && LookaheadPeek(1).Kind is TokenKind.Dot && LookaheadPeek(2).Kind is TokenKind.Dot))
            (type, success) = LookaheadParseModifiedType(type);

        if (!success)
            return (type, false, LookaheadResultContext.FailedParseTypeSyntax);

        for (int i = prefixModifiers.Count - 1; i >= 0; i--)
        {
            type = new PrefixModifiedType(prefixModifiers[i], type);
        }

        return (type, true, LookaheadResultContext.Success);
    }

    /// <summary> Lookahead check for whether <c>ref [mut] T</c> starts a managed reference type. </summary>
    private bool LookaheadIsSomeTypeModifierStart()
    {
        var next = LookaheadPeek();
        return next.Kind is TokenKind.Identifier or TokenKind.LeftParen &&
               next.Span.GetStartLine(text) == LookaheadCurrentToken.Span.GetStartLine(text);
    }

    private bool LookaheadIsRefTypeModifierStart()
    {
        var next = LookaheadPeek();
        var after = next.MatchingKind is MatchingKeywordKind.Mut ? LookaheadPeek(2) : next;
        return after.Kind is TokenKind.Identifier or TokenKind.LeftParen or TokenKind.Ampersand or TokenKind.Asterisk;
    }

    /// <summary> Checks whether a <c>::</c> scope operator appears at <paramref name="offset"/> from the lookahead cursor. </summary>
    private bool LookaheadLooksLikeColonColonAt(int offset = 0)
    {
        var first = LookaheadPeek(offset);
        if (first.Kind is TokenKind.ColonColon)
            return true;

        var second = LookaheadPeek(offset + 1);
        return first.Kind is TokenKind.Colon &&
               second.Kind is TokenKind.Colon &&
               first.Span.End == second.Span.Start &&
               !first.HasTrailingTrivia &&
               !second.HasLeadingTrivia;
    }

    /// <summary> Consumes a <c>::</c> operator from the lookahead stream, merging adjacent colon tokens if needed. </summary>
    private Token LookaheadConsumeColonColon()
    {
        if (LookaheadCurrentToken.Kind is TokenKind.ColonColon)
            return LookaheadConsume();

        var first = LookaheadConsume();
        var second = LookaheadConsume();
        return Token.CreateMerged(text, new TextSpan(first.Span.Start, second.Span.End - first.Span.Start), TokenKind.ColonColon, first, second);
    }

    /// <summary> Speculatively parses a type before postfix modifiers or leading prefix modifiers are applied. </summary>
    private (TypeSyntax Type, bool Success) LookaheadParseUnmodifiedType()
    {
        if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.For && LookaheadPeek().Kind is TokenKind.LessThanSign)
        {
            var forKw = LookaheadConsume();
            var lt = LookaheadConsume();
            var items = new List<SyntaxNode>();
            while (LookaheadCurrentToken.Kind is TokenKind.Lifetime)
            {
                items.Add(new LifetimeTypeSyntax(LookaheadConsume()));
                if (LookaheadCurrentToken.Kind is TokenKind.Comma)
                    items.Add(LookaheadConsume());
                else
                    break;
            }
            if (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign)
                return (new ForallLifetimeTypeSyntax(forKw, lt, new SeparatedSyntaxList<LifetimeTypeSyntax>(items), LookaheadCurrentToken, new SimpleType(LookaheadCurrentToken)), false);
            var gt = LookaheadConsume();
            var (inner, innerOk, _) = LookaheadParseTypeSyntax();
            return (new ForallLifetimeTypeSyntax(forKw, lt, new SeparatedSyntaxList<LifetimeTypeSyntax>(items), gt, inner), innerOk);
        }

        if (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Const && IsLiteralTypeKeyword(LookaheadPeek().MatchingKind))
        {
            var constKw = LookaheadConsume();
            var litKw = LookaheadConsume();
            return (new ConstLiteralType(constKw, litKw), true);
        }

        if (LookaheadCurrentToken.Kind is TokenKind.LeftParen)
        {
            var (parenType, parenOk) = LookaheadParseTupleType();
            if (!parenOk)
                return (parenType, false);
            while (LookaheadCurrentToken.Kind is TokenKind.Dot && !(LookaheadPeek(1).Kind is TokenKind.Dot && LookaheadPeek(2).Kind is TokenKind.Dot))
            {
                var dot = LookaheadConsume();
                var (member, memberOk) = LookaheadParseQualifiedNamedType(allowSelf: false);
                parenType = new QualifiedType(parenType, dot, member);
                if (!memberOk)
                    return (parenType, false);
            }
            return (parenType, true);
        }

        if ((LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Global ||
            (LookaheadCurrentToken.Kind is TokenKind.Identifier && CanBeTypeIdentifier(LookaheadCurrentToken.MatchingKind))) &&
            LookaheadLooksLikeColonColonAt(1))
        {
            var qualifier = LookaheadConsume();
            var colonColon = LookaheadConsumeColonColon();
            var (member, success) = LookaheadParseQualifiedNamedType(allowSelf: false);
            return (new ScopeQualifiedType(qualifier, colonColon, member), success);
        }

        return LookaheadParseQualifiedNamedType();
    }

    /// <summary> Speculatively parses a dot-qualified type name or uniform tuple type. </summary>
    private (TypeSyntax Type, bool Success) LookaheadParseQualifiedNamedType(bool allowSelf = true)
    {
        var (baseType, success) = LookaheadParsePrimaryNamedTypeSegment(allowSelf);
        if (!success)
            return (baseType, false);

        if (LookaheadCurrentToken.Kind is TokenKind.Dot && !(LookaheadPeek(1).Kind is TokenKind.Dot && LookaheadPeek(2).Kind is TokenKind.Dot))
        {
            var dot = LookaheadConsume();
            var (next, nextSuccess) = LookaheadParseQualifiedNamedType(allowSelf: false);
            return (new QualifiedType(baseType, dot, next), nextSuccess);
        }

        return (baseType, true);
    }

    /// <summary> Speculatively parses one identifier/generic segment of a type name. </summary>
    private (TypeSyntax Type, bool Success) LookaheadParsePrimaryNamedTypeSegment(bool allowSelf = true)
    {
        if (allowSelf && LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Self)
            return (new SelfType(LookaheadConsume()), true);

        if (LookaheadCurrentToken.Kind is not TokenKind.Identifier || !CanBeTypeIdentifier(LookaheadCurrentToken.MatchingKind))
            return (new SimpleType(LookaheadCurrentToken), false);

        var identifier = LookaheadConsume();
        if (LookaheadCurrentToken.Kind is TokenKind.LessThanSign && LooksLikeGenericArguments(fromLookahead: true).Success)
        {
            var (genericType, success) = LookaheadParseGenericType(identifier);
            return (genericType, success);
        }

        return (new SimpleType(identifier), true);
    }

    /// <summary> Speculatively parses a tuple type enclosed in parentheses. </summary>
    private (TypeSyntax Type, bool Success) LookaheadParseTupleType()
    {
        int saved = lookaheadCurrent;
        var openParen = LookaheadConsume();
        if (LookaheadCurrentToken.Kind is TokenKind.RightParen)
            return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>([]), LookaheadConsume()), true);

        var nodesAndSeparators = new List<SyntaxNode>();
        bool hasComma = false;

        while (LookaheadCurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
        {
            if (IsLiteralTokenKind(LookaheadCurrentToken.Kind))
            {
                lookaheadCurrent = saved;
                return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
            }

            var (kind, length) = LookaheadGetCombinedOperatorData();

            if (length > 0 &&
                kind is not TokenKind.Ampersand and not TokenKind.Asterisk &&
                operatorTable.TryGetValue(kind, out var entry) &&
                entry.IsPrefix)
            {
                lookaheadCurrent = saved;
                return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
            }

            Token? name = null;
            Token? colonToken = null;
            if (LookaheadCurrentToken.Kind is TokenKind.Identifier &&
                CanBeDeclaredIdentifier(LookaheadCurrentToken.MatchingKind) &&
                LookaheadPeek().Kind is TokenKind.Colon &&
                !LookaheadLooksLikeColonColonAt(1))
            {
                name = LookaheadConsume();
                colonToken = LookaheadConsume();
            }

            var (elemType, success, _) = LookaheadParseTypeSyntax();

            if (!success)
            {
                lookaheadCurrent = saved;
                return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
            }

            if (name is null && LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.As)
            {
                var asKw = LookaheadConsume();
                var (ifaceType, ifaceOk, _) = LookaheadParseTypeSyntax();
                if (!ifaceOk)
                {
                    lookaheadCurrent = saved;
                    return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
                }
                elemType = new ConformanceQualifiedType(elemType, asKw, ifaceType);
            }

            if (name is null && LookaheadCurrentToken.Kind is TokenKind.VerticalBar)
            {
                var unionNodesAndSeparators = new List<SyntaxNode> { elemType, LookaheadConsume() };
                bool unionSuccess = true;

                while (LookaheadCurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
                {
                    var (nextElemType, nextSuccess, _) = LookaheadParseTypeSyntax();
                    if (!nextSuccess)
                    {
                        unionSuccess = false;
                        break;
                    }

                    unionNodesAndSeparators.Add(nextElemType);

                    if (LookaheadCurrentToken.Kind is TokenKind.VerticalBar)
                        unionNodesAndSeparators.Add(LookaheadConsume());
                    else
                        break;
                }

                if (!unionSuccess || LookaheadCurrentToken.Kind is not TokenKind.RightParen)
                {
                    lookaheadCurrent = saved;
                    return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
                }

                var unionCloseParen = LookaheadConsume();
                return (new UnionType(openParen, new SeparatedSyntaxList<TypeSyntax>(unionNodesAndSeparators), unionCloseParen), true);
            }

            nodesAndSeparators.Add(new TupleTypeElement(elemType, name, colonToken));

            if (LookaheadCurrentToken.Kind is TokenKind.Comma)
            {
                nodesAndSeparators.Add(LookaheadConsume());
                hasComma = true;
            }
            else
                break;
        }

        if (LookaheadCurrentToken.Kind is not TokenKind.RightParen)
        {
            lookaheadCurrent = saved;
            return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>(nodesAndSeparators), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
        }

        if (!hasComma)
        {
            if (nodesAndSeparators.Count == 1 &&
                nodesAndSeparators[0] is TupleTypeElement singleElement &&
                singleElement.Name is null)
            {
                var groupedCloseParen = LookaheadConsume();
                return (new GroupedType(openParen, singleElement.Type, groupedCloseParen), true);
            }

            lookaheadCurrent = saved;
            return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>(nodesAndSeparators), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
        }

        var closeParen = LookaheadConsume();
        return (new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>(nodesAndSeparators), closeParen), true);
    }

    /// <summary> Speculatively parses a generic type name after its identifier has already been consumed. </summary>
    private (GenericType Type, bool Success) LookaheadParseGenericType(Token identifier)
    {
        var (lessThan, genericArguments, GreaterThan, success) = LookaheadParseGenerics();

        if (!success)
            return (new GenericType(identifier, lessThan, genericArguments, new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);

        return (new GenericType(identifier, lessThan, genericArguments, GreaterThan), true);
    }

    /// <summary> Speculatively parses zero or more postfix type modifiers such as arrays, pointers, references, or optionals. </summary>
    private (TypeSyntax Type, bool Success) LookaheadParseModifiedType(TypeSyntax baseType)
    {
        TypeSyntax type = baseType;

        while (LookaheadCurrentToken.Kind is TokenKind.LeftBracket or TokenKind.QuestionMark or TokenKind.Asterisk or TokenKind.Ampersand ||
               (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut && (LookaheadPeek().Kind is TokenKind.Ampersand || LookaheadPeek().Kind is TokenKind.Asterisk)) ||
               (LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Out && LookaheadPeek().Kind is TokenKind.Ampersand) ||
               (LookaheadCurrentToken.Kind is TokenKind.Dot && LookaheadPeek(1).Kind is TokenKind.Dot && LookaheadPeek(2).Kind is TokenKind.Dot))
        {
            var (modifier, success) = LookaheadCurrentToken.Kind switch
            {
                TokenKind.LeftBracket => LookaheadParseSliceOrArrayTypeModifier(),
                TokenKind.QuestionMark => ((PostfixTypeModifier, bool))LookaheadParseOptionalTypeModifier(),
                TokenKind.Asterisk => ((PostfixTypeModifier, bool))LookaheadParsePointerTypeModifier(),
                TokenKind.Ampersand => ((PostfixTypeModifier, bool))LookaheadParseReferenceTypeModifier(),
                TokenKind.Dot => LookaheadParseVariadicTypeModifier(),
                _ when LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut && LookaheadPeek().Kind is TokenKind.Ampersand => ((PostfixTypeModifier, bool))LookaheadParseMutReferenceTypeModifier(),
                _ when LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Out && LookaheadPeek().Kind is TokenKind.Ampersand => ((PostfixTypeModifier, bool))LookaheadParseOutReferenceTypeModifier(),
                _ when LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut && LookaheadPeek().Kind is TokenKind.Asterisk => ((PostfixTypeModifier, bool))LookaheadParseMutPointerTypeModifier(),
                _ => throw new System.InvalidOperationException(),
            };

            if (!success)
                return (new ModifiedType(type, modifier), false);

            type = new ModifiedType(type, modifier);

            if (modifier is VariadicTypeModifier && LookaheadCurrentToken.Kind is TokenKind.LeftBracket)
            {
                var openBracket = LookaheadConsume();
                int depth = 1;
                while (LookaheadCurrentToken.Kind is not TokenKind.EndToken)
                {
                    if (LookaheadCurrentToken.Kind is TokenKind.LeftBracket)
                        depth++;
                    else if (LookaheadCurrentToken.Kind is TokenKind.RightBracket)
                    {
                        depth--;
                        if (depth == 0)
                            break;
                    }
                    LookaheadConsume();
                }

                if (LookaheadCurrentToken.Kind is not TokenKind.RightBracket)
                    return (type, false);

                var closeBracket = LookaheadConsume();
                type = new PackIndexTypeSyntax(type, openBracket, new LiteralExpression(new Token(text, new TextSpan(openBracket.Span.Start, 0), TokenKind.Integer, [], [])), closeBracket);
            }
        }

        return (type, true);
    }

    /// <summary> Speculatively parses a mutable reference type modifier (<c>mut &amp;</c> with optional lifetime). </summary>
    private (ReferenceTypeModifier Modifier, bool Success) LookaheadParseMutReferenceTypeModifier()
    {
        var mutToken = LookaheadConsume();
        var ampersand = LookaheadConsume();
        Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
        return (new ReferenceTypeModifier(ampersand, mutToken, lifetime), true);
    }

    /// <summary> Speculatively parses an out reference type modifier (<c>out &amp;</c> with optional lifetime). </summary>
    private (ReferenceTypeModifier Modifier, bool Success) LookaheadParseOutReferenceTypeModifier()
    {
        var outToken = LookaheadConsume();
        var ampersand = LookaheadConsume();
        Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
        return (new ReferenceTypeModifier(ampersand, lifetime: lifetime, outToken: outToken), true);
    }

    private bool LookaheadIsOutTypeModifierStart()
    {
        var next = LookaheadPeek();
        return next.Kind is TokenKind.Identifier or TokenKind.LeftParen &&
               next.Span.GetStartLine(text) == LookaheadCurrentToken.Span.GetStartLine(text);
    }

    /// <summary> Speculatively parses a slice or fixed-size array type modifier. </summary>
    private (PostfixTypeModifier Type, bool Success) LookaheadParseSliceOrArrayTypeModifier()
    {
        var openBracket = LookaheadConsume();

        if (LookaheadCurrentToken.Kind is TokenKind.Comma)
        {
            int dimension = 1;
            while (LookaheadCurrentToken.Kind is TokenKind.Comma)
            {
                LookaheadConsume();
                dimension++;
            }
            if (LookaheadCurrentToken.Kind is not TokenKind.RightBracket)
                return (new SliceTypeModifier(openBracket, new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], []), dimension), false);

            var closeBracket = LookaheadConsume();
            return (new SliceTypeModifier(openBracket, closeBracket, dimension), true);
        }

        if (LookaheadCurrentToken.Kind is not TokenKind.RightBracket)
        {
            int depth = 1;
            while (LookaheadCurrentToken.Kind is not TokenKind.EndToken)
            {
                if (LookaheadCurrentToken.Kind is TokenKind.LeftBracket)
                    depth++;
                else if (LookaheadCurrentToken.Kind is TokenKind.RightBracket)
                {
                    depth--;
                    if (depth == 0)
                        break;
                }

                LookaheadConsume();
            }

            if (LookaheadCurrentToken.Kind is not TokenKind.RightBracket)
                return (new ArrayTypeModifier(openBracket, new LiteralExpression(new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.Integer, [], [])), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);

            var closeBracket = LookaheadConsume();
            return (new ArrayTypeModifier(openBracket, new LiteralExpression(new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.Integer, [], [])), closeBracket), true);
        }

        var rightBracket = LookaheadConsume();
        return (new SliceTypeModifier(openBracket, rightBracket), true);
    }

    /// <summary> Speculatively parses a pointer type modifier. </summary>
    private (PointerTypeModifier Type, bool Success) LookaheadParsePointerTypeModifier()
    {
        var asterisk = LookaheadConsume();
        return (new PointerTypeModifier(asterisk), true);
    }

    /// <summary> Speculatively parses a mutable pointer type modifier. </summary>
    private (PointerTypeModifier Type, bool Success) LookaheadParseMutPointerTypeModifier()
    {
        var mutToken = LookaheadConsume();
        var asterisk = LookaheadConsume();
        return (new PointerTypeModifier(asterisk, mutToken), true);
    }

    /// <summary> Speculatively parses an optional type modifier. </summary>
    private (OptionalTypeModifier Type, bool Success) LookaheadParseOptionalTypeModifier()
    {
        var questionMark = LookaheadConsume();
        return (new OptionalTypeModifier(questionMark), true);
    }

    /// <summary> Speculatively parses a reference type modifier. </summary>
    private (ReferenceTypeModifier Type, bool Success) LookaheadParseReferenceTypeModifier()
    {
        var ampersand = LookaheadConsume();
        Token? lifetime = LookaheadCurrentToken.Kind is TokenKind.Lifetime ? LookaheadConsume() : null;
        return (new ReferenceTypeModifier(ampersand, lifetime: lifetime), true);
    }

    /// <summary> Speculatively parses a variadic type modifier. </summary>
    private (VariadicTypeModifier Type, bool Success) LookaheadParseVariadicTypeModifier()
    {
        var dot1 = LookaheadConsume();
        var dot2 = LookaheadConsume();
        var dot3 = LookaheadConsume();
        return (new VariadicTypeModifier([dot1, dot2, dot3]), true);
    }

    /// <summary> Parses a list of modifiers. </summary>
    /// <returns> The modifier list. </returns>
    private IReadOnlyList<Token> LookaheadParseModifiers()
    {
        var list = new List<Token>();

        while (LookaheadCurrentToken.Kind is not TokenKind.EndToken)
        {
            switch (LookaheadCurrentToken.MatchingKind)
            {
                case MatchingKeywordKind.Private:
                case MatchingKeywordKind.Protected:
                case MatchingKeywordKind.Internal:
                case MatchingKeywordKind.Public:
                case MatchingKeywordKind.Static:
                case MatchingKeywordKind.Virtual:
                case MatchingKeywordKind.Override:
                case MatchingKeywordKind.Unsealed:
                case MatchingKeywordKind.Closed:
                case MatchingKeywordKind.Auto:
                case MatchingKeywordKind.NonInherit:
                case MatchingKeywordKind.Unsafe:
                case MatchingKeywordKind.UnsafeOnly:
                case MatchingKeywordKind.ConstOnly:
                case MatchingKeywordKind.Mut:
                case MatchingKeywordKind.Ext:
                    list.Add(LookaheadConsume());
                    break;

                default:
                    return list;
            }
        }

        return list;
    }

    /// <summary>
    /// Speculatively parses name syntax for constructs that need to distinguish simple names from
    /// generic names before the parser commits to a declaration path.
    /// </summary>
    private (NamedSyntax Type, bool Success) LookaheadParseNamedSyntax()
    {
        if (LookaheadCurrentToken.Kind is TokenKind.LeftParen)
            return LookaheadParseTupleName();

        if ((LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Global || LookaheadCurrentToken.Kind is TokenKind.Identifier) &&
            LookaheadLooksLikeColonColonAt(1))
        {
            Token qualifier = LookaheadConsume();
            Token colonColon = LookaheadConsumeColonColon();
            var (memberName, memberOk) = LookaheadParseDotQualifiedNamedSyntax();
            return (new ScopeQualifiedName(qualifier, colonColon, memberName), memberOk);
        }

        return LookaheadParseDotQualifiedNamedSyntax();
    }

    /// <summary> Speculatively parses a simple, generic, or dot-qualified <see cref="NamedSyntax"/>. </summary>
    private (NamedSyntax Type, bool Success) LookaheadParseDotQualifiedNamedSyntax()
    {
        if (LookaheadCurrentToken.Kind is not TokenKind.Identifier)
            return (new SimpleName(LookaheadCurrentToken), false);

        NamedSyntax ParsePart(out bool ok)
        {
            if (LookaheadCurrentToken.Kind is not TokenKind.Identifier || !CanBeDeclaredIdentifier(LookaheadCurrentToken.MatchingKind))
            {
                ok = false;
                return new SimpleName(LookaheadCurrentToken);
            }

            Token n = LookaheadConsume();
            if (LookaheadCurrentToken.Kind is TokenKind.LessThanSign && LooksLikeGenericParameters(fromLookahead: true).Success)
            {
                var (g, gOk) = LookaheadParseGenericName(n);
                ok = gOk;
                return g;
            }

            ok = true;
            return new SimpleName(n);
        }

        var first = ParsePart(out bool firstOk);
        if (!firstOk || LookaheadCurrentToken.Kind is not TokenKind.Dot)
            return (first, firstOk);

        var nodesAndSeparators = new List<SyntaxNode> { first };
        while (LookaheadCurrentToken.Kind is TokenKind.Dot)
        {
            nodesAndSeparators.Add(LookaheadConsume());
            var part = ParsePart(out bool partOk);
            nodesAndSeparators.Add(part);
            if (!partOk)
                return (new QualifiedName(new SeparatedSyntaxList<NamedSyntax>(nodesAndSeparators)), false);
        }

        return (new QualifiedName(new SeparatedSyntaxList<NamedSyntax>(nodesAndSeparators)), true);
    }

    /// <summary> Speculatively parses a parenthesized destructuring tuple name (<c>(a, b, ...)</c>). </summary>
    private (NamedSyntax Type, bool Success) LookaheadParseTupleName()
    {
        int saved = lookaheadCurrent;
        var openParen = LookaheadConsume();
        var nodesAndSeparators = new List<SyntaxNode>();
        var mutKeywords = new List<Token?>();
        bool hasAnyMut = false;
        bool hasComma = false;

        while (LookaheadCurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
        {
            Token? elemMut = LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Mut ? LookaheadConsume() : null;
            mutKeywords.Add(elemMut);
            if (elemMut is not null)
                hasAnyMut = true;

            NamedSyntax elem;
            if (LookaheadCurrentToken.Kind is TokenKind.LeftParen)
            {
                var (nestedTuple, nestedOk) = LookaheadParseTupleName();
                if (!nestedOk)
                {
                    lookaheadCurrent = saved;
                    return (new TupleName(openParen, new SeparatedSyntaxList<NamedSyntax>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
                }
                elem = nestedTuple;
            }
            else if (LookaheadCurrentToken.Kind is TokenKind.Identifier && CanBeDeclaredIdentifier(LookaheadCurrentToken.MatchingKind))
            {
                elem = new SimpleName(LookaheadConsume());
            }
            else
            {
                lookaheadCurrent = saved;
                return (new TupleName(openParen, new SeparatedSyntaxList<NamedSyntax>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
            }

            nodesAndSeparators.Add(elem);

            if (LookaheadCurrentToken.Kind is TokenKind.Comma)
            {
                hasComma = true;
                nodesAndSeparators.Add(LookaheadConsume());
            }
            else
                break;
        }

        if (!hasComma || LookaheadCurrentToken.Kind is not TokenKind.RightParen)
        {
            lookaheadCurrent = saved;
            return (new TupleName(openParen, new SeparatedSyntaxList<NamedSyntax>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);
        }

        var closeParen = LookaheadConsume();
        return (new TupleName(openParen, new SeparatedSyntaxList<NamedSyntax>(nodesAndSeparators), closeParen, hasAnyMut ? mutKeywords : null), true);
    }

    /// <summary> Speculatively parses a generic name after its identifier has already been consumed. </summary>
    private (GenericName Type, bool Success) LookaheadParseGenericName(Token name)
    {
        var lessThan = LookaheadConsume();
        var (genericParameters, success) = LookaheadParseGenericParameterList();

        if (!success)
            return (new GenericName(name, lessThan, new SeparatedSyntaxList<GenericParameterSyntax>([]), new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);

        if (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign)
            return (new GenericName(name, lessThan, genericParameters, new Token(text, new TextSpan(LookaheadCurrentToken.Span.Start, 0), TokenKind.MissingToken, [], [])), false);

        var greaterThan = LookaheadConsume();

        return (new GenericName(name, lessThan, genericParameters, greaterThan), true);
    }

    /// <summary> Speculatively parses a generic-parameter list. </summary>
    private (SeparatedSyntaxList<GenericParameterSyntax> Type, bool Success) LookaheadParseGenericParameterList()
    {
        var nodesAndSeparators = new List<SyntaxNode>();

        while (LookaheadCurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
        {
            if (LookaheadCurrentToken.Kind is TokenKind.Lifetime)
            {
                Token lifetimeToken = LookaheadConsume();
                Token? ltColon = null;
                List<Token>? outlivesBounds = null;
                if (LookaheadCurrentToken.Kind is TokenKind.Colon)
                {
                    ltColon = LookaheadConsume();
                    outlivesBounds = [];
                    while (LookaheadCurrentToken.Kind is TokenKind.Lifetime)
                    {
                        outlivesBounds.Add(LookaheadConsume());
                        if (LookaheadCurrentToken.Kind is TokenKind.Plus)
                            LookaheadConsume();
                        else
                            break;
                    }
                }

                nodesAndSeparators.Add(new GenericParameterSyntax(
                    lifetimeToken,
                    [],
                    ltColon,
                    null,
                    GenericParameterKind.Lifetime,
                    outlivesLifetimes: outlivesBounds));

                if (LookaheadCurrentToken.Kind is TokenKind.Comma)
                    nodesAndSeparators.Add(LookaheadConsume());
                else
                    break;

                continue;
            }

            if (LookaheadCurrentToken.Kind is not TokenKind.Identifier)
                return (new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators), false);

            Token identifier = LookaheadConsume();
            List<Token> ellipsis = [];

            if (LookaheadCurrentToken.Kind is TokenKind.Dot)
            {
                ellipsis.Add(LookaheadConsume());
                if (LookaheadCurrentToken.Kind is not TokenKind.Dot)
                    return (new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators), false);
                ellipsis.Add(LookaheadConsume());
                if (LookaheadCurrentToken.Kind is not TokenKind.Dot)
                    return (new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators), false);
                ellipsis.Add(LookaheadConsume());
            }

            Token? colon = null;
            Token? valueKindToken = null;
            GenericParameterKind kind = GenericParameterKind.Type;
            TypeSyntax? constantType = null;

            if (LookaheadCurrentToken.Kind is TokenKind.Colon)
            {
                colon = LookaheadConsume();
                if (LookaheadCurrentToken.Kind is not TokenKind.Identifier)
                    return (new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators), false);
                valueKindToken = LookaheadConsume();
                kind = valueKindToken.MatchingKind switch
                {
                    MatchingKeywordKind.Int => GenericParameterKind.Integer,
                    MatchingKeywordKind.Float => GenericParameterKind.Float,
                    MatchingKeywordKind.Str => GenericParameterKind.Str,
                    MatchingKeywordKind.Char => GenericParameterKind.Char,
                    MatchingKeywordKind.Const => GenericParameterKind.Constant,
                    MatchingKeywordKind.Any => GenericParameterKind.Any,
                    _ => GenericParameterKind.Type
                };

                if (kind == GenericParameterKind.Constant &&
                    LookaheadCurrentToken.Kind is not (TokenKind.Equals or TokenKind.Comma or TokenKind.GreaterThanSign or TokenKind.EndToken))
                {
                    var (ct, ctOk, _) = LookaheadParseTypeSyntax();
                    if (!ctOk)
                        return (new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators), false);
                    constantType = ct;
                }
            }

            Token? equals = null;
            TypeSyntax? defaultType = null;
            if (LookaheadCurrentToken.Kind is TokenKind.Equals)
            {
                equals = LookaheadConsume();
                if (kind is not GenericParameterKind.Type &&
                    LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.Const && LookaheadPeek().Kind is TokenKind.LeftBrace)
                {
                    var constKw = LookaheadConsume();
                    var openBrace = LookaheadConsume();
                    int depth = 1;
                    while (depth > 0 && LookaheadCurrentToken.Kind is not TokenKind.EndToken)
                    {
                        var tok = LookaheadConsume();
                        if (tok.Kind is TokenKind.LeftBrace) depth++;
                        else if (tok.Kind is TokenKind.RightBrace) depth--;
                    }
                    var emptyBlock = new BlockExpression(openBrace, [], null, new Token(openBrace.Source, default, TokenKind.RightBrace, [], []));
                    defaultType = new ConstGenericArgument(new ConstExpression(constKw, emptyBlock));
                }
                else if (kind is not GenericParameterKind.Type &&
                         (IsLiteralTokenKind(LookaheadCurrentToken.Kind) ||
                          LookaheadCurrentToken.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False))
                {
                    defaultType = new LiteralGenericArgument(new LiteralExpression(LookaheadConsume()));
                }
                else
                {
                    var (dt, ok, _) = LookaheadParseTypeSyntax();
                    if (!ok)
                        return (new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators), false);
                    defaultType = dt;
                }
            }

            nodesAndSeparators.Add(new GenericParameterSyntax(identifier, ellipsis, colon, valueKindToken, kind, equals, defaultType, constantType: constantType));

            if (LookaheadCurrentToken.Kind is TokenKind.Comma)
            {
                nodesAndSeparators.Add(LookaheadConsume());
            }
            else
                break;
        }

        return (new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators), true);
    }

    /// <summary> Checks whether a bracketed construct at statement or top-level position looks like an attribute list rather than an expression. </summary>
    private bool LooksLikeAttributeListInStatement()
    {
        if (CurrentToken.Kind is not TokenKind.LeftBracket)
            return false;

        int index = current;

        while (index < tokenLength && TokenAt(index).Kind is TokenKind.LeftBracket)
        {
            int depth = 0;
            int braceDepth = 0;
            bool foundClose = false;

            while (index < tokenLength)
            {
                var kind = TokenAt(index).Kind;
                if (kind is TokenKind.LeftBracket)
                {
                    depth++;
                }
                else if (kind is TokenKind.RightBracket)
                {
                    depth--;
                    if (depth == 0)
                    {
                        index++;
                        foundClose = true;
                        break;
                    }
                }
                else if (kind is TokenKind.LeftBrace)
                {
                    braceDepth++;
                }
                else if (kind is TokenKind.RightBrace)
                {
                    if (braceDepth > 0)
                        braceDepth--;
                }
                else if (kind is TokenKind.Semicolon && braceDepth == 0)
                {
                    break;
                }
                else if (kind is TokenKind.EndToken)
                {
                    break;
                }

                index++;
            }

            if (!foundClose)
                return false;
        }

        if (index >= tokenLength)
            return false;

        var nextToken = TokenAt(index);

        if (nextToken.Kind is TokenKind.Identifier && nextToken.MatchingKind is not MatchingKeywordKind.As and not MatchingKeywordKind.With)
            return true;

        if (nextToken.Kind is TokenKind.LeftBrace)
            return true;

        return false;
    }
}