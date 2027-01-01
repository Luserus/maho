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
        out SymbolHandle matchedMethodHandle,
        out SymbolHandle lhsCastHandle,
        out SymbolHandle rhsCastHandle,
        out TypeRef resultType)
    {
        matchedMethodHandle = default;
        lhsCastHandle = default;
        rhsCastHandle = default;
        resultType = TypeRef.Unresolved;

        if (!TryGetOperatorsForType(opKind, lhs, out var candidates) || candidates.Count == 0)
            return false;

        if (TryResolveOperatorOperandHandle(lhs, out var concreteLhs, out var specialTypeArgs) is not { } unwrappedH)
            return false;

        if (context.GetGenericParameterSymbol(unwrappedH) is { } gpSym)
            return TryMatchBinaryConstraints(candidates, gpSym.Constraints, concreteLhs, lhs, rhs, syntax, out matchedMethodHandle, out lhsCastHandle, out rhsCastHandle, out resultType);

        var confs = new List<TraitConformance>();
        context.CollectConformancesForTarget(unwrappedH, confs);
        SortInheritedConformancesLast(confs);

        return TryMatchBinaryConformances(candidates, confs, concreteLhs, specialTypeArgs, lhs, rhs, syntax, out matchedMethodHandle, out lhsCastHandle, out rhsCastHandle, out resultType);
    }

    /// <summary>Stably moves inherited conformances after direct conformances without allocating.</summary>
    private static void SortInheritedConformancesLast(List<TraitConformance> confs)
    {
        if (confs.Count <= 1)
            return;

        bool seenInherited = false;
        bool needsSort = false;
        for (int i = 0; i < confs.Count; i++)
        {
            if (confs[i].InheritedFromTypeHandle is not null)
                seenInherited = true;
            else if (seenInherited)
            {
                needsSort = true;
                break;
            }
        }
        if (!needsSort)
            return;

        int write = 0;
        for (int i = 0; i < confs.Count; i++)
        {
            if (confs[i].InheritedFromTypeHandle is null)
            {
                var tmp = confs[i];
                for (int k = i; k > write; k--)
                    confs[k] = confs[k - 1];
                confs[write++] = tmp;
            }
        }
    }

    /// <summary>
    /// Matches a binary operator against a generic parameter's declared <paramref name="constraints"/> and records the trait method reference.
    /// </summary>
    /// <param name="candidates">Discovered operator method descriptors for the binary operator kind.</param>
    /// <param name="constraints">The generic parameter's constraint types.</param>
    /// <param name="selfType">The concrete <c>this</c> type of the generic parameter.</param>
    /// <param name="lhs">The left operand type.</param>
    /// <param name="rhs">The right operand type.</param>
    /// <param name="syntax">The syntax node at which to record resolved references.</param>
    /// <param name="resultType">Receives the instantiated operator return type if matched.</param>
    /// <returns><see langword="true"/> if a matching constraint operator was found; otherwise <see langword="false"/>.</returns>
    /// <summary>
    /// Expands generic parameter constraints transitively across trait <c>BaseTypes</c>, substituting <c>self</c> with <paramref name="selfType"/>.
    /// </summary>
    private List<TypeRef> ExpandTraitConstraints(IReadOnlyList<TypeRef> constraints, TypeRef selfType)
    {
        var result = new List<TypeRef>(constraints.Count);
        var queue = new Queue<TypeRef>();
        var visited = new HashSet<TypeRef>();

        for (int i = 0; i < constraints.Count; i++)
        {
            if (visited.Add(constraints[i]))
                queue.Enqueue(constraints[i]);
        }

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            result.Add(cur);

            if (cur.Handle is not { } ch)
                continue;
            var uCh = context.UnwrapAlias(ch);
            if (context.GetTypeSymbol(uCh) is not { TypeKind: TypeKind.Trait } traitSym)
                continue;

            var traitSubs = BuildTraitSubstitutionMap(traitSym, cur);
            foreach (var baseRef in traitSym.BaseTypes)
            {
                var expanded = SubstituteConstraintType(baseRef, traitSubs, selfType);
                if (visited.Add(expanded))
                    queue.Enqueue(expanded);
            }
        }

        return result;
    }

    private TypeRef SubstituteConstraintType(TypeRef type, IReadOnlyDictionary<SymbolHandle, TypeRef> subs, TypeRef selfType)
    {
        if (type.SpecialType is SelfSemanticType)
            return selfType;
        if (type.Handle is { Kind: SymbolKind.GenericParameter } gpH && subs.TryGetValue(gpH, out var mapped))
            return mapped;
        if (type.SpecialType is GenericSemanticType gen)
        {
            var newArgs = new List<TypeRef>(gen.TypeArguments.Count);
            bool changed = false;
            foreach (var a in gen.TypeArguments)
            {
                var sa = SubstituteConstraintType(a, subs, selfType);
                if (!sa.Equals(a))
                    changed = true;
                newArgs.Add(sa);
            }
            return changed ? TypeRef.Generic(gen.TargetHandle, gen.TargetName, newArgs) : type;
        }
        return type;
    }

    private bool TryMatchBinaryConstraints(
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        IReadOnlyList<TypeRef> constraints,
        TypeRef selfType,
        TypeRef lhs,
        TypeRef rhs,
        SyntaxNode syntax,
        out SymbolHandle matchedMethodHandle,
        out SymbolHandle lhsCastHandle,
        out SymbolHandle rhsCastHandle,
        out TypeRef resultType)
    {
        matchedMethodHandle = default;
        lhsCastHandle = default;
        rhsCastHandle = default;
        var expandedConstraints = ExpandTraitConstraints(constraints, selfType);
        foreach (var candidate in candidates)
        {
            if (context.GetFunctionSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 2)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            foreach (var constraint in expandedConstraints)
            {
                if (constraint.Handle is not { } cH || context.UnwrapAlias(cH) != candidate.TraitHandle)
                    continue;

                var typeArgs = BuildTraitSubstitutionMap(ifaceSym, constraint);
                if (MatchesBinaryTraitSignature(ifaceMethod, typeArgs, selfType, lhs, rhs, out var resolvedRet, out var lhsCastH, out var lhsCast, out var rhsCastH, out var rhsCast))
                {
                    matchedMethodHandle = candidate.MethodHandle;
                    lhsCastHandle = lhsCast is not null ? (lhsCastH != default ? lhsCastH : FindHandle(lhsCast)) : default;
                    rhsCastHandle = rhsCast is not null ? (rhsCastH != default ? rhsCastH : FindHandle(rhsCast)) : default;
                    context.ResolvedTree.AddReference(syntax, matchedMethodHandle);
                    RecordBinaryOperandCastHandles(syntax, lhsCastHandle, rhsCastHandle);
                    resultType = resolvedRet;
                    return true;
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    /// <summary>
    /// Matches a binary operator against registered <paramref name="conformances"/> on the operand type, recording the target implementation method and any operand casts.
    /// </summary>
    /// <param name="candidates">Discovered operator method descriptors for the binary operator kind.</param>
    /// <param name="conformances">Collected trait conformances for the operand type.</param>
    /// <param name="operandType">The unwrapped concrete operand type.</param>
    /// <param name="specialTypeArgs">Optional generic arguments extracted from structural special types.</param>
    /// <param name="lhs">The left operand type.</param>
    /// <param name="rhs">The right operand type.</param>
    /// <param name="syntax">The syntax node at which to record resolved references.</param>
    /// <param name="resultType">Receives the instantiated operator return type if matched.</param>
    /// <returns><see langword="true"/> if a matching conformance operator was found; otherwise <see langword="false"/>.</returns>
    private bool TryMatchBinaryConformances(
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        IReadOnlyList<TraitConformance> conformances,
        TypeRef operandType,
        Dictionary<SymbolHandle, TypeRef>? specialTypeArgs,
        TypeRef lhs,
        TypeRef rhs,
        SyntaxNode syntax,
        out SymbolHandle matchedMethodHandle,
        out SymbolHandle lhsCastHandle,
        out SymbolHandle rhsCastHandle,
        out TypeRef resultType)
    {
        matchedMethodHandle = default;
        lhsCastHandle = default;
        rhsCastHandle = default;
        foreach (var candidate in candidates)
        {
            if (context.GetFunctionSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 2)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            foreach (var conf in conformances)
            {
                if (conf.TraitHandle != candidate.TraitHandle)
                    continue;

                var instantiatedIfaceType = InstantiateConformanceTypes(conf, operandType, specialTypeArgs, out var selfType);
                var typeArgs = BuildTraitSubstitutionMap(ifaceSym, instantiatedIfaceType);
                if (MatchesBinaryTraitSignature(ifaceMethod, typeArgs, selfType, lhs, rhs, out var resolvedRet, out var lhsCastH, out var lhsCast, out var rhsCastH, out var rhsCast))
                {
                    var targetMethodHandle = conf.MethodMap.TryGetValue(candidate.MethodHandle, out var mappedH)
                        ? mappedH
                        : candidate.MethodHandle;
                    matchedMethodHandle = targetMethodHandle;
                    lhsCastHandle = lhsCast is not null ? (lhsCastH != default ? lhsCastH : FindHandle(lhsCast)) : default;
                    rhsCastHandle = rhsCast is not null ? (rhsCastH != default ? rhsCastH : FindHandle(rhsCast)) : default;
                    context.ResolvedTree.AddReference(syntax, targetMethodHandle);
                    RecordBinaryOperandCastHandles(syntax, lhsCastHandle, rhsCastHandle);
                    resultType = resolvedRet;
                    return true;
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    /// <summary>Builds a mapping from <paramref name="ifaceSym"/>'s generic parameters to the type arguments of <paramref name="ifaceType"/>.</summary>
    private Dictionary<SymbolHandle, TypeRef> BuildTraitSubstitutionMap(TypeSymbol ifaceSym, TypeRef ifaceType)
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

    /// <summary>Records any implicit cast method handles required for the left and right operands of a binary or assignment node as secondary references.</summary>
    private void RecordBinaryOperandCastHandles(SyntaxNode syntax, SymbolHandle lhsCastHandle, SymbolHandle rhsCastHandle)
    {
        if (lhsCastHandle != default)
        {
            SyntaxNode lhsNode = syntax is BinaryExpression bin ? bin.LeftExpression : syntax is AssignmentExpression assign ? assign.LhsExpression : syntax;
            context.ResolvedTree.AddSecondaryReference(lhsNode, lhsCastHandle);
        }

        if (rhsCastHandle != default)
        {
            SyntaxNode rhsNode = syntax is BinaryExpression bin ? bin.RightExpression : syntax is AssignmentExpression assign ? assign.RhsExpression : syntax;
            context.ResolvedTree.AddSecondaryReference(rhsNode, rhsCastHandle);
        }
    }

    private bool MatchesBinaryTraitSignature(
        FunctionSymbol ifaceMethod,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        TypeRef selfType,
        TypeRef lhs,
        TypeRef rhs,
        out TypeRef returnType,
        out SymbolHandle lhsCastHandle,
        out FunctionSymbol? lhsCastMethod,
        out SymbolHandle rhsCastHandle,
        out FunctionSymbol? rhsCastMethod)
    {
        returnType = TypeRef.Unresolved;
        lhsCastHandle = default;
        lhsCastMethod = null;
        rhsCastHandle = default;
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

        if (!IsBinaryOperandCompatible(lhs, p0, out lhsCastHandle, out lhsCastMethod) ||
            !IsBinaryOperandCompatible(rhs, p1, out rhsCastHandle, out rhsCastMethod))
            return false;

        returnType = typeArgs.Count > 0 ? ifaceMethod.ReturnType.Substitute(typeArgs) : ifaceMethod.ReturnType;
        return true;
    }

    /// <summary>Checks whether <paramref name="actual"/> (unwrapping aliases) is assignable to <paramref name="expected"/> or implicitly convertible via <paramref name="castMethod"/>.</summary>
    private bool IsBinaryOperandCompatible(TypeRef actual, TypeRef expected, out SymbolHandle castMethodHandle, out FunctionSymbol? castMethod)
    {
        castMethodHandle = default;
        castMethod = null;
        while (actual.SpecialType is AliasSemanticType al)
            actual = al.TargetType;

        if (actual.Equals(expected) || expected.IsAssignableFrom(actual, context))
            return true;

        return TryResolveImplicitCast(actual, expected, out castMethodHandle, out castMethod);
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

        if (!TryGetOperatorsForType(opKind, operand, out var candidates) || candidates.Count == 0)
            return false;

        if (TryResolveOperatorOperandHandle(operand, out var concreteOperand, out var specialTypeArgs) is not { } unwrappedH)
            return false;

        if (context.GetGenericParameterSymbol(unwrappedH) is { } gpSym)
        {
            if (TryMatchUnaryConstraints(candidates, gpSym.Constraints, operand, unary, out resultType, allowImplicitValueReceiver))
                return true;
            return false;
        }

        var confs = new List<TraitConformance>();
        context.CollectConformancesForTarget(unwrappedH, confs);
        SortInheritedConformancesLast(confs);

        if (TryMatchUnaryConformances(candidates, confs, concreteOperand, specialTypeArgs, operand, unary, out resultType, allowImplicitValueReceiver))
            return true;

        return false;
    }

    /// <summary>
    /// Matches a unary operator against a generic parameter's declared <paramref name="constraints"/> and any conformances inherited from base-type constraints.
    /// </summary>
    /// <param name="candidates">Discovered operator method descriptors for the unary operator kind.</param>
    /// <param name="constraints">The generic parameter's constraint types.</param>
    /// <param name="operand">The unary operand type.</param>
    /// <param name="unary">The unary expression syntax node.</param>
    /// <param name="resultType">Receives the instantiated operator return type if matched.</param>
    /// <param name="allowImplicitValueReceiver">Whether mutable-receiver checks may be bypassed (e.g. for address-of).</param>
    /// <returns><see langword="true"/> if a matching constraint operator was found; otherwise <see langword="false"/>.</returns>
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

        var expandedConstraints = ExpandTraitConstraints(constraints, strippedOperand);
        foreach (var candidate in candidates)
        {
            if (context.GetFunctionSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 1)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            foreach (var constraint in expandedConstraints)
            {
                if (constraint.Handle is not { } cH)
                    continue;

                var unwrappedCH = context.UnwrapAlias(cH);
                if (unwrappedCH == candidate.TraitHandle)
                {
                    var typeArgs = BuildTraitSubstitutionMap(ifaceSym, constraint);
                    if (MatchesUnaryTraitSignature(ifaceMethod, typeArgs, operand, out var resolvedRet, out var castMethod, allowImplicitValueReceiver, selfType: strippedOperand))
                    {
                        context.ResolvedTree.AddReference(unary, candidate.MethodHandle);
                        if (castMethod is not null)
                            context.ResolvedTree.AddSecondaryReference(unary.Operand, FindHandle(castMethod));
                        resultType = resolvedRet;
                        return true;
                    }
                    continue;
                }

                // Support base-type constraints (e.g., where T : ValType / Struct / Enum) inheriting derived operator conformances
                var baseConfs = new List<TraitConformance>();
                context.CollectConformancesForTarget(unwrappedCH, baseConfs);
                foreach (var conf in baseConfs.OrderBy(c => c.InheritedFromTypeHandle is not null))
                {
                    if (conf.TraitHandle != candidate.TraitHandle)
                        continue;

                    var instantiatedIfaceType = conf.TraitType;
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

                    if (conf.DerivedTraitTemplate is not null || conf.InheritedFromTypeHandle is not null)
                        instantiatedIfaceType = ReplaceSelfTargetType(instantiatedIfaceType, conf.TargetType, strippedOperand);

                    var typeArgs = BuildTraitSubstitutionMap(ifaceSym, instantiatedIfaceType);
                    if (MatchesUnaryTraitSignature(ifaceMethod, typeArgs, operand, out var resolvedRet, out var castMethod, allowImplicitValueReceiver, selfType: strippedOperand))
                    {
                        var targetMethodHandle = conf.MethodMap.TryGetValue(candidate.MethodHandle, out var mappedH)
                            ? mappedH
                            : candidate.MethodHandle;
                        context.ResolvedTree.AddReference(unary, targetMethodHandle);
                        if (castMethod is not null)
                            context.ResolvedTree.AddSecondaryReference(unary.Operand, FindHandle(castMethod));
                        resultType = resolvedRet;
                        return true;
                    }
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    /// <summary>
    /// Matches a unary operator against registered <paramref name="conformances"/> on the operand type, recording the target implementation method and any operand cast.
    /// </summary>
    /// <param name="candidates">Discovered operator method descriptors for the unary operator kind.</param>
    /// <param name="conformances">Collected trait conformances for the operand type.</param>
    /// <param name="operandType">The unwrapped concrete operand type.</param>
    /// <param name="specialTypeArgs">Optional generic arguments extracted from structural special types.</param>
    /// <param name="operand">The original unary operand type.</param>
    /// <param name="unary">The unary expression syntax node.</param>
    /// <param name="resultType">Receives the instantiated operator return type if matched.</param>
    /// <param name="allowImplicitValueReceiver">Whether mutable-receiver checks may be bypassed.</param>
    /// <returns><see langword="true"/> if a matching conformance operator was found; otherwise <see langword="false"/>.</returns>
    private bool TryMatchUnaryConformances(
        IReadOnlyList<DiscoveredOperatorMethod> candidates,
        IReadOnlyList<TraitConformance> conformances,
        TypeRef operandType,
        Dictionary<SymbolHandle, TypeRef>? specialTypeArgs,
        TypeRef operand,
        UnaryExpression unary,
        out TypeRef resultType,
        bool allowImplicitValueReceiver = false)
    {
        foreach (var candidate in candidates)
        {
            if (context.GetFunctionSymbol(candidate.MethodHandle) is not { } ifaceMethod ||
                ifaceMethod.Parameters.Count != 1)
                continue;

            var ifaceSym = context.GetTypeSymbol(candidate.TraitHandle);
            if (ifaceSym is null)
                continue;

            foreach (var conf in conformances)
            {
                if (conf.TraitHandle != candidate.TraitHandle)
                    continue;

                var instantiatedIfaceType = InstantiateConformanceTypes(conf, operandType, specialTypeArgs, out var selfType);
                var typeArgs = BuildTraitSubstitutionMap(ifaceSym, instantiatedIfaceType);
                if (MatchesUnaryTraitSignature(ifaceMethod, typeArgs, operand, out var resolvedRet, out var castMethod, allowImplicitValueReceiver, selfType))
                {
                    var targetMethodHandle = conf.MethodMap.TryGetValue(candidate.MethodHandle, out var mappedH)
                        ? mappedH
                        : candidate.MethodHandle;
                    context.ResolvedTree.AddReference(unary, targetMethodHandle);
                    if (castMethod is not null)
                        context.ResolvedTree.AddSecondaryReference(unary.Operand, FindHandle(castMethod));
                    resultType = resolvedRet;
                    return true;
                }
            }
        }

        resultType = TypeRef.Unresolved;
        return false;
    }

    /// <summary>
    /// Instantiates a conformance's trait type and target <paramref name="selfType"/> with generic arguments derived from <paramref name="operandType"/>.
    /// </summary>
    /// <param name="conf">The trait conformance record.</param>
    /// <param name="operandType">The concrete operand type.</param>
    /// <param name="specialTypeArgs">Optional generic arguments extracted from structural special types.</param>
    /// <param name="selfType">Receives the instantiated concrete target type.</param>
    /// <returns>The instantiated trait <see cref="TypeRef"/>.</returns>
    private TypeRef InstantiateConformanceTypes(
        TraitConformance conf,
        TypeRef operandType,
        Dictionary<SymbolHandle, TypeRef>? specialTypeArgs,
        out TypeRef selfType)
    {
        var instantiatedIfaceType = conf.TraitType;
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

    /// <summary>Recursively replaces occurrences of <paramref name="targetType"/> within <paramref name="type"/> with <paramref name="concreteType"/>.</summary>
    private TypeRef ReplaceSelfTargetType(TypeRef type, TypeRef targetType, TypeRef concreteType)
    {
        var targetH = targetType.Handle is { } th ? context.UnwrapAlias(th) : (SymbolHandle?)null;

        TypeRef Replace(TypeRef current)
        {
            if (current.SpecialType is ReferenceSemanticType r)
                return TypeRef.Reference(Replace(r.ElementType), r.IsMutable, lifetime: r.Lifetime, isOut: r.IsOut);
            if (current.SpecialType is PointerSemanticType p)
                return TypeRef.Pointer(Replace(p.ElementType), p.IsMutable);
            if (current.SpecialType is DynSemanticType d)
                return d.ComposedTypes.Count > 0 || d.NegativeBounds.Count > 0 || d.AssociatedBindings.Count > 0
                    ? TypeRef.Dyn(
                        Replace(d.TargetType),
                        d.ComposedTypes.Select(Replace).ToList(),
                        d.NegativeBounds.Select(Replace).ToList(),
                        d.AssociatedBindings.Select(b => new AssociatedTypeBinding(b.Name, Replace(b.Type))).ToList(),
                        d.IsExplicitDyn)
                    : TypeRef.Dyn(Replace(d.TargetType), d.IsExplicitDyn);
            if (current.SpecialType is AliasSemanticType a)
                return TypeRef.Alias(Replace(a.TargetType), a.IsMutable, lifetime: a.Lifetime, isUnsafe: a.IsUnsafe, isRValue: a.IsRValue, isOut: a.IsOut);

            if (targetH is not null && current.Handle is { } ch && context.UnwrapAlias(ch) == targetH)
                return concreteType;

            return current.SpecialType switch
            {
                OptionalSemanticType o => TypeRef.Optional(Replace(o.ElementType), current.Handle),
                ArraySemanticType ar => TypeRef.Array(Replace(ar.ElementType), ar.Sizes, current.Handle),
                SliceSemanticType sl => TypeRef.Slice(Replace(sl.ElementType), sl.Dimension, current.Handle),
                TupleSemanticType tup => TypeRef.Tuple(tup.Elements.Select(e => new TupleElement(Replace(e.Type), e.Name)).ToList(), current.Handle),
                FunctionSemanticType fn => fn.IsMethod
                    ? TypeRef.Method(Replace(fn.ReturnType), fn.ParameterTypes.Select(Replace).ToList())
                    : TypeRef.Function(Replace(fn.ReturnType), fn.ParameterTypes.Select(Replace).ToList()),
                GenericSemanticType g => TypeRef.Generic(g.TargetHandle, g.TargetName, g.TypeArguments.Select(Replace).ToList()),
                _ => current
            };
        }

        return Replace(type);
    }

    /// <summary>
    /// Checks whether a unary trait operator method accepts <paramref name="operand"/> (respecting receiver mutability or parameter compatibility)
    /// and computes its substituted <paramref name="returnType"/>.
    /// </summary>
    /// <param name="ifaceMethod">The trait unary operator method symbol.</param>
    /// <param name="typeArgs">Trait generic parameter substitutions.</param>
    /// <param name="operand">The actual operand type.</param>
    /// <param name="returnType">Receives the substituted return type on match.</param>
    /// <param name="castMethod">Receives any implicit cast needed for the operand.</param>
    /// <param name="allowImplicitValueReceiver">Whether mutable-receiver checks may be bypassed.</param>
    /// <param name="selfType">Optional instantiated concrete <c>this</c> type.</param>
    /// <returns><see langword="true"/> if the operand matches; otherwise <see langword="false"/>.</returns>
    private bool MatchesUnaryTraitSignature(
        FunctionSymbol ifaceMethod,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        TypeRef operand,
        out TypeRef returnType,
        out FunctionSymbol? castMethod,
        bool allowImplicitValueReceiver = false,
        TypeRef? selfType = null)
    {
        returnType = TypeRef.Unresolved;
        castMethod = null;

        var p0Sym = context.GetParameterSymbol(ifaceMethod.Parameters[0]);
        if (p0Sym?.IsReceiver == true)
        {
            bool requiresMut = IsMutableReceiverKind(p0Sym.ReceiverKind);
            if (requiresMut && !allowImplicitValueReceiver && !IsOperandMutableForReceiver(operand))
                return false;

            if (selfType is { } st && p0Sym.ReceiverKind == ReceiverKind.Value && !allowImplicitValueReceiver &&
                !IsBinaryOperandCompatible(operand, st, out _, out castMethod))
                return false;

            returnType = typeArgs.Count > 0 ? ifaceMethod.ReturnType.Substitute(typeArgs) : ifaceMethod.ReturnType;
            if (selfType is { } retSelf)
                returnType = returnType.SubstituteSelf(retSelf, context);
            return true;
        }

        var p0 = p0Sym?.Type ?? TypeRef.Unresolved;
        if (typeArgs.Count > 0)
            p0 = p0.Substitute(typeArgs);

        if (!IsBinaryOperandCompatible(operand, p0, out _, out castMethod))
            return false;

        returnType = typeArgs.Count > 0 ? ifaceMethod.ReturnType.Substitute(typeArgs) : ifaceMethod.ReturnType;
        return true;
    }

    /// <summary>Returns the generic parameter handles declared on <paramref name="typeHandle"/>, or an empty list if none.</summary>
    private IReadOnlyList<SymbolHandle> GetTypeGenericParameters(SymbolHandle typeHandle) => context.GetSymbol(typeHandle) switch
    {
        TypeSymbol ts => ts.GenericParameters,
        _ => []
    };
}
