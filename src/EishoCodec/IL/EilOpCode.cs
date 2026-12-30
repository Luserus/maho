using System;

namespace EishoCodec.IL;

/// <summary>
/// Primary 1-byte opcodes for Eisho Intermediate Language (<c>EIL</c>).
/// Pure ALU, bitwise, comparison, conversion, and syscall operations are invoked through ordinary <see cref="Call"/>
/// referencing <c>FuncDef</c>/<c>MemberRef</c> rows bound in <c>IntrinsicBinding</c> (<c>0x2B</c>).
/// Slots <c>0x80..0xEF</c> are reserved for future extensions; <c>0xFF</c> is the extended opcode escape.
/// </summary>
public enum EilOpCode : byte
{
    // 0x00..0x0F — Meta, Traps, Hints & Diagnostics
    Nop = 0x00,
    Unreachable = 0x01,
    Trap = 0x02,
    DebugBreak = 0x03,
    DebugLoc = 0x04,
    Assume = 0x05,
    AssertInit = 0x06,
    HintBranch = 0x07,
    HintInline = 0x08,
    HintGcSafe = 0x09,

    // 0x10..0x1F — Variable Lifecycle, Assignments, Ownership, Borrows & Drops
    VarLive = 0x10,
    VarDead = 0x11,
    AssignInit = 0x12,
    Assign = 0x13,
    AssignRaw = 0x14,
    BorrowShared = 0x15,
    BorrowMut = 0x16,
    Reborrow = 0x17,
    BorrowEnd = 0x18,
    AddrOf = 0x19,
    Drop = 0x1A,
    DropCond = 0x1B,
    DropAuto = 0x1C,
    DropFlagSet = 0x1D,

    // 0x20..0x2F — Constants (payload wire shapes; always carry table type MetaToken)
    ConstInt = 0x20,
    ConstFloat = 0x21,
    ConstStr = 0x22,
    ConstNull = 0x23,
    ConstDef = 0x24,
    ConstInit = 0x25,
    ConstParam = 0x26,

    // 0x30..0x3F — Control Flow, Calls & Exceptions
    Br = 0x30,
    BrIf = 0x31,
    Switch = 0x32,
    Select = 0x33,
    Call = 0x34,
    CallVirt = 0x35,
    CallDyn = 0x36,
    CallIndirect = 0x37,
    CallExtern = 0x38,
    TailCall = 0x39,
    Ret = 0x3A,
    Throw = 0x3B,
    Rethrow = 0x3C,
    Resume = 0x3D,
    CatchVal = 0x3E,

    // 0x40..0x4F — Type Casts, Trait Objects & Optionals
    CastBit = 0x40,
    CastPtr = 0x41,
    CastPtrInt = 0x42,
    CastUpcast = 0x43,
    CastDowncast = 0x44,
    CastIsType = 0x45,
    DynMake = 0x46,
    DynData = 0x47,
    DynVTable = 0x48,
    OptSome = 0x49,
    OptUnwrap = 0x4A,
    OptIsSome = 0x4B,
    CmpIsNull = 0x4C,

    // 0x50..0x5F — Aggregates, Enums, Unions, Tuples, Arrays, Closures & Variadic Packs
    AggStruct = 0x50,
    AggTuple = 0x51,
    AggArray = 0x52,
    AggArrayRepeat = 0x53,
    AggSlice = 0x54,
    AggSlicePtr = 0x55,
    AggSliceLen = 0x56,
    AggVariant = 0x57,
    AggUntagged = 0x58,
    AggDiscriminant = 0x59,
    AggDiscriminantSet = 0x5A,
    AggClosure = 0x5B,
    AggFnPtr = 0x5C,
    PackMake = 0x5D,
    PackLen = 0x5E,
    PackExpand = 0x5F,

    // 0x60..0x6F — Memory, Allocation, GC Runtime & Atomics
    AllocStack = 0x60,
    AllocGcObj = 0x61,
    AllocGcArray = 0x62,
    GcBox = 0x63,
    GcUnbox = 0x64,
    GcWriteBarrier = 0x65,
    GcPin = 0x66,
    GcUnpin = 0x67,
    PtrOffset = 0x68,
    PtrDiff = 0x69,
    MemCopy = 0x6A,
    MemMove = 0x6B,
    MemFill = 0x6C,
    MemFence = 0x6D,
    AtomicLoadStore = 0x6E,
    AtomicRmwCas = 0x6F,

