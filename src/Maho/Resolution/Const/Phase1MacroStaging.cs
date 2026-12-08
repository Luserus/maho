using System;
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
            return new MahoConstEvaluator(crossContext, diagnostics);
        }

        if (!TryBuildStrata(procMacros, diagnostics, out var strata))
            return null;

        IProcMacroEvaluator? currentEvaluator = hasRefProcMacros
            ? new MahoConstEvaluator(new ResolutionContext([], referencedProjects: referencedProjects, diagnostics: diagnostics, options: options), diagnostics)
            : null;

        var activeKeys = new HashSet<(ProcMacroKind Kind, string Name)>();

        for (int s = 0; s < strata.Count; s++)
        {
            foreach (var pm in strata[s])
                activeKeys.Add((pm.MacroKind, pm.Name.Value));

            var phase1Trees = BuildPhase1SyntaxTrees(syntaxTrees, activeKeys);
            var phase1DiagSink = new DiagnosticsManager();
            var resolver = new Resolver();
            var phase1Ctx = resolver.ResolveCore(
                phase1Trees,
                referencedProjects,
                baseContext: null,
                diagnostics: phase1DiagSink,
                options: options,
                procMacroEvaluator: currentEvaluator,
                enablePhase1Staging: false);

            currentEvaluator = new MahoConstEvaluator(phase1Ctx, diagnostics);
        }

        return currentEvaluator;
    }

    private static List<ProcMacroDeclaration> CollectProcMacros(IReadOnlyList<SyntaxTree> trees)
    {
        var result = new List<ProcMacroDeclaration>();
        foreach (var tree in trees)
            CollectFromTopLevels(tree.Root.Members, result);
        return result;
    }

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
                    if (app.IsMacroAttribute &&
                        byKey.TryGetValue((ProcMacroKind.Attribute, app.Name.ToString() ?? ""), out var attrTarget) &&
                        !ReferenceEquals(attrTarget, pm))
                    {
                        d.Add(attrTarget);
                    }
                    else if (app.Name is SimpleName { Name.Value: "derive" })
                    {
                        foreach (var arg in app.Arguments)
                        {
                            if (arg is NamedExpression ne &&
                                byKey.TryGetValue((ProcMacroKind.Derive, ne.Identifier.Value), out var derTarget) &&
                                !ReferenceEquals(derTarget, pm))
                            {
                                d.Add(derTarget);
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

    private static List<SyntaxTree> BuildPhase1SyntaxTrees(
        IReadOnlyList<SyntaxTree> sourceTrees,
        HashSet<(ProcMacroKind Kind, string Name)> allowedProcMacros)
    {
        var result = new List<SyntaxTree>(sourceTrees.Count);
        foreach (var srcTree in sourceTrees)
        {
            // Re-lex and re-parse cleanly so Phase-1 expansion/resolution never aliases main compilation AST nodes.
            var tempDiags = new DiagnosticsManager(srcTree.SourceText);
            var lexer = new Lexer(srcTree.SourceText, tempDiags);
            var parser = new Parser(srcTree.SourceText, tempDiags, srcTree.AllowImplicitTopLevel);
            var unit = parser.Parse(lexer.Lex());
            unit.Members = FilterTopLevels(unit.Members, allowedProcMacros);
            result.Add(new SyntaxTree(unit, srcTree.SourceText, tempDiags, srcTree.FilePath, allowImplicitTopLevel: srcTree.AllowImplicitTopLevel));
        }
        return result;
    }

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
                    if (allowedProcMacros.Contains((pm.ProcMacro.MacroKind, pm.ProcMacro.Name.Value)))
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
