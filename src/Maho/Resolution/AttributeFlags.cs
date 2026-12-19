namespace Maho.Resolution;

/// <summary>Bitflags describing visibility and intrinsic/const modifiers of an attribute declaration.</summary>
[System.Flags]
internal enum AttributeFlags : ulong
{
    None        = 0,
    Public      = 1UL << 0,
    Internal    = 1UL << 1,
    Intrinsic   = 1UL << 2,
    Const       = 1UL << 3,
}