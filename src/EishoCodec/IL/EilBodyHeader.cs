using System;
using System.Runtime.InteropServices;

namespace EishoCodec.IL;

/// <summary>
/// Fixed 16-byte header at the start of every EIL function body inside <c>#IL</c>,
/// referenced by <c>FunctionBodyRow.IlOffset</c> / <c>IlLength</c>.
/// Slot layout:
/// <list type="bullet">
/// <item><c>[0 .. ParamCount)</c>: parameters (<c>$0..</c>)</item>
/// <item><c>[ParamCount .. VarCount - TempCount)</c>: declared locals &amp; drop flags (<c>var $N</c>)</item>
/// <item><c>[VarCount - TempCount .. VarCount)</c>: compiler temporaries (<c>%0..</c>)</item>
/// </list>
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 16)]
public struct EilBodyHeader
{
    public const ushort CurrentVersion = 1;
    public const int ByteSize = 16;

    [FieldOffset(0)] public ushort Version;
    [FieldOffset(2)] public EilBodyFlags Flags;
    [FieldOffset(4)] public ushort ParamCount;
    [FieldOffset(6)] public ushort VarCount;
    [FieldOffset(8)] public uint BlockCount;
    [FieldOffset(12)] public ushort TempCount;
    [FieldOffset(14)] public ushort Reserved;

    /// <summary>Number of non-temporary slots (parameters + declared locals/drop flags).</summary>
    public readonly ushort NamedVarCount => TempCount <= VarCount ? (ushort)(VarCount - TempCount) : (ushort)0;
}

