using System.Collections.Generic;
using EishoCodec;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Represents a single explicit trait bound on a generic parameter along with its polarity.</summary>
internal readonly record struct TraitBound(TypeRef Trait, TraitBoundPolarity Polarity);

internal sealed class GenericParameterSymbol : Symbol
{
    public override SymbolKind Kind => SymbolKind.GenericParameter;
    public Symbol GenericSymbol { get; }
    public GenericParameterKind ParameterKind { get; }
    public GenericParameterVariance Variance { get; internal set; }
    public bool IsVariadic { get; }
    public GenericParameterSyntax? Syntax { get; }
    public Parameter? LiteralParameterSyntax { get; internal set; }
    public TypeRef ConstantType { get; internal set; } = TypeRef.Unresolved;
    public TypeRef? DefaultType { get; internal set; }

    /// <summary>All explicit trait bounds on this parameter, preserving polarity (<c>Positive</c>, <c>Relaxed</c>, <c>Negative</c>).</summary>
    public List<TraitBound> TraitBounds { get; internal set; }

    /// <summary>Positive explicit trait bounds on this parameter (kept synchronized with <see cref="TraitBounds"/>).</summary>
    public List<TypeRef> Constraints { get; internal set; }

    /// <summary>Lifetimes that this generic parameter must outlive (from inline <c>'a : 'b</c> or <c>where T : 'a</c>).</summary>
    public List<LifetimeRef> OutlivesLifetimes { get; }

    internal void ResetBounds()
    {
        TraitBounds.Clear();
        Constraints.Clear();
        OutlivesLifetimes.Clear();
    }

    internal void AddTraitBound(TypeRef trait, TraitBoundPolarity polarity)
    {
        TraitBounds.Add(new TraitBound(trait, polarity));
        if (polarity == TraitBoundPolarity.Positive)
            Constraints.Add(trait);
    }

    internal bool HasExplicitBound(ResolutionContext context, IntrinsicTypeKind kind, TraitBoundPolarity polarity)
    {
        if (!context.DiscoveredIntrinsics.TryGet(kind, out var targetH))
            return false;

        foreach (var bound in TraitBounds)
        {
            if (bound.Polarity == polarity &&
                bound.Trait.Handle is { } bh &&
                context.UnwrapAlias(bh) == targetH)
            {
                return true;
            }
        }

        return false;
    }

    internal bool HasExplicitBound(ResolutionContext context, SymbolHandle traitHandle, TraitBoundPolarity polarity)
    {
        var unwrapped = context.UnwrapAlias(traitHandle);
        foreach (var bound in TraitBounds)
        {
            if (bound.Polarity == polarity &&
                bound.Trait.Handle is { } bh &&
                context.UnwrapAlias(bh) == unwrapped)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Computes the effective polarity of <c>Sized</c> on this parameter (default: <see cref="TraitBoundPolarity.Positive"/>).</summary>
    internal TraitBoundPolarity GetEffectiveSizedPolarity(ResolutionContext context)
    {
        if (ParameterKind != GenericParameterKind.Type)
            return TraitBoundPolarity.Relaxed;

        bool hasPos = false;
        bool hasRel = false;
        bool hasNeg = false;

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH))
        {
            foreach (var bound in TraitBounds)
            {
                if (bound.Trait.Handle is not { } bh)
                    continue;
                var unwrapped = context.UnwrapAlias(bh);
                if (unwrapped == sizedH)
                {
                    if (bound.Polarity == TraitBoundPolarity.Positive) hasPos = true;
                    else if (bound.Polarity == TraitBoundPolarity.Relaxed) hasRel = true;
                    else if (bound.Polarity == TraitBoundPolarity.Negative) hasNeg = true;
                }
                else if (bound.Polarity == TraitBoundPolarity.Positive &&
                         DeclarationResolutionPass.SatisfiesConstraint(context, unwrapped, sizedH, []))
                {
                    hasPos = true;
                }
            }
        }

        if (hasPos) return TraitBoundPolarity.Positive;
        if (hasNeg) return TraitBoundPolarity.Negative;
        if (hasRel) return TraitBoundPolarity.Relaxed;
        return TraitBoundPolarity.Positive;
    }

    /// <summary>Computes the effective polarity of <c>Managed</c> on this parameter (default: <see cref="TraitBoundPolarity.Negative"/>).</summary>
    internal TraitBoundPolarity GetEffectiveManagedPolarity(ResolutionContext context)
    {
        if (ParameterKind != GenericParameterKind.Type)
            return TraitBoundPolarity.Relaxed;

        bool hasPos = false;
        bool hasRel = false;
        bool hasNeg = false;

        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Managed, out var managedH);
        foreach (var bound in TraitBounds)
        {
            if (bound.Trait.Handle is not { } bh)
                continue;
            var unwrapped = context.UnwrapAlias(bh);
            if (managedH != default && unwrapped == managedH)
            {
                if (bound.Polarity == TraitBoundPolarity.Positive) hasPos = true;
                else if (bound.Polarity == TraitBoundPolarity.Relaxed) hasRel = true;
                else if (bound.Polarity == TraitBoundPolarity.Negative) hasNeg = true;
            }
            else if (bound.Polarity == TraitBoundPolarity.Positive &&
                     DeclarationResolutionPass.IsManagedConstraintTarget(context, unwrapped))
            {
                hasPos = true;
            }
        }

