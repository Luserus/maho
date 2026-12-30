using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class IntrinsicDiscoveryPass
{
    /// <summary>
    /// Scans all discovered method symbols for <c>[OperatorFunction]</c> attributes and validates and registers each operator.
    /// </summary>
    private void DiscoverAndValidateOperatorFunctions()
    {
        var allMethods = context.FunctionSymbols;

        for (int mi = 0; mi < allMethods.Count; mi++)
        {
            var method = allMethods[mi];
            if (!method.IsMethod || method.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            var methodHandle = context.MakeHandle(EishoCodec.TableId.FuncDef, mi);
            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (!MatchesAttributeName(app, KnownIntrinsics.OperatorFunctionAttribute, context.DiscoveredOperators.OperatorFunctionAttribute))
                        continue;

                    ValidateAndRegisterOperatorFunction(methodHandle, method, app);
                }
            }
        }
    }

    /// <summary>
    /// Validates the signature and enclosing trait of an <c>[OperatorFunction]</c>-annotated method and registers it in <see cref="DiscoveredOperators"/>.
    /// </summary>
    private void ValidateAndRegisterOperatorFunction(SymbolHandle methodHandle, FunctionSymbol method, AttributeApplication app)
    {
        if (method.Parent is null)
            return;

        var parentSym = context.GetSymbol(method.Parent.Value);
        if (parentSym is not TypeSymbol parentType || parentType.TypeKind != TypeKind.Trait)
        {
            var span = app.GetSpan() ?? method.Syntax?.Signature.Identifier.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(span, "OperatorFunction", "operator functions must be declared in an trait", method.Syntax?.GetSource());
            return;
        }

        if (app.Arguments.Count != 1)
        {
            var span = app.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(span, "OperatorFunction", "requires exactly one string literal argument", method.Syntax?.GetSource());
            return;
        }

        string? opName = ExtractLiteralString(app.Arguments[0], method.EnclosingScope);
        if (opName is null || !KnownIntrinsics.TryGetOperatorKind(opName.AsSpan(), out var opKind))
        {
            var span = app.Arguments[0].GetSpan() ?? default;
            string displayVal = opName ?? app.Arguments[0].ToString() ?? "";
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(span, displayVal, $"unknown operator function '{displayVal}'", method.Syntax?.GetSource());
            return;
        }

        string fullName = KnownIntrinsics.GetOperatorName(opKind);
        bool isManagedOp = KnownIntrinsics.IsManagedOperatorKind(opKind);
        if (isManagedOp && !parentType.Flags.HasFlag(TypeFlags.Managed))
        {
            var span = app.GetSpan() ?? method.Syntax?.Signature.Identifier.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(span, fullName, $"managed operator '{fullName}' must be declared inside a 'managed trait'", method.Syntax?.GetSource());
            return;
        }
        if (!isManagedOp && parentType.Flags.HasFlag(TypeFlags.Managed))
        {
            var span = app.GetSpan() ?? method.Syntax?.Signature.Identifier.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(span, fullName, $"unmanaged operator '{fullName}' cannot be declared inside a 'managed trait'; use its managed counterpart (e.g. 'Finalizer', 'ManagedAddition')", method.Syntax?.GetSource());
            return;
        }
        bool hasReceiver = method.Syntax?.Signature.Parameters.Any(p => p.Declarator.IsReceiver) ?? false;
        bool isStatic = !hasReceiver && method.Flags.HasFlag(FunctionFlags.Static);
        int totalParamCount = method.Syntax?.Signature.Parameters.Count ?? method.Parameters.Count;
        int paramCount = hasReceiver ? totalParamCount - 1 : totalParamCount;
        var returnTypeSyntax = method.Syntax?.Signature.ReturnType;
        bool isVoidReturn = method.Syntax?.Signature.ArrowToken is null || (returnTypeSyntax is not null && IsVoidType(returnTypeSyntax, method.EnclosingScope));
        bool isRefReturn = returnTypeSyntax is not null && IsReferenceType(returnTypeSyntax, method.EnclosingScope);
        var sigSpan = method.Syntax?.Signature.Identifier.GetSpan() ?? app.GetSpan() ?? default;
        var source = method.Syntax?.GetSource();

        switch (opKind)
        {
            // Binary operators
            case OperatorKind.Addition:
            case OperatorKind.Subtraction:
            case OperatorKind.Multiplication:
            case OperatorKind.Division:
            case OperatorKind.Remainder:
            case OperatorKind.BitwiseAnd:
            case OperatorKind.BitwiseOr:
            case OperatorKind.BitwiseXor:
            case OperatorKind.LeftShift:
            case OperatorKind.RightShift:
            case OperatorKind.RotateLeft:
            case OperatorKind.RotateRight:
            case OperatorKind.Equality:
            case OperatorKind.Inequality:
            case OperatorKind.LessThan:
            case OperatorKind.LessThanOrEqual:
            case OperatorKind.GreaterThan:
            case OperatorKind.GreaterThanOrEqual:
            case OperatorKind.LogicalAnd:
            case OperatorKind.LogicalOr:
            case OperatorKind.ManagedAddition:
            case OperatorKind.ManagedSubtraction:
            case OperatorKind.ManagedMultiplication:
            case OperatorKind.ManagedDivision:
            case OperatorKind.ManagedRemainder:
            case OperatorKind.ManagedBitwiseAnd:
            case OperatorKind.ManagedBitwiseOr:
            case OperatorKind.ManagedBitwiseXor:
            case OperatorKind.ManagedLeftShift:
            case OperatorKind.ManagedRightShift:
            case OperatorKind.ManagedRotateLeft:
            case OperatorKind.ManagedRotateRight:
            case OperatorKind.ManagedEquality:
            case OperatorKind.ManagedInequality:
            case OperatorKind.ManagedLessThan:
            case OperatorKind.ManagedLessThanOrEqual:
            case OperatorKind.ManagedGreaterThan:
            case OperatorKind.ManagedGreaterThanOrEqual:
            case OperatorKind.ManagedLogicalAnd:
            case OperatorKind.ManagedLogicalOr:
                if (!ValidateValueReceiverOperator(sigSpan, fullName, method, isStatic, hasReceiver, paramCount, expectedNonReceiverParams: 1, isVoidReturn))
                    return;
                break;

            // Unary non-mutating
            case OperatorKind.UnaryNegation:
            case OperatorKind.UnaryPositive:
            case OperatorKind.LogicalNot:
            case OperatorKind.BitwiseNot:
            case OperatorKind.ManagedUnaryNegation:
            case OperatorKind.ManagedUnaryPositive:
            case OperatorKind.ManagedLogicalNot:
            case OperatorKind.ManagedBitwiseNot:
                if (!ValidateValueReceiverOperator(sigSpan, fullName, method, isStatic, hasReceiver, paramCount, expectedNonReceiverParams: 0, isVoidReturn))
                    return;
                break;

            // Cast operators
            case OperatorKind.ImplicitCast:
            case OperatorKind.ExplicitCast:
            case OperatorKind.ManagedImplicitCast:
            case OperatorKind.ManagedExplicitCast:
                if (totalParamCount != 1)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must accept exactly 1 parameter", source);
                    return;
                }
                if (isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
                    return;
                }
                break;

            // Constructor
            case OperatorKind.Constructor:
            case OperatorKind.ManagedConstructor:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "constructors cannot be declared static", source);
                    return;
                }
                if (opKind == OperatorKind.ManagedConstructor &&
                    method.Syntax?.Signature.Parameters is not [{ Declarator.ReceiverKind: ReceiverKind.MutManagedReference }, ..])
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "managed constructors must take a 'ref mut this' receiver", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "constructors must return void", source);
                    return;
                }
                break;

            // Destructor
            case OperatorKind.Destructor:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "destructors/finalizers cannot be declared static", source);
                    return;
                }
                if (paramCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "destructors/finalizers cannot accept parameters", source);
                    return;
                }
                if (method.Syntax?.Signature.Parameters is not [{ Declarator.ReceiverKind: ReceiverKind.MutReference }])
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "destructors must take a 'this mut&' receiver", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "destructors/finalizers must return void", source);
                    return;
                }
                break;

            // Finalizer
            case OperatorKind.Finalizer:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "destructors/finalizers cannot be declared static", source);
                    return;
                }
                if (paramCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "destructors/finalizers cannot accept parameters", source);
                    return;
                }
                if (method.Syntax?.Signature.Parameters is not [{ Declarator.ReceiverKind: ReceiverKind.MutManagedReference }])
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "finalizers must take a 'ref mut this' receiver", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "destructors/finalizers must return void", source);
                    return;
                }
                break;

            // StaticConstructor & ManagedStaticConstructor
            case OperatorKind.StaticConstructor:
            case OperatorKind.ManagedStaticConstructor:
                if (hasReceiver)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "static constructors cannot have a receiver parameter", source);
                    return;
                }
                if (totalParamCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "static constructors cannot accept parameters", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "static constructors must return void", source);
                    return;
                }
                break;

            // AddressOf & AddressOfMut
            case OperatorKind.AddressOf:
            case OperatorKind.AddressOfMut:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "cannot accept parameters", source);
                    return;
                }
                if (isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
                    return;
                }
                break;

            // Dereference & IndirectMemberAccess
            case OperatorKind.Dereference:
            case OperatorKind.IndirectMemberAccess:
            case OperatorKind.IndirectMemberAccessMut:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "cannot accept parameters", source);
                    return;
                }
                if (isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
                    return;
                }
                break;

            // IndexerGetter
            case OperatorKind.IndexerGetter:
            case OperatorKind.ManagedIndexerGetter:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount < 1)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must accept at least 1 index parameter", source);
                    return;
                }
                if (isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
                    return;
                }
                break;

            // IndexerSetter
            case OperatorKind.IndexerSetter:
            case OperatorKind.ManagedIndexerSetter:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount < 2)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must accept a value parameter and at least 1 index parameter", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type must be void", source);
                    return;
                }
                break;

            // GenericGet & GenericGetMut
            case OperatorKind.GenericGet:
            case OperatorKind.GenericGetMut:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "cannot accept runtime parameters", source);
                    return;
                }
                if (isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
                    return;
                }
                break;

            // GenericSet
            case OperatorKind.GenericSet:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount != 1)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must accept exactly 1 value parameter", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type must be void", source);
                    return;
                }
                break;

            // Compound Assignments
            case OperatorKind.AdditionAssignment:
            case OperatorKind.SubtractionAssignment:
            case OperatorKind.MultiplicationAssignment:
            case OperatorKind.DivisionAssignment:
            case OperatorKind.RemainderAssignment:
            case OperatorKind.BitwiseAndAssignment:
            case OperatorKind.BitwiseOrAssignment:
            case OperatorKind.BitwiseXorAssignment:
            case OperatorKind.LeftShiftAssignment:
            case OperatorKind.RightShiftAssignment:
            case OperatorKind.RotateLeftAssignment:
            case OperatorKind.RotateRightAssignment:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount != 1)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must accept exactly 1 parameter", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type must be void", source);
                    return;
                }
                break;

            // New & ManagedNew
            case OperatorKind.New:
            case OperatorKind.ManagedNew:
                if (!isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared static", source);
                    return;
                }
                if (isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
                    return;
                }
                foreach (var gpH in method.GenericParameters)
                {
                    var gpSym = context.GetGenericParameterSymbol(gpH);
                    if (gpSym is not null && gpSym.ParameterKind != GenericParameterKind.Lifetime)
                    {
                        context.Diagnostics.ReportInvalidOperatorFunctionSignature(
                            sigSpan,
                            fullName,
                            $"cannot declare non-lifetime generic parameter '{gpSym.Name.Text}'",
                            source);
                        return;
                    }
                }
                break;

            // Copy
            case OperatorKind.Copy:
            // Move
            case OperatorKind.Move:
                if (totalParamCount != 2)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must accept exactly 2 parameters (dest, source)", source);
                    return;
                }
                if (hasReceiver && method.Syntax?.Signature.Parameters[0].Declarator.ReceiverKind is not ReceiverKind.MutReference)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, $"instance '{fullName}' operator must take a 'mut &this' receiver", source);
                    return;
                }
                if (!isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type must be void", source);
                    return;
                }
                break;

            // Callable
            case OperatorKind.Callable:
            case OperatorKind.CallableMut:
            case OperatorKind.CallableOnce:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (opKind == OperatorKind.CallableMut &&
                    method.Syntax?.Signature.Parameters is not [{ Declarator.ReceiverKind: ReceiverKind.MutReference }, ..])
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "receiver parameter must be 'this mut&'", source);
                    return;
                }
                if (opKind == OperatorKind.CallableOnce &&
                    method.Syntax?.Signature.Parameters is not [{ Declarator.ReceiverKind: ReceiverKind.Value }, ..])
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "receiver parameter must be 'this'", source);
                    return;
                }
                break;

            // Unwrap
            case OperatorKind.Unwrap:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "cannot accept parameters", source);
                    return;
                }
                if (isVoidReturn)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
                    return;
                }
                break;

            // Try
            case OperatorKind.Try:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                if (paramCount != 0)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "cannot accept parameters", source);
                    return;
                }
                if (isVoidReturn || returnTypeSyntax is not UnionType tryUnion || tryUnion.Variants.Count != 2)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type must be a two-variant union '(TReturn | TFail)'", source);
                    return;
                }
                break;

            case OperatorKind.CollectionAdd:
            case OperatorKind.CollectionWith:
            case OperatorKind.Deconstruct:
            case OperatorKind.DeconstructMut:
            case OperatorKind.Iterable:
            case OperatorKind.Iterator:
            case OperatorKind.ManagedIterable:
            case OperatorKind.ManagedIterator:
            case OperatorKind.OwningDeref:
                if (isStatic)
                {
                    context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must be declared as an instance method", source);
                    return;
                }
                break;
        }

        if (context.DiscoveredOperators.TryGetOperators(opKind, out var existing) && existing.Count > 0)
        {
            var first = existing[0];
            context.Diagnostics.ReportDuplicateOperatorFunction(fullName, sigSpan, first.Span, source, first.Source);
            return;
        }

        var traitHandle = method.Parent.Value;
        context.DiscoveredOperators.Register(opKind, traitHandle, methodHandle, sigSpan, source);
        if (opKind is OperatorKind.Constructor or OperatorKind.ManagedConstructor)
            context.RegisterConstructorMethod(methodHandle);
    }

    /// <summary>
    /// Discovers and validates methods marked with <c>[IntrinsicFunction]</c>.
    /// Validates that they are declared inside an intrinsic type and accept exactly one string literal argument
    /// describing the member signature (e.g. "Int32.Add(Int32, Int32)", "Int32.&lt;i32&gt;"). Sets <see cref="FunctionFlags.Intrinsic"/> on valid methods.
    /// </summary>
    private bool TryExtractIntrinsicSignature(
        AttributeApplication app,
        string attributeName,
        SourceText? source,
        out string signature,
        Scope? scope = null)
    {
        signature = string.Empty;
        if (app.Arguments.Count != 1)
        {
            var errSpan = app.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                errSpan,
                $"attribute '{attributeName}' requires exactly one argument",
                source,
                attributeName);
            return false;
        }

        var argExpr = app.Arguments[0];
        if (argExpr is LiteralExpression lit && lit.Literal.Kind is TokenKind.String or TokenKind.SuffixedString)
        {
            signature = ExtractLiteralString(lit) ?? lit.Literal.Value;
            return true;
        }

        if (ExtractLiteralString(argExpr, scope ?? context.GlobalScope) is { } constSig)
        {
            signature = constSig;
            return true;
        }

        var span = argExpr.GetSpan() ?? default;
        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
            span,
            $"argument to '{attributeName}' must be a string literal or compile-time string constant describing the member",
            source,
            attributeName);
        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="parentHandle"/> refers to a registered intrinsic type symbol.
    /// </summary>
    private bool IsDeclaredInsideIntrinsicType(SymbolHandle parentHandle)
    {
        var parentSym = context.GetSymbol(parentHandle);
        if (parentSym is ExtensionSymbol)
            return true;

        return parentSym is TypeSymbol && IsDiscoveredIntrinsicHandle(parentHandle);
    }

    private bool IsDiscoveredIntrinsicHandle(SymbolHandle targetHandle)
    {
        foreach (var (_, handle) in context.DiscoveredIntrinsics.All)
        {
            if (handle == targetHandle)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Discovers methods and top-level functions marked with <c>[IntrinsicFunction]</c>, validates their signatures and syscall contracts, and marks them <see cref="FunctionFlags.Intrinsic"/>.
    /// </summary>
    private void DiscoverAndValidateIntrinsicFunctions()
    {
        for (int mi = 0; mi < context.FunctionSymbols.Count; mi++)
        {
            var method = context.FunctionSymbols[mi];
            if (!method.IsMethod || method.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (!MatchesAttributeName(app, KnownIntrinsics.IntrinsicFunctionAttribute, context.DiscoveredOperators.IntrinsicFunctionAttribute))
                        continue;

                    if (!TryExtractIntrinsicSignature(app, KnownIntrinsics.IntrinsicFunctionAttribute, method.Syntax?.GetSource(), out var sig, method.EnclosingScope))
                        continue;

                    if (method.Parent is null)
                        continue;

                    if (!IsDeclaredInsideIntrinsicType(method.Parent.Value))
                    {
                        var span = app.GetSpan() ?? default;
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            span,
                            $"method '{method.Name.Text}' marked with [IntrinsicFunction] must be declared in an intrinsic type",
                            method.Syntax?.GetSource(),
                            KnownIntrinsics.IntrinsicFunctionAttribute);
                        continue;
                    }

                    method.Flags |= FunctionFlags.Intrinsic;
                    method.IntrinsicSignature = sig;
                    var methodHandle = context.MakeHandle(EishoCodec.TableId.FuncDef, mi);
                    if (KnownIntrinsics.TryGetIntrinsicFunctionKind(sig.AsSpan(), out var fnKind))
                        context.DiscoveredOperators.RegisterIntrinsicFunction(methodHandle, fnKind);
                    if (method.Flags.HasFlag(FunctionFlags.Literal) && TryExtractLiteralSuffix(sig, out var litSuffix))
                        method.LiteralSuffix = litSuffix;
                }
            }
        }

        for (int fi = 0; fi < context.FunctionSymbols.Count; fi++)
        {
            var function = context.FunctionSymbols[fi];
            if (!function.IsFreeFunction || function.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (!MatchesAttributeName(app, KnownIntrinsics.IntrinsicFunctionAttribute, context.DiscoveredOperators.IntrinsicFunctionAttribute))
                        continue;

                    if (!TryExtractIntrinsicSignature(app, KnownIntrinsics.IntrinsicFunctionAttribute, function.Syntax?.GetSource(), out var sig, function.EnclosingScope))
                        continue;

                    function.Flags |= FunctionFlags.Intrinsic;
                    function.IntrinsicSignature = sig;
                    var functionHandle = context.MakeHandle(EishoCodec.TableId.FuncDef, fi);
                    if (KnownIntrinsics.TryGetIntrinsicFunctionKind(sig.AsSpan(), out var fnKind))
                        context.DiscoveredOperators.RegisterIntrinsicFunction(functionHandle, fnKind);
                    if (function.Flags.HasFlag(FunctionFlags.Literal) && TryExtractLiteralSuffix(sig, out var fnLitSuffix))
                        function.LiteralSuffix = fnLitSuffix;
                }
            }
        }
    }

    /// <summary>
    /// Discovers methods and functions marked with <c>[IntrinsicConstFunc]</c>, binds their compile-time evaluation contracts, and marks them <c>const</c>, <c>constonly</c>, and <c>intrinsic</c>.
    /// </summary>
    private void DiscoverAndValidateIntrinsicConstFunctions()
    {
        var constFuncAttr = context.DiscoveredOperators.IntrinsicConstFuncAttribute;
        if (constFuncAttr is null)
            return;

        for (int mi = 0; mi < context.FunctionSymbols.Count; mi++)
        {
            var method = context.FunctionSymbols[mi];
            if (!method.IsMethod || method.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            bool hasReceiver = !method.Flags.HasFlag(FunctionFlags.Static);
            if (ValidateAndBindConstIntrinsic(
                attrLists, constFuncAttr, context.MakeHandle(EishoCodec.TableId.FuncDef, mi), method.Name.Text,
                method.Flags, method.Parameters, hasReceiver,
                method.Syntax?.Signature.Identifier.GetSpan(), method.Syntax?.GetSource(),
                out var sig))
            {
                method.Flags |= FunctionFlags.Const | FunctionFlags.ConstOnly | FunctionFlags.Intrinsic;
                method.IntrinsicConstSignature = sig;
            }
        }

        for (int fi = 0; fi < context.FunctionSymbols.Count; fi++)
        {
            var function = context.FunctionSymbols[fi];
            if (!function.IsFreeFunction || function.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            if (ValidateAndBindConstIntrinsic(
                attrLists, constFuncAttr, context.MakeHandle(EishoCodec.TableId.FuncDef, fi), function.Name.Text,
                function.Flags, function.Parameters, hasReceiver: false,
                function.Syntax?.Signature.Identifier.GetSpan(), function.Syntax?.GetSource(),
                out var sig))
            {
                function.Flags |= FunctionFlags.Const | FunctionFlags.ConstOnly | FunctionFlags.Intrinsic;
                function.IntrinsicConstSignature = sig;
            }
        }
    }

    /// <summary>
    /// Checks <paramref name="attrLists"/> for <c>[IntrinsicConstFunc]</c>, validates the const hook contract and parameter arity, and binds the hook for <paramref name="handle"/>.
    /// </summary>
    private bool ValidateAndBindConstIntrinsic(
        IReadOnlyList<AttributeListSyntax> attrLists,
        AttributeSymbol constFuncAttr,
        SymbolHandle handle,
        string symbolName,
        FunctionFlags flags,
        IReadOnlyList<SymbolHandle> parameters,
        bool hasReceiver,
        TextSpan? identSpan,
        SourceText? source,
        out string signature)
    {
        signature = string.Empty;
        foreach (var list in attrLists)
        {
            foreach (var app in list.Attributes)
            {
                if (!MatchesAttributeName(app, KnownIntrinsics.IntrinsicConstFuncAttribute, constFuncAttr))
                    continue;

                if (!TryExtractIntrinsicSignature(app, KnownIntrinsics.IntrinsicConstFuncAttribute, source, out var sig, context.GlobalScope))
                    continue;

                var attrSpan = app.GetSpan() ?? default;
                if (!Const.BuiltinConstIntrinsics.TryGetConstHook(sig, out var contract) || contract is null)
                {
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        attrSpan,
                        $"unknown intrinsic const signature '{sig}'",
                        source,
                        KnownIntrinsics.IntrinsicConstFuncAttribute);
                    return false;
                }

                if (!flags.HasFlag(FunctionFlags.ConstOnly))
                {
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        identSpan ?? attrSpan,
                        $"intrinsic const hook '{symbolName}' marked with [{KnownIntrinsics.IntrinsicConstFuncAttribute}] must be marked 'constonly'",
                        source,
                        KnownIntrinsics.IntrinsicConstFuncAttribute);
                    return false;
                }

                if (hasReceiver != contract.ExpectsReceiver)
                {
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        identSpan ?? attrSpan,
                        $"'{symbolName}' with intrinsic const signature '{sig}' {(contract.ExpectsReceiver ? "requires an instance receiver ('this'/'this&'/'this mut&')" : "must be static / non-receiver")}",
                        source,
                        KnownIntrinsics.IntrinsicConstFuncAttribute);
                    return false;
                }

                int valueParamCount = parameters.Count - (hasReceiver ? 1 : 0);
                if (valueParamCount < contract.MinArgs || valueParamCount > contract.MaxArgs)
                {
                    string expectedRange = contract.MinArgs == contract.MaxArgs
                        ? contract.MinArgs.ToString()
                        : $"{contract.MinArgs}..{contract.MaxArgs}";
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        identSpan ?? attrSpan,
                        $"'{symbolName}' with intrinsic const signature '{sig}' expects {expectedRange} parameter(s), found {valueParamCount}",
                        source,
                        KnownIntrinsics.IntrinsicConstFuncAttribute);
                    return false;
                }

                context.DiscoveredOperators.BindConstFunc(handle, sig, contract);
                signature = sig;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="handle"/> refers to a <c>constonly</c> type or nested type symbol.
    /// </summary>
    private bool IsConstTypeSymbol(SymbolHandle handle) =>
        context.GetSymbol(handle) switch
        {
            TypeSymbol ts => ts.Flags.HasFlag(TypeFlags.ConstOnly),
            _ => false
        };

    /// <summary>
    /// Discovers properties marked with <c>[IntrinsicProperty]</c>, verifies they are inside intrinsic types, and marks them intrinsic without backing storage.
    /// </summary>
    private void DiscoverAndValidateIntrinsicProperties()
    {
        for (int pi = 0; pi < context.PropertySymbols.Count; pi++)
        {
            var prop = context.PropertySymbols[pi];
            if (prop.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (!MatchesAttributeName(app, KnownIntrinsics.IntrinsicPropertyAttribute, context.DiscoveredOperators.IntrinsicPropertyAttribute))
                        continue;

                    if (!TryExtractIntrinsicSignature(app, KnownIntrinsics.IntrinsicPropertyAttribute, prop.Syntax?.GetSource(), out var sig, prop.EnclosingScope))
                        continue;

                    if (prop.Parent is null || !IsDeclaredInsideIntrinsicType(prop.Parent.Value))
                    {
                        var span = app.GetSpan() ?? default;
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            span,
                            $"property '{prop.Name.Text}' marked with [IntrinsicProperty] must be declared in an intrinsic type",
                            prop.Syntax?.GetSource(),
                            KnownIntrinsics.IntrinsicPropertyAttribute);
                        continue;
                    }

                    prop.Flags |= FunctionFlags.Intrinsic;
                    prop.IntrinsicSignature = sig;
                    prop.HasBacking = false;
                    if (KnownIntrinsics.TryGetIntrinsicPropertyKind(sig.AsSpan(), out var propKind))
                        context.DiscoveredOperators.RegisterIntrinsicProperty(context.MakeHandle(EishoCodec.TableId.PropertyDef, pi), propKind);
                }
            }
        }
    }

    /// <summary>
    /// Discovers properties marked with <c>[IntrinsicConstProperty]</c>, validates their compile-time hook signature and receiver mode,
    /// binds their handlers, and marks them <c>const</c>, <c>constonly</c>, and <c>intrinsic</c> without backing storage.
    /// </summary>
    private void DiscoverAndValidateIntrinsicConstProperties()
    {
        var constPropAttr = context.DiscoveredOperators.IntrinsicConstPropertyAttribute;
        if (constPropAttr is null)
            return;

        for (int pi = 0; pi < context.PropertySymbols.Count; pi++)
        {
            var prop = context.PropertySymbols[pi];
            if (prop.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (!MatchesAttributeName(app, KnownIntrinsics.IntrinsicConstPropertyAttribute, constPropAttr))
                        continue;

                    if (!TryExtractIntrinsicSignature(app, KnownIntrinsics.IntrinsicConstPropertyAttribute, prop.Syntax?.GetSource(), out var sig, prop.EnclosingScope))
                        continue;

                    var attrSpan = app.GetSpan() ?? default;
                    var identSpan = prop.Syntax?.Identifier.GetSpan();
                    var source = prop.Syntax?.GetSource();

                    if (!Const.BuiltinConstIntrinsics.TryGetConstPropertyHook(sig, out var contract) || contract is null)
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            attrSpan,
                            $"unknown intrinsic const property signature '{sig}'",
                            source,
                            KnownIntrinsics.IntrinsicConstPropertyAttribute);
                        break;
                    }

                    if (!prop.Flags.HasFlag(FunctionFlags.ConstOnly) && !prop.GetterFlags.HasFlag(FunctionFlags.ConstOnly))
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            identSpan ?? attrSpan,
                            $"intrinsic const property '{prop.Name.Text}' marked with [{KnownIntrinsics.IntrinsicConstPropertyAttribute}] must be marked 'constonly'",
                            source,
                            KnownIntrinsics.IntrinsicConstPropertyAttribute);
                        break;
                    }

                    bool hasReceiver = !prop.Flags.HasFlag(FunctionFlags.Static);
                    if (hasReceiver != contract.ExpectsReceiver)
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            identSpan ?? attrSpan,
                            $"property '{prop.Name.Text}' with intrinsic const signature '{sig}' {(contract.ExpectsReceiver ? "requires an instance receiver" : "must be marked 'static'")}",
                            source,
                            KnownIntrinsics.IntrinsicConstPropertyAttribute);
                        break;
                    }

                    prop.Flags |= FunctionFlags.Const | FunctionFlags.ConstOnly | FunctionFlags.Intrinsic;
                    prop.GetterFlags |= FunctionFlags.Const | FunctionFlags.ConstOnly | FunctionFlags.Intrinsic;
                    prop.IntrinsicConstSignature = sig;
                    prop.HasBacking = false;
                    context.DiscoveredOperators.BindConstFunc(context.MakeHandle(EishoCodec.TableId.PropertyDef, pi), sig, contract);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Validates <c>[IntrinsicMacro("...")]</c> attribute contracts on declarative <c>macro</c> and procedural <c>procmacro</c> declarations.
    /// </summary>
    private void DiscoverAndValidateIntrinsicMacros()
    {
        var macroAttr = context.DiscoveredOperators.IntrinsicMacroAttribute;
        if (macroAttr is null)
            return;

        for (int mi = 0; mi < context.MacroSymbols.Count; mi++)
        {
            var macro = context.MacroSymbols[mi];
            if (macro.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (!MatchesAttributeName(app, KnownIntrinsics.IntrinsicMacroAttribute, macroAttr))
                        continue;

                    var source = macro.Syntax.GetSource();
                    if (!TryExtractIntrinsicSignature(app, KnownIntrinsics.IntrinsicMacroAttribute, source, out var kind, macro.EnclosingScope))
                        break;

                    var span = app.Arguments.Count > 0 ? app.Arguments[0].GetSpan() ?? app.GetSpan() ?? default : app.GetSpan() ?? default;
                    if (!KnownIntrinsics.TryGetIntrinsicMacroKind(kind.AsSpan(), out var macroKind))
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            span,
                            $"unknown intrinsic macro kind '{kind}'",
                            source,
                            KnownIntrinsics.IntrinsicMacroAttribute);
                    }
                    else if (macroKind == IntrinsicMacroKind.Derive)
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            span,
                            $"intrinsic macro '{kind}' must be declared as 'procmacro attribute ${kind}(...)'",
                            source,
                            KnownIntrinsics.IntrinsicMacroAttribute);
                    }
                    else
                    {
                        context.DiscoveredOperators.RegisterIntrinsicMacro(context.MakeHandle(SymbolKind.Macro, mi), macroKind);
                    }
                    break;
                }
            }
        }

        for (int pmi = 0; pmi < context.ProcMacroSymbols.Count; pmi++)
        {
            var procMacro = context.ProcMacroSymbols[pmi];
            if (procMacro.Syntax?.Attributes is not { Count: > 0 } attrLists)
                continue;

            foreach (var list in attrLists)
            {
                foreach (var app in list.Attributes)
                {
                    if (!MatchesAttributeName(app, KnownIntrinsics.IntrinsicMacroAttribute, macroAttr))
                        continue;

                    var source = procMacro.Syntax.GetSource();
                    if (!TryExtractIntrinsicSignature(app, KnownIntrinsics.IntrinsicMacroAttribute, source, out var kind, procMacro.EnclosingScope))
                        break;

                    var span = app.Arguments.Count > 0 ? app.Arguments[0].GetSpan() ?? app.GetSpan() ?? default : app.GetSpan() ?? default;
                    if (!KnownIntrinsics.TryGetIntrinsicMacroKind(kind.AsSpan(), out var procMacroKind))
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            span,
                            $"unknown intrinsic macro kind '{kind}'",
                            source,
                            KnownIntrinsics.IntrinsicMacroAttribute);
                    }
                    else if (procMacroKind != IntrinsicMacroKind.Derive || procMacro.Syntax.MacroKind != ProcMacroKind.Attribute)
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            span,
                            procMacroKind == IntrinsicMacroKind.Derive
                                ? $"intrinsic macro '{kind}' must be declared as 'procmacro attribute'"
                                : $"intrinsic macro '{kind}' must be declared as declarative 'macro'",
                            source,
                            KnownIntrinsics.IntrinsicMacroAttribute);
                    }
                    else
                    {
                        context.DiscoveredOperators.RegisterIntrinsicMacro(context.MakeHandle(SymbolKind.ProcMacro, pmi), procMacroKind);
                    }
                    break;
                }
            }
        }
    }

    private static bool TryExtractLiteralSuffix(string signature, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? suffix)
    {
        int startAngle = signature.IndexOf('<');
        int endAngle = signature.IndexOf('>');
        if (startAngle >= 0 && endAngle > startAngle + 1)
        {
            suffix = signature.Substring(startAngle + 1, endAngle - startAngle - 1);
            return true;
        }
        suffix = null;
        return false;
    }

    /// <summary>
    /// Validates that an operator method takes a non-static raw <c>this</c> value receiver, the expected parameter count, and a non-void return type.
    /// </summary>
    private bool ValidateValueReceiverOperator(
        TextSpan sigSpan,
        string fullName,
        FunctionSymbol method,
        bool isStatic,
        bool hasReceiver,
        int paramCount,
        int expectedNonReceiverParams,
        bool isVoidReturn)
    {
        var source = method.Syntax?.GetSource();
        if (isStatic || !hasReceiver)
        {
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must take a 'this' value receiver", source);
            return false;
        }
        if (method.Syntax?.Signature.Parameters is not [{ Declarator: { IsReceiver: true, ReceiverKind: ReceiverKind.Value } }, ..])
        {
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "must take a raw 'this' value receiver", source);
            return false;
        }
        if (paramCount != expectedNonReceiverParams)
        {
            string message = expectedNonReceiverParams == 0
                ? "cannot accept parameters besides 'this'"
                : $"must accept {expectedNonReceiverParams} parameter besides 'this'";
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, message, source);
            return false;
        }
        if (isVoidReturn)
        {
            context.Diagnostics.ReportInvalidOperatorFunctionSignature(sigSpan, fullName, "return type cannot be void", source);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> represents the empty tuple (<c>()</c>) void type syntax.
    /// </summary>
    private bool IsVoidType(TypeSyntax type, Scope scope)
    {
        if (type is TupleType tuple && tuple.Elements.Count == 0)
            return true;

        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> represents a reference or alias-modifier type syntax.
    /// </summary>
    private bool IsReferenceType(TypeSyntax type, Scope scope)
    {
        while (type is GroupedType grouped)
            type = grouped.InnerType;

        if (type is ModifiedType modified && modified.Modifier is ReferenceTypeModifier)
            return true;

        if (type is PrefixModifiedType prefix && prefix.Modifier is SafeAliasTypeModifier or UnsafeAliasTypeModifier)
            return true;

        if (context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Reference, out var refHandle))
        {
            var resolved = ResolveTypeSymbol(type, scope);
            if (resolved == refHandle)
                return true;
        }

        if (context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.MutableReference, out var mutRefHandle))
        {
            var resolved = ResolveTypeSymbol(type, scope);
            if (resolved == mutRefHandle)
                return true;
        }

        if (type is GenericType gen && (gen.Name.Value.AsSpan().SequenceEqual(KnownIntrinsics.Reference.AsSpan()) || gen.Name.Value.AsSpan().SequenceEqual(KnownIntrinsics.MutableReference.AsSpan())))
            return true;

        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="app"/> matches <paramref name="expectedName"/> or the discovered <paramref name="candidateAttr"/> name.
    /// </summary>
    private static bool MatchesAttributeName(AttributeApplication app, string expectedName, AttributeSymbol? candidateAttr)
    {
        ReadOnlySpan<char> nameSpan = app.Name switch
        {
            SimpleName simple => simple.Name.Source.AsSpan(simple.Name.Span),
            QualifiedName qual when qual.Parts.Count > 0 && qual.Parts[^1] is SimpleName lastSimple => lastSimple.Name.Source.AsSpan(lastSimple.Name.Span),
            _ => default
        };

        if (nameSpan.SequenceEqual(expectedName.AsSpan()))
            return true;

        if (candidateAttr is not null && nameSpan.SequenceEqual(candidateAttr.Name.AsSpan()))
            return true;

        return false;
    }

    /// <summary>
    /// Seeds <see cref="FunctionFlags.ReflectsReadOnly"/> and <see cref="FunctionFlags.ReflectsEmit"/>
    /// on functions, methods, properties, and property accessors decorated with the corresponding intrinsic attributes.
    /// </summary>
    private void DiscoverReflectionEffectAttributes()
    {
        foreach (var fn in context.FunctionSymbols)
        {
            fn.Flags |= ExtractReflectionEffectFlags(fn.Syntax?.Attributes);
            if (fn.IntrinsicSignature is { } sig && sig.StartsWith("Reflection.", StringComparison.Ordinal))
                fn.Flags |= FunctionFlags.ReflectsReadOnly;
        }

        foreach (var prop in context.PropertySymbols)
        {
            var propEffects = ExtractReflectionEffectFlags(prop.Syntax?.Attributes);
            if (propEffects != FunctionFlags.None)
            {
                prop.Flags |= propEffects;
                prop.GetterFlags |= propEffects;
                prop.SetterFlags |= propEffects;
            }

            if (prop.Syntax?.Body?.Accessors is { Count: > 0 } accessors)
            {
                foreach (var acc in accessors)
                {
                    var accEffects = ExtractReflectionEffectFlags(acc.Attributes);
                    if (accEffects == FunctionFlags.None)
                        continue;
                    if (acc.Kind == PropertyAccessorKind.Set)
                        prop.SetterFlags |= accEffects;
                    else
                        prop.GetterFlags |= accEffects;
                    prop.Flags |= accEffects;
                }
            }
        }
    }

    private FunctionFlags ExtractReflectionEffectFlags(IReadOnlyList<AttributeListSyntax>? attrLists)
    {
        if (attrLists is not { Count: > 0 })
            return FunctionFlags.None;

        var flags = FunctionFlags.None;
        foreach (var list in attrLists)
        {
            foreach (var app in list.Attributes)
            {
                if (MatchesAttributeName(app, KnownIntrinsics.ReflectsReadOnlyAttribute, context.DiscoveredOperators.ReflectsReadOnlyAttribute))
                    flags |= FunctionFlags.ReflectsReadOnly;
                else if (MatchesAttributeName(app, KnownIntrinsics.ReflectsEmitAttribute, context.DiscoveredOperators.ReflectsEmitAttribute))
                    flags |= FunctionFlags.ReflectsEmit;
            }
        }
        return flags;
    }
}
