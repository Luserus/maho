using System;
using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution.Inference;

/// <summary>
/// Fixed-point variance lattice for nominal lifetime parameters (matching Rust's bivariant-start meet lattice).
/// Bitwise OR computes the monotone lattice meet: <c>Covariant | Contravariant == Invariant</c>.
/// </summary>
internal static class VarianceSolver
{
    [Flags]
    public enum Lattice : byte
    {
        Bivariant = 0,
        Covariant = 1,
        Contravariant = 2,
        Invariant = 3
    }

    private static Lattice Flip(Lattice l) => l switch
    {
        Lattice.Covariant => Lattice.Contravariant,
        Lattice.Contravariant => Lattice.Covariant,
        _ => l
    };

    private static Lattice Compose(Lattice outer, Lattice inner) => outer switch
    {
        Lattice.Bivariant => Lattice.Bivariant,
        Lattice.Covariant => inner,
        Lattice.Contravariant => Flip(inner),
        _ => Lattice.Invariant
    };

    /// <summary>
    /// Computes the variance of lifetime generic parameter <paramref name="paramIndex"/> on <paramref name="typeHandle"/>.
    /// Unused lifetime parameters safely default to <see cref="GenericParameterVariance.Invariant"/>.
    /// </summary>
    public static GenericParameterVariance GetInferredLifetimeVariance(
        ResolutionContext context,
        SymbolHandle typeHandle,
        int paramIndex)
    {
        var uH = context.UnwrapAlias(typeHandle);
        var sym = context.GetTypeSymbol(uH);
        if (sym is null || (uint)paramIndex >= (uint)sym.GenericParameters.Count)
            return GenericParameterVariance.Invariant;

        var gpH = sym.GenericParameters[paramIndex];
        var gp = context.GetGenericParameterSymbol(gpH);
        if (gp is null || gp.ParameterKind != GenericParameterKind.Lifetime)
            return gp?.Variance ?? GenericParameterVariance.Invariant;

        // If explicitly annotated, honor the explicit modifier.
        if (gp.Variance != GenericParameterVariance.Invariant)
            return gp.Variance;

        var visited = new HashSet<SymbolHandle>();
        var result = ComputeLattice(context, uH, sym, gpH, visited);
        return result switch
        {
            Lattice.Covariant => GenericParameterVariance.Covariant,
            Lattice.Contravariant => GenericParameterVariance.Contravariant,
            _ => GenericParameterVariance.Invariant
        };
    }

    private static Lattice ComputeLattice(
        ResolutionContext context,
        SymbolHandle typeH,
        TypeSymbol sym,
        SymbolHandle targetLifetimeH,
        HashSet<SymbolHandle> visited)
    {
        if (!visited.Add(typeH))
            return Lattice.Bivariant;

        Lattice acc = Lattice.Bivariant;
        var childScope = sym.EnclosingScope.GetChildScope(typeH);
        if (childScope is not null)
        {
            foreach (var member in childScope.Symbols.Values)
            {
                if (member is FieldSymbol field && !field.Flags.HasFlag(VariableFlags.Static))
                    acc |= WalkType(context, field.Type, targetLifetimeH, Lattice.Covariant, visited);
                else if (member is EnumVariantSymbol ev)
                {
                    for (int i = 0; i < ev.Parameters.Count; i++)
                    {
                        if (context.GetParameterSymbol(ev.Parameters[i]) is { } p)
                            acc |= WalkType(context, p.Type, targetLifetimeH, Lattice.Covariant, visited);
                    }
                    for (int i = 0; i < ev.Fields.Count; i++)
                    {
                        if (context.GetFieldSymbol(ev.Fields[i]) is { } f)
                            acc |= WalkType(context, f.Type, targetLifetimeH, Lattice.Covariant, visited);
                    }
                }
                else if (member is UnionVariantSymbol uv)
                {
                    acc |= WalkType(context, uv.Type, targetLifetimeH, Lattice.Covariant, visited);
                }

                if (acc == Lattice.Invariant)
                    return Lattice.Invariant;
            }
        }

        return acc;
    }

