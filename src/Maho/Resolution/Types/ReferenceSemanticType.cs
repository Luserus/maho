using System;

namespace Maho.Resolution;

/// <summary>Represents a reference type (<c>T&amp;</c> or <c>T mut&amp;</c>).</summary>
internal sealed class ReferenceSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Reference;
    public TypeRef ElementType { get; }
    public bool IsMutable { get; }
    public LifetimeRef Lifetime { get; }

    public override bool IsResolved => ElementType.IsResolved;
    public override bool IsError => ElementType.IsError;

    /// <summary>Initializes a reference semantic type (<c>T&amp;</c> or <c>T mut&amp;</c>).</summary>
    /// <param name="elementType">The referenced target type.</param>
    /// <param name="isMutable">Whether the reference is mutable (<c>mut&amp;</c>).</param>
    /// <param name="lifetime">Optional borrow lifetime associated with the reference.</param>
    public ReferenceSemanticType(TypeRef elementType, bool isMutable = false, LifetimeRef lifetime = default)
    {
        ElementType = elementType;
        IsMutable = isMutable;
        Lifetime = lifetime;
    }

    // Structural type identity erases regions so T&'a and T& match in overload/operator/type resolution;
    // BorrowAnalysis / BorrowEscapeAnalysis enforce lifetime outlives relationships.
    /// <summary>Determines whether another <see cref="SemanticType"/> has the same mutability and element type (region-erased structural equality).</summary>
    public override bool Equals(SemanticType? other) =>
        other is ReferenceSemanticType reference && IsMutable == reference.IsMutable && ElementType.Equals(reference.ElementType);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, ElementType, IsMutable);

    /// <inheritdoc/>
    public override string ToString() => ToDisplayString();

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null)
    {
        string lt = Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param ? Lifetime.ToDisplayString(context) : string.Empty;
        return IsMutable ? $"{ElementType.ToDisplayString(context)} mut&{lt}" : $"{ElementType.ToDisplayString(context)}&{lt}";
    }
}
