using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution.Inference;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Resolves the semantic type of a function, method, or callable operator invocation.
    /// <para>
    /// Handles member access receivers, functions/methods bound in the resolution tree,
    /// and user-defined types implementing the <see cref="OperatorKind.Callable"/> operator trait.
    /// Emits <c>MH2009</c> if the callee expression is not callable.
    /// </para>
    /// </summary>
    /// <param name="call">The call expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved return type of the invocation, or <see cref="TypeRef.Error"/> on failure.</returns>
    private TypeRef ResolveCall(CallExpression call, Scope scope, SymbolHandle containingFunction)
    {
        // 1. If callee is member access on an uncollapsed literal receiver (e.g. 10.Abs() or 42.ToConstStr()),
        // resolve built-in const literal methods directly or return uncollapsed receiver type for retroactive propagation.
        MemberAccessExpression? preResolvedLiteralCheckAccess = null;
        if (call.Callee is MemberAccessExpression access && access.Expression is not ExtensionQualifiedExpression)
        {
            bool addedRecv = memberAccessReceivers.Add(access.Expression);
            TypeRef recvType;
            try
            {
                recvType = ResolveExpression(access.Expression, scope, containingFunction);
            }
            finally
            {
                if (addedRecv)
                    memberAccessReceivers.Remove(access.Expression);
            }
            if (inference.HasActiveState)
                recvType = inference.UnwrapLiteralTag(recvType);

            if (recvType.IsLiteral)
            {
                if (KnownIntrinsics.TryGetBuiltInConstLiteralMethodReturn(
                        recvType.AsLiteral!.LiteralKind,
                        access.Identifier.AsSpan(),
                        out var litRetKind))
                {
                    if (access.GenericArguments is { Count: > 0 } litGenArgs)
                    {
                        context.Diagnostics.ReportGenericArityMismatch(
                            access.Identifier.Span,
                            access.Identifier.Value,
                            0,
                            litGenArgs.Count,
                            access.GetSource());
                    }

                    foreach (var arg in call.Arguments)
                        ResolveExpression(arg, scope, containingFunction);

                    if (call.Arguments.Count != 0)
                    {
                        context.Diagnostics.ReportArgumentCountMismatch(
                            call.GetSpan() ?? default,
                            expected: 0,
                            actual: call.Arguments.Count,
                            source: call.GetSource());
                    }

                    var retType = TypeRef.Literal(litRetKind, "");
                    context.SetExpressionType(access, TypeRef.Function(retType, []));
                    context.SetExpressionType(call, retType);
                    return retType;
                }

                return recvType;
            }

            preResolvedLiteralCheckAccess = access;
            preResolvedMemberReceivers[access] = recvType;
        }

        MemberAccessExpression? directMemberAccess = call.Callee as MemberAccessExpression;
        if (directMemberAccess is not null)
            directCallMemberAccesses.Add(directMemberAccess);
        directCallCallees.Add(call.Callee);
        activeCallForCallee[call.Callee] = call;

        TypeRef calleeType;
        try
        {
            calleeType = ResolveExpression(call.Callee, scope, containingFunction);
        }
        finally
        {
            if (preResolvedLiteralCheckAccess is not null)
                preResolvedMemberReceivers.Remove(preResolvedLiteralCheckAccess);
            activeCallForCallee.Remove(call.Callee);
            directCallCallees.Remove(call.Callee);
            if (directMemberAccess is not null)
                directCallMemberAccesses.Remove(directMemberAccess);
        }

        if (calleeType.IsLiteral)
        {
            if (expectedExpressionTypes.TryGetValue(call, out var expected) && !expected.IsLiteral && !expected.IsInferred)
            {
                return calleeType;
            }

            if (call.Callee is MemberAccessExpression litMemberAccess)
            {
                var defaultRecv = CollapseLiteralToDefault(calleeType);
                if (!defaultRecv.IsError && !defaultRecv.IsUnresolved && !defaultRecv.IsInferred)
                {
                    context.SetExpressionType(litMemberAccess.Expression, defaultRecv);
                    if (litMemberAccess.Expression is NamedExpression litNamed &&
                        context.ResolvedTree.TryGetReference(litNamed, out var litLocalH) &&
                        context.GetSymbol(litLocalH) is LocalVariableSymbol litLocalSym)
                    {
                        litLocalSym.Type = defaultRecv;
                    }
                    preResolvedMemberReceivers[litMemberAccess] = defaultRecv;
                    try { calleeType = ResolveMemberAccess(litMemberAccess, scope, containingFunction); }
                    finally { preResolvedMemberReceivers.Remove(litMemberAccess); }
                    if (calleeType.IsError)
                        return TypeRef.Error;
                }
            }
            else
            {
                calleeType = CollapseLiteralToDefault(calleeType);
            }
        }

        SymbolHandle calleeHandleEarly = default;
        Symbol? resolvedCalleeSym = context.ResolvedTree.TryGetReference(call.Callee, out calleeHandleEarly)
            ? context.GetSymbol(calleeHandleEarly)
            : null;

        if (calleeHandleEarly != default && context.DoesCallableUseManaged(calleeHandleEarly))
        {
            context.UsesManagedRuntime = true;
            if (containingFunction != default)
                context.MarkCallableUsesManaged(containingFunction);
            if (!context.Options.AllowManaged && !IsInsideManagedOwnerCallable(containingFunction))
            {
                context.Diagnostics.ReportManagedRuntimeDisabled(
                    call.Callee.GetSpan() ?? call.GetSpan() ?? default,
                    $"calling managed member '{resolvedCalleeSym?.Name.Text ?? "member"}'",
                    call.GetSource());
            }
        }

        bool hasExplicitReceiverParam = resolvedCalleeSym is FunctionSymbol mRecv &&
            !mRecv.Flags.HasFlag(FunctionFlags.Static) &&
            mRecv.Parameters.Count > 0 &&
            context.GetParameterSymbol(mRecv.Parameters[0])?.IsReceiver == true;

        bool isBoundMethodCall = hasExplicitReceiverParam &&
            ((call.Callee is MemberAccessExpression maCall && context.ResolvedTree.IsBoundMethodCall(maCall)) ||
             (call.Callee is NamedExpression && call.Callee is not MemberAccessExpression and not ScopeResolutionExpression));

        if (isBoundMethodCall &&
            call.Callee is not MemberAccessExpression &&
            resolvedCalleeSym is FunctionSymbol unqualifiedMethod &&
            context.GetParameterSymbol(unqualifiedMethod.Parameters[0]) is { IsReceiver: true } unqualifiedRecv &&
            IsMutableReceiverKind(unqualifiedRecv.ReceiverKind) &&
            !IsCurrentInstanceThisMutable(containingFunction))
        {
            context.Diagnostics.ReportCannotMutateImmutable(
                call.Callee.GetSpan() ?? default,
                $"receiver of '{unqualifiedMethod.Name.Text}'",
                $"method requires '{FormatReceiverKind(unqualifiedRecv.ReceiverKind)}'",
                call.GetSource());
            return TypeRef.Error;
        }

        bool isUnboundStaticTypeInstanceCall = hasExplicitReceiverParam &&
            !isBoundMethodCall &&
            (call.Callee is MemberAccessExpression ||
             call.Callee is ScopeResolutionExpression);

        if (isUnboundStaticTypeInstanceCall)
            context.ResolvedTree.MarkUnboundTypeMethodCall(call);

        bool hasExplicitTypeArgs = call.Callee is GenericNameExpression ||
            (call.Callee is ScopeResolutionExpression sr && sr.Member is GenericNameExpression) ||
            (call.Callee is MemberAccessExpression maGen && maGen.GenericArguments is { Count: > 0 });

        IReadOnlyList<SymbolHandle> callableGenericParams = hasExplicitTypeArgs
            ? []
            : resolvedCalleeSym switch
            {
                FunctionSymbol fs => fs.GenericParameters,
                _ => []
            };

        TypeRef effectiveReturnType = TypeRef.Unresolved;
        IReadOnlyList<TypeRef> effectiveParamTypes = [];
        List<TypeRef> argTypes;

        if (TryAsFunctionSemanticType(calleeType, out var fnType))
        {
            int recvSkip = (isBoundMethodCall || (fnType.IsMethod && !isUnboundStaticTypeInstanceCall)) && fnType.ParameterTypes.Count > 0 ? 1 : 0;
            effectiveReturnType = fnType.ReturnType;
            effectiveParamTypes = SliceFrom(fnType.ParameterTypes, recvSkip);

            if (callableGenericParams.Count > 0 && resolvedCalleeSym is not null)
            {
                argTypes = ResolveGenericCallArgumentsAndInstantiate(
                    call,
                    calleeHandleEarly,
                    resolvedCalleeSym,
                    callableGenericParams,
                    fnType,
                    recvSkip,
                    scope,
                    containingFunction,
                    ref effectiveReturnType,
                    ref effectiveParamTypes);
            }
            else
            {
                IReadOnlyList<SymbolHandle>? nonGenParams = resolvedCalleeSym switch
                {
                    FunctionSymbol fs => fs.Parameters,
                    _ => null
                };
                for (int i = 0; i < call.Arguments.Count && i < effectiveParamTypes.Count; i++)
                {
                    var expArgType = effectiveParamTypes[i];
                    var unwrappedExp = TypeRef.UnwrapDyn(expArgType);
                    if (unwrappedExp.SpecialType is AliasSemanticType { IsUnsafe: false, IsRValue: true } rAliasExp)
                    {
                        expArgType = rAliasExp.TargetType;
                    }
                    else if (nonGenParams is not null && i + recvSkip < nonGenParams.Count &&
                        context.GetParameterSymbol(nonGenParams[i + recvSkip]) is { IsRValueAlias: true } &&
                        unwrappedExp.SpecialType is ReferenceSemanticType rRefExp)
                    {
                        expArgType = rRefExp.ElementType;
                    }
                    expectedExpressionTypes[call.Arguments[i]] = expArgType;
                }

                argTypes = new List<TypeRef>(call.Arguments.Count);
                for (int i = 0; i < call.Arguments.Count; i++)
                    argTypes.Add(ResolveCallArgument(call, i, scope, containingFunction));
            }
        }
        else
        {
            if ((resolvedCalleeSym is null or not (FunctionSymbol)) &&
                TryGetCallableExpectedParameters(calleeType, out var callableExpParams))
            {
                for (int i = 0; i < call.Arguments.Count && i < callableExpParams.Count; i++)
                    expectedExpressionTypes[call.Arguments[i]] = callableExpParams[i];
            }

            argTypes = new List<TypeRef>(call.Arguments.Count);
            for (int i = 0; i < call.Arguments.Count; i++)
                argTypes.Add(ResolveCallArgument(call, i, scope, containingFunction));
        }
        preResolvedCallArgs.Remove(call);

        if (calleeType.IsError)
            return TypeRef.Error;
        if (calleeType.IsUnresolved)
            return calleeType;

        if (!context.DiscoveredOperators.TryGetOperators(OperatorKind.Callable, out _))
        {
            context.Diagnostics.ReportMissingIntrinsicForSyntax(call.Callee.GetSpan() ?? default, "invocation", KnownIntrinsics.OpCallable, call.GetSource());
            return TypeRef.Error;
        }

        // Function pointers, methods, static functions, bound method calls, and unbound Type.Method(&self, ...) calls
        if (TryAsFunctionSemanticType(calleeType, out var fnCallee))
        {
            bool isDirectMethodInvocation = isBoundMethodCall || isUnboundStaticTypeInstanceCall;
            string reqCallableIntrinsic = fnCallee.IsMethod && !isDirectMethodInvocation
                ? KnownIntrinsics.Method
                : KnownIntrinsics.Function;
            if (!context.DiscoveredIntrinsics.Contains(reqCallableIntrinsic))
            {
                context.Diagnostics.ReportMissingIntrinsicForSyntax(call.Callee.GetSpan() ?? default, fnCallee.IsMethod && !isDirectMethodInvocation ? "method call" : "function call", reqCallableIntrinsic, call.GetSource());
                return TypeRef.Error;
            }

            if (isUnboundStaticTypeInstanceCall && hasExplicitReceiverParam && call.Arguments.Count == 0)
            {
                var typeSymObj = resolvedCalleeSym is FunctionSymbol msOwner && msOwner.Parent is { } parentH
                    ? (Symbol?)context.GetTypeSymbol(parentH) ?? context.GetSymbol(parentH)
                    : null;
                string typeDisplay = typeSymObj?.Name.Text ?? (call.Callee is MemberAccessExpression maRecv
                    ? maRecv.Expression.ToString() ?? "Type"
                    : "Type");
                context.Diagnostics.ReportCannotAccessInstanceMemberOnType(
                    call.Callee is MemberAccessExpression maId ? maId.Identifier.Span : call.Callee.GetSpan() ?? default,
                    resolvedCalleeSym?.Name.Text ?? "Method",
                    typeDisplay,
                    call.GetSource());
                return TypeRef.Error;
            }

            string invokeIntrinsic = (fnCallee.IsMethod || isBoundMethodCall) && !isUnboundStaticTypeInstanceCall
                ? KnownIntrinsics.Method
                : KnownIntrinsics.Function;
            RecordCallableIntrinsicInvokeReference(call, invokeIntrinsic);
            IReadOnlyList<SymbolHandle>? calleeParamHandles = resolvedCalleeSym switch
            {
                FunctionSymbol fs => fs.Parameters,
                _ => null
            };
            int callRecvSkip = (isBoundMethodCall || (fnCallee.IsMethod && !isUnboundStaticTypeInstanceCall)) && fnCallee.ParameterTypes.Count > 0 ? 1 : 0;
            var callResult = TypeCheckFunctionTypeCall(call, effectiveParamTypes, effectiveReturnType, argTypes, scope, containingFunction, calleeParamHandles, callRecvSkip);
            if (resolvedCalleeSym is FunctionSymbol asyncCallee &&
                asyncCallee.Flags.HasFlag(FunctionFlags.Async) &&
                !callResult.IsError &&
                !callResult.IsUnresolved &&
                !TryExtractAsyncTraitTypeArg(callResult, IntrinsicTypeKind.Future, out _) &&
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Future, out var futureTraitH))
            {
                var futureTraitType = TypeRef.Generic(futureTraitH, context.GetSymbol(futureTraitH)?.Name.Text ?? "Future", [callResult]);
                callResult = TypeRef.Opaque(futureTraitType, calleeHandleEarly);
            }
            return callResult;
        }

        // Instances and closures invoking Callable / CallableMut / CallableOnce operators
        if (TryResolveCallableOperator(call, calleeType, argTypes, scope, containingFunction, out var callableReturn))
            return callableReturn;

        // Non-callable type error reporting: MH0611
        if (!calleeType.IsInferred)
        {
            context.Diagnostics.ReportTypeNotCallable(call.Callee.GetSpan() ?? default, calleeType.ToQualifiedString(context), labelTypeName: calleeType.ToLabelString(context, scope), source: call.GetSource());
            return TypeRef.Error;
        }

        return calleeType;
    }

    /// <summary>
    /// Infers omitted generic type and lifetime arguments for a call in two passes
    /// (non-lambda arguments first, then deferred lambdas), instantiates the callee,
    /// and updates <paramref name="effectiveReturnType"/> and <paramref name="effectiveParamTypes"/>.
    /// </summary>
    private List<TypeRef> ResolveGenericCallArgumentsAndInstantiate(
        CallExpression call,
        SymbolHandle calleeHandle,
        Symbol resolvedCalleeSym,
        IReadOnlyList<SymbolHandle> callableGenericParams,
        FunctionSemanticType fnType,
        int recvSkip,
        Scope scope,
        SymbolHandle containingFunction,
        ref TypeRef effectiveReturnType,
        ref IReadOnlyList<TypeRef> effectiveParamTypes)
    {
        var inferredSubs = new Dictionary<SymbolHandle, TypeRef>();
        FunctionSemanticType? rawFn = GetTypeFromSymbol(resolvedCalleeSym).SpecialType as FunctionSemanticType;
        if (rawFn is not null)
            UnifyTypeForCallInference(TypeRef.Function(rawFn.ReturnType, rawFn.ParameterTypes), TypeRef.Function(fnType.ReturnType, fnType.ParameterTypes), inferredSubs);

        if (recvSkip == 1 && rawFn is not null && rawFn.ParameterTypes.Count > 0)
        {
            TypeRef? actualReceiverType = GetActualReceiverTypeForLifetimeInference(call, containingFunction);
            if (actualReceiverType is { IsError: false, IsUnresolved: false } recvType)
                UnifyReceiverLifetimesForCallInference(rawFn.ParameterTypes[0], recvType, inferredSubs);
        }

        var argResults = new TypeRef[call.Arguments.Count];
        var isDeferred = new bool[call.Arguments.Count];

        for (int i = 0; i < call.Arguments.Count; i++)
            isDeferred[i] = IsDeferredCallableArgument(call.Arguments[i]);

        // Pass 1a: resolve non-lambda arguments first (without prematurely defaulting uncollapsed literals
        // that bind generic type parameters, so concrete arguments in later positions drive inference).
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (isDeferred[i])
                continue;

            var arg = call.Arguments[i];
            if (GetCallInferenceExpectedArgumentType(effectiveParamTypes, i, inferredSubs) is { } expArg)
                expectedExpressionTypes[arg] = expArg;

            argResults[i] = ResolveCallArgument(call, i, scope, containingFunction);
            if (i < effectiveParamTypes.Count &&
                !argResults[i].IsError &&
                !argResults[i].IsUnresolved &&
                !TryGetUncollapsedLiteralType(argResults[i], out _))
            {
                UnifyTypeForCallInference(effectiveParamTypes[i], argResults[i], inferredSubs);
            }
        }

        // Pass 1b: use expected return type to infer any remaining unbound parameters before collapsing literals.
        if (expectedExpressionTypes.TryGetValue(call, out var expectedRet) && !expectedRet.IsLiteral && !expectedRet.IsInferred)
            UnifyTypeForCallInference(effectiveReturnType, expectedRet, inferredSubs);

        // Pass 1c: collapse any uncollapsed literal arguments (and lazy literal-tagged `let` TypeVars)
        // against inferred types (or default if still unbound).
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (isDeferred[i] || i >= effectiveParamTypes.Count || !TryGetUncollapsedLiteralType(argResults[i], out var litArg))
                continue;

            var arg = call.Arguments[i];
            var curParam = SubstituteTypeRef(effectiveParamTypes[i], inferredSubs);
            if (curParam.Handle is { Kind: SymbolKind.GenericParameter } gpLit &&
                ContainsHandle(callableGenericParams, gpLit))
            {
                var defType = CollapseLiteralToDefault(litArg);
                if (argResults[i].IsTypeVar)
                    TryUnifyInference(argResults[i], defType, arg.GetSpan() ?? default, arg.GetSource(), scope);
                argResults[i] = defType;
                CollapseExpression(arg, defType, scope, containingFunction, allowDefaultUnconstrained: true);
            }
            else if (!curParam.IsError && !curParam.IsUnresolved && IsLiteralCompatibleWith(litArg, curParam))
            {
                if (argResults[i].IsTypeVar)
                    TryUnifyInference(argResults[i], curParam, arg.GetSpan() ?? default, arg.GetSource(), scope);
                argResults[i] = curParam;
                CollapseExpression(arg, curParam, scope, containingFunction, allowDefaultUnconstrained: false);
            }

            if (!argResults[i].IsError && !argResults[i].IsUnresolved)
                UnifyTypeForCallInference(effectiveParamTypes[i], argResults[i], inferredSubs);
        }

        // Pass 2: resolve lambdas and deferred arguments using expected callable signatures from Pass 1.
        for (int i = 0; i < call.Arguments.Count; i++)
        {
            if (!isDeferred[i])
                continue;

            var arg = call.Arguments[i];
            if (GetCallInferenceExpectedArgumentType(effectiveParamTypes, i, inferredSubs) is { } expArg)
                expectedExpressionTypes[arg] = expArg;

            argResults[i] = ResolveCallArgument(call, i, scope, containingFunction);
            if (i < effectiveParamTypes.Count && !argResults[i].IsError && !argResults[i].IsUnresolved)
                UnifyTypeForCallInference(effectiveParamTypes[i], argResults[i], inferredSubs);
        }

        // Pass 2b: infer remaining unbound generic parameters from trait bounds on already-bound parameters
        // (e.g., `BlockOn<F, T>(fut: F) where F : Future<T>` infers `T` from `F`'s `Future<...>` conformance).
        bool inferredFromBounds = true;
        while (inferredFromBounds)
        {
            inferredFromBounds = false;
            foreach (var srcGpH in callableGenericParams)
            {
                if (!inferredSubs.TryGetValue(srcGpH, out var boundArg) ||
                    boundArg.IsError || boundArg.IsUnresolved || boundArg.IsInferred)
                    continue;
                var srcGp = context.GetGenericParameterSymbol(srcGpH);
                if (srcGp is null || srcGp.Constraints.Count == 0)
                    continue;
                foreach (var constraint in srcGp.Constraints)
                {
                    if (constraint.Handle is not { } reqTraitH ||
                        constraint.SpecialType is not GenericSemanticType reqGen ||
                        reqGen.TypeArguments.Count == 0)
                        continue;
                    bool hasUnbound = false;
                    foreach (var ta in reqGen.TypeArguments)
                    {
                        if (ta.Handle is { Kind: SymbolKind.GenericParameter } taH &&
                            ContainsHandle(callableGenericParams, taH) &&
                            !inferredSubs.ContainsKey(taH))
                        {
                            hasUnbound = true;
                            break;
                        }
                    }
                    if (!hasUnbound)
                        continue;
                    if (TryFindImplementedTraitInstance(boundArg, context.UnwrapAlias(reqTraitH), out var matchedTrait))
                    {
                        int before = inferredSubs.Count;
                        UnifyTypeForCallInference(constraint, matchedTrait, inferredSubs);
                        if (inferredSubs.Count > before)
                            inferredFromBounds = true;
                    }
                }
            }
        }

        var inferredArgs = new List<TypeRef>(callableGenericParams.Count);
        bool reportedMissingGeneric = false;
        foreach (var gpH in callableGenericParams)
        {
            if (inferredSubs.TryGetValue(gpH, out var infT))
            {
                inferredArgs.Add(infT);
                continue;
            }

            if (context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.Lifetime })
            {
                var inferredLt = TypeRef.Lifetime(LifetimeRef.Inferred);
                inferredSubs[gpH] = inferredLt;
                inferredArgs.Add(inferredLt);
                continue;
            }

            if (context.GetGenericParameterSymbol(gpH) is { DefaultType: { IsResolved: true } def })
            {
                inferredSubs[gpH] = def;
                inferredArgs.Add(def);
                continue;
            }

            inferredArgs.Add(TypeRef.Unresolved);
            if (!reportedMissingGeneric && context.GetGenericParameterSymbol(gpH) is { } missingGp &&
                missingGp.Syntax?.DefaultType is null)
            {
                bool isLitParam = GetExpectedLiteralKindName(missingGp.ParameterKind) is not null;
                if (isLitParam)
                {
                    reportedMissingGeneric = true;
                    (Maho.Text.TextSpan? declSpan, Maho.Text.SourceText? declSource) = ResolutionContext.GetSymbolDeclarationLocation(resolvedCalleeSym);
                    context.Diagnostics.ReportMissingGenericArguments(
                        call.Callee.GetSpan() ?? call.GetSpan() ?? default,
                        resolvedCalleeSym.Name.Text,
                        missingGp.Name.Text,
                        isLiteralParam: true,
                        call.GetSource(),
                        declSpan,
                        declSource);
                }
            }
        }

        var instantiated = ValidateAndInstantiateGenericSymbol(
            calleeHandle,
            resolvedCalleeSym,
            [],
            inferredArgs,
            TypeRef.Function(fnType.ReturnType, fnType.ParameterTypes),
            scope,
            containingFunction,
            fallbackSyntax: call,
            outerSubst: inferredSubs);

        if (instantiated.SpecialType is FunctionSemanticType instFn)
        {
            effectiveReturnType = instFn.ReturnType;
            effectiveParamTypes = SliceFrom(instFn.ParameterTypes, recvSkip);
        }
        else if (inferredSubs.Count > 0)
        {
            effectiveReturnType = SubstituteTypeRef(effectiveReturnType, inferredSubs, context);
            var substituted = new TypeRef[effectiveParamTypes.Count];
            for (int i = 0; i < substituted.Length; i++)
                substituted[i] = SubstituteTypeRef(effectiveParamTypes[i], inferredSubs, context);
            effectiveParamTypes = substituted;
        }

        return [.. argResults];
    }

    private static IReadOnlyList<TypeRef> SliceFrom(IReadOnlyList<TypeRef> list, int skip)
    {
        if (skip == 0)
            return list;
        if (skip >= list.Count)
            return [];
        var sliced = new TypeRef[list.Count - skip];
        for (int i = 0; i < sliced.Length; i++)
            sliced[i] = list[i + skip];
        return sliced;
    }

    private static bool ContainsHandle(IReadOnlyList<SymbolHandle> list, SymbolHandle target)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i] == target)
                return true;
        }
        return false;
    }

    /// <summary>Determines whether an argument expression is a lambda whose resolution should be deferred until Pass 2 of call inference.</summary>
    private static bool IsDeferredCallableArgument(Expression expr)
    {
        while (expr is ParenthesizedExpression or UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand })
        {
            expr = expr is ParenthesizedExpression p
                ? p.Expression
                : ((UnaryExpression)expr).Operand;
        }
        return expr is LambdaExpression;
    }

    /// <summary>Computes the expected parameter or <c>Callable</c>-constraint type for an argument during generic call inference.</summary>
    private TypeRef? GetCallInferenceExpectedArgumentType(
        IReadOnlyList<TypeRef> expectedParams,
        int index,
        Dictionary<SymbolHandle, TypeRef> subs)
    {
        if (index >= expectedParams.Count)
            return null;

        var effParam = subs.Count > 0 ? SubstituteTypeRef(expectedParams[index], subs) : expectedParams[index];
        if (TryExtractCallableExpectation(effParam, out _, out _))
            return effParam;

        bool wrapRef = false;
        bool wrapMut = false;
        LifetimeRef wrapLifetime = LifetimeRef.None;
        var unwrapped = UnwrapAliasAndDyn(effParam);
        if (unwrapped.SpecialType is ReferenceSemanticType rf)
        {
            wrapRef = true;
            wrapMut = rf.IsMutable;
            wrapLifetime = rf.Lifetime;
            unwrapped = UnwrapAliasAndDyn(rf.ElementType);
        }

        if (unwrapped.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            context.GetGenericParameterSymbol(gpH) is { } gp)
        {
            foreach (var constraint in gp.Constraints)
            {
                var effConstraint = subs.Count > 0 ? SubstituteTypeRef(constraint, subs) : constraint;
                if (TryExtractCallableExpectation(effConstraint, out _, out _))
                    return wrapRef ? TypeRef.Reference(effConstraint, wrapMut, lifetime: wrapLifetime) : effConstraint;
            }
        }

        return effParam;
    }

    /// <summary>Extracts expected parameter types from a callable <see cref="TypeRef"/> or from <c>Callable</c> constraints on a generic parameter.</summary>
    private bool TryGetCallableExpectedParameters(TypeRef calleeType, out IReadOnlyList<TypeRef> paramTypes)
    {
        if (TryExtractCallableExpectation(calleeType, out var extracted, out _) && extracted is not null)
        {
            paramTypes = extracted;
            return true;
        }

        var unwrapped = UnwrapAliasAndDyn(calleeType);
        if (unwrapped.SpecialType is ReferenceSemanticType or PointerSemanticType)
            unwrapped = UnwrapAliasAndDyn(unwrapped.SpecialType is ReferenceSemanticType r ? r.ElementType : ((PointerSemanticType)unwrapped.SpecialType!).ElementType);

        if (unwrapped.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            context.GetGenericParameterSymbol(gpH) is { } gp)
        {
            foreach (var constraint in gp.Constraints)
            {
                if (TryExtractCallableExpectation(constraint, out var cParams, out _) && cParams is not null)
                {
                    paramTypes = cParams;
                    return true;
                }
            }
        }

        paramTypes = [];
        return false;
    }

    /// <summary>Unifies a signature <paramref name="pattern"/> type against an <paramref name="actual"/> type to populate generic and lifetime substitutions.</summary>
    private void UnifyTypeForCallInference(TypeRef pattern, TypeRef actual, Dictionary<SymbolHandle, TypeRef> subs)
    {
        if (actual.IsError || actual.IsUnresolved || actual.IsLiteral || actual.IsInferred)
            return;

        pattern = TypeRef.UnwrapConformance(TypeRef.UnwrapDyn(pattern));
        var unwrappedActual = TypeRef.UnwrapConformance(TypeRef.UnwrapDyn(actual));

        if (pattern.Handle is { Kind: SymbolKind.GenericParameter } gpH)
        {
            if (unwrappedActual.Handle == gpH || actual.Handle == gpH)
                return;

            subs.TryAdd(gpH, actual);
            if (context.GetGenericParameterSymbol(gpH) is { } gp &&
                unwrappedActual.Handle is { } actH &&
                context.GetTypeSymbol(context.UnwrapAlias(actH)) is not null)
            {
                foreach (var constraint in gp.Constraints)
                {
                    if (constraint.Handle is not { } cH)
                        continue;
                    var reqIfaceH = context.UnwrapAlias(cH);
                    if (TryFindImplementedTraitInstance(unwrappedActual, reqIfaceH, out var effBt))
                        UnifyTypeForCallInference(constraint, effBt, subs);
                }
            }
            return;
        }

        if (pattern.SpecialType is ReferenceSemanticType pr && unwrappedActual.SpecialType is ReferenceSemanticType ar)
        {
            TryBindLifetimeForInference(pr.Lifetime, ar.Lifetime, subs);
            UnifyTypeForCallInference(pr.ElementType, ar.ElementType, subs);
        }
        else if (pattern.SpecialType is AliasSemanticType pal && !pal.IsUnsafe)
        {
            if (unwrappedActual.SpecialType is AliasSemanticType aal && !aal.IsUnsafe)
            {
                TryBindLifetimeForInference(pal.Lifetime, aal.Lifetime, subs);
                UnifyTypeForCallInference(pal.TargetType, aal.TargetType, subs);
            }
            else if (unwrappedActual.SpecialType is ReferenceSemanticType arAsAlias)
            {
                TryBindLifetimeForInference(pal.Lifetime, arAsAlias.Lifetime, subs);
                UnifyTypeForCallInference(pal.TargetType, arAsAlias.ElementType, subs);
            }
            else
            {
                UnifyTypeForCallInference(pal.TargetType, unwrappedActual, subs);
            }
        }
        else if (pattern.SpecialType is PointerSemanticType pp && unwrappedActual.SpecialType is PointerSemanticType ap)
        {
            UnifyTypeForCallInference(pp.ElementType, ap.ElementType, subs);
        }
        else if (pattern.SpecialType is OptionalSemanticType po && unwrappedActual.SpecialType is OptionalSemanticType ao)
        {
            UnifyTypeForCallInference(po.ElementType, ao.ElementType, subs);
        }
        else if (pattern.SpecialType is ArraySemanticType pa && unwrappedActual.SpecialType is ArraySemanticType aa)
        {
            UnifyTypeForCallInference(pa.ElementType, aa.ElementType, subs);
        }
        else if (pattern.SpecialType is SliceSemanticType ps && unwrappedActual.SpecialType is SliceSemanticType as_)
        {
            UnifyTypeForCallInference(ps.ElementType, as_.ElementType, subs);
        }
        else if (pattern.SpecialType is TupleSemanticType pt && unwrappedActual.SpecialType is TupleSemanticType at && pt.Elements.Count == at.Elements.Count)
        {
            for (int i = 0; i < pt.Elements.Count; i++)
                UnifyTypeForCallInference(pt.Elements[i].Type, at.Elements[i].Type, subs);
        }
        else if (pattern.SpecialType is FunctionSemanticType pf && unwrappedActual.SpecialType is FunctionSemanticType af && pf.ParameterTypes.Count == af.ParameterTypes.Count)
        {
            UnifyTypeForCallInference(pf.ReturnType, af.ReturnType, subs);
            for (int i = 0; i < pf.ParameterTypes.Count; i++)
                UnifyTypeForCallInference(pf.ParameterTypes[i], af.ParameterTypes[i], subs);
        }
        else if (pattern.SpecialType is GenericSemanticType pg)
        {
            if (unwrappedActual.SpecialType is GenericSemanticType ag &&
                context.UnwrapAlias(pg.TargetHandle) == context.UnwrapAlias(ag.TargetHandle) &&
                pg.TypeArguments.Count == ag.TypeArguments.Count)
            {
                for (int i = 0; i < pg.TypeArguments.Count; i++)
                    UnifyTypeForCallInference(pg.TypeArguments[i], ag.TypeArguments[i], subs);
            }
            else if (unwrappedActual.Handle is { } actH &&
                     context.GetTypeSymbol(context.UnwrapAlias(actH)) is { } actType)
            {
                var targetH = context.UnwrapAlias(pg.TargetHandle);
                foreach (var bt in actType.BaseTypes)
                {
                    if (bt.SpecialType is GenericSemanticType bg &&
                        context.UnwrapAlias(bg.TargetHandle) == targetH &&
                        bg.TypeArguments.Count == pg.TypeArguments.Count)
                    {
                        for (int i = 0; i < pg.TypeArguments.Count; i++)
                            UnifyTypeForCallInference(pg.TypeArguments[i], bg.TypeArguments[i], subs);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>Binds a generic lifetime parameter in <paramref name="subs"/> without introducing a self-mapping.</summary>
    private static void TryBindLifetimeForInference(LifetimeRef patternLifetime, LifetimeRef actualLifetime, Dictionary<SymbolHandle, TypeRef> subs)
    {
        if (patternLifetime.Kind != LifetimeKind.Param)
            return;
        if (actualLifetime.Kind is not (LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided))
            return;
        if (actualLifetime.Kind == LifetimeKind.Param && actualLifetime.ParameterHandle == patternLifetime.ParameterHandle)
            return;

        subs.TryAdd(patternLifetime.ParameterHandle, TypeRef.Lifetime(actualLifetime));
    }

    /// <summary>Retrieves the resolved receiver expression type for unifying receiver lifetimes on a bound method call.</summary>
    private TypeRef? GetActualReceiverTypeForLifetimeInference(CallExpression call, SymbolHandle containingFunction)
    {
        if (call.Callee is MemberAccessExpression maCall)
        {
            if (context.ResolvedTree.TryGetArrowTargetType(maCall, out var arrowTarget) &&
                TypeRef.UnwrapDyn(arrowTarget).SpecialType is ReferenceSemanticType { Lifetime.Kind: LifetimeKind.Static or LifetimeKind.Param }
                                                                or AliasSemanticType { Lifetime.Kind: LifetimeKind.Static or LifetimeKind.Param })
                return arrowTarget;
            if (context.GetExpressionType(maCall.Expression) is { } recvType)
                return recvType;
            return null;
        }

        if (call.Callee is NamedExpression &&
            context.GetFunctionSymbol(containingFunction) is { Parameters.Count: > 0 } enclosingMethod &&
            context.GetParameterSymbol(enclosingMethod.Parameters[0]) is { IsReceiver: true } recvParam)
        {
            return recvParam.Type;
        }

        return null;
    }

    /// <summary>Unifies lifetime parameters from a method's receiver signature against the actual receiver expression type.</summary>
    private static void UnifyReceiverLifetimesForCallInference(TypeRef pattern, TypeRef actual, Dictionary<SymbolHandle, TypeRef> subs)
    {
        if (actual.IsError || actual.IsUnresolved || actual.IsInferred)
            return;

        pattern = TypeRef.UnwrapConformance(TypeRef.UnwrapDyn(pattern));
        actual = TypeRef.UnwrapConformance(TypeRef.UnwrapDyn(actual));

        if (pattern.SpecialType is ReferenceSemanticType pr && actual.SpecialType is ReferenceSemanticType ar)
        {
            TryBindLifetimeForInference(pr.Lifetime, ar.Lifetime, subs);
            UnifyReceiverLifetimesForCallInference(pr.ElementType, ar.ElementType, subs);
        }
        else if (pattern.SpecialType is AliasSemanticType pal && actual.SpecialType is AliasSemanticType aal && !pal.IsUnsafe && !aal.IsUnsafe)
        {
            TryBindLifetimeForInference(pal.Lifetime, aal.Lifetime, subs);
            UnifyReceiverLifetimesForCallInference(pal.TargetType, aal.TargetType, subs);
        }
        else if (pattern.SpecialType is GenericSemanticType pg && actual.SpecialType is GenericSemanticType ag &&
                 pg.TypeArguments.Count == ag.TypeArguments.Count)
        {
            for (int i = 0; i < pg.TypeArguments.Count; i++)
                UnifyReceiverLifetimesForCallInference(pg.TypeArguments[i], ag.TypeArguments[i], subs);
        }
        else if (pattern.SpecialType is LifetimeSemanticType pl && actual.SpecialType is LifetimeSemanticType al)
        {
            TryBindLifetimeForInference(pl.Lifetime, al.Lifetime, subs);
        }
    }

    /// <summary>
    /// Attempts to resolve an invocation on an instance whose type implements <see cref="OperatorKind.Callable"/>,
    /// <see cref="OperatorKind.CallableMut"/>, or <see cref="OperatorKind.CallableOnce"/>.
    /// </summary>
    private bool TryResolveCallableOperator(
        CallExpression call,
        TypeRef calleeType,
        List<TypeRef> argTypes,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef result)
    {
        result = TypeRef.Unresolved;

        var unwrapped = UnwrapAliasAndDyn(calleeType);
        bool isSharedRefAccess = false;
        bool isMutRefAccess = false;
        if (unwrapped.SpecialType is ReferenceSemanticType refCallee)
        {
            isMutRefAccess = refCallee.IsMutable;
            isSharedRefAccess = !refCallee.IsMutable;
            unwrapped = UnwrapAliasAndDyn(refCallee.ElementType);
        }

        var typeHandle = unwrapped.Handle;
        if (typeHandle is null)
        {
            if (unwrapped.Kind == TypeRefKind.Array && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var hArr))
                typeHandle = hArr;
            else if (unwrapped.Kind == TypeRefKind.Slice && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var hSlice))
                typeHandle = hSlice;
            else if (unwrapped.Kind == TypeRefKind.Tuple && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var hTup))
                typeHandle = hTup;
            else if (unwrapped.Kind == TypeRefKind.Optional && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var hOpt))
                typeHandle = hOpt;
        }

        if (typeHandle is null)
            return false;

        var symHandle = context.UnwrapAlias(typeHandle.Value);
        var typeSym = (Symbol?)context.GetTypeSymbol(symHandle) ?? context.GetSymbol(symHandle);
        if (typeSym is null)
            return false;

        bool isCalleePlaceMutable = isMutRefAccess ||
            (!isSharedRefAccess && EvaluatePlaceWritability(call.Callee, calleeType, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: false));

        OperatorKind[] allowedKinds = isSharedRefAccess
            ? [OperatorKind.Callable]
            : isCalleePlaceMutable
                ? [OperatorKind.Callable, OperatorKind.CallableMut, OperatorKind.CallableOnce]
                : IsOwnedTemporaryExpression(call.Callee)
                    ? [OperatorKind.Callable, OperatorKind.CallableMut, OperatorKind.CallableOnce]
                    : [OperatorKind.Callable, OperatorKind.CallableOnce];

        // 1. Generic parameter constrained by Callable / CallableMut / CallableOnce (e.g., where F : CallableOnce<T>)
        if (typeSym is GenericParameterSymbol gpSym)
        {
            foreach (var kind in allowedKinds)
            {
                if (!context.DiscoveredOperators.TryGetOperators(kind, out var candidates))
                    continue;
                foreach (var candidate in candidates)
                {
                    var reqIfaceH = context.UnwrapAlias(candidate.TraitHandle);
                    foreach (var constraint in gpSym.Constraints)
                    {
                        if (constraint.Handle is { } cH &&
                            context.UnwrapAlias(cH) == reqIfaceH &&
                            TryExtractCallableExpectation(constraint, out var expParams, out var expRet) &&
                            expParams is not null &&
                            expRet is not null &&
                            TryMatchCallableArguments(call, expParams, subs: null, argTypes, scope, containingFunction))
                        {
                            context.ResolvedTree.AddReference(call, candidate.MethodHandle);
                            result = expRet.Value;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        // 2. Direct trait / dyn callable (e.g., dyn Callable<int32, int32>& or CallableMut<int32> mut&)
        if (typeSym is TypeSymbol { TypeKind: TypeKind.Trait })
        {
            foreach (var kind in allowedKinds)
            {
                if (!context.DiscoveredOperators.TryGetOperators(kind, out var candidates))
                    continue;
                foreach (var candidate in candidates)
                {
                    if (symHandle == context.UnwrapAlias(candidate.TraitHandle) &&
                        TryExtractCallableExpectation(unwrapped, out var expParams, out var expRet) &&
                        expParams is not null &&
                        expRet is not null &&
                        TryMatchCallableArguments(call, expParams, subs: null, argTypes, scope, containingFunction))
                    {
                        context.ResolvedTree.AddReference(call, candidate.MethodHandle);
                        result = expRet.Value;
                        return true;
                    }
                }
            }
        }

        // 3. Concrete functor / synthesized closure struct implementing Callable / CallableMut / CallableOnce
        Dictionary<SymbolHandle, TypeRef>? typeArgs = null;
        if (unwrapped.SpecialType is GenericSemanticType genSem && typeSym is TypeSymbol tsGen && tsGen.GenericParameters.Count == genSem.TypeArguments.Count)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef>(tsGen.GenericParameters.Count);
            for (int g = 0; g < tsGen.GenericParameters.Count; g++)
                typeArgs[tsGen.GenericParameters[g]] = genSem.TypeArguments[g];
        }
        else if (unwrapped.SpecialType is OptionalSemanticType optSem && typeSym is TypeSymbol ts1 && ts1.GenericParameters.Count >= 1)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts1.GenericParameters[0]] = optSem.ElementType };
        }
        else if (unwrapped.SpecialType is ArraySemanticType arrSem && typeSym is TypeSymbol ts2 && ts2.GenericParameters.Count >= 1)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts2.GenericParameters[0]] = arrSem.ElementType };
        }
        else if (unwrapped.SpecialType is SliceSemanticType sliceSem && typeSym is TypeSymbol ts3 && ts3.GenericParameters.Count >= 1)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts3.GenericParameters[0]] = sliceSem.ElementType };
        }

        IReadOnlyList<TypeRef> baseTypes = typeSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            _ => []
        };

        var typeScope = GetOwnedScope(typeSym);
        foreach (var kind in allowedKinds)
        {
            if (!context.DiscoveredOperators.TryGetOperators(kind, out var candidates))
                continue;

            foreach (var candidate in candidates)
            {
                var ifaceHandle = context.UnwrapAlias(candidate.TraitHandle);
                var ifaceSym = context.GetTypeSymbol(ifaceHandle);
                if (ifaceSym is null) continue;

                foreach (var sym in typeScope.Symbols.Values)
                {
                    if (sym is not FunctionSymbol method)
                        continue;

                    bool isCandidate = false;
                    if (method.Flags.HasFlag(FunctionFlags.TraitScoped))
                    {
                        if (method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name))
                            isCandidate = true;
                    }
                    else if (baseTypes.Any(b => b.Handle is { } bh && context.UnwrapAlias(bh) == ifaceHandle))
                    {
                        if (context.GetFunctionSymbol(candidate.MethodHandle) is { } opMethod &&
                            (method.Name.MatchesName(opMethod.Name) || method.Name.MatchesText("Invoke") || method.Name.MatchesText("Call")))
                        {
                            isCandidate = true;
                        }
                    }

                    if (!isCandidate)
                        continue;

                    int argumentStart = 0;
                    if (method.Parameters.Count > 0 &&
                        context.GetParameterSymbol(method.Parameters[0]) is { IsReceiver: true })
                    {
                        argumentStart = 1;
                    }

                    if (method.Parameters.Count - argumentStart != argTypes.Count)
                        continue;

                    var paramTypes = new List<TypeRef>(argTypes.Count);
                    for (int i = 0; i < argTypes.Count; i++)
                    {
                        var pType = context.GetParameterSymbol(method.Parameters[i + argumentStart])?.Type ?? TypeRef.Error;
                        paramTypes.Add(pType);
                    }

                    if (TryMatchCallableArguments(call, paramTypes, typeArgs, argTypes, scope, containingFunction))
                    {
                        context.ResolvedTree.AddReference(call, FindHandle(method));
                        var rawRet = method.ReturnType;
                        result = typeArgs is not null ? SubstituteTypeRef(rawRet, typeArgs) : rawRet;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Verifies that call arguments match <paramref name="expectedParamTypes"/> (including literals, assignability,
    /// and implicit casts), collapses literal arguments, and records pending cast references.
    /// </summary>
    private bool TryMatchCallableArguments(
        CallExpression call,
        IReadOnlyList<TypeRef> expectedParamTypes,
        Dictionary<SymbolHandle, TypeRef>? subs,
        List<TypeRef> argTypes,
        Scope scope,
        SymbolHandle containingFunction)
    {
        if (expectedParamTypes.Count != argTypes.Count)
            return false;

        List<(Expression Arg, FunctionSymbol CastMethod)>? pendingCasts = null;

        bool hasSnapshot = false;
        Inference.InferenceSnapshot snap = default;
        if (inference.HasActiveState)
        {
            snap = inference.Snapshot();
            hasSnapshot = true;
        }

        for (int i = 0; i < argTypes.Count; i++)
        {
            var effParam = subs is not null ? SubstituteTypeRef(expectedParamTypes[i], subs) : expectedParamTypes[i];
            if (Inference.InferenceContext.ContainsTypeVar(argTypes[i]) && !Inference.InferenceContext.ContainsTypeVar(effParam))
            {
                if (!inference.TryUnify(effParam, argTypes[i], context, IsLiteralCompatibleForUnify, out _))
                {
                    if (hasSnapshot) inference.Rollback(snap);
                    return false;
                }
                argTypes[i] = inference.ResolveShallow(argTypes[i]);
            }
            else if (argTypes[i].IsLiteral)
            {
                if (!IsLiteralCompatibleWith(argTypes[i], effParam))
                {
                    if (hasSnapshot) inference.Rollback(snap);
                    return false;
                }
            }
            else if (!effParam.IsAssignableFrom(argTypes[i], context))
            {
                if (TryResolveImplicitCast(argTypes[i], effParam, out var castMethod))
                {
                    if (castMethod is not null)
                    {
                        pendingCasts ??= [];
                        pendingCasts.Add((call.Arguments[i], castMethod));
                    }
                }
                else
                {
                    if (hasSnapshot) inference.Rollback(snap);
                    return false;
                }
            }
        }

        for (int i = 0; i < argTypes.Count; i++)
        {
            if (ContainsUncollapsedLiteral(argTypes[i]))
            {
                var effParam = subs is not null ? SubstituteTypeRef(expectedParamTypes[i], subs) : expectedParamTypes[i];
                var collapsed = CollapseExpression(call.Arguments[i], effParam, scope, containingFunction);
                if (collapsed.IsError)
                {
                    if (hasSnapshot) inference.Rollback(snap);
                    return false;
                }
                argTypes[i] = collapsed;
            }
        }

        if (hasSnapshot)
            inference.CommitSnapshot();

        if (pendingCasts is not null)
        {
            foreach (var (argExpr, castMethod) in pendingCasts)
                context.ResolvedTree.AddSecondaryReference(argExpr, FindHandle(castMethod));
        }

        return true;
    }

    /// <summary>
    /// Determines whether a parameter is declared with a variadic modifier (<c>...</c>).
    /// </summary>
    /// <param name="p">The parameter symbol to inspect.</param>
    /// <returns><see langword="true"/> if variadic; otherwise <see langword="false"/>.</returns>
    private static bool IsVariadicParameter(ParameterSymbol p) =>
        p.Syntax?.Declarator.Type is ModifiedType m && m.Modifier is VariadicTypeModifier;

    /// <summary>
    /// Determines whether a parameter has a default initial value expression.
    /// </summary>
    /// <param name="p">The parameter symbol to inspect.</param>
    /// <returns><see langword="true"/> if optional with a default value; otherwise <see langword="false"/>.</returns>
    private static bool HasDefaultValue(ParameterSymbol p) =>
        p.Syntax?.Initializer is not null;

    /// <summary>
    /// Type-checks call arguments against expected parameters, eagerly collapses unconstrained literal arguments,
    /// verifies argument counts, and checks assignability or implicit conversions.
    /// </summary>
    /// <param name="call">The call expression syntax node.</param>
    /// <param name="paramHandles">List of parameter symbol handles for the target function or method.</param>
    /// <param name="returnType">The declared return type of the callee.</param>
    /// <param name="argTypes">The evaluated argument types.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The return type of the validated call.</returns>
    private TypeRef TypeCheckCall(CallExpression call, IReadOnlyList<SymbolHandle> paramHandles, TypeRef returnType, List<TypeRef> argTypes, Scope scope, SymbolHandle containingFunction)
    {
        var expectedParams = new List<ParameterSymbol>();
        bool isVariadic = false;
        foreach (var ph in paramHandles)
        {
            if (context.GetParameterSymbol(ph) is { } param)
            {
                expectedParams.Add(param);
                if (IsVariadicParameter(param)) isVariadic = true;
            }
        }

        int requiredCount = expectedParams.Count(p => !IsVariadicParameter(p) && !HasDefaultValue(p));
        int maxCount = isVariadic ? int.MaxValue : expectedParams.Count;

        // Verify argument count within [requiredCount, maxCount]
        if (argTypes.Count < requiredCount || argTypes.Count > maxCount)
        {
            context.Diagnostics.ReportArgumentCountMismatch(
                call.GetSpan() ?? default,
                expectedParams.Count,
                argTypes.Count,
                call.GetSource());
        }

        // Verify argument types and eagerly collapse literal arguments
        for (int i = 0; i < argTypes.Count && i < expectedParams.Count; i++)
        {
            var param = expectedParams[i];
            var targetParamType = param.Type;
            var unwrappedParam = TypeRef.UnwrapDyn(param.Type);
            if (unwrappedParam.SpecialType is AliasSemanticType { IsUnsafe: false } aliasParam)
            {
                if (aliasParam.IsRValue)
                {
                    if (!IsRValueExpression(call.Arguments[i]))
                    {
                        context.Diagnostics.ReportRValueReferenceRequiresRValue(
                            call.Arguments[i].GetSpan() ?? default,
                            aliasParam.ToDisplayString(context),
                            call.GetSource());
                        continue;
                    }
                    targetParamType = aliasParam.TargetType;
                }
                else if (aliasParam.IsMutable &&
                         TypeRef.UnwrapDyn(argTypes[i]).SpecialType is not (ReferenceSemanticType or AliasSemanticType or ManagedReferenceSemanticType or PointerSemanticType) &&
                         !EvaluatePlaceWritability(call.Arguments[i], argTypes[i], scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: false))
                {
                    context.Diagnostics.ReportCannotMutateImmutable(
                        call.Arguments[i].GetSpan() ?? default,
                        "alias target",
                        "mutable alias requires a 'mut' target",
                        call.GetSource());
                    continue;
                }
            }
            else if (param.IsRValueAlias && unwrappedParam.SpecialType is ReferenceSemanticType rRef)
            {
                if (!IsRValueExpression(call.Arguments[i]))
                {
                    context.Diagnostics.ReportRValueReferenceRequiresRValue(
                        call.Arguments[i].GetSpan() ?? default,
                        $"&&{rRef.ElementType.ToDisplayString(context)}",
                        call.GetSource());
                    continue;
                }
                targetParamType = rRef.ElementType;
            }
            if (InferenceContext.ContainsTypeVar(argTypes[i]) && !InferenceContext.ContainsTypeVar(targetParamType))
            {
                if (!TryUnifyInference(targetParamType, argTypes[i], call.Arguments[i].GetSpan() ?? default, call.GetSource(), scope))
                    argTypes[i] = TypeRef.Error;
                else
                    argTypes[i] = inference.ResolveDeep(argTypes[i]);
            }
            else if (ContainsUncollapsedLiteral(argTypes[i]))
            {
                var collapsed = CollapseExpression(call.Arguments[i], targetParamType, scope, containingFunction);
                if (collapsed.IsError || !IsAssignableOrImplicitCast(targetParamType, collapsed, call.Arguments[i]))
                {
                    var displayArg = CollapseLiteralToDefault(argTypes[i]);
                    if (!displayArg.IsInferred && !displayArg.IsUnresolved && !displayArg.IsError)
                    {
                        argTypes[i] = displayArg;
                        CollapseExpression(call.Arguments[i], displayArg, scope, containingFunction, allowDefaultUnconstrained: true);
                    }
                    context.Diagnostics.ReportArgumentTypeMismatch(
                        call.Arguments[i].GetSpan() ?? default,
                        i + 1,
                        argTypes[i].ToQualifiedString(context),
                        targetParamType.ToQualifiedString(context),
                        argLabel: argTypes[i].ToLabelString(context, scope),
                        paramLabel: targetParamType.ToLabelString(context, scope),
                        source: call.GetSource());
                }
                else
                {
                    argTypes[i] = collapsed;
                }
            }
            else if (!IsAssignableOrImplicitCast(targetParamType, argTypes[i], call.Arguments[i]) &&
                !argTypes[i].IsError && !argTypes[i].IsUnresolved && !argTypes[i].IsInferred &&
                !targetParamType.IsError && !targetParamType.IsUnresolved && !targetParamType.IsInferred)
            {
                if (TypeRef.IsNonContiguousSplitBase(targetParamType, argTypes[i], context, out var splitBaseName))
                {
                    context.Diagnostics.ReportNonContiguousBaseConversion(
                        call.Arguments[i].GetSpan() ?? default,
                        splitBaseName!,
                        call.GetSource());
                }
                else
                {
                    context.Diagnostics.ReportArgumentTypeMismatch(
                        call.Arguments[i].GetSpan() ?? default,
                        i + 1,
                        argTypes[i].ToQualifiedString(context),
                        targetParamType.ToQualifiedString(context),
                        argLabel: argTypes[i].ToLabelString(context, scope),
                        paramLabel: targetParamType.ToLabelString(context, scope),
                        source: call.GetSource());
                }
            }
            else if (!argTypes[i].IsError && !argTypes[i].IsUnresolved && !argTypes[i].IsInferred &&
                     !targetParamType.IsError && !targetParamType.IsUnresolved && !targetParamType.IsInferred)
            {
                ValidateConformanceConversion(argTypes[i], targetParamType, call.Arguments[i], scope, containingFunction);
            }
        }

        return returnType;
    }

    /// <summary>Records a secondary reference on <paramref name="call"/> to the invocation method of the <c>Function</c> or <c>Method</c> intrinsic.</summary>
    private void RecordCallableIntrinsicInvokeReference(CallExpression call, string intrinsicTypeName)
    {
        if (!context.DiscoveredIntrinsics.TryGet(intrinsicTypeName, out var rawH))
            return;

        var typeSym = context.GetSymbol(context.UnwrapAlias(rawH));
        if (typeSym is null)
            return;

        var scope = GetOwnedScope(typeSym);
        FunctionSymbol? chosen = null;
        int bestPriority = int.MaxValue;

        foreach (var sym in scope.Symbols.Values)
        {
            if (sym is not FunctionSymbol method)
                continue;

            int priority = method.Flags.HasFlag(FunctionFlags.TraitScoped)
                ? method.ExplicitTraitName?.Last.Text switch
                {
                    "Callable" => 0,
                    "CallableMut" => 1,
                    "CallableOnce" => 2,
                    _ => int.MaxValue
                }
                : method.Name.Text is "Invoke" or "Call" ? 3 : int.MaxValue;

            if (priority < bestPriority)
            {
                bestPriority = priority;
                chosen = method;
                if (priority == 0)
                    break;
            }
        }

        if (chosen is not null)
            context.ResolvedTree.AddSecondaryReference(call, FindHandle(chosen));
    }

    /// <summary>Extracts a <see cref="FunctionSemanticType"/> from a function/method semantic type or a <c>Function</c> intrinsic instantiation.</summary>
    private bool TryAsFunctionSemanticType(TypeRef calleeType, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FunctionSemanticType? fnType)
    {
        calleeType = UnwrapAliasAndDyn(calleeType);
        if (calleeType.SpecialType is FunctionSemanticType direct)
        {
            fnType = direct;
            return true;
        }

        if (calleeType.SpecialType is GenericSemanticType gen &&
            gen.TypeArguments.Count >= 1 &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Function, out var fnH) &&
            context.UnwrapAlias(gen.TargetHandle) == fnH)
        {
            fnType = new FunctionSemanticType(gen.TypeArguments[0], gen.TypeArguments.Skip(1).ToList());
            return true;
        }

        fnType = null;
        return false;
    }

    /// <summary>
    /// Type-checks a call against resolved function or method parameter types, verifying argument count,
    /// collapsing literal arguments, and validating assignability, implicit casts, and conformance conversions.
    /// </summary>
    private TypeRef TypeCheckFunctionTypeCall(CallExpression call, IReadOnlyList<TypeRef> expectedParamTypes, TypeRef returnType, List<TypeRef> argTypes, Scope scope, SymbolHandle containingFunction, IReadOnlyList<SymbolHandle>? paramHandles = null, int recvSkip = 0)
    {
        if (argTypes.Count != expectedParamTypes.Count)
        {
            context.Diagnostics.ReportArgumentCountMismatch(
                call.GetSpan() ?? default,
                expectedParamTypes.Count,
                argTypes.Count,
                call.GetSource());
        }

        for (int i = 0; i < argTypes.Count && i < expectedParamTypes.Count; i++)
        {
            var expectedType = expectedParamTypes[i];
            var unwrappedExpected = TypeRef.UnwrapDyn(expectedType);
            if (unwrappedExpected.SpecialType is AliasSemanticType { IsUnsafe: false } aliasParam)
            {
                if (aliasParam.IsRValue)
                {
                    if (!IsRValueExpression(call.Arguments[i]))
                    {
                        context.Diagnostics.ReportRValueReferenceRequiresRValue(
                            call.Arguments[i].GetSpan() ?? default,
                            aliasParam.ToDisplayString(context),
                            call.GetSource());
                        continue;
                    }
                    expectedType = aliasParam.TargetType;
                }
                else if (aliasParam.IsMutable &&
                         TypeRef.UnwrapDyn(argTypes[i]).SpecialType is not (ReferenceSemanticType or AliasSemanticType or ManagedReferenceSemanticType or PointerSemanticType) &&
                         !EvaluatePlaceWritability(call.Arguments[i], argTypes[i], scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: false))
                {
                    context.Diagnostics.ReportCannotMutateImmutable(
                        call.Arguments[i].GetSpan() ?? default,
                        "alias target",
                        "mutable alias requires a 'mut' target",
                        call.GetSource());
                    continue;
                }
            }
            else if (paramHandles is not null && i + recvSkip < paramHandles.Count &&
                context.GetParameterSymbol(paramHandles[i + recvSkip]) is { IsRValueAlias: true } &&
                unwrappedExpected.SpecialType is ReferenceSemanticType rRefParam)
            {
                if (!IsRValueExpression(call.Arguments[i]))
                {
                    context.Diagnostics.ReportRValueReferenceRequiresRValue(
                        call.Arguments[i].GetSpan() ?? default,
                        $"&&{rRefParam.ElementType.ToDisplayString(context)}",
                        call.GetSource());
                    continue;
                }
                expectedType = rRefParam.ElementType;
            }
            if (InferenceContext.ContainsTypeVar(argTypes[i]) && !InferenceContext.ContainsTypeVar(expectedType))
            {
                if (!TryUnifyInference(expectedType, argTypes[i], call.Arguments[i].GetSpan() ?? default, call.GetSource(), scope))
                    argTypes[i] = TypeRef.Error;
                else
                    argTypes[i] = inference.ResolveDeep(argTypes[i]);
            }
            else if (ContainsUncollapsedLiteral(argTypes[i]))
            {
                var collapsed = CollapseExpression(call.Arguments[i], expectedType, scope, containingFunction);
                if (collapsed.IsError || !IsAssignableOrImplicitCast(expectedType, collapsed, call.Arguments[i]))
                {
                    var displayArg = CollapseLiteralToDefault(argTypes[i]);
                    if (!displayArg.IsInferred && !displayArg.IsUnresolved && !displayArg.IsError)
                    {
                        argTypes[i] = displayArg;
                        CollapseExpression(call.Arguments[i], displayArg, scope, containingFunction, allowDefaultUnconstrained: true);
                    }
                    context.Diagnostics.ReportArgumentTypeMismatch(
                        call.Arguments[i].GetSpan() ?? default,
                        i + 1,
                        argTypes[i].ToQualifiedString(context),
                        expectedType.ToQualifiedString(context),
                        argLabel: argTypes[i].ToLabelString(context, scope),
                        paramLabel: expectedType.ToLabelString(context, scope),
                        source: call.GetSource());
                }
                else
                {
                    argTypes[i] = collapsed;
                }
            }
            else if (!IsAssignableOrImplicitCast(expectedType, argTypes[i], call.Arguments[i]) &&
                !argTypes[i].IsError && !argTypes[i].IsUnresolved && !argTypes[i].IsInferred &&
                !expectedType.IsError && !expectedType.IsUnresolved && !expectedType.IsInferred)
            {
                if (TypeRef.IsNonContiguousSplitBase(expectedType, argTypes[i], context, out var splitBaseName))
                {
                    context.Diagnostics.ReportNonContiguousBaseConversion(
                        call.Arguments[i].GetSpan() ?? default,
                        splitBaseName!,
                        call.GetSource());
                }
                else
                {
                    context.Diagnostics.ReportArgumentTypeMismatch(
                        call.Arguments[i].GetSpan() ?? default,
                        i + 1,
                        argTypes[i].ToQualifiedString(context),
                        expectedType.ToQualifiedString(context),
                        argLabel: argTypes[i].ToLabelString(context, scope),
                        paramLabel: expectedType.ToLabelString(context, scope),
                        source: call.GetSource());
                }
            }
            else if (!argTypes[i].IsError && !argTypes[i].IsUnresolved && !argTypes[i].IsInferred &&
                     !expectedType.IsError && !expectedType.IsUnresolved && !expectedType.IsInferred)
            {
                ValidateConformanceConversion(argTypes[i], expectedType, call.Arguments[i], scope, containingFunction);
            }
        }

        return returnType;
    }

    private bool TryFindImplementedTraitInstance(TypeRef targetType, SymbolHandle reqTraitH, out TypeRef matchedTrait)
    {
        matchedTrait = TypeRef.Unresolved;
        var visited = new HashSet<SymbolHandle>();
        var queue = new Queue<TypeRef>();

        var unwrapped = TypeRef.UnwrapDyn(targetType);
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType or OpaqueSemanticType)
        {
            unwrapped = unwrapped.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                OpaqueSemanticType op => op.TargetTrait,
                _ => unwrapped
            };
        }
        queue.Enqueue(unwrapped);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur.Handle is not { } rawH)
                continue;
            var uH = context.UnwrapAlias(rawH);
            if (uH == reqTraitH && cur.SpecialType is GenericSemanticType)
            {
                matchedTrait = cur;
                return true;
            }
            if (!visited.Add(uH))
                continue;

            var sym = context.GetTypeSymbol(uH);
            if (sym is null)
                continue;

            Dictionary<SymbolHandle, TypeRef>? subst = null;
            if (cur.SpecialType is GenericSemanticType curGen &&
                sym.GenericParameters.Count == curGen.TypeArguments.Count)
            {
                subst = new Dictionary<SymbolHandle, TypeRef>(sym.GenericParameters.Count);
                for (int i = 0; i < sym.GenericParameters.Count; i++)
                    subst[sym.GenericParameters[i]] = curGen.TypeArguments[i];
            }

            foreach (var bt in sym.BaseTypes)
            {
                var effBt = subst is { Count: > 0 } ? bt.Substitute(subst, context: context) : bt;
                queue.Enqueue(effBt);
            }

            foreach (var conf in context.Conformances)
            {
                if (conf.OwnerHandle == uH && conf.TraitType.IsResolved)
                {
                    var effTrait = subst is { Count: > 0 } ? conf.TraitType.Substitute(subst, context: context) : conf.TraitType;
                    queue.Enqueue(effTrait);
                }
            }
        }

        return false;
    }
}
