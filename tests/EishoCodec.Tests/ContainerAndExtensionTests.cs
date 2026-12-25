using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using EishoCodec;
using EishoCodec.Container;
using EishoCodec.Tables;
using Xunit;

namespace EishoCodec.Tests;

public sealed class ContainerAndExtensionTests
{
    [Fact]
    public void UnifiedModuleCarriesIlAndExtensionContainerSupportsUnknownVendorSkipping()
    {
        var b = new EishoBuilder();
        b.ModuleDefs.Add(new ModuleDefRow { NameStr = b.Strings.Add("App"), Flags = ModuleDefFlags.IsExecutable | ModuleDefFlags.IsPortable });
        b.Il.AppendConcrete([0xDE, 0xAD, 0xBE, 0xEF]);

        byte[] eim = b.BuildMetadata(EishoEmitOptions.Portable);
        var eimReader = new EishoReader(eim);
        Assert.Empty(eimReader.Validate());
        Assert.Equal("App", eimReader.Strings.GetString(eimReader.ModuleDefs[0].NameStr));
        Assert.True(eimReader.HasIl);
        Assert.Equal(0xDE, eimReader.Il[0]);

        byte[] extContainer = new ContainerBuilder(EishoFormat.ExtFileMagic, BundleFlags.Deterministic)
            .AddExtension("maho.macros", 1, 2, ExtensionFlags.CompilerOnly | ExtensionFlags.Ignorable, Encoding.UTF8.GetBytes("macro_payload"))
            .AddExtension("langb.custom", 3, 0, ExtensionFlags.Ignorable, [1, 2, 3, 4])
            .Build();

        var reader = new ContainerReader(extContainer);
        Assert.Equal(EishoFormat.ExtFileMagic, reader.Header.Magic);
        Assert.True(reader.TryGetExtension("maho.macros", out var extHdr, out var payload));
        Assert.Equal((ushort)1, extHdr.SchemaMajor);
        Assert.Equal((ushort)2, extHdr.SchemaMinor);
        Assert.Equal("macro_payload", Encoding.UTF8.GetString(payload));
        Assert.False(reader.TryGetExtension("nonexistent.vendor", out _, out _));
    }

    [Fact]
    public void NativeCodeMapRoundTripsAlignedEntries()
    {
        var entry = new NativeCodeMapEntry
        {
            SymbolToken = MetaToken.Make(TableId.FuncInst, 9),
            Flags = NativeCodeMapFlags.IsFunc | NativeCodeMapFlags.IsEntry,
            Rva = 0x1040
        };
        var raw = new byte[16];
        MemoryMarshal.Write(raw, in entry);

        var cb = new ContainerBuilder(EishoFormat.ExtFileMagic)
            .AddSection(EishoFormat.SectionNativeMap, SectionFlags.AllocReadOnly, raw);
        var cr = new ContainerReader(cb.Build());

        Assert.True(cr.TryGetSection(EishoFormat.SectionNativeMap, out var nmapBytes));
        var entries = ContainerReader.ReadNativeCodeMap(nmapBytes);
        Assert.Equal(1, entries.Length);
        Assert.Equal(entry.SymbolToken, entries[0].SymbolToken);
        Assert.Equal(0x1040UL, entries[0].Rva);
    }

