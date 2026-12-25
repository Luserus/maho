using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace EishoCodec.Container;

public enum NativeBinaryKind : byte
{
    Unknown = 0,
    Elf64 = 1,
    Pe32Plus = 2,
    MachO64 = 3
}

public readonly record struct NativeSectionInfo(
    string Name,
    ulong FileOffset,
    ulong Size,
    bool IsAllocated);

/// <summary>
/// Minimal zero-dependency ELF64, PE32+, and Mach-O 64 section reader for locating embedded
/// <c>.eisho.*</c> sections inside native executables and shared libraries.
/// </summary>
public static class NativeBinarySectionReader
{
    public static NativeBinaryKind DetectFormat(ReadOnlySpan<byte> image)
    {
        if (image.Length >= 20 && image[0] == 0x7F && image[1] == (byte)'E' && image[2] == (byte)'L' && image[3] == (byte)'F' && image[4] == 2)
            return NativeBinaryKind.Elf64;

        if (image.Length >= 64 && image[0] == (byte)'M' && image[1] == (byte)'Z')
        {
            uint peOffset = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(0x3C, 4));
            if (peOffset + 24 <= (uint)image.Length &&
                image[(int)peOffset] == (byte)'P' && image[(int)peOffset + 1] == (byte)'E' &&
                image[(int)peOffset + 2] == 0 && image[(int)peOffset + 3] == 0)
            {
                return NativeBinaryKind.Pe32Plus;
            }
        }

        if (image.Length >= 32)
        {
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(image[..4]);
            if (magic == 0xFEED_FACFu) // MH_MAGIC_64 little-endian
                return NativeBinaryKind.MachO64;
        }

