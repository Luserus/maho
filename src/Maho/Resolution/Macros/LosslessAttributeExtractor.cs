using System;
using System.Collections.Generic;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Macros;

internal sealed record ExtractedAttributeMacroInvocation(
    ProcMacroKind Kind,
    NamedSyntax MacroName,
    IReadOnlyList<IReadOnlyList<Token>> ProcArguments,
    Token AnchorToken,
    TextSpan SiteSpan,
    SourceText? SiteSource,
    IReadOnlyList<AttributeListSyntax> UpdatedAttributes,
    bool StripMacroAttribute);

/// <summary>
/// Losslessly extracts <c>[$Attr]</c> and contextual <c>[derive(...)]</c> invocations directly from
/// parsed AST tokens using <see cref="SyntaxTokenCollector"/>, without raw source-text slicing or re-lexing.
/// </summary>
internal static class LosslessAttributeExtractor
{
    public static bool TryExtractFromTopLevel(TopLevel member, SourceText fallbackSource, out ExtractedAttributeMacroInvocation? extracted)
    {
        extracted = null;
        if (!TryGetAttributeLists(member, out var lists) || lists.Count == 0)
            return false;

        return TryExtractCore(member, lists, fallbackSource, out extracted);
    }

    public static bool TryExtractFromMember(Member member, SourceText fallbackSource, out ExtractedAttributeMacroInvocation? extracted)
    {
        extracted = null;
        if (!TryGetAttributeLists(member, out var lists) || lists.Count == 0)
            return false;

        return TryExtractCore(member, lists, fallbackSource, out extracted);
    }

    public static bool TryExtractFromLocal(Local local, SourceText fallbackSource, out ExtractedAttributeMacroInvocation? extracted)
    {
        extracted = null;
        if (!TryGetAttributeLists(local, out var lists) || lists.Count == 0)
            return false;

        return TryExtractCore(local, lists, fallbackSource, out extracted);
    }

    public static void ApplyUpdatedAttributes(SyntaxNode declNode, IReadOnlyList<AttributeListSyntax> updated)
    {
        switch (declNode)
        {
            case TopLevelTypeDeclaration t: t.Type.Attributes = updated; break;
            case TopLevelFunctionDeclaration f: f.Function.Attributes = updated; break;
            case TopLevelVariableDeclaration v: v.Declaration.Attributes = updated; break;
            case TopLevelConstantDeclaration c: c.Declaration.Attributes = updated; break;
            case TopLevelExtensionDeclaration e: e.Extension.Attributes = updated; break;
            case MemberTypeDeclaration mt: mt.Type.Attributes = updated; break;
            case MemberFunctionDeclaration mf: mf.Function.Attributes = updated; break;
            case MemberFieldDeclaration mfl: mfl.Declaration.Attributes = updated; break;
            case MemberConstantDeclaration mc: mc.Declaration.Attributes = updated; break;
            case MemberPropertyDeclaration mp: mp.Attributes = updated; break;
            case LocalTypeDeclaration lt: lt.Type.Attributes = updated; break;
            case LocalFunctionDeclaration lf: lf.Function.Attributes = updated; break;
            case LocalVariableDeclarationStatement lv: lv.Declaration.Attributes = updated; break;
            case LocalConstantDeclaration lc: lc.Declaration.Attributes = updated; break;
        }
    }

    private static bool TryGetAttributeLists(SyntaxNode node, out IReadOnlyList<AttributeListSyntax> lists)
    {
        lists = node switch
        {
            TopLevelTypeDeclaration t => t.Type.Attributes,
            TopLevelFunctionDeclaration f => f.Function.Attributes,
            TopLevelVariableDeclaration v => v.Declaration.Attributes,
            TopLevelConstantDeclaration c => c.Declaration.Attributes,
            TopLevelExtensionDeclaration e => e.Extension.Attributes,
            MemberTypeDeclaration mt => mt.Type.Attributes,
            MemberFunctionDeclaration mf => mf.Function.Attributes,
            MemberFieldDeclaration mfl => mfl.Declaration.Attributes,
            MemberConstantDeclaration mc => mc.Declaration.Attributes,
            MemberPropertyDeclaration mp => mp.Attributes,
            LocalTypeDeclaration lt => lt.Type.Attributes,
            LocalFunctionDeclaration lf => lf.Function.Attributes,
            LocalVariableDeclarationStatement lv => lv.Declaration.Attributes,
            LocalConstantDeclaration lc => lc.Declaration.Attributes,
            _ => []
        };
        return lists.Count > 0;
    }

