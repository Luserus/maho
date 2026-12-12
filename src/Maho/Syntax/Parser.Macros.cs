using System.Collections.Generic;
using Maho.Text;

namespace Maho.Syntax;

internal sealed partial class Parser
{
    /// <summary> Checks whether the current combined operator token is <c>=&gt;</c>. </summary>
    private bool IsArrow() => GetCombinedOperatorData().Kind is TokenKind.EqualsGreaterThan;

    /// <summary> Consumes a <c>=&gt;</c> arrow operator or reports an expected-token diagnostic in a macro arm. </summary>
    private Token ConsumeArrow()
    {
        if (IsArrow())
            return ConsumeOperator();

        return ExpectToken(TokenKind.EqualsGreaterThan, "'=>'", "in macro arm");
    }

    /// <summary> Checks whether the <c>{</c> at the current token starts a multi-arm macro block rather than a single-body block macro. </summary>
    private bool IsMultiArmMacroStart()
    {
        if (CurrentToken.Kind is not TokenKind.LeftBrace)
            return false;

        var next = Peek(1);
        if (next.Kind is TokenKind.Equals && Peek(2).Kind is TokenKind.GreaterThanSign &&
            next.Span.End == Peek(2).Span.Start &&
            next.TrailingTrivia.Length == 0 &&
            Peek(2).LeadingTrivia.Length == 0)
            return true;

        if (next.Kind is not (TokenKind.LeftParen or TokenKind.LeftBracket))
            return false;

        // Scan past the first balanced pattern group and confirm an arm transition ('=>' or '{') follows it,
        // so single-body block macros like `macro $m { (1 + 2) }` are not misclassified as multi-arm.
        TokenKind openKind = next.Kind;
        TokenKind closeKind = MatchingCloseDelimiter(openKind);
        int depth = 1;
        int probe = 2;
        while (true)
        {
            var tok = Peek(probe);
            if (tok.Kind is TokenKind.EndToken)
                return false;
            if (tok.Kind == openKind) depth++;
            else if (tok.Kind == closeKind)
            {
                depth--;
                if (depth == 0)
                {
                    var after = Peek(probe + 1);
                    if (after.Kind is TokenKind.Equals && Peek(probe + 2).Kind is TokenKind.GreaterThanSign &&
                        after.Span.End == Peek(probe + 2).Span.Start &&
                        after.TrailingTrivia.Length == 0 &&
                        Peek(probe + 2).LeadingTrivia.Length == 0)
                        return true;
                    return after.Kind is TokenKind.LeftBrace;
                }
            }
            probe++;
        }
    }

    /// <summary> Parses a declarative <c>macro $name ...</c> declaration, supporting expression, block, empty, and multi-arm forms. </summary>
    private MacroDeclaration ParseMacroDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        Token macroKeyword = Consume();
        Token dollarToken = ExpectToken(TokenKind.Dollar, "'$'", "before macro name");
        Token name = ExpectToken(TokenKind.Identifier, "an identifier", "as macro name");

        List<MacroArmSyntax> arms = [];

        if (IsArrow())
        {
            Token arrow = ConsumeArrow();
            var tokens = ParseTemplateTokensUntilSemicolon();
            Token? semicolon = null;
            if (CurrentToken.Kind is TokenKind.Semicolon)
                semicolon = Consume();

            arms.Add(new MacroArmSyntax(null, arrow, new MacroTemplateSyntax(tokens, isExpression: true), semicolon));
            return new MacroDeclaration(attributes, modifiers, macroKeyword, dollarToken, name, arms);
        }

        if (CurrentToken.Kind is TokenKind.Semicolon)
        {
            Consume();
            return new MacroDeclaration(attributes, modifiers, macroKeyword, dollarToken, name, arms);
        }

        if (CurrentToken.Kind is not TokenKind.LeftBrace)
        {
            diagnostics.ReportExpectedToken(CurrentToken.Span, "'{', '=>', or ';'", GetTokenDisplay(CurrentToken), "in macro definition", CurrentToken.Source);
            return new MacroDeclaration(attributes, modifiers, macroKeyword, dollarToken, name, arms);
        }

