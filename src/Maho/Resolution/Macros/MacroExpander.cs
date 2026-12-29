using System;
using System.Collections.Generic;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Macros;

/// <summary>
/// Core macro expansion engine. Evaluates macro invocations against multi-arm definitions,
/// performs pattern matching, variadic unrolling, hygienic alpha-renaming, and snippet parsing.
/// Uses zero string allocation for symbol identification and matching.
/// </summary>
internal sealed class MacroExpander
{
    private readonly DiagnosticsManager diagnostics;
    private readonly ulong recursionLimit;
    private readonly Dictionary<SymbolPart, MacroDeclaration> macroTable;
    private readonly HashSet<string> intrinsicMacroAttributeNames;
    private readonly ResolutionContext? context;
    private readonly MacroScopeIndex? scopeIndex;
    private IProcMacroEvaluator procEvaluator;
    internal ResolutionContext? Context => context;

    /// <summary>
    /// Initializes a new <see cref="MacroExpander"/> with macro definitions, hygiene context, and procedural macro evaluator.
    /// </summary>
    /// <param name="diagnostics">Diagnostics manager for reporting expansion and syntax errors.</param>
    /// <param name="recursionLimit">Maximum nested macro expansion depth (0 disables the limit).</param>
    /// <param name="macroTable">Registry of declarative macros keyed by unqualified name.</param>
    /// <param name="context">Optional resolution context used for syntax-context hygiene and invocation site tracking.</param>
    /// <param name="intrinsicMacroAttributeNames">Attribute names recognizing built-in intrinsic macros.</param>
    /// <param name="scopeIndex">Optional scope index for qualified and visibility-checked macro lookup.</param>
    /// <param name="procEvaluator">Optional procedural macro evaluator; defaults to <see cref="BaselineProcMacroEvaluator"/>.</param>
    public MacroExpander(
        DiagnosticsManager diagnostics,
        ulong recursionLimit,
        Dictionary<SymbolPart, MacroDeclaration> macroTable,
        ResolutionContext? context = null,
        HashSet<string>? intrinsicMacroAttributeNames = null,
        MacroScopeIndex? scopeIndex = null,
        IProcMacroEvaluator? procEvaluator = null)
    {
        this.diagnostics = diagnostics;
        this.recursionLimit = recursionLimit;
        this.macroTable = macroTable;
        this.context = context;
        this.intrinsicMacroAttributeNames = intrinsicMacroAttributeNames ?? new HashSet<string>(StringComparer.Ordinal) { KnownIntrinsics.IntrinsicMacroAttribute };
        this.scopeIndex = scopeIndex;
        this.procEvaluator = procEvaluator ?? new BaselineProcMacroEvaluator(this);
    }

    /// <summary>Replaces the procedural macro evaluator used during function-like, attribute, and derive macro expansion.</summary>
    internal void SetProcMacroEvaluator(IProcMacroEvaluator evaluator) => procEvaluator = evaluator;

    /// <summary>Registers a declarative macro in the unqualified macro table.</summary>
    public void RegisterMacro(MacroDeclaration macro) => macroTable[new SymbolPart(macro.Name)] = macro;

    /// <summary>Determines whether an unqualified declarative macro with the specified name is registered.</summary>
    public bool HasMacro(SymbolPart name) => macroTable.ContainsKey(name);

    private readonly HashSet<MacroInvocationExpression> failedInvocations = [];
    private readonly HashSet<AttributeApplication> failedAttributeApps = new(ReferenceEqualityComparer.Instance);

    /// <summary>Computes the source span covering the <c>$</c> token through the macro name.</summary>
    private static TextSpan GetMacroSpan(MacroInvocationExpression invocation)
    {
        int end = invocation.Name.GetSpan()?.End ?? invocation.DollarToken.Span.End;
        return TextSpan.FromBounds(invocation.DollarToken.Span.Start, end);
    }

    /// <summary>Computes the full source span of a macro invocation from <c>$</c> through its closing delimiter.</summary>
    private static TextSpan GetInvocationSpan(MacroInvocationExpression invocation)
    {
        int end = invocation.CloseDelimiter?.Span.End ?? invocation.Name.GetSpan()?.End ?? invocation.DollarToken.Span.End;
        return TextSpan.FromBounds(invocation.DollarToken.Span.Start, end);
    }

    /// <summary>Extracts the trailing identifier token of a <see cref="NamedSyntax"/>, synthesizing a fallback token if needed.</summary>
    private static Token GetTrailingNameToken(NamedSyntax name) => name switch
    {
        SimpleName s => s.Name,
        GenericName g => g.Name,
        ScopeQualifiedName sq => GetTrailingNameToken(sq.MemberName),
        QualifiedName q when q.Parts.Count > 0 => GetTrailingNameToken(q.Parts[^1]),
        _ => new Token(name.GetSource() ?? new SourceText(string.Empty), name.GetSpan() ?? default, TokenKind.Identifier, [], [], MatchingKeywordKind.None, name.ToString() ?? "")
    };

    /// <summary>Constructs an <see cref="ExpansionOrigin"/> for a declarative macro invocation and records the call site in the context.</summary>
    private ExpansionOrigin CreateOrigin(MacroDeclaration macro, MacroInvocationExpression invocation, SourceText sourceText, ExpansionOrigin? parentOrigin)
    {
        var invSpan = GetInvocationSpan(invocation);
        var invSource = invocation.DollarToken.Source ?? sourceText;
        var nameSpan = invocation.Name.GetSpan() ?? default;
        var nameSource = invocation.Name.GetSource() ?? invSource;
        if (context is not null && ReferenceEquals(nameSource, invSource) && nameSpan.Length > 0)
        {
            int start = invocation.DollarToken.Span.Length > 0 ? invocation.DollarToken.Span.Start : nameSpan.Start;
            var macroCallSpan = TextSpan.FromBounds(start, nameSpan.End);
            context.RecordMacroInvocationSite(nameSource, new ResolvedTree.MacroInvocationSite(macroCallSpan, macro.Name.Value, macro, null));
        }
        var defSpan = TextSpan.FromBounds(macro.MacroKeyword.Span.Start, macro.Name.Span.End);
        var defSource = macro.Name.Source ?? macro.GetSource();
        return new ExpansionOrigin(invocation.Name, invSpan, invSource, defSpan, defSource, parentOrigin);
    }

    /// <summary>Resolves a declarative macro invocation via scope index or unqualified table, enforcing accessibility and recursion limits.</summary>
    private MacroDeclaration? ResolveMacro(
        MacroInvocationExpression invocation,
        ulong currentDepth,
        SourceText sourceText,
        MacroLookupScope? lookupScope,
        bool reportIfNotFound = true)
    {
        MacroDeclaration? macro = null;
        if (scopeIndex is not null)
        {
            var (status, entry, _) = scopeIndex.Lookup(invocation.Name, lookupScope);
            if (status == MacroLookupStatus.Found && entry is not null)
            {
                macro = entry.Declaration;
            }
            else if (status == MacroLookupStatus.Inaccessible)
            {
                failedInvocations.Add(invocation);
                diagnostics.ReportInaccessibleMacro(GetMacroSpan(invocation), invocation.Name.ToString() ?? "", invocation.DollarToken.Source ?? sourceText);
                return null;
            }
        }

        if (macro is null && invocation.Name is SimpleName simple)
            macroTable.TryGetValue(new SymbolPart(simple.Name), out macro);

        if (macro is null)
        {
            if (reportIfNotFound)
            {
                failedInvocations.Add(invocation);
                diagnostics.ReportUnresolvedMacro(GetMacroSpan(invocation), invocation.Name.ToString() ?? "", invocation.DollarToken.Source ?? sourceText);
            }
            return null;
        }

        if (recursionLimit > 0 && currentDepth >= recursionLimit)
        {
            failedInvocations.Add(invocation);
            diagnostics.ReportMacroRecursionLimitExceeded(GetInvocationSpan(invocation), macro.Name.Value, recursionLimit, invocation.DollarToken.Source ?? sourceText);
            return null;
        }

        return macro;
    }

    /// <summary>Resolves a procedural macro declaration via <see cref="MacroScopeIndex"/>, reporting inaccessibility if denied.</summary>
    private ProcMacroDeclaration? ResolveProcMacro(
        NamedSyntax name,
        ProcMacroKind kind,
        MacroLookupScope? lookupScope,
        TextSpan siteSpan,
        SourceText siteSource,
        out bool wasInaccessible)
    {
        wasInaccessible = false;
        if (scopeIndex is null)
            return null;

        var (status, entry, _) = scopeIndex.LookupProcMacro(name, kind, lookupScope);
        if (status == MacroLookupStatus.Found && entry is not null)
            return entry.Declaration;

        if (status == MacroLookupStatus.Inaccessible)
        {
            wasInaccessible = true;
            diagnostics.ReportInaccessibleMacro(siteSpan, name.ToString() ?? "", siteSource);
        }

        return null;
    }