        if (hasPos) return TraitBoundPolarity.Positive;
        if (hasNeg) return TraitBoundPolarity.Negative;
        if (hasRel) return TraitBoundPolarity.Relaxed;
        return TraitBoundPolarity.Negative;
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Sized</c> (implicitly or via explicit/inherited constraints). </summary>
    internal bool RequiresSized(ResolutionContext context) =>
        GetEffectiveSizedPolarity(context) == TraitBoundPolarity.Positive;

    /// <summary> Returns <see langword="true"/> if this generic parameter requires an explicitly <c>!Sized</c> type argument. </summary>
    internal bool RequiresUnsized(ResolutionContext context) =>
        GetEffectiveSizedPolarity(context) == TraitBoundPolarity.Negative;

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>!Managed</c> (implicitly or via explicit constraints). </summary>
    internal bool RequiresUnmanaged(ResolutionContext context) =>
        GetEffectiveManagedPolarity(context) == TraitBoundPolarity.Negative;

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Managed</c> (via explicit or inherited constraints). </summary>
    internal bool RequiresManaged(ResolutionContext context) =>
        GetEffectiveManagedPolarity(context) == TraitBoundPolarity.Positive;

    /// <summary> Returns <see langword="true"/> if this generic parameter explicitly requires <c>Class</c>. </summary>
    internal bool RequiresClass(ResolutionContext context) =>
        HasExplicitBound(context, IntrinsicTypeKind.Class, TraitBoundPolarity.Positive);

    /// <summary>
    /// Returns <see langword="true"/> if this generic parameter requires <c>Struct</c> — either explicitly
    /// or via Maho's closed-world theorem <c>Sized &amp;&amp; !Managed =&gt; Struct</c>.
    /// </summary>
    internal bool RequiresStruct(ResolutionContext context)
    {
        if (ParameterKind != GenericParameterKind.Type)
            return false;
        if (HasExplicitBound(context, IntrinsicTypeKind.Struct, TraitBoundPolarity.Positive))
            return true;
        if (ConstraintsRequireIntrinsic(context, IntrinsicTypeKind.Struct))
            return true;

        return RequiresSized(context) && RequiresUnmanaged(context);
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter is constrained to implement <c>Copy</c>. </summary>
    internal bool RequiresCopy(ResolutionContext context)
    {
        if (!context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyHandle))
            return false;

        return DeclarationResolutionPass.SatisfiesConstraint(context, ResolutionContext.FindHandleInScope(this), copyHandle, []);
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Move</c> without implementing <c>Copy</c>. </summary>
    internal bool RequiresMoveOnly(ResolutionContext context)
    {
        if (RequiresCopy(context))
            return false;

        if (!context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveHandle))
            return false;

        return DeclarationResolutionPass.SatisfiesConstraint(context, ResolutionContext.FindHandleInScope(this), moveHandle, []);
    }

    /// <summary> Checks whether any explicit positive constraint requires the given intrinsic kind. </summary>
    private bool ConstraintsRequireIntrinsic(ResolutionContext context, IntrinsicTypeKind kind)
    {
        if (!context.DiscoveredIntrinsics.TryGet(kind, out var targetHandle))
            return false;

        foreach (var c in Constraints)
        {
            if (c.IsResolved && c.Handle is { } ch && DeclarationResolutionPass.SatisfiesConstraint(context, ch, targetHandle, []))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Initializes a new <see cref="GenericParameterSymbol"/> declared on a generic type, function, or extension.
    /// </summary>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The generic parameter name part.</param>
    /// <param name="genericSymbol">The declaring generic symbol.</param>
    /// <param name="parameterKind">The kind of generic parameter (type, constant, lifetime, or <c>This</c>).</param>
    /// <param name="isVariadic">Whether the parameter accepts variadic arguments.</param>
    /// <param name="syntax">The declaring generic parameter syntax node, if any.</param>
    public GenericParameterSymbol(Scope enclosingScope, SymbolPart name, Symbol genericSymbol, GenericParameterKind parameterKind, bool isVariadic, GenericParameterSyntax? syntax = null) : base(name, enclosingScope)
    {
        GenericSymbol = genericSymbol;
        ParameterKind = parameterKind;
        IsVariadic = isVariadic;
        Syntax = syntax;
        TraitBounds = [];
        Constraints = [];
        OutlivesLifetimes = [];
    }
}