        if (IsMultiArmMacroStart())
        {
            Consume(); // '{'
            while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
            {
                int armStart = current;
                var arm = ParseMacroArm();
                arms.Add(arm);
                if (current == armStart && CurrentToken.Kind is not TokenKind.EndToken)
                    Consume();
            }
            ExpectToken(TokenKind.RightBrace, "'}'", "to close macro definition");
        }
        else
        {
            var tokens = ParseTemplateTokensBlock();
            arms.Add(new MacroArmSyntax(null, null, new MacroTemplateSyntax(tokens, isExpression: false), null));
        }

        return new MacroDeclaration(attributes, modifiers, macroKeyword, dollarToken, name, arms);
    }

    /// <summary> Parses a single pattern-to-template arm inside a multi-arm macro declaration. </summary>
    private MacroArmSyntax ParseMacroArm()
    {
        MacroPatternSyntax? pattern = null;
        if (CurrentToken.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace && !IsArrow())
        {
            Token openDelimiter = Consume();
            TokenKind closeKind = MatchingCloseDelimiter(openDelimiter.Kind);
            List<MacroPatternParameter> flatParameters = [];
            var nodes = ParseMacroPatternNodes(closeKind, flatParameters);
            Token closeDelimiter = ExpectToken(closeKind, GetDelimiterDisplay(closeKind), "to close pattern");
            pattern = new MacroPatternSyntax(openDelimiter, flatParameters, closeDelimiter, nodes);
        }

        Token? arrow = null;
        if (IsArrow())
            arrow = ConsumeArrow();
        else if (CurrentToken.Kind is not TokenKind.LeftBrace)
            arrow = ExpectToken(TokenKind.EqualsGreaterThan, "'=>'", "in macro arm");

        bool isExpression;
        TokenStream templateTokens;
        Token? semicolon = null;

        if (CurrentToken.Kind is TokenKind.LeftBrace)
        {
            templateTokens = ParseTemplateTokensBlock();
            isExpression = false;
            if (CurrentToken.Kind is TokenKind.Semicolon)
                semicolon = Consume();
        }
        else
        {
            templateTokens = ParseTemplateTokensUntilSemicolon();
            isExpression = true;
            if (CurrentToken.Kind is TokenKind.Semicolon)
                semicolon = Consume();
        }

        return new MacroArmSyntax(pattern, arrow, new MacroTemplateSyntax(templateTokens, isExpression), semicolon);
    }

    /// <summary> Parses macro pattern nodes up to <paramref name="stopDelimiter"/> and collects bound parameters into <paramref name="flatParameters"/>. </summary>
    private List<MacroPatternNode> ParseMacroPatternNodes(TokenKind stopDelimiter, List<MacroPatternParameter> flatParameters)
    {
        List<MacroPatternNode> nodes = [];

        while (CurrentToken.Kind != stopDelimiter && CurrentToken.Kind is not TokenKind.EndToken)
        {
            // 1. Repetition pattern: $( ... ) sep? (* | + | ?)
            if (CurrentToken.Kind is TokenKind.Dollar && Peek(1).Kind is TokenKind.LeftParen)
            {
                Token dollarToken = Consume();
                Token openParen = Consume();
                var inner = ParseMacroPatternNodes(TokenKind.RightParen, flatParameters);
                Token closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close macro repetition");

                Token? separator = null;
                if (CurrentToken.Kind is not (TokenKind.Asterisk or TokenKind.Plus or TokenKind.QuestionMark or TokenKind.EndToken) &&
                    CurrentToken.Kind != stopDelimiter &&
                    Peek(1).Kind is TokenKind.Asterisk or TokenKind.Plus or TokenKind.QuestionMark)
                {
                    separator = Consume();
                }

                Token quantifierToken;
                MacroRepeatKind quantifier;
                if (CurrentToken.Kind is TokenKind.Asterisk)
                {
                    quantifierToken = Consume();
                    quantifier = MacroRepeatKind.ZeroOrMore;
                }
                else if (CurrentToken.Kind is TokenKind.Plus)
                {
                    quantifierToken = Consume();
                    quantifier = MacroRepeatKind.OneOrMore;
                }
                else if (CurrentToken.Kind is TokenKind.QuestionMark)
                {
                    quantifierToken = Consume();
                    quantifier = MacroRepeatKind.Optional;
                }
                else
                {
                    quantifierToken = ExpectToken(TokenKind.Asterisk, "'*', '+', or '?'", "after macro repetition");
                    quantifier = MacroRepeatKind.ZeroOrMore;
                }

                nodes.Add(new MacroPatternRepeatNode(dollarToken, openParen, inner, closeParen, separator, quantifierToken, quantifier));
                continue;
            }

            // 2. Fragment binding: $ident (: kind)? (...)?
            if (CurrentToken.Kind is TokenKind.Dollar && Peek(1).Kind is TokenKind.Identifier)
            {
                var param = ParseMacroPatternParameter();
                flatParameters.Add(param);
                nodes.Add(new MacroPatternBindNode(param));
                continue;
            }

            // 3. Nested balanced group in pattern: (...), [...], {...}
            if (CurrentToken.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
            {
                Token openGroup = Consume();
                TokenKind closeGroupKind = MatchingCloseDelimiter(openGroup.Kind);
                var inner = ParseMacroPatternNodes(closeGroupKind, flatParameters);
                Token closeGroup = ExpectToken(closeGroupKind, GetDelimiterDisplay(closeGroupKind), "to close nested pattern group");
                nodes.Add(new MacroPatternGroupNode(openGroup, inner, closeGroup));
                continue;
            }

            // 4. Fixed literal or punctuation token
            Token literalOrPunct = Consume();
            if (IsPatternLiteralToken(literalOrPunct))
                flatParameters.Add(new MacroPatternParameter(null, literalOrPunct, null, MacroParameterKind.Literal, false, new LiteralExpression(literalOrPunct)));
            nodes.Add(new MacroPatternTokenNode(literalOrPunct));
        }

        return nodes;
    }

    /// <summary> Parses a <c>$ident (: kind)? (...)?</c> macro pattern parameter binding. </summary>
    private MacroPatternParameter ParseMacroPatternParameter()
    {
        Token dollarToken = Consume();
        Token name = ExpectToken(TokenKind.Identifier, "an identifier", "as macro parameter name");
        Token? colon = null;
        MacroParameterKind kind = MacroParameterKind.Expression;

        if (CurrentToken.Kind is TokenKind.Colon)
        {
            colon = Consume();
            if (CurrentToken.Kind is TokenKind.Identifier)
            {
                kind = ParseMacroParameterKind(CurrentToken);
                Consume();
            }
            else
            {
                diagnostics.ReportExpectedToken(CurrentToken.Span, "parameter kind (expr, type, ident, stmt, block, pat, path, vis, attr, tokens, token)", GetTokenDisplay(CurrentToken), "after ':' in macro pattern", CurrentToken.Source);
            }
        }

        bool isVariadic = false;
        var (opKind, opLen) = GetCombinedOperatorData();
        if (opKind is TokenKind.DotDotDot && opLen == 3)
        {
            ConsumeOperator();
            isVariadic = true;
        }
        else if (CurrentToken.Kind is TokenKind.DotDotDot)
        {
            Consume();
            isVariadic = true;
        }

        return new MacroPatternParameter(dollarToken, name, colon, kind, isVariadic);
    }

    /// <summary> Maps a macro parameter fragment-kind identifier token to its <see cref="MacroParameterKind"/>. </summary>
    private MacroParameterKind ParseMacroParameterKind(Token token) => token.MatchingKind switch
    {
        MatchingKeywordKind.Expr => MacroParameterKind.Expression,
        MatchingKeywordKind.Type => MacroParameterKind.Type,
        MatchingKeywordKind.Ident => MacroParameterKind.Identifier,
        MatchingKeywordKind.Stmt => MacroParameterKind.Statement,
        MatchingKeywordKind.Tokens => MacroParameterKind.TokenStream,
        MatchingKeywordKind.Token => MacroParameterKind.SingleToken,
        _ => token.Value switch
        {
            "block" => MacroParameterKind.Block,
            "pat" => MacroParameterKind.Pattern,
            "path" => MacroParameterKind.Path,
            "vis" => MacroParameterKind.Visibility,
            "attr" => MacroParameterKind.Attribute,
            _ => ReportInvalidMacroPatternKind(token)
        }
    };

    /// <summary> Checks whether <paramref name="token"/> is a literal token matched directly in a macro pattern. </summary>
    private static bool IsPatternLiteralToken(Token token) =>
        token.Kind is TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char
            or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedString or TokenKind.SuffixedChar ||
        token.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False or MatchingKeywordKind.Null;

    /// <summary> Reports an invalid macro parameter fragment kind diagnostic and falls back to <see cref="MacroParameterKind.Expression"/>. </summary>
    private MacroParameterKind ReportInvalidMacroPatternKind(Token token)
    {
        diagnostics.ReportInvalidMacroPattern(token.Span, $"unknown parameter kind '{token.Value}', expected expr, type, ident, stmt, block, pat, path, vis, attr, tokens, or token", token.Source);
        return MacroParameterKind.Expression;
    }

    /// <summary> Consumes template tokens up to the top-level terminating semicolon without consuming the semicolon itself. </summary>
    private TokenStream ParseTemplateTokensUntilSemicolon()
    {
        var tokens = new TokenStreamBuilder();
        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;

        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0 && CurrentToken.Kind is TokenKind.Semicolon)
                break;

            if (CurrentToken.Kind is TokenKind.LeftParen) parenDepth++;
            else if (CurrentToken.Kind is TokenKind.RightParen && parenDepth > 0) parenDepth--;
            else if (CurrentToken.Kind is TokenKind.LeftBracket) bracketDepth++;
            else if (CurrentToken.Kind is TokenKind.RightBracket && bracketDepth > 0) bracketDepth--;
            else if (CurrentToken.Kind is TokenKind.LeftBrace) braceDepth++;
            else if (CurrentToken.Kind is TokenKind.RightBrace && braceDepth > 0) braceDepth--;

            tokens.Add(Consume());
        }

        return tokens.ToTokenStream(transferOwnership: true);
    }

    /// <summary> Parses a brace-delimited macro template block and returns its interior tokens. </summary>
    private TokenStream ParseTemplateTokensBlock()
    {
        var tokens = new TokenStreamBuilder();
        ExpectToken(TokenKind.LeftBrace, "'{'", "to open macro body");
        int braceDepth = 1;

        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            if (CurrentToken.Kind is TokenKind.LeftBrace)
                braceDepth++;
            else if (CurrentToken.Kind is TokenKind.RightBrace)
            {
                braceDepth--;
                if (braceDepth == 0)
                {
                    Consume();
                    break;
                }
            }

            tokens.Add(Consume());
        }

        return tokens.ToTokenStream(transferOwnership: true);
    }

    /// <summary> Checks whether the current token starts a dot-qualified macro name followed by invocation delimiters. </summary>
    private bool LooksLikeDottedMacroInvocation()
    {
        if (CurrentToken.Kind is not TokenKind.Identifier || Peek(1).Kind is not TokenKind.Dot)
            return false;

        int probe = 1;
        while (Peek(probe).Kind is TokenKind.Dot && Peek(probe + 1).Kind is TokenKind.Identifier)
            probe += 2;

        return Peek(probe).Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace;
    }

    /// <summary> Parses a <c>$name(...)</c>, <c>$name[...]</c>, <c>$name{...}</c>, or delimiterless <c>$name</c> macro invocation expression. </summary>
    private MacroInvocationExpression ParseMacroInvocationExpression()
    {
        containsMacroSyntax = true;
        Token dollarToken = Consume();
        bool allowQualified = LooksLikeColonColonAt(1) || LooksLikeDottedMacroInvocation();
        NamedSyntax name = ParseNamedSyntax(allowQualified: allowQualified, allowGenericName: false);

        if (CurrentToken.Kind is not (TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace))
            return new MacroInvocationExpression(dollarToken, name, null, [], null, TokenStream.Empty);

        Token openDelimiter = Consume();
        TokenKind closeKind = MatchingCloseDelimiter(openDelimiter.Kind);
        var (bodyTokens, arguments) = ParseBalancedInvocationTokens(closeKind);
        Token closeDelimiter = ExpectToken(closeKind, GetDelimiterDisplay(closeKind), "to close macro arguments");
        return new MacroInvocationExpression(dollarToken, name, openDelimiter, arguments, closeDelimiter, bodyTokens);
    }

    /// <summary> Consumes balanced macro invocation tokens up to <paramref name="closeDelimiterKind"/> and splits top-level comma-separated arguments. </summary>
    private (TokenStream BodyTokens, List<MacroArgumentSyntax> Arguments) ParseBalancedInvocationTokens(TokenKind closeDelimiterKind)
    {
        var bodyBuilder = new TokenStreamBuilder();
        List<(int Start, int Length)> argRanges = [];
        int argStart = 0;
        int parenDepth = 0;
        int bracketDepth = 0;
        int braceDepth = 0;

        while (CurrentToken.Kind is not TokenKind.EndToken)
        {
            if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0 && CurrentToken.Kind == closeDelimiterKind)
                break;

            if (parenDepth == 0 && bracketDepth == 0 && braceDepth == 0 && CurrentToken.Kind is TokenKind.Comma)
            {
                int argLen = bodyBuilder.Count - argStart;
                if (argLen > 0 || argRanges.Count > 0)
                    argRanges.Add((argStart, argLen));
                bodyBuilder.Add(Consume());
                argStart = bodyBuilder.Count;
                continue;
            }

            if (CurrentToken.Kind is TokenKind.LeftParen) parenDepth++;
            else if (CurrentToken.Kind is TokenKind.RightParen && parenDepth > 0) parenDepth--;
            else if (CurrentToken.Kind is TokenKind.LeftBracket) bracketDepth++;
            else if (CurrentToken.Kind is TokenKind.RightBracket && bracketDepth > 0) bracketDepth--;
            else if (CurrentToken.Kind is TokenKind.LeftBrace) braceDepth++;
            else if (CurrentToken.Kind is TokenKind.RightBrace && braceDepth > 0) braceDepth--;

            bodyBuilder.Add(Consume());
        }

        var bodyTokens = bodyBuilder.ToTokenStream(transferOwnership: true);
        int tailLen = bodyTokens.Count - argStart;
        if (tailLen > 0 || (argRanges.Count > 0 && bodyTokens.Count > 0 && bodyTokens[^1].Kind is TokenKind.Comma))
            argRanges.Add((argStart, tailLen));

        var arguments = new List<MacroArgumentSyntax>(argRanges.Count);
        foreach (var (start, len) in argRanges)
            arguments.Add(new MacroArgumentSyntax(bodyTokens.Slice(start, len)));

        return (bodyTokens, arguments);
    }

    /// <summary> Returns the matching closing delimiter token kind for <paramref name="openKind"/>. </summary>
    private static TokenKind MatchingCloseDelimiter(TokenKind openKind) => openKind switch
    {
        TokenKind.LeftBracket => TokenKind.RightBracket,
        TokenKind.LeftBrace => TokenKind.RightBrace,
        _ => TokenKind.RightParen
    };

    /// <summary> Returns the quoted display string for a closing delimiter token kind. </summary>
    private static string GetDelimiterDisplay(TokenKind closeKind) => closeKind switch
    {
        TokenKind.RightBracket => "']'",
        TokenKind.RightBrace => "'}'",
        _ => "')'"
    };

    /// <summary> Parses a top-level macro invocation item with an optional trailing semicolon. </summary>
    private TopLevelMacroInvocationDeclaration ParseTopLevelMacroInvocationDeclaration()
    {
        var invocation = ParseMacroInvocationExpression();
        Token? semicolon = null;
        if (CurrentToken.Kind is TokenKind.Semicolon)
            semicolon = Consume();
        return new TopLevelMacroInvocationDeclaration(invocation, semicolon);
    }

    /// <summary> Parses a type-member macro invocation item with an optional trailing semicolon. </summary>
    private MemberMacroInvocationDeclaration ParseMemberMacroInvocationDeclaration()
    {
        var invocation = ParseMacroInvocationExpression();
        Token? semicolon = null;
        if (CurrentToken.Kind is TokenKind.Semicolon)
            semicolon = Consume();
        return new MemberMacroInvocationDeclaration(invocation, semicolon);
    }

    /// <summary> Parses a local macro invocation item with an optional trailing semicolon. </summary>
    private LocalMacroInvocationDeclaration ParseLocalMacroInvocationDeclaration()
    {
        var invocation = ParseMacroInvocationExpression();
        Token? semicolon = null;
        if (CurrentToken.Kind is TokenKind.Semicolon)
            semicolon = Consume();
        return new LocalMacroInvocationDeclaration(invocation, semicolon);
    }

    /// <summary> Parses a local declarative <c>macro</c> declaration. </summary>
    private LocalMacroDeclaration ParseLocalMacroDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var macro = ParseMacroDeclaration(attributes, modifiers);
        return new LocalMacroDeclaration(macro);
    }

    /// <summary> Parses a procedural macro (<c>procmacro</c>, <c>procmacro attribute</c>, or <c>procmacro derive</c>) declaration. </summary>
    private ProcMacroDeclaration ParseProcMacroDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var procMacroKeyword = Consume();
        Token? kindKeyword = null;
        if (CurrentToken.MatchingKind is MatchingKeywordKind.Attribute or MatchingKeywordKind.Derive)
            kindKeyword = Consume();

        Token? dollarToken = null;
        if (kindKeyword?.MatchingKind is not MatchingKeywordKind.Derive)
        {
            containsMacroSyntax = true;
            if (CurrentToken.Kind is TokenKind.Dollar)
                dollarToken = Consume();
            else
                dollarToken = ExpectToken(TokenKind.Dollar, "'$'", "before the procedural macro name");
        }

        var name = ExpectIdentifierToken("for the procedural macro name");

        Token? lessThanToken = null;
        SeparatedSyntaxList<GenericParameterSyntax>? genericParams = null;
        Token? greaterThanToken = null;
        if (CurrentToken.Kind is TokenKind.LessThanSign)
        {
            lessThanToken = Consume();
            genericParams = ParseGenericParameterList();
            greaterThanToken = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close procedural macro generic parameter list");
        }

        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after procedural macro name");
        var parameters = ParseParameterList();
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close procedural macro parameter list");

        Token? arrowToken = null;
        TypeSyntax returnType;
        if (IsMinusGreaterThan())
        {
            arrowToken = ConsumeOperator();
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && !IsLiteralTypeKeyword(Peek().MatchingKind))
            {
                diagnostics.ReportUnexpectedToken(CurrentToken.Span, GetTokenDisplay(CurrentToken), CurrentToken.Source);
                Consume();
            }
            returnType = ParseTypeSyntax();
        }
        else
        {
            returnType = new SimpleType(new Token(text, new TextSpan(CurrentToken.Span.Start, 0), TokenKind.Identifier, [], [], MatchingKeywordKind.None, "Unit"));
        }

        var body = ParseFunctionBody();

        return new ProcMacroDeclaration(
            attributes,
            modifiers,
            procMacroKeyword,
            kindKeyword,
            dollarToken,
            name,
            lessThanToken,
            genericParams,
            greaterThanToken,
            openParen,
            parameters,
            closeParen,
            arrowToken,
            returnType,
            body);
    }

    /// <summary> Parses a local procedural macro declaration. </summary>
    private LocalProcMacroDeclaration ParseLocalProcMacroDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var procMacro = ParseProcMacroDeclaration(attributes, modifiers);
        return new LocalProcMacroDeclaration(procMacro);
    }
}
