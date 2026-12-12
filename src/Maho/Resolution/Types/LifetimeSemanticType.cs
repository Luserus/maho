using System;

namespace Maho.Resolution;

/// <summary>Represents a lifetime argument (<c>'a</c>, <c>'static</c>) inside a generic type instantiation.</summary>
internal sealed class LifetimeSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Lifetime;
    public LifetimeRef Lifetime { get; }

    public override bool IsResolved => Lifetime.Kind != LifetimeKind.None;
    public override bool IsError => false;

    /// <summary>Initializes a lifetime semantic type wrapping the given <see cref="LifetimeRef"/>.</summary>
    public LifetimeSemanticType(LifetimeRef lifetime) => Lifetime = lifetime;

    // Region-erased equality preserves structural identity across Span<'a, T> and Span<'b, T>;
    // region compatibility is enforced by BorrowAnalysis / BorrowEscapeAnalysis.
    /// <summary>Determines whether another <see cref="SemanticType"/> is also a <see cref="LifetimeSemanticType"/> (region-erased structural equality).</summary>
    public override bool Equals(SemanticType? other) => other is LifetimeSemanticType;

    /// <inheritdoc/>
    public override int GetHashCode() => (int)Kind;

    /// <inheritdoc/>
    public override string ToString() => Lifetime.ToDisplayString();

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => Lifetime.ToDisplayString(context);
}

