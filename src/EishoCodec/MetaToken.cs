using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace EishoCodec;

/// <summary>
/// 8-bit table identifier occupying the MSB of every 32-bit <see cref="MetaToken"/>.
/// Slot <c>0x00</c> is reserved as the null sentinel so all valid tables use 0-based row indices.
/// </summary>
public enum TableId : byte
{
    Invalid = 0x00,

    // Tier 1 — Core Source-of-Truth (0x01..0x20)
    ModuleDef = 0x01,
    ModuleRef = 0x02,
    Namespace = 0x03,
    ExportedType = 0x04,
    TypeDef = 0x05,
    AttrDef = 0x06,
    FuncDef = 0x07,
    PropertyDef = 0x08,
    FieldDef = 0x09,
    ParamDef = 0x0A,
    GenericParamDef = 0x0B,
    VariantDef = 0x0C,
    AliasDef = 0x0D,
    ConstDef = 0x0E,
    GlobalDef = 0x0F,
    ExtensionDef = 0x10,
    BaseClause = 0x11,
    TraitConformance = 0x12,
    ConformanceMemberMap = 0x13,
    GenericConstraint = 0x14,
    TypeRef = 0x15,
    MemberRef = 0x16,
    TypeSpec = 0x17,
    MethodSpec = 0x18,
    FieldSpec = 0x19,
    ExternImport = 0x1A,
    CustomAttribute = 0x1B,
    ConstValue = 0x1C,
    ModuleDirective = 0x1D,
    FunctionBody = 0x1E,
    LocalVarDef = 0x1F,
    ExceptionClause = 0x20,

    // Tier 2 — Monomorphization Outputs (0x21..0x24)
    TypeInst = 0x21,
    FuncInst = 0x22,
    FieldInst = 0x23,
    GlobalInst = 0x24,

    // Tier 3 — Precomputed Accelerator Caches (0x25..0x2A)
    NamespaceIndex = 0x25,
    LinearizedBase = 0x26,
    TypeLayout = 0x27,
    FieldLayout = 0x28,
    VTableLayout = 0x29,
    OwnershipSummary = 0x2A,

    // Tier 4 — Sparse Compiler & Member Side Tables (0x2B..0x2E)
    IntrinsicBinding = 0x2B,
    ConstExprTemplate = 0x2C,
    MemberDispatchInfo = 0x2D,
    DefaultInit = 0x2E,

    // Debug Section Tables (0x2F..0x32)
    SourceFile = 0x2F,
    SourceSpan = 0x30,
    SequencePoint = 0x31,
    LocalScope = 0x32,

    // Tier 1 extension — Associated constant specialization
    ConstSpec = 0x33,

    // Slots 0x34..0xFD (202 slots) reserved for future extensions.

    /// <summary>In-memory JIT/VM synthetic handles (never persisted on disk).</summary>
    RuntimeSynthetic = 0xFE,
    /// <summary>Reserved escape hatch for future indirection beyond 256 tables.</summary>
    ExtendedEscape = 0xFF
}

/// <summary>
/// Module-local 32-bit metadata token: <c>[ TableId: 8b (MSB) | RowId: 24b (LSB) ]</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct MetaToken(uint Raw) : IComparable<MetaToken>
{
    public const int TableShift = 24;
    public const uint RowMask = 0x00FF_FFFFu;
    public const uint MaxRowCount = 0x0100_0000u;

    public static readonly MetaToken Null = default;

    public TableId Table => (TableId)(Raw >> TableShift);
    public uint Row => Raw & RowMask;
    public bool IsNull => Raw == 0u;
    public bool IsSynthetic => Table == TableId.RuntimeSynthetic;

    /// <summary>Constructs a token from <paramref name="table"/> and a 0-based 24-bit <paramref name="row"/> index.</summary>
    public static MetaToken Make(TableId table, uint row)
    {
        if (row > RowMask)
            throw new ArgumentOutOfRangeException(nameof(row), row, $"Row index exceeds 24-bit maximum ({RowMask}).");
        return new MetaToken(((uint)table << TableShift) | row);
    }

    public int CompareTo(MetaToken other) => Raw.CompareTo(other.Raw);

    public override string ToString() => IsNull ? "Null" : $"0x{(byte)Table:X2}_{Row:X6}";

    /// <summary>Formats the token with its table name (e.g. <c>TypeDef#0</c>).</summary>
    public string ToNamedString() => IsNull ? "Null" : $"{Table}#{Row}";
}

