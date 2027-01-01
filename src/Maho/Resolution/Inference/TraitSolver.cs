using System;
using System.Collections.Generic;
using EishoCodec;

namespace Maho.Resolution.Inference;

/// <summary>Outcome of a goal-directed trait solver query.</summary>
internal enum TraitSolveStatus : byte
{
    Satisfied = 0,
    Unsatisfied = 1,
    Cycle = 2,
    RecursionLimit = 3
}

/// <summary>
/// Trail-backed, memoized, goal-directed trait solver supporting:
/// <list type="bullet">
///   <item><description>Positive goals (<c>T : Trait</c>) including conditional blanket extensions with O(1) rollback.</description></item>
///   <item><description>Negative goals (<c>T : !Trait</c>) preserving Maho's no-global-orphan-rule soundness contract.</description></item>
///   <item><description>Coinductive <c>auto trait</c> structural propagation across structs, classes, enums, unions, and compounds.</description></item>
///   <item><description>Deterministic depth limit (<see cref="MaxDepth"/>) and ground-goal memoization.</description></item>
/// </list>
/// </summary>
internal sealed class TraitSolver
{
    public const int MaxDepth = 128;

    private readonly struct GoalKey : IEquatable<GoalKey>
    {
        public readonly TypeRef Target;
        public readonly SymbolHandle TraitHandle;
        public readonly bool IsNegative;

        public GoalKey(TypeRef target, SymbolHandle traitHandle, bool isNegative)
        {
            Target = target;
            TraitHandle = traitHandle;
            IsNegative = isNegative;
        }

        public bool Equals(GoalKey other) =>
            IsNegative == other.IsNegative &&
            TraitHandle == other.TraitHandle &&
            Target.Equals(other.Target);

        public override bool Equals(object? obj) => obj is GoalKey gk && Equals(gk);

        public override int GetHashCode() => HashCode.Combine(Target, TraitHandle, IsNegative);
    }

    private readonly ResolutionContext context;
    private readonly InferenceContext? inference;
    private readonly List<GoalKey> activeStack = [];
    private readonly Dictionary<GoalKey, TraitSolveStatus> memo = [];
    private bool cycleEncountered;

    public TraitSolver(ResolutionContext context, InferenceContext? inference = null)
    {
        this.context = context;
        this.inference = inference;
    }

    /// <summary>Proves a positive trait goal <c>target : traitHandle</c>.</summary>
    public TraitSolveStatus ProvePositive(TypeRef target, SymbolHandle traitHandle, int depth = 0) =>
        Solve(new GoalKey(NormalizeTarget(target), context.UnwrapAlias(traitHandle), isNegative: false), depth);

    /// <summary>Proves a negative trait goal <c>target : !traitHandle</c>.</summary>
    public TraitSolveStatus ProveNegative(TypeRef target, SymbolHandle traitHandle, int depth = 0) =>
        Solve(new GoalKey(NormalizeTarget(target), context.UnwrapAlias(traitHandle), isNegative: true), depth);

    private TypeRef NormalizeTarget(TypeRef target)
    {
        if (inference is not null)
            target = inference.ResolveDeep(target);
        return context.UnwrapAlias(target);
    }

    private TraitSolveStatus Solve(GoalKey key, int depth)
    {
        if (depth >= MaxDepth)
            return TraitSolveStatus.RecursionLimit;

        if (key.Target.IsError || key.Target.IsUnresolved || key.Target.IsInferred)
            return TraitSolveStatus.Satisfied;

        // Ground-goal memoization (skip when inside a cycle-sensitive inference context).
        bool isGround = inference is null || !InferenceContext.ContainsTypeVar(key.Target);
        if (isGround && memo.TryGetValue(key, out var cached))
            return cached;

        var traitSym = context.GetTypeSymbol(key.TraitHandle);
        bool isAutoTrait = traitSym?.Flags.HasFlag(TypeFlags.Auto) == true;

        // Cycle check against active stack (flat linear scan is fast for shallow stacks).
        for (int i = activeStack.Count - 1; i >= 0; i--)
        {
            if (activeStack[i].Equals(key))
            {
                if (isAutoTrait)
                {
                    cycleEncountered = true;
                    return TraitSolveStatus.Satisfied;
                }
                return TraitSolveStatus.Cycle;
            }
        }

        bool prevCycle = cycleEncountered;
        cycleEncountered = false;
        activeStack.Add(key);

        TraitSolveStatus result;
        try
        {
            result = key.IsNegative
                ? SolveNegativeCore(key.Target, key.TraitHandle, traitSym, isAutoTrait, depth)
                : SolvePositiveCore(key.Target, key.TraitHandle, traitSym, isAutoTrait, depth);
        }
        finally
        {
            activeStack.RemoveAt(activeStack.Count - 1);
        }

        bool hitCycle = cycleEncountered;
        cycleEncountered = prevCycle || hitCycle;

        if (isGround && !hitCycle && result != TraitSolveStatus.RecursionLimit)
            memo[key] = result;

        return result;
    }

