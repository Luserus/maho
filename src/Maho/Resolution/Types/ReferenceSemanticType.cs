using System;

namespace Maho.Resolution;

/// <summary>Represents a reference type (<c>T&amp;</c>, <c>T mut&amp;</c>, or <c>T out&amp;</c>).</summary>
internal sealed class ReferenceSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Reference;
    public TypeRef ElementType { get; }
    public bool IsMutable { get; }
    public bool IsOut { get; }
    public LifetimeRef Lifetime { get; }

    public override bool IsResolved => ElementType.IsResolved;
    public override bool IsError => ElementType.IsError;

    /// <summary>Initializes a reference semantic type (<c>T&amp;</c>, <c>T mut&amp;</c>, or <c>T out&amp;</c>).</summary>
    /// <param name="elementType">The referenced target type.</param>
    /// <param name="isMutable">Whether the reference is mutable (<c>mut&amp;</c>).</param>
    /// <param name="lifetime">Optional borrow lifetime associated with the reference.</param>
    /// <param name="isOut">Whether the reference is a write-first out reference (<c>out&amp;</c>).</param>
    public ReferenceSemanticType(TypeRef elementType, bool isMutable = false, LifetimeRef lifetime = default, bool isOut = false)
    {
        ElementType = elementType;
        IsMutable = isMutable || isOut;
        IsOut = isOut;
        Lifetime = lifetime;
    }

    // Structural type identity erases regions so T&'a and T& match in overload/operator/type resolution;
    // BorrowAnalysis / BorrowEscapeAnalysis enforce lifetime outlives relationships.
    /// <summary>Determines whether another <see cref="SemanticType"/> has the same mutability, out-ness, and element type (region-erased structural equality).</summary>
    public override bool Equals(SemanticType? other) =>
        other is ReferenceSemanticType reference &&
        IsMutable == reference.IsMutable &&
        IsOut == reference.IsOut &&
        ElementType.Equals(reference.ElementType);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, ElementType, IsMutable, IsOut);

    /// <inheritdoc/>
    public override string ToString() => ToDisplayString();

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null)
    {
        string lt = Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param ? Lifetime.ToDisplayString(context) : string.Empty;
        if (IsOut)
            return $"{ElementType.ToDisplayString(context)} out&{lt}";
        return IsMutable ? $"{ElementType.ToDisplayString(context)} mut&{lt}" : $"{ElementType.ToDisplayString(context)}&{lt}";
    }
}
