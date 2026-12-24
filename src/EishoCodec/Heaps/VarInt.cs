using System;
using System.Collections.Generic;
using System.IO;

namespace EishoCodec.Heaps;

/// <summary>Overflow-safe ULEB128 variable-length unsigned integer encoding helpers.</summary>
public static class VarInt
{
    /// <summary>Appends <paramref name="value"/> as ULEB128 bytes to <paramref name="target"/>.</summary>
    public static void WriteUInt32(List<byte> target, uint value)
    {
        do
        {
            byte b = (byte)(value & 0x7Fu);
            value >>= 7;
            if (value != 0)
                b |= 0x80;
            target.Add(b);
        } while (value != 0);
    }

    /// <summary>Writes <paramref name="value"/> as ULEB128 bytes into <paramref name="target"/>, returning bytes written.</summary>
    public static int WriteUInt32(Span<byte> target, uint value)
    {
        int pos = 0;
        do
        {
            byte b = (byte)(value & 0x7Fu);
            value >>= 7;
            if (value != 0)
                b |= 0x80;
            target[pos++] = b;
        } while (value != 0);
        return pos;
    }

    /// <summary>Reads a ULEB128 <see cref="uint"/> from <paramref name="data"/> starting at <paramref name="offset"/>.</summary>
    public static uint ReadUInt32(ReadOnlySpan<byte> data, ref int offset)
    {
        uint result = 0;
        int shift = 0;
        while (true)
        {
            if ((uint)offset >= (uint)data.Length)
                throw new InvalidDataException("Truncated ULEB128 value.");
            byte b = data[offset++];
            if (shift == 28 && (b & 0xF0) != 0)
                throw new InvalidDataException("ULEB128 value overflows UInt32.");
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
        }
    }

    /// <summary>Attempts to read a ULEB128 <see cref="uint"/> without throwing.</summary>
    public static bool TryReadUInt32(ReadOnlySpan<byte> data, ref int offset, out uint value)
    {
        value = 0;
        int shift = 0;
        while (true)
        {
            if ((uint)offset >= (uint)data.Length)
                return false;
            byte b = data[offset++];
            if (shift == 28 && (b & 0xF0) != 0)
                return false;
            value |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return true;
            shift += 7;
        }
    }

    /// <summary>Appends <paramref name="value"/> as ULEB128 bytes to <paramref name="target"/>.</summary>
    public static void WriteUInt64(List<byte> target, ulong value)
    {
        do
        {
            byte b = (byte)(value & 0x7FUL);
            value >>= 7;
            if (value != 0)
                b |= 0x80;
            target.Add(b);
        } while (value != 0);
    }

    /// <summary>Reads a ULEB128 <see cref="ulong"/> from <paramref name="data"/> starting at <paramref name="offset"/>.</summary>
    public static ulong ReadUInt64(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            if ((uint)offset >= (uint)data.Length)
                throw new InvalidDataException("Truncated ULEB128 UInt64 value.");
            byte b = data[offset++];
            if (shift == 63 && (b & 0xFE) != 0)
                throw new InvalidDataException("ULEB128 value overflows UInt64.");
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
        }
    }

    /// <summary>Appends signed <paramref name="value"/> using ZigZag + ULEB128 encoding.</summary>
    public static void WriteInt64(List<byte> target, long value)
    {
        ulong zigzag = (ulong)((value << 1) ^ (value >> 63));
        WriteUInt64(target, zigzag);
    }

    /// <summary>Reads a ZigZag + ULEB128 signed <see cref="long"/> from <paramref name="data"/> starting at <paramref name="offset"/>.</summary>
    public static long ReadInt64(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong zigzag = ReadUInt64(data, ref offset);
        return (long)(zigzag >> 1) ^ -((long)(zigzag & 1));
    }
}

