using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace EishoCodec.Heaps;

/// <summary>Typed constant value tags used in <c>CustomAttribute.ValueBlob</c>.</summary>
public enum AttrValueTag : byte
{
    Unit = 0x00,
    Bool = 0x01,
    I8 = 0x02,
    U8 = 0x03,
    I16 = 0x04,
    U16 = 0x05,
    I32 = 0x06,
    U32 = 0x07,
    I64 = 0x08,
    U64 = 0x09,
    I128 = 0x0A,
    U128 = 0x0B,
    F32 = 0x0C,
    F64 = 0x0D,
    Char = 0x0E,
    Str = 0x0F,
    Type = 0x10,
    Enum = 0x11,
    Array = 0x12,
    NestedAttr = 0x13,
    BigInt = 0x14
}

public sealed record AttrTypedValue(AttrValueTag Tag, object? Value, MetaToken TypeToken = default)
{
    public static AttrTypedValue Unit { get; } = new(AttrValueTag.Unit, null);
    public static AttrTypedValue FromBool(bool v) => new(AttrValueTag.Bool, v);
    public static AttrTypedValue FromI8(sbyte v) => new(AttrValueTag.I8, v);
    public static AttrTypedValue FromU8(byte v) => new(AttrValueTag.U8, v);
    public static AttrTypedValue FromI16(short v) => new(AttrValueTag.I16, v);
    public static AttrTypedValue FromU16(ushort v) => new(AttrValueTag.U16, v);
    public static AttrTypedValue FromI32(int v) => new(AttrValueTag.I32, v);
    public static AttrTypedValue FromU32(uint v) => new(AttrValueTag.U32, v);
    public static AttrTypedValue FromI64(long v) => new(AttrValueTag.I64, v);
    public static AttrTypedValue FromU64(ulong v) => new(AttrValueTag.U64, v);
    public static AttrTypedValue FromI128(Int128 v) => new(AttrValueTag.I128, v);
    public static AttrTypedValue FromU128(UInt128 v) => new(AttrValueTag.U128, v);
    public static AttrTypedValue FromF32(float v) => new(AttrValueTag.F32, v);
    public static AttrTypedValue FromF64(double v) => new(AttrValueTag.F64, v);
    public static AttrTypedValue FromChar(uint unicodeScalar) => new(AttrValueTag.Char, unicodeScalar);
    public static AttrTypedValue FromStr(uint userStringOffset) => new(AttrValueTag.Str, userStringOffset);
    public static AttrTypedValue FromType(uint typeSigBlobOffset) => new(AttrValueTag.Type, typeSigBlobOffset);
    public static AttrTypedValue FromEnum(MetaToken enumToken, AttrTypedValue underlying) => new(AttrValueTag.Enum, underlying, enumToken);
    public static AttrTypedValue FromArray(IReadOnlyList<AttrTypedValue> items) => new(AttrValueTag.Array, items);
    public static AttrTypedValue FromNestedAttr(MetaToken attrToken, CustomAttributeValue payload) => new(AttrValueTag.NestedAttr, payload, attrToken);
    public static AttrTypedValue FromBigInt(BigInteger value) => new(AttrValueTag.BigInt, value);
}

public sealed record AttrNamedArg(byte MemberKind, uint NameStrOffset, AttrTypedValue Value);

public sealed record CustomAttributeValue(
    ushort Version,
    IReadOnlyList<AttrTypedValue> PositionalArgs,
    IReadOnlyList<AttrNamedArg> NamedArgs);

/// <summary>Encodes and decodes <c>CustomAttribute.ValueBlob</c> payloads (including <c>[module: Attribute(...)]</c>).</summary>
public static class CustomAttributeCodec
{
    public const ushort CurrentVersion = 1;

    public static byte[] Encode(CustomAttributeValue value)
    {
        var buffer = new List<byte>();
        EncodeInto(buffer, value);
        return [.. buffer];
    }

