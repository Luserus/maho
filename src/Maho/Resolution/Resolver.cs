using System.Collections.Generic;
using System;
using System.Diagnostics;
using Maho.Diagnostics;
using Maho.Resolution.Passes;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>
/// Orchestrates the semantic analysis and resolution pipeline of the Maho compiler.
/// <para>
/// Executes the resolution passes in strict dependency order:
/// <list type="number">
/// <item><description><see cref="MacroExpansionPass"/>: Expands syntactic macros with hygiene tracking.</description></item>
/// <item><description><see cref="SymbolDiscoveryPass"/>: Discovers declarations and builds the lexical scope tree.</description></item>
/// <item><description><see cref="IntrinsicDiscoveryPass"/>: Validates compiler intrinsic attributes, types, and operator traits.</description></item>
/// <item><description><see cref="DeclarationResolutionPass"/>: Resolves member signatures, field/param types, base types, and validates modifiers.</description></item>
/// <item><description><see cref="ExpressionResolutionPass"/>: Performs expression typing, operator overload resolution, and eager retroactive literal collapsing.</description></item>
/// <item><description><see cref="VisibilityAnalysisPass"/>: Verifies access boundaries (private, protected, internal, public) across member accesses, calls, and type references.</description></item>
/// <item><description><see cref="ConstAnalysisPass"/>: Validates <c>const</c> boundaries, folds compile-time constants/expressions, and checks reusable <c>const</c> types before CFG analysis.</description></item>
/// <item><description><see cref="ControlFlowAnalysisPass"/>: Constructs control flow graphs (CFGs), checks reachability/dead code, and collapses unconstrained scalar literals in globals/fields.</description></item>
/// <item><description><see cref="LifetimeAnalysisPass"/>: Performs ownership, move, borrow, and drop analysis.</description></item>
/// <item><description><see cref="SafetyAnalysisPass"/>: Verifies <c>unsafeonly</c> and <c>unsafe</c> safety boundaries.</description></item>
/// </list>
/// </para>
/// </summary>
internal sealed class Resolver
{
    private readonly ResolutionPass[] passes =
    [
        new MacroExpansionPass(),
        new SymbolDiscoveryPass(),
        new IntrinsicDiscoveryPass(),
        new DeclarationResolutionPass(),
        new ExpressionResolutionPass(),
        new ReflectionFlagPropagationPass(),
        new VisibilityAnalysisPass(),
        new ConstAnalysisPass(),
        new ControlFlowAnalysisPass(),
        new LifetimeAnalysisPass(),
        new SafetyAnalysisPass()
    ];

    private readonly ResolutionPass[] phase1Passes =
    [
        new MacroExpansionPass(),
        new SymbolDiscoveryPass(),
        new IntrinsicDiscoveryPass(),
        new DeclarationResolutionPass(),
        new ExpressionResolutionPass(),
        new ReflectionFlagPropagationPass(),
        new ConstAnalysisPass()
    ];

    private readonly ResolvedTree resolvedTree = new ResolvedTree();

    /// <summary>
    /// Executes the full resolution pipeline across a list of syntax trees.
    /// </summary>
    /// <param name="syntaxTrees">The parsed syntax trees representing source compilation units.</param>
    /// <param name="referencedProjects">Referenced compiled project contexts providing external symbols and intrinsics.</param>
    /// <param name="baseContext">Optional base context from an earlier compilation stage.</param>
    /// <param name="diagnostics">Optional diagnostics manager for error and warning aggregation.</param>
    /// <param name="options">Optional compilation configuration options.</param>
    /// <returns>A fully resolved <see cref="ResolutionContext"/> containing the semantic model, symbol tables, and CFGs.</returns>
    public ResolutionContext Resolve(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        IReadOnlyList<ResolutionContext>? referencedProjects = null,
        ResolutionContext? baseContext = null,
        DiagnosticsManager? diagnostics = null,
        CompilationOptions? options = null,
        CompilationProfiler? profiler = null)
    {
        var effectiveDiagnostics = diagnostics ?? baseContext?.Diagnostics ?? new DiagnosticsManager();
        var effectiveOptions = options ?? baseContext?.Options;
        var refs = referencedProjects ?? baseContext?.ReferencedProjects;

        long macroAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
        long macroStageStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
        var procEvaluator = Const.Phase1MacroStaging.PrepareEvaluator(syntaxTrees, refs, effectiveDiagnostics, effectiveOptions);
        if (profiler is not null)
            profiler.Record("Phase1MacroStaging", "macro", Stopwatch.GetTimestamp() - macroStageStart, GC.GetAllocatedBytesForCurrentThread() - macroAllocStart);
        return ResolveCore(syntaxTrees, refs, baseContext, effectiveDiagnostics, effectiveOptions, procEvaluator, isPhase1Staging: false, profiler: profiler);
    }