    private static Lattice WalkType(
        ResolutionContext context,
        TypeRef type,
        SymbolHandle targetLt,
        Lattice position,
        HashSet<SymbolHandle> visited)
    {
        if (position == Lattice.Bivariant || type.SpecialType is null)
            return Lattice.Bivariant;

        switch (type.SpecialType)
        {
            case LifetimeSemanticType lt:
                return lt.Lifetime.Kind == LifetimeKind.Param && lt.Lifetime.ParameterHandle == targetLt
                    ? position
                    : Lattice.Bivariant;

            case ReferenceSemanticType r:
            {
                Lattice res = r.Lifetime.Kind == LifetimeKind.Param && r.Lifetime.ParameterHandle == targetLt
                    ? position
                    : Lattice.Bivariant;
                return res | WalkType(context, r.ElementType, targetLt, r.IsMutable ? Lattice.Invariant : position, visited);
            }

            case AliasSemanticType al when !al.IsUnsafe:
            {
                Lattice res = al.Lifetime.Kind == LifetimeKind.Param && al.Lifetime.ParameterHandle == targetLt
                    ? position
                    : Lattice.Bivariant;
                return res | WalkType(context, al.TargetType, targetLt, al.IsMutable ? Lattice.Invariant : position, visited);
            }

            case PointerSemanticType ptr:
                return WalkType(context, ptr.ElementType, targetLt, ptr.IsMutable ? Lattice.Invariant : position, visited);

            case ManagedReferenceSemanticType mr:
                return WalkType(context, mr.ElementType, targetLt, mr.IsMutable ? Lattice.Invariant : position, visited);

            case SliceSemanticType sl:
                return WalkType(context, sl.ElementType, targetLt, position, visited);

            case ArraySemanticType arr:
                return WalkType(context, arr.ElementType, targetLt, position, visited);

            case OptionalSemanticType opt:
                return WalkType(context, opt.ElementType, targetLt, position, visited);

            case TupleSemanticType tup:
            {
                Lattice acc = Lattice.Bivariant;
                for (int i = 0; i < tup.Elements.Count; i++)
                    acc |= WalkType(context, tup.Elements[i].Type, targetLt, position, visited);
                return acc;
            }

            case FunctionSemanticType fn:
            {
                Lattice acc = WalkType(context, fn.ReturnType, targetLt, position, visited);
                var paramPos = Compose(position, Lattice.Contravariant);
                for (int i = 0; i < fn.ParameterTypes.Count; i++)
                    acc |= WalkType(context, fn.ParameterTypes[i], targetLt, paramPos, visited);
                return acc;
            }

            case DynSemanticType dyn:
            {
                Lattice acc = WalkType(context, dyn.TargetType, targetLt, position, visited);
                for (int i = 0; i < dyn.AssociatedBindings.Count; i++)
                    acc |= WalkType(context, dyn.AssociatedBindings[i].Type, targetLt, Lattice.Invariant, visited);
                return acc;
            }

            case ForallSemanticType forall:
                return WalkType(context, forall.InnerType, targetLt, position, visited);

            case ProjectionSemanticType proj:
            {
                Lattice acc = WalkType(context, proj.ReceiverType, targetLt, Lattice.Invariant, visited);
                for (int i = 0; i < proj.TypeArguments.Count; i++)
                    acc |= WalkType(context, proj.TypeArguments[i], targetLt, Lattice.Invariant, visited);
                return acc;
            }

            case GenericSemanticType gen:
            {
                var ownerH = context.UnwrapAlias(gen.TargetHandle);
                var ownerSym = context.GetTypeSymbol(ownerH);
                Lattice acc = Lattice.Bivariant;
                for (int i = 0; i < gen.TypeArguments.Count; i++)
                {
                    Lattice argPos = Lattice.Invariant;
                    if (ownerSym is not null && (uint)i < (uint)ownerSym.GenericParameters.Count)
                    {
                        var gp = context.GetGenericParameterSymbol(ownerSym.GenericParameters[i]);
                        if (gp is not null && !visited.Contains(ownerH))
                        {
                            if (gp.Variance == GenericParameterVariance.Covariant)
                                argPos = position;
                            else if (gp.Variance == GenericParameterVariance.Contravariant)
                                argPos = Compose(position, Lattice.Contravariant);
                            else if (gp.ParameterKind == GenericParameterKind.Lifetime)
                                argPos = Compose(position, ComputeLattice(context, ownerH, ownerSym, ownerSym.GenericParameters[i], new HashSet<SymbolHandle>(visited)));
                        }
                    }
                    acc |= WalkType(context, gen.TypeArguments[i], targetLt, argPos, visited);
                }
                return acc;
            }

            default:
                return Lattice.Bivariant;
        }
    }