    public static CustomAttributeValue Decode(ReadOnlySpan<byte> data)
    {
        int pos = 0;
        var value = DecodeFrom(data, ref pos);
        if (pos != data.Length)
            throw new InvalidDataException($"Trailing bytes in CustomAttribute value blob ({data.Length - pos} unexpected bytes).");
        return value;
    }

    private static void EncodeInto(List<byte> buffer, CustomAttributeValue value)
    {
        WriteU16(buffer, value.Version);
        VarInt.WriteUInt32(buffer, (uint)value.PositionalArgs.Count);
        foreach (var arg in value.PositionalArgs)
            EncodeTypedValue(buffer, arg, writeTag: true);

        VarInt.WriteUInt32(buffer, (uint)value.NamedArgs.Count);
        foreach (var named in value.NamedArgs)
        {
            buffer.Add(named.MemberKind);
            VarInt.WriteUInt32(buffer, named.NameStrOffset);
            EncodeTypedValue(buffer, named.Value, writeTag: true);
        }
    }

    private static void EncodeTypedValue(List<byte> buffer, AttrTypedValue tv, bool writeTag)
    {
        if (writeTag)
            buffer.Add((byte)tv.Tag);

        switch (tv.Tag)
        {
            case AttrValueTag.Unit:
                break;
            case AttrValueTag.Bool:
                buffer.Add((bool)tv.Value! ? (byte)1 : (byte)0);
                break;
            case AttrValueTag.I8:
                buffer.Add(unchecked((byte)(sbyte)tv.Value!));
                break;
            case AttrValueTag.U8:
                buffer.Add((byte)tv.Value!);
                break;
            case AttrValueTag.I16:
                WriteU16(buffer, unchecked((ushort)(short)tv.Value!));
                break;
            case AttrValueTag.U16:
                WriteU16(buffer, (ushort)tv.Value!);
                break;
            case AttrValueTag.I32:
                WriteU32(buffer, unchecked((uint)(int)tv.Value!));
                break;
            case AttrValueTag.U32:
                WriteU32(buffer, (uint)tv.Value!);
                break;
            case AttrValueTag.I64:
                WriteU64(buffer, unchecked((ulong)(long)tv.Value!));
                break;
            case AttrValueTag.U64:
                WriteU64(buffer, (ulong)tv.Value!);
                break;
            case AttrValueTag.I128:
            {
                Span<byte> b = stackalloc byte[16];
                var v = (Int128)tv.Value!;
                BinaryPrimitives.WriteInt128LittleEndian(b, v);
                buffer.AddRange(b);
                break;
            }
            case AttrValueTag.U128:
            {
                Span<byte> b = stackalloc byte[16];
                var v = (UInt128)tv.Value!;
                BinaryPrimitives.WriteUInt128LittleEndian(b, v);
                buffer.AddRange(b);
                break;
            }
            case AttrValueTag.F32:
                WriteU32(buffer, (uint)BitConverter.SingleToInt32Bits((float)tv.Value!));
                break;
            case AttrValueTag.F64:
                WriteU64(buffer, (ulong)BitConverter.DoubleToInt64Bits((double)tv.Value!));
                break;
            case AttrValueTag.Char:
                WriteU32(buffer, (uint)tv.Value!);
                break;
            case AttrValueTag.Str:
            case AttrValueTag.Type:
                VarInt.WriteUInt32(buffer, (uint)tv.Value!);
                break;
            case AttrValueTag.Enum:
                VarInt.WriteUInt32(buffer, tv.TypeToken.Raw);
                EncodeTypedValue(buffer, (AttrTypedValue)tv.Value!, writeTag: true);
                break;
            case AttrValueTag.Array:
            {
                var items = (IReadOnlyList<AttrTypedValue>)tv.Value!;
                VarInt.WriteUInt32(buffer, (uint)items.Count);
                byte elemTag = 0xFF;
                if (items.Count > 0)
                {
                    bool allSame = true;
                    var first = items[0].Tag;
                    for (int i = 1; i < items.Count; i++)
                    {
                        if (items[i].Tag != first)
                        {
                            allSame = false;
                            break;
                        }
                    }
                    if (allSame)
                        elemTag = (byte)first;
                }
                buffer.Add(elemTag);
                bool perElemTag = elemTag == 0xFF;
                foreach (var item in items)
                    EncodeTypedValue(buffer, item, writeTag: perElemTag);
                break;
            }
            case AttrValueTag.NestedAttr:
                VarInt.WriteUInt32(buffer, tv.TypeToken.Raw);
                EncodeInto(buffer, (CustomAttributeValue)tv.Value!);
                break;
            case AttrValueTag.BigInt:
            {
                var bi = (BigInteger)tv.Value!;
                byte[] bytes = bi.ToByteArray(isUnsigned: false, isBigEndian: false);
                VarInt.WriteUInt32(buffer, (uint)bytes.Length);
                buffer.AddRange(bytes);
                break;
            }
            default:
                throw new InvalidDataException($"Unsupported attribute value tag 0x{(byte)tv.Tag:X2}.");
        }
    }