    /// <summary>
    /// Creates a <see cref="ResolutionContext"/> and runs all configured resolution passes sequentially.
    /// </summary>
    /// <param name="syntaxTrees">The parsed syntax trees representing source compilation units.</param>
    /// <param name="referencedProjects">Referenced compiled project contexts providing external symbols and intrinsics.</param>
    /// <param name="baseContext">Optional base context from an earlier compilation stage.</param>
    /// <param name="diagnostics">Optional diagnostics manager for error and warning aggregation.</param>
    /// <param name="options">Optional compilation configuration options.</param>
    /// <param name="procMacroEvaluator">Optional pre-staged procedural macro evaluator for phase-1 macro expansion.</param>
    /// <param name="isPhase1Staging">Whether this run is lightweight Phase-1 macro staging.</param>
    /// <returns>The populated <see cref="ResolutionContext"/> after all passes complete.</returns>
    internal ResolutionContext ResolveCore(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        IReadOnlyList<ResolutionContext>? referencedProjects = null,
        ResolutionContext? baseContext = null,
        DiagnosticsManager? diagnostics = null,
        CompilationOptions? options = null,
        Macros.IProcMacroEvaluator? procMacroEvaluator = null,
        bool isPhase1Staging = false,
        CompilationProfiler? profiler = null)
    {
        var context = new ResolutionContext(
            syntaxTrees,
            resolvedTree: baseContext?.ResolvedTree ?? resolvedTree,
            globalNamespace: baseContext?.GlobalNamespace,
            scopes: baseContext?.Scopes,
            referencedProjects: referencedProjects ?? baseContext?.ReferencedProjects,
            diagnostics: diagnostics ?? baseContext?.Diagnostics,
            options: options ?? baseContext?.Options,
            discoveredIntrinsics: baseContext?.DiscoveredIntrinsics,
            discoveredOperators: baseContext?.DiscoveredOperators,
            baseContext: baseContext)
        {
            ProcMacroEvaluator = procMacroEvaluator,
            IsPhase1Staging = isPhase1Staging,
            Profiler = profiler
        };

        var pipeline = isPhase1Staging ? phase1Passes : passes;
        foreach (var pass in pipeline)
        {
            if (profiler is not null)
            {
                profiler.BeginPass();
                long allocStart = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                pass.Resolve(context);
                long passAlloc = (GC.GetAllocatedBytesForCurrentThread() - allocStart) + profiler.TakePassParallelAlloc();
                profiler.Record(pass.GetType().Name, "semantic", Stopwatch.GetTimestamp() - start, passAlloc);
            }
            else
            {
                pass.Resolve(context);
            }
        }

        if (!isPhase1Staging)
            PopulateIncrementalFingerprints(context);

        return context;
    }

    private static void PopulateIncrementalFingerprints(ResolutionContext context)
    {
        var declToHandle = new Dictionary<FunctionDeclaration, SymbolHandle>(ReferenceEqualityComparer.Instance);
        for (int fi = 0; fi < context.FunctionSymbols.Count; fi++)
        {
            var fn = context.FunctionSymbols[fi];
            if (fn.Syntax is not null)
                declToHandle[fn.Syntax] = context.MakeHandle(EishoCodec.TableId.FuncDef, fi);
        }

        var fingerprints = new Dictionary<string, Incremental.FileFingerprint>(context.SyntaxTrees.Count, System.StringComparer.Ordinal);
        var bodyHandles = new Dictionary<Incremental.CallableBodyKey, SymbolHandle>();

        foreach (var tree in context.SyntaxTrees)
        {
            if (tree.ContainsMacroSyntax || tree.WasMacroExpanded || tree.FilePath is null)
                continue;

            var fp = Incremental.FileSignatureHasher.Compute(tree);
            fingerprints[tree.FilePath] = fp;
            foreach (var (key, entry) in fp.Callables)
            {
                if (declToHandle.TryGetValue(entry.Declaration, out var handle))
                    bodyHandles[key] = handle;
            }
        }

        context.FileFingerprints = fingerprints;
        context.CallableBodyHandles = bodyHandles;
    }

    /// <summary>
    /// Executes incremental resolution reusing prior symbols and bindings when only eligible
    /// non-<c>const</c>, non-macro function/method bodies changed; otherwise falls back to full <see cref="Resolve"/>.
    /// </summary>
    public ResolutionContext ResolveIncremental(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        HashSet<string> changedPaths,
        IReadOnlyList<ResolutionContext>? referencedProjects = null,
        Compilation? cachedCompilation = null,
        DiagnosticsManager? diagnostics = null,
        CompilationOptions? options = null,
        CompilationProfiler? profiler = null)
    {
        if (TryResolveBodiesIncremental(syntaxTrees, changedPaths, referencedProjects, cachedCompilation, options, profiler, out var updated))
            return updated;

        profiler?.Record("Incremental.Bailout", "semantic", 0);
        return Resolve(syntaxTrees, referencedProjects, diagnostics: diagnostics, options: options, profiler: profiler);
    }

