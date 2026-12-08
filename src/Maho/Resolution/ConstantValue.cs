using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace Maho.Resolution;

public sealed record ConstAggregateValue(
    string? TypeName,
    IReadOnlyDictionary<string, ConstantValue>? Fields = null,
    IReadOnlyList<ConstantValue>? Elements = null);

public readonly struct ConstantValue : IEquatable<ConstantValue>
{
    public ConstantValueKind Kind { get; }
    public object? Value { get; }

    public bool AsBool => Kind == ConstantValueKind.Bool ? (bool)Value! : throw new InvalidOperationException("Constant is not Bool");
    public BigInteger AsInt => Kind == ConstantValueKind.Int ? (BigInteger)Value! : throw new InvalidOperationException("Constant is not Int");
    public double AsFloat => Kind == ConstantValueKind.Float ? (double)Value! : throw new InvalidOperationException("Constant is not Float");
    public uint AsChar => Kind == ConstantValueKind.Char ? (uint)Value! : throw new InvalidOperationException("Constant is not Char");
    public string AsStr => Kind == ConstantValueKind.Str ? (string)Value! : throw new InvalidOperationException("Constant is not Str");
    public ConstAggregateValue AsAggregate => Kind == ConstantValueKind.Aggregate ? (ConstAggregateValue)Value! : throw new InvalidOperationException("Constant is not Aggregate");

    public bool IsTrue => Kind == ConstantValueKind.Bool && (bool)Value!;
    public bool IsFalse => Kind == ConstantValueKind.Bool && !(bool)Value!;

    public ConstantValue(ConstantValueKind kind, object? value)
    {
        Kind = kind;
        Value = value;
    }

    public static ConstantValue Unit => new(ConstantValueKind.Unit, null);
    public static ConstantValue FromBool(bool val) => new(ConstantValueKind.Bool, val);
    public static ConstantValue FromInt(BigInteger val) => new(ConstantValueKind.Int, val);
    public static ConstantValue FromFloat(double val) => new(ConstantValueKind.Float, val);
    public static ConstantValue FromChar(uint val) => new(ConstantValueKind.Char, val);
    public static ConstantValue FromStr(string val) => new(ConstantValueKind.Str, val);
    public static ConstantValue FromStruct(string? typeName, IReadOnlyDictionary<string, ConstantValue> fields) =>
        new(ConstantValueKind.Aggregate, new ConstAggregateValue(typeName, fields, null));
    public static ConstantValue FromSequence(string? kindName, IReadOnlyList<ConstantValue> elements) =>
        new(ConstantValueKind.Aggregate, new ConstAggregateValue(kindName, null, elements));
    public static ConstantValue None => default;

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

    public override bool Equals(object? obj) =>
        obj is ConstantValue other && Equals(other);

    public override int GetHashCode() =>
        HashCode.Combine(Kind, Value);

    public override string ToString() => Kind switch
    {
        ConstantValueKind.Unit => "()",
        ConstantValueKind.Bool => ((bool)Value!).ToString().ToLowerInvariant(),
        ConstantValueKind.Int => ((BigInteger)Value!).ToString(),
        ConstantValueKind.Float => ((double)Value!).ToString("R"),
        ConstantValueKind.Char => $"'{char.ConvertFromUtf32((int)(uint)Value!)}'",
        ConstantValueKind.Str => $"\"{Value}\"",
        ConstantValueKind.Aggregate => Value?.ToString() ?? "<aggregate>",
        _ => "<none>"
    };

    public static bool operator ==(ConstantValue left, ConstantValue right) => left.Equals(right);
    public static bool operator !=(ConstantValue left, ConstantValue right) => !left.Equals(right);
}
