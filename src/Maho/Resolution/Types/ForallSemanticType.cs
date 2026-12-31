using System;

namespace Maho.Resolution;

/// <summary>
/// Represents a higher-ranked lifetime-quantified type or trait bound (<c>for&lt;'a, 'b&gt; InnerType</c>).
/// Bound lifetimes inside <see cref="InnerType"/> use De Bruijn indices (<see cref="LifetimeKind.Bound"/>)
/// distinct from free <see cref="LifetimeKind.Param"/> handles.
/// </summary>
internal sealed class ForallSemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Forall;
    public int BoundLifetimeCount { get; }
    public TypeRef InnerType { get; }

    public override bool IsResolved => InnerType.IsResolved;
    public override bool IsError => InnerType.IsError;

    /// <summary>Initializes a higher-ranked <c>for&lt;'a, ...&gt; InnerType</c> semantic type.</summary>
    public ForallSemanticType(int boundLifetimeCount, TypeRef innerType)
    {
        BoundLifetimeCount = boundLifetimeCount;
        InnerType = innerType;
    }

    /// <inheritdoc/>
    public override bool Equals(SemanticType? other) =>
        other is ForallSemanticType f &&
        BoundLifetimeCount == f.BoundLifetimeCount &&
        InnerType.Equals(f.InnerType);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Kind, BoundLifetimeCount, InnerType);

    /// <inheritdoc/>
    public override string ToString() => Format(context: null, display: false);

    /// <inheritdoc/>
    public override string ToDisplayString(ResolutionContext? context = null) => Format(context, display: true);

    private string Format(ResolutionContext? context, bool display)
    {
        var names = new string[BoundLifetimeCount];
        for (int i = 0; i < BoundLifetimeCount; i++)
            names[i] = $"'{(char)('a' + (i % 26))}";
        string inner = display ? InnerType.ToDisplayString(context) : InnerType.ToString();
        return $"for<{string.Join(", ", names)}> {inner}";
    }
}

