using System.Collections.Generic;
using System.Threading.Tasks;
using Maho.Resolution.Ownership;
using Maho.Syntax;

namespace Maho.Resolution.Passes;

/// <summary>
/// Builds the ownership-specific CFG for every executable body and runs its first data-flow
/// analyses: implicit copy/move state, non-lexical safe loans, direct local-borrow escape
/// checking, and cleanup elaboration.  Later language work extends the same bodies with
/// declared lifetime constraints and projection-aware partial-move state.
/// </summary>
internal sealed class LifetimeAnalysisPass : ResolutionPass
{
    private const int ParallelThreshold = 16;

    private enum WorkItemKind : byte
    {
        Callable,
        Lambda,
        PropertyAccessor,
        GlobalInitializer
    }

    private readonly struct WorkItem
    {
        public WorkItemKind Kind { get; init; }
        public SymbolHandle Handle { get; init; }
        public FunctionBody? BodySyntax { get; init; }
        public LambdaExpression? Lambda { get; init; }
        public PropertySymbol? Property { get; init; }
        public PropertyAccessorDeclaration? Accessor { get; init; }
        public GlobalVariableSymbol? Global { get; init; }
        public Expression? InitExpr { get; init; }
        public Scope Scope { get; init; }
    }

    /// <summary>
    /// Incrementally runs ownership, move, borrow, escape, and drop analysis on a single callable body.
    /// </summary>
    internal static void AnalyzeSingleBody(ResolutionContext context, FunctionBlockBody body, Scope bodyScope, SymbolHandle callableHandle)
    {
        var sharedOwnership = new OwnershipTypeClassifier(context);
        AnalyzeBody(context, body, bodyScope, callableHandle, sharedOwnership);
    }

