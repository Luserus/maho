using System;
using System.Collections.Generic;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Inference;

/// <summary>Reason why unifying two <see cref="TypeRef"/> values failed.</summary>
internal enum UnifyFailureKind : byte
{
    None = 0,
    TypeMismatch = 1,
    OccursCheck = 2,
    LiteralKindMismatch = 3
}

/// <summary>Captures a point-in-time state of an <see cref="InferenceContext"/> for O(delta) backtracking rollback.</summary>
internal readonly record struct InferenceSnapshot(int TypeVarCount, int RegionVarCount, int TrailLength);

/// <summary>Tracks a lazy <c>let x;</c> local variable bound to a type inference variable.</summary>
internal sealed class LazyLocalEntry
{
    public int VarId { get; }
    public LocalVariableSymbol Local { get; }
    public VariableDeclaration Declaration { get; }
    public Scope Scope { get; }
    public SymbolHandle ContainingFunction { get; }
    public bool IsUsed { get; set; }
    public bool IsInitialized { get; set; }
    public TextSpan FirstConstraintSpan { get; set; }
    public SourceText? FirstConstraintSource { get; set; }
    public bool HasConstraintSpan { get; set; }

    public LazyLocalEntry(int varId, LocalVariableSymbol local, VariableDeclaration declaration, Scope scope, SymbolHandle containingFunction)
    {
        VarId = varId;
        Local = local;
        Declaration = declaration;
        Scope = scope;
        ContainingFunction = containingFunction;
    }
}

/// <summary>Kind of deferred obligation queued inside <see cref="InferenceContext"/>.</summary>
internal enum DeferredObligationKind : byte
{
    LiteralLocalCollapse = 0,
    LiteralExprCollapse = 1,
    BinaryOperator = 2,
    UnaryOperator = 3,
    MemberAccess = 4,
    CallCheck = 5,
    Assignment = 6,
    ReturnCheck = 7
}

/// <summary>A deferred semantic check waiting for one or more type variables to resolve.</summary>
internal readonly record struct DeferredObligation(
    DeferredObligationKind Kind,
    SyntaxNode Node,
    TypeRef PrimaryType,
    TypeRef SecondaryType,
    Scope Scope,
    SymbolHandle ContainingFunction,
    LocalVariableSymbol? Local = null,
    TextSpan Span = default,
    SourceText? Source = null);

/// <summary>
/// Flat-array, trail-backed, per-body type and region unification engine (<c>?T_i</c>, <c>?R_i</c>).
/// <para>
/// Designed for zero heap allocations on normal bodies and reusable across all bodies compiled by a
/// single parallel worker thread (zero locks, zero contention). Supports O(delta) snapshot/rollback
/// for Phase 2 backtracking trait solving and region variable allocation for Phase 4 origin-aware region solving.
/// </para>
/// </summary>
internal sealed class InferenceContext
{
    private const byte FlagBound = 1 << 0;
    private const byte FlagHasLiteral = 1 << 1;

    private struct TypeVarEntry
    {
        public int ParentOrSelf;
        public int Rank;
        public byte Flags;
        public TypeRef BoundType;
        public CompileTimeLiteralType? Literal;
    }

    private struct RegionVarEntry
    {
        public int ParentOrSelf;
        public int Rank;
        public bool IsBound;
        public LifetimeRef BoundRegion;
    }

    private enum TrailKind : byte
    {
        TypeVarParent = 0,
        TypeVarRank = 1,
        TypeVarBind = 2,
        TypeVarLiteral = 3,
        RegionVarParent = 4,
        RegionVarRank = 5,
        RegionVarBind = 6
    }

    private struct TrailEntry
    {
        public TrailKind Kind;
        public int Index;
        public int PrevInt;
        public byte PrevFlags;
        public TypeRef PrevType;
        public CompileTimeLiteralType? PrevLiteral;
        public LifetimeRef PrevRegion;
    }

    private TypeVarEntry[] typeVars = [];
    private int typeVarCount;

    private RegionVarEntry[] regionVars = [];
    private int regionVarCount;

    private TrailEntry[] trail = [];
    private int trailCount;

    private int snapshotDepth;

    private List<LazyLocalEntry>? lazyLocals;
    private Dictionary<LocalVariableSymbol, LazyLocalEntry>? lazyLocalBySymbol;
    private List<DeferredObligation>? deferredObligations;
    private Dictionary<Expression, int>? literalExprVars;
    private List<(Expression Expr, int VarId)>? trackedExpressions;

