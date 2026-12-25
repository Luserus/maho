using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EishoCodec.Tables;

/// <summary>
/// Generic builder for a fixed-stride metadata table supporting sentinel rows and key sorting.
/// </summary>
public sealed class MetadataTableBuilder<TRow> where TRow : unmanaged
{
    private readonly List<TRow> rows = [];
    private TRow sentinelRow;
    private bool hasSentinel;

    public TableId TableId { get; }
    public bool UsesSentinel { get; }
    public bool SortedByKey { get; }
    public int Count => rows.Count;
    public int RowStride => Unsafe.SizeOf<TRow>();

    public MetadataTableBuilder(TableId tableId, bool usesSentinel = false, bool sortedByKey = false)
    {
        TableId = tableId;
        UsesSentinel = usesSentinel;
        SortedByKey = sortedByKey;
    }

    /// <summary>Appends <paramref name="row"/> and returns its 0-based row index and <see cref="MetaToken"/>.</summary>
    public MetaToken Add(in TRow row)
    {
        if (rows.Count >= MetaToken.MaxRowCount)
            throw new InvalidOperationException($"Table {TableId} exceeded maximum 24-bit row count ({MetaToken.MaxRowCount}).");
        uint index = (uint)rows.Count;
        rows.Add(row);
        return MetaToken.Make(TableId, index);
    }

    public TRow this[int index]
    {
        get => rows[index];
        set => rows[index] = value;
    }

    public Span<TRow> AsSpan() => CollectionsMarshal.AsSpan(rows);

    /// <summary>Sets the trailing sentinel row emitted when <see cref="UsesSentinel"/> is <c>true</c>.</summary>
    public void SetSentinel(in TRow sentinel)
    {
        if (!UsesSentinel)
            throw new InvalidOperationException($"Table {TableId} does not use a sentinel row.");
        sentinelRow = sentinel;
        hasSentinel = true;
    }

    public void Sort(Comparison<TRow> comparison) => rows.Sort(comparison);

    public void Clear()
    {
        rows.Clear();
        sentinelRow = default;
        hasSentinel = false;
    }

    public TableDirFlags BuildFlags()
    {
        var flags = TableDirFlags.None;
        if (UsesSentinel) flags |= TableDirFlags.HasSentinel;
        if (SortedByKey) flags |= TableDirFlags.SortedByKey;
        return flags;
    }

    /// <summary>Serializes all rows (plus trailing sentinel if enabled) into a contiguous byte array.</summary>
    public byte[] ToBytes()
    {
        int totalRows = rows.Count + (UsesSentinel && rows.Count > 0 ? 1 : 0);
        int byteLen = totalRows * RowStride;
        var bytes = new byte[byteLen];
        var span = MemoryMarshal.Cast<byte, TRow>(bytes.AsSpan());
        CollectionsMarshal.AsSpan(rows).CopyTo(span);
        if (UsesSentinel && rows.Count > 0)
            span[rows.Count] = hasSentinel ? sentinelRow : throw new InvalidOperationException($"Table {TableId} requires a sentinel row to be set before serialization.");
        return bytes;
    }
}

