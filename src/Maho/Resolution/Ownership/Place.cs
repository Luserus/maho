using System;
using System.Collections.Generic;
using System.Linq;

namespace Maho.Resolution.Ownership;

/// <summary>
/// A named storage location and optional projections.  A place is deliberately independent of
/// syntax: it is the unit used by move, borrow, and drop analyses.
/// </summary>
internal readonly struct Place : IEquatable<Place>
{
    /// <summary>
    /// The declared storage symbol.  This is intentionally a symbol object rather than a
    /// <see cref="SymbolHandle"/>: local handles are indexed within their owning function and
    /// therefore are not compilation-global identities.
    /// </summary>
    private readonly PlaceProjection[] projections;
    public Symbol Root { get; }
    public IReadOnlyList<PlaceProjection> Projections => projections ?? [];

    /// <summary>
    /// Initializes a <see cref="Place"/> from a root storage symbol and optional projection chain.
    /// </summary>
    /// <param name="root">The declared storage root symbol.</param>
    /// <param name="projections">Optional field, index, or dereference projections applied to <paramref name="root"/>.</param>
    public Place(Symbol root, IReadOnlyList<PlaceProjection>? projections = null)
    {
        Root = root;
        this.projections = projections switch
        {
            null or { Count: 0 } => [],
            PlaceProjection[] arr => arr,
            _ => [.. projections]
        };
    }

    private Place Append(PlaceProjection next)
    {
        var current = projections ?? [];
        if (current.Length == 0)
            return new Place(Root, [next]);

        var copy = new PlaceProjection[current.Length + 1];
        Array.Copy(current, copy, current.Length);
        copy[^1] = next;
        return new Place(Root, copy);
    }

    /// <summary>Extends this place with a field projection while retaining the same storage root.</summary>
    public Place ProjectField(SymbolHandle field) => Append(PlaceProjection.ForField(field));

    /// <summary>Extends this place with a 0-based tuple element projection.</summary>
    public Place ProjectTupleElement(int elementIndex) => Append(PlaceProjection.ForTupleElement(elementIndex));

    /// <summary>
    /// Extends this place with an index projection. Passing a non-negative <paramref name="constantIndex"/>
    /// enables disjointness proofs (e.g. <c>arr[0]</c> vs <c>arr[1]</c>); <c>-1</c> stays conservative.
    /// </summary>
    public Place ProjectIndex(int constantIndex = -1) => Append(PlaceProjection.Index(constantIndex));

    /// <summary>Extends this place through a reference dereference (<paramref name="isCustomDeref"/> marks overloaded smart-pointer deref).</summary>
    public Place Dereference(bool isCustomDeref = false) => Append(PlaceProjection.Dereference(isCustomDeref));

    /// <summary>Determines whether this place has the same root symbol and projection sequence as <paramref name="other"/>.</summary>
    public bool Equals(Place other)
    {
        if (Root != other.Root)
            return false;

        var left = projections ?? [];
        var right = other.projections ?? [];
        if (left.Length != right.Length)
            return false;
        if (left.Length == 0)
            return true;

        for (int i = 0; i < left.Length; i++)
        {
            if (left[i] != right[i])
                return false;
        }
        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is Place other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var current = projections ?? [];
        if (current.Length == 0)
            return Root?.GetHashCode() ?? 0;

        var hash = new HashCode();
        hash.Add(Root);
        for (int i = 0; i < current.Length; i++)
            hash.Add(current[i]);
        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public override string ToString() => Projections.Count == 0
        ? Root?.ToString() ?? "<invalid-place>"
        : $"{Root}{string.Concat(Projections.Select(static p => p.ToString()))}";
}

/// <summary>One field, tuple element, index, or dereference step below a place root.</summary>
internal readonly record struct PlaceProjection(PlaceProjectionKind Kind, SymbolHandle? Field, int TupleElementIndex = -1, int ConstantIndex = -1, bool IsCustomDeref = false)
{
    /// <summary>Creates a field-access projection for <paramref name="field"/>.</summary>
    public static PlaceProjection ForField(SymbolHandle field) => new(PlaceProjectionKind.Field, field);

    /// <summary>Creates a 0-based tuple-element projection.</summary>
    public static PlaceProjection ForTupleElement(int index) => new(PlaceProjectionKind.TupleElement, null, index);

    /// <summary>Creates an element-index projection, optionally tagged with a compile-time constant index.</summary>
    public static PlaceProjection Index(int constantIndex = -1) => new(PlaceProjectionKind.Index, null, -1, constantIndex);

    /// <summary>Creates a pointer or reference dereference projection.</summary>
    public static PlaceProjection Dereference(bool isCustomDeref = false) => new(PlaceProjectionKind.Dereference, null, -1, -1, isCustomDeref);

    /// <inheritdoc />
    public override string ToString() => Kind switch
    {
        PlaceProjectionKind.Field => $".{Field}",
        PlaceProjectionKind.TupleElement => $".item{TupleElementIndex + 1}",
        PlaceProjectionKind.Index => ConstantIndex >= 0 ? $"[{ConstantIndex}]" : "[]",
        PlaceProjectionKind.Dereference => "*",
        _ => string.Empty
    };
}

internal enum PlaceProjectionKind : byte
{
    Field,
    TupleElement,
    Index,
    Dereference
}
