using System;

namespace EishoCodec.IL;

/// <summary>
/// Canonical language-agnostic <c>IntrinsicBinding.OpOrSysId</c> registry shared by EIL lowerers,
/// JIT compilers, LLVM backends, verifiers, and reflection.
/// </summary>
public static class EilIntrinsicOps
{
    public const uint None = 0x0000;

    // 0x0001..0x00FF — Intrinsic Type Identity & ABI
    public const uint TypeNever = 0x0001;
    public const uint TypeBool = 0x0002;
    public const uint TypeI8 = 0x0003;
    public const uint TypeI16 = 0x0004;
    public const uint TypeI32 = 0x0005;
    public const uint TypeI64 = 0x0006;
    public const uint TypeI128 = 0x0007;
    public const uint TypeU8 = 0x0008;
    public const uint TypeU16 = 0x0009;
    public const uint TypeU32 = 0x000A;
    public const uint TypeU64 = 0x000B;
    public const uint TypeU128 = 0x000C;
    public const uint TypeISize = 0x000D;
    public const uint TypeUSize = 0x000E;
    public const uint TypeF16 = 0x000F;
    public const uint TypeF32 = 0x0010;
    public const uint TypeF64 = 0x0011;
    public const uint TypeChar = 0x0012;
    public const uint TypeStr = 0x0013;
    public const uint TypeObject = 0x0014;
    public const uint TypeClass = 0x0015;
    public const uint TypeStruct = 0x0016;
    public const uint TypeFunction = 0x0017;
    public const uint TypeManagedRef = 0x0018;
    public const uint TypeTuple = 0x0019;
    public const uint TypeOptional = 0x001A;
    public const uint TypeSlice = 0x001B;
    public const uint TypeArray = 0x001C;
    public const uint TypeF128 = 0x001D;

    // 0x0100..0x01FF — Integer ALU
    public const uint AddWrap = 0x0100;
    public const uint AddCheck = 0x0101;
    public const uint AddSat = 0x0102;
    public const uint AddUnchecked = 0x0103;
    public const uint AddOvf = 0x0104;
    public const uint SubWrap = 0x0105;
    public const uint SubCheck = 0x0106;
    public const uint SubSat = 0x0107;
    public const uint SubUnchecked = 0x0108;
    public const uint SubOvf = 0x0109;
    public const uint MulWrap = 0x010A;
    public const uint MulCheck = 0x010B;
    public const uint MulSat = 0x010C;
    public const uint MulUnchecked = 0x010D;
    public const uint MulOvf = 0x010E;
    public const uint DivS = 0x010F;
    public const uint DivU = 0x0110;
    public const uint RemS = 0x0111;
    public const uint RemU = 0x0112;
    public const uint NegWrap = 0x0113;
    public const uint NegCheck = 0x0114;
    public const uint Abs = 0x0115;
    public const uint MinS = 0x0116;
    public const uint MinU = 0x0117;
    public const uint MaxS = 0x0118;
    public const uint MaxU = 0x0119;
    public const uint AddAssignWrap = 0x0120;
    public const uint SubAssignWrap = 0x0121;
    public const uint MulAssignWrap = 0x0122;
    public const uint DivAssignS = 0x0123;
    public const uint DivAssignU = 0x0124;
    public const uint RemAssignS = 0x0125;
    public const uint RemAssignU = 0x0126;

    // 0x0200..0x02FF — Float ALU
    public const uint FAdd = 0x0200;
    public const uint FSub = 0x0201;
    public const uint FMul = 0x0202;
    public const uint FDiv = 0x0203;
    public const uint FRem = 0x0204;
    public const uint FNeg = 0x0205;
    public const uint FAbs = 0x0206;
    public const uint Fma = 0x0207;
    public const uint Sqrt = 0x0208;
    public const uint FMin = 0x0209;
    public const uint FMax = 0x020A;
    public const uint Floor = 0x020B;
    public const uint Ceil = 0x020C;
    public const uint Round = 0x020D;
    public const uint Trunc = 0x020E;
    public const uint FAddAssign = 0x0210;
    public const uint FSubAssign = 0x0211;
    public const uint FMulAssign = 0x0212;
    public const uint FDivAssign = 0x0213;
    public const uint FRemAssign = 0x0214;