    /// <summary>Returns whether any type variables, region variables, lazy locals, or deferred obligations were recorded in the current body.</summary>
    public bool HasActiveState =>
        typeVarCount > 0 ||
        regionVarCount > 0 ||
        (lazyLocals is { Count: > 0 }) ||
        (deferredObligations is { Count: > 0 });

    /// <summary>Returns whether any lazy <c>let x;</c> locals exist in the current body.</summary>
    public bool HasLazyLocals => lazyLocals is { Count: > 0 };

    /// <summary>Number of allocated type variables in the current body.</summary>
    public int TypeVarCount => typeVarCount;

    /// <summary>Number of allocated region variables in the current body.</summary>
    public int RegionVarCount => regionVarCount;

    /// <summary>All lazy locals registered in the current body.</summary>
    public IReadOnlyList<LazyLocalEntry> LazyLocals => (IReadOnlyList<LazyLocalEntry>?)lazyLocals ?? [];

    /// <summary>All deferred obligations queued in the current body.</summary>
    public List<DeferredObligation> DeferredObligations => deferredObligations ??= [];

    /// <summary>Whether any deferred obligations are pending.</summary>
    public bool HasDeferredObligations => deferredObligations is { Count: > 0 };

    /// <summary>All expressions whose resolved type may contain type variables requiring final substitution.</summary>
    public IReadOnlyList<(Expression Expr, int VarId)> TrackedExpressions => (IReadOnlyList<(Expression, int)>?)trackedExpressions ?? [];

    /// <summary>Resets counters and clears references while retaining backing array capacity for reuse across bodies.</summary>
    public void Clear()
    {
        if (typeVarCount > 0)
            Array.Clear(typeVars, 0, typeVarCount);
        typeVarCount = 0;

        if (regionVarCount > 0)
            Array.Clear(regionVars, 0, regionVarCount);
        regionVarCount = 0;

        if (trailCount > 0)
            Array.Clear(trail, 0, trailCount);
        trailCount = 0;

        snapshotDepth = 0;
        lazyLocals?.Clear();
        lazyLocalBySymbol?.Clear();
        deferredObligations?.Clear();
        literalExprVars?.Clear();
        trackedExpressions?.Clear();
    }

    /// <summary>Allocates a fresh type inference variable <c>?T_id</c>, optionally tagged with a compile-time literal kind.</summary>
    public int NewTypeVar(CompileTimeLiteralType? literal = null)
    {
        if (typeVarCount == typeVars.Length)
            Array.Resize(ref typeVars, typeVars.Length == 0 ? 16 : typeVars.Length * 2);

        int id = typeVarCount++;
        typeVars[id] = new TypeVarEntry
        {
            ParentOrSelf = id,
            Rank = 0,
            Flags = literal is not null ? FlagHasLiteral : (byte)0,
            BoundType = default,
            Literal = literal
        };
        return id;
    }

    /// <summary>Allocates a fresh region/lifetime inference variable <c>?R_id</c>.</summary>
    public int NewRegionVar()
    {
        if (regionVarCount == regionVars.Length)
            Array.Resize(ref regionVars, regionVars.Length == 0 ? 16 : regionVars.Length * 2);

        int id = regionVarCount++;
        regionVars[id] = new RegionVarEntry
        {
            ParentOrSelf = id,
            Rank = 0,
            IsBound = false,
            BoundRegion = default
        };
        return id;
    }

    /// <summary>Registers a lazy <c>let x;</c> local variable and binds its symbol type to a fresh <see cref="TypeRef.TypeVar"/>.</summary>
    public LazyLocalEntry RegisterLazyLocal(LocalVariableSymbol local, VariableDeclaration decl, Scope scope, SymbolHandle containingFunction)
    {
        int varId = NewTypeVar();
        var entry = new LazyLocalEntry(varId, local, decl, scope, containingFunction);
        local.Type = TypeRef.TypeVar(varId);
        lazyLocals ??= [];
        lazyLocalBySymbol ??= [];
        lazyLocals.Add(entry);
        lazyLocalBySymbol[local] = entry;
        return entry;
    }

    /// <summary>Tries to look up the lazy-local entry for <paramref name="local"/>.</summary>
    public bool TryGetLazyLocal(LocalVariableSymbol local, out LazyLocalEntry? entry)
    {
        if (lazyLocalBySymbol is null)
        {
            entry = null;
            return false;
        }
        return lazyLocalBySymbol.TryGetValue(local, out entry);
    }

