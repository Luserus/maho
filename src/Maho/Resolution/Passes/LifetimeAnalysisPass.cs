using System;
using System.Collections.Generic;
using System.Diagnostics;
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

    private struct WorkerProfilerTotals
    {
        public long LowerTicks, LowerAlloc;
        public long MoveTicks, MoveAlloc;
        public long BorrowTicks, BorrowAlloc;
        public long EscapeTicks, EscapeAlloc;
        public long DropTicks, DropAlloc;

        public void Flush(CompilationProfiler profiler)
        {
            if (LowerTicks > 0 || LowerAlloc > 0) profiler.Record("Ownership.Lower", "ownership", LowerTicks, LowerAlloc);
            if (MoveTicks > 0 || MoveAlloc > 0) profiler.Record("Ownership.Move", "ownership", MoveTicks, MoveAlloc);
            if (BorrowTicks > 0 || BorrowAlloc > 0) profiler.Record("Ownership.Borrow", "ownership", BorrowTicks, BorrowAlloc);
            if (EscapeTicks > 0 || EscapeAlloc > 0) profiler.Record("Ownership.Escape", "ownership", EscapeTicks, EscapeAlloc);
            if (DropTicks > 0 || DropAlloc > 0) profiler.Record("Ownership.Drop", "ownership", DropTicks, DropAlloc);
        }
    }

    private sealed class WorkerState
    {
        public OwnershipTypeClassifier Ownership;
        public OwnershipLowerer Lowerer;
        public long AllocStart;
        public WorkerProfilerTotals Profile;

        public WorkerState(ResolutionContext context, OwnershipTypeClassifier.SharedIndexes? sharedIndexes, long allocStart)
        {
            Ownership = new OwnershipTypeClassifier(context, sharedIndexes);
            Lowerer = new OwnershipLowerer(context, Ownership);
            AllocStart = allocStart;
        }
    }

    /// <summary>
    /// Incrementally runs ownership, move, borrow, escape, and drop analysis on a single callable body.
    /// </summary>
    internal static void AnalyzeSingleBody(ResolutionContext context, FunctionBlockBody body, Scope bodyScope, SymbolHandle callableHandle)
    {
        var sharedOwnership = new OwnershipTypeClassifier(context);
        var lowerer = new OwnershipLowerer(context, sharedOwnership);
        WorkerProfilerTotals dummy = default;
        var facts = AnalyzeBodyReturnFacts(context, body, bodyScope, callableHandle, sharedOwnership, lowerer, context.Profiler is not null, ref dummy);
        if (context.Profiler is not null)
            dummy.Flush(context.Profiler);
        if (facts is not null)
            context.SetOwnershipFacts(callableHandle, facts);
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
            context.ResolvedTree.ResolvedLambdas.Count +
            context.PropertySymbols.Count +
            context.GlobalVariableSymbols.Count);

        for (int fi = 0; fi < context.FunctionSymbols.Count; fi++)
        {
            var function = context.FunctionSymbols[fi];
            if (function.Flags.HasFlag(FunctionFlags.Intrinsic) || function.Syntax?.Body is FunctionEmptyBody)
                continue;
            if (function.Syntax?.Body is { } body)
            {
                items.Add(new WorkItem
                {
                    Kind = WorkItemKind.Callable,
                    Handle = context.MakeHandle(EishoCodec.TableId.FuncDef, fi),
                    BodySyntax = body,
                    Scope = context.GetSyntaxScope(body, function.EnclosingScope)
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

        var profiler = context.Profiler;
        bool trackProfile = profiler is not null;

        if (items.Count < ParallelThreshold)
        {
            var sharedOwnership = new OwnershipTypeClassifier(context);
            var lowerer = new OwnershipLowerer(context, sharedOwnership);
            WorkerProfilerTotals totals = default;
            for (int i = 0; i < items.Count; i++)
            {
                var facts = ExecuteWorkItem(context, items[i], sharedOwnership, lowerer, trackProfile, ref totals);
                if (facts is not null && items[i].Kind == WorkItemKind.Callable)
                    context.SetOwnershipFacts(items[i].Handle, facts);
            }
            if (profiler is not null)
                totals.Flush(profiler);
            return;
        }

        int diagStart = context.Diagnostics.Count;
        var producedFacts = new OwnershipFacts?[items.Count];
        var sharedIndexes = OwnershipTypeClassifier.BuildSharedIndexes(context);

        Parallel.For(
            0,
            items.Count,
            () => new WorkerState(context, sharedIndexes, trackProfile ? GC.GetAllocatedBytesForCurrentThread() : 0L),
            (i, _, state) =>
            {
                producedFacts[i] = ExecuteWorkItem(context, items[i], state.Ownership, state.Lowerer, trackProfile, ref state.Profile);
                return state;
            },
            state =>
            {
                if (profiler is not null)
                {
                    state.Profile.Flush(profiler);
                    profiler.RecordWorkerAlloc(GC.GetAllocatedBytesForCurrentThread() - state.AllocStart);
                }
            });

        for (int i = 0; i < items.Count; i++)
        {
            if (producedFacts[i] is { } facts && items[i].Kind == WorkItemKind.Callable)
                context.SetOwnershipFacts(items[i].Handle, facts);
        }

        context.Diagnostics.SortSince(diagStart);
    }

    private static OwnershipFacts? ExecuteWorkItem(
        ResolutionContext context,
        in WorkItem item,
        OwnershipTypeClassifier ownership,
        OwnershipLowerer lowerer,
        bool trackProfile,
        ref WorkerProfilerTotals profile)
    {
        switch (item.Kind)
        {
            case WorkItemKind.Callable:
                return AnalyzeBodyReturnFacts(context, item.BodySyntax!, item.Scope, item.Handle, ownership, lowerer, trackProfile, ref profile);
            case WorkItemKind.Lambda:
                AnalyzeLambdaBody(context, item.Lambda!, item.Scope, item.Handle, ownership, lowerer, trackProfile, ref profile);
                return null;
            case WorkItemKind.PropertyAccessor:
            {
                Ownership.OwnershipBody accBody;
                if (trackProfile)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    accBody = lowerer.LowerPropertyAccessor(item.Property!, item.Accessor!, item.Scope);
                    profile.LowerTicks += Stopwatch.GetTimestamp() - t0;
                    profile.LowerAlloc += GC.GetAllocatedBytesForCurrentThread() - a0;
                }
                else
                {
                    accBody = lowerer.LowerPropertyAccessor(item.Property!, item.Accessor!, item.Scope);
                }
                return AnalyzeOwnershipBodyReturnFacts(context, accBody, ownership, trackProfile, ref profile);
            }
            case WorkItemKind.GlobalInitializer:
            {
                Ownership.OwnershipBody globalBody;
                if (trackProfile)
                {
                    long a0 = GC.GetAllocatedBytesForCurrentThread();
                    long t0 = Stopwatch.GetTimestamp();
                    globalBody = lowerer.LowerGlobalInitializer(item.Global!, item.InitExpr!, item.Scope);
                    profile.LowerTicks += Stopwatch.GetTimestamp() - t0;
                    profile.LowerAlloc += GC.GetAllocatedBytesForCurrentThread() - a0;
                }
                else
                {
                    globalBody = lowerer.LowerGlobalInitializer(item.Global!, item.InitExpr!, item.Scope);
                }
                return AnalyzeOwnershipBodyReturnFacts(context, globalBody, ownership, trackProfile, ref profile);
            }
            default:
                return null;
        }
    }

    private static OwnershipFacts? AnalyzeBodyReturnFacts(
        ResolutionContext context,
        FunctionBody bodySyntax,
        Scope scope,
        SymbolHandle containingSymbol,
        OwnershipTypeClassifier sharedOwnership,
        OwnershipLowerer lowerer,
        bool trackProfile,
        ref WorkerProfilerTotals profile)
    {
        Ownership.OwnershipBody body;
        if (trackProfile)
        {
            long lowerAllocStart = GC.GetAllocatedBytesForCurrentThread();
            long lowerStart = Stopwatch.GetTimestamp();
            body = lowerer.Lower(bodySyntax, scope, containingSymbol);
            profile.LowerTicks += Stopwatch.GetTimestamp() - lowerStart;
            profile.LowerAlloc += GC.GetAllocatedBytesForCurrentThread() - lowerAllocStart;
        }
        else
        {
            body = lowerer.Lower(bodySyntax, scope, containingSymbol);
        }
        return AnalyzeOwnershipBodyReturnFacts(context, body, sharedOwnership, trackProfile, ref profile);
    }

    /// <summary>
    /// Lowers a lambda expression into an ownership body and runs ownership analyses without persisting move facts.
    /// </summary>
    private static void AnalyzeLambdaBody(
        ResolutionContext context,
        LambdaExpression lambda,
        Scope scope,
        SymbolHandle containingFunction,
        OwnershipTypeClassifier sharedOwnership,
        OwnershipLowerer lowerer,
        bool trackProfile,
        ref WorkerProfilerTotals profile)
    {
        Ownership.OwnershipBody body;
        if (trackProfile)
        {
            long lowerAllocStart = GC.GetAllocatedBytesForCurrentThread();
            long lowerStart = Stopwatch.GetTimestamp();
            body = lowerer.LowerLambda(lambda, scope, containingFunction);
            profile.LowerTicks += Stopwatch.GetTimestamp() - lowerStart;
            profile.LowerAlloc += GC.GetAllocatedBytesForCurrentThread() - lowerAllocStart;
        }
        else
        {
            body = lowerer.LowerLambda(lambda, scope, containingFunction);
        }
        AnalyzeOwnershipBodyReturnFacts(context, body, sharedOwnership, trackProfile, ref profile);
    }

    /// <summary>
    /// Runs move, borrow, borrow-escape, and drop-elaboration analyses on an ownership body and returns the move facts.
    /// </summary>
    private static OwnershipFacts AnalyzeOwnershipBodyReturnFacts(
        ResolutionContext context,
        Ownership.OwnershipBody body,
        OwnershipTypeClassifier sharedOwnership,
        bool trackProfile,
        ref WorkerProfilerTotals profile)
    {
        if (trackProfile)
        {
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            long t0 = Stopwatch.GetTimestamp();
            var facts = new MoveAnalysis(context, body, sharedOwnership).Analyze();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            long t1 = Stopwatch.GetTimestamp();
            new BorrowAnalysis(context, body).Analyze();
            long a2 = GC.GetAllocatedBytesForCurrentThread();
            long t2 = Stopwatch.GetTimestamp();
            new BorrowEscapeAnalysis(context, body, sharedOwnership).Analyze();
            long a3 = GC.GetAllocatedBytesForCurrentThread();
            long t3 = Stopwatch.GetTimestamp();
            new DropElaborator(context, facts, sharedOwnership).Elaborate();
            long a4 = GC.GetAllocatedBytesForCurrentThread();
            long t4 = Stopwatch.GetTimestamp();

            profile.MoveTicks += t1 - t0;
            profile.MoveAlloc += a1 - a0;
            profile.BorrowTicks += t2 - t1;
            profile.BorrowAlloc += a2 - a1;
            profile.EscapeTicks += t3 - t2;
            profile.EscapeAlloc += a3 - a2;
            profile.DropTicks += t4 - t3;
            profile.DropAlloc += a4 - a3;
            return facts;
        }

        var pushedImp = context.PushActiveImpliedBounds(body.ContainingSymbol);
        try
        {
            var moveFacts = new MoveAnalysis(context, body, sharedOwnership).Analyze();
            var regionSolver = new RegionSolver(context, body);
            regionSolver.Solve();
            new BorrowAnalysis(context, body, regionSolver.DeadOnFallthrough).Analyze();
            new BorrowEscapeAnalysis(context, body, sharedOwnership).Analyze();
            new DropElaborator(context, moveFacts, sharedOwnership).Elaborate();
            new DropChecker(context, body, sharedOwnership).Check();
            return moveFacts;
        }
        finally
        {
            ResolutionContext.PopActiveImpliedBounds(pushedImp);
        }
    }
}
