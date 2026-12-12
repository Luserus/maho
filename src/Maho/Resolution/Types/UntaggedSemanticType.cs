using System;

namespace Maho.Resolution;

/// <summary>Represents an untagged modifier applied to a type reference (<c>untagged T</c>).</summary>
internal sealed class UntaggedSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Untagged;
    public TypeRef InnerType { get; }

    public override bool IsResolved => InnerType.IsResolved;
    public override bool IsError => InnerType.IsError;

    /// <summary>Initializes an untagged semantic type wrapping <paramref name="innerType"/>.</summary>
    public UntaggedSemanticType(TypeRef innerType) => InnerType = innerType;

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is UntaggedSemanticType untagged && InnerType.Equals(untagged.InnerType);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, InnerType);

    /// <inheritdoc/>
    public override string ToString() => $"untagged {InnerType}";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => $"untagged {InnerType.ToDisplayString(context)}";
}
