using System;

namespace Maho.Resolution;

/// <summary>
/// Represents a storage alias type (<c>&amp;T</c>, <c>mut &amp;T</c>, <c>out &amp;T</c>, <c>*T</c>, <c>mut *T</c>) or rvalue reference (<c>&amp;&amp;T</c>, <c>mut &amp;&amp;T</c>, <c>**T</c>, <c>mut **T</c>).
/// </summary>
internal sealed class AliasSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Alias;
    public TypeRef TargetType { get; }
    public bool IsMutable { get; }
    public bool IsUnsafe { get; }
    public bool IsRValue { get; }
    public bool IsOut { get; }
    public LifetimeRef Lifetime { get; }

    public override bool IsResolved => TargetType.IsResolved;
    public override bool IsError => TargetType.IsError;

    /// <summary>
    /// Initializes a new <see cref="AliasSemanticType"/> wrapping <paramref name="targetType"/>.
    /// </summary>
    /// <param name="targetType">The aliased underlying storage type.</param>
    /// <param name="isMutable">Whether the alias grants mutable access.</param>
    /// <param name="isUnsafe">Whether the alias uses unsafe pointer-alias (<c>*</c>/<c>**</c>) syntax.</param>
    /// <param name="lifetime">Optional borrow lifetime associated with safe aliases.</param>
    /// <param name="isRValue">Whether this is an rvalue reference (<c>&amp;&amp;T</c> / <c>**T</c>).</param>
    /// <param name="isOut">Whether this is a write-first out lvalue alias (<c>out &amp;T</c>).</param>
    public AliasSemanticType(TypeRef targetType, bool isMutable = false, bool isUnsafe = false, LifetimeRef lifetime = default, bool isRValue = false, bool isOut = false)
    {
        TargetType = targetType;
        IsMutable = isMutable || isOut;
        IsUnsafe = isUnsafe;
        IsRValue = isRValue;
        IsOut = isOut;
        Lifetime = lifetime;
    }

    // Structural type identity erases regions; BorrowAnalysis / BorrowEscapeAnalysis enforce lifetime constraints.
    /// <summary>Determines structural equality with <paramref name="other"/> based on mutability, out-ness, unsafety, value category, and target type.</summary>
    public override bool Equals(SemanticType? other) =>
        other is AliasSemanticType alias &&
        IsMutable == alias.IsMutable &&
        IsOut == alias.IsOut &&
        IsUnsafe == alias.IsUnsafe &&
        IsRValue == alias.IsRValue &&
        TargetType.Equals(alias.TargetType);

    /// <summary>Computes a hash code from the kind, target type, mutability, out-ness, unsafety, and rvalue flags.</summary>
    public override int GetHashCode() => HashCode.Combine(Kind, TargetType, IsMutable, IsOut, IsUnsafe, IsRValue);

    /// <summary>Returns the display representation of this alias semantic type.</summary>
    public override string ToString() => ToDisplayString();

    /// <summary>Formats this alias type with its mutability, sigil (<c>&amp;</c>, <c>&amp;&amp;</c>, <c>*</c>, or <c>**</c>), and optional lifetime.</summary>
    public override string ToDisplayString(ResolutionContext? context = null)
    {
        string prefix = IsUnsafe ? (IsRValue ? "**" : "*") : (IsRValue ? "&&" : "&");
        string lt = !IsUnsafe && Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param ? Lifetime.ToDisplayString(context) + " " : string.Empty;
        if (IsOut)
            return $"out {prefix}{lt}{TargetType.ToDisplayString(context)}";
        return IsMutable ? $"mut {prefix}{lt}{TargetType.ToDisplayString(context)}" : $"{prefix}{lt}{TargetType.ToDisplayString(context)}";
    }
}

