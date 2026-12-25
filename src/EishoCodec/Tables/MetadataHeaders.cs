using System.Runtime.InteropServices;

namespace EishoCodec.Tables;

/// <summary>Fixed 96-byte header at offset 0 of every standalone <c>.eim</c> metadata file or <c>META</c> section.</summary>
[StructLayout(LayoutKind.Explicit, Size = 96)]
public struct MetaFileHeader
{
    [FieldOffset(0)] public uint Magic;
    [FieldOffset(4)] public ushort MajorVersion;
    [FieldOffset(6)] public ushort MinorVersion;
    [FieldOffset(8)] public MetaHeaderFlags Flags;
    [FieldOffset(12)] public uint TableCount;
    [FieldOffset(16)] public TableMask256 ValidTablesMask;
    [FieldOffset(48)] public ulong TotalSize;
    [FieldOffset(56)] public uint SectionCount;
    [FieldOffset(60)] public uint HeaderCrc32;
    [FieldOffset(64)] public ulong ContentHashLo;
    [FieldOffset(72)] public ulong ContentHashHi;
    [FieldOffset(80)] public uint StringHeapOffset;
    [FieldOffset(84)] public uint UserStringHeapOffset;
    [FieldOffset(88)] public uint BlobHeapOffset;
    [FieldOffset(92)] public uint Reserved;
}

/// <summary>16-byte directory entry describing one present table inside an <c>.eim</c> metadata image.</summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct TableDirectoryEntry
{
    [FieldOffset(0)] public uint FileOffset;
    [FieldOffset(4)] public uint RowCount;
    [FieldOffset(8)] public ushort RowStride;
    [FieldOffset(10)] public TableDirFlags Flags;
    [FieldOffset(12)] public uint ByteLength;
}

