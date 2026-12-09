using System;

namespace Maho.Resolution;

/// <summary>Represents an optional type (<c>T?</c>).</summary>
internal sealed class OptionalSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Optional;
    public TypeRef ElementType { get; }

    public override bool IsResolved => ElementType.IsResolved;
    public override bool IsError => ElementType.IsError;

    /// <summary>Initializes an optional semantic type wrapping <paramref name="elementType"/>.</summary>
    public OptionalSemanticType(TypeRef elementType) => ElementType = elementType;

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is OptionalSemanticType optional && ElementType.Equals(optional.ElementType);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, ElementType);

    /// <inheritdoc/>
    public override string ToString() => $"{ElementType}?";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => $"{ElementType.ToDisplayString(context)}?";
}
