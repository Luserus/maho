using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Resolves a <c>for</c> loop expression: resolves the collection expression, infers the yielded element type
    /// from <see cref="OperatorKind.Iterable"/> or <see cref="OperatorKind.Iterator"/> contracts, binds or checks the loop variable
    /// (including tuple destructuring and L-value writability), and resolves the loop body.
    /// </summary>
    /// <param name="forExpr">The <c>for</c> loop expression syntax node.</param>
    /// <param name="scope">The enclosing lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns><see cref="TypeRef.EmptyTuple"/> (void).</returns>
    private TypeRef ResolveFor(ForExpression forExpr, Scope scope, SymbolHandle containingFunction)
    {
        var forScope = context.GetSyntaxScope(forExpr, scope);

        if (forExpr.IsAwait)
        {
            var enclosingFn = context.GetFunctionSymbol(containingFunction);
            if (enclosingFn is null || !enclosingFn.Flags.HasFlag(FunctionFlags.Async))
            {
                context.Diagnostics.ReportAwaitOutsideAsync(
                    forExpr.AwaitKeyword?.Span ?? forExpr.Keyword.Span,
                    "for await",
                    forExpr.GetSource());
            }

            var asyncCol = ResolveExpression(forExpr.Collection, scope, containingFunction);
            TypeRef asyncItemType = TypeRef.Unresolved;
            if (!asyncCol.IsError && !asyncCol.IsUnresolved &&
                !TryExtractAsyncTraitTypeArg(asyncCol, IntrinsicTypeKind.AsyncIterator, out asyncItemType))
            {
                context.Diagnostics.ReportForAwaitRequiresAsyncIterator(
                    forExpr.Collection.GetSpan() ?? forExpr.Keyword.Span,
                    asyncCol.ToDisplayString(context),
                    forExpr.GetSource());
                asyncItemType = TypeRef.Error;
            }
            else if (asyncCol.IsError || asyncCol.IsUnresolved)
            {
                asyncItemType = asyncCol;
            }

            if (forExpr.Declaration is not null)
            {
                var loopVarName = context.GetScopedSymbolName(forExpr.Declaration.Declarator.Identifier).Last;
                foreach (var entry in forScope.GetLocalSymbols(loopVarName))
                {
                    if (entry.Symbol is LocalVariableSymbol lvs)
                    {
                        lvs.Type = asyncItemType;
                        break;
                    }
                }
            }
            var asyncBodyType = ResolveExpression(forExpr.Body, forScope, containingFunction);
            CheckDiscardedMustUse(forExpr.Body, asyncBodyType);
            return voidType;
        }

        // 1. Resolve the collection expression
        var colType = ResolveExpression(forExpr.Collection, scope, containingFunction);
        var unwrappedCol = colType;
        while (unwrappedCol.SpecialType is AliasSemanticType or ReferenceSemanticType or DynSemanticType or OpaqueSemanticType)
        {
            unwrappedCol = unwrappedCol.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                DynSemanticType d => d.TargetType,
                OpaqueSemanticType op => op.TargetTrait,
                _ => unwrappedCol
            };
        }

        // 2. Determine element/item type
        TypeRef itemType = TypeRef.Unresolved;

        var handle = unwrappedCol.Handle;
        if (!handle.HasValue)
        {
            if (unwrappedCol.SpecialType is SliceSemanticType && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var hSlice))
                handle = hSlice;
            else if (unwrappedCol.SpecialType is ArraySemanticType && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var hArr))
                handle = hArr;
        }

        var colSym = handle.HasValue ? context.GetSymbol(handle.Value) : null;
        IReadOnlyList<TypeRef> baseTypes = colSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            GenericParameterSymbol gp => gp.Constraints,
            _ => []
        };

        // Build substitution map if collection type is generic
        Dictionary<SymbolHandle, TypeRef> typeArgs = [];
        if (colSym is TypeSymbol typeSymbol)
        {
            if (unwrappedCol.SpecialType is ArraySemanticType arr && typeSymbol.GenericParameters.Count >= 1)
            {
                typeArgs[typeSymbol.GenericParameters[0]] = arr.ElementType;
                if (typeSymbol.GenericParameters.Count >= 2)
                    typeArgs[typeSymbol.GenericParameters[1]] = TypeRef.Literal(CompileTimeLiteralKind.Int, arr.Sizes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (unwrappedCol.SpecialType is SliceSemanticType slice && typeSymbol.GenericParameters.Count >= 1)
            {
                typeArgs[typeSymbol.GenericParameters[0]] = slice.ElementType;
                if (typeSymbol.GenericParameters.Count >= 2)
                    typeArgs[typeSymbol.GenericParameters[1]] = TypeRef.Literal(CompileTimeLiteralKind.Int, slice.Dimension.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (unwrappedCol.SpecialType is GenericSemanticType gstCol)
            {
                for (int i = 0; i < typeSymbol.GenericParameters.Count && i < gstCol.TypeArguments.Count; i++)
                {
                    typeArgs[typeSymbol.GenericParameters[i]] = gstCol.TypeArguments[i];
                }
            }
        }

        SymbolHandle iterateMethod = default;
        SymbolHandle nextMethod = default;
        TypeRef iteratorType = TypeRef.Unresolved;
        IReadOnlyList<TypeRef>? iterateTypeArgs = null;
        IReadOnlyList<TypeRef>? nextTypeArgs = null;

        // Check Iterable<TItem, TIterator> (OperatorKind.Iterable) across BaseTypes and extensions
        if (context.DiscoveredOperators.TryGetOperators(OperatorKind.Iterable, out var iterableCandidates) &&
            TryFindIterationContract(unwrappedCol, handle, baseTypes, typeArgs, iterableCandidates, out var foundIterableItem, out var foundIteratorType, out var foundIterateMethod, out var foundIterateArgs))
        {
            itemType = foundIterableItem;
            iteratorType = foundIteratorType;
            iterateMethod = foundIterateMethod;
            iterateTypeArgs = foundIterateArgs;

            if (context.DiscoveredOperators.TryGetOperators(OperatorKind.Iterator, out var itCandsForIterable))
            {
                var itUnwrapped = iteratorType;
                while (itUnwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType or DynSemanticType or OpaqueSemanticType)
                {
                    itUnwrapped = itUnwrapped.SpecialType switch
                    {
                        AliasSemanticType al => al.TargetType,
                        ReferenceSemanticType rf => rf.ElementType,
                        DynSemanticType d => d.TargetType,
                        OpaqueSemanticType op => op.TargetTrait,
                        _ => itUnwrapped
                    };
                }
                var itHandle = itUnwrapped.Handle;
                var itSym = itHandle.HasValue ? context.GetSymbol(itHandle.Value) : null;
                IReadOnlyList<TypeRef> itBases = itSym switch
                {
                    TypeSymbol ts => ts.BaseTypes,
                    GenericParameterSymbol gp => gp.Constraints,
                    _ => []
                };
                Dictionary<SymbolHandle, TypeRef> itTypeArgs = [];
                if (itSym is TypeSymbol itTypeSym && itUnwrapped.SpecialType is GenericSemanticType gstIt)
                {
                    for (int i = 0; i < itTypeSym.GenericParameters.Count && i < gstIt.TypeArguments.Count; i++)
                        itTypeArgs[itTypeSym.GenericParameters[i]] = gstIt.TypeArguments[i];
                }
                if (TryFindIterationContract(itUnwrapped, itHandle, itBases, itTypeArgs, itCandsForIterable, out _, out _, out var resolvedNext, out var resolvedNextArgs))
                {
                    nextMethod = resolvedNext;
                    nextTypeArgs = resolvedNextArgs;
                }
                else if (itCandsForIterable.Count > 0)
                {
                    nextMethod = itCandsForIterable[0].MethodHandle;
                }
            }
        }

        // Check Iterator<TItem> (OperatorKind.Iterator) across BaseTypes and extensions
        if (itemType.IsUnresolved &&
            context.DiscoveredOperators.TryGetOperators(OperatorKind.Iterator, out var iteratorCandidates) &&
            TryFindIterationContract(unwrappedCol, handle, baseTypes, typeArgs, iteratorCandidates, out var foundIteratorItem, out _, out var foundNextMethod, out var foundNextArgs))
        {
            itemType = foundIteratorItem;
            iteratorType = unwrappedCol;
            nextMethod = foundNextMethod;
            nextTypeArgs = foundNextArgs;
        }

        if (!itemType.IsUnresolved && !itemType.IsError && nextMethod != default)
        {
            context.ResolvedTree.SetForLoopInfo(forExpr, new ResolvedTree.ForLoopLoweringInfo(
                iterateMethod,
                nextMethod,
                iteratorType,
                itemType,
                iterateTypeArgs,
                nextTypeArgs));
        }

        if (itemType.IsUnresolved && !colType.IsError && !colType.IsInferred && !colType.IsUnresolved)
        {
            context.Diagnostics.ReportTypeNotIterable(
                forExpr.Collection.GetSpan() ?? forExpr.InKeyword.Span,
                colType.ToDisplayString(context),
                forExpr.GetSource());
            itemType = TypeRef.Error;
        }

        // 3. Bind the loop variable or validate assignment to existing variable
        if (forExpr.Declaration is not null)
        {
            var declarator = forExpr.Declaration.Declarator;
            if (declarator.Identifier is TupleName tupleName)
            {
                if (TryResolveDeconstructTuple(itemType, out var tupleSemantic, out var deconstructMethod))
                {
                    if (deconstructMethod != default)
                        context.ResolvedTree.AddReference(forExpr.Declaration, deconstructMethod);

                    if (tupleName.Elements.Count != tupleSemantic!.Elements.Count)
                    {
                        context.Diagnostics.ReportTupleDestructureMismatch(
                            tupleName.GetSpan() ?? default,
                            $"expected {tupleName.Elements.Count} elements, but iterator yields {tupleSemantic.Elements.Count}",
                            forExpr.GetSource());
                    }

                    for (int i = 0; i < tupleName.Elements.Count && i < tupleSemantic.Elements.Count; i++)
                    {
                        var elemName = context.GetScopedSymbolName(tupleName.Elements[i]).Last;
                        var elemSym = ResolveLocalOrFieldSymbol(forScope, elemName);
                        if (elemSym is not null)
                        {
                            loopDeclaredLocals.Add(FindHandle(elemSym));
                            if (GetVariableSymbolType(elemSym)?.IsInferred == true)
                            {
                                var elemType = CollapseLiteralToDefault(tupleSemantic.Elements[i].Type);
                                if (elemType.IsResolved || elemType.IsSpecial)
                                    SetVariableSymbolType(elemSym, elemType);
                            }
                        }
                    }
                }
                else if (!itemType.IsError && !itemType.IsInferred && !itemType.IsUnresolved)
                {
                    context.Diagnostics.ReportTupleDestructureMismatch(
                        forExpr.InKeyword.Span,
                        $"cannot destructure non-tuple element of type '{itemType.ToDisplayString(context)}'",
                        forExpr.GetSource());
                }
            }
            else
            {
                var name = context.GetScopedSymbolName(declarator.Identifier).Last;
                var sym = ResolveLocalOrFieldSymbol(forScope, name);
                if (sym is not null)
                    loopDeclaredLocals.Add(FindHandle(sym));
                var symType = sym is not null ? GetVariableSymbolType(sym) : null;

                if (sym is not null && symType?.IsInferred == true)
                {
                    var collapsed = CollapseLiteralToDefault(itemType);
                    if (collapsed.IsResolved || collapsed.IsSpecial)
                        SetVariableSymbolType(sym, collapsed);
                }
                else if (symType is not null && !IsAssignableOrImplicitCast(symType.Value, itemType, declarator))
                {
                    context.Diagnostics.ReportAssignmentTypeMismatch(
                        declarator.Identifier.GetSpan() ?? default,
                        itemType.ToQualifiedString(context),
                        symType.Value.ToQualifiedString(context),
                        rhsLabel: itemType.ToLabelString(context, forScope),
                        lhsLabel: symType.Value.ToLabelString(context, forScope),
                        source: forExpr.GetSource());
                }
            }
        }
        else if (forExpr.VariableExpression is not null)
        {
            var varType = ResolveExpression(forExpr.VariableExpression, scope, containingFunction);
            var forLhsWritability = EvaluatePlaceWritabilityResult(forExpr.VariableExpression, varType, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: true);
            if (!forLhsWritability.IsWritable)
            {
                ReportInvalidAssignmentTarget(
                    forLhsWritability,
                    forExpr.VariableExpression.GetSpan() ?? default,
                    forExpr.GetSource());
            }

            if (forExpr.VariableExpression is TupleExpression tupleLhs)
            {
                if (TryResolveDeconstructTuple(itemType, out var tupleSemantic, out var deconstructMethod))
                {
                    if (deconstructMethod != default)
                        context.ResolvedTree.AddReference(forExpr, deconstructMethod);

                    if (tupleLhs.Arguments.Count != tupleSemantic!.Elements.Count)
                    {
                        context.Diagnostics.ReportTupleDestructureMismatch(
                            tupleLhs.GetSpan() ?? default,
                            $"expected {tupleLhs.Arguments.Count} elements, but iterator yields {tupleSemantic.Elements.Count}",
                            forExpr.GetSource());
                    }
                    else
                    {
                        for (int i = 0; i < tupleLhs.Arguments.Count; i++)
                        {
                            var lhsElemExpr = tupleLhs.Arguments[i];
                            var lhsElemType = context.GetExpressionType(lhsElemExpr) ?? TypeRef.Unresolved;
                            var rhsElemType = tupleSemantic.Elements[i].Type;

                            if (!IsAssignableOrImplicitCast(lhsElemType, rhsElemType, lhsElemExpr))
                            {
                                context.Diagnostics.ReportAssignmentTypeMismatch(
                                    lhsElemExpr.GetSpan() ?? default,
                                    rhsElemType.ToQualifiedString(context),
                                    lhsElemType.ToQualifiedString(context),
                                    rhsLabel: rhsElemType.ToLabelString(context, scope),
                                    lhsLabel: lhsElemType.ToLabelString(context, scope),
                                    source: forExpr.GetSource());
                            }
                        }
                    }
                }
                else if (!itemType.IsError && !itemType.IsInferred && !itemType.IsUnresolved)
                {
                    context.Diagnostics.ReportTupleDestructureMismatch(
                        forExpr.VariableExpression.GetSpan() ?? default,
                        $"cannot destructure non-tuple element of type '{itemType.ToDisplayString(context)}'",
                        forExpr.GetSource());
                }
            }
            else
            {
                if (!IsAssignableOrImplicitCast(varType, itemType, forExpr.VariableExpression))
                {
                    context.Diagnostics.ReportAssignmentTypeMismatch(
                        forExpr.VariableExpression.GetSpan() ?? default,
                        itemType.ToQualifiedString(context),
                        varType.ToQualifiedString(context),
                        rhsLabel: itemType.ToLabelString(context, scope),
                        lhsLabel: varType.ToLabelString(context, scope),
                        source: forExpr.GetSource());
                }
            }
        }

        // 4. Resolve the loop body
        var bodyType = ResolveExpression(forExpr.Body, forScope, containingFunction);
        CheckDiscardedMustUse(forExpr.Body, bodyType);

        return voidType;
    }

    /// <summary>
    /// Resolves a <c>yield</c> or <c>yield break</c> statement by extracting the expected element type from the enclosing
    /// function's <see cref="OperatorKind.Iterator"/> or <see cref="OperatorKind.Iterable"/> return type, collapsing literals, and checking assignability.
    /// </summary>
    /// <param name="yieldStmt">The yield statement syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    private void ResolveYieldStatement(LocalYieldStatement yieldStmt, Scope scope, SymbolHandle containingFunction)
    {
        var funcSym = containingFunction != default ? context.GetSymbol(containingFunction) : null;
        var returnType = funcSym switch
        {
            FunctionSymbol f => f.ReturnType,
            _ => TypeRef.Unresolved
        };

        TypeRef expectedItemType = TypeRef.Unresolved;
        var unwrappedReturnType = returnType;
        while (unwrappedReturnType.SpecialType is AliasSemanticType or ReferenceSemanticType or DynSemanticType or OpaqueSemanticType)
        {
            unwrappedReturnType = unwrappedReturnType.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                DynSemanticType d => d.TargetType,
                OpaqueSemanticType op => op.TargetTrait,
                _ => unwrappedReturnType
            };
        }

        if (unwrappedReturnType.Handle.HasValue)
        {
            var retSym = context.GetSymbol(unwrappedReturnType.Handle.Value);
            IReadOnlyList<TypeRef> baseTypes = retSym switch
            {
                TypeSymbol ts => ts.BaseTypes,
                GenericParameterSymbol gp => gp.Constraints,
                _ => []
            };

            Dictionary<SymbolHandle, TypeRef> yieldTypeArgs = [];
            if (retSym is TypeSymbol retTypeSym && unwrappedReturnType.SpecialType is GenericSemanticType gstRet)
            {
                for (int i = 0; i < retTypeSym.GenericParameters.Count && i < gstRet.TypeArguments.Count; i++)
                    yieldTypeArgs[retTypeSym.GenericParameters[i]] = gstRet.TypeArguments[i];
            }

            // Check Iterator<TItem> across BaseTypes and extensions
            if (context.DiscoveredOperators.TryGetOperators(OperatorKind.Iterator, out var itCandidates) &&
                TryFindIterationItemType(unwrappedReturnType, unwrappedReturnType.Handle, baseTypes, yieldTypeArgs, itCandidates, argIndex: 0, out var foundYieldIterator))
            {
                expectedItemType = foundYieldIterator;
            }

            // Check Iterable<TItem, TIterator> across BaseTypes and extensions
            if (expectedItemType.IsUnresolved &&
                context.DiscoveredOperators.TryGetOperators(OperatorKind.Iterable, out var iterableCandidates) &&
                TryFindIterationItemType(unwrappedReturnType, unwrappedReturnType.Handle, baseTypes, yieldTypeArgs, iterableCandidates, argIndex: 0, out var foundYieldIterable))
            {
                expectedItemType = foundYieldIterable;
            }
        }

        if (expectedItemType.IsUnresolved)
        {
            context.Diagnostics.ReportInvalidYieldUsage(
                yieldStmt.Keyword.Span,
                yieldStmt.GetSource());
            return;
        }

        if (yieldStmt.IsBreak)
            return;

        if (yieldStmt.Expression is not null)
        {
            var yieldedType = ResolveExpression(yieldStmt.Expression, scope, containingFunction);
            if (yieldedType.IsLiteral)
            {
                CollapseExpression(yieldStmt.Expression, expectedItemType, scope, containingFunction);
            }
            else if (!IsAssignableOrImplicitCast(expectedItemType, yieldedType, yieldStmt.Expression))
            {
                context.Diagnostics.ReportYieldTypeMismatch(
                    yieldStmt.Expression.GetSpan() ?? yieldStmt.Keyword.Span,
                    yieldedType.ToQualifiedString(context),
                    expectedItemType.ToQualifiedString(context),
                    yieldStmt.GetSource());
            }
        }
    }

    /// <summary>
    /// Searches direct base types and hierarchy/extension conformances of <paramref name="targetType"/> for an iteration trait
    /// in <paramref name="candidates"/> and extracts the type argument at <paramref name="argIndex"/>.
    /// </summary>
    /// <param name="targetType">The concrete collection or iterator type.</param>
    /// <param name="targetHandle">Optional symbol handle of <paramref name="targetType"/>.</param>
    /// <param name="baseTypes">Direct base types or constraints declared on the target symbol.</param>
    /// <param name="typeArgs">Generic parameter substitutions for <paramref name="targetType"/>.</param>
    /// <param name="candidates">Discovered <c>Iterable</c> or <c>Iterator</c> operator candidates.</param>
    /// <param name="argIndex">The generic argument index representing the yielded item type.</param>
    /// <param name="itemType">Receives the extracted item type if found.</param>
    /// <returns><see langword="true"/> if an iteration item type was resolved; otherwise <see langword="false"/>.</returns>
    private bool TryFindIterationItemType(
        TypeRef targetType,
        SymbolHandle? targetHandle,
        IReadOnlyList<TypeRef> baseTypes,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        int argIndex,
        out TypeRef itemType)
    {
        if (TryFindIterationContract(targetType, targetHandle, baseTypes, typeArgs, candidates, out var firstArg, out var secondArg, out _, out _))
        {
            itemType = argIndex == 0 ? firstArg : secondArg;
            return !itemType.IsUnresolved;
        }
        itemType = TypeRef.Unresolved;
        return false;
    }

    private bool TryFindIterationContract(
        TypeRef targetType,
        SymbolHandle? targetHandle,
        IReadOnlyList<TypeRef> baseTypes,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        out TypeRef itemType,
        out TypeRef iteratorType,
        out SymbolHandle methodHandle,
        out IReadOnlyList<TypeRef>? ownerTypeArgs)
    {
        iteratorType = TypeRef.Unresolved;
        methodHandle = default;
        ownerTypeArgs = null;

        List<TypeRef>? BuildOwnerArgs(SymbolHandle ownerH, Dictionary<SymbolHandle, TypeRef> subst)
        {
            var sym = context.GetSymbol(ownerH);
            IReadOnlyList<SymbolHandle> gps = sym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                ExtensionSymbol es => es.GenericParameters,
                _ => []
            };
            if (gps.Count == 0)
                return null;
            var list = new List<TypeRef>(gps.Count);
            for (int i = 0; i < gps.Count; i++)
                list.Add(subst.TryGetValue(gps[i], out var sub) ? sub : TypeRef.Resolved(gps[i]));
            return list;
        }

        SymbolHandle FindImplMethod(SymbolHandle ownerH, DiscoveredOperatorMethod cand)
        {
            var ownerSym = context.GetSymbol(ownerH);
            IReadOnlyList<SymbolHandle> methods = ownerSym switch
            {
                ProductTypeSymbol p => p.Methods,
                SumTypeSymbol s => s.Methods,
                ExtensionSymbol e => e.Methods,
                _ => []
            };
            string opName = context.GetSymbol(cand.MethodHandle)?.Name.Text ?? string.Empty;
            foreach (var mh in methods)
            {
                if (context.GetSymbol(mh) is FunctionSymbol m &&
                    string.Equals(m.Name.Text, opName, System.StringComparison.Ordinal))
                {
                    return mh;
                }
            }
            return cand.MethodHandle;
        }

        foreach (var cand in candidates)
        {
            if (TryExtractGenericTraitArg(targetType, cand.TraitHandle, typeArgs, argIndex: 0, out itemType))
            {
                TryExtractGenericTraitArg(targetType, cand.TraitHandle, typeArgs, argIndex: 1, out iteratorType);
                methodHandle = targetHandle is { } thSelf ? FindImplMethod(context.UnwrapAlias(thSelf), cand) : cand.MethodHandle;
                ownerTypeArgs = targetHandle is { } thSelf2 ? BuildOwnerArgs(context.UnwrapAlias(thSelf2), typeArgs) : null;
                return true;
            }
            foreach (var b in baseTypes)
            {
                if (TryExtractGenericTraitArg(b, cand.TraitHandle, typeArgs, argIndex: 0, out itemType))
                {
                    TryExtractGenericTraitArg(b, cand.TraitHandle, typeArgs, argIndex: 1, out iteratorType);
                    methodHandle = targetHandle is { } th ? FindImplMethod(context.UnwrapAlias(th), cand) : cand.MethodHandle;
                    ownerTypeArgs = targetHandle is { } th2 ? BuildOwnerArgs(context.UnwrapAlias(th2), typeArgs) : null;
                    return true;
                }
            }
        }

        if (targetHandle is { } rawHandle)
        {
            var normalizedHandle = context.UnwrapAlias(rawHandle);
            List<TraitConformance> conformances = [];
            CollectTypeHierarchyConformances(normalizedHandle, conformances);

            foreach (var cand in candidates)
            {
                foreach (var conf in conformances)
                {
                    if (conf.Accessibility == Accessibility.Internal && conf.ModuleProjectId != context.ProjectId)
                        continue;

                    if (conf.TraitHandle != cand.TraitHandle &&
                        !TypeRef.IsSubtypeOf(conf.TraitHandle, cand.TraitHandle, context))
                    {
                        continue;
                    }

                    var effectiveSubst = new Dictionary<SymbolHandle, TypeRef>(typeArgs);
                    if (conf.IsExtension && context.GetSymbol(conf.OwnerHandle) is ExtensionSymbol ext)
                    {
                        if (!TryUnifyIterationExtensionTarget(ext, targetType, normalizedHandle, effectiveSubst))
                            continue;
                    }

                    if (TryExtractGenericTraitArg(conf.TraitType, cand.TraitHandle, effectiveSubst, argIndex: 0, out itemType))
                    {
                        TryExtractGenericTraitArg(conf.TraitType, cand.TraitHandle, effectiveSubst, argIndex: 1, out iteratorType);
                        var implOwner = conf.IsExtension ? conf.OwnerHandle : normalizedHandle;
                        methodHandle = FindImplMethod(implOwner, cand);
                        ownerTypeArgs = BuildOwnerArgs(implOwner, effectiveSubst);
                        return true;
                    }
                }
            }
        }

        itemType = TypeRef.Unresolved;
        return false;
    }

    /// <summary>
    /// Walks <paramref name="targetHandle"/> and its non-trait base types recursively, collecting all registered conformances into <paramref name="destination"/>.
    /// </summary>
    /// <param name="targetHandle">The starting concrete type symbol handle.</param>
    /// <param name="destination">The list receiving discovered <see cref="TraitConformance"/> entries.</param>
    private void CollectTypeHierarchyConformances(SymbolHandle targetHandle, List<TraitConformance> destination)
    {
        var visited = new HashSet<SymbolHandle>();
        Walk(targetHandle);

        void Walk(SymbolHandle current)
        {
            if (!visited.Add(current))
                return;

            context.CollectConformancesForTarget(current, destination);
            if (context.GetTypeSymbol(current) is not { } typeSym)
                return;

            foreach (var b in typeSym.BaseTypes)
            {
                if (b.Handle is { } bh)
                {
                    var unwrapped = context.UnwrapAlias(bh);
                    if (context.GetTypeSymbol(unwrapped) is not { TypeKind: TypeKind.Trait })
                        Walk(unwrapped);
                }
            }
        }
    }

    /// <summary>
    /// Unifies an extension's target pattern (including array/slice element patterns) against <paramref name="actualType"/>
    /// to bind extension generic parameters in <paramref name="extArgs"/>.
    /// </summary>
    /// <param name="ext">The extension symbol declaring the conformance.</param>
    /// <param name="actualType">The concrete collection or iterator type being iterated.</param>
    /// <param name="normalizedHandle">The unwrapped handle of <paramref name="actualType"/>.</param>
    /// <param name="extArgs">Dictionary receiving bound extension generic arguments.</param>
    /// <returns><see langword="true"/> if the extension target matches <paramref name="actualType"/>; otherwise <see langword="false"/>.</returns>
    private bool TryUnifyIterationExtensionTarget(
        ExtensionSymbol ext,
        TypeRef actualType,
        SymbolHandle normalizedHandle,
        Dictionary<SymbolHandle, TypeRef> extArgs)
    {
        if (ext.GenericParameters.Count == 0)
            return actualType.Handle is { } ah && context.UnwrapAlias(ah) == normalizedHandle;

        if (TryUnifyExtensionTarget(ext.TargetTypeRef, actualType, ext.GenericParameters, extArgs))
            return true;

        if (ext.TargetTypeRef.SpecialType is GenericSemanticType extGst && extGst.TypeArguments.Count >= 1)
        {
            TypeRef? elementType = actualType.SpecialType switch
            {
                ArraySemanticType arr => arr.ElementType,
                SliceSemanticType sl => sl.ElementType,
                _ => null
            };
            if (elementType is { } elem &&
                TryUnifyExtensionTarget(extGst.TypeArguments[0], elem, ext.GenericParameters, extArgs))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Recursively traverses an trait reference and its base traits to extract the generic argument at <paramref name="argIndex"/>
    /// for <paramref name="targetTraitHandle"/>.
    /// </summary>
    /// <param name="ifaceRef">The starting trait type reference.</param>
    /// <param name="targetTraitHandle">The target trait symbol handle to match.</param>
    /// <param name="typeArgs">Active generic parameter substitutions.</param>
    /// <param name="argIndex">Zero-based index of the generic type argument to extract.</param>
    /// <param name="extracted">Receives the extracted generic argument type if found.</param>
    /// <param name="visited">Cycle-detection set of visited trait handles.</param>
    /// <returns><see langword="true"/> if the target trait argument was found; otherwise <see langword="false"/>.</returns>
    private bool TryExtractGenericTraitArg(
        TypeRef ifaceRef,
        SymbolHandle targetTraitHandle,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        int argIndex,
        out TypeRef extracted,
        HashSet<SymbolHandle>? visited = null)
    {
        var effMatch = typeArgs.Count > 0 ? SubstituteTypeRef(ifaceRef, typeArgs) : ifaceRef;
        if (effMatch.Handle == targetTraitHandle &&
            effMatch.SpecialType is GenericSemanticType gst &&
            gst.TypeArguments.Count > argIndex)
        {
            extracted = gst.TypeArguments[argIndex];
            return true;
        }

        if (effMatch.Handle is { } subHandle &&
            context.GetTypeSymbol(subHandle) is { TypeKind: TypeKind.Trait } subIface)
        {
            visited ??= [];
            if (!visited.Add(subHandle))
            {
                extracted = TypeRef.Unresolved;
                return false;
            }

            Dictionary<SymbolHandle, TypeRef> subArgs = [];
            if (effMatch.SpecialType is GenericSemanticType subGst)
            {
                for (int i = 0; i < subIface.GenericParameters.Count && i < subGst.TypeArguments.Count; i++)
                    subArgs[subIface.GenericParameters[i]] = subGst.TypeArguments[i];
            }

            foreach (var baseRef in subIface.BaseTypes)
            {
                if (TryExtractGenericTraitArg(baseRef, targetTraitHandle, subArgs, argIndex, out extracted, visited))
                    return true;
            }
        }

        extracted = TypeRef.Unresolved;
        return false;
    }
}
