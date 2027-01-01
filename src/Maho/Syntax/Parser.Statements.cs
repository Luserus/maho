using System.Runtime.CompilerServices;
using System.Collections.Generic;
using Maho.Text;

namespace Maho.Syntax;

internal sealed partial class Parser
{
    /// <summary> Parses a top-level statement based on the current token. </summary>
    private TopLevelStatement ParseTopLevelStatement()
    {
        switch (CurrentToken.Kind)
        {
            case TokenKind.Identifier:
                if (CurrentToken.MatchingKind is MatchingKeywordKind.Return)
                    return ParseTopLevelReturnStatement();
                else if (CurrentToken.MatchingKind is MatchingKeywordKind.Goto)
                    return ParseTopLevelGotoStatement();
                else if (CurrentToken.MatchingKind is MatchingKeywordKind.Throw)
                    return ParseTopLevelThrowStatement();
                else if (Peek().Kind is TokenKind.Colon && !LooksLikeColonColonAt(1))
                    return ParseTopLevelLabelStatement();
                break;

            case TokenKind.Semicolon:
                return ParseTopLevelEmptyStatement();
        }

        return ParseTopLevelExpressionStatement();
    }

    /// <summary> Parses an empty top-level statement (<c>;</c>). </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TopLevelEmptyStatement ParseTopLevelEmptyStatement() => new TopLevelEmptyStatement(Consume());

    /// <summary> Parses a top-level expression statement and its trailing semicolon (omitted if the expression ends with a block). </summary>
    private TopLevelExpressionStatement ParseTopLevelExpressionStatement()
    {
        var expression = ParseExpectedExpression("for the top-level statement", stopAfterBlock: true);
        Token semicolon;

        if (CurrentToken.Kind is TokenKind.Semicolon)
            semicolon = Consume();
        else if (EndsWithBlock(expression))
            semicolon = CreateMissingToken();
        else
            semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the top-level expression", MissingTokenAnchor.AfterPrevious);

        return new TopLevelExpressionStatement(expression, semicolon);
    }


    /// <summary> Parses a top-level <c>return</c> statement. </summary>
    private TopLevelReturnStatement ParseTopLevelReturnStatement()
    {
        var statement = ParseReturnStatement();

        return new TopLevelReturnStatement(statement);
    }

    /// <summary> Parses a top-level <c>name:</c> label statement. </summary>
    private TopLevelLabelStatement ParseTopLevelLabelStatement() => new(Consume(), Consume());

    /// <summary> Parses a top-level <c>goto</c> statement. </summary>
    private TopLevelGotoStatement ParseTopLevelGotoStatement()
    {
        var keyword = Consume();
        var identifier = ExpectIdentifierToken("after 'goto'");
        var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the goto target", MissingTokenAnchor.AfterPrevious);
        return new TopLevelGotoStatement(keyword, identifier, semicolon);
    }

    /// <summary> Parses a local statement. </summary>
    /// <returns> The statement node. </returns>
    private LocalStatement ParseLocalStatement(StatementParseMode parseMode = StatementParseMode.Normal)
    {
        switch (CurrentToken.Kind)
        {
            case TokenKind.Identifier:
            case TokenKind.LeftParen:
            case TokenKind.Ampersand:
            case TokenKind.Asterisk:
                if (CurrentToken.MatchingKind is MatchingKeywordKind.Return)
                    return ParseLocalReturnStatement();
                else if (CurrentToken.MatchingKind is MatchingKeywordKind.Goto)
                    return ParseLocalGotoStatement();
                else if (CurrentToken.MatchingKind is MatchingKeywordKind.Yield)
                    return ParseLocalYieldStatement();
                else if (CurrentToken.MatchingKind is MatchingKeywordKind.Throw)
                    return ParseLocalThrowStatement();
                else if (Peek().Kind is TokenKind.Colon && !LooksLikeColonColonAt(1))
                    return ParseLocalLabelStatement();
                else if (LooksLikeVariableDeclaration() is (var success, var context))
                {
                    if (success || context is LookaheadResultContext.MissingDelimeter)
                        return ParseLocalVariableDeclarationStatement();
                }
                break;

            case TokenKind.Semicolon:
                return ParseLocalEmptyStatement();

            case TokenKind.Octothorpe when IsConditionalIfDirective():
                return ParseLocalConditionalDirectiveStatement();
        }

        return ParseLocalExpressionStatement(parseMode);
    }



