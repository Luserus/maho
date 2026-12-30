using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using EishoCodec.Heaps;

namespace EishoCodec.IL;

/// <summary>Decoded EIL instruction returned by <see cref="EilReader"/>.</summary>
public sealed class EilInstruction
{
    public EilOpCode OpCode { get; init; }
    public uint ExtendedOpCode { get; init; }
    public int Offset { get; init; }
    public EilPlace Dst { get; init; }
    public EilPlace TargetPlace { get; init; }
    public MetaToken Token { get; init; }
    public MetaToken SecondaryToken { get; init; }
    public ushort Slot { get; init; }
    public uint VarIndex { get; init; }
    public byte Flags { get; init; }
    public uint TargetBb { get; init; }
    public uint ElseBb { get; init; }
    public (long CaseVal, uint TargetBb)[] SwitchCases { get; init; } = [];
    public EilOperand[] Operands { get; init; } = [];
    public uint DebugFileRow { get; init; }
    public uint DebugLine { get; init; }
    public uint DebugCol { get; init; }
    public uint UserStringOffset { get; init; }
}

/// <summary>Decoded EIL basic block.</summary>
public sealed class EilBlock
{
    public uint Index { get; init; }
    public int Offset { get; init; }
    public List<EilInstruction> Instructions { get; init; } = [];
}

/// <summary>Decoded EIL function body.</summary>
public sealed class EilBody
{
    public EilBodyHeader Header { get; init; }
    public List<EilBlock> Blocks { get; init; } = [];
}

/// <summary>Zero-copy decoder over a serialized EIL function body slice inside <c>#IL</c>.</summary>
public static class EilReader
{
    public static EilBodyHeader ReadHeader(ReadOnlySpan<byte> bodyBytes)
    {
        if (bodyBytes.Length < EilBodyHeader.ByteSize)
            throw new InvalidDataException($"EIL body truncated ({bodyBytes.Length} < {EilBodyHeader.ByteSize} bytes).");
        var hdr = MemoryMarshal.Read<EilBodyHeader>(bodyBytes[..EilBodyHeader.ByteSize]);
        if (hdr.Version != EilBodyHeader.CurrentVersion)
            throw new InvalidDataException($"Unsupported EIL version {hdr.Version} (expected {EilBodyHeader.CurrentVersion}).");
        return hdr;
    }

    public static EilBody Decode(ReadOnlySpan<byte> bodyBytes) => Decode(bodyBytes, out _);

    public static EilBody Decode(ReadOnlySpan<byte> bodyBytes, out int bytesRead)
    {
        var hdr = ReadHeader(bodyBytes);
        int pos = EilBodyHeader.ByteSize;
        var blocks = new List<EilBlock>((int)Math.Min(hdr.BlockCount, 4096));

        for (uint bi = 0; bi < hdr.BlockCount; bi++)
        {
            int blkStart = pos;
            uint instCount = VarInt.ReadUInt32(bodyBytes, ref pos);
            var insts = new List<EilInstruction>((int)Math.Min(instCount, 1024));
            for (uint ii = 0; ii < instCount; ii++)
                insts.Add(ReadInstruction(bodyBytes, ref pos));
            blocks.Add(new EilBlock { Index = bi, Offset = blkStart, Instructions = insts });
        }

        bytesRead = pos;
        return new EilBody { Header = hdr, Blocks = blocks };
    }

