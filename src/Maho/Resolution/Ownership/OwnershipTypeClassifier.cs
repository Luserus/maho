using System;
using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Computes the language's implicit copy-or-move decision.  User code never selects this at a
/// use site: the lowering phase emits a copy for structurally copyable values and a move for
/// values with move/drop semantics.
/// </summary>
internal sealed class OwnershipTypeClassifier
{
    /// <summary>
    /// Immutable, read-only indexes derived from <see cref="ResolutionContext.Conformances"/> and
    /// discovered operators, built once before parallel ownership analysis and shared safely across workers.
    /// </summary>
    internal sealed class SharedIndexes
    {
        public Dictionary<SymbolHandle, List<TraitConformance>> ConformancesByTarget { get; }
        public List<DiscoveredOperatorMethod> AllocOps { get; }
        public HashSet<SymbolHandle> AllocMethodHandles { get; }
        public Dictionary<SymbolHandle, TypeRef> AllocMethodTargets { get; }
        public Dictionary<SymbolHandle, TypeRef> DirectAllocMethodTargets { get; }

        public SharedIndexes(ResolutionContext context)
        {
            var newOps = context.DiscoveredOperators.GetOperators(OperatorKind.New);
            var managedNewOps = context.DiscoveredOperators.GetOperators(OperatorKind.ManagedNew);
            AllocOps = new List<DiscoveredOperatorMethod>(newOps.Count + managedNewOps.Count);
            AllocOps.AddRange(newOps);
            AllocOps.AddRange(managedNewOps);

            AllocMethodHandles = new HashSet<SymbolHandle>(AllocOps.Count);
            DirectAllocMethodTargets = new Dictionary<SymbolHandle, TypeRef>(AllocOps.Count);
            for (int i = 0; i < AllocOps.Count; i++)
            {
                var cand = AllocOps[i];
                AllocMethodHandles.Add(cand.MethodHandle);
                DirectAllocMethodTargets.TryAdd(cand.MethodHandle, ResolveAllocationTargetFromParent(context, cand.TraitHandle));
            }

            var conformances = context.Conformances;
            ConformancesByTarget = new Dictionary<SymbolHandle, List<TraitConformance>>(Math.Min(conformances.Count, 256));
            AllocMethodTargets = [];
            for (int i = 0; i < conformances.Count; i++)
            {
                var conf = conformances[i];
                if (conf.TargetType.Handle is { } cth)
                {
                    var key = context.UnwrapAlias(cth);
                    if (!ConformancesByTarget.TryGetValue(key, out var list))
                    {
                        list = [];
                        ConformancesByTarget[key] = list;
                    }
                    list.Add(conf);
                }

                if (AllocMethodHandles.Count > 0 && conf.MethodMap.Count > 0)
                {
                    foreach (var kv in conf.MethodMap)
                    {
                        if (AllocMethodHandles.Contains(kv.Key))
                            AllocMethodTargets.TryAdd(kv.Value, conf.TargetType);
                    }
                }
            }
        }
    }

    private readonly ResolutionContext context;
    private readonly SharedIndexes? sharedIndexes;
    private readonly Dictionary<TypeRef, OwnershipKind> cache = [];
    private readonly HashSet<TypeRef> visiting = [];
    private readonly Dictionary<TypeRef, bool> dropCache = [];
    private readonly HashSet<TypeRef> visitingDrop = [];
    private readonly Dictionary<(SymbolHandle, OperatorKind), bool> lifecycleCache = [];
    private readonly Dictionary<(SymbolHandle, OperatorKind, string?), bool> ownLifecycleCache = [];
    private readonly Dictionary<(SymbolHandle, IntrinsicTypeKind), bool> intrinsicLifecycleCache = [];
    private readonly Dictionary<OperatorKind, HashSet<SymbolHandle>> operatorTraitSets = [];
    private readonly Dictionary<TypeRef, (bool IsOwning, TypeRef PointeeType)> owningIndirectionCache = [];
    private readonly Dictionary<TypeRef, bool> explicitDestructorCache = [];
    private List<DiscoveredOperatorMethod>? cachedAllocOps;
    private HashSet<SymbolHandle>? cachedAllocMethodHandles;

    private HashSet<SymbolHandle> GetOperatorTraitSet(OperatorKind kind)
    {
        if (operatorTraitSets.TryGetValue(kind, out var set))
            return set;
        set = [];
        var ops = context.DiscoveredOperators.GetOperators(kind);
        for (int i = 0; i < ops.Count; i++)
            set.Add(context.UnwrapAlias(ops[i].TraitHandle));
        operatorTraitSets[kind] = set;
        return set;
    }

    /// <summary>Builds read-only shared conformance and allocation indexes for reuse across parallel workers.</summary>
    internal static SharedIndexes BuildSharedIndexes(ResolutionContext context) => new(context);

    /// <summary>
    /// Initializes a new <see cref="OwnershipTypeClassifier"/> bound to the given resolution context.
    /// </summary>
    /// <param name="context">The active semantic resolution context.</param>
    /// <param name="sharedIndexes">Optional immutable conformance indexes shared across parallel workers.</param>
    public OwnershipTypeClassifier(ResolutionContext context, SharedIndexes? sharedIndexes = null)
    {
        this.context = context;
        this.sharedIndexes = sharedIndexes;
        if (sharedIndexes is not null)
        {
            cachedAllocOps = sharedIndexes.AllocOps;
            cachedAllocMethodHandles = sharedIndexes.AllocMethodHandles;
        }
    }

