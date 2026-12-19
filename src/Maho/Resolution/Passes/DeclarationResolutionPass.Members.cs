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
    private void ResolveProcMacro(ProcMacroSymbol symbol)
    {
        currentTypeSymbol = symbol.ContainingSymbol is { } ph ? context.GetSymbol(ph) : null;
        var scope = symbol.BodyScope ?? GetOwnedScope(symbol);
        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);

        symbol.ReturnType = symbol.Syntax.ArrowToken is null
            ? TypeRef.EmptyTuple
            : ResolveType(symbol.Syntax.ReturnType, scope, allowInference: false);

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
    private void ResolveFunction(FunctionSymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        currentTypeSymbol = null;

        var scope = GetOwnedScope(symbol);
        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);

        ResolveTypeConstraints(symbol.Syntax.Signature.Constraints, symbol.GenericParameters, scope);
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
            symbol.ReturnType = ResolveType(symbol.Syntax.Signature.ReturnType, scope, allowInference: false);
            CheckNoAnyGenericParameterInType(symbol.ReturnType, symbol.Syntax.Signature.ReturnType, "as a return type");
        }

        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
                ResolveParameter(parameter);
        }

        var elidedFnRet = symbol.ReturnType;
        bool hasExplicitFnLt = symbol.GenericParameters.Any(h => context.GetGenericParameterSymbol(h)?.ParameterKind == GenericParameterKind.Lifetime);
        context.ApplySignatureLifetimeElision(
            symbol.Parameters,
            ref elidedFnRet,
            symbol.Syntax.Signature.Identifier.GetSpan() ?? symbol.Syntax.GetSpan() ?? default,
            symbol.Name.Text,
            symbol.Syntax.GetSource(),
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

        if (symbol.Flags.HasFlag(FunctionFlags.Intrinsic) && symbol.SysContract is { } sysContract)
        {
            ValidateSysIntrinsicSignature(symbol, sysContract);
        }

        if (symbol.Syntax?.Body is not null)
            ResolveBodyOnce(symbol.Syntax.Body, scope, ResolutionContext.GetHandle(symbol));
    }

    /// <summary>
    /// Validates the parameter count, parameter types, and return type of an intrinsic function
    /// against its bound system ABI contract.
    /// </summary>
    /// <param name="symbol">The intrinsic function symbol.</param>
    /// <param name="contract">The bound intrinsic ABI contract.</param>
    private void ValidateSysIntrinsicSignature(FunctionSymbol symbol, KnownIntrinsics.SysIntrinsicContract contract)
    {
        string signature = contract.Signature;

        var span = symbol.Syntax?.Signature.Identifier.GetSpan() ?? default;
        var source = symbol.Syntax?.GetSource();

        if (symbol.Parameters.Count != contract.Parameters.Length)
        {
            context.Diagnostics.ReportIntrinsicAbiMismatch(
                span,
                symbol.Name.Text,
                signature,
                $"expected {contract.Parameters.Length} parameter(s) but found {symbol.Parameters.Count}",
                source);
            return;
        }

        for (int i = 0; i < contract.Parameters.Length; i++)
        {
            var param = context.GetParameterSymbol(symbol.Parameters[i]);
            if (param is null || !MatchesSysTypeShape(param.Type, contract.Parameters[i]))
            {
                context.Diagnostics.ReportIntrinsicAbiMismatch(
                    param?.Syntax?.GetSpan() ?? span,
                    symbol.Name.Text,
                    signature,
                    $"parameter {i + 1} must match ABI type '{DescribeSysTypeShape(contract.Parameters[i])}'",
                    param?.Syntax?.GetSource() ?? source);
            }
        }

        if (!MatchesSysTypeShape(symbol.ReturnType, contract.ReturnType))
        {
            context.Diagnostics.ReportIntrinsicAbiMismatch(
                symbol.Syntax?.Signature.ReturnType?.GetSpan() ?? span,
                symbol.Name.Text,
                signature,
                $"return type must match ABI type '{DescribeSysTypeShape(contract.ReturnType)}'",
                source);
        }
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> matches the expected system intrinsic ABI type shape.
    /// </summary>
    private bool MatchesSysTypeShape(TypeRef type, KnownIntrinsics.SysTypeShape expected)
    {
        if (type.IsError || type.IsUnresolved)
            return false;

        var unwrapped = TypeRef.UnwrapDyn(type.UnwrapAlias(context));

        switch (expected)
        {
            case KnownIntrinsics.SysTypeShape.Never:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.Never);
            case KnownIntrinsics.SysTypeShape.Bool:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.Bool);
            case KnownIntrinsics.SysTypeShape.Int32:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.Int32);
            case KnownIntrinsics.SysTypeShape.Int64:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.Int64);
            case KnownIntrinsics.SysTypeShape.UInt16:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.UInt16);
            case KnownIntrinsics.SysTypeShape.UInt32:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.UInt32);
            case KnownIntrinsics.SysTypeShape.UInt64:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.UInt64);
            case KnownIntrinsics.SysTypeShape.NUInt:
                return HasIntrinsicTypeHandle(unwrapped, KnownIntrinsics.NUInt);
            case KnownIntrinsics.SysTypeShape.UInt32Enum:
                return IsUInt32DiscriminantEnum(unwrapped);
            case KnownIntrinsics.SysTypeShape.StructPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.Struct, isMutable: false);
            case KnownIntrinsics.SysTypeShape.StructMutPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.Struct, isMutable: true);
            case KnownIntrinsics.SysTypeShape.UInt8Ptr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.UInt8, isMutable: false);
            case KnownIntrinsics.SysTypeShape.UInt8MutPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.UInt8, isMutable: true);
            case KnownIntrinsics.SysTypeShape.BoolMutPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.Bool, isMutable: true);
            case KnownIntrinsics.SysTypeShape.Int32MutPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.Int32, isMutable: true);
            case KnownIntrinsics.SysTypeShape.NUIntMutPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.NUInt, isMutable: true);
            case KnownIntrinsics.SysTypeShape.UInt32Ptr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.UInt32, isMutable: false);
            case KnownIntrinsics.SysTypeShape.UInt32MutPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.UInt32, isMutable: true);
            case KnownIntrinsics.SysTypeShape.UInt64MutPtr:
                return IsPointerToIntrinsic(unwrapped, KnownIntrinsics.UInt64, isMutable: true);
            case KnownIntrinsics.SysTypeShape.StructMutPtrMutPtr:
                return unwrapped.SpecialType is PointerSemanticType { IsMutable: true } vmpp &&
                       IsPointerToIntrinsic(vmpp.ElementType, KnownIntrinsics.Struct, isMutable: true);
            case KnownIntrinsics.SysTypeShape.UInt8PtrMutPtr:
                return unwrapped.SpecialType is PointerSemanticType { IsMutable: true } u8pp &&
                       IsPointerToIntrinsic(u8pp.ElementType, KnownIntrinsics.UInt8, isMutable: false);
            case KnownIntrinsics.SysTypeShape.SysFileInfoMutPtr:
                return unwrapped.SpecialType is PointerSemanticType { IsMutable: true } fip && IsSysFileInfoStruct(fip.ElementType);
            case KnownIntrinsics.SysTypeShape.SysSpawnConfigPtr:
                return unwrapped.SpecialType is PointerSemanticType { IsMutable: false } scp && IsSysSpawnConfigStruct(scp.ElementType);
            case KnownIntrinsics.SysTypeShape.SysPollFdMutPtr:
                return unwrapped.SpecialType is PointerSemanticType { IsMutable: true } pfmp && IsSysPollFdStruct(pfmp.ElementType);
            case KnownIntrinsics.SysTypeShape.ThreadEntryFn:
                return IsThreadEntryFunctionType(unwrapped);
            default:
                return false;
        }
    }

    /// <summary>Determines whether <paramref name="type"/> is a pointer with the specified mutability pointing to an intrinsic type.</summary>
    private bool IsPointerToIntrinsic(TypeRef type, string intrinsicName, bool isMutable) =>
        type.SpecialType is PointerSemanticType ptr &&
        ptr.IsMutable == isMutable &&
        HasIntrinsicTypeHandle(ptr.ElementType, intrinsicName);

    /// <summary>Determines whether <paramref name="type"/> matches the <c>Function&lt;Struct mut*, Struct mut*&gt;</c> thread entry signature.</summary>
    private bool IsThreadEntryFunctionType(TypeRef type)
    {
        FunctionSemanticType? fn = type.SpecialType as FunctionSemanticType;
        if (fn is null &&
            type.SpecialType is GenericSemanticType gen &&
            gen.TypeArguments.Count >= 1 &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Function, out var fnH) &&
            context.UnwrapAlias(gen.TargetHandle) == fnH)
        {
            fn = new FunctionSemanticType(gen.TypeArguments[0], gen.TypeArguments.Skip(1).ToList());
        }

        return fn is not null &&
               !fn.IsDelegate &&
               fn.ParameterTypes.Count == 1 &&
               IsPointerToIntrinsic(fn.ParameterTypes[0], KnownIntrinsics.Struct, isMutable: true) &&
               IsPointerToIntrinsic(fn.ReturnType, KnownIntrinsics.Struct, isMutable: true);
    }

    /// <summary>Determines whether <paramref name="type"/> matches the ten-field <c>SysSpawnConfig</c> ABI struct layout.</summary>
    private bool IsSysSpawnConfigStruct(TypeRef type)
    {
        if (type.Handle is not { } h)
            return false;
        var fields = Maho.Resolution.Ownership.OwnershipTypeClassifier.GetAllStructFields(context, context.UnwrapAlias(h));
        if (fields.Count != 10)
            return false;

        bool MatchField(int index, System.Func<TypeRef, bool> predicate) =>
            context.GetFieldSymbol(fields[index]) is { } f && predicate(f.Type);

        return MatchField(0, t => IsPointerToIntrinsic(t, KnownIntrinsics.UInt8, isMutable: false)) &&
               MatchField(1, t => HasIntrinsicTypeHandle(t, KnownIntrinsics.NUInt)) &&
               MatchField(2, t => t.SpecialType is PointerSemanticType { IsMutable: false } p && IsPointerToIntrinsic(p.ElementType, KnownIntrinsics.UInt8, isMutable: false)) &&
               MatchField(3, t => IsPointerToIntrinsic(t, KnownIntrinsics.NUInt, isMutable: false)) &&
               MatchField(4, t => HasIntrinsicTypeHandle(t, KnownIntrinsics.NUInt)) &&
               MatchField(5, t => IsPointerToIntrinsic(t, KnownIntrinsics.UInt8, isMutable: false)) &&
               MatchField(6, t => HasIntrinsicTypeHandle(t, KnownIntrinsics.NUInt)) &&
               MatchField(7, t => HasIntrinsicTypeHandle(t, KnownIntrinsics.NUInt)) &&
               MatchField(8, t => HasIntrinsicTypeHandle(t, KnownIntrinsics.NUInt)) &&
               MatchField(9, t => HasIntrinsicTypeHandle(t, KnownIntrinsics.NUInt));
    }

    /// <summary>Determines whether <paramref name="type"/> matches the three-field <c>SysPollFd</c> ABI struct layout.</summary>
    private bool IsSysPollFdStruct(TypeRef type)
    {
        if (type.Handle is not { } h)
            return false;
        var fields = Maho.Resolution.Ownership.OwnershipTypeClassifier.GetAllStructFields(context, context.UnwrapAlias(h));
        if (fields.Count != 3)
            return false;

        var f0 = context.GetFieldSymbol(fields[0]);
        var f1 = context.GetFieldSymbol(fields[1]);
        var f2 = context.GetFieldSymbol(fields[2]);
        return f0 is not null && f1 is not null && f2 is not null &&
               HasIntrinsicTypeHandle(f0.Type, KnownIntrinsics.NUInt) &&
               HasIntrinsicTypeHandle(f1.Type, KnownIntrinsics.UInt32) &&
               HasIntrinsicTypeHandle(f2.Type, KnownIntrinsics.UInt32);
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

    /// <summary>Determines whether <paramref name="type"/> matches the three-field <c>SysFileInfo</c> struct layout.</summary>
    private bool IsSysFileInfoStruct(TypeRef type)
    {
        if (type.Handle is not { } h)
            return false;
        var fields = Maho.Resolution.Ownership.OwnershipTypeClassifier.GetAllStructFields(context, context.UnwrapAlias(h));
        if (fields.Count != 3)
            return false;

        var f0 = context.GetFieldSymbol(fields[0]);
        var f1 = context.GetFieldSymbol(fields[1]);
        var f2 = context.GetFieldSymbol(fields[2]);
        return f0 is not null && f1 is not null && f2 is not null &&
               HasIntrinsicTypeHandle(f0.Type, KnownIntrinsics.UInt64) &&
               HasIntrinsicTypeHandle(f1.Type, KnownIntrinsics.UInt64) &&
               IsUInt32DiscriminantEnum(f2.Type);
    }

    /// <summary>Returns a human-readable description of a system intrinsic ABI type shape.</summary>
    private static string DescribeSysTypeShape(KnownIntrinsics.SysTypeShape shape) => shape switch
    {
        KnownIntrinsics.SysTypeShape.Never => KnownIntrinsics.Never,
        KnownIntrinsics.SysTypeShape.Bool => KnownIntrinsics.Bool,
        KnownIntrinsics.SysTypeShape.Int32 => KnownIntrinsics.Int32,
        KnownIntrinsics.SysTypeShape.Int64 => KnownIntrinsics.Int64,
        KnownIntrinsics.SysTypeShape.UInt16 => KnownIntrinsics.UInt16,
        KnownIntrinsics.SysTypeShape.UInt32 => KnownIntrinsics.UInt32,
        KnownIntrinsics.SysTypeShape.UInt64 => KnownIntrinsics.UInt64,
        KnownIntrinsics.SysTypeShape.NUInt => KnownIntrinsics.NUInt,
        KnownIntrinsics.SysTypeShape.UInt32Enum => "enum with UInt32",
        KnownIntrinsics.SysTypeShape.StructPtr => "Struct*",
        KnownIntrinsics.SysTypeShape.StructMutPtr => "Struct mut*",
        KnownIntrinsics.SysTypeShape.UInt8Ptr => "UInt8*",
        KnownIntrinsics.SysTypeShape.UInt8MutPtr => "UInt8 mut*",
        KnownIntrinsics.SysTypeShape.BoolMutPtr => "Bool mut*",
        KnownIntrinsics.SysTypeShape.Int32MutPtr => "Int32 mut*",
        KnownIntrinsics.SysTypeShape.NUIntMutPtr => "NUInt mut*",
        KnownIntrinsics.SysTypeShape.UInt32Ptr => "UInt32*",
        KnownIntrinsics.SysTypeShape.UInt32MutPtr => "UInt32 mut*",
        KnownIntrinsics.SysTypeShape.UInt64MutPtr => "UInt64 mut*",
        KnownIntrinsics.SysTypeShape.StructMutPtrMutPtr => "(Struct mut*) mut*",
        KnownIntrinsics.SysTypeShape.UInt8PtrMutPtr => "(UInt8*) mut*",
        KnownIntrinsics.SysTypeShape.SysFileInfoMutPtr => "SysFileInfo mut*",
        KnownIntrinsics.SysTypeShape.SysSpawnConfigPtr => "SysSpawnConfig*",
        KnownIntrinsics.SysTypeShape.SysPollFdMutPtr => "SysPollFd mut*",
        KnownIntrinsics.SysTypeShape.ThreadEntryFn => "Function<Struct mut*, Struct mut*>",
        _ => "unknown"
    };

    /// <summary>
    /// Resolves the signature, explicit return type, parameter types, generic constraints, and body of a type member method.
    /// Handles <see cref="SpecialFunctionKind.Literal"/> by setting return type to the parent struct and requiring a body unless marked with [IntrinsicFunction].
    /// </summary>
    private void ResolveMethod(MethodSymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        currentTypeSymbol = symbol.Parent is { } ph ? context.GetSymbol(ph) : null;

        var scope = GetOwnedScope(symbol);
        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);

        ResolveTypeConstraints(symbol.Syntax.Signature.Constraints, symbol.GenericParameters, scope, symbol.SelfOutlivesLifetimes);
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
            symbol.ReturnType = ResolveType(symbol.Syntax.Signature.ReturnType, scope, allowInference: false);
            CheckNoAnyGenericParameterInType(symbol.ReturnType, symbol.Syntax.Signature.ReturnType, "as a return type");
        }

        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
                ResolveParameter(parameter);
        }

        var elidedMethodRet = symbol.ReturnType;
        bool hasExplicitMethodLt = symbol.GenericParameters.Any(h => context.GetGenericParameterSymbol(h)?.ParameterKind == GenericParameterKind.Lifetime);
        context.ApplySignatureLifetimeElision(
            symbol.Parameters,
            ref elidedMethodRet,
            symbol.Syntax.Signature.Identifier.GetSpan() ?? symbol.Syntax.GetSpan() ?? default,
            symbol.Name.Text,
            symbol.Syntax.GetSource(),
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
            ? TypeRef.Delegate(symbol.ReturnType, fnParamTypes)
            : TypeRef.Function(symbol.ReturnType, fnParamTypes);
        bool isParentTrait = (parentSym as TypeSymbol)?.TypeKind == TypeKind.Trait || (parentSym as NestedTypeSymbol)?.TypeKind == TypeKind.Trait;
        bool isParentIntrinsic = false;
        if (symbol.Parent is { } pHandle)
        {
            foreach (var (_, h) in context.DiscoveredIntrinsics.All)
            {
                if (h == pHandle) { isParentIntrinsic = true; break; }
            }
        }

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
            ResolveBodyOnce(symbol.Syntax.Body, scope, ResolutionContext.GetHandle(symbol));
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
        var (normalizedParamType, isAlias) = ParameterSymbol.NormalizeAliasParameterType(paramType, hasMutModifier);
        symbol.Type = normalizedParamType;
        symbol.IsAlias = isAlias;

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
            MethodSymbol m => m.Parent,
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
                NestedTypeSymbol nts => nts.GenericParameters,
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
            ReceiverKind.UnsafeAlias or ReceiverKind.MutUnsafeAlias => ReportInvalidAliasReceiver(symbol),
            ReceiverKind.Reference => TypeRef.Reference(baseType, isMutable: false, lifetime: recvLifetime),
            ReceiverKind.MutReference => TypeRef.Reference(baseType, isMutable: true, lifetime: recvLifetime),
            ReceiverKind.Pointer => TypeRef.Pointer(baseType, isMutable: false),
            ReceiverKind.MutPointer => TypeRef.Pointer(baseType, isMutable: true),
            ReceiverKind.ManagedReference => TypeRef.ManagedReference(baseType, isMutable: false),
            ReceiverKind.MutManagedReference => TypeRef.ManagedReference(baseType, isMutable: true),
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
            NestedTypeSymbol nts => nts.GenericParameters,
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
        ResolveVariableCore(symbol, syntax, value => symbol.Type = value, value => symbol.Attributes = value, allowInference: true);

    /// <summary>Resolves the type and attributes of a field symbol without type inference.</summary>
    private void ResolveVariable(FieldSymbol symbol, VariableDeclaration? syntax)
    {
        bool inManagedParent = symbol.Parent is { } ph && DeclarationResolutionPass.IsManagedHandle(context, ph);
        ResolveVariableCore(
            symbol,
            syntax,
            value => symbol.Type = inManagedParent ? NormalizeManagedFieldLifetimes(value) : value,
            value => symbol.Attributes = value,
            allowInference: false);
    }

    private static TypeRef NormalizeManagedFieldLifetimes(TypeRef type) => type.SpecialType switch
    {
        ReferenceSemanticType r when r.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred =>
            TypeRef.Reference(NormalizeManagedFieldLifetimes(r.ElementType), r.IsMutable, LifetimeRef.Static),
        ReferenceSemanticType r =>
            TypeRef.Reference(NormalizeManagedFieldLifetimes(r.ElementType), r.IsMutable, r.Lifetime),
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
        ResolveVariableCore(symbol, syntax, value => symbol.Type = value, value => symbol.Attributes = value, allowInference: true);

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

    /// <summary>
    /// Shared variable resolution helper that resolves attributes, declared or destructured types,
    /// alias initialization constraints, and initializer expressions.
    /// </summary>
    private void ResolveVariableCore(Symbol symbol, VariableDeclaration? syntax, Action<TypeRef> setType, Action<List<SymbolHandle>> setAttributes, bool allowInference = false)
    {
        if (syntax is null)
            return;

        currentTypeSymbol = (symbol as FieldSymbol)?.Parent is { } ph ? context.GetSymbol(ph) : null;

        if (!resolvedVariableAttributes.TryGetValue((syntax, symbol.EnclosingScope), out var attributeHandles))
        {
            attributeHandles = ResolveAttributes(syntax.Attributes, symbol.EnclosingScope);
            resolvedVariableAttributes[(syntax, symbol.EnclosingScope)] = attributeHandles;
        }
        setAttributes(attributeHandles);

        bool isUntagged = syntax.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Untagged) ||
                          (symbol is FieldSymbol fs && fs.Flags.HasFlag(VariableFlags.Untagged)) ||
                          (symbol is LocalVariableSymbol ls && ls.Flags.HasFlag(VariableFlags.Untagged)) ||
                          (symbol is GlobalVariableSymbol gs && gs.Flags.HasFlag(VariableFlags.Untagged));

        TypeRef? resolvedType = null;
        bool isTupleDestructuring = syntax.Declarator.Identifier is TupleName;
        if (isTupleDestructuring && syntax.Declarator.Identifier is TupleName tupleDeclarator && syntax.Type is TupleType tupleType)
        {
            var matchedElement = tupleType.Elements.FirstOrDefault(e => e.Name != null && context.GetScopedSymbolName(new SimpleName(e.Name)).Last == symbol.Name);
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
                resolvedType = ResolveType(matchedElement.Type, symbol.EnclosingScope, allowInference: false, isUntaggedContext: isUntagged);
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
            actualType = ResolveType(syntax.Type, symbol.EnclosingScope, allowInference: allowInference, isUntaggedContext: isUntagged, allowAlias: allowLocalAlias);
            CheckNoAnyGenericParameterInType(
                actualType,
                syntax.Type,
                symbol is FieldSymbol ? "as a field type" : "as a variable type");
        }
        if (isUntagged)
            actualType = TypeRef.Untagged(actualType);
        setType(actualType);

        bool isInferred = actualType.IsInferred;

        var declarator = syntax.Declarator;
        if (actualType.SpecialType is AliasSemanticType aliasSym)
        {
            if (syntax.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Mut))
            {
                actualType = TypeRef.Alias(aliasSym.TargetType, isMutable: true, lifetime: aliasSym.Lifetime, isUnsafe: aliasSym.IsUnsafe);
                setType(actualType);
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
    private void ResolveProperty(PropertySymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        currentTypeSymbol = symbol.Parent is { } ph ? context.GetSymbol(ph) : null;

        symbol.Attributes = ResolveAttributes(symbol.Syntax.Attributes, symbol.EnclosingScope);
        symbol.Type = ResolveType(symbol.Syntax.Type, symbol.EnclosingScope);
        CheckNoAnyGenericParameterInType(symbol.Type, symbol.Syntax.Type, "as a property type");

        foreach (var accessor in symbol.Syntax.Body.Accessors)
        {
            var scope = context.GetSyntaxScope(accessor.Body, symbol.EnclosingScope);
            var attributes = ResolveAttributes(accessor.Attributes, symbol.EnclosingScope);

            if (accessor.Kind is PropertyAccessorKind.Get)
                symbol.GetterAttributes = attributes;
            else
                symbol.SetterAttributes = attributes;

            ResolveBodyOnce(accessor.Body, scope, ResolutionContext.GetHandle(symbol));
        }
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
        LabelSymbol? found = null;
        int bestRank = -1;
        bool ambiguous = false;

        foreach (var label in context.LabelSymbols)
        {
            if (label.ContainingFunction != containingFunction ||
                label.Name.Text != name.Text ||
                !context.SyntaxContexts.TryMatchBinder(label.SyntaxContext, name.SyntaxContext, out int rank))
            {
                continue;
            }

            if (rank > bestRank)
            {
                bestRank = rank;
                found = label;
                ambiguous = false;
            }
            else if (rank == bestRank)
            {
                ambiguous = true;
            }
        }

        if (found is not null && !ambiguous)
            context.ResolvedTree.AddReference(syntax, ResolutionContext.GetHandle(found));
    }

    /// <summary>Returns the child scope owned by <paramref name="symbol"/>, or falls back to its enclosing scope.</summary>
    private static Scope GetOwnedScope(Symbol symbol) =>
        symbol.EnclosingScope.GetChildScope(ResolutionContext.GetHandle(symbol)) ?? symbol.EnclosingScope;


    /// <summary>Returns the containing function or method handle for a parameter or local variable symbol.</summary>
    private static SymbolHandle GetContainingFunction(Symbol symbol) => symbol switch
    {
        ParameterSymbol parameter when parameter.ContainingSymbol is { } handle => handle,
        LocalVariableSymbol local when local.Parent is { } handle => handle,
        _ => default
    };

    /// <summary>Populates member handle lists for a top-level product type from its owned scope.</summary>
    private static void PopulateProductMembers(TypeSymbol symbol)
    {
        if (symbol is ProductTypeSymbol product)
            PopulateProductMembers(product.Fields, product.Properties, product.Methods, product.NestedTypes, GetOwnedScope(product));
    }

    /// <summary>Populates member handle lists for a nested or local product type from its owned scope.</summary>
    private static void PopulateProductMembers(NestedTypeSymbol symbol)
    {
        if (symbol is MemberProductTypeSymbol member)
            PopulateProductMembers(member.Fields, member.Properties, member.Methods, member.NestedTypes, GetOwnedScope(member));
        else if (symbol is LocalProductTypeSymbol local)
            PopulateProductMembers(local.Fields, local.Properties, local.Methods, local.NestedTypes, GetOwnedScope(local));
    }

    /// <summary>Clears and repopulates field, property, method, and nested type handle lists from <paramref name="scope"/>.</summary>
    private static void PopulateProductMembers(List<SymbolHandle> fields, List<SymbolHandle> properties, List<SymbolHandle> methods, List<SymbolHandle> nestedTypes, Scope scope)
    {
        fields.Clear();
        properties.Clear();
        methods.Clear();
        nestedTypes.Clear();

        foreach (var symbol in scope.Symbols.Values)
        {
            var handle = ResolutionContext.GetHandle(symbol);

            switch (symbol.Kind)
            {
                case SymbolKind.Field:
                    fields.Add(handle);
                    break;
                case SymbolKind.Property:
                    properties.Add(handle);
                    break;
                case SymbolKind.Method:
                    methods.Add(handle);
                    break;
                case SymbolKind.NestedType:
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

        foreach (var symbol in scope.Symbols.Values)
        {
            var handle = ResolutionContext.GetHandle(symbol);

            switch (symbol.Kind)
            {
                case SymbolKind.Method:
                    sumType.Methods.Add(handle);
                    break;
                case SymbolKind.NestedType:
                    sumType.NestedTypes.Add(handle);
                    break;
            }
        }
    }

}