    private static EilInstruction ReadInstruction(ReadOnlySpan<byte> data, ref int pos)
    {
        if ((uint)pos >= (uint)data.Length)
            throw new InvalidDataException("Unexpected end of EIL instruction stream.");

        int start = pos;
        var op = (EilOpCode)data[pos++];
        switch (op)
        {
            case EilOpCode.Nop:
            case EilOpCode.Unreachable:
            case EilOpCode.DebugBreak:
            case EilOpCode.HintGcSafe:
            case EilOpCode.Rethrow:
            case EilOpCode.Resume:
                return new EilInstruction { OpCode = op, Offset = start };

            case EilOpCode.Trap:
            case EilOpCode.HintBranch:
            case EilOpCode.HintInline:
            case EilOpCode.MemFence:
                return new EilInstruction { OpCode = op, Offset = start, Flags = ReadU8(data, ref pos) };

            case EilOpCode.DebugLoc:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    DebugFileRow = ReadU32(data, ref pos),
                    DebugLine = ReadU32(data, ref pos),
                    DebugCol = ReadU32(data, ref pos)
                };

            case EilOpCode.Assume:
            case EilOpCode.Ret:
            case EilOpCode.Throw:
                return new EilInstruction { OpCode = op, Offset = start, Operands = [ReadOperand(data, ref pos)] };

            case EilOpCode.AssertInit:
            case EilOpCode.Drop:
            case EilOpCode.DropAuto:
                return new EilInstruction { OpCode = op, Offset = start, TargetPlace = ReadPlace(data, ref pos) };

            case EilOpCode.VarLive:
            case EilOpCode.VarDead:
            case EilOpCode.BorrowEnd:
            case EilOpCode.GcUnpin:
                return new EilInstruction { OpCode = op, Offset = start, VarIndex = VarInt.ReadUInt32(data, ref pos) };

            case EilOpCode.DropCond:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    TargetPlace = ReadPlace(data, ref pos),
                    VarIndex = VarInt.ReadUInt32(data, ref pos)
                };