    /// <summary> Parses an empty local statement (<c>;</c>). </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private LocalEmptyStatement ParseLocalEmptyStatement() => new LocalEmptyStatement(Consume());

    /// <summary> Parses a local expression statement. </summary>
    /// <returns> The local expression statement node. </returns>
    private LocalExpressionStatement ParseLocalExpressionStatement(StatementParseMode parseMode)
    {
        var expression = ParseExpectedExpression("for the local statement", stopAfterBlock: true);
        Token semicolon;
        bool isFinal;

        if (CurrentToken.Kind is TokenKind.Semicolon)
        {
            semicolon = Consume();
            isFinal = false;
        }
        else if (EndsWithBlock(expression))
        {
            if (parseMode is StatementParseMode.AllowFinalExpression && CurrentToken.Kind is TokenKind.RightBrace or TokenKind.EndToken)
            {
                semicolon = CreateMissingToken();
                isFinal = true;
            }
            else
            {
                semicolon = CreateMissingToken();
                isFinal = false;
            }
        }
        else if (CurrentToken.Kind is TokenKind.RightBrace or TokenKind.EndToken)
        {
            if (parseMode is StatementParseMode.AllowFinalExpression)
            {
                semicolon = CreateMissingToken();
                isFinal = true;
            }
            else if (parseMode is StatementParseMode.FunctionBody)
            {
                MissingTokenAnchor effectiveAnchor = GetEffectiveAnchor(MissingTokenAnchor.BeforeCurrent, isClosingToken: true);
                TextSpan diagnosticSpan = GetMissingTokenDiagnosticSpan(effectiveAnchor);
                diagnostics.ReportExpectedToken(diagnosticSpan, "a return statement", GetTokenDisplay(CurrentToken));
                semicolon = CreateMissingToken();
                isFinal = false;
            }
            else
            {
                semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the local expression", MissingTokenAnchor.AfterPrevious);
                isFinal = false;
            }
        }
        else
        {
            semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the local expression", MissingTokenAnchor.AfterPrevious);
            isFinal = false;
        }

        return new LocalExpressionStatement(expression, semicolon, isFinalExpression: isFinal);
    }

    /// <summary> Parses a local variable declaration statement. </summary>
    /// <returns> The local variable declaration statement node. </returns>
    private LocalVariableDeclarationStatement ParseLocalVariableDeclarationStatement(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null)
    {
        var variableDeclaration = ParseVariableDeclaration(attributes, modifiers, requireTypeOrInitializer: false);
        var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the local variable declaration", MissingTokenAnchor.AfterPrevious);

        return new LocalVariableDeclarationStatement(variableDeclaration, semicolon);
    }

    /// <summary> Parses the header of a conditional statement (<c>if</c> or <c>while</c>), including an optional leading variable declaration. </summary>
    private (VariableDeclaration? Declaration, Token? Semicolon, Expression Condition) ParseConditionalHeader(string statementName)
    {
        if (LooksLikeVariableDeclaration().Success)
        {
            var declaration = ParseVariableDeclaration();
            var semicolon = ExpectToken(TokenKind.Semicolon, "';'", $"after the declaration in the '{statementName}' condition", MissingTokenAnchor.AfterPrevious);
            var condition = ParseExpectedExpression($"for the '{statementName}' condition", MissingTokenAnchor.AfterPrevious);

            return (declaration, semicolon, condition);
        }
        else
        {
            var condition = ParseExpectedExpression($"for the '{statementName}' condition", MissingTokenAnchor.AfterPrevious);
            return (null, null, condition);
        }
    }

    /// <summary> Checks whether <paramref name="expr"/> syntactically terminates with a braced block expression. </summary>
    private static bool EndsWithBlock(Expression expr)
    {
        if (expr is BlockExpression or ConstExpression)
            return true;
        if (expr is IfExpression ifExpr)
        {
            if (ifExpr.ElseExpression is not null)
                return EndsWithBlock(ifExpr.ElseExpression.Expression);

            return EndsWithBlock(ifExpr.ThenExpression);
        }
        if (expr is WhileExpression whileExpr)
            return EndsWithBlock(whileExpr.Body);
        if (expr is ForExpression forExpr)
            return EndsWithBlock(forExpr.Body);
        if (expr is TryExpression or MatchExpression)
            return true;

        return false;
    }

