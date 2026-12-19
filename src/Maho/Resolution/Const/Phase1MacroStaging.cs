using System.Collections.Generic;
using System.Linq;
using Maho.Diagnostics;
using Maho.Resolution.Macros;
using Maho.Syntax;

namespace Maho.Resolution.Const;

/// <summary>
/// Stage-0 / Phase-1 acyclic DAG resolution for same-compilation <c>procmacro</c> and <c>const</c> definitions,
/// enabling user-authored procedural macros in a compilation (and across referenced projects) to execute
/// with full typed Maho semantics inside <see cref="Passes.MacroExpansionPass"/>.
/// </summary>
internal static class Phase1MacroStaging
{
    /// <summary>
    /// Resolves same-compilation and referenced procedural macros in topological strata and prepares
    /// a <see cref="IProcMacroEvaluator"/> for <see cref="Passes.MacroExpansionPass"/>.
    /// </summary>
    /// <param name="syntaxTrees">Source syntax trees of the current compilation.</param>
    /// <param name="referencedProjects">Already-resolved referenced project contexts, if any.</param>
    /// <param name="diagnostics">Diagnostic sink for reporting macro dependency cycles and compile-time errors.</param>
    /// <param name="options">Compilation options forwarded to Phase-1 resolution.</param>
    /// <returns>A configured procedural macro evaluator, or <c>null</c> if no procedural macros exist or staging failed due to a cycle.</returns>
    public static IProcMacroEvaluator? PrepareEvaluator(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        IReadOnlyList<ResolutionContext>? referencedProjects,
        DiagnosticsManager diagnostics,
        CompilationOptions? options)
    {
        var procMacros = CollectProcMacros(syntaxTrees);
        bool hasRefProcMacros = referencedProjects?.Any(static p => p.ProcMacroSymbols.Count > 0) == true;

        if (procMacros.Count == 0)
        {
            if (!hasRefProcMacros)
                return null;

            // Cross-library proc macros already resolved cleanly in referenced projects.
            var crossContext = new ResolutionContext([], referencedProjects: referencedProjects, diagnostics: diagnostics, options: options);
            new IntrinsicDiscoveryPass().Resolve(crossContext);
            return new MahoConstEvaluator(crossContext, diagnostics);
        }

        if (!TryBuildStrata(procMacros, diagnostics, out var strata))
            return null;

        IProcMacroEvaluator? currentEvaluator = null;
        if (hasRefProcMacros)
        {
            var refCtx = new ResolutionContext([], referencedProjects: referencedProjects, diagnostics: diagnostics, options: options);
            new IntrinsicDiscoveryPass().Resolve(refCtx);
            currentEvaluator = new MahoConstEvaluator(refCtx, diagnostics);
        }

        var activeKeys = new HashSet<(ProcMacroKind Kind, string Name)>();
        var cachedTokens = new List<TokenStream>(syntaxTrees.Count);
        foreach (var srcTree in syntaxTrees)
        {
            var lexDiags = new DiagnosticsManager(srcTree.SourceText);
            cachedTokens.Add(new Lexer(srcTree.SourceText, lexDiags).Lex());
        }

        for (int s = 0; s < strata.Count; s++)
        {
            foreach (var pm in strata[s])
                activeKeys.Add((pm.MacroKind, pm.Name.Value));

            var phase1Trees = BuildPhase1SyntaxTrees(syntaxTrees, cachedTokens, activeKeys);
            var phase1DiagSink = new DiagnosticsManager();
            var resolver = new Resolver();
            var phase1Ctx = resolver.ResolveCore(
                phase1Trees,
                referencedProjects,
                baseContext: null,
                diagnostics: phase1DiagSink,
                options: options,
                procMacroEvaluator: currentEvaluator,
                isPhase1Staging: true);

            currentEvaluator = new MahoConstEvaluator(phase1Ctx, diagnostics);
        }

        return currentEvaluator;
    }

