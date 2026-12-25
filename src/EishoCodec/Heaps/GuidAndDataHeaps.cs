using System;
using System.Collections.Generic;
using System.IO;

namespace EishoCodec.Heaps;

/// <summary>Deduplicated 16-byte GUID / fingerprint heap builder (<c>#Guid</c>). Index <c>0</c> = zero GUID.</summary>
public sealed class GuidHeapBuilder
{
    private readonly List<byte> buffer = new(new byte[16]); // index 0 = empty/zero fingerprint
    private readonly Dictionary<Guid, uint> indices = new() { [Guid.Empty] = 0 };

    public int Count => buffer.Count / 16;

    public uint Add(Guid value)
    {
        if (indices.TryGetValue(value, out uint existing))
            return existing;

        uint index = (uint)Count;
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes);
        buffer.AddRange(bytes);
        indices[value] = index;
        return index;
    }

    public uint Add16Bytes(ReadOnlySpan<byte> bytes16)
    {
        if (bytes16.Length != 16)
            throw new ArgumentException("GUID/fingerprint entry must be exactly 16 bytes.", nameof(bytes16));
        return Add(new Guid(bytes16));
    }

    public byte[] ToBytes() => [.. buffer];
}

/// <summary>Zero-copy reader over a 16-byte <c>#Guid</c> heap.</summary>
public readonly ref struct GuidHeapReader
{
    private readonly ReadOnlySpan<byte> data;

    public GuidHeapReader(ReadOnlySpan<byte> data)
    {
        this.data = data;
    }

    public int Count => data.Length / 16;

    public ReadOnlySpan<byte> GetBytes(uint index)
    {
        int offset = checked((int)index * 16);
        if (offset < 0 || offset + 16 > data.Length)
            throw new InvalidDataException($"GUID index {index} out of bounds (count {Count}).");
        return data.Slice(offset, 16);
    }

    public Guid GetGuid(uint index) => new(GetBytes(index));
}

/// <summary>Aligned raw binary heap builder (<c>#Data</c>).</summary>
public sealed class DataHeapBuilder
{
    private readonly List<byte> buffer = [];

    public int ByteLength => buffer.Count;

    public uint Append(ReadOnlySpan<byte> bytes, int alignment = 8)
    {
        Align(alignment);
        uint offset = (uint)buffer.Count;
        buffer.AddRange(bytes);
        return offset;
    }

    private void Align(int alignment)
    {
        if (alignment <= 1) return;
        int aligned = EishoFormat.AlignUp(buffer.Count, alignment);
        while (buffer.Count < aligned)
            buffer.Add(0);
    }

    public byte[] ToBytes() => [.. buffer];
}

/// <summary>
/// Builder for the <c>#IL</c> section keeping concrete bodies at <c>[0..ConcreteIlEnd)</c>
/// and open/parametric generic bodies at <c>[ConcreteIlEnd..Total)</c> for clean AOT tail stripping.
/// </summary>
public sealed class IlStreamBuilder
{
    private readonly List<byte> concrete = [];
    private readonly List<byte> openGeneric = [];

    public ulong ConcreteLength => (ulong)concrete.Count;
    public ulong OpenGenericLength => (ulong)openGeneric.Count;

    public (uint Offset, uint Length) AppendConcrete(ReadOnlySpan<byte> bytes, int alignment = 4)
        => Append(concrete, bytes, alignment);

    public (uint Offset, uint Length) AppendOpenGeneric(ReadOnlySpan<byte> bytes, int alignment = 4)
        => Append(openGeneric, bytes, alignment);

    private static (uint Offset, uint Length) Append(List<byte> target, ReadOnlySpan<byte> bytes, int alignment)
    {
        int aligned = EishoFormat.AlignUp(target.Count, alignment);
        while (target.Count < aligned)
            target.Add(0);
        uint offset = (uint)target.Count;
        target.AddRange(bytes);
        return (offset, (uint)bytes.Length);
    }

    /// <summary>
    /// Concatenates concrete and (optionally) open generic IL streams and returns <c>ConcreteIlEnd</c>.
    /// Open generic offsets recorded before calling this method must be shifted by <c>ConcreteIlEnd</c> during table emission.
    /// </summary>
    public (byte[] Bytes, ulong ConcreteIlEnd) Build(bool includeOpenGeneric = true)
    {
        int concreteAligned = EishoFormat.AlignUp(concrete.Count, EishoFormat.SectionAlignment);
        int openLen = includeOpenGeneric ? openGeneric.Count : 0;
        var result = new byte[concreteAligned + openLen];
        concrete.CopyTo(result);
        if (includeOpenGeneric && openGeneric.Count > 0)
            openGeneric.CopyTo(result, concreteAligned);
        return (result, (ulong)concreteAligned);
    }
}

