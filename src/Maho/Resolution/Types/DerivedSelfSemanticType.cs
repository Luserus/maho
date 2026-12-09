using System;

namespace Maho.Resolution;

/// <summary>
/// Internal template placeholder marking a <c>derived BaseType</c> generic argument position
/// so subclasses can re-bind that position to their own type.
/// </summary>
internal sealed class DerivedSelfSemanticType : SemanticType
{
    /// <summary> Canonical handle of the declaring base type where <c>derived</c> appeared. </summary>
    public SymbolHandle BaseTypeHandle { get; }

    /// <summary>Initializes a <c>derived</c> self-type placeholder bound to the given declaring base type.</summary>
    public DerivedSelfSemanticType(SymbolHandle baseTypeHandle) => BaseTypeHandle = baseTypeHandle;

    public override SemanticTypeKind Kind => SemanticTypeKind.DerivedSelf;
    public override bool IsResolved => true;
    public override bool IsError => false;

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is DerivedSelfSemanticType derived && derived.BaseTypeHandle == BaseTypeHandle;

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, BaseTypeHandle);

    /// <inheritdoc/>
    public override string ToString() => $"derived {BaseTypeHandle}";

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null)
    {
        if (context is null)
            return ToString();

        var name = context.GetSymbol(BaseTypeHandle)?.Name.Text ?? BaseTypeHandle.ToString();
        return $"derived {name}";
    }
}

