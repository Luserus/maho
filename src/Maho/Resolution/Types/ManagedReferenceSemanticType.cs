using System;

namespace Maho.Resolution;

/// <summary>Represents a GC-tracked managed interior reference (<c>ref T</c> or <c>ref mut T</c>).</summary>
internal sealed class ManagedReferenceSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.ManagedReference;
    public TypeRef ElementType { get; }
    public bool IsMutable { get; }

    public override bool IsResolved => ElementType.IsResolved;
    public override bool IsError => ElementType.IsError;

    /// <summary>Initializes a managed interior reference semantic type (<c>ref T</c> or <c>ref mut T</c>).</summary>
    /// <param name="elementType">The referenced target type.</param>
    /// <param name="isMutable">Whether the managed reference grants mutable access (<c>ref mut T</c>).</param>
    public ManagedReferenceSemanticType(TypeRef elementType, bool isMutable = false)
    {
        ElementType = elementType;
        IsMutable = isMutable;
    }

    /// <summary>Determines whether another <see cref="SemanticType"/> has the same mutability and element type.</summary>
    public override bool Equals(SemanticType? other) =>
        other is ManagedReferenceSemanticType mref && IsMutable == mref.IsMutable && ElementType.Equals(mref.ElementType);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, ElementType, IsMutable);

    /// <inheritdoc/>
    public override string ToString() => ToDisplayString();

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) =>
        IsMutable ? $"ref mut {ElementType.ToDisplayString(context)}" : $"ref {ElementType.ToDisplayString(context)}";
}

