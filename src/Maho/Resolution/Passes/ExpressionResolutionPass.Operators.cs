using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution.Inference;
using Maho.Diagnostics;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Resolves the semantic type of a binary operator expression.
    /// <para>
    /// Resolution proceeds through five sequential tiers:
    /// 1. Uncollapsed literals on both sides (e.g. <c>10 + 20</c>): comparisons yield <c>bool</c>;
    ///    arithmetic preserves the uncollapsed literal kind.
    /// 2. Canonical boolean operations (<c>&amp;&amp;</c>, <c>||</c>) yielding <c>bool</c>.
    /// 3. Mixed binary expressions with one literal and one concrete operand (e.g. <c>10 + myInt64</c>):
    ///    dispatches to <see cref="TryResolveOneLiteralBinary"/> to find an operator overload on the concrete type
    ///    and collapse the literal to the operator parameter's expected type.
    /// 4. Concrete operand operator overload lookup via <see cref="DiscoveredOperators"/>
    ///    by inspecting explicit trait implementations (<c>&lt;T as Add&gt;::Add</c>) on either operand type.
    /// 5. Diagnostic reporting: emits <c>MH2001</c> if no compatible operator overload exists.
    /// </para>
    /// </summary>
    /// <param name="binary">The binary expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved semantic type of the binary operation, or <see cref="TypeRef.Error"/> on failure.</returns>
    private TypeRef ResolveBinary(BinaryExpression binary, Scope scope, SymbolHandle containingFunction)
    {
        var lhs = ResolveExpression(binary.LeftExpression, scope, containingFunction);
        var rhs = ResolveExpression(binary.RightExpression, scope, containingFunction);

        var opKind = GetBinaryOperatorKind(binary.OperatorToken.Kind);
        if (opKind == OperatorKind.None)
            return TypeRef.Error;

        var rawLhs = lhs;
        var rawRhs = rhs;
        bool hadDeferredOperand = inference.HasActiveState && !isFinalizingBodyInference && (rawLhs.IsTypeVar || rawRhs.IsTypeVar);
        if (inference.HasActiveState)
        {
            lhs = inference.UnwrapLiteralTag(lhs);
            rhs = inference.UnwrapLiteralTag(rhs);
        }

        // 1. Uncollapsed literals on both sides:
        // Comparison operators evaluate to canonical bool; arithmetic preserves uncollapsed literal type
        if (lhs.IsLiteral && rhs.IsLiteral)
        {
            var lLit = lhs.AsLiteral!;
            var rLit = rhs.AsLiteral!;
            if (lLit.LiteralKind == rLit.LiteralKind)
            {
                if (hadDeferredOperand)
                {
                    inference.AddDeferredObligation(new DeferredObligation(
                        DeferredObligationKind.BinaryOperator,
                        binary,
                        rawLhs,
                        rawRhs,
                        scope,
                        containingFunction,
                        null,
                        binary.OperatorToken.Span,
                        binary.GetSource()));
                }
                if (opKind is OperatorKind.Equality or OperatorKind.Inequality or
                    OperatorKind.LessThan or OperatorKind.LessThanOrEqual or
                    OperatorKind.GreaterThan or OperatorKind.GreaterThanOrEqual)
                {
                    return boolType;
                }

                return TypeRef.Literal(lLit.LiteralKind, "");
            }
        }

        // 2. One literal operand and one concrete operand (e.g. 10 + myInt64 or myInt64 + 10)
        // Collapses the literal operand directly to the operator parameter type without falling back to Int32
        if (lhs.IsLiteral && !rhs.IsLiteral && !rhs.IsUnresolved && !rhs.IsError)
        {
            if (TryResolveOneLiteralBinary(opKind, binary, binary.LeftExpression, lhs, rhs, isLhsLiteral: true, scope, containingFunction, out var res))
                return res;
        }
        else if (rhs.IsLiteral && !lhs.IsLiteral && !lhs.IsUnresolved && !lhs.IsError)
        {
            if (TryResolveOneLiteralBinary(opKind, binary, binary.RightExpression, rhs, lhs, isLhsLiteral: false, scope, containingFunction, out var res))
                return res;
        }

        // 4. Operator overload lookup through DiscoveredOperators for concrete operands (cached per (opKind, lhs, rhs))
        if (TryResolveBinaryOperatorCached(opKind, lhs, rhs, binary, out var overloadResult))
            return overloadResult;

        // 5. No compatible operator overload found: report MH2001
        if (!lhs.IsUnresolved && !lhs.IsError && !lhs.IsInferred && !rhs.IsUnresolved && !rhs.IsError && !rhs.IsInferred)
        {
            var opName = KnownIntrinsics.GetOperatorName(opKind);
            context.Diagnostics.ReportTypeMismatch(
                binary.OperatorToken.Span,
                binary.OperatorToken.Value,
                binary.LeftExpression.GetSpan() ?? default,
                lhs.ToQualifiedString(context),
                binary.RightExpression.GetSpan() ?? default,
                rhs.ToQualifiedString(context),
                lhsLabel: lhs.ToLabelString(context, scope),
                rhsLabel: rhs.ToLabelString(context, scope),
                opName: opName,
                source: binary.GetSource());
        }

        return TypeRef.Error;
    }

    /// <summary>
    /// Attempts to resolve a binary operator where one operand is an unconstrained compile-time literal
    /// and the other is a concrete type.
    /// <para>
    /// Searches candidate operator trait implementations registered on the concrete operand type.
    /// If an operator method is found where the concrete parameter matches and the literal is compatible
    /// with the literal parameter, the literal operand is eagerly collapsed to the parameter type and bound.
    /// </para>
    /// </summary>
    /// <param name="kind">The binary operator kind.</param>
    /// <param name="binary">The binary expression syntax node.</param>
    /// <param name="literalExpr">The literal expression AST node.</param>
    /// <param name="literalType">The uncollapsed literal type of the literal operand.</param>
    /// <param name="concreteType">The concrete semantic type of the other operand.</param>
    /// <param name="isLhsLiteral"><see langword="true"/> if LHS is the literal; <see langword="false"/> if RHS is.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="result">The resulting return type of the operator overload if found.</param>
    /// <returns><see langword="true"/> if an operator overload was found and bound; otherwise <see langword="false"/>.</returns>
    private bool TryResolveOneLiteralBinary(
        OperatorKind kind,
        SyntaxNode syntax,
        Expression literalExpr,
        TypeRef literalType,
        TypeRef concreteType,
        bool isLhsLiteral,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef result)
    {
        result = TypeRef.Unresolved;
        CompileTimeLiteralKind? litKind = literalType.SpecialType is CompileTimeLiteralType clt ? clt.LiteralKind : null;
        if (litKind is { } lk)
        {
            var litKey = (kind, lk, concreteType, isLhsLiteral);
            if (literalBinaryOpCache.TryGetValue(litKey, out var cached))
            {
                if (!cached.Found)
                    return false;
                CollapseExpression(literalExpr, cached.LitParam, scope, containingFunction);
                context.ResolvedTree.AddReference(syntax, cached.MethodHandle);
                result = cached.ResultType;
                return true;
            }
        }

        if (!TryGetOperatorsForType(kind, concreteType, out var candidates))
        {
            if (litKind is { } lkMiss)
                literalBinaryOpCache[(kind, lkMiss, concreteType, isLhsLiteral)] = default;
            return false;
        }

        SymbolHandle fallbackMethodHandle = default;
        FunctionSymbol? fallbackMethod = null;
        TypeRef fallbackLitParam = TypeRef.Unresolved;
        TypeRef fallbackResult = TypeRef.Unresolved;

        foreach (var candidateScope in GetOperatorCandidateScopes(concreteType))
        {
            foreach (var candidate in candidates)
            {
                var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
                if (ifaceSym is null)
                    continue;

                foreach (var (methodH, sym) in candidateScope.Scope.Symbols)
                {
                    if (sym is not FunctionSymbol method ||
                        method.Parameters.Count != 2 ||
                        !IsOperatorCandidateMethod(method, ifaceSym, candidate, candidateScope.BaseTypes))
                    {
                        continue;
                    }

                    var p0 = context.GetParameterSymbol(method.Parameters[0]);
                    var p1 = context.GetParameterSymbol(method.Parameters[1]);
                    if (p0 is null || p1 is null)
                        continue;

                    var p0Type = SubstituteIfNeeded(p0.Type, candidateScope.TypeArgs);
                    var p1Type = SubstituteIfNeeded(p1.Type, candidateScope.TypeArgs);
                    var litParam = isLhsLiteral ? p0Type : p1Type;
                    var concParam = isLhsLiteral ? p1Type : p0Type;
                    bool concMatches = isLhsLiteral
                        ? concParam.IsAssignableFrom(concreteType, context)
                        : ReceiverMatchesOperator(kind, p0, concParam, concreteType);

                    if (concMatches && IsLiteralCompatibleWith(literalType, litParam))
                    {
                        if (litParam.Equals(concreteType))
                        {
                            result = SubstituteIfNeeded(method.ReturnType, candidateScope.TypeArgs);
                            if (litKind is { } lkHit)
                                literalBinaryOpCache[(kind, lkHit, concreteType, isLhsLiteral)] = (true, methodH, litParam, result);
                            CollapseExpression(literalExpr, litParam, scope, containingFunction);
                            context.ResolvedTree.AddReference(syntax, methodH);
                            return true;
                        }

                        if (fallbackMethod is null)
                        {
                            fallbackMethodHandle = methodH;
                            fallbackMethod = method;
                            fallbackLitParam = litParam;
                            fallbackResult = SubstituteIfNeeded(method.ReturnType, candidateScope.TypeArgs);
                        }
                    }
                }
            }
        }

        if (fallbackMethod is not null)
        {
            if (litKind is { } lkFb)
                literalBinaryOpCache[(kind, lkFb, concreteType, isLhsLiteral)] = (true, fallbackMethodHandle, fallbackLitParam, fallbackResult);
            CollapseExpression(literalExpr, fallbackLitParam, scope, containingFunction);
            context.ResolvedTree.AddReference(syntax, fallbackMethodHandle);
            result = fallbackResult;
            return true;
        }

        if (litKind is { } lkNone)
            literalBinaryOpCache[(kind, lkNone, concreteType, isLhsLiteral)] = default;
        return false;
    }

    /// <summary>
    /// Maps a Maho binary operator token kind to its corresponding semantic <see cref="OperatorKind"/>.
    /// </summary>
    /// <param name="tokenKind">The token kind from the lexer.</param>
    /// <returns>The mapped <see cref="OperatorKind"/>, or <see cref="OperatorKind.None"/> if not an operator.</returns>
    private static OperatorKind GetBinaryOperatorKind(TokenKind tokenKind) => tokenKind switch
    {
        TokenKind.Plus => OperatorKind.Addition,
        TokenKind.Minus => OperatorKind.Subtraction,
        TokenKind.Asterisk => OperatorKind.Multiplication,
        TokenKind.ForwardSlash => OperatorKind.Division,
        TokenKind.Percentage => OperatorKind.Remainder,
        TokenKind.Ampersand => OperatorKind.BitwiseAnd,
        TokenKind.VerticalBar => OperatorKind.BitwiseOr,
        TokenKind.Caret => OperatorKind.BitwiseXor,
        TokenKind.LessThanLessThanSigns => OperatorKind.LeftShift,
        TokenKind.GreaterThanGreaterThanSigns => OperatorKind.RightShift,
        TokenKind.LessThanLessThanLessThanSigns => OperatorKind.RotateLeft,
        TokenKind.EqualsEquals => OperatorKind.Equality,
        TokenKind.ExclamationEquals => OperatorKind.Inequality,
        TokenKind.LessThanSign => OperatorKind.LessThan,
        TokenKind.LessThanEquals => OperatorKind.LessThanOrEqual,
        TokenKind.GreaterThanSign => OperatorKind.GreaterThan,
        TokenKind.GreaterThanEquals => OperatorKind.GreaterThanOrEqual,
        TokenKind.AmpersandAmpersand => OperatorKind.LogicalAnd,
        TokenKind.VerticalBarVerticalBar => OperatorKind.LogicalOr,
        _ => OperatorKind.None
    };

    /// <summary>
    /// Attempts to find a user-defined binary operator overload implemented on either operand type.
    /// <para>
    /// In Maho, operators are declared as explicit trait implementations (<c>&lt;T as Add&gt;::Add</c>).
    /// This method searches candidate operator methods registered in <see cref="DiscoveredOperators"/>
    /// that are implemented in the owned scope of either the LHS or RHS operand type.
    /// </para>
    /// </summary>
    /// <param name="kind">The operator kind to look up.</param>
    /// <param name="lhs">The semantic type of the left operand.</param>
    /// <param name="rhs">The semantic type of the right operand.</param>
    /// <param name="syntax">The syntax node to bind in the resolution tree if matched.</param>
    /// <param name="result">The return type of the matching operator method.</param>
    /// <returns><see langword="true"/> if a matching operator overload was found and bound; otherwise <see langword="false"/>.</returns>
    private readonly Dictionary<(OperatorKind Kind, TypeRef From, TypeRef To, bool IncludePointee), (bool Found, SymbolHandle Handle, FunctionSymbol? Method)> castOperatorCache = [];
    private readonly Dictionary<Scope, List<(SymbolHandle Handle, FunctionSymbol Method)>> castMethodsByScopeCache = [];
    private readonly HashSet<SymbolPart> castMethodNameSet = new(SymbolPart.NameOnlyComparer.Instance);
    private bool castMethodNameSetInitialized;
    private readonly Dictionary<(OperatorKind Kind, TypeRef Lhs, TypeRef Rhs), (bool Found, SymbolHandle MethodHandle, TypeRef ResultType, SymbolHandle LhsCast, SymbolHandle RhsCast)> binaryOpCache = [];
    private readonly Dictionary<(OperatorKind Kind, CompileTimeLiteralKind LitKind, TypeRef ConcreteType, bool IsLhsLiteral), (bool Found, SymbolHandle MethodHandle, TypeRef LitParam, TypeRef ResultType)> literalBinaryOpCache = [];
    private readonly Dictionary<SymbolHandle, TypeRef> scratchExtSubs = [];

    private readonly Dictionary<(TypeRef TargetType, CompileTimeLiteralKind Kind), List<FunctionSymbol>> literalMethodsCache = [];

    private void ResetOperatorCaches()
    {
        castOperatorCache.Clear();
        castMethodsByScopeCache.Clear();
        castMethodNameSet.Clear();
        castMethodNameSetInitialized = false;
        binaryOpCache.Clear();
        literalBinaryOpCache.Clear();
        literalMethodsCache.Clear();
        scratchExtSubs.Clear();
    }

    private bool TryResolveBinaryOperatorCached(
        OperatorKind kind,
        TypeRef lhs,
        TypeRef rhs,
        SyntaxNode syntax,
        out TypeRef result)
    {
        bool canCache = !lhs.IsLiteral && !rhs.IsLiteral &&
                        !lhs.IsInferred && !rhs.IsInferred &&
                        !lhs.IsUnresolved && !rhs.IsUnresolved &&
                        !lhs.IsError && !rhs.IsError;
        var key = (kind, lhs, rhs);
        if (canCache && binaryOpCache.TryGetValue(key, out var cached))
        {
            if (!cached.Found)
            {
                result = TypeRef.Unresolved;
                return false;
            }
            context.ResolvedTree.AddReference(syntax, cached.MethodHandle);
            RecordBinaryOperandCastHandles(syntax, cached.LhsCast, cached.RhsCast);
            result = cached.ResultType;
            return true;
        }

        SymbolHandle matchedMethod = default;
        SymbolHandle lhsCastH = default;
        SymbolHandle rhsCastH = default;
        bool found = TryResolveOperatorOverload(kind, lhs, rhs, syntax, out matchedMethod, out result) ||
                     TryResolveBinaryOperatorViaConformances(kind, lhs, rhs, syntax, out matchedMethod, out lhsCastH, out rhsCastH, out result);
        if (canCache)
            binaryOpCache[key] = found ? (true, matchedMethod, result, lhsCastH, rhsCastH) : default;
        return found;
    }

    private bool TryResolveOperatorOverload(
        OperatorKind kind,
        TypeRef lhs,
        TypeRef rhs,
        SyntaxNode syntax,
        out SymbolHandle matchedMethodHandle,
        out TypeRef result)
    {
        matchedMethodHandle = default;
        result = TypeRef.Unresolved;

        if (!TryGetOperatorsForType(kind, lhs, out var candidates))
            return false;

        var candidateScopes = GetOperatorCandidateScopes(lhs).ToList();

        foreach (var candidate in candidates)
        {
            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            foreach (var candidateScope in candidateScopes)
            {
                foreach (var (methodH, sym) in candidateScope.Scope.Symbols)
                {
                    if (sym is not FunctionSymbol method ||
                        method.Parameters.Count != 2 ||
                        !IsOperatorCandidateMethod(method, ifaceSym, candidate, candidateScope.BaseTypes))
                    {
                        continue;
                    }

                    var p0 = context.GetParameterSymbol(method.Parameters[0]);
                    var p1 = context.GetParameterSymbol(method.Parameters[1]);
                    if (p0 is null || p1 is null)
                        continue;

                    var p0Type = SubstituteIfNeeded(p0.Type, candidateScope.TypeArgs);
                    var p1Type = SubstituteIfNeeded(p1.Type, candidateScope.TypeArgs);
                    if (ReceiverMatchesOperator(kind, p0, p0Type, lhs) && p1Type.IsAssignableFrom(rhs, context))
                    {
                        matchedMethodHandle = methodH;
                        context.ResolvedTree.AddReference(syntax, methodH);
                        result = SubstituteIfNeeded(method.ReturnType, candidateScope.TypeArgs);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves the semantic type of a unary operator expression.
    /// <para>
    /// Supports built-in pointer and reference operators (<c>&amp;</c> address-of, <c>*</c> dereference),
    /// canonical boolean negation (<c>!bool</c>), uncollapsed compile-time literals (preserving uncollapsed type),
    /// and user-defined unary operator overloads via <see cref="DiscoveredOperators"/>.
    /// Emits <c>MH2002</c> if no compatible unary operator exists.
    /// </para>
    /// </summary>
    /// <param name="unary">The unary expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved semantic type of the unary operation, or <see cref="TypeRef.Error"/> on failure.</returns>
    private TypeRef ResolveUnary(UnaryExpression unary, Scope scope, SymbolHandle containingFunction)
    {
        bool expectMutBorrowForGenericIndex =
            unary.OperatorToken.Kind == TokenKind.Ampersand &&
            expectedExpressionTypes.TryGetValue(unary, out var expMutCheck) &&
            TypeRef.UnwrapDyn(expMutCheck).SpecialType is ReferenceSemanticType { IsMutable: true } or PointerSemanticType { IsMutable: true } or AliasSemanticType { IsMutable: true, IsUnsafe: false };

        if (unary.OperatorToken.Kind == TokenKind.Ampersand &&
            expectedExpressionTypes.TryGetValue(unary, out var expectedUnaryType))
        {
            var unwrappedExpected = TypeRef.UnwrapDyn(expectedUnaryType);
            if (unwrappedExpected.SpecialType is ReferenceSemanticType expectedRef)
            {
                expectedExpressionTypes[unary.Operand] = expectedRef.ElementType;
            }
            else if (unwrappedExpected.SpecialType is AliasSemanticType { IsUnsafe: false } expectedAlias)
            {
                expectedExpressionTypes[unary.Operand] = expectedAlias.TargetType;
            }
        }

        TypeRef operand;
        if (expectMutBorrowForGenericIndex)
        {
            mutableGenericIndexTargets.Add(unary.Operand);
            try { operand = ResolveExpression(unary.Operand, scope, containingFunction); }
            finally { mutableGenericIndexTargets.Remove(unary.Operand); }
        }
        else
        {
            operand = ResolveExpression(unary.Operand, scope, containingFunction);
        }
        bool wasDyn = operand.SpecialType is DynSemanticType;
        operand = TypeRef.UnwrapDyn(operand);
        bool isOperandReadOnlyAlias = operand.SpecialType is AliasSemanticType { IsMutable: false };
        if (operand.SpecialType is AliasSemanticType operandAlias)
            operand = operandAlias.TargetType;

        if (unary.IsManagedReference)
        {
            var writability = EvaluatePlaceWritabilityResult(unary.Operand, operand, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: unary.IsMutableManagedReference);
            if (!writability.IsWritable && (unary.IsMutableManagedReference || isOperandReadOnlyAlias))
            {
                ReportInvalidAssignmentTarget(writability, unary.Operand.GetSpan() ?? default, unary.Operand.GetSource());
                return TypeRef.Error;
            }

            if (operand.IsLiteral)
            {
                operand = CollapseLiteralToDefault(operand);
                context.SetExpressionType(unary.Operand, operand);
            }

            if (!operand.IsError && !operand.IsUnresolved && !operand.IsSized(context))
            {
                context.Diagnostics.ReportGenericConstraintNotSized(
                    unary.Operand.GetSpan() ?? unary.OperatorToken.Span,
                    operand.ToDisplayString(context),
                    "T",
                    unary.IsMutableManagedReference ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference,
                    "Sized",
                    unary.GetSource());
                return TypeRef.Error;
            }

            bool isManagedTarget = DeclarationResolutionPass.IsManagedType(context, operand) ||
                                   IsPlaceRootManaged(unary.Operand);
            bool inManagedContext = DeclarationResolutionPass.IsOwnerHandleManaged(context, containingFunction != default ? context.GetSymbol(containingFunction) switch { FunctionSymbol ms => ms.Parent, PropertySymbol ps => ps.Parent, _ => null } : null);

            if (isManagedTarget)
            {
                context.UsesManagedRuntime = true;
                if (containingFunction != default)
                    context.MarkCallableUsesManaged(containingFunction);
                if (!context.Options.AllowManaged && !inManagedContext)
                    context.Diagnostics.ReportManagedRuntimeDisabled(unary.OperatorToken.Span, "'ref' to a managed value or heap field", unary.GetSource());
            }
            else if (!context.Options.AllowManaged && !inManagedContext && operand.Handle is not { Kind: SymbolKind.GenericParameter })
            {
                // Unmanaged local 'ref' collapses directly to Reference<T> when not passed as a heap-interior parameter.
                bool expectsManagedRefParam = expectedExpressionTypes.TryGetValue(unary, out var expT) && expT.SpecialType is ManagedReferenceSemanticType;
                if (!expectsManagedRefParam)
                    return TypeRef.Reference(operand, isMutable: unary.IsMutableManagedReference);
            }

            return TypeRef.ManagedReference(operand, isMutable: unary.IsMutableManagedReference);
        }

        var opKind = GetUnaryOperatorKind(unary.OperatorToken.Kind, unary.Position);

        if (opKind == OperatorKind.None)
            return TypeRef.Error;

        // 1. Built-in language pointer/reference operations
        if (opKind == OperatorKind.AddressOf)
        {
            if (operand.IsLiteral)
            {
                operand = CollapseLiteralToDefault(operand);
                context.SetExpressionType(unary.Operand, operand);
            }

            if (unary.IsOutAddressOf)
            {
                if (TryResolveAddressOfOperator(OperatorKind.AddressOfOut, operand, unary, isMutablePlace: true, out var outAddrResult))
                    return wasDyn ? TypeRef.Dyn(outAddrResult, isExplicitDyn: true) : outAddrResult;

                if (!operand.IsError && !operand.IsUnresolved && !DeclarationResolutionPass.IsManagedType(context, operand))
                    return TypeRef.Reference(operand, isMutable: true, isOut: true);

                context.Diagnostics.ReportUnaryTypeMismatch(
                    unary.OperatorToken.Span,
                    "&out",
                    unary.Operand.GetSpan() ?? default,
                    operand.ToQualifiedString(context),
                    operandLabel: operand.ToLabelString(context, scope),
                    opName: KnownIntrinsics.GetOperatorName(OperatorKind.AddressOfOut),
                    source: unary.GetSource());
                return TypeRef.Error;
            }

            if (unary.IsMutableAddressOf)
            {
                if (isOperandReadOnlyAlias || IsImmutableBorrowOperand(unary.Operand, scope, containingFunction))
                {
                    var writability = EvaluatePlaceWritabilityResult(unary.Operand, operand, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: false);
                    if (!writability.IsWritable)
                    {
                        ReportInvalidAssignmentTarget(writability, unary.Operand.GetSpan() ?? default, unary.Operand.GetSource());
                    }
                    else
                    {
                        context.Diagnostics.ReportCannotAssignToImmutable(
                            unary.Operand.GetSpan() ?? default,
                            operand.ToDisplayString(context),
                            "target is an immutable alias",
                            unary.Operand.GetSource());
                    }
                    return TypeRef.Error;
                }

                if (TryResolveAddressOfOperator(OperatorKind.AddressOfMut, operand, unary, isMutablePlace: true, out var explicitMutAddr))
                    return wasDyn ? TypeRef.Dyn(explicitMutAddr, isExplicitDyn: true) : explicitMutAddr;

                context.Diagnostics.ReportUnaryTypeMismatch(
                    unary.OperatorToken.Span,
                    "&mut",
                    unary.Operand.GetSpan() ?? default,
                    operand.ToQualifiedString(context),
                    operandLabel: operand.ToLabelString(context, scope),
                    opName: KnownIntrinsics.GetOperatorName(OperatorKind.AddressOfMut),
                    source: unary.GetSource());
                return TypeRef.Error;
            }

            bool isMutableBorrow = !isOperandReadOnlyAlias &&
                !IsImmutableBorrowOperand(unary.Operand, scope, containingFunction) &&
                expectedExpressionTypes.TryGetValue(unary, out var expectedAddrType) &&
                TypeRef.UnwrapDyn(expectedAddrType).SpecialType is ReferenceSemanticType { IsMutable: true } or PointerSemanticType { IsMutable: true } or AliasSemanticType { IsMutable: true, IsUnsafe: false };

            if (isMutableBorrow && TryResolveAddressOfOperator(OperatorKind.AddressOfMut, operand, unary, isMutablePlace: true, out var mutAddrResult))
                return wasDyn ? TypeRef.Dyn(mutAddrResult, isExplicitDyn: true) : mutAddrResult;

            if (TryResolveAddressOfOperator(OperatorKind.AddressOf, operand, unary, isMutablePlace: false, out var addrResult))
                return wasDyn ? TypeRef.Dyn(addrResult, isExplicitDyn: true) : addrResult;

            context.Diagnostics.ReportUnaryTypeMismatch(
                unary.OperatorToken.Span,
                unary.OperatorToken.Value ?? "&",
                unary.Operand.GetSpan() ?? default,
                operand.ToQualifiedString(context),
                operandLabel: operand.ToLabelString(context, scope),
                opName: KnownIntrinsics.GetOperatorName(isMutableBorrow ? OperatorKind.AddressOfMut : OperatorKind.AddressOf),
                source: unary.GetSource());
            return TypeRef.Error;
        }

        if (unary.IsOutManagedReference)
        {
            if (operand.IsError || operand.IsUnresolved)
                return operand;
            return TypeRef.ManagedReference(operand, isMutable: true, isOut: true);
        }

        if (opKind == OperatorKind.Dereference)
        {
            if (TryResolveUnaryOverload(OperatorKind.Dereference, operand, unary, out var derefResult) ||
                TryResolveUnaryOperatorViaConformances(OperatorKind.Dereference, operand, unary, out derefResult))
            {
                if (derefResult.IsError)
                    return TypeRef.Error;

                var unwrappedDeref = TypeRef.UnwrapDyn(derefResult).SpecialType;
                if (unwrappedDeref is ReferenceSemanticType derefRef)
                {
                    var localAlias = TypeRef.Alias(derefRef.ElementType, isMutable: derefRef.IsMutable, lifetime: derefRef.Lifetime, isOut: derefRef.IsOut);
                    return derefResult.SpecialType is DynSemanticType || wasDyn ? TypeRef.Dyn(localAlias, isExplicitDyn: true) : localAlias;
                }
                if (unwrappedDeref is PointerSemanticType derefPtr)
                {
                    var unsafeAlias = TypeRef.Alias(derefPtr.ElementType, isMutable: derefPtr.IsMutable, isUnsafe: true);
                    return derefResult.SpecialType is DynSemanticType || wasDyn ? TypeRef.Dyn(unsafeAlias, isExplicitDyn: true) : unsafeAlias;
                }
                if (unwrappedDeref is ManagedReferenceSemanticType derefMref)
                {
                    var managedAlias = TypeRef.Alias(derefMref.ElementType, isMutable: derefMref.IsMutable, isUnsafe: false, isOut: derefMref.IsOut);
                    return derefResult.SpecialType is DynSemanticType || wasDyn ? TypeRef.Dyn(managedAlias, isExplicitDyn: true) : managedAlias;
                }
                return wasDyn ? TypeRef.Dyn(derefResult, isExplicitDyn: true) : derefResult;
            }

            if (!operand.IsUnresolved && !operand.IsError && !operand.IsInferred)
            {
                context.Diagnostics.ReportUnaryTypeMismatch(
                    unary.OperatorToken.Span,
                    unary.OperatorToken.Value,
                    unary.Operand.GetSpan() ?? default,
                    operand.ToQualifiedString(context),
                    operandLabel: operand.ToLabelString(context, scope),
                    opName: KnownIntrinsics.GetOperatorName(OperatorKind.Dereference),
                    source: unary.GetSource());
            }
            return TypeRef.Error;
        }

        // 2. Uncollapsed literal unary (e.g. -10 maintains uncollapsed Int literal)
        if (operand.IsLiteral)
            return operand;

        // 4. Overload lookup through DiscoveredOperators for user-defined types
        if (opKind == OperatorKind.Try)
        {
            if (TryResolveUnaryOverload(opKind, operand, unary, out var tryResult))
            {
                if (tryResult.SpecialType is UnionSemanticType union && union.Variants.Count == 2)
                {
                    var returnPayloadType = union.Variants[0];
                    var failType = union.Variants[1];

                    // Check enclosing function return type
                    var enclosingReturn = GetEnclosingFunctionReturnType(containingFunction);
                    if (enclosingReturn is { IsError: false, IsUnresolved: false } encRet)
                    {
                        if (!IsAssignableOrImplicitCast(encRet, failType, unary))
                        {
                            context.Diagnostics.ReportReturnTypeMismatch(
                                unary.OperatorToken.Span,
                                failType.ToQualifiedString(context),
                                encRet.ToQualifiedString(context),
                                exprLabel: failType.ToLabelString(context, scope),
                                returnLabel: encRet.ToLabelString(context, scope),
                                source: unary.GetSource());
                        }
                    }

                    return returnPayloadType;
                }
                return tryResult;
            }
        }
        else if (TryResolveUnaryOverload(opKind, operand, unary, out var overloadResult))
        {
            return overloadResult;
        }
        else if (TryResolveUnaryOperatorViaConformances(opKind, operand, unary, out var confResult))
        {
            return confResult;
        }

        // 5. No unary overload found: report MH2002
        if (!operand.IsUnresolved && !operand.IsError && !operand.IsInferred)
        {
            var opName = KnownIntrinsics.GetOperatorName(opKind);
            context.Diagnostics.ReportUnaryTypeMismatch(
                unary.OperatorToken.Span,
                unary.OperatorToken.Value,
                unary.Operand.GetSpan() ?? default,
                operand.ToQualifiedString(context),
                operandLabel: operand.ToLabelString(context, scope),
                opName: opName,
                source: unary.GetSource());
        }

        return TypeRef.Error;
    }

    /// <summary>
    /// Maps a unary token kind and position (prefix vs. postfix) to its corresponding <see cref="OperatorKind"/>.
    /// </summary>
    /// <param name="tokenKind">The operator token kind.</param>
    /// <param name="position">Whether the unary operator appears as a prefix or postfix.</param>
    /// <returns>The mapped <see cref="OperatorKind"/>, or <see cref="OperatorKind.None"/> if unmapped.</returns>
    private static OperatorKind GetUnaryOperatorKind(TokenKind tokenKind, UnaryPosition position) => tokenKind switch
    {
        TokenKind.Minus => OperatorKind.UnaryNegation,
        TokenKind.Plus => OperatorKind.UnaryPositive,
        TokenKind.ExclamationMark => position == UnaryPosition.Prefix ? OperatorKind.LogicalNot : OperatorKind.Unwrap,
        TokenKind.QuestionMark => position == UnaryPosition.Postfix ? OperatorKind.Try : OperatorKind.None,
        TokenKind.Tilde => OperatorKind.BitwiseNot,
        TokenKind.Ampersand => OperatorKind.AddressOf,
        TokenKind.Asterisk => OperatorKind.Dereference,
        _ => OperatorKind.None
    };

    /// <summary>
    /// Attempts to find a user-defined unary operator overload implemented on the operand type.
    /// </summary>
    /// <param name="kind">The unary operator kind.</param>
    /// <param name="operand">The semantic type of the operand.</param>
    /// <param name="syntax">The syntax node to bind in the resolution tree if matched.</param>
    /// <param name="result">The return type of the matching unary operator method.</param>
    /// <returns><see langword="true"/> if a matching unary operator was found; otherwise <see langword="false"/>.</returns>
    /// <summary>
    /// Resolves an inline <c>out let [mut] x[: T]</c> call-argument declaration into a local variable
    /// bound in the enclosing scope, returning the matching <c>out&amp;</c> or managed <c>out</c> type.
    /// </summary>
    private TypeRef ResolveOutLet(OutLetExpression outLet, Scope scope, SymbolHandle containingFunction)
    {
        bool isManagedOut = !outLet.HasAddressOf;
        TypeRef elemType = TypeRef.Unresolved;

        if (outLet.ExplicitType is { } expSyntax)
        {
            elemType = ResolveTypeSyntax(expSyntax, scope);
        }
        else if (expectedExpressionTypes.TryGetValue(outLet, out var expType))
        {
            var unwrapped = TypeRef.UnwrapDyn(expType).SpecialType;
            elemType = unwrapped switch
            {
                ReferenceSemanticType rf => rf.ElementType,
                ManagedReferenceSemanticType mrf => mrf.ElementType,
                AliasSemanticType al => al.TargetType,
                _ => expType
            };
            isManagedOut = unwrapped is ManagedReferenceSemanticType { IsOut: true };
        }

        if (elemType.IsError)
            return TypeRef.Error;

        if (elemType.IsUnresolved)
        {
            context.Diagnostics.ReportOutLetInInvalidPosition(outLet.GetSpan() ?? default, outLet.GetSource());
            return TypeRef.Error;
        }

        if (!outLet.IsDiscard)
        {
            var flags = outLet.IsMutable ? VariableFlags.Mut : VariableFlags.None;
            var localSym = context.CreateLocalVariableSymbol(
                scope,
                new SymbolPart(outLet.Identifier.Value),
                containingFunction,
                syntax: null,
                out var localHandle);
            localSym.Flags = flags;
            localSym.Type = elemType;
            context.ResolvedTree.AddReference(outLet, localHandle);
        }

        return isManagedOut
            ? TypeRef.ManagedReference(elemType, isMutable: true, isOut: true)
            : TypeRef.Reference(elemType, isMutable: true, isOut: true);
    }

    private bool TryResolveAddressOfOperator(OperatorKind addrKind, TypeRef operand, UnaryExpression unary, bool isMutablePlace, out TypeRef result)
    {
        if (DeclarationResolutionPass.IsManagedType(context, operand) || IsPlaceRootManaged(unary.Operand))
        {
            result = TypeRef.Error;
            return false;
        }

        if (TryResolveUnaryOverload(addrKind, operand, unary, out result, allowImplicitValueReceiver: false, isWritablePlace: isMutablePlace) ||
            TryResolveUnaryOperatorViaConformances(addrKind, operand, unary, out result, allowImplicitValueReceiver: isMutablePlace))
        {
            if (result.SpecialType is ReferenceSemanticType rf && rf.Lifetime.Kind == LifetimeKind.Elided)
                result = TypeRef.Reference(rf.ElementType, isMutable: rf.IsMutable, lifetime: LifetimeRef.None, isOut: rf.IsOut);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Attempts to find and bind a user-defined unary operator overload in the owned or extension scopes of <paramref name="operand"/>.
    /// </summary>
    /// <param name="kind">The unary operator kind.</param>
    /// <param name="operand">The operand semantic type.</param>
    /// <param name="syntax">The syntax node at which to record the matched operator reference.</param>
    /// <param name="result">Receives the instantiated return type of the matched operator.</param>
    /// <param name="allowImplicitValueReceiver">Whether extension value-receiver checks may be relaxed.</param>
    /// <param name="isWritablePlace">Whether the caller has already proven the operand expression is a writable place.</param>
    /// <returns><see langword="true"/> if a matching unary operator overload was found; otherwise <see langword="false"/>.</returns>
    private bool TryResolveUnaryOverload(
        OperatorKind kind,
        TypeRef operand,
        SyntaxNode syntax,
        out TypeRef result,
        bool allowImplicitValueReceiver = false,
        bool isWritablePlace = false)
    {
        result = TypeRef.Unresolved;

        if (!TryGetOperatorsForType(kind, operand, out var candidates))
            return false;

        operand = TypeRef.UnwrapDyn(operand);
        var candidateScopes = GetOperatorCandidateScopes(operand).ToList();
        if (candidateScopes.Count == 0)
            return false;

        var matches = new List<(SymbolHandle MethodH, FunctionSymbol Method, OperatorCandidateScope Scope, TypeRef ReturnType)>();
        SpecificityTier bestTier = (SpecificityTier)255;

        foreach (var candidateScope in candidateScopes)
        {
            var tier = GetCandidateSpecificityTier(candidateScope.Owner);
            if (matches.Count > 0 && tier > bestTier)
                break;

            foreach (var candidate in candidates)
            {
                var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
                if (ifaceSym is null)
                    continue;

                foreach (var (methodH, sym) in candidateScope.Scope.Symbols)
                {
                    if (sym is not FunctionSymbol method ||
                        !IsOperatorCandidateMethod(method, ifaceSym, candidate, candidateScope.BaseTypes))
                    {
                        continue;
                    }

                    // Check if instance method on receiver or static unary accepting operand
                    if (method.Parameters.Count == 0)
                    {
                        var ret = SubstituteIfNeeded(method.ReturnType, candidateScope.TypeArgs);
                        matches.Add((methodH, method, candidateScope, ret));
                        bestTier = tier;
                    }
                    else if (method.Parameters.Count == 1 && context.GetParameterSymbol(method.Parameters[0]) is { } p)
                    {
                        if (p.Syntax?.Declarator.IsReceiver == true)
                        {
                            bool requiresMut = IsMutableReceiverKind(p.Syntax.Declarator.ReceiverKind);
                            if (requiresMut && !isWritablePlace && !allowImplicitValueReceiver && !IsOperandMutableForReceiver(operand))
                                continue;

                            if (p.Syntax.Declarator.ReceiverKind == ReceiverKind.Value &&
                                !allowImplicitValueReceiver &&
                                candidateScope.Owner is ExtensionSymbol &&
                                !SubstituteIfNeeded(p.Type, candidateScope.TypeArgs).IsAssignableFrom(operand, context))
                            {
                                continue;
                            }

                            var ret = SubstituteIfNeeded(method.ReturnType, candidateScope.TypeArgs);
                            matches.Add((methodH, method, candidateScope, ret));
                            bestTier = tier;
                        }
                        else if (SubstituteIfNeeded(p.Type, candidateScope.TypeArgs).IsAssignableFrom(operand, context))
                        {
                            var ret = SubstituteIfNeeded(method.ReturnType, candidateScope.TypeArgs);
                            matches.Add((methodH, method, candidateScope, ret));
                            bestTier = tier;
                        }
                    }
                }
            }
        }

        if (matches.Count > 0)
        {
            var winner = matches[0];
            if (matches.Count > 1 && bestTier == SpecificityTier.BlanketGenericExtension)
            {
                var bestBlankets = FilterUndominatedBlankets(
                    context,
                    matches,
                    static m => m.Scope.Owner as ExtensionSymbol);
                if (bestBlankets.Count > 1)
                {
                    context.Diagnostics.ReportAmbiguousExtensionMethod(
                        syntax.GetSpan() ?? default,
                        KnownIntrinsics.GetOperatorName(kind),
                        syntax.GetSource(),
                        bestBlankets.Select(b => new AmbiguityCandidate(b.Scope.Owner.Name.Text, b.Method.Syntax?.GetSpan() ?? default, b.Method.Syntax?.GetSource())).Distinct().ToList());
                    result = TypeRef.Error;
                    return true;
                }
                winner = bestBlankets[0];
            }

            context.ResolvedTree.AddReference(syntax, winner.MethodH);
            result = winner.ReturnType;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves an assignment expression (<c>=</c>, <c>+=</c>, <c>-=</c>, etc.).
    /// <para>
    /// Verifies that the LHS denotes a valid assignable L-value (<c>MH2003</c>).
    /// For simple assignment (<c>=</c>), if the RHS is an uncollapsed literal, immediately collapses
    /// the RHS (and its retroactive subtree) to the LHS type.
    /// Checks type assignability and implicit conversion operators (<see cref="TryResolveImplicitCast"/>),
    /// reporting <c>MH2004</c> on mismatch.
    /// </para>
    /// </summary>
    /// <param name="assignment">The assignment expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved type of the assignment (the LHS type), or <see cref="TypeRef.Error"/> on failure.</returns>
    private TypeRef ResolveAssignment(AssignmentExpression assignment, Scope scope, SymbolHandle containingFunction)
    {
        bool isSimpleAssign = assignment.EqualsOperator.Kind == TokenKind.Equals;
        TypeRef lhs;
        if (isSimpleAssign)
        {
            simpleAssignmentLhsTargets.Add(assignment.LhsExpression);
            try { lhs = ResolveExpression(assignment.LhsExpression, scope, containingFunction); }
            finally { simpleAssignmentLhsTargets.Remove(assignment.LhsExpression); }
        }
        else
        {
            mutableGenericIndexTargets.Add(assignment.LhsExpression);
            try { lhs = ResolveExpression(assignment.LhsExpression, scope, containingFunction); }
            finally { mutableGenericIndexTargets.Remove(assignment.LhsExpression); }
        }
        if (assignment.LhsExpression is MemberAccessExpression lhsMemberAccess)
            TryUpgradeArrowHopsToMutable(lhsMemberAccess, scope, containingFunction, out _);

        var targetType = lhs;
        if (TypeRef.UnwrapDyn(lhs).SpecialType is AliasSemanticType lhsAlias)
        {
            if (!lhsAlias.IsMutable)
            {
                var aliasResult = EvaluatePlaceWritabilityResult(assignment.LhsExpression, lhs, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: true);
                ReportInvalidAssignmentTarget(aliasResult, assignment.LhsExpression.GetSpan() ?? default, assignment.GetSource());
                return TypeRef.Error;
            }
            targetType = lhs.SpecialType is DynSemanticType ? TypeRef.Dyn(lhsAlias.TargetType, isExplicitDyn: true) : lhsAlias.TargetType;
        }
        else if (context.ResolvedTree.TryGetGenericIndexOperator(assignment.LhsExpression, out var genOpInfo) &&
                 !genOpInfo.IsSetter &&
                 TypeRef.UnwrapDyn(lhs).SpecialType is ReferenceSemanticType lhsGenRef)
        {
            if (!lhsGenRef.IsMutable)
            {
                var refResult = EvaluatePlaceWritabilityResult(assignment.LhsExpression, lhs, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: true);
                ReportInvalidAssignmentTarget(refResult, assignment.LhsExpression.GetSpan() ?? default, assignment.GetSource());
                return TypeRef.Error;
            }
            targetType = lhs.SpecialType is DynSemanticType ? TypeRef.Dyn(lhsGenRef.ElementType, isExplicitDyn: true) : lhsGenRef.ElementType;
        }

        if (!targetType.IsInferred && !targetType.IsUnresolved && !targetType.IsError && !targetType.IsLiteral)
            expectedExpressionTypes[assignment.RhsExpression] = targetType;
        var rhs = ResolveExpression(assignment.RhsExpression, scope, containingFunction);

        // 1. Verify that the LHS expression denotes a valid writable L-value
        bool allowUninitLocal = assignment.EqualsOperator.Kind == TokenKind.Equals;
        var lhsWritability = EvaluatePlaceWritabilityResult(assignment.LhsExpression, lhs, scope, containingFunction, allowUninitLocal, isAssignmentTarget: true);
        if (!lhsWritability.IsWritable)
        {
            ReportInvalidAssignmentTarget(lhsWritability, assignment.LhsExpression.GetSpan() ?? default, assignment.GetSource());
            return TypeRef.Error;
        }

        // Cannot assign to Never
        if (targetType.IsNever(context))
        {
            context.Diagnostics.ReportAssignmentTypeMismatch(
                assignment.EqualsOperator.Span,
                rhs.ToQualifiedString(context),
                targetType.ToQualifiedString(context),
                rhsLabel: rhs.ToLabelString(context, scope),
                lhsLabel: targetType.ToLabelString(context, scope),
                source: assignment.GetSource());
            return TypeRef.Error;
        }

        // Bottom type semantics: if rhs is Never, it is unconditionally assignable to any target
        if (rhs.IsNever(context))
        {
            return targetType;
        }

        var opToken = assignment.EqualsOperator.Kind;
        if (opToken == TokenKind.Equals)
        {
            TypeRef unionConstructType = default;
            if (isSimpleAssign &&
                assignment.LhsExpression is MemberAccessExpression lhsUnionMae &&
                context.ResolvedTree.TryGetReference(lhsUnionMae, out var lhsUnionVarH) &&
                context.GetUnionVariantSymbol(lhsUnionVarH) is not null &&
                (lhsUnionMae.Expression is TypeAsExpression or TypeExpression ||
                 (context.ResolvedTree.TryGetReference(lhsUnionMae.Expression, out var recvTypeSymH) &&
                  context.GetSymbol(recvTypeSymH) is TypeSymbol)))
            {
                unionConstructType = context.GetExpressionType(lhsUnionMae.Expression) ?? TypeRef.Unresolved;
                if (unionConstructType.IsUnresolved && context.ResolvedTree.TryGetReference(lhsUnionMae.Expression, out var fallbackUnionH))
                    unionConstructType = TypeRef.Resolved(fallbackUnionH);
            }

            // 2a-inf. Unified Phase 1 inference: if either side contains a TypeVar, unify instead of eager defaulting.
            if (InferenceContext.ContainsTypeVar(targetType) || InferenceContext.ContainsTypeVar(rhs))
            {
                LocalVariableSymbol? lhsLocalHint = null;
                if (context.ResolvedTree.TryGetReference(assignment.LhsExpression, out var lhsSymH) &&
                    context.GetSymbol(lhsSymH) is LocalVariableSymbol lhsLocalSym)
                {
                    lhsLocalHint = lhsLocalSym;
                }

                if (!TryUnifyInference(targetType, rhs, assignment.EqualsOperator.Span, assignment.GetSource(), scope, lhsLocalHint))
                    return TypeRef.Error;

                if (rhs.IsLiteral)
                {
                    inference.AddDeferredObligation(new DeferredObligation(
                        DeferredObligationKind.LiteralExprCollapse,
                        assignment.RhsExpression,
                        targetType,
                        rhs,
                        scope,
                        containingFunction,
                        lhsLocalHint,
                        assignment.EqualsOperator.Span,
                        assignment.GetSource()));
                }

                var unified = inference.ResolveShallow(targetType);
                if (lhsLocalHint is not null && !unified.IsTypeVar && !InferenceContext.ContainsTypeVar(unified))
                    lhsLocalHint.Type = unified;
                return unionConstructType != default ? unionConstructType : unified;
            }

            // 2a. If LHS is an unconstrained literal (e.g. let mut x = 100; x = Some();), collapse LHS to RHS type if compatible
            if (ContainsUncollapsedLiteral(targetType) && !ContainsUncollapsedLiteral(rhs) && !rhs.IsError && !rhs.IsUnresolved && !rhs.IsInferred)
            {
                if (IsLiteralCompatibleWith(targetType, rhs))
                {
                    var collapsed = CollapseExpression(assignment.LhsExpression, rhs, scope, containingFunction);
                    return collapsed.IsError ? TypeRef.Error : rhs;
                }
            }

            // 2b. If RHS is an unconstrained literal (or literal collection), eagerly collapse it to the target LHS type
            if (ContainsUncollapsedLiteral(rhs) && !ContainsUncollapsedLiteral(targetType) && !targetType.IsError && !targetType.IsUnresolved && !targetType.IsInferred)
            {
                var collapsed = CollapseExpression(assignment.RhsExpression, targetType, scope, containingFunction);
                return collapsed.IsError ? TypeRef.Error : (unionConstructType != default ? unionConstructType : targetType);
            }

            // 2c. Target-typed collection expression
            if (assignment.RhsExpression is CollectionExpression colExpr)
            {
                TypeCheckCollectionExpression(colExpr, targetType, scope, containingFunction, assignment);
                return unionConstructType != default ? unionConstructType : targetType;
            }

            // 2d. Tuple destructuring assignment: (a, b) = pt;
            if (assignment.LhsExpression is TupleExpression tupleLhs)
            {
                if (TryResolveDeconstructTuple(rhs, out var rhsTuple, out var deconstructMethod))
                {
                    if (deconstructMethod != default)
                        context.ResolvedTree.AddReference(assignment, deconstructMethod);

                    if (tupleLhs.Arguments.Count != rhsTuple!.Elements.Count)
                    {
                        context.Diagnostics.ReportTupleDestructureMismatch(
                            tupleLhs.GetSpan() ?? default,
                            $"expected {tupleLhs.Arguments.Count} elements, but right-hand side provides {rhsTuple.Elements.Count}",
                            assignment.GetSource());
                    }
                    else
                    {
                        for (int i = 0; i < tupleLhs.Arguments.Count; i++)
                        {
                            var lhsElemExpr = tupleLhs.Arguments[i];
                            var lhsElemType = context.GetExpressionType(lhsElemExpr) ?? TypeRef.Unresolved;
                            var rhsElemType = rhsTuple.Elements[i].Type;

                            if (rhsElemType.IsLiteral && !lhsElemType.IsLiteral && !lhsElemType.IsError && !lhsElemType.IsUnresolved && !lhsElemType.IsInferred)
                            {
                                CollapseExpression(lhsElemExpr, rhsElemType, scope, containingFunction);
                            }
                            else if (!IsAssignableOrImplicitCast(lhsElemType, rhsElemType, lhsElemExpr))
                            {
                                context.Diagnostics.ReportAssignmentTypeMismatch(
                                    lhsElemExpr.GetSpan() ?? default,
                                    rhsElemType.ToQualifiedString(context),
                                    lhsElemType.ToQualifiedString(context),
                                    rhsLabel: rhsElemType.ToLabelString(context, scope),
                                    lhsLabel: lhsElemType.ToLabelString(context, scope),
                                    source: assignment.GetSource());
                            }
                        }
                    }
                    return targetType;
                }
                else if (!rhs.IsError && !rhs.IsInferred && !rhs.IsUnresolved)
                {
                    context.Diagnostics.ReportTupleDestructureMismatch(
                        assignment.RhsExpression.GetSpan() ?? default,
                        $"cannot destructure non-tuple expression of type '{rhs.ToDisplayString(context)}'",
                        assignment.GetSource());
                    return TypeRef.Error;
                }
            }

            // 3. Verify type compatibility: assignability or registered implicit conversion operator
            if (!IsAssignableOrImplicitCast(targetType, rhs, assignment.RhsExpression) &&
                !targetType.IsError && !targetType.IsUnresolved && !targetType.IsInferred &&
                !rhs.IsError && !rhs.IsUnresolved && !rhs.IsInferred &&
                assignment.RhsExpression is not CollectionExpression)
            {
                if (TypeRef.IsNonContiguousSplitBase(targetType, rhs, context, out var splitBaseName))
                {
                    context.Diagnostics.ReportNonContiguousBaseConversion(
                        assignment.RhsExpression.GetSpan() ?? assignment.EqualsOperator.Span,
                        splitBaseName!,
                        assignment.GetSource());
                }
                else
                {
                    context.Diagnostics.ReportAssignmentTypeMismatch(
                        assignment.EqualsOperator.Span,
                        rhs.ToQualifiedString(context),
                        targetType.ToQualifiedString(context),
                        rhsLabel: rhs.ToLabelString(context, scope),
                        lhsLabel: targetType.ToLabelString(context, scope),
                        source: assignment.GetSource());
                }
            }
            else if (!targetType.IsError && !targetType.IsUnresolved && !targetType.IsInferred &&
                     !rhs.IsError && !rhs.IsUnresolved && !rhs.IsInferred)
            {
                ValidateConformanceConversion(rhs, targetType, assignment.RhsExpression, scope, containingFunction);
            }

            return unionConstructType != default ? unionConstructType : targetType;
        }

        // Compound assignments (+=, -=, etc.) return LHS type and record underlying operator usage
        if (lhs.IsLiteral && !rhs.IsLiteral && !rhs.IsError && !rhs.IsUnresolved && !rhs.IsInferred)
        {
            if (IsLiteralCompatibleWith(lhs, rhs))
            {
                var collapsed = CollapseExpression(assignment.LhsExpression, rhs, scope, containingFunction);
                if (collapsed.IsError)
                    return TypeRef.Error;
                targetType = rhs;
            }
        }

        var compoundOp = opToken switch
        {
            TokenKind.PlusEquals => OperatorKind.AdditionAssignment,
            TokenKind.MinusEquals => OperatorKind.SubtractionAssignment,
            TokenKind.AsteriskEquals => OperatorKind.MultiplicationAssignment,
            TokenKind.ForwardSlashEquals => OperatorKind.DivisionAssignment,
            TokenKind.PercentageEquals => OperatorKind.RemainderAssignment,
            TokenKind.AmpersandEquals => OperatorKind.BitwiseAndAssignment,
            TokenKind.VerticalBarEquals => OperatorKind.BitwiseOrAssignment,
            TokenKind.CaretEquals => OperatorKind.BitwiseXorAssignment,
            TokenKind.LessThanLessThanEquals => OperatorKind.LeftShiftAssignment,
            TokenKind.GreaterThanGreaterThanEquals => OperatorKind.RightShiftAssignment,
            _ => OperatorKind.None
        };

        if (compoundOp != OperatorKind.None && !targetType.IsError && !targetType.IsUnresolved && !targetType.IsInferred &&
            !rhs.IsError && !rhs.IsUnresolved && !rhs.IsInferred)
        {
            bool opResolved = false;
            if (rhs.IsLiteral && !targetType.IsLiteral)
            {
                opResolved = TryResolveOneLiteralBinary(compoundOp, assignment, assignment.RhsExpression, rhs, targetType, isLhsLiteral: false, scope, containingFunction, out _);
            }
            else if (!targetType.IsLiteral && !rhs.IsLiteral)
            {
                opResolved = TryResolveBinaryOperatorCached(compoundOp, targetType, rhs, assignment, out _);
            }
            else
            {
                opResolved = true;
            }

            if (!opResolved)
            {
                var opName = KnownIntrinsics.GetOperatorName(compoundOp);
                context.Diagnostics.ReportTypeMismatch(
                    assignment.EqualsOperator.Span,
                    assignment.EqualsOperator.Value,
                    assignment.LhsExpression.GetSpan() ?? default,
                    targetType.ToQualifiedString(context),
                    assignment.RhsExpression.GetSpan() ?? default,
                    rhs.ToQualifiedString(context),
                    lhsLabel: targetType.ToLabelString(context, scope),
                    rhsLabel: rhs.ToLabelString(context, scope),
                    opName: opName,
                    source: assignment.GetSource());
                return TypeRef.Error;
            }
        }

        return lhs.IsLiteral && !rhs.IsLiteral && !rhs.IsError && !rhs.IsUnresolved && !rhs.IsInferred ? targetType : lhs;
    }

    private bool ReceiverMatchesOperator(OperatorKind kind, ParameterSymbol p0, TypeRef p0Type, TypeRef lhs)
    {
        if (p0Type.IsAssignableFrom(lhs, context))
            return true;
        if (kind is OperatorKind.AdditionAssignment or OperatorKind.SubtractionAssignment
                or OperatorKind.MultiplicationAssignment or OperatorKind.DivisionAssignment
                or OperatorKind.RemainderAssignment or OperatorKind.BitwiseAndAssignment
                or OperatorKind.BitwiseOrAssignment or OperatorKind.BitwiseXorAssignment
                or OperatorKind.LeftShiftAssignment or OperatorKind.RightShiftAssignment &&
            p0.IsReceiver &&
            TypeRef.UnwrapDyn(p0Type).SpecialType is ReferenceSemanticType rf)
        {
            return rf.ElementType.IsAssignableFrom(lhs, context);
        }
        return false;
    }

    private enum PlaceWritability
    {
        Writable,
        Immutable,
        NotAnLValue
    }

    private readonly record struct PlaceWritabilityResult(
        PlaceWritability Status,
        string? TargetDescription = null,
        string? Reason = null)
    {
        public bool IsWritable => Status == PlaceWritability.Writable;
        /// <summary>Creates a writable place-writability result.</summary>
        public static PlaceWritabilityResult Writable() => new(PlaceWritability.Writable);
        /// <summary>Creates a result indicating the expression is not an L-value.</summary>
        public static PlaceWritabilityResult NotAnLValue() => new(PlaceWritability.NotAnLValue);
        /// <summary>Creates an immutable-place result describing the target and reason.</summary>
        public static PlaceWritabilityResult Immutable(string target, string reason) => new(PlaceWritability.Immutable, target, reason);
    }

    /// <summary>Reports either an immutable-target or non-L-value assignment diagnostic based on <paramref name="result"/>.</summary>
    private void ReportInvalidAssignmentTarget(PlaceWritabilityResult result, Maho.Text.TextSpan span, Maho.Text.SourceText? source)
    {
        if (result.Status == PlaceWritability.Immutable)
        {
            context.Diagnostics.ReportCannotAssignToImmutable(
                span,
                result.TargetDescription ?? "variable",
                result.Reason ?? "target is immutable",
                source);
        }
        else
        {
            context.Diagnostics.ReportCannotAssignToNonLValue(span, source);
        }
    }

    /// <summary>
    /// Determines whether the given expression denotes a valid writable L-value (assignable storage location),
    /// enforcing immutability-by-default on variables, parameters, <c>this&amp;</c>, and struct fields.
    /// </summary>
    internal bool IsExpressionLValue(
        Expression expr,
        TypeRef resolvedType,
        Scope? scope = null,
        SymbolHandle containingFunction = default,
        bool allowUninitLocal = true)
    {
        return EvaluatePlaceWritabilityResult(expr, resolvedType, scope, containingFunction, allowUninitLocal, isAssignmentTarget: true).IsWritable;
    }

    /// <summary>Returns whether <paramref name="expr"/> evaluates to a writable storage location under the given mutability rules.</summary>
    private bool EvaluatePlaceWritability(
        Expression expr,
        TypeRef resolvedType,
        Scope? scope,
        SymbolHandle containingFunction,
        bool allowUninitLocal,
        bool isAssignmentTarget)
    {
        return EvaluatePlaceWritabilityResult(expr, resolvedType, scope, containingFunction, allowUninitLocal, isAssignmentTarget).IsWritable;
    }

    /// <summary>
    /// Evaluates whether <paramref name="expr"/> denotes a writable place and returns a detailed <see cref="PlaceWritabilityResult"/>
    /// covering aliases, tuples, dereferences, indexers, member projections, locals, parameters, fields, globals, and temporaries.
    /// </summary>
    /// <param name="expr">The place expression to check.</param>
    /// <param name="resolvedType">The resolved type of <paramref name="expr"/>.</param>
    /// <param name="scope">Optional current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <param name="allowUninitLocal">Whether an uninitialized immutable local variable may be written once.</param>
    /// <param name="isAssignmentTarget">Whether the check is for direct assignment rather than borrowing/mutation through an expression.</param>
    /// <returns>A <see cref="PlaceWritabilityResult"/> describing writability or the exact immutability/non-L-value reason.</returns>
    private PlaceWritabilityResult EvaluatePlaceWritabilityResult(
        Expression expr,
        TypeRef resolvedType,
        Scope? scope,
        SymbolHandle containingFunction,
        bool allowUninitLocal,
        bool isAssignmentTarget)
    {
        while (expr is ParenthesizedExpression p)
            expr = p.Expression;

        var unwrappedResolved = TypeRef.UnwrapDyn(resolvedType).SpecialType;
        if (unwrappedResolved is AliasSemanticType aliasSem)
        {
            if (aliasSem.IsMutable)
                return PlaceWritabilityResult.Writable();
            string aliasTarget = expr is NamedExpression ne ? $"variable '{ne.Identifier.Value}'" : "alias";
            return PlaceWritabilityResult.Immutable(aliasTarget, "alias was not declared 'mut &'");
        }

        if (expr is TupleExpression tupleExpr)
        {
            foreach (var arg in tupleExpr.Arguments)
            {
                var argResult = EvaluatePlaceWritabilityResult(arg, context.GetExpressionType(arg) ?? TypeRef.Unresolved, scope, containingFunction, allowUninitLocal, isAssignmentTarget);
                if (!argResult.IsWritable)
                    return argResult;
            }
            return PlaceWritabilityResult.Writable();
        }

        if (expr is UnaryExpression u && u.OperatorToken.Kind == TokenKind.Asterisk)
        {
            if (unwrappedResolved is ReferenceSemanticType refDeref)
                return refDeref.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("reference target", "cannot assign through immutable '&'");
            if (unwrappedResolved is PointerSemanticType ptrDeref)
                return ptrDeref.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("pointer target", "cannot assign through immutable '*'");
            var opType = TypeRef.UnwrapDyn(context.GetExpressionType(u.Operand) ?? TypeRef.Unresolved).SpecialType;
            if (opType is PointerSemanticType pSem)
                return pSem.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("pointer target", "cannot assign through immutable '*'");
            if (opType is ReferenceSemanticType rSem)
                return rSem.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("reference target", "cannot assign through immutable '&'");
            return PlaceWritabilityResult.Writable();
        }

        if (context.ResolvedTree.TryGetGenericSetterMethod(expr, out _))
        {
            Expression? genRecv = expr switch
            {
                GenericIndexExpression gi => gi.Expression,
                MemberAccessExpression mae => mae.Expression,
                _ => null
            };
            if (genRecv is null)
            {
                // Named value target (e.g. `ob<10> = v`): `expr` already holds `NamedExpression` reference to receiver symbol.
                if (expr is GenericNameExpression gNamed && context.ResolvedTree.TryGetReference(gNamed, out var valH))
                {
                    var valSym = context.GetSymbol(valH);
                    if (valSym is LocalVariableSymbol local)
                    {
                        bool isMut = local.Flags.HasFlag(VariableFlags.Mut) || local.Type.SpecialType is AliasSemanticType { IsMutable: true };
                        return isMut
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"local variable '{local.Name.Text}'", $"'{local.Name.Text}' was not declared 'mut'");
                    }
                    if (valSym is ParameterSymbol param)
                    {
                        bool isMut = param.Flags.HasFlag(VariableFlags.Mut) || IsTypeMutableIndirection(param.Type);
                        return isMut
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"parameter '{param.Name.Text}'", $"'{param.Name.Text}' is immutable");
                    }
                    if (valSym is FieldSymbol fs)
                    {
                        if (fs.Flags.HasFlag(VariableFlags.Readonly) && !IsConstructorOfFieldOwner(fs, containingFunction))
                            return PlaceWritabilityResult.Immutable($"readonly field '{fs.Name.Text}'", $"'{fs.Name.Text}' is declared 'readonly' and cannot be modified after initialization");
                        bool isMut = fs.Flags.HasFlag(VariableFlags.Static) ? fs.Flags.HasFlag(VariableFlags.Mut) : IsCurrentInstanceThisMutable(containingFunction);
                        return isMut ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable($"field '{fs.Name.Text}'", "cannot invoke mutable 'GenericSet' on immutable owner");
                    }
                    if (valSym is GlobalVariableSymbol gs)
                    {
                        return gs.Flags.HasFlag(VariableFlags.Mut)
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"variable '{gs.Name.Text}'", $"'{gs.Name.Text}' was not declared 'mut'");
                    }
                }
                return PlaceWritabilityResult.Writable();
            }
            var recvType = context.GetExpressionType(genRecv) ?? TypeRef.Unresolved;
            if (TypeRef.UnwrapDyn(recvType).SpecialType is ReferenceSemanticType rRecv)
                return rRecv.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("generic indexer target", "cannot assign through immutable '&'");
            if (TypeRef.UnwrapDyn(recvType).SpecialType is PointerSemanticType pRecv)
                return pRecv.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("generic indexer target", "cannot assign through immutable '*'");
            if (TypeRef.UnwrapDyn(recvType).SpecialType is AliasSemanticType aRecv)
                return aRecv.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("generic indexer target", "alias was not declared 'mut &'");
            return EvaluatePlaceWritabilityResult(genRecv, recvType, scope, containingFunction, allowUninitLocal, isAssignmentTarget: false);
        }

        if (expr is GenericIndexExpression ||
            (expr is Expression genIdxSite && context.ResolvedTree.TryGetGenericIndexOperator(genIdxSite, out var genOp) && !genOp.IsSetter))
        {
            if (unwrappedResolved is ReferenceSemanticType idxRef)
                return idxRef.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("generic indexer target", "cannot assign through immutable '&'");
            if (unwrappedResolved is AliasSemanticType idxAlias)
                return idxAlias.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("generic indexer target", "alias was not declared 'mut &'");
            return PlaceWritabilityResult.Immutable("generic indexer target", "generic indexer did not return a mutable reference or implement 'GenericSet'");
        }

        if (expr is PackIndexExpression packIdxExpr)
        {
            var recvType = context.GetExpressionType(packIdxExpr.Expression) ?? TypeRef.Unresolved;
            return EvaluatePlaceWritabilityResult(packIdxExpr.Expression, recvType, scope, containingFunction, allowUninitLocal, isAssignmentTarget);
        }

        if (expr is IndexExpression idxExpr)
        {
            if (unwrappedResolved is ReferenceSemanticType idxRef)
                return idxRef.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("indexer target", "cannot assign through immutable '&'");
            if (unwrappedResolved is AliasSemanticType idxAlias)
                return idxAlias.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("indexer target", "alias was not declared 'mut &'");
            var recvType = context.GetExpressionType(idxExpr.Expression) ?? TypeRef.Unresolved;
            if (TypeRef.UnwrapDyn(recvType).SpecialType is ReferenceSemanticType rRecv)
                return rRecv.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("indexer target", "cannot assign through immutable '&'");
            if (TypeRef.UnwrapDyn(recvType).SpecialType is PointerSemanticType pRecv)
                return pRecv.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("indexer target", "cannot assign through immutable '*'");
            if (TypeRef.UnwrapDyn(recvType).SpecialType is AliasSemanticType aRecv)
                return aRecv.IsMutable ? PlaceWritabilityResult.Writable() : PlaceWritabilityResult.Immutable("indexer target", "alias was not declared 'mut &'");
            return EvaluatePlaceWritabilityResult(idxExpr.Expression, recvType, scope, containingFunction, allowUninitLocal, isAssignmentTarget: false);
        }

        if (expr is MemberAccessExpression member)
        {
            if (context.ResolvedTree.TryGetReference(member, out var mH))
            {
                if (mH.Kind == SymbolKind.UnionVariant && context.GetUnionVariantSymbol(mH) is not null)
                {
                    if (allowUninitLocal &&
                        (member.Expression is TypeAsExpression or TypeExpression ||
                         (context.ResolvedTree.TryGetReference(member.Expression, out var uTypeH) &&
                          context.GetSymbol(uTypeH) is TypeSymbol)))
                    {
                        return PlaceWritabilityResult.Writable();
                    }
                }

                if (mH.Kind == SymbolKind.Constant)
                    return PlaceWritabilityResult.Immutable($"constant '{member.Identifier.Value}'", "constants cannot be reassigned");

                if (context.GetFieldSymbol(mH) is { } fieldSym)
                {
                    if (fieldSym.Flags.HasFlag(VariableFlags.Const))
                        return PlaceWritabilityResult.Immutable($"constant field '{fieldSym.Name.Text}'", "constants cannot be reassigned");
                    if (fieldSym.Flags.HasFlag(VariableFlags.Static))
                    {
                        return fieldSym.Flags.HasFlag(VariableFlags.Mut)
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"static field '{fieldSym.Name.Text}'", $"'{fieldSym.Name.Text}' was not declared 'mut'");
                    }
                    if (fieldSym.Flags.HasFlag(VariableFlags.Readonly))
                    {
                        if (!isAssignmentTarget &&
                            TypeRef.UnwrapDyn(fieldSym.Type).SpecialType is ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType)
                        {
                            return IsTypeMutableIndirection(fieldSym.Type)
                                ? PlaceWritabilityResult.Writable()
                                : PlaceWritabilityResult.Immutable($"readonly field '{fieldSym.Name.Text}'", $"'{fieldSym.Name.Text}' is an immutable reference");
                        }
                        if (!IsConstructorOfFieldOwner(fieldSym, containingFunction))
                        {
                            return PlaceWritabilityResult.Immutable(
                                $"readonly field '{fieldSym.Name.Text}'",
                                $"'{fieldSym.Name.Text}' is declared 'readonly' and cannot be modified after initialization");
                        }
                    }
                }

                if (mH.Kind == SymbolKind.Property && context.GetPropertySymbol(mH) is { } memberProp)
                {
                    if (memberProp.Flags.HasFlag(FunctionFlags.Static))
                        return PlaceWritabilityResult.Writable();

                    if (isAssignmentTarget &&
                        memberProp.SetterReceiver is { } srH &&
                        context.GetParameterSymbol(srH) is { IsReceiver: true } setRecv &&
                        !IsMutableReceiverKind(setRecv.ReceiverKind))
                    {
                        return PlaceWritabilityResult.Writable();
                    }
                }
            }

            if (context.ResolvedTree.TryGetArrowTargetType(member, out var recordedArrowTarget) ||
                member.Dot.Kind == TokenKind.MinusGreaterThan)
            {
                bool hasRecordedArrow = context.ResolvedTree.TryGetArrowTargetType(member, out _);
                bool isMutArrow;
                if (hasRecordedArrow)
                {
                    TryUpgradeArrowHopsToMutable(member, scope, containingFunction, out var upgradedArrowTarget);
                    isMutArrow = IsTypeMutableIndirection(upgradedArrowTarget != default ? upgradedArrowTarget : recordedArrowTarget);
                }
                else
                {
                    var recvArrowType = context.GetExpressionType(member.Expression) ?? TypeRef.Unresolved;
                    isMutArrow = TryResolveIndirectMemberAccessOperator(recvArrowType, out var arrowRet)
                        ? IsTypeMutableIndirection(arrowRet)
                        : IsTypeMutableIndirection(recvArrowType);
                }
                if (isMutArrow)
                    return PlaceWritabilityResult.Writable();
                string reason = member.Expression is NamedExpression { Identifier.MatchingKind: MatchingKeywordKind.This }
                    ? "'this' is immutable 'this&'"
                    : hasRecordedArrow
                        ? "receiver is not mutable or does not provide mutable arrow access"
                        : "receiver is an immutable reference";
                return PlaceWritabilityResult.Immutable($"field '{member.Identifier.Value}'", reason);
            }

            var recvType = context.GetExpressionType(member.Expression) ?? TypeRef.Unresolved;
            var unwrappedRecv = TypeRef.UnwrapDyn(recvType).SpecialType;
            if (unwrappedRecv is ReferenceSemanticType rRecv)
            {
                return rRecv.IsMutable
                    ? PlaceWritabilityResult.Writable()
                    : PlaceWritabilityResult.Immutable($"field '{member.Identifier.Value}'",
                        member.Expression is NamedExpression { Identifier.MatchingKind: MatchingKeywordKind.This } ? "'this' is immutable 'this&'" : "receiver is an immutable '&'");
            }
            if (unwrappedRecv is PointerSemanticType pRecv)
            {
                return pRecv.IsMutable
                    ? PlaceWritabilityResult.Writable()
                    : PlaceWritabilityResult.Immutable($"field '{member.Identifier.Value}'",
                        member.Expression is NamedExpression { Identifier.MatchingKind: MatchingKeywordKind.This } ? "'this' is immutable 'this*'" : "receiver is an immutable '*'");
            }
            if (unwrappedRecv is AliasSemanticType aRecv)
            {
                return aRecv.IsMutable
                    ? PlaceWritabilityResult.Writable()
                    : PlaceWritabilityResult.Immutable($"field '{member.Identifier.Value}'", "receiver alias was not declared 'mut &'");
            }

            var recvWritability = EvaluatePlaceWritabilityResult(member.Expression, recvType, scope, containingFunction, allowUninitLocal, isAssignmentTarget: false);
            if (recvWritability.Status == PlaceWritability.Immutable)
                return PlaceWritabilityResult.Immutable($"field '{member.Identifier.Value}'", recvWritability.Reason ?? "owner was not declared 'mut'");
            return recvWritability;
        }

        if (expr is NamedExpression named)
        {
            if (named.Identifier.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False)
                return PlaceWritabilityResult.NotAnLValue();

            if (named.Identifier.MatchingKind is MatchingKeywordKind.This)
            {
                if (isAssignmentTarget)
                    return PlaceWritabilityResult.NotAnLValue();
                bool isMutThis = context.ResolvedTree.TryGetReference(named, out var thisH) && context.GetParameterSymbol(thisH) is { } thisParam
                    ? IsThisReceiverMutable(thisParam)
                    : IsCurrentInstanceThisMutable(containingFunction);
                return isMutThis
                    ? PlaceWritabilityResult.Writable()
                    : PlaceWritabilityResult.Immutable("receiver 'this'", GetImmutableReceiverReason(containingFunction));
            }

            if (context.ResolvedTree.TryGetReference(named, out var h))
            {
                if (h.Kind == SymbolKind.Constant)
                    return PlaceWritabilityResult.Immutable($"constant '{named.Identifier.Value}'", "constants cannot be reassigned");

                if (context.GetFieldSymbol(h) is { } fieldSym)
                {
                    if (fieldSym.Flags.HasFlag(VariableFlags.Const))
                        return PlaceWritabilityResult.Immutable($"constant field '{fieldSym.Name.Text}'", "constants cannot be reassigned");
                    if (fieldSym.Flags.HasFlag(VariableFlags.Static))
                    {
                        return fieldSym.Flags.HasFlag(VariableFlags.Mut)
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"static field '{fieldSym.Name.Text}'", $"'{fieldSym.Name.Text}' was not declared 'mut'");
                    }
                    if (fieldSym.Flags.HasFlag(VariableFlags.Readonly))
                    {
                        if (!isAssignmentTarget &&
                            TypeRef.UnwrapDyn(fieldSym.Type).SpecialType is ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType)
                        {
                            return IsTypeMutableIndirection(fieldSym.Type)
                                ? PlaceWritabilityResult.Writable()
                                : PlaceWritabilityResult.Immutable($"readonly field '{fieldSym.Name.Text}'", $"'{fieldSym.Name.Text}' is an immutable reference");
                        }
                        if (!IsConstructorOfFieldOwner(fieldSym, containingFunction))
                        {
                            return PlaceWritabilityResult.Immutable(
                                $"readonly field '{fieldSym.Name.Text}'",
                                $"'{fieldSym.Name.Text}' is declared 'readonly' and cannot be modified after initialization");
                        }
                    }
                    return IsCurrentInstanceThisMutable(containingFunction)
                        ? PlaceWritabilityResult.Writable()
                        : PlaceWritabilityResult.Immutable($"field '{fieldSym.Name.Text}'", GetImmutableReceiverReason(containingFunction));
                }

                if (context.GetSymbol(h) is GlobalVariableSymbol globalSym)
                {
                    if (globalSym.Flags.HasFlag(VariableFlags.Const))
                        return PlaceWritabilityResult.Immutable($"constant '{globalSym.Name.Text}'", "constants cannot be reassigned");
                    return globalSym.Flags.HasFlag(VariableFlags.Mut)
                        ? PlaceWritabilityResult.Writable()
                        : PlaceWritabilityResult.Immutable($"global variable '{globalSym.Name.Text}'", $"'{globalSym.Name.Text}' was not declared 'mut'");
                }

                if (context.GetParameterSymbol(h) is { } paramSym)
                {
                    if (paramSym.IsReceiver)
                    {
                        if (isAssignmentTarget)
                            return PlaceWritabilityResult.NotAnLValue();
                        return IsThisReceiverMutable(paramSym)
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable("receiver 'this'", GetImmutableReceiverReason(containingFunction));
                    }
                    if (paramSym.IsAlias || Ownership.OwnershipLowerer.IsOutType(paramSym.Type))
                    {
                        return IsTypeMutableIndirection(paramSym.Type)
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"parameter '{paramSym.Name.Text}'", $"'{paramSym.Name.Text}' was not declared 'mut &'");
                    }
                    if (!isAssignmentTarget &&
                        TypeRef.UnwrapDyn(paramSym.Type).SpecialType is ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType)
                    {
                        return IsTypeMutableIndirection(paramSym.Type)
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"parameter '{paramSym.Name.Text}'", $"'{paramSym.Name.Text}' is an immutable reference");
                    }
                    return paramSym.Flags.HasFlag(VariableFlags.Mut)
                        ? PlaceWritabilityResult.Writable()
                        : PlaceWritabilityResult.Immutable($"parameter '{paramSym.Name.Text}'", $"'{paramSym.Name.Text}' was not declared 'mut'");
                }

                if (h.Kind == SymbolKind.Variable && ResolveLocalSymbolByHandle(h, scope, containingFunction) is { } localSym)
                {
                    if (localSym.Flags.HasFlag(VariableFlags.Const))
                        return PlaceWritabilityResult.Immutable($"constant '{localSym.Name.Text}'", "constants cannot be reassigned");
                    if (TypeRef.UnwrapDyn(localSym.Type).SpecialType is AliasSemanticType localAlias)
                    {
                        return localAlias.IsMutable
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"variable '{localSym.Name.Text}'", $"'{localSym.Name.Text}' was not declared 'mut &'");
                    }
                    if (!isAssignmentTarget &&
                        TypeRef.UnwrapDyn(localSym.Type).SpecialType is ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType)
                    {
                        return IsTypeMutableIndirection(localSym.Type)
                            ? PlaceWritabilityResult.Writable()
                            : PlaceWritabilityResult.Immutable($"variable '{localSym.Name.Text}'", $"'{localSym.Name.Text}' is an immutable reference");
                    }
                    if (localSym.Flags.HasFlag(VariableFlags.Mut))
                        return PlaceWritabilityResult.Writable();

                    bool isCapturedFromOuterLambda = scope is not null && IsCapturedOuterLocal(localSym, scope);
                    if (!allowUninitLocal || isCapturedFromOuterLambda || loopDeclaredLocals.Contains(h))
                        return PlaceWritabilityResult.Immutable($"variable '{localSym.Name.Text}'", $"'{localSym.Name.Text}' was not declared 'mut'");

                    bool isUninitDecl = localSym.Syntax is not null &&
                        localSym.Syntax.Declarator.Initializer is null;
                    if (!isUninitDecl)
                        return PlaceWritabilityResult.Immutable($"variable '{localSym.Name.Text}'", $"'{localSym.Name.Text}' was not declared 'mut'");

                    // Top-level statements bypass LifetimeAnalysisPass, so track first-assignment locally
                    if (context.GetSymbol(containingFunction) is FunctionSymbol { Syntax: null })
                    {
                        if (isAssignmentTarget && !assignedTopLevelLocals.Add(h))
                            return PlaceWritabilityResult.Immutable($"variable '{localSym.Name.Text}'", $"'{localSym.Name.Text}' was not declared 'mut'");
                        return PlaceWritabilityResult.Writable();
                    }

                    return PlaceWritabilityResult.Writable();
                }

                if (h.Kind == SymbolKind.Property && context.GetPropertySymbol(h) is { } prop && !prop.Flags.HasFlag(FunctionFlags.Static))
                {
                    if (isAssignmentTarget &&
                        prop.SetterReceiver is { } srH &&
                        context.GetParameterSymbol(srH) is { IsReceiver: true } setRecv &&
                        !IsMutableReceiverKind(setRecv.ReceiverKind))
                    {
                        return PlaceWritabilityResult.Writable();
                    }

                    return IsCurrentInstanceThisMutable(containingFunction)
                        ? PlaceWritabilityResult.Writable()
                        : PlaceWritabilityResult.Immutable($"property '{prop.Name.Text}'", GetImmutableReceiverReason(containingFunction));
                }

                return PlaceWritabilityResult.NotAnLValue();
            }

            return PlaceWritabilityResult.Writable();
        }

        // Owned r-value temporaries (calls, constructors, object initializers) can materialize for non-assignment receiver checks
        if (!isAssignmentTarget && IsOwnedTemporaryExpression(expr))
            return PlaceWritabilityResult.Writable();

        return PlaceWritabilityResult.NotAnLValue();
    }

    /// <summary>Checks whether <paramref name="type"/> (unwrapping <c>dyn</c>) is a mutable reference, pointer, or alias.</summary>
    private static bool IsTypeMutableIndirection(TypeRef type) =>
        TypeRef.UnwrapDyn(type).SpecialType is ReferenceSemanticType { IsMutable: true }
            or PointerSemanticType { IsMutable: true }
            or ManagedReferenceSemanticType { IsMutable: true }
            or AliasSemanticType { IsMutable: true };

    /// <summary>Checks whether a receiver parameter kind permits mutation of <c>this</c>.</summary>
    internal static bool IsMutableReceiverKind(ReceiverKind kind) =>
        kind is ReceiverKind.MutReference or ReceiverKind.OutReference or ReceiverKind.MutPointer or ReceiverKind.MutAlias or ReceiverKind.OutAlias or ReceiverKind.MutUnsafeAlias or ReceiverKind.MutManagedReference or ReceiverKind.OutManagedReference;

    /// <summary>Checks whether the <c>this</c> receiver parameter permits mutation (mutable indirection or <c>mut</c> value receiver).</summary>
    private static bool IsThisReceiverMutable(ParameterSymbol thisParam) =>
        thisParam.ReceiverKind switch
        {
            ReceiverKind.MutReference or ReceiverKind.OutReference or ReceiverKind.MutPointer or ReceiverKind.MutAlias or ReceiverKind.OutAlias or ReceiverKind.MutUnsafeAlias or ReceiverKind.MutManagedReference or ReceiverKind.OutManagedReference => true,
            ReceiverKind.Value => thisParam.Flags.HasFlag(VariableFlags.Mut),
            _ => false
        };

    /// <summary>Returns the human-readable diagnostic reason explaining why <c>this</c> is immutable in <paramref name="containingFunction"/>.</summary>
    private string GetImmutableReceiverReason(SymbolHandle containingFunction)
    {
        ParameterSymbol? recvParam = context.GetSymbol(containingFunction) switch
        {
            FunctionSymbol m when m.IsMethod && m.Parameters.Count > 0 => context.GetParameterSymbol(m.Parameters[0]),
            PropertySymbol p => (currentAccessorKind == PropertyAccessorKind.Set ? p.SetterReceiver : p.GetterReceiver) is { } rh
                ? context.GetParameterSymbol(rh)
                : null,
            _ => null
        };

        if (recvParam is { IsReceiver: true, ReceiverKind: ReceiverKind.Alias })
            return "'this' is immutable '&this'";
        if (recvParam is { IsReceiver: true, ReceiverKind: ReceiverKind.ManagedReference })
            return "'this' is immutable 'ref this'";

        return "'this' is immutable 'this&'";
    }

    /// <summary>Checks whether <c>this</c> is mutable inside the enclosing method (always <see langword="true"/> in <c>Construct</c>) or property accessor.</summary>
    private bool IsCurrentInstanceThisMutable(SymbolHandle containingFunction)
    {
        var sym = context.GetSymbol(containingFunction);
        if (sym is FunctionSymbol m)
        {
            if (m.Parameters.Count > 0 && context.GetParameterSymbol(m.Parameters[0]) is { IsReceiver: true } rp)
                return IsThisReceiverMutable(rp);
            if (ResolutionContext.IsConstructorMethod(context, m))
                return true;
        }
        if (sym is PropertySymbol p)
        {
            var recvHandle = currentAccessorKind == PropertyAccessorKind.Set ? p.SetterReceiver : p.GetterReceiver;
            if (recvHandle is { } rh && context.GetParameterSymbol(rh) is { IsReceiver: true } rp)
                return IsThisReceiverMutable(rp);
            return currentAccessorKind == PropertyAccessorKind.Set;
        }
        return false;
    }

    /// <summary>Resolves a <see cref="LocalVariableSymbol"/> by <paramref name="handle"/> from the context, enclosing callable locals, or lexical scope chain.</summary>
    private LocalVariableSymbol? ResolveLocalSymbolByHandle(SymbolHandle handle, Scope? scope, SymbolHandle containingFunction)
    {
        if (context.GetSymbol(handle) is LocalVariableSymbol directLocal)
            return directLocal;

        if (handle.RowIndex >= 0)
        {
            IReadOnlyList<LocalVariableSymbol>? locals = context.GetSymbol(containingFunction) switch
            {
                FunctionSymbol f => f.LocalVariables,
                _ => null
            };
            if (locals is not null && handle.RowIndex < locals.Count)
                return locals[handle.RowIndex];
        }

        for (Scope? cur = scope; cur is not null; cur = cur.Parent)
        {
            if (cur.Symbols.TryGetValue(handle, out var scopedSym) && scopedSym is LocalVariableSymbol scopedLocal)
                return scopedLocal;
        }

        return null;
    }

    /// <summary>Checks whether <paramref name="localSym"/> is declared outside the innermost active lambda scope.</summary>
    private bool IsCapturedOuterLocal(LocalVariableSymbol localSym, Scope currentScope)
    {
        if (activeLambdaScopes.Count == 0)
            return false;

        var lambdaScope = activeLambdaScopes.Peek();
        for (Scope? s = currentScope; s is not null; s = s.Parent)
        {
            if (ReferenceEquals(s, localSym.EnclosingScope))
                return false;
            if (ReferenceEquals(s, lambdaScope))
                return true;
        }
        return true;
    }

    /// <summary>Checks whether <paramref name="expr"/> produces an owned temporary value eligible for non-assignment receiver checks.</summary>
    private static bool IsOwnedTemporaryExpression(Expression expr) =>
        expr is CallExpression or ConstructorCallExpression or ObjectInitializerExpression
            or BinaryExpression or UnaryExpression or AsExpression or MatchExpression;

    internal enum SpecificityTier : byte
    {
        DirectType = 0,
        ConcreteExtension = 1,
        SpecializedGenericExtension = 2,
        BlanketGenericExtension = 3
    }

    internal static SpecificityTier GetCandidateSpecificityTier(Symbol owner)
    {
        if (owner is not ExtensionSymbol ext)
            return SpecificityTier.DirectType;

        var target = ext.TargetTypeRef;
        if (ext.GenericParameters.Count == 0 && target.Handle is not { Kind: SymbolKind.GenericParameter })
            return SpecificityTier.ConcreteExtension;

        if (target.Handle is { Kind: SymbolKind.GenericParameter } && target.SpecialType is null)
            return SpecificityTier.BlanketGenericExtension;

        return SpecificityTier.SpecializedGenericExtension;
    }

    /// <summary>
    /// Compares two blanket extensions by strict-subset constraint subsumption.
    /// Returns -1 if <paramref name="a"/> strictly subsumes <paramref name="b"/> (more specific, wins),
    /// +1 if <paramref name="b"/> strictly subsumes <paramref name="a"/>,
    /// or 0 if equal or incomparable.
    /// </summary>
    internal static int CompareBlanketSubsumption(ResolutionContext context, ExtensionSymbol a, ExtensionSymbol b)
    {
        bool aImpliesB = BlanketConstraintsImply(context, a, b);
        bool bImpliesA = BlanketConstraintsImply(context, b, a);
        if (aImpliesB && !bImpliesA) return -1;
        if (bImpliesA && !aImpliesB) return 1;
        return 0;
    }

    private static bool BlanketConstraintsImply(ResolutionContext context, ExtensionSymbol stricter, ExtensionSymbol broader)
    {
        var broaderConstraints = GetBlanketTargetConstraints(context, broader);
        var stricterConstraints = GetBlanketTargetConstraints(context, stricter);
        if (broaderConstraints.Count == 0)
            return true;

        foreach (var bc in broaderConstraints)
        {
            if (!IsConstraintImpliedBySet(context, bc, stricterConstraints))
                return false;
        }
        return true;
    }

    private static List<TypeRef> GetBlanketTargetConstraints(ResolutionContext context, ExtensionSymbol ext)
    {
        var list = new List<TypeRef>();
        if (ext.TargetTypeRef.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            context.GetGenericParameterSymbol(gpH) is { } gpSym)
        {
            foreach (var c in gpSym.Constraints)
            {
                if (c.IsResolved || c.IsSpecial)
                    list.Add(c);
            }
        }
        return list;
    }

    private static bool IsConstraintImpliedBySet(ResolutionContext context, TypeRef required, List<TypeRef> available)
    {
        if (required.Handle is not { } reqH)
            return false;
        var uReq = context.UnwrapAlias(reqH);
        foreach (var avail in available)
        {
            if (avail.Handle is not { } avH)
                continue;
            var uAv = context.UnwrapAlias(avH);
            if (uAv == uReq || TypeRef.IsSubtypeOf(uAv, uReq, context))
                return true;
        }
        return false;
    }

    internal static List<T> FilterUndominatedBlankets<T>(
        ResolutionContext context,
        IReadOnlyList<T> items,
        Func<T, ExtensionSymbol?> getExt)
    {
        if (items.Count <= 1)
            return [.. items];

        var result = new List<T>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var extI = getExt(items[i]);
            bool dominated = false;
            if (extI is not null)
            {
                for (int j = 0; j < items.Count; j++)
                {
                    if (i == j) continue;
                    var extJ = getExt(items[j]);
                    if (extJ is not null && CompareBlanketSubsumption(context, extJ, extI) < 0)
                    {
                        dominated = true;
                        break;
                    }
                }
            }
            if (!dominated)
                result.Add(items[i]);
        }
        return result;
    }

    internal static int CompareExtensionSpecificity(ResolutionContext context, ExtensionSymbol a, ExtensionSymbol b)
    {
        int tierCmp = GetCandidateSpecificityTier(a).CompareTo(GetCandidateSpecificityTier(b));
        if (tierCmp != 0)
            return tierCmp;
        if (GetCandidateSpecificityTier(a) == SpecificityTier.BlanketGenericExtension)
            return CompareBlanketSubsumption(context, a, b);
        return 0;
    }

    private sealed record OperatorCandidateScope(
        Symbol Owner,
        Scope Scope,
        IReadOnlyList<TypeRef> BaseTypes,
        Dictionary<SymbolHandle, TypeRef>? TypeArgs);

    /// <summary>
    /// Collects the direct type scope and matching visible extension scopes ordered by specificity tier
    /// (direct type &gt; concrete extension &gt; specialized generic extension &gt; blanket generic extension).
    /// </summary>
    private IEnumerable<OperatorCandidateScope> GetOperatorCandidateScopes(TypeRef operand)
    {
        var unwrappedHandle = TryResolveOperatorOperandHandle(operand, out var concreteOperand, out var typeArgs);
        if (unwrappedHandle is { } oh && ((Symbol?)context.GetTypeSymbol(oh) ?? context.GetSymbol(oh)) is { } operandTypeSym)
        {
            IReadOnlyList<TypeRef> baseTypes = operandTypeSym switch
            {
                TypeSymbol tSym => tSym.BaseTypes,
                _ => []
            };
            yield return new OperatorCandidateScope(operandTypeSym, GetOwnedScope(oh, operandTypeSym), baseTypes, typeArgs);
        }

        var extCandidates = GetCandidateExtensionsForTarget(unwrappedHandle);
        List<(ExtensionSymbol Ext, OperatorCandidateScope Scope)>? matchedExts = null;
        for (int i = 0; i < extCandidates.Count; i++)
        {
            var ext = extCandidates[i];
            if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                continue;

            scratchExtSubs.Clear();
            if (TryUnifyExtensionTarget(ext.TargetTypeRef, concreteOperand, ext.GenericParameters, scratchExtSubs))
            {
                var subs = scratchExtSubs.Count > 0 ? new Dictionary<SymbolHandle, TypeRef>(scratchExtSubs) : null;
                matchedExts ??= new List<(ExtensionSymbol, OperatorCandidateScope)>(4);
                matchedExts.Add((ext, new OperatorCandidateScope(ext, ext.Scope, ext.BaseTraits, subs)));
            }
        }

        if (matchedExts is not null)
        {
            if (matchedExts.Count > 1)
                matchedExts.Sort((a, b) => CompareExtensionSpecificity(context, a.Ext, b.Ext));
            for (int i = 0; i < matchedExts.Count; i++)
                yield return matchedExts[i].Scope;
        }
    }

    private List<ExtensionSymbol>? cachedVisibleExtensions;
    private Dictionary<SymbolHandle, List<ExtensionSymbol>>? cachedExtensionsByTarget;
    private List<ExtensionSymbol>? cachedUnindexedExtensions;

    private void ResetExtensionCache()
    {
        cachedVisibleExtensions = null;
        cachedExtensionsByTarget = null;
        cachedUnindexedExtensions = null;
    }

    private void EnsureExtensionCache()
    {
        if (cachedVisibleExtensions is not null)
            return;

        var all = new List<ExtensionSymbol>();
        var byTarget = new Dictionary<SymbolHandle, List<ExtensionSymbol>>();
        var unindexed = new List<ExtensionSymbol>();

        foreach (var ext in GetAllVisibleExtensions(context))
        {
            all.Add(ext);
            if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                continue;

            if (ext.TargetTypeRef.SpecialType is null or GenericSemanticType &&
                ext.TargetTypeRef.Handle is { Kind: not SymbolKind.GenericParameter } rawTargetH)
            {
                var key = context.UnwrapAlias(rawTargetH);
                if (!byTarget.TryGetValue(key, out var list))
                {
                    list = [];
                    byTarget[key] = list;
                }
                list.Add(ext);
            }
            else
            {
                unindexed.Add(ext);
            }
        }

        cachedVisibleExtensions = all;
        cachedExtensionsByTarget = byTarget;
        cachedUnindexedExtensions = unindexed;
    }

    private List<ExtensionSymbol> GetAllVisibleExtensions()
    {
        EnsureExtensionCache();
        return cachedVisibleExtensions!;
    }

    private List<ExtensionSymbol> GetCandidateExtensionsForTarget(SymbolHandle? unwrappedTargetHandle)
    {
        EnsureExtensionCache();
        if (unwrappedTargetHandle is { } h)
        {
            if (cachedExtensionsByTarget!.TryGetValue(h, out var indexed))
            {
                if (cachedUnindexedExtensions!.Count == 0)
                    return indexed;

                var combined = new List<ExtensionSymbol>(indexed.Count + cachedUnindexedExtensions.Count);
                combined.AddRange(indexed);
                combined.AddRange(cachedUnindexedExtensions);
                return combined;
            }

            return cachedUnindexedExtensions!;
        }

        return cachedVisibleExtensions!;
    }

    internal static IEnumerable<ExtensionSymbol> GetAllVisibleExtensions(ResolutionContext context)
    {
        foreach (var ext in context.ExtensionSymbols)
            yield return ext;

        if (context.ReferencedProjects.Count == 0)
            yield break;

        var visited = new HashSet<int> { context.ProjectId };
        var queue = new Queue<ResolutionContext>(context.ReferencedProjects);
        while (queue.Count > 0)
        {
            var proj = queue.Dequeue();
            if (!visited.Add(proj.ProjectId))
                continue;

            foreach (var ext in proj.ExtensionSymbols)
            {
                if (ext.Accessibility == Accessibility.Public)
                    yield return ext;
            }

            foreach (var dep in proj.ReferencedProjects)
                queue.Enqueue(dep);
        }
    }

    /// <summary>
    /// Resolves the unwrapped type symbol handle for an operator <paramref name="operand"/>, mapping structural special types
    /// (references, pointers, optionals, arrays, slices, tuples, and functions) to their intrinsic handles and extracting generic arguments.
    /// </summary>
    /// <param name="operand">The operand semantic type.</param>
    /// <param name="concreteOperand">Receives the operand type after unwrapping <c>dyn</c> and aliases.</param>
    /// <param name="specialTypeArgs">Receives extracted generic parameter substitutions, or <see langword="null"/> if none apply.</param>
    /// <returns>The unwrapped target <see cref="SymbolHandle"/>, or <see langword="null"/> if none exists.</returns>
    private SymbolHandle? TryResolveOperatorOperandHandle(
        TypeRef operand,
        out TypeRef concreteOperand,
        out Dictionary<SymbolHandle, TypeRef>? specialTypeArgs)
    {
        concreteOperand = TypeRef.UnwrapDyn(operand);
        while (concreteOperand.SpecialType is AliasSemanticType operandAlias)
            concreteOperand = TypeRef.UnwrapDyn(operandAlias.TargetType);

        var opHandle = concreteOperand.Handle is { } rawOpH ? context.UnwrapAlias(rawOpH) : (SymbolHandle?)null;
        if (opHandle is null)
        {
            if (concreteOperand.SpecialType is ReferenceSemanticType refSem)
            {
                string req = refSem.IsOut ? KnownIntrinsics.OutReference : (refSem.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference);
                if (context.DiscoveredIntrinsics.TryGet(req, out var refH))
                    opHandle = context.UnwrapAlias(refH);
            }
            else if (concreteOperand.SpecialType is PointerSemanticType ptrSem)
            {
                string req = ptrSem.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
                if (context.DiscoveredIntrinsics.TryGet(req, out var ptrH))
                    opHandle = context.UnwrapAlias(ptrH);
            }
            else if (concreteOperand.SpecialType is ManagedReferenceSemanticType mrefSem)
            {
                string req = mrefSem.IsMutable ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference;
                if (context.DiscoveredIntrinsics.TryGet(req, out var mrefH))
                    opHandle = context.UnwrapAlias(mrefH);
            }
            else if (concreteOperand.SpecialType is PackIndexSemanticType &&
                     !DeclarationResolutionPass.IsManagedType(context, concreteOperand) &&
                     context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var packStructH))
            {
                opHandle = context.UnwrapAlias(packStructH);
            }
            else if (concreteOperand.Kind == TypeRefKind.Optional && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var hOpt))
                opHandle = context.UnwrapAlias(hOpt);
            else if (concreteOperand.Kind == TypeRefKind.Array && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var hArr))
                opHandle = context.UnwrapAlias(hArr);
            else if (concreteOperand.Kind == TypeRefKind.Slice && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var hSlice))
                opHandle = context.UnwrapAlias(hSlice);
            else if (concreteOperand.Kind == TypeRefKind.Tuple && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var hTup))
                opHandle = context.UnwrapAlias(hTup);
            else if (concreteOperand.Kind == TypeRefKind.Function)
            {
                string reqFn = concreteOperand.SpecialType is FunctionSemanticType { IsMethod: true }
                    ? KnownIntrinsics.Method
                    : KnownIntrinsics.Function;
                if (context.DiscoveredIntrinsics.TryGet(reqFn, out var hFn))
                    opHandle = context.UnwrapAlias(hFn);
            }
        }

        specialTypeArgs = null;
        if (opHandle is { } oh && ((Symbol?)context.GetTypeSymbol(oh) ?? context.GetSymbol(oh)) is TypeSymbol ts)
        {
            if (concreteOperand.SpecialType is GenericSemanticType gst && ts.GenericParameters.Count == gst.TypeArguments.Count)
            {
                specialTypeArgs = new Dictionary<SymbolHandle, TypeRef>(ts.GenericParameters.Count);
                for (int i = 0; i < ts.GenericParameters.Count; i++)
                    specialTypeArgs[ts.GenericParameters[i]] = gst.TypeArguments[i];
            }
            else if (ts.GenericParameters.Count == 1)
            {
                if (concreteOperand.SpecialType is OptionalSemanticType optSem)
                    specialTypeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts.GenericParameters[0]] = optSem.ElementType };
                else if (concreteOperand.SpecialType is ReferenceSemanticType refSem2)
                    specialTypeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts.GenericParameters[0]] = refSem2.ElementType };
                else if (concreteOperand.SpecialType is PointerSemanticType ptrSem2)
                    specialTypeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts.GenericParameters[0]] = ptrSem2.ElementType };
                else if (concreteOperand.SpecialType is ManagedReferenceSemanticType mrefSem2)
                    specialTypeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts.GenericParameters[0]] = mrefSem2.ElementType };
            }
            else if (concreteOperand.SpecialType is FunctionSemanticType fnSem && ts.GenericParameters.Count >= 1)
            {
                specialTypeArgs = new Dictionary<SymbolHandle, TypeRef> { [ts.GenericParameters[0]] = fnSem.ReturnType };
            }
        }

        return opHandle;
    }

    /// <summary> Resolves operator candidates, routing managed operand types to <c>Managed*</c> operator counterparts. </summary>
    private bool TryGetOperatorsForType(
        OperatorKind kind,
        TypeRef operandType,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<DiscoveredOperatorMethod>? candidates) =>
        TryGetOperatorsForType(context, kind, operandType, out candidates);

    /// <summary> Static overload routing managed operand types to <c>Managed*</c> operator counterparts. </summary>
    private static bool TryGetOperatorsForType(
        ResolutionContext context,
        OperatorKind kind,
        TypeRef operandType,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out List<DiscoveredOperatorMethod>? candidates)
    {
        var unwrapped = TypeRef.UnwrapDyn(operandType);
        if (unwrapped.SpecialType is AliasSemanticType aliasSem)
            unwrapped = TypeRef.UnwrapDyn(aliasSem.TargetType);

        if (DeclarationResolutionPass.IsManagedType(context, unwrapped) &&
            KnownIntrinsics.TryGetManagedOperatorCounterpart(kind, out var managedKind))
        {
            return context.DiscoveredOperators.TryGetOperators(managedKind, out candidates);
        }

        return context.DiscoveredOperators.TryGetOperators(kind, out candidates);
    }

    /// <summary> Returns whether the root place of <paramref name="expr"/> traverses a <c>class</c>, <c>managed</c> aggregate, or <c>ManagedReference</c>. </summary>
    private bool IsPlaceRootManaged(Expression expr)
    {
        Expression? cur = expr;
        while (cur is not null)
        {
            if (cur is MemberAccessExpression mae)
            {
                if (context.GetExpressionType(mae.Expression) is { } recvT &&
                    DeclarationResolutionPass.IsManagedType(context, TypeRef.UnwrapDyn(recvT)))
                    return true;
                cur = mae.Expression;
                continue;
            }
            if (cur is IndexExpression idx)
            {
                if (context.GetExpressionType(idx.Expression) is { } tgtT &&
                    DeclarationResolutionPass.IsManagedType(context, TypeRef.UnwrapDyn(tgtT)))
                    return true;
                cur = idx.Expression;
                continue;
            }
            break;
        }
        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="method"/> corresponds to the operator trait method <paramref name="candidate"/> on <paramref name="ifaceSym"/>.
    /// </summary>
    /// <param name="method">The candidate method symbol.</param>
    /// <param name="ifaceSym">The operator trait type symbol.</param>
    /// <param name="candidate">The discovered operator method descriptor.</param>
    /// <param name="ownerBaseTypes">The base types implemented by the owner type or extension.</param>
    /// <returns><see langword="true"/> if <paramref name="method"/> implements the operator candidate; otherwise <see langword="false"/>.</returns>
    private bool IsOperatorCandidateMethod(
        FunctionSymbol method,
        TypeSymbol ifaceSym,
        DiscoveredOperatorMethod candidate,
        IReadOnlyList<TypeRef> ownerBaseTypes)
    {
        if (method.Flags.HasFlag(FunctionFlags.TraitScoped))
            return method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name);

        return ownerBaseTypes.Any(b => b.Handle == candidate.TraitHandle) &&
               context.GetFunctionSymbol(candidate.MethodHandle) is { } opMethod &&
               method.Name.MatchesName(opMethod.Name);
    }

    /// <summary>Applies <paramref name="typeArgs"/> substitutions to <paramref name="type"/> when <paramref name="typeArgs"/> is non-null.</summary>
    private TypeRef SubstituteIfNeeded(TypeRef type, Dictionary<SymbolHandle, TypeRef>? typeArgs) =>
        typeArgs is not null ? SubstituteTypeRef(type, typeArgs) : type;

    /// <summary>Checks whether <paramref name="operand"/> represents a mutable reference, pointer, or alias indirection.</summary>
    private bool IsOperandMutableForReceiver(TypeRef operand)
    {
        if (operand.SpecialType is ReferenceSemanticType rSem)
            return rSem.IsMutable;
        if (operand.SpecialType is PointerSemanticType pSem)
            return pSem.IsMutable;
        if (operand.SpecialType is AliasSemanticType aSem)
            return aSem.IsMutable;
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutablePointer, out var mpH) && operand.Handle == mpH)
            return true;
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutableReference, out var mrH) && operand.Handle == mrH)
            return true;
        return false;
    }

    /// <summary>
    /// Returns whether taking the address of <paramref name="expr"/> traverses an immutable binding, field, alias,
    /// reference, or pointer projection and therefore cannot yield <c>T mut&amp;</c>.
    /// </summary>
    /// <summary>Returns whether <paramref name="containingFunction"/> is a constructor (<c>Constructor</c>/<c>ManagedConstructor</c>) declared on the same type as <paramref name="fieldSym"/>.</summary>
    private bool IsConstructorOfFieldOwner(FieldSymbol fieldSym, SymbolHandle containingFunction)
    {
        if (containingFunction == default || fieldSym.Parent is not { } fieldOwnerH)
            return false;
        if (context.GetFunctionSymbol(containingFunction) is not { } method)
            return false;
        if (method.Parent is not { } methodOwnerH ||
            context.UnwrapAlias(methodOwnerH) != context.UnwrapAlias(fieldOwnerH))
            return false;

        if (context.DiscoveredOperators.TryGetOperators(OperatorKind.Constructor, out var ctors) &&
            IsMethodMatchingAnyOperator(method, ctors))
            return true;
        if (context.DiscoveredOperators.TryGetOperators(OperatorKind.AsyncConstructor, out var aCtors) &&
            IsMethodMatchingAnyOperator(method, aCtors))
            return true;
        if (context.DiscoveredOperators.TryGetOperators(OperatorKind.ManagedConstructor, out var mCtors) &&
            IsMethodMatchingAnyOperator(method, mCtors))
            return true;

        return false;
    }

    private bool IsMethodMatchingAnyOperator(FunctionSymbol method, IReadOnlyList<DiscoveredOperatorMethod> candidates)
    {
        foreach (var candidate in candidates)
        {
            var traitSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (traitSym is null)
                continue;

            bool isMatch = method.Flags.HasFlag(FunctionFlags.TraitScoped)
                ? method.ExplicitTraitName is { } ein && ein.Last.MatchesName(traitSym.Name)
                : context.GetFunctionSymbol(candidate.MethodHandle) is { } opM && method.Name.MatchesName(opM.Name);
            if (isMatch)
                return true;
        }
        return false;
    }

    private bool IsImmutableBorrowOperand(Expression expr, Scope scope, SymbolHandle containingFunction)
    {
        while (expr is ParenthesizedExpression paren)
            expr = paren.Expression;

        var exprType = context.GetExpressionType(expr) ?? TypeRef.Unresolved;
        if (TypeRef.UnwrapDyn(exprType).SpecialType is AliasSemanticType { IsMutable: false })
            return true;

        return !EvaluatePlaceWritability(expr, exprType, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: false);
    }
}
