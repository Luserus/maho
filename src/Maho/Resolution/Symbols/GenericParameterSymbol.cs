using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed class GenericParameterSymbol : Symbol
{
    public Symbol GenericSymbol { get; }
    public GenericParameterKind ParameterKind { get; }
    public GenericParameterVariance Variance { get; internal set; }
    public bool IsVariadic { get; }
    public GenericParameterSyntax? Syntax { get; }
    public Parameter? LiteralParameterSyntax { get; internal set; }
    public TypeRef ConstantType { get; internal set; } = TypeRef.Unresolved;
    public TypeRef? DefaultType { get; internal set; }

    public bool HasExplicitLayout { get; internal set; }
    public bool HasExplicitSized { get; internal set; }
    public bool HasExplicitUnsized { get; internal set; }
    public bool HasExplicitObject { get; internal set; }
    public bool HasExplicitClass { get; internal set; }
    public bool HasExplicitManaged { get; internal set; }
    public bool HasExplicitUnmanaged { get; internal set; }
    public bool HasExplicitStruct { get; internal set; }

    public List<TypeRef> Constraints { get; internal set; }

    /// <summary>Lifetimes that this generic parameter must outlive (from inline <c>'a : 'b</c> or <c>where T : 'a</c>).</summary>
    public List<LifetimeRef> OutlivesLifetimes { get; }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Sized</c> (implicitly or via explicit/inherited constraints). </summary>
    internal bool RequiresSized(ResolutionContext context)
    {
        if (HasExplicitSized)
            return true;

        if (HasExplicitLayout || HasExplicitUnsized)
            return ConstraintsRequireSized(context);

        return true;
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires an explicitly <c>Unsized</c> type argument. </summary>
    internal bool RequiresUnsized(ResolutionContext context) =>
        !RequiresSized(context) && HasExplicitUnsized;

    /// <summary> Returns <see langword="true"/> if this generic parameter is constrained to implement <c>Copy</c>. </summary>
    internal bool RequiresCopy(ResolutionContext context)
    {
        if (!context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyHandle))
            return false;

        return DeclarationResolutionPass.SatisfiesConstraint(context, ResolutionContext.GetHandle(this), copyHandle, []);
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Move</c> without implementing <c>Copy</c>. </summary>
    internal bool RequiresMoveOnly(ResolutionContext context)
    {
        if (RequiresCopy(context))
            return false;

        if (!context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveHandle))
            return false;

        return DeclarationResolutionPass.SatisfiesConstraint(context, ResolutionContext.GetHandle(this), moveHandle, []);
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Unmanaged</c> (implicitly or via explicit constraints). </summary>
    internal bool RequiresUnmanaged(ResolutionContext context)
    {
        if (ParameterKind != GenericParameterKind.Type)
            return false;
        if (HasExplicitUnmanaged)
            return true;
        if (HasExplicitLayout || HasExplicitUnsized || HasExplicitObject || HasExplicitClass || HasExplicitManaged || HasExplicitStruct)
            return ConstraintsRequireIntrinsic(context, IntrinsicTypeKind.Unmanaged);

        return !ConstraintsRelaxUnmanagedDefault(context);
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Struct</c> (implicitly or via explicit constraints). </summary>
    internal bool RequiresStruct(ResolutionContext context)
    {
        if (ParameterKind != GenericParameterKind.Type)
            return false;
        if (HasExplicitStruct)
            return true;
        if (HasExplicitLayout || HasExplicitUnsized || HasExplicitObject || HasExplicitClass || HasExplicitManaged)
            return ConstraintsRequireIntrinsic(context, IntrinsicTypeKind.Struct);

        return !ConstraintsRelaxUnmanagedDefault(context);
    }

    /// <summary> Returns <see langword="true"/> if this generic parameter requires <c>Managed</c> (via explicit or inherited constraints). </summary>
    internal bool RequiresManaged(ResolutionContext context)
    {
        if (ParameterKind != GenericParameterKind.Type)
            return false;
        if (HasExplicitManaged || HasExplicitClass)
            return true;

        foreach (var c in Constraints)
        {
            if (c.IsResolved && c.Handle is { } ch && DeclarationResolutionPass.IsManagedConstraintTarget(context, ch))
                return true;
        }

        return false;
    }

    /// <summary> Checks whether any explicit constraint on this parameter implies the <c>Sized</c> intrinsic trait. </summary>
    private bool ConstraintsRequireSized(ResolutionContext context)
    {
        if (!context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedHandle))
            return false;

        foreach (var c in Constraints)
        {
            if (c.IsResolved && c.Handle is { } ch && DeclarationResolutionPass.SatisfiesConstraint(context, ch, sizedHandle, []))
                return true;
        }

        return false;
    }

    /// <summary> Checks whether any explicit constraint requires the given intrinsic kind. </summary>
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

    /// <summary> Returns whether explicit constraints relax the default <c>Struct + Unmanaged</c> bound (e.g., class, managed trait, Object, Class, Managed). </summary>
    private bool ConstraintsRelaxUnmanagedDefault(ResolutionContext context)
    {
        foreach (var c in Constraints)
        {
            if (!c.IsResolved || c.Handle is not { } ch)
                continue;
            if (DeclarationResolutionPass.ConstraintRelaxesUnmanagedDefault(context, ch))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Initializes a new <see cref="GenericParameterSymbol"/> declared on a generic type, function, or extension.
    /// </summary>
    /// <param name="id">The unique symbol identifier.</param>
    /// <param name="enclosingScope">The enclosing lexical scope.</param>
    /// <param name="name">The generic parameter name part.</param>
    /// <param name="genericSymbol">The declaring generic symbol.</param>
    /// <param name="parameterKind">The kind of generic parameter (type, constant, lifetime, or <c>This</c>).</param>
    /// <param name="isVariadic">Whether the parameter accepts variadic arguments.</param>
    /// <param name="syntax">The declaring generic parameter syntax node, if any.</param>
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