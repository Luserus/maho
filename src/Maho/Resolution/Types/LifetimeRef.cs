using System;

namespace Maho.Resolution;

/// <summary>
/// Semantic representation of a borrow lifetime (<c>'static</c>, declared <c>'a</c>, elided slot,
/// De Bruijn bound lifetime for <c>for&lt;'a&gt;</c>, skolemized placeholder <c>!'b</c>, or <c>'_</c>).
/// </summary>
internal readonly struct LifetimeRef : IEquatable<LifetimeRef>
{
    public LifetimeKind Kind { get; }
    public SymbolHandle ParameterHandle { get; }
    public int ElidedSlot { get; }

    /// <summary>De Bruijn binder index when <see cref="Kind"/> is <see cref="LifetimeKind.Bound"/>.</summary>
    public int DeBruijnIndex => ParameterHandle.RowIndex;

    /// <summary>Placeholder universe when <see cref="Kind"/> is <see cref="LifetimeKind.Placeholder"/>.</summary>
    public int Universe => ParameterHandle.RowIndex;

    /// <summary>Initializes a lifetime reference from its kind and optional parameter handle or elided slot.</summary>
    private LifetimeRef(LifetimeKind kind, SymbolHandle parameterHandle = default, int elidedSlot = 0)
    {
        Kind = kind;
        ParameterHandle = parameterHandle;
        ElidedSlot = elidedSlot;
    }

    public static LifetimeRef None => default;
    public static LifetimeRef Static => new(LifetimeKind.Static);
    public static LifetimeRef Inferred => new(LifetimeKind.Inferred);

    /// <summary>Creates a lifetime reference bound to a declared generic lifetime parameter.</summary>
    public static LifetimeRef Param(SymbolHandle parameterHandle) => new(LifetimeKind.Param, parameterHandle: parameterHandle);

    /// <summary>Creates a compiler-assigned elided lifetime slot reference.</summary>
    public static LifetimeRef Elided(int slot) => new(LifetimeKind.Elided, elidedSlot: slot);

    /// <summary>Creates a De Bruijn bound lifetime reference for a <c>for&lt;'a&gt;</c> quantifier.</summary>
    public static LifetimeRef Bound(int deBruijnIndex, int slot) =>
        new(LifetimeKind.Bound, new SymbolHandle(SymbolKind.GenericParameter, deBruijnIndex, projectId: -2), elidedSlot: slot);

    /// <summary>Creates a skolemized placeholder lifetime <c>!'b</c> inside <paramref name="universe"/>.</summary>
    public static LifetimeRef Placeholder(int universe, int id) =>
        new(LifetimeKind.Placeholder, new SymbolHandle(SymbolKind.GenericParameter, universe, projectId: -3), elidedSlot: id);

    public bool IsNone => Kind == LifetimeKind.None;
    public bool IsStatic => Kind == LifetimeKind.Static;
    public bool IsBound => Kind == LifetimeKind.Bound;
    public bool IsPlaceholder => Kind == LifetimeKind.Placeholder;
    public bool IsExplicit => Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Bound or LifetimeKind.Placeholder;
    public bool IsResolvedOrStatic => Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided or LifetimeKind.Bound or LifetimeKind.Placeholder;

    /// <summary>Determines whether this lifetime reference equals another <see cref="LifetimeRef"/>.</summary>
    public bool Equals(LifetimeRef other) =>
        Kind == other.Kind &&
        ParameterHandle == other.ParameterHandle &&
        ElidedSlot == other.ElidedSlot;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is LifetimeRef other && Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, ParameterHandle, ElidedSlot);

    /// <summary>Determines whether two <see cref="LifetimeRef"/> values are equal.</summary>
    public static bool operator ==(LifetimeRef left, LifetimeRef right) => left.Equals(right);
    /// <summary>Determines whether two <see cref="LifetimeRef"/> values are not equal.</summary>
    public static bool operator !=(LifetimeRef left, LifetimeRef right) => !left.Equals(right);

    /// <summary>Formats this lifetime for display, resolving generic parameter names when <paramref name="context"/> is provided.</summary>
    public string ToDisplayString(ResolutionContext? context = null) => Kind switch
    {
        LifetimeKind.Static => "'static",
        LifetimeKind.Inferred => "'_",
        LifetimeKind.Elided => $"'_{ElidedSlot}",
        LifetimeKind.Bound => $"'{(char)('a' + (ElidedSlot % 26))}{((ElidedSlot >= 26 || DeBruijnIndex > 0) ? $"_{DeBruijnIndex}_{ElidedSlot}" : "")}",
        LifetimeKind.Placeholder => $"!'u{Universe}_{ElidedSlot}",
        LifetimeKind.Param when context is not null && ParameterHandle != default
            => context.GetGenericParameterSymbol(ParameterHandle)?.Name.Text ?? $"'gp{ParameterHandle.RowIndex}",
        LifetimeKind.Param => $"'gp{ParameterHandle.RowIndex}",
        _ => string.Empty
    };

    /// <inheritdoc/>
    public override string ToString() => ToDisplayString();
}
