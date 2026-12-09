using System.Collections.Generic;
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
/// <item><description><see cref="IntrinsicDiscoveryPass"/>: Validates compiler intrinsic attributes, types, and operator interfaces.</description></item>
/// <item><description><see cref="DeclarationResolutionPass"/>: Resolves member signatures, field/param types, base types, and validates modifiers.</description></item>
/// <item><description><see cref="ExpressionResolutionPass"/>: Performs expression typing, operator overload resolution, and eager retroactive literal collapsing.</description></item>
/// <item><description><see cref="ConstantFoldingPass"/>: Evaluates pure compile-time expressions and records constants for branch analysis.</description></item>
/// <item><description><see cref="ControlFlowAnalysisPass"/>: Constructs control flow graphs (CFGs), checks reachability/dead code, and collapses unconstrained scalar literals in globals/fields.</description></item>
/// <item><description><see cref="LifetimeAnalysisPass"/>: Performs ownership, move, borrow, and drop analysis.</description></item>
/// <item><description><see cref="VisibilityAnalysisPass"/>: Verifies access boundaries (private, protected, internal, public) across member accesses, calls, and type references.</description></item>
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
        new ConstantFoldingPass(),
        new ControlFlowAnalysisPass(),
        new LifetimeAnalysisPass(),
        new VisibilityAnalysisPass(),
        new SafetyAnalysisPass(),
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
        CompilationOptions? options = null)
    {
        var effectiveDiagnostics = diagnostics ?? baseContext?.Diagnostics ?? new DiagnosticsManager();
        var effectiveOptions = options ?? baseContext?.Options;
        var refs = referencedProjects ?? baseContext?.ReferencedProjects;

        var procEvaluator = Const.Phase1MacroStaging.PrepareEvaluator(syntaxTrees, refs, effectiveDiagnostics, effectiveOptions);
        return ResolveCore(syntaxTrees, refs, baseContext, effectiveDiagnostics, effectiveOptions, procEvaluator, enablePhase1Staging: true);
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
    /// <param name="enablePhase1Staging">Whether phase-1 macro staging is enabled for this run.</param>
    /// <returns>The populated <see cref="ResolutionContext"/> after all passes complete.</returns>
    internal ResolutionContext ResolveCore(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        IReadOnlyList<ResolutionContext>? referencedProjects = null,
        ResolutionContext? baseContext = null,
        DiagnosticsManager? diagnostics = null,
        CompilationOptions? options = null,
        Macros.IProcMacroEvaluator? procMacroEvaluator = null,
        bool enablePhase1Staging = true)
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
            ProcMacroEvaluator = procMacroEvaluator
        };

        foreach (var pass in passes)
            pass.Resolve(context);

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
        CompilationOptions? options = null)
    {
        return Resolve(syntaxTrees, referencedProjects, diagnostics: diagnostics, options: options);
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
        CompilationOptions? options = null) =>
        Resolve([syntaxTree], referencedProjects, baseContext, diagnostics, options);
}
