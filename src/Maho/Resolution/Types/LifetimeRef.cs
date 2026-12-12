using System;

namespace Maho.Resolution;

/// <summary>
/// Semantic representation of a borrow lifetime (<c>'static</c>, declared <c>'a</c>, elided slot, or <c>'_</c>).
/// </summary>
internal readonly struct LifetimeRef : IEquatable<LifetimeRef>
{
    public LifetimeKind Kind { get; }
    public SymbolHandle ParameterHandle { get; }
    public int ElidedSlot { get; }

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

    public bool IsNone => Kind == LifetimeKind.None;
    public bool IsStatic => Kind == LifetimeKind.Static;
    public bool IsExplicit => Kind is LifetimeKind.Static or LifetimeKind.Param;
    public bool IsResolvedOrStatic => Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided;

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
        LifetimeKind.Param when context is not null && ParameterHandle != default
            => context.GetGenericParameterSymbol(ParameterHandle)?.Name.Text ?? $"'gp{ParameterHandle.ID.Value}",
        LifetimeKind.Param => $"'gp{ParameterHandle.ID.Value}",
        _ => string.Empty
    };

    /// <inheritdoc/>
    public override string ToString() => ToDisplayString();
}

