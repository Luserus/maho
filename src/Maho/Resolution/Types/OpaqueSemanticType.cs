using System;

namespace Maho.Resolution;

/// <summary>
/// Represents a callee-chosen opaque concrete return type (<c>some Trait</c>) tied to a specific owning callable.
/// Two different callables returning <c>some Iterator&lt;Int32&gt;</c> produce distinct, incompatible types.
/// </summary>
internal sealed class OpaqueSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Opaque;
    public TypeRef TargetTrait { get; }
    public SymbolHandle OwnerCallable { get; }

    public override bool IsResolved => TargetTrait.IsResolved;
    public override bool IsError => TargetTrait.IsError;

    public OpaqueSemanticType(TypeRef targetTrait, SymbolHandle ownerCallable)
    {
        TargetTrait = targetTrait;
        OwnerCallable = ownerCallable;
    }

    public override bool Equals(SemanticType? other) =>
        other is OpaqueSemanticType op &&
        OwnerCallable == op.OwnerCallable &&
        TargetTrait.Equals(op.TargetTrait);

    public override int GetHashCode() => HashCode.Combine(Kind, OwnerCallable, TargetTrait);

    public override string ToString() => $"some {TargetTrait}";

    public override string ToDisplayString(ResolutionContext? context = null) =>
        $"some {TargetTrait.ToDisplayString(context)}";
}

