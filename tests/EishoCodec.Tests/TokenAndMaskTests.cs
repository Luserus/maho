using System;
using EishoCodec;
using Xunit;

namespace EishoCodec.Tests;

public sealed class TokenAndMaskTests
{
    [Fact]
    public void MagicBytesAndFourCcsMatchExpectedLittleEndianValues()
    {
        Assert.Equal(0x444D_4945u, EishoFormat.MetaMagic);
        Assert.Equal(0x4C49_4945u, EishoFormat.IlMagic);
        Assert.Equal(0x4E42_4945u, EishoFormat.BundleMagic);
        Assert.Equal(0x5845_4945u, EishoFormat.ExtFileMagic);
        Assert.Equal(0x4244_4945u, EishoFormat.DebugMagic);

        Assert.Equal(0x0052_4944u, EishoFormat.SectionDir);
        Assert.Equal(0x4154_454Du, EishoFormat.SectionMeta);
        Assert.Equal(0x0000_4C49u, EishoFormat.SectionIl);
        Assert.Equal(0x0052_5453u, EishoFormat.SectionStrings);
        Assert.Equal(0x0000_5355u, EishoFormat.SectionUserStrings);
        Assert.Equal(0x424F_4C42u, EishoFormat.SectionBlobs);
        Assert.Equal(0x4449_5547u, EishoFormat.SectionGuids);
        Assert.Equal(0x4154_4144u, EishoFormat.SectionData);
        Assert.Equal(0x0047_4244u, EishoFormat.SectionDebug);
        Assert.Equal(0x5041_4D4Eu, EishoFormat.SectionNativeMap);
        Assert.Equal(0x0054_5845u, EishoFormat.SectionExt);

        Assert.Equal("EIMD", EishoFormat.FormatFourCc(EishoFormat.MetaMagic));
        Assert.Equal("IL..", EishoFormat.FormatFourCc(EishoFormat.SectionIl));
    }

    [Fact]
    public void MetaTokenBitLayoutAndSortingWork()
    {
        Assert.True(MetaToken.Null.IsNull);
        Assert.Equal(TableId.Invalid, MetaToken.Null.Table);

        var t0 = MetaToken.Make(TableId.TypeDef, 0);
        var t1 = MetaToken.Make(TableId.TypeDef, 42);
        var f0 = MetaToken.Make(TableId.FuncDef, 0);
        var syn = MetaToken.Make(TableId.RuntimeSynthetic, 0x00FF_FFFFu);

        Assert.Equal(0x0500_0000u, t0.Raw);
        Assert.Equal(TableId.TypeDef, t1.Table);
        Assert.Equal(42u, t1.Row);
        Assert.True(t0.Raw < t1.Raw && t1.Raw < f0.Raw);
        Assert.True(syn.IsSynthetic);
        Assert.Equal(0x00FF_FFFFu, syn.Row);
        Assert.Throws<ArgumentOutOfRangeException>(() => MetaToken.Make(TableId.TypeDef, 0x0100_0000u));
    }

    [Fact]
    public void RuntimeHandleEncodesGenerationAndModule()
    {
        var tok = MetaToken.Make(TableId.FuncInst, 123);
        var handle = RuntimeHandle.Make(generation: 7, moduleId: 42, tok);

        Assert.Equal(7, handle.Generation);
        Assert.Equal(42, handle.ModuleId);
        Assert.Equal(tok, handle.Token);
        Assert.True(handle.IsValidFor(7));
        Assert.False(handle.IsValidFor(8));
    }

    [Fact]
    public void TableMask256PopCountAndDirectoryIndicesSpanAllWords()
    {
        TableMask256 mask = default;
        TableId[] ids =
        [
            TableId.ModuleDef,        // word 0
            TableId.TypeDef,          // word 0
            (TableId)64,              // word 1
            (TableId)130,             // word 2
            TableId.RuntimeSynthetic, // word 3
            TableId.ExtendedEscape    // word 3
        ];

        foreach (var id in ids)
            mask.Set(id);

        Assert.Equal(ids.Length, mask.PopCount());
        for (int i = 0; i < ids.Length; i++)
        {
            Assert.True(mask.IsSet(ids[i]));
            Assert.Equal(i, mask.GetDirectoryIndex(ids[i]));
        }

        Assert.Equal(-1, mask.GetDirectoryIndex(TableId.FieldDef));
        mask.Clear((TableId)64);
        Assert.Equal(ids.Length - 1, mask.PopCount());
        Assert.Equal(2, mask.GetDirectoryIndex((TableId)130));
    }
}

