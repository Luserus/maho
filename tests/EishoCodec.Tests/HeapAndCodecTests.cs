using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using EishoCodec;
using EishoCodec.Heaps;
using Xunit;

namespace EishoCodec.Tests;

public sealed class HeapAndCodecTests
{
    [Fact]
    public void VarIntRoundTripsAndRejectsOverflowOrTruncation()
    {
        uint[] values = [0, 1, 127, 128, 16383, 16384, 0x00FF_FFFFu, uint.MaxValue];
        var buf = new List<byte>();
        foreach (uint v in values)
            VarInt.WriteUInt32(buf, v);

        var span = buf.ToArray().AsSpan();
        int pos = 0;
        foreach (uint expected in values)
            Assert.Equal(expected, VarInt.ReadUInt32(span, ref pos));
        Assert.Equal(span.Length, pos);

        byte[] truncated = [0x80];
        int tp = 0;
        Assert.False(VarInt.TryReadUInt32(truncated, ref tp, out _));

        byte[] overflow = [0x80, 0x80, 0x80, 0x80, 0x10];
        int op = 0;
        Assert.False(VarInt.TryReadUInt32(overflow, ref op, out _));
    }

    [Fact]
    public void StringAndBlobHeapsDeduplicateAndPreserveEmbeddedNulls()
    {
        var sh = new StringHeapBuilder();
        Assert.Equal(0u, sh.Add(string.Empty));
        uint a1 = sh.Add("Point");
        uint a2 = sh.Add("Point");
        uint b = sh.Add("hello\0world");
        uint longStr = sh.Add(new string('x', 200));

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);

        var sr = new StringHeapReader(sh.ToBytes());
        Assert.Equal(string.Empty, sr.GetString(0));
        Assert.Equal("Point", sr.GetString(a1));
        Assert.True(sr.EqualsUtf8(a1, "Point"u8));
        Assert.False(sr.EqualsUtf8(a1, "Poin"u8));
        Assert.Equal("hello\0world", sr.GetString(b));
        Assert.Equal(200, sr.GetString(longStr).Length);

        var bh = new BlobHeapBuilder();
        uint o1 = bh.Add([1, 2, 3, 4]);
        uint o2 = bh.Add([1, 2, 3, 4]);
        uint o3 = bh.Add([4, 3, 2, 1]);
        Assert.Equal(0u, bh.Add([]));
        Assert.Equal(o1, o2);
        Assert.NotEqual(o1, o3);

