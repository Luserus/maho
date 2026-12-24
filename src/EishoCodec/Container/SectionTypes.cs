using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace EishoCodec.Container;

/// <summary>Common 24-byte section envelope shared by standalone files and embedded native sections.</summary>
[StructLayout(LayoutKind.Explicit, Size = 24)]
public struct SectionDescriptor
{
    [FieldOffset(0)] public uint FourCc;
    [FieldOffset(4)] public SectionFlags Flags;
    [FieldOffset(8)] public ulong FileOffset;
    [FieldOffset(16)] public ulong ByteLength;
}

/// <summary>16-byte entry inside an <c>NMAP</c> section mapping metadata tokens to native RVAs.</summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct NativeCodeMapEntry
{
    [FieldOffset(0)] public MetaToken SymbolToken;
    [FieldOffset(4)] public NativeCodeMapFlags Flags;
    [FieldOffset(8)] public ulong Rva;
}

/// <summary>Fixed 32-byte header for standalone Eisho container files (<c>.eib</c>, <c>.eil</c>, <c>.eiext</c>, <c>.eipdb</c>).</summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct ContainerHeader
{
    [FieldOffset(0)] public uint Magic;
    [FieldOffset(4)] public ushort MajorVersion;
    [FieldOffset(6)] public ushort MinorVersion;
    [FieldOffset(8)] public BundleFlags Flags;
    [FieldOffset(12)] public uint SectionCount;
    [FieldOffset(16)] public ulong TotalSize;
    [FieldOffset(24)] public uint HeaderCrc32;
    [FieldOffset(28)] public uint Reserved;
}

/// <summary>Parsed self-identifying header at the start of every <c>EXT\0</c> frontend extension section.</summary>
public readonly record struct ExtensionSectionHeader(
    ushort SchemaMajor,
    ushort SchemaMinor,
    ExtensionFlags Flags,
    string VendorTag,
    int PayloadOffset)
{
    /// <summary>Encodes an extension header + payload aligned to 8 bytes.</summary>
    public static byte[] Encode(
        string vendorTag,
        ushort schemaMajor,
        ushort schemaMinor,
        ExtensionFlags flags,
        ReadOnlySpan<byte> payload)
    {
        byte[] tagBytes = Encoding.UTF8.GetBytes(vendorTag);
        int headerSize = EishoFormat.AlignUp(12 + tagBytes.Length, EishoFormat.SectionAlignment);
        var result = new byte[headerSize + payload.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(0, 2), schemaMajor);
        BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(2, 2), schemaMinor);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4, 4), (uint)flags);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8, 4), (uint)tagBytes.Length);
        tagBytes.CopyTo(result, 12);
        payload.CopyTo(result.AsSpan(headerSize));
        return result;
    }

    /// <summary>Decodes an extension header from the start of an <c>EXT\0</c> section payload.</summary>
    public static ExtensionSectionHeader Decode(ReadOnlySpan<byte> sectionBytes)
    {
        if (sectionBytes.Length < 12)
            throw new InvalidDataException("Truncated extension section header.");
        ushort major = BinaryPrimitives.ReadUInt16LittleEndian(sectionBytes[..2]);
        ushort minor = BinaryPrimitives.ReadUInt16LittleEndian(sectionBytes.Slice(2, 2));
        var flags = (ExtensionFlags)BinaryPrimitives.ReadUInt32LittleEndian(sectionBytes.Slice(4, 4));
        uint tagLen = BinaryPrimitives.ReadUInt32LittleEndian(sectionBytes.Slice(8, 4));
        int payloadOff = EishoFormat.AlignUp(checked(12 + (int)tagLen), EishoFormat.SectionAlignment);
        if (payloadOff > sectionBytes.Length)
            throw new InvalidDataException($"Extension section VendorTag length {tagLen} exceeds section size {sectionBytes.Length}.");
        string vendorTag = Encoding.UTF8.GetString(sectionBytes.Slice(12, (int)tagLen));
        return new ExtensionSectionHeader(major, minor, flags, vendorTag, payloadOff);
    }
}

/// <summary>Builds multi-section Eisho containers (<c>.eib</c>, <c>.eil</c>, <c>.eiext</c>, <c>.eipdb</c>).</summary>
public sealed class ContainerBuilder
{
    private readonly List<(uint FourCc, SectionFlags Flags, byte[] Data)> sections = [];

    public uint Magic { get; }
    public BundleFlags Flags { get; set; }

    public ContainerBuilder(uint magic, BundleFlags flags = BundleFlags.None)
    {
        Magic = magic;
        Flags = flags;
    }

    public ContainerBuilder AddSection(uint fourCc, SectionFlags flags, byte[] data)
    {
        sections.Add((fourCc, flags, data));
        return this;
    }

    public ContainerBuilder AddExtension(
        string vendorTag,
        ushort schemaMajor,
        ushort schemaMinor,
        ExtensionFlags extFlags,
        ReadOnlySpan<byte> payload,
        SectionFlags sectionFlags = SectionFlags.Strippable)
    {
        byte[] encoded = ExtensionSectionHeader.Encode(vendorTag, schemaMajor, schemaMinor, extFlags, payload);
        sections.Add((EishoFormat.SectionExt, sectionFlags, encoded));
        return this;
    }

    public byte[] Build()
    {
        int headerSize = 32;
        int dirSize = sections.Count * 24;
        int dataStart = EishoFormat.AlignUp(headerSize + dirSize, EishoFormat.SectionAlignment);

        int cursor = dataStart;
        var descriptors = new SectionDescriptor[sections.Count];
        for (int i = 0; i < sections.Count; i++)
        {
            cursor = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment);
            descriptors[i] = new SectionDescriptor
            {
                FourCc = sections[i].FourCc,
                Flags = sections[i].Flags,
                FileOffset = (ulong)cursor,
                ByteLength = (ulong)sections[i].Data.Length
            };
            cursor += sections[i].Data.Length;
        }