    /// <summary> Collects all procedural macro declarations across the given syntax trees. </summary>
    private static List<ProcMacroDeclaration> CollectProcMacros(IReadOnlyList<SyntaxTree> trees)
    {
        var result = new List<ProcMacroDeclaration>();
        foreach (var tree in trees)
            CollectFromTopLevels(tree.Root.Members, result);
        return result;
    }

    /// <summary> Recursively collects procedural macro declarations from top-level declarations, namespaces, and types. </summary>
    private static void CollectFromTopLevels(IReadOnlyList<TopLevel> members, List<ProcMacroDeclaration> result)
    {
        foreach (var m in members)
        {
            switch (m)
            {
                case TopLevelProcMacroDeclaration pm:
                    result.Add(pm.ProcMacro);
                    break;
                case NamespaceDeclaration ns when ns.Body is NamespaceBlockBody nb:
                    CollectFromTopLevels(nb.Members, result);
                    break;
                case TopLevelBlockDeclaration tb:
                    CollectFromTopLevels(tb.Members, result);
                    break;
                case TopLevelTypeDeclaration tt when tt.Type.Body is TypeBlockBody typeBody:
                    CollectFromMembers(typeBody.Members, result);
                    break;
            }
        }
    }

    /// <summary> Recursively collects procedural macro declarations nested inside type members. </summary>
    private static void CollectFromMembers(IReadOnlyList<Member> members, List<ProcMacroDeclaration> result)
    {
        foreach (var m in members)
        {
            if (m is MemberProcMacroDeclaration pm)
                result.Add(pm.ProcMacro);
            else if (m is MemberTypeDeclaration mt && mt.Type.Body is TypeBlockBody nb)
                CollectFromMembers(nb.Members, result);
        }
    }

    /// <summary>
    /// Computes acyclic dependency strata for same-compilation procedural macros, reporting an error if a cycle exists.
    /// </summary>
    /// <param name="procMacros">All discovered procedural macro declarations.</param>
    /// <param name="diagnostics">Diagnostic manager used to report dependency cycles.</param>
    /// <param name="strata">Receives the dependency-ordered layers of procedural macros.</param>
    /// <returns><c>true</c> if the dependency graph is acyclic; otherwise <c>false</c>.</returns>
    private static bool TryBuildStrata(
        List<ProcMacroDeclaration> procMacros,
        DiagnosticsManager diagnostics,
        out List<List<ProcMacroDeclaration>> strata)
    {
        strata = [];
        var byKey = new Dictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration>();
        foreach (var pm in procMacros)
            byKey[(pm.MacroKind, pm.Name.Value)] = pm;

        var deps = new Dictionary<ProcMacroDeclaration, HashSet<ProcMacroDeclaration>>(ReferenceEqualityComparer.Instance);
        foreach (var pm in procMacros)
        {
            var d = new HashSet<ProcMacroDeclaration>(ReferenceEqualityComparer.Instance);
            CollectDependencies(pm, pm.Body, byKey, d);
            foreach (var list in pm.Attributes)
            {
                foreach (var app in list.Attributes)
                {
                    if (app.IsMacroAttribute)
                    {
                        var attrName = GetTrailingNameText(app.Name);
                        if (byKey.TryGetValue((ProcMacroKind.Attribute, attrName), out var attrTarget) &&
                            !ReferenceEquals(attrTarget, pm))
                        {
                            d.Add(attrTarget);
                        }

                        if (attrName == KnownIntrinsics.MacroDerive)
                        {
                            foreach (var arg in app.Arguments)
                            {
                                string? traitName = arg switch
                                {
                                    NamedExpression ne => ne.Identifier.Value,
                                    ScopeResolutionExpression sre => sre.Member.Identifier.Value,
                                    _ => null
                                };
                                if (traitName is not null &&
                                    byKey.TryGetValue((ProcMacroKind.Derive, traitName), out var derTarget) &&
                                    !ReferenceEquals(derTarget, pm))
                                {
                                    d.Add(derTarget);
                                }
                            }
                        }
                    }
                }
            }
            deps[pm] = d;
        }

        // Cycle check + depth computation (longest dependency path)
        var state = new Dictionary<ProcMacroDeclaration, int>(ReferenceEqualityComparer.Instance); // 0=unvisited, 1=visiting, 2=done
        var depth = new Dictionary<ProcMacroDeclaration, int>(ReferenceEqualityComparer.Instance);

        bool Visit(ProcMacroDeclaration node)
        {
            if (state.TryGetValue(node, out int s))
            {
                if (s == 1)
                {
                    diagnostics.ReportMacroDependencyCycle(node.Name.Span, node.Name.Value, node.Name.Source ?? node.GetSource());
                    return false;
                }
                return true;
            }

            state[node] = 1;
            int maxDepDepth = -1;
            foreach (var dep in deps[node])
            {
                if (!Visit(dep))
                    return false;
                if (depth[dep] > maxDepDepth)
                    maxDepDepth = depth[dep];
            }
            depth[node] = maxDepDepth + 1;
            state[node] = 2;
            return true;
        }

        foreach (var pm in procMacros)
        {
            if (!Visit(pm))
                return false;
        }

        int maxDepth = depth.Values.Count > 0 ? depth.Values.Max() : 0;
        for (int level = 0; level <= maxDepth; level++)
        {
            var group = new List<ProcMacroDeclaration>();
            foreach (var pm in procMacros)
            {
                if (depth[pm] == level)
                    group.Add(pm);
            }
            if (group.Count > 0)
                strata.Add(group);
        }

        return true;
    }

