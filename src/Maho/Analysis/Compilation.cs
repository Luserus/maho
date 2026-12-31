using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Maho.Diagnostics;
using Maho.Resolution;
using Maho.Syntax;
using Maho.Text;
using Maho.Tooling;

namespace Maho;

/// <summary>
/// Represents an immutable compilation unit or project batch in the Maho compiler.
/// Coordinates lexing, parsing, multi-file syntax trees, project references, and semantic resolution.
/// </summary>
public sealed class Compilation
{
    /// <summary> Gets the project name or assembly identity for this compilation. </summary>
    public string ProjectName { get; }

    /// <summary> Gets the canonical PascalCase symbolic module name for this compilation, or <see langword="null"/> for an unnamed module. </summary>
    public string? ModuleName => Context.ModuleName;

    /// <summary> Gets the ordered parsed syntax trees for all source files in this compilation. </summary>
    public IReadOnlyList<SyntaxTree> SyntaxTrees { get; }

    /// <summary> Gets the ordered parsed syntax trees for all source files in this compilation. </summary>
    public IReadOnlyList<SyntaxTree> Files => SyntaxTrees;

    /// <summary> Gets the configuration options used during compilation. </summary>
    public CompilationOptions Options { get; }

    /// <summary> Gets the entry point source file path, if specified or inferred. </summary>
    public string? EntryFile { get; }

    /// <summary> Gets the referenced external project compilations. </summary>
    public IReadOnlyList<Compilation> ReferencedCompilations { get; }

    /// <summary> Gets the project-wide semantic resolution context. </summary>
    internal ResolutionContext Context { get; }

    /// <summary> Indicates whether this compilation uses any GC-managed runtime features. </summary>
    public bool UsesManagedRuntime => Context.UsesManagedRuntime;

    /// <summary> Gets aggregated diagnostics reported across all phases of compilation. </summary>
    public IReadOnlyList<DiagnosticInfo> Diagnostics { get; }

    /// <summary> Gets the compiled artifact containing generated MHIL instructions. </summary>
    public CompiledArtifact Artifact { get; }

    /// <summary> Gets execution timers for each compiler pipeline phase. </summary>
    public CompilationPhaseTimers PhaseTimers { get; }

    /// <summary> Gets total elapsed compilation time across all phases. </summary>
    public TimeSpan Elapsed => PhaseTimers.Total;

    /// <summary> Gets file I/O or access errors keyed by file path. </summary>
    public IReadOnlyDictionary<string, (string ErrorMessage, bool IsInternal)> FileErrors { get; }

    /// <summary> Indicates whether any fatal error or escalated warning diagnostics were emitted. </summary>
    public bool HasErrors => Diagnostics.Any(d =>
        d.Severity == DiagnosticSeverity.Error ||
        (Options.WarningsAsErrors && d.Severity == DiagnosticSeverity.Warning));

    /// <summary>
    /// Gets the primary source path if this compilation represents a single file, or the entry file.
    /// </summary>
    public string? SourcePath => SyntaxTrees.Count == 1 ? SyntaxTrees[0].FilePath : EntryFile;


    /// <summary>
    /// Gets diagnostics across the compilation, optionally filtered by a specific source file path.
    /// </summary>
    public IReadOnlyList<DiagnosticInfo> GetDiagnostics(string? filePath = null)
    {
        if (string.IsNullOrEmpty(filePath))
            return Diagnostics;

        return Diagnostics.Where(d => string.Equals(d.SourcePath, filePath, StringComparison.Ordinal)).ToList();
    }

    /// <summary>
    /// Finds a parsed syntax tree by its file path.
    /// </summary>
    public SyntaxTree? GetSyntaxTree(string filePath) =>
        SyntaxTrees.FirstOrDefault(t => string.Equals(t.FilePath, filePath, StringComparison.Ordinal));

    private readonly Dictionary<SyntaxTree, SemanticModel> semanticModels = [];
    private readonly Dictionary<string, SemanticModel> semanticModelsByPath = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets the semantic model for a syntax tree in this compilation.
    /// </summary>
    /// <param name="syntaxTree">The syntax tree whose semantic model to retrieve.</param>
    /// <returns>The <see cref="SemanticModel"/>, or <see langword="null"/> if not present.</returns>
    public SemanticModel? GetSemanticModel(SyntaxTree syntaxTree) =>
        semanticModels.TryGetValue(syntaxTree, out var model) ? model : null;

    /// <summary>
    /// Gets the semantic model for a source file path in this compilation.
    /// </summary>
    /// <param name="filePath">The source file path whose semantic model to retrieve, or <see langword="null"/> for a single unnamed tree.</param>
    /// <returns>The <see cref="SemanticModel"/>, or <see langword="null"/> if not present.</returns>
    public SemanticModel? GetSemanticModel(string? filePath)
    {
        if (filePath is null)
            return SyntaxTrees.Count == 1 && SyntaxTrees[0].FilePath is null && semanticModels.TryGetValue(SyntaxTrees[0], out var singleModel)
                ? singleModel
                : null;
        return semanticModelsByPath.TryGetValue(filePath, out var model) ? model : null;
    }

    /// <summary>
    /// LSP Go-to-Definition: resolves definition location for a symbol at the given file and position.
    /// </summary>
    /// <param name="filePath">The source file path containing the symbol reference.</param>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>A <see cref="DefinitionLocation"/> if resolved; otherwise <see langword="null"/>.</returns>
    public DefinitionLocation? FindDefinition(string? filePath, int line, int column) =>
        GetSemanticModel(filePath)?.FindDefinition(line, column);

