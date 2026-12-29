using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    /// <summary>
    /// Reconstructs an trait <see cref="TypeRef"/> template replacing <c>self</c> type argument positions
    /// (including omitted <c>= self</c> default parameters) with <see cref="TypeRef.DerivedSelf"/> bound to <paramref name="originBaseHandle"/>,
    /// or returns <see langword="null"/> if no derived-self placeholder is present.
    /// </summary>
    private TypeRef? BuildSelfDerivedTraitTemplate(
        TypeSyntax syntax,
        TypeRef baseRef,
        SymbolHandle originBaseHandle,
        SymbolHandle unwrappedTraitHandle)
    {
        var template = RewriteSelfDerivedTemplate(syntax, baseRef, originBaseHandle, unwrappedTraitHandle);
        return ContainsDerivedSelf(template) ? template : null;
    }

    private TypeRef RewriteSelfDerivedTemplate(
        TypeSyntax syntax,
        TypeRef baseRef,
        SymbolHandle originBaseHandle,
        SymbolHandle unwrappedTraitHandle)
    {
        switch (syntax)
        {
            case GroupedType g:
                return RewriteSelfDerivedTemplate(g.InnerType, baseRef, originBaseHandle, unwrappedTraitHandle);

            case SelfType:
                return TypeRef.DerivedSelf(originBaseHandle);

            case QualifiedType q:
                return RewriteSelfDerivedTemplate(q.Right, baseRef, originBaseHandle, unwrappedTraitHandle);

            case ScopeQualifiedType sq:
                return RewriteSelfDerivedTemplate(sq.MemberType, baseRef, originBaseHandle, unwrappedTraitHandle);

            case ConformanceQualifiedType cq when baseRef.SpecialType is ConformanceSemanticType conf:
                return TypeRef.Conformance(
                    RewriteSelfDerivedTemplate(cq.TargetType, conf.TargetType, originBaseHandle, unwrappedTraitHandle),
                    conf.Conformance);

            case GenericType gen when baseRef.SpecialType is GenericSemanticType semGen:
            {
                var ifaceGps = GetGenericParameters(unwrappedTraitHandle);
                var newArgs = new List<TypeRef>(semGen.TypeArguments.Count);
                for (int i = 0; i < semGen.TypeArguments.Count; i++)
                {
                    if (i < gen.GenericArguments.Count)
                    {
                        newArgs.Add(RewriteSelfDerivedTemplate(gen.GenericArguments[i], semGen.TypeArguments[i], originBaseHandle, unwrappedTraitHandle));
                    }
                    else if (i < ifaceGps.Count &&
                             context.GetGenericParameterSymbol(ifaceGps[i]) is { DefaultType: { } def } &&
                             def.ContainsSelf())
                    {
                        newArgs.Add(def.SubstituteSelf(TypeRef.DerivedSelf(originBaseHandle), context));
                    }
                    else
                    {
                        newArgs.Add(semGen.TypeArguments[i]);
                    }
                }
                return TypeRef.Generic(semGen.TargetHandle, semGen.TargetName, newArgs);
            }

            case SimpleType when baseRef.SpecialType is GenericSemanticType semGenBare:
            {
                var ifaceGps = GetGenericParameters(unwrappedTraitHandle);
                var newArgs = new List<TypeRef>(semGenBare.TypeArguments.Count);
                for (int i = 0; i < semGenBare.TypeArguments.Count; i++)
                {
                    if (i < ifaceGps.Count &&
                        context.GetGenericParameterSymbol(ifaceGps[i]) is { DefaultType: { } def } &&
                        def.ContainsSelf())
                    {
                        newArgs.Add(def.SubstituteSelf(TypeRef.DerivedSelf(originBaseHandle), context));
                    }
                    else
                    {
                        newArgs.Add(semGenBare.TypeArguments[i]);
                    }
                }
                return TypeRef.Generic(semGenBare.TargetHandle, semGenBare.TargetName, newArgs);
            }

            case ModifiedType m:
                return baseRef.SpecialType switch
                {
                    PointerSemanticType p => TypeRef.Pointer(RewriteSelfDerivedTemplate(m.Type, p.ElementType, originBaseHandle, unwrappedTraitHandle), p.IsMutable),
                    ReferenceSemanticType r => TypeRef.Reference(RewriteSelfDerivedTemplate(m.Type, r.ElementType, originBaseHandle, unwrappedTraitHandle), r.IsMutable, lifetime: r.Lifetime),
                    OptionalSemanticType o => TypeRef.Optional(RewriteSelfDerivedTemplate(m.Type, o.ElementType, originBaseHandle, unwrappedTraitHandle), baseRef.Handle),
                    SliceSemanticType s => TypeRef.Slice(RewriteSelfDerivedTemplate(m.Type, s.ElementType, originBaseHandle, unwrappedTraitHandle), s.Dimension, baseRef.Handle),
                    ArraySemanticType a => TypeRef.Array(RewriteSelfDerivedTemplate(m.Type, a.ElementType, originBaseHandle, unwrappedTraitHandle), a.Sizes, baseRef.Handle),
                    _ => baseRef
                };

            case PrefixModifiedType pm:
                return baseRef.SpecialType switch
                {
                    DynSemanticType dyn when pm.Modifier is DynTypeModifier => TypeRef.Dyn(RewriteSelfDerivedTemplate(pm.Type, dyn.TargetType, originBaseHandle, unwrappedTraitHandle), dyn.IsExplicitDyn),
                    DynSemanticType dyn when pm.Modifier is SafeAliasTypeModifier or UnsafeAliasTypeModifier =>
                        TypeRef.Dyn(RewriteSelfDerivedTemplate(pm.Type, dyn.TargetType, originBaseHandle, unwrappedTraitHandle), dyn.IsExplicitDyn),
                    UntaggedSemanticType un => TypeRef.Untagged(RewriteSelfDerivedTemplate(pm.Type, un.InnerType, originBaseHandle, unwrappedTraitHandle)),
                    ReferenceSemanticType r => TypeRef.Reference(RewriteSelfDerivedTemplate(pm.Type, r.ElementType, originBaseHandle, unwrappedTraitHandle), r.IsMutable, lifetime: r.Lifetime),
                    PointerSemanticType p => TypeRef.Pointer(RewriteSelfDerivedTemplate(pm.Type, p.ElementType, originBaseHandle, unwrappedTraitHandle), p.IsMutable),
                    _ => baseRef
                };

            case TupleType tup when baseRef.SpecialType is TupleSemanticType semTup && tup.Elements.Count == semTup.Elements.Count:
            {
                var newElems = new List<TupleElement>(semTup.Elements.Count);
                for (int i = 0; i < tup.Elements.Count; i++)
                {
                    newElems.Add(new TupleElement(
                        RewriteSelfDerivedTemplate(tup.Elements[i].Type, semTup.Elements[i].Type, originBaseHandle, unwrappedTraitHandle),
                        semTup.Elements[i].Name));
                }
                return TypeRef.Tuple(newElems, baseRef.Handle);
            }

            default:
                return baseRef;
        }
    }

    private static bool ContainsDerivedSelf(TypeRef type) => type.SpecialType switch
    {
        DerivedSelfSemanticType => true,
        PointerSemanticType p => ContainsDerivedSelf(p.ElementType),
        ReferenceSemanticType r => ContainsDerivedSelf(r.ElementType),
        AliasSemanticType al => ContainsDerivedSelf(al.TargetType),
        SliceSemanticType s => ContainsDerivedSelf(s.ElementType),
        ArraySemanticType a => ContainsDerivedSelf(a.ElementType),
        OptionalSemanticType o => ContainsDerivedSelf(o.ElementType),
        TupleSemanticType t => t.Elements.Any(e => ContainsDerivedSelf(e.Type)),
        UnionSemanticType u => u.Variants.Any(v => ContainsDerivedSelf(v)),
        UntaggedSemanticType ut => ContainsDerivedSelf(ut.InnerType),
        DynSemanticType d => ContainsDerivedSelf(d.TargetType),
        ConformanceSemanticType c => ContainsDerivedSelf(c.TargetType) || ContainsDerivedSelf(c.TraitType),
        FunctionSemanticType f => ContainsDerivedSelf(f.ReturnType) || f.ParameterTypes.Any(p => ContainsDerivedSelf(p)),
        GenericSemanticType g => g.TypeArguments.Any(a => ContainsDerivedSelf(a)),
        PackIndexSemanticType pi => ContainsDerivedSelf(pi.PackType),
        ProjectionSemanticType pj => ContainsDerivedSelf(pj.ReceiverType) || pj.TypeArguments.Any(a => ContainsDerivedSelf(a)),
        _ => false
    };

    private bool TraitUsesSelf(SymbolHandle ifaceHandle, HashSet<SymbolHandle>? visited = null)
    {
        visited ??= [];
        ifaceHandle = context.UnwrapAlias(ifaceHandle);
        if (!visited.Add(ifaceHandle))
            return false;

        var ifaceSym = context.GetSymbol(ifaceHandle);
        if (ifaceSym is not (TypeSymbol { TypeKind: TypeKind.Trait } or NestedTypeSymbol { TypeKind: TypeKind.Trait }))
            return false;

        var ifaceScope = GetOwnedScope(ifaceSym);
        foreach (var sym in ifaceScope.Symbols.Values)
        {
            switch (sym)
            {
                case MethodSymbol ms:
                    if (ms.ReturnType.ContainsSelf())
                        return true;
                    int paramStart = (!ms.Flags.HasFlag(FunctionFlags.Static) &&
                                      ms.Parameters.Count > 0 &&
                                      context.GetParameterSymbol(ms.Parameters[0])?.IsReceiver == true)
                        ? 1
                        : 0;
                    for (int i = paramStart; i < ms.Parameters.Count; i++)
                    {
                        if (context.GetParameterSymbol(ms.Parameters[i])?.Type.ContainsSelf() == true)
                            return true;
                    }
                    break;

                case PropertySymbol ps:
                    if (ps.Type.ContainsSelf())
                        return true;
                    break;

                case AliasSymbol al:
                    if (al.AssociatedBounds.Any(b => b.ContainsSelf()) || (!al.IsAbstractAssociatedType && al.Target.ContainsSelf()))
                        return true;
                    break;
            }
        }

        IReadOnlyList<TypeRef> baseIfaces = ifaceSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            NestedTypeSymbol nts => nts.BaseTypes,
            _ => []
        };
        foreach (var baseRef in baseIfaces)
        {
            if (baseRef.Handle is { } bh && TraitUsesSelf(bh, visited))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Synthesizes inherited derived-self trait conformances across all top-level and nested types.
    /// </summary>
    private void SynthesizeDerivedConformances()
    {
        foreach (var type in context.TypeSymbols)
            SynthesizeDerivedConformancesForType(type, ResolutionContext.GetHandle(type));

        foreach (var type in context.NestedTypeSymbols)
            SynthesizeDerivedConformancesForType(type, ResolutionContext.GetHandle(type));
    }

    /// <summary>
    /// Propagates inheritable derived-self trait conformances from linearized non-trait bases
    /// onto <paramref name="typeSymbol"/>, rebinding the derived self type to <paramref name="typeHandle"/>.
    /// </summary>
    private void SynthesizeDerivedConformancesForType(Symbol typeSymbol, SymbolHandle typeHandle)
    {
        typeHandle = context.UnwrapAlias(typeHandle);
        if (typeSymbol.Name.IsWildcard)
            return;

        if (!TryGetNonTraitTypeMetadata(typeSymbol, out var genericParams, out var baseTypes, out var linearizedBases))
            return;

        if (linearizedBases.Count <= 1)
            return;

        var ownerSelf = BuildSelfTypeRef(typeHandle, typeSymbol.Name.Text, genericParams);
        var (baseTypeArgs, baseInstantiations) = CollectBaseStructMetadata(baseTypes);

        foreach (var rawBaseH in linearizedBases.Skip(1))
        {
            var baseH = context.UnwrapAlias(rawBaseH);
            var baseSym = context.GetSymbol(baseH);
            if (baseSym is null || IsTraitSymbol(baseSym))
                continue;

            var baseConfs = new List<TraitConformance>();
            context.CollectConformancesForTarget(baseH, baseConfs);

            foreach (var conf in baseConfs)
            {
                if (conf.IsExtension ||
                    conf.InheritedFromTypeHandle is not null ||
                    context.UnwrapAlias(conf.OwnerHandle) != baseH ||
                    context.IsNonInheritTrait(conf.TraitHandle))
                {
                    continue;
                }

                bool hasTemplate = conf.DerivedTraitTemplate is not null;
                if (!hasTemplate && !TraitUsesSelf(conf.TraitHandle))
                    continue;

                if (conf.Accessibility == Accessibility.Private)
                    continue;

                TypeRef? nextTemplate = null;
                TypeRef reboundIface;
                if (conf.DerivedTraitTemplate is { } template)
                {
                    var instantiatedTemplate = baseTypeArgs.TryGetValue(baseH, out var subst) && subst.Count > 0
                        ? template.Substitute(subst)
                        : template;
                    reboundIface = instantiatedTemplate.SubstituteDerivedSelf(baseH, ownerSelf);
                    nextTemplate = instantiatedTemplate;
                }
                else
                {
                    reboundIface = baseTypeArgs.TryGetValue(baseH, out var subst) && subst.Count > 0
                        ? conf.TraitType.Substitute(subst)
                        : conf.TraitType;
                }

                // Respect explicit conformances already declared on this derived type (or an earlier derived template).
                bool alreadyExists = context.Conformances.Any(existing =>
                    !existing.IsExtension &&
                    context.UnwrapAlias(existing.OwnerHandle) == typeHandle &&
                    existing.TraitHandle == conf.TraitHandle &&
                    existing.TraitType.Equals(reboundIface));

                if (alreadyExists)
                    continue;

                context.RegisterConformance(
                    ownerSelf,
                    reboundIface,
                    conf.TraitHandle,
                    conf.Accessibility,
                    typeHandle,
                    isExtension: false,
                    conf.Syntax,
                    derivedTraitTemplate: nextTemplate,
                    inheritedFromTypeHandle: baseH);
            }
        }
    }

    /// <summary>
    /// Traverses the non-trait base type graph starting from <paramref name="rootBases"/> to collect
    /// generic argument substitutions and instantiated <see cref="TypeRef"/>s per ancestor type.
    /// </summary>
    private (Dictionary<SymbolHandle, Dictionary<SymbolHandle, TypeRef>> TypeArgs, Dictionary<SymbolHandle, TypeRef> Instantiations)
        CollectBaseStructMetadata(IReadOnlyList<TypeRef> rootBases)
    {
        var argsMap = new Dictionary<SymbolHandle, Dictionary<SymbolHandle, TypeRef>>();
        var instMap = new Dictionary<SymbolHandle, TypeRef>();
        var visited = new HashSet<SymbolHandle>();

        void Visit(TypeRef typeRef, Dictionary<SymbolHandle, TypeRef> parentArgs)
        {
            if (typeRef.Handle is not { } rawH)
                return;

            var h = context.UnwrapAlias(rawH);
            var sym = context.GetSymbol(h);
            if (sym is null || IsTraitSymbol(sym) || !visited.Add(h))
                return;

            var subst = new Dictionary<SymbolHandle, TypeRef>(parentArgs);
            IReadOnlyList<SymbolHandle> gps = GetGenericParameters(h);
            if (typeRef.SpecialType is GenericSemanticType gen && gps.Count == gen.TypeArguments.Count)
            {
                for (int i = 0; i < gps.Count; i++)
                    subst[gps[i]] = gen.TypeArguments[i].Substitute(parentArgs);
            }

            argsMap[h] = subst;
            instMap[h] = parentArgs.Count > 0 ? typeRef.Substitute(parentArgs) : typeRef;

            IReadOnlyList<TypeRef> nextBases = sym switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };
            foreach (var nb in nextBases)
                Visit(nb, subst);
        }

        foreach (var rb in rootBases)
            Visit(rb, []);

        return (argsMap, instMap);
    }

    /// <summary>
    /// Validates <c>virtual</c> and <c>override</c> method declarations for receiver restrictions,
    /// matching base <c>virtual</c> targets, and signature/covariance compatibility.
    /// </summary>
    private void ValidateMethodOverrides()
    {
        foreach (var method in context.MethodSymbols)
        {
            if (method.Syntax is null)
                continue;

            bool isVirtual = method.Flags.HasFlag(FunctionFlags.Virtual);
            bool isOverride = method.Flags.HasFlag(FunctionFlags.Override);
            if (!isVirtual && !isOverride)
                continue;

            bool parentIsClass = method.Parent is { } vhParentH &&
                context.GetSymbol(context.UnwrapAlias(vhParentH)) is TypeSymbol { TypeKind: TypeKind.Class } or NestedTypeSymbol { TypeKind: TypeKind.Class };

            if (!parentIsClass &&
                method.Parameters.Count > 0 &&
                context.GetParameterSymbol(method.Parameters[0]) is { IsReceiver: true, ReceiverKind: ReceiverKind.Value })
            {
                var receiverSpan = method.Syntax.Signature.Identifier.GetSpan() ?? method.Syntax.GetSpan() ?? default;
                string kindKw = isOverride ? "'override'" : "'virtual'";
                context.Diagnostics.ReportInheritanceOrOverrideError(
                    receiverSpan,
                    $"cannot mark method '{method.Name.Text}' with value 'this' receiver as {kindKw}",
                    method.Syntax.GetSource(),
                    help: "use a reference receiver ('this&' or 'this mut&') for 'virtual' or 'override' methods");
            }

            if (!isOverride)
                continue;

            if (method.Parent is not { } rawParentH)
                continue;

            var parentH = context.UnwrapAlias(rawParentH);
            var parentSym = context.GetSymbol(parentH);
            if (parentSym is null || IsTraitSymbol(parentSym))
                continue;

            var span = method.Syntax.Signature.Identifier.GetSpan() ?? method.Syntax.GetSpan() ?? default;
            var source = method.Syntax.GetSource();

            if (method.Flags.HasFlag(FunctionFlags.Static))
            {
                context.Diagnostics.ReportInheritanceOrOverrideError(
                    span,
                    $"cannot mark static method '{method.Name.Text}' as 'override'",
                    source);
                continue;
            }

            if (!TryGetNonTraitTypeMetadata(parentSym, out _, out var baseTypes, out var linearizedBases))
                continue;

            var (baseTypeArgs, _) = CollectBaseStructMetadata(baseTypes);
            var (overridableBase, nonVirtualCandidate) = FindBaseMethodToOverride(method, linearizedBases);

            if (overridableBase is null)
            {
                if (nonVirtualCandidate is not null)
                {
                    var ownerName = nonVirtualCandidate.Parent is { } bh ? context.GetSymbol(bh)?.Name.Text ?? "base" : "base";
                    context.Diagnostics.ReportInheritanceOrOverrideError(
                        span,
                        $"cannot override non-virtual method '{ownerName}.{nonVirtualCandidate.Name.Text}'",
                        source,
                        nonVirtualCandidate.Syntax?.Signature.Identifier.GetSpan(),
                        nonVirtualCandidate.Syntax?.GetSource(),
                        "base method is not marked 'virtual'",
                        $"mark '{ownerName}.{nonVirtualCandidate.Name.Text}' as 'virtual' if overriding is intended");
                }
                else
                {
                    context.Diagnostics.ReportInheritanceOrOverrideError(
                        span,
                        $"method '{parentSym.Name.Text}.{method.Name.Text}' is marked 'override' cleanly, but no matching 'virtual' method was found on any base type",
                        source,
                        help: "remove 'override' or verify the method name, receiver, and parameter count match a base 'virtual' method");
                }
                continue;
            }

            if (!IsMethodOverrideCompatible(method, overridableBase, baseTypeArgs, out var mismatchReason))
            {
                var baseOwnerName = overridableBase.Parent is { } bh ? context.GetSymbol(bh)?.Name.Text ?? "base" : "base";
                context.Diagnostics.ReportInheritanceOrOverrideError(
                    span,
                    $"'{parentSym.Name.Text}.{method.Name.Text}' cannot override '{baseOwnerName}.{overridableBase.Name.Text}': {mismatchReason}",
                    source,
                    overridableBase.Syntax?.Signature.Identifier.GetSpan(),
                    overridableBase.Syntax?.GetSource(),
                    "overridden 'virtual' method declared here");
            }
        }
    }

    /// <summary>
    /// Searches <paramref name="linearizedBases"/> (excluding the derived type itself) for a matching
    /// overridable <c>virtual</c>/<c>override</c> method, also recording any non-virtual candidate for diagnostics.
    /// </summary>
    private (MethodSymbol? Overridable, MethodSymbol? NonVirtualMatch) FindBaseMethodToOverride(
        MethodSymbol derivedMethod,
        IReadOnlyList<SymbolHandle> linearizedBases)
    {
        MethodSymbol? nonVirtualFallback = null;
        bool hasReceiver = HasReceiverParam(derivedMethod);
        var derivedReceiverKind = hasReceiver ? context.GetParameterSymbol(derivedMethod.Parameters[0])?.Syntax?.Declarator.ReceiverKind : null;

        foreach (var rawBaseH in linearizedBases.Skip(1))
        {
            var baseH = context.UnwrapAlias(rawBaseH);
            var baseSym = context.GetSymbol(baseH);
            if (baseSym is null || IsTraitSymbol(baseSym))
                continue;

            var baseScope = GetOwnedScope(baseSym);
            foreach (var sym in baseScope.Symbols.Values)
            {
                if (sym is not MethodSymbol candidate || candidate.Flags.HasFlag(FunctionFlags.Static))
                    continue;

                if (!MethodNameAndScopeMatch(derivedMethod, candidate))
                    continue;

                if (candidate.GenericParameters.Count != derivedMethod.GenericParameters.Count ||
                    candidate.Parameters.Count != derivedMethod.Parameters.Count)
                    continue;

                if (HasReceiverParam(candidate) != hasReceiver)
                    continue;

                if (hasReceiver)
                {
                    var baseReceiverKind = context.GetParameterSymbol(candidate.Parameters[0])?.Syntax?.Declarator.ReceiverKind;
                    if (baseReceiverKind != derivedReceiverKind)
                        continue;
                }

                if (candidate.Flags.HasFlag(FunctionFlags.Virtual) || candidate.Flags.HasFlag(FunctionFlags.Override))
                    return (candidate, nonVirtualFallback);

                nonVirtualFallback ??= candidate;
            }
        }

        return (null, nonVirtualFallback);
    }

    /// <summary>Checks whether two methods share the same name and explicit trait-scoping qualifier.</summary>
    private bool MethodNameAndScopeMatch(MethodSymbol a, MethodSymbol b)
    {
        if (!a.Name.MatchesName(b.Name))
            return false;

        if (a.Flags.HasFlag(FunctionFlags.TraitScoped) != b.Flags.HasFlag(FunctionFlags.TraitScoped))
            return false;

        if (a.Flags.HasFlag(FunctionFlags.TraitScoped))
            return a.ExplicitTraitName is { } einA && b.ExplicitTraitName is { } einB && einA.Last.MatchesName(einB.Last);

        return true;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="method"/> declares a <c>this</c> receiver as its first parameter.</summary>
    private bool HasReceiverParam(MethodSymbol method) =>
        method.Parameters.Count > 0 &&
        context.GetParameterSymbol(method.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;

    /// <summary>
    /// Checks whether <paramref name="derivedMethod"/> has compatible generic parameters, parameter types,
    /// and covariant return type to override <paramref name="baseMethod"/>.
    /// </summary>
    private bool IsMethodOverrideCompatible(
        MethodSymbol derivedMethod,
        MethodSymbol baseMethod,
        Dictionary<SymbolHandle, Dictionary<SymbolHandle, TypeRef>> baseTypeArgs,
        out string mismatchReason)
    {
        var subst = new Dictionary<SymbolHandle, TypeRef>();
        if (baseMethod.Parent is { } rawBaseH &&
            baseTypeArgs.TryGetValue(context.UnwrapAlias(rawBaseH), out var ownerSubst))
        {
            foreach (var (k, v) in ownerSubst)
                subst[k] = v;
        }

        for (int g = 0; g < baseMethod.GenericParameters.Count; g++)
        {
            var baseGp = context.GetGenericParameterSymbol(baseMethod.GenericParameters[g]);
            var derivedGp = context.GetGenericParameterSymbol(derivedMethod.GenericParameters[g]);
            if (baseGp?.ParameterKind != derivedGp?.ParameterKind)
            {
                mismatchReason = "generic parameter kinds do not match";
                return false;
            }
            subst[baseMethod.GenericParameters[g]] = baseGp?.ParameterKind == GenericParameterKind.Lifetime
                ? TypeRef.Lifetime(LifetimeRef.Param(derivedMethod.GenericParameters[g]))
                : TypeRef.Resolved(derivedMethod.GenericParameters[g]);
        }

        for (int g = 0; g < baseMethod.GenericParameters.Count; g++)
        {
            var baseGp = context.GetGenericParameterSymbol(baseMethod.GenericParameters[g]);
            var derivedGp = context.GetGenericParameterSymbol(derivedMethod.GenericParameters[g]);
            if (baseGp?.ParameterKind != GenericParameterKind.Lifetime || derivedGp is null)
                continue;

            foreach (var dBound in derivedGp.OutlivesLifetimes)
            {
                bool covered = baseGp.OutlivesLifetimes.Any(b => SubstituteLifetime(b, subst) == dBound || (dBound.IsStatic && b.IsStatic));
                if (!covered)
                {
                    mismatchReason = $"override lifetime parameter '{derivedGp.Name.Text}' imposes stricter bound than base method";
                    return false;
                }
            }
        }

        int startIdx = HasReceiverParam(derivedMethod) ? 1 : 0;
        for (int i = startIdx; i < derivedMethod.Parameters.Count; i++)
        {
            var actualParam = context.GetParameterSymbol(derivedMethod.Parameters[i])?.Type ?? TypeRef.Unresolved;
            var expectedBaseParam = (context.GetParameterSymbol(baseMethod.Parameters[i])?.Type ?? TypeRef.Unresolved).Substitute(subst);

            bool compatible = actualParam.IsAssignableFrom(expectedBaseParam, context) &&
                              (IsTypeEquivalent(actualParam, expectedBaseParam) || actualParam.IsAssignableFrom(expectedBaseParam, context));
            if (!compatible)
            {
                mismatchReason = $"parameter #{i + 1 - startIdx} type '{actualParam.ToDisplayString(context)}' is not compatible with overridden parameter type '{expectedBaseParam.ToDisplayString(context)}'";
                return false;
            }
        }

        var actualReturn = derivedMethod.ReturnType;
        var expectedBaseReturn = baseMethod.ReturnType.Substitute(subst);
        if (!expectedBaseReturn.IsAssignableFrom(actualReturn, context))
        {
            mismatchReason = $"return type '{actualReturn.ToDisplayString(context)}' is not covariant with overridden return type '{expectedBaseReturn.ToDisplayString(context)}'";
            return false;
        }

        mismatchReason = string.Empty;
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> if any type along the linearized hierarchy from <paramref name="derivedHandle"/>
    /// down to (excluding) <paramref name="originBaseHandle"/> declares non-static instance fields.
    /// </summary>
    private bool HasAddedInstanceFieldsBetween(SymbolHandle derivedHandle, SymbolHandle originBaseHandle)
    {
        derivedHandle = context.UnwrapAlias(derivedHandle);
        originBaseHandle = context.UnwrapAlias(originBaseHandle);
        if (derivedHandle == originBaseHandle)
            return false;

        var derivedSym = context.GetSymbol(derivedHandle);
        IReadOnlyList<SymbolHandle> linearized = derivedSym switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            NestedTypeSymbol nts => nts.LinearizedBases,
            _ => []
        };

        var checkHandles = linearized.Count > 0 ? linearized : [derivedHandle];
        foreach (var rawH in checkHandles)
        {
            var h = context.UnwrapAlias(rawH);
            if (h == originBaseHandle)
                break;

            var sym = context.GetSymbol(h);
            if (sym is null || IsTraitSymbol(sym))
                continue;

            var scope = GetOwnedScope(sym);
            foreach (var member in scope.Symbols.Values)
            {
                if (member is FieldSymbol field && !field.Flags.HasFlag(VariableFlags.Static))
                    return true;
            }
        }

        return false;
    }

    private enum DerivedMethodMatchResult : byte
    {
        Incompatible = 0,
        Compatible = 1,
        NeedsOverrideForSelfReturn = 2
    }

    /// <summary>
    /// Evaluates whether an inherited <paramref name="ancestorMethod"/> satisfies an trait method signature
    /// on <paramref name="targetTypeSymbol"/> when rebinding derived-self types.
    /// </summary>
    private DerivedMethodMatchResult CheckDerivedInheritedMethodCompatibility(
        Symbol targetTypeSymbol,
        SymbolHandle targetTypeHandle,
        MethodSymbol ancestorMethod,
        IReadOnlyList<TypeRef> expectedParamTypes,
        TypeRef expectedReturn,
        Dictionary<SymbolHandle, TypeRef>? methodGenericSubst,
        int startIdx,
        SymbolHandle derivedOriginHandle)
    {
        if (ancestorMethod.Parent is not { } rawAncestorH)
            return DerivedMethodMatchResult.Incompatible;

        var ancestorH = context.UnwrapAlias(rawAncestorH);
        targetTypeHandle = context.UnwrapAlias(targetTypeHandle);

        IReadOnlyList<TypeRef> targetRootBases = targetTypeSymbol switch
        {
            TypeSymbol ts => ts.BaseTypes,
            NestedTypeSymbol nts => nts.BaseTypes,
            _ => []
        };
        IReadOnlyList<SymbolHandle> targetGenericParams = GetGenericParameters(targetTypeHandle);

        var (baseTypeArgs, baseInstantiations) = CollectBaseStructMetadata(targetRootBases);
        var ancestorType = baseInstantiations.TryGetValue(ancestorH, out var inst)
            ? inst
            : TypeRef.Resolved(ancestorH);
        var targetSelfType = BuildSelfTypeRef(targetTypeHandle, targetTypeSymbol.Name.Text, targetGenericParams);

        Dictionary<SymbolHandle, TypeRef>? ancestorSubst = baseTypeArgs.TryGetValue(ancestorH, out var aSubst) && aSubst.Count > 0
            ? new Dictionary<SymbolHandle, TypeRef>(aSubst)
            : null;

        if (methodGenericSubst is not null)
        {
            ancestorSubst ??= [];
            foreach (var (k, v) in methodGenericSubst)
                ancestorSubst[k] = v;
        }

        bool addsInstanceFields = HasAddedInstanceFieldsBetween(targetTypeHandle, derivedOriginHandle);

        TypeRef ApplySubst(TypeRef t) => ancestorSubst is not null ? t.Substitute(ancestorSubst) : t;

        for (int i = startIdx; i < expectedParamTypes.Count; i++)
        {
            var actualParam = ApplySubst(context.GetParameterSymbol(ancestorMethod.Parameters[i])?.Type ?? TypeRef.Unresolved);
            var expectedParam = expectedParamTypes[i];

            if (!IsDerivedInputParamCompatible(actualParam, expectedParam, ancestorType, targetSelfType, addsInstanceFields))
                return DerivedMethodMatchResult.Incompatible;
        }

        var actualReturn = ApplySubst(ancestorMethod.ReturnType);
        if (IsTypeEquivalent(actualReturn, expectedReturn))
            return DerivedMethodMatchResult.Compatible;

        if (MatchesWithAncestorToDerivedReplacement(actualReturn, expectedReturn, ancestorType, targetSelfType))
        {
            return addsInstanceFields && !ancestorMethod.Flags.HasFlag(FunctionFlags.Intrinsic)
                ? DerivedMethodMatchResult.NeedsOverrideForSelfReturn
                : DerivedMethodMatchResult.Compatible;
        }

        return DerivedMethodMatchResult.Incompatible;
    }

    /// <summary>
    /// Checks compatibility of an inherited input parameter type against an expected trait parameter type,
    /// accounting for reference/pointer variance and ancestor-to-derived self replacement.
    /// </summary>
    private bool IsDerivedInputParamCompatible(
        TypeRef actualParam,
        TypeRef expectedParam,
        TypeRef ancestorType,
        TypeRef derivedSelfType,
        bool addsInstanceFields)
    {
        if (IsTypeEquivalent(actualParam, expectedParam))
            return true;

        if (TryUnwrapSafeRefOrAlias(actualParam, out var actualRefElem, out bool actualRefMut) &&
            TryUnwrapSafeRefOrAlias(expectedParam, out var expectedRefElem, out bool expectedRefMut))
        {
            if (actualRefMut && !expectedRefMut)
                return false;

            return IsDerivedInputParamCompatible(actualRefElem, expectedRefElem, ancestorType, derivedSelfType, addsInstanceFields: false);
        }

        if (actualParam.SpecialType is PointerSemanticType actualPtr &&
            expectedParam.SpecialType is PointerSemanticType expectedPtr)
        {
            if (actualPtr.IsMutable && !expectedPtr.IsMutable)
                return false;

            return IsDerivedInputParamCompatible(actualPtr.ElementType, expectedPtr.ElementType, ancestorType, derivedSelfType, addsInstanceFields: false);
        }

        if (addsInstanceFields)
            return false;

        return MatchesWithAncestorToDerivedReplacement(actualParam, expectedParam, ancestorType, derivedSelfType);
    }

    /// <summary>
    /// Recursively checks whether <paramref name="actualType"/> matches <paramref name="expectedType"/>
    /// when replacing occurrences of <paramref name="ancestorType"/> with <paramref name="derivedSelfType"/>.
    /// </summary>
    private static bool TryUnwrapSafeRefOrAlias(TypeRef type, out TypeRef elementType, out bool isMutable)
    {
        switch (type.SpecialType)
        {
            case ReferenceSemanticType r:
                elementType = r.ElementType;
                isMutable = r.IsMutable;
                return true;
            case AliasSemanticType { IsUnsafe: false } a:
                elementType = a.TargetType;
                isMutable = a.IsMutable;
                return true;
            default:
                elementType = default;
                isMutable = false;
                return false;
        }
    }

    private bool MatchesWithAncestorToDerivedReplacement(
        TypeRef actualType,
        TypeRef expectedType,
        TypeRef ancestorType,
        TypeRef derivedSelfType)
    {
        var unwrappedAncestor = context.UnwrapAlias(ancestorType);
        var unwrappedActual = context.UnwrapAlias(actualType);
        var unwrappedExpected = context.UnwrapAlias(expectedType);

        if (IsTypeEquivalent(unwrappedActual, unwrappedAncestor) &&
            IsTypeEquivalent(unwrappedExpected, derivedSelfType))
            return true;

        if (TryUnwrapSafeRefOrAlias(unwrappedActual, out var arElem, out bool arMut) &&
            TryUnwrapSafeRefOrAlias(unwrappedExpected, out var erElem, out bool erMut))
            return arMut == erMut && MatchesWithAncestorToDerivedReplacement(arElem, erElem, unwrappedAncestor, derivedSelfType);

        if (unwrappedActual.SpecialType is PointerSemanticType ap && unwrappedExpected.SpecialType is PointerSemanticType ep)
            return ap.IsMutable == ep.IsMutable && MatchesWithAncestorToDerivedReplacement(ap.ElementType, ep.ElementType, unwrappedAncestor, derivedSelfType);

        if (unwrappedActual.SpecialType is OptionalSemanticType ao && unwrappedExpected.SpecialType is OptionalSemanticType eo)
            return MatchesWithAncestorToDerivedReplacement(ao.ElementType, eo.ElementType, unwrappedAncestor, derivedSelfType);

        if (unwrappedActual.SpecialType is GenericSemanticType ag &&
            unwrappedExpected.SpecialType is GenericSemanticType eg &&
            context.UnwrapAlias(ag.TargetHandle) == context.UnwrapAlias(eg.TargetHandle) &&
            ag.TypeArguments.Count == eg.TypeArguments.Count)
        {
            for (int i = 0; i < ag.TypeArguments.Count; i++)
            {
                if (!IsTypeEquivalent(ag.TypeArguments[i], eg.TypeArguments[i]) &&
                    !MatchesWithAncestorToDerivedReplacement(ag.TypeArguments[i], eg.TypeArguments[i], unwrappedAncestor, derivedSelfType))
                {
                    return false;
                }
            }
            return true;
        }

        if (unwrappedActual.SpecialType is TupleSemanticType at &&
            unwrappedExpected.SpecialType is TupleSemanticType et &&
            at.Elements.Count == et.Elements.Count)
        {
            for (int i = 0; i < at.Elements.Count; i++)
            {
                if (!IsTypeEquivalent(at.Elements[i].Type, et.Elements[i].Type) &&
                    !MatchesWithAncestorToDerivedReplacement(at.Elements[i].Type, et.Elements[i].Type, unwrappedAncestor, derivedSelfType))
                {
                    return false;
                }
            }
            return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts generic parameters, base types, and linearized base handles if <paramref name="sym"/> is a non-trait type.
    /// </summary>
    private static bool TryGetNonTraitTypeMetadata(
        Symbol sym,
        out IReadOnlyList<SymbolHandle> genericParams,
        out IReadOnlyList<TypeRef> baseTypes,
        out IReadOnlyList<SymbolHandle> linearizedBases)
    {
        switch (sym)
        {
            case TypeSymbol ts when ts.TypeKind != TypeKind.Trait:
                genericParams = ts.GenericParameters;
                baseTypes = ts.BaseTypes;
                linearizedBases = ts.LinearizedBases;
                return true;
            case NestedTypeSymbol nts when nts.TypeKind != TypeKind.Trait:
                genericParams = nts.GenericParameters;
                baseTypes = nts.BaseTypes;
                linearizedBases = nts.LinearizedBases;
                return true;
            default:
                genericParams = [];
                baseTypes = [];
                linearizedBases = [];
                return false;
        }
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="sym"/> is a top-level or nested trait type symbol.</summary>
    private static bool IsTraitSymbol(Symbol sym) => sym switch
    {
        TypeSymbol ts => ts.TypeKind == TypeKind.Trait,
        NestedTypeSymbol nts => nts.TypeKind == TypeKind.Trait,
        _ => false
    };
}
