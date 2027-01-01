using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ResolutionContext
{
    /// <summary>
    /// Creates and registers an <see cref="TraitConformance"/> entry in <see cref="Conformances"/>
    /// and indexes it by unwrapped target handle for fast lookup.
    /// </summary>
    /// <param name="targetType">The conforming target type.</param>
    /// <param name="traitType">The implemented trait type (potentially generic).</param>
    /// <param name="traitHandle">The raw handle of the implemented trait symbol.</param>
    /// <param name="accessibility">The declared accessibility of the conformance.</param>
    /// <param name="ownerHandle">The handle of the declaration (type or extension) owning the conformance.</param>
    /// <param name="isExtension">Whether the conformance was declared in an extension block.</param>
    /// <param name="syntax">Optional syntax node of the base type item.</param>
    /// <param name="derivedTraitTemplate">Optional template for conformances synthesized via trait inheritance.</param>
    /// <param name="inheritedFromTypeHandle">Optional handle of the ancestor type from which the conformance was inherited.</param>
    /// <returns>The newly created and registered <see cref="TraitConformance"/>.</returns>
    internal TraitConformance RegisterConformance(
        TypeRef targetType,
        TypeRef traitType,
        SymbolHandle traitHandle,
        Accessibility accessibility,
        SymbolHandle ownerHandle,
        bool isExtension,
        BaseTypeItemSyntax? syntax,
        TypeRef? derivedTraitTemplate = null,
        SymbolHandle? inheritedFromTypeHandle = null)
    {
        var unwrappedTargetH = ResolveTargetHandleForConformance(targetType);
        var unwrappedIfaceH = UnwrapAlias(traitHandle);
        var conformance = new TraitConformance(
            System.Threading.Interlocked.Increment(ref nextConformanceSerial),
            targetType,
            traitType,
            unwrappedIfaceH,
            accessibility,
            ownerHandle,
            isExtension,
            ModuleName ?? string.Empty,
            ProjectId,
            syntax,
            derivedTraitTemplate,
            inheritedFromTypeHandle);

        Conformances.Add(conformance);
        if (isExtension && targetType.Handle is { Kind: SymbolKind.GenericParameter })
            genericExtensionConformances.Add(conformance);
        if (unwrappedTargetH != default)
        {
            if (!conformancesByTarget.TryGetValue(unwrappedTargetH, out var list))
            {
                list = [];
                conformancesByTarget[unwrappedTargetH] = list;
            }
            list.Add(conformance);
        }

        return conformance;
    }

    private readonly List<TraitConformance> genericExtensionConformances = [];

    /// <summary>
    /// Collects all conformances targeting <paramref name="targetTypeHandle"/> from the current project
    /// and its transitive <see cref="ReferencedProjects"/> into <paramref name="destination"/>.
    /// </summary>
    internal void CollectConformancesForTarget(
        SymbolHandle targetTypeHandle,
        List<TraitConformance> destination)
    {
        conformancesByTarget.TryGetValue(targetTypeHandle, out var ownList);
        int refCount = allReferencedProjects.Count;
        int totalToAdd = ownList?.Count ?? 0;
        for (int i = 0; i < refCount; i++)
        {
            if (allReferencedProjects[i].conformancesByTarget.TryGetValue(targetTypeHandle, out var localList))
                totalToAdd += localList.Count;
        }
        if (totalToAdd == 0)
            return;

        destination.EnsureCapacity(destination.Count + totalToAdd);
        if (ownList is { Count: > 0 })
            destination.AddRange(ownList);

        for (int i = 0; i < refCount; i++)
        {
            if (allReferencedProjects[i].conformancesByTarget.TryGetValue(targetTypeHandle, out var localList) && localList.Count > 0)
                destination.AddRange(localList);
        }
    }

    [ThreadStatic]
    private static HashSet<(SymbolHandle Target, SymbolHandle Trait)>? activeConformanceChecks;

    private ExpressionResolutionPass.SpecificityTier GetConformanceTier(TraitConformance c)
    {
        if (!c.IsExtension)
            return ExpressionResolutionPass.SpecificityTier.DirectType;
        return GetSymbol(c.OwnerHandle) is { } owner
            ? ExpressionResolutionPass.GetCandidateSpecificityTier(owner)
            : ExpressionResolutionPass.SpecificityTier.BlanketGenericExtension;
    }

    private List<TraitConformance> NarrowConformancesBySpecificity(List<TraitConformance> list, SymbolHandle ifaceH)
    {
        if (list.Count <= 1)
            return list;

        var bestTier = list.Min(GetConformanceTier);
        var narrowed = list.Where(c => GetConformanceTier(c) == bestTier).ToList();

        if (narrowed.Count > 1)
        {
            var exactMatches = narrowed.Where(c => c.TraitHandle == ifaceH).ToList();
            if (exactMatches.Count > 0)
                narrowed = exactMatches;
        }

        if (narrowed.Count > 1 && bestTier == ExpressionResolutionPass.SpecificityTier.BlanketGenericExtension)
        {
            narrowed = ExpressionResolutionPass.FilterUndominatedBlankets(
                this,
                narrowed,
                c => GetSymbol(c.OwnerHandle) as ExtensionSymbol);
        }

        return narrowed;
    }

    private void CollectGenericExtensionConformances(List<TraitConformance> destination)
    {
        if (genericExtensionConformances.Count > 0)
            destination.AddRange(genericExtensionConformances);

        for (int i = 0; i < allReferencedProjects.Count; i++)
        {
            var list = allReferencedProjects[i].genericExtensionConformances;
            if (list.Count > 0)
                destination.AddRange(list);
        }
    }

    /// <summary>
    /// Returns whether <paramref name="handle"/> (after unwrapping aliases) refers to an trait
    /// marked with <see cref="TypeFlags.NonInherit"/>.
    /// </summary>
    internal bool IsNonInheritTrait(SymbolHandle handle)
    {
        var unwrapped = UnwrapAlias(handle);
        return GetSymbol(unwrapped) switch
        {
            TypeSymbol { TypeKind: TypeKind.Trait } ts => ts.Flags.HasFlag(TypeFlags.NonInherit),
            _ => false
        };
    }

    /// <summary>
    /// Returns whether <paramref name="handle"/> (after unwrapping aliases) refers to a sealed
    /// non-trait type, excluding intrinsic base marker types (<c>Struct</c>, <c>Enum</c>).
    /// </summary>
    internal bool IsSealedConcreteType(SymbolHandle handle)
    {
        var unwrapped = UnwrapAlias(handle);
        var sym = GetSymbol(unwrapped);
        TypeFlags flags;
        TypeKind kind;
        switch (sym)
        {
            case TypeSymbol ts:
                flags = ts.Flags;
                kind = ts.TypeKind;
                break;
            default:
                return false;
        }

        if (kind == TypeKind.Trait || !flags.HasFlag(TypeFlags.Sealed))
            return false;

        if (DiscoveredIntrinsics.TryGetKind(unwrapped, out var intrKind) &&
            intrKind is IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
        {
            return false;
        }

        return true;
    }

    private readonly Dictionary<(TypeRef Target, SymbolHandle Iface), TraitConformance?> synthesizedTransferConformances = [];

    /// <summary>
    /// Returns or lazily synthesizes a compiler-generated <see cref="TraitConformance"/> for
    /// <c>Copy</c> or <c>Move</c> when <paramref name="ifaceHandle"/> is the corresponding intrinsic trait
    /// and <paramref name="targetType"/> classifies to that ownership kind.
    /// </summary>
    /// <param name="targetType">The concrete target type being checked for transfer conformance.</param>
    /// <param name="ifaceHandle">The trait handle to match against <c>Copy</c> or <c>Move</c>.</param>
    /// <returns>The cached or synthesized conformance, or <c>null</c> if not applicable.</returns>
    internal TraitConformance? TryGetOrSynthesizeTransferConformance(TypeRef targetType, SymbolHandle ifaceHandle)
    {
        var unwrappedIfaceH = UnwrapAlias(ifaceHandle);
        bool isCopy = DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyH) && unwrappedIfaceH == copyH;
        bool isMove = !isCopy && DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveH) && unwrappedIfaceH == moveH;
        if (!isCopy && !isMove)
            return null;

        var concreteTarget = NormalizeTargetTypeForConformance(targetType);
        if (concreteTarget.IsError || concreteTarget.IsUnresolved || concreteTarget.IsInferred || concreteTarget.IsNever())
            return null;

        if (concreteTarget.Handle is { } th)
        {
            var uth = UnwrapAlias(th);
            if (uth.Kind == SymbolKind.GenericParameter)
                return null;
            if (GetSymbol(uth) is TypeSymbol { TypeKind: TypeKind.Trait })
                return null;
            if (DiscoveredIntrinsics.TryGetKind(uth, out var intrKind) &&
                intrKind is IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
                return null;
        }

        if (TypeContainsOpenGenericParameter(concreteTarget))
            return null;

        var key = (concreteTarget, unwrappedIfaceH);
        if (IsParallelExpressionPass)
        {
            lock (exprStateGate)
            {
                if (synthesizedTransferConformances.TryGetValue(key, out var pcached))
                    return pcached;
            }
        }
        else if (synthesizedTransferConformances.TryGetValue(key, out var cached))
            return cached;

        var classifier = new Ownership.OwnershipTypeClassifier(this);
        var ownership = classifier.Classify(concreteTarget);
        if ((isCopy && ownership != Ownership.OwnershipKind.Copy) ||
            (isMove && ownership != Ownership.OwnershipKind.Move))
        {
            if (IsParallelExpressionPass) { lock (exprStateGate) synthesizedTransferConformances[key] = null; }
            else synthesizedTransferConformances[key] = null;
            return null;
        }

        var ifaceSym = GetTypeSymbol(unwrappedIfaceH);
        string ifaceName = ifaceSym?.Name.Text ?? (isCopy ? "Copy" : "Move");
        var ifaceTypeRef = ifaceSym is { GenericParameters.Count: > 0 }
            ? TypeRef.Generic(unwrappedIfaceH, ifaceName, [concreteTarget])
            : TypeRef.Resolved(unwrappedIfaceH);

        var conf = new TraitConformance(
            System.Threading.Interlocked.Increment(ref nextConformanceSerial),
            concreteTarget,
            ifaceTypeRef,
            unwrappedIfaceH,
            Accessibility.Public,
            concreteTarget.Handle ?? default,
            isExtension: false,
            ModuleName ?? string.Empty,
            ProjectId,
            syntax: null)
        {
            IsCompilerSynthesized = true
        };

        var opKind = isCopy ? OperatorKind.Copy : OperatorKind.Move;
        var ops = DiscoveredOperators.GetOperators(opKind);
        for (int i = 0; i < ops.Count; i++)
        {
            var op = ops[i];
            if (UnwrapAlias(op.TraitHandle) == unwrappedIfaceH)
                conf.MethodMap[op.MethodHandle] = op.MethodHandle;
        }

        if (IsParallelExpressionPass)
        {
            lock (exprStateGate)
            {
                if (synthesizedTransferConformances.TryGetValue(key, out var existing))
                    return existing;
                synthesizedTransferConformances[key] = conf;
            }
        }
        else
        {
            synthesizedTransferConformances[key] = conf;
        }
        return conf;
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> contains any unresolved generic parameter handle.
    /// </summary>
    private bool TypeContainsOpenGenericParameter(TypeRef type)
    {
        if (type.Handle is { Kind: SymbolKind.GenericParameter })
            return true;

        switch (type.SpecialType)
        {
            case GenericSemanticType gen:
                for (int i = 0; i < gen.TypeArguments.Count; i++)
                    if (TypeContainsOpenGenericParameter(gen.TypeArguments[i])) return true;
                return false;
            case ReferenceSemanticType r:
                return TypeContainsOpenGenericParameter(r.ElementType);
            case PointerSemanticType p:
                return TypeContainsOpenGenericParameter(p.ElementType);
            case AliasSemanticType a:
                return TypeContainsOpenGenericParameter(a.TargetType);
            case ArraySemanticType arr:
                return TypeContainsOpenGenericParameter(arr.ElementType);
            case SliceSemanticType s:
                return TypeContainsOpenGenericParameter(s.ElementType);
            case OptionalSemanticType o:
                return TypeContainsOpenGenericParameter(o.ElementType);
            case TupleSemanticType t:
                return t.Elements.Any(e => TypeContainsOpenGenericParameter(e.Type));
            case UnionSemanticType u:
                return u.Variants.Any(TypeContainsOpenGenericParameter);
            case DynSemanticType d:
                return TypeContainsOpenGenericParameter(d.TargetType);
            case FunctionSemanticType fn:
                if (TypeContainsOpenGenericParameter(fn.ReturnType)) return true;
                for (int i = 0; i < fn.ParameterTypes.Count; i++)
                    if (TypeContainsOpenGenericParameter(fn.ParameterTypes[i])) return true;
                return false;
            default:
                return false;
        }
    }

    /// <summary>
    /// Returns whether <paramref name="sourceHandle"/> or any of its declared base types/traits
    /// has a conformance to <paramref name="traitHandle"/> (respecting <see cref="TypeFlags.NonInherit"/>),
    /// optionally matching <paramref name="superGen"/> for generic traits.
    /// </summary>
    internal bool HasAnyConformance(SymbolHandle sourceHandle, SymbolHandle traitHandle, GenericSemanticType? superGen = null)
    {
        var unwrappedIfaceH = UnwrapAlias(traitHandle);
        bool targetIsNonInherit = IsNonInheritTrait(unwrappedIfaceH);
        HashSet<SymbolHandle>? visited = null;
        return CheckRecursive(UnwrapAlias(sourceHandle), isInheritedAncestor: false, ref visited);

        bool CheckList(List<TraitConformance>? confs, bool isInheritedAncestor)
        {
            if (confs is null)
                return false;
            for (int ci = 0; ci < confs.Count; ci++)
            {
                var conf = confs[ci];
                if (isInheritedAncestor && IsNonInheritTrait(conf.TraitHandle))
                    continue;

                if (conf.TraitHandle == unwrappedIfaceH || TypeRef.IsSubtypeOf(conf.TraitHandle, unwrappedIfaceH, this, isInheritedBase: isInheritedAncestor))
                {
                    if (superGen is not null && conf.TraitType.SpecialType is GenericSemanticType confGen)
                    {
                        if (!confGen.Equals(superGen))
                            continue;
                    }
                    return true;
                }
            }
            return false;
        }

        bool CheckRecursive(SymbolHandle h, bool isInheritedAncestor, ref HashSet<SymbolHandle>? vis)
        {
            if (isInheritedAncestor && targetIsNonInherit)
                return false;

            if (vis is not null && !vis.Add(h))
                return false;

            if (conformancesByTarget.TryGetValue(h, out var ownList) && CheckList(ownList, isInheritedAncestor))
                return true;

            int refCount = allReferencedProjects.Count;
            for (int i = 0; i < refCount; i++)
            {
                if (allReferencedProjects[i].conformancesByTarget.TryGetValue(h, out var refList) && CheckList(refList, isInheritedAncestor))
                    return true;
            }

            if (GetSymbol(h) is not TypeSymbol { BaseTypes: { Count: > 0 } bases })
                return false;

            vis ??= [h];
            for (int bi = 0; bi < bases.Count; bi++)
            {
                if (bases[bi].Handle is { } bh)
                {
                    var unwrappedBh = UnwrapAlias(bh);
                    bool bIsTrait = GetSymbol(unwrappedBh) is TypeSymbol { TypeKind: TypeKind.Trait };
                    if (CheckRecursive(unwrappedBh, isInheritedAncestor || !bIsTrait, ref vis))
                        return true;
                }
            }
            return false;
        }
    }

    internal enum ConformanceLookupStatus
    {
        NotApplicable,
        Found,
        Inaccessible,
        Ambiguous,
        AmbiguousModule,
        NotFound
    }

    internal readonly record struct ConformanceLookupResult(
        ConformanceLookupStatus Status,
        TraitConformance? Conformance,
        IReadOnlyList<TraitConformance>? AmbiguousCandidates = null,
        string? AmbiguousModuleName = null);

    /// <summary>
    /// Resolves the enclosing owner symbol handle (type, nested type, or extension) for
    /// <paramref name="containingFunction"/> or by walking up <paramref name="scope"/>.
    /// </summary>
    internal SymbolHandle? GetEnclosingOwnerHandle(SymbolHandle containingFunction, Scope? scope)
    {
        if (containingFunction != default && GetSymbol(containingFunction) is { } fnSym)
        {
            if (fnSym is FunctionSymbol m && m.Parent is { } mParent)
                return mParent;
            if (fnSym is PropertySymbol p && p.Parent is { } pParent)
                return pParent;
        }

        for (var cur = scope; cur is not null; cur = cur.Parent)
        {
            if (cur.OwnerSymbol is { } directOwner && GetSymbol(directOwner) is { } directSym)
            {
                if (directSym is ExtensionSymbol or TypeSymbol)
                    return directOwner;
                if (directSym is FunctionSymbol m && m.Parent is { } mp)
                    return mp;
                if (directSym is PropertySymbol p && p.Parent is { } pp)
                    return pp;
            }

            if (cur.Parent is { } parentScope)
            {
                foreach (var (assoc, childScope) in parentScope.ChildScopes)
                {
                    if (!ReferenceEquals(childScope, cur))
                        continue;

                    if (GetSymbol(assoc) is { } sym)
                    {
                        if (sym is ExtensionSymbol or TypeSymbol)
                            return assoc;
                        if (sym is FunctionSymbol m && m.Parent is { } mp)
                            return mp;
                        if (sym is PropertySymbol p && p.Parent is { } pp)
                            return pp;
                    }
                }
            }

            for (int i = 0; i < ExtensionSymbols.Count; i++)
            {
                if (ReferenceEquals(ExtensionSymbols[i].Scope, cur))
                    return MakeHandle(EishoCodec.TableId.ExtensionDef, i);
            }
        }

        return null;
    }

    /// <summary>Constructs the canonical self <see cref="TypeRef"/> for a type symbol, including its generic parameters if any.</summary>
    internal static TypeRef BuildOwnerSelfTypeRef(SymbolHandle handle, string name, IReadOnlyList<SymbolHandle> genericParams) =>
        genericParams.Count == 0
            ? TypeRef.Resolved(handle)
            : TypeRef.Generic(handle, name, [.. genericParams.Select(TypeRef.Resolved)]);

    /// <summary>
    /// Resolves the <c>self</c> type keyword in <paramref name="scope"/> (and optional <paramref name="containingFunction"/>),
    /// returning <see cref="TypeRef.Self"/> inside traits, the enclosing type/extension target inside types and extensions,
    /// or <see cref="TypeRef.Error"/> when no enclosing type exists.
    /// </summary>
    internal TypeRef ResolveEnclosingSelfType(
        Scope scope,
        SymbolHandle containingFunction,
        out SymbolHandle ownerHandle,
        out bool isTrait)
    {
        if (GetEnclosingOwnerHandle(containingFunction, scope) is not { } rawH ||
            GetSymbol(rawH) is not { } sym)
        {
            ownerHandle = default;
            isTrait = false;
            return TypeRef.Error;
        }

        ownerHandle = rawH;
        switch (sym)
        {
            case ExtensionSymbol ext:
                isTrait = false;
                return ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved
                    ? TypeRef.Error
                    : ext.TargetTypeRef;

            case TypeSymbol ts:
                isTrait = ts.TypeKind == TypeKind.Trait;
                return isTrait
                    ? TypeRef.Self(rawH)
                    : BuildOwnerSelfTypeRef(rawH, ts.Name.Text, ts.GenericParameters);

            default:
                ownerHandle = default;
                isTrait = false;
                return TypeRef.Error;
        }
    }

    /// <summary>
    /// Resolves the <see cref="TraitConformance"/> of <paramref name="sourceType"/> to
    /// <paramref name="expectedTraitType"/> from the context of <paramref name="scope"/> and
    /// <paramref name="containingFunction"/>, applying visibility tiers, module qualifiers,
    /// extension unification, inheritance, and synthesized transfer conformances.
    /// </summary>
    /// <param name="sourceType">The target type whose conformance is being resolved.</param>
    /// <param name="expectedTraitType">The trait type required at the call or conversion site.</param>
    /// <param name="explicitModuleQualifier">Optional module qualifier token restricting candidate modules.</param>
    /// <param name="scope">The lookup scope at the usage site.</param>
    /// <param name="containingFunction">The enclosing function or method handle, if any.</param>
    /// <returns>A <see cref="ConformanceLookupResult"/> describing the match, ambiguity, or inaccessibility.</returns>
    internal ConformanceLookupResult ResolveTraitConformance(
        TypeRef sourceType,
        TypeRef expectedTraitType,
        Token? explicitModuleQualifier,
        Scope? scope,
        SymbolHandle containingFunction)
    {
        var ifaceUnwrapped = UnwrapTraitRef(expectedTraitType);
        if (ifaceUnwrapped.Handle is not { } rawIfaceH)
            return new(ConformanceLookupStatus.NotApplicable, null);

        var ifaceH = UnwrapAlias(rawIfaceH);
        var ifaceSym = GetSymbol(ifaceH);
        bool isIfaceTarget = ifaceSym switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Trait,
            _ => false
        };
        if (!isIfaceTarget)
            return new(ConformanceLookupStatus.NotApplicable, null);

        var enclosingOwner = GetEnclosingOwnerHandle(containingFunction, scope);

        if (TypeRef.TryGetExplicitConformance(sourceType, out var explicitConf))
        {
            if (explicitConf.TraitHandle == ifaceH || TypeRef.IsSubtypeOf(explicitConf.TraitHandle, ifaceH, this))
            {
                if (!IsConformanceAccessible(explicitConf, enclosingOwner))
                    return new(ConformanceLookupStatus.Inaccessible, explicitConf);
                return new(ConformanceLookupStatus.Found, explicitConf);
            }
        }

        if (TypeRef.TryGetExplicitConformance(expectedTraitType, out var destExplicitConf))
        {
            if (destExplicitConf.TraitHandle == ifaceH || TypeRef.IsSubtypeOf(destExplicitConf.TraitHandle, ifaceH, this))
            {
                if (!IsConformanceAccessible(destExplicitConf, enclosingOwner))
                    return new(ConformanceLookupStatus.Inaccessible, destExplicitConf);
                return new(ConformanceLookupStatus.Found, destExplicitConf);
            }
        }

        var concreteTarget = UnwrapConcreteTarget(sourceType);
        var normalizedTarget = NormalizeTargetTypeForConformance(concreteTarget);
        var targetH = ResolveTargetHandleForConformance(normalizedTarget);
        if (targetH == default)
            return new(ConformanceLookupStatus.NotApplicable, null);

        if (targetH == ifaceH)
            return new(ConformanceLookupStatus.NotApplicable, null);

        bool isGenericParamTarget = GetSymbol(targetH) is GenericParameterSymbol;

        if (GetTypeSymbol(targetH) is { TypeKind: TypeKind.Trait })
            return new(ConformanceLookupStatus.NotApplicable, null);

        var guardKey = (targetH, ifaceH);
        var active = activeConformanceChecks ??= new HashSet<(SymbolHandle, SymbolHandle)>();
        if (!active.Add(guardKey))
            return new(ConformanceLookupStatus.NotApplicable, null);

        try
        {
        // Gather candidates on targetH (and non-trait linearized superclasses if targetH inherits them)
        var candidates = new List<TraitConformance>();
        var rawCandidates = new List<TraitConformance>();
        if (isGenericParamTarget)
            CollectGenericExtensionConformances(rawCandidates);
        else
            CollectConformancesForTypeHierarchy(targetH, rawCandidates);

        var expectedGen = ifaceUnwrapped.SpecialType as GenericSemanticType;
        var actualTargetGen = normalizedTarget.SpecialType as GenericSemanticType;
        foreach (var c in rawCandidates)
        {
            bool isAncestorConf = (c.TargetType.Handle is not { Kind: SymbolKind.GenericParameter } && UnwrapAlias(c.TargetType.Handle ?? c.OwnerHandle) != targetH) || c.InheritedFromTypeHandle is not null;
            if (isAncestorConf && (IsNonInheritTrait(ifaceH) || IsNonInheritTrait(c.TraitHandle)))
                continue;

            if (c.TraitHandle != ifaceH && !TypeRef.IsSubtypeOf(c.TraitHandle, ifaceH, this, isInheritedBase: isAncestorConf))
                continue;

            var effectiveIfaceType = c.TraitType;
            if (c.IsExtension && GetSymbol(c.OwnerHandle) is ExtensionSymbol ext)
            {
                var normalizedExtTarget = NormalizeTargetTypeForConformance(c.TargetType);
                var extSubs = new Dictionary<SymbolHandle, TypeRef>();
                if (!ExpressionResolutionPass.TryUnifyExtensionTarget(this, normalizedExtTarget, normalizedTarget, ext.GenericParameters, extSubs))
                    continue;

                if (extSubs.Count > 0)
                    effectiveIfaceType = effectiveIfaceType.Substitute(extSubs);
            }
            else if (expectedGen is not null &&
                     actualTargetGen is not null &&
                     c.TargetType.SpecialType is GenericSemanticType &&
                     GetSymbol(UnwrapAlias(c.TargetType.Handle ?? default)) is { } confTargetSym)
            {
                IReadOnlyList<SymbolHandle> tGps = confTargetSym switch
                {
                    TypeSymbol ts => ts.GenericParameters,
                    _ => []
                };
                var subst = BuildGenericSubstitutionForVariadic(tGps, actualTargetGen.TypeArguments);
                if (subst is not null)
                    effectiveIfaceType = effectiveIfaceType.Substitute(subst);
            }

            if (expectedGen is not null && effectiveIfaceType.SpecialType is GenericSemanticType confGen)
            {
                if (!AreGenericArgListsEqualForConformance(confGen.TypeArguments, expectedGen.TypeArguments))
                    continue;
            }

            candidates.Add(c);
        }

        if (candidates.Count == 0)
        {
            if (isGenericParamTarget && explicitModuleQualifier is null)
                return new(ConformanceLookupStatus.NotApplicable, null);

            if (explicitModuleQualifier is null &&
                TryGetOrSynthesizeTransferConformance(normalizedTarget, ifaceH) is { } synthConf)
            {
                if (expectedGen is not null && synthConf.TraitType.SpecialType is GenericSemanticType synthGen &&
                    !AreGenericArgListsEqualForConformance(synthGen.TypeArguments, expectedGen.TypeArguments))
                {
                    return new(ConformanceLookupStatus.NotFound, null);
                }
                return new(ConformanceLookupStatus.Found, synthConf);
            }
            return new(ConformanceLookupStatus.NotFound, null);
        }

        // Explicit module qualifier: ModA::Bar / Disamb::Bar / global::Bar
        if (explicitModuleQualifier is { } qualifierTok)
        {
            var targets = ResolveModuleTargets(qualifierTok, scope ?? GlobalScope, out _);
            var targetIds = new HashSet<int>(targets.Select(t => t.ProjectId));
            var modFiltered = candidates.Where(c => targetIds.Contains(c.ModuleProjectId)).ToList();
            if (modFiltered.Count == 0)
                return new(ConformanceLookupStatus.NotFound, null);

            // Group by module and prefer owner private shadow over non-private within each target module
            var accessiblePerModule = new List<TraitConformance>();
            TraitConformance? inaccessibleInMod = null;
            foreach (var targetMod in targets)
            {
                var inMod = modFiltered.Where(c => c.ModuleProjectId == targetMod.ProjectId).ToList();
                if (inMod.Count == 0) continue;

                var ownerPrivate = inMod.FirstOrDefault(c => c.Accessibility == Accessibility.Private && IsOwnerMatch(enclosingOwner, c));
                if (ownerPrivate is not null)
                {
                    accessiblePerModule.Add(ownerPrivate);
                    continue;
                }

                var acc = inMod.FirstOrDefault(c => IsConformanceAccessible(c, enclosingOwner));
                if (acc is not null)
                    accessiblePerModule.Add(acc);
                else
                    inaccessibleInMod ??= inMod[0];
            }

            if (accessiblePerModule.Count > 1)
                return new(ConformanceLookupStatus.AmbiguousModule, null, accessiblePerModule, qualifierTok.Value);
            if (accessiblePerModule.Count == 1)
                return new(ConformanceLookupStatus.Found, accessiblePerModule[0]);
            return new(ConformanceLookupStatus.Inaccessible, inaccessibleInMod);
        }

        // Tier 1: Strictly body-local private conformance (shadows higher-visibility conformances outside)
        if (enclosingOwner is not null)
        {
            var tier1 = candidates.FirstOrDefault(c =>
                c.ModuleProjectId == ProjectId &&
                c.Accessibility == Accessibility.Private &&
                IsOwnerMatch(enclosingOwner, c));
            if (tier1 is not null)
                return new(ConformanceLookupStatus.Found, tier1);
        }

        // Tier 2: Current module's non-private conformance (Internal / Protected / Public)
        TraitConformance? inaccessibleFallback = null;
        var tier2 = new List<TraitConformance>();
        foreach (var c in candidates)
        {
            if (c.ModuleProjectId == ProjectId && c.Accessibility != Accessibility.Private)
            {
                if (IsConformanceAccessible(c, enclosingOwner))
                    tier2.Add(c);
                else
                    inaccessibleFallback ??= c;
            }
        }

        if (tier2.Count == 1)
            return new(ConformanceLookupStatus.Found, tier2[0]);
        if (tier2.Count > 1)
        {
            var narrowed2 = NarrowConformancesBySpecificity(tier2, ifaceH);
            if (narrowed2.Count == 1)
                return new(ConformanceLookupStatus.Found, narrowed2[0]);
            if (GetConformanceTier(narrowed2[0]) != ExpressionResolutionPass.SpecificityTier.BlanketGenericExtension)
            {
                var nonExt = narrowed2.FirstOrDefault(c => !c.IsExtension);
                return new(ConformanceLookupStatus.Found, nonExt ?? narrowed2[0]);
            }
            return new(ConformanceLookupStatus.Ambiguous, null, narrowed2);
        }

        // Tier 3: Imported modules' accessible conformances (Public or inherited Protected)
        var tier3 = new List<TraitConformance>();
        foreach (var c in candidates)
        {
            if (c.ModuleProjectId != ProjectId)
            {
                if (IsConformanceAccessible(c, enclosingOwner))
                    tier3.Add(c);
                else
                    inaccessibleFallback ??= c;
            }
        }

        if (tier3.Count == 1)
            return new(ConformanceLookupStatus.Found, tier3[0]);

        if (tier3.Count > 1)
        {
            var narrowed3 = NarrowConformancesBySpecificity(tier3, ifaceH);
            if (narrowed3.Count == 1)
                return new(ConformanceLookupStatus.Found, narrowed3[0]);

            // Multiple conformances from the same single imported module are not a cross-module ambiguity
            // unless they are incomparable blanket extensions at the same specificity tier.
            bool singleModule = true;
            int firstModId = narrowed3[0].ModuleProjectId;
            for (int i = 1; i < narrowed3.Count; i++)
            {
                if (narrowed3[i].ModuleProjectId != firstModId)
                {
                    singleModule = false;
                    break;
                }
            }
            if (singleModule && GetConformanceTier(narrowed3[0]) != ExpressionResolutionPass.SpecificityTier.BlanketGenericExtension)
            {
                var nonExt = narrowed3.FirstOrDefault(c => !c.IsExtension);
                return new(ConformanceLookupStatus.Found, nonExt ?? narrowed3[0]);
            }

            return new(ConformanceLookupStatus.Ambiguous, null, narrowed3);
        }

        // Tier 4: An inaccessible conformance existed (e.g. private or foreign internal)
        inaccessibleFallback ??= candidates[0];
        return new(ConformanceLookupStatus.Inaccessible, inaccessibleFallback);
        }
        finally
        {
            active.Remove(guardKey);
        }
    }

    /// <summary>
    /// Collects conformances declared directly on <paramref name="targetH"/> as well as inheritable
    /// conformances from non-trait ancestors in its linearized base list.
    /// </summary>
    private void CollectConformancesForTypeHierarchy(SymbolHandle targetH, List<TraitConformance> results)
    {
        CollectConformancesForTarget(targetH, results);
        CollectGenericExtensionConformances(results);
        var sym = GetSymbol(targetH);
        IReadOnlyList<SymbolHandle> bases = sym switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            _ => []
        };
        foreach (var bh in bases.Skip(1))
        {
            if (GetTypeSymbol(bh) is { TypeKind: not TypeKind.Trait })
            {
                var ancestorConfs = new List<TraitConformance>();
                CollectConformancesForTarget(bh, ancestorConfs);
                foreach (var c in ancestorConfs)
                {
                    if (!IsNonInheritTrait(c.TraitHandle))
                        results.Add(c);
                }
            }
        }
    }

    /// <summary>
    /// Builds a generic parameter substitution map from <paramref name="genericParams"/> to
    /// <paramref name="typeArguments"/>, bundling trailing arguments into a tuple when the last parameter is variadic.
    /// </summary>
    internal static Dictionary<SymbolHandle, TypeRef>? BuildGenericSubstitutionForVariadic(
        ResolutionContext context,
        IReadOnlyList<SymbolHandle> genericParams,
        IReadOnlyList<TypeRef> typeArguments)
    {
        if (genericParams.Count == 0)
            return null;

        bool hasVariadic = (context.GetSymbol(genericParams[^1]) as GenericParameterSymbol)?.IsVariadic == true;
        if (genericParams.Count == typeArguments.Count && !hasVariadic)
        {
            var subst = new Dictionary<SymbolHandle, TypeRef>(genericParams.Count);
            for (int i = 0; i < genericParams.Count; i++)
                subst[genericParams[i]] = typeArguments[i];
            return subst;
        }

        if (hasVariadic && typeArguments.Count >= genericParams.Count - 1)
        {
            var subst = new Dictionary<SymbolHandle, TypeRef>(genericParams.Count);
            int fixedCount = genericParams.Count - 1;
            for (int i = 0; i < fixedCount; i++)
                subst[genericParams[i]] = typeArguments[i];
            var variadicArgs = new List<TupleElement>(typeArguments.Count - fixedCount);
            for (int i = fixedCount; i < typeArguments.Count; i++)
                variadicArgs.Add(new TupleElement(typeArguments[i], null));
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH);
            subst[genericParams[^1]] = TypeRef.Tuple(variadicArgs, tupH != default ? tupH : null);
            return subst;
        }

        return null;
    }

    private Dictionary<SymbolHandle, TypeRef>? BuildGenericSubstitutionForVariadic(
        IReadOnlyList<SymbolHandle> genericParams,
        IReadOnlyList<TypeRef> typeArguments) =>
        BuildGenericSubstitutionForVariadic(this, genericParams, typeArguments);

    /// <summary>
    /// Compares two conformance generic argument lists for equality after flattening any trailing variadic tuple.
    /// </summary>
    private static bool AreGenericArgListsEqualForConformance(
        IReadOnlyList<TypeRef> actualArgs,
        IReadOnlyList<TypeRef> expectedArgs)
    {
        var flatActual = FlattenVariadicTrailingTuple(actualArgs);
        var flatExpected = FlattenVariadicTrailingTuple(expectedArgs);
        if (flatActual.Count != flatExpected.Count)
            return false;
        for (int i = 0; i < flatActual.Count; i++)
        {
            if (!flatActual[i].Equals(flatExpected[i]))
                return false;
        }
        return true;

        static List<TypeRef> FlattenVariadicTrailingTuple(IReadOnlyList<TypeRef> args)
        {
            if (args.Count > 0 && args[^1].SpecialType is TupleSemanticType tup)
            {
                var list = new List<TypeRef>(args.Count - 1 + tup.Elements.Count);
                for (int i = 0; i < args.Count - 1; i++)
                    list.Add(args[i]);
                foreach (var elem in tup.Elements)
                    list.Add(elem.Type);
                return list;
            }
            return [.. args];
        }
    }

    /// <summary>
    /// Returns whether conformance <paramref name="c"/> is visible from <paramref name="enclosingOwner"/>
    /// according to its declared <see cref="Accessibility"/>.
    /// </summary>
    private bool IsConformanceAccessible(TraitConformance c, SymbolHandle? enclosingOwner)
    {
        return c.Accessibility switch
        {
            Accessibility.Public => true,
            Accessibility.Internal => c.ModuleProjectId == ProjectId,
            Accessibility.Private => c.ModuleProjectId == ProjectId && IsOwnerMatch(enclosingOwner, c),
            Accessibility.Protected => IsOwnerWithinOrDerivedFrom(enclosingOwner, c),
            _ => false
        };
    }

    /// <summary>
    /// Returns whether <paramref name="enclosingOwner"/> matches the owner of <paramref name="c"/>
    /// directly or via an enclosing nested type parent chain (for non-extension conformances).
    /// </summary>
    private bool IsOwnerMatch(SymbolHandle? enclosingOwner, TraitConformance c)
    {
        if (enclosingOwner is null)
            return false;
        if (enclosingOwner.Value == c.OwnerHandle)
            return true;
        if (c.IsExtension)
            return false;

        // Nested types inside a struct/class share private access with the enclosing type declaration,
        // whereas extensions have distinct OwnerHandles and do NOT match unless c.OwnerHandle == enclosingOwner.
        for (var cur = enclosingOwner.Value; ;)
        {
            if (GetSymbol(cur) is TypeSymbol nts && nts.Parent is { } pH)
            {
                if (pH == c.OwnerHandle)
                    return true;
                cur = pH;
            }
            else
            {
                break;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="enclosingOwner"/> matches <paramref name="c"/>'s owner or its
    /// target type is equal to or derived from <paramref name="c"/>'s target type (for <see cref="Accessibility.Protected"/>).
    /// </summary>
    private bool IsOwnerWithinOrDerivedFrom(SymbolHandle? enclosingOwner, TraitConformance c)
    {
        if (IsOwnerMatch(enclosingOwner, c))
            return true;
        if (enclosingOwner is not { } ownerH)
            return false;
        var ownerTargetH = GetSymbol(ownerH) is ExtensionSymbol ext ? ext.TargetTypeHandle : ownerH;
        if (ownerTargetH is not { } srcH || c.TargetType.Handle is not { } confTargetH)
            return false;
        var unwrappedSrc = UnwrapAlias(srcH);
        var unwrappedTarget = UnwrapAlias(confTargetH);
        return unwrappedSrc == unwrappedTarget || TypeRef.IsSubtypeOf(unwrappedSrc, unwrappedTarget, this);
    }

    /// <summary>
    /// Unwraps <c>dyn</c>, alias, reference, pointer, and conformance wrappers from <paramref name="t"/>
    /// to obtain the underlying trait <see cref="TypeRef"/>.
    /// </summary>
    private static TypeRef UnwrapTraitRef(TypeRef t)
    {
        while (true)
        {
            if (t.SpecialType is DynSemanticType d) { t = d.TargetType; continue; }
            if (t.SpecialType is AliasSemanticType a) { t = a.TargetType; continue; }
            if (t.SpecialType is ReferenceSemanticType r) { t = r.ElementType; continue; }
            if (t.SpecialType is PointerSemanticType p) { t = p.ElementType; continue; }
            if (t.SpecialType is ConformanceSemanticType c) { t = c.TraitType; continue; }
            return t;
        }
    }

    /// <summary>
    /// Unwraps conformance and alias wrappers from <paramref name="t"/> to obtain the concrete target <see cref="TypeRef"/>.
    /// </summary>
    private static TypeRef UnwrapConcreteTarget(TypeRef t)
    {
        while (true)
        {
            if (t.SpecialType is ConformanceSemanticType c) { t = c.TargetType; continue; }
            if (t.SpecialType is AliasSemanticType a) { t = a.TargetType; continue; }
            return t;
        }
    }

    /// <summary>
    /// Resolves the canonical <see cref="SymbolHandle"/> for <paramref name="target"/>, mapping structural
    /// types (references, pointers, functions, optionals, arrays, slices, tuples) to their intrinsic handles.
    /// </summary>
    internal SymbolHandle ResolveTargetHandleForConformance(TypeRef target)
    {
        var unwrapped = UnwrapConcreteTarget(target);
        if (unwrapped.Handle is { } rawH)
            return UnwrapAlias(rawH);

        return unwrapped.SpecialType switch
        {
            ReferenceSemanticType r when DiscoveredIntrinsics.TryGet(r.IsOut ? KnownIntrinsics.OutReference : (r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference), out var refH) => UnwrapAlias(refH),
            PointerSemanticType p when DiscoveredIntrinsics.TryGet(p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer, out var ptrH) => UnwrapAlias(ptrH),
            FunctionSemanticType f when DiscoveredIntrinsics.TryGet(f.IsMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function, out var fnH) => UnwrapAlias(fnH),
            OptionalSemanticType when DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH) => UnwrapAlias(optH),
            ArraySemanticType when DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH) => UnwrapAlias(arrH),
            SliceSemanticType when DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH) => UnwrapAlias(sliceH),
            TupleSemanticType when DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH) => UnwrapAlias(tupH),
            _ => default
        };
    }

    /// <summary>
    /// Normalizes structural <see cref="TypeRef"/> forms (references, pointers, functions, optionals, tuples,
    /// and generic types) into generic intrinsic <see cref="TypeRef"/> forms for uniform conformance matching.
    /// </summary>
    internal TypeRef NormalizeTargetTypeForConformance(TypeRef t)
    {
        t = UnwrapConcreteTarget(t);

        if (t.SpecialType is ReferenceSemanticType r &&
            DiscoveredIntrinsics.TryGet(r.IsOut ? KnownIntrinsics.OutReference : (r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference), out var refH))
        {
            string name = r.IsOut ? KnownIntrinsics.OutReference : (r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference);
            return TypeRef.Generic(UnwrapAlias(refH), name, [NormalizeTargetTypeForConformance(r.ElementType)]);
        }

        if (t.SpecialType is PointerSemanticType p &&
            DiscoveredIntrinsics.TryGet(p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer, out var ptrH))
        {
            string name = p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
            return TypeRef.Generic(UnwrapAlias(ptrH), name, [NormalizeTargetTypeForConformance(p.ElementType)]);
        }

        if (t.SpecialType is FunctionSemanticType f &&
            DiscoveredIntrinsics.TryGet(f.IsMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function, out var fnH))
        {
            string name = f.IsMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function;
            var args = new List<TypeRef>(1 + f.ParameterTypes.Count)
            {
                NormalizeTargetTypeForConformance(f.ReturnType)
            };
            foreach (var pt in f.ParameterTypes)
            {
                if (pt.SpecialType is TupleSemanticType ptTup &&
                    f.ParameterTypes.Count == 1 &&
                    pt.Handle is null)
                {
                    // Keep ordinary tuple parameters intact unless variadic; add element directly.
                }
                args.Add(NormalizeTargetTypeForConformance(pt));
            }
            return TypeRef.Generic(UnwrapAlias(fnH), name, args);
        }

        if (t.SpecialType is OptionalSemanticType o &&
            DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH))
        {
            return TypeRef.Generic(UnwrapAlias(optH), KnownIntrinsics.Optional, [NormalizeTargetTypeForConformance(o.ElementType)]);
        }

        if (t.SpecialType is TupleSemanticType tup &&
            DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH))
        {
            var elems = tup.Elements.Select(e => NormalizeTargetTypeForConformance(e.Type)).ToList();
            return TypeRef.Generic(UnwrapAlias(tupH), KnownIntrinsics.Tuple, elems);
        }

        if (t.SpecialType is GenericSemanticType gst)
        {
            var normArgs = new List<TypeRef>(gst.TypeArguments.Count);
            foreach (var a in gst.TypeArguments)
                normArgs.Add(NormalizeTargetTypeForConformance(a));
            return TypeRef.Generic(UnwrapAlias(gst.TargetHandle), gst.TargetName, normArgs);
        }

        return t;
    }

    /// <summary>
    /// Extracts any leading module qualifier token from <paramref name="syntax"/>, unwrapping grouping and modifiers.
    /// </summary>
    internal static Token? ExtractModuleQualifier(TypeSyntax syntax) => syntax switch
    {
        ScopeQualifiedType sq => sq.Qualifier,
        GroupedType g => ExtractModuleQualifier(g.InnerType),
        ModifiedType m => ExtractModuleQualifier(m.Type),
        PrefixModifiedType pm => ExtractModuleQualifier(pm.Type),
        _ => null
    };

    /// <summary>
    /// Pre-binds a module-qualified conformance trait <see cref="TypeSyntax"/> in <see cref="ResolvedTree"/>
    /// when strict scoped resolution fails but a single unambiguous type exists in the qualifier's global scope.
    /// </summary>
    internal void TryPrebindConformanceTrait(TypeSyntax typeSyntax, Scope scope)
    {
        var inner = typeSyntax;
        while (inner is ModifiedType or PrefixModifiedType or GroupedType)
        {
            inner = inner switch
            {
                ModifiedType m => m.Type,
                PrefixModifiedType pm => pm.Type,
                GroupedType g => g.InnerType,
                _ => inner
            };
        }
        if (inner is not ScopeQualifiedType sq)
            return;

        if (ResolvedTree.TryGetReference(sq, out _))
            return;

        var memberPath = GetSymbolName(sq.MemberType);
        var strictSyms = ResolveScopedSymbols(
            sq.Qualifier,
            memberPath,
            scope,
            typesOnly: true,
            sq.GetSpan() ?? default,
            sq.GetSource(),
            reportAmbiguity: false,
            out _);

        if (strictSyms.Count > 0)
            return;

        var targets = ResolveModuleTargets(sq.Qualifier, scope, out bool isGlobalSelf);
        if (isGlobalSelf || targets.Count == 0)
            return;

        SymbolHandle? resolvedHandle = null;
        foreach (var targetMod in targets)
        {
            var found = targetMod.GlobalScope.ResolveType(memberPath);
            if (found.Count == 0)
                continue;

            var h = found[0].Handle;
            if (resolvedHandle is null)
                resolvedHandle = h;
            else if (resolvedHandle.Value != h)
                return;
        }

        if (resolvedHandle is not { } symH)
            return;

        ResolvedTree.AddReference(sq, symH);
        ResolvedTree.AddReference(sq.MemberType, symH);
        if (sq.MemberType is QualifiedType qt)
            ResolvedTree.AddReference(qt.Right, symH);
        for (TypeSyntax? cur = sq.MemberType; cur != null;)
        {
            if (cur is GenericType gt)
            {
                ResolvedTree.AddReference(gt, symH);
                break;
            }
            cur = cur is QualifiedType q ? q.Right : null;
        }
    }

    /// <summary>
    /// Resolves a conformance-qualified type expression (<c>T as Iface</c>), recording the resolved conformance
    /// (including virtual generic-parameter conformances) in <see cref="ResolvedTree"/> and optionally reporting diagnostics.
    /// </summary>
    /// <param name="confQualified">The conformance-qualified type syntax node.</param>
    /// <param name="scope">The scope in which the type appears.</param>
    /// <param name="containingFunction">The enclosing function or method handle, if any.</param>
    /// <param name="resolveTraitType">Callback to resolve the trait type syntax.</param>
    /// <param name="resolveTargetType">Callback to resolve the target type syntax.</param>
    /// <param name="reportDiagnostics">Whether to emit diagnostics for inaccessible or ambiguous conformances.</param>
    /// <returns>A conformance-wrapped <see cref="TypeRef"/> on success, or the resolved target type otherwise.</returns>
    internal TypeRef ResolveConformanceQualifiedType(
        ConformanceQualifiedType confQualified,
        Scope scope,
        SymbolHandle containingFunction,
        Func<TypeSyntax, Scope, TypeRef> resolveTraitType,
        Func<TypeSyntax, Scope, TypeRef> resolveTargetType,
        bool reportDiagnostics)
    {
        TryPrebindConformanceTrait(confQualified.TraitType, scope);
        var ifaceType = resolveTraitType(confQualified.TraitType, scope);
        var targetType = resolveTargetType(confQualified.TargetType, scope);

        if (targetType.IsError || ifaceType.IsError || targetType.IsUnresolved || ifaceType.IsUnresolved)
            return targetType;

        var qualifier = ExtractModuleQualifier(confQualified.TraitType);
        var lookup = ResolveTraitConformance(targetType, ifaceType, qualifier, scope, containingFunction);

        switch (lookup.Status)
        {
            case ConformanceLookupStatus.Found:
                ResolvedTree.AddConformance(confQualified, lookup.Conformance!);
                return TypeRef.Conformance(targetType, lookup.Conformance!);

            case ConformanceLookupStatus.Inaccessible:
                if (reportDiagnostics)
                {
                    Diagnostics.ReportInaccessibleTraitConformance(
                        confQualified.GetSpan() ?? default,
                        targetType.ToDisplayString(this),
                        lookup.Conformance!.TraitType.ToDisplayString(this),
                        lookup.Conformance.Accessibility.ToString().ToLowerInvariant(),
                        confQualified.GetSource());
                }
                return targetType;

            case ConformanceLookupStatus.Ambiguous:
                if (reportDiagnostics)
                {
                    var mods = lookup.AmbiguousCandidates!.Select(c => c.ModuleName).Distinct().ToList();
                    Diagnostics.ReportAmbiguousTraitConformance(
                        confQualified.GetSpan() ?? default,
                        targetType.ToDisplayString(this),
                        ifaceType.ToDisplayString(this),
                        mods,
                        confQualified.GetSource());
                }
                return targetType;

            case ConformanceLookupStatus.AmbiguousModule:
                if (reportDiagnostics)
                {
                    Diagnostics.ReportAmbiguousModuleMember(
                        confQualified.GetSpan() ?? default,
                        lookup.AmbiguousModuleName!,
                        ifaceType.ToDisplayString(this),
                        confQualified.GetSource());
                }
                return targetType;

            default:
                if (lookup.Status == ConformanceLookupStatus.NotApplicable &&
                    CreateVirtualGenericParameterConformance(targetType, ifaceType, scope, containingFunction) is { } virtualConf)
                {
                    ResolvedTree.AddConformance(confQualified, virtualConf);
                    return TypeRef.Conformance(targetType, virtualConf);
                }
                return targetType;
        }
    }

    internal enum GenericConstraintCheckStatus
    {
        Satisfied,
        Unsatisfied,
        Inaccessible,
        Ambiguous,
        AmbiguousModule
    }

    internal readonly record struct GenericConstraintCheckResult(
        GenericConstraintCheckStatus Status,
        TraitConformance? Conformance = null,
        IReadOnlyList<TraitConformance>? AmbiguousCandidates = null,
        string? AmbiguousModuleName = null);

    /// <summary>
    /// Checks whether <paramref name="argType"/> satisfies <paramref name="effectiveConstraint"/>,
    /// evaluating layout intrinsics, transfer constraints, trait conformances, generic parameter bounds,
    /// base-type subtyping, and assignability.
    /// </summary>
    /// <param name="argType">The concrete or generic-parameter type argument being checked.</param>
    /// <param name="effectiveConstraint">The instantiated constraint type to satisfy.</param>
    /// <param name="scope">The lookup scope at the instantiation site.</param>
    /// <param name="containingFunction">The enclosing function or method handle, if any.</param>
    /// <returns>A <see cref="GenericConstraintCheckResult"/> indicating satisfaction or the reason for failure.</returns>
    internal GenericConstraintCheckResult CheckGenericConstraint(
        TypeRef argType,
        TypeRef effectiveConstraint,
        Scope? scope,
        SymbolHandle containingFunction)
    {
        if (effectiveConstraint.IsError || effectiveConstraint.IsUnresolved ||
            argType.IsError || argType.IsUnresolved)
        {
            return new(GenericConstraintCheckStatus.Satisfied);
        }

        if (effectiveConstraint.Handle is { } cH)
        {
            if (IsBuiltInLayoutTrait(cH))
                return new(GenericConstraintCheckStatus.Satisfied);

            if (DeclarationResolutionPass.TrySatisfiesCategoryMarkerConstraint(this, argType, cH, out bool catSatisfied))
                return new(catSatisfied ? GenericConstraintCheckStatus.Satisfied : GenericConstraintCheckStatus.Unsatisfied);

            if (DeclarationResolutionPass.TrySatisfiesTransferHierarchyConstraint(this, argType, cH, out bool trSatisfied))
                return new(trSatisfied ? GenericConstraintCheckStatus.Satisfied : GenericConstraintCheckStatus.Unsatisfied);

            if (argType.SpecialType is OpaqueSemanticType opArg)
            {
                if (effectiveConstraint.IsAssignableFrom(opArg.TargetTrait, this))
                    return new(GenericConstraintCheckStatus.Satisfied);
                if (DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structReqH) &&
                    UnwrapAlias(cH) == structReqH &&
                    !DeclarationResolutionPass.IsManagedType(this, opArg.TargetTrait))
                {
                    return new(GenericConstraintCheckStatus.Satisfied);
                }
            }
        }

        var lookup = ResolveTraitConformance(argType, effectiveConstraint, explicitModuleQualifier: null, scope, containingFunction);
        switch (lookup.Status)
        {
            case ConformanceLookupStatus.Found:
                return new(GenericConstraintCheckStatus.Satisfied, lookup.Conformance);
            case ConformanceLookupStatus.Inaccessible:
                return new(GenericConstraintCheckStatus.Inaccessible, lookup.Conformance);
            case ConformanceLookupStatus.Ambiguous:
                return new(GenericConstraintCheckStatus.Ambiguous, AmbiguousCandidates: lookup.AmbiguousCandidates);
            case ConformanceLookupStatus.AmbiguousModule:
                return new(GenericConstraintCheckStatus.AmbiguousModule, AmbiguousCandidates: lookup.AmbiguousCandidates, AmbiguousModuleName: lookup.AmbiguousModuleName);
            case ConformanceLookupStatus.NotFound:
            case ConformanceLookupStatus.NotApplicable:
                if (effectiveConstraint.Handle is { } autoReqH)
                {
                    var uAutoReq = UnwrapAlias(autoReqH);
                    if (argType.SpecialType is DynSemanticType dynArg)
                    {
                        var solver = new Inference.TraitSolver(this);
                        if (solver.ProvePositive(argType, uAutoReq) == Inference.TraitSolveStatus.Satisfied)
                            return new(GenericConstraintCheckStatus.Satisfied);
                    }
                    if (GetTypeSymbol(uAutoReq) is { Flags: var tf } && tf.HasFlag(TypeFlags.Auto))
                    {
                        var solver = new Inference.TraitSolver(this);
                        var autoStatus = solver.ProvePositive(argType, uAutoReq);
                        if (autoStatus == Inference.TraitSolveStatus.Satisfied)
                            return new(GenericConstraintCheckStatus.Satisfied);
                        if (autoStatus == Inference.TraitSolveStatus.RecursionLimit)
                        {
                            Diagnostics.ReportTraitSolverRecursionLimit(
                                default,
                                $"{argType.ToDisplayString(this)} : {effectiveConstraint.ToDisplayString(this)}");
                        }
                    }
                }
                if (lookup.Status == ConformanceLookupStatus.NotFound)
                    return new(GenericConstraintCheckStatus.Unsatisfied);
                break;
        }

        // Handle associated type projection bounds (e.g. T.Item : SomeTrait)
        if (argType.SpecialType is ProjectionSemanticType projArg)
        {
            if (TryNormalizeAssociatedTypeProjection(projArg, out var normalizedProj))
                return CheckGenericConstraint(normalizedProj, effectiveConstraint, scope, containingFunction);

            if (GetAliasSymbol(projArg.AssociatedTypeHandle) is { } assocSym &&
                effectiveConstraint.Handle is { } reqBoundH &&
                GetSymbol(UnwrapAlias(reqBoundH)) is TypeSymbol reqTs &&
                reqTs.TypeKind == TypeKind.Trait)
            {
                var uReqBound = UnwrapAlias(reqBoundH);
                foreach (var ab in assocSym.AssociatedBounds)
                {
                    if (ab.Handle is { } abH &&
                        (UnwrapAlias(abH) == uReqBound || TypeRef.IsSubtypeOf(UnwrapAlias(abH), uReqBound, this)))
                    {
                        return new(GenericConstraintCheckStatus.Satisfied);
                    }
                }
            }
        }

        // NotApplicable: generic parameter argument, or non-trait / base-type constraint (e.g. where T : BaseStruct).
        var unwrappedArg = UnwrapAlias(argType);
        var unwrappedConstraint = UnwrapAlias(effectiveConstraint);

        if (unwrappedArg.Handle is { } rawArgH &&
            GetGenericParameterSymbol(UnwrapAlias(rawArgH)) is { } argGp)
        {
            if (unwrappedArg.Equals(unwrappedConstraint) ||
                argGp.Constraints.Any(c => c.Equals(effectiveConstraint) || c.Equals(unwrappedConstraint)))
            {
                return new(GenericConstraintCheckStatus.Satisfied);
            }

            if (unwrappedConstraint.Handle is { } reqH &&
                DeclarationResolutionPass.SatisfiesConstraint(this, UnwrapAlias(rawArgH), UnwrapAlias(reqH), []))
            {
                return new(GenericConstraintCheckStatus.Satisfied);
            }

            return new(GenericConstraintCheckStatus.Unsatisfied);
        }

        if (unwrappedConstraint.Handle is { } reqBaseH)
        {
            var concreteArgH = unwrappedArg.Handle ?? ResolveTargetHandleForConformance(unwrappedArg);
            if (concreteArgH != default)
            {
                var uArgH = UnwrapAlias(concreteArgH);
                var uReqH = UnwrapAlias(reqBaseH);
                if (uArgH == uReqH)
                {
                    if (unwrappedConstraint.SpecialType is GenericSemanticType reqGen)
                    {
                        if (unwrappedArg.SpecialType is GenericSemanticType argGen &&
                            AreGenericArgListsEqualForConformance(argGen.TypeArguments, reqGen.TypeArguments))
                        {
                            return new(GenericConstraintCheckStatus.Satisfied);
                        }
                        return new(GenericConstraintCheckStatus.Unsatisfied);
                    }
                    return new(GenericConstraintCheckStatus.Satisfied);
                }

                if (TypeRef.IsSubtypeOf(uArgH, uReqH, this, superGen: unwrappedConstraint.SpecialType as GenericSemanticType))
                    return new(GenericConstraintCheckStatus.Satisfied);

                return new(GenericConstraintCheckStatus.Unsatisfied);
            }
        }

        if (effectiveConstraint.IsAssignableFrom(argType, this))
            return new(GenericConstraintCheckStatus.Satisfied);

        return new(GenericConstraintCheckStatus.Unsatisfied);
    }

    /// <summary>
    /// Creates a virtual public <see cref="TraitConformance"/> when <paramref name="sourceType"/>
    /// unwraps to a generic parameter that satisfies <paramref name="traitType"/>, filling any
    /// <c>Self</c> or default generic arguments on the trait.
    /// </summary>
    internal TraitConformance? CreateVirtualGenericParameterConformance(
        TypeRef sourceType,
        TypeRef traitType,
        Scope? scope,
        SymbolHandle containingFunction)
    {
        var unwrappedSource = sourceType;
        while (true)
        {
            unwrappedSource = unwrappedSource.SpecialType switch
            {
                ConformanceSemanticType c => c.TargetType,
                AliasSemanticType { IsUnsafe: false } a => a.TargetType,
                ReferenceSemanticType r => r.ElementType,
                DynSemanticType d => d.TargetType,
                _ => unwrappedSource
            };
            if (unwrappedSource.SpecialType is not (ConformanceSemanticType or AliasSemanticType { IsUnsafe: false } or ReferenceSemanticType or DynSemanticType))
                break;
        }
        if (unwrappedSource.Handle is not { } rawGpH)
            return null;
        var gpH = UnwrapAlias(rawGpH);
        if (GetGenericParameterSymbol(gpH) is null)
            return null;

        var ifaceUnwrapped = UnwrapTraitRef(traitType);
        if (ifaceUnwrapped.Handle is not { } rawIfaceH)
            return null;
        var ifaceH = UnwrapAlias(rawIfaceH);
        if (GetSymbol(ifaceH) is not (TypeSymbol { TypeKind: TypeKind.Trait }))
            return null;

        var check = CheckGenericConstraint(unwrappedSource, traitType, scope, containingFunction);
        if (check.Status != GenericConstraintCheckStatus.Satisfied)
            return null;

        var effectiveIfaceType = ifaceUnwrapped;
        if (effectiveIfaceType.SpecialType is not GenericSemanticType &&
            GetTypeSymbol(ifaceH) is { GenericParameters.Count: > 0 } ifaceTs)
        {
            var args = new List<TypeRef>(ifaceTs.GenericParameters.Count);
            bool allDefaults = true;
            for (int i = 0; i < ifaceTs.GenericParameters.Count; i++)
            {
                var gpi = GetGenericParameterSymbol(ifaceTs.GenericParameters[i]);
                if (gpi?.DefaultType is { IsResolved: true } def)
                    args.Add(def.ContainsSelf() ? def.SubstituteSelf(unwrappedSource, this) : def);
                else
                {
                    allDefaults = false;
                    break;
                }
            }
            if (allDefaults && args.Count == ifaceTs.GenericParameters.Count)
                effectiveIfaceType = TypeRef.Generic(ifaceH, ifaceTs.Name.Text, args);
        }

        return new TraitConformance(
            System.Threading.Interlocked.Increment(ref nextConformanceSerial),
            unwrappedSource,
            effectiveIfaceType,
            ifaceH,
            Accessibility.Public,
            gpH,
            isExtension: false,
            ModuleName ?? string.Empty,
            ProjectId,
            syntax: null);
    }

    /// <summary> Determines whether an abstract associated type's bounds allow <c>Sized</c> (true unless explicitly <c>Unsized</c> or <c>Layout</c>). </summary>
    internal bool AreAssociatedBoundsSized(AliasSymbol assoc)
    {
        if (DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH))
        {
            foreach (var b in assoc.AssociatedBounds)
            {
                if (b.Handle is { } bh && (UnwrapAlias(bh) == sizedH || TypeRef.IsSubtypeOf(UnwrapAlias(bh), sizedH, this)))
                    return true;
            }
        }
        bool hasLayoutOrUnsized = false;
        foreach (var b in assoc.AssociatedBounds)
        {
            if (b.Handle is { } bh)
            {
                var ub = UnwrapAlias(bh);
                if (DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Layout, out var layoutH) && ub == layoutH)
                    hasLayoutOrUnsized = true;
            }
        }
        return !hasLayoutOrUnsized;
    }

    /// <summary>
    /// Searches an trait and its base traits for an associated <see cref="AliasSymbol"/> matching <paramref name="name"/> and <paramref name="genericArity"/>.
    /// </summary>
    internal bool FindAssociatedTypeInTrait(
        SymbolHandle ifaceHandle,
        string name,
        int genericArity,
        out SymbolHandle declaringIfaceHandle,
        out SymbolHandle assocHandle,
        out AliasSymbol? assocSymbol)
    {
        var visited = new HashSet<SymbolHandle>();
        var queue = new Queue<SymbolHandle>();
        ifaceHandle = UnwrapAlias(ifaceHandle);
        if (visited.Add(ifaceHandle))
            queue.Enqueue(ifaceHandle);

        while (queue.Count > 0)
        {
            var curH = queue.Dequeue();
            var curSym = GetTypeSymbol(curH);
            if (curSym is null)
                continue;

            if (curSym.EnclosingScope.GetChildScope(curH) is { } curScope)
            {
                if (curScope.SymbolsByName.TryGetValue(new SymbolPart(name, genericArity), out var hits))
                {
                    foreach (var hit in hits)
                    {
                        if (hit.Symbol is AliasSymbol aliasHit)
                        {
                            declaringIfaceHandle = curH;
                            assocHandle = hit.Handle;
                            assocSymbol = aliasHit;
                            return true;
                        }
                    }
                }
                if (genericArity != 0 && curScope.SymbolsByName.TryGetValue(new SymbolPart(name, 0), out var arityMismatchHits))
                {
                    foreach (var hit in arityMismatchHits)
                    {
                        if (hit.Symbol is AliasSymbol aliasHit)
                        {
                            declaringIfaceHandle = curH;
                            assocHandle = hit.Handle;
                            assocSymbol = aliasHit;
                            return true;
                        }
                    }
                }
            }

            foreach (var bt in curSym.BaseTypes)
            {
                if (bt.Handle is { } bh && visited.Add(UnwrapAlias(bh)))
                    queue.Enqueue(UnwrapAlias(bh));
            }
        }

        declaringIfaceHandle = default;
        assocHandle = default;
        assocSymbol = null;
        return false;
    }

    /// <summary>
    /// Normalizes a <see cref="ProjectionSemanticType"/> when its receiver is a concrete conforming type,
    /// returning the substituted RHS <see cref="TypeRef"/> of the matching associated <see cref="AliasSymbol"/>.
    /// </summary>
    internal bool TryNormalizeAssociatedTypeProjection(
        ProjectionSemanticType proj,
        out TypeRef normalized,
        HashSet<SymbolHandle>? activeNormalization = null,
        int depth = 0)
    {
        normalized = default;
        if (depth > 32)
            return false;

        var receiver = TypeRef.UnwrapDyn(TypeRef.UnwrapConformance(proj.ReceiverType));
        if (receiver.IsError || receiver.IsUnresolved || receiver.SpecialType is SelfSemanticType)
            return false;

        // Recursively normalize nested receiver projections (e.g. `<<T as A>.B as C>.D<'a>`).
        if (receiver.SpecialType is ProjectionSemanticType innerRecvProj)
        {
            if (!TryNormalizeAssociatedTypeProjection(innerRecvProj, out var normRecv, activeNormalization, depth + 1))
                return false;
            receiver = TypeRef.UnwrapDyn(TypeRef.UnwrapConformance(normRecv));
            if (receiver.IsError || receiver.IsUnresolved || receiver.SpecialType is SelfSemanticType)
                return false;
        }

        if (receiver.Handle is { Kind: SymbolKind.GenericParameter })
            return false;

        if (receiver.Handle is not { } recvRawH)
            return false;

        var targetHandle = UnwrapAlias(recvRawH);
        var declaringIfaceH = UnwrapAlias(proj.TraitHandle);

        AliasSymbol? implAlias = null;
        if (conformancesByTarget.TryGetValue(targetHandle, out var ownConfs))
        {
            for (int ci = 0; ci < ownConfs.Count; ci++)
            {
                if (ownConfs[ci].AssociatedTypeMap.TryGetValue(proj.AssociatedTypeHandle, out var mappedAliasH) &&
                    GetAliasSymbol(mappedAliasH) is { } mappedAlias)
                {
                    implAlias = mappedAlias;
                    break;
                }
            }
        }
        if (implAlias is null)
        {
            for (int ri = 0; ri < allReferencedProjects.Count && implAlias is null; ri++)
            {
                if (allReferencedProjects[ri].conformancesByTarget.TryGetValue(targetHandle, out var refConfs))
                {
                    for (int ci = 0; ci < refConfs.Count; ci++)
                    {
                        if (refConfs[ci].AssociatedTypeMap.TryGetValue(proj.AssociatedTypeHandle, out var mappedAliasH) &&
                            GetAliasSymbol(mappedAliasH) is { } mappedAlias)
                        {
                            implAlias = mappedAlias;
                            break;
                        }
                    }
                }
            }
        }

        SymbolHandle implHandle = default;
        if (implAlias is null)
        {
            var ifaceAlias = GetAliasSymbol(proj.AssociatedTypeHandle);
            if (ifaceAlias is not null)
            {
                var receiverSym = GetTypeSymbol(targetHandle);
                var receiverScope = receiverSym?.EnclosingScope.GetChildScope(targetHandle);
                if (FindMatchingMemberAliasInScope(receiverScope, ifaceAlias, declaringIfaceH) is { } directEntry)
                {
                    implHandle = directEntry.Handle;
                    implAlias = directEntry.Symbol as AliasSymbol;
                }
                if (implAlias is null)
                {
                    foreach (var ext in ExtensionSymbols)
                    {
                        if (ext.TargetTypeHandle is { } eth && UnwrapAlias(eth) == targetHandle &&
                            FindMatchingMemberAliasInScope(ext.Scope, ifaceAlias, declaringIfaceH) is { } extEntry)
                        {
                            implHandle = extEntry.Handle;
                            implAlias = extEntry.Symbol as AliasSymbol;
                            break;
                        }
                    }
                }
            }
        }
        else
        {
            foreach (var (h, s) in implAlias.EnclosingScope.Symbols)
            {
                if (ReferenceEquals(s, implAlias))
                {
                    implHandle = h;
                    break;
                }
            }
        }

        if (implAlias is null || implAlias.Target.IsUnresolved || implAlias.Target.IsError)
            return false;

        activeNormalization ??= [];
        if (!activeNormalization.Add(implHandle))
            return false;

        try
        {
            var subs = new Dictionary<SymbolHandle, TypeRef>();
            if (receiver.SpecialType is GenericSemanticType genRecv &&
                GetSymbol(targetHandle) is { } targetSym)
            {
                IReadOnlyList<SymbolHandle> targetGps = targetSym switch
                {
                    TypeSymbol ts => ts.GenericParameters,
                    _ => []
                };
                for (int i = 0; i < targetGps.Count && i < genRecv.TypeArguments.Count; i++)
                    subs[targetGps[i]] = genRecv.TypeArguments[i];
            }

            for (int i = 0; i < implAlias.GenericParameters.Count && i < proj.TypeArguments.Count; i++)
            {
                var arg = proj.TypeArguments[i];
                if (arg.SpecialType is ProjectionSemanticType argProj &&
                    TryNormalizeAssociatedTypeProjection(argProj, out var normArg, activeNormalization, depth + 1))
                {
                    arg = normArg;
                }
                subs[implAlias.GenericParameters[i]] = arg;
            }

            normalized = implAlias.Target.Substitute(subs, receiver, this);
            if (normalized.IsUnresolved)
                return false;

            // Fixed-point recursive normalization when RHS itself projects another associated type (cycle-guarded).
            if (normalized.SpecialType is ProjectionSemanticType rhsProj)
            {
                if (TryNormalizeAssociatedTypeProjection(rhsProj, out var further, activeNormalization, depth + 1))
                    normalized = further;
            }

            return !normalized.IsUnresolved;
        }
        finally
        {
            activeNormalization.Remove(implHandle);
        }
    }

    private SymbolEntry? FindMatchingMemberAliasInScope(Scope? scope, AliasSymbol ifaceAlias, SymbolHandle declaringIfaceH)
    {
        if (scope is null)
            return null;

        if (!scope.SymbolsByName.TryGetValue(ifaceAlias.Name, out var list))
            return null;

        var ifaceSym = GetTypeSymbol(declaringIfaceH);
        foreach (var entry in list)
        {
            if (entry.Symbol is not AliasSymbol cand || cand.IsAbstractAssociatedType)
                continue;
            if (cand.ExplicitTraitName is { } expName)
            {
                if (ifaceSym is not null && expName.Last.MatchesName(ifaceSym.Name))
                    return entry;
            }
            else
            {
                return entry;
            }
        }
        return null;
    }

    /// <summary>
    /// Resolves a dotted associated type projection (e.g. <c>self.Item&lt;'a&gt;</c>, <c>T.Item&lt;'a&gt;</c>,
    /// <c>(T as Iface).Item&lt;'a&gt;</c>, or <c>Lines.Item&lt;'a&gt;</c>).
    /// </summary>
    internal bool NeedsAssociatedTypeProjection(QualifiedType qualified, Scope scope)
    {
        if (qualified.Left is SelfType or GroupedType or ConformanceQualifiedType)
            return true;

        var scopedName = GetScopedSymbolName(qualified);
        var directHits = scope.ResolveType(scopedName);
        return directHits.Count == 0 || directHits[0].Symbol is AliasSymbol { IsAbstractAssociatedType: true };
    }

    internal bool TryResolveAssociatedTypeProjection(
        QualifiedType qualified,
        Scope scope,
        Func<TypeSyntax, Scope, bool, TypeRef> resolveTypeFn,
        bool reportDiagnostics,
        out TypeRef resolvedType)
    {
        resolvedType = default;

        bool forceProjection = qualified.Left is SelfType or GroupedType or ConformanceQualifiedType;
        if (!forceProjection)
        {
            var scopedName = GetScopedSymbolName(qualified);
            var directHits = scope.ResolveType(scopedName);
            if (directHits.Count > 0 && directHits[0].Symbol is not AliasSymbol { IsAbstractAssociatedType: true })
                return false;
        }

        // Flatten qualified segments into head segments + rightmost member segment
        var segments = new List<TypeSyntax>();
        TypeSyntax cur = qualified;
        while (cur is QualifiedType q)
        {
            segments.Add(q.Left);
            cur = q.Right;
        }
        segments.Add(cur);
        if (segments.Count < 2)
            return false;

        TypeSyntax prefixSyntax = segments[segments.Count - 2];
        for (int i = segments.Count - 3; i >= 0; i--)
            prefixSyntax = new QualifiedType(segments[i], qualified.Dot, prefixSyntax);

        TypeSyntax memberSyntax = segments[^1];
        string? assocName = memberSyntax switch
        {
            SimpleType st => st.Name.Value,
            GenericType gt => gt.Name.Value,
            _ => null
        };
        if (string.IsNullOrEmpty(assocName))
            return false;

        var leftType = resolveTypeFn(prefixSyntax, scope, false);
        if (leftType.IsError || leftType.IsUnresolved)
        {
            if (forceProjection && reportDiagnostics)
                _ = resolveTypeFn(prefixSyntax, scope, true);
            return forceProjection;
        }

        var resolvedArgs = new List<TypeRef>();
        if (memberSyntax is GenericType genMember)
        {
            resolvedArgs.Capacity = genMember.GenericArguments.Count;
            foreach (var argSyntax in genMember.GenericArguments)
                resolvedArgs.Add(resolveTypeFn(argSyntax, scope, reportDiagnostics));
        }

        TypeRef rawReceiver = TypeRef.UnwrapDyn(leftType);
        SymbolHandle ifaceH = default;
        TypeRef? ifaceType = null;
        SymbolHandle assocHandle = default;
        AliasSymbol? foundAssoc = null;

        if (rawReceiver.SpecialType is ConformanceSemanticType confRecv)
        {
            rawReceiver = confRecv.TargetType;
            ifaceType = confRecv.TraitType;
            if (confRecv.Conformance.TraitHandle != default)
                FindAssociatedTypeInTrait(confRecv.Conformance.TraitHandle, assocName, resolvedArgs.Count, out ifaceH, out assocHandle, out foundAssoc);
        }
        else if (rawReceiver.SpecialType is SelfSemanticType selfRecv)
        {
            if (selfRecv.TraitHandle != default)
                FindAssociatedTypeInTrait(selfRecv.TraitHandle, assocName, resolvedArgs.Count, out ifaceH, out assocHandle, out foundAssoc);
        }
        else if (rawReceiver.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
                 GetGenericParameterSymbol(gpH) is { } gpSym)
        {
            var candidates = new List<(SymbolHandle IfaceH, TypeRef IfaceType, SymbolHandle AssocH, AliasSymbol Assoc)>();
            var seenAssocHandles = new HashSet<SymbolHandle>();
            foreach (var c in gpSym.Constraints)
            {
                if (c.Handle is { } ch &&
                    FindAssociatedTypeInTrait(ch, assocName, resolvedArgs.Count, out var candIfaceH, out var candAssocH, out var candAssoc) &&
                    candAssoc is not null &&
                    seenAssocHandles.Add(candAssocH))
                {
                    candidates.Add((candIfaceH, c, candAssocH, candAssoc));
                }
            }

            if (candidates.Count == 1)
            {
                (ifaceH, ifaceType, assocHandle, foundAssoc) = candidates[0];
            }
            else if (candidates.Count > 1)
            {
                if (reportDiagnostics)
                {
                    var candNames = candidates.Select(c => GetTypeSymbol(c.IfaceH)?.Name.Text ?? c.IfaceH.ToString()).ToList();
                    Diagnostics.ReportAmbiguousAssociatedType(
                        memberSyntax.GetSpan() ?? qualified.GetSpan() ?? default,
                        gpSym.Name.Text,
                        assocName,
                        candNames,
                        qualified.GetSource());
                }
                resolvedType = TypeRef.Error;
                return true;
            }
        }
        else if (rawReceiver.Handle is { } concH)
        {
            var uConcH = UnwrapAlias(concH);
            if (GetTypeSymbol(uConcH) is { TypeKind: TypeKind.Trait })
            {
                FindAssociatedTypeInTrait(uConcH, assocName, resolvedArgs.Count, out ifaceH, out assocHandle, out foundAssoc);
            }
            else
            {
                var confs = new List<TraitConformance>();
                CollectConformancesForTarget(uConcH, confs);
                var candidates = new List<(SymbolHandle IfaceH, TypeRef IfaceType, SymbolHandle AssocH, AliasSymbol Assoc)>();
                var seenAssoc = new HashSet<SymbolHandle>();
                foreach (var conf in confs)
                {
                    if (FindAssociatedTypeInTrait(conf.TraitHandle, assocName, resolvedArgs.Count, out var candIfaceH, out var candAssocH, out var candAssoc) &&
                        candAssoc is not null &&
                        seenAssoc.Add(candAssocH))
                    {
                        candidates.Add((candIfaceH, conf.TraitType, candAssocH, candAssoc));
                    }
                }
                if (candidates.Count == 1)
                    (ifaceH, ifaceType, assocHandle, foundAssoc) = candidates[0];
                else if (candidates.Count > 1)
                {
                    if (reportDiagnostics)
                    {
                        var candNames = candidates.Select(c => GetTypeSymbol(c.IfaceH)?.Name.Text ?? c.IfaceH.ToString()).ToList();
                        Diagnostics.ReportAmbiguousAssociatedType(
                            memberSyntax.GetSpan() ?? qualified.GetSpan() ?? default,
                            rawReceiver.ToDisplayString(this),
                            assocName,
                            candNames,
                            qualified.GetSource());
                    }
                    resolvedType = TypeRef.Error;
                    return true;
                }
            }
        }

        if (foundAssoc is null || ifaceH == default)
        {
            if (forceProjection || rawReceiver.Handle is { Kind: SymbolKind.GenericParameter })
            {
                if (reportDiagnostics)
                {
                    Diagnostics.ReportInvalidAssociatedTypeProjection(
                        memberSyntax.GetSpan() ?? qualified.GetSpan() ?? default,
                        $"type '{rawReceiver.ToDisplayString(this)}' does not have an associated type named '{assocName}'",
                        $"unknown associated type '{assocName}'",
                        qualified.GetSource());
                }
                resolvedType = TypeRef.Error;
                return true;
            }
            return false;
        }

        if (foundAssoc.GenericParameters.Count != resolvedArgs.Count)
        {
            if (reportDiagnostics)
            {
                Diagnostics.ReportInvalidAssociatedTypeProjection(
                    memberSyntax.GetSpan() ?? qualified.GetSpan() ?? default,
                    $"associated type '{assocName}' expects {foundAssoc.GenericParameters.Count} generic argument(s), found {resolvedArgs.Count}",
                    $"expected {foundAssoc.GenericParameters.Count} argument(s)",
                    qualified.GetSource());
            }
            resolvedType = TypeRef.Error;
            return true;
        }

        ResolvedTree.AddReference(qualified, assocHandle);
        ResolvedTree.AddReference(memberSyntax, assocHandle);

        var projType = new ProjectionSemanticType(rawReceiver, ifaceH, ifaceType, assocHandle, resolvedArgs);
        if (TryNormalizeAssociatedTypeProjection(projType, out var normalized))
        {
            resolvedType = normalized;
            return true;
        }

        resolvedType = TypeRef.Projection(rawReceiver, ifaceH, ifaceType, assocHandle, resolvedArgs);
        return true;
    }
}
