using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Resolves a binary operator against type conformances (including <c>derived</c>-synthesized conformances)
    /// and generic parameter constraints when direct lexical scopes do not declare a concrete method.
    /// </summary>
    private bool TryResolveBinaryOperatorViaConformances(
        OperatorKind opKind,
        TypeRef lhs,
        TypeRef rhs,
        SyntaxNode syntax,
        out TypeRef resultType)
    {
        resultType = TypeRef.Unresolved;

        if (!context.DiscoveredOperators.TryGetOperators(opKind, out var candidates) || candidates.Count == 0)
            return false;

        if (TryResolveOperatorOperandHandle(lhs, out var concreteLhs, out var specialTypeArgs) is not { } unwrappedH)
            return false;

        if (context.GetGenericParameterSymbol(unwrappedH) is { } gpSym)
            return TryMatchBinaryConstraints(candidates, gpSym.Constraints, concreteLhs, lhs, rhs, syntax, out resultType);

        var confs = new List<InterfaceConformance>();
        context.CollectConformancesForTarget(unwrappedH, confs);
        if (confs.Count > 1)
            confs = confs.OrderBy(c => c.InheritedFromTypeHandle is not null).ToList();

        return TryMatchBinaryConformances(candidates, confs, concreteLhs, specialTypeArgs, lhs, rhs, syntax, out resultType);
    }

    private bool TryMatchBinaryConstraints(
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        IReadOnlyList<TypeRef> constraints,
        TypeRef selfType,
        TypeRef lhs,
        TypeRef rhs,
        SyntaxNode syntax,
        out TypeRef resultType)
    {
        foreach (var candidate in candidates)
        {
            if (context.GetMethodSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 2)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.InterfaceHandle);
            if (ifaceSym is null)
                continue;

            foreach (var constraint in constraints)
            {
                if (constraint.Handle is not { } cH || context.UnwrapAlias(cH) != candidate.InterfaceHandle)
                    continue;

                var typeArgs = BuildInterfaceSubstitutionMap(ifaceSym, constraint);
                if (MatchesBinaryInterfaceSignature(ifaceMethod, typeArgs, selfType, lhs, rhs, out var resolvedRet, out var lhsCast, out var rhsCast))
                {
                    context.ResolvedTree.AddReference(syntax, candidate.MethodHandle);
                    RecordBinaryOperandCasts(syntax, lhsCast, rhsCast);
                    resultType = resolvedRet;
                    return true;
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    private bool TryMatchBinaryConformances(
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        IReadOnlyList<InterfaceConformance> conformances,
        TypeRef operandType,
        Dictionary<SymbolHandle, TypeRef>? specialTypeArgs,
        TypeRef lhs,
        TypeRef rhs,
        SyntaxNode syntax,
        out TypeRef resultType)
    {
        foreach (var candidate in candidates)
        {
            if (context.GetMethodSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 2)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.InterfaceHandle);
            if (ifaceSym is null)
                continue;

            foreach (var conf in conformances)
            {
                if (conf.InterfaceHandle != candidate.InterfaceHandle)
                    continue;

                var instantiatedIfaceType = InstantiateConformanceTypes(conf, operandType, specialTypeArgs, out var selfType);
                var typeArgs = BuildInterfaceSubstitutionMap(ifaceSym, instantiatedIfaceType);
                if (MatchesBinaryInterfaceSignature(ifaceMethod, typeArgs, selfType, lhs, rhs, out var resolvedRet, out var lhsCast, out var rhsCast))
                {
                    var targetMethodHandle = conf.MethodMap.TryGetValue(candidate.MethodHandle, out var mappedH)
                        ? mappedH
                        : candidate.MethodHandle;
                    context.ResolvedTree.AddReference(syntax, targetMethodHandle);
                    RecordBinaryOperandCasts(syntax, lhsCast, rhsCast);
                    resultType = resolvedRet;
                    return true;
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    private Dictionary<SymbolHandle, TypeRef> BuildInterfaceSubstitutionMap(TypeSymbol ifaceSym, TypeRef ifaceType)
    {
        var map = new Dictionary<SymbolHandle, TypeRef>();
        if (ifaceType.SpecialType is GenericSemanticType gst &&
            gst.TypeArguments.Count == ifaceSym.GenericParameters.Count)
        {
            for (int i = 0; i < ifaceSym.GenericParameters.Count; i++)
                map[ifaceSym.GenericParameters[i]] = gst.TypeArguments[i];
        }
        return map;
    }

    private void RecordBinaryOperandCasts(SyntaxNode syntax, MethodSymbol? lhsCast, MethodSymbol? rhsCast)
    {
        if (lhsCast is not null)
        {
            SyntaxNode lhsNode = syntax is BinaryExpression bin ? bin.LeftExpression : syntax is AssignmentExpression assign ? assign.LhsExpression : syntax;
            context.ResolvedTree.AddSecondaryReference(lhsNode, ResolutionContext.GetHandle(lhsCast));
        }

        if (rhsCast is not null)
        {
            SyntaxNode rhsNode = syntax is BinaryExpression bin ? bin.RightExpression : syntax is AssignmentExpression assign ? assign.RhsExpression : syntax;
            context.ResolvedTree.AddSecondaryReference(rhsNode, ResolutionContext.GetHandle(rhsCast));
        }
    }

    private bool MatchesBinaryInterfaceSignature(
        MethodSymbol ifaceMethod,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        TypeRef selfType,
        TypeRef lhs,
        TypeRef rhs,
        out TypeRef returnType,
        out MethodSymbol? lhsCastMethod,
        out MethodSymbol? rhsCastMethod)
    {
        returnType = TypeRef.Unresolved;
        lhsCastMethod = null;
        rhsCastMethod = null;

        var p0Sym = context.GetParameterSymbol(ifaceMethod.Parameters[0]);
        var p0 = p0Sym?.IsReceiver == true
            ? selfType
            : p0Sym?.Type ?? TypeRef.Unresolved;
        var p1 = context.GetParameterSymbol(ifaceMethod.Parameters[1])?.Type ?? TypeRef.Unresolved;
        if (typeArgs.Count > 0)
        {
            if (p0Sym?.IsReceiver != true)
                p0 = p0.Substitute(typeArgs);
            p1 = p1.Substitute(typeArgs);
        }

        if (!IsBinaryOperandCompatible(lhs, p0, out lhsCastMethod) || !IsBinaryOperandCompatible(rhs, p1, out rhsCastMethod))
            return false;

        returnType = typeArgs.Count > 0 ? ifaceMethod.ReturnType.Substitute(typeArgs) : ifaceMethod.ReturnType;
        return true;
    }

    private bool IsBinaryOperandCompatible(TypeRef actual, TypeRef expected, out MethodSymbol? castMethod)
    {
        castMethod = null;
        while (actual.SpecialType is AliasSemanticType al)
            actual = al.TargetType;

        if (actual.Equals(expected) || expected.IsAssignableFrom(actual, context))
            return true;

        return TryResolveImplicitCast(actual, expected, out castMethod);
    }

    /// <summary>
    /// Resolves a unary operator against type conformances (including <c>derived</c>-synthesized conformances)
    /// and generic parameter constraints when direct lexical scopes do not declare a concrete method.
    /// </summary>
    private bool TryResolveUnaryOperatorViaConformances(
        OperatorKind opKind,
        TypeRef operand,
        UnaryExpression unary,
        out TypeRef resultType,
        bool allowImplicitValueReceiver = false)
    {
        resultType = TypeRef.Unresolved;

        if (!context.DiscoveredOperators.TryGetOperators(opKind, out var candidates) || candidates.Count == 0)
            return false;

        if (TryResolveOperatorOperandHandle(operand, out var concreteOperand, out var specialTypeArgs) is not { } unwrappedH)
            return false;

        if (context.GetGenericParameterSymbol(unwrappedH) is { } gpSym)
        {
            if (TryMatchUnaryConstraints(candidates, gpSym.Constraints, operand, unary, out resultType, allowImplicitValueReceiver))
                return true;
            return false;
        }

        var confs = new List<InterfaceConformance>();
        context.CollectConformancesForTarget(unwrappedH, confs);
        if (confs.Count > 1)
            confs = confs.OrderBy(c => c.InheritedFromTypeHandle is not null).ToList();

        if (TryMatchUnaryConformances(candidates, confs, concreteOperand, specialTypeArgs, operand, unary, out resultType, allowImplicitValueReceiver))
            return true;

        return false;
    }

    private bool TryMatchUnaryConstraints(
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        IReadOnlyList<TypeRef> constraints,
        TypeRef operand,
        UnaryExpression unary,
        out TypeRef resultType,
        bool allowImplicitValueReceiver = false)
    {
        var strippedOperand = operand;
        while (strippedOperand.SpecialType is AliasSemanticType al)
            strippedOperand = al.TargetType;
        strippedOperand = TypeRef.UnwrapDyn(strippedOperand);

        foreach (var candidate in candidates)
        {
            if (context.GetMethodSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 1)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.InterfaceHandle);
            if (ifaceSym is null)
                continue;

            foreach (var constraint in constraints)
            {
                if (constraint.Handle is not { } cH)
                    continue;

                var unwrappedCH = context.UnwrapAlias(cH);
                if (unwrappedCH == candidate.InterfaceHandle)
                {
                    var typeArgs = BuildInterfaceSubstitutionMap(ifaceSym, constraint);
                    if (MatchesUnaryInterfaceSignature(ifaceMethod, typeArgs, operand, out var resolvedRet, out var castMethod, allowImplicitValueReceiver, selfType: strippedOperand))
                    {
                        context.ResolvedTree.AddReference(unary, candidate.MethodHandle);
                        if (castMethod is not null)
                            context.ResolvedTree.AddSecondaryReference(unary.Operand, ResolutionContext.GetHandle(castMethod));
                        resultType = resolvedRet;
                        return true;
                    }
                    continue;
                }

                // Support base-type constraints (e.g., where T : ValType / Struct / Enum) inheriting derived operator conformances
                var baseConfs = new List<InterfaceConformance>();
                context.CollectConformancesForTarget(unwrappedCH, baseConfs);
                foreach (var conf in baseConfs.OrderBy(c => c.InheritedFromTypeHandle is not null))
                {
                    if (conf.InterfaceHandle != candidate.InterfaceHandle)
                        continue;

                    var instantiatedIfaceType = conf.InterfaceType;
                    if (constraint.SpecialType is GenericSemanticType cGen &&
                        conf.TargetType.Handle is { } ctH)
                    {
                        var ctGps = GetTypeGenericParameters(context.UnwrapAlias(ctH));
                        if (ctGps.Count == cGen.TypeArguments.Count && ctGps.Count > 0)
                        {
                            var ownerSubst = new Dictionary<SymbolHandle, TypeRef>(ctGps.Count);
                            for (int i = 0; i < ctGps.Count; i++)
                                ownerSubst[ctGps[i]] = cGen.TypeArguments[i];
                            instantiatedIfaceType = instantiatedIfaceType.Substitute(ownerSubst);
                        }
                    }

                    if (conf.DerivedInterfaceTemplate is not null || conf.InheritedFromTypeHandle is not null)
                        instantiatedIfaceType = ReplaceSelfTargetType(instantiatedIfaceType, conf.TargetType, strippedOperand);

                    var typeArgs = BuildInterfaceSubstitutionMap(ifaceSym, instantiatedIfaceType);
                    if (MatchesUnaryInterfaceSignature(ifaceMethod, typeArgs, operand, out var resolvedRet, out var castMethod, allowImplicitValueReceiver, selfType: strippedOperand))
                    {
                        var targetMethodHandle = conf.MethodMap.TryGetValue(candidate.MethodHandle, out var mappedH)
                            ? mappedH
                            : candidate.MethodHandle;
                        context.ResolvedTree.AddReference(unary, targetMethodHandle);
                        if (castMethod is not null)
                            context.ResolvedTree.AddSecondaryReference(unary.Operand, ResolutionContext.GetHandle(castMethod));
                        resultType = resolvedRet;
                        return true;
                    }
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    private bool TryMatchUnaryConformances(
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        IReadOnlyList<InterfaceConformance> conformances,
        TypeRef operandType,
        Dictionary<SymbolHandle, TypeRef>? specialTypeArgs,
        TypeRef operand,
        UnaryExpression unary,
        out TypeRef resultType,
        bool allowImplicitValueReceiver = false)
    {
        foreach (var candidate in candidates)
        {
            if (context.GetMethodSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 1)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.InterfaceHandle);
            if (ifaceSym is null)
                continue;

            foreach (var conf in conformances)
            {
                if (conf.InterfaceHandle != candidate.InterfaceHandle)
                    continue;

                var instantiatedIfaceType = InstantiateConformanceTypes(conf, operandType, specialTypeArgs, out var selfType);
                var typeArgs = BuildInterfaceSubstitutionMap(ifaceSym, instantiatedIfaceType);
                if (MatchesUnaryInterfaceSignature(ifaceMethod, typeArgs, operand, out var resolvedRet, out var castMethod, allowImplicitValueReceiver, selfType))
                {
                    var targetMethodHandle = conf.MethodMap.TryGetValue(candidate.MethodHandle, out var mappedH)
                        ? mappedH
                        : candidate.MethodHandle;
                    context.ResolvedTree.AddReference(unary, targetMethodHandle);
                    if (castMethod is not null)
                        context.ResolvedTree.AddSecondaryReference(unary.Operand, ResolutionContext.GetHandle(castMethod));
                    resultType = resolvedRet;
                    return true;
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    private TypeRef InstantiateConformanceTypes(
        InterfaceConformance conf,
        TypeRef operandType,
        Dictionary<SymbolHandle, TypeRef>? specialTypeArgs,
        out TypeRef selfType)
    {
        var instantiatedIfaceType = conf.InterfaceType;
        selfType = conf.TargetType;

        if (specialTypeArgs is { Count: > 0 })
        {
            instantiatedIfaceType = instantiatedIfaceType.Substitute(specialTypeArgs);
            selfType = selfType.Substitute(specialTypeArgs);
        }
        else if (operandType.SpecialType is GenericSemanticType opGen &&
                 conf.TargetType.Handle is { } ctH)
        {
            var ctGps = GetTypeGenericParameters(context.UnwrapAlias(ctH));
            if (ctGps.Count == opGen.TypeArguments.Count && ctGps.Count > 0)
            {
                var ownerSubst = new Dictionary<SymbolHandle, TypeRef>(ctGps.Count);
                for (int i = 0; i < ctGps.Count; i++)
                    ownerSubst[ctGps[i]] = opGen.TypeArguments[i];
                instantiatedIfaceType = instantiatedIfaceType.Substitute(ownerSubst);
                selfType = selfType.Substitute(ownerSubst);
            }
        }

        if (operandType.Handle is null)
        {
            instantiatedIfaceType = ReplaceSelfTargetType(instantiatedIfaceType, conf.TargetType, operandType);
            selfType = ReplaceSelfTargetType(selfType, conf.TargetType, operandType);
        }

        return instantiatedIfaceType;
    }

    private TypeRef ReplaceSelfTargetType(TypeRef type, TypeRef targetType, TypeRef concreteType)
    {
        var targetH = targetType.Handle is { } th ? context.UnwrapAlias(th) : (SymbolHandle?)null;

        TypeRef Replace(TypeRef current)
        {
            if (current.SpecialType is ReferenceSemanticType r)
                return TypeRef.Reference(Replace(r.ElementType), r.IsMutable);
            if (current.SpecialType is PointerSemanticType p)
                return TypeRef.Pointer(Replace(p.ElementType), p.IsMutable);
            if (current.SpecialType is DynSemanticType d)
                return TypeRef.Dyn(Replace(d.TargetType), d.IsExplicitDyn);
            if (current.SpecialType is AliasSemanticType a)
                return TypeRef.Alias(Replace(a.TargetType), a.IsMutable, a.IsUnsafe);

            if (targetH is not null && current.Handle is { } ch && context.UnwrapAlias(ch) == targetH)
                return concreteType;

            return current.SpecialType switch
            {
                OptionalSemanticType o => TypeRef.Optional(Replace(o.ElementType), current.Handle),
                ArraySemanticType ar => TypeRef.Array(Replace(ar.ElementType), ar.Sizes, current.Handle),
                SliceSemanticType sl => TypeRef.Slice(Replace(sl.ElementType), sl.Dimension, current.Handle),
                TupleSemanticType tup => TypeRef.Tuple(tup.Elements.Select(e => new TupleElement(Replace(e.Type), e.Name)).ToList(), current.Handle),
                FunctionSemanticType fn => fn.IsDelegate
                    ? TypeRef.Delegate(Replace(fn.ReturnType), fn.ParameterTypes.Select(Replace).ToList())
                    : TypeRef.Function(Replace(fn.ReturnType), fn.ParameterTypes.Select(Replace).ToList()),
                GenericSemanticType g => TypeRef.Generic(g.TargetHandle, g.TargetName, g.TypeArguments.Select(Replace).ToList()),
                _ => current
            };
        }

        return Replace(type);
    }

    private bool MatchesUnaryInterfaceSignature(
        MethodSymbol ifaceMethod,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        TypeRef operand,
        out TypeRef returnType,
        out MethodSymbol? castMethod,
        bool allowImplicitValueReceiver = false,
        TypeRef? selfType = null)
    {
        returnType = TypeRef.Unresolved;
        castMethod = null;

        var p0Sym = context.GetParameterSymbol(ifaceMethod.Parameters[0]);
        if (p0Sym?.IsReceiver == true)
        {
            bool requiresMut = p0Sym.ReceiverKind is ReceiverKind.MutAlias or ReceiverKind.MutReference or ReceiverKind.MutPointer or ReceiverKind.MutUnsafeAlias;
            if (requiresMut && !allowImplicitValueReceiver && !IsOperandMutableForReceiver(operand))
                return false;

            if (selfType is { } st && p0Sym.ReceiverKind == ReceiverKind.Value && !allowImplicitValueReceiver &&
                !IsBinaryOperandCompatible(operand, st, out castMethod))
                return false;

            returnType = typeArgs.Count > 0 ? ifaceMethod.ReturnType.Substitute(typeArgs) : ifaceMethod.ReturnType;
            return true;
        }

        var p0 = p0Sym?.Type ?? TypeRef.Unresolved;
        if (typeArgs.Count > 0)
            p0 = p0.Substitute(typeArgs);

        if (!IsBinaryOperandCompatible(operand, p0, out castMethod))
            return false;

        returnType = typeArgs.Count > 0 ? ifaceMethod.ReturnType.Substitute(typeArgs) : ifaceMethod.ReturnType;
        return true;
    }

    private IReadOnlyList<SymbolHandle> GetTypeGenericParameters(SymbolHandle typeHandle) => context.GetSymbol(typeHandle) switch
    {
        TypeSymbol ts => ts.GenericParameters,
        NestedTypeSymbol nts => nts.GenericParameters,
        _ => []
    };
}
