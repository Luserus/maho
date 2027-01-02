using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Resolves an <c>if</c> conditional expression.
    /// <para>
    /// Validates condition expression (<c>MH2006</c> if not boolean).
    /// Maho enforces strict exact branch matching without implicit widening: both branches must evaluate
    /// to the exact same concrete type or compatible literal type, emitting <c>MH2011</c> if they diverge.
    /// </para>
    /// </summary>
    /// <param name="conditional">The if-expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The common branch type, <see cref="TypeRef.Void"/> (if no else branch), or <see cref="TypeRef.Error"/>.</returns>
    private TypeRef ResolveIf(IfExpression conditional, Scope scope, SymbolHandle containingFunction)
    {
        Scope ifScope = conditional.Declaration is not null ? context.GetSyntaxScope(conditional, scope) : scope;
        if (conditional.Declaration is not null)
            ResolveVariableDeclaration(conditional.Declaration, ifScope, containingFunction);

        var condType = ResolveExpression(conditional.Condition, ifScope, containingFunction);
        if (!IsBool(condType) && !condType.IsError && !condType.IsUnresolved)
        {
            context.Diagnostics.ReportConditionTypeMismatch(
                conditional.Condition.GetSpan() ?? default,
                condType.ToQualifiedString(context),
                actualLabel: condType.ToLabelString(context, ifScope),
                source: conditional.GetSource());
        }

        var thenScope = context.GetSyntaxScope(conditional.ThenExpression, ifScope);
        if (conditional.IsConst && !condType.IsError && !condType.IsUnresolved)
        {
            var condVal = Passes.ConstantFoldingPass.Evaluate(conditional.Condition, context);
            if (condVal.Kind == ConstantValueKind.Bool)
            {
                bool taken = condVal.AsBool;
                context.ResolvedTree.SetConstIfBranchDecision(conditional, taken);
                if (taken)
                {
                    var chosenThen = ResolveExpression(conditional.ThenExpression, thenScope, containingFunction);
                    return conditional.ElseExpression is null ? voidType : chosenThen;
                }
                if (conditional.ElseExpression is { } chosenElse)
                    return ResolveExpression(chosenElse.Expression, ifScope, containingFunction);
                return voidType;
            }
        }

        var thenType = ResolveExpression(conditional.ThenExpression, thenScope, containingFunction);
        if (conditional.ElseExpression is null)
        {
            CheckDiscardedMustUse(conditional.ThenExpression, thenType);
            return voidType;
        }

        var elseType = ResolveExpression(conditional.ElseExpression.Expression, ifScope, containingFunction);

        if (thenType.IsError || elseType.IsError)
            return TypeRef.Error;
        if (thenType.IsUnresolved || elseType.IsUnresolved)
            return TypeRef.Unresolved;

        // Strict exact matching:
        if (thenType.Equals(elseType))
            return thenType;

        if (thenType.IsLiteral && elseType.IsLiteral &&
            thenType.SpecialType is CompileTimeLiteralType l1 &&
            elseType.SpecialType is CompileTimeLiteralType l2 &&
            l1.LiteralKind == l2.LiteralKind)
        {
            return thenType;
        }

        if (thenType.IsLiteral && !elseType.IsLiteral && elseType.IsAssignableFrom(thenType, context))
        {
            CollapseExpression(conditional.ThenExpression, elseType, ifScope, containingFunction);
            return elseType;
        }

        if (!thenType.IsLiteral && elseType.IsLiteral && thenType.IsAssignableFrom(elseType, context))
        {
            CollapseExpression(conditional.ElseExpression.Expression, thenType, ifScope, containingFunction);
            return thenType;
        }

        // If the enclosing context expects a specific type (e.g. `-> TResult` on mixed-width `Min`/`Max`),
        // allow branches of distinct types when both implicitly convert (via `ImplicitCast<TResult>`) to it.
        if (expectedExpressionTypes.TryGetValue(conditional, out var expectedIfType) &&
            !expectedIfType.IsError && !expectedIfType.IsUnresolved && !expectedIfType.IsInferred &&
            IsAssignableOrImplicitCast(expectedIfType, thenType, conditional.ThenExpression) &&
            IsAssignableOrImplicitCast(expectedIfType, elseType, conditional.ElseExpression.Expression))
        {
            return expectedIfType;
        }

        // Branches mismatch! Do not widen to common base / Object!
        context.Diagnostics.ReportAmbiguousConditionalBranches(
            conditional.GetSpan() ?? default,
            thenType.ToQualifiedString(context),
            elseType.ToQualifiedString(context),
            thenLabel: thenType.ToLabelString(context, ifScope),
            elseLabel: elseType.ToLabelString(context, ifScope),
            source: conditional.GetSource());

        return TypeRef.Error;
    }

    /// <summary>
    /// Resolves a <c>while</c> loop expression and validates that its condition evaluates to a boolean (<c>MH2006</c>).
    /// </summary>
    /// <param name="loop">The while expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns><see cref="TypeRef.Void"/>.</returns>
    private TypeRef ResolveWhile(WhileExpression loop, Scope scope, SymbolHandle containingFunction)
    {
        Scope whileScope = loop.Declaration is not null ? context.GetSyntaxScope(loop, scope) : scope;
        if (loop.Declaration is not null)
            ResolveVariableDeclaration(loop.Declaration, whileScope, containingFunction);

        var condType = ResolveExpression(loop.Condition, whileScope, containingFunction);
        if (!IsBool(condType) && !condType.IsError && !condType.IsUnresolved)
        {
            context.Diagnostics.ReportConditionTypeMismatch(
                loop.Condition.GetSpan() ?? default,
                condType.ToQualifiedString(context),
                actualLabel: condType.ToLabelString(context, whileScope),
                source: loop.GetSource());
        }

        var bodyType = ResolveExpression(loop.Body, whileScope, containingFunction);
        CheckDiscardedMustUse(loop.Body, bodyType);
        return voidType;
    }

    /// <summary>
    /// Resolves a <c>try-catch-finally</c> expression: resolves the try block, checks catch clause
    /// type filters (ensuring they implement <see cref="KnownIntrinsics.Throwable"/> directly or via reference),
    /// scopes catch variables, and checks finally clause restrictions.
    /// </summary>
    private TypeRef ResolveTry(TryExpression tryExpr, Scope scope, SymbolHandle containingFunction)
    {
        var tryType = ResolveExpression(tryExpr.TryBlock, scope, containingFunction);
        var commonType = tryType;

        foreach (var catchClause in tryExpr.CatchClauses)
        {
            var catchScope = context.GetSyntaxScope(catchClause, scope);
            TypeRef? boundType = null;

            if (catchClause.Type is not null)
            {
                boundType = ResolveTypeSyntax(catchClause.Type, catchScope);
                if (!boundType.Value.IsError && !boundType.Value.IsUnresolved && !boundType.Value.IsSized(context))
                {
                    context.Diagnostics.ReportUnsizedTypeNotAllowed(
                        catchClause.Type.GetSpan() ?? default,
                        boundType.Value.ToDisplayString(context),
                        "as a catch variable",
                        catchClause.GetSource());
                }
                else
                {
                    ValidateCatchType(boundType.Value, catchClause.Type.GetSpan() ?? default, catchScope, catchClause.GetSource());
                }
            }

            if (catchClause.VariableIdentifier is { } varId && varId.Value != "_")
            {
                var varPart = context.GetScopedSymbolPart(varId);
                var symList = catchScope.GetLocalSymbols(varPart);
                if (symList.Count > 0 && symList[0].Symbol is LocalVariableSymbol local)
                {
                    local.Type = boundType ?? (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Throwable, out var th) ? TypeRef.Resolved(th) : TypeRef.Unresolved);
                }
            }

            currentCatchDepth++;
            try
            {
                var catchType = ResolveExpression(catchClause.Block, catchScope, containingFunction);
                if (commonType.IsNever(context))
                    commonType = catchType;
            }
            finally
            {
                currentCatchDepth--;
            }
        }

        if (tryExpr.FinallyClause is { } finallyClause)
        {
            inFinallyBlock = true;
            try
            {
                ResolveExpression(finallyClause.Block, scope, containingFunction);
            }
            finally
            {
                inFinallyBlock = false;
            }
        }

        return commonType;
    }

    /// <summary>
    /// Validates that a <c>catch</c> clause type (unwrapping references, aliases, <c>dyn</c>, and <c>Reference&lt;T&gt;</c>)
    /// is assignable to <see cref="KnownIntrinsics.Throwable"/>.
    /// </summary>
    /// <param name="catchType">The resolved catch clause type.</param>
    /// <param name="span">The source span used for diagnostic reporting.</param>
    /// <param name="scope">The lexical scope of the catch clause.</param>
    /// <param name="source">The source text containing the catch clause.</param>
    private void ValidateCatchType(TypeRef catchType, TextSpan span, Scope scope, SourceText? source)
    {
        if (catchType.Kind == TypeRefKind.Error)
            return;

        // Catch type can be:
        // 1. Concrete struct: must implement Throwable
        // 2. Reference / view: &T, mut &T, dyn &T, T&, dyn T&, Reference<T>, where T implements Throwable
        TypeRef pointee = catchType;
        bool changed = true;
        while (changed)
        {
            changed = false;
            if (pointee.SpecialType is ReferenceSemanticType r)
            {
                pointee = r.ElementType;
                changed = true;
            }
            else if (pointee.SpecialType is AliasSemanticType a)
            {
                pointee = a.TargetType;
                changed = true;
            }
            else if (pointee.SpecialType is DynSemanticType d)
            {
                pointee = d.TargetType;
                changed = true;
            }
            else if (pointee.SpecialType is GenericSemanticType gen &&
                     context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Reference, out var refH) &&
                     gen.TargetHandle == refH)
            {
                pointee = gen.TypeArguments.Count > 0 ? gen.TypeArguments[0] : TypeRef.Unresolved;
                changed = true;
            }
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Throwable, out var throwableHandle))
        {
            var throwableType = TypeRef.Resolved(throwableHandle);
            if (!throwableType.IsAssignableFrom(pointee, context))
            {
                context.Diagnostics.ReportTypeNotThrowable(
                    span,
                    catchType.ToQualifiedString(context),
                    catchType.ToLabelString(context, scope),
                    source);
            }
        }
    }

    /// <summary>
    /// Resolves a block expression: enters a block scope, resolves local statements sequentially,
    /// evaluates the final tail expression (if any), and triggers <see cref="CollapseRemainingLocals"/>
    /// for any local literals left unconstrained at the end of the block.
    /// </summary>
    /// <param name="block">The block expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The semantic type of the final expression, or <see cref="TypeRef.Void"/> if none.</returns>
    private TypeRef ResolveBlock(BlockExpression block, Scope scope, SymbolHandle containingFunction)
    {
        var blockScope = context.GetSyntaxScope(block, scope);
        var expectedReturn = GetFunctionReturnType(containingFunction);
        foreach (var local in block.Locals)
            ResolveLocal(local, blockScope, containingFunction, expectedReturn);

        TypeRef result = voidType;
        if (block.FinalExpression is { } finalExpr)
        {
            if (expectedExpressionTypes.TryGetValue(block, out var blockExpected))
                expectedExpressionTypes[finalExpr] = blockExpected;
            result = ResolveExpression(finalExpr, blockScope, containingFunction);
        }

        if (!inference.HasActiveState)
            CollapseRemainingLocals(blockScope, containingFunction);

        return result;
    }

    /// <summary>
    /// Resolves a lambda expression, performing bidirectional type inference against expected function/method types,
    /// tracking captured symbols (locals, parameters, 'this'), and validating block body return semantics.
    /// </summary>
    /// <param name="lambda">The lambda expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>A <see cref="TypeRef"/> representing a Function or Method type.</returns>
    private TypeRef ResolveLambda(LambdaExpression lambda, Scope scope, SymbolHandle containingFunction)
    {
        IReadOnlyList<TypeRef>? contextualParamTypes = null;
        TypeRef? contextualReturnType = null;

        if (expectedExpressionTypes.TryGetValue(lambda, out var expectedType))
            TryExtractCallableExpectation(expectedType, out contextualParamTypes, out contextualReturnType);

        var lambdaScope = context.GetSyntaxScope(lambda, scope);
        var paramTypes = new List<TypeRef>(lambda.Parameters.Count);

        for (int i = 0; i < lambda.Parameters.Count; i++)
        {
            var pSyntax = lambda.Parameters[i];
            TypeRef pType;

            var paramPart = ResolutionContext.GetSymbolName(pSyntax.Identifier).Last;
            bool isAliasParam = false;
            bool isRValueAliasParam = false;

            if (pSyntax.Type is not null)
            {
                var resolvedParamType = ResolveTypeSyntax(pSyntax.Type, scope, allowAlias: AliasAllowance.SafeOnly);
                (pType, isAliasParam, isRValueAliasParam) = ParameterSymbol.NormalizeAliasParameterTypeEx(resolvedParamType);
            }
            else if (contextualParamTypes is not null && i < contextualParamTypes.Count)
            {
                pType = contextualParamTypes[i];
            }
            else
            {
                var span = pSyntax.Identifier.GetSpan() ?? default;
                context.Diagnostics.ReportCannotInferLambdaParameterType(span, paramPart.Text, pSyntax.Identifier.GetSource());
                pType = TypeRef.Error;
            }

            paramTypes.Add(pType);
            var paramSymbol = lambdaScope[paramPart].Select(static e => e.Symbol).OfType<ParameterSymbol>().FirstOrDefault()
                ?? context.CreateParameterSymbol(lambdaScope, paramPart, containingFunction, null, out _);
            paramSymbol.Type = pType;
            paramSymbol.IsAlias = isAliasParam;
            paramSymbol.IsRValueAlias = isRValueAliasParam;
        }

        TypeRef? explicitReturnType = null;
        if (lambda.ReturnType is not null)
        {
            explicitReturnType = ResolveTypeSyntax(lambda.ReturnType, lambdaScope);
        }

        TypeRef targetReturnType = explicitReturnType ?? contextualReturnType ?? TypeRef.Inferred;

        var captures = new HashSet<Symbol>();
        lambdaCapturedSymbols.Push(captures);
        activeLambdaScopes.Push(lambdaScope);

        TypeRef resolvedReturnType = voidType;

        try
        {
            if (lambda.Body is BlockExpression block)
            {
                if (block.FinalExpression is not null)
                {
                    var span = block.FinalExpression.GetSpan() ?? block.CloseBrace.Span;
                    context.Diagnostics.ReportLambdaBlockBodyTrailingExpression(span, block.CloseBrace.Source);
                }

                var blockScope = context.GetSyntaxScope(block, lambdaScope);
                var lambdaReturnList = new List<TypeRef>();
                lambdaReturnTypes.Push(lambdaReturnList);

                try
                {
                    foreach (var local in block.Locals)
                    {
                        ResolveLocal(local, blockScope, containingFunction, targetReturnType);
                    }
                }
                finally
                {
                    lambdaReturnTypes.Pop();
                }

                CollapseRemainingLocals(blockScope, containingFunction);

                if (explicitReturnType is { } expRet)
                {
                    resolvedReturnType = expRet;
                }
                else if (contextualReturnType is { } ctxRet && !ctxRet.IsInferred && !ctxRet.IsUnresolved)
                {
                    resolvedReturnType = ctxRet;
                }
                else if (lambdaReturnList.Count > 0)
                {
                    resolvedReturnType = lambdaReturnList[0];
                }
                else
                {
                    resolvedReturnType = voidType;
                }
            }
            else
            {
                // Expression body
                if (!targetReturnType.IsInferred && !targetReturnType.IsUnresolved && !targetReturnType.IsError)
                {
                    expectedExpressionTypes[lambda.Body] = targetReturnType;
                }

                var bodyType = ResolveExpression(lambda.Body, lambdaScope, containingFunction);

                if (explicitReturnType is { } expRet)
                {
                    if (bodyType.IsError || bodyType.Kind == TypeRefKind.Error || expRet.IsError || expRet.Kind == TypeRefKind.Error)
                        return TypeRef.Error;

                    if (bodyType.IsLiteral)
                        bodyType = CollapseExpression(lambda.Body, expRet, lambdaScope, containingFunction);

                    if (!IsAssignableOrImplicitCast(expRet, bodyType, lambda.Body))
                    {
                        var span = lambda.Body.GetSpan() ?? lambda.EqualsGreaterThanToken.Span;
                        context.Diagnostics.ReportReturnTypeMismatch(
                            span,
                            bodyType.ToQualifiedString(context),
                            expRet.ToQualifiedString(context),
                            exprLabel: bodyType.ToLabelString(context, lambdaScope),
                            returnLabel: expRet.ToLabelString(context, lambdaScope),
                            source: lambda.EqualsGreaterThanToken.Source);
                    }
                    resolvedReturnType = expRet;
                }
                else if (contextualReturnType is { } ctxRet && !ctxRet.IsInferred && !ctxRet.IsUnresolved)
                {
                    if (bodyType.IsLiteral)
                        bodyType = CollapseExpression(lambda.Body, ctxRet, lambdaScope, containingFunction);

                    resolvedReturnType = ctxRet;
                }
                else
                {
                    resolvedReturnType = bodyType;
                }
            }
        }
        finally
        {
            activeLambdaScopes.Pop();
            lambdaCapturedSymbols.Pop();
        }

        var captureInfos = new List<ResolvedTree.LambdaCaptureInfo>(captures.Count);
        foreach (var cap in captures)
        {
            TypeRef capType = GetTypeFromSymbol(cap);
            bool isMove = IsSymbolMovedInLambda(lambda, cap, capType);
            bool isMutable = !isMove && IsSymbolMutablyCaptured(lambda.Body, cap);
            captureInfos.Add(new ResolvedTree.LambdaCaptureInfo(cap, isMutable, isMove));
        }
        context.ResolvedTree.SetLambdaCaptures(lambda, captureInfos);
        context.ResolvedTree.AddResolvedLambda(lambda, lambdaScope, containingFunction);

        if (captureInfos.Count > 0)
            return SynthesizeLambdaClosureType(lambda, lambdaScope, resolvedReturnType, paramTypes, captureInfos);

        return TypeRef.Function(resolvedReturnType, paramTypes);
    }

    /// <summary>
    /// Determines whether <paramref name="targetSym"/> is mutated inside <paramref name="root"/> (through assignment, increment/decrement,
    /// mutable alias binding, or mutable-receiver calls) so the enclosing lambda capture is marked mutable.
    /// </summary>
    /// <param name="root">The lambda body syntax node to inspect.</param>
    /// <param name="targetSym">The captured outer symbol.</param>
    /// <returns><see langword="true"/> if <paramref name="targetSym"/> is mutably used in <paramref name="root"/>; otherwise <see langword="false"/>.</returns>
    private bool IsSymbolMutablyCaptured(SyntaxNode root, Symbol targetSym)
    {
        var targetHandle = FindHandle(targetSym);
        bool IsRootTarget(Expression? expr) => expr switch
        {
            NamedExpression ne when context.ResolvedTree.TryGetReference(ne, out var h) =>
                h == targetHandle || (ne.Identifier.MatchingKind is MatchingKeywordKind.This && h == targetHandle),
            MemberAccessExpression mae => IsRootTarget(mae.Expression),
            IndexExpression ie => IsRootTarget(ie.Expression),
            GenericIndexExpression gie => IsRootTarget(gie.Expression),
            PackIndexExpression pie => IsRootTarget(pie.Expression),
            ParenthesizedExpression pe => IsRootTarget(pe.Expression),
            _ => false
        };

        var stack = new Stack<SyntaxNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node is LambdaExpression)
            {
                if (!ReferenceEquals(node, root) &&
                    context.ResolvedTree.TryGetLambdaCaptures((LambdaExpression)node, out var nestedCaps) &&
                    nestedCaps.Any(c => ReferenceEquals(c.Symbol, targetSym) && c.IsMutable))
                {
                    return true;
                }
                if (!ReferenceEquals(node, root))
                    continue;
            }

            switch (node)
            {
                case AssignmentExpression assign when IsRootTarget(assign.LhsExpression):
                    return true;
                case VariableDeclaration decl when decl.Declarator.Initializer?.Initializer is { } initExpr && IsRootTarget(initExpr):
                    if (decl.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Mut) ||
                        decl.Type is PrefixModifiedType { Modifier: SafeAliasTypeModifier { IsMutable: true } } ||
                        decl.Type is ModifiedType { Modifier: ReferenceTypeModifier { IsMutable: true } })
                        return true;
                    break;
                case CallExpression call:
                    if (call.Callee is MemberAccessExpression calMae &&
                        IsRootTarget(calMae.Expression) &&
                        context.ResolvedTree.TryGetReference(calMae, out var mH) &&
                        context.GetFunctionSymbol(mH) is { Parameters.Count: > 0 } calleeMethod &&
                        context.GetParameterSymbol(calleeMethod.Parameters[0]) is { ReceiverKind: ReceiverKind.MutAlias or ReceiverKind.MutReference or ReceiverKind.MutManagedReference })
                    {
                        return true;
                    }
                    if (context.ResolvedTree.TryGetReference(call.Callee, out var fnH))
                    {
                        IReadOnlyList<SymbolHandle> pHandles = context.GetSymbol(fnH) switch
                        {
                            FunctionSymbol fs => fs.Parameters,
                            _ => []
                        };
                        int argOffset = (context.GetSymbol(fnH) is FunctionSymbol mSym && !mSym.Flags.HasFlag(FunctionFlags.Static) &&
                                         pHandles.Count > 0 && context.GetParameterSymbol(pHandles[0])?.IsReceiver == true &&
                                         call.Callee is MemberAccessExpression maCall && context.ResolvedTree.IsBoundMethodCall(maCall))
                            ? 1
                            : (context.GetSymbol(fnH) is FunctionSymbol mSym2 && !mSym2.Flags.HasFlag(FunctionFlags.Static) &&
                               pHandles.Count > 0 && context.GetParameterSymbol(pHandles[0])?.IsReceiver == true &&
                               call.Callee is IdentifierNameExpression or NamedExpression)
                                ? 1
                                : 0;
                        for (int i = 0; i < call.Arguments.Count && i + argOffset < pHandles.Count; i++)
                        {
                            if (IsRootTarget(call.Arguments[i]) &&
                                context.GetParameterSymbol(pHandles[i + argOffset]) is { } pSym &&
                                TypeRef.UnwrapDyn(pSym.Type).SpecialType is AliasSemanticType { IsMutable: true } or ReferenceSemanticType { IsMutable: true })
                            {
                                return true;
                            }
                        }
                    }
                    break;
            }

            foreach (var (_, child) in SyntaxSpan.GetChildren(node))
                stack.Push(child);
        }
        return false;
    }

    /// <summary>
    /// Retrieves the declared return type of the enclosing function, method, or property.
    /// </summary>
    /// <param name="containingFunction">Symbol handle to the enclosing symbol.</param>
    /// <returns>The declared return type, or <see cref="TypeRef.Void"/> if undefined.</returns>
    private TypeRef GetFunctionReturnType(SymbolHandle containingFunction)
    {
        var sym = context.GetSymbol(containingFunction);
        return sym switch
        {
            FunctionSymbol fn => fn.ReturnType,
            ProcMacroSymbol pm => pm.ReturnType,
            PropertySymbol p => currentAccessorKind is PropertyAccessorKind.Set ? voidType : p.Type,
            _ => voidType
        };
    }

    /// <summary>
    /// Resolves a <c>match</c> pattern matching expression.
    /// <para>
    /// Evaluates the governing expression, enforces sum type pattern matching safety (prohibiting match on
    /// untagged sum types without an explicit discriminant, <c>MH0606</c>), validates pattern arms against
    /// enum variants or union constituents (<c>MH0607</c>), checks exhaustiveness (<c>MH0605</c>),
    /// and determines the common arm result type.
    /// </para>
    /// </summary>
    /// <param name="match">The match expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The common return type of the match arms, or <see cref="TypeRef.Error"/>.</returns>
    private TypeRef ResolveMatch(MatchExpression match, Scope scope, SymbolHandle containingFunction)
    {
        var governingType = ResolveExpression(match.Expression, scope, containingFunction);

        // 1. Untagged sum types cannot be matched without an external discriminant: MH0606
        bool isUntaggedSumType = false;
        if (governingType.IsUntagged)
            isUntaggedSumType = true;
        else if (governingType.Handle is { } h && context.GetTypeSymbol(h) is { } ts && ts.Flags.HasFlag(TypeFlags.Untagged))
            isUntaggedSumType = true;

        if (isUntaggedSumType)
        {
            context.Diagnostics.ReportUntaggedMatchDisallowed(
                match.Expression.GetSpan() ?? default,
                governingType.ToDisplayString(context),
                match.GetSource());
        }

        var matchTargetType = UnwrapMatchTargetType(governingType);

        ISumTypeSymbol? sumTypeSym = null;
        TypeSymbol? typeSym = null;
        UnionSemanticType? unionType = null;

        if (matchTargetType.SpecialType is UnionSemanticType u)
            unionType = u;
        else if (matchTargetType.Handle is { } gh)
        {
            typeSym = context.GetTypeSymbol(gh);
            sumTypeSym = typeSym as ISumTypeSymbol;
        }

        bool hasWildcard = false;
        var matchedVariants = new HashSet<SymbolPart>(SymbolPart.NameOnlyComparer.Instance);
        var matchedUnionVariants = new HashSet<int>();
        var matchedTypes = new HashSet<TypeRef>();
        TypeRef armResultType = voidType;
        var resolvedArms = new List<(MatchArm Arm, Scope ArmScope, TypeRef Type)>(match.Arms.Count);

        // 2. Validate patterns in each match arm and resolve arm body expressions
        foreach (var arm in match.Arms)
        {
            var armScope = context.GetSyntaxScope(arm, scope);
            bool armHasWildcard = false;
            bool isGuarded = arm.GuardExpression is not null;
            var effVariants = isGuarded ? new HashSet<SymbolPart>(SymbolPart.NameOnlyComparer.Instance) : matchedVariants;
            var effUnion = isGuarded ? new HashSet<int>() : matchedUnionVariants;
            var effTypes = isGuarded ? new HashSet<TypeRef>() : matchedTypes;
            ValidatePattern(arm.Pattern, armScope, matchTargetType, typeSym, sumTypeSym, unionType, ref armHasWildcard, effVariants, effUnion, effTypes, arm.GetSource(), containingFunction);

            if (isGuarded)
            {
                var guardType = ResolveExpression(arm.GuardExpression!, armScope, containingFunction);
                if (!guardType.IsError && !guardType.IsUnresolved && !IsBool(guardType))
                {
                    context.Diagnostics.ReportConditionTypeMismatch(
                        arm.GuardExpression!.GetSpan() ?? default,
                        guardType.ToQualifiedString(context),
                        actualLabel: guardType.ToLabelString(context, armScope),
                        source: arm.GetSource());
                }
                // Guarded arms never contribute to exhaustiveness.
            }
            else if (armHasWildcard)
            {
                hasWildcard = true;
            }

            var armType = ResolveExpression(arm.Expression, armScope, containingFunction);
            resolvedArms.Add((arm, armScope, armType));

            if (armResultType.IsResolved && armResultType == voidType)
                armResultType = armType;
            else if (armResultType.IsLiteral && !armType.IsLiteral && !armType.IsError && !armType.IsUnresolved &&
                     armType.IsAssignableFrom(armResultType, context))
                armResultType = armType;
        }

        if (!armResultType.IsLiteral && !armResultType.IsError && !armResultType.IsUnresolved && armResultType != voidType)
        {
            foreach (var (arm, armScope, armType) in resolvedArms)
            {
                if (armType.IsLiteral)
                    CollapseExpression(arm.Expression, armResultType, armScope, containingFunction);
            }
        }

        // 3. Exhaustiveness checking: verify that all variants or constituents are covered
        if (!hasWildcard && !isUntaggedSumType)
        {
            if (sumTypeSym is not null && typeSym?.TypeKind == TypeKind.Enum)
            {
                foreach (var vHandle in sumTypeSym.EnumVariants)
                {
                    if (context.GetEnumVariantSymbol(vHandle) is { } vSym && !matchedVariants.Contains(vSym.Name))
                    {
                        context.Diagnostics.ReportNonExhaustiveMatch(
                            match.MatchKeyword.Span,
                            vSym.Name.Text,
                            match.GetSource());
                        break;
                    }
                }
            }
            else if (unionType is not null)
            {
                foreach (var constituent in unionType.Variants)
                {
                    if (!matchedTypes.Any(t => t.Equals(constituent)))
                    {
                        context.Diagnostics.ReportNonExhaustiveMatch(
                            match.MatchKeyword.Span,
                            constituent.ToDisplayString(context),
                            match.GetSource());
                        break;
                    }
                }
            }
            else if (sumTypeSym is not null && sumTypeSym.UnionVariants.Count > 0)
            {
                foreach (var uvHandle in sumTypeSym.UnionVariants)
                {
                    if (context.GetUnionVariantSymbol(uvHandle) is { } uv && !matchedUnionVariants.Contains(uv.VariantIndex))
                    {
                        context.Diagnostics.ReportNonExhaustiveMatch(
                            match.MatchKeyword.Span,
                            uv.Name.Text,
                            match.GetSource());
                        break;
                    }
                }
            }
            else if (sumTypeSym is not null && sumTypeSym.UnionConstituents.Count > 0)
            {
                foreach (var constituent in sumTypeSym.UnionConstituents)
                {
                    if (!matchedTypes.Any(t => t.Equals(constituent)))
                    {
                        context.Diagnostics.ReportNonExhaustiveMatch(
                            match.MatchKeyword.Span,
                            constituent.ToDisplayString(context),
                            match.GetSource());
                        break;
                    }
                }
            }
        }

        return armResultType;
    }

    /// <summary>
    /// Validates an individual match arm pattern against the governing sum type or union type.
    /// Emits <c>MH0607</c> if a pattern specifies an invalid or unrecognized variant for the type.
    /// </summary>
    /// <param name="pattern">The pattern syntax node.</param>
    /// <param name="armScope">The lexical scope of the match arm.</param>
    /// <param name="governingType">The type of the matched expression.</param>
    /// <param name="sumTypeSym">The sum type symbol if the governing type is a sum type.</param>
    /// <param name="unionType">The union semantic type if the governing type is an anonymous union.</param>
    /// <param name="hasWildcard">Updated to <see langword="true"/> if a wildcard or catch-all variable pattern is encountered.</param>
    /// <param name="matchedVariants">Set of matched enum variant names.</param>
    /// <param name="matchedTypes">Set of matched constituent types.</param>
    /// <param name="source">The source file context.</param>
    /// <param name="containingFunction">The enclosing function or method symbol handle.</param>
    private void ValidatePattern(
        PatternSyntax pattern,
        Scope armScope,
        TypeRef governingType,
        TypeSymbol? governingTypeSym,
        ISumTypeSymbol? sumTypeSym,
        UnionSemanticType? unionType,
        ref bool hasWildcard,
        HashSet<SymbolPart> matchedVariants,
        HashSet<int> matchedUnionVariants,
        HashSet<TypeRef> matchedTypes,
        SourceText? source,
        SymbolHandle containingFunction)
    {
        switch (pattern)
        {
            case WildcardPattern:
                hasWildcard = true;
                break;

            case OrPattern orPat:
            {
                var leftNames = new HashSet<string>(System.StringComparer.Ordinal);
                var rightNames = new HashSet<string>(System.StringComparer.Ordinal);
                CollectPatternBindingNames(orPat.Left, leftNames, sumTypeSym);
                CollectPatternBindingNames(orPat.Right, rightNames, sumTypeSym);
                if (!leftNames.SetEquals(rightNames))
                {
                    context.Diagnostics.ReportOrPatternBindingMismatch(
                        orPat.OrKeyword.Span,
                        "'or' pattern alternatives must bind the exact same set of variable names",
                        source);
                }

                bool leftWild = false;
                bool rightWild = false;
                ValidatePattern(orPat.Left, armScope, governingType, governingTypeSym, sumTypeSym, unionType, ref leftWild, matchedVariants, matchedUnionVariants, matchedTypes, source, containingFunction);
                ValidatePattern(orPat.Right, armScope, governingType, governingTypeSym, sumTypeSym, unionType, ref rightWild, matchedVariants, matchedUnionVariants, matchedTypes, source, containingFunction);
                if (leftWild || rightWild)
                    hasWildcard = true;
                break;
            }

            case AndPattern andPat:
            {
                var leftNames = new HashSet<string>(System.StringComparer.Ordinal);
                var rightNames = new HashSet<string>(System.StringComparer.Ordinal);
                CollectPatternBindingNames(andPat.Left, leftNames, sumTypeSym);
                CollectPatternBindingNames(andPat.Right, rightNames, sumTypeSym);
                foreach (var name in rightNames)
                {
                    if (leftNames.Contains(name))
                    {
                        context.Diagnostics.ReportAndPatternDuplicateBinding(andPat.AndKeyword.Span, name, source);
                    }
                }

                bool leftWild = false;
                bool rightWild = false;
                ValidatePattern(andPat.Left, armScope, governingType, governingTypeSym, sumTypeSym, unionType, ref leftWild, matchedVariants, matchedUnionVariants, matchedTypes, source, containingFunction);
                ValidatePattern(andPat.Right, armScope, governingType, governingTypeSym, sumTypeSym, unionType, ref rightWild, matchedVariants, matchedUnionVariants, matchedTypes, source, containingFunction);
                if (leftWild && rightWild)
                    hasWildcard = true;
                break;
            }

            case NotPattern notPat:
            {
                var names = new HashSet<string>(System.StringComparer.Ordinal);
                CollectPatternBindingNames(notPat.Inner, names, sumTypeSym);
                foreach (var name in names)
                    context.Diagnostics.ReportNotPatternBindingDisallowed(notPat.NotKeyword.Span, name, source);

                bool ignoredWild = false;
                var dummyVariants = new HashSet<SymbolPart>(SymbolPart.NameOnlyComparer.Instance);
                var dummyUnion = new HashSet<int>();
                var dummyTypes = new HashSet<TypeRef>();
                ValidatePattern(notPat.Inner, armScope, governingType, governingTypeSym, sumTypeSym, unionType, ref ignoredWild, dummyVariants, dummyUnion, dummyTypes, source, containingFunction);
                break;
            }

            case RangePattern rng:
            {
                var loType = ResolveExpression(rng.Start, armScope, containingFunction);
                var hiType = ResolveExpression(rng.End, armScope, containingFunction);
                var loVal = Passes.ConstantFoldingPass.Evaluate(rng.Start, context);
                var hiVal = Passes.ConstantFoldingPass.Evaluate(rng.End, context);
                if (!rng.IsInclusive && (loType.SpecialType is CompileTimeLiteralType { LiteralKind: CompileTimeLiteralKind.Float } ||
                                         hiType.SpecialType is CompileTimeLiteralType { LiteralKind: CompileTimeLiteralKind.Float }))
                {
                    context.Diagnostics.ReportInvalidRangePattern(
                        rng.RangeToken.Span,
                        "exclusive range pattern '..' is not supported for floating-point literals; use '..=' instead",
                        source);
                }
                else if (loVal.Kind == ConstantValueKind.Int && hiVal.Kind == ConstantValueKind.Int && loVal.AsInt > hiVal.AsInt)
                {
                    context.Diagnostics.ReportInvalidRangePattern(
                        rng.RangeToken.Span,
                        $"range pattern '{loVal.AsInt}..={hiVal.AsInt}' is empty (start is greater than end)",
                        source);
                }
                else if (loVal.Kind == ConstantValueKind.Char && hiVal.Kind == ConstantValueKind.Char && loVal.AsChar > hiVal.AsChar)
                {
                    context.Diagnostics.ReportInvalidRangePattern(
                        rng.RangeToken.Span,
                        "character range pattern is empty (start is greater than end)",
                        source);
                }

                if (!governingType.IsError && !governingType.IsUnresolved)
                {
                    SymbolHandle geHandle = default;
                    SymbolHandle hiHandle = default;
                    if (!loType.IsError && !loType.IsUnresolved)
                    {
                        bool hadPrev = context.ResolvedTree.TryGetReference(rng.Start, out var prevRef);
                        bool ok = loType.IsLiteral
                            ? TryResolveOneLiteralBinary(OperatorKind.GreaterThanOrEqual, rng.Start, rng.Start, loType, governingType, isLhsLiteral: false, armScope, containingFunction, out _)
                            : TryResolveBinaryOperatorCached(OperatorKind.GreaterThanOrEqual, governingType, loType, rng.Start, out _);
                        if (ok)
                            context.ResolvedTree.TryGetReference(rng.Start, out geHandle);
                        if (hadPrev)
                            context.ResolvedTree.AddReference(rng.Start, prevRef);
                    }
                    if (!hiType.IsError && !hiType.IsUnresolved)
                    {
                        var hiOp = rng.IsInclusive ? OperatorKind.LessThanOrEqual : OperatorKind.LessThan;
                        bool hadPrev = context.ResolvedTree.TryGetReference(rng.End, out var prevRef);
                        bool ok = hiType.IsLiteral
                            ? TryResolveOneLiteralBinary(hiOp, rng.End, rng.End, hiType, governingType, isLhsLiteral: false, armScope, containingFunction, out _)
                            : TryResolveBinaryOperatorCached(hiOp, governingType, hiType, rng.End, out _);
                        if (ok)
                            context.ResolvedTree.TryGetReference(rng.End, out hiHandle);
                        if (hadPrev)
                            context.ResolvedTree.AddReference(rng.End, prevRef);
                    }
                    if (geHandle != default || hiHandle != default)
                        context.ResolvedTree.SetRangePatternOps(rng, geHandle, hiHandle);
                }
                break;
            }

            case SlicePattern slicePat:
            {
                int restCount = 0;
                int nonRestCount = 0;
                TypeRef elemType = governingType.SpecialType switch
                {
                    SliceSemanticType sl => sl.ElementType,
                    ArraySemanticType ar => ar.ElementType,
                    _ => TypeRef.Unresolved
                };
                for (int i = 0; i < slicePat.Elements.Count; i++)
                {
                    var el = slicePat.Elements[i];
                    if (el is RestPattern rp)
                    {
                        restCount++;
                        if (restCount > 1)
                            context.Diagnostics.ReportInvalidRestOrSlicePattern(rp.EllipsisToken.Span, "at most one rest pattern '...' is allowed per slice/array pattern", source);
                        if (rp.Binding is not null)
                            BindPatternVariableType(rp, armScope, elemType.IsResolved ? TypeRef.Slice(elemType, 1) : governingType, containingFunction);
                    }
                    else
                    {
                        nonRestCount++;
                        bool elemWild = false;
                        ValidatePattern(el, armScope, elemType, null, null, null, ref elemWild, matchedVariants, matchedUnionVariants, matchedTypes, source, containingFunction);
                    }
                }
                if (governingType.SpecialType is ArraySemanticType arr && arr.Sizes.Count == 1)
                {
                    var sizeVal = Passes.ConstantFoldingPass.Evaluate(arr.Sizes[0], context);
                    int? arrLen = sizeVal.Kind == ConstantValueKind.Int
                        ? (int)sizeVal.AsInt
                        : (arr.Sizes[0] is LiteralExpression sLit && int.TryParse(sLit.Literal.Value, out int parsedLen) ? parsedLen : null);
                    if (arrLen is { } len)
                    {
                        if ((restCount == 0 && nonRestCount != len) || (restCount == 1 && nonRestCount > len))
                        {
                            context.Diagnostics.ReportInvalidRestOrSlicePattern(
                                slicePat.OpenBracket.Span,
                                $"array pattern expects {nonRestCount}{(restCount > 0 ? " or more" : "")} element(s), but array has length {len}",
                                source);
                        }
                        else
                        {
                            hasWildcard = true;
                        }
                    }
                }
                break;
            }

            case TuplePattern tupPat:
            {
                int restCount = 0;
                var tupleElems = governingType.SpecialType is TupleSemanticType tup ? tup.Elements : null;
                for (int i = 0; i < tupPat.Elements.Count; i++)
                {
                    var el = tupPat.Elements[i];
                    if (el is RestPattern rp)
                    {
                        restCount++;
                        if (restCount > 1)
                            context.Diagnostics.ReportInvalidRestOrSlicePattern(rp.EllipsisToken.Span, "at most one rest pattern '...' is allowed per tuple pattern", source);
                    }
                    else
                    {
                        var elType = tupleElems is not null && i < tupleElems.Count ? tupleElems[i].Type : TypeRef.Unresolved;
                        bool elWild = false;
                        ValidatePattern(el, armScope, elType, null, null, null, ref elWild, matchedVariants, matchedUnionVariants, matchedTypes, source, containingFunction);
                    }
                }
                break;
            }

            case RestPattern:
                break;

            case LiteralPattern lp:
                {
                    var litType = ResolveExpression(lp.Literal, armScope, containingFunction);
                    if (!governingType.IsError && !governingType.IsUnresolved && !litType.IsError && !litType.IsUnresolved)
                    {
                        if (litType.IsLiteral)
                        {
                            if (TryResolveOneLiteralBinary(
                                OperatorKind.Equality,
                                lp,
                                lp.Literal,
                                litType,
                                governingType,
                                isLhsLiteral: false,
                                armScope,
                                containingFunction,
                                out _))
                            {
                                break;
                            }
                        }
                        TryResolveBinaryOperatorCached(OperatorKind.Equality, governingType, litType, lp, out _);
                    }
                    break;
                }

            case VariablePattern varPat:
                hasWildcard = true;
                BindPatternVariableType(varPat, armScope, governingType, containingFunction);
                break;

            case EnumVariantPattern variantPat:
                var variantPart = context.GetScopedSymbolName(variantPat.Name).Last;
                if (sumTypeSym is not null && sumTypeSym.EnumVariants.Count > 0)
                {
                    var governingSubst = governingTypeSym is not null
                        ? BuildReceiverTypeSubstitutions(governingType, governingTypeSym)
                        : null;
                    bool found = false;
                    foreach (var vHandle in sumTypeSym.EnumVariants)
                    {
                        if (context.GetEnumVariantSymbol(vHandle) is { } v && v.Name.MatchesName(variantPart))
                        {
                            found = true;
                            matchedVariants.Add(variantPart);
                            context.ResolvedTree.AddReference(variantPat, vHandle);
                            if (variantPat.SubPatterns is { } subPatterns)
                            {
                                if (v.VariantKind != EnumVariantKind.Tuple)
                                {
                                    context.Diagnostics.ReportInvalidVariantPatternShape(
                                        variantPat.GetSpan() ?? default,
                                        $"variant '{v.Name.Text}' is not a tuple variant and cannot be matched with positional payload patterns",
                                        source);
                                }
                                else if (subPatterns.Count != v.Parameters.Count)
                                {
                                    context.Diagnostics.ReportInvalidVariantPatternShape(
                                        variantPat.GetSpan() ?? default,
                                        $"pattern for variant '{v.Name.Text}' expects {v.Parameters.Count} payload argument(s), but {subPatterns.Count} were provided",
                                        source);
                                }
                                else
                                {
                                    for (int i = 0; i < subPatterns.Count; i++)
                                    {
                                        if (context.GetParameterSymbol(v.Parameters[i]) is { } pSym)
                                        {
                                            var payloadType = governingSubst is { Count: > 0 }
                                                ? SubstituteTypeRef(pSym.Type, governingSubst)
                                                : pSym.Type;
                                            BindPatternVariableType(subPatterns[i], armScope, payloadType, containingFunction);
                                        }
                                    }
                                }
                            }
                            if (variantPat.FieldPatterns is { } fieldPatterns)
                            {
                                if (v.VariantKind != EnumVariantKind.Struct)
                                {
                                    context.Diagnostics.ReportInvalidVariantPatternShape(
                                        variantPat.GetSpan() ?? default,
                                        $"variant '{v.Name.Text}' is not a struct variant and cannot be matched with field patterns",
                                        source);
                                }
                                else
                                {
                                    foreach (var fp in fieldPatterns)
                                    {
                                        var fieldPart = context.GetScopedSymbolName(fp.FieldName).Last;
                                        bool matchedField = false;
                                        foreach (var fh in v.Fields)
                                        {
                                            if (context.GetFieldSymbol(fh) is { } fieldSym && fieldSym.Name.MatchesName(fieldPart))
                                            {
                                                matchedField = true;
                                                context.ResolvedTree.AddReference(fp.FieldName, fh);
                                                var fieldType = governingSubst is { Count: > 0 }
                                                    ? SubstituteTypeRef(fieldSym.Type, governingSubst)
                                                    : fieldSym.Type;
                                                BindPatternVariableType(fp.Pattern, armScope, fieldType, containingFunction);
                                                break;
                                            }
                                        }
                                        if (!matchedField)
                                        {
                                            context.Diagnostics.ReportInvalidVariantPatternShape(
                                                fp.FieldName.GetSpan() ?? fp.GetSpan() ?? default,
                                                $"struct variant '{v.Name.Text}' does not contain a field named '{fieldPart.Text}'",
                                                source);
                                        }
                                    }
                                }
                            }
                            break;
                        }
                    }

                    if (!found)
                    {
                        context.Diagnostics.ReportInvalidPatternForSumType(
                            variantPat.GetSpan() ?? default,
                            variantPart.Text,
                            (sumTypeSym as Symbol)?.Name.ToString() ?? "Enum",
                            source);
                    }
                }
                else if (sumTypeSym is not null && sumTypeSym.UnionVariants.Count > 0)
                {
                    var governingSubst = governingTypeSym is not null
                        ? BuildReceiverTypeSubstitutions(governingType, governingTypeSym)
                        : null;
                    UnionVariantSymbol? matchedUv = null;
                    SymbolHandle matchedUvHandle = default;
                    foreach (var uvHandle in sumTypeSym.UnionVariants)
                    {
                        if (context.GetUnionVariantSymbol(uvHandle) is { } uv && uv.Name.MatchesName(variantPart))
                        {
                            matchedUv = uv;
                            matchedUvHandle = uvHandle;
                            break;
                        }
                    }

                    if (matchedUv is not null)
                    {
                        matchedUnionVariants.Add(matchedUv.VariantIndex);
                        context.ResolvedTree.AddReference(variantPat, matchedUvHandle);
                        var payloadType = governingSubst is { Count: > 0 }
                            ? SubstituteTypeRef(matchedUv.Type, governingSubst)
                            : matchedUv.Type;
                        matchedTypes.Add(payloadType);

                        if (variantPat.FieldPatterns is not null)
                        {
                            context.Diagnostics.ReportInvalidVariantPatternShape(
                                variantPat.GetSpan() ?? default,
                                $"union variant '{matchedUv.Name.Text}' cannot be matched with struct field patterns",
                                source);
                        }
                        else if (variantPat.SubPatterns is { } subPatterns)
                        {
                            if (subPatterns.Count > 1)
                            {
                                context.Diagnostics.ReportInvalidVariantPatternShape(
                                    variantPat.GetSpan() ?? default,
                                    $"pattern for union variant '{matchedUv.Name.Text}' expects at most 1 payload argument, but {subPatterns.Count} were provided",
                                    source);
                            }
                            else if (subPatterns.Count == 1)
                            {
                                BindPatternVariableType(subPatterns[0], armScope, payloadType, containingFunction);
                            }
                        }
                    }
                    else
                    {
                        var constituents = sumTypeSym.UnionConstituents;
                        TypeRef matched = default;
                        for (int ci = 0; ci < constituents.Count; ci++)
                        {
                            var c = constituents[ci];
                            if ((c.Handle is { } ch && context.GetTypeSymbol(ch)?.Name.MatchesName(variantPart) == true) ||
                                variantPart.MatchesText(c.ToDisplayString(context)))
                            {
                                matched = c;
                                break;
                            }
                        }
                        if (matched != default)
                        {
                            matchedTypes.Add(matched);
                            foreach (var uvHandle in sumTypeSym.UnionVariants)
                            {
                                if (context.GetUnionVariantSymbol(uvHandle) is { } uv)
                                {
                                    var uvType = governingSubst is { Count: > 0 } ? SubstituteTypeRef(uv.Type, governingSubst) : uv.Type;
                                    if (uvType.Equals(matched) || (uvType.Handle is { } uvh && matched.Handle is { } mh && uvh == mh))
                                        matchedUnionVariants.Add(uv.VariantIndex);
                                }
                            }
                            if (matched.Handle is { } matchedHandle)
                                context.ResolvedTree.AddReference(variantPat, matchedHandle);
                        }
                        else
                        {
                            string name = (sumTypeSym as Symbol)?.Name.ToString() ?? "Union";
                            context.Diagnostics.ReportInvalidPatternForSumType(
                                variantPat.GetSpan() ?? default,
                                variantPart.Text,
                                name,
                                source);
                        }
                    }
                }
                else if (unionType is not null || (sumTypeSym is not null && sumTypeSym.UnionConstituents.Count > 0))
                {
                    var constituents = unionType?.Variants ?? sumTypeSym!.UnionConstituents;
                    TypeRef matched = default;
                    for (int ci = 0; ci < constituents.Count; ci++)
                    {
                        var c = constituents[ci];
                        if ((c.Handle is { } ch && context.GetTypeSymbol(ch)?.Name.MatchesName(variantPart) == true) ||
                            variantPart.MatchesText(c.ToDisplayString(context)))
                        {
                            matched = c;
                            break;
                        }
                    }
                    if (matched != default)
                    {
                        matchedTypes.Add(matched);
                        if (matched.Handle is { } matchedHandle)
                            context.ResolvedTree.AddReference(variantPat, matchedHandle);
                    }
                    else
                    {
                        string name = unionType?.ToDisplayString(context) ?? (sumTypeSym as Symbol)?.Name.ToString() ?? "Union";
                        context.Diagnostics.ReportInvalidPatternForSumType(
                            variantPat.GetSpan() ?? default,
                            variantPart.Text,
                            name,
                            source);
                    }
                }
                else if (variantPat.Kind == EnumVariantKind.Unit &&
                         variantPat.TypeQualifier is null &&
                         variantPat.Name is SimpleName)
                {
                    hasWildcard = true;
                    BindPatternVariableType(variantPat, armScope, governingType, containingFunction);
                }
                break;

            case TypePattern typePat:
                if (sumTypeSym is { UnionVariants.Count: > 0 } &&
                    typePat.Type is QualifiedType qtVariant &&
                    qtVariant.Right is SimpleType variantRight)
                {
                    string vName = variantRight.Name.Value;
                    var governingSubst = governingTypeSym is not null
                        ? BuildReceiverTypeSubstitutions(governingType, governingTypeSym)
                        : null;
                    UnionVariantSymbol? directUv = null;
                    SymbolHandle directUvHandle = default;
                    foreach (var uvHandle in sumTypeSym.UnionVariants)
                    {
                        if (context.GetUnionVariantSymbol(uvHandle) is { } uv && uv.Name.Text == vName)
                        {
                            directUv = uv;
                            directUvHandle = uvHandle;
                            break;
                        }
                    }

                    if (directUv is not null)
                    {
                        var resolvedQualType = ResolveTypeSyntax(qtVariant.Left, armScope, reportDiagnostics: false);
                        bool matchesUnionType = governingType.Equals(resolvedQualType) ||
                            (governingType.Handle is { } gh && resolvedQualType.Handle is { } rqh && gh == rqh);
                        if (matchesUnionType)
                        {
                            matchedUnionVariants.Add(directUv.VariantIndex);
                            var payloadType = governingSubst is { Count: > 0 }
                                ? SubstituteTypeRef(directUv.Type, governingSubst)
                                : directUv.Type;
                            matchedTypes.Add(payloadType);
                            context.ResolvedTree.AddReference(typePat.Type, directUvHandle);
                            if (typePat.Variable is not null &&
                                !(typePat.Variable is SimpleName d && d.Name.Value == "_") &&
                                context.ResolvedTree.TryGetReference(typePat.Variable, out var varH) &&
                                context.GetSymbol(varH) is LocalVariableSymbol localVarSym)
                            {
                                localVarSym.Type = payloadType;
                            }
                            break;
                        }
                    }
                }

                var resolvedType = ResolveTypeSyntax(typePat.Type, armScope);
                if (sumTypeSym is { UnionVariants.Count: > 0 })
                {
                    var governingSubst = governingTypeSym is not null
                        ? BuildReceiverTypeSubstitutions(governingType, governingTypeSym)
                        : null;
                    bool matchedAnyVariant = false;
                    foreach (var uvHandle in sumTypeSym.UnionVariants)
                    {
                        if (context.GetUnionVariantSymbol(uvHandle) is { } uv)
                        {
                            var uvType = governingSubst is { Count: > 0 } ? SubstituteTypeRef(uv.Type, governingSubst) : uv.Type;
                            if (uvType.Equals(resolvedType) || (uvType.Handle is { } uvh && resolvedType.Handle is { } rh && uvh == rh))
                            {
                                matchedUnionVariants.Add(uv.VariantIndex);
                                matchedAnyVariant = true;
                            }
                        }
                    }

                    if (matchedAnyVariant)
                    {
                        matchedTypes.Add(resolvedType);
                        break;
                    }
                }

                var constituentsList = unionType?.Variants ?? sumTypeSym?.UnionConstituents;

                if (constituentsList is not null)
                {
                    bool isValid = constituentsList.Any(c => c.Equals(resolvedType) || (c.Handle is { } ch && resolvedType.Handle is { } rh && ch == rh));
                    if (isValid)
                    {
                        matchedTypes.Add(resolvedType);
                    }
                    else
                    {
                        string name = unionType?.ToDisplayString(context) ?? (sumTypeSym as Symbol)?.Name.ToString() ?? "Union";
                        context.Diagnostics.ReportInvalidPatternForSumType(
                            typePat.GetSpan() ?? default,
                            resolvedType.ToDisplayString(context),
                            name,
                            source);
                    }
                }
                break;
        }
    }

    /// <summary>Unwraps alias, <c>dyn</c>, and reference wrappers from a <c>match</c> governing type to obtain its underlying sum or union type.</summary>
    private TypeRef UnwrapMatchTargetType(TypeRef type)
    {
        var current = type;
        while (current.SpecialType is AliasSemanticType or DynSemanticType or ReferenceSemanticType)
        {
            current = current.SpecialType switch
            {
                AliasSemanticType a => a.TargetType,
                DynSemanticType d => d.TargetType,
                ReferenceSemanticType r => r.ElementType,
                _ => current
            };
        }
        return current;
    }

    /// <summary>
    /// Binds a pattern variable or nested enum/union sub-pattern within <paramref name="armScope"/> to <paramref name="targetType"/>.
    /// </summary>
    /// <param name="pattern">The pattern syntax node to bind.</param>
    /// <param name="armScope">The lexical scope of the enclosing match arm.</param>
    /// <param name="targetType">The semantic type matched by the pattern.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    private void CollectPatternBindingNames(PatternSyntax pattern, HashSet<string> names, ISumTypeSymbol? sumTypeSym = null)
    {
        switch (pattern)
        {
            case VariablePattern vp:
                names.Add(context.GetScopedSymbolName(vp.Name).Last.Text);
                break;
            case RestPattern rp when rp.Binding is not null:
                names.Add(context.GetScopedSymbolName(rp.Binding).Last.Text);
                break;
            case TypePattern tp when tp.Variable is SimpleName tv && tv.Name.Value != "_":
                names.Add(context.GetScopedSymbolName(tp.Variable).Last.Text);
                break;
            case EnumVariantPattern ev:
                if (ev.TypeQualifier is null && ev.SubPatterns is null && ev.FieldPatterns is null)
                {
                    var evPart = context.GetScopedSymbolName(ev.Name).Last;
                    bool isKnownVariant = false;
                    if (sumTypeSym is not null)
                    {
                        foreach (var vh in sumTypeSym.EnumVariants)
                        {
                            if (context.GetEnumVariantSymbol(vh) is { } vs && vs.Name.MatchesName(evPart))
                            {
                                isKnownVariant = true;
                                break;
                            }
                        }
                    }
                    if (!isKnownVariant && evPart.Text != "_")
                        names.Add(evPart.Text);
                }
                if (ev.SubPatterns is { } subs)
                    foreach (var s in subs) CollectPatternBindingNames(s, names, null);
                if (ev.FieldPatterns is { } fps)
                    foreach (var fp in fps) CollectPatternBindingNames(fp.Pattern, names, null);
                break;
            case OrPattern orp:
                CollectPatternBindingNames(orp.Left, names, sumTypeSym);
                break;
            case AndPattern andp:
                CollectPatternBindingNames(andp.Left, names, sumTypeSym);
                CollectPatternBindingNames(andp.Right, names, sumTypeSym);
                break;
            case NotPattern np:
                CollectPatternBindingNames(np.Inner, names, sumTypeSym);
                break;
            case SlicePattern sp:
                foreach (var e in sp.Elements) CollectPatternBindingNames(e, names, null);
                break;
            case TuplePattern tup:
                foreach (var e in tup.Elements) CollectPatternBindingNames(e, names, null);
                break;
        }
    }

    private void BindPatternVariableType(PatternSyntax pattern, Scope armScope, TypeRef targetType, SymbolHandle containingFunction)
    {
        if (pattern is RestPattern restPat && restPat.Binding is not null)
        {
            var rName = context.GetScopedSymbolName(restPat.Binding).Last;
            foreach (var entry in armScope.GetLocalSymbols(rName))
            {
                if (entry.Symbol is LocalVariableSymbol localSym)
                {
                    localSym.Type = targetType;
                    localSym.DeclarationNode ??= restPat;
                    context.ResolvedTree.AddReference(restPat, entry.Handle);
                    break;
                }
            }
            return;
        }

        if (pattern is VariablePattern varPat)
        {
            var varName = context.GetScopedSymbolName(varPat.Name).Last;
            foreach (var entry in armScope.GetLocalSymbols(varName))
            {
                if (entry.Symbol is LocalVariableSymbol localSym)
                {
                    localSym.Type = targetType;
                    localSym.DeclarationNode ??= varPat;
                    context.ResolvedTree.AddReference(varPat, entry.Handle);
                    break;
                }
            }
            return;
        }

        if (pattern is EnumVariantPattern variantPat)
        {
            var unwrappedTarget = UnwrapMatchTargetType(targetType);
            TypeSymbol? subTypeSym = null;
            ISumTypeSymbol? subSum = null;
            UnionSemanticType? subUnion = null;
            if (unwrappedTarget.SpecialType is UnionSemanticType u)
                subUnion = u;
            else if (unwrappedTarget.Handle is { } gh)
            {
                subTypeSym = context.GetTypeSymbol(gh);
                subSum = subTypeSym as ISumTypeSymbol;
            }

            var variantName = context.GetScopedSymbolName(variantPat.Name).Last.Text;
            bool matchesTargetSumVariant =
                variantPat.TypeQualifier is not null ||
                variantPat.Kind != EnumVariantKind.Unit ||
                (subSum is { EnumVariants.Count: > 0 } &&
                 subSum.EnumVariants.Any(vh => context.GetEnumVariantSymbol(vh)?.Name.Text == variantName)) ||
                (subUnion is not null &&
                 subUnion.Variants.Any(c => c.ToDisplayString(context) == variantName || (c.Handle is { } ch && context.GetTypeSymbol(ch)?.Name.Text == variantName))) ||
                (subSum is { UnionConstituents.Count: > 0 } &&
                 subSum.UnionConstituents.Any(c => c.ToDisplayString(context) == variantName || (c.Handle is { } ch && context.GetTypeSymbol(ch)?.Name.Text == variantName)));

            if (matchesTargetSumVariant && (subSum is not null || subUnion is not null))
            {
                bool subWildcard = false;
                var subMatchedVariants = new HashSet<SymbolPart>(SymbolPart.NameOnlyComparer.Instance);
                var subMatchedUnionVariants = new HashSet<int>();
                var subMatchedTypes = new HashSet<TypeRef>();
                ValidatePattern(variantPat, armScope, unwrappedTarget, subTypeSym, subSum, subUnion, ref subWildcard, subMatchedVariants, subMatchedUnionVariants, subMatchedTypes, variantPat.GetSource(), containingFunction);
                return;
            }

            if (variantPat.Kind == EnumVariantKind.Unit &&
                variantPat.TypeQualifier is null &&
                variantPat.Name is SimpleName)
            {
                var varName = context.GetScopedSymbolName(variantPat.Name).Last;
                var localEntry = armScope.GetLocalSymbols(varName).FirstOrDefault(static e => e.Symbol is LocalVariableSymbol);
                SymbolHandle localHandle;
                LocalVariableSymbol localSym;
                if (localEntry.Symbol is LocalVariableSymbol existingLocal)
                {
                    localHandle = localEntry.Handle;
                    localSym = existingLocal;
                }
                else
                {
                    localSym = context.CreateLocalVariableSymbol(armScope, varName, containingFunction, null, out localHandle);
                }
                localSym.DeclarationNode = variantPat;
                localSym.Type = targetType;
                context.ResolvedTree.AddReference(variantPat, localHandle);
            }
        }
    }

    /// <summary>
    /// Resolves a constructor call expression (<c>new Type(args...)</c> or <c>new(alloc) Type(args...)</c>).
    /// Resolves optional custom <see cref="OperatorKind.New"/> allocation operators and binds constructor methods (<c>Construct</c>)
    /// on the target type (and any matching extensions), collapsing literal arguments.
    /// </summary>
    private TypeRef ResolveConstructorCall(ConstructorCallExpression constructorCall, Scope scope, SymbolHandle containingFunction)
    {
        var targetType = ResolveTypeSyntax(constructorCall.Type, scope);
        if (constructorCall.Type is ModifiedType { Modifier: ArrayTypeModifier arrMod })
        {
            foreach (var sz in arrMod.Sizes)
                ResolveExpression(sz, scope, containingFunction);
        }

        var ctorArgTypes = new List<TypeRef>(constructorCall.Arguments.Count);
        foreach (var arg in constructorCall.Arguments)
            ctorArgTypes.Add(ResolveExpression(arg, scope, containingFunction));

        var allocArgTypes = new List<TypeRef>();
        if (constructorCall.AllocationArguments is { } allocArgs)
        {
            foreach (var a in allocArgs)
                allocArgTypes.Add(ResolveExpression(a, scope, containingFunction));
        }

        // Validate (await new) and new await are inside an async function.
        if (constructorCall.NewAwaitKeyword is { } newAwaitKw)
        {
            var enclosingFn = context.GetFunctionSymbol(containingFunction);
            if (enclosingFn is null || !enclosingFn.Flags.HasFlag(FunctionFlags.Async))
            {
                context.Diagnostics.ReportAwaitOutsideAsync(newAwaitKw.Span, "await", constructorCall.GetSource());
            }
        }
        if (constructorCall.CtorAwaitKeyword is { } ctorAwaitKw)
        {
            var enclosingFn = context.GetFunctionSymbol(containingFunction);
            if (enclosingFn is null || !enclosingFn.Flags.HasFlag(FunctionFlags.Async))
            {
                context.Diagnostics.ReportAwaitOutsideAsync(ctorAwaitKw.Span, "await", constructorCall.GetSource());
            }
        }

        // Bare `new T;`: invoke New allocation operator and return MaybeUninit<T> directly without calling Constructor.Init.
        if (constructorCall.IsUninit)
        {
            FunctionSymbol? boundUninitNew = ResolveAllocationOperator(
                targetType,
                constructorCall.AllocationArguments,
                allocArgTypes,
                out var boundUninitReturn,
                constructorCall,
                scope,
                containingFunction);

            var rawUninitRet = ResolveObjectCreationReturnType(
                targetType,
                boundUninitNew,
                boundUninitReturn,
                constructorCall,
                allocArgTypes,
                containingFunction);

            if (constructorCall.NewAwaitKeyword is { } uninitAwaitKw)
            {
                if (TryExtractAsyncTraitTypeArg(rawUninitRet, IntrinsicTypeKind.Future, out var awaitedAlloc))
                    rawUninitRet = awaitedAlloc;
                else if (!rawUninitRet.IsError && !rawUninitRet.IsUnresolved)
                {
                    context.Diagnostics.ReportAwaitRequiresFuture(
                        uninitAwaitKw.Span,
                        rawUninitRet.ToDisplayString(context),
                        constructorCall.GetSource());
                    return TypeRef.Error;
                }
            }

            if (rawUninitRet.SpecialType is GenericSemanticType muGen &&
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MaybeUninit, out var muH) &&
                context.UnwrapAlias(muGen.TargetHandle) == context.UnwrapAlias(muH))
            {
                return rawUninitRet;
            }

            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MaybeUninit, out var muHandle))
                return TypeRef.Generic(muHandle, KnownIntrinsics.MaybeUninit, [targetType]);

            return rawUninitRet;
        }

        // Phase 1: Custom New operator or direct value construction
        ResolveAllocationAndTarget(
            targetType,
            constructorCall.AllocationArguments,
            allocArgTypes,
            constructorCall,
            scope,
            containingFunction,
            out TypeRef allocResultType,
            out TypeRef ctorTargetType);

        if (constructorCall.NewAwaitKeyword is { } newAwaitCheckKw)
        {
            if (TryExtractAsyncTraitTypeArg(allocResultType, IntrinsicTypeKind.Future, out var awaitedNew))
            {
                allocResultType = awaitedNew;
                if (allocResultType.SpecialType is GenericSemanticType newMuGen &&
                    context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MaybeUninit, out var newMuH) &&
                    context.UnwrapAlias(newMuGen.TargetHandle) == context.UnwrapAlias(newMuH) &&
                    newMuGen.TypeArguments.Count == 1)
                {
                    allocResultType = newMuGen.TypeArguments[0];
                }
            }
            else if (!allocResultType.IsError && !allocResultType.IsUnresolved)
            {
                context.Diagnostics.ReportAwaitRequiresFuture(
                    newAwaitCheckKw.Span,
                    allocResultType.ToDisplayString(context),
                    constructorCall.GetSource());
                return TypeRef.Error;
            }
        }

        // Phase 2: Constructor method resolution on ctorTargetType (direct members + matching extensions)
        bool isAsyncCtor = constructorCall.CtorAwaitKeyword is not null;
        ResolveConstructorMethod(constructorCall, constructorCall.Arguments, ctorTargetType, ctorArgTypes, scope, containingFunction, isAsyncCtor);

        if (constructorCall.CtorAwaitKeyword is { } ctorAwaitCheckKw &&
            context.ResolvedTree.TryGetReference(constructorCall, out var boundCtorH) &&
            context.GetFunctionSymbol(boundCtorH) is { } boundCtorSym)
        {
            var ctorRet = boundCtorSym.ReturnType;
            if (boundCtorSym.Flags.HasFlag(FunctionFlags.Async) ||
                TryExtractAsyncTraitTypeArg(ctorRet, IntrinsicTypeKind.Future, out _))
            {
                // Valid async constructor (`AsyncConstructor.Init`).
            }
            else if (!ctorRet.IsError && !ctorRet.IsUnresolved)
            {
                context.Diagnostics.ReportAwaitRequiresFuture(
                    ctorAwaitCheckKw.Span,
                    ctorRet.ToDisplayString(context),
                    constructorCall.GetSource());
                return TypeRef.Error;
            }
        }

        return allocResultType;
    }

    /// <summary>
    /// Resolves and binds a matching <c>Construct</c> method on <paramref name="ctorTargetType"/> or its visible extensions for an object creation expression.
    /// </summary>
    /// <param name="creationNode">The constructor or array creation expression node.</param>
    /// <param name="ctorArgsSyntax">Optional syntax list of constructor arguments.</param>
    /// <param name="ctorTargetType">The type being constructed.</param>
    /// <param name="ctorArgTypes">Resolved argument types passed to the constructor.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    private void ResolveConstructorMethod(
        Expression creationNode,
        SeparatedSyntaxList<Expression>? ctorArgsSyntax,
        TypeRef ctorTargetType,
        List<TypeRef> ctorArgTypes,
        Scope scope,
        SymbolHandle containingFunction,
        bool isAsyncCtor = false)
    {
        if (ctorTargetType.Handle is not { } rawCtorH)
            return;

        var unwrappedCtorH = context.UnwrapAlias(rawCtorH);
        var targetSym = context.GetTypeSymbol(unwrappedCtorH);
        if (targetSym is null && context.GetGenericParameterSymbol(unwrappedCtorH) is null)
            return;

        if (targetSym is not null)
        {
            Dictionary<SymbolHandle, TypeRef> targetSubs = BuildGenericSubstitutionMap(ctorTargetType);
            if (TryBindConstructInScope(creationNode, ctorArgsSyntax, GetOwnedScope(targetSym), targetSubs, ctorArgTypes, scope, containingFunction, isAsyncCtor))
                return;
        }

        var extCandidates = GetCandidateExtensionsForTarget(unwrappedCtorH);
        var matchedExts = new List<(ExtensionSymbol Ext, Dictionary<SymbolHandle, TypeRef> Subs)>();
        for (int ei = 0; ei < extCandidates.Count; ei++)
        {
            var ext = extCandidates[ei];
            // GetAllVisibleExtensions already filters referenced projects to Public extensions,
            // so any Internal extension yielded here belongs to the current project.
            var extSubs = new Dictionary<SymbolHandle, TypeRef>();
            if (!TryUnifyExtensionTarget(ext.TargetTypeRef, ctorTargetType, ext.GenericParameters, extSubs))
                continue;
            matchedExts.Add((ext, extSubs));
        }

        if (matchedExts.Count > 1)
            matchedExts.Sort((a, b) => CompareExtensionSpecificity(context, a.Ext, b.Ext));

        for (int ei = 0; ei < matchedExts.Count; ei++)
        {
            if (TryBindConstructInScope(creationNode, ctorArgsSyntax, matchedExts[ei].Ext.Scope, matchedExts[ei].Subs, ctorArgTypes, scope, containingFunction, isAsyncCtor))
                return;
        }

        if (creationNode is ConstructorCallExpression ctorCall &&
            !ctorTargetType.IsError && !ctorTargetType.IsUnresolved && !ctorTargetType.IsInferred &&
            ctorArgTypes.All(a => !a.IsError && !a.IsUnresolved && !a.IsInferred))
        {
            for (int i = 0; i < ctorArgTypes.Count; i++)
            {
                if (ContainsUncollapsedLiteral(ctorArgTypes[i]))
                {
                    var defaultArg = CollapseLiteralToDefault(ctorArgTypes[i]);
                    if (!defaultArg.IsInferred && !defaultArg.IsUnresolved && !defaultArg.IsError)
                    {
                        ctorArgTypes[i] = defaultArg;
                        if (ctorArgsSyntax is { } argSyntaxList && i < argSyntaxList.Count)
                            CollapseExpression(argSyntaxList[i], defaultArg, scope, containingFunction, allowDefaultUnconstrained: true);
                    }
                }
            }

            string typeName = ctorTargetType.ToQualifiedString(context);
            string argListQualified = string.Join(", ", ctorArgTypes.Select(a => a.ToQualifiedString(context)));
            string argListLabel = string.Join(", ", ctorArgTypes.Select(a => a.ToLabelString(context, scope)));
            context.Diagnostics.ReportNoMatchingConstructor(
                ctorCall.GetSpan() ?? ctorCall.Type.GetSpan() ?? default,
                typeName,
                argListQualified,
                argListLabel,
                ctorCall.GetSource());
        }
    }

    private bool HasAnyDeclaredConstructor(Scope memberScope)
    {
        foreach (var sym in memberScope.Symbols.Values)
        {
            if (sym is FunctionSymbol m && ResolutionContext.IsConstructorMethod(context, m))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Searches <paramref name="memberScope"/> for a <c>Construct</c> overload compatible with <paramref name="ctorArgTypes"/>,
    /// collapsing literal arguments and recording the constructor reference if matched.
    /// </summary>
    /// <param name="creationNode">The object creation expression node.</param>
    /// <param name="ctorArgsSyntax">Optional syntax list of constructor arguments.</param>
    /// <param name="ctorSubs">Generic type parameter substitutions for the constructed type.</param>
    /// <param name="memberScope">The type or extension scope to search.</param>
    /// <param name="ctorArgTypes">Resolved argument types (updated in place when literals collapse).</param>
    /// <param name="callScope">The lexical scope at the creation call site.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns><see langword="true"/> if a matching <c>Construct</c> method was bound; otherwise <see langword="false"/>.</returns>
    private bool TryBindConstructInScope(
        Expression creationNode,
        SeparatedSyntaxList<Expression>? ctorArgsSyntax,
        Scope memberScope,
        Dictionary<SymbolHandle, TypeRef> ctorSubs,
        List<TypeRef> ctorArgTypes,
        Scope callScope,
        SymbolHandle containingFunction,
        bool isAsyncCtor = false)
    {
        foreach (var sym in memberScope.Symbols.Values)
        {
            if (sym is not FunctionSymbol m)
                continue;
            bool matchesCtorKind = isAsyncCtor
                ? ResolutionContext.IsAsyncConstructorMethod(context, m)
                : ResolutionContext.IsConstructorMethod(context, m);
            if (!matchesCtorKind)
                continue;

            bool hasReceiver = m.Parameters.Count > 0 &&
                context.GetParameterSymbol(m.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;
            int paramStart = hasReceiver ? 1 : 0;
            if (m.Parameters.Count - paramStart != ctorArgTypes.Count)
                continue;

            bool matches = true;
            for (int i = 0; i < ctorArgTypes.Count; i++)
            {
                if (context.GetParameterSymbol(m.Parameters[i + paramStart]) is { } param)
                {
                    var effParamType = ctorSubs.Count > 0 ? param.Type.Substitute(ctorSubs) : param.Type;
                    if (ctorArgTypes[i].IsLiteral)
                    {
                        if (!IsLiteralCompatibleWith(ctorArgTypes[i], effParamType))
                        {
                            matches = false;
                            break;
                        }
                    }
                    else if (!effParamType.IsAssignableFrom(ctorArgTypes[i], context) &&
                             !(ctorArgTypes[i].SpecialType is ReferenceSemanticType ctorArgRef &&
                               effParamType.IsAssignableFrom(ctorArgRef.ElementType, context)))
                    {
                        matches = false;
                        break;
                    }
                }
            }
            if (matches)
            {
                for (int i = 0; i < ctorArgTypes.Count; i++)
                {
                    if (ctorArgTypes[i].IsLiteral &&
                        ctorArgsSyntax is { } argSyntaxList &&
                        i < argSyntaxList.Count &&
                        context.GetParameterSymbol(m.Parameters[i + paramStart]) is { } param)
                    {
                        var effParamType = ctorSubs.Count > 0 ? param.Type.Substitute(ctorSubs) : param.Type;
                        CollapseExpression(argSyntaxList[i], effParamType, callScope, containingFunction);
                        ctorArgTypes[i] = effParamType;
                    }
                }
                context.ResolvedTree.AddReference(creationNode, FindHandle(m));
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves phase 1 of object/array creation: binds any custom <see cref="OperatorKind.New"/> allocation operator
    /// and computes both the allocation expression result type and the target type for constructor resolution.
    /// </summary>
    /// <param name="targetType">The syntactically specified target type.</param>
    /// <param name="allocArgsSyntax">Optional allocation argument syntax nodes.</param>
    /// <param name="allocArgTypes">Resolved types of the allocation arguments.</param>
    /// <param name="creationNode">The creation expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="allocResultType">Receives the resulting semantic type of the creation expression.</param>
    /// <param name="ctorTargetType">Receives the target type used for constructor resolution.</param>
    private void ResolveAllocationAndTarget(
        TypeRef targetType,
        SeparatedSyntaxList<Expression>? allocArgsSyntax,
        List<TypeRef> allocArgTypes,
        Expression creationNode,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef allocResultType,
        out TypeRef ctorTargetType)
    {
        FunctionSymbol? boundNewOperator = ResolveAllocationOperator(
            targetType,
            allocArgsSyntax,
            allocArgTypes,
            out var boundAllocReturnType,
            creationNode,
            scope,
            containingFunction);

        allocResultType = ResolveObjectCreationReturnType(
            targetType,
            boundNewOperator,
            boundAllocReturnType,
            creationNode,
            allocArgTypes,
            containingFunction);

        if (allocResultType.SpecialType is GenericSemanticType allocGen &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MaybeUninit, out var maybeUninitH) &&
            context.UnwrapAlias(allocGen.TargetHandle) == context.UnwrapAlias(maybeUninitH) &&
            allocGen.TypeArguments.Count == 1 &&
            allocGen.TypeArguments[0].Equals(targetType))
        {
            allocResultType = allocGen.TypeArguments[0];
        }

        ctorTargetType = targetType;
    }

    /// <summary>
    /// Searches <paramref name="targetType"/>, its extensions, and default trait implementations for an <see cref="OperatorKind.New"/>
    /// allocation operator matching the provided allocation arguments.
    /// </summary>
    /// <param name="targetType">The type being allocated.</param>
    /// <param name="allocArgsSyntax">Optional allocation argument syntax nodes.</param>
    /// <param name="allocArgTypes">Resolved allocation argument types.</param>
    /// <param name="resolvedReturnType">Receives the instantiated return type of the matched operator.</param>
    /// <param name="creationNode">The creation expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The matched allocation <see cref="FunctionSymbol"/>, or <see langword="null"/> if none matched.</returns>
    private FunctionSymbol? ResolveAllocationOperator(
        TypeRef targetType,
        SeparatedSyntaxList<Expression>? allocArgsSyntax,
        List<TypeRef> allocArgTypes,
        out TypeRef resolvedReturnType,
        Expression creationNode,
        Scope scope,
        SymbolHandle containingFunction)
    {
        resolvedReturnType = TypeRef.Unresolved;

        if (targetType.IsError || targetType.IsUnresolved || targetType.Handle is not { } rawTargetH)
            return null;

        var allocOpKind = DeclarationResolutionPass.IsManagedType(context, targetType)
            ? OperatorKind.ManagedNew
            : OperatorKind.New;
        if (!context.DiscoveredOperators.TryGetOperators(allocOpKind, out var candidates))
            return null;

        var unwrappedH = context.UnwrapAlias(rawTargetH);
        var targetSym = (Symbol?)context.GetTypeSymbol(unwrappedH) ?? context.GetSymbol(unwrappedH);
        if (targetSym is null)
            return null;

        var targetSubs = BuildGenericSubstitutionMap(targetType);
        var candidateScopes = new List<(Symbol Owner, Scope Scope, SpecificityTier Tier, Dictionary<SymbolHandle, TypeRef>? ExtSubs)>
        {
            (targetSym, GetOwnedScope(targetSym), SpecificityTier.DirectType, null)
        };
        var targetConformances = new List<TraitConformance>();
        context.CollectConformancesForTarget(unwrappedH, targetConformances);
        foreach (var conf in targetConformances)
        {
            if (context.GetSymbol(conf.OwnerHandle) is ExtensionSymbol ext)
            {
                Dictionary<SymbolHandle, TypeRef>? extSubs = null;
                scratchExtSubs.Clear();
                if (TryUnifyExtensionTarget(ext.TargetTypeRef, targetType, ext.GenericParameters, scratchExtSubs) && scratchExtSubs.Count > 0)
                    extSubs = new Dictionary<SymbolHandle, TypeRef>(scratchExtSubs);
                candidateScopes.Add((ext, ext.Scope, GetCandidateSpecificityTier(ext), extSubs));
            }
        }
        foreach (var ext in GetCandidateExtensionsForTarget(unwrappedH))
        {
            if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                continue;
            scratchExtSubs.Clear();
            if (TryUnifyExtensionTarget(ext.TargetTypeRef, targetType, ext.GenericParameters, scratchExtSubs) &&
                !candidateScopes.Any(cs => ReferenceEquals(cs.Owner, ext)))
            {
                var extSubs = scratchExtSubs.Count > 0 ? new Dictionary<SymbolHandle, TypeRef>(scratchExtSubs) : null;
                candidateScopes.Add((ext, ext.Scope, GetCandidateSpecificityTier(ext), extSubs));
            }
        }
        if (candidateScopes.Count > 1)
        {
            candidateScopes.Sort((a, b) =>
            {
                int tc = a.Tier.CompareTo(b.Tier);
                if (tc != 0) return tc;
                if (a.Owner is ExtensionSymbol ea && b.Owner is ExtensionSymbol eb)
                    return CompareExtensionSpecificity(context, ea, eb);
                return 0;
            });
        }

        // Check direct and extension scopes in strict specificity tier order first.
        foreach (var candScope in candidateScopes)
        {
            foreach (var candidate in candidates)
            {
                var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
                if (ifaceSym is null)
                    continue;

                bool targetImplementsIface = TypeRef.IsSubtypeOf(unwrappedH, candidate.TraitHandle, context) ||
                    targetConformances.Any(c =>
                        c.TraitHandle == candidate.TraitHandle || TypeRef.IsSubtypeOf(c.TraitHandle, candidate.TraitHandle, context)) ||
                    (candScope.Owner is ExtensionSymbol extOwner &&
                     extOwner.BaseTraits.Any(bt => bt.Handle is { } bh &&
                         (context.UnwrapAlias(bh) == candidate.TraitHandle || TypeRef.IsSubtypeOf(context.UnwrapAlias(bh), candidate.TraitHandle, context))));

                if (!targetImplementsIface)
                    continue;

                var candSubs = BuildTraitSubstitutionMap(unwrappedH, targetType, candidate.TraitHandle, ifaceSym);
                if (candScope.ExtSubs is { Count: > 0 } es)
                {
                    foreach (var kvp in es)
                        candSubs[kvp.Key] = kvp.Value;
                }

                foreach (var sym in candScope.Scope.Symbols.Values)
                {
                    if (sym is not FunctionSymbol method)
                        continue;

                    bool isMatch = method.Flags.HasFlag(FunctionFlags.TraitScoped)
                        ? method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name)
                        : context.GetFunctionSymbol(candidate.MethodHandle) is { } opM &&
                          method.Name.MatchesName(opM.Name);
                    if (!isMatch)
                        continue;

                    if (TryMatchAllocationCandidate(
                        method,
                        targetSubs,
                        candSubs,
                        allocArgsSyntax,
                        allocArgTypes,
                        creationNode,
                        scope,
                        containingFunction,
                        out resolvedReturnType))
                    {
                        return method;
                    }
                }
            }
        }

        // Check default trait method conformance entries after direct and extension scopes.
        foreach (var candidate in candidates)
        {
            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            bool targetImplementsIface = TypeRef.IsSubtypeOf(unwrappedH, candidate.TraitHandle, context) ||
                targetConformances.Any(c =>
                    c.TraitHandle == candidate.TraitHandle || TypeRef.IsSubtypeOf(c.TraitHandle, candidate.TraitHandle, context));
            if (!targetImplementsIface)
                continue;

            var candSubs = BuildTraitSubstitutionMap(unwrappedH, targetType, candidate.TraitHandle, ifaceSym);
            if (context.GetFunctionSymbol(candidate.MethodHandle) is { } ifaceOpMethod &&
                (!ifaceOpMethod.Flags.HasFlag(FunctionFlags.Intrinsic) && ifaceOpMethod.Syntax?.Body is not null and not FunctionEmptyBody))
            {
                if (TryMatchAllocationCandidate(
                    ifaceOpMethod,
                    targetSubs,
                    candSubs,
                    allocArgsSyntax,
                    allocArgTypes,
                    creationNode,
                    scope,
                    containingFunction,
                    out resolvedReturnType))
                {
                    return ifaceOpMethod;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Checks whether <paramref name="method"/> matches the allocation arity and allocation arguments,
    /// collapsing literals, recording implicit casts and references, and computing <paramref name="resolvedReturnType"/>.
    /// </summary>
    /// <param name="method">The candidate allocation operator method.</param>
    /// <param name="targetSubs">Generic substitutions for the target type.</param>
    /// <param name="ifaceSubs">Generic substitutions for the allocation trait.</param>
    /// <param name="allocArgsSyntax">Optional allocation argument syntax nodes.</param>
    /// <param name="allocArgTypes">Resolved allocation argument types.</param>
    /// <param name="creationNode">The creation expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="resolvedReturnType">Receives the instantiated return type on match.</param>
    /// <returns><see langword="true"/> if the candidate matches and was bound; otherwise <see langword="false"/>.</returns>
    private bool TryMatchAllocationCandidate(
        FunctionSymbol method,
        Dictionary<SymbolHandle, TypeRef> targetSubs,
        Dictionary<SymbolHandle, TypeRef> ifaceSubs,
        SeparatedSyntaxList<Expression>? allocArgsSyntax,
        List<TypeRef> allocArgTypes,
        Expression creationNode,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef resolvedReturnType)
    {
        resolvedReturnType = TypeRef.Unresolved;

        bool hasReceiver = method.Parameters.Count > 0 &&
            context.GetParameterSymbol(method.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;
        int paramStart = hasReceiver ? 1 : 0;
        if (method.Parameters.Count - paramStart != allocArgTypes.Count)
            return false;

        var mergedSubs = new Dictionary<SymbolHandle, TypeRef>(ifaceSubs);
        foreach (var kvp in targetSubs)
            mergedSubs[kvp.Key] = kvp.Value;

        List<(Expression Arg, FunctionSymbol Cast)>? pendingAllocCasts = null;
        for (int i = 0; i < allocArgTypes.Count; i++)
        {
            if (context.GetParameterSymbol(method.Parameters[i + paramStart]) is { } p)
            {
                var expectedParamType = mergedSubs.Count > 0 ? p.Type.Substitute(mergedSubs) : p.Type;
                if (allocArgTypes[i].IsLiteral && allocArgsSyntax is { } aArgsLit)
                {
                    if (!IsLiteralCompatibleWith(allocArgTypes[i], expectedParamType))
                        return false;
                    CollapseExpression(aArgsLit[i], expectedParamType, scope, containingFunction);
                }
                else if (!expectedParamType.IsAssignableFrom(allocArgTypes[i], context))
                {
                    if (TryResolveImplicitCast(allocArgTypes[i], expectedParamType, out var allocCast) &&
                        allocCast is not null && allocArgsSyntax is { } aArgsCast)
                    {
                        pendingAllocCasts ??= [];
                        pendingAllocCasts.Add((aArgsCast[i], allocCast));
                    }
                    else
                    {
                        return false;
                    }
                }
            }
        }

        if (pendingAllocCasts is not null)
        {
            foreach (var (argNode, allocCast) in pendingAllocCasts)
                context.ResolvedTree.AddSecondaryReference(argNode, FindHandle(allocCast));
        }

        var methodHandle = FindHandle(method);
        context.ResolvedTree.AddAllocationOperatorReference(creationNode, methodHandle);
        resolvedReturnType = mergedSubs.Count > 0 ? method.ReturnType.Substitute(mergedSubs) : method.ReturnType;
        return true;
    }

    /// <summary>
    /// Builds a substitution map from the generic parameters of <paramref name="ifaceSym"/> (including <c>this</c>)
    /// to the concrete type arguments supplied by <paramref name="concreteType"/>'s base types or conformances.
    /// </summary>
    /// <param name="concreteTypeHandle">The unwrapped handle of the implementing concrete type.</param>
    /// <param name="concreteType">The concrete semantic type.</param>
    /// <param name="ifaceHandle">The handle of the trait.</param>
    /// <param name="ifaceSym">The trait type symbol.</param>
    /// <returns>A mapping from trait generic parameter handles to concrete <see cref="TypeRef"/> values.</returns>
    private Dictionary<SymbolHandle, TypeRef> BuildTraitSubstitutionMap(
        SymbolHandle concreteTypeHandle,
        TypeRef concreteType,
        SymbolHandle ifaceHandle,
        TypeSymbol ifaceSym)
    {
        var result = new Dictionary<SymbolHandle, TypeRef>();
        if (ifaceSym.GenericParameters.Count == 0)
            return result;

        var targetSubs = BuildGenericSubstitutionMap(concreteType);
        if (context.GetSymbol(concreteTypeHandle) is TypeSymbol concreteTs)
        {
            foreach (var b in concreteTs.BaseTypes)
            {
                if (b.Handle is { } bh && context.UnwrapAlias(bh) == ifaceHandle)
                {
                    if (b.SpecialType is GenericSemanticType gst)
                    {
                        for (int i = 0; i < ifaceSym.GenericParameters.Count && i < gst.TypeArguments.Count; i++)
                        {
                            var arg = targetSubs.Count > 0 ? gst.TypeArguments[i].Substitute(targetSubs) : gst.TypeArguments[i];
                            result[ifaceSym.GenericParameters[i]] = arg;
                        }
                    }
                }
            }
        }

        var targetConformances = new List<TraitConformance>();
        context.CollectConformancesForTarget(concreteTypeHandle, targetConformances);
        foreach (var conf in targetConformances)
        {
            if (conf.TraitHandle == ifaceHandle && conf.TraitType.SpecialType is GenericSemanticType cgst)
            {
                for (int i = 0; i < ifaceSym.GenericParameters.Count && i < cgst.TypeArguments.Count; i++)
                {
                    var arg = targetSubs.Count > 0 ? cgst.TypeArguments[i].Substitute(targetSubs) : cgst.TypeArguments[i];
                    result[ifaceSym.GenericParameters[i]] = arg;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Determines the final return type of an object creation expression and validates value-type derivation and <c>Sized</c> constraints
    /// when no custom allocation operator is bound.
    /// </summary>
    /// <param name="targetType">The constructed target type.</param>
    /// <param name="boundNewOperator">The bound <see cref="OperatorKind.New"/> method, if any.</param>
    /// <param name="boundAllocReturnType">The instantiated return type of <paramref name="boundNewOperator"/>.</param>
    /// <param name="creationNode">The creation expression syntax node.</param>
    /// <param name="allocArgTypes">Resolved allocation argument types.</param>
    /// <returns>The resolved creation expression type, or <see cref="TypeRef.Error"/> on invalid creation.</returns>
    private TypeRef ResolveObjectCreationReturnType(
        TypeRef targetType,
        FunctionSymbol? boundNewOperator,
        TypeRef boundAllocReturnType,
        Expression creationNode,
        List<TypeRef> allocArgTypes,
        SymbolHandle containingFunction)
    {
        if (boundNewOperator is not null)
        {
            bool isClassAlloc = targetType.Handle is { } cH && context.GetSymbol(context.UnwrapAlias(cH)) switch
            {
                TypeSymbol ts => ts.TypeKind == TypeKind.Class,
                _ => false
            };
            if (isClassAlloc)
            {
                context.UsesManagedRuntime = true;
                if (containingFunction != default)
                    context.MarkCallableUsesManaged(containingFunction);

                if (!context.Options.AllowManaged && !IsInsideManagedOwnerCallable(containingFunction))
                {
                    context.Diagnostics.ReportManagedRuntimeDisabled(
                        creationNode.GetSpan() ?? default,
                        $"allocating class instance '{targetType.ToDisplayString(context)}' with 'new'",
                        creationNode.GetSource());
                }
            }

            if (!targetType.IsSized(context))
            {
                context.Diagnostics.ReportUnsizedTypeNotAllowed(
                    creationNode.GetSpan() ?? default,
                    targetType.ToDisplayString(context),
                    "in a 'new' expression",
                    creationNode.GetSource());
            }

            return boundAllocReturnType.IsResolved || boundAllocReturnType.IsSpecial ? boundAllocReturnType : boundNewOperator.ReturnType;
        }

        if (targetType.IsError || targetType.IsUnresolved)
            return targetType;

        if (targetType.IsFunction ||
            targetType.Kind is TypeRefKind.Slice or TypeRefKind.Array or TypeRefKind.Tuple)
        {
            if (allocArgTypes.Count > 0)
            {
                context.Diagnostics.ReportNoMatchingAllocationOperator(
                    creationNode.GetSpan() ?? default,
                    "new",
                    targetType.ToDisplayString(context),
                    DeclarationResolutionPass.IsManagedType(context, targetType)
                        ? KnownIntrinsics.OpManagedNew
                        : KnownIntrinsics.OpNew,
                    creationNode.GetSource());
                return TypeRef.Error;
            }
            return targetType;
        }

        bool isManagedTarget = DeclarationResolutionPass.IsManagedType(context, targetType);
        var requiredAllocOpKind = isManagedTarget ? OperatorKind.ManagedNew : OperatorKind.New;
        string requiredAllocOpName = isManagedTarget ? KnownIntrinsics.OpManagedNew : KnownIntrinsics.OpNew;

        if (!context.DiscoveredOperators.TryGetOperators(requiredAllocOpKind, out _))
        {
            context.Diagnostics.ReportMissingIntrinsicForSyntax(
                creationNode.GetSpan() ?? default,
                "'new' expression",
                requiredAllocOpName,
                creationNode.GetSource());
            return TypeRef.Error;
        }

        context.Diagnostics.ReportNoMatchingAllocationOperator(
            creationNode.GetSpan() ?? default,
            "new",
            targetType.ToDisplayString(context),
            requiredAllocOpName,
            creationNode.GetSource());
        return TypeRef.Error;
    }

    /// <summary>Checks whether <paramref name="type"/> is a built-in value-like structural type or derives from <paramref name="structH"/>.</summary>
    private bool IsDerivedFromStruct(TypeRef type, SymbolHandle structH)
    {
        if (type.IsFunction ||
            type.Kind is TypeRefKind.Slice or TypeRefKind.Array or TypeRefKind.Tuple or
            TypeRefKind.Reference or TypeRefKind.Pointer or TypeRefKind.Optional or TypeRefKind.Literal)
            return true;

        if (type.Handle is { } h)
        {
            var unwrapped = context.UnwrapAlias(h);
            if (TypeRef.IsSubtypeOf(unwrapped, structH, context))
                return true;
            if (context.GetGenericParameterSymbol(unwrapped) is { } gp)
                return gp.Constraints.Any(c => IsDerivedFromStruct(c, structH));
        }

        return false;
    }

    /// <summary>
    /// Resolves a direct struct initializer (<c>new T { f1 = v1, ... }</c>)
    /// without invoking a constructor, grouping complete piecewise initialization into one statement.
    /// </summary>
    private TypeRef ResolveObjectInitializer(ObjectInitializerExpression objInit, Scope scope, SymbolHandle containingFunction)
    {
        var targetType = ResolveTypeSyntax(objInit.Type, scope);

        var allocArgTypes = new List<TypeRef>();
        if (objInit.AllocationArguments is { } allocArgs)
        {
            foreach (var a in allocArgs)
                allocArgTypes.Add(ResolveExpression(a, scope, containingFunction));
        }

        ResolveAllocationAndTarget(
            targetType,
            objInit.AllocationArguments,
            allocArgTypes,
            objInit,
            scope,
            containingFunction,
            out TypeRef allocResultType,
            out TypeRef ctorTargetType);

        var structFields = CollectStructFields(ctorTargetType);
        Dictionary<SymbolHandle, TypeRef> genericSubs = BuildGenericSubstitutionMap(ctorTargetType);
        var initializedFields = new HashSet<SymbolHandle>();

        foreach (var entry in objInit.Initializer.Expressions)
        {
            if (entry is not AssignmentExpression assign || assign.EqualsOperator.Kind != TokenKind.Equals)
            {
                ResolveExpression(entry, scope, containingFunction);
                continue;
            }

            if (assign.LhsExpression is not IdentifierNameExpression fieldIdent)
            {
                ResolveExpression(assign.RhsExpression, scope, containingFunction);
                continue;
            }

            string fieldName = fieldIdent.Identifier.Value;
            FieldSymbol? matchedField = structFields.FirstOrDefault(f => f.Name.Text == fieldName);
            if (matchedField is null)
            {
                if (!targetType.IsError && !targetType.IsUnresolved)
                {
                    context.Diagnostics.ReportMemberNotFound(
                        fieldIdent.Identifier.Span,
                        fieldName,
                        targetType.ToQualifiedString(context),
                        labelTypeName: targetType.ToLabelString(context, scope),
                        source: objInit.GetSource());
                }
                ResolveExpression(assign.RhsExpression, scope, containingFunction);
                continue;
            }

            var fieldHandle = FindHandle(matchedField);
            context.ResolvedTree.AddReference(fieldIdent, fieldHandle);

            if (!initializedFields.Add(fieldHandle))
            {
                context.Diagnostics.ReportDuplicateInitializerField(
                    fieldIdent.Identifier.Span,
                    targetType.ToDisplayString(context),
                    fieldName,
                    objInit.GetSource());
            }

            var fieldType = genericSubs.Count > 0 ? matchedField.Type.Substitute(genericSubs) : matchedField.Type;
            if (!fieldType.IsInferred && !fieldType.IsUnresolved && !fieldType.IsError && !fieldType.IsLiteral)
                expectedExpressionTypes[assign.RhsExpression] = fieldType;

            var rhsType = ResolveExpression(assign.RhsExpression, scope, containingFunction);
            context.SetExpressionType(assign.LhsExpression, fieldType);
            context.SetExpressionType(assign, fieldType);

            if (rhsType.IsLiteral && !fieldType.IsError && !fieldType.IsUnresolved)
            {
                var collapsed = CollapseExpression(assign.RhsExpression, fieldType, scope, containingFunction);
                if (collapsed.IsError)
                {
                    context.Diagnostics.ReportAssignmentTypeMismatch(
                        assign.RhsExpression.GetSpan() ?? default,
                        rhsType.ToQualifiedString(context),
                        fieldType.ToQualifiedString(context),
                        rhsLabel: rhsType.ToLabelString(context, scope),
                        lhsLabel: fieldType.ToLabelString(context, scope),
                        source: objInit.GetSource());
                }
            }
            else if (!rhsType.IsError && !rhsType.IsUnresolved && !rhsType.IsInferred &&
                     !fieldType.IsError && !fieldType.IsUnresolved && !fieldType.IsInferred &&
                     !IsAssignableOrImplicitCast(fieldType, rhsType, assign.RhsExpression))
            {
                context.Diagnostics.ReportAssignmentTypeMismatch(
                    assign.RhsExpression.GetSpan() ?? default,
                    rhsType.ToQualifiedString(context),
                    fieldType.ToQualifiedString(context),
                    rhsLabel: rhsType.ToLabelString(context, scope),
                    lhsLabel: fieldType.ToLabelString(context, scope),
                    source: objInit.GetSource());
            }
            else if (!rhsType.IsError && !rhsType.IsUnresolved && !rhsType.IsInferred &&
                     !fieldType.IsError && !fieldType.IsUnresolved && !fieldType.IsInferred)
            {
                ValidateConformanceConversion(rhsType, fieldType, assign.RhsExpression, scope, containingFunction);
            }
        }

        // Verify all fields of ctorTargetType are covered
        if (!ctorTargetType.IsError && !ctorTargetType.IsUnresolved)
        {
            foreach (var field in structFields)
            {
                var fh = FindHandle(field);
                if (!initializedFields.Contains(fh))
                {
                    context.Diagnostics.ReportDirectInitializerMissingField(
                        objInit.Initializer.RightBrace.Span,
                        ctorTargetType.ToDisplayString(context),
                        field.Name.Text,
                        objInit.GetSource());
                }
            }
        }

        return allocResultType;
    }

    /// <summary>
    /// Collects all non-static fields declared across <paramref name="targetType"/> and its linearized base hierarchy.
    /// </summary>
    /// <param name="targetType">The struct or product type whose fields to collect.</param>
    /// <returns>The list of instance <see cref="FieldSymbol"/> entries in base-to-derived order.</returns>
    private List<FieldSymbol> CollectStructFields(TypeRef targetType)
    {
        var result = new List<FieldSymbol>();
        var seen = new HashSet<SymbolHandle>();
        if (targetType.Handle is not { } h)
            return result;

        var unwrapped = context.UnwrapAlias(h);
        var sym = context.GetSymbol(unwrapped);

        void AddFieldsFrom(SymbolHandle th)
        {
            if (!seen.Add(th))
                return;

            IReadOnlyList<SymbolHandle> fieldHandles = context.GetSymbol(th) switch
            {
                ProductTypeSymbol p => p.Fields,
                _ => []
            };
            foreach (var fh in fieldHandles)
            {
                if (context.GetFieldSymbol(fh) is { } fs && !fs.Flags.HasFlag(VariableFlags.Static))
                    result.Add(fs);
            }
        }

        IReadOnlyList<SymbolHandle> hierarchy = sym switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            _ => []
        };

        foreach (var bh in hierarchy)
            AddFieldsFrom(context.UnwrapAlias(bh));

        AddFieldsFrom(unwrapped);
        return result;
    }

    /// <summary>
    /// Builds a dictionary mapping generic parameter handles of <paramref name="targetType"/>'s symbol to its concrete generic type arguments.
    /// </summary>
    /// <param name="targetType">The generic semantic type to inspect.</param>
    /// <returns>A substitution map (empty if <paramref name="targetType"/> is not an instantiated generic type).</returns>
    private Dictionary<SymbolHandle, TypeRef> BuildGenericSubstitutionMap(TypeRef targetType)
    {
        var subs = new Dictionary<SymbolHandle, TypeRef>();
        if (targetType.Handle is not { } h)
            return subs;

        var sym = context.GetSymbol(context.UnwrapAlias(h));
        IReadOnlyList<SymbolHandle> gpHandles = sym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };
        if (gpHandles.Count == 0)
            return subs;

        IReadOnlyList<TypeRef>? args = targetType.SpecialType switch
        {
            GenericSemanticType gst => gst.TypeArguments,
            SliceSemanticType sl => [sl.ElementType],
            ArraySemanticType arr => [arr.ElementType],
            OptionalSemanticType opt => [opt.ElementType],
            PointerSemanticType ptr => [ptr.ElementType],
            ReferenceSemanticType rf => [rf.ElementType],
            _ => null
        };
        if (args is null)
            return subs;

        for (int i = 0; i < gpHandles.Count && i < args.Count; i++)
            subs[gpHandles[i]] = args[i];
        return subs;
    }

    /// <summary>
    /// Resolves a <c>default</c> expression from its explicit type annotation or expected contextual type, enforcing the <c>Sized</c> constraint.
    /// </summary>
    /// <param name="defaultExpr">The default expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <returns>The resolved default value type, or <see cref="TypeRef.Error"/> if the type cannot be inferred.</returns>
    private TypeRef ResolveDefaultExpression(DefaultExpression defaultExpr, Scope scope)
    {
        if (defaultExpr.ExplicitType is { } explicitType)
        {
            var resolved = ResolveTypeSyntax(explicitType, scope);
            if (!resolved.IsError && !resolved.IsUnresolved && !resolved.IsSized(context))
            {
                context.Diagnostics.ReportUnsizedTypeNotAllowed(
                    explicitType.GetSpan() ?? default,
                    resolved.ToDisplayString(context),
                    "in a 'default' expression",
                    defaultExpr.GetSource());
            }
            return resolved;
        }

        if (expectedExpressionTypes.TryGetValue(defaultExpr, out var expected) &&
            !expected.IsInferred && !expected.IsUnresolved && !expected.IsError && !expected.IsLiteral)
        {
            if (!expected.IsSized(context))
            {
                context.Diagnostics.ReportUnsizedTypeNotAllowed(
                    defaultExpr.DefaultKeyword.Span,
                    expected.ToDisplayString(context),
                    "in a 'default' expression",
                    defaultExpr.GetSource());
            }
            return expected;
        }

        context.Diagnostics.ReportCannotInferType(defaultExpr.DefaultKeyword.Span, "default", defaultExpr.GetSource());
        return TypeRef.Error;
    }

    /// <summary> Resolves the <c>self</c> type keyword when used in an expression position (e.g. <c>self.Make()</c> or <c>self.a = val</c>). </summary>
    private TypeRef ResolveSelfExpression(SelfExpression selfExpr, Scope scope, SymbolHandle containingFunction)
    {
        var resolvedSelf = context.ResolveEnclosingSelfType(scope, containingFunction, out var ownerH, out bool isTrait);
        if (resolvedSelf.IsError)
        {
            context.Diagnostics.ReportInvalidSelfTypeUsage(
                selfExpr.Keyword.Span,
                "outside a type or extension declaration",
                selfExpr.GetSource());
            return TypeRef.Error;
        }
        if (isTrait)
        {
            if (!inTraitConstantDefault)
            {
                context.Diagnostics.ReportInvalidSelfTypeUsage(
                    selfExpr.Keyword.Span,
                    "as a value or static receiver inside an trait",
                    selfExpr.GetSource());
                return TypeRef.Error;
            }
            if (ownerH != default)
            {
                context.ResolvedTree.AddReference(selfExpr, ownerH);
                return TypeRef.Resolved(ownerH);
            }
        }
        if (ownerH != default)
            context.ResolvedTree.AddReference(selfExpr, ownerH);
        return resolvedSelf;
    }

    /// <summary>
    /// Resolves an explicit type-cast expression (<c>&lt;expr as TargetType&gt;</c>).
    /// </summary>
    /// <param name="typeAs">The type-as expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <returns>The resolved target type.</returns>
    private TypeRef ResolveIs(IsExpression isExpr, Scope scope, SymbolHandle containingFunction)
    {
        var rawExprType = ResolveExpression(isExpr.Expression, scope, containingFunction);
        var rawTargetType = ResolveTypeSyntax(isExpr.Type, scope, isTraitBoundContext: IsNonIndirectionTypeSyntax(isExpr.Type));

        if (rawExprType.IsError || rawExprType.IsUnresolved || rawTargetType.IsError || rawTargetType.IsUnresolved)
            return boolType;

        bool isDerefAlias = false;
        var exprType = rawExprType;
        while (exprType.SpecialType is AliasSemanticType al)
        {
            isDerefAlias = true;
            exprType = al.TargetType;
        }

        bool isExplicitDynTarget = rawTargetType.SpecialType is DynSemanticType { IsExplicitDyn: true };
        var unwrappedTarget = TypeRef.UnwrapDyn(rawTargetType);
        bool targetIsTrait = rawTargetType.SpecialType is DynSemanticType ||
            (unwrappedTarget.Handle is { } tth && IsTraitSymbol(context, context.UnwrapAlias(tth)));

        bool hasGenericParam = ContainsGenericTypeParameter(exprType) || ContainsGenericTypeParameter(rawTargetType);
        bool isRuntimeCheck = false;
        bool? staticResult = null;
        SymbolHandle metadataFieldHandle = default;

        // 1. Unified Metadata<T>-field qualification rule (covers Reference, MutReference, Pointer, MutPointer, and user handles).
        TypeRef pointeeType = TypeRef.Unresolved;
        bool isMutCarrier = false;
        if (exprType.SpecialType is ReferenceSemanticType rf)
        {
            pointeeType = rf.ElementType;
            isMutCarrier = rf.IsMutable;
        }
        else if (exprType.SpecialType is PointerSemanticType pt)
        {
            pointeeType = pt.ElementType;
            isMutCarrier = pt.IsMutable;
        }
        else if (exprType.Handle is { } eh)
        {
            var unwrappedEh = context.UnwrapAlias(eh);
            var sym = context.GetSymbol(unwrappedEh);
            if (sym is TypeSymbol { TypeKind: TypeKind.Class })
            {
                isRuntimeCheck = true;
                pointeeType = exprType;
            }
            else if (sym is not null && !(context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Metadata, out var metaH) && unwrappedEh == metaH))
            {
                var metaFields = FindMetadataFields(exprType, unwrappedEh);
                if (metaFields.Count > 1)
                {
                    context.Diagnostics.ReportAmbiguousMetadataFieldsForIs(
                        isExpr.IsKeyword.Span,
                        exprType.ToDisplayString(context),
                        isExpr.GetSource());
                }
                else if (metaFields.Count == 1)
                {
                    metadataFieldHandle = metaFields[0].Handle;
                    pointeeType = metaFields[0].PointeeType;
                }
            }
        }

        if (!isRuntimeCheck && pointeeType.IsResolved)
        {
            var unwrappedPointee = TypeRef.UnwrapDyn(pointeeType);
            bool pointeeIsDynOrTrait = pointeeType.SpecialType is DynSemanticType ||
                (unwrappedPointee.Handle is { } ph && IsTraitSymbol(context, context.UnwrapAlias(ph)));
            bool pointeeIsUnsealedClass = unwrappedPointee.Handle is { } pch &&
                context.GetSymbol(context.UnwrapAlias(pch)) is TypeSymbol { TypeKind: TypeKind.Class } cls &&
                !cls.Flags.HasFlag(TypeFlags.Sealed);
            if (pointeeIsDynOrTrait || pointeeIsUnsealedClass)
                isRuntimeCheck = true;
        }
        else if (!isRuntimeCheck && exprType.SpecialType is DynSemanticType)
        {
            isRuntimeCheck = true;
            pointeeType = exprType;
        }

        if (!isRuntimeCheck && !hasGenericParam)
        {
            bool targetElemMatch = rawTargetType.Equals(rawExprType) ||
                rawTargetType.Equals(exprType) ||
                (exprType.SpecialType is ReferenceSemanticType rfCmp &&
                 (rawTargetType.Equals(rfCmp.ElementType) || unwrappedTarget.Equals(TypeRef.UnwrapDyn(rfCmp.ElementType)))) ||
                (isDerefAlias && unwrappedTarget.Equals(TypeRef.UnwrapDyn(exprType)));
            bool assignableStatic = rawTargetType.IsAssignableFrom(rawExprType, context) ||
                rawTargetType.IsAssignableFrom(exprType, context);
            staticResult = targetElemMatch || assignableStatic;
            context.Diagnostics.ReportConstantIsExpression(
                isExpr.IsKeyword.Span,
                rawExprType.ToDisplayString(context),
                rawTargetType.ToDisplayString(context),
                staticResult.Value,
                isExpr.GetSource());
        }

        // 2. Compute pattern binding type for `expr is Target name` / `*expr is T name`.
        TypeRef bindingType = rawTargetType;
        if (isDerefAlias && !targetIsTrait && rawTargetType.SpecialType is not (ReferenceSemanticType or PointerSemanticType or DynSemanticType))
        {
            bindingType = rawTargetType;
        }
        else if (targetIsTrait)
        {
            // All trait instances outside generics are dynamic.
            var dynTrait = rawTargetType.SpecialType is DynSemanticType ? rawTargetType : TypeRef.Dyn(unwrappedTarget, isExplicitDyn: isExplicitDynTarget);
            bindingType = TypeRef.Reference(dynTrait, isMutable: isMutCarrier);
        }
        else if (isExplicitDynTarget && rawTargetType.SpecialType is DynSemanticType dynT)
        {
            bindingType = dynT.TargetType.SpecialType is ReferenceSemanticType
                ? rawTargetType
                : TypeRef.Reference(rawTargetType, isMutable: isMutCarrier);
        }
        else if (rawTargetType.SpecialType is ReferenceSemanticType)
        {
            bindingType = rawTargetType;
        }
        else if (!isDerefAlias && exprType.SpecialType is ReferenceSemanticType or PointerSemanticType)
        {
            // `expr is T` on a reference binds thin `T&` (strips fat metadata unless `dyn T&` was written).
            bindingType = TypeRef.Reference(unwrappedTarget, isMutable: isMutCarrier);
        }

        SymbolHandle bindingHandle = default;
        if (isExpr.PatternBinding is not null &&
            context.ResolvedTree.TryGetReference(isExpr, out var existingBind))
        {
            LocalVariableSymbol? bindSym = context.GetSymbol(existingBind) as LocalVariableSymbol;
            if (bindSym is null && existingBind.RowIndex >= 0)
            {
                int idx = existingBind.RowIndex;
                var ownerLocals = containingFunction.Kind switch
                {
                    SymbolKind.Function => context.GetFunctionSymbol(containingFunction)?.LocalVariables,
                    _ => null
                };
                if (ownerLocals is not null && idx < ownerLocals.Count)
                    bindSym = ownerLocals[idx];
            }
            if (bindSym is not null)
            {
                bindSym.Type = bindingType;
                bindingHandle = existingBind;
            }
        }

        context.ResolvedTree.SetIsCheckInfo(
            isExpr,
            new ResolvedTree.IsCheckInfo(
                TargetType: unwrappedTarget,
                StaticResult: staticResult,
                BindingType: bindingType,
                BindingHandle: bindingHandle,
                MetadataFieldHandle: metadataFieldHandle,
                IsDerefValueBinding: isDerefAlias && !targetIsTrait && rawTargetType.SpecialType is not (ReferenceSemanticType or PointerSemanticType or DynSemanticType),
                KeepFatMetadata: isExplicitDynTarget || targetIsTrait));

        return boolType;
    }

    private List<(SymbolHandle Handle, TypeRef PointeeType)> FindMetadataFields(TypeRef ownerType, SymbolHandle typeHandle)
    {
        var results = new List<(SymbolHandle Handle, TypeRef PointeeType)>();
        if (!context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Metadata, out var metaHandle))
            return results;

        var sym = context.GetSymbol(typeHandle);
        if (sym is null)
            return results;

        Dictionary<SymbolHandle, TypeRef>? ownerSubst = null;
        if (ownerType.SpecialType is GenericSemanticType ownerGst && ownerGst.TypeArguments.Count > 0)
        {
            IReadOnlyList<SymbolHandle> gpHandles = sym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                _ => []
            };
            if (gpHandles.Count > 0)
            {
                ownerSubst = new Dictionary<SymbolHandle, TypeRef>();
                int n = System.Math.Min(gpHandles.Count, ownerGst.TypeArguments.Count);
                for (int i = 0; i < n; i++)
                    ownerSubst[gpHandles[i]] = ownerGst.TypeArguments[i];
            }
        }

        var scope = GetOwnedScope(sym);
        foreach (var member in scope.Symbols.Values)
        {
            if (member is FieldSymbol fs &&
                fs.Type.Handle is { } fh &&
                context.UnwrapAlias(fh) == metaHandle &&
                fs.Type.SpecialType is GenericSemanticType gst &&
                gst.TypeArguments.Count == 1)
            {
                var pointee = ownerSubst is { Count: > 0 }
                    ? SubstituteTypeRef(gst.TypeArguments[0], ownerSubst, context)
                    : gst.TypeArguments[0];
                results.Add((FindHandle(fs), pointee));
            }
        }
        return results;
    }

    private bool ContainsGenericTypeParameter(TypeRef type)
    {
        if (type.Handle is { } h && context.GetGenericParameterSymbol(context.UnwrapAlias(h)) is not null)
            return true;
        return type.SpecialType switch
        {
            ReferenceSemanticType r => ContainsGenericTypeParameter(r.ElementType),
            PointerSemanticType p => ContainsGenericTypeParameter(p.ElementType),
            AliasSemanticType a => ContainsGenericTypeParameter(a.TargetType),
            DynSemanticType d => ContainsGenericTypeParameter(d.TargetType),
            OptionalSemanticType o => ContainsGenericTypeParameter(o.ElementType),
            SliceSemanticType s => ContainsGenericTypeParameter(s.ElementType),
            ArraySemanticType ar => ContainsGenericTypeParameter(ar.ElementType),
            GenericSemanticType g => g.TypeArguments.Any(ContainsGenericTypeParameter),
            _ => false
        };
    }

    private TypeRef ResolveTypeAs(TypeAsExpression typeAs, Scope scope, SymbolHandle containingFunction)
    {
        context.TryPrebindConformanceTrait(typeAs.TraitType, scope);
        var moduleQualifier = ResolutionContext.ExtractModuleQualifier(typeAs.TraitType);
        var ifaceType = ResolveTypeSyntax(typeAs.TraitType, scope, reportDiagnostics: false, isTraitBoundContext: true);
        var targetType = ResolveTypeSyntax(typeAs.TargetType, scope);

        if (ifaceType.IsError || ifaceType.IsUnresolved)
        {
            ResolveTypeSyntax(typeAs.TraitType, scope, reportDiagnostics: true, isTraitBoundContext: true);
            return targetType;
        }

        if (!targetType.IsError && !targetType.IsUnresolved &&
            ifaceType.Handle is { } ih && IsTraitSymbol(context, ih))
        {
            var conf = ValidateConformanceConversion(
                targetType,
                ifaceType,
                typeAs,
                scope,
                containingFunction,
                moduleQualifier,
                out var status);
            if (conf is not null)
            {
                if (!conf.TraitType.Equals(ifaceType) || !conf.TargetType.Equals(targetType))
                {
                    var specialized = new TraitConformance(
                        conf.SerialId,
                        targetType,
                        ifaceType,
                        conf.TraitHandle,
                        conf.Accessibility,
                        conf.OwnerHandle,
                        conf.IsExtension,
                        conf.ModuleName,
                        conf.ModuleProjectId,
                        conf.Syntax,
                        conf.DerivedTraitTemplate,
                        conf.InheritedFromTypeHandle);
                    foreach (var kv in conf.MethodMap)
                        specialized.MethodMap[kv.Key] = kv.Value;
                    return TypeRef.Conformance(targetType, specialized);
                }
                return TypeRef.Conformance(targetType, conf);
            }

            if (status is ResolutionContext.ConformanceLookupStatus.Inaccessible
                or ResolutionContext.ConformanceLookupStatus.Ambiguous
                or ResolutionContext.ConformanceLookupStatus.AmbiguousModule)
            {
                return TypeRef.Error;
            }

            if (moduleQualifier is null &&
                context.CreateVirtualGenericParameterConformance(targetType, ifaceType, scope, containingFunction) is { } virtualConf)
            {
                return TypeRef.Conformance(targetType, virtualConf);
            }
        }

        return targetType;
    }

    /// <summary>Checks whether <paramref name="syntax"/> (unwrapping grouping parentheses) is a direct named, qualified, or generic type without indirection modifiers.</summary>
    private static bool IsNonIndirectionTypeSyntax(TypeSyntax syntax)
    {
        while (syntax is GroupedType g)
            syntax = g.InnerType;

        return syntax is SimpleType or QualifiedType or GenericType or ScopeQualifiedType;
    }

    /// <summary>
    /// Resolves a cast expression (<c>expr as TargetType</c>).
    /// </summary>
    /// <param name="asExpr">The as-expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <returns>The resolved target type.</returns>
    private TypeRef ResolveAs(AsExpression asExpr, Scope scope, SymbolHandle containingFunction)
    {
        context.TryPrebindConformanceTrait(asExpr.Type, scope);
        var moduleQualifier = ResolutionContext.ExtractModuleQualifier(asExpr.Type);

        if (IsNonIndirectionTypeSyntax(asExpr.Type))
        {
            var probeTarget = ResolveTypeSyntax(asExpr.Type, scope, reportDiagnostics: false, isTraitBoundContext: true);
            if (!probeTarget.IsError && !probeTarget.IsUnresolved &&
                probeTarget.Handle is { } ph && IsTraitSymbol(context, ph))
            {
                var ifaceExprType = ResolveExpression(asExpr.Expression, scope, containingFunction);
                if (ifaceExprType.IsError || ifaceExprType.IsUnresolved || ifaceExprType.IsInferred)
                    return probeTarget;

                // Unwrap lvalue alias (`*r as Trait`, `(*this as Trait).Method()`) to its target type.
                while (ifaceExprType.SpecialType is AliasSemanticType aliasCast)
                    ifaceExprType = aliasCast.TargetType;

                // For member-style `expr.<Trait>.Method()`, also peel Reference<T> like ordinary `.` member access.
                if (asExpr.AsKeyword.Kind == TokenKind.Dot)
                {
                    while (ifaceExprType.SpecialType is ReferenceSemanticType refCast)
                        ifaceExprType = refCast.ElementType;
                }

                var conf = ValidateConformanceConversion(
                    ifaceExprType,
                    probeTarget,
                    asExpr,
                    scope,
                    containingFunction,
                    moduleQualifier,
                    out var ifaceStatus);
                if (conf is not null)
                {
                    if (!conf.TraitType.Equals(probeTarget) || !conf.TargetType.Equals(ifaceExprType))
                    {
                        var specialized = new TraitConformance(
                            conf.SerialId,
                            ifaceExprType,
                            probeTarget,
                            conf.TraitHandle,
                            conf.Accessibility,
                            conf.OwnerHandle,
                            conf.IsExtension,
                            conf.ModuleName,
                            conf.ModuleProjectId,
                            conf.Syntax,
                            conf.DerivedTraitTemplate,
                            conf.InheritedFromTypeHandle);
                        foreach (var kv in conf.MethodMap)
                            specialized.MethodMap[kv.Key] = kv.Value;
                        return TypeRef.Conformance(ifaceExprType, specialized);
                    }
                    return TypeRef.Conformance(ifaceExprType, conf);
                }

                if (ifaceStatus is ResolutionContext.ConformanceLookupStatus.Inaccessible
                    or ResolutionContext.ConformanceLookupStatus.Ambiguous
                    or ResolutionContext.ConformanceLookupStatus.AmbiguousModule)
                    return TypeRef.Error;

                if (moduleQualifier is null &&
                    ifaceStatus is ResolutionContext.ConformanceLookupStatus.NotApplicable or ResolutionContext.ConformanceLookupStatus.NotFound &&
                    context.CreateVirtualGenericParameterConformance(ifaceExprType, probeTarget, scope, containingFunction) is { } virtualConf)
                {
                    return TypeRef.Conformance(ifaceExprType, virtualConf);
                }

                if (TryResolveCastOperator(OperatorKind.ExplicitCast, ifaceExprType, probeTarget, out var ifaceCastMethod) ||
                    TryResolveImplicitCast(ifaceExprType, probeTarget, out ifaceCastMethod))
                {
                    if (ifaceCastMethod is not null)
                        context.ResolvedTree.AddReference(asExpr, FindHandle(ifaceCastMethod));
                    return probeTarget;
                }

                if (probeTarget.IsAssignableFrom(ifaceExprType, context))
                {
                    CheckBoxingOrManagedBoundary(ifaceExprType, probeTarget, asExpr, containingFunction);
                    return probeTarget;
                }

                ReportInvalidAsCast(asExpr, ifaceExprType, probeTarget, scope);
                return TypeRef.Error;
            }
        }

        var targetType = ResolveTypeSyntax(asExpr.Type, scope);
        if (!targetType.IsError && !targetType.IsUnresolved)
            expectedExpressionTypes[asExpr.Expression] = targetType;

        var exprType = ResolveExpression(asExpr.Expression, scope, containingFunction);
        if (exprType.IsError || exprType.IsUnresolved || exprType.IsInferred ||
            targetType.IsError || targetType.IsUnresolved || targetType.IsInferred)
            return targetType;

        // Unwrap lvalue alias (`*r as Target`) so casts operate on the referenced value type.
        while (exprType.SpecialType is AliasSemanticType aliasExpr)
            exprType = aliasExpr.TargetType;

        if (asExpr.AsKeyword.Kind == TokenKind.Dot)
        {
            while (exprType.SpecialType is ReferenceSemanticType refExpr)
                exprType = refExpr.ElementType;
        }

        if (TryResolveCastOperator(OperatorKind.ExplicitCast, exprType, targetType, out var explicitCastMethod) ||
            TryResolveImplicitCast(exprType, targetType, out explicitCastMethod))
        {
            if (explicitCastMethod is not null)
                context.ResolvedTree.AddReference(asExpr, FindHandle(explicitCastMethod));
            return targetType;
        }

        if (exprType.IsLiteral)
        {
            if (targetType.IsAssignableFrom(exprType, context))
            {
                var collapsed = CollapseExpression(asExpr.Expression, targetType, scope, containingFunction, suppressUnboundedLiteralWarning: true);
                return collapsed.IsError ? TypeRef.Error : targetType;
            }

            var defaultLitType = CollapseLiteralToDefault(exprType);
            if (!defaultLitType.IsError && !defaultLitType.IsInferred && !defaultLitType.IsUnresolved &&
                (TryResolveCastOperator(OperatorKind.ExplicitCast, defaultLitType, targetType, out var litCastMethod) ||
                 TryResolveImplicitCast(defaultLitType, targetType, out litCastMethod)))
            {
                var collapsed = CollapseExpression(asExpr.Expression, defaultLitType, scope, containingFunction, suppressUnboundedLiteralWarning: true);
                if (collapsed.IsError)
                    return TypeRef.Error;
                if (litCastMethod is not null)
                    context.ResolvedTree.AddReference(asExpr, FindHandle(litCastMethod));
                return targetType;
            }
        }

        if (TypeRef.IsNonContiguousSplitBase(targetType, exprType, context, out var splitBaseName))
        {
            context.Diagnostics.ReportNonContiguousBaseConversion(
                asExpr.GetSpan() ?? default,
                splitBaseName!,
                asExpr.GetSource());
            return targetType;
        }

        ValidateConformanceConversion(
            exprType,
            targetType,
            asExpr,
            scope,
            containingFunction,
            moduleQualifier,
            out var lookupStatus);

        if (lookupStatus == ResolutionContext.ConformanceLookupStatus.Found)
            return targetType;

        if (lookupStatus is ResolutionContext.ConformanceLookupStatus.Inaccessible
            or ResolutionContext.ConformanceLookupStatus.Ambiguous
            or ResolutionContext.ConformanceLookupStatus.AmbiguousModule)
            return TypeRef.Error;

        if (IsBuiltInAsCastCompatible(exprType, targetType))
        {
            CheckBoxingOrManagedBoundary(exprType, targetType, asExpr, containingFunction);
            return targetType;
        }

        ReportInvalidAsCast(asExpr, exprType, targetType, scope);
        return TypeRef.Error;
    }

    /// <summary>Reports an invalid cast diagnostic (<c>MH2009</c>) for an <c>as</c> expression.</summary>
    private void ReportInvalidAsCast(AsExpression asExpr, TypeRef exprType, TypeRef targetType, Scope scope) =>
        context.Diagnostics.ReportInvalidCast(
            asExpr.AsKeyword.Span,
            exprType.ToQualifiedString(context),
            targetType.ToQualifiedString(context),
            sourceLabel: exprType.ToLabelString(context, scope),
            targetLabel: targetType.ToLabelString(context, scope),
            source: asExpr.GetSource());

    /// <summary>
    /// Checks whether <paramref name="srcType"/> can be cast to <paramref name="dstType"/> via built-in assignability or pointer mutability conversions.
    /// </summary>
    /// <param name="srcType">The source type.</param>
    /// <param name="dstType">The destination type.</param>
    /// <returns><see langword="true"/> if built-in <c>as</c>-cast rules allow the conversion; otherwise <see langword="false"/>.</returns>
    private bool IsBuiltInAsCastCompatible(TypeRef srcType, TypeRef dstType)
    {
        if (dstType.IsAssignableFrom(srcType, context))
            return true;

        while (srcType.SpecialType is AliasSemanticType sa)
            srcType = sa.TargetType;
        while (dstType.SpecialType is AliasSemanticType da)
            dstType = da.TargetType;

        return IsUnionWideningCastCompatible(srcType, dstType);
    }

    /// <summary>
    /// Allows lossless widening <c>as</c>-casts between anonymous and nominal unions
    /// (such as <c>(A | B) as U</c>, <c>U as (A | B | C)</c>, <c>U1 as U2</c>, or <c>(A | B) as (A | B | C)</c>)
    /// when every source variant maps unambiguously to a destination variant with matching tagness.
    /// </summary>
    private bool IsUnionWideningCastCompatible(TypeRef srcType, TypeRef dstType)
    {
        if (!TryExtractUnionConstituents(srcType, out var srcVariants, out bool srcUntagged) ||
            !TryExtractUnionConstituents(dstType, out var dstVariants, out bool dstUntagged))
        {
            return false;
        }

        if (srcUntagged != dstUntagged || srcVariants.Count == 0)
            return false;

        foreach (var srcVariant in srcVariants)
        {
            int matches = 0;
            foreach (var dstVariant in dstVariants)
            {
                if (dstVariant.Equals(srcVariant))
                    matches++;
            }
            if (matches != 1)
                return false;
        }

        return true;
    }

    /// <summary> Extracts variant constituent types and untagged status for an anonymous or nominal <c>union</c> type. </summary>
    private bool TryExtractUnionConstituents(TypeRef type, out IReadOnlyList<TypeRef> variants, out bool isUntagged)
    {
        isUntagged = false;
        if (type.SpecialType is UntaggedSemanticType ut)
        {
            isUntagged = true;
            type = ut.InnerType;
        }

        if (type.SpecialType is UnionSemanticType unionSem)
        {
            variants = unionSem.Variants;
            isUntagged = isUntagged || unionSem.IsUntagged;
            return true;
        }

        if (type.Handle is { } h)
        {
            var unwrappedH = context.UnwrapAlias(h);
            var sym = context.GetSymbol(unwrappedH);
            if (sym is ISumTypeSymbol sumSym &&
                sym is TypeSymbol tsUnion && tsUnion.TypeKind == TypeKind.Union)
            {
                var typeFlags = ((TypeSymbol)sym).Flags;
                if (typeFlags.HasFlag(TypeFlags.Untagged))
                    isUntagged = true;

                if (type.SpecialType is GenericSemanticType gst &&
                    sym is TypeSymbol ts &&
                    ResolutionContext.BuildGenericSubstitutionForVariadic(context, ts.GenericParameters, gst.TypeArguments) is { } subs)
                {
                    variants = sumSym.UnionConstituents.Select(v => v.Substitute(subs)).ToList();
                }
                else
                {
                    variants = sumSym.UnionConstituents;
                }
                return true;
            }
        }

        variants = [];
        return false;
    }

    /// <summary>
    /// Resolves a type syntax node to a semantic <see cref="TypeRef"/> by querying the lexical scope.
    /// </summary>
    private TypeRef ResolveTypeSyntax(TypeSyntax syntax, Scope scope, bool reportDiagnostics = true, bool isTraitBoundContext = false, bool isDynTargetContext = false, AliasAllowance allowAlias = AliasAllowance.None)
    {
        var result = ResolveTypeSyntaxCore(syntax, scope, reportDiagnostics, isTraitBoundContext, isDynTargetContext, allowAlias);
        context.ResolvedTree.AddResolvedType(syntax, result, overwrite: reportDiagnostics);
        return result;
    }

    /// <summary>
    /// Core recursive dispatcher that resolves any <see cref="TypeSyntax"/> node (grouped, generic arguments, function types, unions,
    /// tuples, modified/prefix-modified types, conformance/scope-qualified types, and named types) into a semantic <see cref="TypeRef"/>.
    /// </summary>
    /// <param name="syntax">The type syntax node to resolve.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="reportDiagnostics">Whether to emit diagnostics on unresolved or invalid type syntax.</param>
    /// <param name="isTraitBoundContext">Whether resolution occurs inside a trait/trait bound where <c>this</c> generic defaults apply.</param>
    /// <param name="isDynTargetContext">Whether resolution occurs directly under a <c>dyn</c> modifier.</param>
    /// <param name="allowAlias">Specifies which alias type modifiers are permitted in the current declaration context.</param>
    /// <returns>The resolved semantic <see cref="TypeRef"/>.</returns>
    private TypeRef ResolveTypeSyntaxCore(TypeSyntax syntax, Scope scope, bool reportDiagnostics = true, bool isTraitBoundContext = false, bool isDynTargetContext = false, AliasAllowance allowAlias = AliasAllowance.None)
    {
        if (syntax is GroupedType grouped)
        {
            return ResolveTypeSyntax(grouped.InnerType, scope, reportDiagnostics, isTraitBoundContext, isDynTargetContext, allowAlias);
        }

        if (syntax is ConstGenericArgument constGenArg)
        {
            return ResolveExpression(constGenArg.Expression, scope, default);
        }

        if (syntax is NamedExpressionGenericArgument namedGenArg)
        {
            var partName = new SymbolName(new SymbolPart(namedGenArg.Expression.Identifier));
            var typeSyms = scope.ResolveType(partName);
            if (typeSyms.Count > 0)
            {
                var h = typeSyms[0].Handle;
                context.ResolvedTree.AddReference(namedGenArg.Expression, h);
                context.ResolvedTree.AddReference(namedGenArg, h);
                var res = TypeRef.Resolved(h);
                if (HasUninstantiatedSelfDefaultGenericParameter(h, isTraitBoundContext, out var missingParamName))
                {
                    if (reportDiagnostics)
                        context.Diagnostics.ReportMissingGenericArguments(namedGenArg.GetSpan() ?? default, context.GetSymbol(h)?.Name.Text ?? res.ToDisplayString(context), missingParamName, isLiteralParam: false, namedGenArg.GetSource());
                    return TypeRef.Error;
                }
                return res;
            }

            var valSyms = scope[partName];
            if (valSyms.Count > 0)
            {
                var (vh, valSym) = valSyms[0];
                context.ResolvedTree.AddReference(namedGenArg.Expression, vh);
                context.ResolvedTree.AddReference(namedGenArg, vh);
                if (valSym is ConstantSymbol cs && cs.Value.Kind != ConstantValueKind.None)
                    return TypeRef.Literal(CompileTimeLiteralKind.Int, cs.Value.ToString() ?? string.Empty);
                return GetTypeFromSymbol(valSym);
            }

            return TypeRef.Unresolved;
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
                var inner = ResolveTypeSyntax(forallSyntax.InnerType, scope, reportDiagnostics);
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
            var packType = ResolveTypeSyntax(packIdx.PackType, scope, reportDiagnostics);
            var idxType = ResolveExpression(packIdx.IndexExpression, scope, default);
            var (constIdx, idxParamH, idxDisplay) = TryExtractExprPackIndexInfo(packIdx.IndexExpression, idxType);

            if (reportDiagnostics && ResolutionContext.ContainsAnyGenericParameter(context, packType, out var anyParam))
            {
                context.Diagnostics.ReportInvalidAnyGenericParameterUsage(
                    packIdx.PackType.GetSpan() ?? packIdx.GetSpan() ?? default,
                    anyParam,
                    "as a pack indexing target",
                    packIdx.GetSource());
                return TypeRef.Error;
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
            TypeRef ret = fnSyntax.ArrowToken is not null
                ? ResolveTypeSyntax(fnSyntax.ReturnType, scope, reportDiagnostics)
                : TypeRef.EmptyTuple;
            var paramTypes = new List<TypeRef>(fnSyntax.ParameterTypes.Count);
            foreach (var p in fnSyntax.ParameterTypes)
                paramTypes.Add(ResolveTypeSyntax(p, scope, reportDiagnostics));
            context.RecordIntrinsicTypeReference(fnSyntax, KnownIntrinsics.Function);
            return TypeRef.Function(ret, paramTypes);
        }

        if (syntax is TraitCombinationType traitComb)
        {
            var primary = ResolveTypeSyntax(traitComb.PrimaryType, scope, reportDiagnostics);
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
                if (!Inference.ObjectSafetyValidator.IsObjectSafe(context, uPrimH, out var objReason, out _, primary.AsDyn?.AssociatedBindings))
                {
                    context.Diagnostics.ReportTraitNotObjectSafe(
                        traitComb.PrimaryType.GetSpan() ?? default,
                        primary.ToDisplayString(context),
                        objReason!,
                        traitComb.GetSource());
                }
            }

            var composed = new List<TypeRef>();
            var negBounds = new List<TypeRef>();
            foreach (var add in traitComb.AdditionalBounds)
            {
                var bt = ResolveTypeSyntax(add.Type, scope, reportDiagnostics);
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
                    var vt = ResolveTypeSyntax(elem.Type, scope, reportDiagnostics);
                    if (reportDiagnostics && !vt.IsError && !vt.IsSized(context))
                        context.Diagnostics.ReportUnsizedTypeNotAllowed(elem.Type.GetSpan() ?? default, vt.ToDisplayString(context), "as a union variant", elem.Type.GetSource());
                    string? variantName = elem.Name?.Value;
                    if (variantName is not null)
                    {
                        if (seenNames.TryGetValue(variantName, out var prevType) && !prevType.Equals(vt) && !prevType.IsError && !vt.IsError)
                        {
                            if (reportDiagnostics)
                                context.Diagnostics.ReportDuplicateNamedUnionVariant(elem.Name!.Span, variantName, elem.Name.Source);
                            continue;
                        }
                        seenNames[variantName] = vt;
                    }
                    namedEntries.Add(new UnionVariantEntry(variantName, vt));
                }
                return TypeRef.Union(namedEntries, isUntagged: false);
            }

            var variants = new List<TypeRef>(union.Variants.Count);
            foreach (var v in union.Variants)
            {
                var vt = ResolveTypeSyntax(v, scope, reportDiagnostics);
                if (reportDiagnostics && !vt.IsError && !vt.IsSized(context))
                    context.Diagnostics.ReportUnsizedTypeNotAllowed(v.GetSpan() ?? default, vt.ToDisplayString(context), "as a union variant", v.GetSource());
                variants.Add(vt);
            }
            return TypeRef.Union(variants, isUntagged: false);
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
                elements.Add(new TupleElement(ResolveTypeSyntax(elem.Type, scope, reportDiagnostics), elem.Name?.Value));
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupleHandle);
            context.RecordIntrinsicTypeReference(tuple, KnownIntrinsics.Tuple);
            return TypeRef.Tuple(elements, tupleHandle != default ? tupleHandle : null);
        }

        if (syntax is ModifiedType modified)
        {
            if (modified.Modifier is PointerTypeModifier ptrMod)
            {
                if (CheckAndReportInvalidDynIndirection(modified.Type, modified, reportDiagnostics))
                    return TypeRef.Error;
                var innerPtr = ResolveTypeSyntax(modified.Type, scope, reportDiagnostics, isDynTargetContext: isDynTargetContext);
                context.RecordIntrinsicTypeReference(ptrMod, ptrMod.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer);
                return TypeRef.Pointer(innerPtr, ptrMod.IsMutable);
            }

            if (modified.Modifier is ReferenceTypeModifier refMod)
            {
                if (CheckAndReportInvalidDynIndirection(modified.Type, modified, reportDiagnostics))
                    return TypeRef.Error;
                var innerRef = ResolveTypeSyntax(modified.Type, scope, reportDiagnostics, isDynTargetContext: isDynTargetContext);
                var refLt = context.ResolveLifetimeToken(refMod.Lifetime, scope, refMod, reportDiagnostics);
                context.RecordIntrinsicTypeReference(refMod, refMod.IsOut ? KnownIntrinsics.OutReference : (refMod.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference));
                return TypeRef.Reference(innerRef, refMod.IsMutable, refLt, isOut: refMod.IsOut);
            }

            var inner = ResolveTypeSyntax(modified.Type, scope, reportDiagnostics);
            if (modified.Modifier is OptionalTypeModifier optMod)
            {
                if (reportDiagnostics && !inner.IsError && !inner.IsSized(context))
                    context.Diagnostics.ReportGenericConstraintNotSized(modified.Type.GetSpan() ?? default, inner.ToDisplayString(context), "T", KnownIntrinsics.Optional, "Sized", modified.GetSource());
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH);
                context.RecordIntrinsicTypeReference(optMod, KnownIntrinsics.Optional);
                return TypeRef.Optional(inner, optH != default ? optH : null);
            }

            if (modified.Modifier is SliceTypeModifier sliceMod)
            {
                if (reportDiagnostics && !inner.IsError && !inner.IsSized(context))
                    context.Diagnostics.ReportGenericConstraintNotSized(modified.Type.GetSpan() ?? default, inner.ToDisplayString(context), "T", KnownIntrinsics.Slice, "Sized", modified.GetSource());
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH);
                context.RecordIntrinsicTypeReference(sliceMod, KnownIntrinsics.Slice);
                return TypeRef.Slice(inner, sliceMod.Dimension, sliceH != default ? sliceH : null);
            }

            if (modified.Modifier is ArrayTypeModifier arrMod)
            {
                if (reportDiagnostics && !inner.IsError && !inner.IsSized(context))
                    context.Diagnostics.ReportGenericConstraintNotSized(modified.Type.GetSpan() ?? default, inner.ToDisplayString(context), "T", KnownIntrinsics.Array, "Sized", modified.GetSource());
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH);
                context.RecordIntrinsicTypeReference(arrMod, KnownIntrinsics.Array);
                return TypeRef.Array(inner, arrMod.Sizes.ToList(), arrH != default ? arrH : null);
            }

            return TypeRef.Error;
        }

        if (syntax is PrefixModifiedType prefixModified)
        {
            if (prefixModified.Modifier is DynTypeModifier)
            {
                var inner = ResolveTypeSyntax(prefixModified.Type, scope, reportDiagnostics, isDynTargetContext: true, allowAlias: allowAlias);
                return TypeRef.CreateValidatedDynType(inner, prefixModified, context, reportDiagnostics);
            }
            if (prefixModified.Modifier is UntaggedTypeModifier)
            {
                var inner = ResolveTypeSyntax(prefixModified.Type, scope, reportDiagnostics);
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
            if (prefixModified.Modifier is SafeAliasTypeModifier safeMod)
            {
                if (allowAlias == AliasAllowance.None)
                {
                    if (reportDiagnostics)
                        context.Diagnostics.ReportAliasNotAllowedOutsideLocal(prefixModified.GetSpan() ?? default, "outside a local variable or parameter declaration", prefixModified.GetSource());
                    return TypeRef.Error;
                }
                if (CheckAndReportInvalidDynIndirection(prefixModified.Type, prefixModified, reportDiagnostics))
                    return TypeRef.Error;
                var inner = ResolveTypeSyntax(prefixModified.Type, scope, reportDiagnostics, isDynTargetContext: isDynTargetContext);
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
                if (CheckAndReportInvalidDynIndirection(prefixModified.Type, prefixModified, reportDiagnostics))
                    return TypeRef.Error;
                var inner = ResolveTypeSyntax(prefixModified.Type, scope, reportDiagnostics, isDynTargetContext: isDynTargetContext);
                context.RecordIntrinsicTypeReference(unsafeMod, unsafeMod.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer);
                return TypeRef.Alias(inner, isMutable: unsafeMod.IsMutable, isUnsafe: true, isRValue: unsafeMod.IsRValue);
            }
            return TypeRef.Error;
        }

        if (syntax is ConformanceQualifiedType confQualified)
        {
            return context.ResolveConformanceQualifiedType(
                confQualified,
                scope,
                default,
                (ts, sc) => ResolveTypeSyntax(ts, sc, reportDiagnostics, isTraitBoundContext: true),
                (ts, sc) => ResolveTypeSyntax(ts, sc, reportDiagnostics, isTraitBoundContext, isDynTargetContext),
                reportDiagnostics);
        }

        if (syntax is ScopeQualifiedType scopeQualified)
        {
            return ResolveScopeQualifiedTypeSyntax(scopeQualified, scope, reportDiagnostics, isTraitBoundContext, isDynTargetContext);
        }

        if (syntax is GenericType generic)
        {
            return ResolveNamedTypeSyntax(generic, generic.Name.Value, generic.GenericArguments, scope, reportDiagnostics: reportDiagnostics, isTraitBoundContext: isTraitBoundContext, isDynTargetContext: isDynTargetContext);
        }

        if (syntax is QualifiedType qualified)
        {
            if (context.TryResolveAssociatedTypeProjection(
                qualified,
                scope,
                (ts, sc, rep) => ResolveTypeSyntax(ts, sc, rep, isTraitBoundContext, isDynTargetContext, allowAlias),
                reportDiagnostics,
                out var projected))
            {
                return projected;
            }
        }

        if (syntax is QualifiedType qualified2 && qualified2.Right is GenericType qualifiedGeneric)
        {
            return ResolveNamedTypeSyntax(syntax, qualifiedGeneric.Name.Value, qualifiedGeneric.GenericArguments, scope, qualifiedGeneric, reportDiagnostics, isTraitBoundContext, isDynTargetContext);
        }

        var name = ResolutionContext.GetSymbolName(syntax);
        var syms = scope.ResolveType(name);
        if (syms.Count > 0)
        {
            var handle = syms[0].Handle;
            context.ResolvedTree.AddReference(syntax, handle);
            var res = TypeRef.Resolved(handle);
            if (HasUninstantiatedSelfDefaultGenericParameter(handle, isTraitBoundContext, out var missingParamName))
            {
                if (reportDiagnostics)
                    context.Diagnostics.ReportMissingGenericArguments(syntax.GetSpan() ?? default, context.GetSymbol(handle)?.Name.Text ?? res.ToDisplayString(context), missingParamName, isLiteralParam: false, syntax.GetSource());
                return TypeRef.Error;
            }
            return res;
        }

        if (reportDiagnostics && name.Last.Text != "_")
        {
            context.Diagnostics.ReportUnresolvedTypeReference(
                syntax.GetSpan() ?? default,
                name.ToDisplayString(),
                syntax.GetSource(),
                syntax.ExpansionOrigin);
            return TypeRef.Error;
        }

        return TypeRef.Unresolved;
    }

    /// <summary>
    /// Validates that an indirection modifier (<c>&amp;</c>, <c>*</c>, or alias) does not wrap a <c>dyn</c> type directly,
    /// reporting an error when <paramref name="reportDiagnostics"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="innerSyntax">The inner type syntax wrapped by the indirection modifier.</param>
    /// <param name="outerSyntax">The outer modified type syntax node.</param>
    /// <param name="reportDiagnostics">Whether to emit a diagnostic when invalid <c>dyn</c> nesting is detected.</param>
    /// <returns><see langword="true"/> if invalid <c>dyn</c> indirection was detected; otherwise <see langword="false"/>.</returns>
    private bool CheckAndReportInvalidDynIndirection(TypeSyntax innerSyntax, TypeSyntax outerSyntax, bool reportDiagnostics)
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
    /// Resolves a named or qualified generic <see cref="TypeSyntax"/> in <paramref name="scope"/>, checks for ambiguity,
    /// records references, and instantiates the resolved type handle with <paramref name="genericArgSyntax"/>.
    /// </summary>
    /// <param name="syntax">The outer type syntax node.</param>
    /// <param name="leafName">The leaf identifier name of the type.</param>
    /// <param name="genericArgSyntax">The explicit generic type arguments supplied at the syntax site.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="innerGeneric">Optional inner <see cref="GenericType"/> node when <paramref name="syntax"/> is qualified.</param>
    /// <param name="reportDiagnostics">Whether to emit diagnostics for unresolved or ambiguous references.</param>
    /// <param name="isTraitBoundContext">Whether resolution occurs in a trait-bound context.</param>
    /// <param name="isDynTargetContext">Whether resolution occurs under a <c>dyn</c> modifier.</param>
    /// <returns>The instantiated semantic <see cref="TypeRef"/>, or <see cref="TypeRef.Error"/>/<see cref="TypeRef.Unresolved"/>.</returns>
    private TypeRef ResolveNamedTypeSyntax(
        TypeSyntax syntax,
        string leafName,
        SeparatedSyntaxList<TypeSyntax> genericArgSyntax,
        Scope scope,
        GenericType? innerGeneric = null,
        bool reportDiagnostics = true,
        bool isTraitBoundContext = false,
        bool isDynTargetContext = false)
    {
        var name = ResolutionContext.GetSymbolName(syntax);
        var syms = scope.ResolveType(name);
        if (syms.Count > 1 && !ResolutionContext.AreSamePartialType(syms.Select(static e => e.Symbol).ToList()))
        {
            if (reportDiagnostics)
            {
                var candidates = ResolutionContext.BuildAmbiguityCandidates(context, syms.Select(static e => e.Symbol));
                context.Diagnostics.ReportAmbiguousTypeReference(
                    syntax.GetSpan() ?? default,
                    name.ToDisplayString(),
                    syntax.GetSource(),
                    syntax.ExpansionOrigin,
                    candidates);
                return TypeRef.Error;
            }
            return TypeRef.Unresolved;
        }

        if (syms.Count == 0)
        {
            if (reportDiagnostics && name.Last.Text != "_")
            {
                context.Diagnostics.ReportUnresolvedTypeReference(
                    syntax.GetSpan() ?? default,
                    name.ToDisplayString(),
                    syntax.GetSource(),
                    syntax.ExpansionOrigin);
                return TypeRef.Error;
            }
            return TypeRef.Unresolved;
        }

        var handle = syms[0].Handle;
        context.ResolvedTree.AddReference(syntax, handle);
        if (innerGeneric is not null)
            context.ResolvedTree.AddReference(innerGeneric, handle);

        return InstantiateNamedTypeFromHandle(handle, leafName, genericArgSyntax, scope, syntax, reportDiagnostics, isTraitBoundContext, isDynTargetContext);
    }

    /// <summary>
    /// Resolves a module/scope-qualified type syntax (<c>Mod::Type</c> or <c>Mod::Type&lt;T&gt;</c>) and instantiates any leaf generic arguments.
    /// </summary>
    /// <param name="scopeQualified">The scope-qualified type syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="reportDiagnostics">Whether to emit diagnostics if the type cannot be resolved.</param>
    /// <param name="isTraitBoundContext">Whether resolution occurs in a trait-bound context.</param>
    /// <param name="isDynTargetContext">Whether resolution occurs under a <c>dyn</c> modifier.</param>
    /// <returns>The resolved semantic <see cref="TypeRef"/>.</returns>
    private TypeRef ResolveScopeQualifiedTypeSyntax(ScopeQualifiedType scopeQualified, Scope scope, bool reportDiagnostics = true, bool isTraitBoundContext = false, bool isDynTargetContext = false)
    {
        if (context.ResolvedTree.TryGetReference(scopeQualified, out var existingH))
        {
            GenericType? cachedGen = FindLeafGenericType(scopeQualified.MemberType);
            if (cachedGen is not null)
                return InstantiateNamedTypeFromHandle(existingH, cachedGen.Name.Value, cachedGen.GenericArguments, scope, scopeQualified, reportDiagnostics, isTraitBoundContext, isDynTargetContext);

            return TypeRef.Resolved(existingH);
        }

        var memberPath = ResolutionContext.GetSymbolName(scopeQualified.MemberType);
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
            if (reportDiagnostics && !isAmbiguousAcrossModules)
            {
                context.Diagnostics.ReportUnresolvedTypeReference(
                    scopeQualified.GetSpan() ?? default,
                    $"{scopeQualified.Qualifier.Value}::{memberPath.ToDisplayString()}",
                    scopeQualified.GetSource(),
                    scopeQualified.ExpansionOrigin);
            }
            return reportDiagnostics ? TypeRef.Error : TypeRef.Unresolved;
        }

        var handle = syms[0].Handle;
        context.ResolvedTree.AddReference(scopeQualified, handle);
        context.ResolvedTree.AddReference(scopeQualified.MemberType, handle);

        GenericType? leafGeneric = FindLeafGenericType(scopeQualified.MemberType);
        if (leafGeneric is not null)
        {
            context.ResolvedTree.AddReference(leafGeneric, handle);
            return InstantiateNamedTypeFromHandle(handle, leafGeneric.Name.Value, leafGeneric.GenericArguments, scope, scopeQualified, reportDiagnostics, isTraitBoundContext, isDynTargetContext);
        }

        return TypeRef.Resolved(handle);
    }

    /// <summary>
    /// Instantiates a resolved type symbol handle with explicit and default generic arguments, validates generic constraints,
    /// and lowers intrinsic wrapper types (<c>Optional</c>, <c>Slice</c>, <c>Array</c>, <c>Method</c>, <c>Tuple</c>) to their specialized <see cref="TypeRef"/> forms.
    /// </summary>
    /// <param name="handle">The resolved type symbol handle.</param>
    /// <param name="leafName">The leaf name of the type.</param>
    /// <param name="genericArgSyntax">The explicit generic argument syntax list.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="diagnosticSyntax">Optional syntax node for diagnostic locations.</param>
    /// <param name="reportDiagnostics">Whether to report constraint violations.</param>
    /// <param name="isTraitBoundContext">Whether resolution occurs in a trait-bound context.</param>
    /// <param name="isDynTargetContext">Whether resolution occurs under a <c>dyn</c> modifier.</param>
    /// <returns>The instantiated semantic <see cref="TypeRef"/>.</returns>
    private TypeRef InstantiateNamedTypeFromHandle(
        SymbolHandle handle,
        string leafName,
        SeparatedSyntaxList<TypeSyntax> genericArgSyntax,
        Scope scope,
        TypeSyntax? diagnosticSyntax = null,
        bool reportDiagnostics = true,
        bool isTraitBoundContext = false,
        bool isDynTargetContext = false)
    {
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH) &&
            handle == optH &&
            genericArgSyntax.Count == 1)
        {
            var optElem = ResolveTypeSyntax(genericArgSyntax[0], scope, reportDiagnostics);
            if (reportDiagnostics && !optElem.IsError && !optElem.IsSized(context))
                context.Diagnostics.ReportGenericConstraintNotSized(genericArgSyntax[0].GetSpan() ?? default, optElem.ToDisplayString(context), "T", KnownIntrinsics.Optional, "Sized", diagnosticSyntax?.GetSource());
            return TypeRef.Optional(optElem, optH);
        }

        var positionalSyntax = new List<TypeSyntax>(genericArgSyntax.Count);
        List<AssociatedTypeBinding>? assocBindings = null;
        bool targetIsTrait = context.GetSymbol(context.UnwrapAlias(handle)) is TypeSymbol { TypeKind: TypeKind.Trait };
        foreach (var arg in genericArgSyntax)
        {
            if (arg is AssociatedTypeBindingSyntax binding)
            {
                if (!targetIsTrait)
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportInvalidPolarityBound(
                            binding.GetSpan() ?? default,
                            $"associated type binding '{binding.Name.Value} = ...' is only valid on traits, not '{leafName}'",
                            binding.GetSource());
                    }
                    continue;
                }
                if (!context.TryFindAssociatedTypeOnTraitHierarchy(context.UnwrapAlias(handle), binding.Name.Value, out _, out _))
                {
                    if (reportDiagnostics)
                    {
                        context.Diagnostics.ReportInvalidAssociatedTypeProjection(
                            binding.Name.Span,
                            $"trait '{leafName}' does not have an associated type named '{binding.Name.Value}'",
                            $"unknown associated type '{binding.Name.Value}'",
                            binding.GetSource());
                    }
                    continue;
                }
                assocBindings ??= [];
                assocBindings.Add(new AssociatedTypeBinding(binding.Name.Value, ResolveTypeSyntax(binding.Type, scope, reportDiagnostics)));
            }
            else
            {
                positionalSyntax.Add(arg);
            }
        }

        var typeArgs = new List<TypeRef>(positionalSyntax.Count);
        foreach (var arg in positionalSyntax)
            typeArgs.Add(ResolveTypeSyntax(arg, scope, reportDiagnostics));

        var genericParams = context.GetSymbol(handle) switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };
        if (typeArgs.Count < genericParams.Count)
        {
            Dictionary<SymbolHandle, TypeRef>? defaultSubs = null;
            for (int i = typeArgs.Count; i < genericParams.Count; i++)
            {
                var gp = context.GetGenericParameterSymbol(genericParams[i]);
                if (gp?.DefaultType is { } def && def.IsResolved)
                {
                    if (defaultSubs is null && i > 0)
                    {
                        defaultSubs = new Dictionary<SymbolHandle, TypeRef>();
                        for (int j = 0; j < typeArgs.Count; j++)
                            defaultSubs[genericParams[j]] = typeArgs[j];
                    }
                    var resolvedDef = defaultSubs is { Count: > 0 }
                        ? def.Substitute(defaultSubs, context: context)
                        : def;
                    typeArgs.Add(resolvedDef);
                    if (defaultSubs is not null)
                        defaultSubs[genericParams[i]] = resolvedDef;
                }
                else
                    break;
            }
        }

        if (genericParams.Count == 0 || typeArgs.Count > 0)
            context.ValidateGenericTypeArgumentConformances(handle, positionalSyntax, typeArgs, scope, default, reportDiagnostics);

        if (assocBindings is { Count: > 0 })
        {
            var baseTrait = typeArgs.Count == 0
                ? TypeRef.Resolved(handle)
                : TypeRef.Generic(context.UnwrapAlias(handle), leafName, typeArgs);
            return TypeRef.Dyn(baseTrait, composed: null, negativeBounds: null, associatedBindings: assocBindings);
        }

        var unwrapped = context.UnwrapAlias(handle);
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH) && unwrapped == sliceH && typeArgs.Count >= 1)
        {
            if (genericArgSyntax.Count >= 2 &&
                !(genericArgSyntax[1] is LiteralGenericArgument lit && int.TryParse(lit.Expression.Literal.Value, out int parsedDim) && parsedDim >= 1))
            {
                return TypeRef.Generic(sliceH, leafName, typeArgs);
            }
            int dim = 1;
            if (genericArgSyntax.Count >= 2 && genericArgSyntax[1] is LiteralGenericArgument lit2 && int.TryParse(lit2.Expression.Literal.Value, out int parsedDim2) && parsedDim2 >= 1)
                dim = parsedDim2;
            return TypeRef.Slice(typeArgs[0], dim, sliceH);
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH) && unwrapped == arrH && typeArgs.Count >= 2 && genericArgSyntax.Count >= 2 &&
            DeclarationResolutionPass.TryExtractArraySizeExpression(genericArgSyntax[1], out var firstSizeExpr))
        {
            if (typeArgs.Skip(1).Any(static ta => ta.Handle is { Kind: SymbolKind.GenericParameter }))
                return TypeRef.Generic(arrH, leafName, typeArgs);
            var sizes = new List<Expression> { firstSizeExpr };
            for (int i = 2; i < genericArgSyntax.Count; i++)
            {
                if (DeclarationResolutionPass.TryExtractArraySizeExpression(genericArgSyntax[i], out var extraSizeExpr))
                    sizes.Add(extraSizeExpr);
            }
            return TypeRef.Array(typeArgs[0], sizes, arrH);
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Method, out var delH) && unwrapped == delH && typeArgs.Count >= 1)
            return TypeRef.Method(typeArgs[0], typeArgs.Skip(1).ToList());

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupleH) && unwrapped == tupleH)
            return TypeRef.Tuple(typeArgs.Select(t => new TupleElement(t, null)).ToList(), tupleH);

        return TypeRef.Generic(handle, leafName, typeArgs);
    }

    /// <summary>Extracts the rightmost <see cref="GenericType"/> from a simple or qualified type syntax, or <see langword="null"/> if none.</summary>
    private static GenericType? FindLeafGenericType(TypeSyntax syntax) => syntax switch
    {
        GenericType gt => gt,
        QualifiedType qt => FindLeafGenericType(qt.Right),
        _ => null
    };

    /// <summary>
    /// Checks whether <paramref name="handle"/> declares an explicit <c>= self</c>-defaulted generic parameter
    /// referenced bare outside a trait-bound or conformance context.
    /// </summary>
    private bool HasUninstantiatedSelfDefaultGenericParameter(SymbolHandle handle, bool allowSelfDefault, out string paramName)
    {
        paramName = string.Empty;
        if (allowSelfDefault)
            return false;

        IReadOnlyList<SymbolHandle> gps = context.GetSymbol(handle) switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };
        if (gps.Count == 0)
            return false;
        foreach (var gpH in gps)
        {
            if (context.GetGenericParameterSymbol(gpH) is { DefaultType: { } dt } gp && dt.ContainsSelf())
            {
                paramName = gp.Name.Text;
                return true;
            }
        }
        return false;
    }

    /// <summary>Checks whether the unwrapped symbol for <paramref name="handle"/> is an trait type.</summary>
    private static bool IsTraitSymbol(ResolutionContext context, SymbolHandle handle)
    {
        var sym = context.GetSymbol(context.UnwrapAlias(handle));
        return sym switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Trait,
            _ => false
        };
    }

}