    /// <summary>Records an expression whose type references a type variable so final substitution updates it directly.</summary>
    public void TrackExpression(Expression expr, int varId)
    {
        trackedExpressions ??= [];
        trackedExpressions.Add((expr, varId));
    }

    /// <summary>Records a literal expression associated with a literal-tagged type variable.</summary>
    public void TrackLiteralExpression(Expression expr, int varId)
    {
        literalExprVars ??= [];
        literalExprVars[expr] = varId;
    }

    /// <summary>Queues a deferred obligation to be re-checked as type variables resolve.</summary>
    public void AddDeferredObligation(DeferredObligation obligation)
    {
        deferredObligations ??= [];
        deferredObligations.Add(obligation);
    }

    /// <summary>Creates an O(1) rollback snapshot for backtracking solver queries.</summary>
    public InferenceSnapshot Snapshot()
    {
        snapshotDepth++;
        return new InferenceSnapshot(typeVarCount, regionVarCount, trailCount);
    }

    /// <summary>Restores the inference tables to the exact state captured by <paramref name="snapshot"/> in O(delta) time.</summary>
    public void Rollback(InferenceSnapshot snapshot)
    {
        while (trailCount > snapshot.TrailLength)
        {
            var t = trail[--trailCount];
            switch (t.Kind)
            {
                case TrailKind.TypeVarParent:
                    typeVars[t.Index].ParentOrSelf = t.PrevInt;
                    break;
                case TrailKind.TypeVarRank:
                    typeVars[t.Index].Rank = t.PrevInt;
                    break;
                case TrailKind.TypeVarBind:
                    typeVars[t.Index].Flags = t.PrevFlags;
                    typeVars[t.Index].BoundType = t.PrevType;
                    break;
                case TrailKind.TypeVarLiteral:
                    typeVars[t.Index].Flags = t.PrevFlags;
                    typeVars[t.Index].Literal = t.PrevLiteral;
                    break;
                case TrailKind.RegionVarParent:
                    regionVars[t.Index].ParentOrSelf = t.PrevInt;
                    break;
                case TrailKind.RegionVarRank:
                    regionVars[t.Index].Rank = t.PrevInt;
                    break;
                case TrailKind.RegionVarBind:
                    regionVars[t.Index].IsBound = t.PrevInt != 0;
                    regionVars[t.Index].BoundRegion = t.PrevRegion;
                    break;
            }
        }

        if (typeVarCount > snapshot.TypeVarCount)
        {
            Array.Clear(typeVars, snapshot.TypeVarCount, typeVarCount - snapshot.TypeVarCount);
            typeVarCount = snapshot.TypeVarCount;
        }

        if (regionVarCount > snapshot.RegionVarCount)
        {
            Array.Clear(regionVars, snapshot.RegionVarCount, regionVarCount - snapshot.RegionVarCount);
            regionVarCount = snapshot.RegionVarCount;
        }

        if (snapshotDepth > 0)
            snapshotDepth--;
    }

    /// <summary>Commits an active snapshot without undoing its bindings.</summary>
    public void CommitSnapshot()
    {
        if (snapshotDepth > 0)
            snapshotDepth--;
    }

    private void PushTrail(in TrailEntry entry)
    {
        if (snapshotDepth == 0)
            return;
        if (trailCount == trail.Length)
            Array.Resize(ref trail, trail.Length == 0 ? 32 : trail.Length * 2);
        trail[trailCount++] = entry;
    }

    /// <summary>Finds the canonical union-find root for type variable <paramref name="id"/>.</summary>
    public int FindTypeVar(int id)
    {
        int root = id;
        while (root < typeVarCount && typeVars[root].ParentOrSelf != root)
            root = typeVars[root].ParentOrSelf;

        if (snapshotDepth == 0)
        {
            int cur = id;
            while (cur != root && cur < typeVarCount)
            {
                int next = typeVars[cur].ParentOrSelf;
                typeVars[cur].ParentOrSelf = root;
                cur = next;
            }
        }

        return root;
    }

    /// <summary>Finds the canonical union-find root for region variable <paramref name="id"/>.</summary>
    public int FindRegionVar(int id)
    {
        int root = id;
        while (root < regionVarCount && regionVars[root].ParentOrSelf != root)
            root = regionVars[root].ParentOrSelf;

        if (snapshotDepth == 0)
        {
            int cur = id;
            while (cur != root && cur < regionVarCount)
            {
                int next = regionVars[cur].ParentOrSelf;
                regionVars[cur].ParentOrSelf = root;
                cur = next;
            }
        }

        return root;
    }