            case EilOpCode.DropFlagSet:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    VarIndex = VarInt.ReadUInt32(data, ref pos),
                    Flags = ReadU8(data, ref pos)
                };

            case EilOpCode.AssignInit:
            case EilOpCode.Assign:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)]
                };

            case EilOpCode.AssignRaw:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)],
                    Flags = ReadU8(data, ref pos)
                };

            case EilOpCode.BorrowShared:
            case EilOpCode.BorrowMut:
            case EilOpCode.Reborrow:
            case EilOpCode.AddrOf:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    TargetPlace = ReadPlace(data, ref pos),
                    Flags = ReadU8(data, ref pos)
                };

            case EilOpCode.Br:
                return new EilInstruction { OpCode = op, Offset = start, TargetBb = VarInt.ReadUInt32(data, ref pos) };

            case EilOpCode.BrIf:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Operands = [ReadOperand(data, ref pos)],
                    TargetBb = VarInt.ReadUInt32(data, ref pos),
                    ElseBb = VarInt.ReadUInt32(data, ref pos)
                };

            case EilOpCode.Switch:
            {
                var scrut = ReadOperand(data, ref pos);
                uint defBb = VarInt.ReadUInt32(data, ref pos);
                uint count = VarInt.ReadUInt32(data, ref pos);
                var cases = new (long, uint)[count];
                for (uint i = 0; i < count; i++)
                    cases[i] = (VarInt.ReadInt64(data, ref pos), VarInt.ReadUInt32(data, ref pos));
                return new EilInstruction { OpCode = op, Offset = start, Operands = [scrut], TargetBb = defBb, SwitchCases = cases };
            }

            case EilOpCode.Select:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos), ReadOperand(data, ref pos), ReadOperand(data, ref pos)]
                };

            case EilOpCode.Call:
            case EilOpCode.CallExtern:
            case EilOpCode.AggStruct:
            case EilOpCode.AggTuple:
            case EilOpCode.AggArray:
            case EilOpCode.AggArrayWith:
            case EilOpCode.AggVariant:
            case EilOpCode.PackMake:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Token = ReadToken(data, ref pos),
                    Operands = ReadArgs(data, ref pos)
                };

            case EilOpCode.AggArrayRepeat:
            case EilOpCode.AggSlice:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Token = ReadToken(data, ref pos),
                    Operands = [ReadOperand(data, ref pos), ReadOperand(data, ref pos)]
                };

            case EilOpCode.AggUntagged:
            case EilOpCode.AllocStack:
            case EilOpCode.AllocGcArray:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Token = ReadToken(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)]
                };

            case EilOpCode.PackLen:
            case EilOpCode.PackExpand:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)]
                };

            case EilOpCode.MemCopy:
            case EilOpCode.MemMove:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Operands = [ReadOperand(data, ref pos), ReadOperand(data, ref pos), ReadOperand(data, ref pos)],
                    Flags = ReadU8(data, ref pos)
                };

            case EilOpCode.MemFill:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Operands = [ReadOperand(data, ref pos), ReadOperand(data, ref pos), ReadOperand(data, ref pos)]
                };

            case EilOpCode.AtomicLoadStore:
            {
                byte isStore = ReadU8(data, ref pos);
                byte order = ReadU8(data, ref pos);
                byte packed = (byte)((isStore & 0x01) | ((order & 0x0F) << 1));
                if (isStore == 0)
                {
                    return new EilInstruction
                    {
                        OpCode = op,
                        Offset = start,
                        Flags = packed,
                        Dst = ReadPlace(data, ref pos),
                        Operands = [ReadOperand(data, ref pos)]
                    };
                }
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Flags = packed,
                    Operands = [ReadOperand(data, ref pos), ReadOperand(data, ref pos)]
                };
            }

            case EilOpCode.AtomicRmwCas:
            {
                byte atomicOp = ReadU8(data, ref pos);
                byte order = ReadU8(data, ref pos);
                var dst = ReadPlace(data, ref pos);
                var ptr = ReadOperand(data, ref pos);
                var val = ReadOperand(data, ref pos);
                EilOperand[] ops = (EilAtomicOp)atomicOp == EilAtomicOp.Cas
                    ? [ptr, val, ReadOperand(data, ref pos)]
                    : [ptr, val];
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Flags = (byte)((atomicOp & 0x0F) | ((order & 0x0F) << 4)),
                    Dst = dst,
                    Operands = ops
                };
            }

            case EilOpCode.CallVirt:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Token = ReadToken(data, ref pos),
                    Slot = ReadU16(data, ref pos),
                    Operands = ReadArgs(data, ref pos)
                };

            case EilOpCode.CallDyn:
            {
                var dst = ReadPlace(data, ref pos);
                var fat = ReadOperand(data, ref pos);
                var traitTok = ReadToken(data, ref pos);
                ushort slot = ReadU16(data, ref pos);
                var args = ReadArgs(data, ref pos);
                var all = new EilOperand[args.Length + 1];
                all[0] = fat;
                args.CopyTo(all, 1);
                return new EilInstruction { OpCode = op, Offset = start, Dst = dst, Token = traitTok, Slot = slot, Operands = all };
            }

            case EilOpCode.CallIndirect:
            {
                var dst = ReadPlace(data, ref pos);
                var fnPtr = ReadOperand(data, ref pos);
                var sigTok = ReadToken(data, ref pos);
                var args = ReadArgs(data, ref pos);
                var all = new EilOperand[args.Length + 1];
                all[0] = fnPtr;
                args.CopyTo(all, 1);
                return new EilInstruction { OpCode = op, Offset = start, Dst = dst, Token = sigTok, Operands = all };
            }

            case EilOpCode.TailCall:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Token = ReadToken(data, ref pos),
                    Operands = ReadArgs(data, ref pos)
                };

            case EilOpCode.CatchVal:
            case EilOpCode.AllocGcObj:
            case EilOpCode.AggFnPtr:
            case EilOpCode.TypeSizeOf:
            case EilOpCode.TypeAlignOf:
            case EilOpCode.TypeStrideOf:
            case EilOpCode.TypeOffsetOf:
            case EilOpCode.TypeToken:
            case EilOpCode.FuncToken:
            case EilOpCode.FieldToken:
            case EilOpCode.ConstEval:
            case EilOpCode.InstMethodSpec:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Token = ReadToken(data, ref pos)
                };

            case EilOpCode.TypeTraitQuery:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Flags = ReadU8(data, ref pos),
                    Token = ReadToken(data, ref pos)
                };

            case EilOpCode.TargetDefined:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    UserStringOffset = VarInt.ReadUInt32(data, ref pos)
                };

            case EilOpCode.CastBit:
            case EilOpCode.CastPtr:
            case EilOpCode.CastUpcast:
            case EilOpCode.CastIsType:
            case EilOpCode.OptSome:
            case EilOpCode.GcBox:
            case EilOpCode.GcUnbox:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)],
                    Token = ReadToken(data, ref pos)
                };

            case EilOpCode.CastPtrInt:
            case EilOpCode.CastDowncast:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)],
                    Token = ReadToken(data, ref pos),
                    Flags = ReadU8(data, ref pos)
                };

            case EilOpCode.DynMake:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)],
                    Token = ReadToken(data, ref pos),
                    SecondaryToken = ReadToken(data, ref pos)
                };

            case EilOpCode.CmpIsNull:
            case EilOpCode.DynData:
            case EilOpCode.DynVTable:
            case EilOpCode.OptIsSome:
            case EilOpCode.AggSlicePtr:
            case EilOpCode.AggSliceLen:
            case EilOpCode.GcPin:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)]
                };

            case EilOpCode.OptUnwrap:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)],
                    Flags = ReadU8(data, ref pos)
                };

            case EilOpCode.AggDiscriminant:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    TargetPlace = ReadPlace(data, ref pos)
                };

            case EilOpCode.AggDiscriminantSet:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    TargetPlace = ReadPlace(data, ref pos),
                    Token = ReadToken(data, ref pos)
                };

            case EilOpCode.AggClosure:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Token = ReadToken(data, ref pos),
                    SecondaryToken = ReadToken(data, ref pos),
                    Operands = ReadArgs(data, ref pos)
                };

            case EilOpCode.GcWriteBarrier:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    TargetPlace = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos)]
                };

            case EilOpCode.PtrOffset:
            case EilOpCode.PtrDiff:
                return new EilInstruction
                {
                    OpCode = op,
                    Offset = start,
                    Dst = ReadPlace(data, ref pos),
                    Operands = [ReadOperand(data, ref pos), ReadOperand(data, ref pos)],
                    Token = ReadToken(data, ref pos)
                };

            case EilOpCode.Extended:
                return new EilInstruction { OpCode = op, Offset = start, ExtendedOpCode = VarInt.ReadUInt32(data, ref pos) };

            default:
                throw new InvalidDataException($"Unknown or unsupported EIL opcode 0x{(byte)op:X2} at offset {start}.");
        }
    }

    private static EilOperand[] ReadArgs(ReadOnlySpan<byte> data, ref int pos)
    {
        uint count = VarInt.ReadUInt32(data, ref pos);
        if (count == 0) return [];
        var args = new EilOperand[count];
        for (uint i = 0; i < count; i++)
            args[i] = ReadOperand(data, ref pos);
        return args;
    }

    public static EilPlace ReadPlace(ReadOnlySpan<byte> data, ref int pos)
    {
        byte header = ReadU8(data, ref pos);
        var rootKind = (EilPlaceRootKind)(header & 0x3);
        int projCount = header >> 2;
        if (projCount == 63)
            projCount = checked((int)VarInt.ReadUInt32(data, ref pos));

        uint varIdx = 0;
        MetaToken globalTok = MetaToken.Null;
        if (rootKind == EilPlaceRootKind.Var)
            varIdx = VarInt.ReadUInt32(data, ref pos);
        else
            globalTok = ReadToken(data, ref pos);

        var projs = projCount == 0 ? [] : new EilPlaceProj[projCount];
        for (int i = 0; i < projCount; i++)
        {
            var pk = (EilPlaceProjKind)ReadU8(data, ref pos);
            projs[i] = pk switch
            {
                EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec or EilPlaceProjKind.DynData
                    => new EilPlaceProj { Kind = pk, Token = ReadToken(data, ref pos) },
                EilPlaceProjKind.Index
                    => new EilPlaceProj { Kind = pk, IndexOperand = ReadOperand(data, ref pos), Flags = ReadU8(data, ref pos) },
                EilPlaceProjKind.DerefRef or EilPlaceProjKind.DerefPtr
                    => new EilPlaceProj { Kind = pk },
                EilPlaceProjKind.Variant
                    => new EilPlaceProj { Kind = pk, Token = ReadToken(data, ref pos), Flags = ReadU8(data, ref pos) },
                EilPlaceProjKind.TupleElem
                    => new EilPlaceProj { Kind = pk, Index = VarInt.ReadUInt32(data, ref pos) },
                EilPlaceProjKind.PackElem
                    => new EilPlaceProj { Kind = pk, IndexOperand = ReadOperand(data, ref pos) },
                EilPlaceProjKind.Slice
                    => new EilPlaceProj { Kind = pk, IndexOperand = ReadOperand(data, ref pos), LenOperand = ReadOperand(data, ref pos), Flags = ReadU8(data, ref pos) },
                _ => throw new InvalidDataException($"Unknown EIL projection kind {(byte)pk}.")
            };
        }

        return new EilPlace { RootKind = rootKind, VarIndex = varIdx, GlobalToken = globalTok, Projections = projs };
    }

    public static EilOperand ReadOperand(ReadOnlySpan<byte> data, ref int pos)
    {
        var kind = (EilOperandKind)ReadU8(data, ref pos);
        return kind switch
        {
            EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.CopyOrMove
                => new EilOperand { Kind = kind, Place = ReadPlace(data, ref pos) },
            EilOperandKind.Read
                => new EilOperand { Kind = kind, Place = ReadPlace(data, ref pos), ReadFlags = ReadU8(data, ref pos) },
            EilOperandKind.Const
                => new EilOperand { Kind = kind, Const = ReadConst(data, ref pos) },
            _ => throw new InvalidDataException($"Unknown EIL operand kind {(byte)kind}.")
        };
    }

    public static EilConst ReadConst(ReadOnlySpan<byte> data, ref int pos)
    {
        var kind = (EilConstKind)ReadU8(data, ref pos);
        switch (kind)
        {
            case EilConstKind.Int:
                return EilConst.Int(ReadToken(data, ref pos), VarInt.ReadInt64(data, ref pos));
            case EilConstKind.Float:
            {
                var tok = ReadToken(data, ref pos);
                byte width = ReadU8(data, ref pos);
                if (width == 2)
                {
                    if (pos + 2 > data.Length) throw new InvalidDataException("Truncated f16 constant.");
                    var val = BinaryPrimitives.ReadHalfLittleEndian(data.Slice(pos, 2));
                    pos += 2;
                    return EilConst.Float16(tok, val);
                }
                if (width == 4)
                {
                    if (pos + 4 > data.Length) throw new InvalidDataException("Truncated f32 constant.");
                    float val = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(pos, 4));
                    pos += 4;
                    return EilConst.Float32(tok, val);
                }
                if (width == 8)
                {
                    if (pos + 8 > data.Length) throw new InvalidDataException("Truncated f64 constant.");
                    double val = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(pos, 8));
                    pos += 8;
                    return EilConst.Float64(tok, val);
                }
                if (width == 16)
                {
                    if (pos + 16 > data.Length) throw new InvalidDataException("Truncated f128 constant.");
                    UInt128 bits = BinaryPrimitives.ReadUInt128LittleEndian(data.Slice(pos, 16));
                    pos += 16;
                    return EilConst.Float128(tok, bits);
                }
                throw new InvalidDataException($"Invalid float constant width {width}.");
            }
            case EilConstKind.Str:
                return EilConst.Str(ReadToken(data, ref pos), VarInt.ReadUInt32(data, ref pos));
            case EilConstKind.Null:
                return EilConst.Null(ReadToken(data, ref pos));
            case EilConstKind.Def:
                return EilConst.Def(ReadToken(data, ref pos));
            case EilConstKind.Init:
                return EilConst.Init((EilConstInitKind)ReadU8(data, ref pos), ReadToken(data, ref pos), VarInt.ReadUInt32(data, ref pos));
            case EilConstKind.Param:
                return EilConst.Param(ReadToken(data, ref pos), VarInt.ReadUInt32(data, ref pos));
            default:
                throw new InvalidDataException($"Unknown EIL const kind {(byte)kind}.");
        }
    }

    private static byte ReadU8(ReadOnlySpan<byte> data, ref int pos)
    {
        if ((uint)pos >= (uint)data.Length) throw new InvalidDataException("Truncated EIL stream.");
        return data[pos++];
    }

    private static ushort ReadU16(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos + 2 > data.Length) throw new InvalidDataException("Truncated EIL u16.");
        ushort v = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos, 2));
        pos += 2;
        return v;
    }

    private static uint ReadU32(ReadOnlySpan<byte> data, ref int pos)
    {
        if (pos + 4 > data.Length) throw new InvalidDataException("Truncated EIL u32.");
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos, 4));
        pos += 4;
        return v;
    }

    private static MetaToken ReadToken(ReadOnlySpan<byte> data, ref int pos) => new(ReadU32(data, ref pos));
}

