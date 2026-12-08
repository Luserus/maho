using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Maho.Diagnostics;
using Maho.Resolution.Ownership;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ResolutionContext
{
    public IReadOnlyList<SyntaxTree> SyntaxTrees { get; }
    public ResolvedTree ResolvedTree { get; }
    public DiagnosticsManager Diagnostics { get; }

    public NamespaceTrieNode GlobalNamespace { get; }

    public DiscoveredIntrinsics DiscoveredIntrinsics { get; }
    public DiscoveredOperators DiscoveredOperators { get; }

    public List<AttributeSymbol> AttributeSymbols { get; } = [];
    public List<NestedAttributeSymbol> NestedAttributeSymbols { get; } = [];
    public List<TypeSymbol> TypeSymbols { get; } = [];
    public List<NestedTypeSymbol> NestedTypeSymbols { get; } = [];
    public List<FunctionSymbol> FunctionSymbols { get; } = [];
    public List<MethodSymbol> MethodSymbols { get; } = [];
    public List<GlobalVariableSymbol> GlobalVariableSymbols { get; } = [];
    public List<ConstantSymbol> ConstantSymbols { get; } = [];
    public List<FieldSymbol> FieldSymbols { get; } = [];
    public List<ExtensionSymbol> ExtensionSymbols { get; } = [];
    public List<SymbolHandle> StaticConstructors { get; } = [];
    public SymbolHandle? EntryPoint { get; internal set; }
    public List<ParameterSymbol> ParameterSymbols { get; } = [];
    public IEnumerable<LocalVariableSymbol> LocalVariableSymbols =>
        FunctionSymbols.SelectMany(f => f.LocalVariables)
            .Concat(MethodSymbols.SelectMany(m => m.LocalVariables))
            .Concat(ProcMacroSymbols.SelectMany(p => p.LocalVariables));
    public List<PropertySymbol> PropertySymbols { get; } = [];
    public List<GenericParameterSymbol> GenericParameterSymbols { get; } = [];
    public List<LabelSymbol> LabelSymbols { get; } = [];
    public List<AliasSymbol> AliasSymbols { get; } = [];
    public List<MacroSymbol> MacroSymbols { get; } = [];
    public List<ProcMacroSymbol> ProcMacroSymbols { get; } = [];
    internal Macros.IProcMacroEvaluator? ProcMacroEvaluator { get; set; }
    public HashSet<string> DeriveHelperAttributes { get; } = new(StringComparer.Ordinal);
    public List<EnumVariantSymbol> EnumVariantSymbols { get; } = [];

    public SymbolSink SinkSymbols { get; } = new();
    private readonly List<LocalVariableSymbol> sinkLocalVariables = [];
    public IReadOnlyList<LocalVariableSymbol> SinkLocalVariables => sinkLocalVariables;
    public IEnumerable<LocalVariableSymbol> SinkLocalVariableSymbols =>
        SinkSymbols.FunctionSymbols.SelectMany(f => f.LocalVariables)
            .Concat(SinkSymbols.MethodSymbols.SelectMany(m => m.LocalVariables))
            .Concat(sinkLocalVariables);
    private readonly Dictionary<SymbolHandle, Symbol> sinkSymbolsByHandle = [];
    private int sinkID = -1;
    private int enumVariantID;

    /// <summary>
    /// Gets or sets the file path of the syntax tree currently being processed by the resolver.
    /// </summary>
    public string? CurrentTreeFilePath { get; set; }
    private readonly Dictionary<string, List<SymbolHandle>> treeSymbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<SymbolHandle, string> symbolTree = [];

    /// <summary>
    /// Records a declared symbol handle against its declaring source file path for incremental invalidation.
    /// </summary>
    /// <param name="filePath">The declaring source file path.</param>
    /// <param name="handle">The resolved symbol handle.</param>
    public void TrackTreeSymbol(string filePath, SymbolHandle handle)
    {
        if (!treeSymbols.TryGetValue(filePath, out var list))
        {
            list = [];
            treeSymbols[filePath] = list;
        }
        list.Add(handle);
        symbolTree[handle] = filePath;
    }

    /// <summary>
    /// Retrieves the source file path where a symbol handle was declared.
    /// </summary>
    /// <param name="handle">The symbol handle.</param>
    /// <returns>The declaring file path, or <see langword="null"/> if not tracked.</returns>
    public string? GetSymbolTreeFilePath(SymbolHandle handle) =>
        symbolTree.TryGetValue(handle, out var path) ? path : (GetSymbol(handle) is { } s ? GetSymbolSourceFilePath(s) : null);

    /// <summary>
    /// Retrieves all symbol handles declared within a specific source file path.
    /// </summary>
    /// <param name="filePath">The source file path.</param>
    /// <returns>A read-only list of declared symbol handles.</returns>
    public IReadOnlyList<SymbolHandle> GetTreeSymbols(string filePath) =>
        treeSymbols.TryGetValue(filePath, out var list) ? list : Array.Empty<SymbolHandle>();

    /// <summary>
    /// Clears and unregisters all symbols declared within the specified source file from their containing namespaces and symbol tables.
    /// </summary>
    /// <param name="filePath">The source file path whose symbols should be cleared.</param>
    public void ClearTreeSymbols(string filePath)
    {
        if (treeSymbols.TryGetValue(filePath, out var handles))
        {
            foreach (var h in handles)
            {
                symbolTree.Remove(h);
                var sym = GetSymbol(h);
                var ns = sym switch
                {
                    TypeSymbol t => t.ContainingNamespace,
                    FunctionSymbol f => f.ContainingNamespace,
                    GlobalVariableSymbol g => g.ContainingNamespace,
                    AttributeSymbol a => a.ContainingNamespace,
                    AliasSymbol al => al.ContainingNamespace,
                    _ => null
                };
                if (ns != null && sym != null)
                {
                    ns.Symbols.Remove(sym);
                }
            }
            treeSymbols.Remove(filePath);
        }
    }

    public List<Scope> Scopes { get; }
    public Scope GlobalScope => Scopes[0];
    private Dictionary<SyntaxNode, Scope> SyntaxScopes { get; } = [];
    public SyntaxContextTable SyntaxContexts { get; } = new();
    private readonly Dictionary<SyntaxNode, SyntaxContextId> nodeSyntaxContexts = [];
    private readonly Dictionary<Expression, TypeRef> expressionTypes = [];
    private readonly Dictionary<SymbolHandle, ControlFlow.ControlFlowGraph> controlFlowGraphs = [];
    private readonly Dictionary<SymbolHandle, OwnershipFacts> ownershipFacts = [];
    private readonly Dictionary<string, Dictionary<SyntaxNode, SymbolHandle>> treeNodeSymbols = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<Expression, TypeRef>> treeExpressionTypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<LiteralExpression, ResolvedLiteralInfo>> treeLiteralInfos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ResolvedTree.MacroInvocationSite>> treeMacroInvocations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<LiteralExpression, ResolvedLiteralInfo> literalInfos = [];
    private readonly Dictionary<Expression, ConstantValue> constantValues = [];

    /// <summary> Records an expanded macro or literal-macro invocation span against its originating syntax tree. </summary>
    public void RecordMacroInvocationSite(SourceText sourceText, ResolvedTree.MacroInvocationSite site)
    {
        if (site.Span.Length <= 0)
            return;

        string? targetPath = null;
        for (int i = 0; i < SyntaxTrees.Count; i++)
        {
            if (ReferenceEquals(SyntaxTrees[i].SourceText, sourceText))
            {
                targetPath = SyntaxTrees[i].FilePath;
                break;
            }
        }

        targetPath ??= CurrentTreeFilePath;
        if (targetPath is null)
            return;

        if (!treeMacroInvocations.TryGetValue(targetPath, out var list))
        {
            list = [];
            treeMacroInvocations[targetPath] = list;
        }
        list.Add(site);
    }

    public void SetLiteralInfo(LiteralExpression literal, ResolvedLiteralInfo info)
    {
        literalInfos[literal] = info;
        if (CurrentTreeFilePath != null)
        {
            if (!treeLiteralInfos.TryGetValue(CurrentTreeFilePath, out var dict))
            {
                dict = [];
                treeLiteralInfos[CurrentTreeFilePath] = dict;
            }
            dict[literal] = info;
        }
    }

    public bool TryGetLiteralInfo(LiteralExpression literal, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ResolvedLiteralInfo? info) =>
        literalInfos.TryGetValue(literal, out info);

    public void SetConstantValue(Expression expr, ConstantValue value) => constantValues[expr] = value;
    public bool TryGetConstantValue(Expression expr, out ConstantValue value) => constantValues.TryGetValue(expr, out value);
    public IReadOnlyDictionary<Expression, ConstantValue> ConstantValues => constantValues;

    public void SetExpressionType(Expression expr, TypeRef type)
    {
        expressionTypes[expr] = type;
        if (CurrentTreeFilePath != null)
        {
            if (!treeExpressionTypes.TryGetValue(CurrentTreeFilePath, out var dict))
            {
                dict = [];
                treeExpressionTypes[CurrentTreeFilePath] = dict;
            }
            dict[expr] = type;
        }
    }

    public TypeRef? GetExpressionType(Expression expr) =>
        expressionTypes.TryGetValue(expr, out var type) ? type : null;

    public TypeRef GetRequiredExpressionType(Expression expr) =>
        expressionTypes.TryGetValue(expr, out var type) ? type : TypeRef.Error;

    public void SetControlFlowGraph(SymbolHandle handle, ControlFlow.ControlFlowGraph cfg) =>
        controlFlowGraphs[handle] = cfg;

    public bool TryGetControlFlowGraph(SymbolHandle handle, out ControlFlow.ControlFlowGraph? cfg) =>
        controlFlowGraphs.TryGetValue(handle, out cfg);

    public IReadOnlyDictionary<SymbolHandle, ControlFlow.ControlFlowGraph> ControlFlowGraphs => controlFlowGraphs;

    /// <summary> Gets lowered ownership bodies and their fixed-point initialization facts. </summary>
    public IReadOnlyDictionary<SymbolHandle, OwnershipFacts> OwnershipFacts => ownershipFacts;

    public void SetOwnershipFacts(SymbolHandle handle, OwnershipFacts facts) => ownershipFacts[handle] = facts;

    public bool TryGetOwnershipFacts(SymbolHandle handle, out OwnershipFacts? facts) =>
        ownershipFacts.TryGetValue(handle, out facts);

    public void RegisterSyntaxContext(SyntaxNode node, SyntaxContextId syntaxContext) => nodeSyntaxContexts[node] = syntaxContext;

    public SyntaxContextId GetSyntaxContext(SyntaxNode? node)
    {
        if (node is null)
            return SyntaxContextId.Root;

        if (nodeSyntaxContexts.TryGetValue(node, out var syntaxContext))
            return syntaxContext;

        if (node is NamedExpression named && nodeSyntaxContexts.TryGetValue(named.Identifier, out var idContext))
            return idContext;

        if (node is SimpleName simple && nodeSyntaxContexts.TryGetValue(simple.Name, out var nameContext))
            return nameContext;

        if (node is GenericName generic && nodeSyntaxContexts.TryGetValue(generic.Name, out var genContext))
            return genContext;

        if (node is SimpleType simpleType && nodeSyntaxContexts.TryGetValue(simpleType.Name, out var simpleTypeCtx))
            return simpleTypeCtx;

        if (node is GenericType genericType && nodeSyntaxContexts.TryGetValue(genericType.Name, out var genTypeCtx))
            return genTypeCtx;

        return SyntaxContextId.Root;
    }

    public SymbolPart GetScopedSymbolPart(Token token, int arity = 0) =>
        new(token, arity, GetSyntaxContext(token));

    /// <summary> Other projects or modules referenced by this compilation unit. </summary>
    public IReadOnlyList<ResolutionContext> ReferencedProjects { get; }

    /// <summary> Compilation options governing recursion limits and diagnostics. </summary>
    public CompilationOptions Options { get; }

    /// <summary> Canonical PascalCase module symbol identity for this compilation. </summary>
    public string ModuleName { get; }

    /// <summary> Imported modules grouped by canonical module name (non-clashing with lexical/namespace tables). </summary>
    public Dictionary<string, List<ModuleSymbol>> ModulesByName { get; } = new(StringComparer.Ordinal);

    /// <summary> Imported modules keyed by explicit compiler reference alias for <c>extern using</c>. </summary>
    public Dictionary<string, ModuleSymbol> ExternAliasesByName { get; } = new(StringComparer.Ordinal);

    /// <summary> Scoped interface conformances declared within this compilation module. </summary>
    public List<InterfaceConformance> Conformances { get; } = [];
    private readonly Dictionary<SymbolHandle, List<InterfaceConformance>> conformancesByTarget = [];
    private int nextConformanceSerial;

    private static int nextProjectId = 1;
    public int ProjectId { get; }

    private readonly Dictionary<int, ResolutionContext> referencedContextsByProjectId = [];

    public bool TryGetReferencedContext(int projectId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ResolutionContext? context)
    {
        if (referencedContextsByProjectId.TryGetValue(projectId, out context))
            return true;

        foreach (var refProj in ReferencedProjects)
        {
            if (refProj.ProjectId == projectId)
            {
                context = refProj;
                referencedContextsByProjectId[projectId] = refProj;
                return true;
            }

            if (refProj.TryGetReferencedContext(projectId, out context))
            {
                referencedContextsByProjectId[projectId] = context;
                return true;
            }
        }

        context = null;
        return false;
    }

    private T TrackSymbol<T>(T symbol) where T : Symbol
    {
        symbol.ProjectId = ProjectId;
        return symbol;
    }

    private int attributeID;
    private int nestedAttributeID;
    private int typeID;
    private int nestedTypeID;
    private int functionID;
    private int methodID;
    private int globalVariableID;
    private int constantID;
    private int fieldID;
    private int parameterID;
    private int propertyID;
    private int genericParameterID;
    private int labelID;
    private int aliasID;
    private int macroID;
    private int procMacroID;

    public ResolutionContext(
        IReadOnlyList<SyntaxTree> syntaxTrees,
        ResolvedTree? resolvedTree = null,
        NamespaceTrieNode? globalNamespace = null,
        List<Scope>? scopes = null,
        IReadOnlyList<ResolutionContext>? referencedProjects = null,
        DiagnosticsManager? diagnostics = null,
        CompilationOptions? options = null,
        DiscoveredIntrinsics? discoveredIntrinsics = null,
        DiscoveredOperators? discoveredOperators = null,
        ResolutionContext? baseContext = null)
    {
        SyntaxTrees = syntaxTrees;
        ResolvedTree = resolvedTree ?? baseContext?.ResolvedTree ?? new ResolvedTree();
        Diagnostics = diagnostics ?? baseContext?.Diagnostics ?? new DiagnosticsManager();
        Options = options ?? baseContext?.Options ?? new CompilationOptions();
        DiscoveredIntrinsics = discoveredIntrinsics ?? baseContext?.DiscoveredIntrinsics.Clone() ?? new DiscoveredIntrinsics();
        DiscoveredOperators = discoveredOperators ?? baseContext?.DiscoveredOperators.Clone() ?? new DiscoveredOperators();

        GlobalNamespace = globalNamespace ?? baseContext?.GlobalNamespace ?? new NamespaceTrieNode();
        Scopes = scopes ?? baseContext?.Scopes ?? [new Scope(null)];
        GlobalScope.GlobalNamespace = GlobalNamespace;
        GlobalScope.OwnerContext = this;
        if (baseContext is not null)
            SyntaxContexts = baseContext.SyntaxContexts;

        if (baseContext is not null)
        {
            AttributeSymbols.AddRange(baseContext.AttributeSymbols);
            NestedAttributeSymbols.AddRange(baseContext.NestedAttributeSymbols);
            TypeSymbols.AddRange(baseContext.TypeSymbols);
            NestedTypeSymbols.AddRange(baseContext.NestedTypeSymbols);
            FunctionSymbols.AddRange(baseContext.FunctionSymbols);
            MethodSymbols.AddRange(baseContext.MethodSymbols);
            GlobalVariableSymbols.AddRange(baseContext.GlobalVariableSymbols);
            ConstantSymbols.AddRange(baseContext.ConstantSymbols);
            FieldSymbols.AddRange(baseContext.FieldSymbols);
            ParameterSymbols.AddRange(baseContext.ParameterSymbols);
            PropertySymbols.AddRange(baseContext.PropertySymbols);
            GenericParameterSymbols.AddRange(baseContext.GenericParameterSymbols);
            LabelSymbols.AddRange(baseContext.LabelSymbols);
            AliasSymbols.AddRange(baseContext.AliasSymbols);
            MacroSymbols.AddRange(baseContext.MacroSymbols);
            ProcMacroSymbols.AddRange(baseContext.ProcMacroSymbols);
            EnumVariantSymbols.AddRange(baseContext.EnumVariantSymbols);
            ExtensionSymbols.AddRange(baseContext.ExtensionSymbols);
        }

        ReferencedProjects = referencedProjects ?? baseContext?.ReferencedProjects ?? [];
        ProjectId = baseContext?.ProjectId ?? System.Threading.Interlocked.Increment(ref nextProjectId);
        ModuleName = !string.IsNullOrWhiteSpace(Options.ModuleName)
            ? CompilationOptions.NormalizeModuleIdentifier(Options.ModuleName)
            : baseContext?.ModuleName ?? CompilationOptions.NormalizeModuleIdentifier(
                SyntaxTrees.Count > 0 ? System.IO.Path.GetFileNameWithoutExtension(SyntaxTrees[0].FilePath) : null);

        if (baseContext is not null)
        {
            foreach (var (k, v) in baseContext.ModulesByName)
                ModulesByName[k] = [.. v];
            foreach (var (k, v) in baseContext.ExternAliasesByName)
                ExternAliasesByName[k] = v;
        }

        attributeID = AttributeSymbols.Count;
        nestedAttributeID = NestedAttributeSymbols.Count;
        typeID = TypeSymbols.Count;
        nestedTypeID = NestedTypeSymbols.Count;
        functionID = FunctionSymbols.Count;
        methodID = MethodSymbols.Count;
        globalVariableID = GlobalVariableSymbols.Count;
        constantID = ConstantSymbols.Count;
        fieldID = FieldSymbols.Count;
        parameterID = ParameterSymbols.Count;
        propertyID = PropertySymbols.Count;
        genericParameterID = GenericParameterSymbols.Count;
        labelID = LabelSymbols.Count;
        aliasID = AliasSymbols.Count;
        macroID = MacroSymbols.Count;
        procMacroID = ProcMacroSymbols.Count;
        enumVariantID = EnumVariantSymbols.Count;
        extensionID = ExtensionSymbols.Count;

        ResolvedTree.OnReferenceAdded = (syntax, symbol) =>
        {
            if (CurrentTreeFilePath != null)
            {
                if (!treeNodeSymbols.TryGetValue(CurrentTreeFilePath, out var dict))
                {
                    dict = [];
                    treeNodeSymbols[CurrentTreeFilePath] = dict;
                }
                dict[syntax] = symbol;
            }
        };

        if (ReferencedProjects.Count > 0)
            InitializeProjectReferences();
    }

    private void InitializeProjectReferences()
    {
        for (int i = 0; i < ReferencedProjects.Count; i++)
        {
            var project = ReferencedProjects[i];
            MergeNamespaceTrie(GlobalNamespace, project.GlobalNamespace);

            if (!GlobalScope.ImportedScopes.Contains(project.GlobalScope))
                GlobalScope.ImportedScopes.Add(project.GlobalScope);

            string? alias = null;
            if (Options.ReferencedAliases is { Count: > 0 } && i < Options.ReferencedAliases.Count &&
                !string.IsNullOrWhiteSpace(Options.ReferencedAliases[i]))
            {
                alias = Options.ReferencedAliases[i];
            }
            else if (i < Options.ReferencedProjects.Count)
            {
                CompilationOptions.ParseProjectReferenceSpec(Options.ReferencedProjects[i], out alias, out _);
            }

            var moduleSym = new ModuleSymbol(new SymbolID(i), GlobalScope, project.ModuleName, alias, project);
            if (!ModulesByName.TryGetValue(project.ModuleName, out var list))
            {
                list = [];
                ModulesByName[project.ModuleName] = list;
            }
            list.Add(moduleSym);

            if (!string.IsNullOrWhiteSpace(alias))
                ExternAliasesByName[alias] = moduleSym;

            foreach (var dh in project.DeriveHelperAttributes)
                DeriveHelperAttributes.Add(dh);
        }
    }

    internal static bool IsTypeSymbol(Symbol s) =>
        s is TypeSymbol or NestedTypeSymbol or GenericParameterSymbol or AliasSymbol;

    internal IEnumerable<ResolutionContext> GetAllModules()
    {
        var visited = new HashSet<int>();
        var queue = new Queue<ResolutionContext>();
        if (visited.Add(ProjectId))
            queue.Enqueue(this);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            yield return cur;
            foreach (var dep in cur.ReferencedProjects)
            {
                if (visited.Add(dep.ProjectId))
                    queue.Enqueue(dep);
            }
        }
    }

    internal IReadOnlyList<ResolutionContext> ResolveModuleTargets(Token qualifier, Scope scope, out bool isGlobalSelf)
    {
        if (qualifier.MatchingKind == MatchingKeywordKind.Global)
        {
            isGlobalSelf = true;
            return [.. GetAllModules()];
        }

        isGlobalSelf = false;
        if (scope.TryLookupExternAlias(qualifier.Value, out var aliasedModule))
            return [aliasedModule.SourceContext];

        var list = new List<ResolutionContext>();
        if (!string.IsNullOrEmpty(ModuleName) && string.Equals(qualifier.Value, ModuleName, StringComparison.Ordinal))
            list.Add(this);

        if (ModulesByName.TryGetValue(qualifier.Value, out var matchingModules))
        {
            foreach (var m in matchingModules)
                list.Add(m.SourceContext);
        }

        return list;
    }

    internal IReadOnlyList<Symbol> ResolveScopedSymbols(
        Token qualifier,
        SymbolName memberPath,
        Scope scope,
        bool typesOnly,
        TextSpan diagnosticSpan,
        SourceText? diagnosticSource,
        bool reportAmbiguity,
        out bool isAmbiguousAcrossModules)
    {
        isAmbiguousAcrossModules = false;
        var targets = ResolveModuleTargets(qualifier, scope, out _);
        if (targets.Count == 0 || memberPath.Count == 0)
            return [];

        List<List<Symbol>> matchingGroups = [];
        foreach (var targetMod in targets)
        {
            var matches = ResolveInModuleRoot(targetMod, memberPath, typesOnly);
            if (matches.Count > 0)
                matchingGroups.Add(matches);
        }

        if (matchingGroups.Count > 1)
        {
            isAmbiguousAcrossModules = true;
            if (reportAmbiguity)
            {
                var candidates = BuildAmbiguityCandidates(this, matchingGroups.Select(static g => g[0]), includeParamSignature: false);
                Diagnostics.ReportAmbiguousModuleMember(diagnosticSpan, qualifier.Value, memberPath.ToDisplayString(), diagnosticSource, candidates);
            }
            return [];
        }

        return matchingGroups.Count == 1 ? matchingGroups[0] : [];
    }

    internal List<(ResolutionContext Module, NamespaceTrieNode Node)> ResolveScopedNamespaces(
        Token qualifier,
        SymbolName nsPath,
        Scope scope,
        TextSpan diagnosticSpan,
        SourceText? diagnosticSource,
        bool reportAmbiguity)
    {
        var targets = ResolveModuleTargets(qualifier, scope, out _);
        var result = new List<(ResolutionContext, NamespaceTrieNode)>();
        if (targets.Count == 0 || nsPath.Count == 0)
            return result;

        foreach (var targetMod in targets)
        {
            var curr = targetMod.GlobalNamespace;
            bool ok = true;
            for (int i = 0; i < nsPath.Count; i++)
            {
                if (!curr.Next.TryGetValue(nsPath[i], out var next))
                {
                    ok = false;
                    break;
                }
                curr = next;
            }

            if (ok && HasOwnedSymbolsInSubtree(curr, targetMod.ProjectId))
                result.Add((targetMod, curr));
        }

        if (reportAmbiguity && result.Count > 1)
        {
            var candidates = result
                .Select(r => new AmbiguityCandidate($"{r.Item1.ModuleName}::{nsPath.ToDisplayString()}"))
                .ToList();
            Diagnostics.ReportAmbiguousModuleMember(diagnosticSpan, qualifier.Value, nsPath.ToDisplayString(), diagnosticSource, candidates);
        }

        return result;
    }

    internal bool IsBuiltInLayoutInterface(SymbolHandle handle)
    {
        handle = UnwrapAlias(handle);
        return (DiscoveredIntrinsics.TryGet(KnownIntrinsics.Layout, out var layoutH) && handle == layoutH) ||
               (DiscoveredIntrinsics.TryGet(KnownIntrinsics.Sized, out var sizedH) && handle == sizedH) ||
               (DiscoveredIntrinsics.TryGet(KnownIntrinsics.Unsized, out var unsizedH) && handle == unsizedH);
    }

    internal static string GetTargetDisplayName(ResolutionContext context, SymbolHandle targetHandle) =>
        context.GetSymbol(targetHandle)?.Name.ToString() ?? "generic type";

    internal void ValidateGenericTypeArgumentConformances(
        SymbolHandle targetHandle,
        IReadOnlyList<TypeSyntax> argSyntaxes,
        IReadOnlyList<TypeRef> resolvedArgs,
        Scope scope,
        SymbolHandle containingFunction,
        bool reportDiagnostics,
        bool isConformanceOrConstraintContext = false,
        SyntaxNode? fallbackSyntax = null,
        IReadOnlyDictionary<SymbolHandle, TypeRef>? initialSubst = null)
    {
        var targetSym = GetSymbol(targetHandle);
        IReadOnlyList<SymbolHandle> genericParams = targetSym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            NestedTypeSymbol nts => nts.GenericParameters,
            FunctionSymbol fn => fn.GenericParameters,
            MethodSymbol ms => ms.GenericParameters,
            AliasSymbol al => al.GenericParameters,
            _ => []
        };

        string targetName = GetTargetDisplayName(this, targetHandle);
        int count = fallbackSyntax is not null
            ? Math.Min(genericParams.Count, resolvedArgs.Count)
            : Math.Min(genericParams.Count, Math.Min(argSyntaxes.Count, resolvedArgs.Count));
        var genericArgSubst = initialSubst is not null
            ? new Dictionary<SymbolHandle, TypeRef>(initialSubst)
            : new Dictionary<SymbolHandle, TypeRef>(count);
        for (int s = 0; s < count; s++)
        {
            if (!resolvedArgs[s].IsError && !resolvedArgs[s].IsUnresolved)
                genericArgSubst[genericParams[s]] = resolvedArgs[s];
        }

        SyntaxNode? GetArgSite(int index) => index < argSyntaxes.Count ? argSyntaxes[index] : fallbackSyntax;
        TextSpan GetArgSpan(int index) => GetArgSite(index)?.GetSpan() ?? default;
        SourceText? GetArgSource(int index) => GetArgSite(index)?.GetSource();

        for (int i = 0; i < count; i++)
        {
            var gp = GetGenericParameterSymbol(genericParams[i]);
            if (gp is null || gp.ParameterKind is not (GenericParameterKind.Type or GenericParameterKind.This))
                continue;

            var argType = resolvedArgs[i];
            if (argType.IsError || argType.IsUnresolved)
                continue;

            if (gp.RequiresSized(this) && !argType.IsSized(this))
            {
                if (reportDiagnostics)
                {
                    Diagnostics.ReportGenericConstraintNotSized(
                        GetArgSpan(i),
                        argType.ToDisplayString(this),
                        gp.Name.ToString(),
                        targetName,
                        "Sized",
                        GetArgSource(i));
                }
                continue;
            }

            if (gp.RequiresUnsized(this) && !argType.IsKnownUnsized(this))
            {
                if (reportDiagnostics)
                {
                    Diagnostics.ReportGenericConstraintNotSized(
                        GetArgSpan(i),
                        argType.ToDisplayString(this),
                        gp.Name.ToString(),
                        targetName,
                        "Unsized",
                        GetArgSource(i));
                }
                continue;
            }

            if (gp.ParameterKind == GenericParameterKind.This &&
                !isConformanceOrConstraintContext &&
                targetSym is TypeSymbol { TypeKind: TypeKind.Interface } or NestedTypeSymbol { TypeKind: TypeKind.Interface })
            {
                bool isOwnThisGp = argType.Handle is { } argGpH &&
                    GetGenericParameterSymbol(argGpH) is { ParameterKind: GenericParameterKind.This } selfGp &&
                    Equals(selfGp.GenericSymbol, targetSym);
                if (!isOwnThisGp)
                {
                    var expectedIface = TypeRef.Generic(targetHandle, targetName, [.. resolvedArgs]);
                    if (argType.Handle is { } argH2 && GetGenericParameterSymbol(argH2) is { } gpArg)
                    {
                        bool satisfied = false;
                        foreach (var c in gpArg.Constraints)
                        {
                            if (c.Equals(expectedIface) ||
                                (c.Handle is { } ch2 && DeclarationResolutionPass.SatisfiesConstraint(this, ch2, UnwrapAlias(targetHandle), [])))
                            {
                                satisfied = true;
                                break;
                            }
                        }
                        if (!satisfied && reportDiagnostics)
                        {
                            Diagnostics.ReportDefaultGenericConstraintViolation(
                                GetArgSpan(i),
                                gp.Name.Text,
                                argType.ToDisplayString(this),
                                expectedIface.ToDisplayString(this),
                                GetArgSource(i));
                        }
                    }
                    else
                    {
                        var thisLookup = ResolveInterfaceConformance(argType, expectedIface, explicitModuleQualifier: null, scope, containingFunction);
                        if (thisLookup.Status == ConformanceLookupStatus.Found)
                        {
                            if (GetArgSite(i) is { } siteNode)
                                ResolvedTree.AddConformance(siteNode, thisLookup.Conformance!);
                        }
                        else if (reportDiagnostics)
                        {
                            if (thisLookup.Status == ConformanceLookupStatus.Inaccessible)
                            {
                                Diagnostics.ReportInaccessibleInterfaceConformance(
                                    GetArgSpan(i),
                                    argType.ToDisplayString(this),
                                    thisLookup.Conformance!.InterfaceType.ToDisplayString(this),
                                    thisLookup.Conformance.Accessibility.ToString().ToLowerInvariant(),
                                    GetArgSource(i));
                            }
                            else if (thisLookup.Status == ConformanceLookupStatus.Ambiguous)
                            {
                                var mods = thisLookup.AmbiguousCandidates!.Select(c => c.ModuleName).Distinct().ToList();
                                Diagnostics.ReportAmbiguousInterfaceConformance(
                                    GetArgSpan(i),
                                    argType.ToDisplayString(this),
                                    expectedIface.ToDisplayString(this),
                                    mods,
                                    GetArgSource(i));
                            }
                            else
                            {
                                Diagnostics.ReportThisGenericArgumentMismatch(
                                    GetArgSpan(i),
                                    gp.Name.Text,
                                    targetName,
                                    argType.ToDisplayString(this),
                                    expectedIface.ToDisplayString(this),
                                    GetArgSource(i));
                            }
                        }
                    }
                }
            }

            if (gp.Constraints.Count == 0 && gp.OutlivesLifetimes.Count == 0)
                continue;

            foreach (var outlivesBound in gp.OutlivesLifetimes)
            {
                var effLt = outlivesBound;
                if (effLt.Kind == LifetimeKind.Param &&
                    effLt.ParameterHandle != default &&
                    genericArgSubst.TryGetValue(effLt.ParameterHandle, out var mappedLt) &&
                    mappedLt.SpecialType is LifetimeSemanticType mlt)
                {
                    effLt = mlt.Lifetime;
                }

                if (!TypeOutlives(argType, effLt) && reportDiagnostics)
                {
                    Diagnostics.ReportLifetimeMismatch(
                        GetArgSpan(i),
                        $"type '{argType.ToDisplayString(this)}' may not live long enough for required lifetime '{effLt.ToDisplayString(this)}'",
                        $"the parameter '{gp.Name}' of '{targetName}' requires '{gp.Name} : {effLt.ToDisplayString(this)}'",
                        source: GetArgSource(i));
                }
            }

            foreach (var constraint in gp.Constraints)
            {
                if (constraint.IsError || constraint.IsUnresolved)
                    continue;

                if (constraint.Handle is { } ch && IsBuiltInLayoutInterface(ch))
                    continue;

                var effectiveConstraint = genericArgSubst.Count > 0 ? constraint.Substitute(genericArgSubst) : constraint;
                if (isConformanceOrConstraintContext &&
                    argType.Handle is { Kind: SymbolKind.GenericParameter })
                {
                    continue;
                }

                var check = CheckGenericConstraint(argType, effectiveConstraint, scope, containingFunction);
                switch (check.Status)
                {
                    case GenericConstraintCheckStatus.Satisfied:
                        if (check.Conformance is not null && GetArgSite(i) is { } siteNode)
                            ResolvedTree.AddConformance(siteNode, check.Conformance);
                        break;

                    case GenericConstraintCheckStatus.Inaccessible when reportDiagnostics:
                        Diagnostics.ReportInaccessibleInterfaceConformance(
                            GetArgSpan(i),
                            TypeRef.UnwrapConformance(argType).ToDisplayString(this),
                            check.Conformance!.InterfaceType.ToDisplayString(this),
                            check.Conformance.Accessibility.ToString().ToLowerInvariant(),
                            GetArgSource(i));
                        break;

                    case GenericConstraintCheckStatus.Ambiguous when reportDiagnostics:
                    {
                        var mods = check.AmbiguousCandidates!.Select(c => c.ModuleName).Distinct().ToList();
                        Diagnostics.ReportAmbiguousInterfaceConformance(
                            GetArgSpan(i),
                            TypeRef.UnwrapConformance(argType).ToDisplayString(this),
                            effectiveConstraint.ToDisplayString(this),
                            mods,
                            GetArgSource(i));
                        break;
                    }

                    case GenericConstraintCheckStatus.AmbiguousModule when reportDiagnostics:
                        Diagnostics.ReportAmbiguousModuleMember(
                            GetArgSpan(i),
                            check.AmbiguousModuleName!,
                            effectiveConstraint.ToDisplayString(this),
                            GetArgSource(i));
                        break;

                    case GenericConstraintCheckStatus.Unsatisfied when reportDiagnostics:
                        Diagnostics.ReportGenericConstraintViolation(
                            GetArgSpan(i),
                            TypeRef.UnwrapConformance(argType).ToDisplayString(this),
                            gp.Name.Text,
                            targetName,
                            effectiveConstraint.ToDisplayString(this),
                            GetArgSource(i));
                        break;
                }
            }
        }
    }

    internal static bool HasOwnedSymbolsInSubtree(NamespaceTrieNode node, int projectId)
    {
        foreach (var sym in node.Symbols)
        {
            if (sym.ProjectId == projectId)
                return true;
        }
        foreach (var child in node.Next.Values)
        {
            if (HasOwnedSymbolsInSubtree(child, projectId))
                return true;
        }
        return false;
    }

    private static List<Symbol> ResolveInModuleRoot(ResolutionContext targetMod, SymbolName path, bool typesOnly)
    {
        int projectId = targetMod.ProjectId;

        // 1. Check module's own root GlobalScope (filtered strictly to targetMod.ProjectId so external imports are bypassed!)
        var rootMatches = new List<Symbol>();
        foreach (var s in targetMod.GlobalScope.GetLocalSymbols(path[0]))
        {
            if (s.ProjectId == projectId && (path.Count > 1 || !typesOnly || IsTypeSymbol(s)))
                rootMatches.Add(s);
        }

        if (rootMatches.Count > 0)
        {
            if (path.Count == 1)
                return rootMatches;

            return TraverseNestedTypesInModule(targetMod, rootMatches[0], path, 1, typesOnly);
        }

        // 2. Traverse module's own GlobalNamespace filtered strictly to targetMod.ProjectId
        var nsNode = targetMod.GlobalNamespace;
        for (int index = 0; index < path.Count; index++)
        {
            var part = path[index];
            if (index < path.Count - 1 && nsNode.Next.TryGetValue(part, out var nextNs))
            {
                nsNode = nextNs;
                continue;
            }

            var nsMatches = new List<Symbol>();
            foreach (var s in nsNode.GetSymbols(part))
            {
                if (s.ProjectId == projectId && (index < path.Count - 1 || !typesOnly || IsTypeSymbol(s)))
                    nsMatches.Add(s);
            }

            if (nsMatches.Count == 0)
                return [];

            if (index == path.Count - 1)
                return nsMatches;

            return TraverseNestedTypesInModule(targetMod, nsMatches[0], path, index + 1, typesOnly);
        }

        return [];
    }

    private static List<Symbol> TraverseNestedTypesInModule(
        ResolutionContext targetMod,
        Symbol current,
        SymbolName path,
        int startIndex,
        bool typesOnly)
    {
        var matches = new List<Symbol> { current };
        int projectId = targetMod.ProjectId;
        var currScope = targetMod.GlobalScope;

        for (int i = startIndex; i < path.Count; i++)
        {
            var sym = matches[0];
            var handle = GetHandle(sym);
            var child = currScope.GetChildScope(handle) ?? sym.EnclosingScope?.GetChildScope(handle);
            if (child is null)
                return [];

            currScope = child;
            matches.Clear();
            bool isLast = i == path.Count - 1;
            foreach (var s in currScope.GetLocalSymbols(path[i]))
            {
                if (s.ProjectId == projectId && (!isLast || !typesOnly || IsTypeSymbol(s)))
                    matches.Add(s);
            }
            if (matches.Count == 0)
                return [];
        }

        return matches;
    }

    private static void MergeNamespaceTrie(NamespaceTrieNode target, NamespaceTrieNode source)
    {
        foreach (var symbol in source.Symbols)
            target.RegisterSymbol(symbol);

        foreach (var (key, value) in source.Next)
        {
            if (!target.Next.TryGetValue(key, out var existing))
            {
                existing = new NamespaceTrieNode { Name = key, Parent = target };
                target.Next[key] = existing;
            }

            MergeNamespaceTrie(existing, value);
        }
    }

    private static string? GetSymbolSourceFilePath(Symbol symbol) => symbol switch
    {
        TypeSymbol t => t.Syntax?.GetSource()?.FilePath,
        NestedTypeSymbol nt => nt.Syntax?.GetSource()?.FilePath,
        FunctionSymbol f => f.Syntax?.GetSource()?.FilePath,
        MethodSymbol m => m.Syntax?.GetSource()?.FilePath,
        GlobalVariableSymbol g => g.Syntax?.GetSource()?.FilePath,
        FieldSymbol fld => fld.Syntax?.GetSource()?.FilePath,
        ParameterSymbol p => p.Syntax?.GetSource()?.FilePath,
        PropertySymbol prop => prop.Syntax?.GetSource()?.FilePath,
        AliasSymbol a => a.Syntax?.GetSource()?.FilePath,
        _ => null
    };

    /// <summary>
    /// Extracts AST-to-symbol, expression-to-type, literal escape metadata, and CFG bindings belonging to a specific syntax tree from the global resolution context.
    /// </summary>
    /// <param name="tree">The syntax tree whose local bindings should be extracted.</param>
    /// <returns>A tuple containing node symbols, expression types, literal escape info, and control flow graphs for the syntax tree.</returns>
    public (Dictionary<SyntaxNode, SymbolHandle> NodeSymbols,
            Dictionary<Expression, TypeRef> ExpressionTypes,
            Dictionary<LiteralExpression, ResolvedLiteralInfo> LiteralInfos,
            Dictionary<SymbolHandle, ControlFlow.ControlFlowGraph> ControlFlowGraphs,
            List<ResolvedTree.MacroInvocationSite> MacroInvocations) ExtractTreeBindings(SyntaxTree tree)
    {
        var nodeSymbols = treeNodeSymbols.TryGetValue(tree.FilePath, out var nodes)
            ? new Dictionary<SyntaxNode, SymbolHandle>(nodes)
            : [];
        var exprTypes = treeExpressionTypes.TryGetValue(tree.FilePath, out var exprs)
            ? new Dictionary<Expression, TypeRef>(exprs)
            : [];
        var literals = treeLiteralInfos.TryGetValue(tree.FilePath, out var lits)
            ? new Dictionary<LiteralExpression, ResolvedLiteralInfo>(lits)
            : [];
        var macroInvocations = treeMacroInvocations.TryGetValue(tree.FilePath, out var macros)
            ? new List<ResolvedTree.MacroInvocationSite>(macros)
            : [];
        var cfgs = new Dictionary<SymbolHandle, ControlFlow.ControlFlowGraph>();

        var treeHandles = new HashSet<SymbolHandle>(GetTreeSymbols(tree.FilePath));
        foreach (var (handle, cfg) in controlFlowGraphs)
        {
            if (treeHandles.Contains(handle))
            {
                cfgs[handle] = cfg;
            }
        }

        return (nodeSymbols, exprTypes, literals, cfgs, macroInvocations);
    }

    /// <summary>
    /// Merges cached semantic bindings from a reused <see cref="SemanticModel"/> back into the active resolution context.
    /// </summary>
    /// <param name="model">The cached semantic model whose bindings are to be incorporated.</param>
    public void MergeTreeBindings(SemanticModel model)
    {
        string path = model.SyntaxTree.FilePath;
        if (!treeNodeSymbols.TryGetValue(path, out var nodes))
        {
            nodes = [];
            treeNodeSymbols[path] = nodes;
        }
        foreach (var (node, handle) in model.NodeSymbols)
        {
            ResolvedTree.AddReference(node, handle);
            nodes[node] = handle;
        }
        foreach (var (ma, arrowHandle) in model.ArrowOperatorReferences)
        {
            ResolvedTree.AddArrowOperatorReference(ma, arrowHandle);
        }
        foreach (var (secNode, secHandles) in model.SecondaryReferences)
        {
            foreach (var secHandle in secHandles)
                ResolvedTree.AddSecondaryReference(secNode, secHandle);
        }

        if (!treeExpressionTypes.TryGetValue(path, out var exprs))
        {
            exprs = [];
            treeExpressionTypes[path] = exprs;
        }
        foreach (var (expr, type) in model.ExpressionTypes)
        {
            expressionTypes[expr] = type;
            exprs[expr] = type;
        }

        if (!treeLiteralInfos.TryGetValue(path, out var lits))
        {
            lits = [];
            treeLiteralInfos[path] = lits;
        }
        foreach (var (lit, info) in model.LiteralInfos)
        {
            literalInfos[lit] = info;
            lits[lit] = info;
        }

        if (model.MacroInvocations.Count > 0)
        {
            if (!treeMacroInvocations.TryGetValue(path, out var macros))
            {
                macros = [];
                treeMacroInvocations[path] = macros;
            }
            macros.AddRange(model.MacroInvocations);
        }

        foreach (var (handle, cfg) in model.ControlFlowGraphs)
            controlFlowGraphs[handle] = cfg;
    }

    public static NamespaceTrieNode GetOrDeclareNamespace(NamespaceTrieNode trieNode, SymbolPart ns)
    {
        var node = trieNode.Next.GetValueOrDefault(ns);

        if (node is null)
        {
            var newNode = new NamespaceTrieNode { Name = ns, Parent = trieNode };
            trieNode.Next[ns] = newNode;

            return newNode;
        }

        return node;
    }

    public static string GetQualifiedSymbolName(Symbol sym, ResolutionContext? context, bool includeModule = false)
    {
        if (sym is AliasSymbol alias)
        {
            if (alias.Target.IsResolved && alias.Target.Handle is { } targetH && context is not null)
                return GetQualifiedSymbolName(targetH, context, includeModule);
            return FormatNamespaceQualifiedMember(alias.ContainingNamespace, alias.Name.Text, alias, context, includeModule);
        }

        if (sym is GenericParameterSymbol gp)
            return gp.Name.Text;

        if (sym is NestedTypeSymbol nested)
        {
            if (nested.Parent is { } parentH && context is not null)
                return $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{nested.Name.Text}";
            return FormatNamespaceQualifiedMember(null, nested.Name.Text, nested, context, includeModule);
        }

        if (sym is TypeSymbol typeSym)
            return FormatNamespaceQualifiedMember(typeSym.ContainingNamespace, typeSym.Name.Text, typeSym, context, includeModule);

        if (sym is FunctionSymbol fn)
            return FormatNamespaceQualifiedMember(fn.ContainingNamespace, fn.Name.Text, fn, context, includeModule);

        if (sym is ExtensionSymbol ext)
            return ext.TargetTypeRef.ToQualifiedString(context, includeModule);

        if (sym is MethodSymbol m)
        {
            if (m.Parent is { } parentH && context is not null)
                return $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{m.Name.Text}";
            return FormatNamespaceQualifiedMember(null, m.Name.Text, m, context, includeModule);
        }

        if (sym is FieldSymbol fld)
        {
            if (fld.Parent is { } parentH && context is not null)
                return $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{fld.Name.Text}";
            return FormatNamespaceQualifiedMember(null, fld.Name.Text, fld, context, includeModule);
        }

        if (sym is PropertySymbol prop)
        {
            if (prop.Parent is { } parentH && context is not null)
                return $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{prop.Name.Text}";
            return FormatNamespaceQualifiedMember(null, prop.Name.Text, prop, context, includeModule);
        }

        if (sym is EnumVariantSymbol ev)
        {
            if (ev.ContainingType != default && context is not null)
                return $"{GetQualifiedSymbolName(ev.ContainingType, context, includeModule)}.{ev.Name.Text}";
            return ev.Name.Text;
        }

        if (sym is GlobalVariableSymbol g)
            return FormatNamespaceQualifiedMember(g.ContainingNamespace, g.Name.Text, g, context, includeModule);

        if (sym is ConstantSymbol c)
        {
            if (c.Parent is { } parentH && context is not null)
                return $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{c.Name.Text}";
            return FormatNamespaceQualifiedMember(c.ContainingNamespace, c.Name.Text, c, context, includeModule);
        }

        return sym.Name.Text;
    }

    public static string GetLabelSymbolName(SymbolHandle handle, ResolutionContext? context, Scope? scope)
    {
        if (context is null)
            return handle.ToString() ?? string.Empty;

        var sym = (Symbol?)context.GetTypeSymbol(handle) ??
                  (Symbol?)context.GetNestedTypeSymbol(handle) ??
                  (Symbol?)context.GetAliasSymbol(handle) ??
                  (Symbol?)context.GetGenericParameterSymbol(handle) ??
                  context.GetSymbol(handle);

        if (sym is null)
            return handle.ToString() ?? string.Empty;

        return GetLabelSymbolName(sym, context, scope);
    }

    public static string GetLabelSymbolName(Symbol sym, ResolutionContext? context, Scope? scope)
    {
        if (sym is AliasSymbol alias)
            return alias.Name.Text;

        if (sym is GenericParameterSymbol gp)
            return gp.Name.Text;

        if (sym is NestedTypeSymbol nested)
        {
            if (nested.Parent is { } parentH && context is not null)
                return $"{GetLabelSymbolName(parentH, context, scope)}.{nested.Name.Text}";
            return nested.Name.Text;
        }

        if (sym is TypeSymbol typeSym)
        {
            if (typeSym.ContainingNamespace == null || typeSym.ContainingNamespace == context?.GlobalNamespace)
                return typeSym.Name.Text;

            if (scope != null && IsNamespaceImported(scope, typeSym.ContainingNamespace))
                return typeSym.Name.Text;

            var ns = GetNamespacePath(typeSym.ContainingNamespace, context?.GlobalNamespace);
            return !string.IsNullOrEmpty(ns) ? $"{ns}.{typeSym.Name.Text}" : typeSym.Name.Text;
        }

        if (sym is FunctionSymbol fn)
        {
            if (fn.ContainingNamespace == null || fn.ContainingNamespace == context?.GlobalNamespace)
                return fn.Name.Text;

            if (scope != null && IsNamespaceImported(scope, fn.ContainingNamespace))
                return fn.Name.Text;

            var ns = GetNamespacePath(fn.ContainingNamespace, context?.GlobalNamespace);
            return !string.IsNullOrEmpty(ns) ? $"{ns}.{fn.Name.Text}" : fn.Name.Text;
        }

        return sym.Name.Text;
    }

    public static bool IsNamespaceImported(Scope scope, NamespaceTrieNode targetNs)
    {
        for (var current = scope; current != null; current = current.Parent)
        {
            foreach (var usingNs in current.UsingNamespaces)
            {
                if (usingNs == targetNs || usingNs.Name.Text == targetNs.Name.Text)
                    return true;
            }
        }
        return false;
    }

    public static bool IsNamespaceImported(Scope scope, string nsName)
    {
        for (var current = scope; current != null; current = current.Parent)
        {
            foreach (var usingNs in current.UsingNamespaces)
            {
                if (usingNs.Name.Text == nsName)
                    return true;
            }
        }
        return false;
    }

    public static string GetNamespacePath(NamespaceTrieNode node, NamespaceTrieNode? globalNs)
    {
        var parts = new List<string>();
        var curr = node;
        while (curr != null && curr != globalNs && curr.Parent != null)
        {
            var text = curr.Name.Text;
            if (string.IsNullOrEmpty(text))
                break;
            parts.Add(text);
            curr = curr.Parent;
        }
        parts.Reverse();
        return string.Join(".", parts);
    }



    public SymbolName GetScopedSymbolName(NamedSyntax name) => name switch
    {
        SimpleName simpleName => new SymbolName(new SymbolPart(simpleName.Name, 0, GetSyntaxContext(simpleName))),
        GenericName genericName => new SymbolName(new SymbolPart(genericName.Name, genericName.GenericParameters.Count, GetSyntaxContext(genericName))),
        QualifiedName qualifiedName => GetScopedQualifiedName(qualifiedName),
        ScopeQualifiedName scopeQualifiedName => GetScopedSymbolName(scopeQualifiedName.MemberName),
        TupleName tupleName => new SymbolName(new SymbolPart(string.Empty, 0, GetSyntaxContext(tupleName))),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private SymbolName GetScopedQualifiedName(QualifiedName qualifiedName)
    {
        var parts = new SymbolPart[qualifiedName.Parts.Count];
        for (int i = 0; i < parts.Length; i++)
            parts[i] = GetSymbolPart(qualifiedName.Parts[i], GetSyntaxContext(qualifiedName.Parts[i]));
        return new SymbolName(parts);
    }

    public static SymbolName GetSymbolName(NamedSyntax name, SyntaxContextId syntaxContext = default) => name switch
    {
        SimpleName simpleName => new SymbolName(new SymbolPart(simpleName.Name, 0, syntaxContext)),
        GenericName genericName => new SymbolName(new SymbolPart(genericName.Name, genericName.GenericParameters.Count, syntaxContext)),
        QualifiedName qualifiedName => GetQualifiedName(qualifiedName, syntaxContext),
        ScopeQualifiedName scopeQualifiedName => GetSymbolName(scopeQualifiedName.MemberName, syntaxContext),
        TupleName => new SymbolName(new SymbolPart(string.Empty, 0, syntaxContext)),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private static SymbolPart GetSymbolPart(NamedSyntax name, SyntaxContextId syntaxContext = default) => name switch
    {
        SimpleName simpleName => new SymbolPart(simpleName.Name, 0, syntaxContext),
        GenericName genericName => new SymbolPart(genericName.Name, genericName.GenericParameters.Count, syntaxContext),
        TupleName => new SymbolPart(string.Empty, 0, syntaxContext),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    private static SymbolName GetQualifiedName(QualifiedName qualifiedName, SyntaxContextId syntaxContext = default)
    {
        var parts = new SymbolPart[qualifiedName.Parts.Count];

        for (int i = 0; i < parts.Length; i++)
            parts[i] = GetSymbolPart(qualifiedName.Parts[i], syntaxContext);

        return new SymbolName(parts);
    }

    public SymbolName GetScopedSymbolName(TypeSyntax typeSyntax)
    {
        var parts = new List<SymbolPart>();
        AddScopedTypeNameParts(typeSyntax, parts);
        return new SymbolName([.. parts]);
    }

    private void AddScopedTypeNameParts(TypeSyntax type, List<SymbolPart> parts)
    {
        switch (type)
        {
            case SimpleType simple:
                parts.Add(new SymbolPart(simple.Name, 0, GetSyntaxContext(simple)));
                break;

            case GenericType generic:
                parts.Add(new SymbolPart(generic.Name, generic.GenericArguments.Count, GetSyntaxContext(generic)));
                break;

            case QualifiedType qualified:
                AddScopedTypeNameParts(qualified.Left, parts);
                AddScopedTypeNameParts(qualified.Right, parts);
                break;

            case ScopeQualifiedType scopeQualified:
                AddScopedTypeNameParts(scopeQualified.MemberType, parts);
                break;

            case ConformanceQualifiedType confQualified:
                AddScopedTypeNameParts(confQualified.TargetType, parts);
                break;

            case ModifiedType modified:
                AddScopedTypeNameParts(modified.Type, parts);
                break;

            case PrefixModifiedType prefixModified:
                AddScopedTypeNameParts(prefixModified.Type, parts);
                break;

            case GroupedType grouped:
                AddScopedTypeNameParts(grouped.InnerType, parts);
                break;

            case DerivedGenericArgumentSyntax derivedArg:
                AddScopedTypeNameParts(derivedArg.TargetType, parts);
                break;

            case NamedExpressionGenericArgument named:
                parts.Add(GetScopedSymbolPart(named.Expression.Identifier));
                break;

            default:
                AddTypeNameParts(type, parts);
                break;
        }
    }

    private static void AddTypeNameParts(TypeSyntax type, List<SymbolPart> parts)
    {
        switch (type)
        {
            case SimpleType simple:
                parts.Add(new SymbolPart(simple.Name));
                break;

            case GenericType generic:
                parts.Add(new SymbolPart(generic.Name, generic.GenericArguments.Count));
                break;

            case QualifiedType qualified:
                AddTypeNameParts(qualified.Left, parts);
                AddTypeNameParts(qualified.Right, parts);
                break;

            case ScopeQualifiedType scopeQualified:
                AddTypeNameParts(scopeQualified.MemberType, parts);
                break;

            case ConformanceQualifiedType confQualified:
                AddTypeNameParts(confQualified.TargetType, parts);
                break;

            case ModifiedType modified:
                AddTypeNameParts(modified.Type, parts);
                break;

            case PrefixModifiedType prefixModified:
                AddTypeNameParts(prefixModified.Type, parts);
                break;

            case GroupedType grouped:
                AddTypeNameParts(grouped.InnerType, parts);
                break;

            case TupleType:
            case UniformTupleType:
            case FunctionTypeSyntax:
            case UnionType:
            case LiteralGenericArgument:
                parts.Add(new SymbolPart(string.Empty));
                break;

            case NamedExpressionGenericArgument named:
                parts.Add(new SymbolPart(named.Expression.Identifier));
                break;

            case DerivedGenericArgumentSyntax derivedArg:
                AddTypeNameParts(derivedArg.TargetType, parts);
                break;

            case ConstLiteralType constLit:
                parts.Add(new SymbolPart(constLit.LiteralKeyword));
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(type), $"Unhandled type syntax: {type.GetType().FullName}");
        }
    }

    internal void RecordIntrinsicTypeReference(SyntaxNode? node, string intrinsicName)
    {
        if (node is null || !DiscoveredIntrinsics.TryGet(intrinsicName, out var handle))
            return;

        var unwrapped = UnwrapAlias(handle);
        if (unwrapped != default)
            ResolvedTree.AddSecondaryReference(node, unwrapped);
    }

    internal void RecordReceiverIntrinsicReference(SyntaxNode? declarator, ReceiverKind receiverKind)
    {
        string? intrinsicName = receiverKind switch
        {
            ReceiverKind.Reference or ReceiverKind.Alias => KnownIntrinsics.Reference,
            ReceiverKind.MutReference or ReceiverKind.MutAlias => KnownIntrinsics.MutableReference,
            ReceiverKind.Pointer => KnownIntrinsics.Pointer,
            ReceiverKind.MutPointer => KnownIntrinsics.MutablePointer,
            _ => null
        };
        if (intrinsicName is not null)
            RecordIntrinsicTypeReference(declarator, intrinsicName);
    }

    /// <summary>
    /// Returns <c>true</c> for symbols that exist exclusively at compile time and must be
    /// omitted from runtime metadata, RTTI tables, and machine code emission.
    /// </summary>
    public bool IsCompileTimeOnlySymbol(Symbol? symbol)
    {
        switch (symbol)
        {
            case null:
                return false;
            case MacroSymbol:
            case ProcMacroSymbol:
                return true;
            case TypeSymbol ts:
                return ts.Flags.HasFlag(TypeFlags.ConstOnly);
            case NestedTypeSymbol nts:
                return nts.Flags.HasFlag(TypeFlags.ConstOnly);
            case AttributeSymbol attr:
                return attr.Flags.HasFlag(AttributeFlags.Const);
            case NestedAttributeSymbol nattr:
                return nattr.Flags.HasFlag(AttributeFlags.Const);
            case FieldSymbol fs:
                return fs.Flags.HasFlag(VariableFlags.Const);
            case FunctionSymbol fn:
                return fn.Flags.HasFlag(FunctionFlags.ConstOnly) ||
                       fn.IntrinsicConstSignature is not null ||
                       SignatureUsesConstType(fn.Parameters, fn.ReturnType);
            case MethodSymbol method:
                return method.Flags.HasFlag(FunctionFlags.ConstOnly) ||
                       method.IntrinsicConstSignature is not null ||
                       (!method.Flags.HasFlag(FunctionFlags.Static) && method.Parent is { } ph && GetSymbol(ph) is TypeSymbol pts && pts.Flags.HasFlag(TypeFlags.ConstOnly)) ||
                       SignatureUsesConstType(method.Parameters, method.ReturnType);
            default:
                return false;
        }
    }

    public IEnumerable<TypeSymbol> GetRuntimeTypes() =>
        TypeSymbols.Where(t => !IsCompileTimeOnlySymbol(t));

    public IEnumerable<FunctionSymbol> GetRuntimeFunctions() =>
        FunctionSymbols.Where(f => !IsCompileTimeOnlySymbol(f));

    private bool SignatureUsesConstType(IReadOnlyList<SymbolHandle> parameters, TypeRef returnType)
    {
        if (TypeUsesConstType(returnType))
            return true;
        foreach (var ph in parameters)
        {
            if (GetParameterSymbol(ph) is { } ps && TypeUsesConstType(ps.Type))
                return true;
        }
        return false;
    }

    private bool TypeUsesConstType(TypeRef type)
    {
        if (type.IsError || type.IsUnresolved || type.IsLiteral)
            return false;

        if (type.Handle is { } h)
        {
            var sym = GetSymbol(UnwrapAlias(h));
            if ((sym is TypeSymbol ts && ts.Flags.HasFlag(TypeFlags.ConstOnly)) ||
                (sym is NestedTypeSymbol nts && nts.Flags.HasFlag(TypeFlags.ConstOnly)))
                return true;
        }

        return type.SpecialType switch
        {
            PointerSemanticType p => TypeUsesConstType(p.ElementType),
            ReferenceSemanticType r => TypeUsesConstType(r.ElementType),
            SliceSemanticType s => TypeUsesConstType(s.ElementType),
            ArraySemanticType a => TypeUsesConstType(a.ElementType),
            OptionalSemanticType o => TypeUsesConstType(o.ElementType),
            GenericSemanticType g => (GetSymbol(UnwrapAlias(g.TargetHandle)) is TypeSymbol gts && gts.Flags.HasFlag(TypeFlags.ConstOnly)) ||
                                     g.TypeArguments.Any(TypeUsesConstType),
            TupleSemanticType tup => tup.Elements.Any(e => TypeUsesConstType(e.Type)),
            _ => false
        };
    }
}