    /// <summary>Computes the source span covering the leading <c>$</c> (if present) and macro name of an attribute macro invocation.</summary>
    private static TextSpan GetAttributeMacroSpan(AttributeApplication app, NamedSyntax macroName, TextSpan fallbackSpan)
    {
        var nameSpan = macroName.GetSpan() ?? app.Name.GetSpan() ?? default;
        if (nameSpan.Length <= 0)
            return fallbackSpan;
        int start = app.DollarToken is { Span.Length: > 0 } dt ? dt.Span.Start : nameSpan.Start;
        return TextSpan.FromBounds(start, nameSpan.End);
    }

    /// <summary>Constructs an <see cref="ExpansionOrigin"/> pointing to a procedural macro invocation and its definition site, and records the invocation for tooling.</summary>
    private ExpansionOrigin CreateProcMacroOrigin(
        ProcMacroDeclaration procMacro,
        NamedSyntax callName,
        TextSpan callSpan,
        SourceText callSource,
        ExpansionOrigin? parentOrigin,
        TextSpan? siteHighlightSpan = null)
    {
        var nameSpan = callName.GetSpan() ?? default;
        var nameSource = callName.GetSource() ?? callSource;
        var recordedSpan = siteHighlightSpan ?? (nameSpan.Length > 0 ? nameSpan : callSpan);
        if (context is not null && ReferenceEquals(nameSource, callSource) && recordedSpan.Length > 0)
        {
            context.RecordMacroInvocationSite(
                nameSource,
                new ResolvedTree.MacroInvocationSite(recordedSpan, procMacro.Name.Value, null, null, false, procMacro));
        }

        var defSpan = TextSpan.FromBounds(procMacro.ProcMacroKeyword.Span.Start, procMacro.Name.Span.End);
        var defSource = procMacro.Name.Source ?? procMacro.GetSource();
        return new ExpansionOrigin(callName, callSpan, callSource, defSpan, defSource, parentOrigin);
    }

    /// <summary>Recursively stamps <paramref name="origin"/> onto <paramref name="node"/> and all of its child syntax nodes.</summary>
    private static void AttachOrigin(SyntaxNode? node, ExpansionOrigin origin)
    {
        if (node is null)
            return;

        node.ExpansionOrigin = origin;
        foreach ((_, SyntaxNode child) in SyntaxSpan.GetChildren(node))
        {
            AttachOrigin(child, origin);
        }
    }

    /// <summary>Looks up a declarative macro in the unqualified macro table by name.</summary>
    public MacroDeclaration? LookupMacro(SymbolPart name) =>
        macroTable.TryGetValue(name, out var macro) ? macro : null;

    /// <summary>Parses a macro-generated token snippet and forwards any diagnostics tagged with <paramref name="origin"/>.</summary>
    private T ParseSnippetWithOrigin<T>(SourceText sourceText, ExpansionOrigin origin, Func<Parser, T> parse)
    {
        var snippetDiagnostics = new DiagnosticsManager(sourceText);
        var parser = new Parser(sourceText, snippetDiagnostics);
        T result = parse(parser);

        foreach (var diag in snippetDiagnostics.Diagnostics)
            diagnostics.Report(diag.ExpansionOrigin is null ? diag.WithExpansionOrigin(origin) : diag);

        return result;
    }

    /// <summary>
    /// Expands a macro invocation in an expression context.
    /// </summary>
    public Expression ExpandExpression(MacroInvocationExpression invocation, ulong currentDepth, ExpansionOrigin? parentOrigin, SourceText sourceText, MacroLookupScope? lookupScope = null)
    {
        if (failedInvocations.Contains(invocation))
            return invocation;

        var macro = ResolveMacro(invocation, currentDepth, sourceText, lookupScope, reportIfNotFound: false);
        if (macro is null)
        {
            if (failedInvocations.Contains(invocation))
                return invocation;

            var invSource = invocation.DollarToken.Source ?? sourceText;
            var procMacro = ResolveProcMacro(invocation.Name, ProcMacroKind.Function, lookupScope, GetMacroSpan(invocation), invSource, out bool procInacc);
            if (procMacro is null)
            {
                failedInvocations.Add(invocation);
                if (!procInacc)
                    diagnostics.ReportUnresolvedMacro(GetMacroSpan(invocation), invocation.Name.ToString() ?? "", invSource);
                return invocation;
            }

            if (recursionLimit > 0 && currentDepth >= recursionLimit)
            {
                failedInvocations.Add(invocation);
                diagnostics.ReportMacroRecursionLimitExceeded(GetInvocationSpan(invocation), procMacro.Name.Value, recursionLimit, invSource);
                return invocation;
            }

            var procOrigin = CreateProcMacroOrigin(procMacro, invocation.Name, GetInvocationSpan(invocation), invSource, parentOrigin, GetMacroSpan(invocation));
            if (procEvaluator.EvaluateProcMacro(procMacro, [invocation.BodyTokens], procOrigin, invSource, diagnostics) is not { } procTokens)
            {
                failedInvocations.Add(invocation);
                return invocation;
            }

            Expression procExpr;
            if (procTokens.Count == 0)
            {
                var invSpan = GetInvocationSpan(invocation);
                procExpr = new TupleExpression(
                    new Token(invSource, new TextSpan(invSpan.Start, 0), TokenKind.LeftParen, [], []),
                    new SeparatedSyntaxList<Expression>([]),
                    new Token(invSource, new TextSpan(invSpan.End, 0), TokenKind.RightParen, [], []));
            }
            else
            {
                procExpr = LooksLikeStatementBlockTokens(procTokens)
                    ? ParseSnippetWithOrigin(sourceText, procOrigin, p => p.ParseBlockExpressionSnippet(procTokens))
                    : ParseSnippetWithOrigin(sourceText, procOrigin, p => p.ParseExpressionSnippet(procTokens));
            }
            AttachOrigin(procExpr, procOrigin);
            return procExpr;
        }

        var origin = CreateOrigin(macro, invocation, sourceText, parentOrigin);

        if (TryGetIntrinsicMacroKind(macro, out var intrinsicKind))
        {
            if (intrinsicKind is "Quote" or "QuoteSpanned")
                return invocation;

            if (TryExpandIntrinsicExpressionTokens(intrinsicKind, invocation, sourceText) is not { } intrinsicTokens)
            {
                failedInvocations.Add(invocation);
                return invocation;
            }

            var intrinsicExpr = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseExpressionSnippet(intrinsicTokens));
            AttachOrigin(intrinsicExpr, origin);
            return intrinsicExpr;
        }

        var (arm, substitutedTokensOpt) = MatchAndSubstitute(macro, invocation, sourceText);

        if (arm is null || substitutedTokensOpt is not { } substitutedTokens)
        {
            failedInvocations.Add(invocation);
            return invocation;
        }

        if (!arm.Template.IsExpression)
        {
            var blockExpr = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseBlockExpressionSnippet(substitutedTokens));

            if (blockExpr.FinalExpression is null)
            {
                // Block macro with statements cannot be used in expression context
                failedInvocations.Add(invocation);
                diagnostics.ReportInvalidMacroContext(GetInvocationSpan(invocation), macro.Name.Value, "an expression", "statements", invocation.DollarToken.Source ?? sourceText);

                return invocation;
            }

