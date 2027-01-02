using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Maho.Text;

namespace Maho.Syntax;

internal sealed partial class Parser
{
    /// <summary> Parses an expression. </summary>
    /// <returns> The expression node. </returns>
    private Expression ParseExpression(int minBindingPower = 0, bool stopAfterBlock = false)
    {
        Expression left;

        // NUD: prefix operators or primary
        var (kind, length) = GetCombinedOperatorData();

        if (length > 0 && kind is TokenKind.DotDot or TokenKind.DotDotEquals)
        {
            left = ParsePrefixRangeExpression();
        }
        else if (length > 0 && operatorTable.TryGetValue(kind, out var prefixEntry) && prefixEntry.IsPrefix)
        {
            // consume the prefix operator (combined)
            var opToken = ConsumeOperator();
            Token? mutToken = null;
            Token? outToken = null;
            if (opToken.Kind is TokenKind.Ampersand)
            {
                if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut)
                    mutToken = Consume();
                else if (CurrentToken.MatchingKind is MatchingKeywordKind.Out)
                    outToken = Consume();
            }
            int rbp = prefixEntry.PrefixBindingPower;
            var right = ParseExpectedExpression(anchor: MissingTokenAnchor.AfterPrevious, minBindingPower: rbp);
            left = opToken.Kind is TokenKind.Caret
                ? new FromEndExpression(opToken, right)
                : new UnaryExpression(opToken, right, UnaryPosition.Prefix, mutToken, outToken);
        }
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Out && CanStartOutUnaryExpression())
        {
            var outToken = Consume();
            int rbp = operatorTable.TryGetValue(TokenKind.Ampersand, out var ampEntry) ? ampEntry.PrefixBindingPower : 14;
            var right = ParseExpectedExpression(anchor: MissingTokenAnchor.AfterPrevious, minBindingPower: rbp);
            left = new UnaryExpression(outToken, right, UnaryPosition.Prefix, outToken: outToken);
        }
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Ref && CanStartRefUnaryExpression())
        {
            var refToken = Consume();
            Token? mutToken = CurrentToken.MatchingKind is MatchingKeywordKind.Mut ? Consume() : null;
            int rbp = operatorTable.TryGetValue(TokenKind.Ampersand, out var ampEntry) ? ampEntry.PrefixBindingPower : 14;
            var right = ParseExpectedExpression(anchor: MissingTokenAnchor.AfterPrevious, minBindingPower: rbp);
            left = new UnaryExpression(refToken, right, UnaryPosition.Prefix, mutToken);
        }
        else
        {
            left = ParsePrimaryExpression(stopAfterBlock);
            if (stopAfterBlock && EndsWithBlock(left))
                return left;
        }

        return ParseExpressionContinuation(left, minBindingPower);
    }

    /// <summary> Checks whether the current token can begin the end operand of a range expression. </summary>
    private bool CanStartRangeOperand() => CanStartRangeOperandAt(0);

    /// <summary> Checks whether the token at <paramref name="offset"/> from the current token can begin a range operand. </summary>
    private bool CanStartRangeOperandAt(int offset)
    {
        if (offset == 0 && GetCombinedOperatorData().Kind is TokenKind.DotDot or TokenKind.DotDotEquals or TokenKind.DotDotDot)
            return false;

        var tok = offset == 0 ? CurrentToken : Peek(offset);
        return tok.Kind switch
        {
            TokenKind.Integer or TokenKind.Float or TokenKind.Char or TokenKind.String
                or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedChar or TokenKind.SuffixedString
                or TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace or TokenKind.LessThanSign
                or TokenKind.Dollar or TokenKind.Caret or TokenKind.Plus or TokenKind.Minus
                or TokenKind.Asterisk or TokenKind.Ampersand or TokenKind.ExclamationMark
                or TokenKind.Tilde => true,
            TokenKind.Identifier => tok.MatchingKind is not MatchingKeywordKind.Else
                and not MatchingKeywordKind.Catch and not MatchingKeywordKind.Finally
                and not MatchingKeywordKind.Where and not MatchingKeywordKind.In and not MatchingKeywordKind.Is,
            _ => false
        };
    }

    /// <summary> Parses a prefix range expression (<c>..</c>, <c>..end</c>, <c>..=end</c>, <c>..end..step</c>, <c>..=end..step</c>). </summary>
    private RangeExpression ParsePrefixRangeExpression()
    {
        var dotDot = ConsumeOperator();
        bool isInclusive = dotDot.Kind is TokenKind.DotDotEquals;
        if (!isInclusive && !CanStartRangeOperand())
            return new RangeExpression(start: null, dotDot, end: null, isInclusive: false);

        string context = isInclusive ? "after '..='" : "after '..'";
        var end = ParseExpectedExpression(context: context, anchor: MissingTokenAnchor.AfterPrevious, minBindingPower: 43);
        return ParseOptionalRangeStep(start: null, dotDot, end, isInclusive);
    }

    /// <summary> Parses an infix, open-end, checked open-end (<c>start..^</c>, <c>start..=^</c>), or stepping range continuation after a parsed lower bound. </summary>
    private RangeExpression ParseRangeContinuation(Expression start)
    {
        var dotDot = ConsumeOperator();
        bool isInclusive = dotDot.Kind is TokenKind.DotDotEquals;
        if (CurrentToken.Kind is TokenKind.Caret && !CanStartRangeOperandAt(1))
        {
            var checkedCaret = ConsumeOperator();
            return new RangeExpression(start, dotDot, end: null, isInclusive, checkedEndToken: checkedCaret);
        }
        if (!isInclusive && !CanStartRangeOperand())
            return new RangeExpression(start, dotDot, end: null, isInclusive: false);

        string context = isInclusive ? "after '..='" : "after '..'";
        var end = ParseExpectedExpression(context: context, anchor: MissingTokenAnchor.AfterPrevious, minBindingPower: 43);
        return ParseOptionalRangeStep(start, dotDot, end, isInclusive);
    }

    /// <summary> Parses an optional unparenthesized <c>..step</c> (unchecked) or <c>..=step</c> (checked) clause, rejecting extra range operators (<c>a..b..c..d</c>). </summary>
    private RangeExpression ParseOptionalRangeStep(Expression? start, Token dotDot, Expression end, bool isInclusive)
    {
        var (nextKind, _) = GetCombinedOperatorData();
        if (nextKind is not (TokenKind.DotDot or TokenKind.DotDotEquals))
            return new RangeExpression(start, dotDot, end, isInclusive);

        var stepDotDot = ConsumeOperator();
        string stepContext = nextKind is TokenKind.DotDotEquals
            ? "after '..=' for checked range step"
            : "after '..' for range step";
        var step = ParseExpectedExpression(context: stepContext, anchor: MissingTokenAnchor.AfterPrevious, minBindingPower: 43);

        var (extraKind, _) = GetCombinedOperatorData();
        if (extraKind is TokenKind.DotDot or TokenKind.DotDotEquals)
        {
            var extraOp = ConsumeOperator();
            diagnostics.ReportUnexpectedToken(extraOp.Span, GetTokenDisplay(extraOp), extraOp.Source);
        }

        return new RangeExpression(start, dotDot, end, isInclusive, stepDotDot, step);
    }

    /// <summary> Returns whether <c>ref</c> at the current expression position starts a prefix <c>ref [mut] expr</c> unary operation. </summary>
    private bool CanStartRefUnaryExpression()
    {
        var next = Peek();
        var target = next.MatchingKind is MatchingKeywordKind.Mut ? Peek(2) : next;
        return target.Kind is TokenKind.Identifier or TokenKind.LeftParen or TokenKind.LeftBracket or
            TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char or
            TokenKind.Ampersand or TokenKind.Asterisk or TokenKind.Minus or TokenKind.Plus or
            TokenKind.ExclamationMark or TokenKind.Tilde;
    }

    /// <summary> Continues a parsed expression with postfix and infix operators. </summary>
    private Expression ParseExpressionContinuation(Expression left, int minBindingPower = 0)
    {
        while (true)
        {
            if (CurrentToken.Kind is TokenKind.LeftParen)
            {
                var leftParen = Consume();
                var arguments = ParseExpressionArgumentList();
                var rightParen = ExpectToken(TokenKind.RightParen, "')'", "to close the argument list");

                left = new CallExpression(left, leftParen, arguments, rightParen);
                continue;
            }
            else if (CurrentToken.Kind is TokenKind.LeftBracket)
            {
                var leftBracket = Consume();
                var indices = ParseExpressionList(TokenKind.RightBracket);
                var rightBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close the index expression");

                left = new IndexExpression(left, leftBracket, indices, rightBracket);
                continue;
            }
            else if (CurrentToken.Kind is TokenKind.Dot && Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot && Peek(3).Kind is TokenKind.LeftBracket)
            {
                var dot1 = Consume();
                var dot2 = Consume();
                var dot3 = Consume();
                var openBracket = Consume();
                var indexExpr = ParseExpectedExpression("for the pack index", MissingTokenAnchor.AfterPrevious);
                var closeBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close pack index");
                left = new PackIndexExpression(left, [dot1, dot2, dot3], openBracket, indexExpr, closeBracket);
                continue;
            }
            else if (CurrentToken.Kind is TokenKind.Dot &&
                     GetCombinedOperatorData().Kind is not (TokenKind.DotDot or TokenKind.DotDotEquals or TokenKind.DotDotDot))
            {
                var dot = Consume();
                if (CurrentToken.Kind is TokenKind.LessThanSign)
                {
                    var lt = Consume();
                    if (CurrentToken.MatchingKind is MatchingKeywordKind.Extension)
                    {
                        var extKw = Consume();
                        var namespaces = new List<NamedSyntax>();
                        while (CurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
                        {
                            namespaces.Add(ParseNamedSyntax(allowQualified: true, allowGenericName: false));
                            if (CurrentToken.Kind is TokenKind.Comma)
                                Consume();
                            else
                                break;
                        }
                        var gt = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close '.<extension ...>' qualification");
                        left = new ExtensionQualifiedExpression(left, dot, lt, extKw, namespaces, gt);
                        continue;
                    }
                    var targetType = ParseTypeSyntax();
                    ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close '.<Type>' expression");
                    left = new AsExpression(left, dot, targetType);
                    continue;
                }

                var identifier = ExpectIdentifierToken("after '.'");
                if (TryParseOptionalExpressionGenerics(out var colonColon, out var lessThan, out var genericArguments, out var greaterThan))
                    left = new MemberAccessExpression(left, dot, identifier, colonColon, lessThan, genericArguments, greaterThan);
                else
                    left = new MemberAccessExpression(left, dot, identifier);

                continue;
            }
            else if (left is GenericNameExpression or GenericIndexExpression or MemberAccessExpression or IndexExpression or CallExpression or TupleExpression or ParenthesizedExpression or PackIndexExpression &&
                     TryParseOptionalExpressionGenerics(out var genColonColon, out var genLessThan, out var genArgs, out var genGreaterThan))
            {
                left = new GenericIndexExpression(left, genColonColon, genLessThan!, genArgs!.Value, genGreaterThan!);
                continue;
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.As)
            {
                const int asBindingPower = 45;

                if (asBindingPower < minBindingPower)
                    break;

                var asKeyword = Consume();
                var targetType = ParseTypeSyntax();
                left = new AsExpression(left, asKeyword, targetType);

                continue;
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Is)
            {
                const int isBindingPower = 45;

                if (isBindingPower < minBindingPower)
                    break;

                var isKeyword = Consume();
                var targetType = ParseTypeSyntax();
                Token? binding = null;
                if (CurrentToken.Kind is TokenKind.Identifier &&
                    CanBeDeclaredIdentifier(CurrentToken.MatchingKind) &&
                    CurrentToken.MatchingKind is not (MatchingKeywordKind.Else or MatchingKeywordKind.As or MatchingKeywordKind.Is
                        or MatchingKeywordKind.In or MatchingKeywordKind.Out or MatchingKeywordKind.Where
                        or MatchingKeywordKind.Mut or MatchingKeywordKind.With))
                {
                    binding = Consume();
                }
                left = new IsExpression(left, isKeyword, targetType, binding);

                continue;
            }
            else if (CurrentToken.Kind is TokenKind.LeftBrace && left is MemberAccessExpression or IdentifierNameExpression or ScopeResolutionExpression && LooksLikeTypeInitializer())
            {
                var initializer = ParseTypeInitializer();
                left = new VariantCreationExpression(left, initializer);
                continue;
            }

            var (kind, length) = GetCombinedOperatorData();

            if (kind is TokenKind.MinusGreaterThan)
            {
                if (90 < minBindingPower)
                    break;
                
                var arrow = ConsumeOperator();
                while (IsMinusGreaterThan())
                {
                    var nextArrow = ConsumeOperator();
                    left = new MemberAccessExpression(left, arrow, nextArrow);
                    arrow = nextArrow;
                }

                var identifier = ExpectIdentifierToken("after '->'");
                if (TryParseOptionalExpressionGenerics(out var colonColon, out var lessThan, out var genericArguments, out var greaterThan))
                    left = new MemberAccessExpression(left, arrow, identifier, colonColon, lessThan, genericArguments, greaterThan);
                else
                    left = new MemberAccessExpression(left, arrow, identifier);
                continue;
            }

            if (kind is TokenKind.DotDot or TokenKind.DotDotEquals)
            {
                if (42 < minBindingPower)
                    break;

                left = ParseRangeContinuation(left);
                continue;
            }

            if (length == 0)
                break; // no operator here

            if (!operatorTable.TryGetValue(kind, out var entry))
                break; // operator not in table -> stop (lexer may produce non-op tokens)

            // If postfix possible, prefer it
            if (entry.IsPostfix)
            {
                int lbp = entry.LeftBindingPower;

                if (lbp < minBindingPower)
                    break;

                // consume combined operator
                var opToken = ConsumeOperator();
                left = new UnaryExpression(opToken, left, UnaryPosition.Postfix);

                continue; // allow chaining
            }

            // If infix possible, handle it
            if (entry.IsInfix)
            {
                int lbp = entry.LeftBindingPower;
                if (lbp < minBindingPower)
                    break;

                // consume combined operator
                var opTok = ConsumeOperator();
                int rbp = entry.RightBindingPower;
                bool isAssignmentOp = opTok.Kind is TokenKind.Equals or TokenKind.PlusEquals or TokenKind.MinusEquals
                    or TokenKind.AsteriskEquals or TokenKind.ForwardSlashEquals or TokenKind.PercentageEquals
                    or TokenKind.AmpersandEquals or TokenKind.VerticalBarEquals or TokenKind.CaretEquals
                    or TokenKind.LessThanLessThanEquals or TokenKind.GreaterThanGreaterThanEquals;
                string? context = isAssignmentOp
                    ? $"after '{opTok.Value}' in the assignment expression"
                    : $"after '{opTok.Value}' in the binary expression";
                var right = ParseExpectedExpression(context: context, anchor: MissingTokenAnchor.AfterPrevious, minBindingPower: rbp);

                if (isAssignmentOp)
                    left = new AssignmentExpression(left, opTok, right);
                else
                    left = new BinaryExpression(left, opTok, right);

                continue;
            }

            break;
        }

        return left;
    }

    /// <summary> Checks whether the current token sequence starts a lambda expression (<c>x =&gt; ...</c> or <c>(...) [-&gt; T] =&gt; ...</c>). </summary>
    private bool LooksLikeLambda()
    {
        if (inMatchGuard)
            return false;

        if (CurrentToken.Kind is TokenKind.Identifier &&
            CanBeDeclaredIdentifier(CurrentToken.MatchingKind) &&
            Peek().Kind is TokenKind.Equals && Peek(2).Kind is TokenKind.GreaterThanSign)
            return true;

        if (CurrentToken.Kind is not TokenKind.LeftParen)
            return false;

        int probe = current + 1;
        int depth = 1;

        while (probe < tokenLength && depth > 0)
        {
            if (TokenAt(probe).Kind is TokenKind.LeftParen)
                depth++;
            else if (TokenAt(probe).Kind is TokenKind.RightParen)
                depth--;

            probe++;
        }

        if (depth != 0 || probe >= tokenLength)
            return false;

        bool IsProbeEqualsGreaterThan(int idx) =>
            idx + 1 < tokenLength && TokenAt(idx).Kind is TokenKind.Equals && TokenAt(idx + 1).Kind is TokenKind.GreaterThanSign;

        bool IsProbeMinusGreaterThan(int idx) =>
            idx + 1 < tokenLength && TokenAt(idx).Kind is TokenKind.Minus && TokenAt(idx + 1).Kind is TokenKind.GreaterThanSign;

        if (IsProbeEqualsGreaterThan(probe))
            return true;

        if (IsProbeMinusGreaterThan(probe))
        {
            int arrowProbe = probe + 2;
            while (arrowProbe < tokenLength && TokenAt(arrowProbe).Kind is not TokenKind.Semicolon and not TokenKind.RightBrace and not TokenKind.EndToken)
            {
                if (IsProbeEqualsGreaterThan(arrowProbe))
                    return true;
                arrowProbe++;
            }
        }

        return false;
    }

    /// <summary> Parses a lambda expression with single-identifier or parenthesized parameters, optional return type, and expression or block body. </summary>
    private LambdaExpression ParseLambdaExpression()
    {
        var parameters = new List<LambdaParameterSyntax>();
        Token? arrowToken = null;
        TypeSyntax? returnType = null;

        if (CurrentToken.Kind is TokenKind.Identifier &&
            CanBeDeclaredIdentifier(CurrentToken.MatchingKind) &&
            Peek().Kind is TokenKind.Equals && Peek(2).Kind is TokenKind.GreaterThanSign)
        {
            var ident = ParseNamedSyntax(validateDeclarationName: true);
            parameters.Add(new LambdaParameterSyntax(ident, null));
        }
        else
        {
            ExpectToken(TokenKind.LeftParen, "'('", "in lambda expression");

            while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
            {
                var paramIdent = ParseNamedSyntax(validateDeclarationName: true);
                Token? colonToken = null;
                TypeSyntax? paramType = null;

                if (CurrentToken.Kind is TokenKind.Colon)
                {
                    colonToken = Consume();
                    paramType = ParseTypeSyntax();
                }

                parameters.Add(new LambdaParameterSyntax(paramIdent, paramType, colonToken));

                if (CurrentToken.Kind is TokenKind.Comma)
                    Consume();
                else
                    break;
            }

            ExpectToken(TokenKind.RightParen, "')'", "to close lambda parameters");

            if (IsMinusGreaterThan())
            {
                arrowToken = ConsumeOperator();
                returnType = ParseTypeSyntax();
            }
        }

        var equalsGreaterThanToken = ConsumeArrow();

        Expression body;
        if (CurrentToken.Kind is TokenKind.LeftBrace)
        {
            var (openBrace, locals, finalExpression, closeBrace) = ParseBlock(allowFinalExpression: false);
            body = new BlockExpression(openBrace, locals, finalExpression, closeBrace);
        }
        else
        {
            body = ParseExpression();
        }

        return new LambdaExpression(parameters, arrowToken, returnType, equalsGreaterThanToken, body);
    }

    /// <summary> Parses a primary expression without operator involvement. </summary>
    /// <returns> The primary expression node. </returns>
    private Expression ParsePrimaryExpression(bool allowTrailingElseSemicolon = false)
    {
        if (LooksLikeLambda())
            return ParseLambdaExpression();

        return CurrentToken.Kind switch
        {
            TokenKind.Dollar => ParseMacroInvocationExpression(),
            TokenKind.LeftParen => LooksLikeParenthesizedAwaitNew() ? ParseParenthesizedAwaitNewExpression() : ParseParenthesizedOrTupleExpression(),
            TokenKind.LeftBrace => ParseBlockExpression(),
            TokenKind.LeftBracket => ParseCollectionExpression(),
            TokenKind.LessThanSign => ParseTypeOrTypeAsExpression(),
            TokenKind.Identifier => CurrentToken.MatchingKind switch
            {
                MatchingKeywordKind.New => ParseObjectCreationExpression(),
                MatchingKeywordKind.If => ParseIfExpression(allowTrailingElseSemicolon: allowTrailingElseSemicolon),
                MatchingKeywordKind.While => ParseWhileExpression(),
                MatchingKeywordKind.For => ParseForExpression(),
                MatchingKeywordKind.Await => new AwaitExpression(Consume(), ParseExpectedExpression("after 'await'", MissingTokenAnchor.AfterPrevious, minBindingPower: 110)),
                MatchingKeywordKind.Match => ParseMatchExpression(),
                MatchingKeywordKind.Try => ParseTryExpression(),
                MatchingKeywordKind.Const when Peek().Kind is TokenKind.LeftBrace => ParseConstExpression(),
                MatchingKeywordKind.Const when Peek().MatchingKind is MatchingKeywordKind.If => ParseIfExpression(Consume(), allowTrailingElseSemicolon),
                MatchingKeywordKind.Const when Peek().MatchingKind is MatchingKeywordKind.For => ParseForExpression(Consume()),
                MatchingKeywordKind.Unsafe when Peek().Kind is TokenKind.LeftBrace => ParseModifiedBlockExpression(),
                MatchingKeywordKind.Nameof when Peek().Kind is TokenKind.LeftParen => ParseNameofExpression(),
                MatchingKeywordKind.Default => ParseDefaultExpression(),
                MatchingKeywordKind.Self => new SelfExpression(Consume()),
                MatchingKeywordKind.True or MatchingKeywordKind.False => ParseLiteralExpression(),
                _ => ParsePrimaryIdentifierOrScopedExpression()
            },
            TokenKind.Integer or TokenKind.Float or TokenKind.Char or TokenKind.String
                or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedChar or TokenKind.SuffixedString => ParseLiteralExpression(),
            _ => CreateMissingExpression()
        };
    }

    /// <summary> Parses a <c>nameof(expr)</c> expression. </summary>
    private NameofExpression ParseNameofExpression()
    {
        var keyword = Consume();
        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after 'nameof'");
        var argument = ParseExpression();
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close 'nameof' expression");
        return new NameofExpression(keyword, openParen, argument, closeParen);
    }

    /// <summary> Parses a <c>default</c> or <c>default(Type)</c> expression. </summary>
    private DefaultExpression ParseDefaultExpression()
    {
        var keyword = Consume();
        if (CurrentToken.Kind is TokenKind.LeftParen)
        {
            var openParen = Consume();
            var explicitType = ParseTypeSyntax();
            var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close 'default(Type)' expression");
            return new DefaultExpression(keyword, openParen, explicitType, closeParen);
        }

        return new DefaultExpression(keyword);
    }

    /// <summary> Parses a <c>&lt;Type&gt;</c> or <c>&lt;Type as Trait&gt;</c> type expression. </summary>
    private Expression ParseTypeOrTypeAsExpression()
    {
        var lessThan = Consume();
        var targetType = ParseTypeSyntax();
        if (CurrentToken.MatchingKind is MatchingKeywordKind.As)
        {
            var asKeyword = Consume();
            var traitType = ParseTypeSyntax();
            var greaterThan = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close '<Type as Trait>' expression");
            return new TypeAsExpression(lessThan, targetType, asKeyword, traitType, greaterThan);
        }

        var closeGreaterThan = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close '<Type>' expression");
        return new TypeExpression(lessThan, targetType, closeGreaterThan);
    }

    /// <summary> Parses a literal expression. </summary>
    /// <returns> The literal expression node. </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private LiteralExpression ParseLiteralExpression()
    {
        var token = Consume();
        if (token.HasSuffix)
            containsMacroSyntax = true;
        return new LiteralExpression(token);
    }

    /// <summary> Checks whether a <c>::</c> scope operator (either combined or adjacent colons without trivia) appears at <paramref name="offset"/>. </summary>
    private bool LooksLikeColonColonAt(int offset = 0)
    {
        var first = Peek(offset);
        if (first.Kind is TokenKind.ColonColon)
            return true;

        var second = Peek(offset + 1);
        return first.Kind is TokenKind.Colon &&
               second.Kind is TokenKind.Colon &&
               first.Span.End == second.Span.Start &&
               !first.HasTrailingTrivia &&
               !second.HasLeadingTrivia;
    }

    /// <summary> Checks whether the current position starts a turbofish generic argument clause (<c>::&lt;</c>). </summary>
    private bool LooksLikeTurbofish()
    {
        if (!LooksLikeColonColonAt(0))
            return false;

        int afterColon = CurrentToken.Kind is TokenKind.ColonColon ? 1 : 2;
        return Peek(afterColon).Kind is TokenKind.LessThanSign;
    }

    /// <summary> Consumes a <c>::</c> operator, merging two adjacent colon tokens if needed. </summary>
    private Token ConsumeColonColon()
    {
        if (CurrentToken.Kind is TokenKind.ColonColon)
            return Consume();

        var first = Consume();
        var second = Consume();
        return Token.CreateMerged(text, new TextSpan(first.Span.Start, second.Span.End - first.Span.Start), TokenKind.ColonColon, first, second);
    }

    /// <summary> Parses an identifier expression or a <c>qualifier::member</c> scope-resolution expression. </summary>
    private Expression ParsePrimaryIdentifierOrScopedExpression()
    {
        if ((CurrentToken.MatchingKind is MatchingKeywordKind.Global || CurrentToken.Kind is TokenKind.Identifier) &&
            LooksLikeColonColonAt(1))
        {
            int afterColon = Peek(1).Kind is TokenKind.ColonColon ? 2 : 3;
            if (Peek(afterColon).Kind is not TokenKind.LessThanSign)
            {
                var qualifier = Consume();
                var colonColon = ConsumeColonColon();
                NamedExpression member = CurrentToken.Kind is TokenKind.Identifier
                    ? ParseNamedExpression()
                    : new IdentifierNameExpression(ExpectIdentifierToken("after '::'"));
                return new ScopeResolutionExpression(qualifier, colonColon, member);
            }
        }

        return ParseNamedExpression();
    }

    /// <summary> Parses a simple identifier or generic name expression. </summary>
    private NamedExpression ParseNamedExpression()
    {
        var identifier = Consume();

        if (TryParseOptionalExpressionGenerics(out var colonColon, out var lessThan, out var genericArguments, out var greaterThan))
        {
            return colonColon is not null
                ? new GenericNameExpression(identifier, colonColon, lessThan!, genericArguments!.Value, greaterThan!)
                : new GenericNameExpression(identifier, lessThan!, genericArguments!.Value, greaterThan!);
        }

        return new IdentifierNameExpression(identifier);
    }

    /// <summary> Attempts to parse optional turbofish (<c>::&lt;...&gt;</c>) or disambiguated expression generic arguments. </summary>
    private bool TryParseOptionalExpressionGenerics(
        out Token? colonColon,
        out Token? lessThan,
        out SeparatedSyntaxList<TypeSyntax>? genericArguments,
        out Token? greaterThan)
    {
        if (LooksLikeTurbofish())
        {
            colonColon = ConsumeColonColon();
            (lessThan, var args, greaterThan) = ParseGenerics();
            genericArguments = args;
            return true;
        }

        if (CurrentToken.Kind is TokenKind.LessThanSign && LooksLikeExpressionGenerics().ShouldParseAsGenerics)
        {
            colonColon = null;
            (lessThan, var args, greaterThan) = ParseGenerics();
            genericArguments = args;
            return true;
        }

        colonColon = null;
        lessThan = null;
        genericArguments = null;
        greaterThan = null;
        return false;
    }

    /// <summary> Parses a parenthesized expression or a tuple expression (<c>()</c>, <c>(a, b, ...)</c>). </summary>
    private Expression ParseParenthesizedOrTupleExpression()
    {
        var openParen = Consume(); // consume '('

        if (CurrentToken.Kind is TokenKind.RightParen)
        {
            var closeParen = Consume();
            return new TupleExpression(openParen, new SeparatedSyntaxList<Expression>([]), closeParen);
        }

        var firstExpr = ParseExpectedExpression("inside parentheses", MissingTokenAnchor.AfterPrevious);

        if (CurrentToken.Kind is TokenKind.Comma)
        {
            var nodesAndSeparators = new List<SyntaxNode> { firstExpr, Consume() };

            while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
            {
                var nextExpr = ParseExpectedExpression("in the tuple expression", MissingTokenAnchor.AfterPrevious);
                nodesAndSeparators.Add(nextExpr);

                if (CurrentToken.Kind is TokenKind.Comma)
                {
                    nodesAndSeparators.Add(Consume());
                }
                else
                    break;
            }

            var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the tuple expression");
            return new TupleExpression(openParen, new SeparatedSyntaxList<Expression>(nodesAndSeparators), closeParen);
        }

        var rightParen = ExpectToken(TokenKind.RightParen, "')'", "to close the parenthesized expression");
        return new ParenthesizedExpression(openParen, firstExpr, rightParen);
    }

    /// <summary> Parses an <c>if</c> (or <c>const if</c>) expression with an optional <c>else</c> branch. </summary>
    private IfExpression ParseIfExpression(Token? constKeyword = null, bool allowTrailingElseSemicolon = false)
    {
        var ifKeyword = Consume();
        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after 'if'");
        var (declaration, semicolon, condition) = ParseConditionalHeader("if");
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the 'if' condition");
        var thenExpression = ParseEmbeddedStatementOrExpression("for the 'if' then-expression");

        ElseExpression? elseExpression = null;

        if (CurrentToken.Kind == TokenKind.Semicolon && Peek().MatchingKind is MatchingKeywordKind.Else)
        {
            var thenSemicolon = Consume();
            thenExpression = WrapStatementInSyntheticBlock(
                new LocalExpressionStatement(thenExpression, thenSemicolon, isFinalExpression: false));
        }

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Else)
        {
            var elseKeyword = Consume();
            var elseExpr = ParseEmbeddedStatementOrExpression("for the 'else' expression");
            if (allowTrailingElseSemicolon &&
                thenExpression is BlockExpression { FinalExpression: null } &&
                elseExpr is not (BlockExpression or IfExpression) &&
                CurrentToken.Kind == TokenKind.Semicolon)
            {
                var elseSemicolon = Consume();
                elseExpr = WrapStatementInSyntheticBlock(
                    new LocalExpressionStatement(elseExpr, elseSemicolon, isFinalExpression: false));
            }
            elseExpression = new ElseExpression(elseKeyword, elseExpr);
        }

        return new IfExpression(ifKeyword, openParen, declaration, semicolon, condition, closeParen, thenExpression, elseExpression, constKeyword);
    }

    /// <summary> Parses a <c>while</c> loop expression. </summary>
    private WhileExpression ParseWhileExpression()
    {
        var whileKeyword = Consume();
        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after 'while'");
        var (declaration, semicolon, condition) = ParseConditionalHeader("while");
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the 'while' condition");
        var body = ParseEmbeddedStatementOrExpression("for the 'while' body");
        return new WhileExpression(whileKeyword, openParen, declaration, semicolon, condition, closeParen, body);
    }

    /// <summary> Parses a <c>for (... in ...)</c>, <c>for await (... in ...)</c>, or <c>const for (... in ...)</c> loop expression. </summary>
    private ForExpression ParseForExpression(Token? constKeyword = null)
    {
        var forKeyword = Consume();
        Token? awaitKeyword = constKeyword is null && CurrentToken.MatchingKind is MatchingKeywordKind.Await
            ? Consume()
            : null;
        var openParen = ExpectToken(TokenKind.LeftParen, "'('", awaitKeyword is not null ? "after 'for await'" : "after 'for'");

        VariableDeclaration? declaration = null;
        Expression? variableExpr = null;

        if (LooksLikeForVariableDeclaration())
        {
            declaration = ParseVariableDeclaration(requireTypeOrInitializer: false);
        }
        else
        {
            variableExpr = ParseExpectedExpression("for loop variable", MissingTokenAnchor.AfterPrevious);
        }

        Token inKeyword;
        if (CurrentToken.MatchingKind is MatchingKeywordKind.In)
        {
            inKeyword = Consume();
        }
        else
        {
            diagnostics.ReportExpectedToken(CurrentToken.Span, "'in'", GetTokenDisplay(CurrentToken));
            inKeyword = CreateMissingToken();
        }

        var collection = ParseExpectedExpression("for loop collection", MissingTokenAnchor.AfterPrevious);
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the 'for' loop header");
        var body = ParseEmbeddedStatementOrExpression("for the 'for' loop body");

        return new ForExpression(forKeyword, openParen, declaration, variableExpr, inKeyword, collection, closeParen, body, constKeyword, awaitKeyword);
    }

    /// <summary> Parses a control-flow statement (<c>return</c>, <c>throw</c>, <c>yield</c>, <c>goto</c>) wrapped in a synthetic block, or falls back to an expected expression. </summary>
    private Expression ParseEmbeddedStatementOrExpression(string expectedContext, bool allowOmittedSemicolon = false)
    {
        if (CurrentToken.Kind is TokenKind.Identifier &&
            CurrentToken.MatchingKind is MatchingKeywordKind.Return or MatchingKeywordKind.Throw or MatchingKeywordKind.Yield or MatchingKeywordKind.Goto)
        {
            Local statement = CurrentToken.MatchingKind switch
            {
                MatchingKeywordKind.Return => ParseLocalReturnStatement(allowOmittedSemicolon),
                MatchingKeywordKind.Throw => ParseLocalThrowStatement(allowOmittedSemicolon),
                MatchingKeywordKind.Yield => ParseLocalYieldStatement(allowOmittedSemicolon),
                MatchingKeywordKind.Goto => ParseLocalGotoStatement(allowOmittedSemicolon),
                _ => ParseLocalStatement(StatementParseMode.Normal)
            };
            return WrapStatementInSyntheticBlock(statement);
        }

        return ParseExpectedExpression(expectedContext, MissingTokenAnchor.AfterPrevious, stopAfterBlock: true);
    }

    /// <summary> Wraps a single local statement in a synthetic brace-less <see cref="BlockExpression"/>. </summary>
    private BlockExpression WrapStatementInSyntheticBlock(Local statement)
    {
        var span = statement.GetSpan();
        int start = span?.Start ?? CurrentToken.Span.Start;
        int end = span?.End ?? start;
        var source = statement.GetSource() ?? text;
        return new BlockExpression(
            CreateMissingTokenAt(start, source),
            [statement],
            finalExpression: null,
            CreateMissingTokenAt(end, source));
    }

    /// <summary> Parses a brace-delimited block of local statements and an optional trailing expression. </summary>
    private (Token OpenBrace, IReadOnlyList<Local> Locals, Expression? FinalExpression, Token CloseBrace) ParseBlock(bool allowFinalExpression)
    {
        var openBrace = Consume();
        var locals = new List<Local>(4);
        Expression? finalExpression = null;

        switch (allowFinalExpression)
        {
            case true:
                while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
                {
                    var start = current;
                    var local = ParseLocal(StatementParseMode.AllowFinalExpression);

                    if (local is LocalExpressionStatement expressionStatement && expressionStatement.IsFinalExpression)
                    {
                        finalExpression = expressionStatement.Expression;
                        break;
                    }

                    locals.Add(local);
                    RecoverLocalIfStalled(start);
                }
                break;

            case false:
                while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
                {
                    var start = current;
                    var local = ParseLocal(StatementParseMode.Normal);
                    locals.Add(local);
                    RecoverLocalIfStalled(start);
                }
                break;
        }

        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the block");

        return (openBrace, locals, finalExpression, closeBrace);
    }

    /// <summary> Parses a brace-delimited <see cref="BlockExpression"/> allowing a final expression. </summary>
    private BlockExpression ParseBlockExpression()
    {
        var (openBrace, locals, finalExpression, closeBrace) = ParseBlock(allowFinalExpression: true);

        return new BlockExpression(openBrace, locals, finalExpression, closeBrace);
    }

    /// <summary> Parses a modified block expression such as <c>unsafe { ... }</c>. </summary>
    private BlockExpression ParseModifiedBlockExpression()
    {
        var modifier = Consume();
        var (openBrace, locals, finalExpression, closeBrace) = ParseBlock(allowFinalExpression: true);

        return new BlockExpression([], [modifier], openBrace, locals, finalExpression, closeBrace);
    }

    /// <summary> Parses a <c>const { ... }</c> compile-time expression block. </summary>
    private ConstExpression ParseConstExpression()
    {
        var constKeyword = Consume();
        var body = ParseBlockExpression();

        return new ConstExpression(constKeyword, body);
    }

    /// <summary> Parses a bracketed collection expression (<c>[...]</c>) and its trailing modifiers. </summary>
    private CollectionExpression ParseCollectionExpression()
    {
        var leftBracket = Consume();
        var expressions = ParseExpressionList(TokenKind.RightBracket);
        var rightBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close the collection expression");
        var modifiers = ParseCollectionExpressionModifiers();

        return new CollectionExpression(leftBracket, expressions, rightBracket, modifiers);
    }

    /// <summary> Parses a comma-separated list of expressions up to <paramref name="delimiter"/>, supporting <c>k: v</c> multi-term entries inside brackets. </summary>
    private SeparatedSyntaxList<Expression> ParseExpressionList(TokenKind delimiter)
    {
        List<SyntaxNode> nodesAndSeparators = [];

        while (CurrentToken.Kind != delimiter && CurrentToken.Kind is not TokenKind.EndToken)
        {
            if (CurrentToken.Kind is TokenKind.Semicolon)
                break;

            var firstExpr = ParseExpectedExpression("after ',' in the expression list", MissingTokenAnchor.AfterPrevious);
            Expression elemExpr = firstExpr;
            if (delimiter == TokenKind.RightBracket && CurrentToken.Kind is TokenKind.Colon)
            {
                List<SyntaxNode> termNodes = [firstExpr];
                while (CurrentToken.Kind is TokenKind.Colon)
                {
                    termNodes.Add(Consume());
                    termNodes.Add(ParseExpectedExpression("after ':' in collection element"));
                }
                elemExpr = new MultiTermExpression(new SeparatedSyntaxList<Expression>(termNodes));
            }

            nodesAndSeparators.Add(elemExpr);

            if (CurrentToken.Kind is TokenKind.Comma)
            {
                nodesAndSeparators.Add(Consume());
            }
            else
                break;
        }

        return new SeparatedSyntaxList<Expression>(nodesAndSeparators);
    }

    /// <summary> Parses a brace-enclosed type initializer (<c>{ ... }</c>). </summary>
    private TypeInitializer ParseTypeInitializer()
    {
        var leftBrace = Consume();
        var expressions = ParseExpressionList(TokenKind.RightBrace);
        var rightBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the type initializer");

        return new TypeInitializer(leftBrace, expressions, rightBrace);
    }

    /// <summary> Parses a <c>with { ... }</c> object initialization clause. </summary>
    private ObjectWithClause ParseObjectWithClause()
    {
        var withKeyword = Consume();
        var initializer = CurrentToken.Kind is TokenKind.LeftBrace
            ? ParseTypeInitializer()
            : new TypeInitializer(
                ExpectToken(TokenKind.LeftBrace, "'{'", "after 'with'"),
                new SeparatedSyntaxList<Expression>([]),
                ExpectToken(TokenKind.RightBrace, "'}'", "to close the with clause"));

        return new ObjectWithClause(withKeyword, initializer);
    }

    /// <summary> Parses trailing modifiers on a collection expression, such as <c>with (...)</c>. </summary>
    private IReadOnlyList<CollectionExpressionModifier> ParseCollectionExpressionModifiers()
    {
        List<CollectionExpressionModifier> modifiers = [];

        if (CurrentToken.MatchingKind is MatchingKeywordKind.With && Peek().Kind is TokenKind.LeftParen)
            modifiers.Add(ParseCollectionConstructorModifier());

        return modifiers;
    }

    /// <summary> Parses a <c>with (...)</c> constructor modifier on a collection expression. </summary>
    private CollectionConstructorModifier ParseCollectionConstructorModifier()
    {
        var withKeyword = Consume();
        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after 'with'");
        var arguments = ParseExpressionArgumentList();
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the collection constructor modifier");

        return new CollectionConstructorModifier(withKeyword, openParen, arguments, closeParen);
    }

    /// <summary> Checks whether the current tokens match <c>(await new)</c>. </summary>
    private bool LooksLikeParenthesizedAwaitNew() =>
        CurrentToken.Kind is TokenKind.LeftParen &&
        Peek(1).MatchingKind is MatchingKeywordKind.Await &&
        Peek(2).MatchingKind is MatchingKeywordKind.New &&
        Peek(3).Kind is TokenKind.RightParen;

    /// <summary> Parses <c>(await new) [await] T(...)</c> or <c>(await new) T;</c>. </summary>
    private ObjectCreationExpression ParseParenthesizedAwaitNewExpression()
    {
        Consume(); // '('
        var newAwaitKeyword = Consume(); // 'await'
        var newKeyword = Consume(); // 'new'
        Consume(); // ')'
        return ParseObjectCreationBody(newKeyword, newAwaitKeyword);
    }

    /// <summary> Parses a <c>new</c> object, initializer, uninitialized <c>new T;</c>, or array creation expression, including optional allocation arguments. </summary>
    private ObjectCreationExpression ParseObjectCreationExpression()
    {
        var keyword = Consume();
        return ParseObjectCreationBody(keyword, newAwaitKeyword: null);
    }

    private ObjectCreationExpression ParseObjectCreationBody(Token keyword, Token? newAwaitKeyword)
    {
        var kind = keyword.MatchingKind switch
        {
            MatchingKeywordKind.New => ObjectCreationKind.New,
            _ => throw new ArgumentOutOfRangeException(nameof(keyword), keyword.MatchingKind, "Unhandled object creation keyword.")
        };

        Token? allocOpenParen = null;
        SeparatedSyntaxList<Expression>? allocArguments = null;
        Token? allocCloseParen = null;

        if (LooksLikeAllocationArguments())
        {
            allocOpenParen = Consume();
            allocArguments = ParseExpressionArgumentList();
            allocCloseParen = ExpectToken(TokenKind.RightParen, "')'", "to close the allocation argument list");
        }

        Token? ctorAwaitKeyword = CurrentToken.MatchingKind is MatchingKeywordKind.Await
            ? Consume()
            : null;

        var type = ParseTypeSyntax();

        if (type is ModifiedType modified && CurrentToken.Kind is not TokenKind.LeftParen)
        {
            if (modified.Modifier is SliceTypeModifier sliceModifier)
            {
                var elementType = modified.Type;
                TypeInitializer? initializer = null;

                if (CurrentToken.Kind is TokenKind.LeftBrace)
                    initializer = ParseTypeInitializer();

                ObjectWithClause? withClause = null;

                if (CurrentToken.MatchingKind is MatchingKeywordKind.With && Peek().Kind is TokenKind.LeftBrace)
                    withClause = ParseObjectWithClause();

                return new ArrayCreationExpression(
                    keyword, kind, elementType, sliceModifier.LeftBracket, null, sliceModifier.RightBracket, initializer, withClause,
                    allocationOpenParen: allocOpenParen, allocationArguments: allocArguments, allocationCloseParen: allocCloseParen);
            }
            else if (modified.Modifier is ArrayTypeModifier arrayModifier)
            {
                var elementType = modified.Type;
                TypeInitializer? initializer = null;

                if (CurrentToken.Kind is TokenKind.LeftBrace)
                    initializer = ParseTypeInitializer();

                ObjectWithClause? withClause = null;

                if (CurrentToken.MatchingKind is MatchingKeywordKind.With && Peek().Kind is TokenKind.LeftBrace)
                    withClause = ParseObjectWithClause();

                return new ArrayCreationExpression(
                    keyword, kind, elementType, arrayModifier.LeftBracket, arrayModifier.Size, arrayModifier.RightBracket, initializer, withClause,
                    sizes: arrayModifier.Sizes,
                    allocationOpenParen: allocOpenParen, allocationArguments: allocArguments, allocationCloseParen: allocCloseParen);
            }
        }
        if (CurrentToken.Kind is TokenKind.LeftBrace)
        {
            var initializer = ParseTypeInitializer();
            return new ObjectInitializerExpression(
                keyword,
                kind,
                allocOpenParen,
                allocArguments,
                allocCloseParen,
                type,
                initializer);
        }

        if (ctorAwaitKeyword is null && CurrentToken.Kind is not TokenKind.LeftParen)
        {
            return new ConstructorCallExpression(
                keyword,
                kind,
                allocOpenParen,
                allocArguments,
                allocCloseParen,
                type,
                default!,
                new SeparatedSyntaxList<Expression>([]),
                default!,
                withClause: null,
                newAwaitKeyword: newAwaitKeyword,
                ctorAwaitKeyword: null,
                isUninit: true);
        }

        var openParen = ExpectToken(TokenKind.LeftParen, "'('", GetObjectCreationContext(keyword.MatchingKind));

        var arguments = ParseExpressionArgumentList();
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the argument list");
        ObjectWithClause? objectWithClause = null;

        if (CurrentToken.MatchingKind is MatchingKeywordKind.With && Peek().Kind is TokenKind.LeftBrace)
            objectWithClause = ParseObjectWithClause();

        return new ConstructorCallExpression(
            keyword,
            kind,
            allocOpenParen,
            allocArguments,
            allocCloseParen,
            type,
            openParen,
            arguments,
            closeParen,
            objectWithClause,
            newAwaitKeyword: newAwaitKeyword,
            ctorAwaitKeyword: ctorAwaitKeyword,
            isUninit: false);
    }

    /// <summary> Parses a comma-separated call or constructor argument list up to <c>)</c>. </summary>
    private SeparatedSyntaxList<Expression> ParseExpressionArgumentList()
    {
        if (CurrentToken.Kind is TokenKind.RightParen or TokenKind.EndToken or TokenKind.Semicolon)
            return new SeparatedSyntaxList<Expression>([]);

        List<SyntaxNode> nodesAndSeparators = new(3);

        while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
        {
            if (CurrentToken.Kind is TokenKind.Semicolon)
                break;

            nodesAndSeparators.Add(ParseArgumentExpression());

            if (CurrentToken.Kind is TokenKind.Comma)
            {
                nodesAndSeparators.Add(Consume());
            }
            else
                break;
        }

        return new SeparatedSyntaxList<Expression>(nodesAndSeparators);
    }

    /// <summary> Parses a positional or <c>name: value</c> named call argument, or inline <c>[&amp;]out let [mut] x[: T]</c>. </summary>
    private Expression ParseArgumentExpression()
    {
        if (CurrentToken.Kind is TokenKind.Identifier && Peek().Kind is TokenKind.Colon && Peek(2).Kind is not TokenKind.Colon)
        {
            var name = Consume();
            var colon = Consume();
            var value = ParseExpectedExpression("after ':' in the named argument", MissingTokenAnchor.AfterPrevious);

            return new NamedArgumentExpression(name, colon, value);
        }

        if ((CurrentToken.MatchingKind is MatchingKeywordKind.Out && Peek().MatchingKind is MatchingKeywordKind.Let) ||
            (CurrentToken.Kind is TokenKind.Ampersand && Peek().MatchingKind is MatchingKeywordKind.Out && Peek(2).MatchingKind is MatchingKeywordKind.Let))
        {
            Token? ampTok = CurrentToken.Kind is TokenKind.Ampersand ? Consume() : null;
            Token outTok = Consume();
            Token letTok = Consume();
            Token? mutTok = CurrentToken.MatchingKind is MatchingKeywordKind.Mut ? Consume() : null;
            Token ident = ExpectIdentifierToken("after 'out let'");
            Token? colonTok = null;
            TypeSyntax? explicitType = null;
            if (CurrentToken.Kind is TokenKind.Colon)
            {
                colonTok = Consume();
                explicitType = ParseTypeSyntax();
            }
            return new OutLetExpression(ampTok, outTok, letTok, mutTok, ident, colonTok, explicitType);
        }

        return ParseExpectedExpression("in the argument list", MissingTokenAnchor.AfterPrevious);
    }

    private bool CanStartOutUnaryExpression()
    {
        var next = Peek();
        if (next.Kind is not (TokenKind.Identifier or TokenKind.LeftParen or TokenKind.Asterisk))
            return false;
        return next.Span.GetStartLine(text) == CurrentToken.Span.GetStartLine(text);
    }

    /// <summary> Checks whether the upcoming <c>{</c> block looks like a <see cref="TypeInitializer"/> (<c>{}</c> or <c>{ field = ... }</c>). </summary>
    private bool LooksLikeTypeInitializer()
    {
        if (CurrentToken.Kind is not TokenKind.LeftBrace)
            return false;

        if (Peek().Kind is TokenKind.RightBrace)
            return true;

        if (Peek().Kind is TokenKind.Identifier && Peek(2).Kind is TokenKind.Equals)
            return true;

        return false;
    }

    /// <summary> Parses a <c>match (expr) { ... }</c> pattern-matching expression. </summary>
    private MatchExpression ParseMatchExpression()
    {
        var matchKeyword = Consume();
        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after 'match'");
        var expression = ParseExpectedExpression("for the match expression", MissingTokenAnchor.AfterPrevious);
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the match condition");
        var openBrace = ExpectToken(TokenKind.LeftBrace, "'{'", "to open the match body");

        var arms = new List<MatchArm>();

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            int armStart = current;
            var pattern = ParsePattern();
            Token? ifKw = null;
            Expression? guardExpr = null;
            if (CurrentToken.MatchingKind is MatchingKeywordKind.If)
            {
                ifKw = Consume();
                bool prevGuard = inMatchGuard;
                inMatchGuard = true;
                try
                {
                    guardExpr = ParseExpectedExpression("for the match guard condition", MissingTokenAnchor.AfterPrevious);
                }
                finally
                {
                    inMatchGuard = prevGuard;
                }
            }
            var arrowToken = ConsumeArrow();
            var armExpr = ParseEmbeddedStatementOrExpression("for the match arm body", allowOmittedSemicolon: true);
            Token? commaToken = null;

            if (CurrentToken.Kind is TokenKind.Comma)
            {
                commaToken = Consume();
            }
            else if (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
            {
                commaToken = ExpectToken(TokenKind.Comma, "','", "between match arms", MissingTokenAnchor.AfterPrevious);
            }

            arms.Add(new MatchArm(pattern, arrowToken, armExpr, commaToken, ifKw, guardExpr));

            if (current == armStart && CurrentToken.Kind is not TokenKind.EndToken)
                Consume();
        }

        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the match body");
        return new MatchExpression(matchKeyword, openParen, expression, closeParen, openBrace, arms, closeBrace);
    }

    /// <summary> Parses a <c>try { ... } catch (...) { ... } finally { ... }</c> expression, requiring at least one <c>catch</c> or <c>finally</c> clause. </summary>
    private TryExpression ParseTryExpression()
    {
        var tryKeyword = Consume();
        BlockExpression tryBlock;
        if (CurrentToken.Kind is TokenKind.LeftBrace)
        {
            tryBlock = ParseBlockExpression();
        }
        else
        {
            diagnostics.ReportExpectedToken(CurrentToken.Span, "'{'", GetTokenDisplay(CurrentToken), "after 'try'");
            tryBlock = new BlockExpression(CreateMissingToken(), Array.Empty<Local>(), null, CreateMissingToken());
        }

        var catchClauses = new List<CatchClause>();
        while (CurrentToken.MatchingKind is MatchingKeywordKind.Catch)
        {
            var catchKeyword = Consume();
            Token? openParen = null;
            Token? varId = null;
            Token? colonToken = null;
            TypeSyntax? type = null;
            Token? closeParen = null;

            if (CurrentToken.Kind is TokenKind.LeftParen)
            {
                openParen = Consume();
                bool isDiscardStart = CurrentToken.Kind is TokenKind.Identifier && CurrentToken.Span.Length == 1 &&
                    (CurrentToken.Source ?? text) is { } discardSrc &&
                    (uint)CurrentToken.Span.Start < (uint)discardSrc.Length &&
                    discardSrc[CurrentToken.Span.Start] == '_';

                if (CurrentToken.Kind is TokenKind.Identifier && Peek().Kind is TokenKind.Colon && !LooksLikeColonColonAt(1))
                {
                    varId = Consume();
                    colonToken = Consume();
                    type = ParseTypeSyntax();
                }
                else if (isDiscardStart)
                {
                    varId = Consume();
                }
                else
                {
                    type = ParseTypeSyntax();
                }
                closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close catch specification");
            }

            BlockExpression catchBlock;
            if (CurrentToken.Kind is TokenKind.LeftBrace)
            {
                catchBlock = ParseBlockExpression();
            }
            else
            {
                diagnostics.ReportExpectedToken(CurrentToken.Span, "'{'", GetTokenDisplay(CurrentToken), "for catch block");
                catchBlock = new BlockExpression(CreateMissingToken(), Array.Empty<Local>(), null, CreateMissingToken());
            }

            catchClauses.Add(new CatchClause(catchKeyword, openParen, type, varId, closeParen, catchBlock, colonToken));
        }

        FinallyClause? finallyClause = null;
        if (CurrentToken.MatchingKind is MatchingKeywordKind.Finally)
        {
            var finallyKeyword = Consume();
            BlockExpression finallyBlock;
            if (CurrentToken.Kind is TokenKind.LeftBrace)
            {
                finallyBlock = ParseBlockExpression();
            }
            else
            {
                diagnostics.ReportExpectedToken(CurrentToken.Span, "'{'", GetTokenDisplay(CurrentToken), "for finally block");
                finallyBlock = new BlockExpression(CreateMissingToken(), Array.Empty<Local>(), null, CreateMissingToken());
            }

            finallyClause = new FinallyClause(finallyKeyword, finallyBlock);
        }

        if (catchClauses.Count == 0 && finallyClause is null)
        {
            diagnostics.ReportExpectedToken(CurrentToken.Span, "'catch' or 'finally'", GetTokenDisplay(CurrentToken), "after 'try' block");
        }

        return new TryExpression(tryKeyword, tryBlock, catchClauses, finallyClause);
    }

    private bool IsContextualPatternKeyword(string kw) =>
        CurrentToken.Kind is TokenKind.Identifier &&
        !CurrentToken.IsEscapedIdentifier &&
        string.Equals(CurrentToken.Value, kw, System.StringComparison.Ordinal);

    /// <summary> Parses a pattern with combinator precedence: <c>not</c> &gt; <c>and</c> &gt; <c>or</c>. </summary>
    private PatternSyntax ParsePattern() => ParseOrPattern();

    private PatternSyntax ParseOrPattern()
    {
        var left = ParseAndPattern();
        while (IsContextualPatternKeyword("or"))
        {
            var orKw = Consume();
            var right = ParseAndPattern();
            left = new OrPattern(left, orKw, right);
        }
        return left;
    }

    private PatternSyntax ParseAndPattern()
    {
        var left = ParseNotPattern();
        while (IsContextualPatternKeyword("and"))
        {
            var andKw = Consume();
            var right = ParseNotPattern();
            left = new AndPattern(left, andKw, right);
        }
        return left;
    }

    private PatternSyntax ParseNotPattern()
    {
        if (IsContextualPatternKeyword("not"))
        {
            var notKw = Consume();
            return new NotPattern(notKw, ParseNotPattern());
        }
        return ParsePrimaryPattern();
    }

    private bool IsDotDotDotAtCurrent() =>
        CurrentToken.Kind is TokenKind.DotDotDot ||
        (CurrentToken.Kind is TokenKind.Dot && Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot);

    private Token ConsumeEllipsis()
    {
        if (CurrentToken.Kind is TokenKind.DotDotDot)
            return Consume();
        var d1 = Consume();
        Consume();
        var d3 = Consume();
        var span = new TextSpan(d1.Span.Start, d3.Span.End - d1.Span.Start);
        return Token.Create(d1.Source, span, TokenKind.DotDotDot, d1.LeadingTrivia, d3.TrailingTrivia, MatchingKeywordKind.None, "...");
    }

    private bool inMatchGuard;

    private bool IsDotDotAtCurrent()
    {
        if (CurrentToken.Kind is TokenKind.DotDotEquals or TokenKind.DotDot)
            return true;
        var (opKind, _) = GetCombinedOperatorData();
        return opKind is TokenKind.DotDotEquals or TokenKind.DotDot ||
               (CurrentToken.Kind is TokenKind.Dot && Peek(1).Kind is TokenKind.Dot);
    }

    /// <summary> Parses a primary pattern (wildcard, rest, slice, tuple, range, literal, enum variant, variable, or type pattern). </summary>
    private PatternSyntax ParsePrimaryPattern()
    {
        // 0. Standalone rest pattern '...'
        if (IsDotDotDotAtCurrent())
            return new RestPattern(null, ConsumeEllipsis());

        // 0.5. Slice/array pattern '[a, head, tail...]' / '[first, ..., last]'
        if (CurrentToken.Kind is TokenKind.LeftBracket)
        {
            var openBracket = Consume();
            var elements = new List<SyntaxNode>();
            while (CurrentToken.Kind is not TokenKind.RightBracket and not TokenKind.EndToken)
            {
                elements.Add(ParsePattern());
                if (CurrentToken.Kind is TokenKind.Comma)
                    elements.Add(Consume());
                else
                    break;
            }
            var closeBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close slice pattern");
            return new SlicePattern(openBracket, new SeparatedSyntaxList<PatternSyntax>(elements), closeBracket);
        }

        bool isDiscardStart = CurrentToken.Kind is TokenKind.Identifier && CurrentToken.Span.Length == 1 &&
            (CurrentToken.Source ?? text) is { } discardSrc2 &&
            (uint)CurrentToken.Span.Start < (uint)discardSrc2.Length &&
            discardSrc2[CurrentToken.Span.Start] == '_';

        // 1. Wildcard '_' or typed wildcard '_: Type'
        if (isDiscardStart)
        {
            var underscore = Consume();
            if (CurrentToken.Kind is TokenKind.Colon && !LooksLikeColonColonAt(0))
            {
                var colonToken = Consume();
                var patternType = ParseTypeSyntax();
                return new TypePattern(patternType, new SimpleName(underscore), colonToken);
            }
            return new WildcardPattern(underscore);
        }

        // 2. Literal or range pattern (lo..=hi / lo..hi)
        if (IsLiteralTokenKind(CurrentToken.Kind))
        {
            var startLit = ParseLiteralExpression();
            if (IsDotDotAtCurrent())
            {
                bool inclusive;
                Token rangeTok;
                var (opKind, _) = GetCombinedOperatorData();
                if (opKind is TokenKind.DotDotEquals)
                {
                    inclusive = true;
                    rangeTok = ConsumeOperator();
                }
                else if (opKind is TokenKind.DotDot)
                {
                    inclusive = false;
                    rangeTok = ConsumeOperator();
                }
                else if (CurrentToken.Kind is TokenKind.DotDotEquals)
                {
                    inclusive = true;
                    rangeTok = Consume();
                }
                else if (CurrentToken.Kind is TokenKind.DotDot)
                {
                    inclusive = false;
                    rangeTok = Consume();
                }
                else
                {
                    var d1 = Consume();
                    var d2 = Consume();
                    inclusive = false;
                    var span = new TextSpan(d1.Span.Start, d2.Span.End - d1.Span.Start);
                    rangeTok = Token.Create(d1.Source, span, TokenKind.DotDot, d1.LeadingTrivia, d2.TrailingTrivia, MatchingKeywordKind.None, "..");
                }
                var endLit = ParseLiteralExpression();
                return new RangePattern(startLit, rangeTok, endLit, inclusive);
            }
            return new LiteralPattern(startLit);
        }

        // 3. Identifier-based pattern (including optional leading `mut` binding modifier and postfix `tail...`)
        if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut)
        {
            var mutKeyword = Consume();
            var varIdent = ExpectIdentifierToken("for the pattern variable name", validateDeclarationName: true);
            if (CurrentToken.Kind is TokenKind.Colon && !LooksLikeColonColonAt(0))
            {
                var colonToken = Consume();
                var patternType = ParseTypeSyntax();
                return new TypePattern(patternType, new SimpleName(varIdent), colonToken, mutKeyword);
            }
            return new VariablePattern(new SimpleName(varIdent), mutKeyword);
        }

        if (CurrentToken.Kind is TokenKind.Identifier)
        {
            // Postfix rest pattern 'tail...'
            if (Peek().Kind is TokenKind.DotDotDot ||
                (Peek().Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot && Peek(3).Kind is TokenKind.Dot))
            {
                var tailName = new SimpleName(Consume());
                var ellipsis = ConsumeEllipsis();
                return new RestPattern(tailName, ellipsis);
            }

            // Typed pattern with binding: x: Type (e.g. a: Int32, a: (Int32 | Str), x: U.a)
            if (Peek().Kind is TokenKind.Colon && !LooksLikeColonColonAt(1))
            {
                var varIdent = Consume();
                var colonToken = Consume();
                var patternType = ParseTypeSyntax();
                return new TypePattern(patternType, new SimpleName(varIdent), colonToken);
            }

            // Generic or scope-qualified type pattern without binding: e.g. List<Int32>, Mod::A
            if (LooksLikeColonColonAt(1) || (Peek().Kind is TokenKind.LessThanSign && LooksLikeGenericArguments().Success))
            {
                var patternType = ParseTypeSyntax();
                return new TypePattern(patternType);
            }

            TypeSyntax? typeQualifier = null;
            if (Peek().Kind is TokenKind.Dot)
            {
                var typeIdent = Consume();
                typeQualifier = new SimpleType(typeIdent);
                Consume(); // consume '.'
            }

            var nameIdent = Consume();
            var name = new SimpleName(nameIdent);

            // Check if followed by '(' -> Tuple variant pattern
            if (CurrentToken.Kind is TokenKind.LeftParen)
            {
                var openParen = Consume();
                var subPatterns = new List<SyntaxNode>();
                while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
                {
                    subPatterns.Add(ParsePattern());
                    if (CurrentToken.Kind is TokenKind.Comma)
                        subPatterns.Add(Consume());
                    else
                        break;
                }
                var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close tuple variant pattern");
                return EnumVariantPattern.Tuple(typeQualifier, name, openParen, new SeparatedSyntaxList<PatternSyntax>(subPatterns), closeParen);
            }

            // Check if followed by '{' -> Struct variant pattern
            if (CurrentToken.Kind is TokenKind.LeftBrace)
            {
                var openBrace = Consume();
                var fieldPatterns = new List<FieldPatternSyntax>();
                while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
                {
                    int fieldStart = current;
                    var fieldName = new SimpleName(ExpectIdentifierToken("for struct field pattern name"));
                    Token? colonToken = null;
                    PatternSyntax fieldPattern;
                    if (CurrentToken.Kind is TokenKind.Colon)
                    {
                        colonToken = Consume();
                        fieldPattern = ParsePattern();
                    }
                    else
                    {
                        fieldPattern = new VariablePattern(fieldName);
                    }
                    fieldPatterns.Add(new FieldPatternSyntax(fieldName, colonToken, fieldPattern));
                    if (CurrentToken.Kind is TokenKind.Comma)
                        Consume();
                    else if (current == fieldStart && CurrentToken.Kind is not TokenKind.EndToken)
                        Consume();
                }
                var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close struct variant pattern");
                return EnumVariantPattern.Struct(typeQualifier, name, openBrace, fieldPatterns, closeBrace);
            }

            // Otherwise: Unit variant pattern (which also represents type pattern if used in union)
            return EnumVariantPattern.Unit(typeQualifier, name);
        }

        // 4. Tuple pattern '(a, b, ...)' OR parenthesized/complex type pattern '(Int32 | Str)'
        if (CurrentToken.Kind is TokenKind.LeftParen)
        {
            if (LooksLikeTuplePattern())
            {
                var openParen = Consume();
                var elems = new List<SyntaxNode>();
                while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
                {
                    elems.Add(ParsePattern());
                    if (CurrentToken.Kind is TokenKind.Comma)
                        elems.Add(Consume());
                    else
                        break;
                }
                var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close tuple pattern");
                return new TuplePattern(openParen, new SeparatedSyntaxList<PatternSyntax>(elems), closeParen);
            }
            var type = ParseTypeSyntax();
            return new TypePattern(type);
        }

        // Fallback: missing pattern
        diagnostics.ReportExpectedPattern(CurrentToken.Span, GetTokenDisplay(CurrentToken), "in match arm");
        return new WildcardPattern(new Token(text, new TextSpan(CurrentToken.Span.Start, 0), TokenKind.MissingToken, [], []));
    }

    /// <summary>Returns true if a <c>(</c> in pattern position starts a tuple destructuring pattern rather than a union/grouped type pattern.</summary>
    private bool LooksLikeTuplePattern()
    {
        int i = current + 1;
        int depth = 1;
        bool hasComma = false;
        while (depth > 0)
        {
            var tok = TokenAt(i);
            if (tok.Kind is TokenKind.EndToken)
                return false;
            if (tok.Kind is TokenKind.LeftParen) { depth++; i++; continue; }
            if (tok.Kind is TokenKind.RightParen) { depth--; i++; continue; }
            if (depth == 1)
            {
                if (tok.Kind is TokenKind.VerticalBar)
                    return false;
                if (tok.Kind is TokenKind.Colon && TokenAt(i + 1).Kind is not TokenKind.Colon)
                    return false;
                if (tok.Kind is TokenKind.Comma)
                    hasComma = true;
            }
            i++;
        }
        return hasComma;
    }
}