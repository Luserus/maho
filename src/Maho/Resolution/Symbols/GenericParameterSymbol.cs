using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class GenericParameterSymbol : Symbol
{
    public Symbol GenericSymbol { get; }
    public GenericParameterKind ParameterKind { get; }
    public bool IsVariadic { get; }
    public GenericParameterSyntax? Syntax { get; }
    public Parameter? LiteralParameterSyntax { get; internal set; }
    public TypeRef ConstantType { get; internal set; } = TypeRef.Unresolved;
    public TypeRef? DefaultType { get; internal set; }
    public bool HasSelfDefault { get; internal set; }

    public bool HasExplicitLayout { get; internal set; }
    public bool HasExplicitSized { get; internal set; }
    public bool HasExplicitUnsized { get; internal set; }

    public List<TypeRef> Constraints { get; internal set; }

    /// <summary>Lifetimes that this generic parameter must outlive (from inline <c>'a : 'b</c> or <c>where T : 'a</c>).</summary>
    public List<LifetimeRef> OutlivesLifetimes { get; }

    internal bool RequiresSized(ResolutionContext context)
    {
        if (HasExplicitSized)
            return true;

        if (HasExplicitLayout || HasExplicitUnsized)
            return ConstraintsRequireSized(context);

        return true;
    }

    internal bool RequiresUnsized(ResolutionContext context) =>
        !RequiresSized(context) && HasExplicitUnsized;

    internal bool RequiresCopy(ResolutionContext context)
    {
        if (!context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Copy, out var copyHandle))
            return false;

        return DeclarationResolutionPass.SatisfiesConstraint(context, ResolutionContext.GetHandle(this), copyHandle, []);
    }

    internal bool RequiresMoveOnly(ResolutionContext context)
    {
        if (RequiresCopy(context))
            return false;

        if (!context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Move, out var moveHandle))
            return false;

        return DeclarationResolutionPass.SatisfiesConstraint(context, ResolutionContext.GetHandle(this), moveHandle, []);
    }

    private bool ConstraintsRequireSized(ResolutionContext context)
    {
        if (!context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Sized, out var sizedHandle))
            return false;

        foreach (var c in Constraints)
        {
            if (c.IsResolved && c.Handle is { } ch && DeclarationResolutionPass.SatisfiesConstraint(context, ch, sizedHandle, []))
                return true;
        }

        return false;
    }

    public GenericParameterSymbol(SymbolID id, Scope enclosingScope, SymbolPart name, Symbol genericSymbol, GenericParameterKind parameterKind, bool isVariadic, GenericParameterSyntax? syntax = null) : base(id, name, enclosingScope)
    {
        Kind = SymbolKind.GenericParameter;
        GenericSymbol = genericSymbol;
        ParameterKind = parameterKind;
        IsVariadic = isVariadic;
        Syntax = syntax;
        Constraints = [];
        OutlivesLifetimes = [];
    }
}