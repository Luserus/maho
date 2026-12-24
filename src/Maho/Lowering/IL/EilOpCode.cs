namespace Maho.Lowering.IL;

/// <summary>
/// Compact 1-byte stack-machine opcode encoding for Eisho Intermediate Language (<c>EIL</c>).
/// All integer/offset operands are little-endian; metadata references encode 32-bit <see cref="EishoCodec.MetaToken"/> values.
/// </summary>
public enum EilOpCode : byte
{
    // Control / Stack hygiene
    Nop = 0x00,
    Pop = 0x01,
    Dup = 0x02,
    Unreachable = 0x03,

    // Constants
    LdNull = 0x10,
    LdcBool = 0x11,        // u8 (0 | 1)
    LdcI64 = 0x12,         // i64 LE
    LdcF64 = 0x13,         // f64 LE
    LdcChar = 0x14,        // u32 LE Unicode scalar
    LdcStr = 0x15,         // u32 LE (#UserStrings offset)

    // Arguments & Locals
    LdArg = 0x20,          // u16 LE slot index
    LdLoc = 0x21,          // u16 LE slot index
    StLoc = 0x22,          // u16 LE slot index
    LdGlobal = 0x23,       // MetaToken (GlobalDef / GlobalInst / MemberRef)
    StGlobal = 0x24,       // MetaToken
    LdConst = 0x25,        // MetaToken (ConstDef)

    // Arithmetic / Bitwise / Unary
    Add = 0x30,
    Sub = 0x31,
    Mul = 0x32,
    Div = 0x33,
    Rem = 0x34,
    Neg = 0x35,
    Not = 0x36,            // logical NOT
    BitNot = 0x37,         // bitwise complement
    And = 0x38,
    Or = 0x39,
    Xor = 0x3A,
    Shl = 0x3B,
    Shr = 0x3C,

    // Comparisons (push bool)
    Eq = 0x40,
    Ne = 0x41,
    Lt = 0x42,
    Le = 0x43,
    Gt = 0x44,
    Ge = 0x45,

    // Branches (operand: i32 LE byte offset relative to end of instruction)
    Br = 0x50,
    BrTrue = 0x51,
    BrFalse = 0x52,
    Ret = 0x53,
    RetVoid = 0x54,
    Throw = 0x55,

    // Calls & Members
    Call = 0x60,           // MetaToken + u16 arg count
    CallVirt = 0x61,       // MetaToken + u16 arg count
    CallIndirect = 0x62,   // u16 arg count
    LdFld = 0x63,          // MetaToken (FieldDef / FieldSpec / MemberRef)
    StFld = 0x64,          // MetaToken
    LdFunc = 0x65,         // MetaToken (FuncDef / MethodSpec)

    // Types / Objects / Generics
    NewObj = 0x70,         // MetaToken (ctor or type) + u16 arg count
    Cast = 0x71,           // MetaToken (target type)
    Box = 0x72,            // MetaToken
    Unbox = 0x73,          // MetaToken
    SizeOf = 0x74,         // MetaToken
    LdToken = 0x75,        // MetaToken

    // Ownership / Drop elaboration markers
    Move = 0x80,           // u16 LE local slot
    Drop = 0x81            // u16 LE local slot
}