    private bool TryResolveBodiesIncremental(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        HashSet<string> changedPaths,
        IReadOnlyList<ResolutionContext>? referencedProjects,
        Compilation? cachedCompilation,
        CompilationOptions? options,
        CompilationProfiler? profiler,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ResolutionContext? updatedContext)
    {
        updatedContext = null;
        if (cachedCompilation?.Context is not { } cached ||
            cached.FileFingerprints is not { } oldFingerprints ||
            cached.CallableBodyHandles is not { } bodyHandles ||
            changedPaths.Count == 0)
        {
            return false;
        }

        if (options is not null && cachedCompilation.Options.RequiresReanalysis(options))
            return false;

        if (syntaxTrees.Count != cached.SyntaxTrees.Count)
            return false;

        int newRefCount = referencedProjects?.Count ?? 0;
        if (newRefCount != cached.ReferencedProjects.Count)
            return false;
        if (referencedProjects is not null)
        {
            for (int i = 0; i < newRefCount; i++)
            {
                if (!ReferenceEquals(referencedProjects[i], cached.ReferencedProjects[i]))
                    return false;
            }
        }

        long hashAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
        long hashStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
        var dirtyEntries = new List<(SyntaxTree NewTree, Incremental.FileFingerprint NewFp, Incremental.CallableBodyKey Key, FunctionDeclaration NewDecl, string NewBodyHash, Maho.Text.TextSpan OldBodySpan, Symbol Callable, SymbolHandle Handle)>();
        var changedFingerprints = new Dictionary<string, Incremental.FileFingerprint>(System.StringComparer.Ordinal);

        foreach (var tree in syntaxTrees)
        {
            if (tree.FilePath is not { } treePath || !changedPaths.Contains(treePath))
                continue;

            if (tree.ContainsMacroSyntax || tree.WasMacroExpanded || tree.SyntaxDiagnostics.HasErrors)
                return false;

            if (!oldFingerprints.TryGetValue(treePath, out var oldFp))
                return false;

            var newFp = Incremental.FileSignatureHasher.Compute(tree);
            if (!string.Equals(newFp.SignatureHash, oldFp.SignatureHash, System.StringComparison.Ordinal))
                return false;

            if (newFp.Callables.Count != oldFp.Callables.Count)
                return false;

            foreach (var (key, newEntry) in newFp.Callables)
            {
                if (!oldFp.Callables.TryGetValue(key, out var oldEntry))
                    return false;

                if (string.Equals(newEntry.BodyHash, oldEntry.BodyHash, System.StringComparison.Ordinal) &&
                    newEntry.BodySpan.Start == oldEntry.BodySpan.Start &&
                    newEntry.BodySpan.End == oldEntry.BodySpan.End)
                {
                    continue;
                }

                if (!bodyHandles.TryGetValue(key, out var handle))
                    return false;

                var sym = cached.GetSymbol(handle);
                if (sym is not FunctionSymbol and not FunctionSymbol)
                    return false;

                if (sym is FunctionSymbol fn && (fn.Flags.HasFlag(FunctionFlags.Const) || fn.Flags.HasFlag(FunctionFlags.ConstOnly) || fn.Flags.HasFlag(FunctionFlags.Intrinsic) || fn.Flags.HasFlag(FunctionFlags.Extern)))
                    return false;
                if (sym is FunctionSymbol m && (m.Flags.HasFlag(FunctionFlags.Const) || m.Flags.HasFlag(FunctionFlags.ConstOnly) || m.Flags.HasFlag(FunctionFlags.Intrinsic) || m.Flags.HasFlag(FunctionFlags.Extern)))
                    return false;

                dirtyEntries.Add((tree, newFp, key, newEntry.Declaration, newEntry.BodyHash, oldEntry.BodySpan, sym, handle));
            }

            changedFingerprints[treePath] = newFp;
        }

        if (profiler is not null)
            profiler.Record("Incremental.SignatureHash", "semantic", Stopwatch.GetTimestamp() - hashStart, GC.GetAllocatedBytesForCurrentThread() - hashAllocStart);

        if (dirtyEntries.Count == 0)
            return false;

        // Commit in-place: swap trees, evict stale state for dirty bodies, and re-run Passes 5-10 on each dirty body only.
        long resetAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
        long resetStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
        cached.SyntaxTrees = syntaxTrees;
        foreach (var (path, fp) in changedFingerprints)
            oldFingerprints[path] = fp;

        var prepared = new List<(string? FilePath, SymbolHandle Handle, Symbol Callable, FunctionDeclaration Decl, FunctionBlockBody Body, Scope BodyScope, TypeRef ReturnType, string Name)>(dirtyEntries.Count);
        var discoveryPass = new SymbolDiscoveryPass();

        foreach (var entry in dirtyEntries)
        {
            var oldSyntax = entry.Callable is FunctionSymbol fnOld ? fnOld.Syntax : ((FunctionSymbol)entry.Callable).Syntax;
            var oldSource = oldSyntax?.Body?.GetSource();
            var oldBodySpan = entry.OldBodySpan;
            var newBody = (FunctionBlockBody)entry.NewDecl.Body!;

            if (oldSource is not null && entry.NewTree.FilePath is { } clearPath)
                cached.ClearCallableBodyState(entry.Handle, oldSource, oldBodySpan, clearPath);

            var ownedScope = entry.Callable.EnclosingScope.ChildScopes.TryGetValue(entry.Handle, out var sc)
                ? sc
                : entry.Callable.EnclosingScope;

            if (entry.Callable is FunctionSymbol fn)
            {
                fn.LocalVariables.Clear();
                fn.Syntax = entry.NewDecl;
                cached.CurrentTreeFilePath = entry.NewTree.FilePath;
                discoveryPass.RediscoverSingleBody(cached, entry.Handle, newBody, ownedScope);
                prepared.Add((entry.NewTree.FilePath, entry.Handle, fn, entry.NewDecl, newBody, ownedScope, fn.ReturnType, fn.Name.Text));
            }
        }

        if (profiler is not null)
            profiler.Record("Incremental.BodyReset", "semantic", Stopwatch.GetTimestamp() - resetStart, GC.GetAllocatedBytesForCurrentThread() - resetAllocStart);

        long passAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
        long passStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
        var declPass = new DeclarationResolutionPass();
        var exprPass = new ExpressionResolutionPass();
        var visPass = new VisibilityAnalysisPass();
        var constPass = new ConstAnalysisPass();
        var cfgPass = new ControlFlowAnalysisPass();
        var safetyPass = new SafetyAnalysisPass();

        foreach (var item in prepared)
        {
            cached.CurrentTreeFilePath = item.FilePath;
            IReadOnlyList<LocalVariableSymbol> itemLocals = item.Callable switch
            {
                FunctionSymbol fn => fn.LocalVariables,
                _ => []
            };
            declPass.ResolveSingleBody(cached, item.Handle, item.Body, item.BodyScope, itemLocals);
            exprPass.ResolveSingleBody(cached, item.Handle, item.Body, item.BodyScope, item.ReturnType);
            visPass.CheckSingleBody(cached, item.Handle, item.Callable, item.Body, item.BodyScope);
            constPass.CheckSingleBody(cached, item.Callable, item.Body);
            cfgPass.AnalyzeSingleBody(cached, item.Handle, item.Name, item.ReturnType, item.Decl, item.Body);
            LifetimeAnalysisPass.AnalyzeSingleBody(cached, item.Body, item.BodyScope, item.Handle);
            safetyPass.CheckSingleBody(cached, item.Callable, item.Body);
        }

        cached.CurrentTreeFilePath = null;
        if (profiler is not null)
            profiler.Record("Incremental.BodyPasses", "semantic", Stopwatch.GetTimestamp() - passStart, GC.GetAllocatedBytesForCurrentThread() - passAllocStart);

        updatedContext = cached;
        return true;
    }

    /// <summary>
    /// Executes the full resolution pipeline on a single <see cref="SyntaxTree"/>.
    /// </summary>
    /// <param name="syntaxTree">The syntax tree to resolve.</param>
    /// <param name="referencedProjects">Referenced compiled project contexts providing external symbols and intrinsics.</param>
    /// <param name="baseContext">Optional base context from an earlier compilation stage.</param>
    /// <param name="diagnostics">Optional diagnostics manager for error and warning aggregation.</param>
    /// <param name="options">Optional compilation configuration options.</param>
    /// <returns>A fully resolved <see cref="ResolutionContext"/> containing the semantic model, symbol tables, and CFGs.</returns>
    public ResolutionContext Resolve(
        SyntaxTree syntaxTree,
        IReadOnlyList<ResolutionContext>? referencedProjects = null,
        ResolutionContext? baseContext = null,
        DiagnosticsManager? diagnostics = null,
        CompilationOptions? options = null,
        CompilationProfiler? profiler = null) =>
        Resolve([syntaxTree], referencedProjects, baseContext, diagnostics, options, profiler: profiler);
}
