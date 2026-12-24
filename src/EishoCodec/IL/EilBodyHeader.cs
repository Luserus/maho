using System.Runtime.InteropServices;

namespace EishoCodec.IL;

/// <summary>
/// Fixed 16-byte header at the start of every EIL function body inside <c>#IL</c>,
/// referenced by <c>FunctionBodyRow.IlOffset</c> / <c>IlLength</c>.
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
    [FieldOffset(12)] public uint Reserved;
}