    /// <summary>
    /// LSP Find-All-References: finds all references across the compilation for a symbol at the given position.
    /// </summary>
    /// <param name="filePath">The source file path containing the symbol reference.</param>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <param name="includeDeclaration">Whether to include the symbol's declaration in the results.</param>
    /// <returns>A list of reference locations matching the target symbol.</returns>
    public IReadOnlyList<ReferenceLocation> FindReferences(string? filePath, int line, int column, bool includeDeclaration = true) =>
        GetSemanticModel(filePath)?.FindReferences(line, column, includeDeclaration) ?? [];

    /// <summary>
    /// LSP Hover: gets hover tooltip information for a symbol or expression at the given position.
    /// </summary>
    /// <param name="filePath">The source file path.</param>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>Hover tooltip details, or <see langword="null"/> if no symbol or expression is at the position.</returns>
    public HoverInfo? GetHover(string? filePath, int line, int column) =>
        GetSemanticModel(filePath)?.GetHover(line, column);

    /// <summary>
    /// LSP Document Symbols: retrieves hierarchical outline symbols for the given file.
    /// </summary>
    /// <param name="filePath">The source file path.</param>
    /// <returns>A list of document outline symbols.</returns>
    public IReadOnlyList<DocumentSymbolInfo> GetDocumentSymbols(string? filePath) =>
        GetSemanticModel(filePath)?.GetDocumentSymbols() ?? [];

    /// <summary>
    /// LSP CodeLens: computes declaration reference lenses across the compilation for the given file.
    /// </summary>
    /// <param name="filePath">The source file path.</param>
    /// <returns>A list of CodeLens entries ordered by declaration position.</returns>
    public IReadOnlyList<CodeLensInfo> GetCodeLenses(string? filePath) =>
        GetSemanticModel(filePath)?.GetCodeLenses() ?? [];

    /// <summary>
    /// LSP Completions: provides completion items at the given file and position.
    /// </summary>
    /// <param name="filePath">The source file path.</param>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>A list of completion suggestions.</returns>
    public IReadOnlyList<CompletionItemInfo> GetCompletions(string? filePath, int line, int column) =>
        GetSemanticModel(filePath)?.GetCompletions(line, column) ?? [];

    /// <summary>
    /// LSP Signature Help: provides signature help and active parameter info at the given position.
    /// </summary>
    /// <param name="filePath">The source file path.</param>
    /// <param name="line">The 1-based line number.</param>
    /// <param name="column">The 1-based column number.</param>
    /// <returns>Signature help information for the invocation, or <see langword="null"/> if not within a call.</returns>
    public SignatureHelpInfo? GetSignatureHelp(string? filePath, int line, int column) =>
        GetSemanticModel(filePath)?.GetSignatureHelp(line, column);

    /// <summary>
    /// LSP Semantic Tokens: generates semantic classification tokens for the given file.
    /// </summary>
    /// <param name="filePath">The source file path.</param>
    /// <returns>A list of classified semantic tokens for editor syntax highlighting.</returns>
    public IReadOnlyList<SemanticTokenInfo> GetSemanticTokens(string? filePath) =>
        GetSemanticModel(filePath)?.GetSemanticTokens() ?? [];

    /// <summary>
    /// LSP Hover with configurable parameter and return type qualification verbosity.
    /// </summary>
    public HoverInfo? GetHover(
        string? filePath,
        int line,
        int column,
        HoverTypeVerbosity parameterTypeVerbosity,
        HoverTypeVerbosity returnTypeVerbosity) =>
        GetSemanticModel(filePath)?.GetHover(line, column, parameterTypeVerbosity, returnTypeVerbosity);

    /// <summary>
    /// Creates a new compilation snapshot with modified options, preserving existing semantic models.
    /// </summary>
    /// <param name="newOptions">The new compilation options to apply.</param>
    /// <returns>A new <see cref="Compilation"/> snapshot with updated options.</returns>
    public Compilation WithOptions(CompilationOptions newOptions)
    {
        if (Options == newOptions) return this;
        return new Compilation(
            ProjectName,
            SyntaxTrees,
            newOptions,
            ReferencedCompilations,
            Context,
            Diagnostics,
            Artifact,
            CompilationPhaseTimers.Zero,
            FileErrors,
            semanticModels,
            EntryFile);
    }

    /// <summary>
    /// Creates a new compilation snapshot with modified phase timers, preserving all analysis results.
    /// </summary>
    /// <param name="newTimers">The new phase execution timings.</param>
    /// <returns>A new <see cref="Compilation"/> snapshot with updated phase timers.</returns>
    public Compilation WithPhaseTimers(CompilationPhaseTimers newTimers)
    {
        return new Compilation(
            ProjectName,
            SyntaxTrees,
            Options,
            ReferencedCompilations,
            Context,
            Diagnostics,
            Artifact,
            newTimers,
            FileErrors,
            semanticModels,
            EntryFile);
    }