    private static CustomAttributeValue DecodeFrom(ReadOnlySpan<byte> data, ref int pos)
    {
        ushort version = ReadU16(data, ref pos);
        if (version != CurrentVersion)
            throw new InvalidDataException($"Unsupported CustomAttribute value version {version}.");

        uint posCount = VarInt.ReadUInt32(data, ref pos);
        var positional = new AttrTypedValue[posCount];
        for (uint i = 0; i < posCount; i++)
            positional[i] = DecodeTypedValue(data, ref pos, explicitTag: null);

        uint namedCount = VarInt.ReadUInt32(data, ref pos);
        var named = new AttrNamedArg[namedCount];
        for (uint i = 0; i < namedCount; i++)
        {
            if ((uint)pos >= (uint)data.Length)
                throw new InvalidDataException("Truncated named attribute argument.");
            byte kind = data[pos++];
            uint nameOff = VarInt.ReadUInt32(data, ref pos);
            var val = DecodeTypedValue(data, ref pos, explicitTag: null);
            named[i] = new AttrNamedArg(kind, nameOff, val);
        }

        return new CustomAttributeValue(version, positional, named);
    }

    private static AttrTypedValue DecodeTypedValue(ReadOnlySpan<byte> data, ref int pos, AttrValueTag? explicitTag)
    {
        AttrValueTag tag;
        if (explicitTag.HasValue)
        {
            tag = explicitTag.Value;
        }
        else
        {
            if ((uint)pos >= (uint)data.Length)
                throw new InvalidDataException("Truncated attribute value tag.");
            tag = (AttrValueTag)data[pos++];
        }

        return tag switch
        {
            AttrValueTag.Unit => AttrTypedValue.Unit,
            AttrValueTag.Bool => AttrTypedValue.FromBool(ReadByte(data, ref pos) != 0),
            AttrValueTag.I8 => AttrTypedValue.FromI8(unchecked((sbyte)ReadByte(data, ref pos))),
            AttrValueTag.U8 => AttrTypedValue.FromU8(ReadByte(data, ref pos)),
            AttrValueTag.I16 => AttrTypedValue.FromI16(unchecked((short)ReadU16(data, ref pos))),
            AttrValueTag.U16 => AttrTypedValue.FromU16(ReadU16(data, ref pos)),
            AttrValueTag.I32 => AttrTypedValue.FromI32(unchecked((int)ReadU32(data, ref pos))),
            AttrValueTag.U32 => AttrTypedValue.FromU32(ReadU32(data, ref pos)),
            AttrValueTag.I64 => AttrTypedValue.FromI64(unchecked((long)ReadU64(data, ref pos))),
            AttrValueTag.U64 => AttrTypedValue.FromU64(ReadU64(data, ref pos)),
            AttrValueTag.I128 => AttrTypedValue.FromI128(ReadI128(data, ref pos)),
            AttrValueTag.U128 => AttrTypedValue.FromU128(ReadU128(data, ref pos)),
            AttrValueTag.F32 => AttrTypedValue.FromF32(BitConverter.Int32BitsToSingle(unchecked((int)ReadU32(data, ref pos)))),
            AttrValueTag.F64 => AttrTypedValue.FromF64(BitConverter.Int64BitsToDouble(unchecked((long)ReadU64(data, ref pos)))),
            AttrValueTag.Char => AttrTypedValue.FromChar(ReadU32(data, ref pos)),
            AttrValueTag.Str => AttrTypedValue.FromStr(VarInt.ReadUInt32(data, ref pos)),
            AttrValueTag.Type => AttrTypedValue.FromType(VarInt.ReadUInt32(data, ref pos)),
            AttrValueTag.Enum => DecodeEnum(data, ref pos),
            AttrValueTag.Array => DecodeArray(data, ref pos),
            AttrValueTag.NestedAttr => DecodeNestedAttr(data, ref pos),
            AttrValueTag.BigInt => DecodeBigInt(data, ref pos),
            _ => throw new InvalidDataException($"Unknown attribute value tag 0x{(byte)tag:X2}.")
        };
    }