    /// <summary> Parses a local <c>yield</c> or <c>yield break</c> statement. </summary>
    private LocalYieldStatement ParseLocalYieldStatement(bool allowOmittedSemicolon = false)
    {
        var keyword = Consume();
        bool isBreak = false;
        Expression? expr = null;

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Break)
        {
            isBreak = true;
            Consume();
        }
        else if (!IsControlFlowTerminator(allowOmittedSemicolon))
        {
            expr = ParseExpression();
        }

        var semicolon = ConsumeControlFlowSemicolon(allowOmittedSemicolon, "after 'yield' statement");
        return new LocalYieldStatement(keyword, isBreak, expr, semicolon);
    }


    /// <summary> Parses a local <c>return</c> statement. </summary>
    private LocalReturnStatement ParseLocalReturnStatement(bool allowOmittedSemicolon = false)
    {
        var statement = ParseReturnStatement(allowOmittedSemicolon);

        return new LocalReturnStatement(statement);
    }

    /// <summary> Parses a local <c>name:</c> label statement. </summary>
    private LocalLabelStatement ParseLocalLabelStatement() => new(Consume(), Consume());

    /// <summary> Parses a local <c>goto</c> statement. </summary>
    private LocalGotoStatement ParseLocalGotoStatement(bool allowOmittedSemicolon = false)
    {
        var keyword = Consume();
        var identifier = ExpectIdentifierToken("after 'goto'");
        var semicolon = ConsumeControlFlowSemicolon(allowOmittedSemicolon, "after the goto target");

        return new LocalGotoStatement(keyword, identifier, semicolon);
    }

    /// <summary> Parses a shared <c>return</c> statement with an optional return expression. </summary>
    private ReturnStatement ParseReturnStatement(bool allowOmittedSemicolon = false)
    {
        var returnKeyword = Consume();
        Expression? expression = null;

        if (!IsControlFlowTerminator(allowOmittedSemicolon))
            expression = ParseExpectedExpression("after 'return'", MissingTokenAnchor.AfterPrevious);

        var semicolon = ConsumeControlFlowSemicolon(allowOmittedSemicolon, "after the return statement");

        return new ReturnStatement(returnKeyword, expression, semicolon);
    }

    /// <summary> Parses a top-level <c>throw</c> statement. </summary>
    private TopLevelThrowStatement ParseTopLevelThrowStatement()
    {
        var statement = ParseThrowStatement();
        return new TopLevelThrowStatement(statement);
    }

    /// <summary> Parses a local <c>throw</c> statement. </summary>
    private LocalThrowStatement ParseLocalThrowStatement(bool allowOmittedSemicolon = false)
    {
        var statement = ParseThrowStatement(allowOmittedSemicolon);
        return new LocalThrowStatement(statement);
    }

    /// <summary> Parses a shared <c>throw</c> statement with an optional thrown expression. </summary>
    private ThrowStatement ParseThrowStatement(bool allowOmittedSemicolon = false)
    {
        var throwKeyword = Consume();
        Expression? expression = null;

        if (!IsControlFlowTerminator(allowOmittedSemicolon))
            expression = ParseExpectedExpression("after 'throw'", MissingTokenAnchor.AfterPrevious);

        var semicolon = ConsumeControlFlowSemicolon(allowOmittedSemicolon, "after the throw statement");

        return new ThrowStatement(throwKeyword, expression, semicolon);
    }

    private bool IsControlFlowTerminator(bool allowOmittedSemicolon) =>
        CurrentToken.Kind is TokenKind.Semicolon ||
        (allowOmittedSemicolon && CurrentToken.Kind is TokenKind.Comma or TokenKind.RightBrace);

    private Token ConsumeControlFlowSemicolon(bool allowOmittedSemicolon, string afterContext)
    {
        if (CurrentToken.Kind is TokenKind.Semicolon)
            return Consume();
        if (allowOmittedSemicolon && CurrentToken.Kind is TokenKind.Comma or TokenKind.RightBrace)
            return CreateMissingTokenAt(PreviousToken.Span.End, text);
        return ExpectToken(TokenKind.Semicolon, "';'", afterContext, MissingTokenAnchor.AfterPrevious);
    }
}