    /// <summary>
    /// Classifies a value use as implicit Copy or Move.
    /// </summary>
    /// <remarks>
    /// Results are cached. The recursion guard only breaks structural cycles during classification;
    /// concrete fields and explicit lifecycle contracts still determine the enclosing result.
    /// </remarks>
    public OwnershipKind Classify(TypeRef type)
    {
        if (cache.TryGetValue(type, out var known))
            return known;

        // Recursive aggregates are handled by their explicit lifecycle contract.  If no such
        // contract exists, treating the in-progress edge as Copy prevents a false cycle while
        // the enclosing type still examines all concrete fields.
        if (!visiting.Add(type))
            return OwnershipKind.Copy;

        OwnershipKind result = Compute(type);
        visiting.Remove(type);
        cache[type] = result;
        return result;
    }

    /// <summary>
    /// Whether normal scope exit or replacement must invoke cleanup for this value.  This is
    /// distinct from move-only: a manually movable POD need not have a destructor.
    /// </summary>
    public bool RequiresDrop(TypeRef type)
    {
        if (dropCache.TryGetValue(type, out bool known))
            return known;

        // Recursive structural types can occur in the unresolved/intrinsic model even when no
        // finite by-value layout exists yet.  An in-progress edge contributes no new destructor;
        // the enclosing concrete fields and explicit Destructor contract decide the result.
        if (!visitingDrop.Add(type))
            return false;

        bool result = ComputeRequiresDrop(type);
        visitingDrop.Remove(type);
        dropCache[type] = result;
        return result;
    }

    /// <summary>
    /// Checks whether a type implements an explicit lifecycle contract (Move or Destructor).
    /// Types with explicit lifecycle contracts have monolithic ownership and forbid partial moves.
    /// </summary>
    public bool HasExplicitLifecycle(TypeRef type)
    {
        if (type.Handle is not { } handle)
            return false;

        handle = context.UnwrapAlias(handle);
        if (IsClassOrManagedTrait(handle))
            return false;
        return HasLifecycleOperator(handle, OperatorKind.Destructor) ||
               HasLifecycleOperator(handle, OperatorKind.Finalizer) ||
               HasLifecycleOperator(handle, OperatorKind.Move);
    }

    /// <summary>
    /// Checks whether a type directly declares its own Destructor contract (without inheritance from bases).
    /// </summary>
    public bool HasOwnDestructor(TypeRef type)
    {
        if (type.Handle is not { } handle)
            return false;

        handle = context.UnwrapAlias(handle);
        if (IsClassOrManagedTrait(handle))
            return false;
        return HasOwnLifecycleOperator(handle, OperatorKind.Destructor, null) ||
               HasOwnLifecycleOperator(handle, OperatorKind.Finalizer, null);
    }

    /// <summary>
    /// Checks whether <paramref name="typeHandle"/> directly declares the specified lifecycle operator
    /// or intrinsic trait (excluding inherited conformances).
    /// </summary>
    /// <param name="typeHandle">The unwrapped handle of the type to inspect.</param>
    /// <param name="opKind">The operator kind (such as <see cref="OperatorKind.Destructor"/>) to look up.</param>
    /// <param name="intrinsicName">An optional intrinsic trait name to include in the check.</param>
    /// <returns><see langword="true"/> if the type directly implements the operator or intrinsic trait.</returns>
    private bool HasOwnLifecycleOperator(SymbolHandle typeHandle, OperatorKind opKind, string? intrinsicName)
    {
        var key = (typeHandle, opKind, intrinsicName);
        if (ownLifecycleCache.TryGetValue(key, out bool cached))
            return cached;

        var baseTraits = GetOperatorTraitSet(opKind);
        HashSet<SymbolHandle>? traits = baseTraits;
        if (intrinsicName is not null && context.DiscoveredIntrinsics.TryGet(intrinsicName, out var intrH))
        {
            var unwrappedIntr = context.UnwrapAlias(intrH);
            if (!baseTraits.Contains(unwrappedIntr))
            {
                traits = [.. baseTraits, unwrappedIntr];
            }
        }

        if (traits.Count == 0)
        {
            ownLifecycleCache[key] = false;
            return false;
        }

        bool result = ComputeHasOwnLifecycleOperator(typeHandle, traits);
        ownLifecycleCache[key] = result;
        return result;
    }

