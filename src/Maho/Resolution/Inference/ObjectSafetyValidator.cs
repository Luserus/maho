using System.Collections.Generic;

namespace Maho.Resolution.Inference;

/// <summary>
/// Unified trait object safety validator used for trait-object formation (<c>Trait&amp;</c>, <c>Box&lt;Trait&gt;</c>, <c>(A + B)&amp;</c>).
/// </summary>
internal static class ObjectSafetyValidator
{
    /// <summary>
    /// Validates whether <paramref name="traitHandle"/> is object-safe, returning a diagnostic reason if disqualified.
    /// </summary>
    public static bool IsObjectSafe(
        ResolutionContext context,
        SymbolHandle traitHandle,
        out string? reason,
        out string? offendingMember,
        IReadOnlyList<AssociatedTypeBinding>? associatedBindings = null)
    {
        reason = null;
        offendingMember = null;

        var uTraitH = context.UnwrapAlias(traitHandle);
        var traitSym = context.GetTypeSymbol(uTraitH);
        if (traitSym is null || traitSym.TypeKind != TypeKind.Trait)
            return true;

        var visited = new HashSet<SymbolHandle>();
        return CheckTraitRecursive(context, uTraitH, traitSym, visited, associatedBindings, out reason, out offendingMember);
    }

    internal static TypeRef SubstituteAssociatedBindings(
        ResolutionContext context,
        TypeRef type,
        IReadOnlyList<AssociatedTypeBinding>? bindings)
    {
        if (bindings is null || bindings.Count == 0 || type.SpecialType is null)
            return type;

        switch (type.SpecialType)
        {
            case ProjectionSemanticType proj when proj.ReceiverType.SpecialType is SelfSemanticType ||
                                                  proj.ReceiverType.SpecialType is DynSemanticType ||
                                                  (proj.ReceiverType.Handle is { } rH && context.UnwrapAlias(rH) == context.UnwrapAlias(proj.TraitHandle)):
                if (context.GetAliasSymbol(proj.AssociatedTypeHandle) is { } assocSym)
                {
                    for (int i = 0; i < bindings.Count; i++)
                    {
                        if (string.Equals(bindings[i].Name, assocSym.Name.Text, System.StringComparison.Ordinal))
                            return bindings[i].Type;
                    }
                }
                return type;
            case OptionalSemanticType opt:
                var optEl = SubstituteAssociatedBindings(context, opt.ElementType, bindings);
                return optEl.Equals(opt.ElementType) ? type : TypeRef.Optional(optEl, type.Handle);
            case ReferenceSemanticType rf:
                var rfEl = SubstituteAssociatedBindings(context, rf.ElementType, bindings);
                return rfEl.Equals(rf.ElementType) ? type : TypeRef.Reference(rfEl, rf.IsMutable, rf.Lifetime, isOut: rf.IsOut);
            case AliasSemanticType al:
                var alEl = SubstituteAssociatedBindings(context, al.TargetType, bindings);
                return alEl.Equals(al.TargetType) ? type : TypeRef.Alias(alEl, al.IsMutable, al.IsUnsafe, al.Lifetime, al.IsRValue, isOut: al.IsOut);
            case PointerSemanticType ptr:
                var ptrEl = SubstituteAssociatedBindings(context, ptr.ElementType, bindings);
                return ptrEl.Equals(ptr.ElementType) ? type : TypeRef.Pointer(ptrEl, ptr.IsMutable);
            case SliceSemanticType sl:
                var slEl = SubstituteAssociatedBindings(context, sl.ElementType, bindings);
                return slEl.Equals(sl.ElementType) ? type : TypeRef.Slice(slEl, sl.Dimension, type.Handle);
            case ArraySemanticType arr:
                var arrEl = SubstituteAssociatedBindings(context, arr.ElementType, bindings);
                return arrEl.Equals(arr.ElementType) ? type : TypeRef.Array(arrEl, arr.Sizes, type.Handle);
            case FunctionSemanticType fn:
                var fnRet = SubstituteAssociatedBindings(context, fn.ReturnType, bindings);
                bool fnChanged = !fnRet.Equals(fn.ReturnType);
                var fnParams = new List<TypeRef>(fn.ParameterTypes.Count);
                for (int i = 0; i < fn.ParameterTypes.Count; i++)
                {
                    var p = SubstituteAssociatedBindings(context, fn.ParameterTypes[i], bindings);
                    if (!p.Equals(fn.ParameterTypes[i])) fnChanged = true;
                    fnParams.Add(p);
                }
                if (!fnChanged) return type;
                return fn.IsMethod ? TypeRef.Method(fnRet, fnParams) : TypeRef.Function(fnRet, fnParams);
            default:
                return type;
        }
    }