    private static AttrTypedValue DecodeEnum(ReadOnlySpan<byte> data, ref int pos)
    {
        var tok = new MetaToken(VarInt.ReadUInt32(data, ref pos));
        var inner = DecodeTypedValue(data, ref pos, explicitTag: null);
        return AttrTypedValue.FromEnum(tok, inner);
    }

    private static AttrTypedValue DecodeArray(ReadOnlySpan<byte> data, ref int pos)
    {
        uint count = VarInt.ReadUInt32(data, ref pos);
        byte elemTagByte = ReadByte(data, ref pos);
        AttrValueTag? elemTag = elemTagByte == 0xFF ? null : (AttrValueTag)elemTagByte;
        var items = new AttrTypedValue[count];
        for (uint i = 0; i < count; i++)
            items[i] = DecodeTypedValue(data, ref pos, elemTag);
        return AttrTypedValue.FromArray(items);
    }

    private static AttrTypedValue DecodeNestedAttr(ReadOnlySpan<byte> data, ref int pos)
    {
        var tok = new MetaToken(VarInt.ReadUInt32(data, ref pos));
        var nested = DecodeFrom(data, ref pos);
        return AttrTypedValue.FromNestedAttr(tok, nested);
    }

    private static AttrTypedValue DecodeBigInt(ReadOnlySpan<byte> data, ref int pos)
    {
        uint len = VarInt.ReadUInt32(data, ref pos);
        if ((ulong)pos + len > (ulong)data.Length)
            throw new InvalidDataException("Truncated BigInt payload.");
        var value = new BigInteger(data.Slice(pos, (int)len), isUnsigned: false, isBigEndian: false);
        pos += (int)len;
        return AttrTypedValue.FromBigInt(value);
    }

    private static void WriteU16(List<byte> buffer, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        buffer.AddRange(b);
    }

    private static void WriteU32(List<byte> buffer, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        buffer.AddRange(b);
    }