    [Fact]
    public void NativeBinarySectionReaderReadsSyntheticElf64Pe32PlusAndMachO64()
    {
        byte[] metaPayload = [0x45, 0x49, 0x4D, 0x44, 1, 2, 3, 4];

        // Synthetic ELF64 (2 sections: shstrtab + .eisho.meta)
        byte[] elf = new byte[512];
        elf[0] = 0x7F; elf[1] = (byte)'E'; elf[2] = (byte)'L'; elf[3] = (byte)'F';
        elf[4] = 2; elf[5] = 1; // ELF64, little-endian
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(40, 8), 64);  // shoff
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(58, 2), 64);  // shentsize
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(60, 2), 2);   // shnum
        BinaryPrimitives.WriteUInt16LittleEndian(elf.AsSpan(62, 2), 0);   // shstrndx

        // shstrtab at offset 256
        byte[] shstr = Encoding.ASCII.GetBytes("\0.eisho.meta\0");
        shstr.CopyTo(elf, 256);
        metaPayload.CopyTo(elf, 320);

        // Section 0: shstrtab
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(64 + 24, 8), 256);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(64 + 32, 8), (ulong)shstr.Length);
        // Section 1: .eisho.meta (SHF_ALLOC = 2)
        BinaryPrimitives.WriteUInt32LittleEndian(elf.AsSpan(128 + 0, 4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(128 + 8, 8), 2);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(128 + 24, 8), 320);
        BinaryPrimitives.WriteUInt64LittleEndian(elf.AsSpan(128 + 32, 8), (ulong)metaPayload.Length);

        Assert.Equal(NativeBinaryKind.Elf64, NativeBinarySectionReader.DetectFormat(elf));
        Assert.True(NativeBinarySectionReader.TryGetSection(elf, ".eisho.meta", out var elfMeta));
        Assert.Equal(metaPayload, elfMeta.ToArray());

        // Synthetic PE32+
        byte[] pe = new byte[512];
        pe[0] = (byte)'M'; pe[1] = (byte)'Z';
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(0x3C, 4), 64);
        pe[64] = (byte)'P'; pe[65] = (byte)'E';
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(68 + 2, 2), 1); // NumberOfSections
        BinaryPrimitives.WriteUInt16LittleEndian(pe.AsSpan(68 + 16, 2), 0); // SizeOfOptionalHeader
        Encoding.ASCII.GetBytes(".eisho").CopyTo(pe, 88);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(88 + 16, 4), (uint)metaPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pe.AsSpan(88 + 20, 4), 256);
        metaPayload.CopyTo(pe, 256);

        Assert.Equal(NativeBinaryKind.Pe32Plus, NativeBinarySectionReader.DetectFormat(pe));
        Assert.True(NativeBinarySectionReader.TryGetSection(pe, ".eisho", out var peMeta));
        Assert.Equal(metaPayload, peMeta.ToArray());

        // Synthetic Mach-O 64
        byte[] macho = new byte[512];
        BinaryPrimitives.WriteUInt32LittleEndian(macho.AsSpan(0, 4), 0xFEED_FACFu);
        BinaryPrimitives.WriteUInt32LittleEndian(macho.AsSpan(16, 4), 1);   // ncmds
        BinaryPrimitives.WriteUInt32LittleEndian(macho.AsSpan(20, 4), 152); // sizeofcmds (72 + 80)
        BinaryPrimitives.WriteUInt32LittleEndian(macho.AsSpan(32, 4), 0x19u); // LC_SEGMENT_64
        BinaryPrimitives.WriteUInt32LittleEndian(macho.AsSpan(36, 4), 152);
        BinaryPrimitives.WriteUInt32LittleEndian(macho.AsSpan(32 + 64, 4), 1); // nsects
        Encoding.ASCII.GetBytes("__meta").CopyTo(macho, 32 + 72);
        Encoding.ASCII.GetBytes("__EISHO").CopyTo(macho, 32 + 72 + 16);
        BinaryPrimitives.WriteUInt64LittleEndian(macho.AsSpan(32 + 72 + 40, 8), (ulong)metaPayload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(macho.AsSpan(32 + 72 + 48, 4), 256);
        metaPayload.CopyTo(macho, 256);

        Assert.Equal(NativeBinaryKind.MachO64, NativeBinarySectionReader.DetectFormat(macho));
        Assert.True(NativeBinarySectionReader.TryGetSection(macho, "__EISHO,__meta", out var machoMeta));
        Assert.Equal(metaPayload, machoMeta.ToArray());
    }
}
