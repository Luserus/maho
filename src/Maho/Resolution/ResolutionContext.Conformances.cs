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
    /// Creates and registers an <see cref="InterfaceConformance"/> entry in <see cref="Conformances"/>
    /// and indexes it by unwrapped target handle for fast lookup.
    /// </summary>
    /// <param name="targetType">The conforming target type.</param>
    /// <param name="interfaceType">The implemented interface type (potentially generic).</param>
    /// <param name="interfaceHandle">The raw handle of the implemented interface symbol.</param>
    /// <param name="accessibility">The declared accessibility of the conformance.</param>
    /// <param name="ownerHandle">The handle of the declaration (type or extension) owning the conformance.</param>
    /// <param name="isExtension">Whether the conformance was declared in an extension block.</param>
    /// <param name="syntax">Optional syntax node of the base type item.</param>
    /// <param name="derivedInterfaceTemplate">Optional template for conformances synthesized via interface inheritance.</param>
    /// <param name="inheritedFromTypeHandle">Optional handle of the ancestor type from which the conformance was inherited.</param>
    /// <returns>The newly created and registered <see cref="InterfaceConformance"/>.</returns>
    internal InterfaceConformance RegisterConformance(
        TypeRef targetType,
        TypeRef interfaceType,
        SymbolHandle interfaceHandle,
        Accessibility accessibility,
        SymbolHandle ownerHandle,
        bool isExtension,
        BaseTypeItemSyntax? syntax,
        TypeRef? derivedInterfaceTemplate = null,
        SymbolHandle? inheritedFromTypeHandle = null)
    {
        var unwrappedTargetH = ResolveTargetHandleForConformance(targetType);
        var unwrappedIfaceH = UnwrapAlias(interfaceHandle);
        var conformance = new InterfaceConformance(
            nextConformanceSerial++,
            targetType,
            interfaceType,
            unwrappedIfaceH,
            accessibility,
            ownerHandle,
            isExtension,
            ModuleName,
            ProjectId,
            syntax,
            derivedInterfaceTemplate,
            inheritedFromTypeHandle);

        Conformances.Add(conformance);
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

    /// <summary>
    /// Collects all conformances targeting <paramref name="targetTypeHandle"/> from the current project
    /// and its transitive <see cref="ReferencedProjects"/> into <paramref name="destination"/>.
    /// </summary>
    internal void CollectConformancesForTarget(
        SymbolHandle targetTypeHandle,
        List<InterfaceConformance> destination)
    {
        var visitedProjects = new HashSet<int>();
        CollectFromProject(this);

        void CollectFromProject(ResolutionContext proj)
        {
            if (!visitedProjects.Add(proj.ProjectId))
                return;

            if (proj.conformancesByTarget.TryGetValue(targetTypeHandle, out var localList))
                destination.AddRange(localList);

            foreach (var dep in proj.ReferencedProjects)
                CollectFromProject(dep);
        }
    }

    /// <summary>
    /// Returns whether <paramref name="handle"/> (after unwrapping aliases) refers to an interface
    /// marked with <see cref="TypeFlags.NonInherit"/>.
    /// </summary>
    internal bool IsNonInheritInterface(SymbolHandle handle)
    {
        var unwrapped = UnwrapAlias(handle);
        return GetSymbol(unwrapped) switch
        {
            TypeSymbol { TypeKind: TypeKind.Interface } ts => ts.Flags.HasFlag(TypeFlags.NonInherit),
            NestedTypeSymbol { TypeKind: TypeKind.Interface } nts => nts.Flags.HasFlag(TypeFlags.NonInherit),
            _ => false
        };
    }

    /// <summary>
    /// Returns whether <paramref name="handle"/> (after unwrapping aliases) refers to a sealed
    /// non-interface type, excluding intrinsic base marker types (<c>ValueType</c>, <c>Struct</c>, <c>Enum</c>).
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
            case NestedTypeSymbol nts:
                flags = nts.Flags;
                kind = nts.TypeKind;
                break;
            default:
                return false;
        }

        if (kind == TypeKind.Interface || !flags.HasFlag(TypeFlags.Sealed))
            return false;

        if (DiscoveredIntrinsics.TryGetKind(unwrapped, out var intrKind) &&
            intrKind is IntrinsicTypeKind.ValueType or IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
        {
            return false;
        }

        return true;
    }

    private readonly Dictionary<(TypeRef Target, SymbolHandle Iface), InterfaceConformance?> synthesizedTransferConformances = [];

    /// <summary>
    /// Returns or lazily synthesizes a compiler-generated <see cref="InterfaceConformance"/> for
    /// <c>Copy</c> or <c>Move</c> when <paramref name="ifaceHandle"/> is the corresponding intrinsic interface
    /// and <paramref name="targetType"/> classifies to that ownership kind.
    /// </summary>
    /// <param name="targetType">The concrete target type being checked for transfer conformance.</param>
    /// <param name="ifaceHandle">The interface handle to match against <c>Copy</c> or <c>Move</c>.</param>
    /// <returns>The cached or synthesized conformance, or <c>null</c> if not applicable.</returns>
    internal InterfaceConformance? TryGetOrSynthesizeTransferConformance(TypeRef targetType, SymbolHandle ifaceHandle)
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
            if (GetSymbol(uth) is TypeSymbol { TypeKind: TypeKind.Interface } or NestedTypeSymbol { TypeKind: TypeKind.Interface })
                return null;
            if (DiscoveredIntrinsics.TryGetKind(uth, out var intrKind) &&
                intrKind is IntrinsicTypeKind.ValueType or IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
                return null;
        }

        if (TypeContainsOpenGenericParameter(concreteTarget))
            return null;

        var key = (concreteTarget, unwrappedIfaceH);
        if (synthesizedTransferConformances.TryGetValue(key, out var cached))
            return cached;

        var classifier = new Ownership.OwnershipTypeClassifier(this);
        var ownership = classifier.Classify(concreteTarget);
        if ((isCopy && ownership != Ownership.OwnershipKind.Copy) ||
            (isMove && ownership != Ownership.OwnershipKind.Move))
        {
            synthesizedTransferConformances[key] = null;
            return null;
        }

        var ifaceSym = GetTypeSymbol(unwrappedIfaceH);
        string ifaceName = ifaceSym?.Name.Text ?? (isCopy ? "Copy" : "Move");
        var ifaceTypeRef = ifaceSym is { GenericParameters.Count: > 0 }
            ? TypeRef.Generic(unwrappedIfaceH, ifaceName, [concreteTarget])
            : TypeRef.Resolved(unwrappedIfaceH);

        var conf = new InterfaceConformance(
            nextConformanceSerial++,
            concreteTarget,
            ifaceTypeRef,
            unwrappedIfaceH,
            Accessibility.Public,
            concreteTarget.Handle ?? default,
            isExtension: false,
            ModuleName,
            ProjectId,
            syntax: null)
        {
            IsCompilerSynthesized = true
        };

        var opKind = isCopy ? OperatorKind.Copy : OperatorKind.Move;
        foreach (var op in DiscoveredOperators.GetOperators(opKind))
        {
            if (UnwrapAlias(op.InterfaceHandle) == unwrappedIfaceH)
                conf.MethodMap[op.MethodHandle] = op.MethodHandle;
        }

        synthesizedTransferConformances[key] = conf;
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
                return gen.TypeArguments.Any(TypeContainsOpenGenericParameter);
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
                return TypeContainsOpenGenericParameter(fn.ReturnType) || fn.ParameterTypes.Any(TypeContainsOpenGenericParameter);
            default:
                return false;
        }
    }

    /// <summary>
    /// Returns whether <paramref name="sourceHandle"/> or any of its declared base types/interfaces
    /// has a conformance to <paramref name="interfaceHandle"/> (respecting <see cref="TypeFlags.NonInherit"/>),
    /// optionally matching <paramref name="superGen"/> for generic interfaces.
    /// </summary>
    internal bool HasAnyConformance(SymbolHandle sourceHandle, SymbolHandle interfaceHandle, GenericSemanticType? superGen = null)
    {
        var unwrappedIfaceH = UnwrapAlias(interfaceHandle);
        bool targetIsNonInherit = IsNonInheritInterface(unwrappedIfaceH);
        var visited = new HashSet<SymbolHandle>();
        return CheckRecursive(UnwrapAlias(sourceHandle), isInheritedAncestor: false);

        bool CheckRecursive(SymbolHandle h, bool isInheritedAncestor)
        {
            if (!visited.Add(h))
                return false;

            if (isInheritedAncestor && targetIsNonInherit)
                return false;

            var list = new List<InterfaceConformance>();
            CollectConformancesForTarget(h, list);
            foreach (var conf in list)
            {
                if (isInheritedAncestor && IsNonInheritInterface(conf.InterfaceHandle))
                    continue;

                if (conf.InterfaceHandle == unwrappedIfaceH || TypeRef.IsSubtypeOf(conf.InterfaceHandle, unwrappedIfaceH, this, isInheritedBase: isInheritedAncestor))
                {
                    if (superGen is not null && conf.InterfaceType.SpecialType is GenericSemanticType confGen)
                    {
                        if (!confGen.Equals(superGen))
                            continue;
                    }
                    return true;
                }
            }

            IReadOnlyList<TypeRef> bases = (GetSymbol(h)) switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };
            foreach (var b in bases)
            {
                if (b.Handle is { } bh)
                {
                    var unwrappedBh = UnwrapAlias(bh);
                    bool bIsInterface = GetSymbol(unwrappedBh) is TypeSymbol { TypeKind: TypeKind.Interface } or NestedTypeSymbol { TypeKind: TypeKind.Interface };
                    if (CheckRecursive(unwrappedBh, isInheritedAncestor || !bIsInterface))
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
        InterfaceConformance? Conformance,
        IReadOnlyList<InterfaceConformance>? AmbiguousCandidates = null,
        string? AmbiguousModuleName = null);

    /// <summary>
    /// Resolves the enclosing owner symbol handle (type, nested type, or extension) for
    /// <paramref name="containingFunction"/> or by walking up <paramref name="scope"/>.
    /// </summary>
    internal SymbolHandle? GetEnclosingOwnerHandle(SymbolHandle containingFunction, Scope? scope)
    {
        if (containingFunction != default && GetSymbol(containingFunction) is { } fnSym)
        {
            if (fnSym is MethodSymbol m && m.Parent is { } mParent)
                return mParent;
            if (fnSym is PropertySymbol p && p.Parent is { } pParent)
                return pParent;
        }

        for (var cur = scope; cur is not null; cur = cur.Parent)
        {
            if (cur.Parent is { } parentScope)
            {
                foreach (var (assoc, childScope) in parentScope.ChildScopes)
                {
                    if (!ReferenceEquals(childScope, cur))
                        continue;

                    if (GetSymbol(assoc) is { } sym)
                    {
                        if (sym is ExtensionSymbol or TypeSymbol or NestedTypeSymbol)
                            return assoc;
                        if (sym is MethodSymbol m && m.Parent is { } mp)
                            return mp;
                        if (sym is PropertySymbol p && p.Parent is { } pp)
                            return pp;
                    }
                }
            }

            foreach (var ext in ExtensionSymbols)
            {
                if (ReferenceEquals(ext.Scope, cur))
                    return GetHandle(ext);
            }
        }

        return null;
    }

    /// <summary>
    /// Resolves the <see cref="InterfaceConformance"/> of <paramref name="sourceType"/> to
    /// <paramref name="expectedInterfaceType"/> from the context of <paramref name="scope"/> and
    /// <paramref name="containingFunction"/>, applying visibility tiers, module qualifiers,
    /// extension unification, inheritance, and synthesized transfer conformances.
    /// </summary>
    /// <param name="sourceType">The target type whose conformance is being resolved.</param>
    /// <param name="expectedInterfaceType">The interface type required at the call or conversion site.</param>
    /// <param name="explicitModuleQualifier">Optional module qualifier token restricting candidate modules.</param>
    /// <param name="scope">The lookup scope at the usage site.</param>
    /// <param name="containingFunction">The enclosing function or method handle, if any.</param>
    /// <returns>A <see cref="ConformanceLookupResult"/> describing the match, ambiguity, or inaccessibility.</returns>
    internal ConformanceLookupResult ResolveInterfaceConformance(
        TypeRef sourceType,
        TypeRef expectedInterfaceType,
        Token? explicitModuleQualifier,
        Scope? scope,
        SymbolHandle containingFunction)
    {
        var ifaceUnwrapped = UnwrapInterfaceRef(expectedInterfaceType);
        if (ifaceUnwrapped.Handle is not { } rawIfaceH)
            return new(ConformanceLookupStatus.NotApplicable, null);

        var ifaceH = UnwrapAlias(rawIfaceH);
        var ifaceSym = GetSymbol(ifaceH);
        bool isIfaceTarget = ifaceSym switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Interface,
            NestedTypeSymbol nts => nts.TypeKind == TypeKind.Interface,
            _ => false
        };
        if (!isIfaceTarget)
            return new(ConformanceLookupStatus.NotApplicable, null);

        var enclosingOwner = GetEnclosingOwnerHandle(containingFunction, scope);

        if (TypeRef.TryGetExplicitConformance(sourceType, out var explicitConf))
        {
            if (explicitConf.InterfaceHandle == ifaceH || TypeRef.IsSubtypeOf(explicitConf.InterfaceHandle, ifaceH, this))
            {
                if (!IsConformanceAccessible(explicitConf, enclosingOwner))
                    return new(ConformanceLookupStatus.Inaccessible, explicitConf);
                return new(ConformanceLookupStatus.Found, explicitConf);
            }
        }

        if (TypeRef.TryGetExplicitConformance(expectedInterfaceType, out var destExplicitConf))
        {
            if (destExplicitConf.InterfaceHandle == ifaceH || TypeRef.IsSubtypeOf(destExplicitConf.InterfaceHandle, ifaceH, this))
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

        if (GetSymbol(targetH) is GenericParameterSymbol)
            return new(ConformanceLookupStatus.NotApplicable, null);

        if (GetTypeSymbol(targetH) is { TypeKind: TypeKind.Interface })
            return new(ConformanceLookupStatus.NotApplicable, null);

        // Gather candidates on targetH (and non-interface linearized superclasses if targetH inherits them)
        var candidates = new List<InterfaceConformance>();
        var rawCandidates = new List<InterfaceConformance>();
        CollectConformancesForTypeHierarchy(targetH, rawCandidates);

        var expectedGen = ifaceUnwrapped.SpecialType as GenericSemanticType;
        var actualTargetGen = normalizedTarget.SpecialType as GenericSemanticType;
        foreach (var c in rawCandidates)
        {
            bool isAncestorConf = UnwrapAlias(c.TargetType.Handle ?? c.OwnerHandle) != targetH || c.InheritedFromTypeHandle is not null;
            if (isAncestorConf && (IsNonInheritInterface(ifaceH) || IsNonInheritInterface(c.InterfaceHandle)))
                continue;

            if (c.InterfaceHandle != ifaceH && !TypeRef.IsSubtypeOf(c.InterfaceHandle, ifaceH, this, isInheritedBase: isAncestorConf))
                continue;

            var effectiveIfaceType = c.InterfaceType;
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
                    NestedTypeSymbol nts => nts.GenericParameters,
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
            if (explicitModuleQualifier is null &&
                TryGetOrSynthesizeTransferConformance(normalizedTarget, ifaceH) is { } synthConf)
            {
                if (expectedGen is not null && synthConf.InterfaceType.SpecialType is GenericSemanticType synthGen &&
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
            var accessiblePerModule = new List<InterfaceConformance>();
            InterfaceConformance? inaccessibleInMod = null;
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
        InterfaceConformance? inaccessibleFallback = null;
        foreach (var c in candidates)
        {
            if (c.ModuleProjectId == ProjectId && c.Accessibility != Accessibility.Private)
            {
                if (IsConformanceAccessible(c, enclosingOwner))
                    return new(ConformanceLookupStatus.Found, c);
                inaccessibleFallback ??= c;
            }
        }

        // Tier 3: Imported modules' accessible conformances (Public or inherited Protected)
        var tier3 = new List<InterfaceConformance>();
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
            return new(ConformanceLookupStatus.Ambiguous, null, tier3);

        // Tier 4: An inaccessible conformance existed (e.g. private or foreign internal)
        inaccessibleFallback ??= candidates[0];
        return new(ConformanceLookupStatus.Inaccessible, inaccessibleFallback);
    }

    /// <summary>
    /// Collects conformances declared directly on <paramref name="targetH"/> as well as inheritable
    /// conformances from non-interface ancestors in its linearized base list.
    /// </summary>
    private void CollectConformancesForTypeHierarchy(SymbolHandle targetH, List<InterfaceConformance> results)
    {
        CollectConformancesForTarget(targetH, results);
        var sym = GetSymbol(targetH);
        IReadOnlyList<SymbolHandle> bases = sym switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            NestedTypeSymbol nts => nts.LinearizedBases,
            _ => []
        };
        foreach (var bh in bases.Skip(1))
        {
            if (GetTypeSymbol(bh) is { TypeKind: not TypeKind.Interface })
            {
                var ancestorConfs = new List<InterfaceConformance>();
                CollectConformancesForTarget(bh, ancestorConfs);
                foreach (var c in ancestorConfs)
                {
                    if (!IsNonInheritInterface(c.InterfaceHandle))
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
    private bool IsConformanceAccessible(InterfaceConformance c, SymbolHandle? enclosingOwner)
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
    private bool IsOwnerMatch(SymbolHandle? enclosingOwner, InterfaceConformance c)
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
            if (GetSymbol(cur) is NestedTypeSymbol nts && nts.Parent is { } pH)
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
    private bool IsOwnerWithinOrDerivedFrom(SymbolHandle? enclosingOwner, InterfaceConformance c)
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
    /// to obtain the underlying interface <see cref="TypeRef"/>.
    /// </summary>
    private static TypeRef UnwrapInterfaceRef(TypeRef t)
    {
        while (true)
        {
            if (t.SpecialType is DynSemanticType d) { t = d.TargetType; continue; }
            if (t.SpecialType is AliasSemanticType a) { t = a.TargetType; continue; }
            if (t.SpecialType is ReferenceSemanticType r) { t = r.ElementType; continue; }
            if (t.SpecialType is PointerSemanticType p) { t = p.ElementType; continue; }
            if (t.SpecialType is ConformanceSemanticType c) { t = c.InterfaceType; continue; }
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
            ReferenceSemanticType r when DiscoveredIntrinsics.TryGet(r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference, out var refH) => UnwrapAlias(refH),
            PointerSemanticType p when DiscoveredIntrinsics.TryGet(p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer, out var ptrH) => UnwrapAlias(ptrH),
            FunctionSemanticType f when DiscoveredIntrinsics.TryGet(f.IsDelegate ? KnownIntrinsics.Delegate : KnownIntrinsics.Function, out var fnH) => UnwrapAlias(fnH),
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
            DiscoveredIntrinsics.TryGet(r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference, out var refH))
        {
            string name = r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference;
            return TypeRef.Generic(UnwrapAlias(refH), name, [NormalizeTargetTypeForConformance(r.ElementType)]);
        }

        if (t.SpecialType is PointerSemanticType p &&
            DiscoveredIntrinsics.TryGet(p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer, out var ptrH))
        {
            string name = p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
            return TypeRef.Generic(UnwrapAlias(ptrH), name, [NormalizeTargetTypeForConformance(p.ElementType)]);
        }

        if (t.SpecialType is FunctionSemanticType f &&
            DiscoveredIntrinsics.TryGet(f.IsDelegate ? KnownIntrinsics.Delegate : KnownIntrinsics.Function, out var fnH))
        {
            string name = f.IsDelegate ? KnownIntrinsics.Delegate : KnownIntrinsics.Function;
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
    /// Pre-binds a module-qualified conformance interface <see cref="TypeSyntax"/> in <see cref="ResolvedTree"/>
    /// when strict scoped resolution fails but a single unambiguous type exists in the qualifier's global scope.
    /// </summary>
    internal void TryPrebindConformanceInterface(TypeSyntax typeSyntax, Scope scope)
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

            var h = GetHandle(found[0]);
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
    /// <param name="resolveInterfaceType">Callback to resolve the interface type syntax.</param>
    /// <param name="resolveTargetType">Callback to resolve the target type syntax.</param>
    /// <param name="reportDiagnostics">Whether to emit diagnostics for inaccessible or ambiguous conformances.</param>
    /// <returns>A conformance-wrapped <see cref="TypeRef"/> on success, or the resolved target type otherwise.</returns>
    internal TypeRef ResolveConformanceQualifiedType(
        ConformanceQualifiedType confQualified,
        Scope scope,
        SymbolHandle containingFunction,
        Func<TypeSyntax, Scope, TypeRef> resolveInterfaceType,
        Func<TypeSyntax, Scope, TypeRef> resolveTargetType,
        bool reportDiagnostics)
    {
        TryPrebindConformanceInterface(confQualified.InterfaceType, scope);
        var ifaceType = resolveInterfaceType(confQualified.InterfaceType, scope);
        var targetType = resolveTargetType(confQualified.TargetType, scope);

        if (targetType.IsError || ifaceType.IsError || targetType.IsUnresolved || ifaceType.IsUnresolved)
            return targetType;

        var qualifier = ExtractModuleQualifier(confQualified.InterfaceType);
        var lookup = ResolveInterfaceConformance(targetType, ifaceType, qualifier, scope, containingFunction);

        switch (lookup.Status)
        {
            case ConformanceLookupStatus.Found:
                ResolvedTree.AddConformance(confQualified, lookup.Conformance!);
                return TypeRef.Conformance(targetType, lookup.Conformance!);

            case ConformanceLookupStatus.Inaccessible:
                if (reportDiagnostics)
                {
                    Diagnostics.ReportInaccessibleInterfaceConformance(
                        confQualified.GetSpan() ?? default,
                        targetType.ToDisplayString(this),
                        lookup.Conformance!.InterfaceType.ToDisplayString(this),
                        lookup.Conformance.Accessibility.ToString().ToLowerInvariant(),
                        confQualified.GetSource());
                }
                return targetType;

            case ConformanceLookupStatus.Ambiguous:
                if (reportDiagnostics)
                {
                    var mods = lookup.AmbiguousCandidates!.Select(c => c.ModuleName).Distinct().ToList();
                    Diagnostics.ReportAmbiguousInterfaceConformance(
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
        InterfaceConformance? Conformance = null,
        IReadOnlyList<InterfaceConformance>? AmbiguousCandidates = null,
        string? AmbiguousModuleName = null);

    /// <summary>
    /// Checks whether <paramref name="argType"/> satisfies <paramref name="effectiveConstraint"/>,
    /// evaluating layout intrinsics, transfer constraints, interface conformances, generic parameter bounds,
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
            if (IsBuiltInLayoutInterface(cH))
                return new(GenericConstraintCheckStatus.Satisfied);

            if (DeclarationResolutionPass.TrySatisfiesTransferHierarchyConstraint(this, argType, cH, out bool trSatisfied))
                return new(trSatisfied ? GenericConstraintCheckStatus.Satisfied : GenericConstraintCheckStatus.Unsatisfied);
        }

        var lookup = ResolveInterfaceConformance(argType, effectiveConstraint, explicitModuleQualifier: null, scope, containingFunction);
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
                return new(GenericConstraintCheckStatus.Unsatisfied);
        }

        // NotApplicable: generic parameter argument, or non-interface / base-type constraint (e.g. where T : BaseStruct).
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

        if (unwrappedConstraint.Handle is { } reqBaseH && unwrappedArg.Handle is { } concreteArgH)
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

        if (effectiveConstraint.IsAssignableFrom(argType, this))
            return new(GenericConstraintCheckStatus.Satisfied);

        return new(GenericConstraintCheckStatus.Unsatisfied);
    }

    /// <summary>
    /// Creates a virtual public <see cref="InterfaceConformance"/> when <paramref name="sourceType"/>
    /// unwraps to a generic parameter that satisfies <paramref name="interfaceType"/>, filling any
    /// <c>Self</c> or default generic arguments on the interface.
    /// </summary>
    internal InterfaceConformance? CreateVirtualGenericParameterConformance(
        TypeRef sourceType,
        TypeRef interfaceType,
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

        var ifaceUnwrapped = UnwrapInterfaceRef(interfaceType);
        if (ifaceUnwrapped.Handle is not { } rawIfaceH)
            return null;
        var ifaceH = UnwrapAlias(rawIfaceH);
        if (GetSymbol(ifaceH) is not (TypeSymbol { TypeKind: TypeKind.Interface } or NestedTypeSymbol { TypeKind: TypeKind.Interface }))
            return null;

        var check = CheckGenericConstraint(unwrappedSource, interfaceType, scope, containingFunction);
        if (check.Status != GenericConstraintCheckStatus.Satisfied)
            return null;

        var effectiveIfaceType = ifaceUnwrapped;
        if (effectiveIfaceType.SpecialType is not GenericSemanticType &&
            GetTypeSymbol(ifaceH) is { GenericParameters.Count: > 0 } ifaceTs &&
            ifaceTs.GenericParameters[0] is { } p0H &&
            GetGenericParameterSymbol(p0H) is { HasSelfDefault: true })
        {
            var args = new List<TypeRef>(ifaceTs.GenericParameters.Count);
            for (int i = 0; i < ifaceTs.GenericParameters.Count; i++)
            {
                var gpi = GetGenericParameterSymbol(ifaceTs.GenericParameters[i]);
                if (gpi?.HasSelfDefault == true)
                    args.Add(unwrappedSource);
                else if (gpi?.DefaultType is { } def)
                    args.Add(def);
            }
            if (args.Count == ifaceTs.GenericParameters.Count)
                effectiveIfaceType = TypeRef.Generic(ifaceH, ifaceTs.Name.Text, args);
        }

        return new InterfaceConformance(
            nextConformanceSerial++,
            unwrappedSource,
            effectiveIfaceType,
            ifaceH,
            Accessibility.Public,
            gpH,
            isExtension: false,
            ModuleName,
            ProjectId,
            syntax: null);
    }

}