    /// <summary>
    /// Checks higher-ranked subtyping <c>source &lt;: target</c> for <c>for&lt;'a&gt;</c> types using
    /// skolemization into universe <c>U+1</c> placeholders and a leak check.
    /// </summary>
    public static bool CheckHigherRankedSubtype(
        ResolutionContext context,
        TypeRef source,
        TypeRef target,
        out string? leakReason)
    {
        leakReason = null;

        // Skolemize each target bound lifetime slot consistently into a universe 1 placeholder (!'u1_slot).
        var targetInst = target.SpecialType is ForallSemanticType tForall
            ? InstantiateBoundLifetimes(tForall.InnerType, depth: 0, slot => LifetimeRef.Placeholder(universe: 1, id: slot))
            : target;

        // Track which universe-0 variables map to which bound slot in source.
        int sourceCount = source.SpecialType is ForallSemanticType sf ? sf.BoundLifetimeCount : 0;
        var constraints = new List<(LifetimeRef Outer, LifetimeRef Inner)>();

        if (sourceCount == 0 && target.SpecialType is ForallSemanticType)
        {
            if (!CheckSubtypeWithConstraints(context, source, targetInst, sourceBoundCount: 0, constraints))
                return false;
            return VerifyNoPlaceholderLeak(constraints, targetUniverse: 1, out leakReason);
        }

        var sourceInst = source.SpecialType is ForallSemanticType sForall
            ? InstantiateBoundLifetimes(sForall.InnerType, depth: 0, slot => LifetimeRef.Elided(1000 + slot))
            : source;

        if (!CheckSubtypeWithConstraints(context, sourceInst, targetInst, sourceCount, constraints))
            return false;

        return VerifyNoPlaceholderLeak(constraints, targetUniverse: 1, out leakReason);
    }

    private static bool VerifyNoPlaceholderLeak(
        List<(LifetimeRef Sub, LifetimeRef Sup)> constraints,
        int targetUniverse,
        out string? leakReason)
    {
        leakReason = null;
        for (int i = 0; i < constraints.Count; i++)
        {
            var (sub, sup) = constraints[i];
            // If an outer-universe lifetime (Param, Elided, Static) must equal or be constrained by a placeholder,
            // it leaks the universally quantified binder!
            if (sup.IsPlaceholder && sup.Universe >= targetUniverse && sub.Kind == LifetimeKind.Param)
            {
                leakReason = $"outer lifetime '{sub}' cannot satisfy higher-ranked placeholder '{sup}'";
                return false;
            }
            if (sub.IsPlaceholder && sub.Universe >= targetUniverse && sup.Kind == LifetimeKind.Param)
            {
                leakReason = $"higher-ranked placeholder '{sub}' cannot outlive outer lifetime '{sup}'";
                return false;
            }
        }
        return true;
    }

