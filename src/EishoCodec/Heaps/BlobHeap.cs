using System;
using System.Collections.Generic;
using System.IO;

namespace EishoCodec.Heaps;

/// <summary>
/// Deduplicated ULEB128 length-prefixed binary blob heap builder (<c>#Blobs</c>).
/// Offset <c>0</c> is always the empty blob.
/// </summary>
public sealed class BlobHeapBuilder
{
    private readonly List<byte> buffer = [0]; // offset 0 = len 0
    private readonly Dictionary<ulong, List<(uint Offset, int DataStart, int Length)>> buckets = [];

    public int ByteLength => buffer.Count;

    /// <summary>Interns <paramref name="blob"/> and returns its heap offset.</summary>
    public uint Add(ReadOnlySpan<byte> blob)
    {
        if (blob.IsEmpty)
            return 0;

        ulong hash = EishoFormat.ComputeHash64(blob);
        if (buckets.TryGetValue(hash, out var list))
        {
            foreach (var (offset, dataStart, length) in list)
            {
                if (length == blob.Length && Matches(dataStart, blob))
                    return offset;
            }
        }
        else
        {
            list = [];
            buckets[hash] = list;
        }

        uint newOffset = (uint)buffer.Count;
        VarInt.WriteUInt32(buffer, (uint)blob.Length);
        int start = buffer.Count;
        buffer.AddRange(blob);
        list.Add((newOffset, start, blob.Length));
        return newOffset;
    }

    private bool Matches(int dataStart, ReadOnlySpan<byte> blob)
    {
        for (int i = 0; i < blob.Length; i++)
        {
            if (buffer[dataStart + i] != blob[i])
                return false;
        }
        return true;
    }

    public byte[] ToBytes() => [.. buffer];
}

/// <summary>Zero-copy reader over a ULEB128 length-prefixed <c>#Blobs</c> heap.</summary>
public readonly ref struct BlobHeapReader
{
    private readonly ReadOnlySpan<byte> data;

    public BlobHeapReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
    }

    public int ByteLength => data.Length;
    public bool IsEmpty => data.IsEmpty;

    /// <summary>Returns the raw blob bytes stored at <paramref name="offset"/> without allocating.</summary>
    public ReadOnlySpan<byte> GetBlob(uint offset)
    {
        if (offset == 0)
            return ReadOnlySpan<byte>.Empty;
        if (offset >= (uint)data.Length)
            throw new InvalidDataException($"Blob heap offset {offset} out of bounds (length {data.Length}).");

        int pos = (int)offset;
        uint len = VarInt.ReadUInt32(data, ref pos);
        if ((ulong)pos + len > (ulong)data.Length)
            throw new InvalidDataException($"Blob at offset {offset} extends past heap end (len {len}, heap {data.Length}).");
        return data.Slice(pos, (int)len);
    }

    /// <summary>Enumerates all <c>(offset, length)</c> entries stored in the heap.</summary>
    public List<(uint Offset, int Length)> EnumerateEntries()
    {
        var result = new List<(uint, int)>();
        int pos = 0;
        while (pos < data.Length)
        {
            uint entryOffset = (uint)pos;
            uint len = VarInt.ReadUInt32(data, ref pos);
            if ((ulong)pos + len > (ulong)data.Length)
                throw new InvalidDataException($"Corrupt blob heap entry at offset {entryOffset}.");
            result.Add((entryOffset, (int)len));
            pos += (int)len;
        }
        return result;
    }
}

