using System.Collections.Generic;

namespace Maho.Syntax;

internal sealed partial class Parser
{
    /// <summary>
    /// Looks ahead from a <c>using</c> keyword to distinguish a directive from a <c>using</c> declaration or statement.
    /// </summary>
    private bool IsUsingDirective()
    {
        if (CurrentToken.MatchingKind is not MatchingKeywordKind.Using)
            return false;

        int offset = 1;
        int angleBracketDepth = 0;

        while (true)
        {
            var token = Peek(offset);
            if (token.Kind is TokenKind.EndToken or TokenKind.Semicolon)
                break;

            if (token.Kind is TokenKind.LessThanSign)
                angleBracketDepth++;
            else if (token.Kind is TokenKind.GreaterThanSign)
                angleBracketDepth--;
            else if (angleBracketDepth == 0)
            {
                if (token.Kind is TokenKind.Equals || token.MatchingKind is MatchingKeywordKind.Where)
                    return false;
            }

            offset++;
        }

        return true;
    }

    /// <summary> Returns whether the parser is positioned at an <c>extern using</c> directive. </summary>
    private bool IsExternUsingDirective() =>
        CurrentToken.MatchingKind is MatchingKeywordKind.Extern &&
        Peek().MatchingKind is MatchingKeywordKind.Using;

    /// <summary> Parses an <c>extern using &lt;alias&gt;;</c> directive. </summary>
    private ExternUsingDirective ParseExternUsingDirective()
    {
        Token externKeyword = Consume();
        Token usingKeyword = Consume();
        NamedSyntax aliasName = ParseNamedSyntax(allowQualified: false, allowGenericName: false);
        Token semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the extern module alias", MissingTokenAnchor.AfterPrevious);
        return new ExternUsingDirective(externKeyword, usingKeyword, aliasName, semicolon);
    }

    /// <summary> Parses a <c>using &lt;name&gt;;</c> namespace directive. </summary>
    private UsingDirective ParseUsingDirective()
    {
        Token keyword = Consume();
        NamedSyntax name = ParseNamedSyntax(allowQualified: true, allowGenericName: false);
        Token semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the namespace name", MissingTokenAnchor.AfterPrevious);
        return new UsingDirective(keyword, name, semicolon);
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
                PragmaDirective pragma = ParsePragmaDirective();
                directives.Add(pragma);

                if (pragma.PragmaKeyword.Value != "pragma")
                {
                    diagnostics.ReportExpectedToken(pragma.PragmaKeyword.Span, "'pragma'", GetTokenDisplay(pragma.PragmaKeyword), "after '#'");
                    continue;
                }

                if (pragma.Name.Value != "toplevel")
                {
                    diagnostics.ReportExpectedToken(pragma.Name.Span, "'toplevel'", GetTokenDisplay(pragma.Name), "for the pragma name");
                    continue;
                }

                if (pragma.Value.Value == "enable")
                    topLevelStatementsEnabled = true;
                else if (pragma.Value.Value == "disable")
                    topLevelStatementsEnabled = false;
                else
                    diagnostics.ReportExpectedToken(pragma.Value.Span, "'enable' or 'disable'", GetTokenDisplay(pragma.Value), "for '#pragma toplevel'");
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
}