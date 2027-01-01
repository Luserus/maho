using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Diagnostics;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    /// <summary>
    /// Resolves the signature, explicit return type, parameter types, generic constraints, and body of a top-level function.
    /// Emits MH0240 if intrinsic <c>Function</c> or <c>Callable</c> is missing, and reports MH0124 if a non-partial/non-intrinsic function lacks a body.
    /// </summary>
    private void ResolveProcMacro(SymbolHandle pmHandle, ProcMacroSymbol symbol)
    {
        currentTypeSymbol = symbol.ContainingSymbol is { } ph ? context.GetSymbol(ph) : null;
        currentTypeHandle = symbol.ContainingSymbol ?? default;
        var scope = symbol.BodyScope ?? GetOwnedScope(pmHandle, symbol);
        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);

        symbol.ReturnType = symbol.Syntax.ArrowToken is null
            ? TypeRef.EmptyTuple
            : ResolveType(symbol.Syntax.ReturnType, scope, allowInference: false, allowOpaqueReturn: true, opaqueOwner: pmHandle);

        if (symbol.Syntax.GenericParameters is { } genList)
        {
            ResolveGenericParameterDeclarations(genList, symbol.GenericParameters, scope);
            RecordLiteralGenericParameterTypes(symbol.GenericParameters);
        }

        var paramTypes = new List<TypeRef>(symbol.Parameters.Count);
        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
            {
                ResolveParameter(parameter);
                paramTypes.Add(parameter.Type);
            }
        }

        symbol.Type = TypeRef.Function(symbol.ReturnType, paramTypes);
        currentTypeSymbol = null;
    }

    /// <summary>
    /// Resolves the attributes, return type, generic constraints and parameters, parameter types,
    /// lifetime elision, and body of a top-level function symbol.
    /// Emits missing intrinsic, missing body, or sys-intrinsic ABI mismatch diagnostics when applicable.
    /// </summary>
    /// <param name="symbol">The function symbol to resolve.</param>
    private void ResolveFunction(SymbolHandle fnHandle, FunctionSymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        currentTypeSymbol = null;

        var scope = GetOwnedScope(fnHandle, symbol);
        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);

        ResolveTypeConstraints(symbol.Syntax.Signature.Constraints, symbol.GenericParameters, scope, ownerHandle: fnHandle);
        ResolveGenericParameterDeclarations(symbol.Syntax.Signature.Identifier, symbol.GenericParameters, scope);
        RecordLiteralGenericParameterTypes(symbol.GenericParameters);

        if (symbol.SpecialKind is SpecialFunctionKind.Literal)
        {
            symbol.Flags |= FunctionFlags.Static | FunctionFlags.Literal;
            if (symbol.Syntax.Signature.ArrowToken is not null)
            {
                symbol.ReturnType = ResolveType(symbol.Syntax.Signature.ReturnType, scope, allowInference: false);
            }
            else
            {
                var span = symbol.Syntax.Signature.Identifier.GetSpan() ?? symbol.Syntax.GetSpan() ?? default;
                context.Diagnostics.ReportInvalidLiteralFunction(
                    span,
                    $"standalone literal function '{symbol.Name.Text}' must specify an explicit return type with '->'",
                    symbol.Syntax.GetSource());
                symbol.ReturnType = TypeRef.Error;
            }
        }
        else if (symbol.Syntax.Signature.ArrowToken is null)
        {
            symbol.ReturnType = TypeRef.EmptyTuple;
        }
        else
        {
            symbol.ReturnType = ResolveType(symbol.Syntax.Signature.ReturnType, scope, allowInference: false, allowOpaqueReturn: true, opaqueOwner: fnHandle);
            CheckNoAnyGenericParameterInType(symbol.ReturnType, symbol.Syntax.Signature.ReturnType, "as a return type");
        }

        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
                ResolveParameter(parameter);
        }

        var elidedFnRet = symbol.ReturnType;
        bool hasExplicitFnLt = HasExplicitLifetimeGenericParameter(symbol.GenericParameters);
        context.ApplySignatureLifetimeElision(
            symbol.Parameters,
            ref elidedFnRet,
            symbol,
            reportAmbiguousElision: (!symbol.Flags.HasFlag(FunctionFlags.Intrinsic) && symbol.Syntax.Body is not FunctionEmptyBody) || hasExplicitFnLt);
        symbol.ReturnType = elidedFnRet;

        var fnParamTypes = new List<TypeRef>(symbol.Parameters.Count);
        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
            {
                if (symbol.Flags.HasFlag(FunctionFlags.Static) || parameter.Syntax?.Declarator.ReceiverKind == ReceiverKind.None)
                    fnParamTypes.Add(parameter.Type);
            }
        }
        symbol.Type = TypeRef.Function(symbol.ReturnType, fnParamTypes);

        bool isCallableDeclared = context.DiscoveredOperators.TryGetOperators(OperatorKind.Callable, out _);
        bool isFunctionDeclared = context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Function);
        if (!isFunctionDeclared)
        {
            var span = symbol.Syntax.Signature.Identifier.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "function declaration", KnownIntrinsics.Function, symbol.Syntax.GetSource());
        }
        if (!isCallableDeclared)
        {
            var span = symbol.Syntax.Signature.Identifier.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "function declaration", KnownIntrinsics.OpCallable, symbol.Syntax.GetSource());
        }

        if (symbol.Syntax?.Body is FunctionEmptyBody)
        {
            if (!symbol.Flags.HasFlag(FunctionFlags.Partial) &&
                !symbol.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                !symbol.Flags.HasFlag(FunctionFlags.Extern))
            {
                var span = symbol.Syntax.Body.GetSpan() ?? symbol.Syntax.GetSpan() ?? default;
                context.Diagnostics.ReportExpectedBody(span, "a function body", DiagnosticText.Literal(";"), "for non-partial function", symbol.Syntax.GetSource());
            }
        }
        else if (symbol.Flags.HasFlag(FunctionFlags.Extern) && symbol.Syntax?.Body is { } externBody)
        {
            var span = externBody.GetSpan() ?? symbol.Syntax.GetSpan() ?? default;
            context.Diagnostics.ReportExternCannotHaveBody(span, symbol.Name.Text, symbol.Syntax.GetSource());
        }

        if (symbol.Syntax?.Body is not null)
            ResolveBodyOnce(symbol.Syntax.Body, scope, fnHandle);
    }

    /// <summary>Returns whether any generic parameter in <paramref name="genericParameters"/> is a lifetime parameter.</summary>
    private bool HasExplicitLifetimeGenericParameter(IReadOnlyList<SymbolHandle> genericParameters)
    {
        for (int i = 0; i < genericParameters.Count; i++)
        {
            if (context.GetGenericParameterSymbol(genericParameters[i])?.ParameterKind == GenericParameterKind.Lifetime)
                return true;
        }
        return false;
    }

    /// <summary>Determines whether <paramref name="type"/> resolves to the specified intrinsic type.</summary>
    private bool HasIntrinsicTypeHandle(TypeRef type, string intrinsicName) =>
        type.Handle is { } h &&
        context.DiscoveredIntrinsics.TryGet(intrinsicName, out var intrinsicH) &&
        context.UnwrapAlias(h) == intrinsicH;

    /// <summary>Determines whether <paramref name="type"/> is an enum sum type with a <c>UInt32</c> discriminant.</summary>
    private bool IsUInt32DiscriminantEnum(TypeRef type)
    {
        if (type.Handle is not { } h)
            return false;
        var sym = context.GetTypeSymbol(context.UnwrapAlias(h));
        return sym is ISumTypeSymbol { UnionConstituents.Count: 0, DiscriminantType: { } disc } &&
               HasIntrinsicTypeHandle(disc, KnownIntrinsics.UInt32);
    }

    /// <summary>
    /// Resolves the signature, explicit return type, parameter types, generic constraints, and body of a type member method.
    /// Handles <see cref="SpecialFunctionKind.Literal"/> by setting return type to the parent struct and requiring a body unless marked with [IntrinsicFunction].
    /// </summary>
    private void ResolveMethod(SymbolHandle fnHandle, FunctionSymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        currentTypeSymbol = symbol.Parent is { } ph ? context.GetSymbol(ph) : null;
        currentTypeHandle = symbol.Parent ?? default;

        var scope = GetOwnedScope(fnHandle, symbol);
        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);

        ResolveTypeConstraints(symbol.Syntax.Signature.Constraints, symbol.GenericParameters, scope, symbol.SelfOutlivesLifetimes, ownerHandle: fnHandle);
        ResolveGenericParameterDeclarations(symbol.Syntax.Signature.Identifier, symbol.GenericParameters, scope);
        RecordLiteralGenericParameterTypes(symbol.GenericParameters);

        if (symbol.SpecialKind is SpecialFunctionKind.Literal)
        {
            symbol.Flags |= FunctionFlags.Static | FunctionFlags.Literal;
            if (symbol.Syntax.Signature.ArrowToken is not null)
            {
                symbol.ReturnType = ResolveType(symbol.Syntax.Signature.ReturnType, scope, allowInference: false);
            }
            else if (symbol.Parent is { } parentHandle)
            {
                symbol.ReturnType = ResolveLiteralDefaultParentType(parentHandle);
            }
            else
            {
                symbol.ReturnType = TypeRef.Error;
            }
        }
        else if (symbol.Syntax.Signature.ArrowToken is null)
        {
            symbol.ReturnType = TypeRef.EmptyTuple;
        }
        else
        {
            symbol.ReturnType = ResolveType(symbol.Syntax.Signature.ReturnType, scope, allowInference: false, allowOpaqueReturn: true, opaqueOwner: fnHandle);
            CheckNoAnyGenericParameterInType(symbol.ReturnType, symbol.Syntax.Signature.ReturnType, "as a return type");
        }

        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
                ResolveParameter(parameter);
        }

        var elidedMethodRet = symbol.ReturnType;
        bool hasExplicitMethodLt = HasExplicitLifetimeGenericParameter(symbol.GenericParameters);
        context.ApplySignatureLifetimeElision(
            symbol.Parameters,
            ref elidedMethodRet,
            symbol,
            reportAmbiguousElision: (!symbol.Flags.HasFlag(FunctionFlags.Intrinsic) && symbol.Syntax.Body is not FunctionEmptyBody) || hasExplicitMethodLt);
        symbol.ReturnType = elidedMethodRet;

        var fnParamTypes = new List<TypeRef>(symbol.Parameters.Count);
        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
                fnParamTypes.Add(parameter.Type);
        }

        var parentSym = symbol.Parent is { } pH ? context.GetSymbol(pH) : null;
        if (parentSym is ExtensionSymbol)
        {
            bool hasReceiver = symbol.Parameters.Count > 0 &&
                context.GetParameterSymbol(symbol.Parameters[0])?.IsReceiver == true;
            if (!hasReceiver)
                symbol.Flags |= FunctionFlags.Static;
        }

        symbol.Type = !symbol.Flags.HasFlag(FunctionFlags.Static)
            ? TypeRef.Method(symbol.ReturnType, fnParamTypes)
            : TypeRef.Function(symbol.ReturnType, fnParamTypes);
        bool isParentTrait = (parentSym as TypeSymbol)?.TypeKind == TypeKind.Trait;
        bool isParentIntrinsic = symbol.Parent is { } pHandle && context.DiscoveredIntrinsics.IsIntrinsicType(pHandle);

        if (!isParentTrait && !isParentIntrinsic && context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null)
        {
            bool isCallableDeclared = context.DiscoveredOperators.TryGetOperators(OperatorKind.Callable, out _);
            if (!context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Function))
            {
                var span = symbol.Syntax.Signature.Identifier.GetSpan() ?? default;
                context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "method declaration", KnownIntrinsics.Function, symbol.Syntax.GetSource());
            }

            if (!isCallableDeclared)
            {
                var span = symbol.Syntax.Signature.Identifier.GetSpan() ?? default;
                context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "method declaration", KnownIntrinsics.OpCallable, symbol.Syntax.GetSource());
            }
        }

        if (symbol.Syntax?.Body is FunctionEmptyBody && !isParentTrait)
        {
            if (!symbol.Flags.HasFlag(FunctionFlags.Partial) &&
                !symbol.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                !symbol.Flags.HasFlag(FunctionFlags.Extern))
            {
                var span = symbol.Syntax.Body.GetSpan() ?? symbol.Syntax.GetSpan() ?? default;
                context.Diagnostics.ReportExpectedBody(span, "a function body", DiagnosticText.Literal(";"), "for non-partial method", symbol.Syntax.GetSource());
            }
        }
        else if (symbol.Flags.HasFlag(FunctionFlags.Extern) && !isParentTrait && symbol.Syntax?.Body is { } externBody)
        {
            var span = externBody.GetSpan() ?? symbol.Syntax.GetSpan() ?? default;
            context.Diagnostics.ReportExternCannotHaveBody(span, symbol.Name.Text, symbol.Syntax.GetSource());
        }

        if (symbol.Syntax?.Body is not null)
            ResolveBodyOnce(symbol.Syntax.Body, scope, fnHandle);
    }

    /// <summary>
    /// Resolves attributes, receiver or parameter type (including alias, untagged, and lifetime normalization),
    /// and default initializer expression for a parameter symbol once.
    /// </summary>
    /// <param name="symbol">The parameter symbol to resolve.</param>
    private void ResolveParameter(ParameterSymbol symbol)
    {
        if (!resolvedParameters.Add(symbol))
            return;

        if (symbol.Syntax is null)
        {
            if (!symbol.IsReceiver)
                return;

            ResolveReceiverParameterType(symbol, symbol.ReceiverKind, receiverLifetimeToken: null, isUntaggedReceiver: false);
            return;
        }

        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);

        if (symbol.Syntax.Declarator.ReceiverKind != ReceiverKind.None)
        {
            bool isUntaggedReceiver = symbol.Syntax.Declarator.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Untagged);
            ResolveReceiverParameterType(symbol, symbol.Syntax.Declarator.ReceiverKind, symbol.Syntax.Declarator.ReceiverLifetime, isUntaggedReceiver);
            context.RecordReceiverIntrinsicReference(symbol.Syntax.Declarator, symbol.Syntax.Declarator.ReceiverKind);
            return;
        }

        bool isUntagged = symbol.Syntax.Declarator.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Untagged);
        bool hasMutModifier = symbol.Syntax.Declarator.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Mut);

        var paramType = ResolveType(
            symbol.Syntax.Declarator.Type,
            symbol.EnclosingScope,
            isUntaggedContext: isUntagged,
            allowAlias: symbol.IsReceiver ? AliasAllowance.None : AliasAllowance.SafeOnly);
        CheckNoAnyGenericParameterInType(paramType, symbol.Syntax.Declarator.Type, "as a parameter type");
        if (isUntagged)
            paramType = TypeRef.Untagged(paramType);
        var (normalizedParamType, isAlias, isRValueAlias) = ParameterSymbol.NormalizeAliasParameterTypeEx(paramType, hasMutModifier);
        symbol.Type = normalizedParamType;
        symbol.IsAlias = isAlias;
        symbol.IsRValueAlias = isRValueAlias;

        ResolveExpression(symbol.Syntax.Initializer?.Initializer, symbol.EnclosingScope, symbol.ContainingSymbol ?? default);
    }

    /// <summary>
    /// Resolves the semantic receiver type and alias flag for a method or property <c>this</c> receiver parameter
    /// (both explicit syntax receivers and synthetic property defaults).
    /// </summary>
    private void ResolveReceiverParameterType(
        ParameterSymbol symbol,
        ReceiverKind receiverKind,
        Token? receiverLifetimeToken,
        bool isUntaggedReceiver)
    {
        var containingMember = symbol.ContainingSymbol is { } cs ? context.GetSymbol(cs) : null;
        SymbolHandle? parentHandle = containingMember switch
        {
            FunctionSymbol m when m.Parent is not null => m.Parent,
            PropertySymbol p => p.Parent,
            _ => null
        };

        if (parentHandle is null)
            return;

        TypeRef baseType;
        var parentSym = context.GetSymbol(parentHandle.Value);
        if (parentSym is ExtensionSymbol extSym)
        {
            if (extSym.TargetTypeRef.Kind == TypeRefKind.Unresolved && extSym.Syntax is not null)
            {
                extSym.TargetTypeRef = ResolveType(extSym.Syntax.TargetType, extSym.Scope, allowInference: false);
                extSym.TargetTypeHandle = extSym.TargetTypeRef.Handle;
            }
            baseType = extSym.TargetTypeRef;
        }
        else
        {
            baseType = TypeRef.Resolved(parentHandle.Value);
            IReadOnlyList<SymbolHandle>? genParams = parentSym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                _ => null
            };
            if (genParams is not null && genParams.Count > 0)
                baseType = TypeRef.Generic(parentHandle.Value, parentSym?.Name.Text ?? "", genParams.Select(ToGenericArgTypeRef).ToList());
        }

        if (isUntaggedReceiver)
            baseType = TypeRef.Untagged(baseType);

        bool isAliasReceiver = false;
        var recvLifetime = context.ResolveLifetimeToken(receiverLifetimeToken, symbol.EnclosingScope, symbol.Syntax?.Declarator);
        symbol.Type = receiverKind switch
        {
            ReceiverKind.Value => baseType,
            ReceiverKind.Alias => MarkAliasReceiver(TypeRef.Reference(baseType, isMutable: false, lifetime: recvLifetime), out isAliasReceiver),
            ReceiverKind.MutAlias => MarkAliasReceiver(TypeRef.Reference(baseType, isMutable: true, lifetime: recvLifetime), out isAliasReceiver),
            ReceiverKind.OutAlias => MarkAliasReceiver(TypeRef.Reference(baseType, isMutable: true, lifetime: recvLifetime, isOut: true), out isAliasReceiver),
            ReceiverKind.UnsafeAlias or ReceiverKind.MutUnsafeAlias => ReportInvalidAliasReceiver(symbol),
            ReceiverKind.Reference => TypeRef.Reference(baseType, isMutable: false, lifetime: recvLifetime),
            ReceiverKind.MutReference => TypeRef.Reference(baseType, isMutable: true, lifetime: recvLifetime),
            ReceiverKind.OutReference => TypeRef.Reference(baseType, isMutable: true, lifetime: recvLifetime, isOut: true),
            ReceiverKind.Pointer => TypeRef.Pointer(baseType, isMutable: false),
            ReceiverKind.MutPointer => TypeRef.Pointer(baseType, isMutable: true),
            ReceiverKind.ManagedReference => TypeRef.ManagedReference(baseType, isMutable: false),
            ReceiverKind.MutManagedReference => TypeRef.ManagedReference(baseType, isMutable: true),
            ReceiverKind.OutManagedReference => TypeRef.ManagedReference(baseType, isMutable: true, isOut: true),
            _ => baseType
        };
        symbol.IsAlias = isAliasReceiver;
    }

    /// <summary>
    /// Resolves the default parent return type for a literal method when no explicit <c>-&gt;</c> return type is specified.
    /// </summary>
    private TypeRef ResolveLiteralDefaultParentType(SymbolHandle parentHandle)
    {
        var parentSym = context.GetSymbol(parentHandle);
        if (parentSym is ExtensionSymbol extSym)
        {
            if (extSym.TargetTypeRef.Kind == TypeRefKind.Unresolved && extSym.Syntax is not null)
            {
                extSym.TargetTypeRef = ResolveType(extSym.Syntax.TargetType, extSym.Scope, allowInference: false);
                extSym.TargetTypeHandle = extSym.TargetTypeRef.Handle;
            }
            return extSym.TargetTypeRef;
        }

        IReadOnlyList<SymbolHandle>? genParams = parentSym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => null
        };
        if (genParams is not null && genParams.Count > 0)
            return TypeRef.Generic(parentHandle, parentSym?.Name.Text ?? "", genParams.Select(ToGenericArgTypeRef).ToList());

        return TypeRef.Resolved(parentHandle);
    }

    /// <summary>Converts a generic parameter handle into its <see cref="TypeRef"/> representation, preserving lifetime parameter kind.</summary>
    private TypeRef ToGenericArgTypeRef(SymbolHandle gpH) =>
        context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.Lifetime }
            ? TypeRef.Lifetime(LifetimeRef.Param(gpH))
            : TypeRef.Resolved(gpH);

    /// <summary>Records resolved compile-time literal types on literal generic parameter declarator syntax nodes.</summary>
    private void RecordLiteralGenericParameterTypes(IReadOnlyList<SymbolHandle> genericParameters)
    {
        foreach (var gpH in genericParameters)
        {
            if (context.GetGenericParameterSymbol(gpH) is { LiteralParameterSyntax.Declarator.Type: SimpleType simpleLitType } gp &&
                SymbolDiscoveryPass.TryGetCompileTimeLiteralKind(simpleLitType.Name, out var literalKind))
            {
                context.ResolvedTree.AddResolvedType(simpleLitType, TypeRef.Literal(literalKind, simpleLitType.Name.Value));
            }
        }
    }

    /// <summary>Resolves the type, attributes, and initializer of a global variable symbol.</summary>
    private void ResolveVariable(GlobalVariableSymbol symbol, VariableDeclaration? syntax) =>
        ResolveVariableCore(symbol, syntax, inManagedParent: false, allowInference: true);

    /// <summary>Resolves the type and attributes of a field symbol without type inference.</summary>
    private void ResolveVariable(FieldSymbol symbol, VariableDeclaration? syntax)
    {
        bool inManagedParent = symbol.Parent is { } ph && DeclarationResolutionPass.IsManagedHandle(context, ph);
        ResolveVariableCore(symbol, syntax, inManagedParent, allowInference: false);
    }

    private static TypeRef NormalizeManagedFieldLifetimes(TypeRef type) => type.SpecialType switch
    {
        ReferenceSemanticType r when r.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred =>
            TypeRef.Reference(NormalizeManagedFieldLifetimes(r.ElementType), r.IsMutable, LifetimeRef.Static, isOut: r.IsOut),
        ReferenceSemanticType r =>
            TypeRef.Reference(NormalizeManagedFieldLifetimes(r.ElementType), r.IsMutable, r.Lifetime, isOut: r.IsOut),
        OptionalSemanticType opt =>
            TypeRef.Optional(NormalizeManagedFieldLifetimes(opt.ElementType), type.Handle),
        ArraySemanticType arr =>
            TypeRef.Array(NormalizeManagedFieldLifetimes(arr.ElementType), arr.Sizes, type.Handle),
        TupleSemanticType tup =>
            TypeRef.Tuple(tup.Elements.Select(e => new TupleElement(NormalizeManagedFieldLifetimes(e.Type), e.Name)).ToList(), type.Handle),
        _ => type
    };

    /// <summary>Resolves the type, attributes, and initializer of a local variable symbol.</summary>
    private void ResolveVariable(LocalVariableSymbol symbol, VariableDeclaration? syntax) =>
        ResolveVariableCore(symbol, syntax, inManagedParent: false, allowInference: true);

    /// <summary>Resolves the declared type and attributes of a constant symbol.</summary>
    private void ResolveConstant(ConstantSymbol symbol)
    {
        if (symbol.Syntax is not { } syntax)
            return;

        var constScope = context.GetSyntaxScope(syntax, symbol.EnclosingScope);
        if (syntax.Type is not null)
            symbol.Type = ResolveType(syntax.Type, constScope);
        else
            symbol.Type = TypeRef.Unresolved;

        symbol.Attributes = ResolveAttributes(syntax.Attributes, constScope);
    }

    private static bool HasModifierKind(IReadOnlyList<Token> modifiers, MatchingKeywordKind kind)
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind == kind)
                return true;
        }
        return false;
    }

    private static void SetVariableAttributes(Symbol symbol, List<SymbolHandle> attributes)
    {
        switch (symbol)
        {
            case GlobalVariableSymbol g: g.Attributes = attributes; break;
            case FieldSymbol f: f.Attributes = attributes; break;
            case LocalVariableSymbol l: l.Attributes = attributes; break;
        }
    }

    private static void SetVariableType(Symbol symbol, TypeRef type, bool inManagedParent)
    {
        switch (symbol)
        {
            case GlobalVariableSymbol g: g.Type = type; break;
            case FieldSymbol f: f.Type = inManagedParent ? NormalizeManagedFieldLifetimes(type) : type; break;
            case LocalVariableSymbol l: l.Type = type; break;
        }
    }

    /// <summary>
    /// Shared variable resolution helper that resolves attributes, declared or destructured types,
    /// alias initialization constraints, and initializer expressions.
    /// </summary>
    private void ResolveVariableCore(Symbol symbol, VariableDeclaration? syntax, bool inManagedParent, bool allowInference = false)
    {
        if (syntax is null)
            return;

        currentTypeSymbol = (symbol as FieldSymbol)?.Parent is { } ph ? context.GetSymbol(ph) : null;
        var varScope = context.GetSyntaxScope(syntax, symbol.EnclosingScope);

        if (!resolvedVariableAttributes.TryGetValue((syntax, varScope), out var attributeHandles))
        {
            attributeHandles = ResolveAttributes(syntax.Attributes, varScope);
            resolvedVariableAttributes[(syntax, varScope)] = attributeHandles;
        }
        SetVariableAttributes(symbol, attributeHandles);

        bool isUntagged = HasModifierKind(syntax.Modifiers, MatchingKeywordKind.Untagged) ||
                          (symbol is FieldSymbol fs && fs.Flags.HasFlag(VariableFlags.Untagged)) ||
                          (symbol is LocalVariableSymbol ls && ls.Flags.HasFlag(VariableFlags.Untagged)) ||
                          (symbol is GlobalVariableSymbol gs && gs.Flags.HasFlag(VariableFlags.Untagged));

        TypeRef? resolvedType = null;
        bool isTupleDestructuring = syntax.Declarator.Identifier is TupleName;
        if (isTupleDestructuring && syntax.Declarator.Identifier is TupleName tupleDeclarator && syntax.Type is TupleType tupleType)
        {
            TupleTypeElement? matchedElement = null;
            foreach (var e in tupleType.Elements)
            {
                if (e.Name != null && context.GetScopedSymbolName(new SimpleName(e.Name)).Last == symbol.Name)
                {
                    matchedElement = e;
                    break;
                }
            }
            if (matchedElement is null)
            {
                for (int ti = 0; ti < tupleDeclarator.Elements.Count && ti < tupleType.Elements.Count; ti++)
                {
                    if (context.GetScopedSymbolName(tupleDeclarator.Elements[ti]).Last == symbol.Name)
                    {
                        matchedElement = tupleType.Elements[ti];
                        break;
                    }
                }
            }

            if (matchedElement != null)
            {
                resolvedType = ResolveType(matchedElement.Type, varScope, allowInference: false, isUntaggedContext: isUntagged);
                CheckNoAnyGenericParameterInType(
                    resolvedType.Value,
                    matchedElement.Type,
                    symbol is FieldSymbol ? "as a field type" : "as a variable type");
            }
        }

        var allowLocalAlias = symbol is LocalVariableSymbol && !isTupleDestructuring
            ? AliasAllowance.All
            : AliasAllowance.None;
        TypeRef actualType;
        if (resolvedType is { } explicitElemType)
        {
            actualType = explicitElemType;
        }
        else if (syntax.Type is null)
        {
            actualType = allowInference ? TypeRef.Inferred : TypeRef.Error;
        }
        else
        {
            actualType = ResolveType(syntax.Type, varScope, allowInference: allowInference, isUntaggedContext: isUntagged, allowAlias: allowLocalAlias);
            CheckNoAnyGenericParameterInType(
                actualType,
                syntax.Type,
                symbol is FieldSymbol ? "as a field type" : "as a variable type");
        }
        if (isUntagged)
            actualType = TypeRef.Untagged(actualType);
        SetVariableType(symbol, actualType, inManagedParent);

        bool isInferred = actualType.IsInferred;

        var declarator = syntax.Declarator;
        if (actualType.SpecialType is AliasSemanticType aliasSym)
        {
            if (HasModifierKind(syntax.Modifiers, MatchingKeywordKind.Mut))
            {
                actualType = TypeRef.Alias(aliasSym.TargetType, isMutable: true, lifetime: aliasSym.Lifetime, isUnsafe: aliasSym.IsUnsafe, isRValue: aliasSym.IsRValue);
                SetVariableType(symbol, actualType, inManagedParent);
            }

            if (declarator.Initializer?.Initializer is null)
            {
                var nameText = declarator.Identifier is SimpleName sn ? sn.Name.Value : symbol.Name.Text;
                context.Diagnostics.ReportAliasMustBeInitialized(declarator.Identifier.GetSpan() ?? default, nameText, syntax.GetSource());
            }
        }

        if (declarator.Identifier is TupleName dTupleName)
        {
            if (dTupleName.Elements.Any(e => context.GetScopedSymbolName(e).Last == symbol.Name))
                if (declarator.Initializer?.Initializer is { } initExpr && resolvedDeclarators.Add(declarator))
                {
                    CheckInferredInitializer(initExpr, isInferred);
                    ResolveExpression(initExpr, symbol.EnclosingScope, GetContainingFunction(symbol));
                }
        }
        else if (context.GetScopedSymbolName(declarator.Identifier).Last == symbol.Name)
            if (declarator.Initializer?.Initializer is { } initExpr && resolvedDeclarators.Add(declarator))
            {
                CheckInferredInitializer(initExpr, isInferred);
                ResolveExpression(initExpr, symbol.EnclosingScope, GetContainingFunction(symbol));
            }
    }

    /// <summary>
    /// Resolves the attributes, type, accessor attributes, and accessor bodies of a property symbol.
    /// </summary>
    /// <param name="symbol">The property symbol to resolve.</param>
    private void ResolveProperty(SymbolHandle propHandle, PropertySymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        currentTypeSymbol = symbol.Parent is { } ph ? context.GetSymbol(ph) : null;
        currentTypeHandle = symbol.Parent ?? default;

        var propScope = context.GetSyntaxScope(symbol.Syntax, symbol.EnclosingScope);
        foreach (var gpH in symbol.GenericParameters)
        {
            if (context.GetGenericParameterSymbol(gpH) is { } gp && gp.ParameterKind != GenericParameterKind.Lifetime)
            {
                context.Diagnostics.ReportError("MH0509", $"Property '{symbol.Name.Text}' may only declare lifetime generic parameters, not '{gp.Name.Text}'.", gp.Syntax?.GetSpan() ?? default, source: gp.Syntax?.GetSource());
            }
        }

        List<AttributeListSyntax>? propAttrLists = null;
        List<AttributeListSyntax>? fieldAttrLists = null;
        for (int i = 0; i < symbol.Syntax.Attributes.Count; i++)
        {
            var list = symbol.Syntax.Attributes[i];
            if (list.IsFieldTarget)
                (fieldAttrLists ??= []).Add(list);
            else
                (propAttrLists ??= []).Add(list);
        }

        symbol.Attributes = propAttrLists is null
            ? []
            : ResolveAttributes(propAttrLists, symbol.EnclosingScope);
        symbol.Type = ResolveType(symbol.Syntax.Type, propScope);
        CheckNoAnyGenericParameterInType(symbol.Type, symbol.Syntax.Type, "as a property type");

        if (symbol.SetterValueParameter is { } valParamH && context.GetParameterSymbol(valParamH) is { } valParam)
            valParam.Type = symbol.Type;

        bool hasEmptyAccessor = false;
        bool usesContextualField = false;
        foreach (var accessor in symbol.Syntax.Body.Accessors)
        {
            if (accessor.Body is FunctionEmptyBody)
            {
                hasEmptyAccessor = true;
            }
            else if (AccessorBodyUsesContextualField(accessor.Body))
            {
                usesContextualField = true;
            }
        }

        bool isIntrinsicProp = symbol.IntrinsicSignature is not null || symbol.IntrinsicConstSignature is not null;
        bool isTraitOwner = currentTypeSymbol is TypeSymbol { TypeKind: TypeKind.Trait };
        bool isExtensionOwner = symbol.EnclosingScope.OwnerSymbol?.Kind == SymbolKind.Extension;

        if (!isIntrinsicProp && !isTraitOwner && !isExtensionOwner && (hasEmptyAccessor || usesContextualField) && symbol.Parent is { } ownerH)
        {
            symbol.HasBacking = true;
            if (symbol.BackingField is null)
            {
                var ownerScope = symbol.EnclosingScope;
                var backingSym = context.CreateFieldSymbol(
                    ownerScope,
                    new SymbolPart($"<field:{symbol.Name.Text}>"),
                    ownerH,
                    syntax: null,
                    out var backingHandle);
                backingSym.DirectAccessibility = Accessibility.Private;
                backingSym.ExtensionAccessibility = Accessibility.Private;
                backingSym.Flags = VariableFlags.Private | (symbol.Flags.HasFlag(FunctionFlags.Static) ? VariableFlags.Static : VariableFlags.None);
                backingSym.Type = symbol.Type;
                if (fieldAttrLists is not null)
                {
                    backingSym.Attributes = ResolveAttributes(fieldAttrLists, symbol.EnclosingScope);
                    backingSym.BackingFieldAttributeLists = fieldAttrLists;
                }
                symbol.BackingField = backingHandle;
            }
            else if (fieldAttrLists is not null && context.GetFieldSymbol(symbol.BackingField.Value) is { } existingBacking)
            {
                existingBacking.Attributes = ResolveAttributes(fieldAttrLists, symbol.EnclosingScope);
                existingBacking.BackingFieldAttributeLists = fieldAttrLists;
            }
        }
        else
        {
            symbol.HasBacking = false;
            if (fieldAttrLists is not null)
            {
                foreach (var fieldList in fieldAttrLists)
                {
                    context.Diagnostics.ReportFieldAttributePlacement(
                        fieldList.TargetToken?.Span ?? fieldList.OpenBracket.Span,
                        $"'[field: ...]' can only be applied to a property with a backing field ('{symbol.Name.Text}' has no backing field)",
                        fieldList.GetSource());
                }
            }
        }

        foreach (var accessor in symbol.Syntax.Body.Accessors)
        {
            if (accessor.Body is not FunctionEmptyBody)
                CheckNoUnescapedFieldShadowing(accessor.Body);

            for (int ai = 0; ai < accessor.Attributes.Count; ai++)
            {
                var accList = accessor.Attributes[ai];
                if (accList.IsFieldTarget)
                {
                    context.Diagnostics.ReportFieldAttributePlacement(
                        accList.TargetToken?.Span ?? accList.OpenBracket.Span,
                        "'[field: ...]' must be placed on the property declaration, not on an accessor",
                        accList.GetSource());
                }
            }

            var scope = context.GetSyntaxScope(accessor.Body, symbol.EnclosingScope);
            var attributes = ResolveAttributes(accessor.Attributes, symbol.EnclosingScope);

            if (accessor.Kind is PropertyAccessorKind.Get)
                symbol.GetterAttributes = attributes;
            else
                symbol.SetterAttributes = attributes;

            ResolveBodyOnce(accessor.Body, scope, propHandle);
        }
    }

    /// <summary>Reports an error if a property accessor declares a local variable using unescaped <c>field</c> (requiring <c>@field</c> instead).</summary>
    private void CheckNoUnescapedFieldShadowing(SyntaxNode node)
    {
        if (node is VariableDeclarator vd)
        {
            if (vd.Identifier is SimpleName sn && sn.Name.MatchingKind == MatchingKeywordKind.Field && !sn.Name.IsEscapedIdentifier)
                context.Diagnostics.ReportError("MH2021", "Cannot shadow contextual 'field' inside a property accessor; use '@field' to declare a local variable with that name.", sn.Name.Span, source: sn.Name.Source);
            else if (vd.Identifier is TupleName tn)
            {
                foreach (var elem in tn.Elements)
                {
                    if (elem is SimpleName esn && esn.Name.MatchingKind == MatchingKeywordKind.Field && !esn.Name.IsEscapedIdentifier)
                        context.Diagnostics.ReportError("MH2021", "Cannot shadow contextual 'field' inside a property accessor; use '@field' to declare a local variable with that name.", esn.Name.Span, source: esn.Name.Source);
                }
            }
            if (vd.Initializer?.Initializer is { } initExpr)
                CheckNoUnescapedFieldShadowing(initExpr);
            return;
        }

        // Do not descend into nested function/method declarations (their own scope may use 'field' freely).
        if (node is FunctionDeclaration)
            return;

        foreach (var (_, child) in SyntaxSpan.GetChildren(node))
            CheckNoUnescapedFieldShadowing(child);
    }

    /// <summary>Checks whether a property accessor body references the unescaped contextual <c>field</c> identifier.</summary>
    private static bool AccessorBodyUsesContextualField(SyntaxNode node)
    {
        if (node is IdentifierNameExpression id &&
            id.Identifier.MatchingKind == MatchingKeywordKind.Field &&
            !id.Identifier.IsEscapedIdentifier)
            return true;

        if (node is FunctionDeclaration)
            return false;

        if (node is VariableDeclarator vd)
            return vd.Initializer?.Initializer is { } initExpr && AccessorBodyUsesContextualField(initExpr);

        if (node is MemberAccessExpression ma)
            return AccessorBodyUsesContextualField(ma.Expression);

        foreach (var (_, child) in SyntaxSpan.GetChildren(node))
        {
            if (AccessorBodyUsesContextualField(child))
                return true;
        }

        return false;
    }

    /// <summary>Resolves all statements or the expression body within <paramref name="body"/> at most once.</summary>
    private void ResolveBodyOnce(FunctionBody body, Scope scope, SymbolHandle containingFunction)
    {
        if (!resolvedBodies.Add(body))
            return;

        if (body is FunctionBlockBody block)
            foreach (var local in block.Locals)
                ResolveLocal(local, scope, containingFunction);
        else if (body is FunctionLambdaBody lambda)
            ResolveLocal(lambda.Statement, scope, containingFunction);
    }

    /// <summary>Resolves expressions, label references, or local variable declarations in a local statement.</summary>
    private void ResolveLocal(Local local, Scope scope, SymbolHandle containingFunction)
    {
        switch (local)
        {
            case LocalExpressionStatement statement:
                ResolveExpression(statement.Expression, scope, containingFunction);
                break;
            case LocalReturnStatement statement:
                ResolveExpression(statement.Statement.Expression, scope, containingFunction);
                break;
            case LocalYieldStatement statement:
                if (statement.Expression is not null)
                    ResolveExpression(statement.Expression, scope, containingFunction);
                break;
            case LocalGotoStatement statement:
                ResolveLabelReference(statement, context.GetScopedSymbolPart(statement.Identifier), containingFunction);
                break;
            case LocalVariableDeclarationStatement statement:
                ResolveDeclarationSyntax(statement.Declaration, scope, containingFunction);
                break;
            case LocalConditionalDirectiveStatement condStmt:
                foreach (var br in condStmt.Branches)
                {
                    Scope branchScope = context.GetSyntaxScope(br, scope);
                    foreach (var inner in br.Statements)
                        ResolveLocal(inner, branchScope, containingFunction);
                }
                break;
        }
    }

    /// <summary>Marks <paramref name="isAliasReceiver"/> as <see langword="true"/> and returns <paramref name="referenceType"/>.</summary>
    private static TypeRef MarkAliasReceiver(TypeRef referenceType, out bool isAliasReceiver)
    {
        isAliasReceiver = true;
        return referenceType;
    }

    /// <summary>Reports an invalid unsafe alias receiver diagnostic and returns <see cref="TypeRef.Error"/>.</summary>
    private TypeRef ReportInvalidAliasReceiver(ParameterSymbol symbol)
    {
        if (symbol.Syntax is not null)
        {
            context.Diagnostics.ReportAliasNotAllowedOutsideLocal(
                symbol.Syntax.GetSpan() ?? default,
                "as a receiver parameter; use '&this', 'mut &this', 'this&', 'this mut&', 'this*', or 'this mut*'",
                symbol.Syntax.GetSource());
        }
        return TypeRef.Error;
    }

    /// <summary>Resolves the type, attributes, alias initialization rule, and initializer of a variable declaration syntax node.</summary>
    private void ResolveDeclarationSyntax(VariableDeclaration syntax, Scope scope, SymbolHandle containingFunction)
    {
        var resolvedType = syntax.Type is null
            ? TypeRef.Inferred
            : ResolveType(syntax.Type, scope, allowInference: true, allowAlias: syntax.Declarator.Identifier is not TupleName ? AliasAllowance.All : AliasAllowance.None);
        bool isInferred = resolvedType.IsInferred;

        if (!resolvedVariableAttributes.TryGetValue((syntax, scope), out _))
        {
            foreach (var attribute in syntax.Attributes)
                foreach (var application in attribute.Attributes)
                    ResolveNamed(application.Name, scope, application);
        }

        var declarator = syntax.Declarator;
        if (resolvedType.SpecialType is AliasSemanticType aliasSym)
        {
            if (declarator.Initializer?.Initializer is null)
            {
                var nameText = declarator.Identifier is SimpleName sn ? sn.Name.Value : declarator.Identifier.ToString() ?? "";
                context.Diagnostics.ReportAliasMustBeInitialized(declarator.Identifier.GetSpan() ?? default, nameText, syntax.GetSource());
            }
        }

        if (declarator.Initializer?.Initializer is { } initExpr && resolvedDeclarators.Add(declarator))
        {
            CheckInferredInitializer(initExpr, isInferred);
            ResolveExpression(initExpr, scope, containingFunction);
        }
    }

    /// <summary>Resolves a <c>goto</c> label reference within <paramref name="containingFunction"/> and records unambiguous matches.</summary>
    private void ResolveLabelReference(SyntaxNode syntax, SymbolPart name, SymbolHandle containingFunction)
    {
        SymbolHandle found = default;
        bool hasFound = false;
        int bestRank = -1;
        bool ambiguous = false;

        for (int li = 0; li < context.LabelSymbols.Count; li++)
        {
            var label = context.LabelSymbols[li];
            if (label.ContainingFunction != containingFunction ||
                label.Name.Text != name.Text ||
                !context.SyntaxContexts.TryMatchBinder(label.SyntaxContext, name.SyntaxContext, out int rank))
            {
                continue;
            }

            if (rank > bestRank)
            {
                bestRank = rank;
                found = context.MakeHandle(SymbolKind.Label, li);
                hasFound = true;
                ambiguous = false;
            }
            else if (rank == bestRank)
            {
                ambiguous = true;
            }
        }

        if (hasFound && !ambiguous)
            context.ResolvedTree.AddReference(syntax, found);
    }

    /// <summary>Returns the child scope owned by <paramref name="handle"/>, or falls back to <paramref name="symbol"/>'s enclosing scope.</summary>
    private static Scope GetOwnedScope(SymbolHandle handle, Symbol symbol) =>
        symbol.EnclosingScope.GetChildScope(handle) ?? symbol.EnclosingScope;


    /// <summary>Returns the containing function or method handle for a parameter or local variable symbol.</summary>
    private static SymbolHandle GetContainingFunction(Symbol symbol) => symbol switch
    {
        ParameterSymbol parameter when parameter.ContainingSymbol is { } handle => handle,
        LocalVariableSymbol local when local.Parent is { } handle => handle,
        _ => default
    };

    /// <summary>Populates member handle lists for a top-level product type from its owned scope.</summary>
    private static void PopulateProductMembers(SymbolHandle handle, TypeSymbol symbol)
    {
        if (symbol is ProductTypeSymbol product)
            PopulateProductMembers(product.Fields, product.Properties, product.Methods, product.NestedTypes, GetOwnedScope(handle, product));
    }

    /// <summary>Clears and repopulates field, property, method, and nested type handle lists from <paramref name="scope"/>.</summary>
    private static void PopulateProductMembers(List<SymbolHandle> fields, List<SymbolHandle> properties, List<SymbolHandle> methods, List<SymbolHandle> nestedTypes, Scope scope)
    {
        fields.Clear();
        properties.Clear();
        methods.Clear();
        nestedTypes.Clear();

        foreach (var (handle, symbol) in scope.Symbols)
        {
            switch (symbol.Kind)
            {
                case SymbolKind.Field:
                    fields.Add(handle);
                    break;
                case SymbolKind.Property:
                    properties.Add(handle);
                    break;
                case SymbolKind.Function:
                    methods.Add(handle);
                    break;
                case SymbolKind.Type:
                    nestedTypes.Add(handle);
                    break;
            }
        }
    }

    /// <summary>Clears and repopulates method and nested type handle lists for a sum type from <paramref name="scope"/>.</summary>
    private static void PopulateSumTypeMembers(ISumTypeSymbol sumType, Scope scope)
    {
        sumType.Methods.Clear();
        sumType.NestedTypes.Clear();

        foreach (var (handle, symbol) in scope.Symbols)
        {
            switch (symbol.Kind)
            {
                case SymbolKind.Function:
                    sumType.Methods.Add(handle);
                    break;
                case SymbolKind.Type:
                    sumType.NestedTypes.Add(handle);
                    break;
            }
        }
    }

}
