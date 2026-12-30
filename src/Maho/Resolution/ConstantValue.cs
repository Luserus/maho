using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Maho.Resolution;

/// <summary>Represents a compile-time constant aggregate (struct fields or tuple/array elements).</summary>
public sealed record ConstAggregateValue(
    string? TypeName,
    IReadOnlyDictionary<string, ConstantValue>? Fields = null,
    IReadOnlyList<ConstantValue>? Elements = null);

/// <summary>Tagged representation of a compile-time constant value evaluated by <c>ConstAnalysisPass</c>.</summary>
public readonly struct ConstantValue : IEquatable<ConstantValue>
{
    public ConstantValueKind Kind { get; }
    public object? Value { get; }

    public bool AsBool => Kind == ConstantValueKind.Bool ? (bool)Value! : throw new InvalidOperationException("Constant is not Bool");
    public BigInteger AsInt => Kind == ConstantValueKind.Int ? (BigInteger)Value! : throw new InvalidOperationException("Constant is not Int");
    public double AsFloat => Kind == ConstantValueKind.Float ? (double)Value! : throw new InvalidOperationException("Constant is not Float");
    public UInt128 AsFloat128Bits => Kind == ConstantValueKind.Float128 ? (UInt128)Value! : throw new InvalidOperationException("Constant is not Float128");
    public uint AsChar => Kind == ConstantValueKind.Char ? (uint)Value! : throw new InvalidOperationException("Constant is not Char");
    public string AsStr => Kind == ConstantValueKind.Str ? (string)Value! : throw new InvalidOperationException("Constant is not Str");
    public ConstAggregateValue AsAggregate => Kind == ConstantValueKind.Aggregate ? (ConstAggregateValue)Value! : throw new InvalidOperationException("Constant is not Aggregate");

    public bool IsTrue => Kind == ConstantValueKind.Bool && (bool)Value!;
    public bool IsFalse => Kind == ConstantValueKind.Bool && !(bool)Value!;

    /// <summary> Initializes a <see cref="ConstantValue"/> with the specified kind and boxed payload. </summary>
    public ConstantValue(ConstantValueKind kind, object? value)
    {
        Kind = kind;
        Value = value;
    }

    public static ConstantValue Unit => new(ConstantValueKind.Unit, null);
    /// <summary> Creates a boolean constant value. </summary>
    public static ConstantValue FromBool(bool val) => new(ConstantValueKind.Bool, val);
    /// <summary> Creates an arbitrary-precision integer constant value. </summary>
    public static ConstantValue FromInt(BigInteger val) => new(ConstantValueKind.Int, val);
    /// <summary> Creates a double-precision floating-point constant value. </summary>
    public static ConstantValue FromFloat(double val) => new(ConstantValueKind.Float, val);
    /// <summary> Creates a 128-bit IEEE-754 floating-point constant preserving exact bit pattern. </summary>
    public static ConstantValue FromFloat128Bits(UInt128 bits) => new(ConstantValueKind.Float128, bits);
    /// <summary> Creates a Unicode scalar character constant value. </summary>
    public static ConstantValue FromChar(uint val) => new(ConstantValueKind.Char, val);
    /// <summary> Creates a string constant value. </summary>
    public static ConstantValue FromStr(string val) => new(ConstantValueKind.Str, val);
    /// <summary> Creates an aggregate struct constant value from its field map. </summary>
    public static ConstantValue FromStruct(string? typeName, IReadOnlyDictionary<string, ConstantValue> fields) =>
        new(ConstantValueKind.Aggregate, new ConstAggregateValue(typeName, fields, null));
    /// <summary> Creates an aggregate sequence constant value (e.g. tuple or array) from its elements. </summary>
    public static ConstantValue FromSequence(string? kindName, IReadOnlyList<ConstantValue> elements) =>
        new(ConstantValueKind.Aggregate, new ConstAggregateValue(kindName, null, elements));
    public static ConstantValue None => default;

    /// <summary> Determines structural equality with another <see cref="ConstantValue"/>, including nested aggregates. </summary>
    public bool Equals(ConstantValue other)
    {
        if (Kind != other.Kind)
            return false;
        if (Kind == ConstantValueKind.Aggregate && Value is ConstAggregateValue a && other.Value is ConstAggregateValue b)
        {
            if (!string.Equals(a.TypeName, b.TypeName, StringComparison.Ordinal))
                return false;
            if ((a.Elements is not null) != (b.Elements is not null))
                return false;
            if (a.Elements is not null && !a.Elements.SequenceEqual(b.Elements!))
                return false;
            if ((a.Fields is not null) != (b.Fields is not null))
                return false;
            if (a.Fields is not null)
            {
                if (a.Fields.Count != b.Fields!.Count)
                    return false;
                foreach (var (k, v) in a.Fields)
                {
                    if (!b.Fields.TryGetValue(k, out var ov) || !v.Equals(ov))
                        return false;
                }
            }
            return true;
        }
        return Equals(Value, other.Value);
    }

    /// <summary> Determines equality with an arbitrary object. </summary>
    public override bool Equals(object? obj) =>
        obj is ConstantValue other && Equals(other);

    /// <summary> Returns a hash code combining the value kind and payload. </summary>
    public override int GetHashCode() =>
        HashCode.Combine(Kind, Value);

    /// <summary> Formats this constant value as a human-readable Maho literal representation. </summary>
    public override string ToString() => Kind switch
    {
        ConstantValueKind.Unit => "()",
        ConstantValueKind.Bool => ((bool)Value!).ToString().ToLowerInvariant(),
        ConstantValueKind.Int => ((BigInteger)Value!).ToString(),
        ConstantValueKind.Float => ((double)Value!).ToString("R"),
        ConstantValueKind.Float128 => $"0x{(UInt128)Value!:X32}",
        ConstantValueKind.Char => $"'{char.ConvertFromUtf32((int)(uint)Value!)}'",
        ConstantValueKind.Str => $"\"{Value}\"",
        ConstantValueKind.Aggregate => Value?.ToString() ?? "<aggregate>",
        _ => "<none>"
    };

    /// <summary> Compares two <see cref="ConstantValue"/> instances for structural equality. </summary>
    public static bool operator ==(ConstantValue left, ConstantValue right) => left.Equals(right);
    /// <summary> Compares two <see cref="ConstantValue"/> instances for structural inequality. </summary>
    public static bool operator !=(ConstantValue left, ConstantValue right) => !left.Equals(right);
}