        int totalSize = EishoFormat.AlignUp(cursor, EishoFormat.SectionAlignment);
        var output = new byte[totalSize];

        var header = new ContainerHeader
        {
            Magic = Magic,
            MajorVersion = EishoFormat.MajorVersion,
            MinorVersion = EishoFormat.MinorVersion,
            Flags = Flags,
            SectionCount = (uint)sections.Count,
            TotalSize = (ulong)totalSize
        };

        MemoryMarshal.Write(output.AsSpan(0, 32), in header);
        var descSpan = MemoryMarshal.Cast<byte, SectionDescriptor>(output.AsSpan(32, dirSize));
        descriptors.CopyTo(descSpan);

        for (int i = 0; i < sections.Count; i++)
            sections[i].Data.CopyTo(output, (int)descriptors[i].FileOffset);

        // Compute CRC over header bytes 0..23 + directory (zeroing CRC field at offset 24..27)
        uint crc = ComputeHeaderCrc(output.AsSpan(0, 32 + dirSize));
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(24, 4), crc);
        return output;
    }

    internal static uint ComputeHeaderCrc(ReadOnlySpan<byte> headerAndDir)
    {
        uint state = 0xFFFF_FFFFu;
        state = EishoFormat.UpdateCrc32(state, headerAndDir[..24]);
        Span<byte> zero = stackalloc byte[4];
        state = EishoFormat.UpdateCrc32(state, zero);
        if (headerAndDir.Length > 28)
            state = EishoFormat.UpdateCrc32(state, headerAndDir[28..]);
        return state ^ 0xFFFF_FFFFu;
    }
}

/// <summary>Zero-copy reader over standalone Eisho containers (<c>.eib</c>, <c>.eil</c>, <c>.eiext</c>, <c>.eipdb</c>).</summary>
public sealed class ContainerReader
{
    private readonly ReadOnlyMemory<byte> memory;
    private readonly SectionDescriptor[] sections;

    public ContainerHeader Header { get; }
    public IReadOnlyList<SectionDescriptor> Sections => sections;

    public ContainerReader(ReadOnlyMemory<byte> memory, bool verifyCrc = true)
    {
        this.memory = memory;
        var span = memory.Span;
        if (span.Length < 32)
            throw new InvalidDataException($"Container too small ({span.Length} bytes).");

        Header = MemoryMarshal.Read<ContainerHeader>(span[..32]);
        if (Header.MajorVersion != EishoFormat.MajorVersion)
            throw new InvalidDataException($"Unsupported container major version {Header.MajorVersion} (expected {EishoFormat.MajorVersion}).");
        if (Header.TotalSize > (ulong)span.Length)
            throw new InvalidDataException($"Container truncated (expected {Header.TotalSize} bytes, got {span.Length}).");

        int dirBytes = checked((int)Header.SectionCount * 24);
        if (32 + dirBytes > span.Length)
            throw new InvalidDataException("Container section directory extends past end of buffer.");

        if (verifyCrc)
        {
            uint expected = ContainerBuilder.ComputeHeaderCrc(span[..(32 + dirBytes)]);
            if (Header.HeaderCrc32 != expected)
                throw new InvalidDataException($"Container header CRC mismatch (expected 0x{expected:X8}, got 0x{Header.HeaderCrc32:X8}).");
        }

        sections = new SectionDescriptor[Header.SectionCount];
        var descSpan = MemoryMarshal.Cast<byte, SectionDescriptor>(span.Slice(32, dirBytes));
        descSpan.CopyTo(sections);

        foreach (var s in sections)
        {
            if (s.FileOffset > (ulong)span.Length || s.ByteLength > (ulong)span.Length - s.FileOffset)
                throw new InvalidDataException($"Section '{EishoFormat.FormatFourCc(s.FourCc)}' out of bounds.");
        }
    }

    public ReadOnlySpan<byte> GetSectionBytes(int index)
    {
        var s = sections[index];
        return memory.Span.Slice((int)s.FileOffset, (int)s.ByteLength);
    }

    public bool TryGetSection(uint fourCc, out ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i < sections.Length; i++)
        {
            if (sections[i].FourCc == fourCc)
            {
                bytes = GetSectionBytes(i);
                return true;
            }
        }
        bytes = default;
        return false;
    }

    /// <summary>Finds an <c>EXT\0</c> section matching <paramref name="vendorTag"/>, skipping unrecognized tags in O(1).</summary>
    public bool TryGetExtension(string vendorTag, out ExtensionSectionHeader extHeader, out ReadOnlySpan<byte> payload)
    {
        for (int i = 0; i < sections.Length; i++)
        {
            if (sections[i].FourCc != EishoFormat.SectionExt)
                continue;
            var sec = GetSectionBytes(i);
            var hdr = ExtensionSectionHeader.Decode(sec);
            if (string.Equals(hdr.VendorTag, vendorTag, StringComparison.Ordinal))
            {
                extHeader = hdr;
                payload = sec[hdr.PayloadOffset..];
                return true;
            }
        }
        extHeader = default;
        payload = default;
        return false;
    }

    public static ReadOnlySpan<NativeCodeMapEntry> ReadNativeCodeMap(ReadOnlySpan<byte> nmapBytes)
    {
        if (nmapBytes.Length % 16 != 0)
            throw new InvalidDataException("NMAP section length is not a multiple of 16 bytes.");
        return MemoryMarshal.Cast<byte, NativeCodeMapEntry>(nmapBytes);
    }
}