    // 0x0300..0x03FF — Bitwise & Shifts
    public const uint BitAnd = 0x0300;
    public const uint BitOr = 0x0301;
    public const uint BitXor = 0x0302;
    public const uint BitNot = 0x0303;
    public const uint Shl = 0x0304;
    public const uint ShlCheck = 0x0305;
    public const uint ShrL = 0x0306;
    public const uint ShrA = 0x0307;
    public const uint Rotl = 0x0308;
    public const uint Rotr = 0x0309;
    public const uint Clz = 0x030A;
    public const uint Ctz = 0x030B;
    public const uint Popcnt = 0x030C;
    public const uint Bswap = 0x030D;
    public const uint BitAndAssign = 0x0310;
    public const uint BitOrAssign = 0x0311;
    public const uint BitXorAssign = 0x0312;
    public const uint ShlAssign = 0x0313;
    public const uint ShrLAssign = 0x0314;
    public const uint ShrAAssign = 0x0315;

    // 0x0400..0x04FF — Comparisons
    public const uint IEq = 0x0400;
    public const uint INe = 0x0401;
    public const uint SLt = 0x0402;
    public const uint SLe = 0x0403;
    public const uint SGt = 0x0404;
    public const uint SGe = 0x0405;
    public const uint ULt = 0x0406;
    public const uint ULe = 0x0407;
    public const uint UGt = 0x0408;
    public const uint UGe = 0x0409;
    public const uint FOEq = 0x040A;
    public const uint FONe = 0x040B;
    public const uint FOLt = 0x040C;
    public const uint FOLe = 0x040D;
    public const uint FOGt = 0x040E;
    public const uint FOGe = 0x040F;
    public const uint FOrd = 0x0410;
    public const uint FUno = 0x0411;
    public const uint PtrEq = 0x0412;
    public const uint PtrNe = 0x0413;
    public const uint PtrLt = 0x0414;
    public const uint PtrLe = 0x0415;
    public const uint PtrGt = 0x0416;
    public const uint PtrGe = 0x0417;
    public const uint RefEq = 0x0418;

    // 0x0500..0x05FF — Numeric Conversions
    public const uint CastIntS = 0x0500;
    public const uint CastIntU = 0x0501;
    public const uint CastIntCheck = 0x0502;
    public const uint CastFloat = 0x0503;
    public const uint I2F = 0x0504;
    public const uint U2F = 0x0505;
    public const uint F2I = 0x0506;
    public const uint F2U = 0x0507;
    public const uint F2ISat = 0x0508;
    public const uint F2USat = 0x0509;
    public const uint F2ICheck = 0x050A;

    // 0x0600..0x06FF — Cross-Platform OS / Runtime Syscalls
    public const uint SysRead = 0x0600;
    public const uint SysWrite = 0x0601;
    public const uint SysOpen = 0x0602;
    public const uint SysClose = 0x0603;
    public const uint SysSeek = 0x0604;
    public const uint SysExit = 0x0605;
    public const uint SysAlloc = 0x0606;
    public const uint SysFree = 0x0607;
    public const uint SysRealloc = 0x0608;
    public const uint SysTimeNowNs = 0x0609;
    public const uint SysClockMonoNs = 0x060A;
    public const uint SysEnvGet = 0x060B;
    public const uint SysArgs = 0x060C;
    public const uint SysTrap = 0x060D;
    public const uint GcCollect = 0x0610;
    public const uint GcTotalMemory = 0x0611;
    public const uint ThreadSpawn = 0x0620;
    public const uint ThreadJoin = 0x0621;
    public const uint ThreadSleepNs = 0x0622;
    public const uint CpuCount = 0x0623;
    public const uint RdTsc = 0x0624;

    // 0x0700..0x07FF — Memory, Address, Deref, Construction & Logical Intrinsics
    public const uint AddressOf = 0x0700;
    public const uint AddressOfMut = 0x0701;
    public const uint Deref = 0x0702;
    public const uint Arrow = 0x0703;
    public const uint StructNew = 0x0704;
    public const uint DefaultInit = 0x0705;
    public const uint ClassNew = 0x0706;
    public const uint MemoryZeroed = 0x0707;
    public const uint LogicalAnd = 0x0710;
    public const uint LogicalOr = 0x0711;
    public const uint LogicalNot = 0x0712;

