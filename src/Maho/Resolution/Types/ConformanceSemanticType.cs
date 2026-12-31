using System;

namespace Maho.Resolution;

/// <summary>
/// Represents a concrete type paired with a specific disambiguated <see cref="TraitConformance"/>
/// (e.g. <c>Foo as ModA::Hash</c> in generic type or function arguments).
/// </summary>
internal sealed class ConformanceSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Conformance;
    public TypeRef TargetType { get; }
    public TypeRef TraitType { get; }
    public TraitConformance Conformance { get; }

    public override bool IsResolved => TargetType.IsResolved && TraitType.IsResolved;
    public override bool IsError => TargetType.IsError || TraitType.IsError;

    /// <summary>Initializes a conformance-qualified semantic type pairing a target type with an trait conformance.</summary>
    /// <param name="targetType">The concrete or generic target type.</param>
    /// <param name="conformance">The disambiguated trait conformance implemented by <paramref name="targetType"/>.</param>
    public ConformanceSemanticType(TypeRef targetType, TraitConformance conformance)
    {
        TargetType = targetType;
        TraitType = conformance.TraitType;
        Conformance = conformance;
    }

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is ConformanceSemanticType conf &&
        Conformance.ModuleProjectId == conf.Conformance.ModuleProjectId &&
        Conformance.SerialId == conf.Conformance.SerialId &&
        TargetType.Equals(conf.TargetType) &&
        TraitType.Equals(conf.TraitType);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Kind, Conformance.ModuleProjectId, Conformance.SerialId, TargetType, TraitType);

    /// <inheritdoc/>
    public override string ToString() =>
        string.IsNullOrEmpty(Conformance.ModuleName)
            ? $"{TargetType} as {TraitType}"
            : $"{TargetType} as {Conformance.ModuleName}::{TraitType}";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) =>
        string.IsNullOrEmpty(Conformance.ModuleName)
            ? $"{TargetType.ToDisplayString(context)} as {TraitType.ToDisplayString(context)}"
            : $"{TargetType.ToDisplayString(context)} as {Conformance.ModuleName}::{TraitType.ToDisplayString(context)}";
}

