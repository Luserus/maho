using System.Collections.Generic;
using Maho.Resolution.Ownership;
using Maho.Syntax;

namespace Maho.Resolution.Passes;

internal sealed partial class SafetyAnalysisPass
{
    /// <summary>
    /// Emits unused local variable warnings (<c>MH3005</c>), unused parameter info hints (<c>MH4001</c>),
    /// and conservative unnecessary-initialization info hints (<c>MH4002</c>) after expression resolution.
    /// </summary>
    private void ReportUnusedAndRedundantDiagnostics()
    {
        var items = new List<(IReadOnlyList<SymbolHandle> Parameters, IReadOnlyList<LocalVariableSymbol> Locals, FunctionBlockBody Body, bool CheckParams)>(
            context.FunctionSymbols.Count + context.MethodSymbols.Count);

        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Flags.HasFlag(FunctionFlags.Intrinsic) ||
                fn.Flags.HasFlag(FunctionFlags.Extern) ||
                fn.Syntax?.Body is not FunctionBlockBody body)
            {
                continue;
            }

            // Skip unused parameter hints on [Export] functions since their ABI signature is fixed.
            bool checkParams = !fn.Flags.HasFlag(FunctionFlags.Exported);
            items.Add((fn.Parameters, fn.LocalVariables, body, checkParams));
        }

        foreach (var method in context.MethodSymbols)
        {
            if (method.Flags.HasFlag(FunctionFlags.Intrinsic) ||
                method.Flags.HasFlag(FunctionFlags.Extern) ||
                method.Syntax?.Body is not FunctionBlockBody body)
            {
                continue;
            }

            bool isTraitOrOverride =
                method.Flags.HasFlag(FunctionFlags.Override) ||
                method.Flags.HasFlag(FunctionFlags.TraitScoped) ||
                method.ExplicitTraitName is not null ||
                (method.Parent is { } ph && context.GetTypeSymbol(ph) is { TypeKind: TypeKind.Trait });

            items.Add((method.Parameters, method.LocalVariables, body, !isTraitOrOverride));
        }

        if (items.Count < ParallelThreshold)
        {
            var ownership = new OwnershipTypeClassifier(context);
            for (int i = 0; i < items.Count; i++)
            {
                var item = items[i];
                AnalyzeBodyUsage(item.Parameters, item.Locals, item.Body, item.CheckParams, ownership);
            }
            ReportUnnecessaryUsingDirectives();
            return;
        }

        int diagStart = context.Diagnostics.Count;
        System.Threading.Tasks.Parallel.For(
            0,
            items.Count,
            () => (Worker: new SafetyAnalysisPass { context = context }, Ownership: new OwnershipTypeClassifier(context)),
            (i, _, state) =>
            {
                var item = items[i];
                state.Worker.currentSource = item.Body.GetSource();
                state.Worker.AnalyzeBodyUsage(item.Parameters, item.Locals, item.Body, item.CheckParams, state.Ownership);
                return state;
            },
            static _ => { });

        context.Diagnostics.SortSince(diagStart);
        ReportUnnecessaryUsingDirectives();
    }

    /// <summary>
    /// Emits <c>MH4004</c> info hints for duplicate, enclosing-namespace-redundant, or unused <c>using</c> directives.
    /// </summary>
    private void ReportUnnecessaryUsingDirectives()
    {
        if (context.RecordedUsings.Count == 0)
            return;

        // Collect all namespaces touched via resolved references, conformances, or extension owners per source file
        // so extension methods and trait conformances brought into scope by 'using' are never falsely flagged.
        var usedNamespacesBySource = new Dictionary<Text.SourceText, HashSet<NamespaceTrieNode>>();
        void MarkSourceNs(Text.SourceText? src, NamespaceTrieNode? ns)
        {
            if (src is null || ns is null || ns.Parent is null)
                return;
            if (!usedNamespacesBySource.TryGetValue(src, out var set))
            {
                set = [];
                usedNamespacesBySource[src] = set;
            }
            set.Add(ns);
        }

        NamespaceTrieNode? GetSymbolNamespace(Symbol? sym)
        {
            return sym switch
            {
                TypeSymbol t => t.ContainingNamespace,
                FunctionSymbol f => f.ContainingNamespace,
                GlobalVariableSymbol g => g.ContainingNamespace,
                ConstantSymbol c => c.ContainingNamespace,
                AliasSymbol a => a.ContainingNamespace,
                AttributeSymbol at => at.ContainingNamespace,
                MacroSymbol m => m.ContainingNamespace,
                ProcMacroSymbol pm => pm.ContainingNamespace,
                ExtensionSymbol ex => ex.EnclosingScope.EnclosingNamespaces.Count > 0 ? ex.EnclosingScope.EnclosingNamespaces[0] : null,
                MethodSymbol ms when ms.Parent is { } mp => GetSymbolNamespace(context.GetSymbol(mp)),
                PropertySymbol ps when ps.Parent is { } pp => GetSymbolNamespace(context.GetSymbol(pp)),
                FieldSymbol fs when fs.Parent is { } fp => GetSymbolNamespace(context.GetSymbol(fp)),
                EnumVariantSymbol ev => GetSymbolNamespace(context.GetSymbol(ev.ContainingType)),
                UnionVariantSymbol uv => GetSymbolNamespace(context.GetSymbol(uv.ContainingType)),
                _ => null
            };
        }

        foreach (var (node, handle) in context.ResolvedTree.References)
        {
            var src = node.GetSource();
            if (src is null)
                continue;
            MarkSourceNs(src, GetSymbolNamespace(context.GetSymbol(handle)));
        }

        foreach (var (node, conf) in context.ResolvedTree.Conformances)
        {
            var src = node.GetSource();
            if (src is null)
                continue;
            if (conf.OwnerHandle != default)
                MarkSourceNs(src, GetSymbolNamespace(context.GetSymbol(conf.OwnerHandle)));
            if (conf.TraitHandle != default)
                MarkSourceNs(src, GetSymbolNamespace(context.GetSymbol(conf.TraitHandle)));
        }

        for (int i = 0; i < context.RecordedUsings.Count; i++)
        {
            var rec = context.RecordedUsings[i];
            if (rec.Namespace is null)
                continue;
            var src = rec.Syntax.GetSource();
            if (src is null)
                continue;

            bool isEnclosed = false;
            for (var sc = rec.Scope; sc is not null; sc = sc.Parent)
            {
                if (sc.EnclosingNamespaces.Contains(rec.Namespace))
                {
                    isEnclosed = true;
                    break;
                }
            }

            bool isUsed = context.WasUsingNamespaceUsed(rec.Scope, rec.Namespace);
            if (!isUsed && usedNamespacesBySource.TryGetValue(src, out var usedInSrc) && usedInSrc.Contains(rec.Namespace))
                isUsed = true;

            if (rec.IsDuplicate || isEnclosed || !isUsed)
            {
                string nsDisplay = ResolutionContext.GetNamespacePath(rec.Namespace, context.GlobalNamespace);
                if (string.IsNullOrEmpty(nsDisplay))
                    nsDisplay = rec.Syntax.Namespace.ToString() ?? string.Empty;
                context.Diagnostics.ReportUnnecessaryUsingDirective(
                    rec.Syntax.GetSpan() ?? default,
                    nsDisplay,
                    src);
            }
        }
    }

    private void AnalyzeBodyUsage(
        IReadOnlyList<SymbolHandle> parameters,
        IReadOnlyList<LocalVariableSymbol> locals,
        FunctionBlockBody body,
        bool checkParams,
        OwnershipTypeClassifier ownership)
    {
        if (parameters.Count == 0 && locals.Count == 0)
            return;

        var readLocals = new HashSet<SymbolHandle>();
        var readParams = new HashSet<SymbolHandle>();
        var firstEventByLocal = new Dictionary<SymbolHandle, bool>();
        var initializedLocals = new Dictionary<SymbolHandle, (VariableDeclaration Decl, Expression Init)>();
        var localByDecl = new Dictionary<VariableDeclaration, SymbolHandle>();
        foreach (var local in locals)
        {
            if (local.Syntax is { } declSyntax)
                localByDecl[declSyntax] = ResolutionContext.GetHandle(local);
        }

        CollectUsageFromLocals(body.Locals, readLocals, readParams, firstEventByLocal, initializedLocals, localByDecl, isTopBlock: true);

        if (checkParams)
        {
            foreach (var pHandle in parameters)
            {
                if (context.GetParameterSymbol(pHandle) is not { } param || param.IsReceiver)
                    continue;

                string name = param.Name.Text;
                if (string.IsNullOrEmpty(name) || name[0] == '_')
                    continue;

                if (!readParams.Contains(pHandle) && param.Syntax?.Declarator.Identifier.GetSpan() is { } span && span.Length > 0)
                    context.Diagnostics.ReportUnusedParameter(span, name, param.Syntax.GetSource());
            }
        }

        foreach (var local in locals)
        {
            string name = local.Name.Text;
            if (string.IsNullOrEmpty(name) || name[0] == '_')
                continue;

            var handle = ResolutionContext.GetHandle(local);
            if (!readLocals.Contains(handle))
            {
                if (local.Syntax?.Declarator.Identifier.GetSpan() is { } span && span.Length > 0)
                    context.Diagnostics.ReportUnusedLocal(span, name, local.Syntax.GetSource());
                continue;
            }

            if (initializedLocals.TryGetValue(handle, out var initInfo) &&
                firstEventByLocal.TryGetValue(handle, out bool firstWasWrite) &&
                firstWasWrite &&
                IsPureInitializer(initInfo.Init) &&
                !ownership.HasExplicitDestructor(local.Type) &&
                initInfo.Init.GetSpan() is { } initSpan &&
                initSpan.Length > 0)
            {
                context.Diagnostics.ReportUnnecessaryInitialization(initSpan, name, initInfo.Decl.GetSource());
            }
        }
    }

    private void CollectUsageFromLocals(
        IReadOnlyList<Local> locals,
        HashSet<SymbolHandle> readLocals,
        HashSet<SymbolHandle> readParams,
        Dictionary<SymbolHandle, bool> firstEventByLocal,
        Dictionary<SymbolHandle, (VariableDeclaration Decl, Expression Init)> initializedLocals,
        Dictionary<VariableDeclaration, SymbolHandle> localByDecl,
        bool isTopBlock)
    {
        foreach (var local in locals)
        {
            switch (local)
            {
                case LocalVariableDeclarationStatement varStmt:
                {
                    if (varStmt.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                    {
                        CollectUsageFromExpr(initExpr, readLocals, readParams, firstEventByLocal, trackFirstEvent: isTopBlock);
                        if (isTopBlock && localByDecl.TryGetValue(varStmt.Declaration, out var declHandle))
                            initializedLocals[declHandle] = (varStmt.Declaration, initExpr);
                    }
                    break;
                }
                case LocalExpressionStatement exprStmt:
                    CollectUsageFromExpr(exprStmt.Expression, readLocals, readParams, firstEventByLocal, trackFirstEvent: isTopBlock);
                    break;
                case LocalConstantDeclaration constStmt:
                    CollectUsageFromExpr(constStmt.Declaration.Value, readLocals, readParams, firstEventByLocal, trackFirstEvent: false);
                    break;
                case LocalReturnStatement retStmt when retStmt.Statement.Expression is { } retExpr:
                    CollectUsageFromExpr(retExpr, readLocals, readParams, firstEventByLocal, trackFirstEvent: isTopBlock);
                    break;
                case LocalConditionalDirectiveStatement condStmt:
                    foreach (var br in condStmt.Branches)
                        CollectUsageFromLocals(br.Statements, readLocals, readParams, firstEventByLocal, initializedLocals, localByDecl, isTopBlock: false);
                    break;
                case LocalThrowStatement throwStmt when throwStmt.Statement.Expression is { } throwExpr:
                    CollectUsageFromExpr(throwExpr, readLocals, readParams, firstEventByLocal, trackFirstEvent: false);
                    break;
                case LocalYieldStatement yieldStmt:
                    CollectUsageFromExpr(yieldStmt.Expression, readLocals, readParams, firstEventByLocal, trackFirstEvent: false);
                    break;
            }
        }
    }

    private void CollectUsageFromExpr(
        Expression? expr,
        HashSet<SymbolHandle> readLocals,
        HashSet<SymbolHandle> readParams,
        Dictionary<SymbolHandle, bool> firstEventByLocal,
        bool trackFirstEvent)
    {
        if (expr is null)
            return;

        if (expr is AssignmentExpression assign)
        {
            CollectUsageFromExpr(assign.RhsExpression, readLocals, readParams, firstEventByLocal, trackFirstEvent);

            bool isPlainAssign = assign.EqualsOperator.Kind == TokenKind.Equals;
            if (isPlainAssign &&
                assign.LhsExpression is NamedExpression lhsNamed &&
                context.ResolvedTree.TryGetReference(lhsNamed, out var lhsHandle))
            {
                if (lhsHandle.Kind == SymbolKind.Variable)
                {
                    if (trackFirstEvent && !firstEventByLocal.ContainsKey(lhsHandle))
                        firstEventByLocal[lhsHandle] = true;
                    return;
                }
                if (lhsHandle.Kind == SymbolKind.Parameter)
                    return;
            }

            CollectUsageFromExpr(assign.LhsExpression, readLocals, readParams, firstEventByLocal, trackFirstEvent: false);
            return;
        }

        if (context.ResolvedTree.TryGetReference(expr, out var symHandle))
        {
            if (symHandle.Kind == SymbolKind.Variable)
            {
                readLocals.Add(symHandle);
                if (trackFirstEvent && !firstEventByLocal.ContainsKey(symHandle))
                    firstEventByLocal[symHandle] = false;
            }
            else if (symHandle.Kind == SymbolKind.Parameter)
            {
                readParams.Add(symHandle);
            }
        }

        switch (expr)
        {
            case BlockExpression block:
                CollectUsageFromLocals(block.Locals, readLocals, readParams, firstEventByLocal, new(), new(), isTopBlock: false);
                CollectUsageFromExpr(block.FinalExpression, readLocals, readParams, firstEventByLocal, false);
                break;
            case ConstExpression constExpr:
                CollectUsageFromExpr(constExpr.Body, readLocals, readParams, firstEventByLocal, false);
                break;
            case LambdaExpression lambda:
                CollectUsageFromExpr(lambda.Body, readLocals, readParams, firstEventByLocal, false);
                break;
            case BinaryExpression bin:
                CollectUsageFromExpr(bin.LeftExpression, readLocals, readParams, firstEventByLocal, trackFirstEvent);
                CollectUsageFromExpr(bin.RightExpression, readLocals, readParams, firstEventByLocal, trackFirstEvent);
                break;
            case UnaryExpression unary:
                CollectUsageFromExpr(unary.Operand, readLocals, readParams, firstEventByLocal, trackFirstEvent);
                break;
            case FromEndExpression fromEnd:
                CollectUsageFromExpr(fromEnd.Operand, readLocals, readParams, firstEventByLocal, false);
                break;
            case RangeExpression range:
                if (range.Start is not null) CollectUsageFromExpr(range.Start, readLocals, readParams, firstEventByLocal, false);
                if (range.End is not null) CollectUsageFromExpr(range.End, readLocals, readParams, firstEventByLocal, false);
                if (range.Step is not null) CollectUsageFromExpr(range.Step, readLocals, readParams, firstEventByLocal, false);
                break;
            case CallExpression call:
                CollectUsageFromExpr(call.Callee, readLocals, readParams, firstEventByLocal, false);
                foreach (var arg in call.Arguments)
                    CollectUsageFromExpr(arg, readLocals, readParams, firstEventByLocal, false);
                break;
            case MemberAccessExpression ma:
                CollectUsageFromExpr(ma.Expression, readLocals, readParams, firstEventByLocal, false);
                break;
            case IndexExpression idx:
                CollectUsageFromExpr(idx.Expression, readLocals, readParams, firstEventByLocal, false);
                foreach (var arg in idx.Arguments)
                    CollectUsageFromExpr(arg, readLocals, readParams, firstEventByLocal, false);
                break;
            case IfExpression ifExpr:
                if (ifExpr.Declaration?.Declarator.Initializer?.Initializer is { } ifInit)
                    CollectUsageFromExpr(ifInit, readLocals, readParams, firstEventByLocal, false);
                CollectUsageFromExpr(ifExpr.Condition, readLocals, readParams, firstEventByLocal, trackFirstEvent);
                CollectUsageFromExpr(ifExpr.ThenExpression, readLocals, readParams, firstEventByLocal, false);
                if (ifExpr.ElseExpression is { } elseExpr)
                    CollectUsageFromExpr(elseExpr.Expression, readLocals, readParams, firstEventByLocal, false);
                break;
            case WhileExpression whileExpr:
                if (whileExpr.Declaration?.Declarator.Initializer?.Initializer is { } whileInit)
                    CollectUsageFromExpr(whileInit, readLocals, readParams, firstEventByLocal, false);
                CollectUsageFromExpr(whileExpr.Condition, readLocals, readParams, firstEventByLocal, false);
                CollectUsageFromExpr(whileExpr.Body, readLocals, readParams, firstEventByLocal, false);
                break;
            case ForExpression forExpr:
                CollectUsageFromExpr(forExpr.Collection, readLocals, readParams, firstEventByLocal, false);
                CollectUsageFromExpr(forExpr.Body, readLocals, readParams, firstEventByLocal, false);
                break;
            case MatchExpression matchExpr:
                CollectUsageFromExpr(matchExpr.Expression, readLocals, readParams, firstEventByLocal, false);
                foreach (var arm in matchExpr.Arms)
                    CollectUsageFromExpr(arm.Expression, readLocals, readParams, firstEventByLocal, false);
                break;
            case TryExpression tryExpr:
                CollectUsageFromExpr(tryExpr.TryBlock, readLocals, readParams, firstEventByLocal, false);
                foreach (var c in tryExpr.CatchClauses)
                    CollectUsageFromExpr(c.Block, readLocals, readParams, firstEventByLocal, false);
                if (tryExpr.FinallyClause is { } finallyClause)
                    CollectUsageFromExpr(finallyClause.Block, readLocals, readParams, firstEventByLocal, false);
                break;
            case ParenthesizedExpression paren:
                CollectUsageFromExpr(paren.Expression, readLocals, readParams, firstEventByLocal, trackFirstEvent);
                break;
            case AsExpression asExpr:
                CollectUsageFromExpr(asExpr.Expression, readLocals, readParams, firstEventByLocal, trackFirstEvent);
                break;
            case IsExpression isExpr:
                CollectUsageFromExpr(isExpr.Expression, readLocals, readParams, firstEventByLocal, trackFirstEvent);
                break;
            case TupleExpression tuple:
                foreach (var el in tuple.Arguments)
                    CollectUsageFromExpr(el, readLocals, readParams, firstEventByLocal, false);
                break;
            case CollectionExpression col:
                foreach (var el in col.Expressions)
                    CollectUsageFromExpr(el, readLocals, readParams, firstEventByLocal, false);
                break;
            case ArrayCreationExpression arr:
                foreach (var dim in arr.Sizes)
                    CollectUsageFromExpr(dim, readLocals, readParams, firstEventByLocal, false);
                if (arr.Initializer is { } arrInit)
                    foreach (var el in arrInit.Expressions)
                        CollectUsageFromExpr(el, readLocals, readParams, firstEventByLocal, false);
                break;
            case ObjectInitializerExpression objInit:
                foreach (var entry in objInit.Initializer.Expressions)
                    CollectUsageFromExpr(entry is AssignmentExpression a ? a.RhsExpression : entry, readLocals, readParams, firstEventByLocal, false);
                break;
            case VariantCreationExpression varCreate:
                CollectUsageFromExpr(varCreate.Target, readLocals, readParams, firstEventByLocal, false);
                foreach (var entry in varCreate.Initializer.Expressions)
                    CollectUsageFromExpr(entry is AssignmentExpression a ? a.RhsExpression : entry, readLocals, readParams, firstEventByLocal, false);
                break;
            case ConstructorCallExpression ctor:
                foreach (var arg in ctor.Arguments)
                    CollectUsageFromExpr(arg, readLocals, readParams, firstEventByLocal, false);
                break;
        }
    }

    private static bool IsPureInitializer(Expression expr) => expr switch
    {
        LiteralExpression => true,
        NamedExpression => true,
        ParenthesizedExpression p => IsPureInitializer(p.Expression),
        UnaryExpression u => u.OperatorToken.Kind is TokenKind.Minus or TokenKind.Plus or TokenKind.ExclamationMark && IsPureInitializer(u.Operand),
        BinaryExpression b => IsPureInitializer(b.LeftExpression) && IsPureInitializer(b.RightExpression),
        _ => false
    };
}
