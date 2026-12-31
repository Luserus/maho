namespace Maho.Resolution;

/// <summary>Bitflags describing modifiers, visibility, safety, ABI, and lifecycle traits of a function or method symbol.</summary>
[System.Flags]
internal enum FunctionFlags : ulong
{
    None        = 0,
    Public      = 1UL << 0,
    Private     = 1UL << 1,
    Protected   = 1UL << 2,
    Internal    = 1UL << 3,

    Static      = 1UL << 4,
    Virtual      = 1UL << 6,
    Readonly    = 1UL << 7,

    Unsafe      = 1UL << 8,
    Partial     = 1UL << 9,
    Untagged    = 1UL << 10,
    TraitScoped = 1UL << 11,
    Intrinsic   = 1UL << 12,
    Literal     = 1UL << 13,
    Override    = 1UL << 14,
    UnsafeOnly  = 1UL << 15,
    Const       = 1UL << 16,
    ConstOnly   = 1UL << 17,
    Extern      = 1UL << 18,
    Exported    = 1UL << 19,
    ReflectsReadOnly = 1UL << 20,
    ReflectsEmit     = 1UL << 21,
    Async            = 1UL << 22,
}