/// <summary>
/// In-memory 64-bit runtime handle: <c>[ Generation: 16b | ModuleId: 16b | TableId: 8b | RowId: 24b ]</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct RuntimeHandle(ulong Raw) : IComparable<RuntimeHandle>
{
    public static readonly RuntimeHandle Null = default;

    public ushort Generation => (ushort)(Raw >> 48);
    public ushort ModuleId => (ushort)((Raw >> 32) & 0xFFFFUL);
    public MetaToken Token => new((uint)(Raw & 0xFFFF_FFFFUL));
    public TableId Table => Token.Table;
    public uint Row => Token.Row;
    public bool IsNull => Raw == 0UL;

    public static RuntimeHandle Make(ushort generation, ushort moduleId, MetaToken token)
        => new(((ulong)generation << 48) | ((ulong)moduleId << 32) | token.Raw);

    public bool IsValidFor(ushort currentGeneration) => Generation == currentGeneration;

    public int CompareTo(RuntimeHandle other) => Raw.CompareTo(other.Raw);

    public override string ToString()
        => IsNull ? "Null" : $"(g{Generation}:m{ModuleId}:{Token.ToNamedString()})";
}

/// <summary>
/// 256-bit presence bitmask corresponding to all 256 <see cref="TableId"/> slots.
/// Supports O(1) dense directory indexing via hardware popcount.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 32)]
public struct TableMask256 : IEquatable<TableMask256>
{
    [FieldOffset(0)] public ulong W0;
    [FieldOffset(8)] public ulong W1;
    [FieldOffset(16)] public ulong W2;
    [FieldOffset(24)] public ulong W3;

    public readonly bool IsSet(TableId table)
    {
        int id = (int)table;
        int word = id >> 6;
        ulong bit = 1UL << (id & 63);
        return word switch
        {
            0 => (W0 & bit) != 0,
            1 => (W1 & bit) != 0,
            2 => (W2 & bit) != 0,
            3 => (W3 & bit) != 0,
            _ => false
        };
    }

    public void Set(TableId table)
    {
        int id = (int)table;
        int word = id >> 6;
        ulong bit = 1UL << (id & 63);
        switch (word)
        {
            case 0: W0 |= bit; break;
            case 1: W1 |= bit; break;
            case 2: W2 |= bit; break;
            case 3: W3 |= bit; break;
        }
    }

    public void Clear(TableId table)
    {
        int id = (int)table;
        int word = id >> 6;
        ulong mask = ~(1UL << (id & 63));
        switch (word)
        {
            case 0: W0 &= mask; break;
            case 1: W1 &= mask; break;
            case 2: W2 &= mask; break;
            case 3: W3 &= mask; break;
        }
    }

    /// <summary>Returns the total number of present tables.</summary>
    public readonly int PopCount()
        => BitOperations.PopCount(W0)
         + BitOperations.PopCount(W1)
         + BitOperations.PopCount(W2)
         + BitOperations.PopCount(W3);

    /// <summary>
    /// Returns the dense directory index for <paramref name="table"/>, or <c>-1</c> if absent.
    /// </summary>
    public readonly int GetDirectoryIndex(TableId table)
    {
        if (!IsSet(table))
            return -1;

        int id = (int)table;
        int word = id >> 6;
        int bitIndex = id & 63;
        ulong belowMask = bitIndex == 0 ? 0UL : (1UL << bitIndex) - 1UL;

        return word switch
        {
            0 => BitOperations.PopCount(W0 & belowMask),
            1 => BitOperations.PopCount(W0) + BitOperations.PopCount(W1 & belowMask),
            2 => BitOperations.PopCount(W0) + BitOperations.PopCount(W1) + BitOperations.PopCount(W2 & belowMask),
            3 => BitOperations.PopCount(W0) + BitOperations.PopCount(W1) + BitOperations.PopCount(W2) + BitOperations.PopCount(W3 & belowMask),
            _ => -1
        };
    }

    public readonly bool Equals(TableMask256 other)
        => W0 == other.W0 && W1 == other.W1 && W2 == other.W2 && W3 == other.W3;

    public override readonly bool Equals(object? obj) => obj is TableMask256 m && Equals(m);
    public override readonly int GetHashCode() => HashCode.Combine(W0, W1, W2, W3);
    public static bool operator ==(TableMask256 left, TableMask256 right) => left.Equals(right);
    public static bool operator !=(TableMask256 left, TableMask256 right) => !left.Equals(right);
}

