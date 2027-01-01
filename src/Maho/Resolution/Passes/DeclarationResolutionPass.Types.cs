using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    /// <summary>
    /// Resets and resolves type and lifetime constraints from <c>where</c> clauses on generic parameters,
    /// recording explicit layout/sizedness flags and validating <c>This</c> generic arguments.
    /// </summary>
    private void ResolveTypeConstraints(
        IReadOnlyList<TypeConstraintClause> clauses,
        IReadOnlyList<SymbolHandle> parameters,
        Scope scope,
        List<LifetimeRef>? selfOutlives = null,
        SymbolHandle ownerHandle = default)
    {
        selfOutlives?.Clear();
        List<Expression>? valueConstraints = null;
        List<(TypeRef Left, TypeRef Right)>? typeEqConstraints = null;
        List<TypeEqualityConstraint>? deferredTypeEqs = null;
        foreach (var gpHandle in parameters)
        {
            if (gpHandle.Table == EishoCodec.TableId.GenericParamDef)
            {
                var gp = context.GenericParameterSymbols[gpHandle.RowIndex];
                gp.ResetBounds();
            }
        }

        foreach (var clause in clauses)
        {
            if (clause.IsValueClause)
            {
                foreach (var c in clause.Constraints)
                {
                    if (c is TypeEqualityConstraint teq)
                    {
                        deferredTypeEqs ??= [];
                        deferredTypeEqs.Add(teq);
                    }
                    else if (c is ValueConstraint vc)
                    {
                        valueConstraints ??= [];
                        ResolveExpression(vc.Expression, scope, ownerHandle);
                        valueConstraints.Add(vc.Expression);
                    }
                }
                continue;
            }

            if (clause.GenericParameter is null)
                continue;

            if (selfOutlives is not null &&
                clause.GenericParameter.Name.MatchingKind is MatchingKeywordKind.Self)
            {
                foreach (var constraint in clause.Constraints)
                {
                    if (constraint is LifetimeConstraint selfLt)
                    {
                        var lt = context.ResolveLifetimeToken(selfLt.Lifetime, scope, selfLt);
                        if (!lt.IsNone)
                            selfOutlives.Add(lt);
                    }
                    else
                    {
                        context.Diagnostics.ReportInvalidWhereConstraintTarget(
                            constraint.GetSpan() ?? clause.GetSpan() ?? default,
                            "self",
                            clause.GetSource());
                    }
                }
                continue;
            }

            var found = FindGenericParameter(parameters, context.GetScopedSymbolName(clause.GenericParameter).Last);
            if (found is not { } gpEntry)
                continue;
            var (handle, parameter) = gpEntry;

            context.ResolvedTree.AddReference(clause.GenericParameter, handle);

            if (parameter.ParameterKind is not (GenericParameterKind.Type or GenericParameterKind.Lifetime))
            {
                context.Diagnostics.ReportInvalidWhereConstraintTarget(
                    clause.GetSpan() ?? clause.GenericParameter.GetSpan() ?? default,
                    parameter.Name.Text,
                    clause.GetSource());
                continue;
            }

            foreach (var constraint in clause.Constraints)
            {
                if (constraint is TypeTypeConstraint typeConstraint)
                {
                    if (parameter.ParameterKind == GenericParameterKind.Lifetime)
                    {
                        context.Diagnostics.ReportInvalidWhereConstraintTarget(
                            typeConstraint.GetSpan() ?? clause.GenericParameter.GetSpan() ?? default,
                            parameter.Name.Text,
                            clause.GetSource());
                        continue;
                    }
                    var paramSelfRef = TypeRef.Resolved(handle);
                    var resolved = ResolveType(typeConstraint.Type, scope, isTraitBoundContext: true, implicitThisTarget: paramSelfRef, isConformanceOrConstraintContext: true);
                    var polarity = typeConstraint.Polarity;

                    if (polarity != EishoCodec.TraitBoundPolarity.Positive && !resolved.IsError && resolved.Handle is { } polH)
                    {
                        var unwrappedPol = context.UnwrapAlias(polH);
                        bool isTraitTarget = context.GetSymbol(unwrappedPol) is TypeSymbol { TypeKind: TypeKind.Trait };
                        if (!isTraitTarget)
                        {
                            string mod = polarity == EishoCodec.TraitBoundPolarity.Relaxed ? "?" : "!";
                            context.Diagnostics.ReportInvalidPolarityBound(
                                typeConstraint.GetSpan() ?? typeConstraint.Type.GetSpan() ?? default,
                                $"polarity modifier '{mod}' can only be applied to traits, not '{resolved.ToDisplayString(context)}'",
                                clause.GetSource());
                            continue;
                        }
                    }

                    parameter.AddTraitBound(resolved, polarity);
                }
                else if (constraint is LifetimeConstraint ltConstraint)
                {
                    var lt = context.ResolveLifetimeToken(ltConstraint.Lifetime, scope, ltConstraint);
                    if (!lt.IsNone)
                        parameter.OutlivesLifetimes.Add(lt);
                }
            }
        }

        foreach (var gpHandle in parameters)
        {
            if (gpHandle.Table == EishoCodec.TableId.GenericParamDef)
                ValidateGenericParameterPolarityContradictions(context.GenericParameterSymbols[gpHandle.RowIndex]);
        }

        if (deferredTypeEqs is { Count: > 0 })
        {
            typeEqConstraints = new List<(TypeRef Left, TypeRef Right)>(deferredTypeEqs.Count);
            foreach (var teq in deferredTypeEqs)
            {
                var left = ResolveType(teq.LeftType, scope, isTraitBoundContext: false, isConformanceOrConstraintContext: true);
                var right = ResolveType(teq.RightType, scope, isTraitBoundContext: false, isConformanceOrConstraintContext: true);
                if (!left.IsError && !right.IsError)
                    typeEqConstraints.Add((left, right));
            }
        }

        if (ownerHandle != default)
        {
            if (valueConstraints is { Count: > 0 })
                context.SetGenericValueConstraints(ownerHandle, valueConstraints);
            if (typeEqConstraints is { Count: > 0 })
                context.SetGenericTypeEqualityConstraints(ownerHandle, typeEqConstraints);
        }
    }

    /// <summary>Reports explicit or supertrait-implied <c>+Trait</c> vs <c>!Trait</c> contradictions on a generic parameter.</summary>
    private void ValidateGenericParameterPolarityContradictions(GenericParameterSymbol gp)
    {
        if (gp.ParameterKind != GenericParameterKind.Type || gp.TraitBounds.Count < 2)
            return;

        var span = gp.Syntax?.GetSpan() ?? default;
        var source = gp.Syntax?.GetSource();

        // Check direct explicit +X vs !X contradictions.
        for (int i = 0; i < gp.TraitBounds.Count; i++)
        {
            var a = gp.TraitBounds[i];
            if (a.Polarity != EishoCodec.TraitBoundPolarity.Positive || a.Trait.Handle is not { } ah)
                continue;
            var ua = context.UnwrapAlias(ah);

            for (int j = 0; j < gp.TraitBounds.Count; j++)
            {
                if (i == j)
                    continue;
                var b = gp.TraitBounds[j];
                if (b.Polarity != EishoCodec.TraitBoundPolarity.Negative || b.Trait.Handle is not { } bh)
                    continue;
                var ub = context.UnwrapAlias(bh);

                if (ua == ub)
                {
                    context.Diagnostics.ReportContradictoryPolarityBounds(
                        span,
                        $"generic parameter '{gp.Name.Text}' has contradictory bounds '{a.Trait.ToDisplayString(context)}' and '!{b.Trait.ToDisplayString(context)}'",
                        source);
                    return;
                }

                // Supertrait / implied contradiction (e.g. Class + !Managed, Super + !Sub where Super : Sub).
                bool managedImplied =
                    context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Managed, out var managedH) &&
                    ub == managedH &&
                    IsManagedConstraintTarget(context, ua);
                if (managedImplied || SatisfiesConstraint(context, ua, ub, []))
                {
                    context.Diagnostics.ReportContradictoryPolarityBounds(
                        span,
                        $"generic parameter '{gp.Name.Text}' has contradictory bounds: '{a.Trait.ToDisplayString(context)}' implies '{b.Trait.ToDisplayString(context)}', conflicting with '!{b.Trait.ToDisplayString(context)}'",
                        source);
                    return;
                }
            }
        }
    }

    /// <summary>Finds a generic parameter symbol and its handle matching <paramref name="name"/> in <paramref name="handles"/>.</summary>
    private (SymbolHandle Handle, GenericParameterSymbol Symbol)? FindGenericParameter(IReadOnlyList<SymbolHandle> handles, SymbolPart name)
    {
        foreach (var gpHandle in handles)
            if (gpHandle.Table == EishoCodec.TableId.GenericParamDef && context.GenericParameterSymbols[gpHandle.RowIndex].Name == name)
                return (gpHandle, context.GenericParameterSymbols[gpHandle.RowIndex]);

        return null;
    }

    /// <summary>Extracts any trailing generic parameter list from <paramref name="name"/> and resolves its declarations.</summary>
    private void ResolveGenericParameterDeclarations(NamedSyntax name, IReadOnlyList<SymbolHandle> parameters, Scope scope)
    {
        var genericName = name switch
        {
            GenericName generic => generic,
            QualifiedName qualified when qualified.Parts.Count > 0 => qualified.Parts[^1] as GenericName,
            _ => null
        };

        if (genericName is null)
            return;

        ResolveGenericParameterDeclarations(genericName.GenericParameters, parameters, scope);
    }

    /// <summary>
    /// Links generic parameter syntax nodes to their symbols and resolves their lifetime outlives bounds,
    /// constant parameter types, and default type arguments.
    /// </summary>
    private void ResolveGenericParameterDeclarations(SeparatedSyntaxList<GenericParameterSyntax> genericParams, IReadOnlyList<SymbolHandle> parameters, Scope scope)
    {
        for (int index = 0; index < genericParams.Count && index < parameters.Count; index++)
        {
            var handle = parameters[index];
            var paramSyntax = genericParams[index];
            context.ResolvedTree.AddReference(paramSyntax, handle);
            if (paramSyntax.OutlivesLifetimes.Count > 0)
            {
                var gpSym = context.GenericParameterSymbols[handle.RowIndex];
                foreach (var boundTok in paramSyntax.OutlivesLifetimes)
                {
                    var lt = context.ResolveLifetimeToken(boundTok, scope, paramSyntax);
                    if (!lt.IsNone)
                        gpSym.OutlivesLifetimes.Add(lt);
                }
            }
            if (paramSyntax.ConstantType is { } constantTypeSyntax)
            {
                context.GenericParameterSymbols[handle.RowIndex].ConstantType = ResolveType(constantTypeSyntax, scope);
            }
            if (paramSyntax.DefaultType is { } defaultTypeSyntax)
            {
                var defType = ResolveType(defaultTypeSyntax, scope);
                context.GenericParameterSymbols[handle.RowIndex].DefaultType = defType;
            }
        }
    }

    /// <summary>Resolves applied attribute names and argument expressions, returning the resolved attribute symbol handles.</summary>
    private List<SymbolHandle> ResolveAttributes(IReadOnlyList<AttributeListSyntax> attributes, Scope scope)
    {
        if (attributes.Count == 0)
            return [];

        List<SymbolHandle>? result = null;

        for (int li = 0; li < attributes.Count; li++)
        {
            var list = attributes[li];
            foreach (var attribute in list.Attributes)
            {
                SymbolEntry? resolvedAttrEntry = ResolveSingle(scope, context.GetScopedSymbolName(attribute.Name));
                Symbol? resolvedAttrSym = resolvedAttrEntry?.Symbol;
                bool isDeriveHelperDecl = resolvedAttrSym is not null &&
                    ReferenceEquals(resolvedAttrSym, context.DiscoveredOperators.DeriveHelperAttribute);
                bool isHelperName = isDeriveHelperDecl ||
                    (attribute.Name is SimpleName attrSimple &&
                     ((context.DiscoveredOperators.DeriveHelperAttribute is null &&
                       attrSimple.Name.Matches(KnownIntrinsics.DeriveHelperAttribute)) ||
                      (context.DeriveHelperAttributes.Count > 0 &&
                       context.DeriveHelperAttributes.Contains(attrSimple.Name.Value))));

                if (isHelperName)
                {
                    if (resolvedAttrEntry is { Handle: var helperHandle })
                    {
                        ResolveNamed(attribute.Name, scope, attribute);
                        (result ??= []).Add(helperHandle);
                    }
                    continue;
                }

                ResolveNamed(attribute.Name, scope, attribute);

                if (resolvedAttrEntry is { Handle: var attrHandle })
                    (result ??= []).Add(attrHandle);

                foreach (var argument in attribute.Arguments)
                    ResolveExpression(argument, scope, default);
            }
        }

        return result ?? [];
    }

    /// <summary>Resolves a separated list of type syntax nodes into their corresponding <see cref="TypeRef"/> values.</summary>
    private List<TypeRef> ResolveTypes(SeparatedSyntaxList<TypeSyntax> types, Scope scope, bool isTraitBoundContext = false)
    {
        var result = new List<TypeRef>(types.Count);

        foreach (var type in types)
            result.Add(ResolveType(type, scope, isTraitBoundContext: isTraitBoundContext));

        return result;
    }

    /// <summary>
    /// Resolves a <see cref="TypeSyntax"/> node into a semantic <see cref="TypeRef"/>,
    /// caching eligible results and recording the resolved type in <see cref="ResolutionContext.ResolvedTree"/>.
    /// </summary>
    private void TryReportSimplifiedQualifiedType(QualifiedType qualified, Scope scope, SymbolHandle resolvedHandle)
    {
        var segments = new List<(SymbolPart Part, TypeSyntax Syntax)>();
        var dots = new List<Token>();
        bool Flatten(TypeSyntax node)
        {
            switch (node)
            {
                case QualifiedType qt:
                    if (!Flatten(qt.Left)) return false;
                    dots.Add(qt.Dot);
                    return Flatten(qt.Right);
                case GenericType gt:
                    segments.Add((new SymbolPart(gt.Name, gt.GenericArguments.Count, context.GetSyntaxContext(gt)), gt));
                    return true;
                case SimpleType st:
                    segments.Add((new SymbolPart(st.Name, 0, context.GetSyntaxContext(st)), st));
                    return true;
                default:
                    return false;
            }
        }
        if (!Flatten(qualified) || segments.Count < 2 || dots.Count != segments.Count - 1)
            return;

        var leafPart = segments[^1].Part;
        if (!leafPart.SyntaxContext.IsRoot)
            return;

        var qualifierParts = new List<SymbolPart>(segments.Count - 1);
        for (int i = 0; i < segments.Count - 1; i++)
            qualifierParts.Add(segments[i].Part);

        // Only simplify pure namespace prefixes (skip if the leading name already resolves as a type, e.g. Outer.Inner).
        if (scope.GetTypeSymbols(qualifierParts[0]).Count > 0)
            return;

        if (!Scope.TryFindSimplifiedName(scope, qualifierParts, leafPart, resolvedHandle, typesOnly: true, out int dropCount, out string simplified))
            return;

        var startSpan = segments[0].Syntax.GetSpan();
        if (startSpan is null || dropCount <= 0 || dropCount > dots.Count)
            return;
        var endSpan = dots[dropCount - 1].Span;
        var redundantSpan = Maho.Text.TextSpan.FromBounds(startSpan.Value.Start, endSpan.End);
        context.Diagnostics.ReportNameCanBeSimplified(redundantSpan, simplified, qualified.GetSource());
    }

    private TypeRef ResolveType(TypeSyntax syntax, Scope scope, bool reportDiagnostics = true, bool allowInference = false, bool isUntaggedContext = false, bool isTraitBoundContext = false, bool isDynTargetContext = false, TypeRef? implicitThisTarget = null, bool isConformanceOrConstraintContext = false, AliasAllowance allowAlias = AliasAllowance.None, bool allowOpaqueReturn = false, SymbolHandle opaqueOwner = default)
    {
        bool canCache = implicitThisTarget is null && !isConformanceOrConstraintContext && !allowOpaqueReturn;
        byte flags = canCache
            ? (byte)((allowInference ? 1 : 0) | ((isTraitBoundContext || isDynTargetContext) ? 2 : 0) | ((int)allowAlias << 2))
            : (byte)0;
        if (canCache)
        {
            if (resolvedTypesFast.TryGetValue(syntax, out var fastEntry))
            {
                if (ReferenceEquals(fastEntry.Scope, scope) && fastEntry.Flags == flags)
                    return fastEntry.Type;
                if (resolvedTypesOverflow is not null && resolvedTypesOverflow.TryGetValue((syntax, scope, flags), out var overflowCached))
                    return overflowCached;
            }
        }

        var result = ResolveTypeCore(syntax, scope, reportDiagnostics, allowInference, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, isConformanceOrConstraintContext, allowAlias, allowOpaqueReturn, opaqueOwner);

        if (canCache && (reportDiagnostics || result.IsResolved))
        {
            if (!resolvedTypesFast.TryGetValue(syntax, out var existing))
                resolvedTypesFast[syntax] = (result, scope, flags);
            else if (ReferenceEquals(existing.Scope, scope) && existing.Flags == flags)
                resolvedTypesFast[syntax] = (result, scope, flags);
            else
                (resolvedTypesOverflow ??= [])[(syntax, scope, flags)] = result;
        }

        context.ResolvedTree.AddResolvedType(syntax, result, overwrite: reportDiagnostics);
        return result;
    }

    /// <summary>
    /// Core dispatcher that resolves all syntactic type forms (grouped, derived, lifetime, literal, function,
    /// inferred, union, tuple, modified, prefix-modified, generic, qualified, scope-qualified, conformance-qualified, and named types).
    /// </summary>
    private TypeRef ResolveTypeCore(TypeSyntax syntax, Scope scope, bool reportDiagnostics = true, bool allowInference = false, bool isUntaggedContext = false, bool isTraitBoundContext = false, bool isDynTargetContext = false, TypeRef? implicitThisTarget = null, bool isConformanceOrConstraintContext = false, AliasAllowance allowAlias = AliasAllowance.None, bool allowOpaqueReturn = false, SymbolHandle opaqueOwner = default)
    {
        if (syntax is GroupedType grouped)
        {
            return ResolveType(grouped.InnerType, scope, reportDiagnostics, allowInference, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, isConformanceOrConstraintContext, allowAlias);
        }

        if (syntax is LifetimeTypeSyntax ltArg)
            return TypeRef.Lifetime(context.ResolveLifetimeToken(ltArg.Lifetime, scope, ltArg, reportDiagnostics));

        if (syntax is ForallLifetimeTypeSyntax forallSyntax)
        {
            var names = new string[forallSyntax.Lifetimes.Count];
            for (int i = 0; i < names.Length; i++)
                names[i] = forallSyntax.Lifetimes[i].Lifetime.Value;
            ResolutionContext.PushBoundLifetimeScope(names);
            try
            {
                var inner = ResolveType(forallSyntax.InnerType, scope, reportDiagnostics, allowInference, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, isConformanceOrConstraintContext, allowAlias);
                return TypeRef.Forall(names.Length, inner);
            }
            finally
            {
                ResolutionContext.PopBoundLifetimeScope();
            }
        }

        if (syntax is SelfType selfTypeSyntax)
        {
            var resolvedSelf = context.ResolveEnclosingSelfType(scope, default, out var ownerH, out _);
            if (resolvedSelf.IsError)
            {
                if (reportDiagnostics)
                {
                    context.Diagnostics.ReportInvalidSelfTypeUsage(
                        selfTypeSyntax.Keyword.Span,
                        "outside a type, extension, or trait declaration",
                        selfTypeSyntax.GetSource());
                }
                return TypeRef.Error;
            }
            if (ownerH != default)
                context.ResolvedTree.AddReference(selfTypeSyntax, ownerH);
            return resolvedSelf;
        }

        if (syntax is ConstGenericArgument)
            return TypeRef.Inferred;

        if (syntax is ConstLiteralType constLit)
        {
            var litKind = constLit.LiteralKeyword.MatchingKind switch
            {
                MatchingKeywordKind.Float => CompileTimeLiteralKind.Float,
                MatchingKeywordKind.Str => CompileTimeLiteralKind.Str,
                MatchingKeywordKind.Char => CompileTimeLiteralKind.Char,
                _ => CompileTimeLiteralKind.Int
            };
            return TypeRef.Literal(litKind, "");
        }

        if (syntax is LiteralGenericArgument litArg)
        {
            var litKind = litArg.Expression.Literal.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False
                ? CompileTimeLiteralKind.Bool
                : litArg.Expression.Literal.Kind switch
                {
                    TokenKind.Float => CompileTimeLiteralKind.Float,
                    TokenKind.String => CompileTimeLiteralKind.Str,
                    TokenKind.Char => CompileTimeLiteralKind.Char,
                    _ => CompileTimeLiteralKind.Int
                };
            return TypeRef.Literal(litKind, litArg.Expression.Literal.Value);
        }

        if (syntax is PackIndexTypeSyntax packIdx)
        {
            var packType = ResolveType(packIdx.PackType, scope, reportDiagnostics);
            ResolveExpression(packIdx.IndexExpression, scope, default);
            var (constIdx, idxParamH, idxDisplay) = TryExtractPackIndexInfo(packIdx.IndexExpression);

            if (reportDiagnostics && ResolutionContext.ContainsAnyGenericParameter(context, packType, out var anyParam))
            {
                context.Diagnostics.ReportInvalidAnyGenericParameterUsage(
                    packIdx.PackType.GetSpan() ?? packIdx.GetSpan() ?? default,
                    anyParam,
                    "as a pack indexing target",
                    packIdx.GetSource());
                return TypeRef.Error;
            }

            if (!packType.IsError && !packType.IsUnresolved && packType.SpecialType is not TupleSemanticType and not PackIndexSemanticType)
            {
                bool isVariadicGp = packType.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
                    context.GetGenericParameterSymbol(gpH) is { IsVariadic: true };
                if (!isVariadicGp)
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportPackIndexError(
                            packIdx.PackType.GetSpan() ?? packIdx.GetSpan() ?? default,
                            $"cannot index non-pack type '{packType.ToDisplayString(context)}' with '...[...]'",
                            $"'{packType.ToDisplayString(context)}' is not a variadic type pack",
                            "use a variadic generic type parameter 'TPack...'",
                            packIdx.GetSource());
                    }
                    return TypeRef.Error;
                }
            }

            if (packType.SpecialType is TupleSemanticType tup && constIdx is { } ci && (ci < 0 || ci >= tup.Elements.Count))
            {
                if (reportDiagnostics)
                {
                    context.Diagnostics.ReportPackIndexError(
                        packIdx.IndexExpression.GetSpan() ?? packIdx.GetSpan() ?? default,
                        $"pack index {ci} is out of bounds for tuple of length {tup.Elements.Count}",
                        $"index {ci} out of bounds [0..{tup.Elements.Count})",
                        null,
                        packIdx.GetSource());
                }
                return TypeRef.Error;
            }

            return TypeRef.PackIndex(packType, constIdx, idxParamH, packIdx.IndexExpression, idxDisplay);
        }
        if (syntax is FunctionTypeSyntax fnSyntax)
        {
            TypeRef ret;
            if (fnSyntax.ArrowToken is not null)
                ret = ResolveType(fnSyntax.ReturnType, scope, reportDiagnostics);
            else
                ret = TypeRef.EmptyTuple;

            var paramTypes = new List<TypeRef>(fnSyntax.ParameterTypes.Count);
            foreach (var p in fnSyntax.ParameterTypes)
                paramTypes.Add(ResolveType(p, scope, reportDiagnostics));

            if (!context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Function))
            {
                if (reportDiagnostics)
                    context.Diagnostics.ReportMissingIntrinsicForSyntax(fnSyntax.FuncKeyword.Span, "function pointer type syntax", KnownIntrinsics.Function, fnSyntax.GetSource());
            }

            context.RecordIntrinsicTypeReference(fnSyntax, KnownIntrinsics.Function);
            return TypeRef.Function(ret, paramTypes);
        }

        if (syntax is TraitCombinationType traitComb)
        {
            var primary = ResolveType(traitComb.PrimaryType, scope, reportDiagnostics, isTraitBoundContext: true);
            if (reportDiagnostics && !primary.IsError && primary.Handle is { } primH)
            {
                var uPrimH = context.UnwrapAlias(primH);
                if (context.GetSymbol(uPrimH) is not TypeSymbol { TypeKind: TypeKind.Trait })
                {
                    context.Diagnostics.ReportInvalidPolarityBound(
                        traitComb.PrimaryType.GetSpan() ?? default,
                        $"trait combination principal type must be a trait, not '{primary.ToDisplayString(context)}'",
                        traitComb.GetSource());
                    return TypeRef.Error;
                }
                pendingObjectSafetyChecks.Add((traitComb, uPrimH, primary.ToDisplayString(context), primary.AsDyn?.AssociatedBindings));
            }

            var composed = new List<TypeRef>();
            var negBounds = new List<TypeRef>();
            foreach (var add in traitComb.AdditionalBounds)
            {
                var bt = ResolveType(add.Type, scope, reportDiagnostics, isTraitBoundContext: true);
                if (reportDiagnostics && !bt.IsError && bt.Handle is { } bh)
                {
                    var uBh = context.UnwrapAlias(bh);
                    if (context.GetSymbol(uBh) is not TypeSymbol { TypeKind: TypeKind.Trait })
                    {
                        context.Diagnostics.ReportInvalidPolarityBound(
                            add.Type.GetSpan() ?? default,
                            $"trait combination bound must be a trait, not '{bt.ToDisplayString(context)}'",
                            traitComb.GetSource());
                        continue;
                    }
                    if (add.Polarity == EishoCodec.TraitBoundPolarity.Negative &&
                        primary.Handle is { } pCheckH &&
                        context.UnwrapAlias(pCheckH) == uBh)
                    {
                        context.Diagnostics.ReportContradictoryPolarityBounds(
                            add.Type.GetSpan() ?? default,
                            $"trait object cannot require both '{primary.ToDisplayString(context)}' and '!{bt.ToDisplayString(context)}'",
                            traitComb.GetSource());
                        continue;
                    }
                }

                if (add.Polarity == EishoCodec.TraitBoundPolarity.Negative)
                    negBounds.Add(bt);
                else
                    composed.Add(bt);
            }

            if (primary.AsDyn is { } primDyn)
                return TypeRef.Dyn(primDyn.TargetType, composed, negBounds, primDyn.AssociatedBindings);
            return TypeRef.Dyn(primary, composed, negBounds);
        }

        if (syntax is UnionType union)
        {
            if (union.NamedElements.Count > 0)
            {
                var namedEntries = new List<UnionVariantEntry>(union.NamedElements.Count);
                var seenNames = new Dictionary<string, TypeRef>(System.StringComparer.Ordinal);
                foreach (var elem in union.NamedElements)
                {
                    var elemType = ResolveType(elem.Type, scope, reportDiagnostics);
                    if (reportDiagnostics && !elemType.IsError && !elemType.IsSized(context))
                        context.Diagnostics.ReportUnsizedTypeNotAllowed(elem.Type.GetSpan() ?? default, elemType.ToDisplayString(context), "as a union variant", elem.Type.GetSource());

                    string? name = elem.Name?.Value;
                    if (name is not null)
                    {
                        if (seenNames.TryGetValue(name, out var prevType) && !prevType.Equals(elemType) && !prevType.IsError && !elemType.IsError)
                        {
                            if (reportDiagnostics)
                                context.Diagnostics.ReportDuplicateNamedUnionVariant(elem.Name!.Span, name, elem.Name.Source);
                            continue;
                        }
                        seenNames[name] = elemType;
                    }
                    namedEntries.Add(new UnionVariantEntry(name, elemType));
                }
                return TypeRef.Union(namedEntries, isUntagged: false);
            }

            var elements = new List<TypeRef>(union.Variants.Count);
            foreach (var elem in union.Variants)
            {
                var elemType = ResolveType(elem, scope, reportDiagnostics);
                if (reportDiagnostics && !elemType.IsError && !elemType.IsSized(context))
                    context.Diagnostics.ReportUnsizedTypeNotAllowed(elem.GetSpan() ?? default, elemType.ToDisplayString(context), "as a union variant", elem.GetSource());
                elements.Add(elemType);
            }
            return TypeRef.Union(elements, isUntagged: false);
        }

        if (syntax is TupleType tuple)
        {
            if (tuple.Elements.Count == 0)
            {
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var emptyTupleH);
                context.RecordIntrinsicTypeReference(tuple, KnownIntrinsics.Tuple);
                return emptyTupleH != default ? TypeRef.Tuple([], emptyTupleH) : TypeRef.EmptyTuple;
            }

            var elements = new List<TupleElement>(tuple.Elements.Count);
            foreach (var elem in tuple.Elements)
            {
                var elemType = ResolveType(elem.Type, scope, reportDiagnostics);
                elements.Add(new TupleElement(elemType, elem.Name?.Value));
            }
            if (context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null && !context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Tuple))
            {
                if (reportDiagnostics)
                    context.Diagnostics.ReportMissingIntrinsicForSyntax(tuple.GetSpan() ?? default, "tuple type syntax", KnownIntrinsics.Tuple, tuple.GetSource());
            }
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupleHandle);
            context.RecordIntrinsicTypeReference(tuple, KnownIntrinsics.Tuple);
            return TypeRef.Tuple(elements, tupleHandle != default ? tupleHandle : null);
        }

        if (syntax is ModifiedType modified)
        {
            if (modified.Modifier is PointerTypeModifier ptrMod)
            {
                if (ReportInvalidDynIndirectionIfWrapped(modified.Type, modified, reportDiagnostics))
                    return TypeRef.Error;
                var inner = ResolveType(modified.Type, scope, reportDiagnostics, isDynTargetContext: isDynTargetContext);
                return ResolvePointerModifier(modified, inner, ptrMod.IsMutable, reportDiagnostics);
            }

            if (modified.Modifier is ReferenceTypeModifier refMod)
            {
                if (ReportInvalidDynIndirectionIfWrapped(modified.Type, modified, reportDiagnostics))
                    return TypeRef.Error;
                var inner = ResolveType(modified.Type, scope, reportDiagnostics, isDynTargetContext: isDynTargetContext);
                var refLt = context.ResolveLifetimeToken(refMod.Lifetime, scope, refMod, reportDiagnostics);
                return ResolveReferenceModifier(modified, inner, refMod.IsMutable, refLt, reportDiagnostics, isOut: refMod.IsOut);
            }

            var innerType = ResolveType(modified.Type, scope, reportDiagnostics);

            return modified.Modifier switch
            {
                OptionalTypeModifier => ResolveOptionalModifier(modified, innerType, reportDiagnostics),
                SliceTypeModifier sliceMod => ResolveSliceModifier(modified, sliceMod, innerType, reportDiagnostics),
                ArrayTypeModifier arrayMod => ResolveArrayModifier(modified, arrayMod, innerType, scope, reportDiagnostics),
                VariadicTypeModifier => innerType,
                _ => TypeRef.Error
            };
        }

        if (syntax is PrefixModifiedType prefixModified)
        {
            if (prefixModified.Modifier is SafeAliasTypeModifier safeMod)
            {
                if (allowAlias == AliasAllowance.None)
                {
                    if (reportDiagnostics)
                        context.Diagnostics.ReportAliasNotAllowedOutsideLocal(prefixModified.GetSpan() ?? default, "outside a local variable or parameter declaration", prefixModified.GetSource());
                    return TypeRef.Error;
                }
                if (ReportInvalidDynIndirectionIfWrapped(prefixModified.Type, prefixModified, reportDiagnostics))
                    return TypeRef.Error;
                var inner = ResolveType(prefixModified.Type, scope, reportDiagnostics, allowInference, isUntaggedContext, isDynTargetContext: isDynTargetContext);
                if (reportDiagnostics && !inner.IsError && !inner.IsUnresolved && !inner.ContainsSelf() &&
                    !SatisfiesUnmanagedForReference(context, inner))
                {
                    context.Diagnostics.ReportGenericConstraintTypeCategoryViolation(
                        prefixModified.Type.GetSpan() ?? prefixModified.GetSpan() ?? default,
                        inner.ToDisplayString(context),
                        "T",
                        safeMod.IsOut ? KnownIntrinsics.OutReference : (safeMod.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference),
                        "!Managed",
                        prefixModified.GetSource());
                    return TypeRef.Error;
                }
                var safeLt = context.ResolveLifetimeToken(safeMod.Lifetime, scope, safeMod, reportDiagnostics);
                context.RecordIntrinsicTypeReference(safeMod, safeMod.IsOut ? KnownIntrinsics.OutReference : (safeMod.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference));
                return TypeRef.Alias(inner, isMutable: safeMod.IsMutable, isUnsafe: false, lifetime: safeLt, isRValue: safeMod.IsRValue, isOut: safeMod.IsOut);
            }

            if (prefixModified.Modifier is UnsafeAliasTypeModifier unsafeMod)
            {
                if (allowAlias != AliasAllowance.All)
                {
                    if (reportDiagnostics)
                        context.Diagnostics.ReportAliasNotAllowedOutsideLocal(prefixModified.GetSpan() ?? default, "outside a local variable declaration", prefixModified.GetSource());
                    return TypeRef.Error;
                }
                if (ReportInvalidDynIndirectionIfWrapped(prefixModified.Type, prefixModified, reportDiagnostics))
                    return TypeRef.Error;
                var inner = ResolveType(prefixModified.Type, scope, reportDiagnostics, allowInference, isUntaggedContext, isDynTargetContext: isDynTargetContext);
                context.RecordIntrinsicTypeReference(unsafeMod, unsafeMod.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer);
                return TypeRef.Alias(inner, isMutable: unsafeMod.IsMutable, isUnsafe: true, isRValue: unsafeMod.IsRValue);
            }

            if (prefixModified.Modifier is UntaggedTypeModifier)
            {
                var inner = ResolveType(prefixModified.Type, scope, reportDiagnostics, allowInference, isUntaggedContext: true);
                if (reportDiagnostics && !inner.IsError)
                {
                    bool isUnionType = inner.Kind == TypeRefKind.Union || inner.SpecialType is UnionSemanticType;
                    if (!isUnionType && inner.Handle is { } h)
                    {
                        var sym = context.GetSymbol(context.UnwrapAlias(h));
                        isUnionType = sym is TypeSymbol ts && ts.TypeKind == TypeKind.Union;
                    }
                    if (!isUnionType)
                    {
                        context.Diagnostics.ReportInvalidModifier(
                            prefixModified.Modifier.GetSpan() ?? default,
                            "untagged",
                            "type",
                            inner.ToDisplayString(context),
                            prefixModified.Modifier.GetSource());
                    }
                }
                return TypeRef.Untagged(inner);
            }

            if (prefixModified.Modifier is DynTypeModifier)
            {
                var inner = ResolveType(prefixModified.Type, scope, reportDiagnostics, allowInference, isUntaggedContext, isDynTargetContext: true, allowAlias: allowAlias);
                return TypeRef.CreateValidatedDynType(inner, prefixModified, context, reportDiagnostics);
            }

            if (prefixModified.Modifier is SomeTypeModifier someMod)
            {
                if (!allowOpaqueReturn)
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportError(
                            "MH0340",
                            "'some' opaque return types are only allowed in function or method return position; use a 'where' clause for generic parameters or a bare trait name for dynamic dispatch",
                            someMod.GetSpan() ?? prefixModified.GetSpan() ?? default,
                            someMod.GetSource());
                    }
                    return TypeRef.Error;
                }
                var inner = ResolveType(prefixModified.Type, scope, reportDiagnostics, allowInference: false, isUntaggedContext: false, isTraitBoundContext: true, allowAlias: allowAlias);
                if (inner.IsError || inner.IsUnresolved)
                    return inner;
                var innerUnwrapped = inner;
                while (innerUnwrapped.SpecialType is AliasSemanticType al)
                    innerUnwrapped = al.TargetType;
                bool isTrait = innerUnwrapped.Handle is { } ih &&
                    context.GetTypeSymbol(context.UnwrapAlias(ih)) is { TypeKind: TypeKind.Trait };
                if (!isTrait)
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportError(
                            "MH0341",
                            $"'some' requires a trait type, but got '{inner.ToDisplayString(context)}'",
                            prefixModified.Type.GetSpan() ?? prefixModified.GetSpan() ?? default,
                            prefixModified.GetSource());
                    }
                    return TypeRef.Error;
                }
                return TypeRef.Opaque(inner, opaqueOwner);
            }

            if (prefixModified.Modifier is ManagedReferenceTypeModifier managedRefMod)
            {
                var inner = ResolveType(prefixModified.Type, scope, reportDiagnostics, allowInference, isUntaggedContext, isDynTargetContext: isDynTargetContext);
                string managedIntrinsic = managedRefMod.IsOut
                    ? KnownIntrinsics.ManagedOutReference
                    : (managedRefMod.IsMutable ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference);
                context.RecordIntrinsicTypeReference(managedRefMod, managedIntrinsic);

                if (reportDiagnostics && !inner.IsError && !inner.IsUnresolved && !inner.IsSized(context))
                {
                    context.Diagnostics.ReportGenericConstraintNotSized(
                        prefixModified.Type.GetSpan() ?? prefixModified.GetSpan() ?? default,
                        inner.ToDisplayString(context),
                        "T",
                        managedIntrinsic,
                        "Sized",
                        prefixModified.GetSource());
                }

                return TypeRef.ManagedReference(inner, isMutable: managedRefMod.IsMutable, isOut: managedRefMod.IsOut);
            }

            return TypeRef.Error;
        }

        if (syntax is GenericType generic)
        {
            TypeRef genericTarget = ResolveTypeName(generic, scope, reportDiagnostics);
            ResolveGenericArguments(generic, genericTarget.Handle, scope);
            CheckUntaggedUsage(genericTarget, syntax, isUntaggedContext, reportDiagnostics);

            if (genericTarget.Handle is { } h && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH) && h == optH && generic.GenericArguments.Count == 1)
            {
                var elemType = ResolveType(generic.GenericArguments[0], scope, reportDiagnostics);
                if (reportDiagnostics && !elemType.IsError && !elemType.IsSized(context))
                    context.Diagnostics.ReportGenericConstraintNotSized(generic.GenericArguments[0].GetSpan() ?? default, elemType.ToDisplayString(context), "T", KnownIntrinsics.Optional, "Sized", generic.GetSource());
                return TypeRef.Optional(elemType, optH);
            }

            if (genericTarget.IsResolved && genericTarget.Handle is { } targetH)
                return ResolveAndInstantiateGenericTarget(targetH, generic.Name.Value, generic.GenericArguments, scope, reportDiagnostics, implicitThisTarget, isConformanceOrConstraintContext);

            return genericTarget;
        }

        if (syntax is QualifiedType qualified)
        {
            if (context.NeedsAssociatedTypeProjection(qualified, scope) &&
                TryResolveAssociatedTypeProjectionCore(
                    qualified,
                    scope,
                    isUntaggedContext,
                    isTraitBoundContext,
                    isDynTargetContext,
                    implicitThisTarget,
                    isConformanceOrConstraintContext,
                    allowAlias,
                    reportDiagnostics,
                    out var projected))
            {
                return projected;
            }

            if (qualified.Right is GenericType qualifiedGeneric)
            {
                TypeRef target = ResolveTypeName(syntax, scope, reportDiagnostics);

                if (target.Handle is { } handle)
                {
                    context.ResolvedTree.AddReference(qualifiedGeneric, handle);
                    if (reportDiagnostics)
                        TryReportSimplifiedQualifiedType(qualified, scope, handle);
                }

                ResolveGenericArguments(qualifiedGeneric, target.Handle, scope);
                CheckUntaggedUsage(target, syntax, isUntaggedContext, reportDiagnostics);

                if (target.Handle is { } qh && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var qOptH) && qh == qOptH && qualifiedGeneric.GenericArguments.Count == 1)
                {
                    var elemType = ResolveType(qualifiedGeneric.GenericArguments[0], scope, reportDiagnostics);
                    if (reportDiagnostics && !elemType.IsError && !elemType.IsSized(context))
                        context.Diagnostics.ReportGenericConstraintNotSized(qualifiedGeneric.GenericArguments[0].GetSpan() ?? default, elemType.ToDisplayString(context), "T", KnownIntrinsics.Optional, "Sized", qualifiedGeneric.GetSource());
                    return TypeRef.Optional(elemType, qOptH);
                }

                if (target.IsResolved && target.Handle is { } qtargetH)
                    return ResolveAndInstantiateGenericTarget(qtargetH, qualifiedGeneric.Name.Value, qualifiedGeneric.GenericArguments, scope, reportDiagnostics, implicitThisTarget, isConformanceOrConstraintContext);

                return target;
            }

            TypeRef result = ResolveTypeName(syntax, scope, reportDiagnostics);

            if (result.Handle is { } rightHandle)
            {
                context.ResolvedTree.AddReference(qualified.Right, rightHandle);
                if (reportDiagnostics)
                    TryReportSimplifiedQualifiedType(qualified, scope, rightHandle);
            }

            return FinalizeNonGenericType(result, syntax, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, reportDiagnostics);
        }

        if (syntax is ScopeQualifiedType scopeQualified)
        {
            return ResolveScopeQualifiedType(scopeQualified, scope, reportDiagnostics, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, isConformanceOrConstraintContext);
        }

        if (syntax is ConformanceQualifiedType confQualified)
        {
            return ResolveConformanceQualifiedTypeCore(
                confQualified,
                scope,
                reportDiagnostics,
                isUntaggedContext,
                isTraitBoundContext,
                isDynTargetContext);
        }

        ResolveTypeChildren(syntax, scope);

        var finalRes = ResolveTypeName(syntax, scope, reportDiagnostics);
        return FinalizeNonGenericType(finalRes, syntax, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, reportDiagnostics);
    }

    /// <summary>
    /// Extracted helper so <see cref="ResolveTypeCore"/> does not allocate a closure object on every invocation.
    /// </summary>
    private bool TryResolveAssociatedTypeProjectionCore(
        QualifiedType qualified,
        Scope scope,
        bool isUntaggedContext,
        bool isTraitBoundContext,
        bool isDynTargetContext,
        TypeRef? implicitThisTarget,
        bool isConformanceOrConstraintContext,
        AliasAllowance allowAlias,
        bool reportDiagnostics,
        out TypeRef projected) =>
        context.TryResolveAssociatedTypeProjection(
            qualified,
            scope,
            (ts, sc, rep) => ResolveType(ts, sc, rep, allowInference: false, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, isConformanceOrConstraintContext, allowAlias),
            reportDiagnostics,
            out projected);

    /// <summary>
    /// Extracted helper so <see cref="ResolveTypeCore"/> does not allocate a closure object on every invocation.
    /// </summary>
    private TypeRef ResolveConformanceQualifiedTypeCore(
        ConformanceQualifiedType confQualified,
        Scope scope,
        bool reportDiagnostics,
        bool isUntaggedContext,
        bool isTraitBoundContext,
        bool isDynTargetContext) =>
        context.ResolveConformanceQualifiedType(
            confQualified,
            scope,
            default,
            (ts, sc) => ResolveType(ts, sc, reportDiagnostics, allowInference: false, isUntaggedContext: false, isTraitBoundContext: true),
            (ts, sc) => ResolveType(ts, sc, reportDiagnostics, allowInference: false, isUntaggedContext, isTraitBoundContext, isDynTargetContext),
            reportDiagnostics);

    /// <summary>
    /// Resolves generic type arguments (filling omitted <c>This</c> or default type parameters),
    /// validates argument conformances, and instantiates the target type.
    /// </summary>
    private TypeRef ResolveAndInstantiateGenericTarget(
        SymbolHandle targetH,
        string targetName,
        SeparatedSyntaxList<TypeSyntax> genericArguments,
        Scope scope,
        bool reportDiagnostics,
        TypeRef? implicitThisTarget,
        bool isConformanceOrConstraintContext)
    {
        var genericParams = GetGenericParameters(targetH);
        var positionalSyntax = new List<TypeSyntax>(genericArguments.Count);
        List<AssociatedTypeBinding>? assocBindings = null;
        bool targetIsTrait = context.GetSymbol(context.UnwrapAlias(targetH)) is TypeSymbol { TypeKind: TypeKind.Trait };

        for (int i = 0; i < genericArguments.Count; i++)
        {
            if (genericArguments[i] is AssociatedTypeBindingSyntax binding)
            {
                if (!targetIsTrait)
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportInvalidPolarityBound(
                            binding.GetSpan() ?? default,
                            $"associated type binding '{binding.Name.Value} = ...' is only valid on traits, not '{targetName}'",
                            binding.GetSource());
                    }
                    continue;
                }
                if (!context.TryFindAssociatedTypeOnTraitHierarchy(context.UnwrapAlias(targetH), binding.Name.Value, out _, out _))
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportInvalidAssociatedTypeProjection(
                            binding.Name.Span,
                            $"trait '{targetName}' does not have an associated type named '{binding.Name.Value}'",
                            $"unknown associated type '{binding.Name.Value}'",
                            binding.GetSource());
                    }
                    continue;
                }
                var boundRef = ResolveType(binding.Type, scope, reportDiagnostics);
                assocBindings ??= [];
                assocBindings.Add(new AssociatedTypeBinding(binding.Name.Value, boundRef));
            }
            else
            {
                positionalSyntax.Add(genericArguments[i]);
            }
        }

        var typeArgs = new List<TypeRef>(positionalSyntax.Count);
        for (int i = 0; i < positionalSyntax.Count; i++)
        {
            var arg = positionalSyntax[i];
            var gp = i < genericParams.Count && genericParams[i].Kind is SymbolKind.GenericParameter
                ? context.GetGenericParameterSymbol(genericParams[i])
                : (genericParams.Count > 0 && genericParams[^1].Kind is SymbolKind.GenericParameter && context.GetGenericParameterSymbol(genericParams[^1]) is { IsVariadic: true } vp
                    ? vp
                    : null);

            if (gp is not null && gp.ParameterKind is not (GenericParameterKind.Type or GenericParameterKind.Lifetime))
                typeArgs.Add(ResolveNonTypeGenericArgument(arg, gp, scope, targetName, reportDiagnostics));
            else
                typeArgs.Add(ResolveType(arg, scope, reportDiagnostics));
        }
        if (typeArgs.Count < genericParams.Count)
        {
            Dictionary<SymbolHandle, TypeRef>? defaultSubs = null;
            for (int i = typeArgs.Count; i < genericParams.Count; i++)
            {
                var gp = context.GetGenericParameterSymbol(genericParams[i]);
                if (gp?.DefaultType is { IsResolved: true } def)
                {
                    if (defaultSubs is null && i > 0)
                    {
                        defaultSubs = new Dictionary<SymbolHandle, TypeRef>();
                        for (int j = 0; j < typeArgs.Count; j++)
                            defaultSubs[genericParams[j]] = typeArgs[j];
                    }
                    var resolvedDef = defaultSubs is { Count: > 0 }
                        ? def.Substitute(defaultSubs, implicitThisTarget, context)
                        : (implicitThisTarget is { } selfDef && def.ContainsSelf() ? def.SubstituteSelf(selfDef, context) : def);
                    typeArgs.Add(resolvedDef);
                    if (defaultSubs is not null)
                        defaultSubs[genericParams[i]] = resolvedDef;
                }
                else
                {
                    break;
                }
            }
        }

        if (genericParams.Count == 0 || typeArgs.Count > 0)
        {
            if (deferGenericConstraintChecks && reportDiagnostics)
            {
                deferredGenericConstraintChecks.Add((targetH, positionalSyntax, typeArgs, scope, isConformanceOrConstraintContext));
            }
            else
            {
                context.ValidateGenericTypeArgumentConformances(targetH, reportDiagnostics ? positionalSyntax : [], typeArgs, scope, default, reportDiagnostics, isConformanceOrConstraintContext);
            }
        }

        if (assocBindings is { Count: > 0 })
        {
            var baseTrait = typeArgs.Count == 0
                ? TypeRef.Resolved(targetH)
                : InstantiateSpecialOrGenericType(targetH, targetName, typeArgs, genericArguments);
            return TypeRef.Dyn(baseTrait, composed: null, negativeBounds: null, associatedBindings: assocBindings);
        }

        return InstantiateSpecialOrGenericType(targetH, targetName, typeArgs, genericArguments);
    }

    /// <summary>
    /// Validates <c>untagged</c> usage on a non-generic type reference and either synthesizes defaulted
    /// <c>This</c>/default generic arguments or reports a missing explicit <c>This</c> argument error.
    /// </summary>
    private TypeRef FinalizeNonGenericType(
        TypeRef result,
        TypeSyntax syntax,
        bool isUntaggedContext,
        bool isTraitBoundContext,
        bool isDynTargetContext,
        TypeRef? implicitThisTarget,
        bool reportDiagnostics)
    {
        CheckUntaggedUsage(result, syntax, isUntaggedContext, reportDiagnostics);

        if (result.IsResolved && result.Handle is { } handle)
        {
            var gps = GetGenericParameters(handle);
            if (gps.Count > 0)
            {
                bool hasAnySelfDefault = false;
                bool allHaveDefaults = true;
                foreach (var gpH in gps)
                {
                    var gp = context.GetGenericParameterSymbol(gpH);
                    if (gp?.DefaultType is not { IsResolved: true } def)
                    {
                        allHaveDefaults = false;
                        break;
                    }
                    if (def.ContainsSelf())
                        hasAnySelfDefault = true;
                }

                if (allHaveDefaults)
                {
                    if (!hasAnySelfDefault || implicitThisTarget is not null)
                    {
                        var args = new List<TypeRef>(gps.Count);
                        foreach (var gpH in gps)
                        {
                            var def = context.GetGenericParameterSymbol(gpH)!.DefaultType!.Value;
                            args.Add(implicitThisTarget is { } selfTarget && def.ContainsSelf()
                                ? def.SubstituteSelf(selfTarget, context)
                                : def);
                        }
                        return TypeRef.Generic(handle, context.GetSymbol(handle)?.Name.Text ?? result.ToDisplayString(context), args);
                    }

                    if (reportDiagnostics)
                    {
                        var firstSelfGp = gps
                            .Select(context.GetGenericParameterSymbol)
                            .FirstOrDefault(g => g?.DefaultType is { } d && d.ContainsSelf())
                            ?? context.GetGenericParameterSymbol(gps[0])!;
                        context.Diagnostics.ReportMissingGenericArguments(
                            syntax.GetSpan() ?? default,
                            context.GetSymbol(handle)?.Name.Text ?? result.ToDisplayString(context),
                            firstSelfGp.Name.Text,
                            isLiteralParam: false,
                            syntax.GetSource());
                    }
                    return TypeRef.Error;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Instantiates specialized semantic <see cref="TypeRef"/> forms for built-in intrinsics
    /// (<c>Slice</c>, <c>Array</c>, <c>Method</c>, <c>Tuple</c>) or returns a general generic <see cref="TypeRef"/>.
    /// </summary>
    private readonly List<(SymbolHandle TargetHandle, IReadOnlyList<TypeSyntax> ArgSyntaxes, List<TypeRef> TypeArgs, Scope Scope, bool IsConformanceOrConstraintContext)> deferredGenericConstraintChecks = [];
    private bool deferGenericConstraintChecks = true;

    /// <summary>
    /// Validates all deferred generic type argument conformance checks after base linearization,
    /// implicit transfer conformances, and derived conformances have been populated.
    /// </summary>
    private void FlushDeferredGenericConstraintChecks()
    {
        deferGenericConstraintChecks = false;
        var passedByTarget = new Dictionary<(SymbolHandle Target, bool IsConfCtx), List<IReadOnlyList<TypeRef>>>();

        foreach (var (targetH, argSyntaxes, typeArgs, scope, isConfOrConstraintCtx) in deferredGenericConstraintChecks)
        {
            var key = (targetH, isConfOrConstraintCtx);
            if (passedByTarget.TryGetValue(key, out var passedLists))
            {
                bool alreadyPassed = false;
                for (int i = 0; i < passedLists.Count; i++)
                {
                    var prev = passedLists[i];
                    if (prev.Count != typeArgs.Count)
                        continue;
                    bool same = true;
                    for (int j = 0; j < prev.Count; j++)
                    {
                        if (!prev[j].Equals(typeArgs[j]))
                        {
                            same = false;
                            break;
                        }
                    }
                    if (same)
                    {
                        alreadyPassed = true;
                        break;
                    }
                }
                if (alreadyPassed)
                    continue;
            }

            if (context.ValidateGenericTypeArgumentConformances(
                targetH,
                argSyntaxes,
                typeArgs,
                scope,
                default,
                reportDiagnostics: true,
                isConfOrConstraintCtx))
            {
                if (passedLists is null)
                {
                    passedLists = [];
                    passedByTarget[key] = passedLists;
                }
                passedLists.Add(typeArgs);
            }
        }
        deferredGenericConstraintChecks.Clear();
    }

    private TypeRef InstantiateSpecialOrGenericType(SymbolHandle targetH, string targetName, IReadOnlyList<TypeRef> typeArgs, SeparatedSyntaxList<TypeSyntax> argSyntaxes)
    {
        var unwrapped = context.UnwrapAlias(targetH);
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH) && unwrapped == sliceH && typeArgs.Count >= 1)
        {
            int dim = 1;
            if (argSyntaxes.Count >= 2)
            {
                if (argSyntaxes[1] is LiteralGenericArgument lit &&
                    System.Buffers.Text.Utf8Parser.TryParse(lit.Expression.Literal.AsSpan(), out int parsedDim, out int consumed) &&
                    consumed == lit.Expression.Literal.AsSpan().Length &&
                    parsedDim >= 1)
                {
                    dim = parsedDim;
                }
                else
                {
                    return TypeRef.Generic(sliceH, targetName, typeArgs);
                }
            }
            return TypeRef.Slice(typeArgs[0], dim, sliceH);
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH) && unwrapped == arrH && typeArgs.Count >= 2 && argSyntaxes.Count >= 2 &&
            TryExtractArraySizeExpression(argSyntaxes[1], out var firstSizeExpr))
        {
            if (typeArgs.Skip(1).Any(static ta => ta.Handle is { Kind: SymbolKind.GenericParameter }))
                return TypeRef.Generic(arrH, targetName, typeArgs);
            var sizes = new List<Expression> { firstSizeExpr };
            for (int i = 2; i < argSyntaxes.Count; i++)
            {
                if (TryExtractArraySizeExpression(argSyntaxes[i], out var extraSizeExpr))
                    sizes.Add(extraSizeExpr);
            }
            return TypeRef.Array(typeArgs[0], sizes, arrH);
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Method, out var delH) && unwrapped == delH && typeArgs.Count >= 1)
            return TypeRef.Method(typeArgs[0], typeArgs.Skip(1).ToList());

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupleH) && unwrapped == tupleH)
            return TypeRef.Tuple(typeArgs.Select(t => new TupleElement(t, null)).ToList(), tupleH);

        return TypeRef.Generic(targetH, targetName, typeArgs);
    }

    /// <summary>Extracts the size <see cref="Expression"/> from a literal or named-expression array generic argument.</summary>
    internal static bool TryExtractArraySizeExpression(TypeSyntax syntax, out Expression expr)
    {
        if (syntax is LiteralGenericArgument lit)
        {
            expr = lit.Expression;
            return true;
        }
        if (syntax is NamedExpressionGenericArgument named)
        {
            expr = named.Expression;
            return true;
        }
        expr = null!;
        return false;
    }

    /// <summary>
    /// Checks whether an indirection or alias modifier directly wraps a <c>dyn</c> modifier
    /// and optionally reports an invalid <c>dyn</c> usage diagnostic.
    /// </summary>
    private bool ReportInvalidDynIndirectionIfWrapped(TypeSyntax innerSyntax, TypeSyntax outerSyntax, bool reportDiagnostics)
    {
        while (innerSyntax is GroupedType g)
            innerSyntax = g.InnerType;

        if (innerSyntax is PrefixModifiedType { Modifier: DynTypeModifier } innerDyn)
        {
            if (reportDiagnostics)
            {
                var innerName = innerDyn.Type.ToString() ?? "T";
                context.Diagnostics.ReportInvalidTraitOrDynUsage(
                    outerSyntax.GetSpan() ?? default,
                    "indirection modifier cannot wrap 'dyn'; write 'dyn' outside the reference, alias, or pointer",
                    "apply 'dyn' outside '&' or '*'",
                    $"write 'dyn &{innerName}' (or 'dyn {innerName}&' / 'dyn {innerName}*') instead",
                    outerSyntax.GetSource());
            }
            return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves a scope-qualified type reference (<c>Qualifier::MemberType</c>), including any generic
    /// arguments and special handling for <c>Optional</c>.
    /// </summary>
    private TypeRef ResolveScopeQualifiedType(
        ScopeQualifiedType scopeQualified,
        Scope scope,
        bool reportDiagnostics,
        bool isUntaggedContext,
        bool isTraitBoundContext,
        bool isDynTargetContext,
        TypeRef? implicitThisTarget = null,
        bool isConformanceOrConstraintContext = false)
    {
        var memberPath = context.GetScopedSymbolName(scopeQualified.MemberType);
        GenericType? leafGeneric = FindLeafGenericType(scopeQualified.MemberType);
        SymbolHandle handle;
        if (context.ResolvedTree.TryGetReference(scopeQualified, out var preboundH))
        {
            handle = preboundH;
        }
        else
        {
            var syms = context.ResolveScopedSymbols(
                scopeQualified.Qualifier,
                memberPath,
                scope,
                typesOnly: true,
                scopeQualified.GetSpan() ?? default,
                scopeQualified.GetSource(),
                reportAmbiguity: reportDiagnostics,
                out bool isAmbiguousAcrossModules);

            if (syms.Count == 0)
            {
                if (leafGeneric is not null)
                    ResolveGenericArguments(leafGeneric, null, scope);

                if (reportDiagnostics && !isAmbiguousAcrossModules)
                {
                    context.Diagnostics.ReportUnresolvedTypeReference(
                        scopeQualified.GetSpan() ?? default,
                        $"{scopeQualified.Qualifier.Value}::{memberPath.ToDisplayString()}",
                        scopeQualified.GetSource(),
                        scopeQualified.ExpansionOrigin);
                }
                return TypeRef.Error;
            }

            handle = syms[0].Handle;
            context.ResolvedTree.AddReference(scopeQualified, handle);
            context.ResolvedTree.AddReference(scopeQualified.MemberType, handle);
        }

        if (leafGeneric is not null)
        {
            context.ResolvedTree.AddReference(leafGeneric, handle);
            ResolveGenericArguments(leafGeneric, handle, scope);

            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH) &&
                handle == optH &&
                leafGeneric.GenericArguments.Count == 1)
            {
                var optElem = ResolveType(leafGeneric.GenericArguments[0], scope, reportDiagnostics);
                if (reportDiagnostics && !optElem.IsError && !optElem.IsSized(context))
                    context.Diagnostics.ReportGenericConstraintNotSized(leafGeneric.GenericArguments[0].GetSpan() ?? default, optElem.ToDisplayString(context), "T", KnownIntrinsics.Optional, "Sized", scopeQualified.GetSource());
                return TypeRef.Optional(optElem, optH);
            }

            return ResolveAndInstantiateGenericTarget(handle, leafGeneric.Name.Value, leafGeneric.GenericArguments, scope, reportDiagnostics, implicitThisTarget, isConformanceOrConstraintContext);
        }

        if (scopeQualified.MemberType is QualifiedType qt)
            context.ResolvedTree.AddReference(qt.Right, handle);

        return FinalizeNonGenericType(TypeRef.Resolved(handle), scopeQualified, isUntaggedContext, isTraitBoundContext, isDynTargetContext, implicitThisTarget, reportDiagnostics);
    }

    /// <summary>Returns the rightmost <see cref="GenericType"/> node in a qualified type chain, or <see langword="null"/>.</summary>
    private static GenericType? FindLeafGenericType(TypeSyntax syntax) => syntax switch
    {
        GenericType gt => gt,
        QualifiedType qt => FindLeafGenericType(qt.Right),
        _ => null
    };

    /// <summary>Determines whether <paramref name="handle"/> (after unwrapping aliases) refers to an trait type symbol.</summary>
    private static bool IsTraitSymbol(ResolutionContext context, SymbolHandle handle)
    {
        var sym = context.GetSymbol(context.UnwrapAlias(handle));
        return sym switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Trait,
            _ => false
        };
    }

    /// <summary>Reports a diagnostic if a type declared with <c>untagged</c> is used outside an <c>untagged</c> context.</summary>
    private void CheckUntaggedUsage(TypeRef typeRef, TypeSyntax syntax, bool isUntaggedContext, bool reportDiagnostics)
    {
        if (reportDiagnostics && !isUntaggedContext && typeRef.Handle is { } h)
        {
            if (context.GetTypeSymbol(h) is { } typeSym && typeSym.Flags.HasFlag(TypeFlags.Untagged))
            {
                context.Diagnostics.ReportUntaggedDefinitionTaggedUsage(syntax.GetSpan() ?? default, typeSym.Name.ToString(), syntax.GetSource());
            }
        }
    }

    /// <summary>
    /// Resolves a named type reference in <paramref name="scope"/>, reporting ambiguity or unresolved
    /// diagnostics and lazily resolving global aliases with cycle detection.
    /// </summary>
    private TypeRef ResolveTypeName(TypeSyntax syntax, Scope scope, bool reportDiagnostics = true)
    {
        var name = context.GetScopedSymbolName(syntax);
        var symbols = scope.ResolveType(name);
        if (symbols.Count > 1)
        {
            var symsList = new List<Symbol>(symbols.Count);
            for (int i = 0; i < symbols.Count; i++)
                symsList.Add(symbols[i].Symbol);
            if (!ResolutionContext.AreSamePartialType(symsList))
            {
                if (reportDiagnostics)
                {
                    var span = syntax.GetSpan() ?? default;
                    var source = syntax.GetSource();
                    var candidates = ResolutionContext.BuildAmbiguityCandidates(context, symsList);
                    context.Diagnostics.ReportAmbiguousTypeReference(span, name.ToDisplayString(), source, syntax.ExpansionOrigin, candidates);
                }

                return TypeRef.Error;
            }
        }

        if (symbols.Count == 0)
        {
            if (reportDiagnostics)
            {
                var span = syntax.GetSpan() ?? default;
                var source = syntax.GetSource();
                string? arityNote = GetArityMismatchNote(scope, name);
                context.Diagnostics.ReportUnresolvedTypeReference(span, name.ToDisplayString(), source, syntax.ExpansionOrigin, arityNote);
            }

            return TypeRef.Error;
        }

        var entry = symbols[0];
        var symbol = entry.Symbol;

        if (symbol is AliasSymbol aliasSymbol && aliasSymbol.IsGlobalAlias && !aliasSymbol.Target.IsResolved)
        {
            // The alias target may not be resolved yet because DeclarationResolutionPass resolves
            // TypeSymbols before AliasSymbols.  Try to resolve it lazily now (with a cycle guard).
            if (!resolvingAliases.Add(aliasSymbol))
            {
                // Cycle detected – report error
                if (reportDiagnostics)
                {
                    var span = syntax.GetSpan() ?? default;
                    var source = syntax.GetSource();
                    context.Diagnostics.ReportUnresolvedTypeReference(span, name.ToDisplayString(), source, syntax.ExpansionOrigin);
                }
                return TypeRef.Error;
            }

            try
            {
                ResolveAlias(entry.Handle, aliasSymbol);
            }
            finally
            {
                resolvingAliases.Remove(aliasSymbol);
            }

            if (!aliasSymbol.Target.IsResolved)
            {
                if (reportDiagnostics)
                {
                    var span = syntax.GetSpan() ?? default;
                    var source = syntax.GetSource();
                    string? arityNote = GetArityMismatchNote(scope, name);
                    context.Diagnostics.ReportUnresolvedTypeReference(span, name.ToDisplayString(), source, syntax.ExpansionOrigin, arityNote);
                }

                return TypeRef.Error;
            }
        }

        var handle = entry.Handle;
        context.ResolvedTree.AddReference(syntax, handle);

        return TypeRef.Resolved(handle);
    }

    /// <summary>
    /// Returns a diagnostic note if <paramref name="name"/> failed to resolve at its requested generic arity
    /// but exists in <paramref name="scope"/> with a different arity.
    /// </summary>
    private static string? GetArityMismatchNote(Scope scope, SymbolName name)
    {
        var targetPart = name.Last;
        if (targetPart.Arity > 0)
        {
            var nonGenericPart = new SymbolPart(targetPart.Text, 0);
            var nonGenericName = name.Count == 1
                ? new SymbolName(nonGenericPart)
                : new SymbolName([.. name.Parts.Take(name.Count - 1), nonGenericPart]);

            if (ResolveSingle(scope, nonGenericName) is not null)
                return $"non-generic type '{nonGenericName}' exists in this scope, but generic type '{name}' with {targetPart.Arity} type argument{(targetPart.Arity == 1 ? "" : "s")} was not found";
        }
        else
        {
            for (int a = 1; a <= 8; a++)
            {
                var genericPart = new SymbolPart(targetPart.Text, a);
                var genericName = name.Count == 1
                    ? new SymbolName(genericPart)
                    : new SymbolName([.. name.Parts.Take(name.Count - 1), genericPart]);

                if (ResolveSingle(scope, genericName) is not null)
                    return $"generic type '{genericName}' exists in this scope with {a} type argument{(a == 1 ? "" : "s")}, but non-generic type '{name}' was not found";
            }
        }

        return null;
    }

    /// <summary>Resolves each generic argument of <paramref name="generic"/> as a type or compile-time expression based on its parameter kind.</summary>
    private void ResolveGenericArguments(GenericType generic, SymbolHandle? target, Scope scope)
    {
        var parameters = target is { } handle ? GetGenericParameters(handle) : [];

        for (int index = 0; index < generic.GenericArguments.Count; index++)
        {
            var argument = generic.GenericArguments[index];
            var parameter = index < parameters.Count && parameters[index].Kind is SymbolKind.GenericParameter
                ? context.GetGenericParameterSymbol(parameters[index])
                : (parameters.Count > 0 && parameters[^1].Kind is SymbolKind.GenericParameter && context.GetGenericParameterSymbol(parameters[^1]) is { IsVariadic: true } variadicParam
                    ? variadicParam
                    : null);

            switch (argument)
            {
                case LiteralGenericArgument:
                    break;
                case AssociatedTypeBindingSyntax binding:
                    ResolveType(binding.Type, scope);
                    break;
                case ConstGenericArgument constArg:
                    ResolveExpression(constArg.Expression, scope, default);
                    break;
                case NamedExpressionGenericArgument named when parameter?.ParameterKind is GenericParameterKind.Type:
                    ResolveNamedArgumentAsType(named.Expression, scope);
                    break;
                case NamedExpressionGenericArgument named:
                    ResolveExpression(named.Expression, scope, default);
                    break;
                default:
                    ResolveType(argument, scope);
                    break;
            }
        }
    }

    /// <summary>Resolves a generic argument syntax node as a type handle, handling named-expression arguments.</summary>
    private SymbolHandle? ResolveGenericArgumentAsType(TypeSyntax argument, Scope scope) => argument switch
    {
        NamedExpressionGenericArgument named => ResolveNamedArgumentAsType(named.Expression, scope),
        _ => ResolveType(argument, scope).Handle
    };

    /// <summary>Resolves an identifier expression used as a generic type argument in <paramref name="scope"/>.</summary>
    private SymbolHandle? ResolveNamedArgumentAsType(IdentifierNameExpression expression, Scope scope)
    {
        var partName = new SymbolName(context.GetScopedSymbolPart(expression.Identifier));
        var typeSyms = scope.ResolveType(partName);
        var entry = typeSyms.Count > 0 ? typeSyms[0] : ResolveSingle(scope, partName);
        if (entry is null)
            return null;

        var handle = entry.Value.Handle;
        context.ResolvedTree.AddReference(expression, handle);

        return handle;
    }

    /// <summary>Determines whether the currently resolving type symbol is the declaration of <paramref name="intrinsicName"/>.</summary>
    private bool IsInsideIntrinsicDeclaration(string intrinsicName)
    {
        if (currentTypeSymbol is null)
            return false;

        if (context.DiscoveredIntrinsics.TryGet(intrinsicName, out var handle) &&
            currentTypeHandle == handle)
            return true;

        IReadOnlyList<AttributeListSyntax>? attrLists = currentTypeSymbol switch
        {
            TypeSymbol ts => ts.Syntax?.Attributes,
            _ => null
        };

        if (attrLists is not null)
        {
            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (app.Arguments.Count == 1 &&
                        app.Arguments[0] is LiteralExpression lit &&
                        lit.Literal.Kind is TokenKind.String or TokenKind.SuffixedString)
                    {
                        var val = lit.Literal.Value.Trim('"');
                        if (string.Equals(val, intrinsicName, StringComparison.Ordinal))
                            return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>Resolves a pointer type modifier (<c>*</c> or <c>mut*</c>) and records the corresponding intrinsic reference.</summary>
    private TypeRef ResolvePointerModifier(ModifiedType modified, TypeRef innerType, bool isMutable, bool reportDiagnostics)
    {
        string requiredIntrinsic = isMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
        bool isDeclared = context.DiscoveredIntrinsics.Contains(requiredIntrinsic) || IsInsideIntrinsicDeclaration(requiredIntrinsic);
        if (reportDiagnostics && !isDeclared)
        {
            var span = modified.Modifier.GetSpan() ?? modified.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, isMutable ? "mutable pointer type syntax" : "pointer type syntax", requiredIntrinsic, modified.GetSource());
        }

        context.RecordIntrinsicTypeReference(modified.Modifier, requiredIntrinsic);
        return TypeRef.Pointer(innerType, isMutable);
    }

    /// <summary>Resolves an optional type modifier (<c>?</c>) and records the <c>Optional</c> intrinsic reference.</summary>
    private TypeRef ResolveOptionalModifier(ModifiedType modified, TypeRef innerType, bool reportDiagnostics)
    {
        bool isDeclared = context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Optional) || IsInsideIntrinsicDeclaration(KnownIntrinsics.Optional);
        if (reportDiagnostics && !isDeclared)
        {
            var span = modified.Modifier.GetSpan() ?? modified.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "optional type syntax", KnownIntrinsics.Optional, modified.GetSource());
        }

        SymbolHandle? optionalHandle = null;
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var h))
            optionalHandle = h;
        else if (currentTypeSymbol is not null && IsInsideIntrinsicDeclaration(KnownIntrinsics.Optional))
            optionalHandle = currentTypeHandle;

        context.RecordIntrinsicTypeReference(modified.Modifier, KnownIntrinsics.Optional);
        return TypeRef.Optional(innerType, optionalHandle);
    }

    /// <summary>Resolves a reference type modifier (<c>&amp;</c>, <c>mut&amp;</c>, or <c>out&amp;</c>) with its lifetime and records the intrinsic reference.</summary>
    private TypeRef ResolveReferenceModifier(ModifiedType modified, TypeRef innerType, bool isMutable, LifetimeRef lifetime, bool reportDiagnostics, bool isOut = false)
    {
        string requiredIntrinsic = isOut
            ? KnownIntrinsics.OutReference
            : (isMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference);
        bool isDeclared = context.DiscoveredIntrinsics.Contains(requiredIntrinsic) || IsInsideIntrinsicDeclaration(requiredIntrinsic);
        if (reportDiagnostics && !isDeclared && !isOut)
        {
            var span = modified.Modifier.GetSpan() ?? modified.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, isMutable ? "mutable reference type syntax" : "reference type syntax", requiredIntrinsic, modified.GetSource());
        }

        if (reportDiagnostics && !innerType.IsError && !innerType.IsUnresolved && !innerType.ContainsSelf() &&
            !SatisfiesUnmanagedForReference(context, innerType))
        {
            var span = modified.Type.GetSpan() ?? modified.GetSpan() ?? default;
            context.Diagnostics.ReportGenericConstraintTypeCategoryViolation(
                span,
                innerType.ToDisplayString(context),
                "T",
                requiredIntrinsic,
                "!Managed",
                modified.GetSource());
            return TypeRef.Error;
        }

        context.RecordIntrinsicTypeReference(modified.Modifier, requiredIntrinsic);
        return TypeRef.Reference(innerType, isMutable, lifetime, isOut: isOut);
    }

    private static bool SatisfiesUnmanagedForReference(ResolutionContext context, TypeRef type)
    {
        if (DeclarationResolutionPass.IsManagedType(context, type))
            return false;

        if (context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Managed) &&
            type.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            context.GetGenericParameterSymbol(gpH) is { } gp)
        {
            return gp.RequiresUnmanaged(context);
        }

        return true;
    }

    /// <summary>Resolves a slice type modifier, validating element sizedness and recording the <c>Slice</c> intrinsic reference.</summary>
    private TypeRef ResolveSliceModifier(ModifiedType modified, SliceTypeModifier sliceMod, TypeRef innerType, bool reportDiagnostics = true)
    {
        if (reportDiagnostics && !context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Slice))
        {
            var span = modified.Modifier.GetSpan() ?? modified.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "slice type syntax", KnownIntrinsics.Slice, modified.GetSource());
        }

        if (reportDiagnostics && !innerType.IsError && !innerType.IsSized(context))
        {
            var span = modified.Type.GetSpan() ?? modified.GetSpan() ?? default;
            context.Diagnostics.ReportGenericConstraintNotSized(span, innerType.ToDisplayString(context), "T", KnownIntrinsics.Slice, "Sized", modified.GetSource());
        }

        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceHandle);
        context.RecordIntrinsicTypeReference(sliceMod, KnownIntrinsics.Slice);
        return TypeRef.Slice(innerType, sliceMod.Dimension, sliceHandle != default ? sliceHandle : null);
    }

    /// <summary>Resolves a fixed-size array modifier, validating element sizedness, resolving size expressions, and recording the <c>Array</c> intrinsic reference.</summary>
    private TypeRef ResolveArrayModifier(ModifiedType modified, ArrayTypeModifier arrayMod, TypeRef innerType, Scope scope, bool reportDiagnostics = true)
    {
        if (reportDiagnostics && !context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Array))
        {
            var span = arrayMod.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "array type syntax", KnownIntrinsics.Array, modified.GetSource());
        }

        if (reportDiagnostics && !innerType.IsError && !innerType.IsSized(context))
        {
            var span = modified.Type.GetSpan() ?? modified.GetSpan() ?? default;
            context.Diagnostics.ReportGenericConstraintNotSized(span, innerType.ToDisplayString(context), "T", KnownIntrinsics.Array, "Sized", modified.GetSource());
        }

        foreach (var s in arrayMod.Sizes)
        {
            ResolveExpression(s, scope, default);
            if (reportDiagnostics)
                ValidateArraySizeExpression(s, scope, modified.GetSource());
        }

        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrayHandle);
        context.RecordIntrinsicTypeReference(arrayMod, KnownIntrinsics.Array);
        return TypeRef.Array(innerType, arrayMod.Sizes.ToList(), arrayHandle != default ? arrayHandle : null);
    }

    private readonly HashSet<SyntaxNode> reportedArraySizeNodes = [];

    private TypeRef ResolveNonTypeGenericArgument(
        TypeSyntax arg,
        GenericParameterSymbol gp,
        Scope scope,
        string targetName,
        bool reportDiagnostics)
    {
        string expectedKind = gp.ParameterKind switch
        {
            GenericParameterKind.Integer => "integer",
            GenericParameterKind.Float => "float",
            GenericParameterKind.Str => "string",
            GenericParameterKind.Char => "char",
            _ => "constant"
        };
        bool isUntypedLiteralParam = gp.ParameterKind is GenericParameterKind.Integer or GenericParameterKind.Float or GenericParameterKind.Str or GenericParameterKind.Char;

        if (arg is LiteralGenericArgument or ConstGenericArgument)
        {
            if (arg is ConstGenericArgument cga)
            {
                var folded = Passes.ConstantFoldingPass.EvaluateWithoutTypes(cga.Expression, scope, context);
                if (folded.Kind != ConstantValueKind.None)
                    return ConstantValueToLiteralTypeRef(folded);
                return TypeRef.Inferred;
            }
            if (arg is LiteralGenericArgument litArg && isUntypedLiteralParam && litArg.Expression.HasSuffix)
            {
                if (reportDiagnostics)
                {
                    context.Diagnostics.ReportInvalidLiteralGenericArgument(
                        arg.GetSpan() ?? default,
                        targetName,
                        gp.Name.Text,
                        expectedKind,
                        litArg.Expression.Literal.Value,
                        arg.GetSource());
                }
                return TypeRef.Error;
            }
            return ResolveType(arg, scope, reportDiagnostics);
        }

        if (arg is NamedExpressionGenericArgument namedArg)
        {
            var expr = namedArg.Expression;
            SymbolHandle h = default;
            if (!context.ResolvedTree.TryGetReference(expr, out h))
            {
                var part = new SymbolPart(expr.Identifier, 0, context.GetSyntaxContext(expr));
                if (ResolveSingle(scope, new SymbolName(part)) is { } resolved)
                {
                    h = resolved.Handle;
                    context.ResolvedTree.AddReference(expr, h);
                }
                else
                {
                    if (reportDiagnostics)
                        context.Diagnostics.ReportNameNotFound(expr.Identifier.Span, expr.Identifier.Value, expr.GetSource());
                    return TypeRef.Error;
                }
            }

            if (h.Kind == SymbolKind.GenericParameter)
                return TypeRef.Resolved(h);

            if (h.Kind == SymbolKind.Constant)
            {
                var constSym = context.GetConstantSymbol(h);
                if (isUntypedLiteralParam && constSym?.Syntax?.Type is not null)
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportInvalidLiteralGenericArgument(
                            arg.GetSpan() ?? expr.Identifier.Span,
                            targetName,
                            gp.Name.Text,
                            expectedKind,
                            constSym.Type.IsResolved ? constSym.Type.ToDisplayString(context) : expr.Identifier.Value,
                            arg.GetSource());
                    }
                    return TypeRef.Error;
                }

                var val = constSym?.Value ?? ConstantValue.None;
                if (val.Kind == ConstantValueKind.None && constSym?.Syntax?.Value is { } cvExpr)
                {
                    var cvScope = context.GetSyntaxScope(constSym.Syntax, constSym.EnclosingScope);
                    val = Passes.ConstantFoldingPass.EvaluateWithoutTypes(cvExpr, cvScope, context);
                    if (val.Kind != ConstantValueKind.None)
                        constSym.Value = val;
                }

                if (val.Kind != ConstantValueKind.None)
                    return ConstantValueToLiteralTypeRef(val);

                return TypeRef.Inferred;
            }

            if (reportDiagnostics)
            {
                context.Diagnostics.ReportInvalidLiteralGenericArgument(
                    arg.GetSpan() ?? expr.Identifier.Span,
                    targetName,
                    gp.Name.Text,
                    expectedKind,
                    expr.Identifier.Value,
                    arg.GetSource());
            }
            return TypeRef.Error;
        }

        var fallbackType = ResolveType(arg, scope, reportDiagnostics: false);
        if (reportDiagnostics)
        {
            context.Diagnostics.ReportInvalidLiteralGenericArgument(
                arg.GetSpan() ?? default,
                targetName,
                gp.Name.Text,
                expectedKind,
                fallbackType.IsResolved ? fallbackType.ToDisplayString(context) : (arg.ToString() ?? ""),
                arg.GetSource());
        }
        return TypeRef.Error;
    }

    private static TypeRef ConstantValueToLiteralTypeRef(ConstantValue val) => val.Kind switch
    {
        ConstantValueKind.Int => TypeRef.Literal(CompileTimeLiteralKind.Int, val.AsInt.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ConstantValueKind.Float => TypeRef.Literal(CompileTimeLiteralKind.Float, val.AsFloat.ToString(System.Globalization.CultureInfo.InvariantCulture)),
        ConstantValueKind.Str => TypeRef.Literal(CompileTimeLiteralKind.Str, val.AsStr),
        ConstantValueKind.Char => TypeRef.Literal(CompileTimeLiteralKind.Char, ((char)val.AsChar).ToString()),
        ConstantValueKind.Bool => TypeRef.Literal(CompileTimeLiteralKind.Bool, val.AsBool ? "true" : "false"),
        _ => TypeRef.Inferred
    };

    private void ValidateArraySizeExpression(Expression sizeExpr, Scope scope, Maho.Text.SourceText? source)
    {
        string arrayName = KnownIntrinsics.Array;
        string sizeParamName = "N";
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH) &&
            context.GetTypeSymbol(arrH) is { GenericParameters.Count: >= 2 } arrTs &&
            context.GetGenericParameterSymbol(arrTs.GenericParameters[1]) is { } nGp)
        {
            sizeParamName = nGp.Name.Text;
        }

        if (sizeExpr is LiteralExpression lit)
        {
            if (lit.Literal.Kind != TokenKind.Integer || lit.HasSuffix)
            {
                if (reportedArraySizeNodes.Add(sizeExpr))
                    context.Diagnostics.ReportInvalidLiteralGenericArgument(sizeExpr.GetSpan() ?? default, arrayName, sizeParamName, "integer", lit.Literal.Value, source);
                return;
            }
            if (System.Numerics.BigInteger.TryParse(lit.Literal.ValueWithoutSuffix, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                ValidateArrayLengthAgainstConstraints(sizeExpr, parsed, scope);
            return;
        }

        if (sizeExpr is NamedExpression named)
        {
            if (!context.ResolvedTree.TryGetReference(named, out var h))
            {
                var name = new SymbolPart(named.Identifier, named is GenericNameExpression g ? g.GenericArguments.Count : 0, context.GetSyntaxContext(named));
                if (ResolveSingle(scope, new SymbolName(name)) is { } resolved)
                {
                    h = resolved.Handle;
                    context.ResolvedTree.AddReference(named, h);
                }
                else
                {
                    if (reportedArraySizeNodes.Add(sizeExpr))
                        context.Diagnostics.ReportNameNotFound(named.Identifier.Span, named.Identifier.Value, source);
                    return;
                }
            }

            if (h.Kind == SymbolKind.GenericParameter)
            {
                var gp = context.GetGenericParameterSymbol(h);
                if (gp is not null && gp.ParameterKind is not (GenericParameterKind.Integer or GenericParameterKind.Constant or GenericParameterKind.Any))
                {
                    if (reportedArraySizeNodes.Add(sizeExpr))
                        context.Diagnostics.ReportInvalidLiteralGenericArgument(sizeExpr.GetSpan() ?? default, arrayName, sizeParamName, "integer", named.Identifier.Value, source);
                }
                return;
            }

            if (h.Kind == SymbolKind.Constant)
            {
                var constSym = context.GetConstantSymbol(h);
                if (constSym?.Syntax?.Type is not null)
                {
                    if (reportedArraySizeNodes.Add(sizeExpr))
                        context.Diagnostics.ReportInvalidLiteralGenericArgument(
                            sizeExpr.GetSpan() ?? default,
                            arrayName,
                            sizeParamName,
                            "integer",
                            constSym.Type.IsResolved ? constSym.Type.ToDisplayString(context) : named.Identifier.Value,
                            source);
                    return;
                }

                var folded = Passes.ConstantFoldingPass.EvaluateWithoutTypes(sizeExpr, scope, context);
                if (folded.Kind == ConstantValueKind.Int)
                    ValidateArrayLengthAgainstConstraints(sizeExpr, folded.AsInt, scope);
                else if (folded.Kind is not (ConstantValueKind.None or ConstantValueKind.Int))
                {
                    if (reportedArraySizeNodes.Add(sizeExpr))
                        context.Diagnostics.ReportInvalidLiteralGenericArgument(sizeExpr.GetSpan() ?? default, arrayName, sizeParamName, "integer", named.Identifier.Value, source);
                }
                return;
            }

            if (reportedArraySizeNodes.Add(sizeExpr))
                context.Diagnostics.ReportInvalidLiteralGenericArgument(sizeExpr.GetSpan() ?? default, arrayName, sizeParamName, "integer", named.Identifier.Value, source);
            return;
        }

        var eval = Passes.ConstantFoldingPass.EvaluateWithoutTypes(sizeExpr, scope, context);
        if (eval.Kind == ConstantValueKind.Int)
        {
            ValidateArrayLengthAgainstConstraints(sizeExpr, eval.AsInt, scope);
            return;
        }
        if (ContainsDependentTraitConstant(sizeExpr, scope))
            return;
        if (reportedArraySizeNodes.Add(sizeExpr))
            context.Diagnostics.ReportInvalidLiteralGenericArgument(sizeExpr.GetSpan() ?? default, arrayName, sizeParamName, "integer", sizeExpr.ToString() ?? "", source);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="expr"/> references an associated constant on a
    /// generic type parameter or enclosing trait <c>self</c>, whose concrete value is resolved during monomorphization.
    /// </summary>
    private bool ContainsDependentTraitConstant(Expression expr, Scope scope)
    {
        switch (expr)
        {
            case MemberAccessExpression ma:
                if (ma.Expression is SelfExpression)
                    return true;
                if (ma.Expression is NamedExpression recvNamed)
                {
                    var part = new SymbolPart(recvNamed.Identifier, recvNamed is GenericNameExpression g ? g.GenericArguments.Count : 0, context.GetSyntaxContext(recvNamed));
                    if (ResolveSingle(scope, new SymbolName(part)) is { Handle: var rh } &&
                        context.GetGenericParameterSymbol(rh) is { ParameterKind: GenericParameterKind.Type })
                        return true;
                }
                return ContainsDependentTraitConstant(ma.Expression, scope);
            case ParenthesizedExpression paren:
                return ContainsDependentTraitConstant(paren.Expression, scope);
            case UnaryExpression unary:
                return ContainsDependentTraitConstant(unary.Operand, scope);
            case BinaryExpression bin:
                return ContainsDependentTraitConstant(bin.LeftExpression, scope) ||
                       ContainsDependentTraitConstant(bin.RightExpression, scope);
            default:
                return false;
        }
    }

    private void ValidateArrayLengthAgainstConstraints(Expression sizeExpr, System.Numerics.BigInteger value, Scope scope)
    {
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH))
        {
            var constraints = context.GetGenericValueConstraints(arrH);
            if (constraints.Count > 0 &&
                context.GetTypeSymbol(arrH) is { GenericParameters.Count: >= 2 } arrTs)
            {
                var paramValues = new Dictionary<SymbolHandle, ConstantValue>
                {
                    [arrTs.GenericParameters[1]] = ConstantValue.FromInt(value)
                };
                if (arrTs.GenericParameters.Count >= 3)
                    paramValues[arrTs.GenericParameters[2]] = ConstantValue.FromInt(1);
                if (reportedArraySizeNodes.Add(sizeExpr))
                    context.ValidateValueConstraintsAgainstMap(arrH, constraints, paramValues, scope, [], sizeExpr);
                return;
            }
        }
        if (value < 0 && reportedArraySizeNodes.Add(sizeExpr))
            context.Diagnostics.ReportInvalidArraySize(sizeExpr.GetSpan() ?? default, $"length '{value}' cannot be negative", sizeExpr.GetSource());
    }

    /// <summary>Verifies required intrinsic types exist for inferred collection or unsuffixed literal initializers.</summary>
    private void CheckInferredInitializer(Expression expr, bool isInferred)
    {
        if (expr is CollectionExpression collection && isInferred)
        {
            if (!context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Array))
            {
                var span = collection.GetSpan() ?? default;
                context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "inferred collection expression", KnownIntrinsics.Array, collection.GetSource());
            }
        }
        else if (expr is LiteralExpression literal && !literal.HasSuffix && isInferred)
        {
            CheckUnsuffixedLiteral(literal);
        }
    }

    /// <summary>Verifies that the default intrinsic type is declared for an unsuffixed literal expression.</summary>
    private void CheckUnsuffixedLiteral(LiteralExpression literal)
    {
        string? required = literal.Literal.Kind switch
        {
            TokenKind.Integer => KnownIntrinsics.Int32,
            TokenKind.Float => KnownIntrinsics.Float64,
            TokenKind.String => KnownIntrinsics.Str,
            TokenKind.Char => KnownIntrinsics.Char,
            _ => null
        };

        if (required is not null && !context.DiscoveredIntrinsics.Contains(required))
        {
            string desc = literal.Literal.Kind switch
            {
                TokenKind.Integer => "unsuffixed integer literal",
                TokenKind.Float => "unsuffixed float literal",
                TokenKind.String => "unsuffixed string literal",
                TokenKind.Char => "unsuffixed char literal",
                _ => "literal"
            };

            context.Diagnostics.ReportMissingIntrinsicForSyntax(literal.Literal.Span, desc, required, literal.Literal.Source);
        }
    }

    /// <summary>Recursively resolves child type syntax nodes within qualified, modified, or grouped types.</summary>
    private void ResolveTypeChildren(TypeSyntax syntax, Scope scope)
    {
        switch (syntax)
        {
            case GenericType:
                break;
            case QualifiedType qualified:
                ResolveType(qualified.Left, scope);
                ResolveType(qualified.Right, scope);
                break;
            case ModifiedType modified:
                ResolveTypeChildren(modified.Type, scope);
                break;
            case PrefixModifiedType prefixModified:
                ResolveTypeChildren(prefixModified.Type, scope);
                break;
            case GroupedType grouped:
                ResolveTypeChildren(grouped.InnerType, scope);
                break;
        }
    }

    /// <summary> Extracts compile-time integer index, generic parameter handle, and display text for a pack index expression. </summary>
    private (int? ConstIndex, SymbolHandle? ParamHandle, string Display) TryExtractPackIndexInfo(Expression expr)
    {
        if (expr is ParenthesizedExpression paren)
            return TryExtractPackIndexInfo(paren.Expression);

        if (expr is LiteralExpression lit && lit.Literal.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
        {
            var text = lit.Literal.ValueWithoutSuffix;
            if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
                return (parsed, null, text);
            return (null, null, text);
        }

        if (expr is NamedExpression named && context.ResolvedTree.TryGetReference(named, out var h))
        {
            if (h.Kind == SymbolKind.GenericParameter)
                return (null, h, named.Identifier.Value);

            if (context.GetSymbol(h) is ConstantSymbol cs && cs.Value.Kind == ConstantValueKind.Int &&
                cs.Value.AsInt >= int.MinValue && cs.Value.AsInt <= int.MaxValue)
            {
                int val = (int)cs.Value.AsInt;
                return (val, null, val.ToString());
            }
        }

        var folded = Passes.ConstantFoldingPass.Evaluate(expr, context);
        if (folded.Kind == ConstantValueKind.Int && folded.AsInt >= int.MinValue && folded.AsInt <= int.MaxValue)
        {
            int val = (int)folded.AsInt;
            return (val, null, val.ToString());
        }

        return (null, null, expr.ToString() ?? "?");
    }

    /// <summary> Reports <c>MH0599</c> if <paramref name="type"/> uses an <c>: any</c> generic parameter in a value position. </summary>
    private void CheckNoAnyGenericParameterInType(TypeRef type, SyntaxNode? syntax, string contextDescription)
    {
        if (ResolutionContext.ContainsAnyGenericParameter(context, type, out var paramName))
        {
            context.Diagnostics.ReportInvalidAnyGenericParameterUsage(
                syntax?.GetSpan() ?? default,
                paramName,
                contextDescription,
                syntax?.GetSource());
        }
    }
}