        var br = new BlobHeapReader(bh.ToBytes());
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, br.GetBlob(o1).ToArray());
        Assert.Equal(new byte[] { 4, 3, 2, 1 }, br.GetBlob(o3).ToArray());
    }

    [Fact]
    public void IlStreamBuilderSeparatesConcreteAndOpenGenericTails()
    {
        var il = new IlStreamBuilder();
        var (cOff, cLen) = il.AppendConcrete([0x01, 0x02, 0x03]);
        var (gOff, gLen) = il.AppendOpenGeneric([0xAA, 0xBB]);

        Assert.Equal(0u, cOff);
        Assert.Equal(3u, cLen);
        Assert.Equal(0u, gOff);
        Assert.Equal(2u, gLen);

        var (fullBytes, concreteEnd) = il.Build(includeOpenGeneric: true);
        Assert.Equal(8UL, concreteEnd); // aligned up to SectionAlignment (8)
        Assert.Equal(10, fullBytes.Length);
        Assert.Equal(0xAA, fullBytes[(int)concreteEnd]);

        var (aotBytes, aotEnd) = il.Build(includeOpenGeneric: false);
        Assert.Equal(8UL, aotEnd);
        Assert.Equal(8, aotBytes.Length);
    }

    [Fact]
    public void TypeSignatureEncoderFormatsAndValidatesComplexTypes()
    {
        var listTok = MetaToken.Make(TableId.TypeDef, 1);
        var i32Tok = MetaToken.Make(TableId.TypeRef, 2);
        var displayTok = MetaToken.Make(TableId.TypeRef, 3);
        var enc = new TypeSignatureEncoder();
        enc.Function(
            CallingConventionKind.C,
            [
                e => e.Reference(isMutable: true, LifetimeKind.Param, 0, x => x.Generic(listTok, [a => a.TypeVar(0)])),
                e => e.Optional(x => x.Array(16, a => a.Nominal(i32Tok)))
            ],
            r => r.Dyn(isExplicit: true, [t => t.Nominal(displayTok)]));

        byte[] bytes = enc.ToBytes();
        Assert.True(TypeSignatureFormatter.Validate(bytes));

        string formatted = TypeSignatureFormatter.Format(bytes, tok =>
            tok == listTok ? "List" :
            tok == i32Tok ? "i32" :
            "Display");
        Assert.Equal("extern(C) fn(List<!T0> mut&'a0, i32[16]?) -> dyn Display", formatted);
    }

    [Fact]
    public void CustomAttributeCodecRoundTripsAllValueKinds()
    {
        var enumTok = MetaToken.Make(TableId.TypeDef, 5);
        var nestedTok = MetaToken.Make(TableId.AttrDef, 2);
        var nested = new CustomAttributeValue(
            CustomAttributeCodec.CurrentVersion,
            [AttrTypedValue.FromStr(12)],
            []);

        var original = new CustomAttributeValue(
            CustomAttributeCodec.CurrentVersion,
            [
                AttrTypedValue.Unit,
                AttrTypedValue.FromBool(true),
                AttrTypedValue.FromI32(-42),
                AttrTypedValue.FromU64(0xDEAD_BEEF_CAFE_BABEUL),
                AttrTypedValue.FromI128(new Int128(1, 2)),
                AttrTypedValue.FromF64(3.25),
                AttrTypedValue.FromChar('λ'),
                AttrTypedValue.FromStr(7),
                AttrTypedValue.FromType(99),
                AttrTypedValue.FromEnum(enumTok, AttrTypedValue.FromU8(3)),
                AttrTypedValue.FromArray([AttrTypedValue.FromI32(1), AttrTypedValue.FromI32(2)]),
                AttrTypedValue.FromArray([AttrTypedValue.FromBool(false), AttrTypedValue.FromI32(9)]),
                AttrTypedValue.FromNestedAttr(nestedTok, nested),
                AttrTypedValue.FromBigInt(BigInteger.Parse("-123456789012345678901234567890"))
            ],
            [
                new AttrNamedArg(0, 33, AttrTypedValue.FromStr(44))
            ]);

        byte[] encoded = CustomAttributeCodec.Encode(original);
        var decoded = CustomAttributeCodec.Decode(encoded);

        Assert.Equal(CustomAttributeCodec.CurrentVersion, decoded.Version);
        Assert.Equal(original.PositionalArgs.Count, decoded.PositionalArgs.Count);
        Assert.Equal(-42, decoded.PositionalArgs[2].Value);
        Assert.Equal(0xDEAD_BEEF_CAFE_BABEUL, decoded.PositionalArgs[3].Value);
        Assert.Equal(new Int128(1, 2), decoded.PositionalArgs[4].Value);
        Assert.Equal(3.25, decoded.PositionalArgs[5].Value);
        Assert.Equal((uint)'λ', decoded.PositionalArgs[6].Value);
        Assert.Equal(enumTok, decoded.PositionalArgs[9].TypeToken);
        Assert.Equal(BigInteger.Parse("-123456789012345678901234567890"), decoded.PositionalArgs[13].Value);
        Assert.Single(decoded.NamedArgs);
        Assert.Equal(33u, decoded.NamedArgs[0].NameStrOffset);

        string text = CustomAttributeCodec.Format(decoded, _ => "Author", _ => "Luserus", _ => "i32", t => t == enumTok ? "Level" : "Inner");
        Assert.Contains("Author = \"Luserus\"", text);
        Assert.Contains("Level(3)", text);
        Assert.Contains("Inner(\"Luserus\")", text);
    }
}

