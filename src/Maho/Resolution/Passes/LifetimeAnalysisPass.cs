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
        var sharedOwnership = new OwnershipTypeClassifier(context);

        foreach (var function in context.FunctionSymbols)
        {
            if (function.Flags.HasFlag(FunctionFlags.Intrinsic) || function.Syntax?.Body is FunctionEmptyBody)
                continue;
            if (function.Syntax?.Body is { } body)
                AnalyzeBody(context, body, context.GetSyntaxScope(body, function.EnclosingScope), ResolutionContext.GetHandle(function), sharedOwnership);
        }

        foreach (var method in context.MethodSymbols)
        {
            if (method.Flags.HasFlag(FunctionFlags.Intrinsic) || method.Syntax?.Body is FunctionEmptyBody)
                continue;
            if (method.Syntax?.Body is { } body)
                AnalyzeBody(context, body, context.GetSyntaxScope(body, method.EnclosingScope), ResolutionContext.GetHandle(method), sharedOwnership);
        }

        for (int i = 0; i < context.ResolvedTree.ResolvedLambdas.Count; i++)
        {
            var entry = context.ResolvedTree.ResolvedLambdas[i];
            AnalyzeLambdaBody(context, entry.Lambda, entry.Scope, entry.ContainingFunction, sharedOwnership);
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
                    var accScope = context.GetSyntaxScope(acc.Body, propScope);
                    var accBody = new OwnershipLowerer(context, sharedOwnership).LowerPropertyAccessor(prop, acc, accScope);
                    AnalyzeOwnershipBody(context, accBody, storeFactsFor: null, sharedOwnership);
                }
            }
        }

        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Syntax?.Declarator.Initializer?.Initializer is { } initExpr)
            {
                var globalScope = context.GetSyntaxScope(global.Syntax, global.EnclosingScope);
                var globalBody = new OwnershipLowerer(context, sharedOwnership).LowerGlobalInitializer(global, initExpr, globalScope);
                AnalyzeOwnershipBody(context, globalBody, storeFactsFor: null, sharedOwnership);
            }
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
        var profiler = context.Profiler;
        long lowerStart = profiler is not null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var body = new OwnershipLowerer(context, sharedOwnership).Lower(bodySyntax, scope, containingSymbol);
        if (profiler is not null)
            profiler.Record("Ownership.Lower", "ownership", System.Diagnostics.Stopwatch.GetTimestamp() - lowerStart);
        AnalyzeOwnershipBody(context, body, containingSymbol, sharedOwnership);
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
        AnalyzeOwnershipBody(context, body, storeFactsFor: null, sharedOwnership);
    }

    /// <summary>
    /// Runs move, borrow, borrow-escape, and drop-elaboration analyses on an ownership body, optionally caching move facts on <paramref name="storeFactsFor"/>.
    /// </summary>
    private static void AnalyzeOwnershipBody(ResolutionContext context, Ownership.OwnershipBody body, SymbolHandle? storeFactsFor, OwnershipTypeClassifier sharedOwnership)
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
            if (storeFactsFor is { } symHandle)
                context.SetOwnershipFacts(symHandle, facts);
            return;
        }

        var moveFacts = new MoveAnalysis(context, body, sharedOwnership).Analyze();
        new BorrowAnalysis(context, body).Analyze();
        new BorrowEscapeAnalysis(context, body, sharedOwnership).Analyze();
        new DropElaborator(context, moveFacts, sharedOwnership).Elaborate();
        if (storeFactsFor is { } storeHandle)
            context.SetOwnershipFacts(storeHandle, moveFacts);
    }
}
