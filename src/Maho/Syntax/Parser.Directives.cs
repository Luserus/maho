using System.Collections.Generic;

namespace Maho.Syntax;

internal sealed partial class Parser
{
    /// <summary> Returns whether the parser is positioned at a <c>using</c> or <c>global using</c> namespace import directive. </summary>
    private bool IsUsingDirective() =>
        CurrentToken.MatchingKind is MatchingKeywordKind.Using ||
        (CurrentToken.MatchingKind is MatchingKeywordKind.Global && Peek().MatchingKind is MatchingKeywordKind.Using);

    /// <summary> Returns whether the parser is positioned at an <c>extern alias</c> directive. </summary>
    private bool IsExternUsingDirective() =>
        CurrentToken.MatchingKind is MatchingKeywordKind.Extern &&
        Peek().MatchingKind is MatchingKeywordKind.Alias;

    /// <summary> Parses an <c>extern alias &lt;alias&gt;;</c> directive. </summary>
    private ExternUsingDirective ParseExternUsingDirective()
    {
        Token externKeyword = Consume();
        Token aliasKeyword = Consume();
        NamedSyntax aliasName = ParseNamedSyntax(allowQualified: false, allowGenericName: false);
        Token semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the extern module alias", MissingTokenAnchor.AfterPrevious);
        return new ExternUsingDirective(externKeyword, aliasKeyword, aliasName, semicolon);
    }

    /// <summary> Parses a <c>using &lt;name&gt;;</c>, <c>global using &lt;name&gt;;</c>, or <c>using extension &lt;ns&gt; for &lt;Type&gt;;</c> directive. </summary>
    private UsingDirective ParseUsingDirective()
    {
        Token? globalKeyword = CurrentToken.MatchingKind is MatchingKeywordKind.Global ? Consume() : null;
        Token keyword = Consume();
        Token? extensionKeyword = null;
        Token? forKeyword = null;
        TypeSyntax? targetType = null;

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Extension)
            extensionKeyword = Consume();

        NamedSyntax name = ParseNamedSyntax(allowQualified: true, allowGenericName: false);

        if (extensionKeyword is not null)
        {
            forKeyword = CurrentToken.MatchingKind is MatchingKeywordKind.For
                ? Consume()
                : ExpectToken(TokenKind.Identifier, "'for'", "after extension namespace in 'using extension'");
            targetType = ParseTypeSyntax();
        }

