using System;
using System.Collections.Generic;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Macros;

internal readonly record struct CapturedFragment(IReadOnlyList<Token> Tokens, MacroParameterKind Kind);

internal sealed class MacroMatchBindings
{
    public Dictionary<SymbolPart, CapturedFragment> Scalars { get; }
    public Dictionary<SymbolPart, List<IReadOnlyList<Token>>> VariadicPacks { get; }
    public Dictionary<SymbolPart, List<MacroMatchBindings>> RepeatGroups { get; }

    /// <summary>Initializes an empty <see cref="MacroMatchBindings"/> instance.</summary>
    public MacroMatchBindings()
    {
        Scalars = new Dictionary<SymbolPart, CapturedFragment>();
        VariadicPacks = new Dictionary<SymbolPart, List<IReadOnlyList<Token>>>();
        RepeatGroups = new Dictionary<SymbolPart, List<MacroMatchBindings>>();
    }

    /// <summary>Initializes a shallow copy of another <see cref="MacroMatchBindings"/> instance for backtracking.</summary>
    private MacroMatchBindings(MacroMatchBindings other)
    {
        Scalars = new Dictionary<SymbolPart, CapturedFragment>(other.Scalars);
        VariadicPacks = new Dictionary<SymbolPart, List<IReadOnlyList<Token>>>(other.VariadicPacks);
        RepeatGroups = new Dictionary<SymbolPart, List<MacroMatchBindings>>(other.RepeatGroups);
    }

    /// <summary>Creates a cloned <see cref="MacroMatchBindings"/> for isolated backtracking branches.</summary>
    public MacroMatchBindings Clone() => new(this);
}

/// <summary>
/// Backtracking macro pattern matcher with real follow-set validated parser fragment captures,
/// nested repetitions (<c>*</c>, <c>+</c>, <c>?</c>), delimiter groups, and legacy <c>...</c> variadics.
/// </summary>
internal static class MacroPatternMatcher
{
    /// <summary>
    /// Attempts to match a macro arm's pattern against the invocation's body tokens.
    /// </summary>
    /// <param name="arm">The macro arm syntax containing the pattern to match.</param>
    /// <param name="invocation">The macro invocation whose body tokens are matched.</param>
    /// <param name="sourceText">The source text used when invoking fragment parsing.</param>
    /// <returns>The captured bindings if the entire body token sequence matches; otherwise <c>null</c>.</returns>
    public static MacroMatchBindings? TryMatchArm(MacroArmSyntax arm, MacroInvocationExpression invocation, SourceText sourceText)
    {
        if (arm.Pattern is null)
            return invocation.BodyTokens.Count == 0 ? new MacroMatchBindings() : null;

        var initialBindings = new MacroMatchBindings();
        var tokens = invocation.BodyTokens;
        MacroMatchBindings? matched = null;

        bool ok = MatchSequence(
            arm.Pattern.Nodes,
            0,
            tokens,
            0,
            initialBindings,
            sourceText,
            (endPos, finalBindings) =>
            {
                if (endPos != tokens.Count)
                    return false;
                matched = finalBindings;
                return true;
            });

        return ok ? matched : null;
    }

