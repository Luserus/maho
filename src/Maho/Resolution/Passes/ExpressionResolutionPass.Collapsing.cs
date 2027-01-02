using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Fallback resolution invoked at the end of a block or function scope:
    /// collapses any local variables still holding unconstrained compile-time literal types
    /// to their canonical intrinsic types (<c>Int32</c>, <c>Float64</c>, <c>String</c>, <c>Char</c>)
    /// and retroactively propagates that type into their initializer expression trees.
    /// </summary>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    private void CollapseRemainingLocals(Scope scope, SymbolHandle containingFunction)
    {
        if (constValueDepth > 0 || uncollapsedLocals.Count == 0)
            return;

        var snapshot = uncollapsedLocals.ToList();
        foreach (var (local, initNode) in snapshot)
        {
            if (uncollapsedLocals.ContainsKey(local))
            {
                var defaultType = CollapseLiteralToDefault(local.Type);
                uncollapsedLocals.Remove(local);
                local.Type = defaultType;
                CollapseExpression(initNode, defaultType, scope, containingFunction, allowDefaultUnconstrained: true);
            }
        }
    }

    /// <summary>
    /// Core sequential eager collapsing and retroactive literal resolution engine.
    /// <para>
    /// When an uncollapsed literal expression tree encounters a concrete target type
    /// (such as through assignment, parameter passing, or explicit variable type annotation),
    /// this method propagates the target type downward through the expression tree:
    /// <list type="bullet">
    /// <item><description>Updates local variable symbols and collapses their initializer trees.</description></item>
    /// <item><description>Validates literal conversions and reports ambiguity (<c>MH2014</c>).</description></item>
    /// <item><description>Re-resolves binary operator overloads on the target type and re-binds method references.</description></item>
    /// <item><description>Re-resolves unary operator overloads on the target type.</description></item>
    /// <item><description>Re-resolves member access and call invocations (e.g. <c>10.Abs()</c>) against the target type,
    /// reporting member not found (<c>MH2008</c>) if missing.</description></item>
    /// </list>
    /// </para>
    /// </summary>
    /// <param name="node">The root syntax node of the expression subtree being collapsed.</param>
    /// <param name="targetType">The concrete target semantic type to collapse into.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The collapsed semantic <see cref="TypeRef"/>, or <see cref="TypeRef.Error"/> on failure.</returns>
    internal static bool ContainsUncollapsedLiteral(TypeRef type)
    {
        if (type.IsLiteral)
            return true;

        return type.SpecialType switch
        {
            ArraySemanticType arr => ContainsUncollapsedLiteral(arr.ElementType),
            SliceSemanticType sl => ContainsUncollapsedLiteral(sl.ElementType),
            OptionalSemanticType opt => ContainsUncollapsedLiteral(opt.ElementType),
            TupleSemanticType tup => tup.Elements.Any(e => ContainsUncollapsedLiteral(e.Type)),
            _ => false
        };
    }

    /// <summary>
    /// Retroactively collapses an uncollapsed compile-time literal expression subtree into <paramref name="targetType"/>,
    /// propagating the concrete type through locals, operators, member calls, collections, control-flow branches, and tuples.
    /// </summary>
    /// <param name="node">The root syntax node of the expression subtree being collapsed.</param>
    /// <param name="targetType">The concrete target semantic type to collapse into.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="allowDefaultUnconstrained">Whether literals without an explicit literal conversion method may collapse directly into <paramref name="targetType"/>.</param>
    /// <param name="suppressUnboundedLiteralWarning">Whether to suppress <c>MH3010</c> for unbounded literal generic parameters (e.g., inside an explicit <c>as</c> cast).</param>
    /// <returns>The collapsed semantic <see cref="TypeRef"/>, or <see cref="TypeRef.Error"/> on failure.</returns>
    private TypeRef CollapseExpression(
        SyntaxNode node,
        TypeRef targetType,
        Scope scope,
        SymbolHandle containingFunction,
        bool allowDefaultUnconstrained = false,
        bool suppressUnboundedLiteralWarning = false)
    {
        if (ContainsUncollapsedLiteral(targetType) || targetType.IsInferred || targetType.IsError || targetType.IsUnresolved)
            return targetType;

        if (node is Expression exprNode &&
            targetType.Handle is { } objTargetH &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Object, out var objIntrH) &&
            context.UnwrapAlias(objTargetH) == objIntrH &&
            context.GetExpressionType(exprNode) is { } curNodeType &&
            ContainsUncollapsedLiteral(curNodeType))
        {
            var defaultValType = CollapseLiteralToDefault(curNodeType);
            if (!defaultValType.IsError && !defaultValType.IsUnresolved && !defaultValType.IsInferred && !ContainsUncollapsedLiteral(defaultValType))
                return CollapseExpression(node, defaultValType, scope, containingFunction, allowDefaultUnconstrained: true);
        }

        switch (node)
        {
            case NamedExpression named:
                // Named expression: collapse referencing local variable symbol and its initializer tree
                LocalVariableSymbol? local = null;
                var namedPart = new SymbolPart(named.Identifier, 0, context.GetSyntaxContext(named));
                var namedSyms = scope[new SymbolName(namedPart)];
                if (namedSyms.Count > 0 && namedSyms[0].Symbol is LocalVariableSymbol ls)
                    local = ls;
                else if (context.ResolvedTree.TryGetReference(named, out var handle) &&
                         context.GetSymbol(handle) is LocalVariableSymbol lh)
                    local = lh;

                if (local is not null)
                {
                    if (uncollapsedLocals.TryGetValue(local, out var initNode))
                    {
                        var previousType = local.Type;
                        uncollapsedLocals.Remove(local);
                        local.Type = targetType;
                        var initCollapsed = CollapseExpression(initNode, targetType, scope, containingFunction, allowDefaultUnconstrained);
                        if (initCollapsed.IsError)
                        {
                            local.Type = previousType;
                            return TypeRef.Error;
                        }
                    }
                    else
                    {
                        local.Type = targetType;
                    }
                }
                else if (!suppressUnboundedLiteralWarning &&
                         context.ResolvedTree.TryGetReference(named, out var gpH) &&
                         context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.Integer } litGp)
                {
                    CheckUnboundedLiteralParamOverflow(named, gpH, litGp, targetType);
                }
                context.SetExpressionType(named, targetType);
                return targetType;

            case LiteralExpression lit:
                // Boolean literals always remain canonical bool
                if (lit.Literal.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False)
                    return boolType;

                var literalKind = lit.Literal.Kind is TokenKind.Float ? CompileTimeLiteralKind.Float :
                                  lit.Literal.Kind is TokenKind.String ? CompileTimeLiteralKind.Str :
                                  lit.Literal.Kind is TokenKind.Char ? CompileTimeLiteralKind.Char : CompileTimeLiteralKind.Int;
                var literalOverloads = GetMatchingLiteralMethods(targetType, literalKind);
                if (literalOverloads.Count > 1)
                {
                    // Ambiguous literal conversion: multiple literal methods match
                    var overloadNames = string.Join(", ", literalOverloads.Select(m => m.Name.Text));
                    context.Diagnostics.ReportAmbiguousLiteralConversion(
                        lit.GetSpan() ?? default,
                        targetType.ToQualifiedString(context),
                        overloadNames,
                        labelTypeName: targetType.ToLabelString(context, scope),
                        source: lit.GetSource());
                    context.SetExpressionType(lit, TypeRef.Error);
                    return TypeRef.Error;
                }
                if (literalOverloads.Count == 1)
                {
                    context.ResolvedTree.AddReference(lit, FindHandle(literalOverloads[0]));
                    context.SetExpressionType(lit, targetType);
                    CheckLiteralRangeOverflow(lit, targetType);
                    return targetType;
                }

                if (!allowDefaultUnconstrained)
                {
                    return TypeRef.Error;
                }
                context.SetExpressionType(lit, targetType);
                CheckLiteralRangeOverflow(lit, targetType);
                return targetType;

            case BinaryExpression binary:
                // Re-resolve binary operator overload against the concrete target type
                var opKind = GetBinaryOperatorKind(binary.OperatorToken.Kind);
                if (opKind == OperatorKind.Addition &&
                    constValueDepth > 0 &&
                    context.GetExpressionType(binary) is { IsLiteral: true } binLit &&
                    binLit.AsLiteral?.LiteralKind == CompileTimeLiteralKind.Str &&
                    IsLiteralCompatibleWith(binLit, targetType))
                {
                    var lRes = CollapseExpression(binary.LeftExpression, targetType, scope, containingFunction, allowDefaultUnconstrained);
                    var rRes = CollapseExpression(binary.RightExpression, targetType, scope, containingFunction, allowDefaultUnconstrained);
                    if (lRes.IsError || rRes.IsError)
                    {
                        context.SetExpressionType(binary, TypeRef.Error);
                        return TypeRef.Error;
                    }
                    context.SetExpressionType(binary, targetType);
                    return targetType;
                }
                if (TryFindOperatorForTarget(opKind, targetType, out var opMethod, out var lhsType, out var rhsType) && opMethod != null)
                {
                    var lRes = CollapseExpression(binary.LeftExpression, lhsType, scope, containingFunction, allowDefaultUnconstrained);
                    var rRes = CollapseExpression(binary.RightExpression, rhsType, scope, containingFunction, allowDefaultUnconstrained);
                    if (lRes.IsError || rRes.IsError)
                    {
                        context.SetExpressionType(binary, TypeRef.Error);
                        return TypeRef.Error;
                    }
                    context.ResolvedTree.AddReference(binary, FindHandle(opMethod));
                    context.SetExpressionType(binary, opMethod.ReturnType);
                    return opMethod.ReturnType;
                }
                else
                {
                    var opName = KnownIntrinsics.GetOperatorName(opKind);
                    context.Diagnostics.ReportTypeMismatch(
                        binary.OperatorToken.Span,
                        binary.OperatorToken.Value,
                        binary.LeftExpression.GetSpan() ?? default,
                        targetType.ToQualifiedString(context),
                        binary.RightExpression.GetSpan() ?? default,
                        targetType.ToQualifiedString(context),
                        lhsLabel: targetType.ToLabelString(context, scope),
                        rhsLabel: targetType.ToLabelString(context, scope),
                        opName: opName,
                        source: binary.GetSource());
                    context.SetExpressionType(binary, TypeRef.Error);
                    return TypeRef.Error;
                }

            case UnaryExpression unary:
                // Re-resolve unary operator overload against the concrete target type
                var uOpKind = GetUnaryOperatorKind(unary.OperatorToken.Kind, unary.Position);
                if (TryFindUnaryOperatorForTarget(uOpKind, targetType, out var uOpMethod, out var opParamType) && uOpMethod != null)
                {
                    var uRes = CollapseExpression(unary.Operand, opParamType, scope, containingFunction, allowDefaultUnconstrained);
                    if (uRes.IsError)
                    {
                        context.SetExpressionType(unary, TypeRef.Error);
                        return TypeRef.Error;
                    }
                    context.ResolvedTree.AddReference(unary, FindHandle(uOpMethod));
                    context.SetExpressionType(unary, uOpMethod.ReturnType);
                    CheckLiteralRangeOverflow(unary, targetType);
                    return uOpMethod.ReturnType;
                }
                else
                {
                    var opName = KnownIntrinsics.GetOperatorName(uOpKind);
                    context.Diagnostics.ReportUnaryTypeMismatch(
                        unary.OperatorToken.Span,
                        unary.OperatorToken.Value,
                        unary.Operand.GetSpan() ?? default,
                        targetType.ToQualifiedString(context),
                        operandLabel: targetType.ToLabelString(context, scope),
                        opName: opName,
                        source: unary.GetSource());
                    context.SetExpressionType(unary, TypeRef.Error);
                    return TypeRef.Error;
                }

            case CallExpression call:
                // Re-resolve member call (e.g. 10.Abs()) against the collapsed target type when the receiver itself is an uncollapsed literal;
                // built-in const literal methods (e.g. 42.ToConstStr()) preserve the literal receiver and convert only the returned literal.
                if (call.Callee is MemberAccessExpression access &&
                    context.GetExpressionType(access.Expression) is { } rawRecvType &&
                    (inference.HasActiveState ? inference.UnwrapLiteralTag(rawRecvType) : rawRecvType) is { IsLiteral: true } recvLitType)
                {
                    if (KnownIntrinsics.TryGetBuiltInConstLiteralMethodReturn(
                            recvLitType.AsLiteral!.LiteralKind,
                            access.Identifier.AsSpan(),
                            out var builtinRetKind))
                    {
                        var retLit = TypeRef.Literal(builtinRetKind, "");
                        var litOverloads = GetMatchingLiteralMethods(targetType, builtinRetKind);
                        if (litOverloads.Count > 1)
                        {
                            var overloadNames = string.Join(", ", litOverloads.Select(m => m.Name.Text));
                            context.Diagnostics.ReportAmbiguousLiteralConversion(
                                call.GetSpan() ?? default,
                                targetType.ToQualifiedString(context),
                                overloadNames,
                                labelTypeName: targetType.ToLabelString(context, scope),
                                source: call.GetSource());
                            context.SetExpressionType(call, TypeRef.Error);
                            return TypeRef.Error;
                        }
                        if (litOverloads.Count == 1)
                        {
                            context.SetExpressionType(call, targetType);
                            return targetType;
                        }

                        if (allowDefaultUnconstrained && IsLiteralCompatibleWith(retLit, targetType))
                        {
                            context.SetExpressionType(call, targetType);
                            return targetType;
                        }

                        context.SetExpressionType(call, TypeRef.Error);
                        return TypeRef.Error;
                    }

                    var recvRes = CollapseExpression(access.Expression, targetType, scope, containingFunction, allowDefaultUnconstrained);
                    if (recvRes.IsError)
                    {
                        context.SetExpressionType(call, TypeRef.Error);
                        return TypeRef.Error;
                    }
                    var memberSym = LookupMemberOnType(targetType, access.Identifier.Value);
                    if (memberSym is FunctionSymbol m)
                    {
                        if (m.Parameters.Count > 0 &&
                            context.GetParameterSymbol(m.Parameters[0]) is { } firstP &&
                            firstP.Syntax?.Declarator.IsReceiver == true)
                        {
                            var rk = firstP.Syntax.Declarator.ReceiverKind;
                            if (rk is not ReceiverKind.Value && rk is not ReceiverKind.None)
                            {
                                if (!IsExpressionLValue(access.Expression, targetType))
                                {
                                    context.Diagnostics.ReportInvalidReceiverForByRefThis(
                                        access.Expression.GetSpan() ?? default,
                                        m.Name.Text,
                                        rk.ToString(),
                                        access.Expression.GetSource());
                                    context.SetExpressionType(call, TypeRef.Error);
                                    return TypeRef.Error;
                                }
                            }
                        }
                        bool hasReceiverParam = m.Parameters.Count > 0 &&
                            context.GetParameterSymbol(m.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;
                        var mHandle = FindHandle(m);
                        context.ResolvedTree.AddReference(access, mHandle);
                        context.ResolvedTree.AddReference(call, mHandle);
                        RecordCallableIntrinsicInvokeReference(call, hasReceiverParam ? KnownIntrinsics.Method : KnownIntrinsics.Function);
                        context.SetExpressionType(call, m.ReturnType);
                        return m.ReturnType;
                    }
                    else
                    {
                        context.Diagnostics.ReportMemberNotFound(
                            access.Identifier.Span,
                            access.Identifier.Value,
                            targetType.ToQualifiedString(context),
                            labelTypeName: targetType.ToLabelString(context, scope),
                            source: access.GetSource());
                        context.SetExpressionType(call, TypeRef.Error);
                        return TypeRef.Error;
                    }
                }
                else if (call.Callee is LiteralExpression litCallee)
                {
                    var argTypes = new List<TypeRef>(call.Arguments.Count);
                    foreach (var arg in call.Arguments)
                        argTypes.Add(ResolveExpression(arg, scope, containingFunction));

                    FunctionSymbol? cand1 = null;
                    if (targetType.Handle is { } targetH && context.GetTypeSymbol(targetH) is { } targetTypeSym)
                    {
                        var litKind = litCallee.Literal.Kind is TokenKind.Float ? CompileTimeLiteralKind.Float :
                                      litCallee.Literal.Kind is TokenKind.String ? CompileTimeLiteralKind.Str :
                                      litCallee.Literal.Kind is TokenKind.Char ? CompileTimeLiteralKind.Char : CompileTimeLiteralKind.Int;
                        var litOverloads = GetMatchingLiteralMethods(targetType, litKind);
                        if (litOverloads.Count > 1)
                        {
                            var overloadNames = string.Join(", ", litOverloads.Select(m => m.Name.Text));
                            context.Diagnostics.ReportAmbiguousLiteralConversion(
                                litCallee.GetSpan() ?? default,
                                targetType.ToQualifiedString(context),
                                overloadNames,
                                labelTypeName: targetType.ToLabelString(context, scope),
                                source: call.GetSource());
                            context.SetExpressionType(call, TypeRef.Error);
                            return TypeRef.Error;
                        }
                        if (litOverloads.Count == 1)
                        {
                            if (TryResolveCallableOperator(call, targetType, argTypes, scope, containingFunction, out var ret1) && targetType.IsAssignableFrom(ret1, context))
                            {
                                if (context.ResolvedTree.TryGetReference(call, out var mHandle) && context.GetFunctionSymbol(mHandle) is { } m1)
                                    cand1 = m1;
                            }
                        }
                    }

                    FunctionSymbol? cand2 = null;
                    var defaultType = CollapseLiteralToDefault(TypeRef.Literal(CompileTimeLiteralKind.Int, litCallee.Literal.Value));
                    if (TryResolveCallableOperator(call, defaultType, argTypes, scope, containingFunction, out var ret2) && targetType.IsAssignableFrom(ret2, context))
                    {
                        if (context.ResolvedTree.TryGetReference(call, out var mHandle2) && context.GetFunctionSymbol(mHandle2) is { } m2)
                            cand2 = m2;
                    }

                    if (cand1 != null && cand2 != null && cand1 != cand2)
                    {
                        var span = litCallee.GetSpan() ?? default;
                        context.Diagnostics.ReportAmbiguousLiteralConversion(span, targetType.ToQualifiedString(context), litCallee.Literal.Value, labelTypeName: targetType.ToLabelString(context, scope), source: call.GetSource());
                        context.SetExpressionType(call, TypeRef.Error);
                        return TypeRef.Error;
                    }

                    var chosenMethod = cand1 ?? cand2;
                    if (chosenMethod != null)
                    {
                        context.ResolvedTree.AddReference(call, FindHandle(chosenMethod));
                        context.SetExpressionType(call, chosenMethod.ReturnType);
                        return chosenMethod.ReturnType;
                    }

                    if (TryResolveCallableOperator(call, defaultType, argTypes, scope, containingFunction, out var defRet))
                    {
                        context.SetExpressionType(call, defRet);
                        return defRet;
                    }

                    context.Diagnostics.ReportTypeNotCallable(litCallee.GetSpan() ?? default, defaultType.ToQualifiedString(context), labelTypeName: defaultType.ToLabelString(context, scope), source: call.GetSource());
                    context.SetExpressionType(call, TypeRef.Error);
                    return TypeRef.Error;
                }

                if (context.GetExpressionType(call) is { IsLiteral: true } litCallType && !targetType.IsLiteral)
                {
                    return CollapseLiteralValueAtBoundary(call, litCallType, targetType, scope, allowDefaultUnconstrained);
                }

                return TypeRef.Unresolved;

            case ParenthesizedExpression paren:
                var res = CollapseExpression(paren.Expression, targetType, scope, containingFunction, allowDefaultUnconstrained, suppressUnboundedLiteralWarning);
                context.SetExpressionType(paren, res);
                return res;

            case CollectionExpression colExpr:
                return CollapseCollectionExpression(colExpr, targetType, scope, containingFunction, allowDefaultUnconstrained);

            case MatchExpression matchExpr:
                foreach (var arm in matchExpr.Arms)
                {
                    var armScope = context.GetSyntaxScope(arm, scope);
                    var armRes = CollapseExpression(arm.Expression, targetType, armScope, containingFunction, allowDefaultUnconstrained);
                    if (armRes.IsError)
                        return TypeRef.Error;
                }
                context.SetExpressionType(matchExpr, targetType);
                return targetType;

            case IfExpression ifExpr:
                {
                    Scope ifScope = ifExpr.Declaration is not null ? context.GetSyntaxScope(ifExpr, scope) : scope;
                    var thenRes = CollapseExpression(ifExpr.ThenExpression, targetType, ifScope, containingFunction, allowDefaultUnconstrained);
                    if (thenRes.IsError)
                        return TypeRef.Error;
                    if (ifExpr.ElseExpression is not null)
                    {
                        var elseRes = CollapseExpression(ifExpr.ElseExpression.Expression, targetType, ifScope, containingFunction, allowDefaultUnconstrained);
                        if (elseRes.IsError)
                            return TypeRef.Error;
                    }
                    context.SetExpressionType(ifExpr, targetType);
                    return targetType;
                }

            case ConstExpression constExpr:
                {
                    var innerType = context.GetExpressionType(constExpr.Body) ?? TypeRef.Unresolved;
                    if (innerType.IsError)
                        return TypeRef.Error;

                    if (innerType.IsLiteral && !targetType.IsLiteral)
                    {
                        var collapsed = CollapseLiteralValueAtBoundary(constExpr, innerType, targetType, scope, allowDefaultUnconstrained, recordLiteralMethod: true);
                        if (!collapsed.IsError && !collapsed.IsUnresolved)
                            return collapsed;
                    }

                    if (targetType.IsAssignableFrom(innerType, context))
                    {
                        context.SetExpressionType(constExpr, targetType);
                        return targetType;
                    }

                    return CollapseExpression(constExpr.Body, targetType, scope, containingFunction, allowDefaultUnconstrained) is { IsError: false }
                        ? RecordAndReturnCollapsed(constExpr, targetType)
                        : TypeRef.Error;
                }

            case BlockExpression blockExpr:
                {
                    var blockScope = context.GetSyntaxScope(blockExpr, scope);
                    if (blockExpr.FinalExpression is { } finalExpr)
                    {
                        var finRes = CollapseExpression(finalExpr, targetType, blockScope, containingFunction, allowDefaultUnconstrained);
                        if (finRes.IsError)
                            return TypeRef.Error;
                    }
                    context.SetExpressionType(blockExpr, targetType);
                    return targetType;
                }

            case TupleExpression tupExpr:
                if (targetType.SpecialType is TupleSemanticType tupSem &&
                    tupSem.Elements.Count == tupExpr.Arguments.Count)
                {
                    for (int i = 0; i < tupExpr.Arguments.Count; i++)
                    {
                        var elemRes = CollapseExpression(tupExpr.Arguments[i], tupSem.Elements[i].Type, scope, containingFunction, allowDefaultUnconstrained);
                        if (elemRes.IsError)
                            return TypeRef.Error;
                    }
                }
                context.SetExpressionType(tupExpr, targetType);
                return targetType;

            default:
                return targetType;
        }
    }

    /// <summary>
    /// Collapses each element of a <see cref="CollectionExpression"/> against the element type of an array or slice <paramref name="targetType"/>.
    /// </summary>
    /// <param name="colExpr">The collection expression syntax node.</param>
    /// <param name="targetType">The target array or slice type.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="allowDefaultUnconstrained">Whether unconstrained literals may collapse without a literal conversion method.</param>
    /// <returns>The collapsed <paramref name="targetType"/>, or <see cref="TypeRef.Error"/> if sizes or elements fail to match.</returns>
    private TypeRef CollapseCollectionExpression(
        CollectionExpression colExpr,
        TypeRef targetType,
        Scope scope,
        SymbolHandle containingFunction,
        bool allowDefaultUnconstrained)
    {
        if (TryFindCollectionTraitContract(targetType, OperatorKind.CollectionAdd, out var addTermTypes, out var resolvedAddMethod))
        {
            if (resolvedAddMethod != default)
                context.ResolvedTree.AddReference(colExpr, resolvedAddMethod);

            foreach (var item in colExpr.Expressions)
            {
                IReadOnlyList<Expression> terms = item is MultiTermExpression m ? [.. m.Terms] : [item];
                if (terms.Count != addTermTypes.Count)
                    return TypeRef.Error;
                for (int i = 0; i < terms.Count; i++)
                {
                    var collapsedTerm = CollapseExpression(terms[i], addTermTypes[i], scope, containingFunction, allowDefaultUnconstrained);
                    if (collapsedTerm.IsError)
                        return TypeRef.Error;
                }
            }

            context.SetExpressionType(colExpr, targetType);
            return targetType;
        }

        TypeRef? elemTarget = null;
        if (targetType.SpecialType is ArraySemanticType arrSem)
        {
            if (arrSem.Sizes.Count != 1 ||
                (arrSem.Sizes[0] is LiteralExpression szLit &&
                 long.TryParse(szLit.Literal.Value, out long arrLen) &&
                 arrLen != colExpr.Expressions.Count))
            {
                return TypeRef.Error;
            }
            elemTarget = arrSem.ElementType;
        }
        else if (targetType.SpecialType is SliceSemanticType slSem)
        {
            elemTarget = slSem.ElementType;
        }

        if (elemTarget is not { } itemTarget)
            return TypeRef.Error;

        foreach (var item in colExpr.Expressions)
        {
            if (item is MultiTermExpression mt && itemTarget.SpecialType is TupleSemanticType tupTarget)
            {
                if (mt.Terms.Count != tupTarget.Elements.Count)
                    return TypeRef.Error;
                for (int i = 0; i < mt.Terms.Count; i++)
                {
                    var collapsedTerm = CollapseExpression(mt.Terms[i], tupTarget.Elements[i].Type, scope, containingFunction, allowDefaultUnconstrained);
                    if (collapsedTerm.IsError)
                        return TypeRef.Error;
                }
                context.SetExpressionType(mt, itemTarget);
                continue;
            }

            var collapsedItem = CollapseExpression(item, itemTarget, scope, containingFunction, allowDefaultUnconstrained);
            if (collapsedItem.IsError)
                return TypeRef.Error;
        }

        context.SetExpressionType(colExpr, targetType);
        return targetType;
    }

    /// <summary>
    /// Searches for a binary operator implementation on the target type matching the specified operator kind.
    /// </summary>
    /// <param name="kind">The binary operator kind.</param>
    /// <param name="targetType">The concrete target type implementing the operator.</param>
    /// <param name="opMethod">The matching operator method symbol if found.</param>
    /// <param name="lhsType">The required left-hand parameter type.</param>
    /// <param name="rhsType">The required right-hand parameter type.</param>
    /// <returns><see langword="true"/> if a matching operator was found; otherwise <see langword="false"/>.</returns>
    private bool TryFindOperatorForTarget(
        OperatorKind kind,
        TypeRef targetType,
        out FunctionSymbol? opMethod,
        out TypeRef lhsType,
        out TypeRef rhsType)
    {
        opMethod = null;
        lhsType = TypeRef.Unresolved;
        rhsType = TypeRef.Unresolved;

        if (!context.DiscoveredOperators.TryGetOperators(kind, out var candidates))
            return false;

        if (targetType.Handle is not { } rawTargetHandle)
            return false;

        var targetHandle = context.UnwrapAlias(rawTargetHandle);
        var targetSym = (Symbol?)context.GetTypeSymbol(targetHandle) ?? context.GetSymbol(targetHandle);
        if (targetSym is null)
            return false;

        var scope = GetOwnedScope(targetSym);
        foreach (var candidate in candidates)
        {
            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            foreach (var sym in scope.Symbols.Values)
            {
                if (sym is FunctionSymbol method && method.Flags.HasFlag(FunctionFlags.TraitScoped))
                {
                    if (method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name))
                    {
                        if (method.Parameters.Count == 2)
                        {
                            var p0 = context.GetParameterSymbol(method.Parameters[0])?.Type ?? TypeRef.Unresolved;
                            var p1 = context.GetParameterSymbol(method.Parameters[1])?.Type ?? TypeRef.Unresolved;
                            opMethod = method;
                            lhsType = p0;
                            rhsType = p1;
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Searches for a unary operator implementation on the target type matching the specified operator kind.
    /// </summary>
    /// <param name="kind">The unary operator kind.</param>
    /// <param name="targetType">The concrete target type implementing the operator.</param>
    /// <param name="opMethod">The matching unary operator method symbol if found.</param>
    /// <param name="operandType">The required operand parameter type.</param>
    /// <returns><see langword="true"/> if a matching operator was found; otherwise <see langword="false"/>.</returns>
    private bool TryFindUnaryOperatorForTarget(
        OperatorKind kind,
        TypeRef targetType,
        out FunctionSymbol? opMethod,
        out TypeRef operandType)
    {
        opMethod = null;
        operandType = TypeRef.Unresolved;

        if (!context.DiscoveredOperators.TryGetOperators(kind, out var candidates))
            return false;

        if (targetType.Handle is not { } rawTargetHandle2)
            return false;

        var targetHandle2 = context.UnwrapAlias(rawTargetHandle2);
        var targetSym = (Symbol?)context.GetTypeSymbol(targetHandle2) ?? context.GetSymbol(targetHandle2);
        if (targetSym is null)
            return false;

        var scope = GetOwnedScope(targetSym);
        foreach (var candidate in candidates)
        {
            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            foreach (var sym in scope.Symbols.Values)
            {
                if (sym is FunctionSymbol method && method.Flags.HasFlag(FunctionFlags.TraitScoped))
                {
                    if (method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name))
                    {
                        if (method.Parameters.Count == 1)
                        {
                            var p0 = context.GetParameterSymbol(method.Parameters[0])?.Type ?? TypeRef.Unresolved;
                            opMethod = method;
                            operandType = p0;
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Attempts to find an implicit conversion operator (<see cref="OperatorKind.ImplicitCast"/>)
    /// converting from <paramref name="from"/> type to <paramref name="to"/> type.
    /// </summary>
    /// <param name="from">The source semantic type.</param>
    /// <param name="to">The destination semantic type.</param>
    /// <param name="castMethod">The matching implicit cast method if found.</param>
    /// <returns><see langword="true"/> if a matching implicit conversion was found; otherwise <see langword="false"/>.</returns>
    private bool TryResolveImplicitCast(TypeRef from, TypeRef to, out FunctionSymbol? castMethod) =>
        TryResolveCastOperator(OperatorKind.ImplicitCast, from, to, out _, out castMethod);

    private bool TryResolveImplicitCast(TypeRef from, TypeRef to, out SymbolHandle castMethodHandle, out FunctionSymbol? castMethod) =>
        TryResolveCastOperator(OperatorKind.ImplicitCast, from, to, out castMethodHandle, out castMethod);

    /// <summary>
    /// Checks whether <paramref name="source"/> is directly assignable to <paramref name="target"/> or convertible via an implicit cast operator,
    /// recording any matched implicit cast as a secondary reference on <paramref name="useSiteSyntax"/>.
    /// </summary>
    /// <param name="target">The destination semantic type.</param>
    /// <param name="source">The source semantic type.</param>
    /// <param name="useSiteSyntax">Optional syntax node at which to record the implicit cast reference.</param>
    /// <returns><see langword="true"/> if assignable or implicitly convertible; otherwise <see langword="false"/>.</returns>
    private bool IsAssignableOrImplicitCast(TypeRef target, TypeRef source, SyntaxNode? useSiteSyntax)
    {
        if (target.IsAssignableFrom(source, context))
            return true;

        if (TryResolveImplicitCast(source, target, out var castHandle, out var castMethod))
        {
            if (useSiteSyntax is not null && castMethod is not null)
            {
                context.ResolvedTree.AddSecondaryReference(useSiteSyntax, castHandle != default ? castHandle : FindHandle(castMethod));
                if (useSiteSyntax is Expression castExpr && HasWhenInitOnlyAttribute(castMethod))
                    context.ResolvedTree.MarkWhenInitOnlyCoercion(castExpr);
            }
            return true;
        }

        return false;
    }

    private bool HasWhenInitOnlyAttribute(FunctionSymbol method)
    {
        for (int i = 0; i < method.Attributes.Count; i++)
        {
            if (context.GetAttributeSymbol(method.Attributes[i]) is { } attrSym &&
                string.Equals(attrSym.Name.Text, KnownIntrinsics.WhenInitOnly, System.StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Searches for a user-defined conversion operator (<see cref="OperatorKind.ImplicitCast"/> or
    /// <see cref="OperatorKind.ExplicitCast"/>) converting <paramref name="from"/> to <paramref name="to"/>.
    /// </summary>
    private bool TryResolveCastOperator(OperatorKind kind, TypeRef from, TypeRef to, out FunctionSymbol? castMethod) =>
        TryResolveCastOperator(kind, from, to, out _, out castMethod);

    private bool TryResolveCastOperator(OperatorKind kind, TypeRef from, TypeRef to, out SymbolHandle castMethodHandle, out FunctionSymbol? castMethod)
    {
        if (TryResolveCastOperatorCore(kind, from, to, includePointeeOperands: false, out castMethodHandle, out castMethod))
            return true;

        var unwrapped = TypeRef.UnwrapDyn(from);
        if (unwrapped.SpecialType is AliasSemanticType alias)
            unwrapped = TypeRef.UnwrapDyn(alias.TargetType);

        if (unwrapped.SpecialType is ReferenceSemanticType rf)
        {
            // Retry with pointee type candidates while keeping the reference `from` for `this&` cast methods
            // (e.g., `Slice.ExplicitCast<T*>.Cast(this&)`, `Str.ExplicitCast<UInt8[]&>.Cast(this&)`).
            if (TryResolveCastOperatorCore(kind, unwrapped, to, includePointeeOperands: true, out castMethodHandle, out castMethod))
                return true;

            var derefAlias = TypeRef.Alias(rf.ElementType, isMutable: rf.IsMutable, lifetime: rf.Lifetime, isOut: rf.IsOut);
            if (TryResolveCastOperatorCore(kind, derefAlias, to, includePointeeOperands: true, out castMethodHandle, out castMethod))
                return true;
        }

        castMethodHandle = default;
        return false;
    }

    /// <summary>
    /// Core lookup for a user-defined cast operator (<see cref="OperatorKind.ImplicitCast"/> or <see cref="OperatorKind.ExplicitCast"/>)
    /// across the owned and extension conformance scopes of the source and destination operand types.
    /// </summary>
    private bool TryResolveCastOperatorCore(OperatorKind kind, TypeRef from, TypeRef to, bool includePointeeOperands, out SymbolHandle castMethodHandle, out FunctionSymbol? castMethod)
    {
        castMethodHandle = default;
        castMethod = null;

        bool canCache = !from.IsLiteral && !to.IsLiteral &&
                        !from.IsInferred && !to.IsInferred &&
                        !from.IsUnresolved && !to.IsUnresolved &&
                        !from.IsError && !to.IsError;
        var cacheKey = (kind, from, to, includePointeeOperands);
        if (canCache && castOperatorCache.TryGetValue(cacheKey, out var cached))
        {
            castMethodHandle = cached.Handle;
            castMethod = cached.Method;
            return cached.Found;
        }

        if (!context.DiscoveredOperators.TryGetOperators(kind, out var candidates))
        {
            if (canCache)
                castOperatorCache[cacheKey] = default;
            return false;
        }

        var operandEntries = new List<(SymbolHandle Handle, TypeRef OperandType)>(2);
        void TryAddOperand(TypeRef tr, bool unwrapRef)
        {
            while (tr.SpecialType is AliasSemanticType al)
                tr = al.TargetType;

            if (unwrapRef && tr.SpecialType is ReferenceSemanticType refType)
            {
                TryAddOperand(refType.ElementType, unwrapRef: false);
                return;
            }

            if (tr.Handle is { } h)
            {
                var unwrappedH = context.UnwrapAlias(h);
                for (int i = 0; i < operandEntries.Count; i++)
                {
                    if (operandEntries[i].Handle == unwrappedH)
                        return;
                }
                operandEntries.Add((unwrappedH, tr));
                return;
            }
            if (TryGetIntrinsicHandleForSemanticType(tr, out var mapped))
            {
                for (int i = 0; i < operandEntries.Count; i++)
                {
                    if (operandEntries[i].Handle == mapped)
                        return;
                }
                operandEntries.Add((mapped, tr));
            }
        }

        TryAddOperand(from, unwrapRef: includePointeeOperands);
        TryAddOperand(to, unwrapRef: false);

        // Pre-collect operand metadata and conformances once instead of repeating per cast candidate.
        var operandData = new List<(SymbolHandle Handle, SymbolHandle UnwrappedHandle, TypeRef OperandType, Symbol Sym, Scope OwnedScope, List<TraitConformance> Confs)>(operandEntries.Count);
        for (int oi = 0; oi < operandEntries.Count; oi++)
        {
            var (opHandle, operandType) = operandEntries[oi];
            var operandTypeSym = (Symbol?)context.GetTypeSymbol(opHandle) ?? context.GetSymbol(opHandle);
            if (operandTypeSym is null)
                continue;
            var unwrappedOp = context.UnwrapAlias(opHandle);
            var targetConfs = new List<TraitConformance>();
            context.CollectConformancesForTarget(unwrappedOp, targetConfs);
            operandData.Add((opHandle, unwrappedOp, operandType, operandTypeSym, GetOwnedScope(opHandle, operandTypeSym), targetConfs));
        }

        if (!castMethodNameSetInitialized)
        {
            castMethodNameSetInitialized = true;
            if (context.DiscoveredOperators.TryGetOperators(OperatorKind.ImplicitCast, out var impOps))
            {
                for (int i = 0; i < impOps.Count; i++)
                    if (context.GetFunctionSymbol(impOps[i].MethodHandle) is { } fn)
                        castMethodNameSet.Add(fn.Name);
            }
            if (context.DiscoveredOperators.TryGetOperators(OperatorKind.ExplicitCast, out var expOps))
            {
                for (int i = 0; i < expOps.Count; i++)
                    if (context.GetFunctionSymbol(expOps[i].MethodHandle) is { } fn)
                        castMethodNameSet.Add(fn.Name);
            }
        }

        for (int ci = 0; ci < candidates.Count; ci++)
        {
            var candidate = candidates[ci];
            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            var opMethod = context.GetFunctionSymbol(candidate.MethodHandle);

            for (int odi = 0; odi < operandData.Count; odi++)
            {
                var (opHandle, unwrappedOp, operandType, operandTypeSym, ownedScope, targetConfs) = operandData[odi];
                // Generic type parameter bounds (e.g. `where T : ImplicitCast<TResult>`).
                if (operandTypeSym is GenericParameterSymbol gpSym && gpSym.Constraints.Count > 0)
                {
                    var expandedConstraints = ExpandTraitConstraints(gpSym.Constraints, operandType);
                    for (int gci = 0; gci < expandedConstraints.Count; gci++)
                    {
                        var constraint = expandedConstraints[gci];
                        if (constraint.Handle is not { } cH || context.UnwrapAlias(cH) != candidate.TraitHandle)
                            continue;
                        if (opMethod is null || opMethod.Parameters.Count != 1)
                            continue;
                        var typeArgsGp = BuildTraitSubstitutionMap(ifaceSym, constraint);
                        var paramSymGp = context.GetParameterSymbol(opMethod.Parameters[0]);
                        var effParamGp = SubstituteTypeRef(paramSymGp?.Type ?? TypeRef.Unresolved, typeArgsGp);
                        var effRetGp = SubstituteTypeRef(opMethod.ReturnType, typeArgsGp);
                        if (MatchesCastParameter(effParamGp, from, paramSymGp, includePointeeOperands) &&
                            (to.Equals(effRetGp) || to.IsAssignableFrom(effRetGp, context)))
                        {
                            castMethodHandle = candidate.MethodHandle;
                            castMethod = opMethod;
                            if (canCache)
                                castOperatorCache[cacheKey] = (true, castMethodHandle, castMethod);
                            return true;
                        }
                    }
                }

                Dictionary<SymbolHandle, TypeRef>? typeArgs = BuildOperandGenericSubstitutions(from, to, operandTypeSym, opHandle, unwrapReferenceOperand: includePointeeOperands);

                var candidateScopes = new List<(Scope Scope, Dictionary<SymbolHandle, TypeRef>? TypeArgs, IReadOnlyList<SymbolHandle>? ExtGenericParams)>(1 + targetConfs.Count)
                {
                    (ownedScope, typeArgs, null),
                };
                for (int tci = 0; tci < targetConfs.Count; tci++)
                {
                    var conf = targetConfs[tci];
                    if (conf.TraitHandle != candidate.TraitHandle && !TypeRef.IsSubtypeOf(conf.TraitHandle, candidate.TraitHandle, context))
                        continue;
                    var rawCth = conf.TargetType.Handle ?? (conf.TargetType.SpecialType as GenericSemanticType)?.TargetHandle;
                    if (rawCth is { } cth && context.UnwrapAlias(cth) == unwrappedOp &&
                        context.GetSymbol(conf.OwnerHandle) is ExtensionSymbol ext)
                    {
                        Dictionary<SymbolHandle, TypeRef>? extTypeArgs = null;
                        if (ext.GenericParameters.Count > 0)
                        {
                            scratchExtSubs.Clear();
                            if (!TryUnifyExtensionTargetCore(context, ext.TargetTypeRef, operandType, ext.GenericParameters, scratchExtSubs))
                                continue;
                            extTypeArgs = new Dictionary<SymbolHandle, TypeRef>(scratchExtSubs);
                        }
                        candidateScopes.Add((ext.Scope, extTypeArgs, ext.GenericParameters.Count > 0 ? ext.GenericParameters : null));
                    }
                }

                for (int csi = 0; csi < candidateScopes.Count; csi++)
                {
                    var (scope, scopeTypeArgs, extGenericParams) = candidateScopes[csi];
                    var castMethods = GetIndexedCastMethods(scope);
                    for (int mi = 0; mi < castMethods.Count; mi++)
                    {
                        var (methodH, method) = castMethods[mi];
                        bool isTraitMatch = method.Flags.HasFlag(FunctionFlags.TraitScoped)
                            ? method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name)
                            : opMethod is not null && method.Name.MatchesName(opMethod.Name);
                        if (!isTraitMatch)
                            continue;

                        var paramSym = context.GetParameterSymbol(method.Parameters[0]);
                        var paramType = paramSym?.Type ?? TypeRef.Unresolved;
                        var effectiveParam = scopeTypeArgs is not null ? SubstituteTypeRef(paramType, scopeTypeArgs) : paramType;
                        var effectiveReturn = scopeTypeArgs is not null ? SubstituteTypeRef(method.ReturnType, scopeTypeArgs) : method.ReturnType;

                        bool paramMatches = MatchesCastParameter(effectiveParam, from, paramSym, includePointeeOperands);
                        if (!paramMatches)
                            continue;

                        bool returnMatches = to.Equals(effectiveReturn) || to.IsAssignableFrom(effectiveReturn, context);
                        if (extGenericParams is not null && scopeTypeArgs is not null)
                        {
                            var finalExtArgs = scopeTypeArgs;
                            if (!returnMatches && scopeTypeArgs.Count < extGenericParams.Count)
                            {
                                finalExtArgs = new Dictionary<SymbolHandle, TypeRef>(scopeTypeArgs);
                                if (TryUnifyExtensionTargetCore(context, method.ReturnType, to, extGenericParams, finalExtArgs))
                                {
                                    effectiveReturn = SubstituteTypeRef(method.ReturnType, finalExtArgs);
                                    returnMatches = to.Equals(effectiveReturn) || to.IsAssignableFrom(effectiveReturn, context);
                                }
                            }
                            if (returnMatches && !ValidateExtensionTargetConstraints(context, extGenericParams, finalExtArgs))
                                returnMatches = false;
                        }

                        if (returnMatches)
                        {
                            castMethodHandle = methodH;
                            castMethod = method;
                            if (canCache)
                                castOperatorCache[cacheKey] = (true, castMethodHandle, castMethod);
                            return true;
                        }
                    }
                }
            }
        }

        if (canCache)
            castOperatorCache[cacheKey] = default;
        return false;
    }

    private List<(SymbolHandle Handle, FunctionSymbol Method)> GetIndexedCastMethods(Scope scope)
    {
        if (castMethodsByScopeCache.TryGetValue(scope, out var cached))
            return cached;

        List<(SymbolHandle Handle, FunctionSymbol Method)>? list = null;
        foreach (var (methodH, sym) in scope.Symbols)
        {
            if (sym is not FunctionSymbol method || method.Parameters.Count != 1)
                continue;
            if (method.Flags.HasFlag(FunctionFlags.TraitScoped) || castMethodNameSet.Contains(method.Name))
                (list ??= []).Add((methodH, method));
        }

        list ??= [];
        castMethodsByScopeCache[scope] = list;
        return list;
    }

    /// <summary>
    /// Checks whether a cast method's receiver/parameter type <paramref name="effectiveParam"/> accepts <paramref name="from"/>,
    /// enforcing mutability on mutable receiver parameters and supporting intrinsic wrapper types.
    /// </summary>
    /// <param name="effectiveParam">The instantiated parameter type of the candidate cast method.</param>
    /// <param name="from">The actual source operand type.</param>
    /// <param name="paramSym">The parameter symbol, if available.</param>
    /// <param name="includePointeeOperands">Whether pointee unwrapping is enabled for reference operands.</param>
    /// <returns><see langword="true"/> if the source operand matches the cast parameter; otherwise <see langword="false"/>.</returns>
    private bool MatchesCastParameter(TypeRef effectiveParam, TypeRef from, ParameterSymbol? paramSym, bool includePointeeOperands)
    {
        var expectedSource = effectiveParam;
        if (paramSym?.IsReceiver == true)
        {
            if (expectedSource.SpecialType is ReferenceSemanticType recvRef)
            {
                if (recvRef.IsMutable && !IsOperandMutableForReceiver(from))
                    return false;
                expectedSource = recvRef.ElementType;
            }
            else if (expectedSource.SpecialType is AliasSemanticType recvAlias)
            {
                if (recvAlias.IsMutable && !IsOperandMutableForReceiver(from))
                    return false;
                expectedSource = recvAlias.TargetType;
            }
        }

        var actualSource = from;
        if (includePointeeOperands && actualSource.SpecialType is ReferenceSemanticType fromRef)
        {
            if (effectiveParam.SpecialType is ReferenceSemanticType expectedRef && expectedRef.IsMutable && !fromRef.IsMutable)
                return false;
            actualSource = fromRef.ElementType;
        }

        if (expectedSource.Equals(actualSource) ||
            expectedSource.IsAssignableFrom(actualSource, context) ||
            (expectedSource.SpecialType is AliasSemanticType { IsMutable: false } paramAlias &&
             paramAlias.TargetType.IsAssignableFrom(actualSource, context)))
        {
            return true;
        }

        return MatchesIntrinsicWrapperType(expectedSource, actualSource);
    }

    /// <summary>
    /// Checks whether an intrinsic generic type handle (such as <c>Optional&lt;T&gt;</c>, <c>Reference&lt;T&gt;</c>, or <c>Slice&lt;T&gt;</c>)
    /// matches a structural semantic wrapper type with a compatible element type.
    /// </summary>
    /// <param name="expectedSource">The expected generic intrinsic wrapper type.</param>
    /// <param name="actualSource">The actual structural semantic type.</param>
    /// <returns><see langword="true"/> if the wrapper kind and element type are compatible; otherwise <see langword="false"/>.</returns>
    private bool MatchesIntrinsicWrapperType(TypeRef expectedSource, TypeRef actualSource)
    {
        while (actualSource.SpecialType is AliasSemanticType al)
            actualSource = al.TargetType;

        if (expectedSource.Handle is not { } expH ||
            !TryGetIntrinsicHandleForSemanticType(actualSource, out var actualIntrinsicH) ||
            context.UnwrapAlias(expH) != context.UnwrapAlias(actualIntrinsicH))
        {
            return false;
        }

        if (expectedSource.SpecialType is GenericSemanticType expGen && expGen.TypeArguments.Count >= 1)
        {
            return actualSource.SpecialType switch
            {
                ReferenceSemanticType r => expGen.TypeArguments[0].IsAssignableFrom(r.ElementType, context),
                PointerSemanticType p => expGen.TypeArguments[0].IsAssignableFrom(p.ElementType, context),
                SliceSemanticType s => expGen.TypeArguments[0].IsAssignableFrom(s.ElementType, context),
                ArraySemanticType a => expGen.TypeArguments[0].IsAssignableFrom(a.ElementType, context),
                OptionalSemanticType o => expGen.TypeArguments[0].IsAssignableFrom(o.ElementType, context),
                _ => true
            };
        }

        return true;
    }

    /// <summary>
    /// Maps a structural special type (optional, reference, pointer, array, slice, or tuple) to its discovered intrinsic type handle.
    /// </summary>
    /// <param name="tr">The semantic type reference.</param>
    /// <param name="handle">Receives the corresponding intrinsic symbol handle if discovered.</param>
    /// <returns><see langword="true"/> if a matching intrinsic handle was found; otherwise <see langword="false"/>.</returns>
    private bool TryGetIntrinsicHandleForSemanticType(TypeRef tr, out SymbolHandle handle)
    {
        handle = default;
        if (tr.SpecialType is OptionalSemanticType)
            return context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out handle);
        if (tr.SpecialType is ReferenceSemanticType r)
            return context.DiscoveredIntrinsics.TryGet(r.IsOut ? KnownIntrinsics.OutReference : (r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference), out handle);
        if (tr.SpecialType is ManagedReferenceSemanticType mr)
            return context.DiscoveredIntrinsics.TryGet(mr.IsOut ? KnownIntrinsics.ManagedOutReference : (mr.IsMutable ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference), out handle);
        if (tr.SpecialType is PointerSemanticType p)
            return context.DiscoveredIntrinsics.TryGet(p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer, out handle);
        if (tr.SpecialType is ArraySemanticType)
            return context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out handle);
        if (tr.SpecialType is SliceSemanticType)
            return context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out handle);
        if (tr.SpecialType is TupleSemanticType)
            return context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out handle);
        return false;
    }

    /// <summary>
    /// Builds a generic parameter substitution map for <paramref name="operandTypeSym"/> from either the <paramref name="from"/> or <paramref name="to"/> cast operand type.
    /// </summary>
    /// <param name="from">The cast source type.</param>
    /// <param name="to">The cast target type.</param>
    /// <param name="operandTypeSym">The type symbol whose generic parameters are being bound.</param>
    /// <param name="operandHandle">The unwrapped handle of <paramref name="operandTypeSym"/>.</param>
    /// <param name="unwrapReferenceOperand">Whether to unwrap a reference wrapper on <paramref name="from"/> when extracting generic arguments.</param>
    /// <returns>A substitution dictionary mapping generic parameter handles to type arguments, or <see langword="null"/> if none apply.</returns>
    private Dictionary<SymbolHandle, TypeRef>? BuildOperandGenericSubstitutions(
        TypeRef from,
        TypeRef to,
        Symbol operandTypeSym,
        SymbolHandle operandHandle,
        bool unwrapReferenceOperand)
    {
        IReadOnlyList<SymbolHandle> gps = operandTypeSym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };
        if (gps.Count == 0)
            return null;

        void TryPopulateFromTypeRef(TypeRef tr, bool unwrapRef, ref Dictionary<SymbolHandle, TypeRef>? subs)
        {
            while (tr.SpecialType is AliasSemanticType al)
                tr = al.TargetType;

            if (unwrapRef && tr.SpecialType is ReferenceSemanticType unwrappedRef)
                tr = unwrappedRef.ElementType;

            if (tr.SpecialType is OptionalSemanticType opt && gps.Count == 1)
                subs ??= new Dictionary<SymbolHandle, TypeRef> { [gps[0]] = opt.ElementType };
            else if (tr.SpecialType is ReferenceSemanticType r && gps.Count == 1)
                subs ??= new Dictionary<SymbolHandle, TypeRef> { [gps[0]] = r.ElementType };
            else if (tr.SpecialType is PointerSemanticType p && gps.Count == 1)
                subs ??= new Dictionary<SymbolHandle, TypeRef> { [gps[0]] = p.ElementType };
            else if (tr.SpecialType is SliceSemanticType s && gps.Count >= 1)
                subs ??= new Dictionary<SymbolHandle, TypeRef> { [gps[0]] = s.ElementType };
            else if (tr.SpecialType is ArraySemanticType a && gps.Count >= 1)
                subs ??= new Dictionary<SymbolHandle, TypeRef> { [gps[0]] = a.ElementType };
            else if (tr.SpecialType is GenericSemanticType gst && context.UnwrapAlias(gst.TargetHandle) == context.UnwrapAlias(operandHandle) && gst.TypeArguments.Count == gps.Count)
            {
                subs ??= new Dictionary<SymbolHandle, TypeRef>(gps.Count);
                for (int i = 0; i < gps.Count; i++)
                    subs[gps[i]] = gst.TypeArguments[i];
            }
        }

        Dictionary<SymbolHandle, TypeRef>? result = null;
        TryPopulateFromTypeRef(from, unwrapReferenceOperand, ref result);
        if (result is null)
            TryPopulateFromTypeRef(to, false, ref result);
        return result;
    }

    /// <summary>
    /// Searches for a publicly accessible member on the specified type by name,
    /// filtering out trait-scoped operator methods.
    /// </summary>
    /// <param name="targetType">The type to query.</param>
    /// <param name="memberName">The name of the member to find.</param>
    /// <returns>The matching symbol if found; otherwise <see langword="null"/>.</returns>
    private Symbol? LookupMemberOnType(TypeRef targetType, string memberName)
    {
        if (targetType.Handle is not { } rawHandle)
            return null;

        var handle = context.UnwrapAlias(rawHandle);
        var sym = (Symbol?)context.GetTypeSymbol(handle) ?? context.GetSymbol(handle);
        if (sym is not null)
        {
            var scope = GetOwnedScope(sym);
            var found = scope[new SymbolName(new SymbolPart(memberName))];
            var accessible = found.Where(cand => cand.Symbol is not FunctionSymbol m || !m.Flags.HasFlag(FunctionFlags.TraitScoped)).ToList();
            if (accessible.Count > 0)
                return accessible[0].Symbol;
        }

        return null;
    }

    /// <summary>
    /// Checks whether a literal expression syntax node is type-compatible with a destination target type.
    /// </summary>
    /// <param name="lit">The literal expression syntax node.</param>
    /// <param name="targetType">The destination type.</param>
    /// <returns><see langword="true"/> if compatible; otherwise <see langword="false"/>.</returns>
    private bool IsLiteralCompatibleWith(LiteralExpression lit, TypeRef targetType)
    {
        if (targetType.IsLiteral)
            return true;

        var literalKind = lit.Literal.Kind is TokenKind.Float ? CompileTimeLiteralKind.Float :
                          lit.Literal.Kind is TokenKind.String ? CompileTimeLiteralKind.Str :
                          lit.Literal.Kind is TokenKind.Char ? CompileTimeLiteralKind.Char : CompileTimeLiteralKind.Int;
        return GetMatchingLiteralMethods(targetType, literalKind).Count > 0;
    }

    /// <summary>
    /// Checks whether an uncollapsed compile-time literal semantic type is compatible with a destination target type.
    /// </summary>
    /// <param name="litType">The uncollapsed literal <see cref="TypeRef"/>.</param>
    /// <param name="targetType">The destination type.</param>
    /// <returns><see langword="true"/> if compatible; otherwise <see langword="false"/>.</returns>
    private bool IsLiteralCompatibleWith(TypeRef litType, TypeRef targetType)
    {
        if (targetType.IsLiteral)
            return true;

        if (litType.SpecialType is CompileTimeLiteralType lit)
            return GetMatchingLiteralMethods(targetType, lit.LiteralKind).Count > 0;

        if (litType.SpecialType is ArraySemanticType litArr && targetType.SpecialType is ArraySemanticType targArr)
            return litArr.Dimension == targArr.Dimension && IsLiteralCompatibleWith(litArr.ElementType, targArr.ElementType);

        if (litType.SpecialType is SliceSemanticType litSl && targetType.SpecialType is SliceSemanticType targSl)
            return litSl.Dimension == targSl.Dimension && IsLiteralCompatibleWith(litSl.ElementType, targSl.ElementType);

        if (litType.SpecialType is OptionalSemanticType litOpt && targetType.SpecialType is OptionalSemanticType targOpt)
            return IsLiteralCompatibleWith(litOpt.ElementType, targOpt.ElementType);

        if (litType.SpecialType is TupleSemanticType litTup && targetType.SpecialType is TupleSemanticType targTup &&
            litTup.Elements.Count == targTup.Elements.Count)
        {
            for (int i = 0; i < litTup.Elements.Count; i++)
            {
                if (!IsLiteralCompatibleWith(litTup.Elements[i].Type, targTup.Elements[i].Type))
                    return false;
            }
            return true;
        }

        return false;
    }

    /// <summary>Substitutes generic parameters in <paramref name="type"/> using <paramref name="typeArgs"/>.</summary>
    private static TypeRef SubstituteTypeRef(TypeRef type, Dictionary<SymbolHandle, TypeRef> typeArgs, ResolutionContext? context = null) =>
        type.Substitute(typeArgs, context: context);

    /// <summary>Returns the declared return type of <paramref name="containingFunction"/> if it is a function or method; otherwise <see langword="null"/>.</summary>
    private TypeRef? GetEnclosingFunctionReturnType(SymbolHandle containingFunction)
    {
        if (containingFunction != default)
        {
            var sym = context.GetSymbol(containingFunction);
            if (sym is FunctionSymbol fn) return fn.ReturnType;
            if (sym is FunctionSymbol m) return m.ReturnType;
        }
        return null;
    }

    /// <summary>
    /// Checks whether an integer literal (or negated integer literal) overflows the numeric range of <paramref name="targetType"/>
    /// and reports an overflow warning if out of bounds.
    /// </summary>
    /// <param name="expr">The literal or unary negation expression.</param>
    /// <param name="targetType">The concrete integer type into which the literal collapsed.</param>
    private void CheckLiteralRangeOverflow(Expression expr, TypeRef targetType)
    {
        if (targetType.Handle is not { } th)
            return;

        var unwrapped = context.UnwrapAlias(th);
        if (!context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var intKind))
            return;

        System.Numerics.BigInteger? val = null;
        string? text = null;
        TextSpan span = expr.GetSpan() ?? default;

        if (expr is LiteralExpression lit && lit.Literal.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
        {
            text = lit.Literal.ValueWithoutSuffix;
            if (System.Numerics.BigInteger.TryParse(text, out var bi))
                val = bi;
        }
        else if (expr is UnaryExpression u && u.OperatorToken.Kind is TokenKind.Minus &&
                 u.Operand is LiteralExpression uLit && uLit.Literal.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
        {
            text = "-" + uLit.Literal.ValueWithoutSuffix;
            if (System.Numerics.BigInteger.TryParse(uLit.Literal.ValueWithoutSuffix, out var bi))
                val = -bi;
        }

        if (val is { } bigInt && text is not null)
        {
            if (!FitsInIntegerType(bigInt, intKind, out var min, out var max))
            {
                context.Diagnostics.ReportLiteralOverflowWarning(
                    span,
                    text,
                    KnownIntrinsics.GetIntrinsicTypeName(intKind),
                    min,
                    max,
                    expr.GetSource());
            }
        }
    }

    private void CheckUnboundedLiteralParamOverflow(
        NamedExpression expr,
        SymbolHandle gpHandle,
        GenericParameterSymbol gp,
        TypeRef targetType)
    {
        if (targetType.Handle is not { } th)
            return;

        var unwrapped = context.UnwrapAlias(th);
        if (!context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var intKind))
            return;

        if (!TryGetIntegerTypeBounds(intKind, out var minVal, out var maxVal))
            return;

        System.Numerics.BigInteger? provenMin = null;
        System.Numerics.BigInteger? provenMax = null;

        void CollectBoundsFromConstraint(Expression c)
        {
            while (c is ParenthesizedExpression p) c = p.Expression;
            if (c is BinaryExpression conj && conj.OperatorToken.Kind is TokenKind.AmpersandAmpersand)
            {
                CollectBoundsFromConstraint(conj.LeftExpression);
                CollectBoundsFromConstraint(conj.RightExpression);
                return;
            }
            if (c is not BinaryExpression bin)
                return;

            bool lhsIsGp = bin.LeftExpression is NamedExpression lName &&
                           context.ResolvedTree.TryGetReference(lName, out var lH) && lH == gpHandle;
            bool rhsIsGp = bin.RightExpression is NamedExpression rName &&
                           context.ResolvedTree.TryGetReference(rName, out var rH) && rH == gpHandle;
            if (lhsIsGp == rhsIsGp)
                return;

            Expression valExpr = lhsIsGp ? bin.RightExpression : bin.LeftExpression;
            var cv = Maho.Resolution.Passes.ConstantFoldingPass.Evaluate(valExpr, context);
            if (cv.Kind != ConstantValueKind.Int)
                cv = Maho.Resolution.Passes.ConstantFoldingPass.EvaluateWithoutTypes(valExpr, gp.EnclosingScope, context);
            if (cv.Kind != ConstantValueKind.Int)
                return;

            System.Numerics.BigInteger bound = cv.AsInt;
            TokenKind op = bin.OperatorToken.Kind;
            if (!lhsIsGp)
            {
                op = op switch
                {
                    TokenKind.LessThanSign => TokenKind.GreaterThanSign,
                    TokenKind.LessThanEquals => TokenKind.GreaterThanEquals,
                    TokenKind.GreaterThanSign => TokenKind.LessThanSign,
                    TokenKind.GreaterThanEquals => TokenKind.LessThanEquals,
                    _ => op
                };
            }

            switch (op)
            {
                case TokenKind.GreaterThanEquals:
                    provenMin = provenMin is { } pm ? System.Numerics.BigInteger.Max(pm, bound) : bound;
                    break;
                case TokenKind.GreaterThanSign:
                    provenMin = provenMin is { } pm2 ? System.Numerics.BigInteger.Max(pm2, bound + 1) : bound + 1;
                    break;
                case TokenKind.LessThanEquals:
                    provenMax = provenMax is { } px ? System.Numerics.BigInteger.Min(px, bound) : bound;
                    break;
                case TokenKind.LessThanSign:
                    provenMax = provenMax is { } px2 ? System.Numerics.BigInteger.Min(px2, bound - 1) : bound - 1;
                    break;
                case TokenKind.EqualsEquals:
                    provenMin = provenMin is { } pm3 ? System.Numerics.BigInteger.Max(pm3, bound) : bound;
                    provenMax = provenMax is { } px3 ? System.Numerics.BigInteger.Min(px3, bound) : bound;
                    break;
            }
        }

        var ownerH = FindHandle(gp.GenericSymbol);
        if (ownerH != default)
        {
            foreach (var c in context.GetGenericValueConstraints(ownerH))
                CollectBoundsFromConstraint(c);
        }

        bool lowerOk = provenMin is { } lo && lo >= minVal;
        bool upperOk = provenMax is { } hi && hi <= maxVal;
        if (!lowerOk || !upperOk)
        {
            context.Diagnostics.ReportUnboundedLiteralParamWarning(
                expr.GetSpan() ?? default,
                gp.Name.Text,
                KnownIntrinsics.GetIntrinsicTypeName(intKind),
                minVal.ToString(),
                maxVal.ToString(),
                expr.GetSource());
        }
    }

    private static bool TryGetIntegerTypeBounds(IntrinsicTypeKind intKind, out System.Numerics.BigInteger min, out System.Numerics.BigInteger max)
    {
        switch (intKind)
        {
            case IntrinsicTypeKind.Int8: min = -128; max = 127; return true;
            case IntrinsicTypeKind.UInt8: min = 0; max = 255; return true;
            case IntrinsicTypeKind.Int16: min = -32768; max = 32767; return true;
            case IntrinsicTypeKind.UInt16: min = 0; max = 65535; return true;
            case IntrinsicTypeKind.Int32: min = int.MinValue; max = int.MaxValue; return true;
            case IntrinsicTypeKind.UInt32: min = 0; max = uint.MaxValue; return true;
            case IntrinsicTypeKind.Int64:
            case IntrinsicTypeKind.NInt: min = long.MinValue; max = long.MaxValue; return true;
            case IntrinsicTypeKind.UInt64:
            case IntrinsicTypeKind.NUInt: min = 0; max = ulong.MaxValue; return true;
            case IntrinsicTypeKind.Int128: min = System.Int128.MinValue; max = System.Int128.MaxValue; return true;
            case IntrinsicTypeKind.UInt128: min = 0; max = System.UInt128.MaxValue; return true;
            default: min = 0; max = 0; return false;
        }
    }

    /// <summary>
    /// Determines whether an arbitrary-precision integer value fits within the bounds of the given intrinsic integer type kind.
    /// </summary>
    /// <param name="val">The parsed integer literal value.</param>
    /// <param name="intKind">The intrinsic integer type kind.</param>
    /// <param name="min">Receives the minimum representable value as a string.</param>
    /// <param name="max">Receives the maximum representable value as a string.</param>
    /// <returns><see langword="true"/> if <paramref name="val"/> fits in the intrinsic type; otherwise <see langword="false"/>.</returns>
    private static bool FitsInIntegerType(System.Numerics.BigInteger val, IntrinsicTypeKind intKind, out string min, out string max)
    {
        switch (intKind)
        {
            case IntrinsicTypeKind.Int8:
                min = "-128"; max = "127";
                return val >= -128 && val <= 127;
            case IntrinsicTypeKind.UInt8:
                min = "0"; max = "255";
                return val >= 0 && val <= 255;
            case IntrinsicTypeKind.Int16:
                min = "-32768"; max = "32767";
                return val >= -32768 && val <= 32767;
            case IntrinsicTypeKind.UInt16:
                min = "0"; max = "65535";
                return val >= 0 && val <= 65535;
            case IntrinsicTypeKind.Int32:
                min = "-2147483648"; max = "2147483647";
                return val >= int.MinValue && val <= int.MaxValue;
            case IntrinsicTypeKind.UInt32:
                min = "0"; max = "4294967295";
                return val >= 0 && val <= uint.MaxValue;
            case IntrinsicTypeKind.Int64:
            case IntrinsicTypeKind.NInt:
                min = "-9223372036854775808"; max = "9223372036854775807";
                return val >= long.MinValue && val <= long.MaxValue;
            case IntrinsicTypeKind.UInt64:
            case IntrinsicTypeKind.NUInt:
                min = "0"; max = "18446744073709551615";
                return val >= 0 && val <= ulong.MaxValue;
            case IntrinsicTypeKind.Int128:
                min = System.Int128.MinValue.ToString(); max = System.Int128.MaxValue.ToString();
                return val >= (System.Numerics.BigInteger)System.Int128.MinValue && val <= (System.Numerics.BigInteger)System.Int128.MaxValue;
            case IntrinsicTypeKind.UInt128:
                min = "0"; max = System.UInt128.MaxValue.ToString();
                return val >= 0 && val <= (System.Numerics.BigInteger)System.UInt128.MaxValue;
            default:
                min = ""; max = "";
                return true;
        }
    }

    /// <summary>Records <paramref name="targetType"/> as the resolved type of <paramref name="expr"/> and returns it.</summary>
    private TypeRef RecordAndReturnCollapsed(Expression expr, TypeRef targetType)
    {
        context.SetExpressionType(expr, targetType);
        return targetType;
    }

    /// <summary>
    /// Collapses a non-literal-syntax expression whose semantic type is a compile-time literal (such as a call or <c>const</c> expression)
    /// into <paramref name="targetType"/> at an assignment or return boundary, reporting ambiguity if multiple literal conversions match.
    /// </summary>
    /// <param name="expr">The expression at the boundary.</param>
    /// <param name="litType">The uncollapsed compile-time literal type of <paramref name="expr"/>.</param>
    /// <param name="targetType">The target concrete type.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="allowDefaultUnconstrained">Whether to allow collapsing when no explicit literal conversion method exists.</param>
    /// <param name="recordLiteralMethod">Whether to record the resolved literal conversion method reference on <paramref name="expr"/>.</param>
    /// <returns>The collapsed <paramref name="targetType"/>, <see cref="TypeRef.Error"/> on ambiguity, or <see cref="TypeRef.Unresolved"/>.</returns>
    private TypeRef CollapseLiteralValueAtBoundary(
        Expression expr,
        TypeRef litType,
        TypeRef targetType,
        Scope scope,
        bool allowDefaultUnconstrained,
        bool recordLiteralMethod = false)
    {
        if (litType.SpecialType is not CompileTimeLiteralType lit)
            return TypeRef.Unresolved;

        var literalOverloads = GetMatchingLiteralMethods(targetType, lit.LiteralKind);
        if (literalOverloads.Count > 1)
        {
            var overloadNames = string.Join(", ", literalOverloads.Select(m => m.Name.Text));
            context.Diagnostics.ReportAmbiguousLiteralConversion(
                expr.GetSpan() ?? default,
                targetType.ToQualifiedString(context),
                overloadNames,
                labelTypeName: targetType.ToLabelString(context, scope),
                source: expr.GetSource());
            context.SetExpressionType(expr, TypeRef.Error);
            return TypeRef.Error;
        }

        if (literalOverloads.Count == 1)
        {
            if (recordLiteralMethod)
                context.ResolvedTree.AddReference(expr, FindHandle(literalOverloads[0]));
            context.SetExpressionType(expr, targetType);
            return targetType;
        }

        if (allowDefaultUnconstrained)
        {
            context.SetExpressionType(expr, targetType);
            return targetType;
        }

        return TypeRef.Unresolved;
    }
}