    private static bool TryExtractCore(
        SyntaxNode declNode,
        IReadOnlyList<AttributeListSyntax> attributeLists,
        SourceText fallbackSource,
        out ExtractedAttributeMacroInvocation? extracted)
    {
        extracted = null;

        for (int listIdx = 0; listIdx < attributeLists.Count; listIdx++)
        {
            var list = attributeLists[listIdx];
            for (int appIdx = 0; appIdx < list.Attributes.Count; appIdx++)
            {
                var app = list.Attributes[appIdx];

                // 1. Transformative attribute proc macro: [$Name] or [$Name(args...)]
                if (app.IsMacroAttribute)
                {
                    var argsTokens = CollectSeparatedExpressionTokens(app.Arguments);
                    var itemTokens = CollectTargetTokensWithoutAttribute(declNode, list, app, appIdx);

                    var anchor = app.DollarToken ?? GetTrailingNameToken(app.Name, fallbackSource);
                    var siteSpan = app.GetSpan() ?? list.GetSpan() ?? declNode.GetSpan() ?? default;
                    var siteSource = anchor.Source ?? declNode.GetSource() ?? fallbackSource;

                    extracted = new ExtractedAttributeMacroInvocation(
                        ProcMacroKind.Attribute,
                        app.Name,
                        [argsTokens, itemTokens],
                        anchor,
                        siteSpan,
                        siteSource,
                        attributeLists,
                        StripMacroAttribute: true);
                    return true;
                }

                // 2. Additive contextual derive macro: [derive(TraitA, TraitB)]
                if (app.DollarToken is null &&
                    app.Name is SimpleName { Name.Value: "derive" } &&
                    app.Arguments.Count > 0 &&
                    TryExtractDeriveName(app.Arguments[0], out var deriveName, out var anchorToken))
                {
                    var itemTokens = CollectTargetTokensWithoutAttribute(declNode, list, app, appIdx);
                    var updated = BuildAttributesWithoutDeriveArg(attributeLists, listIdx, appIdx, argIndex: 0);
                    var siteSpan = app.Arguments[0].GetSpan() ?? app.GetSpan() ?? default;
                    var siteSource = anchorToken.Source ?? declNode.GetSource() ?? fallbackSource;

                    extracted = new ExtractedAttributeMacroInvocation(
                        ProcMacroKind.Derive,
                        deriveName!,
                        [itemTokens],
                        anchorToken,
                        siteSpan,
                        siteSource,
                        updated,
                        StripMacroAttribute: false);
                    return true;
                }
            }
        }

        return false;
    }

    private static bool TryExtractDeriveName(Expression expr, out NamedSyntax? name, out Token anchor)
    {
        switch (expr)
        {
            case NamedExpression ne:
                name = new SimpleName(ne.Identifier);
                anchor = ne.Identifier;
                return true;

            case ScopeResolutionExpression sre:
            {
                var simple = new SimpleName(sre.Member.Identifier);
                name = new ScopeQualifiedName(sre.Qualifier, sre.ColonColonToken, simple);
                anchor = sre.Member.Identifier;
                return true;
            }

            default:
                name = null;
                anchor = default!;
                return false;
        }
    }

    private static List<Token> CollectSeparatedExpressionTokens(SeparatedSyntaxList<Expression> expressions)
    {
        var tokens = new List<Token>();
        for (int i = 0; i < expressions.Count; i++)
        {
            tokens.AddRange(SyntaxTokenCollector.CollectTokens(expressions[i]));
            if (expressions.GetSeparator(i) is Token sep)
                tokens.Add(sep);
        }
        return tokens;
    }