    /// <summary> Walks a syntax subtree to record calls or macro invocations referencing other same-compilation procedural macros. </summary>
    private static void CollectDependencies(
        ProcMacroDeclaration self,
        SyntaxNode? node,
        Dictionary<(ProcMacroKind Kind, string Name), ProcMacroDeclaration> byKey,
        HashSet<ProcMacroDeclaration> deps)
    {
        if (node is null)
            return;

        if (node is MacroInvocationExpression inv)
        {
            string invName = inv.Name switch
            {
                SimpleName s => s.Name.Value,
                QualifiedName q when q.Parts.Count > 0 => q.Parts[^1].ToString() ?? "",
                _ => inv.Name.ToString() ?? ""
            };

            // `$Quote` / `$QuoteSpanned` produce code templates to expand later at the caller,
            // so invoking another macro inside `$Quote { ... }` is NOT a Phase-1 compile cycle.
            if (invName is "Quote" or "QuoteSpanned")
                return;

            if (byKey.TryGetValue((ProcMacroKind.Function, invName), out var target))
                deps.Add(target);
            return;
        }

        if (node is CallExpression call
            && call.Callee is NamedExpression ne
            && byKey.TryGetValue((ProcMacroKind.Function, ne.Identifier.Value), out var callTarget))
        {
            deps.Add(callTarget);
        }

        foreach ((_, SyntaxNode child) in SyntaxSpan.GetChildren(node))
            CollectDependencies(self, child, byKey, deps);
    }

    /// <summary> Parses cached token streams into isolated Phase-1 ASTs filtered to declarations needed by active macro strata. </summary>
    private static List<SyntaxTree> BuildPhase1SyntaxTrees(
        IReadOnlyList<SyntaxTree> sourceTrees,
        IReadOnlyList<TokenStream> cachedTokens,
        HashSet<(ProcMacroKind Kind, string Name)> allowedProcMacros)
    {
        var result = new List<SyntaxTree>(sourceTrees.Count);
        for (int i = 0; i < sourceTrees.Count; i++)
        {
            var srcTree = sourceTrees[i];
            // Parse from cached tokens so Phase-1 expansion never re-lexes or aliases main compilation AST nodes.
            var tempDiags = new DiagnosticsManager(srcTree.SourceText);
            var parser = new Parser(srcTree.SourceText, tempDiags, srcTree.AllowImplicitTopLevel);
            var unit = parser.Parse(cachedTokens[i]);
            unit.Members = FilterTopLevels(unit.Members, allowedProcMacros);
            result.Add(new SyntaxTree(unit, srcTree.SourceText, tempDiags, srcTree.FilePath, allowImplicitTopLevel: srcTree.AllowImplicitTopLevel));
        }
        return result;
    }

