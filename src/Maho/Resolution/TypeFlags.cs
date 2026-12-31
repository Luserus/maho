namespace Maho.Resolution;

[System.Flags]
internal enum TypeFlags : ulong
{
    None        = 0,
    Public      = 1UL << 0,
    Internal    = 1UL << 1,

    Static      = 1UL << 2,
    Sealed      = 1UL << 3,
    Readonly    = 1UL << 4,

    Unsafe      = 1UL << 5,
    Intrinsic   = 1UL << 6,
    Partial     = 1UL << 7,
    Untagged    = 1UL << 8,
    Private     = 1UL << 9,
    Protected   = 1UL << 10,
    Closed      = 1UL << 11,
    NonInherit  = 1UL << 12,
    Const       = 1UL << 13,
    ConstOnly   = 1UL << 14,
    Managed     = 1UL << 15,
    Auto        = 1UL << 16,
}