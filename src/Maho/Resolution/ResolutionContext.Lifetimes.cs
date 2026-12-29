using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ResolutionContext
{
    /// <summary>
    /// Resolves a <see cref="TokenKind.Lifetime"/> token (<c>'static</c>, <c>'_</c>, or a declared
    /// lifetime generic parameter such as <c>'a</c>) inside <paramref name="scope"/>.
    /// </summary>
    internal LifetimeRef ResolveLifetimeToken(Token? token, Scope scope, SyntaxNode? refNode = null, bool reportDiagnostics = true)
    {
        if (token is null || token.Kind is not TokenKind.Lifetime)
            return LifetimeRef.None;

        if (token.Value == "'static")
            return LifetimeRef.Static;

        if (token.Value == "'_")
            return LifetimeRef.Inferred;

        var lookup = scope.ResolveType(new SymbolName(new SymbolPart(token)));
        foreach (var sym in lookup)
        {
            if (sym is GenericParameterSymbol { ParameterKind: GenericParameterKind.Lifetime } gp)
            {
                if (refNode is not null)
                    ResolvedTree.AddReference(refNode, GetHandle(gp));
                return LifetimeRef.Param(GetHandle(gp));
            }
        }

        if (reportDiagnostics)
            Diagnostics.ReportUnresolvedLifetime(token.Span, token.Value, token.Source);

        return LifetimeRef.None;
    }

    /// <summary>
    /// Applies Rust-style signature lifetime elision to parameter and return types:
    /// 1. Each unannotated input borrow receives a distinct elided slot.
    /// 2. If there is a receiver borrow (<c>this&amp;</c> / <c>&amp;this</c>), unannotated output borrows take the receiver lifetime.
    /// 3. Else if there is a single input borrow lifetime, unannotated output borrows take that lifetime.
    /// 4. Multiple elided input borrows with an unannotated output borrow report <c>MH1009</c>.
    /// </summary>
    internal void ApplySignatureLifetimeElision(
        IReadOnlyList<SymbolHandle> paramHandles,
        ref TypeRef returnType,
        TextSpan errorSpan,
        string functionName,
        SourceText? source,
        bool reportAmbiguousElision = true)
    {
        int nextSlot = 0;
        var inputLifetimes = new List<LifetimeRef>();
        LifetimeRef? receiverLifetime = null;

        for (int i = 0; i < paramHandles.Count; i++)
        {
            if (GetParameterSymbol(paramHandles[i]) is not { } param)
                continue;

            var updatedParamType = AssignElidedLifetimes(param.Type, ref nextSlot, inputLifetimes);
            param.Type = updatedParamType;

            if (param.IsReceiver && inputLifetimes.Count > 0 && receiverLifetime is null)
                receiverLifetime = inputLifetimes[0];
        }

        if (!ContainsElidableLifetime(returnType))
            return;

        if (receiverLifetime is { } recvLt)
        {
            returnType = FillElidedOutputLifetimes(returnType, recvLt);
            return;
        }

        if (inputLifetimes.Count == 1)
        {
            returnType = FillElidedOutputLifetimes(returnType, inputLifetimes[0]);
            return;
        }

        if (reportAmbiguousElision && inputLifetimes.Count >= 2)
            Diagnostics.ReportMissingElidedLifetime(errorSpan, functionName, source);
    }

    /// <summary>
    /// Returns whether <paramref name="source"/> is known to live at least as long as <paramref name="target"/>
    /// (<c>'source : 'target</c>).
    /// </summary>
    internal bool LifetimeOutlives(LifetimeRef source, LifetimeRef target)
    {
        if (target.Kind is LifetimeKind.None or LifetimeKind.Inferred)
            return true;

        if (source == target || source.IsStatic)
            return true;

        if (source.Kind is LifetimeKind.None or LifetimeKind.Inferred)
            return false;

        if (target.IsStatic)
            return false;

        if (source.Kind == LifetimeKind.Param && target.Kind == LifetimeKind.Param)
        {
            var visited = new HashSet<SymbolHandle>();
            var stack = new Stack<SymbolHandle>();
            stack.Push(source.ParameterHandle);

            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (!visited.Add(cur))
                    continue;

                if (GetGenericParameterSymbol(cur) is not { } gp)
                    continue;

                foreach (var bound in gp.OutlivesLifetimes)
                {
                    if (bound == target || bound.IsStatic)
                        return true;

                    if (bound.Kind == LifetimeKind.Param && bound.ParameterHandle != default)
                        stack.Push(bound.ParameterHandle);
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether all borrow lifetimes contained within <paramref name="type"/> outlive <paramref name="required"/>.
    /// </summary>
    internal bool TypeOutlives(TypeRef type, LifetimeRef required)
    {
        if (required.Kind is LifetimeKind.None or LifetimeKind.Inferred)
            return true;

        if (type.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            GetGenericParameterSymbol(gpH) is { } gp)
        {
            foreach (var bound in gp.OutlivesLifetimes)
            {
                if (LifetimeOutlives(bound, required))
                    return true;
            }
            return false;
        }

        if (type.SpecialType is ReferenceSemanticType r)
            return LifetimeOutlives(r.Lifetime, required) && TypeOutlives(r.ElementType, required);

        if (type.SpecialType is AliasSemanticType al && !al.IsUnsafe)
            return LifetimeOutlives(al.Lifetime, required) && TypeOutlives(al.TargetType, required);

        if (type.SpecialType is OptionalSemanticType opt)
            return TypeOutlives(opt.ElementType, required);

        if (type.SpecialType is DynSemanticType dyn)
            return TypeOutlives(dyn.TargetType, required);

        if (type.SpecialType is TupleSemanticType tup)
            return tup.Elements.All(e => TypeOutlives(e.Type, required));

        if (type.SpecialType is GenericSemanticType gen)
            return gen.TypeArguments.All(a => a.SpecialType is LifetimeSemanticType lt ? LifetimeOutlives(lt.Lifetime, required) : TypeOutlives(a, required));

        if (type.SpecialType is ProjectionSemanticType proj)
        {
            if (TryNormalizeAssociatedTypeProjection(proj, out var normalized))
                return TypeOutlives(normalized, required);

            return TypeOutlives(proj.ReceiverType, required) &&
                   proj.TypeArguments.All(a => a.SpecialType is LifetimeSemanticType lt ? LifetimeOutlives(lt.Lifetime, required) : TypeOutlives(a, required));
        }

        return true;
    }

    /// <summary>
    /// Collects borrow lifetimes contained within <paramref name="type"/> according to filtering options.
    /// </summary>
    internal static void CollectBorrowLifetimes(
        TypeRef type,
        List<LifetimeRef> result,
        bool includeNone = true,
        bool excludeStatic = false)
    {
        if (type.SpecialType is ReferenceSemanticType r)
        {
            if ((includeNone || r.Lifetime.Kind is not (LifetimeKind.None or LifetimeKind.Inferred)) &&
                (!excludeStatic || !r.Lifetime.IsStatic))
            {
                result.Add(r.Lifetime);
            }
            CollectBorrowLifetimes(r.ElementType, result, includeNone, excludeStatic);
            return;
        }

        if (type.SpecialType is AliasSemanticType al && !al.IsUnsafe)
        {
            if ((includeNone || al.Lifetime.Kind is not (LifetimeKind.None or LifetimeKind.Inferred)) &&
                (!excludeStatic || !al.Lifetime.IsStatic))
            {
                result.Add(al.Lifetime);
            }
            CollectBorrowLifetimes(al.TargetType, result, includeNone, excludeStatic);
            return;
        }

        if (type.SpecialType is LifetimeSemanticType ltSem)
        {
            if ((includeNone || ltSem.Lifetime.Kind is not (LifetimeKind.None or LifetimeKind.Inferred)) &&
                (!excludeStatic || !ltSem.Lifetime.IsStatic))
            {
                result.Add(ltSem.Lifetime);
            }
            return;
        }

        if (type.SpecialType is OptionalSemanticType opt)
            CollectBorrowLifetimes(opt.ElementType, result, includeNone, excludeStatic);
        else if (type.SpecialType is DynSemanticType dyn)
            CollectBorrowLifetimes(dyn.TargetType, result, includeNone, excludeStatic);
        else if (type.SpecialType is TupleSemanticType tup)
            foreach (var elem in tup.Elements)
                CollectBorrowLifetimes(elem.Type, result, includeNone, excludeStatic);
        else if (type.SpecialType is GenericSemanticType gen)
            foreach (var arg in gen.TypeArguments)
                CollectBorrowLifetimes(arg, result, includeNone, excludeStatic);
        else if (type.SpecialType is ProjectionSemanticType proj)
        {
            CollectBorrowLifetimes(proj.ReceiverType, result, includeNone, excludeStatic);
            foreach (var arg in proj.TypeArguments)
                CollectBorrowLifetimes(arg, result, includeNone, excludeStatic);
        }
    }

    /// <summary>
    /// Recursively assigns sequential elided lifetime slots to any unannotated or inferred lifetimes
    /// within <paramref name="type"/>, appending each encountered input lifetime to <paramref name="collected"/>.
    /// </summary>
    /// <param name="type">The parameter type to rewrite.</param>
    /// <param name="nextSlot">Running counter used to allocate distinct elided lifetime slots.</param>
    /// <param name="collected">Destination list receiving every borrow or lifetime argument encountered.</param>
    /// <returns>The rewritten <see cref="TypeRef"/> with concrete or elided lifetimes.</returns>
    private static TypeRef AssignElidedLifetimes(TypeRef type, ref int nextSlot, List<LifetimeRef> collected)
    {
        if (type.SpecialType is ReferenceSemanticType r)
        {
            var lt = r.Lifetime;
            if (lt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
                lt = LifetimeRef.Elided(nextSlot++);
            collected.Add(lt);
            var elem = AssignElidedLifetimes(r.ElementType, ref nextSlot, collected);
            return TypeRef.Reference(elem, r.IsMutable, lt);
        }

        if (type.SpecialType is AliasSemanticType al && !al.IsUnsafe)
        {
            var lt = al.Lifetime;
            if (lt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
                lt = LifetimeRef.Elided(nextSlot++);
            collected.Add(lt);
            var target = AssignElidedLifetimes(al.TargetType, ref nextSlot, collected);
            return TypeRef.Alias(target, al.IsMutable, al.IsUnsafe, lt, al.IsRValue);
        }

        if (type.SpecialType is OptionalSemanticType opt)
            return TypeRef.Optional(AssignElidedLifetimes(opt.ElementType, ref nextSlot, collected), type.Handle);

        if (type.SpecialType is DynSemanticType dyn)
            return TypeRef.Dyn(AssignElidedLifetimes(dyn.TargetType, ref nextSlot, collected), dyn.IsExplicitDyn);

        if (type.SpecialType is TupleSemanticType tup)
        {
            var newElems = new List<TupleElement>(tup.Elements.Count);
            foreach (var elem in tup.Elements)
                newElems.Add(new TupleElement(AssignElidedLifetimes(elem.Type, ref nextSlot, collected), elem.Name));
            return TypeRef.Tuple(newElems, type.Handle);
        }

        if (type.SpecialType is GenericSemanticType gen)
        {
            var newArgs = new List<TypeRef>(gen.TypeArguments.Count);
            foreach (var arg in gen.TypeArguments)
            {
                if (arg.SpecialType is LifetimeSemanticType ltArg)
                {
                    var lt = ltArg.Lifetime;
                    if (lt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
                        lt = LifetimeRef.Elided(nextSlot++);
                    collected.Add(lt);
                    newArgs.Add(TypeRef.Lifetime(lt));
                }
                else
                {
                    newArgs.Add(AssignElidedLifetimes(arg, ref nextSlot, collected));
                }
            }
            return TypeRef.Generic(gen.TargetHandle, gen.TargetName, newArgs);
        }

        return type;
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> contains any unannotated (<see cref="LifetimeKind.None"/>)
    /// or inferred (<see cref="LifetimeKind.Inferred"/>) borrow or lifetime argument eligible for elision.
    /// </summary>
    private static bool ContainsElidableLifetime(TypeRef type)
    {
        if (type.SpecialType is ReferenceSemanticType r)
            return r.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred || ContainsElidableLifetime(r.ElementType);

        if (type.SpecialType is AliasSemanticType al && !al.IsUnsafe)
            return al.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred || ContainsElidableLifetime(al.TargetType);

        if (type.SpecialType is OptionalSemanticType opt)
            return ContainsElidableLifetime(opt.ElementType);

        if (type.SpecialType is DynSemanticType dyn)
            return ContainsElidableLifetime(dyn.TargetType);

        if (type.SpecialType is TupleSemanticType tup)
            return tup.Elements.Any(e => ContainsElidableLifetime(e.Type));

        if (type.SpecialType is GenericSemanticType gen)
            return gen.TypeArguments.Any(a => (a.SpecialType is LifetimeSemanticType l && l.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred) || ContainsElidableLifetime(a));

        return false;
    }

    /// <summary>
    /// Recursively fills all elidable (<see cref="LifetimeKind.None"/> or <see cref="LifetimeKind.Inferred"/>)
    /// lifetimes within <paramref name="type"/> with <paramref name="chosen"/>.
    /// </summary>
    private static TypeRef FillElidedOutputLifetimes(TypeRef type, LifetimeRef chosen)
    {
        if (type.SpecialType is ReferenceSemanticType r)
        {
            var lt = r.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred ? chosen : r.Lifetime;
            return TypeRef.Reference(FillElidedOutputLifetimes(r.ElementType, chosen), r.IsMutable, lt);
        }

        if (type.SpecialType is AliasSemanticType al && !al.IsUnsafe)
        {
            var lt = al.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred ? chosen : al.Lifetime;
            return TypeRef.Alias(FillElidedOutputLifetimes(al.TargetType, chosen), al.IsMutable, al.IsUnsafe, lt, al.IsRValue);
        }

        if (type.SpecialType is OptionalSemanticType opt)
            return TypeRef.Optional(FillElidedOutputLifetimes(opt.ElementType, chosen), type.Handle);

        if (type.SpecialType is DynSemanticType dyn)
            return TypeRef.Dyn(FillElidedOutputLifetimes(dyn.TargetType, chosen), dyn.IsExplicitDyn);

        if (type.SpecialType is TupleSemanticType tup)
            return TypeRef.Tuple([.. tup.Elements.Select(e => new TupleElement(FillElidedOutputLifetimes(e.Type, chosen), e.Name))], type.Handle);

        if (type.SpecialType is GenericSemanticType gen)
        {
            var args = gen.TypeArguments.Select(a =>
                a.SpecialType is LifetimeSemanticType l && l.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred
                    ? TypeRef.Lifetime(chosen)
                    : FillElidedOutputLifetimes(a, chosen)).ToList();
            return TypeRef.Generic(gen.TargetHandle, gen.TargetName, args);
        }

        return type;
    }
}