    /// <summary>Recursively matches a sequence of pattern nodes starting at <paramref name="nodeIdx"/> and <paramref name="pos"/>, invoking <paramref name="onEnd"/> upon completion.</summary>
    private static bool MatchSequence(
        IReadOnlyList<MacroPatternNode> nodes,
        int nodeIdx,
        IReadOnlyList<Token> tokens,
        int pos,
        MacroMatchBindings bindings,
        SourceText sourceText,
        Func<int, MacroMatchBindings, bool> onEnd)
    {
        if (nodeIdx >= nodes.Count)
            return onEnd(pos, bindings);

        // Legacy optional comma before a trailing variadic pack: `$sum($first: expr, $rest: expr...)` invoked as `$sum(1)`.
        if (nodes[nodeIdx] is MacroPatternTokenNode { Token.Kind: TokenKind.Comma } &&
            nodeIdx + 1 < nodes.Count &&
            nodes[nodeIdx + 1] is MacroPatternBindNode { Parameter.IsVariadic: true } varBind)
        {
            if (pos < tokens.Count && tokens[pos].Kind is TokenKind.Comma)
            {
                if (MatchVariadicBind(nodes, nodeIdx + 1, varBind, tokens, pos + 1, bindings, sourceText, minItems: 1, onEnd))
                    return true;
            }

            // Allow 0 variadic items when the invocation omitted the separating comma.
            var zeroBindings = bindings.Clone();
            zeroBindings.VariadicPacks[new SymbolPart(varBind.Parameter.Name)] = [];
            if (MatchSequence(nodes, nodeIdx + 2, tokens, pos, zeroBindings, sourceText, onEnd))
                return true;
            return false;
        }

        switch (nodes[nodeIdx])
        {
            case MacroPatternTokenNode tokNode:
                if (pos >= tokens.Count || !TokensMatch(tokNode.Token, tokens[pos]))
                    return false;
                return MatchSequence(nodes, nodeIdx + 1, tokens, pos + 1, bindings, sourceText, onEnd);

            case MacroPatternGroupNode grpNode:
            {
                if (pos >= tokens.Count || tokens[pos].Kind != grpNode.OpenDelimiter.Kind)
                    return false;

                int closePos = FindMatchingDelimiter(tokens, pos, grpNode.OpenDelimiter.Kind, grpNode.CloseDelimiter.Kind);
                if (closePos < 0)
                    return false;

                return MatchSequence(
                    grpNode.Inner,
                    0,
                    tokens,
                    pos + 1,
                    bindings,
                    sourceText,
                    (innerEnd, afterInner) =>
                        innerEnd == closePos && MatchSequence(nodes, nodeIdx + 1, tokens, closePos + 1, afterInner, sourceText, onEnd));
            }

            case MacroPatternRepeatNode repNode:
            {
                var boundNames = CollectBoundVariableNames(repNode.Inner);
                return MatchRepeat(
                    repNode,
                    tokens,
                    pos,
                    bindings,
                    boundNames,
                    [],
                    sourceText,
                    (afterRepPos, afterRepBindings) =>
                        MatchSequence(nodes, nodeIdx + 1, tokens, afterRepPos, afterRepBindings, sourceText, onEnd));
            }

            case MacroPatternBindNode bindNode:
                if (bindNode.Parameter.IsVariadic)
                    return MatchVariadicBind(nodes, nodeIdx, bindNode, tokens, pos, bindings, sourceText, minItems: 0, onEnd);

                return MatchSingleBind(nodes, nodeIdx, bindNode, tokens, pos, bindings, sourceText, onEnd);

            default:
                return false;
        }
    }

    /// <summary>Matches a quantified repetition pattern node (<c>*</c>, <c>+</c>, or <c>?</c>) with optional separator tokens and backtracking.</summary>
    private static bool MatchRepeat(
        MacroPatternRepeatNode rep,
        IReadOnlyList<Token> tokens,
        int pos,
        MacroMatchBindings outerBindings,
        List<SymbolPart> boundNames,
        List<MacroMatchBindings> iterationsSoFar,
        SourceText sourceText,
        Func<int, MacroMatchBindings, bool> onDone)
    {
        bool canStopHere = rep.Quantifier switch
        {
            MacroRepeatKind.ZeroOrMore => true,
            MacroRepeatKind.Optional => true,
            MacroRepeatKind.OneOrMore => iterationsSoFar.Count >= 1,
            _ => true
        };

        bool allowMore = rep.Quantifier != MacroRepeatKind.Optional || iterationsSoFar.Count == 0;

        if (allowMore)
        {
            // Check separator before 2nd+ iteration when a separator token is specified.
            int iterStart = pos;
            bool needSep = iterationsSoFar.Count > 0 && rep.SeparatorToken is not null;
            if (!needSep || (iterStart < tokens.Count && TokensMatch(rep.SeparatorToken!, tokens[iterStart])))
            {
                int bodyStart = needSep ? iterStart + 1 : iterStart;
                var iterBindings = outerBindings.Clone();
                bool matchedMore = MatchSequence(
                    rep.Inner,
                    0,
                    tokens,
                    bodyStart,
                    iterBindings,
                    sourceText,
                    (iterEnd, completedIter) =>
                    {
                        if (iterEnd <= pos && !needSep)
                            return false;

                        iterationsSoFar.Add(completedIter);
                        bool ok = MatchRepeat(rep, tokens, iterEnd, outerBindings, boundNames, iterationsSoFar, sourceText, onDone);
                        iterationsSoFar.RemoveAt(iterationsSoFar.Count - 1);
                        return ok;
                    });
                if (matchedMore)
                    return true;
            }
        }

        if (!canStopHere)
            return false;

        var doneBindings = outerBindings.Clone();
        var iterCopy = new List<MacroMatchBindings>(iterationsSoFar);
        foreach (var part in boundNames)
            doneBindings.RepeatGroups[part] = iterCopy;

        return onDone(pos, doneBindings);
    }

