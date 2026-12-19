using System.Collections.Generic;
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

        long macroStageStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
        var procEvaluator = Const.Phase1MacroStaging.PrepareEvaluator(syntaxTrees, refs, effectiveDiagnostics, effectiveOptions);
        if (profiler is not null)
            profiler.Record("Phase1MacroStaging", "macro", Stopwatch.GetTimestamp() - macroStageStart);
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
                long start = Stopwatch.GetTimestamp();
                pass.Resolve(context);
                profiler.Record(pass.GetType().Name, "semantic", Stopwatch.GetTimestamp() - start);
            }
            else
            {
                pass.Resolve(context);
            }
        }

        return context;
    }

    /// <summary>
    /// Executes incremental resolution reusing prior symbols and bindings when possible.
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
        return Resolve(syntaxTrees, referencedProjects, diagnostics: diagnostics, options: options, profiler: profiler);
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
