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
    public IReadOnlyList<SyntaxTree> SyntaxTrees { get; internal set; }
    public ResolvedTree ResolvedTree { get; }
    public DiagnosticsManager Diagnostics { get; }

    public NamespaceTrieNode GlobalNamespace { get; }

    public DiscoveredIntrinsics DiscoveredIntrinsics { get; }
    public DiscoveredOperators DiscoveredOperators { get; }

    public List<AttributeSymbol> AttributeSymbols { get; } = [];
    public List<TypeSymbol> TypeSymbols { get; } = [];
    public List<FunctionSymbol> FunctionSymbols { get; } = [];
    public List<GlobalVariableSymbol> GlobalVariableSymbols { get; } = [];
    public List<ConstantSymbol> ConstantSymbols { get; } = [];
    public List<FieldSymbol> FieldSymbols { get; } = [];
    public List<ExtensionSymbol> ExtensionSymbols { get; } = [];
    public List<SymbolHandle> StaticConstructors { get; } = [];
    public HashSet<SymbolHandle> ConstructorMethods { get; } = [];
    public HashSet<SymbolHandle> AsyncConstructorMethods { get; } = [];
    private readonly System.Threading.Lock constructorMethodsLock = new();

    /// <summary> Registers a resolved constructor implementing method (<see cref="OperatorKind.Constructor"/> or <see cref="OperatorKind.ManagedConstructor"/>). </summary>
    internal void RegisterConstructorMethod(SymbolHandle methodHandle)
    {
        lock (constructorMethodsLock)
            ConstructorMethods.Add(methodHandle);
    }

    /// <summary> Registers a resolved asynchronous constructor implementing method (<see cref="OperatorKind.AsyncConstructor"/>). </summary>
    internal void RegisterAsyncConstructorMethod(SymbolHandle methodHandle)
    {
        lock (constructorMethodsLock)
            AsyncConstructorMethods.Add(methodHandle);
    }

    /// <summary> Returns whether <paramref name="method"/> is a registered <c>Constructor</c> or <c>ManagedConstructor</c> method. </summary>
    internal static bool IsConstructorMethod(ResolutionContext context, FunctionSymbol method)
    {
        var handle = FindHandleInScope(method);
        if (context.ConstructorMethods.Contains(handle))
            return true;
        foreach (var mod in context.GetAllModules())
        {
            if (mod.ConstructorMethods.Contains(handle))
                return true;
        }
        return false;
    }

    /// <summary> Returns whether <paramref name="method"/> is a registered <c>AsyncConstructor</c> method. </summary>
    internal static bool IsAsyncConstructorMethod(ResolutionContext context, FunctionSymbol method)
    {
        var handle = FindHandleInScope(method);
        if (context.AsyncConstructorMethods.Contains(handle))
            return true;
        foreach (var mod in context.GetAllModules())
        {
            if (mod.AsyncConstructorMethods.Contains(handle))
                return true;
        }
        return false;
    }
    public SymbolHandle? EntryPoint { get; internal set; }
    public List<ParameterSymbol> ParameterSymbols { get; } = [];
    private readonly List<LocalVariableSymbol> standaloneLocalVariables = [];
    public IEnumerable<LocalVariableSymbol> LocalVariableSymbols =>
        FunctionSymbols.SelectMany(f => f.LocalVariables)
            .Concat(ProcMacroSymbols.SelectMany(p => p.LocalVariables))
            .Concat(standaloneLocalVariables);
    private int sinkID = -1;
    public List<PropertySymbol> PropertySymbols { get; } = [];
    public List<GenericParameterSymbol> GenericParameterSymbols { get; } = [];
    public List<LabelSymbol> LabelSymbols { get; } = [];
    public List<AliasSymbol> AliasSymbols { get; } = [];
    public List<MacroSymbol> MacroSymbols { get; } = [];
    public List<ProcMacroSymbol> ProcMacroSymbols { get; } = [];
    internal Macros.IProcMacroEvaluator? ProcMacroEvaluator { get; set; }
    internal bool IsPhase1Staging { get; init; }
    internal bool IsMetadataOnly { get; init; }
    public HashSet<string> DeriveHelperAttributes { get; } = new(StringComparer.Ordinal);
    public Dictionary<SymbolHandle, TypeRef> OpaqueReturnConcreteTypes { get; } = [];
    public List<EnumVariantSymbol> EnumVariantSymbols { get; } = [];
    public List<UnionVariantSymbol> UnionVariantSymbols { get; } = [];

    public SymbolSink SinkSymbols { get; } = new();
    private readonly List<LocalVariableSymbol> sinkLocalVariables = [];
    public IReadOnlyList<LocalVariableSymbol> SinkLocalVariables => sinkLocalVariables;
    public IEnumerable<LocalVariableSymbol> SinkLocalVariableSymbols =>
        SinkSymbols.FunctionSymbols.SelectMany(f => f.LocalVariables)
            .Concat(sinkLocalVariables);
    private readonly Dictionary<SymbolHandle, Symbol> sinkSymbolsByHandle = [];


    /// <summary>
    /// Gets or sets the file path of the syntax tree currently being processed by the resolver.
    /// Uses thread-local storage while <see cref="IsParallelExpressionPass"/> is active.
    /// </summary>
    internal bool IsParallelExpressionPass;
    private readonly System.Threading.Lock exprStateGate = new();
    private string? currentTreeFilePath;
    [ThreadStatic] private static string? parallelCurrentTreeFilePath;
    public string? CurrentTreeFilePath
    {
        get => IsParallelExpressionPass ? parallelCurrentTreeFilePath : currentTreeFilePath;
        set
        {
            if (IsParallelExpressionPass)
                parallelCurrentTreeFilePath = value;
            else
                currentTreeFilePath = value;
        }
    }
    private readonly Dictionary<string, List<SymbolHandle>> treeSymbols = new(StringComparer.Ordinal);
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
        if (handle.Kind != SymbolKind.Variable)
            symbolTree[handle] = filePath;
    }

    /// <summary>
    /// Retrieves the source file path where a symbol handle was declared.
    /// </summary>
    /// <param name="handle">The symbol handle.</param>
    /// <returns>The declaring file path, or <see langword="null"/> if not tracked.</returns>
    public string? GetSymbolTreeFilePath(SymbolHandle handle) =>
        handle.Kind != SymbolKind.Variable && symbolTree.TryGetValue(handle, out var path)
            ? path
            : (GetSymbol(handle) is { } s ? GetSymbolSourceFilePath(s) : null);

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
                    ns.RemoveSymbol(h, sym.Name);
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
    private readonly Dictionary<SymbolHandle, List<Expression>> genericValueConstraints = [];
    private readonly Dictionary<SymbolHandle, List<(TypeRef Left, TypeRef Right)>> genericTypeEqualityConstraints = [];
    private readonly Dictionary<SymbolHandle, (List<Inference.ImpliedBounds.TypeOutlivesBound> TypeOutlives, List<Inference.ImpliedBounds.LifetimeOutlivesBound> LifetimeOutlives)> impliedBoundsByOwner = [];

    [ThreadStatic]
    private static List<(TypeRef Left, TypeRef Right)>? activeTypeEqualities;

    [ThreadStatic]
    private static List<Inference.ImpliedBounds.TypeOutlivesBound>? activeImpliedTypeOutlives;

    [ThreadStatic]
    private static List<Inference.ImpliedBounds.LifetimeOutlivesBound>? activeImpliedLifetimeOutlives;

    /// <summary> Records implied outlives bounds derived from <paramref name="owner"/>'s signature/header. </summary>
    internal void SetImpliedBounds(
        SymbolHandle owner,
        List<Inference.ImpliedBounds.TypeOutlivesBound> typeOutlives,
        List<Inference.ImpliedBounds.LifetimeOutlivesBound> lifetimeOutlives)
    {
        if (typeOutlives.Count == 0 && lifetimeOutlives.Count == 0)
            impliedBoundsByOwner.Remove(owner);
        else
            impliedBoundsByOwner[owner] = (typeOutlives, lifetimeOutlives);
    }

    /// <summary> Pushes implied outlives bounds for <paramref name="owner"/> onto the current thread's active stack. </summary>
    internal (int TypeCount, int LifetimeCount) PushActiveImpliedBounds(SymbolHandle owner)
    {
        if (owner == default || !impliedBoundsByOwner.TryGetValue(owner, out var entry))
            return (0, 0);
        int tc = 0, lc = 0;
        if (entry.TypeOutlives.Count > 0)
        {
            activeImpliedTypeOutlives ??= [];
            activeImpliedTypeOutlives.AddRange(entry.TypeOutlives);
            tc = entry.TypeOutlives.Count;
        }
        if (entry.LifetimeOutlives.Count > 0)
        {
            activeImpliedLifetimeOutlives ??= [];
            activeImpliedLifetimeOutlives.AddRange(entry.LifetimeOutlives);
            lc = entry.LifetimeOutlives.Count;
        }
        return (tc, lc);
    }

    /// <summary> Pops implied outlives bounds pushed by <see cref="PushActiveImpliedBounds"/>. </summary>
    internal static void PopActiveImpliedBounds((int TypeCount, int LifetimeCount) counts)
    {
        if (counts.TypeCount > 0 && activeImpliedTypeOutlives is not null)
            activeImpliedTypeOutlives.RemoveRange(activeImpliedTypeOutlives.Count - counts.TypeCount, counts.TypeCount);
        if (counts.LifetimeCount > 0 && activeImpliedLifetimeOutlives is not null)
            activeImpliedLifetimeOutlives.RemoveRange(activeImpliedLifetimeOutlives.Count - counts.LifetimeCount, counts.LifetimeCount);
    }

    /// <summary> Checks active implied lifetime bounds (<c>'a : 'b</c>). </summary>
    internal bool HasImpliedLifetimeOutlives(LifetimeRef source, LifetimeRef target)
    {
        var list = activeImpliedLifetimeOutlives;
        if (list is null || list.Count == 0)
            return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Source == source && list[i].Target == target)
                return true;
        }
        return false;
    }

    /// <summary> Checks active implied type bounds (<c>T : 'a</c>). </summary>
    internal bool HasImpliedTypeOutlives(TypeRef type, LifetimeRef required)
    {
        var list = activeImpliedTypeOutlives;
        if (list is null || list.Count == 0)
            return false;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Type.Equals(type) &&
                (list[i].RequiredLifetime == required || LifetimeOutlives(list[i].RequiredLifetime, required)))
                return true;
        }
        return false;
    }

    /// <summary> Records <c>where A.Item is B.Item</c> type-equality assumptions for a generic declaration. </summary>
    internal void SetGenericTypeEqualityConstraints(SymbolHandle owner, List<(TypeRef Left, TypeRef Right)> constraints)
    {
        if (constraints.Count == 0)
            genericTypeEqualityConstraints.Remove(owner);
        else
            genericTypeEqualityConstraints[owner] = constraints;
    }

    /// <summary> Retrieves <c>where A is B</c> type-equality constraints declared on <paramref name="owner"/> across this and referenced contexts. </summary>
    internal IReadOnlyList<(TypeRef Left, TypeRef Right)> GetGenericTypeEqualityConstraints(SymbolHandle owner)
    {
        if (owner.ProjectId != ProjectId)
        {
            return TryGetReferencedContext(owner.ProjectId, out var refCtx)
                ? refCtx.GetGenericTypeEqualityConstraints(owner)
                : [];
        }
        return genericTypeEqualityConstraints.TryGetValue(owner, out var list) ? list : [];
    }

    /// <summary> Pushes the type-equality assumptions for <paramref name="owner"/> onto the current thread's active assumption stack. </summary>
    internal int PushActiveTypeEqualities(SymbolHandle owner)
    {
        if (owner == default)
            return 0;
        var list = GetGenericTypeEqualityConstraints(owner);
        if (list.Count == 0)
            return 0;
        activeTypeEqualities ??= [];
        for (int i = 0; i < list.Count; i++)
            activeTypeEqualities.Add(list[i]);
        return list.Count;
    }

    /// <summary> Pops <paramref name="count"/> entries from the current thread's active type-equality assumption stack. </summary>
    internal static void PopActiveTypeEqualities(int count)
    {
        if (count <= 0 || activeTypeEqualities is null)
            return;
        activeTypeEqualities.RemoveRange(activeTypeEqualities.Count - count, count);
    }

    /// <summary> Checks whether <paramref name="a"/> and <paramref name="b"/> are equal directly, after projection normalization, or via active <c>where A is B</c> assumptions. </summary>
    internal bool AreTypesEqualWithActiveAssumptions(TypeRef a, TypeRef b)
    {
        if (a.SpecialType is ProjectionSemanticType pa && TryNormalizeAssociatedTypeProjection(pa, out var na))
            a = na;
        if (b.SpecialType is ProjectionSemanticType pb && TryNormalizeAssociatedTypeProjection(pb, out var nb))
            b = nb;
        if (a.Equals(b))
            return true;

        var eqs = activeTypeEqualities;
        if (eqs is null || eqs.Count == 0)
            return false;

        // BFS transitive closure over the tiny per-signature equality list.
        var visited = new HashSet<TypeRef> { a };
        var queue = new Queue<TypeRef>();
        queue.Enqueue(a);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            for (int i = 0; i < eqs.Count; i++)
            {
                var (l, r) = eqs[i];
                TypeRef next = default;
                bool matched = false;
                if (cur.Equals(l)) { next = r; matched = true; }
                else if (cur.Equals(r)) { next = l; matched = true; }
                if (!matched) continue;
                if (next.Equals(b)) return true;
                if (visited.Add(next))
                    queue.Enqueue(next);
            }
        }
        return false;
    }

    /// <summary> Finds an associated type (<c>alias</c>) by name on <paramref name="traitHandle"/> or any of its supertraits. </summary>
    internal bool TryFindAssociatedTypeOnTraitHierarchy(SymbolHandle traitHandle, string assocName, out SymbolHandle assocHandle, out SymbolHandle ownerTraitHandle)
    {
        assocHandle = default;
        ownerTraitHandle = default;
        var visited = new HashSet<SymbolHandle>();
        var stack = new Stack<SymbolHandle>();
        stack.Push(UnwrapAlias(traitHandle));
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (!visited.Add(cur)) continue;
            var sym = GetTypeSymbol(cur);
            if (sym is null || sym.TypeKind != TypeKind.Trait) continue;
            var scope = sym.EnclosingScope.GetChildScope(cur);
            if (scope is not null)
            {
                foreach (var (h, s) in scope.Symbols)
                {
                    if (s is AliasSymbol al && string.Equals(al.Name.Text, assocName, StringComparison.Ordinal))
                    {
                        assocHandle = h;
                        ownerTraitHandle = cur;
                        return true;
                    }
                }
            }
            for (int i = 0; i < sym.BaseTypes.Count; i++)
            {
                if (sym.BaseTypes[i].Handle is { } bh)
                    stack.Push(UnwrapAlias(bh));
            }
        }
        return false;
    }

    /// <summary> Pre-sizes expression-type storage to avoid repeated dictionary resize copies. </summary>
    internal void EnsureExpressionTypeCapacity(int estimatedExpressions)
    {
        if (estimatedExpressions > 0)
            expressionTypes.EnsureCapacity(estimatedExpressions);
    }

    /// <summary> Records compile-time boolean value constraints (<c>where N >= 0, ...</c>) for a generic declaration. </summary>
    internal void SetGenericValueConstraints(SymbolHandle owner, List<Expression> constraints)
    {
        if (constraints.Count == 0)
            genericValueConstraints.Remove(owner);
        else
            genericValueConstraints[owner] = constraints;
    }

    /// <summary> Retrieves compile-time value constraints declared on <paramref name="owner"/> across this and referenced contexts. </summary>
    internal IReadOnlyList<Expression> GetGenericValueConstraints(SymbolHandle owner)
    {
        if (owner.ProjectId != ProjectId)
        {
            return TryGetReferencedContext(owner.ProjectId, out var refCtx)
                ? refCtx.GetGenericValueConstraints(owner)
                : [];
        }
        return genericValueConstraints.TryGetValue(owner, out var list) ? list : [];
    }
    private readonly Dictionary<string, Dictionary<SyntaxNode, SymbolHandle>> treeNodeSymbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<Expression, TypeRef>> treeExpressionTypes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<LiteralExpression, ResolvedLiteralInfo>> treeLiteralInfos = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ResolvedTree.MacroInvocationSite>> treeMacroInvocations = new(StringComparer.Ordinal);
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

        if (IsParallelExpressionPass)
        {
            lock (exprStateGate)
            {
                if (!treeMacroInvocations.TryGetValue(targetPath, out var plist))
                {
                    plist = [];
                    treeMacroInvocations[targetPath] = plist;
                }
                if (!plist.Contains(site))
                    plist.Add(site);
            }
            return;
        }

        if (!treeMacroInvocations.TryGetValue(targetPath, out var list))
        {
            list = [];
            treeMacroInvocations[targetPath] = list;
        }
        if (!list.Contains(site))
            list.Add(site);
    }

    /// <summary> Records resolved literal metadata for <paramref name="literal"/> and associates it with the current syntax tree path. </summary>
    public void SetLiteralInfo(LiteralExpression literal, ResolvedLiteralInfo info)
    {
        var path = CurrentTreeFilePath;
        if (IsParallelExpressionPass)
        {
            lock (exprStateGate)
            {
                literalInfos[literal] = info;
                if (path != null)
                {
                    if (!treeLiteralInfos.TryGetValue(path, out var pdict))
                    {
                        pdict = [];
                        treeLiteralInfos[path] = pdict;
                    }
                    pdict[literal] = info;
                }
            }
            return;
        }
        literalInfos[literal] = info;
        if (path != null)
        {
            if (!treeLiteralInfos.TryGetValue(path, out var dict))
            {
                dict = [];
                treeLiteralInfos[path] = dict;
            }
            dict[literal] = info;
        }
    }

    /// <summary> Attempts to retrieve resolved literal metadata for a <see cref="LiteralExpression"/>. </summary>
    public bool TryGetLiteralInfo(LiteralExpression literal, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ResolvedLiteralInfo? info)
    {
        if (IsParallelExpressionPass) { lock (exprStateGate) return literalInfos.TryGetValue(literal, out info); }
        return literalInfos.TryGetValue(literal, out info);
    }

    /// <summary> Stores a folded compile-time <see cref="ConstantValue"/> for <paramref name="expr"/>. </summary>
    public void SetConstantValue(Expression expr, ConstantValue value)
    {
        if (IsParallelExpressionPass) { lock (exprStateGate) constantValues[expr] = value; return; }
        constantValues[expr] = value;
    }

    /// <summary> Attempts to retrieve a folded compile-time <see cref="ConstantValue"/> for <paramref name="expr"/>. </summary>
    public bool TryGetConstantValue(Expression expr, out ConstantValue value)
    {
        if (IsParallelExpressionPass) { lock (exprStateGate) return constantValues.TryGetValue(expr, out value); }
        return constantValues.TryGetValue(expr, out value);
    }
    public IReadOnlyDictionary<Expression, ConstantValue> ConstantValues => constantValues;

    /// <summary> Records the resolved semantic type of <paramref name="expr"/> and tracks it under the current syntax tree path. </summary>
    public void SetExpressionType(Expression expr, TypeRef type)
    {
        var path = CurrentTreeFilePath;
        if (IsParallelExpressionPass)
        {
            lock (exprStateGate)
            {
                expressionTypes[expr] = type;
                if (path != null)
                {
                    if (!treeExpressionTypes.TryGetValue(path, out var pdict))
                    {
                        pdict = [];
                        treeExpressionTypes[path] = pdict;
                    }
                    pdict[expr] = type;
                }
            }
            return;
        }
        expressionTypes[expr] = type;
        if (path != null)
        {
            if (!treeExpressionTypes.TryGetValue(path, out var dict))
            {
                dict = [];
                treeExpressionTypes[path] = dict;
            }
            dict[expr] = type;
        }
    }

    /// <summary> Retrieves the resolved semantic type of <paramref name="expr"/>, or <see langword="null"/> if none is recorded. </summary>
    public TypeRef? GetExpressionType(Expression expr)
    {
        if (IsParallelExpressionPass) { lock (exprStateGate) return expressionTypes.TryGetValue(expr, out var ptype) ? ptype : null; }
        return expressionTypes.TryGetValue(expr, out var type) ? type : null;
    }

    /// <summary> Retrieves the resolved semantic type of <paramref name="expr"/>, returning <see cref="TypeRef.Error"/> if none is recorded. </summary>
    public TypeRef GetRequiredExpressionType(Expression expr)
    {
        if (IsParallelExpressionPass) { lock (exprStateGate) return expressionTypes.TryGetValue(expr, out var ptype) ? ptype : TypeRef.Error; }
        return expressionTypes.TryGetValue(expr, out var type) ? type : TypeRef.Error;
    }

    /// <summary> Stores the constructed <see cref="ControlFlow.ControlFlowGraph"/> for a callable symbol handle. </summary>
    public void SetControlFlowGraph(SymbolHandle handle, ControlFlow.ControlFlowGraph cfg) =>
        controlFlowGraphs[handle] = cfg;

    /// <summary> Attempts to retrieve the <see cref="ControlFlow.ControlFlowGraph"/> associated with <paramref name="handle"/>. </summary>
    public bool TryGetControlFlowGraph(SymbolHandle handle, out ControlFlow.ControlFlowGraph? cfg) =>
        controlFlowGraphs.TryGetValue(handle, out cfg);

    public IReadOnlyDictionary<SymbolHandle, ControlFlow.ControlFlowGraph> ControlFlowGraphs => controlFlowGraphs;

    /// <summary> Gets lowered ownership bodies and their fixed-point initialization facts. </summary>
    public IReadOnlyDictionary<SymbolHandle, OwnershipFacts> OwnershipFacts => ownershipFacts;

    /// <summary> Stores ownership and initialization analysis facts for a callable symbol handle. </summary>
    public void SetOwnershipFacts(SymbolHandle handle, OwnershipFacts facts) => ownershipFacts[handle] = facts;

    /// <summary> Attempts to retrieve ownership and initialization facts for <paramref name="handle"/>. </summary>
    public bool TryGetOwnershipFacts(SymbolHandle handle, out OwnershipFacts? facts) =>
        ownershipFacts.TryGetValue(handle, out facts);

    /// <summary> Evicts all cached per-node and per-callable semantic state belonging to an old function/method body span. </summary>
    internal void ClearCallableBodyState(SymbolHandle callableHandle, SourceText oldSource, TextSpan oldBodySpan, string filePath)
    {
        ResolvedTree.RemoveInSpan(oldSource, oldBodySpan);
        Diagnostics.RemoveInSpan(oldSource, oldBodySpan);
        controlFlowGraphs.Remove(callableHandle);
        ownershipFacts.Remove(callableHandle);

        RemoveExpressionsInSpan(expressionTypes, oldSource, oldBodySpan);
        if (treeExpressionTypes.TryGetValue(filePath, out var perTreeExprs))
            RemoveExpressionsInSpan(perTreeExprs, oldSource, oldBodySpan);

        RemoveNodesInSpan(SyntaxScopes, oldSource, oldBodySpan);
        RemoveNodesInSpan(nodeSyntaxContexts, oldSource, oldBodySpan);
        RemoveExpressionsInSpan(literalInfos, oldSource, oldBodySpan);
        if (treeLiteralInfos.TryGetValue(filePath, out var perTreeLits))
            RemoveExpressionsInSpan(perTreeLits, oldSource, oldBodySpan);
        RemoveExpressionsInSpan(constantValues, oldSource, oldBodySpan);
        if (treeNodeSymbols.TryGetValue(filePath, out var perTreeSyms))
            RemoveNodesInSpan(perTreeSyms, oldSource, oldBodySpan);
    }

    private static void RemoveExpressionsInSpan<TKey, TValue>(Dictionary<TKey, TValue> dict, SourceText source, TextSpan bodySpan)
        where TKey : Expression
    {
        if (dict.Count == 0)
            return;

        List<TKey>? toRemove = null;
        foreach (var key in dict.Keys)
        {
            if (ReferenceEquals(key.GetSource(), source) &&
                key.GetSpan() is { } span &&
                span.Start >= bodySpan.Start &&
                span.End <= bodySpan.End)
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }
        if (toRemove is not null)
        {
            foreach (var key in toRemove)
                dict.Remove(key);
        }
    }

    private static void RemoveNodesInSpan<TKey, TValue>(Dictionary<TKey, TValue> dict, SourceText source, TextSpan bodySpan)
        where TKey : SyntaxNode
    {
        if (dict.Count == 0)
            return;

        List<TKey>? toRemove = null;
        foreach (var key in dict.Keys)
        {
            if (ReferenceEquals(key.GetSource(), source) &&
                key.GetSpan() is { } span &&
                span.Start >= bodySpan.Start &&
                span.End <= bodySpan.End)
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }
        if (toRemove is not null)
        {
            foreach (var key in toRemove)
                dict.Remove(key);
        }
    }

    /// <summary> Associates a syntax node with its macro hygiene <see cref="SyntaxContextId"/>. </summary>
    public void RegisterSyntaxContext(SyntaxNode node, SyntaxContextId syntaxContext) => nodeSyntaxContexts[node] = syntaxContext;

    /// <summary>
    /// Retrieves the <see cref="SyntaxContextId"/> for <paramref name="node"/> or its underlying name token, defaulting to <see cref="SyntaxContextId.Root"/>.
    /// </summary>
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

    /// <summary> Builds a <see cref="SymbolPart"/> from <paramref name="token"/> and <paramref name="arity"/> tagged with its registered syntax context. </summary>
    public SymbolPart GetScopedSymbolPart(Token token, int arity = 0) =>
        new(token, arity, GetSyntaxContext(token));

    /// <summary> Other projects or modules referenced by this compilation unit. </summary>
    public IReadOnlyList<ResolutionContext> ReferencedProjects { get; }

    /// <summary> Compilation options governing recursion limits and diagnostics. </summary>
    public CompilationOptions Options { get; }

    /// <summary> Set to <see langword="true"/> when compilation reaches or instantiates managed runtime types, boxing, or GC refs. </summary>
    public bool UsesManagedRuntime { get; internal set; }

    /// <summary> Callables whose bodies or signatures perform managed allocations, boxing, or managed operations. </summary>
    private readonly HashSet<SymbolHandle> managedCallables = [];

    /// <summary> Records that <paramref name="callableHandle"/> performs managed allocations, boxing, or class operations. </summary>
    internal void MarkCallableUsesManaged(SymbolHandle callableHandle)
    {
        if (callableHandle == default)
            return;
        if (IsParallelExpressionPass) { lock (exprStateGate) managedCallables.Add(callableHandle); return; }
        managedCallables.Add(callableHandle);
    }

    /// <summary> Returns whether <paramref name="callableHandle"/> was recorded as executing managed operations. </summary>
    internal bool DoesCallableUseManaged(SymbolHandle callableHandle)
    {
        if (callableHandle == default)
            return false;
        if (IsParallelExpressionPass) { lock (exprStateGate) return managedCallables.Contains(callableHandle); }
        return managedCallables.Contains(callableHandle);
    }

    /// <summary> Canonical PascalCase module symbol identity for this compilation (internal metadata; not an implicit source qualifier). </summary>
    public string? ModuleName { get; }

    /// <summary> Direct referenced projects exposed in the global namespace (unaliased or explicitly aliased with <c>global</c>). </summary>
    internal IReadOnlyList<ResolutionContext> UnaliasedReferencedProjects => unaliasedReferencedProjects;
    private readonly List<ResolutionContext> unaliasedReferencedProjects = [];
    private readonly List<ResolutionContext> exportedUnaliasedReferencedProjects = [];

    /// <summary> Imported modules grouped by canonical module name (internal metadata; not an implicit source qualifier). </summary>
    public Dictionary<string, List<ModuleSymbol>> ModulesByName { get; } = new(StringComparer.Ordinal);

    /// <summary> Imported modules keyed by explicit compiler reference alias for <c>extern alias</c>. </summary>
    public Dictionary<string, ModuleSymbol> ExternAliasesByName { get; } = new(StringComparer.Ordinal);

    /// <summary> Scoped trait conformances declared within this compilation module. </summary>
    public List<TraitConformance> Conformances { get; } = [];
    private readonly Dictionary<SymbolHandle, List<TraitConformance>> conformancesByTarget = [];
    private int nextConformanceSerial;

    private static int nextProjectId = 1;
    public int ProjectId { get; }

    private readonly Dictionary<int, ResolutionContext> referencedContextsByProjectId = [];
    internal IReadOnlyList<ResolutionContext> AllReferencedProjects => allReferencedProjects;
    private readonly List<ResolutionContext> allReferencedProjects = [];

    private void BuildTransitiveReferencedProjects()
    {
        if (ReferencedProjects.Count == 0)
            return;

        var visited = new HashSet<int> { ProjectId };
        void Visit(ResolutionContext proj)
        {
            if (!visited.Add(proj.ProjectId))
                return;
            allReferencedProjects.Add(proj);
            referencedContextsByProjectId[proj.ProjectId] = proj;
            foreach (var dep in proj.ReferencedProjects)
                Visit(dep);
        }

        foreach (var refProj in ReferencedProjects)
            Visit(refProj);
    }

    /// <summary>
    /// Looks up the transitively referenced <see cref="ResolutionContext"/> matching <paramref name="projectId"/> in O(1).
    /// </summary>
    public bool TryGetReferencedContext(int projectId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ResolutionContext? context) =>
        referencedContextsByProjectId.TryGetValue(projectId, out context);

    /// <summary> Returns <paramref name="symbol"/> (project identity now lives on <see cref="Scope.OwnerContext"/>). </summary>
    private static T TrackSymbol<T>(T symbol) where T : Symbol => symbol;

    /// <summary>Optional opt-in profiler collecting per-pass and sub-stage timings when <see cref="CompilationOptions.Profile"/> is enabled.</summary>
    internal CompilationProfiler? Profiler { get; set; }

    /// <summary>Cached per-file signature and callable body fingerprints for signature-based incremental body re-resolution.</summary>
    internal Dictionary<string, Incremental.FileFingerprint>? FileFingerprints { get; set; }

    /// <summary>Maps eligible callable keys to their live symbol handles for surgical body re-resolution.</summary>
    internal Dictionary<Incremental.CallableBodyKey, SymbolHandle>? CallableBodyHandles { get; set; }

    /// <summary>Module-level attributes collected from <c>[module: ...]</c> lists across all compilation units.</summary>
    internal List<(AttributeApplication Application, Scope Scope)> ModuleAttributes { get; } = [];



    /// <summary>
    /// Initializes a new <see cref="ResolutionContext"/> for resolving a set of syntax trees, optionally seeding state from a <paramref name="baseContext"/> and initializing referenced projects.
    /// </summary>
    /// <param name="syntaxTrees">The syntax trees belonging to this compilation unit.</param>
    /// <param name="resolvedTree">Optional resolved tree for recording AST-to-symbol bindings.</param>
    /// <param name="globalNamespace">Optional root namespace trie node.</param>
    /// <param name="scopes">Optional pre-populated list of lexical scopes.</param>
    /// <param name="referencedProjects">Referenced project contexts providing external modules.</param>
    /// <param name="diagnostics">Diagnostics manager for reporting resolution errors and warnings.</param>
    /// <param name="options">Compilation options controlling module naming, recursion limits, and references.</param>
    /// <param name="discoveredIntrinsics">Optional pre-discovered compiler intrinsics.</param>
    /// <param name="discoveredOperators">Optional pre-discovered operator mappings.</param>
    /// <param name="baseContext">Optional prior context whose symbol tables, modules, and options are cloned/inherited.</param>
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
            TypeSymbols.AddRange(baseContext.TypeSymbols);
            FunctionSymbols.AddRange(baseContext.FunctionSymbols);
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
            UnionVariantSymbols.AddRange(baseContext.UnionVariantSymbols);
            ExtensionSymbols.AddRange(baseContext.ExtensionSymbols);
        }

        ReferencedProjects = referencedProjects ?? baseContext?.ReferencedProjects ?? [];
        ProjectId = baseContext?.ProjectId ?? System.Threading.Interlocked.Increment(ref nextProjectId);
        ModuleName = !string.IsNullOrWhiteSpace(Options.ModuleName)
            ? CompilationOptions.NormalizeModuleIdentifier(Options.ModuleName)
            : baseContext?.ModuleName;

        if (baseContext is not null)
        {
            if (referencedProjects is null)
            {
                unaliasedReferencedProjects.AddRange(baseContext.unaliasedReferencedProjects);
                exportedUnaliasedReferencedProjects.AddRange(baseContext.exportedUnaliasedReferencedProjects);
            }
            foreach (var (k, v) in baseContext.ModulesByName)
                ModulesByName[k] = [.. v];
            foreach (var (k, v) in baseContext.ExternAliasesByName)
                ExternAliasesByName[k] = v;
        }



        ResolvedTree.OnReferenceAdded = (syntax, symbol) =>
        {
            var path = CurrentTreeFilePath;
            if (path != null)
            {
                if (IsParallelExpressionPass)
                {
                    lock (exprStateGate)
                    {
                        if (!treeNodeSymbols.TryGetValue(path, out var pdict))
                        {
                            pdict = [];
                            treeNodeSymbols[path] = pdict;
                        }
                        pdict[syntax] = symbol;
                    }
                    return;
                }
                if (!treeNodeSymbols.TryGetValue(path, out var dict))
                {
                    dict = [];
                    treeNodeSymbols[path] = dict;
                }
                dict[syntax] = symbol;
            }
        };

        if (ReferencedProjects.Count > 0)
        {
            BuildTransitiveReferencedProjects();
            InitializeProjectReferences();
        }
    }

    /// <summary>
    /// Partitions referenced projects into global-visible (<c>global</c> or unaliased) vs. isolated extern aliases,
    /// merges global namespaces, registers module metadata, and inherits derive helper attributes.
    /// </summary>
    private void InitializeProjectReferences()
    {
        for (int i = 0; i < ReferencedProjects.Count; i++)
        {
            var project = ReferencedProjects[i];
            string? aliasSpec = null;
            if (Options.ReferencedAliases is { Count: > 0 } && i < Options.ReferencedAliases.Count &&
                !string.IsNullOrWhiteSpace(Options.ReferencedAliases[i]))
            {
                aliasSpec = Options.ReferencedAliases[i];
            }
            else if (i < Options.ReferencedProjects.Count)
            {
                CompilationOptions.ParseProjectReferenceSpec(Options.ReferencedProjects[i], out aliasSpec, out _);
            }

            bool isExported = Options.ReferencedExports is { Count: > 0 } && i < Options.ReferencedExports.Count && Options.ReferencedExports[i];

            var (includeInGlobal, customAliases) = ParseProjectAliases(aliasSpec);
            if (includeInGlobal)
            {
                if (!unaliasedReferencedProjects.Contains(project))
                    unaliasedReferencedProjects.Add(project);

                if (isExported && !exportedUnaliasedReferencedProjects.Contains(project))
                    exportedUnaliasedReferencedProjects.Add(project);
            }

            if (project.ModuleName is { Length: > 0 } projModName)
            {
                var defaultSym = new ModuleSymbol(GlobalScope, projModName, customAliases.FirstOrDefault(), project);
                if (!ModulesByName.TryGetValue(projModName, out var list))
                {
                    list = [];
                    ModulesByName[projModName] = list;
                }
                list.Add(defaultSym);

                foreach (var customAlias in customAliases)
                {
                    var aliasSym = customAliases.Count == 1
                        ? defaultSym
                        : new ModuleSymbol(GlobalScope, projModName, customAlias, project);
                    ExternAliasesByName[customAlias] = aliasSym;
                }
            }
            else
            {
                foreach (var customAlias in customAliases)
                {
                    var aliasSym = new ModuleSymbol(GlobalScope, customAlias, customAlias, project);
                    ExternAliasesByName[customAlias] = aliasSym;
                }
            }

            foreach (var dh in project.DeriveHelperAttributes)
                DeriveHelperAttributes.Add(dh);
        }

        // Import global symbols and namespaces from direct unaliased references and transitively exported references
        foreach (var visibleMod in GetGlobalModules())
        {
            if (ReferenceEquals(visibleMod, this))
                continue;

            MergeNamespaceTrieFiltered(GlobalNamespace, visibleMod.GlobalNamespace, visibleMod.ProjectId);

            if (!GlobalScope.ImportedScopes.Contains(visibleMod.GlobalScope))
                GlobalScope.ImportedScopes.Add(visibleMod.GlobalScope);

            foreach (var dh in visibleMod.DeriveHelperAttributes)
                DeriveHelperAttributes.Add(dh);
        }
    }

    /// <summary>
    /// Splits a project reference alias specification (e.g. <c>LibOne</c>, <c>global</c>, or <c>global,LibOne</c>)
    /// into whether it contributes to <c>global::</c> and its custom <c>extern alias</c> identifiers.
    /// </summary>
    private static (bool IncludeInGlobal, List<string> CustomAliases) ParseProjectAliases(string? aliasSpec)
    {
        if (string.IsNullOrWhiteSpace(aliasSpec))
            return (true, []);

        bool includeInGlobal = false;
        var customAliases = new List<string>();
        foreach (var raw in aliasSpec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(raw, "global", StringComparison.Ordinal))
                includeInGlobal = true;
            else
                customAliases.Add(raw);
        }

        return (includeInGlobal, customAliases);
    }

    /// <summary> Returns <see langword="true"/> if <paramref name="s"/> represents a type, nested type, generic parameter, or alias symbol. </summary>
    internal static bool IsTypeSymbol(Symbol s) =>
        s is TypeSymbol or GenericParameterSymbol or AliasSymbol;

    /// <summary>
    /// Enumerates this context and global-visible referenced project contexts in breadth-first order without duplicates.
    /// Direct unaliased references are always visited, while deeper dependencies are followed only across <c>Export: true</c> edges.
    /// </summary>
    internal IEnumerable<ResolutionContext> GetGlobalModules()
    {
        var visited = new HashSet<int>();
        var queue = new Queue<ResolutionContext>();
        if (visited.Add(ProjectId))
            queue.Enqueue(this);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            yield return cur;
            var edges = ReferenceEquals(cur, this)
                ? cur.unaliasedReferencedProjects
                : cur.exportedUnaliasedReferencedProjects;

            foreach (var dep in edges)
            {
                if (visited.Add(dep.ProjectId))
                    queue.Enqueue(dep);
            }
        }
    }

    /// <summary> Enumerates this context and all transitively referenced project contexts in breadth-first order without duplicates. </summary>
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

    /// <summary>
    /// Resolves a module scope qualifier token (<c>global</c> or an active <c>extern alias</c>) to matching target module contexts.
    /// </summary>
    /// <param name="qualifier">The qualifier token preceding <c>::</c>.</param>
    /// <param name="scope">The lexical scope where the qualified reference appears.</param>
    /// <param name="isGlobalSelf">Outputs <see langword="true"/> if <paramref name="qualifier"/> is the <c>global</c> keyword.</param>
    /// <returns>The matching <see cref="ResolutionContext"/> instances.</returns>
    internal IReadOnlyList<ResolutionContext> ResolveModuleTargets(Token qualifier, Scope scope, out bool isGlobalSelf)
    {
        if (qualifier.MatchingKind == MatchingKeywordKind.Global)
        {
            isGlobalSelf = true;
            return [.. GetGlobalModules()];
        }

        isGlobalSelf = false;
        if (scope.TryLookupExternAlias(qualifier.Value, out var aliasedModule))
            return [aliasedModule.SourceContext];

        return [];
    }

    /// <summary>
    /// Resolves a module-qualified member path (e.g. <c>Mod::Ns.Member</c>) across matching target modules, reporting ambiguity if multiple modules match.
    /// </summary>
    /// <param name="qualifier">The module qualifier token.</param>
    /// <param name="memberPath">The member path following <c>::</c>.</param>
    /// <param name="scope">The lexical scope of the reference.</param>
    /// <param name="typesOnly">If <see langword="true"/>, restricts terminal matches to type symbols.</param>
    /// <param name="diagnosticSpan">The source span used for ambiguity diagnostics.</param>
    /// <param name="diagnosticSource">The source text used for ambiguity diagnostics.</param>
    /// <param name="reportAmbiguity">Whether to emit an ambiguity diagnostic when multiple modules contain matches.</param>
    /// <param name="isAmbiguousAcrossModules">Outputs <see langword="true"/> if matches were found in more than one target module.</param>
    /// <returns>The resolved symbols from the uniquely matching module, or an empty list on failure or ambiguity.</returns>
    internal IReadOnlyList<SymbolEntry> ResolveScopedSymbols(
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

        List<List<SymbolEntry>> matchingGroups = [];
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
                var candidates = BuildAmbiguityCandidates(this, matchingGroups.Select(static g => g[0].Symbol), includeParamSignature: false);
                Diagnostics.ReportAmbiguousModuleMember(diagnosticSpan, qualifier.Value, memberPath.ToDisplayString(), diagnosticSource, candidates);
            }
            return [];
        }

        return matchingGroups.Count == 1 ? matchingGroups[0] : [];
    }

    /// <summary>
    /// Resolves a module-qualified namespace path (e.g. <c>Mod::A.B</c>) across matching target modules, optionally reporting cross-module ambiguity.
    /// </summary>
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

    /// <summary> Returns <see langword="true"/> if <paramref name="handle"/> (after unwrapping aliases) refers to <c>Layout</c> or <c>Sized</c>. </summary>
    internal bool IsBuiltInLayoutTrait(SymbolHandle handle)
    {
        handle = UnwrapAlias(handle);
        return (DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Layout, out var layoutH) && handle == layoutH) ||
               (DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH) && handle == sizedH);
    }

    /// <summary> Returns the display name of the generic target symbol referenced by <paramref name="targetHandle"/>. </summary>
    internal static string GetTargetDisplayName(ResolutionContext context, SymbolHandle targetHandle) =>
        context.GetSymbol(targetHandle)?.Name.ToString() ?? "generic type";

    /// <summary>
    /// Validates layout bounds (<c>Sized</c>/<c>Unsized</c>), <c>This</c> conformance, lifetime outlives bounds, and trait constraints for concrete or generic type arguments supplied to <paramref name="targetHandle"/>.
    /// </summary>
    /// <param name="targetHandle">The generic type, function, method, or alias being instantiated.</param>
    /// <param name="argSyntaxes">The syntax nodes of the supplied type arguments.</param>
    /// <param name="resolvedArgs">The resolved semantic type arguments.</param>
    /// <param name="scope">The lexical scope at the instantiation site.</param>
    /// <param name="containingFunction">The containing function or method handle, if any.</param>
    /// <param name="reportDiagnostics">Whether to emit diagnostics for violated constraints or inaccessible/ambiguous conformances.</param>
    /// <param name="isConformanceOrConstraintContext">Whether validation occurs inside a conformance or constraint header where generic parameters may defer checks.</param>
    /// <param name="fallbackSyntax">Fallback syntax node used for diagnostics when per-argument syntax is unavailable.</param>
    /// <param name="initialSubst">Optional initial generic parameter substitution map.</param>
    /// <returns><see langword="true"/> if all checked constraints are satisfied; otherwise <see langword="false"/>.</returns>
    internal bool ValidateGenericTypeArgumentConformances(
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
            FunctionSymbol fn => fn.GenericParameters,
            AliasSymbol al => al.GenericParameters,
            _ => []
        };

        if (genericParams.Count == 0)
            return true;

        string? cachedTargetName = null;
        string GetTargetName() => cachedTargetName ??= GetTargetDisplayName(this, targetHandle);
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
        bool allSatisfied = true;

        for (int i = 0; i < count; i++)
        {
            var gp = GetGenericParameterSymbol(genericParams[i]);
            if (gp is null)
                continue;

            if (gp.ParameterKind == GenericParameterKind.Lifetime)
            {
                var argLt = resolvedArgs[i].SpecialType is LifetimeSemanticType lts ? lts.Lifetime : LifetimeRef.None;
                if (argLt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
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

                    if (effLt.Kind is LifetimeKind.Static or LifetimeKind.Param &&
                        !LifetimeOutlives(argLt, effLt))
                    {
                        allSatisfied = false;
                        if (reportDiagnostics)
                        {
                            Diagnostics.ReportLifetimeMismatch(
                                GetArgSpan(i),
                                $"lifetime '{argLt.ToDisplayString(this)}' may not live long enough for required lifetime '{effLt.ToDisplayString(this)}'",
                                $"the parameter '{gp.Name}' of '{GetTargetName()}' requires '{gp.Name} : {effLt.ToDisplayString(this)}'",
                                source: GetArgSource(i));
                        }
                    }
                }
                continue;
            }

            if (gp.ParameterKind != GenericParameterKind.Type)
            {
                string? expectedKindName = gp.ParameterKind switch
                {
                    GenericParameterKind.Integer => "integer",
                    GenericParameterKind.Float => "float",
                    GenericParameterKind.Str => "string",
                    GenericParameterKind.Char => "char",
                    GenericParameterKind.Constant => "constant",
                    _ => null
                };
                if (expectedKindName is not null)
                {
                    var argTypeVal = resolvedArgs[i];
                    if (argTypeVal.IsError || argTypeVal.IsUnresolved || argTypeVal.IsInferred)
                        continue;

                    bool valid = false;
                    if (argTypeVal.IsLiteral && argTypeVal.AsLiteral is { } litVal)
                    {
                        valid = gp.ParameterKind switch
                        {
                            GenericParameterKind.Integer => litVal.LiteralKind == CompileTimeLiteralKind.Int,
                            GenericParameterKind.Float => litVal.LiteralKind == CompileTimeLiteralKind.Float,
                            GenericParameterKind.Str => litVal.LiteralKind == CompileTimeLiteralKind.Str,
                            GenericParameterKind.Char => litVal.LiteralKind == CompileTimeLiteralKind.Char,
                            GenericParameterKind.Constant => true,
                            _ => true
                        };
                    }
                    else if (argTypeVal.Handle is { Kind: SymbolKind.GenericParameter } litArgGpH &&
                             GetGenericParameterSymbol(litArgGpH) is { } litArgGp)
                    {
                        valid = litArgGp.ParameterKind == gp.ParameterKind ||
                                litArgGp.ParameterKind == GenericParameterKind.Any ||
                                (gp.ParameterKind == GenericParameterKind.Constant &&
                                 litArgGp.ParameterKind is GenericParameterKind.Integer or GenericParameterKind.Float or GenericParameterKind.Str or GenericParameterKind.Char or GenericParameterKind.Constant);
                    }

                    if (!valid)
                    {
                        allSatisfied = false;
                        if (reportDiagnostics)
                        {
                            string foundDisp = argTypeVal.IsLiteral && argTypeVal.AsLiteral is { } wl
                                ? wl.RawText ?? argTypeVal.ToDisplayString(this)
                                : argTypeVal.ToDisplayString(this);
                            Diagnostics.ReportInvalidLiteralGenericArgument(
                                GetArgSpan(i),
                                GetTargetName(),
                                gp.Name.ToString(),
                                expectedKindName,
                                foundDisp,
                                GetArgSource(i));
                        }
                    }
                }
                continue;
            }

            var argType = resolvedArgs[i];
            if (argType.IsError || argType.IsUnresolved)
                continue;

            if (ContainsAnyGenericParameter(this, argType, out var anyParamName))
            {
                if (reportDiagnostics)
                {
                    Diagnostics.ReportInvalidAnyGenericParameterUsage(
                        GetArgSpan(i),
                        anyParamName,
                        $"as argument for type generic parameter '{gp.Name}' of '{GetTargetName()}'",
                        GetArgSource(i));
                }
                continue;
            }

            if (gp.RequiresSized(this) && !argType.IsSized(this))
            {
                allSatisfied = false;
                if (reportDiagnostics)
                {
                    Diagnostics.ReportGenericConstraintNotSized(
                        GetArgSpan(i),
                        argType.ToDisplayString(this),
                        gp.Name.ToString(),
                        GetTargetName(),
                        "Sized",
                        GetArgSource(i));
                }
                continue;
            }

            if (gp.RequiresUnsized(this) && !argType.IsKnownUnsized(this))
            {
                allSatisfied = false;
                if (reportDiagnostics)
                {
                    Diagnostics.ReportGenericConstraintNotSized(
                        GetArgSpan(i),
                        argType.ToDisplayString(this),
                        gp.Name.ToString(),
                        GetTargetName(),
                        "!Sized",
                        GetArgSource(i));
                }
                continue;
            }

            if (gp.RequiresUnmanaged(this) &&
                (DeclarationResolutionPass.IsManagedType(this, argType) ||
                 (argType.Handle is { Kind: SymbolKind.GenericParameter } argGpH &&
                  GetGenericParameterSymbol(argGpH) is { } argGp &&
                  !argGp.RequiresUnmanaged(this))))
            {
                allSatisfied = false;
                if (reportDiagnostics)
                {
                    Diagnostics.ReportGenericConstraintTypeCategoryViolation(
                        GetArgSpan(i),
                        argType.ToDisplayString(this),
                        gp.Name.ToString(),
                        GetTargetName(),
                        "!Managed",
                        GetArgSource(i));
                }
                continue;
            }

            if (gp.RequiresStruct(this) && !DeclarationResolutionPass.IsStructTypeArgument(this, argType))
            {
                allSatisfied = false;
                if (reportDiagnostics)
                {
                    Diagnostics.ReportGenericConstraintTypeCategoryViolation(
                        GetArgSpan(i),
                        argType.ToDisplayString(this),
                        gp.Name.ToString(),
                        GetTargetName(),
                        KnownIntrinsics.Struct,
                        GetArgSource(i));
                }
                continue;
            }

            if (gp.RequiresManaged(this))
            {
                if (DeclarationResolutionPass.ContainsManagedReference(this, argType))
                {
                    allSatisfied = false;
                    if (reportDiagnostics)
                    {
                        Diagnostics.ReportByRefTypeCannotBeStoredInField(
                            GetArgSpan(i),
                            argType.ToDisplayString(this),
                            $"in 'Managed'-constrained generic argument '{gp.Name}' of '{GetTargetName()}'",
                            GetArgSource(i));
                    }
                    continue;
                }

                if (!DeclarationResolutionPass.IsManagedType(this, argType))
                {
                    allSatisfied = false;
                    if (reportDiagnostics)
                    {
                        Diagnostics.ReportGenericConstraintTypeCategoryViolation(
                            GetArgSpan(i),
                            argType.ToDisplayString(this),
                            gp.Name.ToString(),
                            GetTargetName(),
                            KnownIntrinsics.Managed,
                            GetArgSource(i));
                    }
                    continue;
                }
            }

            if (gp.RequiresClass(this) && !DeclarationResolutionPass.IsClassTypeArgument(this, argType))
            {
                allSatisfied = false;
                if (reportDiagnostics)
                {
                    Diagnostics.ReportGenericConstraintTypeCategoryViolation(
                        GetArgSpan(i),
                        argType.ToDisplayString(this),
                        gp.Name.ToString(),
                        GetTargetName(),
                        KnownIntrinsics.Class,
                        GetArgSource(i));
                }
                continue;
            }

            // Check explicit negative bounds (!Trait) for non-intrinsic traits.
            bool negFailed = false;
            foreach (var tb in gp.TraitBounds)
            {
                if (tb.Polarity != EishoCodec.TraitBoundPolarity.Negative || tb.Trait.Handle is not { } negH)
                    continue;
                var unwrappedNeg = UnwrapAlias(negH);
                if (DiscoveredIntrinsics.TryGetKind(unwrappedNeg, out var nk) && nk is IntrinsicTypeKind.Sized or IntrinsicTypeKind.Managed)
                    continue;

                var solver = new Inference.TraitSolver(this);
                var negStatus = solver.ProveNegative(argType, unwrappedNeg);
                bool provenNegative = negStatus == Inference.TraitSolveStatus.Satisfied;
                if (negStatus == Inference.TraitSolveStatus.RecursionLimit && reportDiagnostics)
                {
                    Diagnostics.ReportTraitSolverRecursionLimit(
                        GetArgSpan(i),
                        $"{argType.ToDisplayString(this)} : !{tb.Trait.ToDisplayString(this)}",
                        GetArgSource(i));
                }

                if (!provenNegative)
                {
                    allSatisfied = false;
                    negFailed = true;
                    if (reportDiagnostics)
                    {
                        Diagnostics.ReportGenericConstraintTypeCategoryViolation(
                            GetArgSpan(i),
                            argType.ToDisplayString(this),
                            gp.Name.ToString(),
                            GetTargetName(),
                            $"!{tb.Trait.ToDisplayString(this)}",
                            GetArgSource(i));
                    }
                }
            }
            if (negFailed)
                continue;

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

                if (!TypeOutlives(argType, effLt))
                {
                    allSatisfied = false;
                    if (reportDiagnostics)
                    {
                        Diagnostics.ReportLifetimeMismatch(
                            GetArgSpan(i),
                            $"type '{argType.ToDisplayString(this)}' may not live long enough for required lifetime '{effLt.ToDisplayString(this)}'",
                            $"the parameter '{gp.Name}' of '{GetTargetName()}' requires '{gp.Name} : {effLt.ToDisplayString(this)}'",
                            source: GetArgSource(i));
                    }
                }
            }

            foreach (var constraint in gp.Constraints)
            {
                if (constraint.IsError || constraint.IsUnresolved)
                    continue;

                if (constraint.Handle is { } ch && IsBuiltInLayoutTrait(ch))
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
                        if (reportDiagnostics && check.Conformance is not null && GetArgSite(i) is { } siteNode)
                            ResolvedTree.AddConformance(siteNode, check.Conformance);
                        break;

                    case GenericConstraintCheckStatus.Inaccessible:
                        allSatisfied = false;
                        if (reportDiagnostics)
                        {
                            Diagnostics.ReportInaccessibleTraitConformance(
                                GetArgSpan(i),
                                TypeRef.UnwrapConformance(argType).ToDisplayString(this),
                                check.Conformance!.TraitType.ToDisplayString(this),
                                check.Conformance.Accessibility.ToString().ToLowerInvariant(),
                                GetArgSource(i));
                        }
                        break;

                    case GenericConstraintCheckStatus.Ambiguous:
                        allSatisfied = false;
                        if (reportDiagnostics)
                        {
                            var mods = check.AmbiguousCandidates!.Select(c => c.ModuleName).Distinct().ToList();
                            Diagnostics.ReportAmbiguousTraitConformance(
                                GetArgSpan(i),
                                TypeRef.UnwrapConformance(argType).ToDisplayString(this),
                                effectiveConstraint.ToDisplayString(this),
                                mods,
                                GetArgSource(i));
                        }
                        break;

                    case GenericConstraintCheckStatus.AmbiguousModule:
                        allSatisfied = false;
                        if (reportDiagnostics)
                        {
                            Diagnostics.ReportAmbiguousModuleMember(
                                GetArgSpan(i),
                                check.AmbiguousModuleName!,
                                effectiveConstraint.ToDisplayString(this),
                                GetArgSource(i));
                        }
                        break;

                    case GenericConstraintCheckStatus.Unsatisfied:
                        allSatisfied = false;
                        if (reportDiagnostics)
                        {
                            Diagnostics.ReportGenericConstraintViolation(
                                GetArgSpan(i),
                                TypeRef.UnwrapConformance(argType).ToDisplayString(this),
                                gp.Name.Text,
                                GetTargetName(),
                                effectiveConstraint.ToDisplayString(this),
                                GetArgSource(i));
                        }
                        break;
                }
            }
        }
        if (reportDiagnostics)
        {
            ValidateGenericValueConstraints(targetHandle, genericParams, argSyntaxes, resolvedArgs, scope, fallbackSyntax);
            var typeEqs = GetGenericTypeEqualityConstraints(targetHandle);
            for (int i = 0; i < typeEqs.Count; i++)
            {
                var (rawL, rawR) = typeEqs[i];
                var l = genericArgSubst.Count > 0 ? rawL.Substitute(genericArgSubst, context: this) : rawL;
                var r = genericArgSubst.Count > 0 ? rawR.Substitute(genericArgSubst, context: this) : rawR;
                if (l.SpecialType is ProjectionSemanticType pl && TryNormalizeAssociatedTypeProjection(pl, out var nl))
                    l = nl;
                if (r.SpecialType is ProjectionSemanticType pr && TryNormalizeAssociatedTypeProjection(pr, out var nr))
                    r = nr;
                if (!l.IsError && !r.IsError && !l.IsUnresolved && !r.IsUnresolved && !AreTypesEqualWithActiveAssumptions(l, r))
                {
                    allSatisfied = false;
                    Diagnostics.ReportTypeEqualityConstraintViolated(
                        fallbackSyntax?.GetSpan() ?? GetArgSpan(0),
                        l.ToDisplayString(this),
                        r.ToDisplayString(this),
                        fallbackSyntax?.GetSource() ?? GetArgSource(0));
                }
            }
        }

        return allSatisfied;
    }

    /// <summary> Evaluates <c>where</c> value constraints (e.g. <c>where N >= 0, D >= 1</c>) on a generic instantiation. </summary>
    internal bool ValidateGenericValueConstraints(
        SymbolHandle targetHandle,
        IReadOnlyList<SymbolHandle> genericParams,
        IReadOnlyList<TypeSyntax> argSyntaxes,
        IReadOnlyList<TypeRef> resolvedArgs,
        Scope scope,
        SyntaxNode? fallbackSyntax = null)
    {
        var constraints = GetGenericValueConstraints(targetHandle);
        if (constraints.Count == 0)
            return true;

        var paramValues = new Dictionary<SymbolHandle, ConstantValue>();
        int count = Math.Min(genericParams.Count, resolvedArgs.Count);
        for (int i = 0; i < count; i++)
        {
            var gp = GetGenericParameterSymbol(genericParams[i]);
            if (gp is null || gp.ParameterKind is GenericParameterKind.Type or GenericParameterKind.Lifetime)
                continue;
            if (TryTypeRefToConstantValue(resolvedArgs[i], out var cv))
                paramValues[genericParams[i]] = cv;
        }

        return ValidateValueConstraintsAgainstMap(targetHandle, constraints, paramValues, scope, argSyntaxes, fallbackSyntax);
    }

    internal bool ValidateValueConstraintsAgainstMap(
        SymbolHandle targetHandle,
        IReadOnlyList<Expression> constraints,
        IReadOnlyDictionary<SymbolHandle, ConstantValue> paramValues,
        Scope scope,
        IReadOnlyList<TypeSyntax> argSyntaxes,
        SyntaxNode? fallbackSyntax = null)
    {
        string? cachedTargetName = null;
        string GetTargetName() => cachedTargetName ??= GetTargetDisplayName(this, targetHandle);
        bool ok = true;
        foreach (var expr in constraints)
        {
            var result = Passes.ConstantFoldingPass.EvaluateWithoutTypes(expr, scope, this, paramValues: paramValues);
            if (result.Kind == ConstantValueKind.Bool && !result.AsBool)
            {
                ok = false;
                IReadOnlyList<SymbolHandle> genericParams = GetSymbol(targetHandle) switch
                {
                    TypeSymbol ts => ts.GenericParameters,
                    FunctionSymbol fn => fn.GenericParameters,
                    AliasSymbol al => al.GenericParameters,
                    _ => []
                };
                var referencedParamIndices = new List<int>();
                CollectReferencedGenericParamIndices(expr, genericParams, referencedParamIndices);

                SyntaxNode site = fallbackSyntax ?? expr;
                if (fallbackSyntax is null)
                {
                    if (referencedParamIndices.Count > 0 && referencedParamIndices[0] < argSyntaxes.Count)
                        site = argSyntaxes[referencedParamIndices[0]];
                    else if (argSyntaxes.Count > 1)
                        site = argSyntaxes[1];
                    else if (argSyntaxes.Count > 0)
                        site = argSyntaxes[0];
                }

                string foundDesc;
                if (referencedParamIndices.Count == 1 &&
                    referencedParamIndices[0] < genericParams.Count &&
                    paramValues.TryGetValue(genericParams[referencedParamIndices[0]], out var singleVal))
                {
                    foundDesc = FormatConstantValueForDiagnostic(singleVal);
                }
                else if (paramValues.Count == 1)
                {
                    foundDesc = FormatConstantValueForDiagnostic(paramValues.Values.First());
                }
                else
                {
                    foundDesc = string.Join(", ", paramValues.Select(kv => $"{GetGenericParameterSymbol(kv.Key)?.Name.Text ?? "?"}={FormatConstantValueForDiagnostic(kv.Value)}"));
                }

                string constraintText = expr.GetSource() is { } cs && expr.GetSpan() is { } csp
                    ? cs.ToString(csp).Trim()
                    : (expr.ToString() ?? "");
                Diagnostics.ReportGenericValueConstraintViolated(
                    site.GetSpan() ?? expr.GetSpan() ?? default,
                    GetTargetName(),
                    constraintText,
                    foundDesc,
                    site.GetSource());
            }
        }
        return ok;
    }

    private void CollectReferencedGenericParamIndices(
        Expression expr,
        IReadOnlyList<SymbolHandle> genericParams,
        List<int> result)
    {
        if (expr is NamedExpression named)
        {
            if (ResolvedTree.TryGetReference(named, out var h))
            {
                for (int i = 0; i < genericParams.Count; i++)
                {
                    if (genericParams[i] == h && !result.Contains(i))
                    {
                        result.Add(i);
                        return;
                    }
                }
            }
            for (int i = 0; i < genericParams.Count; i++)
            {
                if (GetGenericParameterSymbol(genericParams[i]) is { } gp &&
                    gp.Name.Text == named.Identifier.Value &&
                    !result.Contains(i))
                {
                    result.Add(i);
                    return;
                }
            }
            return;
        }
        foreach (var (_, child) in SyntaxSpan.GetChildren(expr))
        {
            if (child is Expression childExpr)
                CollectReferencedGenericParamIndices(childExpr, genericParams, result);
        }
    }

    private static string FormatConstantValueForDiagnostic(ConstantValue cv) => cv.Kind switch
    {
        ConstantValueKind.Int => cv.AsInt.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ConstantValueKind.Float => cv.AsFloat.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ConstantValueKind.Bool => cv.AsBool ? "true" : "false",
        ConstantValueKind.Str => $"\"{cv.AsStr}\"",
        ConstantValueKind.Char => $"'{(char)cv.AsChar}'",
        _ => "?"
    };

    private static bool TryTypeRefToConstantValue(TypeRef tr, out ConstantValue cv)
    {
        cv = ConstantValue.None;
        if (!tr.IsLiteral || tr.AsLiteral is not { } lit || string.IsNullOrEmpty(lit.RawText))
            return false;

        switch (lit.LiteralKind)
        {
            case CompileTimeLiteralKind.Int:
                if (System.Numerics.BigInteger.TryParse(lit.RawText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var bi))
                {
                    cv = ConstantValue.FromInt(bi);
                    return true;
                }
                return false;
            case CompileTimeLiteralKind.Float:
                if (double.TryParse(lit.RawText, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
                {
                    cv = ConstantValue.FromFloat(d);
                    return true;
                }
                return false;
            case CompileTimeLiteralKind.Bool:
                cv = ConstantValue.FromBool(lit.RawText == "true");
                return true;
            case CompileTimeLiteralKind.Str:
                cv = ConstantValue.FromStr(lit.RawText);
                return true;
            case CompileTimeLiteralKind.Char when lit.RawText.Length > 0:
                cv = ConstantValue.FromChar(lit.RawText[0]);
                return true;
            default:
                return false;
        }
    }

    /// <summary> Returns <see langword="true"/> if <paramref name="node"/> or any descendant namespace contains a symbol owned by <paramref name="projectId"/>. </summary>
    internal static bool HasOwnedSymbolsInSubtree(NamespaceTrieNode node, int projectId)
    {
        foreach (var entry in node.Symbols)
        {
            if (entry.Handle.ProjectId == projectId)
                return true;
        }
        foreach (var child in node.Next.Values)
        {
            if (HasOwnedSymbolsInSubtree(child, projectId))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves <paramref name="path"/> starting from <paramref name="targetMod"/>'s own root scope or namespace trie, filtering strictly to symbols owned by that module.
    /// </summary>
    private static List<SymbolEntry> ResolveInModuleRoot(ResolutionContext targetMod, SymbolName path, bool typesOnly)
    {
        int projectId = targetMod.ProjectId;

        // 1. Check module's own root GlobalScope (filtered strictly to targetMod.ProjectId so external imports are bypassed!)
        var rootMatches = new List<SymbolEntry>();
        foreach (var entry in targetMod.GlobalScope.GetLocalSymbols(path[0]))
        {
            if (entry.Handle.ProjectId == projectId && (path.Count > 1 || !typesOnly || IsTypeSymbol(entry.Symbol)))
                rootMatches.Add(entry);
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

            var nsMatches = new List<SymbolEntry>();
            foreach (var entry in nsNode.GetSymbols(part))
            {
                if (entry.Handle.ProjectId == projectId && (index < path.Count - 1 || !typesOnly || IsTypeSymbol(entry.Symbol)))
                    nsMatches.Add(entry);
            }

            if (nsMatches.Count == 0)
                return [];

            if (index == path.Count - 1)
                return nsMatches;

            return TraverseNestedTypesInModule(targetMod, nsMatches[0], path, index + 1, typesOnly);
        }

        return [];
    }

    /// <summary>
    /// Traverses nested type child scopes inside <paramref name="targetMod"/> starting at <paramref name="startIndex"/> of <paramref name="path"/>.
    /// </summary>
    private static List<SymbolEntry> TraverseNestedTypesInModule(
        ResolutionContext targetMod,
        SymbolEntry current,
        SymbolName path,
        int startIndex,
        bool typesOnly)
    {
        var matches = new List<SymbolEntry> { current };
        int projectId = targetMod.ProjectId;
        var currScope = targetMod.GlobalScope;

        for (int i = startIndex; i < path.Count; i++)
        {
            var entry = matches[0];
            var child = currScope.GetChildScope(entry.Handle) ?? entry.Symbol.EnclosingScope?.GetChildScope(entry.Handle);
            if (child is null)
                return [];

            currScope = child;
            matches.Clear();
            bool isLast = i == path.Count - 1;
            foreach (var s in currScope.GetLocalSymbols(path[i]))
            {
                if (s.Handle.ProjectId == projectId && (!isLast || !typesOnly || IsTypeSymbol(s.Symbol)))
                    matches.Add(s);
            }
            if (matches.Count == 0)
                return [];
        }

        return matches;
    }

    /// <summary> Recursively merges symbols owned by <paramref name="ownerProjectId"/> and non-empty child namespaces from <paramref name="source"/> into <paramref name="target"/>. </summary>
    private static void MergeNamespaceTrieFiltered(NamespaceTrieNode target, NamespaceTrieNode source, int ownerProjectId)
    {
        foreach (var entry in source.Symbols)
        {
            if (entry.Handle.ProjectId == ownerProjectId)
                target.RegisterSymbol(entry.Handle, entry.Symbol);
        }

        foreach (var (key, value) in source.Next)
        {
            if (!HasOwnedSymbolsInSubtree(value, ownerProjectId))
                continue;

            if (!target.Next.TryGetValue(key, out var existing))
            {
                existing = new NamespaceTrieNode { Name = key, Parent = target };
                target.Next[key] = existing;
            }

            MergeNamespaceTrieFiltered(existing, value, ownerProjectId);
        }
    }

    /// <summary> Extracts the source file path from <paramref name="symbol"/>'s declaring syntax node, or <see langword="null"/> if unavailable. </summary>
    internal static string? GetSymbolSourceFilePath(Symbol symbol) => symbol switch
    {
        TypeSymbol t => t.Syntax?.GetSource()?.FilePath,
        FunctionSymbol f => f.Syntax?.GetSource()?.FilePath,
        GlobalVariableSymbol g => g.Syntax?.GetSource()?.FilePath,
        ConstantSymbol c => c.Syntax?.GetSource()?.FilePath,
        LocalVariableSymbol l => l.Syntax?.GetSource()?.FilePath,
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
        if (tree.FilePath is not { } treePath)
        {
            var anonNodes = new Dictionary<SyntaxNode, SymbolHandle>();
            foreach (var (node, handle) in ResolvedTree.References)
            {
                if (SyntaxTrees.Count == 1 || ReferenceEquals(node.GetSource(), tree.SourceText))
                    anonNodes[node] = handle;
            }
            var anonExprs = new Dictionary<Expression, TypeRef>();
            foreach (var (expr, type) in expressionTypes)
            {
                if (SyntaxTrees.Count == 1 || ReferenceEquals(expr.GetSource(), tree.SourceText))
                    anonExprs[expr] = type;
            }
            var anonLits = new Dictionary<LiteralExpression, ResolvedLiteralInfo>();
            foreach (var (lit, info) in literalInfos)
            {
                if (SyntaxTrees.Count == 1 || ReferenceEquals(lit.GetSource(), tree.SourceText))
                    anonLits[lit] = info;
            }
            var anonCfgs = new Dictionary<SymbolHandle, ControlFlow.ControlFlowGraph>(controlFlowGraphs);
            return (anonNodes, anonExprs, anonLits, anonCfgs, []);
        }

        var nodeSymbols = treeNodeSymbols.TryGetValue(treePath, out var nodes)
            ? new Dictionary<SyntaxNode, SymbolHandle>(nodes)
            : [];
        var exprTypes = treeExpressionTypes.TryGetValue(treePath, out var exprs)
            ? new Dictionary<Expression, TypeRef>(exprs)
            : [];
        var literals = treeLiteralInfos.TryGetValue(treePath, out var lits)
            ? new Dictionary<LiteralExpression, ResolvedLiteralInfo>(lits)
            : [];
        var macroInvocations = treeMacroInvocations.TryGetValue(treePath, out var macros)
            ? new List<ResolvedTree.MacroInvocationSite>(macros)
            : [];
        var cfgs = new Dictionary<SymbolHandle, ControlFlow.ControlFlowGraph>();

        var treeHandles = new HashSet<SymbolHandle>(GetTreeSymbols(treePath));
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
        if (model.SyntaxTree.FilePath is not { } path)
            return;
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
            if (model.ArrowOperatorReferences.TryGetValue(ma, out _))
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

    /// <summary> Looks up an existing child namespace node for <paramref name="ns"/> under <paramref name="trieNode"/>, or creates and registers a new one. </summary>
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

    /// <summary>
    /// Formats the fully qualified dot-separated display name for <paramref name="sym"/>, optionally prefixed with its defining module name.
    /// </summary>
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

        if (sym is TypeSymbol typeSym)
        {
            if (typeSym.Parent is { } parentH && context is not null)
                return $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{typeSym.Name.Text}";
            return FormatNamespaceQualifiedMember(typeSym.ContainingNamespace, typeSym.Name.Text, typeSym, context, includeModule);
        }

        if (sym is FunctionSymbol fn)
        {
            if (fn.Parent is { } parentH && context is not null)
                return $"{GetQualifiedSymbolName(parentH, context, includeModule)}.{fn.Name.Text}";
            return FormatNamespaceQualifiedMember(fn.ContainingNamespace, fn.Name.Text, fn, context, includeModule);
        }

        if (sym is ExtensionSymbol ext)
            return ext.TargetTypeRef.ToQualifiedString(context, includeModule);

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

        if (sym is UnionVariantSymbol uv)
        {
            if (uv.ContainingType != default && context is not null)
                return $"{GetQualifiedSymbolName(uv.ContainingType, context, includeModule)}.{uv.Name.Text}";
            return uv.Name.Text;
        }

        if (sym is GlobalVariableSymbol g)
            return FormatNamespaceQualifiedMember(g.ContainingNamespace, g.Name.Text, g, context, includeModule);

        if (sym is ConstantSymbol c)
        {
            if (c.Parent != default && context is not null)
                return $"{GetQualifiedSymbolName(c.Parent, context, includeModule)}.{c.Name.Text}";
            return FormatNamespaceQualifiedMember(c.ContainingNamespace, c.Name.Text, c, context, includeModule);
        }

        return sym.Name.Text;
    }

    /// <summary> Formats a concise display name for the symbol referenced by <paramref name="handle"/> relative to <paramref name="scope"/>. </summary>
    public static string GetLabelSymbolName(SymbolHandle handle, ResolutionContext? context, Scope? scope)
    {
        if (context is null)
            return handle.ToString() ?? string.Empty;

        var sym = (Symbol?)context.GetTypeSymbol(handle) ??
                  (Symbol?)context.GetAliasSymbol(handle) ??
                  (Symbol?)context.GetGenericParameterSymbol(handle) ??
                  context.GetSymbol(handle);

        if (sym is null)
            return handle.ToString() ?? string.Empty;

        return GetLabelSymbolName(sym, context, scope);
    }

    /// <summary> Formats a concise display name for <paramref name="sym"/>, omitting namespace prefixes when already imported into <paramref name="scope"/>. </summary>
    public static string GetLabelSymbolName(Symbol sym, ResolutionContext? context, Scope? scope)
    {
        if (sym is AliasSymbol alias)
            return alias.Name.Text;

        if (sym is GenericParameterSymbol gp)
            return gp.Name.Text;

        if (sym is TypeSymbol typeSym)
        {
            if (typeSym.Parent is { } parentH && context is not null)
                return $"{GetLabelSymbolName(parentH, context, scope)}.{typeSym.Name.Text}";
            if (typeSym.ContainingNamespace == null || typeSym.ContainingNamespace == context?.GlobalNamespace || typeSym.ContainingNamespace.Parent == null)
                return typeSym.Name.Text;

            if (scope != null && IsNamespaceImported(scope, typeSym.ContainingNamespace))
                return typeSym.Name.Text;

            var ns = GetNamespacePath(typeSym.ContainingNamespace, context?.GlobalNamespace);
            return !string.IsNullOrEmpty(ns) ? $"{ns}.{typeSym.Name.Text}" : typeSym.Name.Text;
        }

        if (sym is FunctionSymbol fn)
        {
            if (fn.ContainingNamespace == null || fn.ContainingNamespace == context?.GlobalNamespace || fn.ContainingNamespace.Parent == null)
                return fn.Name.Text;

            if (scope != null && IsNamespaceImported(scope, fn.ContainingNamespace))
                return fn.Name.Text;

            var ns = GetNamespacePath(fn.ContainingNamespace, context?.GlobalNamespace);
            return !string.IsNullOrEmpty(ns) ? $"{ns}.{fn.Name.Text}" : fn.Name.Text;
        }

        return sym.Name.Text;
    }

    /// <summary>Tracks a non-global <c>using</c> directive for unnecessary-using hint analysis (<c>MH4004</c>).</summary>
    internal sealed record UsingDirectiveRecord(UsingDirective Syntax, Scope Scope, NamespaceTrieNode? Namespace, bool IsDuplicate);

    /// <summary>All non-global <c>using</c> directives discovered in source files during this compilation.</summary>
    internal List<UsingDirectiveRecord> RecordedUsings { get; } = [];

    private readonly HashSet<(Scope Scope, NamespaceTrieNode Namespace)> usedUsingNamespaces = [];

    /// <summary>Records that a name lookup resolved a symbol or child namespace via <paramref name="ns"/> in <paramref name="scope"/>.</summary>
    internal void MarkUsingNamespaceUsed(Scope scope, NamespaceTrieNode ns)
    {
        lock (usedUsingNamespaces)
        {
            usedUsingNamespaces.Add((scope, ns));
        }
    }

    /// <summary>Returns whether any name lookup resolved via <paramref name="ns"/> in <paramref name="scope"/>.</summary>
    internal bool WasUsingNamespaceUsed(Scope scope, NamespaceTrieNode ns)
    {
        lock (usedUsingNamespaces)
        {
            return usedUsingNamespaces.Contains((scope, ns));
        }
    }

    /// <summary> Returns <see langword="true"/> if <paramref name="targetNs"/> is imported via a <c>using</c> directive or enclosing namespace in <paramref name="scope"/> or any ancestor scope. </summary>
    public static bool IsNamespaceImported(Scope scope, NamespaceTrieNode targetNs)
    {
        if (targetNs.Parent == null)
            return true;

        for (var current = scope; current != null; current = current.Parent)
        {
            foreach (var encNs in current.EnclosingNamespaces)
            {
                if (encNs == targetNs || (encNs.Parent != null && encNs.Name.Text == targetNs.Name.Text))
                    return true;
            }
            foreach (var usingNs in current.UsingNamespaces)
            {
                if (usingNs == targetNs || (usingNs.Parent != null && usingNs.Name.Text == targetNs.Name.Text))
                    return true;
            }
        }
        return false;
    }

    /// <summary> Returns <see langword="true"/> if a namespace named <paramref name="nsName"/> is imported via <c>using</c> or enclosing namespace in <paramref name="scope"/> or any ancestor scope. </summary>
    public static bool IsNamespaceImported(Scope scope, string nsName)
    {
        for (var current = scope; current != null; current = current.Parent)
        {
            foreach (var encNs in current.EnclosingNamespaces)
            {
                if (encNs.Parent != null && encNs.Name.Text == nsName)
                    return true;
            }
            foreach (var usingNs in current.UsingNamespaces)
            {
                if (usingNs.Parent != null && usingNs.Name.Text == nsName)
                    return true;
            }
        }
        return false;
    }

    /// <summary> Builds the dot-separated namespace path from <paramref name="globalNs"/> down to <paramref name="node"/>. </summary>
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



    /// <summary> Converts a <see cref="NamedSyntax"/> node into a <see cref="SymbolName"/> preserving each segment's registered hygiene context. </summary>
    public SymbolName GetScopedSymbolName(NamedSyntax name) => name switch
    {
        SimpleName simpleName => new SymbolName(new SymbolPart(simpleName.Name, 0, GetSyntaxContext(simpleName))),
        GenericName genericName => new SymbolName(new SymbolPart(genericName.Name, genericName.GenericParameters.Count, GetSyntaxContext(genericName))),
        QualifiedName qualifiedName => GetScopedQualifiedName(qualifiedName),
        ScopeQualifiedName scopeQualifiedName => GetScopedSymbolName(scopeQualifiedName.MemberName),
        TupleName tupleName => new SymbolName(new SymbolPart(string.Empty, 0, GetSyntaxContext(tupleName))),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    /// <summary> Converts a <see cref="QualifiedName"/> into a <see cref="SymbolName"/> with per-part syntax contexts. </summary>
    private SymbolName GetScopedQualifiedName(QualifiedName qualifiedName)
    {
        var parts = new SymbolPart[qualifiedName.Parts.Count];
        for (int i = 0; i < parts.Length; i++)
            parts[i] = GetSymbolPart(qualifiedName.Parts[i], GetSyntaxContext(qualifiedName.Parts[i]));
        return new SymbolName(parts);
    }

    /// <summary> Converts a <see cref="NamedSyntax"/> node into a <see cref="SymbolName"/> tagged with a uniform <paramref name="syntaxContext"/>. </summary>
    public static SymbolName GetSymbolName(NamedSyntax name, SyntaxContextId syntaxContext = default) => name switch
    {
        SimpleName simpleName => new SymbolName(new SymbolPart(simpleName.Name, 0, syntaxContext)),
        GenericName genericName => new SymbolName(new SymbolPart(genericName.Name, genericName.GenericParameters.Count, syntaxContext)),
        QualifiedName qualifiedName => GetQualifiedName(qualifiedName, syntaxContext),
        ScopeQualifiedName scopeQualifiedName => GetSymbolName(scopeQualifiedName.MemberName, syntaxContext),
        TupleName => new SymbolName(new SymbolPart(string.Empty, 0, syntaxContext)),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    /// <summary> Converts a single non-qualified <see cref="NamedSyntax"/> component into a <see cref="SymbolPart"/>. </summary>
    private static SymbolPart GetSymbolPart(NamedSyntax name, SyntaxContextId syntaxContext = default) => name switch
    {
        SimpleName simpleName => new SymbolPart(simpleName.Name, 0, syntaxContext),
        GenericName genericName => new SymbolPart(genericName.Name, genericName.GenericParameters.Count, syntaxContext),
        TupleName => new SymbolPart(string.Empty, 0, syntaxContext),
        _ => throw new ArgumentOutOfRangeException(nameof(name))
    };

    /// <summary> Converts a <see cref="QualifiedName"/> into a <see cref="SymbolName"/> tagged with a uniform <paramref name="syntaxContext"/>. </summary>
    private static SymbolName GetQualifiedName(QualifiedName qualifiedName, SyntaxContextId syntaxContext = default)
    {
        var parts = new SymbolPart[qualifiedName.Parts.Count];

        for (int i = 0; i < parts.Length; i++)
            parts[i] = GetSymbolPart(qualifiedName.Parts[i], syntaxContext);

        return new SymbolName(parts);
    }

    /// <summary> Extracts a <see cref="SymbolName"/> from a <see cref="TypeSyntax"/> node while preserving per-part macro hygiene contexts. </summary>
    public SymbolName GetScopedSymbolName(TypeSyntax typeSyntax) => typeSyntax switch
    {
        SimpleType simple => new SymbolName(new SymbolPart(simple.Name, 0, GetSyntaxContext(simple))),
        SelfType selfType => new SymbolName(new SymbolPart(selfType.Keyword, 0, GetSyntaxContext(selfType))),
        GenericType generic => new SymbolName(new SymbolPart(generic.Name, CountPositionalGenericArgs(generic.GenericArguments), GetSyntaxContext(generic))),
        ScopeQualifiedType scopeQualified => GetScopedSymbolName(scopeQualified.MemberType),
        _ => GetScopedSymbolNameSlow(typeSyntax)
    };

    private SymbolName GetScopedSymbolNameSlow(TypeSyntax typeSyntax)
    {
        var parts = new List<SymbolPart>(4);
        AddScopedTypeNameParts(typeSyntax, parts);
        return new SymbolName([.. parts]);
    }

    /// <summary> Recursively appends <see cref="SymbolPart"/> segments from <paramref name="type"/> into <paramref name="parts"/> with per-node syntax contexts. </summary>
    private void AddScopedTypeNameParts(TypeSyntax type, List<SymbolPart> parts)
    {
        switch (type)
        {
            case SimpleType simple:
                parts.Add(new SymbolPart(simple.Name, 0, GetSyntaxContext(simple)));
                break;

            case SelfType selfType:
                parts.Add(new SymbolPart(selfType.Keyword, 0, GetSyntaxContext(selfType)));
                break;

            case GenericType generic:
                parts.Add(new SymbolPart(generic.Name, CountPositionalGenericArgs(generic.GenericArguments), GetSyntaxContext(generic)));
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

            case NamedExpressionGenericArgument named:
                parts.Add(GetScopedSymbolPart(named.Expression.Identifier));
                break;

            default:
                AddTypeNameParts(type, parts);
                break;
        }
    }

    private static int CountPositionalGenericArgs(SeparatedSyntaxList<TypeSyntax> args)
    {
        int count = 0;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] is not AssociatedTypeBindingSyntax)
                count++;
        }
        return count;
    }

    /// <summary> Recursively appends <see cref="SymbolPart"/> segments from <paramref name="type"/> into <paramref name="parts"/> without hygiene context lookups. </summary>
    private static void AddTypeNameParts(TypeSyntax type, List<SymbolPart> parts)
    {
        switch (type)
        {
            case SimpleType simple:
                parts.Add(new SymbolPart(simple.Name));
                break;

            case GenericType generic:
                parts.Add(new SymbolPart(generic.Name, CountPositionalGenericArgs(generic.GenericArguments)));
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
            case FunctionTypeSyntax:
            case TraitCombinationType:
            case UnionType:
            case LiteralGenericArgument:
            case AssociatedTypeBindingSyntax:
            case ForallLifetimeTypeSyntax:
                parts.Add(new SymbolPart(string.Empty));
                break;

            case NamedExpressionGenericArgument named:
                parts.Add(new SymbolPart(named.Expression.Identifier));
                break;

            case ConstLiteralType constLit:
                parts.Add(new SymbolPart(constLit.LiteralKeyword));
                break;

            case SelfType selfType:
                parts.Add(new SymbolPart(selfType.Keyword));
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(type), $"Unhandled type syntax: {type.GetType().FullName}");
        }
    }

    /// <summary> Records a secondary reference from <paramref name="node"/> to the discovered intrinsic type named <paramref name="intrinsicName"/>. </summary>
    internal void RecordIntrinsicTypeReference(SyntaxNode? node, string intrinsicName)
    {
        if (node is null || !DiscoveredIntrinsics.TryGet(intrinsicName, out var handle))
            return;

        var unwrapped = UnwrapAlias(handle);
        if (unwrapped != default)
            ResolvedTree.AddSecondaryReference(node, unwrapped);
    }

    /// <summary> Records a secondary intrinsic type reference (such as <c>Reference</c> or <c>Pointer</c>) for a method receiver declarator. </summary>
    internal void RecordReceiverIntrinsicReference(SyntaxNode? declarator, ReceiverKind receiverKind)
    {
        string? intrinsicName = receiverKind switch
        {
            ReceiverKind.Reference or ReceiverKind.Alias => KnownIntrinsics.Reference,
            ReceiverKind.MutReference or ReceiverKind.MutAlias => KnownIntrinsics.MutableReference,
            ReceiverKind.OutReference or ReceiverKind.OutAlias => KnownIntrinsics.OutReference,
            ReceiverKind.Pointer => KnownIntrinsics.Pointer,
            ReceiverKind.MutPointer => KnownIntrinsics.MutablePointer,
            ReceiverKind.ManagedReference => KnownIntrinsics.ManagedReference,
            ReceiverKind.MutManagedReference => KnownIntrinsics.MutableManagedReference,
            ReceiverKind.OutManagedReference => KnownIntrinsics.ManagedOutReference,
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
            case AttributeSymbol attr:
                return attr.Flags.HasFlag(AttributeFlags.Const);
            case FieldSymbol fs:
                return fs.Flags.HasFlag(VariableFlags.Const);
            case FunctionSymbol fn:
                return fn.Flags.HasFlag(FunctionFlags.ConstOnly) ||
                       fn.IntrinsicConstSignature is not null ||
                       (!fn.Flags.HasFlag(FunctionFlags.Static) && fn.Parent is { } ph && GetSymbol(ph) is TypeSymbol pts && pts.Flags.HasFlag(TypeFlags.ConstOnly)) ||
                       SignatureUsesConstType(fn.Parameters, fn.ReturnType);
            default:
                return false;
        }
    }

    /// <summary> Enumerates all non-compile-time-only type symbols declared in this context. </summary>
    public IEnumerable<TypeSymbol> GetRuntimeTypes() =>
        TypeSymbols.Where(t => !IsCompileTimeOnlySymbol(t));

    /// <summary> Enumerates all non-compile-time-only function symbols declared in this context. </summary>
    public IEnumerable<FunctionSymbol> GetRuntimeFunctions() =>
        FunctionSymbols.Where(f => !IsCompileTimeOnlySymbol(f));

    /// <summary> Returns <see langword="true"/> if any parameter type or return type references a <c>const</c>-only type. </summary>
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

    /// <summary> Recursively checks whether <paramref name="type"/> references a <c>const</c>-only type symbol. </summary>
    private bool TypeUsesConstType(TypeRef type)
    {
        if (type.IsError || type.IsUnresolved || type.IsLiteral)
            return false;

        if (type.Handle is { } h)
        {
            var sym = GetSymbol(UnwrapAlias(h));
            if (sym is TypeSymbol ts && ts.Flags.HasFlag(TypeFlags.ConstOnly))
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

    /// <summary> Checks whether <paramref name="type"/> directly or structurally references a generic parameter with kind <c>: any</c>. </summary>
    internal static bool ContainsAnyGenericParameter(ResolutionContext context, TypeRef type, out string paramName)
    {
        if (type.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.Any } gp)
        {
            paramName = gp.Name.Text;
            return true;
        }

        switch (type.SpecialType)
        {
            case PointerSemanticType p:
                return ContainsAnyGenericParameter(context, p.ElementType, out paramName);
            case ReferenceSemanticType r:
                return ContainsAnyGenericParameter(context, r.ElementType, out paramName);
            case AliasSemanticType a:
                return ContainsAnyGenericParameter(context, a.TargetType, out paramName);
            case SliceSemanticType s:
                return ContainsAnyGenericParameter(context, s.ElementType, out paramName);
            case ArraySemanticType arr:
                return ContainsAnyGenericParameter(context, arr.ElementType, out paramName);
            case OptionalSemanticType o:
                return ContainsAnyGenericParameter(context, o.ElementType, out paramName);
            case UntaggedSemanticType u:
                return ContainsAnyGenericParameter(context, u.InnerType, out paramName);
            case DynSemanticType d:
                return ContainsAnyGenericParameter(context, d.TargetType, out paramName);
            case ConformanceSemanticType c:
                return ContainsAnyGenericParameter(context, c.TargetType, out paramName);
            case PackIndexSemanticType pi:
                return ContainsAnyGenericParameter(context, pi.PackType, out paramName);
            case TupleSemanticType tup:
                foreach (var elem in tup.Elements)
                    if (ContainsAnyGenericParameter(context, elem.Type, out paramName))
                        return true;
                break;
            case UnionSemanticType un:
                foreach (var v in un.Variants)
                    if (ContainsAnyGenericParameter(context, v, out paramName))
                        return true;
                break;
            case FunctionSemanticType fn:
                if (ContainsAnyGenericParameter(context, fn.ReturnType, out paramName))
                    return true;
                foreach (var pt in fn.ParameterTypes)
                    if (ContainsAnyGenericParameter(context, pt, out paramName))
                        return true;
                break;
            case GenericSemanticType gen:
                foreach (var arg in gen.TypeArguments)
                    if (ContainsAnyGenericParameter(context, arg, out paramName))
                        return true;
                break;
        }

        paramName = string.Empty;
        return false;
    }
}