    private static void WriteU64(List<byte> buffer, ulong v)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        buffer.AddRange(b);
    }

    private static byte ReadByte(ReadOnlySpan<byte> data, ref int pos)
    {
        if ((uint)pos >= (uint)data.Length)
            throw new InvalidDataException("Truncated byte.");
        return data[pos++];
    }

    private static ushort ReadU16(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos + 2 > data.Length)
            throw new InvalidDataException("Truncated UInt16.");
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static uint ReadU32(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos + 4 > data.Length)
            throw new InvalidDataException("Truncated UInt32.");
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static ulong ReadU64(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos + 8 > data.Length)
            throw new InvalidDataException("Truncated UInt64.");
        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(pos, 8));
        pos += 8;
        return v;
    }

    private static Int128 ReadI128(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos + 16 > data.Length)
            throw new InvalidDataException("Truncated Int128.");
        var v = BinaryPrimitives.ReadInt128LittleEndian(data.Slice(pos, 16));
        pos += 16;
        return v;
    }

    private static UInt128 ReadU128(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos + 16 > data.Length)
            throw new InvalidDataException("Truncated UInt128.");
        var v = BinaryPrimitives.ReadUInt128LittleEndian(data.Slice(pos, 16));
        pos += 16;
        return v;
    }

    /// <summary>Formats a decoded <see cref="CustomAttributeValue"/> cleanly for human inspection.</summary>
    public static string Format(
        CustomAttributeValue value,
        Func<uint, string>? stringResolver = null,
        Func<uint, string>? userStringResolver = null,
        Func<uint, string>? typeSigResolver = null,
        Func<MetaToken, string>? tokenResolver = null)
    {
        var sb = new StringBuilder();
        sb.Append('(');
        bool first = true;
        foreach (var p in value.PositionalArgs)
        {
            if (!first) sb.Append(", ");
            first = false;
            FormatValue(sb, p, stringResolver, userStringResolver, typeSigResolver, tokenResolver);
        }
        foreach (var n in value.NamedArgs)
        {
            if (!first) sb.Append(", ");
            first = false;
            string name = stringResolver?.Invoke(n.NameStrOffset) ?? $"str#{n.NameStrOffset}";
            sb.Append(name).Append(" = ");
            FormatValue(sb, n.Value, stringResolver, userStringResolver, typeSigResolver, tokenResolver);
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static void FormatValue(
        StringBuilder sb,
        AttrTypedValue tv,
        Func<uint, string>? stringResolver,
        Func<uint, string>? userStringResolver,
        Func<uint, string>? typeSigResolver,
        Func<MetaToken, string>? tokenResolver)
    {
        switch (tv.Tag)
        {
            case AttrValueTag.Unit: sb.Append("()"); break;
            case AttrValueTag.Bool: sb.Append((bool)tv.Value! ? "true" : "false"); break;
            case AttrValueTag.Char: sb.Append($"'\\u{(uint)tv.Value!:X}'"); break;
            case AttrValueTag.Str:
            {
                uint off = (uint)tv.Value!;
                string s = userStringResolver?.Invoke(off) ?? $"us#{off}";
                sb.Append('"').Append(s.Replace("\"", "\\\"")).Append('"');
                break;
            }
            case AttrValueTag.Type:
            {
                uint off = (uint)tv.Value!;
                sb.Append("typeof(").Append(typeSigResolver?.Invoke(off) ?? $"blob#{off}").Append(')');
                break;
            }
            case AttrValueTag.Enum:
                sb.Append(tokenResolver?.Invoke(tv.TypeToken) ?? tv.TypeToken.ToNamedString()).Append('(');
                FormatValue(sb, (AttrTypedValue)tv.Value!, stringResolver, userStringResolver, typeSigResolver, tokenResolver);
                sb.Append(')');
                break;
            case AttrValueTag.Array:
            {
                var items = (IReadOnlyList<AttrTypedValue>)tv.Value!;
                sb.Append('[');
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    FormatValue(sb, items[i], stringResolver, userStringResolver, typeSigResolver, tokenResolver);
                }
                sb.Append(']');
                break;
            }
            case AttrValueTag.NestedAttr:
                sb.Append(tokenResolver?.Invoke(tv.TypeToken) ?? tv.TypeToken.ToNamedString());
                sb.Append(Format((CustomAttributeValue)tv.Value!, stringResolver, userStringResolver, typeSigResolver, tokenResolver));
                break;
            default:
                sb.Append(tv.Value);
                break;
        }
    }
}