    private static bool CheckSubtypeWithConstraints(
        ResolutionContext context,
        TypeRef sub,
        TypeRef sup,
        int sourceBoundCount,
        List<(LifetimeRef Sub, LifetimeRef Sup)> constraints)
    {
        if (sub.SpecialType is ReferenceSemanticType sr && sup.SpecialType is ReferenceSemanticType tr)
        {
            if (tr.IsMutable && !sr.IsMutable)
                return false;
            constraints.Add((sr.Lifetime, tr.Lifetime));
            if (tr.IsMutable)
                constraints.Add((tr.Lifetime, sr.Lifetime));
            return CheckSubtypeWithConstraints(context, sr.ElementType, tr.ElementType, sourceBoundCount, constraints);
        }

        if (sub.SpecialType is AliasSemanticType sa && sup.SpecialType is AliasSemanticType ta)
        {
            if (ta.IsMutable && !sa.IsMutable)
                return false;
            constraints.Add((sa.Lifetime, ta.Lifetime));
            if (ta.IsMutable)
                constraints.Add((ta.Lifetime, sa.Lifetime));
            return CheckSubtypeWithConstraints(context, sa.TargetType, ta.TargetType, sourceBoundCount, constraints);
        }

        if (sub.SpecialType is FunctionSemanticType sf && sup.SpecialType is FunctionSemanticType tf)
        {
            if (sf.ParameterTypes.Count != tf.ParameterTypes.Count)
                return false;
            if (!CheckSubtypeWithConstraints(context, sf.ReturnType, tf.ReturnType, sourceBoundCount, constraints))
                return false;
            for (int i = 0; i < sf.ParameterTypes.Count; i++)
            {
                if (!CheckSubtypeWithConstraints(context, tf.ParameterTypes[i], sf.ParameterTypes[i], sourceBoundCount, constraints))
                    return false;
            }
            return true;
        }

        return sup.IsAssignableFrom(sub, context);
    }

    public static TypeRef InstantiateBoundLifetimes(TypeRef type, int depth, Func<int, LifetimeRef> mapSlot)
    {
        if (type.SpecialType is null)
            return type;

        LifetimeRef Map(LifetimeRef lt) =>
            lt.Kind == LifetimeKind.Bound && lt.DeBruijnIndex == depth ? mapSlot(lt.ElidedSlot) : lt;

        switch (type.SpecialType)
        {
            case LifetimeSemanticType lt:
            {
                var mapped = Map(lt.Lifetime);
                return mapped == lt.Lifetime ? type : TypeRef.Lifetime(mapped);
            }
            case ReferenceSemanticType r:
                return TypeRef.Reference(InstantiateBoundLifetimes(r.ElementType, depth, mapSlot), r.IsMutable, Map(r.Lifetime), isOut: r.IsOut);
            case AliasSemanticType a:
                return TypeRef.Alias(InstantiateBoundLifetimes(a.TargetType, depth, mapSlot), a.IsMutable, a.IsUnsafe, Map(a.Lifetime), a.IsRValue, isOut: a.IsOut);
            case PointerSemanticType p:
                return TypeRef.Pointer(InstantiateBoundLifetimes(p.ElementType, depth, mapSlot), p.IsMutable);
            case OptionalSemanticType o:
                return TypeRef.Optional(InstantiateBoundLifetimes(o.ElementType, depth, mapSlot), type.Handle);
            case SliceSemanticType s:
                return TypeRef.Slice(InstantiateBoundLifetimes(s.ElementType, depth, mapSlot), s.Dimension, type.Handle);
            case ArraySemanticType arr:
                return TypeRef.Array(InstantiateBoundLifetimes(arr.ElementType, depth, mapSlot), arr.Sizes, type.Handle);
            case FunctionSemanticType fn:
            {
                var ret = InstantiateBoundLifetimes(fn.ReturnType, depth, mapSlot);
                var parms = new TypeRef[fn.ParameterTypes.Count];
                for (int i = 0; i < parms.Length; i++)
                    parms[i] = InstantiateBoundLifetimes(fn.ParameterTypes[i], depth, mapSlot);
                return fn.IsMethod ? TypeRef.Method(ret, parms) : TypeRef.Function(ret, parms);
            }
            case ForallSemanticType innerForall:
                return TypeRef.Forall(innerForall.BoundLifetimeCount, InstantiateBoundLifetimes(innerForall.InnerType, depth + 1, mapSlot));
            case GenericSemanticType gen:
            {
                var args = new TypeRef[gen.TypeArguments.Count];
                for (int i = 0; i < args.Length; i++)
                    args[i] = InstantiateBoundLifetimes(gen.TypeArguments[i], depth, mapSlot);
                return TypeRef.Generic(gen.TargetHandle, gen.TargetName, args);
            }
            default:
                return type;
        }
    }
}