    /// <summary>
    /// Initializes a new immutable <see cref="Compilation"/> snapshot and builds or reuses per-tree semantic models.
    /// </summary>
    internal Compilation(
        string projectName,
        IReadOnlyList<SyntaxTree> syntaxTrees,
        CompilationOptions options,
        IReadOnlyList<Compilation> referencedCompilations,
        ResolutionContext context,
        IReadOnlyList<DiagnosticInfo> diagnostics,
        CompiledArtifact? artifact = null,
        CompilationPhaseTimers? phaseTimers = null,
        IReadOnlyDictionary<string, (string ErrorMessage, bool IsInternal)>? fileErrors = null,
        IReadOnlyDictionary<SyntaxTree, SemanticModel>? models = null,
        string? entryFile = null)
    {
        ProjectName = projectName;
        SyntaxTrees = syntaxTrees;
        Options = options;
        EntryFile = entryFile ?? options.EntryFile;
        ReferencedCompilations = referencedCompilations;
        Context = context;
        Diagnostics = diagnostics;
        Artifact = artifact ?? CompiledArtifact.Empty;
        PhaseTimers = phaseTimers ?? CompilationPhaseTimers.Zero;
        FileErrors = fileErrors ?? new Dictionary<string, (string, bool)>();

        foreach (var tree in syntaxTrees)
        {
            SemanticModel? model = null;
            if (models != null && models.TryGetValue(tree, out var existing))
            {
                model = existing;
            }
            else
            {
                var bindings = context.ExtractTreeBindings(tree);
                model = new SemanticModel(this, tree, bindings.NodeSymbols, bindings.ExpressionTypes, bindings.LiteralInfos, bindings.ControlFlowGraphs, bindings.MacroInvocations);
            }

            semanticModels[tree] = model;
            if (tree.FilePath is { } path)
                semanticModelsByPath[path] = model;
        }
    }

    /// <summary>
    /// Hydrates a read-only <see cref="Compilation"/> from an external or protocol <see cref="Maho.Metadata.ISymbolMetadataProvider"/>.
    /// </summary>
    public static Compilation FromMetadata(
        Maho.Metadata.ISymbolMetadataProvider provider,
        IReadOnlyList<Compilation>? referencedCompilations = null,
        CompilationOptions? options = null) =>
        Maho.Metadata.MetadataContextBuilder.BuildCompilation(provider, referencedCompilations, options);

    /// <summary>
    /// Analyzes <paramref name="filePaths"/> using unified <see cref="MetadataOrProjectReference"/> inputs
    /// (live <see cref="CompilationReference"/> and/or <see cref="SymbolMetadataReference"/>).
    /// </summary>
    public static Compilation FromReferences(
        IEnumerable<string> filePaths,
        IReadOnlyList<MetadataOrProjectReference> references,
        string? projectName = null,
        CompilationOptions? options = null,
        Compilation? cachedCompilation = null,
        IReadOnlyDictionary<string, string>? sourceOverrides = null)
    {
        ArgumentNullException.ThrowIfNull(references);
        options ??= CompilationOptions.Default;

        var resolvedComps = new List<Compilation>(references.Count);
        var aliases = new List<string?>(references.Count);
        var exports = new List<bool>(references.Count);

        foreach (var reference in references)
        {
            Compilation depComp = reference switch
            {
                CompilationReference cr => cr.Compilation,
                SymbolMetadataReference smr => FromMetadata(smr.MetadataProvider, resolvedComps),
                _ => throw new NotSupportedException($"Unsupported reference type: {reference.GetType().Name}")
            };

            resolvedComps.Add(depComp);
            aliases.Add(reference.AliasSpec);
            exports.Add(reference.Export);
        }

        var effectiveOptions = references.Count > 0
            ? options with
            {
                ReferencedAliases = aliases,
                ReferencedExports = exports
            }
            : options;

        return FromFiles(filePaths, projectName, effectiveOptions, resolvedComps, cachedCompilation, sourceOverrides);
    }

    /// <summary>
    /// Creates a compilation from a single in-memory source string, with optional cached compilation reuse.
    /// </summary>
    /// <param name="source">The in-memory source text string.</param>
    /// <param name="filePath">The logical or file path to associate with this source.</param>
    /// <param name="options">Optional compilation configuration options.</param>
    /// <param name="referencedCompilations">Optional external referenced project compilations.</param>
    /// <param name="cachedCompilation">Optional previously resolved compilation to reuse AST and semantics.</param>
    /// <returns>A fully resolved <see cref="Compilation"/> instance.</returns>
    public static Compilation FromSource(
        string source,
        string? filePath = null,
        CompilationOptions? options = null,
        IReadOnlyList<Compilation>? referencedCompilations = null,
        Compilation? cachedCompilation = null)
    {
        options ??= CompilationOptions.Default;

        string rawModuleBase = filePath is not null ? Path.GetFileNameWithoutExtension(filePath) : string.Empty;
        string? resolvedModuleName = !string.IsNullOrWhiteSpace(options.ModuleName)
            ? CompilationOptions.NormalizeModuleIdentifier(options.ModuleName)
            : null;
        options = string.Equals(options.ModuleName, resolvedModuleName, StringComparison.Ordinal)
            ? options
            : options with { ModuleName = resolvedModuleName };

        if (cachedCompilation != null &&
            !cachedCompilation.Options.RequiresReanalysis(options) &&
            cachedCompilation.SyntaxTrees.Count == 1 &&
            string.Equals(cachedCompilation.SyntaxTrees[0].FilePath, filePath, StringComparison.Ordinal) &&
            SourceText.Utf8EqualsUtf16(cachedCompilation.SyntaxTrees[0].SourceText.AsBytes(), source))
        {
            if (cachedCompilation.Options.WarningsAsErrors != options.WarningsAsErrors ||
                cachedCompilation.Options.ColorMode != options.ColorMode ||
                cachedCompilation.Options.PathStyle != options.PathStyle ||
                cachedCompilation.Options.OutputFormat != options.OutputFormat)
            {
                return cachedCompilation.WithOptions(options);
            }
            return cachedCompilation;
        }
        var sourceText = new SourceText(source);
        var diagnosticsManager = new DiagnosticsManager(sourceText);
        CompilationProfiler? profiler = options.Profile ? new CompilationProfiler() : null;

        var syntaxSw = Stopwatch.StartNew();
        long lexStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
        var lexer = new Lexer(sourceText, diagnosticsManager);
        lexer.Lex();
        if (profiler is not null)
            profiler.AddLexTicks(Stopwatch.GetTimestamp() - lexStart);

        long parseStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
        var parser = new Parser(sourceText, diagnosticsManager, options.ImplicitTopLevel);
        var unit = parser.Parse(lexer.Tokens);
        if (profiler is not null)
            profiler.AddParseTicks(Stopwatch.GetTimestamp() - parseStart);
        syntaxSw.Stop();

        bool? managedPragma = PragmaDirective.GetManagedPragmaState(unit.Pragmas, out _);
        if (managedPragma is { } effectiveManaged && options.AllowManaged != effectiveManaged)
            options = options with { AllowManaged = effectiveManaged };

        var semSw = Stopwatch.StartNew();
        var syntaxTree = new SyntaxTree(unit, sourceText, diagnosticsManager, filePath, tokens: lexer.Tokens, allowImplicitTopLevel: options.ImplicitTopLevel);
        var resolver = new Resolver();
        var refContexts = referencedCompilations?.Select(c => c.Context).OfType<ResolutionContext>().ToList();
        var context = resolver.Resolve(syntaxTree, referencedProjects: refContexts, diagnostics: diagnosticsManager, options: options, profiler: profiler);
        semSw.Stop();

        var projectedDiagnostics = ProjectDiagnostics(diagnosticsManager.Diagnostics, sourceText, filePath);
        var phaseTimers = profiler is not null
            ? profiler.BuildTimers(syntaxSw.Elapsed, semSw.Elapsed, TimeSpan.Zero)
            : new CompilationPhaseTimers(syntaxSw.Elapsed, semSw.Elapsed, TimeSpan.Zero);

        return new Compilation(
            rawModuleBase,
            [syntaxTree],
            options,
            referencedCompilations ?? [],
            context,
            projectedDiagnostics,
            artifact: null,
            phaseTimers: phaseTimers);
    }