    /// <summary>Returns the optional compile-time literal tag attached to the root of <paramref name="id"/>.</summary>
    public CompileTimeLiteralType? GetTypeVarLiteral(int id)
    {
        int root = FindTypeVar(id);
        if (root >= typeVarCount)
            return null;
        return (typeVars[root].Flags & FlagHasLiteral) != 0 ? typeVars[root].Literal : null;
    }

    /// <summary>
    /// If <paramref name="type"/> is an unbound literal-tagged <see cref="TypeRefKind.TypeVar"/>,
    /// returns its <see cref="TypeRef.Literal"/> type so operator/member lookups see the literal kind directly.
    /// </summary>
    public TypeRef UnwrapLiteralTag(TypeRef type)
    {
        type = ResolveShallow(type);
        if (type.IsTypeVar && GetTypeVarLiteral(type.TypeVarId) is { } lit)
            return TypeRef.Literal(lit);
        return type;
    }

    /// <summary>Returns whether type variable <paramref name="id"/> is already bound to a concrete/non-var type.</summary>
    public bool TryGetBoundType(int id, out TypeRef boundType)
    {
        int root = FindTypeVar(id);
        if (root < typeVarCount && (typeVars[root].Flags & FlagBound) != 0)
        {
            boundType = typeVars[root].BoundType;
            return true;
        }
        boundType = default;
        return false;
    }

    /// <summary>Follows top-level <see cref="TypeRefKind.TypeVar"/> links without recursing into type constructors.</summary>
    public TypeRef ResolveShallow(TypeRef type)
    {
        int guard = 0;
        while (type.IsTypeVar && guard++ < 128)
        {
            int root = FindTypeVar(type.TypeVarId);
            if (root >= typeVarCount)
                return type;
            if ((typeVars[root].Flags & FlagBound) != 0)
                type = typeVars[root].BoundType;
            else
                return TypeRef.TypeVar(root);
        }
        return type;
    }

    /// <summary>Recursively substitutes all bound type variables throughout <paramref name="type"/>.</summary>
    public TypeRef ResolveDeep(TypeRef type, ResolutionContext? context = null)
    {
        if (typeVarCount == 0)
            return type;

        return ResolveDeepCore(type, depth: 0);
    }