    // 0x70..0x7F — Generics, Layout Queries, Reflection Tokens & Const Eval
    TypeSizeOf = 0x70,
    TypeAlignOf = 0x71,
    TypeStrideOf = 0x72,
    TypeOffsetOf = 0x73,
    TypeTraitQuery = 0x74,
    TypeToken = 0x75,
    FuncToken = 0x76,
    FieldToken = 0x77,
    ConstEval = 0x78,
    InstMethodSpec = 0x79,
    TargetDefined = 0x7A,
    AggArrayWith = 0x7B,

    // 0xFF — Extended Opcode Escape (followed by uleb128 extOp)
    Extended = 0xFF
}

[Flags]
public enum EilBodyFlags : ushort
{
    None = 0,
    IsOpenGeneric = 1 << 0,
    HasHiddenDropFlags = 1 << 1,
    HasLoans = 1 << 2,
    HasGcOps = 1 << 3,
    HasUnsafeOps = 1 << 4,
    HasDebugMarkers = 1 << 5,
    IsAsyncOrGen = 1 << 6,
    HasVarArgs = 1 << 7
}

public enum EilPlaceRootKind : byte
{
    Var = 0,
    Global = 1
}

public enum EilPlaceProjKind : byte
{
    Field = 0,
    FieldSpec = 1,
    Index = 2,
    DerefRef = 3,
    DerefPtr = 4,
    Variant = 5,
    TupleElem = 6,
    PackElem = 7,
    Slice = 8,
    DynData = 9
}

public enum EilOperandKind : byte
{
    Copy = 0,
    Move = 1,
    CopyOrMove = 2,
    Read = 3,
    Const = 4
}

public enum EilConstKind : byte
{
    Int = 0,
    Float = 1,
    Str = 2,
    Null = 3,
    Def = 4,
    Init = 5,
    Param = 6
}

public enum EilConstInitKind : byte
{
    ZeroInit = 0,
    Default = 1,
    Undef = 2,
    RawBlob = 3
}

public enum EilBorrowKind : byte
{
    AliasOrRef = 0,
    EphemeralCall = 1,
    ManagedRef = 2
}

public enum EilTrapReason : byte
{
    Panic = 0,
    OutOfBounds = 1,
    DivideByZero = 2,
    Overflow = 3,
    NullDeref = 4,
    InvalidCast = 5,
    Uninitialized = 6,
    DoubleDrop = 7,
    StackOverflow = 8,
    Alignment = 9
}

public enum EilMemoryOrder : byte
{
    Relaxed = 0,
    Acquire = 1,
    Release = 2,
    AcqRel = 3,
    SeqCst = 4
}

public enum EilAtomicOp : byte
{
    Xchg = 0,
    Add = 1,
    Sub = 2,
    And = 3,
    Or = 4,
    Xor = 5,
    Min = 6,
    Max = 7,
    Cas = 8
}

public enum EilTraitQuery : byte
{
    IsCopy = 0,
    IsMove = 1,
    NeedsDrop = 2,
    IsManaged = 3,
    IsSized = 4,
    IsBlittable = 5,
    HasGcPtrs = 6
}

/// <summary>Helpers describing EIL opcode properties.</summary>
public static class EilOpCodeInfo
{
    public static bool IsTerminator(EilOpCode op) => op is
        EilOpCode.Br or
        EilOpCode.BrIf or
        EilOpCode.Switch or
        EilOpCode.TailCall or
        EilOpCode.Ret or
        EilOpCode.Throw or
        EilOpCode.Rethrow or
        EilOpCode.Resume or
        EilOpCode.Unreachable or
        EilOpCode.Trap;