    private bool ComputeHasOwnLifecycleOperator(SymbolHandle typeHandle, HashSet<SymbolHandle> traits)
    {

        var type = context.GetSymbol(typeHandle);
        IReadOnlyList<TypeRef> bases = type switch
        {
            TypeSymbol symbol => symbol.BaseTypes,
            _ => []
        };

        var visited = new HashSet<SymbolHandle>();
        bool CheckDirectTraitChain(TypeRef bt)
        {
            if (bt.Handle is not { } bh)
                return false;
            var ubh = context.UnwrapAlias(bh);
            if (traits.Contains(ubh))
                return true;
            var sym = context.GetSymbol(ubh);
            if (sym is not (TypeSymbol { TypeKind: TypeKind.Trait }))
                return false;
            if (!visited.Add(ubh))
                return false;
            IReadOnlyList<TypeRef> next = sym switch
            {
                TypeSymbol ts => ts.BaseTypes,
                _ => []
            };
            for (int i = 0; i < next.Count; i++)
            {
                if (CheckDirectTraitChain(next[i]))
                    return true;
            }
            return false;
        }

        for (int i = 0; i < bases.Count; i++)
        {
            if (CheckDirectTraitChain(bases[i]))
                return true;
        }

        if (sharedIndexes is not null)
        {
            if (sharedIndexes.ConformancesByTarget.TryGetValue(typeHandle, out var targetConfs))
            {
                for (int i = 0; i < targetConfs.Count; i++)
                {
                    var conf = targetConfs[i];
                    if (conf.InheritedFromTypeHandle is not null)
                        continue;
                    if (traits.Contains(context.UnwrapAlias(conf.TraitHandle)))
                        return true;
                }
            }
            return false;
        }

        foreach (var conf in context.Conformances)
        {
            if (conf.InheritedFromTypeHandle is not null)
                continue;
            if (conf.TargetType.Handle is { } cth && context.UnwrapAlias(cth) == typeHandle)
            {
                var cih = context.UnwrapAlias(conf.TraitHandle);
                if (traits.Contains(cih))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether a type implements an explicit Destructor contract.
    /// </summary>
    public bool HasExplicitDestructor(TypeRef type)
    {
        if (type.Handle is not { } handle)
            return false;

        if (explicitDestructorCache.TryGetValue(type, out bool cached))
            return cached;

        handle = context.UnwrapAlias(handle);
        bool result = !IsClassOrManagedTrait(handle) &&
            (HasLifecycleOperator(handle, OperatorKind.Destructor) ||
             HasLifecycleOperator(handle, OperatorKind.Finalizer));
        explicitDestructorCache[type] = result;
        return result;
    }

    /// <summary>
    /// Checks whether a type implements the <see cref="OperatorKind.OwningDeref"/> trait contract,
    /// indicating that it is an owning container/smart pointer that exclusively owns its pointee.
    /// </summary>
    public bool IsOwningIndirection(TypeRef type, out TypeRef pointeeType)
    {
        if (owningIndirectionCache.TryGetValue(type, out var cached))
        {
            pointeeType = cached.PointeeType;
            return cached.IsOwning;
        }

        bool isOwning = TryResolveDerefOperator(type, OperatorKind.OwningDeref, out pointeeType, out _);
        owningIndirectionCache[type] = (isOwning, pointeeType);
        return isOwning;
    }

    /// <summary>
    /// Determines whether <paramref name="callableHandle"/> implements an allocation operator
    /// (<see cref="OperatorKind.New"/>) and yields its target type.
    /// </summary>
    public bool IsAllocationOperatorMethod(SymbolHandle callableHandle, out TypeRef targetType)
    {
        targetType = TypeRef.Unresolved;
        var callableSym = context.GetSymbol(callableHandle);
        if (callableSym is not FunctionSymbol method)
            return false;

        if (cachedAllocOps is null)
        {
            cachedAllocOps = [.. context.DiscoveredOperators.GetOperators(OperatorKind.New), .. context.DiscoveredOperators.GetOperators(OperatorKind.ManagedNew)];
            cachedAllocMethodHandles = [];
            foreach (var op in cachedAllocOps)
                cachedAllocMethodHandles.Add(op.MethodHandle);
        }

        var allocOps = cachedAllocOps;
        if (allocOps.Count == 0)
            return false;

        var allocMethodHandles = cachedAllocMethodHandles!;

        if (sharedIndexes is not null)
        {
            if (sharedIndexes.DirectAllocMethodTargets.TryGetValue(callableHandle, out targetType))
                return true;
            if (sharedIndexes.AllocMethodTargets.TryGetValue(callableHandle, out targetType))
                return true;
        }
        else
        {
            for (int i = 0; i < allocOps.Count; i++)
            {
                var cand = allocOps[i];
                if (cand.MethodHandle == callableHandle)
                {
                    targetType = ResolveAllocationTargetFromParent(context, cand.TraitHandle);
                    return true;
                }
            }

            foreach (var conf in context.Conformances)
            {
                foreach (var kv in conf.MethodMap)
                {
                    if (kv.Value == callableHandle && allocMethodHandles.Contains(kv.Key))
                    {
                        targetType = conf.TargetType;
                        return true;
                    }
                }
            }
        }

        if (method.Parent is { } parentH)
        {
            var unwrapParent = context.UnwrapAlias(parentH);
            var parentSym = context.GetSymbol(unwrapParent);
            for (int i = 0; i < allocOps.Count; i++)
            {
                var cand = allocOps[i];
                bool conforms = false;
                if (parentSym is ExtensionSymbol ext)
                {
                    var extBases = ext.BaseTraits;
                    for (int bi = 0; bi < extBases.Count; bi++)
                    {
                        if (extBases[bi].Handle is { } bh)
                        {
                            var ubh = context.UnwrapAlias(bh);
                            if (ubh == cand.TraitHandle || TypeRef.IsSubtypeOf(ubh, cand.TraitHandle, context))
                            {
                                conforms = true;
                                break;
                            }
                        }
                    }
                }
                else
                {
                    conforms = TypeRef.IsSubtypeOf(unwrapParent, cand.TraitHandle, context);
                }
                if (!conforms)
                    continue;

                if (MatchesOperatorMethodSignature(method, cand))
                {
                    targetType = ResolveAllocationTargetFromParent(context, unwrapParent);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Attempts to resolve a dereference operator of kind <paramref name="opKind"/> on <paramref name="type"/>,
    /// yielding its pointee type and implementing method when found.
    /// </summary>
    /// <param name="type">The container or indirection type to inspect.</param>
    /// <param name="opKind">The dereference operator kind to resolve.</param>
    /// <param name="pointeeType">Receives the unwrapped pointee type if resolution succeeds.</param>
    /// <param name="implementingMethod">Receives the implementing method symbol if one was matched.</param>
    /// <returns><see langword="true"/> if a matching dereference operator was resolved with a valid pointee type.</returns>
    private bool TryResolveDerefOperator(
        TypeRef type,
        OperatorKind opKind,
        out TypeRef pointeeType,
        out FunctionSymbol? implementingMethod)
    {
        pointeeType = TypeRef.Unresolved;
        implementingMethod = null;
        if (type.Handle is not { } handle)
            return false;

        if (!context.DiscoveredOperators.TryGetOperators(opKind, out var candidates))
            return false;

        var unwrap = context.UnwrapAlias(handle);
        var sym = context.GetSymbol(unwrap);
        IReadOnlyList<TypeRef> baseTypes = sym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            _ => []
        };
        var containerSubst = BuildTypeSubstitutionMap(type, sym);

        for (int ci = 0; ci < candidates.Count; ci++)
        {
            var cand = candidates[ci];
            TypeRef match = default;
            for (int bi = 0; bi < baseTypes.Count; bi++)
            {
                if (baseTypes[bi].Handle == cand.TraitHandle)
                {
                    match = baseTypes[bi];
                    break;
                }
            }
            TraitConformance? matchedConf = null;
            if (sharedIndexes is not null)
            {
                if (sharedIndexes.ConformancesByTarget.TryGetValue(unwrap, out var targetConfs))
                {
                    for (int i = 0; i < targetConfs.Count; i++)
                    {
                        var conf = targetConfs[i];
                        if (conf.TraitHandle == cand.TraitHandle ||
                            TypeRef.IsSubtypeOf(conf.TraitHandle, cand.TraitHandle, context))
                        {
                            matchedConf = conf;
                            if (!match.Handle.HasValue && conf.TraitHandle == cand.TraitHandle)
                                match = conf.TraitType;
                            break;
                        }
                    }
                }
            }
            else
            {
                foreach (var conf in context.Conformances)
                {
                    if (conf.TargetType.Handle is { } cth &&
                        context.UnwrapAlias(cth) == unwrap &&
                        (conf.TraitHandle == cand.TraitHandle ||
                         TypeRef.IsSubtypeOf(conf.TraitHandle, cand.TraitHandle, context)))
                    {
                        matchedConf = conf;
                        if (!match.Handle.HasValue && conf.TraitHandle == cand.TraitHandle)
                            match = conf.TraitType;
                        break;
                    }
                }
            }

            if (!match.Handle.HasValue &&
                matchedConf is null &&
                !TypeRef.IsSubtypeOf(unwrap, cand.TraitHandle, context))
            {
                continue;
            }

            if (matchedConf is not null &&
                matchedConf.MethodMap.TryGetValue(cand.MethodHandle, out var mappedH) &&
                context.GetSymbol(mappedH) is FunctionSymbol mappedMethod)
            {
                implementingMethod = mappedMethod;
            }
            else
            {
                implementingMethod = FindDirectOperatorMethod(sym, cand);
            }

            TypeRef retType = TypeRef.Unresolved;
            if (match.Handle.HasValue && match.SpecialType is GenericSemanticType gst && gst.TypeArguments.Count >= 1)
                retType = gst.TypeArguments[0];
            else if (implementingMethod is not null)
                retType = implementingMethod.ReturnType;
            else if (context.GetSymbol(cand.MethodHandle) is FunctionSymbol opSym)
                retType = opSym.ReturnType;

            if (retType.IsUnresolved || retType.IsError)
                continue;

            if (containerSubst.Count > 0)
                retType = retType.Substitute(containerSubst);

            pointeeType = UnwrapIndirectionType(retType);
            return true;
        }

        return false;
    }

    /// <summary>Unwraps a top-level reference, pointer, or alias wrapper to obtain its underlying element type.</summary>
    private static TypeRef UnwrapIndirectionType(TypeRef retType)
    {
        if (retType.SpecialType is ReferenceSemanticType refType)
            return refType.ElementType;
        if (retType.SpecialType is PointerSemanticType ptrType)
            return ptrType.ElementType;
        if (retType.SpecialType is AliasSemanticType aliasType)
            return aliasType.TargetType;
        return retType;
    }

    /// <summary>
    /// Builds a mapping from a generic declaration's type parameters to the concrete type arguments on <paramref name="type"/>.
    /// </summary>
    private Dictionary<SymbolHandle, TypeRef> BuildTypeSubstitutionMap(TypeRef type, Symbol? sym)
    {
        Dictionary<SymbolHandle, TypeRef> subst = [];
        if (type.SpecialType is not GenericSemanticType containerGst)
            return subst;

        IReadOnlyList<SymbolHandle> genParams = sym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };
        for (int i = 0; i < genParams.Count && i < containerGst.TypeArguments.Count; i++)
            subst[genParams[i]] = containerGst.TypeArguments[i];
        return subst;
    }

    /// <summary>
    /// Finds the method on <paramref name="ownerSym"/> matching the discovered operator candidate <paramref name="cand"/>,
    /// falling back to the operator trait method symbol itself.
    /// </summary>
    private FunctionSymbol? FindDirectOperatorMethod(Symbol? ownerSym, DiscoveredOperatorMethod cand)
    {
        IReadOnlyList<SymbolHandle> methods = ownerSym switch
        {
            ProductTypeSymbol p => p.Methods,
            SumTypeSymbol s => s.Methods,
            ExtensionSymbol ext => ext.Methods,
            _ => []
        };

        foreach (var mh in methods)
        {
            if (context.GetSymbol(mh) is FunctionSymbol m && MatchesOperatorMethodSignature(m, cand))
                return m;
        }

        return context.GetSymbol(cand.MethodHandle) as FunctionSymbol;
    }

    /// <summary>
    /// Determines whether <paramref name="method"/> matches the trait-scoped or named signature of <paramref name="cand"/>.
    /// </summary>
    private bool MatchesOperatorMethodSignature(FunctionSymbol method, DiscoveredOperatorMethod cand)
    {
        if (cand.MethodHandle == ResolutionContext.FindHandleInScope(method))
            return true;

        var ifaceSym = context.GetSymbol(cand.TraitHandle);
        if (method.Flags.HasFlag(FunctionFlags.TraitScoped))
        {
            return method.ExplicitTraitName is { } ein &&
                   ifaceSym is not null &&
                   ein.Last.MatchesName(ifaceSym.Name);
        }

        return context.GetSymbol(cand.MethodHandle) is FunctionSymbol opMethod &&
               method.Name.MatchesName(opMethod.Name);
    }

    /// <summary>
    /// Resolves the constructed target <see cref="TypeRef"/> from the parent type, extension, or trait of an allocation operator.
    /// </summary>
    private static TypeRef ResolveAllocationTargetFromParent(ResolutionContext context, SymbolHandle parentHandle)
    {
        var sym = context.GetSymbol(parentHandle);
        if (sym is ExtensionSymbol ext)
            return ext.TargetTypeRef;

        IReadOnlyList<SymbolHandle> genParams = sym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };

        if (genParams.Count == 0)
            return TypeRef.Resolved(parentHandle);

        var typeArgs = new TypeRef[genParams.Count];
        for (int i = 0; i < genParams.Count; i++)
            typeArgs[i] = TypeRef.Resolved(genParams[i]);
        return TypeRef.Generic(parentHandle, sym?.Name.Text ?? string.Empty, typeArgs);
    }

    /// <summary>
    /// Collects field handles returned directly or by address from a function body or local statement node.
    /// </summary>
    private void CollectReturnedFieldHandles(SyntaxNode? node, SymbolHandle containerHandle, HashSet<SymbolHandle> fields)
    {
        switch (node)
        {
            case null:
                return;
            case FunctionBlockBody block:
                foreach (var local in block.Locals)
                    CollectReturnedFieldHandles(local, containerHandle, fields);
                return;
            case FunctionLambdaBody lambda:
                CollectReturnedFieldHandles(lambda.Statement, containerHandle, fields);
                return;
            case LocalReturnStatement retStmt:
                CollectReturnedFieldHandlesFromExpr(retStmt.Statement.Expression, containerHandle, fields);
                return;
            case ReturnStatement ret:
                CollectReturnedFieldHandlesFromExpr(ret.Expression, containerHandle, fields);
                return;
            case LocalExpressionStatement exprStmt:
                CollectReturnedFieldHandlesFromExpr(exprStmt.Expression, containerHandle, fields);
                return;
        }
    }

    /// <summary>
    /// Walks returnable expression shapes to collect any container-receiver field handles returned by value or address.
    /// </summary>
    private void CollectReturnedFieldHandlesFromExpr(Expression? expr, SymbolHandle containerHandle, HashSet<SymbolHandle> fields)
    {
        while (expr is not null)
        {
            switch (expr)
            {
                case ParenthesizedExpression paren:
                    expr = paren.Expression;
                    continue;
                case UnaryExpression unary when unary.OperatorToken.Kind == TokenKind.Ampersand:
                    expr = unary.Operand;
                    continue;
                case ConstExpression constExpr:
                    foreach (var local in constExpr.Body.Locals)
                        CollectReturnedFieldHandles(local, containerHandle, fields);
                    expr = constExpr.Body.FinalExpression;
                    continue;
                case BlockExpression block:
                    foreach (var local in block.Locals)
                        CollectReturnedFieldHandles(local, containerHandle, fields);
                    expr = block.FinalExpression;
                    continue;
                case IfExpression ifExpr:
                    CollectReturnedFieldHandlesFromExpr(ifExpr.ThenExpression, containerHandle, fields);
                    CollectReturnedFieldHandlesFromExpr(ifExpr.ElseExpression?.Expression, containerHandle, fields);
                    return;
                case MemberAccessExpression ma:
                    if (context.ResolvedTree.TryGetReference(ma, out var symH) &&
                        context.GetFieldSymbol(symH) is not null &&
                        RootsAtContainerReceiver(ma, containerHandle))
                    {
                        fields.Add(symH);
                    }
                    return;
                default:
                    return;
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if the member-access chain <paramref name="ma"/> is rooted at the receiver (<c>this</c>).
    /// </summary>
    private bool RootsAtContainerReceiver(MemberAccessExpression ma, SymbolHandle containerHandle)
    {
        Expression cur = ma.Expression;
        while (true)
        {
            if (cur is ParenthesizedExpression paren)
            {
                cur = paren.Expression;
                continue;
            }
            if (cur is MemberAccessExpression inner)
            {
                cur = inner.Expression;
                continue;
            }
            break;
        }

        if (cur is LiteralExpression lit && lit.Literal.MatchingKind == MatchingKeywordKind.This)
            return true;
        if (cur is IdentifierNameExpression id && id.Identifier.Matches("this"))
            return true;
        if (context.ResolvedTree.TryGetReference(cur, out var recvH) &&
            context.GetParameterSymbol(recvH) is { } param &&
            param.Syntax?.Declarator.IsReceiver == true)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Computes destructor requirement after recursion/cache checks have been performed by
    /// <see cref="RequiresDrop"/>.
    /// </summary>
    /// <remarks>
    /// Pointer-like handles never own their referent. Structural aggregates require drop when any
    /// contained value does; opaque allocation/capture forms are conservatively treated as owning.
    /// </remarks>
    /// <summary>
    /// Returns true if <paramref name="type"/> is a zero-sized empty struct (no own or inherited
    /// instance fields and not a storage-bearing scalar/primitive/opaque intrinsic, enum, or union)
    /// or the empty unit tuple <c>()</c>.
    /// </summary>
    public bool IsZeroSizedEmptyStruct(TypeRef type)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred || type.IsLiteral || !type.IsSized(context))
            return false;

        if (type.SpecialType is TupleSemanticType tuple)
            return tuple.Elements.Count == 0;

        if (type.SpecialType is not null and not GenericSemanticType)
            return false;

        if (type.Handle is not { } handle)
            return false;

        handle = context.UnwrapAlias(handle);
        if (handle.Kind == SymbolKind.GenericParameter)
            return false;

        var sym = context.GetSymbol(handle);
        TypeKind? typeKind = sym switch
        {
            TypeSymbol ts => ts.TypeKind,
            _ => null
        };
        if (typeKind != TypeKind.Struct)
            return false;

        if (context.DiscoveredIntrinsics.IsIntrinsicType(handle))
            return false;

        if (GetAllStructFields(type).Count > 0)
            return false;

        IReadOnlyList<SymbolHandle> bases = sym switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            _ => []
        };
        foreach (var bh in bases)
        {
            var baseUnwrapped = context.UnwrapAlias(bh);
            var baseSym = context.GetSymbol(baseUnwrapped);
            TypeKind? baseKind = baseSym switch
            {
                TypeSymbol bts => bts.TypeKind,
                _ => null
            };
            if (baseKind == TypeKind.Struct &&
                context.DiscoveredIntrinsics.TryGetKind(baseUnwrapped, out var baseIntrKind) &&
                baseIntrKind is not IntrinsicTypeKind.Struct)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Collects all instance fields declared directly on or inherited by <paramref name="type"/>.
    /// </summary>
    public IReadOnlyList<SymbolHandle> GetAllStructFields(TypeRef type)
    {
        if (type.Handle is not { } h)
            return [];

        return GetAllStructFields(context, h);
    }

    /// <summary>
    /// Finds the final instance field of <paramref name="typeHandle"/> (including inherited bases) without allocating.
    /// </summary>
    public static bool TryGetLastInstanceField(ResolutionContext context, SymbolHandle typeHandle, out FieldSymbol? lastField)
    {
        var unwrapped = context.UnwrapAlias(typeHandle);
        var sym = context.GetSymbol(unwrapped);
        if (sym is TypeSymbol { TypeKind: TypeKind.Class or TypeKind.Trait })
        {
            lastField = null;
            return false;
        }

        if (sym is ProductTypeSymbol selfProd)
        {
            var selfFields = selfProd.Fields;
            for (int i = selfFields.Count - 1; i >= 0; i--)
            {
                if (context.GetFieldSymbol(selfFields[i]) is { } fs && !fs.Flags.HasFlag(VariableFlags.Static))
                {
                    lastField = fs;
                    return true;
                }
            }
        }

        if (sym is TypeSymbol ts && ts.LinearizedBases.Count > 0)
        {
            var hierarchy = ts.LinearizedBases;
            for (int bi = hierarchy.Count - 1; bi >= 0; bi--)
            {
                var bh = context.UnwrapAlias(hierarchy[bi]);
                if (bh == unwrapped)
                    continue;
                if (context.GetSymbol(bh) is ProductTypeSymbol baseProd)
                {
                    var baseFields = baseProd.Fields;
                    for (int fi = baseFields.Count - 1; fi >= 0; fi--)
                    {
                        if (context.GetFieldSymbol(baseFields[fi]) is { } fs && !fs.Flags.HasFlag(VariableFlags.Static))
                        {
                            lastField = fs;
                            return true;
                        }
                    }
                }
            }
        }

        lastField = null;
        return false;
    }

    /// <summary>
    /// Collects all instance fields declared directly on or inherited by <paramref name="typeHandle"/>.
    /// </summary>
    public static IReadOnlyList<SymbolHandle> GetAllStructFields(ResolutionContext context, SymbolHandle typeHandle)
        => GetAllFieldsCore(context, typeHandle, includeClasses: false);

    /// <summary>
    /// Collects all instance fields declared directly on or inherited by <paramref name="typeHandle"/>, including classes (used for definite-init checking of <c>out this</c>).
    /// </summary>
    public static IReadOnlyList<SymbolHandle> GetAllObjectFields(ResolutionContext context, SymbolHandle typeHandle)
        => GetAllFieldsCore(context, typeHandle, includeClasses: true);

    private static IReadOnlyList<SymbolHandle> GetAllFieldsCore(ResolutionContext context, SymbolHandle typeHandle, bool includeClasses)
    {
        var unwrapped = context.UnwrapAlias(typeHandle);
        var sym = context.GetSymbol(unwrapped);
        if (sym is TypeSymbol { TypeKind: TypeKind.Trait } ||
            (!includeClasses && sym is TypeSymbol { TypeKind: TypeKind.Class }))
            return [];

        IReadOnlyList<SymbolHandle> hierarchy = sym switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            _ => []
        };

        // Zero-allocation fast path when there are no bases to merge and all direct fields are instance fields.
        if (hierarchy.Count == 0 || (hierarchy.Count == 1 && context.UnwrapAlias(hierarchy[0]) == unwrapped))
        {
            if (sym is not ProductTypeSymbol pDirect)
                return [];
            var directFields = pDirect.Fields;
            if (directFields.Count == 0)
                return [];
            bool allInstance = true;
            for (int i = 0; i < directFields.Count; i++)
            {
                if (context.GetFieldSymbol(directFields[i]) is not { } fs || fs.Flags.HasFlag(VariableFlags.Static))
                {
                    allInstance = false;
                    break;
                }
            }
            if (allInstance)
                return directFields;
        }

        var result = new List<SymbolHandle>();
        var seenTypes = new HashSet<SymbolHandle>();

        void AddFieldsFrom(SymbolHandle th)
        {
            if (!seenTypes.Add(th))
                return;

            IReadOnlyList<SymbolHandle> fields = context.GetSymbol(th) switch
            {
                ProductTypeSymbol p => p.Fields,
                _ => []
            };
            foreach (var fh in fields)
            {
                if (context.GetFieldSymbol(fh) is { } fs && !fs.Flags.HasFlag(VariableFlags.Static))
                    result.Add(fh);
            }
        }

        foreach (var bh in hierarchy)
            AddFieldsFrom(context.UnwrapAlias(bh));

        AddFieldsFrom(unwrapped);
        return result;
    }

    /// <summary>
    /// Computes destructor requirement after recursion/cache checks have been performed by <see cref="RequiresDrop"/>.
    /// </summary>
    private bool ComputeRequiresDrop(TypeRef type)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred || type.IsLiteral || type.IsNever())
            return false;

        switch (type.SpecialType)
        {
            case ReferenceSemanticType:
            case PointerSemanticType:
            case AliasSemanticType:
            case FunctionSemanticType:
                return false;
            case TupleSemanticType tuple:
                for (int i = 0; i < tuple.Elements.Count; i++)
                {
                    if (RequiresDrop(tuple.Elements[i].Type))
                        return true;
                }
                return false;
            case ArraySemanticType fixedArray:
                return RequiresDrop(fixedArray.ElementType);
            case UnionSemanticType union:
                for (int i = 0; i < union.Variants.Count; i++)
                {
                    if (RequiresDrop(union.Variants[i]))
                        return true;
                }
                return false;
            case SliceSemanticType slice:
                return RequiresDrop(slice.ElementType);
            case DynSemanticType dyn:
                return dyn.TargetType.SpecialType is not (ReferenceSemanticType or AliasSemanticType or PointerSemanticType);
        }

        if (type.Handle is not { } handle)
            return false;

        handle = context.UnwrapAlias(handle);
        if (IsClassOrManagedTrait(handle))
            return false;
        if (handle.Kind == SymbolKind.GenericParameter)
            return context.GetGenericParameterSymbol(handle)?.RequiresCopy(context) != true;
        if (HasLifecycleOperator(handle, OperatorKind.Destructor) ||
            HasLifecycleOperator(handle, OperatorKind.Finalizer))
            return true;

        var subst = BuildTypeSubstitutionMap(type, context.GetSymbol(handle));
        foreach (var field in GetAllStructFields(type))
        {
            if (context.GetFieldSymbol(field) is { } symbol &&
                !symbol.Flags.HasFlag(VariableFlags.Static))
            {
                var fieldType = subst.Count > 0 ? symbol.Type.Substitute(subst) : symbol.Type;
                if (RequiresDrop(fieldType))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Implements the uncached ownership rules for semantic wrappers, generic parameters,
    /// lifecycle contracts, and structural fields.
    /// </summary>
    /// <remarks>
    /// Checking Destructor/Move before Copy makes destructive or explicitly movable types move-only
    /// even if an inherited trait list also contains Copy through an invalid declaration.
    /// </remarks>
    private OwnershipKind Compute(TypeRef type)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred || type.IsLiteral || type.IsNever())
            return OwnershipKind.Copy;

        switch (type.SpecialType)
        {
            // These values are handles, never the referent itself.
            case ReferenceSemanticType:
            case PointerSemanticType:
            case AliasSemanticType:
            case FunctionSemanticType:
                return OwnershipKind.Copy;

            case DynSemanticType dyn:
                // Any supported dyn indirection inherits Copy/Move from its underlying pointer-like wrapper.
                return dyn.TargetType.SpecialType is ReferenceSemanticType or AliasSemanticType or PointerSemanticType
                    ? Classify(dyn.TargetType)
                    : OwnershipKind.Move;

            case TupleSemanticType tuple:
                for (int i = 0; i < tuple.Elements.Count; i++)
                {
                    if (Classify(tuple.Elements[i].Type) != OwnershipKind.Copy)
                        return OwnershipKind.Move;
                }
                return OwnershipKind.Copy;

            case ArraySemanticType fixedArray:
                return Classify(fixedArray.ElementType);

            case UnionSemanticType union:
                for (int i = 0; i < union.Variants.Count; i++)
                {
                    if (Classify(union.Variants[i]) != OwnershipKind.Copy)
                        return OwnershipKind.Move;
                }
                return OwnershipKind.Copy;

            case SliceSemanticType slice:
                return Classify(slice.ElementType);
        }

        if (type.Handle is not { } handle)
            return OwnershipKind.Copy;

        handle = context.UnwrapAlias(handle);
        if (IsClassOrManagedTrait(handle))
            return OwnershipKind.Copy;

        if (handle.Kind == SymbolKind.GenericParameter)
            return context.GetGenericParameterSymbol(handle)?.RequiresCopy(context) == true ? OwnershipKind.Copy : OwnershipKind.Move;

        if (HasLifecycleOperator(handle, OperatorKind.Destructor) ||
            HasLifecycleOperator(handle, OperatorKind.Finalizer) ||
            HasLifecycleOperator(handle, OperatorKind.Move) ||
            HasIntrinsicLifecycleTrait(handle, IntrinsicTypeKind.Move))
            return OwnershipKind.Move;

        // Check linearized non-trait ancestors (e.g. Move base structs, even without visible fields).
        IReadOnlyList<SymbolHandle> linearizedBases = context.GetSymbol(handle) switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            _ => []
        };
        for (int bi = 1; bi < linearizedBases.Count; bi++)
        {
            var ubh = context.UnwrapAlias(linearizedBases[bi]);
            var bSym = context.GetSymbol(ubh);
            if (bSym is TypeSymbol { TypeKind: TypeKind.Trait })
                continue;
            if (context.DiscoveredIntrinsics.TryGetKind(ubh, out var intrKind) &&
                intrKind is IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
                continue;
            if (Classify(TypeRef.Resolved(ubh)) == OwnershipKind.Move)
                return OwnershipKind.Move;
        }

        var subst = BuildTypeSubstitutionMap(type, context.GetSymbol(handle));
        foreach (var fieldHandle in GetAllStructFields(type))
        {
            if (context.GetFieldSymbol(fieldHandle) is { } field &&
                !field.Flags.HasFlag(VariableFlags.Static))
            {
                var fieldType = subst.Count > 0 ? field.Type.Substitute(subst) : field.Type;
                if (Classify(fieldType) == OwnershipKind.Move)
                    return OwnershipKind.Move;
            }
        }

        return OwnershipKind.Copy;
    }

    /// <summary>
    /// Tests whether a type implements a lifecycle operator trait directly or through C3
    /// linearized inheritance.
    /// </summary>
    /// <remarks>
    /// Operator discovery owns the mapping from Copy/Move/Destructor to their canonical trait
    /// symbols. This keeps ownership analysis independent of user spelling or trait aliases.
    /// </remarks>
    private bool HasIntrinsicLifecycleTrait(SymbolHandle typeHandle, IntrinsicTypeKind intrinsicKind)
    {
        var key = (typeHandle, intrinsicKind);
        if (intrinsicLifecycleCache.TryGetValue(key, out bool cached))
            return cached;

        if (!context.DiscoveredIntrinsics.TryGet(intrinsicKind, out var targetH))
        {
            intrinsicLifecycleCache[key] = false;
            return false;
        }

        if (TypeRef.IsSubtypeOf(typeHandle, targetH, context))
        {
            intrinsicLifecycleCache[key] = true;
            return true;
        }

        var sym = context.GetSymbol(typeHandle);
        IReadOnlyList<TypeRef> bases = sym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            _ => []
        };
        for (int i = 0; i < bases.Count; i++)
        {
            if (bases[i].Handle is { } bh && TypeRef.IsSubtypeOf(context.UnwrapAlias(bh), targetH, context))
            {
                intrinsicLifecycleCache[key] = true;
                return true;
            }
        }

        if (sharedIndexes is not null)
        {
            if (sharedIndexes.ConformancesByTarget.TryGetValue(typeHandle, out var targetConfs))
            {
                for (int i = 0; i < targetConfs.Count; i++)
                {
                    var conf = targetConfs[i];
                    if (conf.TraitHandle == targetH || TypeRef.IsSubtypeOf(conf.TraitHandle, targetH, context))
                    {
                        intrinsicLifecycleCache[key] = true;
                        return true;
                    }
                }
            }
            intrinsicLifecycleCache[key] = false;
            return false;
        }

        foreach (var conf in context.Conformances)
        {
            if (conf.TargetType.Handle is { } cth && context.UnwrapAlias(cth) == typeHandle &&
                (conf.TraitHandle == targetH || TypeRef.IsSubtypeOf(conf.TraitHandle, targetH, context)))
            {
                intrinsicLifecycleCache[key] = true;
                return true;
            }
        }

        intrinsicLifecycleCache[key] = false;
        return false;
    }

    /// <summary> Returns whether <paramref name="typeHandle"/> is a <c>class</c> or <c>managed trait</c> (GC-traced copyable handle, never compiler-dropped). </summary>
    private bool IsClassOrManagedTrait(SymbolHandle typeHandle) =>
        context.GetSymbol(typeHandle) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Class || (ts.TypeKind == TypeKind.Trait && ts.Flags.HasFlag(TypeFlags.Managed)),
            _ => false
        };

    /// <summary>
    /// Tests whether <paramref name="typeHandle"/> implements the given lifecycle <paramref name="kind"/>
    /// directly or via its C3 linearized base hierarchy.
    /// </summary>
    private bool HasLifecycleOperator(SymbolHandle typeHandle, OperatorKind kind)
    {
        var key = (typeHandle, kind);
        if (lifecycleCache.TryGetValue(key, out bool cached))
            return cached;

        var traits = GetOperatorTraitSet(kind);
        if (traits.Count == 0)
        {
            lifecycleCache[key] = false;
            return false;
        }

        var type = context.GetSymbol(typeHandle);
        IReadOnlyList<TypeRef> bases = type switch
        {
            TypeSymbol symbol => symbol.BaseTypes,
            _ => []
        };

        for (int i = 0; i < bases.Count; i++)
        {
            if (bases[i].Handle is { } baseHandle && traits.Contains(context.UnwrapAlias(baseHandle)))
            {
                lifecycleCache[key] = true;
                return true;
            }
        }

        // C3 linearization contains inherited traits as well as direct bases.  Lifecycle
        // semantics follow that complete hierarchy, not merely the spelling on the immediate
        // declaration.
        IReadOnlyList<SymbolHandle> linearized = type switch
        {
            TypeSymbol symbol => symbol.LinearizedBases,
            _ => []
        };
        bool found = false;
        for (int i = 0; i < linearized.Count; i++)
        {
            if (traits.Contains(context.UnwrapAlias(linearized[i])))
            {
                found = true;
                break;
            }
        }
        lifecycleCache[key] = found;
        return found;
    }
}