    private TypeRef ResolveDeepCore(TypeRef type, int depth)
    {
        if (depth > 64)
            return type;

        type = ResolveShallow(type);
        if (type.IsTypeVar || type.SpecialType is null)
            return type;

        switch (type.SpecialType)
        {
            case PointerSemanticType ptr:
            {
                var e = ResolveDeepCore(ptr.ElementType, depth + 1);
                return e.Equals(ptr.ElementType) ? type : TypeRef.Pointer(e, ptr.IsMutable);
            }
            case ReferenceSemanticType rf:
            {
                var e = ResolveDeepCore(rf.ElementType, depth + 1);
                return e.Equals(rf.ElementType) ? type : TypeRef.Reference(e, rf.IsMutable, rf.Lifetime, isOut: rf.IsOut);
            }
            case ManagedReferenceSemanticType mrf:
            {
                var e = ResolveDeepCore(mrf.ElementType, depth + 1);
                return e.Equals(mrf.ElementType) ? type : TypeRef.ManagedReference(e, mrf.IsMutable, isOut: mrf.IsOut);
            }
            case AliasSemanticType al:
            {
                var e = ResolveDeepCore(al.TargetType, depth + 1);
                return e.Equals(al.TargetType) ? type : TypeRef.Alias(e, al.IsMutable, al.IsUnsafe, al.Lifetime, al.IsRValue, isOut: al.IsOut);
            }
            case SliceSemanticType sl:
            {
                var e = ResolveDeepCore(sl.ElementType, depth + 1);
                return e.Equals(sl.ElementType) ? type : TypeRef.Slice(e, sl.Dimension, type.Handle);
            }
            case ArraySemanticType arr:
            {
                var e = ResolveDeepCore(arr.ElementType, depth + 1);
                return e.Equals(arr.ElementType) ? type : TypeRef.Array(e, [.. arr.Sizes], type.Handle);
            }
            case OptionalSemanticType opt:
            {
                var e = ResolveDeepCore(opt.ElementType, depth + 1);
                return e.Equals(opt.ElementType) ? type : TypeRef.Optional(e, type.Handle);
            }
            case TupleSemanticType tup:
            {
                List<TupleElement>? updated = null;
                for (int i = 0; i < tup.Elements.Count; i++)
                {
                    var el = tup.Elements[i];
                    var re = ResolveDeepCore(el.Type, depth + 1);
                    if (!re.Equals(el.Type))
                    {
                        updated ??= new List<TupleElement>(tup.Elements);
                        updated[i] = new TupleElement(re, el.Name);
                    }
                }
                return updated is null ? type : TypeRef.Tuple(updated, type.Handle);
            }
            case GenericSemanticType gen:
            {
                List<TypeRef>? updated = null;
                for (int i = 0; i < gen.TypeArguments.Count; i++)
                {
                    var a = gen.TypeArguments[i];
                    var ra = ResolveDeepCore(a, depth + 1);
                    if (!ra.Equals(a))
                    {
                        updated ??= new List<TypeRef>(gen.TypeArguments);
                        updated[i] = ra;
                    }
                }
                return updated is null ? type : TypeRef.Generic(gen.TargetHandle, gen.TargetName, updated);
            }
            case FunctionSemanticType fn:
            {
                var rr = ResolveDeepCore(fn.ReturnType, depth + 1);
                List<TypeRef>? updated = null;
                for (int i = 0; i < fn.ParameterTypes.Count; i++)
                {
                    var p = fn.ParameterTypes[i];
                    var rp = ResolveDeepCore(p, depth + 1);
                    if (!rp.Equals(p))
                    {
                        updated ??= new List<TypeRef>(fn.ParameterTypes);
                        updated[i] = rp;
                    }
                }
                return (updated is null && rr.Equals(fn.ReturnType))
                    ? type
                    : fn.IsMethod
                        ? TypeRef.Method(rr, updated ?? fn.ParameterTypes)
                        : TypeRef.Function(rr, updated ?? fn.ParameterTypes);
            }
            default:
                return type;
        }
    }

    /// <summary>Returns whether <paramref name="type"/> contains any <see cref="TypeRefKind.TypeVar"/>.</summary>
    public static bool ContainsTypeVar(TypeRef type)
    {
        if (type.IsTypeVar)
            return true;
        return type.SpecialType switch
        {
            PointerSemanticType ptr => ContainsTypeVar(ptr.ElementType),
            ReferenceSemanticType rf => ContainsTypeVar(rf.ElementType),
            ManagedReferenceSemanticType mrf => ContainsTypeVar(mrf.ElementType),
            AliasSemanticType al => ContainsTypeVar(al.TargetType),
            SliceSemanticType sl => ContainsTypeVar(sl.ElementType),
            ArraySemanticType arr => ContainsTypeVar(arr.ElementType),
            OptionalSemanticType opt => ContainsTypeVar(opt.ElementType),
            TupleSemanticType tup => ContainsTypeVarAny(tup.Elements),
            GenericSemanticType gen => ContainsTypeVarAny(gen.TypeArguments),
            FunctionSemanticType fn => ContainsTypeVar(fn.ReturnType) || ContainsTypeVarAny(fn.ParameterTypes),
            _ => false
        };
    }

    private static bool ContainsTypeVarAny(IReadOnlyList<TupleElement> list)
    {
        for (int i = 0; i < list.Count; i++)
            if (ContainsTypeVar(list[i].Type))
                return true;
        return false;
    }

    private static bool ContainsTypeVarAny(IReadOnlyList<TypeRef> list)
    {
        for (int i = 0; i < list.Count; i++)
            if (ContainsTypeVar(list[i]))
                return true;
        return false;
    }

    /// <summary>Returns whether type variable <paramref name="varId"/> occurs anywhere inside <paramref name="type"/> (preventing infinite types).</summary>
    public bool OccursCheck(int varId, TypeRef type)
    {
        int root = FindTypeVar(varId);
        return OccursCheckCore(root, type, depth: 0);
    }