        return NativeBinaryKind.Unknown;
    }

    /// <summary>Enumerates sections in an ELF64, PE32+, or Mach-O 64 image.</summary>
    public static IReadOnlyList<NativeSectionInfo> ReadSections(ReadOnlySpan<byte> image)
    {
        return DetectFormat(image) switch
        {
            NativeBinaryKind.Elf64 => ReadElf64Sections(image),
            NativeBinaryKind.Pe32Plus => ReadPe32PlusSections(image),
            NativeBinaryKind.MachO64 => ReadMachO64Sections(image),
            _ => []
        };
    }

    /// <summary>Attempts to slice a named section (e.g. <c>.eisho.meta</c> or <c>__EISHO,__meta</c>) from a native image.</summary>
    public static bool TryGetSection(ReadOnlySpan<byte> image, string sectionName, out ReadOnlySpan<byte> sectionBytes)
    {
        foreach (var sec in ReadSections(image))
        {
            if (string.Equals(sec.Name, sectionName, StringComparison.Ordinal))
            {
                if (sec.FileOffset <= (ulong)image.Length && sec.Size <= (ulong)image.Length - sec.FileOffset)
                {
                    sectionBytes = image.Slice((int)sec.FileOffset, (int)sec.Size);
                    return true;
                }
            }
        }
        sectionBytes = default;
        return false;
    }

    private static List<NativeSectionInfo> ReadElf64Sections(ReadOnlySpan<byte> image)
    {
        var result = new List<NativeSectionInfo>();
        if (image.Length < 64 || image[5] != 1) // ELFDATA2LSB only
            return result;

        ulong shoff = BinaryPrimitives.ReadUInt64LittleEndian(image.Slice(40, 8));
        ushort shentsize = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(58, 2));
        ushort shnum = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(60, 2));
        ushort shstrndx = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(62, 2));

        if (shentsize < 64 || shnum == 0 || shstrndx >= shnum)
            return result;
        if (shoff > (ulong)image.Length || (ulong)shentsize * shnum > (ulong)image.Length - shoff)
            return result;

        ulong strShOff = shoff + (ulong)shstrndx * shentsize;
        ulong strOffset = BinaryPrimitives.ReadUInt64LittleEndian(image.Slice((int)strShOff + 24, 8));
        ulong strSize = BinaryPrimitives.ReadUInt64LittleEndian(image.Slice((int)strShOff + 32, 8));
        if (strOffset > (ulong)image.Length || strSize > (ulong)image.Length - strOffset)
            return result;

        var shstrtab = image.Slice((int)strOffset, (int)strSize);
        for (int i = 0; i < shnum; i++)
        {
            int entry = (int)(shoff + (ulong)i * shentsize);
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(entry, 4));
            ulong flags = BinaryPrimitives.ReadUInt64LittleEndian(image.Slice(entry + 8, 8));
            ulong offset = BinaryPrimitives.ReadUInt64LittleEndian(image.Slice(entry + 24, 8));
            ulong size = BinaryPrimitives.ReadUInt64LittleEndian(image.Slice(entry + 32, 8));

            string name = ReadCStr(shstrtab, nameOff);
            result.Add(new NativeSectionInfo(name, offset, size, (flags & 0x2UL) != 0)); // SHF_ALLOC = 0x2
        }
        return result;
    }

    private static List<NativeSectionInfo> ReadPe32PlusSections(ReadOnlySpan<byte> image)
    {
        var result = new List<NativeSectionInfo>();
        uint peOff = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(0x3C, 4));
        int coffOff = (int)peOff + 4;
        if (coffOff + 20 > image.Length)
            return result;

        ushort numSections = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(coffOff + 2, 2));
        ushort optSize = BinaryPrimitives.ReadUInt16LittleEndian(image.Slice(coffOff + 16, 2));
        int secTableOff = coffOff + 20 + optSize;
        if (secTableOff + numSections * 40 > image.Length)
            return result;

        for (int i = 0; i < numSections; i++)
        {
            int entry = secTableOff + i * 40;
            var nameSlice = image.Slice(entry, 8);
            int nul = nameSlice.IndexOf((byte)0);
            string name = Encoding.ASCII.GetString(nul >= 0 ? nameSlice[..nul] : nameSlice);
            uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(entry + 16, 4));
            uint rawPtr = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(entry + 20, 4));
            uint chars = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(entry + 36, 4));
            bool isAlloc = (chars & 0x0200_0000u) == 0; // not IMAGE_SCN_MEM_DISCARDABLE
            result.Add(new NativeSectionInfo(name, rawPtr, rawSize, isAlloc));
        }
        return result;
    }

    private static List<NativeSectionInfo> ReadMachO64Sections(ReadOnlySpan<byte> image)
    {
        var result = new List<NativeSectionInfo>();
        uint ncmds = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(16, 4));
        uint sizeofcmds = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(20, 4));
        if (32 + sizeofcmds > (ulong)image.Length)
            return result;

        int pos = 32;
        for (uint c = 0; c < ncmds && pos + 8 <= image.Length; c++)
        {
            uint cmd = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(pos, 4));
            uint cmdsize = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(pos + 4, 4));
            if (cmdsize < 8 || pos + cmdsize > image.Length)
                break;

            if (cmd == 0x19u && cmdsize >= 72) // LC_SEGMENT_64
            {
                uint nsects = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(pos + 64, 4));
                int secPos = pos + 72;
                for (uint s = 0; s < nsects && secPos + 80 <= pos + cmdsize; s++)
                {
                    string sectName = ReadFixedAscii(image.Slice(secPos, 16));
                    string segName = ReadFixedAscii(image.Slice(secPos + 16, 16));
                    ulong size = BinaryPrimitives.ReadUInt64LittleEndian(image.Slice(secPos + 40, 8));
                    uint offset = BinaryPrimitives.ReadUInt32LittleEndian(image.Slice(secPos + 48, 4));
                    result.Add(new NativeSectionInfo($"{segName},{sectName}", offset, size, IsAllocated: true));
                    secPos += 80;
                }
            }
            pos += (int)cmdsize;
        }
        return result;
    }

    private static string ReadCStr(ReadOnlySpan<byte> tab, uint offset)
    {
        if (offset >= (uint)tab.Length)
            return string.Empty;
        var slice = tab[(int)offset..];
        int nul = slice.IndexOf((byte)0);
        return Encoding.UTF8.GetString(nul >= 0 ? slice[..nul] : slice);
    }

    private static string ReadFixedAscii(ReadOnlySpan<byte> slice)
    {
        int nul = slice.IndexOf((byte)0);
        return Encoding.ASCII.GetString(nul >= 0 ? slice[..nul] : slice);
    }
}