    /// <summary>Maps a canonical intrinsic name string (e.g. from <c>[IntrinsicType]</c> / <c>[IntrinsicFunction]</c>) to its <c>OpOrSysId</c>.</summary>
    public static uint ResolveId(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return None;

        // Strip trailing parameter signature "(...)" if present, e.g. "Int32.Add(Int32, Int32)" -> "Int32.Add".
        string trimmed = name;
        int parenIdx = trimmed.IndexOf('(');
        if (parenIdx > 0)
            trimmed = trimmed[..parenIdx];

        // Handle qualified "Type.Op" and "Type.Cast<Target>" forms.
        int dotIdx = trimmed.IndexOf('.');
        if (dotIdx > 0 && dotIdx < trimmed.Length - 1)
        {
            string prefix = trimmed[..dotIdx];
            string member = trimmed[(dotIdx + 1)..];

            if (member.StartsWith("Cast<", StringComparison.Ordinal) && member.EndsWith('>'))
            {
                string target = member[5..^1];
                return ResolveCastId(prefix, target);
            }

            if (string.Equals(prefix, "Sys", StringComparison.Ordinal))
            {
                return member switch
                {
                    "Read" => SysRead,
                    "Write" => SysWrite,
                    "Open" => SysOpen,
                    "Close" => SysClose,
                    "Seek" => SysSeek,
                    "Exit" => SysExit,
                    "Abort" => SysTrap,
                    "VirtualAlloc" => SysAlloc,
                    "VirtualFree" => SysFree,
                    "RealtimeEpochNanos" => SysTimeNowNs,
                    "MonotonicNanos" => SysClockMonoNs,
                    "EnvGet" => SysEnvGet,
                    "ArgCount" or "GetArg" => SysArgs,
                    _ => None
                };
            }

            bool isFloat = prefix.StartsWith("Float", StringComparison.Ordinal);
            bool isUnsigned = prefix.StartsWith("UInt", StringComparison.Ordinal) || string.Equals(prefix, "NUInt", StringComparison.Ordinal) || string.Equals(prefix, "Char", StringComparison.Ordinal);
            bool isPtr = prefix is "Pointer" or "MutablePointer" or "Ptr";
            bool isRef = prefix is "Reference" or "MutableReference" or "ManagedReference" or "MutableManagedReference";

            uint qualified = member switch
            {
                "Addition" or "Add" => isFloat ? FAdd : AddWrap,
                "AdditionAssignment" or "AddAssign" => isFloat ? FAddAssign : AddAssignWrap,
                "Subtraction" or "Sub" or "Subtract" => isFloat ? FSub : SubWrap,
                "SubtractionAssignment" or "SubAssign" => isFloat ? FSubAssign : SubAssignWrap,
                "Multiplication" or "Mul" or "Multiply" => isFloat ? FMul : MulWrap,
                "MultiplicationAssignment" or "MulAssign" => isFloat ? FMulAssign : MulAssignWrap,
                "Division" or "Div" or "Divide" => isFloat ? FDiv : (isUnsigned ? DivU : DivS),
                "DivisionAssignment" or "DivAssign" => isFloat ? FDivAssign : (isUnsigned ? DivAssignU : DivAssignS),
                "Remainder" or "Rem" => isFloat ? FRem : (isUnsigned ? RemU : RemS),
                "RemainderAssignment" or "RemAssign" => isFloat ? FRemAssign : (isUnsigned ? RemAssignU : RemAssignS),
                "UnaryNegation" or "Neg" or "Negate" => isFloat ? FNeg : NegWrap,
                "UnaryPositive" or "Positive" => isFloat ? FAdd : AddWrap,
                "BitwiseAnd" => BitAnd,
                "LogicalAnd" => LogicalAnd,
                "BitwiseAndAssignment" or "BitAndAssign" => BitAndAssign,
                "BitwiseOr" => BitOr,
                "LogicalOr" => LogicalOr,
                "BitwiseOrAssignment" or "BitOrAssign" => BitOrAssign,
                "BitwiseXor" => BitXor,
                "BitwiseXorAssignment" or "BitXorAssign" => BitXorAssign,
                "BitwiseNot" => BitNot,
                "LogicalNot" => LogicalNot,
                "AddressOf" => AddressOf,
                "AddressOfMut" => AddressOfMut,
                "Deref" => Deref,
                "Arrow" => Arrow,
                "New" => string.Equals(prefix, "Class", StringComparison.Ordinal) ? ClassNew : StructNew,
                "DefaultInit" => DefaultInit,
                "Zeroed" => string.Equals(prefix, "Memory", StringComparison.Ordinal) ? MemoryZeroed : None,
                "LeftShift" or "Shl" => Shl,
                "LeftShiftAssignment" or "ShlAssign" => ShlAssign,
                "RightShift" or "Shr" => isUnsigned ? ShrL : ShrA,
                "RightShiftAssignment" or "ShrAssign" => isUnsigned ? ShrLAssign : ShrAAssign,
                "RotateLeft" or "Rotl" => Rotl,
                "RotateRight" or "Rotr" => Rotr,
                "Equality" or "Eq" => isFloat ? FOEq : (isPtr ? PtrEq : (isRef ? RefEq : IEq)),
                "Inequality" or "Ne" => isFloat ? FONe : (isPtr ? PtrNe : INe),
                "LessThan" or "Lt" => isFloat ? FOLt : (isPtr ? PtrLt : (isUnsigned ? ULt : SLt)),
                "LessThanOrEqual" or "Le" => isFloat ? FOLe : (isPtr ? PtrLe : (isUnsigned ? ULe : SLe)),
                "GreaterThan" or "Gt" => isFloat ? FOGt : (isPtr ? PtrGt : (isUnsigned ? UGt : SGt)),
                "GreaterThanOrEqual" or "Ge" => isFloat ? FOGe : (isPtr ? PtrGe : (isUnsigned ? UGe : SGe)),
                _ => None
            };
            if (qualified != None)
                return qualified;
        }

        return trimmed switch
        {
            "Never" => TypeNever,
            "Bool" or "Boolean" => TypeBool,
            "Int8" => TypeI8,
            "Int16" => TypeI16,
            "Int32" => TypeI32,
            "Int64" => TypeI64,
            "Int128" => TypeI128,
            "UInt8" => TypeU8,
            "UInt16" => TypeU16,
            "UInt32" => TypeU32,
            "UInt64" => TypeU64,
            "UInt128" => TypeU128,
            "NInt" or "IntPtr" or "ISize" => TypeISize,
            "NUInt" or "UIntPtr" or "USize" => TypeUSize,
            "Float16" => TypeF16,
            "Float32" => TypeF32,
            "Float64" => TypeF64,
            "Float128" => TypeF128,
            "Char" => TypeChar,
            "Str" or "String" => TypeStr,
            "Object" => TypeObject,
            "Class" => TypeClass,
            "Struct" => TypeStruct,
            "Function" => TypeFunction,
            "ManagedReference" => TypeManagedRef,
            "Tuple" => TypeTuple,
            "Optional" => TypeOptional,
            "Slice" => TypeSlice,
            "Array" => TypeArray,

            "Addition" or "Add" => AddWrap,
            "Subtraction" or "Sub" => SubWrap,
            "Multiplication" or "Mul" => MulWrap,
            "Division" or "Div" => DivS,
            "Remainder" or "Rem" => RemS,
            "UnaryNegation" or "Neg" => NegWrap,
            "BitwiseAnd" => BitAnd,
            "LogicalAnd" => LogicalAnd,
            "BitwiseOr" => BitOr,
            "LogicalOr" => LogicalOr,
            "BitwiseXor" => BitXor,
            "BitwiseNot" => BitNot,
            "LogicalNot" => LogicalNot,
            "LeftShift" or "Shl" => Shl,
            "RightShift" or "Shr" => ShrA,
            "RotateLeft" or "Rotl" => Rotl,
            "RotateRight" or "Rotr" => Rotr,
            "Equality" or "Eq" => IEq,
            "Inequality" or "Ne" => INe,
            "LessThan" or "Lt" => SLt,
            "LessThanOrEqual" or "Le" => SLe,
            "GreaterThan" or "Gt" => SGt,
            "GreaterThanOrEqual" or "Ge" => SGe,

            "SysRead" => SysRead,
            "SysWrite" => SysWrite,
            "SysOpen" => SysOpen,
            "SysClose" => SysClose,
            "SysSeek" => SysSeek,
            "SysExit" => SysExit,
            "SysAlloc" => SysAlloc,
            "SysFree" => SysFree,
            "SysRealloc" => SysRealloc,
            "SysTimeNowNs" => SysTimeNowNs,
            "SysClockMonoNs" => SysClockMonoNs,
            "SysEnvGet" => SysEnvGet,
            "SysArgs" => SysArgs,
            "SysTrap" => SysTrap,
            "GcCollect" => GcCollect,
            "GcTotalMemory" => GcTotalMemory,
            "ThreadSpawn" => ThreadSpawn,
            "ThreadJoin" => ThreadJoin,
            "ThreadSleepNs" => ThreadSleepNs,
            "CpuCount" => CpuCount,
            "RdTsc" => RdTsc,
            _ => None
        };
    }