    private bool OccursCheckCore(int rootId, TypeRef type, int depth)
    {
        if (depth > 64)
            return true;

        type = ResolveShallow(type);
        if (type.IsTypeVar)
            return FindTypeVar(type.TypeVarId) == rootId;

        if (type.SpecialType is null)
            return false;

        return type.SpecialType switch
        {
            PointerSemanticType ptr => OccursCheckCore(rootId, ptr.ElementType, depth + 1),
            ReferenceSemanticType rf => OccursCheckCore(rootId, rf.ElementType, depth + 1),
            ManagedReferenceSemanticType mrf => OccursCheckCore(rootId, mrf.ElementType, depth + 1),
            AliasSemanticType al => OccursCheckCore(rootId, al.TargetType, depth + 1),
            SliceSemanticType sl => OccursCheckCore(rootId, sl.ElementType, depth + 1),
            ArraySemanticType arr => OccursCheckCore(rootId, arr.ElementType, depth + 1),
            OptionalSemanticType opt => OccursCheckCore(rootId, opt.ElementType, depth + 1),
            TupleSemanticType tup => OccursCheckAny(rootId, tup.Elements, depth + 1),
            GenericSemanticType gen => OccursCheckAny(rootId, gen.TypeArguments, depth + 1),
            FunctionSemanticType fn => OccursCheckCore(rootId, fn.ReturnType, depth + 1) || OccursCheckAny(rootId, fn.ParameterTypes, depth + 1),
            _ => false
        };
    }

    private bool OccursCheckAny(int rootId, IReadOnlyList<TupleElement> list, int depth)
    {
        for (int i = 0; i < list.Count; i++)
            if (OccursCheckCore(rootId, list[i].Type, depth))
                return true;
        return false;
    }

    private bool OccursCheckAny(int rootId, IReadOnlyList<TypeRef> list, int depth)
    {
        for (int i = 0; i < list.Count; i++)
            if (OccursCheckCore(rootId, list[i], depth))
                return true;
        return false;
    }

