using System.Collections.Generic;

namespace Maho.Resolution.Inference;

/// <summary>
/// Derives implied outlives bounds from well-formed signature and declaration types
/// (for example, <c>&amp;'a T</c> / <c>T&amp;'a</c> implies <c>T : 'a</c>, and <c>Foo&lt;'a, T&gt;</c>
/// propagates <c>Foo</c>'s declared outlives bounds). Never leaks across <c>for&lt;'a&gt;</c> binders.
/// </summary>
internal static class ImpliedBounds
{
    public readonly record struct TypeOutlivesBound(TypeRef Type, LifetimeRef RequiredLifetime);
    public readonly record struct LifetimeOutlivesBound(LifetimeRef Source, LifetimeRef Target);

    /// <summary>Collects implied outlives assumptions from all signature types of <paramref name="owner"/>.</summary>
    public static void CollectForCallable(
        ResolutionContext context,
        FunctionSymbol fn,
        List<TypeOutlivesBound> typeOutlives,
        List<LifetimeOutlivesBound> lifetimeOutlives)
    {
        for (int i = 0; i < fn.Parameters.Count; i++)
        {
            if (context.GetParameterSymbol(fn.Parameters[i]) is { } p)
                CollectFromType(context, p.Type, typeOutlives, lifetimeOutlives);
        }
        CollectFromType(context, fn.ReturnType, typeOutlives, lifetimeOutlives);
    }

    /// <summary>Collects implied outlives bounds from a single type, stopping at <c>for&lt;'a&gt;</c> quantifiers.</summary>
    public static void CollectFromType(
        ResolutionContext context,
        TypeRef type,
        List<TypeOutlivesBound> typeOutlives,
        List<LifetimeOutlivesBound> lifetimeOutlives)
    {
        if (type.SpecialType is null)
            return;

        switch (type.SpecialType)
        {
            case ForallSemanticType:
                // Quantified lifetimes cannot escape as outer implied bounds.
                return;

            case ReferenceSemanticType r:
                if (r.Lifetime.IsExplicit && !r.Lifetime.IsBound && !r.Lifetime.IsPlaceholder)
                    AddTypeOutlives(r.ElementType, r.Lifetime, typeOutlives, lifetimeOutlives);
                CollectFromType(context, r.ElementType, typeOutlives, lifetimeOutlives);
                return;

            case AliasSemanticType al when !al.IsUnsafe:
                if (al.Lifetime.IsExplicit && !al.Lifetime.IsBound && !al.Lifetime.IsPlaceholder)
                    AddTypeOutlives(al.TargetType, al.Lifetime, typeOutlives, lifetimeOutlives);
                CollectFromType(context, al.TargetType, typeOutlives, lifetimeOutlives);
                return;

            case OptionalSemanticType opt:
                CollectFromType(context, opt.ElementType, typeOutlives, lifetimeOutlives);
                return;

            case SliceSemanticType sl:
                CollectFromType(context, sl.ElementType, typeOutlives, lifetimeOutlives);
                return;

            case ArraySemanticType arr:
                CollectFromType(context, arr.ElementType, typeOutlives, lifetimeOutlives);
                return;

            case TupleSemanticType tup:
                for (int i = 0; i < tup.Elements.Count; i++)
                    CollectFromType(context, tup.Elements[i].Type, typeOutlives, lifetimeOutlives);
                return;

            case DynSemanticType dyn:
                CollectFromType(context, dyn.TargetType, typeOutlives, lifetimeOutlives);
                return;

            case GenericSemanticType gen:
            {
                var uH = context.UnwrapAlias(gen.TargetHandle);
                if (context.GetTypeSymbol(uH) is { } sym &&
                    sym.GenericParameters.Count == gen.TypeArguments.Count)
                {
                    var subst = new Dictionary<SymbolHandle, TypeRef>(sym.GenericParameters.Count);
                    for (int i = 0; i < sym.GenericParameters.Count; i++)
                        subst[sym.GenericParameters[i]] = gen.TypeArguments[i];

                    for (int i = 0; i < sym.GenericParameters.Count; i++)
                    {
                        var gp = context.GetGenericParameterSymbol(sym.GenericParameters[i]);
                        if (gp is null || gp.OutlivesLifetimes.Count == 0)
                            continue;
                        var arg = gen.TypeArguments[i];
                        for (int b = 0; b < gp.OutlivesLifetimes.Count; b++)
                        {
                            var rawLt = gp.OutlivesLifetimes[b];
                            var effLt = rawLt.Kind == LifetimeKind.Param && subst.TryGetValue(rawLt.ParameterHandle, out var mapped) && mapped.SpecialType is LifetimeSemanticType ml
                                ? ml.Lifetime
                                : rawLt;
                            if (effLt.IsExplicit && !effLt.IsBound && !effLt.IsPlaceholder)
                                AddTypeOutlives(arg, effLt, typeOutlives, lifetimeOutlives);
                        }
                    }
                }

                for (int i = 0; i < gen.TypeArguments.Count; i++)
                    CollectFromType(context, gen.TypeArguments[i], typeOutlives, lifetimeOutlives);
                return;
            }
        }
    }

    private static void AddTypeOutlives(
        TypeRef target,
        LifetimeRef requiredLt,
        List<TypeOutlivesBound> typeOutlives,
        List<LifetimeOutlivesBound> lifetimeOutlives)
    {
        if (target.SpecialType is ReferenceSemanticType innerRef && innerRef.Lifetime.IsExplicit && !innerRef.Lifetime.IsBound)
        {
            var bound = new LifetimeOutlivesBound(innerRef.Lifetime, requiredLt);
            if (!lifetimeOutlives.Contains(bound))
                lifetimeOutlives.Add(bound);
            return;
        }

        if (target.SpecialType is AliasSemanticType innerAlias && !innerAlias.IsUnsafe && innerAlias.Lifetime.IsExplicit && !innerAlias.Lifetime.IsBound)
        {
            var bound = new LifetimeOutlivesBound(innerAlias.Lifetime, requiredLt);
            if (!lifetimeOutlives.Contains(bound))
                lifetimeOutlives.Add(bound);
            return;
        }

        if (target.SpecialType is LifetimeSemanticType ltSem && ltSem.Lifetime.IsExplicit && !ltSem.Lifetime.IsBound)
        {
            var bound = new LifetimeOutlivesBound(ltSem.Lifetime, requiredLt);
            if (!lifetimeOutlives.Contains(bound))
                lifetimeOutlives.Add(bound);
            return;
        }

        var tBound = new TypeOutlivesBound(target, requiredLt);
        if (!typeOutlives.Contains(tBound))
            typeOutlives.Add(tBound);
    }
}