    /// <summary>Matches a legacy comma-separated <c>...</c> variadic binding node with backtracking over candidate items.</summary>
    private static bool MatchVariadicBind(
        IReadOnlyList<MacroPatternNode> nodes,
        int nodeIdx,
        MacroPatternBindNode bindNode,
        IReadOnlyList<Token> tokens,
        int pos,
        MacroMatchBindings bindings,
        SourceText sourceText,
        int minItems,
        Func<int, MacroMatchBindings, bool> onEnd)
    {
        var items = new List<IReadOnlyList<Token>>();
        var part = new SymbolPart(bindNode.Parameter.Name);

        bool RecurseItems(int curPos, bool expectItem)
        {
            if (expectItem)
            {
                var candidates = GetFragmentCandidates(
                    bindNode.Parameter.Kind,
                    tokens,
                    curPos,
                    followToken: null,
                    isCommaSeparated: true,
                    sourceText);

                foreach (var (endPos, captured) in candidates)
                {
                    if (endPos <= curPos)
                        continue;

                    items.Add(captured);
                    if (endPos < tokens.Count && tokens[endPos].Kind is TokenKind.Comma)
                    {
                        if (RecurseItems(endPos + 1, expectItem: true))
                            return true;
                    }

                    if (items.Count >= minItems)
                    {
                        var next = bindings.Clone();
                        next.VariadicPacks[part] = new List<IReadOnlyList<Token>>(items);
                        if (MatchSequence(nodes, nodeIdx + 1, tokens, endPos, next, sourceText, onEnd))
                            return true;
                    }

                    items.RemoveAt(items.Count - 1);
                }

                return false;
            }

            if (items.Count >= minItems)
            {
                var done = bindings.Clone();
                done.VariadicPacks[part] = new List<IReadOnlyList<Token>>(items);
                if (MatchSequence(nodes, nodeIdx + 1, tokens, curPos, done, sourceText, onEnd))
                    return true;
            }

            return false;
        }

        if (minItems == 0 && (pos >= tokens.Count || nodeIdx + 1 < nodes.Count))
        {
            if (RecurseItems(pos, expectItem: true))
                return true;
            return RecurseItems(pos, expectItem: false);
        }

        return RecurseItems(pos, expectItem: true);
    }

    /// <summary>Matches a single scalar parameter binding node against candidate token fragments.</summary>
    private static bool MatchSingleBind(
        IReadOnlyList<MacroPatternNode> nodes,
        int nodeIdx,
        MacroPatternBindNode bindNode,
        IReadOnlyList<Token> tokens,
        int pos,
        MacroMatchBindings bindings,
        SourceText sourceText,
        Func<int, MacroMatchBindings, bool> onEnd)
    {
        Token? followToken = GetExpectedFollowToken(nodes, nodeIdx + 1);
        var candidates = GetFragmentCandidates(
            bindNode.Parameter.Kind,
            tokens,
            pos,
            followToken,
            isCommaSeparated: false,
            sourceText);

        var part = new SymbolPart(bindNode.Parameter.Name);
        foreach (var (endPos, captured) in candidates)
        {
            var next = bindings.Clone();
            next.Scalars[part] = new CapturedFragment(captured, bindNode.Parameter.Kind);
            if (MatchSequence(nodes, nodeIdx + 1, tokens, endPos, next, sourceText, onEnd))
                return true;
        }

        return false;
    }