    /// <summary> Extracts the trailing identifier segment from a simple, qualified, or scope-qualified attribute name. </summary>
    private static string GetTrailingNameText(NamedSyntax name) => name switch
    {
        SimpleName s => s.Name.Value,
        GenericName g => g.Name.Value,
        ScopeQualifiedName sq => GetTrailingNameText(sq.MemberName),
        QualifiedName q when q.Parts.Count > 0 => GetTrailingNameText(q.Parts[^1]),
        _ => name.ToString() ?? string.Empty
    };

    /// <summary> Filters top-level declarations to types, constants, <c>const</c>/intrinsic functions, and enabled procedural macros. </summary>
    private static List<TopLevel> FilterTopLevels(
        IReadOnlyList<TopLevel> members,
        HashSet<(ProcMacroKind Kind, string Name)> allowedProcMacros)
    {
        var filtered = new List<TopLevel>(members.Count);
        foreach (var m in members)
        {
            switch (m)
            {
                case TopLevelMacroDeclaration:
                case TopLevelLiteralMacroDeclaration:
                case TopLevelAttributeDeclaration:
                case TopLevelConstantDeclaration:
                case TopLevelUsingDirective:
                case TopLevelExternUsingDirective:
                case TopLevelAliasDeclaration:
                case TopLevelTypeDeclaration:
                case TopLevelExtensionDeclaration:
                    filtered.Add(m);
                    break;

                case TopLevelProcMacroDeclaration pm:
                    if (pm.ProcMacro.Body is FunctionEmptyBody ||
                        allowedProcMacros.Contains((pm.ProcMacro.MacroKind, pm.ProcMacro.Name.Value)))
                        filtered.Add(m);
                    break;

                case TopLevelFunctionDeclaration fn:
                    if (HasConstOrIntrinsicModifier(fn.Function))
                        filtered.Add(m);
                    break;

                case TopLevelVariableDeclaration varDecl:
                    if (HasConstModifier(varDecl.Declaration.Modifiers))
                        filtered.Add(m);
                    break;

                case NamespaceDeclaration ns when ns.Body is NamespaceBlockBody nb:
                    nb.Members = FilterTopLevels(nb.Members, allowedProcMacros);
                    filtered.Add(ns);
                    break;

                case NamespaceDeclaration ns:
                    filtered.Add(ns);
                    break;

                case TopLevelBlockDeclaration tb:
                    tb.Members = FilterTopLevels(tb.Members, allowedProcMacros);
                    filtered.Add(tb);
                    break;
            }
        }
        return filtered;
    }

    /// <summary> Returns whether a function declaration is marked <c>const</c>, <c>constonly</c>, or with an intrinsic function attribute. </summary>
    private static bool HasConstOrIntrinsicModifier(FunctionDeclaration fn)
    {
        if (HasConstModifier(fn.Signature.Modifiers))
            return true;
        foreach (var list in fn.Attributes)
        {
            foreach (var app in list.Attributes)
            {
                if (app.Name.ToString() is "IntrinsicFunction" or "IntrinsicConstFunc")
                    return true;
            }
        }
        return false;
    }

    /// <summary> Returns whether a modifier token list contains <c>const</c> or <c>constonly</c>. </summary>
    private static bool HasConstModifier(IReadOnlyList<Token> modifiers)
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind is MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly)
                return true;
        }
        return false;
    }
}
