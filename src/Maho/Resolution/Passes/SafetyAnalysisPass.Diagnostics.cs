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
            context.FunctionSymbols.Count);

        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Flags.HasFlag(FunctionFlags.Intrinsic) ||
                fn.Flags.HasFlag(FunctionFlags.Extern) ||
                fn.Syntax?.Body is not FunctionBlockBody body)
            {
                continue;
            }

            bool checkParams = fn.Parent is null
                ? !fn.Flags.HasFlag(FunctionFlags.Exported)
                : !(fn.Flags.HasFlag(FunctionFlags.Override) ||
                    fn.Flags.HasFlag(FunctionFlags.TraitScoped) ||
                    fn.ExplicitTraitName is not null ||
                    (fn.Parent is { } ph && context.GetTypeSymbol(ph) is { TypeKind: TypeKind.Trait }));

            items.Add((fn.Parameters, fn.LocalVariables, body, checkParams));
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
        var profiler = context.Profiler;
        System.Threading.Tasks.Parallel.For(
            0,
            items.Count,
            () => (Worker: new SafetyAnalysisPass { context = context }, Ownership: new OwnershipTypeClassifier(context), AllocStart: profiler is not null ? System.GC.GetAllocatedBytesForCurrentThread() : 0L),
            (i, _, state) =>
            {
                var item = items[i];
                state.Worker.currentSource = item.Body.GetSource();
                state.Worker.AnalyzeBodyUsage(item.Parameters, item.Locals, item.Body, item.CheckParams, state.Ownership);
                return state;
            },
            state =>
            {
                if (profiler is not null)
                    profiler.RecordWorkerAlloc(System.GC.GetAllocatedBytesForCurrentThread() - state.AllocStart);
            });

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
                FunctionSymbol f => f.Parent is { } mp ? GetSymbolNamespace(context.GetSymbol(mp)) : f.ContainingNamespace,
                GlobalVariableSymbol g => g.ContainingNamespace,
                ConstantSymbol c => c.ContainingNamespace,
                AliasSymbol a => a.ContainingNamespace,
                AttributeSymbol at => at.ContainingNamespace,
                MacroSymbol m => m.ContainingNamespace,
                ProcMacroSymbol pm => pm.ContainingNamespace,
                ExtensionSymbol ex => ex.EnclosingScope.EnclosingNamespaces.Count > 0 ? ex.EnclosingScope.EnclosingNamespaces[0] : null,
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
                localByDecl[declSyntax] = ResolutionContext.FindHandleInScope(local);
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

            var handle = ResolutionContext.FindHandleInScope(local);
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
                {
                    if (context.GetParameterSymbol(lhsHandle) is { } lhsParam &&
                        (lhsParam.IsAlias || OwnershipLowerer.IsOutType(lhsParam.Type)))
                    {
                        readParams.Add(lhsHandle);
                    }
                    return;
                }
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
            case AwaitExpression awaitExpr:
                CollectUsageFromExpr(awaitExpr.Operand, readLocals, readParams, firstEventByLocal, false);
                break;
            case ExtensionQualifiedExpression extQual:
                CollectUsageFromExpr(extQual.Target, readLocals, readParams, firstEventByLocal, false);
                break;
            case GenericIndexExpression genIndex:
                CollectUsageFromExpr(genIndex.Expression, readLocals, readParams, firstEventByLocal, false);
                break;
            case PackIndexExpression packIndex:
                CollectUsageFromExpr(packIndex.Expression, readLocals, readParams, firstEventByLocal, false);
                CollectUsageFromExpr(packIndex.IndexExpression, readLocals, readParams, firstEventByLocal, false);
                break;
            case NamedArgumentExpression namedArg:
                CollectUsageFromExpr(namedArg.Value, readLocals, readParams, firstEventByLocal, false);
                break;
            case MultiTermExpression multiTerm:
                foreach (var term in multiTerm.Terms)
                    CollectUsageFromExpr(term, readLocals, readParams, firstEventByLocal, false);
                break;
            case MatchExpression matchExpr:
                CollectUsageFromExpr(matchExpr.Expression, readLocals, readParams, firstEventByLocal, false);
                foreach (var arm in matchExpr.Arms)
                {
                    if (arm.GuardExpression is not null)
                        CollectUsageFromExpr(arm.GuardExpression, readLocals, readParams, firstEventByLocal, false);
                    CollectUsageFromExpr(arm.Expression, readLocals, readParams, firstEventByLocal, false);
                }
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
                if (arr.AllocationArguments is { } arrAllocArgs)
                    foreach (var a in arrAllocArgs)
                        CollectUsageFromExpr(a, readLocals, readParams, firstEventByLocal, false);
                foreach (var dim in arr.Sizes)
                    CollectUsageFromExpr(dim, readLocals, readParams, firstEventByLocal, false);
                if (arr.Initializer is { } arrInit)
                    foreach (var el in arrInit.Expressions)
                        CollectUsageFromExpr(el, readLocals, readParams, firstEventByLocal, false);
                if (arr.WithClause is { } arrWithClause)
                    foreach (var entry in arrWithClause.Initializer.Expressions)
                        CollectUsageFromExpr(entry is AssignmentExpression a ? a.RhsExpression : entry, readLocals, readParams, firstEventByLocal, false);
                break;
            case ObjectInitializerExpression objInit:
                if (objInit.AllocationArguments is { } initAllocArgs)
                    foreach (var a in initAllocArgs)
                        CollectUsageFromExpr(a, readLocals, readParams, firstEventByLocal, false);
                foreach (var entry in objInit.Initializer.Expressions)
                    CollectUsageFromExpr(entry is AssignmentExpression a ? a.RhsExpression : entry, readLocals, readParams, firstEventByLocal, false);
                break;
            case VariantCreationExpression varCreate:
                CollectUsageFromExpr(varCreate.Target, readLocals, readParams, firstEventByLocal, false);
                foreach (var entry in varCreate.Initializer.Expressions)
                    CollectUsageFromExpr(entry is AssignmentExpression a ? a.RhsExpression : entry, readLocals, readParams, firstEventByLocal, false);
                break;
            case ConstructorCallExpression ctor:
                if (ctor.AllocationArguments is { } ctorAllocArgs)
                    foreach (var a in ctorAllocArgs)
                        CollectUsageFromExpr(a, readLocals, readParams, firstEventByLocal, false);
                foreach (var arg in ctor.Arguments)
                    CollectUsageFromExpr(arg, readLocals, readParams, firstEventByLocal, false);
                if (ctor.WithClause is { } ctorWithClause)
                    foreach (var entry in ctorWithClause.Initializer.Expressions)
                        CollectUsageFromExpr(entry is AssignmentExpression a ? a.RhsExpression : entry, readLocals, readParams, firstEventByLocal, false);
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
