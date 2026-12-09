using System;

namespace Maho.Resolution;

internal struct ScopeID : IEquatable<ScopeID>
{
    public int Value;

    /// <summary> Initializes a <see cref="ScopeID"/> wrapping an integer identifier. </summary>
    public ScopeID(int value) => Value = value;

    /// <summary> Implicitly converts a raw integer to a <see cref="ScopeID"/>. </summary>
    public static implicit operator ScopeID(int value) => new ScopeID(value);

    /// <summary> Implicitly converts a <see cref="ScopeID"/> to its underlying integer value. </summary>
    public static implicit operator int(ScopeID id) => id.Value;

    /// <summary> Checks equality between a <see cref="ScopeID"/> and an integer value. </summary>
    public static bool operator ==(ScopeID id, int value) => id.Value == value;

    /// <summary> Checks inequality between a <see cref="ScopeID"/> and an integer value. </summary>
    public static bool operator !=(ScopeID id, int value) => id.Value != value;

    /// <summary> Checks equality between an integer value and a <see cref="ScopeID"/>. </summary>
    public static bool operator ==(int value, ScopeID id) => value == id.Value;

    /// <summary> Checks inequality between an integer value and a <see cref="ScopeID"/>. </summary>
    public static bool operator !=(int value, ScopeID id) => value != id.Value;

    /// <summary> Checks equality between two <see cref="ScopeID"/> values. </summary>
    public static bool operator ==(ScopeID id, ScopeID other) => id.Equals(other);

    /// <summary> Checks inequality between two <see cref="ScopeID"/> values. </summary>
    public static bool operator !=(ScopeID id, ScopeID other) => !id.Equals(other);

    /// <inheritdoc/>
    public override readonly bool Equals(object? obj) => obj is ScopeID id && Equals(id);

    /// <inheritdoc/>
    public override readonly int GetHashCode() => Value;

    /// <inheritdoc/>
    public override readonly string ToString() => Value.ToString();

    /// <summary> Returns <see langword="true"/> if this <see cref="ScopeID"/> has the same value as <paramref name="other"/>. </summary>
    public readonly bool Equals(ScopeID other) => other.Value == Value;
}