    private static List<Token> CollectTargetTokensWithoutAttribute(
        SyntaxNode declNode,
        AttributeListSyntax containingList,
        AttributeApplication targetApp,
        int appIdx)
    {
        if (containingList.Attributes.Count <= 1)
        {
            return SyntaxTokenCollector.CollectTokens(
                declNode,
                n => ReferenceEquals(n, containingList));
        }

        Token? adjacentComma = appIdx < containingList.Attributes.Count - 1
            ? containingList.Attributes.GetSeparator(appIdx)
            : appIdx > 0
                ? containingList.Attributes.GetSeparator(appIdx - 1)
                : null;

        return SyntaxTokenCollector.CollectTokens(
            declNode,
            n => ReferenceEquals(n, targetApp) || (adjacentComma is not null && ReferenceEquals(n, adjacentComma)));
    }

    private static IReadOnlyList<AttributeListSyntax> BuildAttributesWithoutDeriveArg(
        IReadOnlyList<AttributeListSyntax> lists,
        int targetListIdx,
        int targetAppIdx,
        int argIndex)
    {
        var sourceList = lists[targetListIdx];
        var sourceApp = sourceList.Attributes[targetAppIdx];

        if (sourceApp.Arguments.Count > 1)
        {
            // Keep [derive(RemainingTraits...)] intact on the target declaration for subsequent iterations.
            var remainingArgs = new List<SyntaxNode>();
            for (int i = 0; i < sourceApp.Arguments.Count; i++)
            {
                if (i == argIndex)
                    continue;

                if (remainingArgs.Count > 0 && sourceApp.Arguments.GetSeparator(i - 1) is { } sep)
                    remainingArgs.Add(sep);

                remainingArgs.Add(sourceApp.Arguments[i]);
            }

            var updatedApp = new AttributeApplication(
                sourceApp.DollarToken,
                sourceApp.Name,
                sourceApp.OpenParen,
                new SeparatedSyntaxList<Expression>(remainingArgs),
                sourceApp.CloseParen);

            var updatedApps = ReplaceAttributeInList(sourceList, targetAppIdx, updatedApp);
            return ReplaceListInLists(lists, targetListIdx, updatedApps);
        }

        // Last derive argument consumed: drop the `derive(...)` attribute (and entire `[...]` if it was alone).
        if (sourceList.Attributes.Count <= 1)
        {
            var result = new List<AttributeListSyntax>(lists.Count - 1);
            for (int i = 0; i < lists.Count; i++)
            {
                if (i != targetListIdx)
                    result.Add(lists[i]);
            }
            return result;
        }

        var remainingApps = new List<SyntaxNode>();
        for (int i = 0; i < sourceList.Attributes.Count; i++)
        {
            if (i == targetAppIdx)
                continue;

            if (remainingApps.Count > 0 && sourceList.Attributes.GetSeparator(i - 1) is { } sep)
                remainingApps.Add(sep);

            remainingApps.Add(sourceList.Attributes[i]);
        }

        var shrunkList = new AttributeListSyntax(
            sourceList.OpenBracket,
            new SeparatedSyntaxList<AttributeApplication>(remainingApps),
            sourceList.CloseBracket);

        return ReplaceListInLists(lists, targetListIdx, shrunkList);
    }

    private static AttributeListSyntax ReplaceAttributeInList(AttributeListSyntax list, int idx, AttributeApplication replacement)
    {
        var nodes = new List<SyntaxNode>();
        for (int i = 0; i < list.Attributes.Count; i++)
        {
            nodes.Add(i == idx ? replacement : list.Attributes[i]);
            if (list.Attributes.GetSeparator(i) is { } sep)
                nodes.Add(sep);
        }
        return new AttributeListSyntax(list.OpenBracket, new SeparatedSyntaxList<AttributeApplication>(nodes), list.CloseBracket);
    }

    private static IReadOnlyList<AttributeListSyntax> ReplaceListInLists(
        IReadOnlyList<AttributeListSyntax> lists,
        int idx,
        AttributeListSyntax replacement)
    {
        var result = new AttributeListSyntax[lists.Count];
        for (int i = 0; i < lists.Count; i++)
            result[i] = i == idx ? replacement : lists[i];
        return result;
    }

    private static Token GetTrailingNameToken(NamedSyntax name, SourceText fallback) => name switch
    {
        SimpleName s => s.Name,
        GenericName g => g.Name,
        QualifiedName q when q.Parts.Count > 0 => GetTrailingNameToken(q.Parts[^1], fallback),
        ScopeQualifiedName sq => GetTrailingNameToken(sq.MemberName, fallback),
        _ => new Token(fallback, default, TokenKind.Identifier, [], [])
    };
}