    private TraitSolveStatus SolveNegativeCore(
        TypeRef target,
        SymbolHandle traitH,
        TypeSymbol? traitSym,
        bool isAutoTrait,
        int depth)
    {
        // 1. Closed/intrinsic traits: Sized, Managed, Struct, Class.
        if (context.DiscoveredIntrinsics.TryGetKind(traitH, out var ik))
        {
            switch (ik)
            {
                case IntrinsicTypeKind.Sized:
                    {
                        if (target.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
                            context.GetGenericParameterSymbol(gpH) is { } gp)
                        {
                            return gp.RequiresUnsized(context) ? TraitSolveStatus.Satisfied : TraitSolveStatus.Unsatisfied;
                        }
                        return target.IsKnownUnsized(context) ? TraitSolveStatus.Satisfied : TraitSolveStatus.Unsatisfied;
                    }
                case IntrinsicTypeKind.Managed:
                    {
                        if (target.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
                            context.GetGenericParameterSymbol(gpH) is { } gp)
                        {
                            return gp.RequiresUnmanaged(context) ? TraitSolveStatus.Satisfied : TraitSolveStatus.Unsatisfied;
                        }
                        return !DeclarationResolutionPass.IsManagedType(context, target)
                            ? TraitSolveStatus.Satisfied
                            : TraitSolveStatus.Unsatisfied;
                    }
                case IntrinsicTypeKind.Struct:
                    return !DeclarationResolutionPass.IsStructTypeArgument(context, target)
                        ? TraitSolveStatus.Satisfied
                        : TraitSolveStatus.Unsatisfied;
                case IntrinsicTypeKind.Class:
                    return !DeclarationResolutionPass.IsClassTypeArgument(context, target)
                        ? TraitSolveStatus.Satisfied
                        : TraitSolveStatus.Unsatisfied;
            }
        }

        // 2. Generic parameter: only provably !Trait if explicitly carrying `T : !Trait`.
        if (target.Handle is { Kind: SymbolKind.GenericParameter } targetGpH &&
            context.GetGenericParameterSymbol(targetGpH) is { } targetGp)
        {
            return targetGp.HasExplicitBound(context, traitH, TraitBoundPolarity.Negative)
                ? TraitSolveStatus.Satisfied
                : TraitSolveStatus.Unsatisfied;
        }

        // 3. Explicit negative impl on the type itself or matching negative extension.
        if (HasExplicitNegativeImpl(target, traitH, depth))
            return TraitSolveStatus.Satisfied;

        // 4. For auto traits, if any constituent field/variant is provably !AutoTrait, the aggregate is !AutoTrait.
        if (isAutoTrait)
        {
            var autoStatus = CheckAutoTraitNegative(target, traitH, depth);
            if (autoStatus != TraitSolveStatus.Unsatisfied)
                return autoStatus;
        }

        // 5. For sealed/closed traits (Maho default for traits without 'unsealed'), membership is closed within the declaring module.
        if (traitSym is not null && (traitSym.Flags.HasFlag(TypeFlags.Sealed) || traitSym.Flags.HasFlag(TypeFlags.Closed)))
        {
            var pos = SolvePositiveCore(target, traitH, traitSym, isAutoTrait: false, depth + 1);
            if (pos == TraitSolveStatus.RecursionLimit)
                return TraitSolveStatus.RecursionLimit;
            return pos == TraitSolveStatus.Satisfied ? TraitSolveStatus.Unsatisfied : TraitSolveStatus.Satisfied;
        }

        // 6. Ordinary unsealed traits: NEVER prove !Trait by absence of impls (no global orphan rule!).
        return TraitSolveStatus.Unsatisfied;
    }