    /// <summary>
    /// Attempts to unify <paramref name="a"/> and <paramref name="b"/>, recording bindings (trail-logged if inside a snapshot)
    /// and enforcing occurs check and literal-kind compatibility.
    /// </summary>
    public bool TryUnify(
        TypeRef a,
        TypeRef b,
        ResolutionContext context,
        Func<CompileTimeLiteralType, TypeRef, bool>? isLiteralCompatible,
        out UnifyFailureKind failure)
    {
        failure = UnifyFailureKind.None;

        a = ResolveShallow(a);
        b = ResolveShallow(b);

        if (a.IsError || b.IsError)
            return true;
        if ((a.IsUnresolved && !ContainsTypeVar(a)) || (b.IsUnresolved && !ContainsTypeVar(b)))
            return true;

        // Bottom type `Never` unifies/coerces to any type variable without constraining it.
        if (a.IsNever(context) || b.IsNever(context))
            return true;

        if (a.IsTypeVar && b.IsTypeVar)
        {
            int ra = FindTypeVar(a.TypeVarId);
            int rb = FindTypeVar(b.TypeVarId);
            if (ra == rb)
                return true;

            var la = (typeVars[ra].Flags & FlagHasLiteral) != 0 ? typeVars[ra].Literal : null;
            var lb = (typeVars[rb].Flags & FlagHasLiteral) != 0 ? typeVars[rb].Literal : null;
            if (la is not null && lb is not null && la.LiteralKind != lb.LiteralKind)
            {
                failure = UnifyFailureKind.LiteralKindMismatch;
                return false;
            }

            // Union by rank.
            int keep = ra;
            int drop = rb;
            if (typeVars[ra].Rank < typeVars[rb].Rank)
            {
                keep = rb;
                drop = ra;
            }
            else if (typeVars[ra].Rank == typeVars[rb].Rank)
            {
                PushTrail(new TrailEntry { Kind = TrailKind.TypeVarRank, Index = keep, PrevInt = typeVars[keep].Rank });
                typeVars[keep].Rank++;
            }

            PushTrail(new TrailEntry { Kind = TrailKind.TypeVarParent, Index = drop, PrevInt = typeVars[drop].ParentOrSelf });
            typeVars[drop].ParentOrSelf = keep;

            // Preserve literal tag if present on the merged-away root.
            if ((typeVars[keep].Flags & FlagHasLiteral) == 0 && (typeVars[drop].Flags & FlagHasLiteral) != 0)
            {
                PushTrail(new TrailEntry
                {
                    Kind = TrailKind.TypeVarLiteral,
                    Index = keep,
                    PrevFlags = typeVars[keep].Flags,
                    PrevLiteral = typeVars[keep].Literal
                });
                typeVars[keep].Flags |= FlagHasLiteral;
                typeVars[keep].Literal = typeVars[drop].Literal;
            }

            return true;
        }

        if (a.IsTypeVar)
            return BindTypeVar(a.TypeVarId, b, context, isLiteralCompatible, out failure);

        if (b.IsTypeVar)
            return BindTypeVar(b.TypeVarId, a, context, isLiteralCompatible, out failure);

        // Literal vs concrete.
        if (a.IsLiteral && b.IsLiteral)
        {
            if (a.AsLiteral!.LiteralKind != b.AsLiteral!.LiteralKind)
            {
                failure = UnifyFailureKind.LiteralKindMismatch;
                return false;
            }
            return true;
        }
        if (a.IsLiteral && isLiteralCompatible is not null)
        {
            if (!isLiteralCompatible(a.AsLiteral!, b))
            {
                failure = UnifyFailureKind.LiteralKindMismatch;
                return false;
            }
            return true;
        }
        if (b.IsLiteral && isLiteralCompatible is not null)
        {
            if (!isLiteralCompatible(b.AsLiteral!, a))
            {
                failure = UnifyFailureKind.LiteralKindMismatch;
                return false;
            }
            return true;
        }

        if (a.Equals(b))
            return true;

        // Structural unification for compound types.
        if (a.SpecialType is not null && b.SpecialType is not null && a.SpecialType.Kind == b.SpecialType.Kind)
        {
            switch (a.SpecialType)
            {
                case PointerSemanticType pa when b.SpecialType is PointerSemanticType pb && pa.IsMutable == pb.IsMutable:
                    return TryUnify(pa.ElementType, pb.ElementType, context, isLiteralCompatible, out failure);
                case ReferenceSemanticType ra when b.SpecialType is ReferenceSemanticType rb && ra.IsMutable == rb.IsMutable:
                    return TryUnify(ra.ElementType, rb.ElementType, context, isLiteralCompatible, out failure);
                case ManagedReferenceSemanticType ma when b.SpecialType is ManagedReferenceSemanticType mb && ma.IsMutable == mb.IsMutable:
                    return TryUnify(ma.ElementType, mb.ElementType, context, isLiteralCompatible, out failure);
                case AliasSemanticType aa when b.SpecialType is AliasSemanticType ab && aa.IsMutable == ab.IsMutable && aa.IsUnsafe == ab.IsUnsafe:
                    return TryUnify(aa.TargetType, ab.TargetType, context, isLiteralCompatible, out failure);
                case SliceSemanticType sa when b.SpecialType is SliceSemanticType sb && sa.Dimension == sb.Dimension:
                    return TryUnify(sa.ElementType, sb.ElementType, context, isLiteralCompatible, out failure);
                case ArraySemanticType aa when b.SpecialType is ArraySemanticType ab && aa.Sizes.Count == ab.Sizes.Count:
                    for (int i = 0; i < aa.Sizes.Count; i++)
                    {
                        if (aa.Sizes[i] != ab.Sizes[i])
                        {
                            failure = UnifyFailureKind.TypeMismatch;
                            return false;
                        }
                    }
                    return TryUnify(aa.ElementType, ab.ElementType, context, isLiteralCompatible, out failure);
                case OptionalSemanticType oa when b.SpecialType is OptionalSemanticType ob:
                    return TryUnify(oa.ElementType, ob.ElementType, context, isLiteralCompatible, out failure);
                case TupleSemanticType ta when b.SpecialType is TupleSemanticType tb && ta.Elements.Count == tb.Elements.Count:
                    for (int i = 0; i < ta.Elements.Count; i++)
                    {
                        if (!TryUnify(ta.Elements[i].Type, tb.Elements[i].Type, context, isLiteralCompatible, out failure))
                            return false;
                    }
                    return true;
                case GenericSemanticType ga when b.SpecialType is GenericSemanticType gb &&
                    context.UnwrapAlias(ga.TargetHandle) == context.UnwrapAlias(gb.TargetHandle) &&
                    ga.TypeArguments.Count == gb.TypeArguments.Count:
                    for (int i = 0; i < ga.TypeArguments.Count; i++)
                    {
                        if (!TryUnify(ga.TypeArguments[i], gb.TypeArguments[i], context, isLiteralCompatible, out failure))
                            return false;
                    }
                    return true;
                case FunctionSemanticType fa when b.SpecialType is FunctionSemanticType fb &&
                    fa.IsMethod == fb.IsMethod &&
                    fa.ParameterTypes.Count == fb.ParameterTypes.Count:
                    if (!TryUnify(fa.ReturnType, fb.ReturnType, context, isLiteralCompatible, out failure))
                        return false;
                    for (int i = 0; i < fa.ParameterTypes.Count; i++)
                    {
                        if (!TryUnify(fa.ParameterTypes[i], fb.ParameterTypes[i], context, isLiteralCompatible, out failure))
                            return false;
                    }
                    return true;
            }
        }

        if (a.IsAssignableFrom(b, context))
            return true;

        failure = UnifyFailureKind.TypeMismatch;
        return false;
    }

