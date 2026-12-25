using System.Buffers.Binary;
using EishoCodec.Heaps;
using EishoCodec.Tables;
using EishoDump;
using Xunit;

namespace EishoCodec.Tests;

public sealed class EishoDumpAllTablesTests
{
    [Fact]
    public void FormatMetadata_DumpsRowContentsForAllMetadataTables()
    {
        var b = new EishoBuilder();
        uint modName = b.Strings.Add("DumpMod");
        uint widgetName = b.Strings.Add("Widget");
        uint traitName = b.Strings.Add("Drawable");
        uint drawName = b.Strings.Add("Draw");
        uint libName = b.Strings.Add("libc.so.6");
        uint expName = b.Strings.Add("puts");

        var widgetTok = MetaToken.Make(TableId.TypeDef, 0);
        var traitTok = MetaToken.Make(TableId.TypeDef, 1);
        var drawTok = MetaToken.Make(TableId.FuncDef, 0);

        b.TypeDefs.Add(new TypeDefRow { NameStr = widgetName, PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Struct), FirstMethod = 0 });
        b.TypeDefs.Add(new TypeDefRow { NameStr = traitName, PackedFlags = TypeDefRow.Pack(TypeFlags.None, TypeKind.Trait), FirstMethod = 0 });
        b.FuncDefs.Add(new FuncDefRow { NameStr = drawName, Owner = widgetTok, PackedFlags = FuncDefRow.Pack(FuncFlags.None), BodyRow = EishoFormat.NoneIndex });
        b.TypeDefs.SetSentinel(new TypeDefRow { FirstMethod = 1 });
        b.FuncDefs.SetSentinel(default);

        // VTableLayout with 1 slot pointing at FuncDef#0 (Draw)
        byte[] slotBytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(slotBytes, drawTok.Raw);
        uint slotBlob = b.Blobs.Add(slotBytes);
        b.VTableLayouts.Add(new VTableLayoutRow { OwnerType = widgetTok, TraitToken = traitTok, SlotBlob = slotBlob });

        // MemberDispatchInfo
        b.MemberDispatchInfos.Add(new MemberDispatchInfoRow { MemberToken = drawTok, ExplicitTraitToken = traitTok, VTableSlot = 3, Flags = 1 });

        // LinearizedBase
        b.LinearizedBases.Add(new LinearizedBaseRow { TypeToken = widgetTok, BaseToken = traitTok });

        // TypeSpec
        uint widgetSig = b.Blobs.Add(new TypeSignatureEncoder().Nominal(widgetTok).ToBytes());
        b.TypeSpecs.Add(new TypeSpecRow { SignatureBlob = widgetSig, Hash32 = 0x1234ABCD });

        // ExtensionDef
        b.ExtensionDefs.Add(new ExtensionDefRow { Owner = MetaToken.Null, Flags = 0x3, TargetTypeToken = widgetTok, TargetTypeBlob = widgetSig, FirstGenericParam = 0, FirstMethod = 0, FirstProperty = 0 });
        b.ExtensionDefs.SetSentinel(new ExtensionDefRow { FirstGenericParam = 0, FirstMethod = 1, FirstProperty = 0 });

        // ExternImport
        b.ExternImports.Add(new ExternImportRow { FuncToken = drawTok, LibraryNameStr = libName, ExportNameStr = expName, CallingConvention = CallingConventionKind.Default });

        b.ModuleDefs.Add(new ModuleDefRow { NameStr = modName });

        var reader = new EishoReader(b.BuildMetadata());
        string dump = EishoTextFormatter.FormatMetadata(reader, new EishoDumpOptions(), "DumpMod.eim");

        Assert.Contains("VTableLayout", dump);
        Assert.Contains("[0]=FuncDef#0(Draw)", dump);

        Assert.Contains("MemberDispatchInfo", dump);
        Assert.Contains("TypeDef#1", dump);
        Assert.Contains("3", dump);

        Assert.Contains("LinearizedBase", dump);
        Assert.Contains("Widget", dump);
        Assert.Contains("Drawable", dump);

        Assert.Contains("TypeSpec", dump);
        Assert.Contains("0x1234ABCD", dump);

        Assert.Contains("ExtensionDef", dump);
        Assert.Contains("TypeDef#0", dump);

        Assert.Contains("ExternImport", dump);
        Assert.Contains("libc.so.6", dump);
        Assert.Contains("puts", dump);
    }
}