    private static bool CheckTraitRecursive(
        ResolutionContext context,
        SymbolHandle traitH,
        TypeSymbol traitSym,
        HashSet<SymbolHandle> visited,
        IReadOnlyList<AssociatedTypeBinding>? associatedBindings,
        out string? reason,
        out string? offendingMember)
    {
        reason = null;
        offendingMember = null;

        if (!visited.Add(traitH))
            return true;

        // 1. Trait itself must not require `self : Sized` (unless excluded via per-method `where self : Sized`).
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH))
        {
            for (int i = 0; i < traitSym.BaseTypes.Count; i++)
            {
                var bt = traitSym.BaseTypes[i];
                if (bt.Handle is { } bh)
                {
                    var ub = context.UnwrapAlias(bh);
                    if (ub == sizedH)
                    {
                        reason = $"trait '{traitSym.Name.Text}' requires 'Sized'";
                        offendingMember = traitSym.Name.Text;
                        return false;
                    }
                    if (context.GetTypeSymbol(ub) is { TypeKind: TypeKind.Trait } superSym &&
                        !CheckTraitRecursive(context, ub, superSym, visited, associatedBindings, out reason, out offendingMember))
                    {
                        return false;
                    }
                }
            }
        }

        // 2. Inspect declared methods on the trait.
        var scope = traitSym.EnclosingScope.GetChildScope(traitH);
        if (scope is null)
            return true;

        foreach (var entry in scope.Symbols.Values)
        {
            if (entry is not FunctionSymbol method)
                continue;

            // Static methods are allowed on object-safe traits only if non-dispatchable or skipped?
            // Plan rule: methods without receiver disqualify unless constrained `where self : Sized`.
            bool isStatic = method.Flags.HasFlag(FunctionFlags.Static);
            bool hasReceiver = false;
            for (int p = 0; p < method.Parameters.Count; p++)
            {
                if (context.GetParameterSymbol(method.Parameters[p]) is { IsReceiver: true })
                {
                    hasReceiver = true;
                    break;
                }
            }
            if (isStatic || !hasReceiver)
            {
                reason = $"method '{method.Name.Text}' has no receiver (static method)";
                offendingMember = method.Name.Text;
                return false;
            }

            // Generic type parameters on methods are not object-safe (lifetime params are erased and allowed).
            for (int g = 0; g < method.GenericParameters.Count; g++)
            {
                if (context.GetGenericParameterSymbol(method.GenericParameters[g]) is { ParameterKind: GenericParameterKind.Type })
                {
                    reason = $"method '{method.Name.Text}' has generic type parameter(s)";
                    offendingMember = method.Name.Text;
                    return false;
                }
            }

            // Return type must not mention `self` directly (e.g. `func Clone(this&) -> self`).
            var effectiveRet = SubstituteAssociatedBindings(context, method.ReturnType, associatedBindings);
            if (effectiveRet.ContainsSelf())
            {
                reason = $"method '{method.Name.Text}' returns 'self'";
                offendingMember = method.Name.Text;
                return false;
            }

            // Non-receiver parameters must not mention `self`.
            for (int p = 0; p < method.Parameters.Count; p++)
            {
                if (context.GetParameterSymbol(method.Parameters[p]) is { IsReceiver: false } param &&
                    SubstituteAssociatedBindings(context, param.Type, associatedBindings).ContainsSelf())
                {
                    reason = $"method '{method.Name.Text}' takes 'self' in parameter '{param.Name.Text}'";
                    offendingMember = method.Name.Text;
                    return false;
                }
            }
        }

        return true;
    }
}

