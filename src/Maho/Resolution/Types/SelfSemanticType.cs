using System;

namespace Maho.Resolution;

/// <summary>
/// Represents the <c>self</c> type keyword inside an trait signature before concrete conformance substitution.
/// </summary>
internal sealed class SelfSemanticType : SemanticType
{
    /// <summary> Declaring trait handle where <c>self</c> appeared, or <see langword="default"/> if generic. </summary>
    public SymbolHandle TraitHandle { get; }

    /// <summary> Initializes a <see cref="SelfSemanticType"/> bound to the optional declaring trait. </summary>
    public SelfSemanticType(SymbolHandle traitHandle = default) => TraitHandle = traitHandle;

    public override SemanticTypeKind Kind => SemanticTypeKind.Self;
    public override bool IsResolved => true;
    public override bool IsError => false;

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is SelfSemanticType self && self.TraitHandle == TraitHandle;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, TraitHandle);

    /// <inheritdoc/>
    public override string ToString() => "self";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => "self";
}