    public static string GetMnemonic(EilOpCode op) => op switch
    {
        EilOpCode.Nop => "nop",
        EilOpCode.Unreachable => "unreachable",
        EilOpCode.Trap => "trap",
        EilOpCode.DebugBreak => "debug.break",
        EilOpCode.DebugLoc => "debug.loc",
        EilOpCode.Assume => "assume",
        EilOpCode.AssertInit => "assert.init",
        EilOpCode.HintBranch => "hint.branch",
        EilOpCode.HintInline => "hint.inline",
        EilOpCode.HintGcSafe => "hint.gc_safe",
        EilOpCode.VarLive => "var.live",
        EilOpCode.VarDead => "var.dead",
        EilOpCode.AssignInit => "assign.init",
        EilOpCode.Assign => "assign",
        EilOpCode.AssignRaw => "assign.raw",
        EilOpCode.BorrowShared => "borrow.shared",
        EilOpCode.BorrowMut => "borrow.mut",
        EilOpCode.Reborrow => "reborrow",
        EilOpCode.BorrowEnd => "borrow.end",
        EilOpCode.AddrOf => "addr.of",
        EilOpCode.Drop => "drop",
        EilOpCode.DropCond => "drop.cond",
        EilOpCode.DropAuto => "drop.auto",
        EilOpCode.DropFlagSet => "drop_flag.set",
        EilOpCode.ConstInt => "const.int",
        EilOpCode.ConstFloat => "const.float",
        EilOpCode.ConstStr => "const.str",
        EilOpCode.ConstNull => "const.null",
        EilOpCode.ConstDef => "const.def",
        EilOpCode.ConstInit => "const.init",
        EilOpCode.ConstParam => "const.param",
        EilOpCode.Br => "br",
        EilOpCode.BrIf => "br.if",
        EilOpCode.Switch => "switch",
        EilOpCode.Select => "select",
        EilOpCode.Call => "call",
        EilOpCode.CallVirt => "call.virt",
        EilOpCode.CallDyn => "call.dyn",
        EilOpCode.CallIndirect => "call.indirect",
        EilOpCode.CallExtern => "call.extern",
        EilOpCode.TailCall => "tailcall",
        EilOpCode.Ret => "ret",
        EilOpCode.Throw => "throw",
        EilOpCode.Rethrow => "rethrow",
        EilOpCode.Resume => "resume",
        EilOpCode.CatchVal => "catch.val",
        EilOpCode.CastBit => "cast.bit",
        EilOpCode.CastPtr => "cast.ptr",
        EilOpCode.CastPtrInt => "cast.ptr_int",
        EilOpCode.CastUpcast => "cast.upcast",
        EilOpCode.CastDowncast => "cast.downcast",
        EilOpCode.CastIsType => "cast.is_type",
        EilOpCode.DynMake => "dyn.make",
        EilOpCode.DynData => "dyn.data",
        EilOpCode.DynVTable => "dyn.vtable",
        EilOpCode.OptSome => "opt.some",
        EilOpCode.OptUnwrap => "opt.unwrap",
        EilOpCode.OptIsSome => "opt.is_some",
        EilOpCode.CmpIsNull => "cmp.is_null",
        EilOpCode.AggStruct => "agg.struct",
        EilOpCode.AggTuple => "agg.tuple",
        EilOpCode.AggArray => "agg.array",
        EilOpCode.AggArrayRepeat => "agg.array_repeat",
        EilOpCode.AggArrayWith => "agg.array_with",
        EilOpCode.AggSlice => "agg.slice",
        EilOpCode.AggSlicePtr => "agg.slice_ptr",
        EilOpCode.AggSliceLen => "agg.slice_len",
        EilOpCode.AggVariant => "agg.variant",
        EilOpCode.AggUntagged => "agg.untagged",
        EilOpCode.AggDiscriminant => "agg.discriminant",
        EilOpCode.AggDiscriminantSet => "agg.discriminant_set",
        EilOpCode.AggClosure => "agg.closure",
        EilOpCode.AggFnPtr => "agg.fn_ptr",
        EilOpCode.PackMake => "pack.make",
        EilOpCode.PackLen => "pack.len",
        EilOpCode.PackExpand => "pack.expand",
        EilOpCode.AllocStack => "alloc.stack",
        EilOpCode.AllocGcObj => "alloc.gc_obj",
        EilOpCode.AllocGcArray => "alloc.gc_array",
        EilOpCode.GcBox => "gc.box",
        EilOpCode.GcUnbox => "gc.unbox",
        EilOpCode.GcWriteBarrier => "gc.write_barrier",
        EilOpCode.GcPin => "gc.pin",
        EilOpCode.GcUnpin => "gc.unpin",
        EilOpCode.PtrOffset => "ptr.offset",
        EilOpCode.PtrDiff => "ptr.diff",
        EilOpCode.MemCopy => "mem.copy",
        EilOpCode.MemMove => "mem.move",
        EilOpCode.MemFill => "mem.fill",
        EilOpCode.MemFence => "mem.fence",
        EilOpCode.AtomicLoadStore => "atomic.load_store",
        EilOpCode.AtomicRmwCas => "atomic.rmw_cas",
        EilOpCode.TypeSizeOf => "type.sizeof",
        EilOpCode.TypeAlignOf => "type.alignof",
        EilOpCode.TypeStrideOf => "type.strideof",
        EilOpCode.TypeOffsetOf => "type.offsetof",
        EilOpCode.TypeTraitQuery => "type.trait_query",
        EilOpCode.TypeToken => "type.token",
        EilOpCode.FuncToken => "func.token",
        EilOpCode.FieldToken => "field.token",
        EilOpCode.ConstEval => "const.eval",
        EilOpCode.InstMethodSpec => "inst.method_spec",
        EilOpCode.TargetDefined => "target.defined",
        EilOpCode.Extended => "ext",
        _ => $"op_0x{(byte)op:X2}"
    };
}