    private TraitSolveStatus SolvePositiveCore(
        TypeRef target,
        SymbolHandle traitH,
        TypeSymbol? traitSym,
        bool isAutoTrait,
        int depth)
    {
        // 1. Check explicit negative opt-out on auto traits / intrinsic markers first.
        if (isAutoTrait && HasExplicitNegativeImpl(target, traitH, depth))
            return TraitSolveStatus.Unsatisfied;

        // 2. Built-in layout/category/transfer intrinsics.
        if (context.IsBuiltInLayoutTrait(traitH))
        {
            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH) && traitH == sizedH)
                return target.IsSized(context) ? TraitSolveStatus.Satisfied : TraitSolveStatus.Unsatisfied;
            return TraitSolveStatus.Satisfied;
        }
        if (DeclarationResolutionPass.TrySatisfiesCategoryMarkerConstraint(context, target, traitH, out bool catSat))
            return catSat ? TraitSolveStatus.Satisfied : TraitSolveStatus.Unsatisfied;
        if (DeclarationResolutionPass.TrySatisfiesTransferHierarchyConstraint(context, target, traitH, out bool trSat))
            return trSat ? TraitSolveStatus.Satisfied : TraitSolveStatus.Unsatisfied;

        // 3. Explicit positive bound on a generic parameter (including supertraits).
        if (target.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            context.GetGenericParameterSymbol(gpH) is { } gp)
        {
            if (gp.HasExplicitBound(context, traitH, TraitBoundPolarity.Positive))
                return TraitSolveStatus.Satisfied;
            if (DeclarationResolutionPass.SatisfiesConstraint(context, gpH, traitH, []))
                return TraitSolveStatus.Satisfied;
            return TraitSolveStatus.Unsatisfied;
        }

        // 3b. Opaque return types (`some Trait`, async `Future<T>`) satisfy their declared trait and supertraits.
        if (target.SpecialType is OpaqueSemanticType op &&
            op.TargetTrait.Handle is { } opTraitH &&
            (context.UnwrapAlias(opTraitH) == traitH || TypeRef.IsSubtypeOf(context.UnwrapAlias(opTraitH), traitH, context)))
        {
            return TraitSolveStatus.Satisfied;
        }

        // 4. Direct/extension conformances with backtracking snapshot on sub-obligations.
        if (HasMatchingPositiveConformance(target, traitH, depth))
            return TraitSolveStatus.Satisfied;

        // 5. Auto-trait structural propagation (coinductive).
        if (isAutoTrait)
            return CheckAutoTraitPositive(target, traitH, depth);

        return TraitSolveStatus.Unsatisfied;
    }

    private bool HasExplicitNegativeImpl(TypeRef target, SymbolHandle traitH, int depth)
    {
        var unwrapped = TypeRef.UnwrapDyn(target);
        SymbolHandle concreteH = default;
        GenericSemanticType? genInst = null;

        if (unwrapped.SpecialType is GenericSemanticType g)
        {
            concreteH = context.UnwrapAlias(g.TargetHandle);
            genInst = g;
        }
        else if (unwrapped.Handle is { } h)
        {
            concreteH = context.UnwrapAlias(h);
        }

        if (concreteH != default && context.GetSymbol(concreteH) is TypeSymbol ts)
        {
            for (int i = 0; i < ts.NegativeBases.Count; i++)
            {
                if (ts.NegativeBases[i].Handle is { } nbh && context.UnwrapAlias(nbh) == traitH)
                    return true;
            }
        }

        // Check negative extensions (both concrete and conditional generic).
        var exts = context.ExtensionSymbols;
        for (int i = 0; i < exts.Count; i++)
        {
            var ext = exts[i];
            if (ext.NegativeBases.Count == 0)
                continue;

            bool matchesTrait = false;
            for (int nb = 0; nb < ext.NegativeBases.Count; nb++)
            {
                if (ext.NegativeBases[nb].Handle is { } nbh && context.UnwrapAlias(nbh) == traitH)
                {
                    matchesTrait = true;
                    break;
                }
            }
            if (!matchesTrait)
                continue;

            if (ext.GenericParameters.Count == 0)
            {
                if (ext.TargetTypeRef.Equals(unwrapped))
                    return true;
                continue;
            }

            if (genInst is not null &&
                ext.TargetTypeRef.SpecialType is GenericSemanticType extGen &&
                context.UnwrapAlias(extGen.TargetHandle) == concreteH &&
                extGen.TypeArguments.Count == genInst.TypeArguments.Count)
            {
                var subst = new Dictionary<SymbolHandle, TypeRef>(ext.GenericParameters.Count);
                for (int a = 0; a < extGen.TypeArguments.Count; a++)
                {
                    if (extGen.TypeArguments[a].Handle is { Kind: SymbolKind.GenericParameter } gpH)
                        subst[gpH] = genInst.TypeArguments[a];
                }

                if (CheckExtensionBounds(ext, subst, depth + 1) == TraitSolveStatus.Satisfied)
                    return true;
            }
        }

        return false;
    }

    private bool HasMatchingPositiveConformance(TypeRef target, SymbolHandle traitH, int depth)
    {
        var lookup = context.ResolveTraitConformance(target, TypeRef.Resolved(traitH), explicitModuleQualifier: null, scope: null, containingFunction: default);
        if (lookup.Status == ResolutionContext.ConformanceLookupStatus.Found)
            return true;

        // Backtracking check over conditional blanket extensions for target.
        var snap = inference?.Snapshot();
        var exts = context.ExtensionSymbols;
        for (int i = 0; i < exts.Count; i++)
        {
            var ext = exts[i];
            if (ext.BaseTraits.Count == 0 || ext.GenericParameters.Count == 0)
                continue;

            bool implementsTrait = false;
            for (int b = 0; b < ext.BaseTraits.Count; b++)
            {
                if (ext.BaseTraits[b].Handle is { } bh &&
                    (context.UnwrapAlias(bh) == traitH || TypeRef.IsSubtypeOf(context.UnwrapAlias(bh), traitH, context)))
                {
                    implementsTrait = true;
                    break;
                }
            }
            if (!implementsTrait)
                continue;

            var attemptSnap = inference?.Snapshot();
            if (TryMatchExtensionTarget(ext, target, out var subst) &&
                CheckExtensionBounds(ext, subst, depth + 1) == TraitSolveStatus.Satisfied)
            {
                if (attemptSnap is { } cs)
                    inference!.CommitSnapshot();
                if (snap is { } os)
                    inference!.CommitSnapshot();
                return true;
            }

            if (attemptSnap is { } rs)
                inference!.Rollback(rs);
        }

        if (snap is { } os2)
            inference!.Rollback(os2);

        return false;
    }

    private bool TryMatchExtensionTarget(ExtensionSymbol ext, TypeRef target, out Dictionary<SymbolHandle, TypeRef> subst)
    {
        subst = new Dictionary<SymbolHandle, TypeRef>(ext.GenericParameters.Count);
        var extTarget = ext.TargetTypeRef;

        if (extTarget.Handle is { Kind: SymbolKind.GenericParameter } bareGpH &&
            ContainsGenericParam(ext.GenericParameters, bareGpH))
        {
            subst[bareGpH] = target;
            return true;
        }

        if (extTarget.SpecialType is GenericSemanticType extGen &&
            target.SpecialType is GenericSemanticType tgtGen &&
            context.UnwrapAlias(extGen.TargetHandle) == context.UnwrapAlias(tgtGen.TargetHandle) &&
            extGen.TypeArguments.Count == tgtGen.TypeArguments.Count)
        {
            for (int i = 0; i < extGen.TypeArguments.Count; i++)
            {
                if (extGen.TypeArguments[i].Handle is { Kind: SymbolKind.GenericParameter } gpH &&
                    ContainsGenericParam(ext.GenericParameters, gpH))
                {
                    subst[gpH] = tgtGen.TypeArguments[i];
                }
                else if (!extGen.TypeArguments[i].Equals(tgtGen.TypeArguments[i]))
                {
                    return false;
                }
            }
            return true;
        }

        return false;
    }

    private TraitSolveStatus CheckExtensionBounds(ExtensionSymbol ext, Dictionary<SymbolHandle, TypeRef> subst, int depth)
    {
        for (int i = 0; i < ext.GenericParameters.Count; i++)
        {
            var gpH = ext.GenericParameters[i];
            var gp = context.GetGenericParameterSymbol(gpH);
            if (gp is null || !subst.TryGetValue(gpH, out var argType))
                continue;

            for (int b = 0; b < gp.TraitBounds.Count; b++)
            {
                var bound = gp.TraitBounds[b];
                if (bound.Polarity == TraitBoundPolarity.Relaxed)
                    continue;
                if (bound.Trait.Handle is not { } bh)
                    continue;

                var effBoundH = context.UnwrapAlias(bh);
                var status = bound.Polarity == TraitBoundPolarity.Negative
                    ? ProveNegative(argType, effBoundH, depth)
                    : ProvePositive(argType, effBoundH, depth);

                if (status != TraitSolveStatus.Satisfied)
                    return status;
            }
        }

        return TraitSolveStatus.Satisfied;
    }

    private TraitSolveStatus CheckAutoTraitPositive(TypeRef target, SymbolHandle traitH, int depth)
    {
        if (target.SpecialType is not null)
        {
            switch (target.SpecialType)
            {
                case FunctionSemanticType:
                    return TraitSolveStatus.Satisfied;
                case PointerSemanticType p:
                    return ProvePositive(p.ElementType, traitH, depth + 1);
                case ReferenceSemanticType r:
                    return ProvePositive(r.ElementType, traitH, depth + 1);
                case ManagedReferenceSemanticType mr:
                    return ProvePositive(mr.ElementType, traitH, depth + 1);
                case AliasSemanticType a:
                    return ProvePositive(a.TargetType, traitH, depth + 1);
                case SliceSemanticType s:
                    return ProvePositive(s.ElementType, traitH, depth + 1);
                case ArraySemanticType arr:
                    return ProvePositive(arr.ElementType, traitH, depth + 1);
                case OptionalSemanticType opt:
                    return ProvePositive(opt.ElementType, traitH, depth + 1);
                case TupleSemanticType tup:
                    for (int i = 0; i < tup.Elements.Count; i++)
                    {
                        var st = ProvePositive(tup.Elements[i].Type, traitH, depth + 1);
                        if (st != TraitSolveStatus.Satisfied)
                            return st;
                    }
                    return TraitSolveStatus.Satisfied;
                case DynSemanticType dyn:
                    if (dyn.TargetType.Handle is { } dh)
                    {
                        var u = context.UnwrapAlias(dh);
                        if (u == traitH || TypeRef.IsSubtypeOf(u, traitH, context))
                            return TraitSolveStatus.Satisfied;
                    }
                    for (int i = 0; i < dyn.ComposedTypes.Count; i++)
                    {
                        if (dyn.ComposedTypes[i].Handle is { } ch)
                        {
                            var u = context.UnwrapAlias(ch);
                            if (u == traitH || TypeRef.IsSubtypeOf(u, traitH, context))
                                return TraitSolveStatus.Satisfied;
                        }
                    }
                    return TraitSolveStatus.Unsatisfied;
                case GenericSemanticType gen:
                    return CheckNominalAutoTrait(context.UnwrapAlias(gen.TargetHandle), gen, traitH, isNegativeQuery: false, depth + 1);
            }
        }

        if (target.Handle is { } h)
            return CheckNominalAutoTrait(context.UnwrapAlias(h), null, traitH, isNegativeQuery: false, depth + 1);

        return TraitSolveStatus.Satisfied;
    }

    private TraitSolveStatus CheckAutoTraitNegative(TypeRef target, SymbolHandle traitH, int depth)
    {
        if (target.SpecialType is not null)
        {
            switch (target.SpecialType)
            {
                case FunctionSemanticType:
                    return TraitSolveStatus.Unsatisfied;
                case PointerSemanticType p:
                    return ProveNegative(p.ElementType, traitH, depth + 1);
                case ReferenceSemanticType r:
                    return ProveNegative(r.ElementType, traitH, depth + 1);
                case ManagedReferenceSemanticType mr:
                    return ProveNegative(mr.ElementType, traitH, depth + 1);
                case AliasSemanticType a:
                    return ProveNegative(a.TargetType, traitH, depth + 1);
                case SliceSemanticType s:
                    return ProveNegative(s.ElementType, traitH, depth + 1);
                case ArraySemanticType arr:
                    return ProveNegative(arr.ElementType, traitH, depth + 1);
                case OptionalSemanticType opt:
                    return ProveNegative(opt.ElementType, traitH, depth + 1);
                case TupleSemanticType tup:
                    for (int i = 0; i < tup.Elements.Count; i++)
                    {
                        var st = ProveNegative(tup.Elements[i].Type, traitH, depth + 1);
                        if (st != TraitSolveStatus.Unsatisfied)
                            return st;
                    }
                    return TraitSolveStatus.Unsatisfied;
                case DynSemanticType dynNeg:
                    for (int i = 0; i < dynNeg.NegativeBounds.Count; i++)
                    {
                        if (dynNeg.NegativeBounds[i].Handle is { } nh && context.UnwrapAlias(nh) == traitH)
                            return TraitSolveStatus.Satisfied;
                    }
                    return TraitSolveStatus.Unsatisfied;
                case GenericSemanticType gen:
                    return CheckNominalAutoTrait(context.UnwrapAlias(gen.TargetHandle), gen, traitH, isNegativeQuery: true, depth + 1);
            }
        }

        if (target.Handle is { } h)
            return CheckNominalAutoTrait(context.UnwrapAlias(h), null, traitH, isNegativeQuery: true, depth + 1);

        return TraitSolveStatus.Unsatisfied;
    }

    private TraitSolveStatus CheckNominalAutoTrait(
        SymbolHandle typeH,
        GenericSemanticType? genInst,
        SymbolHandle traitH,
        bool isNegativeQuery,
        int depth)
    {
        var sym = context.GetTypeSymbol(typeH);
        if (sym is null || sym.TypeKind == TypeKind.Trait)
            return isNegativeQuery ? TraitSolveStatus.Unsatisfied : TraitSolveStatus.Unsatisfied;

        Dictionary<SymbolHandle, TypeRef>? subst = null;
        if (genInst is not null && sym.GenericParameters.Count == genInst.TypeArguments.Count && sym.GenericParameters.Count > 0)
        {
            subst = new Dictionary<SymbolHandle, TypeRef>(sym.GenericParameters.Count);
            for (int i = 0; i < sym.GenericParameters.Count; i++)
                subst[sym.GenericParameters[i]] = genInst.TypeArguments[i];
        }

        var memberTypes = new List<TypeRef>();
        if (sym is ProductTypeSymbol prod)
        {
            for (int i = 0; i < prod.Fields.Count; i++)
            {
                if (context.GetFieldSymbol(prod.Fields[i]) is { } f && !f.Flags.HasFlag(VariableFlags.Static))
                    memberTypes.Add(subst is not null ? f.Type.Substitute(subst) : f.Type);
            }
        }
        else if (sym is SumTypeSymbol sum)
        {
            for (int i = 0; i < sum.EnumVariants.Count; i++)
            {
                if (context.GetEnumVariantSymbol(sum.EnumVariants[i]) is { } ev)
                {
                    for (int p = 0; p < ev.Parameters.Count; p++)
                    {
                        if (context.GetParameterSymbol(ev.Parameters[p]) is { } ps)
                            memberTypes.Add(subst is not null ? ps.Type.Substitute(subst) : ps.Type);
                    }
                    for (int f = 0; f < ev.Fields.Count; f++)
                    {
                        if (context.GetFieldSymbol(ev.Fields[f]) is { } fs)
                            memberTypes.Add(subst is not null ? fs.Type.Substitute(subst) : fs.Type);
                    }
                }
            }
            for (int i = 0; i < sum.UnionVariants.Count; i++)
            {
                if (context.GetUnionVariantSymbol(sum.UnionVariants[i]) is { } uv)
                    memberTypes.Add(subst is not null ? uv.Type.Substitute(subst) : uv.Type);
            }
        }

        if (isNegativeQuery)
        {
            for (int i = 0; i < memberTypes.Count; i++)
            {
                var st = ProveNegative(memberTypes[i], traitH, depth);
                if (st != TraitSolveStatus.Unsatisfied)
                    return st;
            }
            return TraitSolveStatus.Unsatisfied;
        }
        else
        {
            for (int i = 0; i < memberTypes.Count; i++)
            {
                var st = ProvePositive(memberTypes[i], traitH, depth);
                if (st != TraitSolveStatus.Satisfied)
                    return st;
            }
            return TraitSolveStatus.Satisfied;
        }
    }

    private static bool ContainsGenericParam(IReadOnlyList<SymbolHandle> gps, SymbolHandle target)
    {
        for (int i = 0; i < gps.Count; i++)
            if (gps[i] == target)
                return true;
        return false;
    }
}
