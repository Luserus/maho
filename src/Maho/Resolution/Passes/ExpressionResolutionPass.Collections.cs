using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Resolves a collection literal expression (<c>[a, b, c]</c>) and types it as an array.
    /// </summary>
    /// <param name="collection">The collection expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>An array <see cref="TypeRef"/> wrapping the inferred element type.</returns>
    private TypeRef ResolveCollection(CollectionExpression collection, Scope scope, SymbolHandle containingFunction)
    {
        int expectedTerms = -1;
        TypeRef elemType = TypeRef.Unresolved;

        foreach (var item in collection.Expressions)
        {
            int termCount = item is MultiTermExpression m ? m.Terms.Count : 1;
            if (expectedTerms == -1)
                expectedTerms = termCount;
            else if (expectedTerms != termCount)
            {
                context.Diagnostics.ReportInconsistentCollectionTermCount(item.GetSpan() ?? default, termCount, expectedTerms, collection.GetSource());
            }

            var itemType = ResolveExpression(item, scope, containingFunction);
            if (elemType.IsUnresolved || (elemType.IsLiteral && !itemType.IsLiteral && !itemType.IsError && !itemType.IsUnresolved))
                elemType = itemType;
        }

        if (!elemType.IsUnresolved && !elemType.IsError && !elemType.IsLiteral)
        {
            foreach (var item in collection.Expressions)
            {
                if (context.GetExpressionType(item) is { IsLiteral: true })
                    CollapseExpression(item, elemType, scope, containingFunction);
            }
        }

        foreach (var modifier in collection.Modifiers)
        {
            if (modifier is CollectionConstructorModifier constructor)
            {
                foreach (var arg in constructor.Arguments)
                    ResolveExpression(arg, scope, containingFunction);
            }
        }

        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrayHandle);
        return TypeRef.Array(elemType, collection.Expressions.Count, arrayHandle != default ? arrayHandle : null);
    }

    /// <summary>
    /// Validates a <see cref="CollectionExpression"/> against an expected target collection, array, or slice type,
    /// verifying <c>with(...)</c> constructor contracts, collection-add contracts, term counts, and element types.
    /// </summary>
    /// <param name="collection">The collection expression syntax node.</param>
    /// <param name="targetType">The target type expected by the surrounding context.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="diagnosticAnchor">Fallback syntax node used when anchoring diagnostics.</param>
    private void TypeCheckCollectionExpression(CollectionExpression collection, TypeRef targetType, Scope scope, SymbolHandle containingFunction, SyntaxNode diagnosticAnchor)
    {
        if (!targetType.IsError && !targetType.IsUnresolved)
            context.SetExpressionType(collection, targetType);

        // 1. Resolve arguments in with(...) trailer (defer Array with(...) typing until element type is known)
        CollectionConstructorModifier? withMod = null;
        bool isArrayTarget = targetType.SpecialType is ArraySemanticType;
        TypeRef? arrayElemType = targetType.SpecialType is ArraySemanticType arrSemTarget ? arrSemTarget.ElementType : null;
        foreach (var mod in collection.Modifiers)
        {
            if (mod is CollectionConstructorModifier cMod)
            {
                withMod = cMod;
                foreach (var arg in cMod.Arguments)
                {
                    if (isArrayTarget && arrayElemType is { IsError: false, IsUnresolved: false } elemTarget)
                        expectedExpressionTypes[arg] = elemTarget;
                    var argTy = ResolveExpression(arg, scope, containingFunction);
                    if (isArrayTarget && arrayElemType is { IsError: false, IsUnresolved: false } et)
                    {
                        if (argTy.IsLiteral)
                            CollapseExpression(arg, et, scope, containingFunction);
                        else if (!argTy.IsError && !argTy.IsUnresolved && !IsAssignableOrImplicitCast(et, argTy, arg))
                            context.Diagnostics.ReportAssignmentTypeMismatch(
                                arg.GetSpan() ?? default,
                                argTy.ToQualifiedString(context),
                                et.ToQualifiedString(context),
                                rhsLabel: argTy.ToLabelString(context, scope),
                                lhsLabel: et.ToLabelString(context, scope),
                                source: collection.GetSource());
                    }
                }
            }
        }

        // 2. Validate with(...) contract on targetType and record the invoked CollectionWith method
        if (withMod is not null)
        {
            if (isArrayTarget)
            {
                if (withMod.Arguments.Count != 1)
                {
                    context.Diagnostics.ReportArgumentCountMismatch(
                        withMod.GetSpan() ?? withMod.WithKeyword.Span,
                        1,
                        withMod.Arguments.Count,
                        collection.GetSource());
                }
            }
            else if (TryFindCollectionTraitContract(targetType, OperatorKind.CollectionWith, out _, out var resolvedWithMethod))
            {
                if (resolvedWithMethod != default)
                    context.ResolvedTree.AddReference(withMod, resolvedWithMethod);
            }
            else
            {
                context.Diagnostics.ReportCollectionMissingWithContract(
                    withMod.WithKeyword.Span,
                    targetType.ToDisplayString(context),
                    collection.GetSource());
            }
        }

        // 3. Check Collection<T...> contract or Array / Slice
        int expectedTerms = 1;
        IReadOnlyList<TypeRef>? expectedTermTypes = null;
        bool hasCollectionAddContract = context.DiscoveredOperators.TryGetOperators(OperatorKind.CollectionAdd, out var addCandidates) && addCandidates.Count > 0;
        bool isCollectionAddTarget = false;
        SymbolHandle resolvedAddMethod = default;

        // Check if targetType implements Collection<T...> (OperatorKind.CollectionAdd) via base list or extension conformance
        if (hasCollectionAddContract &&
            TryFindCollectionTraitContract(targetType, OperatorKind.CollectionAdd, out var addTermTypes, out resolvedAddMethod))
        {
            isCollectionAddTarget = true;
            expectedTerms = addTermTypes.Count;
            expectedTermTypes = addTermTypes;
            if (resolvedAddMethod != default)
                context.ResolvedTree.AddReference(collection, resolvedAddMethod);
        }

        if (expectedTermTypes is null)
        {
            TypeRef? seqElemType = targetType.SpecialType switch
            {
                SliceSemanticType sliceSem => sliceSem.ElementType,
                ArraySemanticType arraySem => arraySem.ElementType,
                _ => null
            };
            if (seqElemType is { } elemTy)
            {
                if (targetType.SpecialType is ArraySemanticType fixedArr && fixedArr.Sizes.Count > 0)
                {
                    ValidateFixedArrayInitializerLength(collection, fixedArr, targetType, scope, withMod);
                }

                bool hasMultiTerm = collection.Expressions.Any(e => e is MultiTermExpression);
                if (hasMultiTerm && elemTy.SpecialType is TupleSemanticType tupElem)
                {
                    expectedTerms = tupElem.Elements.Count;
                    expectedTermTypes = tupElem.Elements.Select(e => e.Type).ToList();
                }
                else
                {
                    expectedTerms = 1;
                    expectedTermTypes = [elemTy];
                }
            }
            else if (!hasCollectionAddContract)
            {
                expectedTerms = collection.Expressions.Count > 0 && collection.Expressions[0] is MultiTermExpression m0 ? m0.Terms.Count : 1;
            }
        }

        if (expectedTermTypes is null && hasCollectionAddContract)
        {
            context.Diagnostics.ReportCollectionMissingContract(
                collection.LeftBracket.Span,
                targetType.ToDisplayString(context),
                collection.Expressions.Count > 0 && collection.Expressions[0] is MultiTermExpression m0 ? m0.Terms.Count : 1,
                collection.GetSource());
            return;
        }

        // 4. Type check elements and terms against expectedTermTypes
        foreach (var item in collection.Expressions)
        {
            IReadOnlyList<Expression> terms = item is MultiTermExpression m ? [.. m.Terms] : [item];
            if (terms.Count != expectedTerms)
            {
                context.Diagnostics.ReportInconsistentCollectionTermCount(
                    item.GetSpan() ?? default,
                    terms.Count,
                    expectedTerms,
                    collection.GetSource());
                continue;
            }

            if (!isCollectionAddTarget && item is MultiTermExpression &&
                targetType.SpecialType is ArraySemanticType or SliceSemanticType)
            {
                var elemTy = targetType.SpecialType is ArraySemanticType a ? a.ElementType : ((SliceSemanticType)targetType.SpecialType).ElementType;
                context.SetExpressionType(item, elemTy);
            }

            for (int i = 0; i < terms.Count && (expectedTermTypes is null || i < expectedTermTypes.Count); i++)
            {
                var termExpr = terms[i];
                var expectedType = expectedTermTypes is not null ? expectedTermTypes[i] : TypeRef.Unresolved;
                var termType = ResolveExpression(termExpr, scope, containingFunction);

                if (expectedTermTypes is not null)
                {
                    if (termType.IsLiteral)
                    {
                        CollapseExpression(termExpr, expectedType, scope, containingFunction);
                    }
                    else if (!IsAssignableOrImplicitCast(expectedType, termType, termExpr))
                    {
                        context.Diagnostics.ReportAssignmentTypeMismatch(
                            termExpr.GetSpan() ?? default,
                            termType.ToQualifiedString(context),
                            expectedType.ToQualifiedString(context),
                            rhsLabel: termType.ToLabelString(context, scope),
                            lhsLabel: expectedType.ToLabelString(context, scope),
                            source: collection.GetSource());
                    }
                }
            }
        }
    }

    private void ValidateFixedArrayInitializerLength(CollectionExpression collection, ArraySemanticType fixedArr, TypeRef targetType, Scope scope, CollectionConstructorModifier? withMod)
    {
        var dims = new int[fixedArr.Sizes.Count];
        for (int i = 0; i < fixedArr.Sizes.Count; i++)
        {
            var folded = Passes.ConstantFoldingPass.Evaluate(fixedArr.Sizes[i], context);
            if (folded.Kind != ConstantValueKind.Int &&
                fixedArr.Sizes[i] is NamedExpression sizeNamed &&
                context.ResolvedTree.TryGetReference(sizeNamed, out var sizeH) &&
                context.GetSymbol(sizeH) is ConstantSymbol sizeConst &&
                sizeConst.Value.Kind == ConstantValueKind.Int)
            {
                folded = sizeConst.Value;
            }
            if (folded.Kind != ConstantValueKind.Int)
                folded = Passes.ConstantFoldingPass.EvaluateWithoutTypes(fixedArr.Sizes[i], scope, context);

            if (folded.Kind != ConstantValueKind.Int || folded.AsInt < 0 || folded.AsInt > int.MaxValue)
                return;

            dims[i] = (int)folded.AsInt;
        }

        if (dims.Length == 1)
        {
            int expected = dims[0];
            if (withMod is not null)
            {
                if (collection.Expressions.Count > expected)
                {
                    context.Diagnostics.ReportArrayLengthMismatch(
                        collection.GetSpan() ?? collection.LeftBracket.Span,
                        expected,
                        collection.Expressions.Count,
                        targetType.ToDisplayString(context),
                        collection.GetSource());
                }
                else if (collection.Expressions.Count == expected)
                {
                    context.Diagnostics.ReportRedundantArrayWith(
                        withMod.GetSpan() ?? withMod.WithKeyword.Span,
                        expected,
                        targetType.ToDisplayString(context),
                        collection.GetSource());
                }
            }
            else if (collection.Expressions.Count != expected)
            {
                context.Diagnostics.ReportArrayLengthMismatch(
                    collection.GetSpan() ?? collection.LeftBracket.Span,
                    expected,
                    collection.Expressions.Count,
                    targetType.ToDisplayString(context),
                    collection.GetSource());
            }
            return;
        }

        bool hasNestedCollections = collection.Expressions.Any(static e => e is CollectionExpression);
        if (hasNestedCollections)
        {
            ValidateNestedArrayInitializer(collection, dims, 0, targetType);
            return;
        }

        long total = 1;
        for (int i = 0; i < dims.Length; i++)
        {
            total *= dims[i];
            if (total > int.MaxValue)
                return;
        }

        int totalInt = (int)total;
        if (withMod is not null)
        {
            if (collection.Expressions.Count > totalInt)
            {
                context.Diagnostics.ReportArrayLengthMismatch(
                    collection.GetSpan() ?? collection.LeftBracket.Span,
                    totalInt,
                    collection.Expressions.Count,
                    targetType.ToDisplayString(context),
                    collection.GetSource());
            }
            else if (collection.Expressions.Count == totalInt)
            {
                context.Diagnostics.ReportRedundantArrayWith(
                    withMod.GetSpan() ?? withMod.WithKeyword.Span,
                    totalInt,
                    targetType.ToDisplayString(context),
                    collection.GetSource());
            }
        }
        else if (collection.Expressions.Count != totalInt)
        {
            context.Diagnostics.ReportArrayLengthMismatch(
                collection.GetSpan() ?? collection.LeftBracket.Span,
                totalInt,
                collection.Expressions.Count,
                targetType.ToDisplayString(context),
                collection.GetSource());
        }
    }

    private void ValidateNestedArrayInitializer(CollectionExpression collection, int[] dims, int dimIndex, TypeRef targetType)
    {
        int expected = dims[dimIndex];
        if (collection.Expressions.Count != expected)
        {
            context.Diagnostics.ReportArrayLengthMismatch(
                collection.GetSpan() ?? collection.LeftBracket.Span,
                expected,
                collection.Expressions.Count,
                targetType.ToDisplayString(context),
                collection.GetSource());
        }

        if (dimIndex + 1 >= dims.Length)
            return;

        foreach (var elem in collection.Expressions)
        {
            if (elem is CollectionExpression nested)
                ValidateNestedArrayInitializer(nested, dims, dimIndex + 1, targetType);
        }
    }

    private bool TryFindCollectionTraitContract(
        TypeRef targetType,
        OperatorKind operatorKind,
        out IReadOnlyList<TypeRef> traitTypeArgs,
        out SymbolHandle resolvedMethod)
    {
        traitTypeArgs = [];
        resolvedMethod = default;

        if (!context.DiscoveredOperators.TryGetOperators(operatorKind, out var candidates) || candidates.Count == 0)
            return false;

        var targetH = targetType.Handle is { } th ? context.UnwrapAlias(th) : default;
        if (targetH == default)
            return false;

        var targetSym = context.GetSymbol(targetH);
        if (targetSym is null)
            return false;

        Dictionary<SymbolHandle, TypeRef>? targetSubst = null;
        if (targetType.SpecialType is GenericSemanticType targetGst && targetGst.TypeArguments.Count > 0)
        {
            IReadOnlyList<SymbolHandle> gpHandles = targetSym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                NestedTypeSymbol nts => nts.GenericParameters,
                _ => []
            };
            if (gpHandles.Count > 0)
            {
                targetSubst = new Dictionary<SymbolHandle, TypeRef>();
                int count = System.Math.Min(gpHandles.Count, targetGst.TypeArguments.Count);
                for (int i = 0; i < count; i++)
                    targetSubst[gpHandles[i]] = targetGst.TypeArguments[i];
            }
        }

        IReadOnlyList<TypeRef> baseTypes = targetSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            NestedTypeSymbol nts => nts.BaseTypes,
            _ => []
        };

        var targetConfs = new List<TraitConformance>();
        context.CollectConformancesForTarget(targetH, targetConfs);

        foreach (var cand in candidates)
        {
            TypeRef matchedTrait = TypeRef.Unresolved;
            TraitConformance? matchedConf = null;

            foreach (var conf in targetConfs)
            {
                if (conf.TraitHandle == cand.TraitHandle)
                {
                    matchedConf = conf;
                    if (conf.TraitType.IsResolved)
                        matchedTrait = conf.TraitType;
                    break;
                }
            }

            if (!matchedTrait.IsResolved)
            {
                var baseMatch = baseTypes.FirstOrDefault(b => b.Handle == cand.TraitHandle);
                if (baseMatch.Handle.HasValue)
                    matchedTrait = baseMatch;
            }

            if (matchedConf is null && !matchedTrait.Handle.HasValue)
                continue;

            if (matchedTrait.SpecialType is GenericSemanticType gst)
            {
                if (targetSubst is { Count: > 0 })
                {
                    var substituted = new List<TypeRef>(gst.TypeArguments.Count);
                    foreach (var arg in gst.TypeArguments)
                        substituted.Add(SubstituteTypeRef(arg, targetSubst, context));
                    traitTypeArgs = substituted;
                }
                else
                {
                    traitTypeArgs = gst.TypeArguments;
                }
            }

            resolvedMethod = cand.MethodHandle;
            if (matchedConf is not null &&
                matchedConf.MethodMap.TryGetValue(cand.MethodHandle, out var mappedH) &&
                mappedH != default)
            {
                resolvedMethod = mappedH;
            }

            if (resolvedMethod == cand.MethodHandle &&
                context.GetTypeSymbol(cand.TraitHandle) is { } ifaceSym &&
                context.GetMethodSymbol(cand.MethodHandle) is { } ifaceMethod)
            {
                var ownedScope = GetOwnedScope(targetSym);
                foreach (var sym in ownedScope.Symbols.Values)
                {
                    if (sym is MethodSymbol m &&
                        m.Name.MatchesName(ifaceMethod.Name) &&
                        (!m.Flags.HasFlag(FunctionFlags.TraitScoped) ||
                         (m.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name))))
                    {
                        resolvedMethod = ResolutionContext.GetHandle(m);
                        break;
                    }
                }
            }

            return true;
        }

        return false;
    }
}
