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

    public ReferenceSemanticType(TypeRef elementType, bool isMutable = false, LifetimeRef lifetime = default)
    {
        ElementType = elementType;
        IsMutable = isMutable;
        Lifetime = lifetime;
    }

    // Structural type identity erases regions so T&'a and T& match in overload/operator/type resolution;
    // BorrowAnalysis / BorrowEscapeAnalysis enforce lifetime outlives relationships.
    public override bool Equals(SemanticType? other) =>
        other is ReferenceSemanticType reference && IsMutable == reference.IsMutable && ElementType.Equals(reference.ElementType);

    public override int GetHashCode() => HashCode.Combine(Kind, ElementType, IsMutable);

    public override string ToString() => ToDisplayString();

    public override string ToDisplayString(ResolutionContext? context = null)
    {
        string lt = Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param ? Lifetime.ToDisplayString(context) : string.Empty;
        return IsMutable ? $"{ElementType.ToDisplayString(context)} mut&{lt}" : $"{ElementType.ToDisplayString(context)}&{lt}";
    }
}
