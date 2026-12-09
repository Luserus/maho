using System;

namespace Maho.Resolution;

/// <summary>Represents a non-symbol, compiler-constructed structural semantic type.</summary>
internal abstract class SemanticType : IEquatable<SemanticType>
{
    public abstract SemanticTypeKind Kind { get; }
    public abstract bool IsResolved { get; }
    public abstract bool IsError { get; }

    /// <summary>Determines whether this semantic type is structurally equal to <paramref name="other"/>.</summary>
    public abstract bool Equals(SemanticType? other);

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is SemanticType other && Equals(other);

    /// <summary>Computes a structural hash code consistent with <see cref="Equals(SemanticType?)"/>.</summary>
    public abstract override int GetHashCode();

    /// <summary>Returns the canonical string representation of this semantic type.</summary>
    public abstract override string ToString();

    /// <summary>Formats this semantic type for diagnostics and user-facing display, optionally resolving symbols via <paramref name="context"/>.</summary>
    public virtual string ToDisplayString(ResolutionContext? context = null) => ToString();
}