    private static uint ResolveCastId(string sourceType, string targetType)
    {
        bool srcFloat = sourceType.StartsWith("Float", StringComparison.Ordinal);
        bool dstFloat = targetType.StartsWith("Float", StringComparison.Ordinal);
        bool srcUnsigned = sourceType.StartsWith("UInt", StringComparison.Ordinal) || sourceType is "NUInt" or "Char" or "Bool";
        bool dstUnsigned = targetType.StartsWith("UInt", StringComparison.Ordinal) || targetType is "NUInt" or "Char" or "Bool";

        if (srcFloat && dstFloat) return CastFloat;
        if (srcFloat) return dstUnsigned ? F2U : F2I;
        if (dstFloat) return srcUnsigned ? U2F : I2F;
        return dstUnsigned ? CastIntU : CastIntS;
    }

    public static string FormatName(uint id) => id switch
    {
        None => "None",
        TypeNever => "Never",
        TypeBool => "Bool",
        TypeI8 => "I8",
        TypeI16 => "I16",
        TypeI32 => "I32",
        TypeI64 => "I64",
        TypeI128 => "I128",
        TypeU8 => "U8",
        TypeU16 => "U16",
        TypeU32 => "U32",
        TypeU64 => "U64",
        TypeU128 => "U128",
        TypeISize => "ISize",
        TypeUSize => "USize",
        TypeF16 => "F16",
        TypeF32 => "F32",
        TypeF64 => "F64",
        TypeF128 => "F128",
        TypeChar => "Char",
        TypeStr => "Str",
        TypeObject => "Object",
        TypeClass => "Class",
        TypeStruct => "Struct",
        TypeFunction => "Function",
        TypeManagedRef => "ManagedRef",
        TypeTuple => "Tuple",
        TypeOptional => "Optional",
        TypeSlice => "Slice",
        TypeArray => "Array",
        AddWrap => "AddWrap",
        AddAssignWrap => "AddAssignWrap",
        SubWrap => "SubWrap",
        SubAssignWrap => "SubAssignWrap",
        MulWrap => "MulWrap",
        MulAssignWrap => "MulAssignWrap",
        DivS => "DivS",
        DivAssignS => "DivAssignS",
        DivU => "DivU",
        DivAssignU => "DivAssignU",
        RemS => "RemS",
        RemAssignS => "RemAssignS",
        RemU => "RemU",
        RemAssignU => "RemAssignU",
        NegWrap => "NegWrap",
        FAdd => "FAdd",
        FAddAssign => "FAddAssign",
        FSub => "FSub",
        FSubAssign => "FSubAssign",
        FMul => "FMul",
        FMulAssign => "FMulAssign",
        FDiv => "FDiv",
        FDivAssign => "FDivAssign",
        FRem => "FRem",
        FRemAssign => "FRemAssign",
        FNeg => "FNeg",
        BitAnd => "BitAnd",
        BitAndAssign => "BitAndAssign",
        BitOr => "BitOr",
        BitOrAssign => "BitOrAssign",
        BitXor => "BitXor",
        BitXorAssign => "BitXorAssign",
        BitNot => "BitNot",
        Shl => "Shl",
        ShlAssign => "ShlAssign",
        ShrL => "ShrL",
        ShrLAssign => "ShrLAssign",
        ShrA => "ShrA",
        ShrAAssign => "ShrAAssign",
        IEq => "IEq",
        INe => "INe",
        SLt => "SLt",
        SLe => "SLe",
        SGt => "SGt",
        SGe => "SGe",
        ULt => "ULt",
        ULe => "ULe",
        UGt => "UGt",
        UGe => "UGe",
        SysRead => "SysRead",
        SysWrite => "SysWrite",
        SysExit => "SysExit",
        SysAlloc => "SysAlloc",
        SysFree => "SysFree",
        GcCollect => "GcCollect",
        AddressOf => "AddressOf",
        AddressOfMut => "AddressOfMut",
        Deref => "Deref",
        Arrow => "Arrow",
        StructNew => "StructNew",
        DefaultInit => "DefaultInit",
        ClassNew => "ClassNew",
        MemoryZeroed => "MemoryZeroed",
        LogicalAnd => "LogicalAnd",
        LogicalOr => "LogicalOr",
        LogicalNot => "LogicalNot",
        _ => $"0x{id:X4}"
    };
}

