using System;
using System.Collections.Generic;
using System.Linq;

namespace Maho.Resolution;

/// <summary>Unqualified or dot-qualified sequence of <see cref="SymbolPart"/> name segments.</summary>
internal readonly struct SymbolName : IEquatable<SymbolName>
{
    private readonly SymbolPart[] parts;

    public int Count => parts?.Length ?? 0;

    public bool IsQualified => Count > 1;

    public SymbolPart this[int index] => parts[index];

    public SymbolPart First => parts[0];

    public SymbolPart Last => parts[^1];

    public IReadOnlyList<SymbolPart> Parts => parts ?? [];

    /// <summary>Initializes a new <see cref="SymbolName"/> from an array of qualified <see cref="SymbolPart"/> segments.</summary>
    public SymbolName(SymbolPart[] parts) => this.parts = parts;

    /// <summary>Initializes a new unqualified <see cref="SymbolName"/> containing a single <see cref="SymbolPart"/>.</summary>
    public SymbolName(SymbolPart part) : this([part]) { }

    /// <summary>Determines whether this <see cref="SymbolName"/> matches <paramref name="other"/> segment by segment.</summary>
    public bool Equals(SymbolName other)
    {
        if (parts is null && other.parts is null) return true;
        if (parts is null || other.parts is null) return false;
        if (parts.Length != other.parts.Length) return false;

        for (int i = 0; i < parts.Length; i++)
        {
            if (!parts[i].Equals(other.parts[i]))
                return false;
        }

        return true;
    }

    /// <summary>Determines whether the specified object is an equal <see cref="SymbolName"/>.</summary>
    public override bool Equals(object? obj) => obj is SymbolName other && Equals(other);

    /// <summary>Computes a hash code over all segments in this <see cref="SymbolName"/>.</summary>
    public override int GetHashCode()
    {
        if (parts is null) return 0;
        var hash = new HashCode();
        for (int i = 0; i < parts.Length; i++)
            hash.Add(parts[i]);
        return hash.ToHashCode();
    }

    /// <summary>Checks whether two <see cref="SymbolName"/> instances are equal.</summary>
    public static bool operator ==(SymbolName left, SymbolName right) => left.Equals(right);

    /// <summary>Checks whether two <see cref="SymbolName"/> instances are not equal.</summary>
    public static bool operator !=(SymbolName left, SymbolName right) => !left.Equals(right);

    /// <summary>Formats all symbol parts joined by <c>.</c> for user-facing display.</summary>
    public string ToDisplayString() => parts is null ? string.Empty : string.Join('.', parts.Select(p => p.ToDisplayString()));

    /// <summary>Returns the dot-joined display representation of this symbol name.</summary>
    public override string ToString() => ToDisplayString();
}