        Token semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the using directive", MissingTokenAnchor.AfterPrevious);
        return new UsingDirective(keyword, name, semicolon, globalKeyword, extensionKeyword, forKeyword, targetType);
    }

    /// <summary>
    /// Parses leading <c>#pragma</c>, <c>using</c>, and <c>extern using</c> directives and updates top-level statement state.
    /// </summary>
    /// <param name="topLevelStatementsEnabled">Set to the effective top-level statement mode after applying <c>#pragma toplevel</c> directives.</param>
    /// <param name="allowImplicitTopLevel">Initial top-level statement mode before any <c>#pragma toplevel</c> overrides.</param>
    /// <returns>The parsed directives in source order.</returns>
    private IReadOnlyList<Directive> ParseDirectives(out bool topLevelStatementsEnabled, bool allowImplicitTopLevel = false)
    {
        List<Directive> directives = [];
        topLevelStatementsEnabled = allowImplicitTopLevel;

        while (CurrentToken.Kind is TokenKind.Octothorpe || IsUsingDirective() || IsExternUsingDirective())
        {
            if (CurrentToken.Kind is TokenKind.Octothorpe)
            {
                if (Peek().Kind is TokenKind.Identifier && (Peek().Matches("define"u8) || Peek().Matches("undef"u8)))
                {
                    directives.Add(ParseDefineDirective());
                    continue;
                }

                PragmaDirective pragma = ParsePragmaDirective();
                directives.Add(pragma);

                if (!pragma.PragmaKeyword.Matches("pragma"u8))
                {
                    diagnostics.ReportExpectedToken(pragma.PragmaKeyword.Span, "'pragma'", GetTokenDisplay(pragma.PragmaKeyword), "after '#'");
                    continue;
                }

                if (pragma.Name.Matches("toplevel"u8))
                {
                    if (pragma.Value.Matches("enable"u8))
                        topLevelStatementsEnabled = true;
                    else if (pragma.Value.Matches("disable"u8))
                        topLevelStatementsEnabled = false;
                    else
                        diagnostics.ReportExpectedToken(pragma.Value.Span, "'enable' or 'disable'", GetTokenDisplay(pragma.Value), "for '#pragma toplevel'");
                }
                else if (pragma.Name.Matches("managed"u8))
                {
                    if (!pragma.Value.Matches("enable"u8) && !pragma.Value.Matches("disable"u8) && !pragma.Value.Matches("disabled"u8))
                        diagnostics.ReportExpectedToken(pragma.Value.Span, "'enable' or 'disable'", GetTokenDisplay(pragma.Value), "for '#pragma managed'");
                }
                else
                {
                    diagnostics.ReportExpectedToken(pragma.Name.Span, "'toplevel' or 'managed'", GetTokenDisplay(pragma.Name), "for the pragma name");
                }
            }
            else if (IsExternUsingDirective())
            {
                directives.Add(ParseExternUsingDirective());
            }
            else
            {
                UsingDirective usingDirective = ParseUsingDirective();
                directives.Add(usingDirective);
            }
        }

        return directives;
    }

    /// <summary>
    /// Parses leading directives and returns only the <see cref="PragmaDirective"/> entries.
    /// </summary>
    /// <param name="topLevelStatementsEnabled">Set to the effective top-level statement mode after applying <c>#pragma toplevel</c> directives.</param>
    /// <param name="allowImplicitTopLevel">Initial top-level statement mode before any <c>#pragma toplevel</c> overrides.</param>
    /// <returns>The parsed pragma directives in source order.</returns>
    private IReadOnlyList<PragmaDirective> ParsePragmaDirectives(out bool topLevelStatementsEnabled, bool allowImplicitTopLevel = false)
    {
        var directives = ParseDirectives(out topLevelStatementsEnabled, allowImplicitTopLevel);
        var pragmas = new List<PragmaDirective>();
        foreach (var d in directives)
            if (d is PragmaDirective p)
                pragmas.Add(p);
        return pragmas;
    }

    /// <summary> Parses a single <c>#pragma &lt;name&gt; &lt;value&gt;</c> directive. </summary>
    private PragmaDirective ParsePragmaDirective()
    {
        Token hashToken = Consume();
        Token pragmaKeyword = ExpectIdentifierToken("after '#'");
        Token name = ExpectIdentifierToken("for the pragma name");
        Token value = ExpectIdentifierToken("for the pragma value");

        return new PragmaDirective(hashToken, pragmaKeyword, name, value);
    }

    /// <summary> Parses a single <c>#define &lt;ident&gt;</c> or <c>#undef &lt;ident&gt;</c> directive. </summary>
    private DefineDirective ParseDefineDirective()
    {
        Token hashToken = Consume();
        Token keyword = Consume();
        Token name = ExpectIdentifierToken($"after '#{keyword.Value}'");
        return new DefineDirective(hashToken, keyword, name, isUndef: keyword.Value == "undef");
    }

    /// <summary> Returns whether the parser is positioned at a <c>#if</c> conditional directive. </summary>
    private bool IsConditionalIfDirective() =>
        CurrentToken.Kind is TokenKind.Octothorpe && Peek().Value == "if";

    /// <summary> Parses a statement-level <c>#if ... #elif ... #else ... #endif</c> block. </summary>
    private LocalConditionalDirectiveStatement ParseLocalConditionalDirectiveStatement()
    {
        var branches = new List<ConditionalDirectiveBranch>();
        Token hashToken = Consume();
        Token keyword = Consume(); // 'if'
        ConditionalCondition? condition = ParseConditionalOrCondition();
        branches.Add(ParseConditionalBranchBody(hashToken, keyword, condition));

        while (CurrentToken.Kind is TokenKind.Octothorpe && Peek().Value is "elif")
        {
            Token elifHash = Consume();
            Token elifKw = Consume();
            ConditionalCondition elifCond = ParseConditionalOrCondition();
            branches.Add(ParseConditionalBranchBody(elifHash, elifKw, elifCond));
        }

        if (CurrentToken.Kind is TokenKind.Octothorpe && Peek().Value is "else")
        {
            Token elseHash = Consume();
            Token elseKw = Consume();
            branches.Add(ParseConditionalBranchBody(elseHash, elseKw, condition: null));
        }

        Token endHash = ExpectToken(TokenKind.Octothorpe, "'#endif'", "to close '#if'", MissingTokenAnchor.BeforeCurrent);
        Token endIfKw = CurrentToken.Value == "endif"
            ? Consume()
            : ExpectIdentifierToken("after '#' to close '#if'");

        return new LocalConditionalDirectiveStatement(branches, endHash, endIfKw);
    }

    private ConditionalDirectiveBranch ParseConditionalBranchBody(Token hashToken, Token keyword, ConditionalCondition? condition)
    {
        var stmts = new List<LocalStatement>();
        while (CurrentToken.Kind is not (TokenKind.RightBrace or TokenKind.EndToken))
        {
            if (CurrentToken.Kind is TokenKind.Octothorpe && Peek().Value is "elif" or "else" or "endif")
                break;
            stmts.Add(ParseLocalStatement(StatementParseMode.Normal));
        }
        return new ConditionalDirectiveBranch(hashToken, keyword, condition, stmts);
    }

    private ConditionalCondition ParseConditionalOrCondition()
    {
        var left = ParseConditionalAndCondition();
        while (CurrentToken.Kind is TokenKind.VerticalBarVerticalBar ||
               (CurrentToken.Kind is TokenKind.VerticalBar && Peek().Kind is TokenKind.VerticalBar))
        {
            Token op = CurrentToken.Kind is TokenKind.VerticalBarVerticalBar
                ? Consume()
                : CombineConditionalOp(Consume(), Consume(), TokenKind.VerticalBarVerticalBar, "||");
            var right = ParseConditionalAndCondition();
            left = new BinaryConditionalCondition(left, op, right);
        }
        return left;
    }

    private ConditionalCondition ParseConditionalAndCondition()
    {
        var left = ParseConditionalUnaryCondition();
        while (CurrentToken.Kind is TokenKind.AmpersandAmpersand ||
               (CurrentToken.Kind is TokenKind.Ampersand && Peek().Kind is TokenKind.Ampersand))
        {
            Token op = CurrentToken.Kind is TokenKind.AmpersandAmpersand
                ? Consume()
                : CombineConditionalOp(Consume(), Consume(), TokenKind.AmpersandAmpersand, "&&");
            var right = ParseConditionalUnaryCondition();
            left = new BinaryConditionalCondition(left, op, right);
        }
        return left;
    }

    private Token CombineConditionalOp(Token first, Token second, TokenKind kind, string textValue) =>
        Token.Create(first.Source ?? text, new Text.TextSpan(first.Span.Start, second.Span.End - first.Span.Start), kind, first.LeadingTrivia, second.TrailingTrivia, MatchingKeywordKind.None, textValue);

    private ConditionalCondition ParseConditionalUnaryCondition()
    {
        if (CurrentToken.Kind is TokenKind.ExclamationMark)
        {
            var bang = Consume();
            return new NotConditionalCondition(bang, ParseConditionalUnaryCondition());
        }
        if (CurrentToken.Kind is TokenKind.LeftParen)
        {
            var lp = Consume();
            var inner = ParseConditionalOrCondition();
            var rp = ExpectToken(TokenKind.RightParen, "')'", "to close conditional directive expression", MissingTokenAnchor.AfterPrevious);
            return new ParenConditionalCondition(lp, inner, rp);
        }
        if (CurrentToken.Kind is TokenKind.Identifier)
        {
            if (CurrentToken.Value == "true")
                return new LiteralConditionalCondition(Consume(), true);
            if (CurrentToken.Value == "false")
                return new LiteralConditionalCondition(Consume(), false);
            return new SymbolConditionalCondition(Consume());
        }
        var expected = ExpectIdentifierToken("in conditional directive expression");
        return new SymbolConditionalCondition(expected);
    }
}