using System;

namespace Maho.Resolution;

/// <summary>Dense integer identifier uniquely referencing a symbol within a compilation's symbol table.</summary>
internal readonly struct SymbolID : IEquatable<SymbolID>
{
    public readonly int Value;

    /// <summary>Initializes a new <see cref="SymbolID"/> with the specified raw integer identifier.</summary>
    public SymbolID(int value)
    {
        Value = value;
    }

    /// <summary>Converts a raw integer identifier to a <see cref="SymbolID"/>.</summary>
    public static implicit operator SymbolID(int value) => new SymbolID(value);

    /// <summary>Converts a <see cref="SymbolID"/> to its underlying raw integer value.</summary>
    public static implicit operator int(SymbolID id) => id.Value;

    /// <summary>Checks whether a <see cref="SymbolID"/> equals a raw integer identifier.</summary>
    public static bool operator ==(SymbolID id, int value) => id.Value == value;

    /// <summary>Checks whether a <see cref="SymbolID"/> differs from a raw integer identifier.</summary>
    public static bool operator !=(SymbolID id, int value) => id.Value != value;

    /// <summary>Checks whether a raw integer identifier equals a <see cref="SymbolID"/>.</summary>
    public static bool operator ==(int value, SymbolID id) => value == id.Value;

    /// <summary>Checks whether a raw integer identifier differs from a <see cref="SymbolID"/>.</summary>
    public static bool operator !=(int value, SymbolID id) => value != id.Value;

    /// <summary>Checks whether two <see cref="SymbolID"/> values are equal.</summary>
    public static bool operator ==(SymbolID id, SymbolID other) => id.Equals(other);

    /// <summary>Checks whether two <see cref="SymbolID"/> values are not equal.</summary>
    public static bool operator !=(SymbolID id, SymbolID other) => !id.Equals(other);

    /// <summary>Determines whether the specified object is a <see cref="SymbolID"/> with the same value.</summary>
    public override bool Equals(object? obj) => obj is SymbolID id && Equals(id);

    /// <summary>Returns the raw identifier value as the hash code.</summary>
    public override int GetHashCode() => Value;

    /// <summary>Returns the string representation of the underlying identifier value.</summary>
    public override string ToString() => Value.ToString();

    /// <summary>Determines whether this <see cref="SymbolID"/> has the same value as <paramref name="other"/>.</summary>
    public bool Equals(SymbolID other) => other.Value == Value;
}