    /// <summary>Produces candidate token slices and end positions for a parameter of the specified <paramref name="kind"/>.</summary>
    private static List<(int EndPos, IReadOnlyList<Token> Captured)> GetFragmentCandidates(
        MacroParameterKind kind,
        IReadOnlyList<Token> tokens,
        int pos,
        Token? followToken,
        bool isCommaSeparated,
        SourceText sourceText)
    {
        var results = new List<(int, IReadOnlyList<Token>)>();

        if (kind is MacroParameterKind.Visibility)
        {
            if (pos < tokens.Count &&
                tokens[pos].MatchingKind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or MatchingKeywordKind.Protected)
            {
                results.Add((pos + 1, [tokens[pos]]));
            }
            results.Add((pos, []));
            return results;
        }

        if (pos >= tokens.Count)
            return results;

        if (kind is MacroParameterKind.Identifier)
        {
            if (tokens[pos].Kind is TokenKind.Identifier)
                results.Add((pos + 1, [tokens[pos]]));
            return results;
        }

        if (kind is MacroParameterKind.SingleToken)
        {
            results.Add((pos + 1, [tokens[pos]]));
            return results;
        }

        if (kind is MacroParameterKind.Literal)
        {
            if (IsLiteralToken(tokens[pos]))
                results.Add((pos + 1, [tokens[pos]]));
            else if (pos + 1 < tokens.Count &&
                     tokens[pos].Kind is TokenKind.Minus &&
                     tokens[pos + 1].Kind is TokenKind.Integer or TokenKind.Float or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat)
                results.Add((pos + 2, [tokens[pos], tokens[pos + 1]]));
            return results;
        }

        if (kind is MacroParameterKind.TokenStream)
        {
            int limit = isCommaSeparated ? FindTopLevelComma(tokens, pos) : tokens.Count;
            for (int end = pos + 1; end <= limit; end++)
            {
                if (followToken is not null && (end >= tokens.Count || !TokensMatch(followToken, tokens[end])))
                    continue;
                results.Add((end, SliceTokens(tokens, pos, end - pos)));
            }
            if (results.Count == 0 && limit > pos)
            {
                for (int end = pos + 1; end <= limit; end++)
                    results.Add((end, SliceTokens(tokens, pos, end - pos)));
            }
            return results;
        }

        // Parser-backed fragments: Expression, Type, Statement, Block, Pattern, Path, Attribute
        int maxEnd = isCommaSeparated ? FindTopLevelComma(tokens, pos) : tokens.Count;
        if (maxEnd <= pos)
            return results;

        var fullSlice = SliceTokens(tokens, pos, maxEnd - pos);
        int fullConsumed = 0;
        if (TryParseSlice(kind, fullSlice, sourceText, out fullConsumed) && fullConsumed > 0)
        {
            results.Add((pos + fullConsumed, SliceTokens(tokens, pos, fullConsumed)));
        }

        // Fallback candidates up to matching follow-token positions for patterns such as `($a: expr + $b: expr)`.
        if (followToken is not null)
        {
            for (int cut = maxEnd - 1; cut > pos; cut--)
            {
                if (!TokensMatch(followToken, tokens[cut]))
                    continue;
                if (pos + fullConsumed == cut)
                    continue;

                var subSlice = SliceTokens(tokens, pos, cut - pos);
                if (TryParseSlice(kind, subSlice, sourceText, out int subConsumed) && subConsumed == cut - pos)
                {
                    results.Add((cut, subSlice));
                }
            }
        }

        return results;
    }

    /// <summary>Attempts to parse a token slice as a macro fragment of the given kind without emitting diagnostics.</summary>
    private static bool TryParseSlice(MacroParameterKind kind, List<Token> slice, SourceText sourceText, out int consumed)
    {
        var parseDiags = new DiagnosticsManager(sourceText);
        var parser = new Parser(sourceText, parseDiags);
        var (success, consumedCount) = parser.TryParseMacroFragment(kind, slice);
        consumed = consumedCount;
        return success && parseDiags.Diagnostics.Count == 0;
    }