            AttachOrigin(blockExpr, origin);
            return blockExpr;
        }

        var expandedExpr = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseExpressionSnippet(substitutedTokens));
        AttachOrigin(expandedExpr, origin);
        return expandedExpr;
    }

    /// <summary>
    /// Expands a literal suffix macro cleanly with fresh template tokens, mark-set hygiene, and expansion origin.
    /// </summary>
    public Expression ExpandLiteralMacro(LiteralExpression literal, Token unsuffixedToken, LiteralMacroDeclaration literalMacro, SourceText sourceText)
    {
        var origin = new ExpansionOrigin(
            literalMacro.Suffix,
            literal.GetSpan() ?? default,
            literal.Literal.Source ?? sourceText,
            literalMacro.GetSpan(),
            literalMacro.GetSource(),
            literal.ExpansionOrigin);

        var bodyTokens = SyntaxTokenCollector.CollectTokens(literalMacro.Body);
        string paramName = literalMacro.ParameterIdentifier.Value;

        int expansionId = context?.SyntaxContexts.AllocateExpansionId() ?? 0;
        var templateContext = context is not null && expansionId != 0
            ? context.SyntaxContexts.PushExpansion(context.GetSyntaxContext(literalMacro), expansionId, literalMacro, isOpaque: true)
            : SyntaxContextId.Root;

        var templateTokensSet = new HashSet<Token>(ReferenceEqualityComparer.Instance);
        var substitutedBuilder = new TokenStreamBuilder(bodyTokens.Count);
        foreach (var token in bodyTokens)
        {
            if (token.Kind is TokenKind.Identifier && token.Value == paramName)
                substitutedBuilder.Add(unsuffixedToken);
            else
                substitutedBuilder.Add(CloneTemplateToken(token, expansionId, templateContext, templateTokensSet));
        }

        var substituted = ExpandIntrinsicTokenMacros(substitutedBuilder.ToTokenStream(transferOwnership: true), templateTokensSet, templateContext, sourceText);
        var expanded = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseExpressionSnippet(substituted));
        AttachOrigin(expanded, origin);
        return expanded;
    }

    /// <summary>
    /// Expands a macro invocation in a statement context, returning one or more statements.
    /// </summary>
    public List<Local> ExpandStatement(MacroInvocationExpression invocation, ulong currentDepth, ExpansionOrigin? parentOrigin, SourceText sourceText, MacroLookupScope? lookupScope = null)
    {
        if (failedInvocations.Contains(invocation))
            return [new LocalMacroInvocationDeclaration(invocation, null)];

        var macro = ResolveMacro(invocation, currentDepth, sourceText, lookupScope, reportIfNotFound: false);
        if (macro is null)
        {
            if (failedInvocations.Contains(invocation))
                return [new LocalMacroInvocationDeclaration(invocation, null)];

            var invSource = invocation.DollarToken.Source ?? sourceText;
            var procMacro = ResolveProcMacro(invocation.Name, ProcMacroKind.Function, lookupScope, GetMacroSpan(invocation), invSource, out bool procInacc);
            if (procMacro is null)
            {
                failedInvocations.Add(invocation);
                if (!procInacc)
                    diagnostics.ReportUnresolvedMacro(GetMacroSpan(invocation), invocation.Name.ToString() ?? "", invSource);
                return [new LocalMacroInvocationDeclaration(invocation, null)];
            }

            var procOrigin = CreateProcMacroOrigin(procMacro, invocation.Name, GetInvocationSpan(invocation), invSource, parentOrigin, GetMacroSpan(invocation));
            if (procEvaluator.EvaluateProcMacro(procMacro, [invocation.BodyTokens], procOrigin, invSource, diagnostics) is not { } procTokens)
            {
                failedInvocations.Add(invocation);
                return [new LocalMacroInvocationDeclaration(invocation, null)];
            }

            var procStmts = ParseSnippetWithOrigin(sourceText, procOrigin, p => p.ParseStatementsSnippet(procTokens));
            foreach (var stmt in procStmts)
            {
                if (stmt is LocalExpressionStatement exprStmt)
                    exprStmt.IsFinalExpression = false;
                AttachOrigin(stmt, procOrigin);
            }
            return procStmts;
        }

        var origin = CreateOrigin(macro, invocation, sourceText, parentOrigin);

        if (TryGetIntrinsicMacroKind(macro, out var intrinsicKind))
        {
            if (intrinsicKind is "Quote" or "QuoteSpanned")
                return [new LocalMacroInvocationDeclaration(invocation, null)];

            if (TryExpandIntrinsicExpressionTokens(intrinsicKind, invocation, sourceText) is not { } intrinsicTokens)
            {
                failedInvocations.Add(invocation);
                return [new LocalMacroInvocationDeclaration(invocation, null)];
            }

            var expr = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseExpressionSnippet(intrinsicTokens));
            AttachOrigin(expr, origin);
            var stmt = new LocalExpressionStatement(expr, new Token(sourceText, default, TokenKind.Semicolon, [], [])) { ExpansionOrigin = origin };
            return [stmt];
        }

        var (arm, substitutedTokensOpt) = MatchAndSubstitute(macro, invocation, sourceText);

        if (arm is null || substitutedTokensOpt is not { } substitutedTokens)
        {
            failedInvocations.Add(invocation);
            return [new LocalMacroInvocationDeclaration(invocation, null)];
        }

        List<Local> statements;

        if (arm.Template.IsExpression)
        {
            var expr = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseExpressionSnippet(substitutedTokens));
            AttachOrigin(expr, origin);
            var stmt = new LocalExpressionStatement(expr, new Token(sourceText, default, TokenKind.Semicolon, [], []))
            {
                ExpansionOrigin = origin
            };

            statements = [stmt];
        }
        else
        {
            statements = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseStatementsSnippet(substitutedTokens));

            foreach (var stmt in statements)
            {
                if (stmt is LocalExpressionStatement exprStmt)
                    exprStmt.IsFinalExpression = false;
                AttachOrigin(stmt, origin);
            }
        }

        return statements;
    }

    /// <summary>
    /// Expands a macro invocation in a member context, returning one or more members.
    /// </summary>
    public List<Member> ExpandMember(MacroInvocationExpression invocation, ulong currentDepth, ExpansionOrigin? parentOrigin, SourceText sourceText, MacroLookupScope? lookupScope = null)
    {
        if (failedInvocations.Contains(invocation))
            return [new MemberMacroInvocationDeclaration(invocation, null)];

        var macro = ResolveMacro(invocation, currentDepth, sourceText, lookupScope, reportIfNotFound: false);
        if (macro is null)
        {
            if (failedInvocations.Contains(invocation))
                return [new MemberMacroInvocationDeclaration(invocation, null)];

            var invSource = invocation.DollarToken.Source ?? sourceText;
            var procMacro = ResolveProcMacro(invocation.Name, ProcMacroKind.Function, lookupScope, GetMacroSpan(invocation), invSource, out bool procInacc);
            if (procMacro is null)
            {
                failedInvocations.Add(invocation);
                if (!procInacc)
                    diagnostics.ReportUnresolvedMacro(GetMacroSpan(invocation), invocation.Name.ToString() ?? "", invSource);
                return [new MemberMacroInvocationDeclaration(invocation, null)];
            }

            var procOrigin = CreateProcMacroOrigin(procMacro, invocation.Name, GetInvocationSpan(invocation), invSource, parentOrigin, GetMacroSpan(invocation));
            if (procEvaluator.EvaluateProcMacro(procMacro, [invocation.BodyTokens], procOrigin, invSource, diagnostics) is not { } procTokens)
            {
                failedInvocations.Add(invocation);
                return [new MemberMacroInvocationDeclaration(invocation, null)];
            }

            var procMembers = ParseSnippetWithOrigin(sourceText, procOrigin, p => p.ParseMembersSnippet(procTokens));
            foreach (var pm in procMembers)
            {
                AttachOrigin(pm, procOrigin);
                ExposePublicMemberDeclarationNames(pm);
            }
            return procMembers;
        }

        var (arm, substitutedTokensOpt) = MatchAndSubstitute(macro, invocation, sourceText);

        if (arm is null || substitutedTokensOpt is not { } substitutedTokens)
        {
            failedInvocations.Add(invocation);
            return [new MemberMacroInvocationDeclaration(invocation, null)];
        }

        var origin = CreateOrigin(macro, invocation, sourceText, parentOrigin);
        var members = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseMembersSnippet(substitutedTokens));

        foreach (var member in members)
        {
            AttachOrigin(member, origin);
            ExposePublicMemberDeclarationNames(member);
        }

        return members;
    }

    /// <summary>
    /// Expands a macro invocation in a top-level context, returning one or more top-level declarations.
    /// </summary>
    public List<TopLevel> ExpandTopLevel(MacroInvocationExpression invocation, ulong currentDepth, ExpansionOrigin? parentOrigin, SourceText sourceText, MacroLookupScope? lookupScope = null)
    {
        if (failedInvocations.Contains(invocation))
            return [new TopLevelMacroInvocationDeclaration(invocation, null)];

        var macro = ResolveMacro(invocation, currentDepth, sourceText, lookupScope, reportIfNotFound: false);
        if (macro is null)
        {
            if (failedInvocations.Contains(invocation))
                return [new TopLevelMacroInvocationDeclaration(invocation, null)];

            var invSource = invocation.DollarToken.Source ?? sourceText;
            var procMacro = ResolveProcMacro(invocation.Name, ProcMacroKind.Function, lookupScope, GetMacroSpan(invocation), invSource, out bool procInacc);
            if (procMacro is null)
            {
                failedInvocations.Add(invocation);
                if (!procInacc)
                    diagnostics.ReportUnresolvedMacro(GetMacroSpan(invocation), invocation.Name.ToString() ?? "", invSource);
                return [new TopLevelMacroInvocationDeclaration(invocation, null)];
            }

            var procOrigin = CreateProcMacroOrigin(procMacro, invocation.Name, GetInvocationSpan(invocation), invSource, parentOrigin, GetMacroSpan(invocation));
            if (procEvaluator.EvaluateProcMacro(procMacro, [invocation.BodyTokens], procOrigin, invSource, diagnostics) is not { } procTokens)
            {
                failedInvocations.Add(invocation);
                return [new TopLevelMacroInvocationDeclaration(invocation, null)];
            }

            var procTopLevels = ParseSnippetWithOrigin(sourceText, procOrigin, p => p.ParseTopLevelsSnippet(procTokens));
            foreach (var tl in procTopLevels)
            {
                AttachOrigin(tl, procOrigin);
                ExposePublicTopLevelDeclarationNames(tl);
            }
            return procTopLevels;
        }

        var (arm, substitutedTokensOpt) = MatchAndSubstitute(macro, invocation, sourceText);

        if (arm is null || substitutedTokensOpt is not { } substitutedTokens)
        {
            failedInvocations.Add(invocation);
            return [new TopLevelMacroInvocationDeclaration(invocation, null)];
        }

        var origin = CreateOrigin(macro, invocation, sourceText, parentOrigin);
        var topLevels = ParseSnippetWithOrigin(sourceText, origin, p => p.ParseTopLevelsSnippet(substitutedTokens));

        foreach (var topLevel in topLevels)
        {
            AttachOrigin(topLevel, origin);
            ExposePublicTopLevelDeclarationNames(topLevel);
        }

        return topLevels;
    }

    /// <summary>Matches the invocation against the declarative macro's arms and substitutes the first matching arm's template tokens.</summary>
    private (MacroArmSyntax? Arm, TokenStream? SubstitutedTokens) MatchAndSubstitute(
        MacroDeclaration macro,
        MacroInvocationExpression invocation,
        SourceText sourceText)
    {
        foreach (var arm in macro.Arms)
        {
            var match = MacroPatternMatcher.TryMatchArm(arm, invocation, sourceText);

            if (match is not null)
            {
                int expansionId = context?.SyntaxContexts.AllocateExpansionId() ?? 0;
                var templateContext = context is not null && expansionId != 0
                    ? context.SyntaxContexts.PushExpansion(context.GetSyntaxContext(macro), expansionId, macro, isOpaque: true)
                    : SyntaxContextId.Root;

                var substituted = SubstituteTokens(
                    arm.Template.Tokens,
                    match,
                    macro,
                    expansionId,
                    templateContext,
                    sourceText);
                return (arm, substituted);
            }
        }

        diagnostics.ReportNoMatchingMacroArm(
            GetInvocationSpan(invocation),
            macro.Name.Value,
            invocation.DollarToken.Source ?? sourceText);

        return (null, null);
    }

    /// <summary>Substitutes matched pattern bindings into <paramref name="templateTokens"/> and expands any nested intrinsic token macros.</summary>
    private TokenStream SubstituteTokens(
        TokenStream templateTokens,
        MacroMatchBindings bindings,
        MacroDeclaration? definingMacro,
        int expansionId,
        SyntaxContextId templateContext,
        SourceText sourceText)
    {
        var templateTokensSet = new HashSet<Token>(ReferenceEqualityComparer.Instance);
        var result = SubstituteTokensCore(
            templateTokens,
            bindings,
            expansionId,
            templateContext,
            templateTokensSet,
            sourceText);

        return ExpandIntrinsicTokenMacros(result, templateTokensSet, templateContext, sourceText);
    }

    /// <summary>Performs recursive template token substitution for repetitions, variadic spreads, <c>nameof</c> folding, and scalar bindings.</summary>
    private TokenStream SubstituteTokensCore(
        TokenStream templateTokens,
        MacroMatchBindings bindings,
        int expansionId,
        SyntaxContextId templateContext,
        HashSet<Token> templateTokensSet,
        SourceText sourceText)
    {
        var result = new TokenStreamBuilder(templateTokens.Count);
        int i = 0;

        while (i < templateTokens.Count)
        {
            // 1. Repetition unrolling: $( ... )..., $( ... )*, $( ... ),*, $( ... )+, $( ... )?
            if (templateTokens[i].Kind is TokenKind.Dollar &&
                i + 1 < templateTokens.Count &&
                templateTokens[i + 1].Kind is TokenKind.LeftParen)
            {
                if (templateTokens.TryFindMatchingDelimiter(i + 1, out int closeParenIdx) &&
                    TryReadTemplateRepetitionSuffix(templateTokens, closeParenIdx + 1, out Token? sepToken, out int suffixLen))
                {
                    var repetitionBody = templateTokens.Slice(i + 2, closeParenIdx - (i + 2));

                    // a) Prefer hierarchical RepeatGroups from `$(...) * / + / ?` patterns (supports multi-var & nesting).
                    var referencedRepeatGroup = FindReferencedRepeatGroup(repetitionBody, bindings.RepeatGroups);
                    if (referencedRepeatGroup is not null)
                    {
                        for (int elemIdx = 0; elemIdx < referencedRepeatGroup.Count; elemIdx++)
                        {
                            if (elemIdx > 0 && sepToken is not null)
                                result.Add(CloneTemplateToken(sepToken, expansionId, templateContext, templateTokensSet));

                            var unrolled = SubstituteTokensCore(
                                repetitionBody,
                                referencedRepeatGroup[elemIdx],
                                expansionId,
                                templateContext,
                                templateTokensSet,
                                sourceText);
                            result.AddRange(unrolled);
                        }

                        i = closeParenIdx + 1 + suffixLen;
                        continue;
                    }

                    // b) Legacy `...` variadic pack unrolling
                    var referencedPack = FindReferencedPack(repetitionBody, bindings.VariadicPacks);
                    if (referencedPack.HasValue && bindings.VariadicPacks.TryGetValue(referencedPack.Value, out var pack))
                    {
                        for (int elemIdx = 0; elemIdx < pack.Count; elemIdx++)
                        {
                            if (elemIdx > 0 && sepToken is not null)
                                result.Add(CloneTemplateToken(sepToken, expansionId, templateContext, templateTokensSet));

                            var elementBindings = bindings.Clone();
                            elementBindings.Scalars[referencedPack.Value] = new CapturedFragment(pack[elemIdx], MacroParameterKind.TokenStream);

                            foreach (var tokenPart in FindAllPackReferences(repetitionBody, referencedPack.Value))
                                elementBindings.Scalars[tokenPart] = new CapturedFragment(pack[elemIdx], MacroParameterKind.TokenStream);

                            var unrolled = SubstituteTokensCore(
                                repetitionBody,
                                elementBindings,
                                expansionId,
                                templateContext,
                                templateTokensSet,
                                sourceText);
                            result.AddRange(unrolled);
                        }
                    }

                    i = closeParenIdx + 1 + suffixLen;
                    continue;
                }
            }

            // 2. Check for in-place pack spread: $pack...
            if (templateTokens[i].Kind is TokenKind.Dollar &&
                i + 1 < templateTokens.Count &&
                templateTokens[i + 1].Kind is TokenKind.Identifier &&
                IsEllipsisAt(templateTokens, i + 2, out int spreadEllipsisLen))
            {
                var paramPart = new SymbolPart(templateTokens[i + 1]);

                if (bindings.VariadicPacks.TryGetValue(paramPart, out var pack))
                {
                    for (int elemIdx = 0; elemIdx < pack.Count; elemIdx++)
                    {
                        if (elemIdx > 0)
                            result.Add(CloneTemplateToken(new Token(sourceText, default, TokenKind.Comma, [], []), expansionId, templateContext, templateTokensSet));

                        result.AddRange(pack[elemIdx]);
                    }

                    i += 2 + spreadEllipsisLen;
                    continue;
                }
            }

            // 2.5 Check for nameof($param) folding
            if ((templateTokens[i].MatchingKind is MatchingKeywordKind.Nameof || templateTokens[i].Value == "nameof") &&
                i + 1 < templateTokens.Count &&
                templateTokens[i + 1].Kind is TokenKind.LeftParen)
            {
                if (templateTokens.TryFindMatchingDelimiter(i + 1, out int closeParenIdx) &&
                    closeParenIdx == i + 4 &&
                    templateTokens[i + 2].Kind is TokenKind.Dollar &&
                    templateTokens[i + 3].Kind is TokenKind.Identifier)
                {
                    var paramPart = new SymbolPart(templateTokens[i + 3]);
                    if (bindings.Scalars.TryGetValue(paramPart, out var captured) && captured.Tokens.Count > 0)
                    {
                        var targetToken = captured.Tokens[^1];
                        string targetName = targetToken.Value;
                        string quoted = $"\"{targetName}\"";
                        var stringToken = CloneTemplateToken(
                            new Token(
                                new SourceText(quoted),
                                new TextSpan(0, quoted.Length),
                                TokenKind.String,
                                templateTokens[i].LeadingTrivia,
                                templateTokens[closeParenIdx].TrailingTrivia),
                            expansionId,
                            templateContext,
                            templateTokensSet);

                        result.Add(stringToken);
                        i = closeParenIdx + 1;
                        continue;
                    }
                }
            }

            // 3. Scalar parameter substitution: $param (with precedence-preserving grouping for expr/type)
            if (templateTokens[i].Kind is TokenKind.Dollar && i + 1 < templateTokens.Count && templateTokens[i + 1].Kind is TokenKind.Identifier)
            {
                var paramPart = new SymbolPart(templateTokens[i + 1]);

                if (bindings.Scalars.TryGetValue(paramPart, out var captured))
                {
                    EmitCapturedFragment(result, captured, sourceText, templateTokens[i].Source);
                    i += 2;
                    continue;
                }
            }

            // Normal template token: clone and stamp with macro hygiene context
            result.Add(CloneTemplateToken(templateTokens[i], expansionId, templateContext, templateTokensSet));
            i++;
        }

        return result.ToTokenStream(transferOwnership: true);
    }

    /// <summary>Attempts to parse a template repetition suffix (<c>...</c>, or optional separator followed by <c>*</c>, <c>+</c>, or <c>?</c>).</summary>
    private static bool TryReadTemplateRepetitionSuffix(
        TokenStream tokens,
        int index,
        out Token? separatorToken,
        out int length)
    {
        if (IsEllipsisAt(tokens, index, out int ellipsisLen))
        {
            separatorToken = null;
            length = ellipsisLen;
            return true;
        }

        if (index + 1 < tokens.Count &&
            tokens[index].Kind is not (TokenKind.EndToken or TokenKind.Dollar or TokenKind.LeftParen or TokenKind.RightParen or TokenKind.LeftBracket or TokenKind.RightBracket or TokenKind.LeftBrace or TokenKind.RightBrace) &&
            tokens[index + 1].Kind is TokenKind.Asterisk or TokenKind.Plus or TokenKind.QuestionMark)
        {
            separatorToken = tokens[index];
            length = 2;
            return true;
        }

        if (index < tokens.Count && tokens[index].Kind is TokenKind.Asterisk or TokenKind.Plus or TokenKind.QuestionMark)
        {
            separatorToken = null;
            length = 1;
            return true;
        }

        separatorToken = null;
        length = 0;
        return false;
    }

    /// <summary>Finds the first repeat-group binding referenced by <c>$name</c> inside a repetition template body.</summary>
    private static List<MacroMatchBindings>? FindReferencedRepeatGroup(
        TokenStream tokens,
        Dictionary<SymbolPart, List<MacroMatchBindings>> repeatGroups)
    {
        for (int i = 0; i < tokens.Count - 1; i++)
        {
            if (tokens[i].Kind is TokenKind.Dollar && tokens[i + 1].Kind is TokenKind.Identifier)
            {
                var part = new SymbolPart(tokens[i + 1]);
                if (repeatGroups.TryGetValue(part, out var group))
                    return group;
            }
        }
        return null;
    }

    /// <summary>Appends a captured fragment's tokens to <paramref name="output"/>, wrapping in synthetic parentheses when needed to preserve precedence.</summary>
    private static void EmitCapturedFragment(TokenStreamBuilder output, CapturedFragment fragment, SourceText sourceText, SourceText? templateSource)
    {
        if (!NeedsPrecedenceGrouping(fragment))
        {
            output.AddRange(fragment.Tokens);
            return;
        }

        var spanSrc = fragment.Tokens[0].Source ?? templateSource ?? sourceText;
        output.Add(new Token(spanSrc, new TextSpan(fragment.Tokens[0].Span.Start, 0), TokenKind.LeftParen, [], []));
        output.AddRange(fragment.Tokens);
        output.Add(new Token(spanSrc, new TextSpan(fragment.Tokens[^1].Span.End, 0), TokenKind.RightParen, [], []));
    }

    /// <summary>Determines whether an expression or type fragment requires synthetic grouping parentheses to preserve operator precedence.</summary>
    private static bool NeedsPrecedenceGrouping(CapturedFragment fragment)
    {
        if (fragment.Tokens.Count <= 1)
            return false;

        if (fragment.Kind is not (MacroParameterKind.Expression or MacroParameterKind.Type))
            return false;

        // Already balanced `(...)`
        if (fragment.Tokens[0].Kind is TokenKind.LeftParen &&
            fragment.Tokens[^1].Kind is TokenKind.RightParen &&
            fragment.Tokens.TryFindMatchingDelimiter(0, out int closeIdx) &&
            closeIdx == fragment.Tokens.Count - 1)
            return false;

        int paren = 0, bracket = 0, brace = 0, angle = 0;
        for (int i = 0; i < fragment.Tokens.Count; i++)
        {
            var tok = fragment.Tokens[i];
            if (tok.Kind is TokenKind.LeftParen) { paren++; continue; }
            if (tok.Kind is TokenKind.RightParen && paren > 0) { paren--; continue; }
            if (tok.Kind is TokenKind.LeftBracket) { bracket++; continue; }
            if (tok.Kind is TokenKind.RightBracket && bracket > 0) { bracket--; continue; }
            if (tok.Kind is TokenKind.LeftBrace) { brace++; continue; }
            if (tok.Kind is TokenKind.RightBrace && brace > 0) { brace--; continue; }

            if (fragment.Kind == MacroParameterKind.Type)
            {
                if (tok.Kind is TokenKind.LessThanSign) { angle++; continue; }
                if (tok.Kind is TokenKind.GreaterThanSign && angle > 0) { angle--; continue; }
            }

            if (paren == 0 && bracket == 0 && brace == 0 && angle == 0)
            {
                if (fragment.Kind == MacroParameterKind.Type)
                {
                    if (tok.Kind is not (TokenKind.Identifier or TokenKind.Dot or TokenKind.Colon))
                        return true;
                }
                else
                {
                    // Identifiers, member dots, and scope colons form tight postfix/primary chains that work as lvalues and callees.
                    if (tok.Kind is not (TokenKind.Identifier or TokenKind.Dot or TokenKind.Colon or TokenKind.Integer or TokenKind.Float or TokenKind.String or TokenKind.Char))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>Clones a template token, stamps it with hygienic macro-expansion syntax context, and records it in <paramref name="templateTokensSet"/>.</summary>
    private Token CloneTemplateToken(Token token, int expansionId, SyntaxContextId templateContext, HashSet<Token> templateTokensSet)
    {
        var cloned = new Token(
            token.Source,
            token.Span,
            token.Kind,
            token.LeadingTrivia,
            token.TrailingTrivia,
            token.MatchingKind,
            token.CustomValue,
            token.IsEscapedIdentifier);

        if (context is not null && expansionId != 0)
        {
            var baseCtx = context.GetSyntaxContext(token);
            var stamped = baseCtx.IsRoot
                ? templateContext
                : context.SyntaxContexts.PushExpansion(baseCtx, expansionId, context.SyntaxContexts.GetDefinitionNode(templateContext), isOpaque: true);
            context.RegisterSyntaxContext(cloned, stamped);
        }

        templateTokensSet.Add(cloned);
        return cloned;
    }

    /// <summary>Clones a template token with macro hygiene context on behalf of a procedural <c>$Quote</c> evaluator.</summary>
    internal Token CloneTemplateTokenForQuote(Token token, int expansionId, SyntaxContextId templateContext, HashSet<Token> templateTokensSet) =>
        CloneTemplateToken(token, expansionId, templateContext, templateTokensSet);

    /// <summary>Expands intrinsic token-level macros (such as <c>$Concat</c>) inside tokens produced by a procedural <c>$Quote</c> evaluator.</summary>
    internal TokenStream ExpandIntrinsicTokenMacrosForQuote(
        TokenStream tokens,
        HashSet<Token> templateTokensSet,
        SyntaxContextId templateContext,
        SourceText sourceText) =>
        ExpandIntrinsicTokenMacros(tokens, templateTokensSet, templateContext, sourceText);

    /// <summary>Resolves a macro name and checks whether it refers to an intrinsic macro, outputting its intrinsic kind string.</summary>
    internal bool TryResolveIntrinsicMacroKind(NamedSyntax name, out string kind)
    {
        if (scopeIndex is not null)
        {
            var (status, entry, _) = scopeIndex.Lookup(name, null);
            if (status == MacroLookupStatus.Found && entry is not null)
                return TryGetIntrinsicMacroKind(entry.Declaration, out kind);
        }

        if (macroTable.TryGetValue(new SymbolPart(MacroScopeIndex.GetLastSegmentName(name)), out var macro))
            return TryGetIntrinsicMacroKind(macro, out kind);

        kind = string.Empty;
        return false;
    }

    /// <summary>Expands an attribute or derive procedural macro attached to a top-level declaration.</summary>
    internal bool TryExpandAttributeTopLevel(
        TopLevel originalNode,
        ExtractedAttributeMacroInvocation extracted,
        SourceText sourceText,
        MacroLookupScope? lookupScope,
        out List<TopLevel> resultNodes) =>
        TryExpandAttributeCore(
            originalNode,
            extracted,
            sourceText,
            lookupScope,
            static (p, toks) => p.ParseTopLevelsSnippet(toks),
            ExposePublicTopLevelDeclarationNames,
            out resultNodes);

    /// <summary>Expands an attribute or derive procedural macro attached to a member declaration.</summary>
    internal bool TryExpandAttributeMember(
        Member originalNode,
        ExtractedAttributeMacroInvocation extracted,
        SourceText sourceText,
        MacroLookupScope? lookupScope,
        out List<Member> resultNodes) =>
        TryExpandAttributeCore(
            originalNode,
            extracted,
            sourceText,
            lookupScope,
            static (p, toks) => p.ParseMembersSnippet(toks),
            ExposePublicMemberDeclarationNames,
            out resultNodes);

    /// <summary>Expands an attribute or derive procedural macro attached to a local declaration or statement.</summary>
    internal bool TryExpandAttributeLocal(
        Local originalNode,
        ExtractedAttributeMacroInvocation extracted,
        SourceText sourceText,
        MacroLookupScope? lookupScope,
        out List<Local> resultNodes) =>
        TryExpandAttributeCore(
            originalNode,
            extracted,
            sourceText,
            lookupScope,
            static (p, toks) => p.ParseStatementsSnippet(toks),
            null,
            out resultNodes);

    /// <summary>Shared implementation for resolving, evaluating, and parsing procedural attribute and intrinsic <c>[$Derive(...)]</c> macro invocations.</summary>
    private bool TryExpandAttributeCore<TNode>(
        TNode originalNode,
        ExtractedAttributeMacroInvocation extracted,
        SourceText sourceText,
        MacroLookupScope? lookupScope,
        Func<Parser, TokenStream, List<TNode>> parseSnippet,
        Action<TNode>? onGeneratedNode,
        out List<TNode> resultNodes) where TNode : SyntaxNode
    {
        resultNodes = [];
        var app = extracted.OriginalAttributes[extracted.ListIndex].Attributes[extracted.AppIndex];
        if (failedAttributeApps.Contains(app))
            return false;

        var siteSource = extracted.SiteSource ?? sourceText;
        var procMacro = ResolveProcMacro(extracted.MacroName, extracted.Kind, lookupScope, extracted.SiteSpan, siteSource, out bool procInacc);
        if (procMacro is null)
        {
            failedAttributeApps.Add(app);
            if (procInacc)
                return false;

            if (extracted.Kind == ProcMacroKind.Attribute)
            {
                bool hasDeclarative = (scopeIndex?.Lookup(extracted.MacroName, lookupScope).Status == MacroLookupStatus.Found) ||
                                      (extracted.MacroName is SimpleName s && macroTable.ContainsKey(new SymbolPart(s.Name)));
                if (hasDeclarative)
                {
                    diagnostics.ReportAttributeMacroRequiresProcMacro(extracted.SiteSpan, MacroScopeIndex.GetLastSegmentName(extracted.MacroName), siteSource);
                    return false;
                }
            }

            diagnostics.ReportUnresolvedMacro(extracted.SiteSpan, extracted.MacroName.ToString() ?? "", siteSource);
            return false;
        }

        if (TryGetIntrinsicMacroKind(procMacro, out var intrinsicKind) &&
            intrinsicKind == KnownIntrinsics.MacroDerive)
        {
            var deriveAttrSpan = GetAttributeMacroSpan(app, extracted.MacroName, extracted.SiteSpan);
            var deriveAttrSource = extracted.MacroName.GetSource() ?? siteSource;
            if (ReferenceEquals(deriveAttrSource, siteSource) && deriveAttrSpan.Length > 0)
            {
                context?.RecordMacroInvocationSite(
                    siteSource,
                    new ResolvedTree.MacroInvocationSite(deriveAttrSpan, procMacro.Name.Value, null, null, false, procMacro));
            }
            return TryExpandIntrinsicDeriveAttribute(
                originalNode,
                extracted,
                app,
                sourceText,
                lookupScope,
                parseSnippet,
                onGeneratedNode,
                out resultNodes);
        }

        var origin = CreateProcMacroOrigin(procMacro, extracted.MacroName, extracted.SiteSpan, siteSource, originalNode.ExpansionOrigin, GetAttributeMacroSpan(app, extracted.MacroName, extracted.SiteSpan));
        if (procEvaluator.EvaluateProcMacro(procMacro, extracted.ProcArguments, origin, siteSource, diagnostics) is not { } generatedTokens)
            return false;

        var parsed = ParseSnippetWithOrigin(siteSource, origin, p => parseSnippet(p, generatedTokens));
        foreach (var node in parsed)
        {
            AttachOrigin(node, origin);
            onGeneratedNode?.Invoke(node);
        }

        resultNodes.AddRange(parsed);
        return true;
    }

    /// <summary>Expands one trait argument from an intrinsic <c>[$Derive(TraitA, TraitB)]</c> attribute macro invocation.</summary>
    private bool TryExpandIntrinsicDeriveAttribute<TNode>(
        TNode originalNode,
        ExtractedAttributeMacroInvocation extracted,
        AttributeApplication app,
        SourceText sourceText,
        MacroLookupScope? lookupScope,
        Func<Parser, TokenStream, List<TNode>> parseSnippet,
        Action<TNode>? onGeneratedNode,
        out List<TNode> resultNodes) where TNode : SyntaxNode
    {
        resultNodes = [];
        var fallbackSource = extracted.SiteSource ?? sourceText;
        if (app.Arguments.Count == 0)
        {
            failedAttributeApps.Add(app);
            diagnostics.ReportInvalidDeriveMacroArgument(extracted.SiteSpan, "expected one or more 'procmacro derive' names inside '[$Derive(...)]'", fallbackSource);
            return false;
        }

        var firstArg = app.Arguments[0];
        if (!LosslessAttributeExtractor.TryExtractDeriveName(firstArg, out var deriveName, out var anchorToken) || deriveName is null)
        {
            failedAttributeApps.Add(app);
            var badSpan = firstArg.GetSpan() ?? extracted.SiteSpan;
            var badSource = firstArg.GetSource() ?? fallbackSource;
            diagnostics.ReportInvalidDeriveMacroArgument(badSpan, "derive argument must be a 'procmacro derive' identifier or scope-qualified name", badSource);
            return false;
        }

        var argSpan = firstArg.GetSpan() ?? app.GetSpan() ?? extracted.SiteSpan;
        var argSource = anchorToken.Source ?? originalNode.GetSource() ?? fallbackSource;
        var deriveMacro = ResolveProcMacro(deriveName, ProcMacroKind.Derive, lookupScope, argSpan, argSource, out bool deriveInacc);
        if (deriveMacro is null)
        {
            failedAttributeApps.Add(app);
            if (!deriveInacc)
                diagnostics.ReportUnresolvedMacro(argSpan, deriveName.ToString() ?? "", argSource);
            return false;
        }

        var origin = CreateProcMacroOrigin(deriveMacro, deriveName, argSpan, argSource, originalNode.ExpansionOrigin, argSpan);
        IReadOnlyList<TokenStream> itemArgs = extracted.ProcArguments.Count > 1 ? [extracted.ProcArguments[1]] : [TokenStream.Empty];
        if (procEvaluator.EvaluateProcMacro(deriveMacro, itemArgs, origin, argSource, diagnostics) is not { } generatedTokens)
            return false;

        var parsed = ParseSnippetWithOrigin(argSource, origin, p => parseSnippet(p, generatedTokens));
        foreach (var node in parsed)
        {
            AttachOrigin(node, origin);
            onGeneratedNode?.Invoke(node);
        }

        var updatedAttributes = LosslessAttributeExtractor.BuildAttributesWithoutDeriveArg(
            extracted.OriginalAttributes,
            extracted.ListIndex,
            extracted.AppIndex,
            argIndex: 0);
        LosslessAttributeExtractor.ApplyUpdatedAttributes(originalNode, updatedAttributes);

        resultNodes.Add(originalNode);
        resultNodes.AddRange(parsed);
        return true;
    }

    /// <summary>Expands built-in intrinsic expression macros (<c>Concat</c>, <c>File</c>, <c>Line</c>, <c>Column</c>).</summary>
    private TokenStream? TryExpandIntrinsicExpressionTokens(string intrinsicKind, MacroInvocationExpression invocation, SourceText sourceText)
    {
        var invSource = invocation.DollarToken.Source ?? sourceText;
        var span = GetInvocationSpan(invocation);

        switch (intrinsicKind)
        {
            case "Concat":
                return ExpandDirectConcatInvocation(invocation, sourceText);

            case "File":
            {
                string path = invSource.FilePath ?? sourceText.FilePath ?? "<single-file>";
                string quoted = $"\"{EscapeStringLiteral(path)}\"";
                return TokenStream.Single(new Token(new SourceText(quoted), new TextSpan(0, quoted.Length), TokenKind.String, [], []));
            }

            case "Line":
            {
                var info = TextSpanInfo.FromSpan(span, invSource);
                string textNum = info.StartLocation.Line.ToString();
                return TokenStream.Single(new Token(new SourceText(textNum), new TextSpan(0, textNum.Length), TokenKind.Integer, [], []));
            }

            case "Column":
            {
                var info = TextSpanInfo.FromSpan(span, invSource);
                string textNum = info.StartLocation.Column.ToString();
                return TokenStream.Single(new Token(new SourceText(textNum), new TextSpan(0, textNum.Length), TokenKind.Integer, [], []));
            }

            default:
                return null;
        }
    }

    /// <summary>Renders a token stream into a string preserving spacing where trivia existed between adjacent tokens.</summary>
    private static string RenderTokensText(TokenStream tokens) =>
        tokens.ToSourceString();

    /// <summary>Escapes backslashes, double quotes, and control characters for embedding text in a string literal token.</summary>
    private static string EscapeStringLiteral(string value) =>
        value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    /// <summary>Determines whether a token stream contains a top-level semicolon, indicating a statement block rather than a single expression.</summary>
    private static bool LooksLikeStatementBlockTokens(TokenStream tokens) =>
        tokens.FindTopLevel(TokenKind.Semicolon) >= 0;

    /// <summary>Checks whether <paramref name="macro"/> carries a recognized intrinsic macro attribute and extracts its kind string.</summary>
    internal bool TryGetIntrinsicMacroKind(MacroDeclaration macro, out string kind) =>
        TryExtractIntrinsicMacroKind(macro.Attributes, intrinsicMacroAttributeNames, out kind);

    /// <summary>Checks whether <paramref name="procMacro"/> carries a recognized intrinsic macro attribute and extracts its kind string.</summary>
    internal bool TryGetIntrinsicMacroKind(ProcMacroDeclaration procMacro, out string kind) =>
        TryExtractIntrinsicMacroKind(procMacro.Attributes, intrinsicMacroAttributeNames, out kind);

    /// <summary>
    /// Inspects <paramref name="macro"/>'s attributes for any name in <paramref name="attrNames"/> and extracts its string kind argument.
    /// </summary>
    /// <param name="macro">The macro declaration to inspect.</param>
    /// <param name="attrNames">The set of attribute names identifying intrinsic macros.</param>
    /// <param name="kind">Receives the unquoted intrinsic kind string if found.</param>
    /// <returns><c>true</c> if an intrinsic macro attribute with a string argument was found; otherwise <c>false</c>.</returns>
    public static bool TryGetIntrinsicMacroKind(MacroDeclaration macro, IReadOnlySet<string> attrNames, out string kind) =>
        TryExtractIntrinsicMacroKind(macro.Attributes, attrNames, out kind);

    /// <summary>Inspects attribute lists for a recognized intrinsic macro attribute and extracts its string kind argument.</summary>
    private static bool TryExtractIntrinsicMacroKind(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlySet<string> attrNames, out string kind)
    {
        foreach (var list in attributes)
        {
            foreach (var app in list.Attributes)
            {
                if (app.IsMacroAttribute)
                    continue;

                var attrName = app.Name switch
                {
                    QualifiedName qual => qual.Parts[^1].ToString(),
                    ScopeQualifiedName scopeQual => scopeQual.MemberName.ToString(),
                    _ => app.Name.ToString()
                };

                if (attrName is null || !attrNames.Contains(attrName))
                    continue;

                if (app.Arguments.Count == 1 &&
                    app.Arguments[0] is LiteralExpression lit &&
                    lit.Literal.Kind is TokenKind.String)
                {
                    kind = UnquoteStringLiteral(lit.Literal.Value);
                    return true;
                }
            }
        }

        kind = string.Empty;
        return false;
    }

    /// <summary>Scans substituted tokens for nested <c>$Concat(...)</c> invocations and folds them into single lexed tokens.</summary>
    private TokenStream ExpandIntrinsicTokenMacros(
        TokenStream tokens,
        HashSet<Token> templateTokensSet,
        SyntaxContextId templateContext,
        SourceText sourceText)
    {
        var result = new TokenStreamBuilder(tokens.Count);
        int i = 0;

        while (i < tokens.Count)
        {
            if (tokens[i].Kind is TokenKind.Dollar &&
                i + 2 < tokens.Count &&
                tokens[i + 1].Kind is TokenKind.Identifier &&
                tokens[i + 2].Kind is TokenKind.LeftParen)
            {
                var macroPart = new SymbolPart(tokens[i + 1]);
                if (macroTable.TryGetValue(macroPart, out var macro) &&
                    TryGetIntrinsicMacroKind(macro, out var intrinsicKind) &&
                    intrinsicKind == "Concat")
                {
                    if (tokens.TryFindMatchingDelimiter(i + 2, out int closeParenIdx) && closeParenIdx > i + 2)
                    {
                        var innerTokens = tokens.Slice(i + 3, closeParenIdx - (i + 3));
                        var expandedInner = ExpandIntrinsicTokenMacros(innerTokens, templateTokensSet, templateContext, sourceText);
                        if (TryEvaluateConcatTokens(expandedInner, tokens[i], tokens[closeParenIdx], templateTokensSet, templateContext, sourceText, out var mergedToken))
                        {
                            result.Add(mergedToken!);
                        }
                        i = closeParenIdx + 1;
                        continue;
                    }
                }
            }

            result.Add(tokens[i]);
            i++;
        }

        return result.ToTokenStream(transferOwnership: true);
    }

    /// <summary>Evaluates a top-level <c>$Concat(...)</c> macro invocation into a single concatenated token.</summary>
    private TokenStream? ExpandDirectConcatInvocation(MacroInvocationExpression invocation, SourceText sourceText)
    {
        var combined = new TokenStreamBuilder();
        for (int i = 0; i < invocation.Arguments.Count; i++)
        {
            if (i > 0)
                combined.Add(new Token(sourceText, default, TokenKind.Comma, [], []));
            combined.AddRange(invocation.Arguments[i].Tokens);
        }

        var dummySet = new HashSet<Token>(ReferenceEqualityComparer.Instance);
        var expandedInner = ExpandIntrinsicTokenMacros(combined.ToTokenStream(transferOwnership: true), dummySet, SyntaxContextId.Root, sourceText);
        if (!TryEvaluateConcatTokens(
                expandedInner,
                invocation.DollarToken,
                invocation.CloseDelimiter ?? GetTrailingNameToken(invocation.Name),
                dummySet,
                SyntaxContextId.Root,
                sourceText,
                out var merged))
        {
            return null;
        }

        return TokenStream.Single(merged!);
    }

    /// <summary>Concatenates argument tokens into text, re-lexes the result as a single token, and preserves hygiene context.</summary>
    private bool TryEvaluateConcatTokens(
        TokenStream argumentTokens,
        Token startToken,
        Token endToken,
        HashSet<Token> templateTokensSet,
        SyntaxContextId templateContext,
        SourceText sourceText,
        out Token? mergedToken)
    {
        var sb = new System.Text.StringBuilder();
        bool allFromTemplate = templateTokensSet.Count > 0 && templateContext.IsMacroGenerated;
        SyntaxContextId? callerOrParamContext = null;
        var argSourceTokens = new List<Token>();

        int depth = 0;
        for (int i = 0; i < argumentTokens.Count; i++)
        {
            var tok = argumentTokens[i];
            if (tok.Kind is TokenKind.LeftParen or TokenKind.LeftBracket or TokenKind.LeftBrace)
            {
                depth++;
            }
            else if (tok.Kind is TokenKind.RightParen or TokenKind.RightBracket or TokenKind.RightBrace)
            {
                if (depth > 0)
                    depth--;
            }
            else if (depth == 0 && tok.Kind is TokenKind.Comma)
            {
                continue;
            }

            argSourceTokens.Add(tok);
            if (!templateTokensSet.Contains(tok))
            {
                allFromTemplate = false;
                callerOrParamContext ??= context?.GetSyntaxContext(tok) ?? SyntaxContextId.Root;
            }

            sb.Append(tok.Kind is TokenKind.String ? UnquoteStringLiteral(tok.Value) : tok.Value);
        }

        string combined = sb.ToString();
        var dummyDiagnostics = new DiagnosticsManager();
        var lexer = new Lexer(new SourceText(combined), dummyDiagnostics);
        var lexedTokens = lexer.Lex();

        if (!dummyDiagnostics.HasErrors &&
            lexedTokens.Count == 2 &&
            lexedTokens[0].Kind != TokenKind.BadToken &&
            lexedTokens[1].Kind == TokenKind.EndToken)
        {
            mergedToken = new Token(
                lexedTokens[0].Source,
                lexedTokens[0].Span,
                lexedTokens[0].Kind,
                startToken.LeadingTrivia,
                endToken.TrailingTrivia,
                lexedTokens[0].MatchingKind,
                lexedTokens[0].CustomValue,
                lexedTokens[0].IsEscapedIdentifier);

            if (context is not null)
            {
                var targetCtx = allFromTemplate ? templateContext : (callerOrParamContext ?? SyntaxContextId.Root);
                if (targetCtx.IsMacroGenerated)
                    context.RegisterSyntaxContext(mergedToken, targetCtx);
            }

            if (allFromTemplate)
                templateTokensSet.Add(mergedToken);

            return true;
        }

        Token? first = argSourceTokens.Count > 0 ? argSourceTokens[0] : startToken;
        Token? last = argSourceTokens.Count > 0 ? argSourceTokens[^1] : endToken;
        bool sameSource = ReferenceEquals(first.Source, last.Source);
        var errorSource = (sameSource ? first.Source : startToken.Source) ?? sourceText;
        var errorSpan = sameSource
            ? new TextSpan(first.Span.Start, Math.Max(0, last.Span.End - first.Span.Start))
            : TextSpan.FromBounds(startToken.Span.Start, endToken.Span.End);

        diagnostics.ReportInvalidTokenConcatenation(
            errorSpan,
            $"concatenating '{combined}' does not result in a valid token",
            errorSource);

        mergedToken = null;
        return false;
    }

    /// <summary>Strips surrounding double-quote characters from a raw string literal token value.</summary>
    /// <summary>Strips surrounding double quotes from a string literal token value when present.</summary>
    internal static string UnquoteStringLiteral(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
            return raw[1..^1];
        return raw;
    }

    /// <summary>Exposes the declaration identifier of non-private macro-generated top-level items to the call-site syntax context.</summary>
    private void ExposePublicTopLevelDeclarationNames(TopLevel node)
    {
        switch (node)
        {
            case TopLevelTypeDeclaration t when !HasPrivateModifier(t.Type.Modifiers):
                ExposeNamedSyntaxToken(t.Type.Name);
                break;
            case TopLevelFunctionDeclaration f when !HasPrivateModifier(f.Function.Signature.Modifiers):
                ExposeNamedSyntaxToken(f.Function.Signature.Identifier);
                break;
            case TopLevelPropertyDeclaration p when !HasPrivateModifier(p.Property.Modifiers):
                ExposeNamedSyntaxToken(p.Property.Identifier);
                break;
            case TopLevelVariableDeclaration v when !HasPrivateModifier(v.Declaration.Modifiers):
                ExposeNamedSyntaxToken(v.Declaration.Declarator.Identifier);
                break;
            case TopLevelConstantDeclaration c when !HasPrivateModifier(c.Declaration.Modifiers):
                ExposeNamedSyntaxToken(c.Declaration.Identifier);
                break;
            case TopLevelAliasDeclaration a:
                ExposeNamedSyntaxToken(a.Alias.Name);
                break;
            case TopLevelAttributeDeclaration attr when !HasPrivateModifier(attr.Attribute.Modifiers):
                ExposeNamedSyntaxToken(attr.Attribute.Name);
                break;
        }
    }

    /// <summary>Exposes the declaration identifier of non-private macro-generated member items to the call-site syntax context.</summary>
    private void ExposePublicMemberDeclarationNames(Member node)
    {
        switch (node)
        {
            case MemberTypeDeclaration t when !HasPrivateModifier(t.Type.Modifiers):
                ExposeNamedSyntaxToken(t.Type.Name);
                break;
            case MemberFunctionDeclaration f when !HasPrivateModifier(f.Function.Signature.Modifiers):
                ExposeNamedSyntaxToken(f.Function.Signature.Identifier);
                break;
            case MemberFieldDeclaration v when !HasPrivateModifier(v.Declaration.Modifiers):
                ExposeNamedSyntaxToken(v.Declaration.Declarator.Identifier);
                break;
            case MemberPropertyDeclaration p when !HasPrivateModifier(p.Modifiers):
                ExposeNamedSyntaxToken(p.Identifier);
                break;
            case MemberConstantDeclaration c when !HasPrivateModifier(c.Declaration.Modifiers):
                ExposeNamedSyntaxToken(c.Declaration.Identifier);
                break;
            case MemberAliasDeclaration a:
                ExposeNamedSyntaxToken(a.Alias.Name);
                break;
            case MemberAttributeDeclaration attr when !HasPrivateModifier(attr.Attribute.Modifiers):
                ExposeNamedSyntaxToken(attr.Attribute.Name);
                break;
        }
    }

    /// <summary>Determines whether a declaration modifier token list contains the <c>private</c> keyword.</summary>
    private static bool HasPrivateModifier(IReadOnlyList<Token> modifiers)
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind is MatchingKeywordKind.Private)
                return true;
        }
        return false;
    }

    /// <summary>Exposes the identifier tokens of a <see cref="NamedSyntax"/> to the macro call-site syntax context.</summary>
    private void ExposeNamedSyntaxToken(NamedSyntax? named)
    {
        switch (named)
        {
            case SimpleName s:
                ExposeTokenToCallSite(s.Name);
                break;
            case GenericName g:
                ExposeTokenToCallSite(g.Name);
                break;
            case QualifiedName q when q.Parts.Count > 0:
                ExposeNamedSyntaxToken(q.Parts[^1]);
                break;
            case ScopeQualifiedName sq:
                ExposeNamedSyntaxToken(sq.MemberName);
                break;
            case TupleName tuple:
                foreach (var elem in tuple.Elements)
                    ExposeNamedSyntaxToken(elem);
                break;
        }
    }

    /// <summary>Updates a macro-generated token's registered syntax context so it is visible at the macro call site.</summary>
    private void ExposeTokenToCallSite(Token token)
    {
        if (context is null)
            return;

        var current = context.GetSyntaxContext(token);
        if (current.IsMacroGenerated)
            context.RegisterSyntaxContext(token, context.SyntaxContexts.ExposeToCallSite(current));
    }

    /// <summary>Checks whether an ellipsis (<c>...</c> token or three adjacent dot tokens without intervening trivia) starts at <paramref name="index"/>.</summary>
    private static bool IsEllipsisAt(TokenStream tokens, int index, out int length)
    {
        if (index < tokens.Count && tokens[index].Kind is TokenKind.DotDotDot)
        {
            length = 1;
            return true;
        }

        if (index + 2 < tokens.Count &&
            tokens[index].Kind is TokenKind.Dot &&
            tokens[index + 1].Kind is TokenKind.Dot &&
            tokens[index + 2].Kind is TokenKind.Dot &&
            tokens[index].Span.End == tokens[index + 1].Span.Start &&
            tokens[index].TrailingTrivia.Length == 0 &&
            tokens[index + 1].LeadingTrivia.Length == 0 &&
            tokens[index + 1].Span.End == tokens[index + 2].Span.Start &&
            tokens[index + 1].TrailingTrivia.Length == 0 &&
            tokens[index + 2].LeadingTrivia.Length == 0)
        {
            length = 3;
            return true;
        }

        length = 0;
        return false;
    }

    /// <summary>Finds the variadic pack name referenced inside a repetition body, allowing singular/plural <c>-s</c> convention matching.</summary>
    private static SymbolPart? FindReferencedPack(TokenStream tokens, Dictionary<SymbolPart, List<TokenStream>> packBindings)
    {
        for (int i = 0; i < tokens.Count - 1; i++)
        {
            if (tokens[i].Kind is TokenKind.Dollar && tokens[i + 1].Kind is TokenKind.Identifier)
            {
                var part = new SymbolPart(tokens[i + 1]);

                if (packBindings.ContainsKey(part))
                    return part;

                var span = part.AsSpan();

                foreach (var key in packBindings.Keys)
                {
                    var keySpan = key.AsSpan();

                    if (span.SequenceEqual(keySpan))
                        return key;
                    if (keySpan.Length == span.Length + 1 && keySpan.StartsWith(span) && keySpan[^1] == 's')
                        return key;
                    if (span.Length == keySpan.Length + 1 && span.StartsWith(keySpan) && span[^1] == 's')
                        return key;
                }
            }
        }

        return null;
    }

    /// <summary>Finds all <c>$name</c> references inside <paramref name="tokens"/> that alias <paramref name="packName"/> (including singular/plural <c>-s</c> variants).</summary>
    private static List<SymbolPart> FindAllPackReferences(TokenStream tokens, SymbolPart packName)
    {
        var list = new List<SymbolPart>();
        var packSpan = packName.AsSpan();

        for (int i = 0; i < tokens.Count - 1; i++)
        {
            if (tokens[i].Kind is TokenKind.Dollar && tokens[i + 1].Kind is TokenKind.Identifier)
            {
                var part = new SymbolPart(tokens[i + 1]);
                var span = part.AsSpan();

                if (span.SequenceEqual(packSpan) ||
                    (packSpan.Length == span.Length + 1 && packSpan.StartsWith(span) && packSpan[^1] == 's') ||
                    (span.Length == packSpan.Length + 1 && span.StartsWith(packSpan) && span[^1] == 's'))
                {
                    list.Add(part);
                }
            }
        }

        return list;
    }
}
