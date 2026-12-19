using System;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Represents a variadic pack indexing type (<c>TElements...[N]</c>).</summary>
internal sealed class PackIndexSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.PackIndex;
    public TypeRef PackType { get; }
    public int? ConstantIndex { get; }
    public SymbolHandle? IndexParamHandle { get; }
    public Expression? IndexExpression { get; }
    public string IndexDisplay { get; }

    public override bool IsResolved => PackType.IsResolved;
    public override bool IsError => PackType.IsError;

    /// <summary>Initializes a semantic pack-index type.</summary>
    public PackIndexSemanticType(
        TypeRef packType,
        int? constantIndex,
        SymbolHandle? indexParamHandle,
        Expression? indexExpression,
        string indexDisplay)
    {
        PackType = packType;
        ConstantIndex = constantIndex;
        IndexParamHandle = indexParamHandle;
        IndexExpression = indexExpression;
        IndexDisplay = indexDisplay;
    }

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is PackIndexSemanticType p &&
        PackType.Equals(p.PackType) &&
        ConstantIndex == p.ConstantIndex &&
        Nullable.Equals(IndexParamHandle, p.IndexParamHandle) &&
        (ConstantIndex is not null || IndexParamHandle is not null || string.Equals(IndexDisplay, p.IndexDisplay, StringComparison.Ordinal));

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Kind, PackType, ConstantIndex, IndexParamHandle, ConstantIndex is null && IndexParamHandle is null ? IndexDisplay : null);

    /// <inheritdoc/>
    public override string ToString() => $"{PackType}...[{IndexDisplay}]";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) =>
        $"{PackType.ToDisplayString(context)}...[{IndexDisplay}]";
}