    /// <summary>
    /// Runs ownership analysis after expression resolution has supplied types, symbols, call
    /// targets, receiver modes, and the ordinary control-flow diagnostics.
    /// </summary>
    /// <remarks>
    /// Only callables with executable bodies are eligible. Intrinsics have no source storage model;
    /// property accessors await real synthetic receiver/value symbols.
    /// </remarks>
    public override void Resolve(ResolutionContext context)
    {
        var items = new List<WorkItem>(
            context.FunctionSymbols.Count +
            context.MethodSymbols.Count +
            context.ResolvedTree.ResolvedLambdas.Count +
            context.PropertySymbols.Count +
            context.GlobalVariableSymbols.Count);

        foreach (var function in context.FunctionSymbols)
        {
            if (function.Flags.HasFlag(FunctionFlags.Intrinsic) || function.Syntax?.Body is FunctionEmptyBody)
                continue;
            if (function.Syntax?.Body is { } body)
            {
                items.Add(new WorkItem
                {
                    Kind = WorkItemKind.Callable,
                    Handle = ResolutionContext.GetHandle(function),
                    BodySyntax = body,
                    Scope = context.GetSyntaxScope(body, function.EnclosingScope)
                });
            }
        }

        foreach (var method in context.MethodSymbols)
        {
            if (method.Flags.HasFlag(FunctionFlags.Intrinsic) || method.Syntax?.Body is FunctionEmptyBody)
                continue;
            if (method.Syntax?.Body is { } body)
            {
                items.Add(new WorkItem
                {
                    Kind = WorkItemKind.Callable,
                    Handle = ResolutionContext.GetHandle(method),
                    BodySyntax = body,
                    Scope = context.GetSyntaxScope(body, method.EnclosingScope)
                });
            }
        }

        for (int i = 0; i < context.ResolvedTree.ResolvedLambdas.Count; i++)
        {
            var entry = context.ResolvedTree.ResolvedLambdas[i];
            items.Add(new WorkItem
            {
                Kind = WorkItemKind.Lambda,
                Handle = entry.ContainingFunction,
                Lambda = entry.Lambda,
                Scope = entry.Scope
            });
        }

        foreach (var prop in context.PropertySymbols)
        {
            if (prop.Flags.HasFlag(FunctionFlags.Intrinsic) || prop.Syntax?.Body is not { } propBody)
                continue;

            var propScope = context.GetSyntaxScope(prop.Syntax, prop.EnclosingScope);
            foreach (var acc in propBody.Accessors)
            {
                if (acc.Body is not null && acc.Body is not FunctionEmptyBody)
                {
                    items.Add(new WorkItem
                    {
                        Kind = WorkItemKind.PropertyAccessor,
                        Property = prop,
                        Accessor = acc,
                        Scope = context.GetSyntaxScope(acc.Body, propScope)
                    });
                }
            }
        }

        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Syntax?.Declarator.Initializer?.Initializer is { } initExpr)
            {
                items.Add(new WorkItem
                {
                    Kind = WorkItemKind.GlobalInitializer,
                    Global = global,
                    InitExpr = initExpr,
                    Scope = context.GetSyntaxScope(global.Syntax, global.EnclosingScope)
                });
            }
        }

        if (items.Count < ParallelThreshold)
        {
            var sharedOwnership = new OwnershipTypeClassifier(context);
            for (int i = 0; i < items.Count; i++)
            {
                var facts = ExecuteWorkItem(context, items[i], sharedOwnership);
                if (facts is not null && items[i].Kind == WorkItemKind.Callable)
                    context.SetOwnershipFacts(items[i].Handle, facts);
            }
            return;
        }

        int diagStart = context.Diagnostics.Count;
        var producedFacts = new OwnershipFacts?[items.Count];

        Parallel.For(
            0,
            items.Count,
            () => new OwnershipTypeClassifier(context),
            (i, _, workerOwnership) =>
            {
                producedFacts[i] = ExecuteWorkItem(context, items[i], workerOwnership);
                return workerOwnership;
            },
            static _ => { });

        for (int i = 0; i < items.Count; i++)
        {
            if (producedFacts[i] is { } facts && items[i].Kind == WorkItemKind.Callable)
                context.SetOwnershipFacts(items[i].Handle, facts);
        }

        context.Diagnostics.SortSince(diagStart);
    }

    private static OwnershipFacts? ExecuteWorkItem(ResolutionContext context, in WorkItem item, OwnershipTypeClassifier ownership)
    {
        switch (item.Kind)
        {
            case WorkItemKind.Callable:
                return AnalyzeBodyReturnFacts(context, item.BodySyntax!, item.Scope, item.Handle, ownership);
            case WorkItemKind.Lambda:
                AnalyzeLambdaBody(context, item.Lambda!, item.Scope, item.Handle, ownership);
                return null;
            case WorkItemKind.PropertyAccessor:
            {
                var accBody = new OwnershipLowerer(context, ownership).LowerPropertyAccessor(item.Property!, item.Accessor!, item.Scope);
                return AnalyzeOwnershipBodyReturnFacts(context, accBody, ownership);
            }
            case WorkItemKind.GlobalInitializer:
            {
                var globalBody = new OwnershipLowerer(context, ownership).LowerGlobalInitializer(item.Global!, item.InitExpr!, item.Scope);
                return AnalyzeOwnershipBodyReturnFacts(context, globalBody, ownership);
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// Executes the required ownership-analysis order for a single callable and retains the move
    /// facts/body for later lowering consumers.
    /// </summary>
    /// <remarks>
    /// Drop elaboration deliberately runs last because it depends on stable move facts and mutates
    /// the ownership body. Borrow diagnostics run before mutation so their statement provenance
    /// remains exactly the source-lowered order.
    /// </remarks>
    private static void AnalyzeBody(ResolutionContext context, FunctionBody bodySyntax, Scope scope, SymbolHandle containingSymbol, OwnershipTypeClassifier sharedOwnership)
    {
        var facts = AnalyzeBodyReturnFacts(context, bodySyntax, scope, containingSymbol, sharedOwnership);
        if (facts is not null)
            context.SetOwnershipFacts(containingSymbol, facts);
    }

    private static OwnershipFacts? AnalyzeBodyReturnFacts(ResolutionContext context, FunctionBody bodySyntax, Scope scope, SymbolHandle containingSymbol, OwnershipTypeClassifier sharedOwnership)
    {
        var profiler = context.Profiler;
        long lowerStart = profiler is not null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var body = new OwnershipLowerer(context, sharedOwnership).Lower(bodySyntax, scope, containingSymbol);
        if (profiler is not null)
            profiler.Record("Ownership.Lower", "ownership", System.Diagnostics.Stopwatch.GetTimestamp() - lowerStart);
        return AnalyzeOwnershipBodyReturnFacts(context, body, sharedOwnership);
    }

    /// <summary>
    /// Lowers a lambda expression into an ownership body and runs ownership analyses without persisting move facts.
    /// </summary>
    private static void AnalyzeLambdaBody(ResolutionContext context, LambdaExpression lambda, Scope scope, SymbolHandle containingFunction, OwnershipTypeClassifier sharedOwnership)
    {
        var profiler = context.Profiler;
        long lowerStart = profiler is not null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var body = new OwnershipLowerer(context, sharedOwnership).LowerLambda(lambda, scope, containingFunction);
        if (profiler is not null)
            profiler.Record("Ownership.Lower", "ownership", System.Diagnostics.Stopwatch.GetTimestamp() - lowerStart);
        AnalyzeOwnershipBodyReturnFacts(context, body, sharedOwnership);
    }

    /// <summary>
    /// Runs move, borrow, borrow-escape, and drop-elaboration analyses on an ownership body and returns the move facts.
    /// </summary>
    private static OwnershipFacts AnalyzeOwnershipBodyReturnFacts(ResolutionContext context, Ownership.OwnershipBody body, OwnershipTypeClassifier sharedOwnership)
    {
        var profiler = context.Profiler;
        if (profiler is not null)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var facts = new MoveAnalysis(context, body, sharedOwnership).Analyze();
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
            new BorrowAnalysis(context, body).Analyze();
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            new BorrowEscapeAnalysis(context, body, sharedOwnership).Analyze();
            long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
            new DropElaborator(context, facts, sharedOwnership).Elaborate();
            long t4 = System.Diagnostics.Stopwatch.GetTimestamp();

            profiler.Record("Ownership.Move", "ownership", t1 - t0);
            profiler.Record("Ownership.Borrow", "ownership", t2 - t1);
            profiler.Record("Ownership.Escape", "ownership", t3 - t2);
            profiler.Record("Ownership.Drop", "ownership", t4 - t3);
            return facts;
        }

        var moveFacts = new MoveAnalysis(context, body, sharedOwnership).Analyze();
        new BorrowAnalysis(context, body).Analyze();
        new BorrowEscapeAnalysis(context, body, sharedOwnership).Analyze();
        new DropElaborator(context, moveFacts, sharedOwnership).Elaborate();
        return moveFacts;
    }
}
