using System;

namespace Maho.Resolution;

/// <summary>
/// Represents the <c>self</c> type keyword inside an interface signature before concrete conformance substitution.
/// </summary>
internal sealed class SelfSemanticType : SemanticType
{
    /// <summary> Declaring interface handle where <c>self</c> appeared, or <see langword="default"/> if generic. </summary>
    public SymbolHandle InterfaceHandle { get; }

    /// <summary> Initializes a <see cref="SelfSemanticType"/> bound to the optional declaring interface. </summary>
    public SelfSemanticType(SymbolHandle interfaceHandle = default) => InterfaceHandle = interfaceHandle;

    public override SemanticTypeKind Kind => SemanticTypeKind.Self;
    public override bool IsResolved => true;
    public override bool IsError => false;

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is SelfSemanticType self && self.InterfaceHandle == InterfaceHandle;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, InterfaceHandle);

    /// <inheritdoc/>
    public override string ToString() => "self";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => "self";
}