    /// <summary>Returns the immediate expected literal or opening delimiter token at <paramref name="nextIdx"/>, if deterministic.</summary>
    private static Token? GetExpectedFollowToken(IReadOnlyList<MacroPatternNode> nodes, int nextIdx)
    {
        if (nextIdx >= nodes.Count)
            return null;

        return nodes[nextIdx] switch
        {
            MacroPatternTokenNode tok => tok.Token,
            MacroPatternGroupNode grp => grp.OpenDelimiter,
            _ => null
        };
    }

    /// <summary>Collects all bound variable names declared anywhere inside the given pattern node sequence.</summary>
    private static List<SymbolPart> CollectBoundVariableNames(IReadOnlyList<MacroPatternNode> nodes)
    {
        var result = new List<SymbolPart>();
        CollectBoundNamesRecursive(nodes, result);
        return result;
    }

    /// <summary>Recursively appends all bound variable names found in <paramref name="nodes"/> to <paramref name="result"/>.</summary>
    private static void CollectBoundNamesRecursive(IReadOnlyList<MacroPatternNode> nodes, List<SymbolPart> result)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case MacroPatternBindNode bind when bind.Parameter.DollarToken is not null:
                    result.Add(new SymbolPart(bind.Parameter.Name));
                    break;
                case MacroPatternGroupNode grp:
                    CollectBoundNamesRecursive(grp.Inner, result);
                    break;
                case MacroPatternRepeatNode rep:
                    CollectBoundNamesRecursive(rep.Inner, result);
                    break;
            }
        }
    }

    /// <summary>
    /// Compares an expected pattern token against an actual invocation token by kind and (for identifiers/literals) ordinal text value.
    /// </summary>
    /// <param name="expected">The pattern token.</param>
    /// <param name="actual">The invocation token.</param>
    /// <returns><c>true</c> if the tokens match; otherwise <c>false</c>.</returns>
    public static bool TokensMatch(Token expected, Token actual)
    {
        if (expected.Kind != actual.Kind)
            return false;

        if (expected.Kind is TokenKind.Identifier or TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char
            or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedString or TokenKind.SuffixedChar)
        {
            return string.Equals(expected.Value, actual.Value, StringComparison.Ordinal);
        }

        return true;
    }

    /// <summary>Finds the index of the closing delimiter matching the opening delimiter at <paramref name="openIdx"/>, or <c>-1</c> if unbalanced.</summary>
    private static int FindMatchingDelimiter(IReadOnlyList<Token> tokens, int openIdx, TokenKind openKind, TokenKind closeKind)
    {
        int depth = 0;
        for (int i = openIdx; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == openKind) depth++;
            else if (tokens[i].Kind == closeKind)
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    /// <summary>Finds the index of the next top-level comma (depth 0 across parens, brackets, and braces) starting at <paramref name="start"/>, or <c>tokens.Count</c>.</summary>
    private static int FindTopLevelComma(IReadOnlyList<Token> tokens, int start)
    {
        int paren = 0, bracket = 0, brace = 0;
        for (int i = start; i < tokens.Count; i++)
        {
            var k = tokens[i].Kind;
            if (paren == 0 && bracket == 0 && brace == 0 && k is TokenKind.Comma)
                return i;
            if (k is TokenKind.LeftParen) paren++;
            else if (k is TokenKind.RightParen && paren > 0) paren--;
            else if (k is TokenKind.LeftBracket) bracket++;
            else if (k is TokenKind.RightBracket && bracket > 0) bracket--;
            else if (k is TokenKind.LeftBrace) brace++;
            else if (k is TokenKind.RightBrace && brace > 0) brace--;
        }
        return tokens.Count;
    }

    /// <summary>Copies <paramref name="length"/> tokens starting at <paramref name="start"/> into a new list.</summary>
    private static List<Token> SliceTokens(IReadOnlyList<Token> tokens, int start, int length)
    {
        var slice = new List<Token>(length);
        for (int i = 0; i < length; i++)
            slice.Add(tokens[start + i]);
        return slice;
    }

    /// <summary>Determines whether <paramref name="token"/> is a literal token or boolean/null literal keyword.</summary>
    private static bool IsLiteralToken(Token token) =>
        token.Kind is TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char
            or TokenKind.SuffixedInteger or TokenKind.SuffixedFloat or TokenKind.SuffixedString or TokenKind.SuffixedChar ||
        token.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False or MatchingKeywordKind.Null;
}
