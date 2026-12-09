using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>Represents a fixed-size inline array type (<c>T[size1, size2, ...]</c>).</summary>
internal sealed class ArraySemanticType : SemanticType
{
    public override SemanticTypeKind Kind => SemanticTypeKind.Array;
    public TypeRef ElementType { get; }
    public IReadOnlyList<Expression> Sizes { get; }
    public Expression Size => Sizes.Count > 0 ? Sizes[0] : null!;
    public int Dimension => Sizes.Count;

    public override bool IsResolved => ElementType.IsResolved;
    public override bool IsError => ElementType.IsError;

    /// <summary>
    /// Initializes a multi-dimensional <see cref="ArraySemanticType"/> with the given element type and dimension sizes.
    /// </summary>
    /// <param name="elementType">The array element type.</param>
    /// <param name="sizes">The size expressions for each dimension.</param>
    public ArraySemanticType(TypeRef elementType, IReadOnlyList<Expression> sizes)
    {
        ElementType = elementType;
        Sizes = sizes ?? throw new ArgumentNullException(nameof(sizes));
    }

    /// <summary>
    /// Initializes a single-dimensional <see cref="ArraySemanticType"/> with the given element type and size expression.
    /// </summary>
    /// <param name="elementType">The array element type.</param>
    /// <param name="size">The array length expression.</param>
    public ArraySemanticType(TypeRef elementType, Expression size)
        : this(elementType, new[] { size ?? throw new ArgumentNullException(nameof(size)) })
    {
    }

    /// <summary>Determines structural equality with <paramref name="other"/> by comparing element types and dimension size expressions.</summary>
    public override bool Equals(SemanticType? other)
    {
        if (other is not ArraySemanticType array)
            return false;

        if (!ElementType.Equals(array.ElementType))
            return false;

        if (Sizes.Count != array.Sizes.Count)
            return false;

        for (int i = 0; i < Sizes.Count; i++)
        {
            var sA = Sizes[i];
            var sB = array.Sizes[i];
            if (sA == sB || Nullable.Equals(sA.GetSpan(), sB.GetSpan()))
                continue;

            if (sA is LiteralExpression litA && sB is LiteralExpression litB && litA.Literal.Value == litB.Literal.Value)
                continue;

            if (sA is IdentifierNameExpression idA && sB is IdentifierNameExpression idB && idA.Identifier.Value == idB.Identifier.Value)
                continue;

            return false;
        }

        return true;
    }

    /// <summary>Computes a hash code from the kind, element type, and number of dimensions.</summary>
    public override int GetHashCode() => HashCode.Combine(Kind, ElementType, Sizes.Count);

    /// <summary>Formats a single array dimension size expression as source text or <c>"..."</c> when unavailable.</summary>
    internal static string FormatSize(Expression size) => size switch
    {
        LiteralExpression lit => lit.Literal.Value,
        NamedExpression named => named.Identifier.Value,
        _ when size.GetSpan() is { } span && size.GetSource() is { } source => source.ToString(span),
        _ => "..."
    };

    /// <summary>Formats all dimension size expressions joined by <c>", "</c>.</summary>
    public string FormatSizes() => string.Join(", ", Sizes.Select(FormatSize));

    /// <summary>Returns a debug string representation of this array semantic type.</summary>
    public override string ToString() => $"{ElementType}[{string.Join(", ", Sizes)}]";

    /// <summary>Formats this array type in <c>T[size1, ...]</c> syntax using <paramref name="context"/>.</summary>
    public override string ToDisplayString(ResolutionContext? context = null) =>
        $"{ElementType.ToDisplayString(context)}[{FormatSizes()}]";
}