    /// <summary>
    /// Creates a compilation from a collection of source files, with optional incremental caching.
    /// </summary>
    /// <param name="filePaths">The collection of source file paths on disk.</param>
    /// <param name="projectName">Optional explicit project or assembly name.</param>
    /// <param name="options">Optional compilation configuration options.</param>
    /// <param name="referencedCompilations">Optional external referenced project compilations.</param>
    /// <param name="cachedCompilation">Optional previously resolved compilation to reuse unchanged AST trees and semantics.</param>
    /// <returns>A fully resolved <see cref="Compilation"/> instance.</returns>
    public static Compilation FromFiles(
        IEnumerable<string> filePaths,
        string? projectName = null,
        CompilationOptions? options = null,
        IReadOnlyList<Compilation>? referencedCompilations = null,
        Compilation? cachedCompilation = null,
        IReadOnlyDictionary<string, string>? sourceOverrides = null)
    {
        options ??= CompilationOptions.Default;
        referencedCompilations ??= [];
        var pathsList = filePaths.Select(Path.GetFullPath).ToList();
        Dictionary<string, string>? normalizedOverrides = null;
        if (sourceOverrides is { Count: > 0 })
        {
            normalizedOverrides = new Dictionary<string, string>(sourceOverrides.Count, StringComparer.Ordinal);
            foreach (var (k, v) in sourceOverrides)
                normalizedOverrides[Path.GetFullPath(k)] = v;
        }

        string resolvedProjectName = projectName
            ?? (!string.IsNullOrWhiteSpace(options.RootDirectory) ? Path.GetFileName(options.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : null)
            ?? (pathsList.Count > 0 ? Path.GetFileNameWithoutExtension(pathsList[0]) : null)
            ?? string.Empty;

        string? resolvedFileModuleName = !string.IsNullOrWhiteSpace(options.ModuleName)
            ? CompilationOptions.NormalizeModuleIdentifier(options.ModuleName)
            : null;
        options = string.Equals(options.ModuleName, resolvedFileModuleName, StringComparison.Ordinal)
            ? options
            : options with { ModuleName = resolvedFileModuleName };

        // 1. Full Reuse Short-Circuit:
        if (cachedCompilation != null &&
            !cachedCompilation.Options.RequiresReanalysis(options) &&
            ReferencedCompilationsMatch(cachedCompilation.ReferencedCompilations, referencedCompilations) &&
            pathsList.Count == cachedCompilation.SyntaxTrees.Count &&
            pathsList.All(p =>
            {
                string? overrideText = null;
                normalizedOverrides?.TryGetValue(p, out overrideText);
                return cachedCompilation.GetSyntaxTree(p) is { } tree && tree.IsEquivalent(p, overrideText);
            }))
        {
            if (cachedCompilation.Options.WarningsAsErrors != options.WarningsAsErrors ||
                cachedCompilation.Options.ColorMode != options.ColorMode ||
                cachedCompilation.Options.PathStyle != options.PathStyle ||
                cachedCompilation.Options.OutputFormat != options.OutputFormat)
            {
                return cachedCompilation.WithOptions(options);
            }
            return cachedCompilation;
        }

        if (pathsList.Count == 0)
        {
            var refContexts = referencedCompilations.Where(c => c.Context != null).Select(c => c.Context!).ToList();
            var emptyContext = new Resolver().Resolve([], refContexts, diagnostics: new DiagnosticsManager(), options: options);

            return new Compilation(
                resolvedProjectName,
                [],
                options,
                referencedCompilations,
                emptyContext,
                [],
                artifact: null,
                phaseTimers: CompilationPhaseTimers.Zero);
        }

        var fileReadErrors = new (string Path, string ErrorMessage, bool IsInternal)?[pathsList.Count];
        var sourceTexts = new SourceText?[pathsList.Count];
        var roots = new CompilationUnit?[pathsList.Count];
        var syntaxDms = new DiagnosticsManager?[pathsList.Count];
        var tokenLists = new TokenStream?[pathsList.Count];
        var allowImplicits = new bool[pathsList.Count];
        var isOverrides = new bool[pathsList.Count];
        var cachedTrees = new SyntaxTree?[pathsList.Count];

        var changedPaths = new HashSet<string>(StringComparer.Ordinal);
        var cachedTreeMap = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
        if (cachedCompilation != null && !cachedCompilation.Options.RequiresReanalysis(options))
        {
            foreach (var t in cachedCompilation.SyntaxTrees)
            {
                if (t.FilePath is { } tp)
                    cachedTreeMap[tp] = t;
            }
        }

        CompilationProfiler? profiler = options.Profile ? new CompilationProfiler() : null;
        var syntaxSw = Stopwatch.StartNew();
        Parallel.For(0, pathsList.Count, i =>
        {
            string path = pathsList[i];
            string? overrideText = null;
            normalizedOverrides?.TryGetValue(path, out overrideText);

            if (cachedTreeMap.TryGetValue(path, out var cachedTree) && cachedTree.IsEquivalent(path, overrideText))
            {
                cachedTrees[i] = cachedTree;
                sourceTexts[i] = cachedTree.SourceText;
                syntaxDms[i] = cachedTree.SyntaxDiagnostics;
                allowImplicits[i] = cachedTree.AllowImplicitTopLevel;
                isOverrides[i] = cachedTree.IsInMemoryOverride;

                // Re-parse unchanged files that underwent macro expansion or contain macro syntax so
                // MacroExpansionPass always operates on an unexpanded AST without mutating cachedCompilation.
                if (cachedTree.WasMacroExpanded || cachedTree.ContainsMacroSyntax)
                {
                    long rpAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    long rpStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
                    var tokens = cachedTree.Tokens;
                    roots[i] = ReparseUnexpandedRoot(cachedTree.SourceText, ref tokens, cachedTree.AllowImplicitTopLevel);
                    tokenLists[i] = tokens;
                    if (profiler is not null)
                    {
                        profiler.AddReparseTicks(Stopwatch.GetTimestamp() - rpStart);
                        profiler.AddReparseAlloc(GC.GetAllocatedBytesForCurrentThread() - rpAllocStart);
                    }
                }
                else
                {
                    tokenLists[i] = cachedTree.Tokens;
                    roots[i] = cachedTree.Root;
                }
            }
            else
            {
                lock (changedPaths) { changedPaths.Add(path); }
                try
                {
                    long ioAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    long ioStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
                    var text = overrideText is not null
                        ? new SourceText(overrideText, path)
                        : new SourceText(new SourceFile(path));
                    if (profiler is not null)
                    {
                        profiler.AddFileIOTicks(Stopwatch.GetTimestamp() - ioStart);
                        profiler.AddFileIOAlloc(GC.GetAllocatedBytesForCurrentThread() - ioAllocStart);
                    }
                    sourceTexts[i] = text;
                    isOverrides[i] = overrideText is not null;

                    bool allowImplicit = ComputeAllowImplicitParse(path, pathsList.Count, options);
                    allowImplicits[i] = allowImplicit;

                    var dm = new DiagnosticsManager(text);
                    syntaxDms[i] = dm;

                    long lexAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    long lexStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
                    var lexer = new Lexer(text, dm);
                    lexer.Lex();
                    tokenLists[i] = lexer.Tokens;
                    if (profiler is not null)
                    {
                        profiler.AddLexTicks(Stopwatch.GetTimestamp() - lexStart);
                        profiler.AddLexAlloc(GC.GetAllocatedBytesForCurrentThread() - lexAllocStart);
                    }

                    long parseAllocStart = profiler is not null ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    long parseStart = profiler is not null ? Stopwatch.GetTimestamp() : 0;
                    var parser = new Parser(text, dm, allowImplicit);
                    roots[i] = parser.Parse(lexer.Tokens);
                    if (profiler is not null)
                    {
                        profiler.AddParseTicks(Stopwatch.GetTimestamp() - parseStart);
                        profiler.AddParseAlloc(GC.GetAllocatedBytesForCurrentThread() - parseAllocStart);
                    }
                }
                catch (Exception ex)
                {
                    fileReadErrors[i] = (path, FormatFileError(path, ex), !IsUserFacingError(ex));
                }
            }
        });
        syntaxSw.Stop();

        var semSw = Stopwatch.StartNew();
        var validPaths = new List<string>(pathsList.Count);
        var validSourceTexts = new List<SourceText>(pathsList.Count);
        var validRoots = new List<CompilationUnit>(pathsList.Count);
        var validSyntaxDms = new List<DiagnosticsManager>(pathsList.Count);
        var validTokenLists = new List<TokenStream?>(pathsList.Count);
        var validAllowImplicits = new List<bool>(pathsList.Count);
        var validIsOverrides = new List<bool>(pathsList.Count);
        var validCachedTrees = new List<SyntaxTree?>(pathsList.Count);

        for (int i = 0; i < pathsList.Count; i++)
        {
            if (fileReadErrors[i] is null)
            {
                validPaths.Add(pathsList[i]);
                validSourceTexts.Add(sourceTexts[i]!);
                validRoots.Add(roots[i]!);
                validSyntaxDms.Add(syntaxDms[i]!);
                validTokenLists.Add(tokenLists[i]);
                validAllowImplicits.Add(allowImplicits[i]);
                validIsOverrides.Add(isOverrides[i]);
                validCachedTrees.Add(cachedTrees[i]);
            }
        }

        // Determine which files have top-level statements enabled.
        // Top-level status is determined strictly by explicit configuration (options.EntryFile matching
        // this file AND options.ImplicitTopLevel is true, or single-file script) or explicit directive (#pragma toplevel enable).
        string? effectiveEntryFile = options.EntryFile;
        List<int> explicitTopLevelIndices = [];

        for (int i = 0; i < validRoots.Count; i++)
        {
            var unit = validRoots[i];
            bool? pragmaState = PragmaDirective.GetTopLevelPragmaState(unit.Pragmas);
            bool isExplicitEntry = IsMatchingEntryFile(validPaths[i], options.EntryFile);
            bool isSingleFileScript = pathsList.Count == 1 && options.RootDirectory == null;

            bool enablesTopLevel = pragmaState switch
            {
                false => false,
                true => true,
                null => (options.ImplicitTopLevel && isExplicitEntry) ||
                        (isSingleFileScript && (options.EntryFile == null || isExplicitEntry))
            };

            if (pragmaState == true || (pragmaState is null && enablesTopLevel))
                explicitTopLevelIndices.Add(i);

            if (validCachedTrees[i] is { } ct &&
                ReferenceEquals(unit, ct.Root) &&
                unit.EnablesTopLevelStatements != enablesTopLevel)
            {
                var tokens = validTokenLists[i];
                unit = ReparseUnexpandedRoot(validSourceTexts[i], ref tokens, validAllowImplicits[i]);
                validTokenLists[i] = tokens;
                validRoots[i] = unit;
            }

            unit.EnablesTopLevelStatements = enablesTopLevel;
        }

        // Resolve compilation-wide '#pragma managed enable|disable' override (source takes precedence over config; conflicting files fail).
        bool? effectiveManagedPragma = null;
        TextSpan firstManagedPragmaSpan = default;
        SourceText? firstManagedPragmaSource = null;

        for (int i = 0; i < validRoots.Count; i++)
        {
            var pragmaState = PragmaDirective.GetManagedPragmaState(validRoots[i].Pragmas, out var directive);
            if (pragmaState is null || directive is null)
                continue;

            var directiveSpan = new TextSpan(directive.HashToken.Span.Start, directive.Value.Span.End - directive.HashToken.Span.Start);
            if (effectiveManagedPragma is null)
            {
                effectiveManagedPragma = pragmaState;
                firstManagedPragmaSpan = directiveSpan;
                firstManagedPragmaSource = validSourceTexts[i];
            }
            else if (effectiveManagedPragma != pragmaState)
            {
                validSyntaxDms[i].ReportConflictingManagedPragmas(
                    directiveSpan,
                    validSourceTexts[i],
                    firstManagedPragmaSpan,
                    firstManagedPragmaSource);
            }
        }

        if (effectiveEntryFile == null)
        {
            if (pathsList.Count == 1 && options.RootDirectory == null)
                effectiveEntryFile = pathsList[0];
            else if (explicitTopLevelIndices.Count == 1)
                effectiveEntryFile = validPaths[explicitTopLevelIndices[0]];
        }

        var effectiveOptions = options with
        {
            EntryFile = effectiveEntryFile,
            ImplicitTopLevel = options.ImplicitTopLevel || (pathsList.Count == 1 && options.RootDirectory == null),
            AllowManaged = effectiveManagedPragma ?? options.AllowManaged
        };

        var workingTrees = new SyntaxTree[validRoots.Count];
        for (int i = 0; i < validRoots.Count; i++)
        {
            if (validCachedTrees[i] is { } cachedTree &&
                ReferenceEquals(cachedTree.Root, validRoots[i]) &&
                !cachedTree.WasMacroExpanded &&
                !cachedTree.ContainsMacroSyntax)
            {
                workingTrees[i] = cachedTree;
            }
            else
            {
                workingTrees[i] = new SyntaxTree(
                    validRoots[i],
                    validSourceTexts[i],
                    validSyntaxDms[i],
                    validPaths[i],
                    tokens: validTokenLists[i],
                    allowImplicitTopLevel: validAllowImplicits[i],
                    isInMemoryOverride: validIsOverrides[i]);
            }
        }

        var resolver = new Resolver();
        var referencedContexts = referencedCompilations
            .Where(c => c.Context != null)
            .Select(c => c.Context!)
            .ToList();

        var resolutionDm = new DiagnosticsManager();
        var context = resolver.ResolveIncremental(workingTrees, changedPaths, referencedContexts, cachedCompilation, diagnostics: resolutionDm, options: effectiveOptions, profiler: profiler);

        var perFileResDiags = new List<Diagnostic>[validPaths.Count];
        for (int i = 0; i < validPaths.Count; i++)
            perFileResDiags[i] = [];

        foreach (var diag in context.Diagnostics.Diagnostics)
        {
            int targetIdx = -1;
            for (int k = 0; k < validSourceTexts.Count; k++)
            {
                if (ReferenceEquals(diag.Source, validSourceTexts[k]))
                {
                    targetIdx = k;
                    break;
                }
            }
            if (targetIdx < 0 && diag.Source?.FilePath is { } diagPath)
            {
                for (int k = 0; k < validPaths.Count; k++)
                {
                    if (string.Equals(diagPath, validPaths[k], StringComparison.Ordinal))
                    {
                        targetIdx = k;
                        break;
                    }
                }
            }

            if (targetIdx >= 0)
                perFileResDiags[targetIdx].Add(diag);
            else if (perFileResDiags.Length > 0)
                perFileResDiags[0].Add(diag);
        }

        var syntaxTrees = new SyntaxTree[validRoots.Count];
        for (int i = 0; i < validRoots.Count; i++)
        {
            if (validCachedTrees[i] is { } cachedTree &&
                ReferenceEquals(cachedTree.Root, validRoots[i]) &&
                !workingTrees[i].WasMacroExpanded &&
                cachedTree.ResolutionDiagnostics.Count == 0 &&
                perFileResDiags[i].Count == 0)
            {
                syntaxTrees[i] = cachedTree;
            }
            else
            {
                syntaxTrees[i] = new SyntaxTree(
                    validRoots[i],
                    validSourceTexts[i],
                    validSyntaxDms[i],
                    validPaths[i],
                    perFileResDiags[i],
                    validTokenLists[i],
                    validAllowImplicits[i],
                    workingTrees[i].WasMacroExpanded,
                    validIsOverrides[i]);
            }
        }
        semSw.Stop();

        // Check if any changed file changed public signatures or macro definitions
        bool signaturesChanged = HasPublicSignatureChanges(cachedCompilation, context, changedPaths, pathsList.Count);

        var reusableModels = new Dictionary<SyntaxTree, SemanticModel>();
        if (!signaturesChanged && cachedCompilation != null)
        {
            foreach (var tree in syntaxTrees)
            {
                if (tree.FilePath is { } tp &&
                    !changedPaths.Contains(tp) &&
                    !tree.WasMacroExpanded &&
                    cachedCompilation.GetSemanticModel(tp) is { } cachedModel &&
                    ReferenceEquals(tree, cachedModel.SyntaxTree))
                {
                    reusableModels[tree] = cachedModel;
                }
            }
        }

        var allProjectedDiagnostics = new List<DiagnosticInfo>();
        for (int i = 0; i < validPaths.Count; i++)
        {
            var text = validSourceTexts[i];
            var path = validPaths[i];
            allProjectedDiagnostics.AddRange(ProjectDiagnostics(validSyntaxDms[i].Diagnostics, text, path));
            allProjectedDiagnostics.AddRange(ProjectDiagnostics(perFileResDiags[i], text, path));
        }

        var fileErrorsMap = new Dictionary<string, (string ErrorMessage, bool IsInternal)>(StringComparer.Ordinal);

        for (int i = 0; i < pathsList.Count; i++)
        {
            if (fileReadErrors[i] is { } err)
            {
                fileErrorsMap[err.Path] = (err.ErrorMessage, err.IsInternal);
                allProjectedDiagnostics.Add(new DiagnosticInfo(
                    "MH0000",
                    err.ErrorMessage,
                    DiagnosticSeverity.Error,
                    new TextSpanInfo(0, 0, 0, new TextLocation(1, 1), new TextLocation(1, 1)),
                    SourcePath: err.Path));
            }
        }

        var orderedProjected = DiagnosticInfo.OrderDiagnostics(allProjectedDiagnostics);
        var phaseTimers = profiler is not null
            ? profiler.BuildTimers(syntaxSw.Elapsed, semSw.Elapsed, TimeSpan.Zero)
            : new CompilationPhaseTimers(syntaxSw.Elapsed, semSw.Elapsed, TimeSpan.Zero);

        return new Compilation(
            resolvedProjectName,
            syntaxTrees,
            options,
            referencedCompilations,
            context,
            orderedProjected,
            artifact: null,
            phaseTimers: phaseTimers,
            fileErrors: fileErrorsMap,
            models: reusableModels,
            entryFile: effectiveEntryFile);
    }

    /// <summary> Checks whether two lists of referenced compilations contain identical instances in the same order. </summary>
    private static bool ReferencedCompilationsMatch(IReadOnlyList<Compilation> previous, IReadOnlyList<Compilation> current)
    {
        if (previous.Count != current.Count)
            return false;

        for (int i = 0; i < previous.Count; i++)
        {
            if (!ReferenceEquals(previous[i], current[i]))
                return false;
        }

        return true;
    }

    /// <summary> Returns whether <paramref name="path"/> matches <paramref name="entryFile"/> by full path or filename. </summary>
    private static bool IsMatchingEntryFile(string path, string? entryFile) =>
        entryFile != null &&
        (string.Equals(path, entryFile, StringComparison.Ordinal) ||
         string.Equals(Path.GetFileName(path), entryFile, StringComparison.Ordinal));

    /// <summary> Determines whether implicit top-level statements should be permitted while parsing <paramref name="path"/>. </summary>
    private static bool ComputeAllowImplicitParse(string path, int fileCount, CompilationOptions options)
    {
        bool isEntryFile = IsMatchingEntryFile(path, options.EntryFile);
        bool isSingleFileScript = fileCount == 1 && options.RootDirectory == null;
        return (isSingleFileScript && (options.EntryFile == null || isEntryFile)) ||
               (options.ImplicitTopLevel && isEntryFile);
    }

    /// <summary> Re-parses an unexpanded <see cref="CompilationUnit"/> from source text, lexing first if <paramref name="tokens"/> is null. </summary>
    private static CompilationUnit ReparseUnexpandedRoot(SourceText sourceText, ref TokenStream? tokens, bool allowImplicit)
    {
        var dm = new DiagnosticsManager(sourceText);
        if (tokens is not { } tokenStream)
        {
            var lexer = new Lexer(sourceText, dm);
            lexer.Lex();
            tokenStream = lexer.Tokens;
            tokens = tokenStream;
        }

        var parser = new Parser(sourceText, dm, allowImplicit);
        return parser.Parse(tokenStream);
    }

    /// <summary>
    /// Checks whether any changed file altered public symbol signatures or macro definitions relative to <paramref name="cachedCompilation"/>.
    /// </summary>
    private static bool HasPublicSignatureChanges(
        Compilation? cachedCompilation,
        ResolutionContext newContext,
        HashSet<string> changedPaths,
        int totalFiles)
    {
        if (cachedCompilation == null || changedPaths.Count == totalFiles)
            return true;

        var oldContext = cachedCompilation.Context;
        foreach (var changedPath in changedPaths)
        {
            var oldSymbols = oldContext.GetTreeSymbols(changedPath);
            var newSymbols = newContext.GetTreeSymbols(changedPath);
            if (oldSymbols.Count != newSymbols.Count)
                return true;

            for (int s = 0; s < oldSymbols.Count; s++)
            {
                var oldSym = oldContext.GetSymbol(oldSymbols[s]);
                var newSym = newContext.GetSymbol(newSymbols[s]);
                if (oldSym is null || newSym is null ||
                    oldSym.Kind != newSym.Kind ||
                    oldSym.Name.Text != newSym.Name.Text)
                {
                    return true;
                }

                if (!SymbolSignatureMatches(oldSym, oldContext, newSym, newContext))
                    return true;
            }
        }

        return false;
    }

    /// <summary> Compares two symbols from successive compilations to determine whether their public signature matches. </summary>
    private static bool SymbolSignatureMatches(Symbol oldSym, ResolutionContext oldCtx, Symbol newSym, ResolutionContext newCtx)
    {
        switch (oldSym)
        {
            case MacroSymbol:
                return false;
            case FunctionSymbol of when newSym is FunctionSymbol nf:
                return ParametersAndReturnMatch(of.Parameters, of.ReturnType, oldCtx, nf.Parameters, nf.ReturnType, newCtx);
            case FunctionSymbol om when newSym is FunctionSymbol nm:
                return ParametersAndReturnMatch(om.Parameters, om.ReturnType, oldCtx, nm.Parameters, nm.ReturnType, newCtx);
            case FieldSymbol ofld when newSym is FieldSymbol nfld:
                return ofld.Type.ToDisplayString(oldCtx) == nfld.Type.ToDisplayString(newCtx);
            case GlobalVariableSymbol og when newSym is GlobalVariableSymbol ng:
                return og.Type.ToDisplayString(oldCtx) == ng.Type.ToDisplayString(newCtx);
            case PropertySymbol op when newSym is PropertySymbol np:
                return op.Type.ToDisplayString(oldCtx) == np.Type.ToDisplayString(newCtx);
            case ConstantSymbol oc when newSym is ConstantSymbol nc:
                return oc.Type.ToDisplayString(oldCtx) == nc.Type.ToDisplayString(newCtx);
            case AliasSymbol oa when newSym is AliasSymbol na:
                return oa.Target.ToDisplayString(oldCtx) == na.Target.ToDisplayString(newCtx);
            default:
                return true;
        }
    }

    /// <summary> Checks whether parameter names/types and return type match between an old and new callable signature. </summary>
    private static bool ParametersAndReturnMatch(
        IReadOnlyList<SymbolHandle> oldParams,
        TypeRef oldRet,
        ResolutionContext oldCtx,
        IReadOnlyList<SymbolHandle> newParams,
        TypeRef newRet,
        ResolutionContext newCtx)
    {
        if (oldParams.Count != newParams.Count ||
            oldRet.ToDisplayString(oldCtx) != newRet.ToDisplayString(newCtx))
        {
            return false;
        }

        for (int i = 0; i < oldParams.Count; i++)
        {
            var op = oldCtx.GetParameterSymbol(oldParams[i]);
            var np = newCtx.GetParameterSymbol(newParams[i]);
            if (op is null || np is null ||
                op.Name.Text != np.Name.Text ||
                op.Type.ToDisplayString(oldCtx) != np.Type.ToDisplayString(newCtx))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary> Returns whether <paramref name="ex"/> represents an expected file-access or path error rather than an internal failure. </summary>
    private static bool IsUserFacingError(Exception ex) => ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or
        PathTooLongException or NotSupportedException or ArgumentException;

    /// <summary> Formats a file read or path exception into a concise user-facing diagnostic message. </summary>
    private static string FormatFileError(string filePath, Exception ex) => ex switch
    {
        FileNotFoundException => $"source file not found: {filePath}.",
        DirectoryNotFoundException => $"directory not found: {filePath}.",
        UnauthorizedAccessException => $"access denied while trying to analyze the file: {filePath}.",
        PathTooLongException => $"path is too long: {filePath}.",
        NotSupportedException => $"path format is not supported: {filePath}.",
        ArgumentException => string.IsNullOrWhiteSpace(ex.Message) ? $"invalid path: {filePath}." : ex.Message,
        IOException => $"I/O error while trying to analyze the file: {ex.Message}",
        _ => ex.Message
    };

    /// <summary>
    /// Spawns an interactive <see cref="AnalysisSession"/> rooted in this compilation.
    /// </summary>
    public AnalysisSession CreateSession() => new(this);

    /// <summary> Projects internal diagnostics into ordered public <see cref="DiagnosticInfo"/> records for a file. </summary>
    private static List<DiagnosticInfo> ProjectDiagnostics(
        IReadOnlyList<Diagnostic> diagnostics,
        SourceText sourceText,
        string? filePath)
    {
        var result = new List<DiagnosticInfo>(diagnostics.Count);

        foreach (var diag in diagnostics)
            result.Add(DiagnosticInfo.FromDiagnostic(diag, sourceText, filePath));

        return DiagnosticInfo.OrderDiagnostics(result);
    }
}