    private bool BindTypeVar(
        int varId,
        TypeRef target,
        ResolutionContext context,
        Func<CompileTimeLiteralType, TypeRef, bool>? isLiteralCompatible,
        out UnifyFailureKind failure)
    {
        failure = UnifyFailureKind.None;
        int root = FindTypeVar(varId);
        if (root >= typeVarCount)
            return true;

        if (OccursCheckCore(root, target, depth: 0))
        {
            failure = UnifyFailureKind.OccursCheck;
            return false;
        }

        if (target.IsLiteral && target.AsLiteral is { } targetLit)
        {
            if ((typeVars[root].Flags & FlagHasLiteral) != 0 && typeVars[root].Literal is { } curLit)
            {
                if (curLit.LiteralKind != targetLit.LiteralKind)
                {
                    failure = UnifyFailureKind.LiteralKindMismatch;
                    return false;
                }
                return true;
            }

            PushTrail(new TrailEntry
            {
                Kind = TrailKind.TypeVarLiteral,
                Index = root,
                PrevFlags = typeVars[root].Flags,
                PrevLiteral = typeVars[root].Literal
            });
            typeVars[root].Flags |= FlagHasLiteral;
            typeVars[root].Literal = targetLit;
            return true;
        }

        if ((typeVars[root].Flags & FlagHasLiteral) != 0 && typeVars[root].Literal is { } existingLit &&
            isLiteralCompatible is not null && !isLiteralCompatible(existingLit, target))
        {
            failure = UnifyFailureKind.LiteralKindMismatch;
            return false;
        }

        PushTrail(new TrailEntry
        {
            Kind = TrailKind.TypeVarBind,
            Index = root,
            PrevFlags = typeVars[root].Flags,
            PrevType = typeVars[root].BoundType
        });
        typeVars[root].Flags |= FlagBound;
        typeVars[root].BoundType = target;
        return true;
    }

    /// <summary>Unifies two region inference variables <paramref name="a"/> and <paramref name="b"/>.</summary>
    public bool TryUnifyRegions(int a, int b)
    {
        int ra = FindRegionVar(a);
        int rb = FindRegionVar(b);
        if (ra == rb)
            return true;

        if (regionVars[ra].IsBound && regionVars[rb].IsBound)
            return regionVars[ra].BoundRegion.Equals(regionVars[rb].BoundRegion);

        if (regionVars[ra].IsBound)
            return BindRegionVar(rb, regionVars[ra].BoundRegion);

        if (regionVars[rb].IsBound)
            return BindRegionVar(ra, regionVars[rb].BoundRegion);

        int keep = ra;
        int drop = rb;
        if (regionVars[ra].Rank < regionVars[rb].Rank)
        {
            keep = rb;
            drop = ra;
        }
        else if (regionVars[ra].Rank == regionVars[rb].Rank)
        {
            PushTrail(new TrailEntry { Kind = TrailKind.RegionVarRank, Index = keep, PrevInt = regionVars[keep].Rank });
            regionVars[keep].Rank++;
        }

        PushTrail(new TrailEntry { Kind = TrailKind.RegionVarParent, Index = drop, PrevInt = regionVars[drop].ParentOrSelf });
        regionVars[drop].ParentOrSelf = keep;
        return true;
    }

    /// <summary>Binds region variable <paramref name="varId"/> to a concrete <see cref="LifetimeRef"/>.</summary>
    public bool BindRegionVar(int varId, LifetimeRef region)
    {
        int root = FindRegionVar(varId);
        if (root >= regionVarCount)
            return true;
        if (regionVars[root].IsBound)
            return regionVars[root].BoundRegion.Equals(region);

        PushTrail(new TrailEntry
        {
            Kind = TrailKind.RegionVarBind,
            Index = root,
            PrevInt = 0,
            PrevRegion = regionVars[root].BoundRegion
        });
        regionVars[root].IsBound = true;
        regionVars[root].BoundRegion = region;
        return true;
    }
}
