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

    private LifetimeRef(LifetimeKind kind, SymbolHandle parameterHandle = default, int elidedSlot = 0)
    {
        Kind = kind;
        ParameterHandle = parameterHandle;
        ElidedSlot = elidedSlot;
    }

    public static LifetimeRef None => default;
    public static LifetimeRef Static => new(LifetimeKind.Static);
    public static LifetimeRef Inferred => new(LifetimeKind.Inferred);
    public static LifetimeRef Param(SymbolHandle parameterHandle) => new(LifetimeKind.Param, parameterHandle: parameterHandle);
    public static LifetimeRef Elided(int slot) => new(LifetimeKind.Elided, elidedSlot: slot);

    public bool IsNone => Kind == LifetimeKind.None;
    public bool IsStatic => Kind == LifetimeKind.Static;
    public bool IsExplicit => Kind is LifetimeKind.Static or LifetimeKind.Param;
    public bool IsResolvedOrStatic => Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided;

    public bool Equals(LifetimeRef other) =>
        Kind == other.Kind &&
        ParameterHandle == other.ParameterHandle &&
        ElidedSlot == other.ElidedSlot;

    public override bool Equals(object? obj) => obj is LifetimeRef other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(Kind, ParameterHandle, ElidedSlot);

    public static bool operator ==(LifetimeRef left, LifetimeRef right) => left.Equals(right);
    public static bool operator !=(LifetimeRef left, LifetimeRef right) => !left.Equals(right);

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

    public override string ToString() => ToDisplayString();
}

