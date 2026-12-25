using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace EishoCodec.Heaps;

/// <summary>
/// Deduplicated ULEB128 length-prefixed UTF-8 string heap builder used for both <c>#Strings</c> and <c>#UserStrings</c>.
/// Offset <c>0</c> is always the empty string (<c>""</c>).
/// </summary>
public sealed class StringHeapBuilder
{
    private readonly List<byte> buffer = [0]; // offset 0 = len 0 (empty string)
    private readonly Dictionary<string, uint> offsets = new(StringComparer.Ordinal) { [string.Empty] = 0 };

    public int ByteLength => buffer.Count;

    /// <summary>Interns <paramref name="value"/> and returns its heap byte offset.</summary>
    public uint Add(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return 0;

        if (offsets.TryGetValue(value, out uint existing))
            return existing;

        uint offset = (uint)buffer.Count;
        int utf8Len = Encoding.UTF8.GetByteCount(value);
        VarInt.WriteUInt32(buffer, (uint)utf8Len);

        int start = buffer.Count;
        Span<byte> temp = utf8Len <= 256 ? stackalloc byte[utf8Len] : new byte[utf8Len];
        Encoding.UTF8.GetBytes(value, temp);
        buffer.AddRange(temp);

        offsets[value] = offset;
        return offset;
    }

    /// <summary>Interns raw UTF-8 bytes and returns the heap byte offset.</summary>
    public uint AddUtf8(ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
            return 0;
        return Add(Encoding.UTF8.GetString(utf8));
    }

    public byte[] ToBytes() => [.. buffer];
}

/// <summary>Zero-copy reader over a ULEB128 length-prefixed UTF-8 string heap (<c>#Strings</c> or <c>#UserStrings</c>).</summary>
public readonly ref struct StringHeapReader
{
    private readonly ReadOnlySpan<byte> data;

    public StringHeapReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
    }

    public int ByteLength => data.Length;
    public bool IsEmpty => data.IsEmpty;

    /// <summary>Returns the raw UTF-8 slice stored at <paramref name="offset"/> without allocating.</summary>
    public ReadOnlySpan<byte> GetUtf8(uint offset)
    {
        if (offset == 0)
            return ReadOnlySpan<byte>.Empty;
        if (offset >= (uint)data.Length)
            throw new InvalidDataException($"String heap offset {offset} out of bounds (length {data.Length}).");

        int pos = (int)offset;
        uint len = VarInt.ReadUInt32(data, ref pos);
        if ((ulong)pos + len > (ulong)data.Length)
            throw new InvalidDataException($"String at offset {offset} extends past heap end (len {len}, heap {data.Length}).");
        return data.Slice(pos, (int)len);
    }

    /// <summary>Decodes the UTF-8 string at <paramref name="offset"/>.</summary>
    public string GetString(uint offset)
    {
        var utf8 = GetUtf8(offset);
        return utf8.IsEmpty ? string.Empty : Encoding.UTF8.GetString(utf8);
    }

    /// <summary>Checks whether the UTF-8 string at <paramref name="offset"/> equals <paramref name="expectedUtf8"/> with length short-circuiting.</summary>
    public bool EqualsUtf8(uint offset, ReadOnlySpan<byte> expectedUtf8)
        => GetUtf8(offset).SequenceEqual(expectedUtf8);

    /// <summary>Iterates all distinct <c>(offset, utf8)</c> entries stored in the heap.</summary>
    public List<(uint Offset, string Value)> EnumerateAll()
    {
        var result = new List<(uint, string)>();
        int pos = 0;
        while (pos < data.Length)
        {
            uint entryOffset = (uint)pos;
            uint len = VarInt.ReadUInt32(data, ref pos);
            if ((ulong)pos + len > (ulong)data.Length)
                throw new InvalidDataException($"Corrupt string heap entry at offset {entryOffset}.");
            string value = len == 0 ? string.Empty : Encoding.UTF8.GetString(data.Slice(pos, (int)len));
            result.Add((entryOffset, value));
            pos += (int)len;
        }
        return result;
    }
}

