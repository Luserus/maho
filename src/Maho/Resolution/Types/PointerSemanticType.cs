using System;

namespace Maho.Resolution;

/// <summary>Represents a pointer type (<c>T*</c> or <c>T mut*</c>).</summary>
internal sealed class PointerSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Pointer;
    public TypeRef ElementType { get; }
    public bool IsMutable { get; }

    public override bool IsResolved => ElementType.IsResolved;
    public override bool IsError => ElementType.IsError;

    /// <summary>Initializes a pointer semantic type (<c>T*</c> or <c>T mut*</c>).</summary>
    /// <param name="elementType">The pointee type.</param>
    /// <param name="isMutable">Whether the pointer permits mutation through dereference.</param>
    public PointerSemanticType(TypeRef elementType, bool isMutable = false)
    {
        ElementType = elementType;
        IsMutable = isMutable;
    }

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is PointerSemanticType pointer && IsMutable == pointer.IsMutable && ElementType.Equals(pointer.ElementType);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, ElementType, IsMutable);

    /// <inheritdoc/>
    public override string ToString() => IsMutable ? $"{ElementType} mut*" : $"{ElementType}*";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) =>
        IsMutable ? $"{ElementType.ToDisplayString(context)} mut*" : $"{ElementType.ToDisplayString(context)}*";
}
