using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using EishoCodec.Heaps;

namespace EishoCodec.IL;

/// <summary>One projection step chained onto an <see cref="EilPlace"/>.</summary>
public readonly struct EilPlaceProj
{
    public EilPlaceProjKind Kind { get; init; }
    public MetaToken Token { get; init; }
    public uint Index { get; init; }
    public byte Flags { get; init; }
    public EilOperand? IndexOperand { get; init; }
    public EilOperand? LenOperand { get; init; }

    public static EilPlaceProj Field(MetaToken fieldTok) => new() { Kind = EilPlaceProjKind.Field, Token = fieldTok };
    public static EilPlaceProj FieldSpec(MetaToken specTok) => new() { Kind = EilPlaceProjKind.FieldSpec, Token = specTok };
    public static EilPlaceProj ArrayIndex(EilOperand index, byte flags = 0) => new() { Kind = EilPlaceProjKind.Index, IndexOperand = index, Flags = flags };
    public static EilPlaceProj DerefRef() => new() { Kind = EilPlaceProjKind.DerefRef };
    public static EilPlaceProj DerefPtr() => new() { Kind = EilPlaceProjKind.DerefPtr };
    public static EilPlaceProj Variant(MetaToken variantTok, byte fieldIdx) => new() { Kind = EilPlaceProjKind.Variant, Token = variantTok, Flags = fieldIdx };
    public static EilPlaceProj TupleElem(uint elemIndex) => new() { Kind = EilPlaceProjKind.TupleElem, Index = elemIndex };
    public static EilPlaceProj PackElem(EilOperand index) => new() { Kind = EilPlaceProjKind.PackElem, IndexOperand = index };
    public static EilPlaceProj Slice(EilOperand start, EilOperand len, byte flags = 0) => new() { Kind = EilPlaceProjKind.Slice, IndexOperand = start, LenOperand = len, Flags = flags };
    public static EilPlaceProj DynData(MetaToken traitTok) => new() { Kind = EilPlaceProjKind.DynData, Token = traitTok };
}

/// <summary>Inline addressable storage designator (<c>Var($N)</c> or <c>Global(tok)</c> plus 0+ projections).</summary>
public readonly struct EilPlace
{
    public EilPlaceRootKind RootKind { get; init; }
    public uint VarIndex { get; init; }
    public MetaToken GlobalToken { get; init; }
    public EilPlaceProj[] Projections { get; init; }

    public static EilPlace Var(uint varIndex, params EilPlaceProj[] projections) => new()
    {
        RootKind = EilPlaceRootKind.Var,
        VarIndex = varIndex,
        Projections = projections
    };

    public static EilPlace Global(MetaToken globalToken, params EilPlaceProj[] projections) => new()
    {
        RootKind = EilPlaceRootKind.Global,
        GlobalToken = globalToken,
        Projections = projections
    };

    public EilPlace WithProj(EilPlaceProj proj)
    {
        var cur = Projections ?? [];
        var next = new EilPlaceProj[cur.Length + 1];
        cur.CopyTo(next, 0);
        next[cur.Length] = proj;
        return new EilPlace
        {
            RootKind = RootKind,
            VarIndex = VarIndex,
            GlobalToken = GlobalToken,
            Projections = next
        };
    }
}

/// <summary>Inline constant payload carrying its table type <see cref="MetaToken"/>.</summary>
public readonly struct EilConst
{
    public EilConstKind Kind { get; init; }
    public MetaToken TypeToken { get; init; }
    public long IntValue { get; init; }
    public byte FloatWidth { get; init; }
    public double FloatValue { get; init; }
    public UInt128 FloatBits128 { get; init; }
    public uint UserStringOffset { get; init; }
    public MetaToken ConstToken { get; init; }
    public EilConstInitKind InitKind { get; init; }
    public uint BlobOffset { get; init; }
    public uint GenericParamIndex { get; init; }

    public static EilConst Int(MetaToken typeTok, long value) => new() { Kind = EilConstKind.Int, TypeToken = typeTok, IntValue = value };
    public static EilConst Float32(MetaToken typeTok, float value) => new() { Kind = EilConstKind.Float, TypeToken = typeTok, FloatWidth = 4, FloatValue = value };
    public static EilConst Float64(MetaToken typeTok, double value) => new() { Kind = EilConstKind.Float, TypeToken = typeTok, FloatWidth = 8, FloatValue = value };
    public static EilConst Float16(MetaToken typeTok, Half value) => new() { Kind = EilConstKind.Float, TypeToken = typeTok, FloatWidth = 2, FloatValue = (double)value };
    public static EilConst Float128(MetaToken typeTok, UInt128 ieeeBits) => new() { Kind = EilConstKind.Float, TypeToken = typeTok, FloatWidth = 16, FloatBits128 = ieeeBits };
    public static EilConst Str(MetaToken typeTok, uint userStringOffset) => new() { Kind = EilConstKind.Str, TypeToken = typeTok, UserStringOffset = userStringOffset };
    public static EilConst Null(MetaToken typeTok) => new() { Kind = EilConstKind.Null, TypeToken = typeTok };
    public static EilConst Def(MetaToken constDefTok) => new() { Kind = EilConstKind.Def, ConstToken = constDefTok };
    public static EilConst Init(EilConstInitKind initKind, MetaToken typeTok, uint blobOffset = 0) => new() { Kind = EilConstKind.Init, InitKind = initKind, TypeToken = typeTok, BlobOffset = blobOffset };
    public static EilConst Param(MetaToken typeTok, uint genericParamIndex) => new() { Kind = EilConstKind.Param, TypeToken = typeTok, GenericParamIndex = genericParamIndex };
}

/// <summary>Inline instruction operand (<c>copy</c>, <c>move</c>, <c>copy_or_move</c>, <c>read</c>, or <c>const</c>).</summary>
public sealed class EilOperand
{
    public EilOperandKind Kind { get; init; }
    public EilPlace Place { get; init; }
    public byte ReadFlags { get; init; }
    public EilConst Const { get; init; }

    public static EilOperand Copy(EilPlace place) => new() { Kind = EilOperandKind.Copy, Place = place };
    public static EilOperand Move(EilPlace place) => new() { Kind = EilOperandKind.Move, Place = place };
    public static EilOperand CopyOrMove(EilPlace place) => new() { Kind = EilOperandKind.CopyOrMove, Place = place };
    public static EilOperand Read(EilPlace place, byte flags = 0) => new() { Kind = EilOperandKind.Read, Place = place, ReadFlags = flags };
    public static EilOperand Constant(EilConst c) => new() { Kind = EilOperandKind.Const, Const = c };

    public static EilOperand CopyVar(uint varIdx) => Copy(EilPlace.Var(varIdx));
    public static EilOperand MoveVar(uint varIdx) => Move(EilPlace.Var(varIdx));
    public static EilOperand CopyOrMoveVar(uint varIdx) => CopyOrMove(EilPlace.Var(varIdx));
}

/// <summary>Builds a single EIL function body into the canonical binary <c>#IL</c> encoding.</summary>
public sealed class EilBodyBuilder
{
    /// <summary>Sentinel bit marking temporary slots (<c>%N</c>) during body construction before final remapping.</summary>
    public const uint TempVarBase = 0x8000_0000u;

    private sealed class BlockBuffer
    {
        public readonly List<byte> Bytes = [];
        public readonly List<(int Offset, uint TempIdx)> TempPatches = [];
        public int InstCount;
        public bool IsTerminated;
        public EilOpCode TerminatorOp;
        public int TerminatorTargetsOffset = -1;
        public uint[]? TerminatorTargets;
        public long[]? SwitchCaseVals;
    }

    private readonly List<BlockBuffer> blocks = [];
    private BlockBuffer? activeBlock;
    private bool tempsFinalized;
    public EilBodyFlags Flags { get; set; }
    public ushort ParamCount { get; set; }
    public ushort VarCount { get; set; }
    public ushort TempCount { get; private set; }
    public ushort TotalVarCount => checked((ushort)(VarCount + TempCount));
    public int BlockCount => blocks.Count;
    public bool IsBlockTerminated(uint bb) => blocks[(int)bb].IsTerminated;

    public EilBodyBuilder(ushort paramCount = 0, ushort varCount = 0, EilBodyFlags flags = EilBodyFlags.None)
    {
        ParamCount = paramCount;
        VarCount = Math.Max(paramCount, varCount);
        Flags = flags;
    }

    public uint DefineBlock()
    {
        uint id = (uint)blocks.Count;
        blocks.Add(new BlockBuffer());
        return id;
    }

    public ushort AddVar()
    {
        if (tempsFinalized)
            throw new InvalidOperationException("Cannot add variables after EIL body has been finalized.");
        ushort id = VarCount;
        VarCount++;
        return id;
    }

    /// <summary>
    /// Allocates a temporary local slot (<c>%N</c>) that is stored contiguously after declared variables
    /// and omitted from top-level <c>var</c> declarations.
    /// </summary>
    public uint AddTemp()
    {
        if (tempsFinalized)
            throw new InvalidOperationException("Cannot add temporaries after EIL body has been finalized.");
        uint idx = TempCount;
        TempCount++;
        return TempVarBase | idx;
    }

    private BlockBuffer GetBlock(uint bb) => blocks[(int)bb];

    // ---- Meta / hints / traps ----
    public void EmitNop(uint bb) => EmitOpOnly(bb, EilOpCode.Nop);
    public void EmitUnreachable(uint bb) => EmitOpOnly(bb, EilOpCode.Unreachable);
    public void EmitDebugBreak(uint bb) => EmitOpOnly(bb, EilOpCode.DebugBreak);
    public void EmitHintGcSafe(uint bb) => EmitOpOnly(bb, EilOpCode.HintGcSafe);
    public void EmitRethrow(uint bb) => EmitOpOnly(bb, EilOpCode.Rethrow);
    public void EmitResume(uint bb) => EmitOpOnly(bb, EilOpCode.Resume);

    public void EmitTrap(uint bb, EilTrapReason reason)
    {
        var b = Begin(bb, EilOpCode.Trap);
        b.Add((byte)reason);
    }

    public void EmitHintBranch(uint bb, byte weight)
    {
        var b = Begin(bb, EilOpCode.HintBranch);
        b.Add(weight);
    }

    public void EmitHintInline(uint bb, byte mode)
    {
        var b = Begin(bb, EilOpCode.HintInline);
        b.Add(mode);
    }

    public void EmitAssume(uint bb, EilOperand cond)
    {
        var b = Begin(bb, EilOpCode.Assume);
        WriteOperand(b, cond);
    }

    public void EmitAssertInit(uint bb, EilPlace place)
    {
        var b = Begin(bb, EilOpCode.AssertInit);
        WritePlace(b, place);
    }

    public void EmitDebugLoc(uint bb, uint fileRow, uint line, uint col)
    {
        var b = Begin(bb, EilOpCode.DebugLoc);
        WriteU32(b, fileRow);
        WriteU32(b, line);
        WriteU32(b, col);
        Flags |= EilBodyFlags.HasDebugMarkers;
    }

    // ---- Variable lifecycle, ownership, borrows & drops ----
    public void EmitVarLive(uint bb, uint varIdx)
    {
        var b = Begin(bb, EilOpCode.VarLive);
        WriteVarIndex(b, varIdx, activeBlock?.TempPatches);
    }

    public void EmitVarDead(uint bb, uint varIdx)
    {
        var b = Begin(bb, EilOpCode.VarDead);
        WriteVarIndex(b, varIdx, activeBlock?.TempPatches);
    }

    public void EmitAssignInit(uint bb, EilPlace dst, EilOperand src)
    {
        var b = Begin(bb, EilOpCode.AssignInit);
        WritePlace(b, dst);
        WriteOperand(b, src);
    }

    public void EmitAssign(uint bb, EilPlace dst, EilOperand src)
    {
        var b = Begin(bb, EilOpCode.Assign);
        WritePlace(b, dst);
        WriteOperand(b, src);
    }

    public void EmitAssignRaw(uint bb, EilPlace dst, EilOperand src, byte flags = 0)
    {
        var b = Begin(bb, EilOpCode.AssignRaw);
        WritePlace(b, dst);
        WriteOperand(b, src);
        b.Add(flags);
        Flags |= EilBodyFlags.HasUnsafeOps;
    }

    public void EmitBorrow(uint bb, bool isMut, EilPlace dst, EilPlace target, EilBorrowKind kind = EilBorrowKind.AliasOrRef)
    {
        var b = Begin(bb, isMut ? EilOpCode.BorrowMut : EilOpCode.BorrowShared);
        WritePlace(b, dst);
        WritePlace(b, target);
        b.Add((byte)kind);
        Flags |= EilBodyFlags.HasLoans;
    }

    public void EmitReborrow(uint bb, EilPlace dst, EilPlace srcRef, bool isMut)
    {
        var b = Begin(bb, EilOpCode.Reborrow);
        WritePlace(b, dst);
        WritePlace(b, srcRef);
        b.Add(isMut ? (byte)1 : (byte)0);
        Flags |= EilBodyFlags.HasLoans;
    }

    public void EmitBorrowEnd(uint bb, uint loanVar)
    {
        var b = Begin(bb, EilOpCode.BorrowEnd);
        WriteVarIndex(b, loanVar, activeBlock?.TempPatches);
    }

    public void EmitAddrOf(uint bb, EilPlace dst, EilPlace target, bool isMut)
    {
        var b = Begin(bb, EilOpCode.AddrOf);
        WritePlace(b, dst);
        WritePlace(b, target);
        b.Add(isMut ? (byte)1 : (byte)0);
        Flags |= EilBodyFlags.HasUnsafeOps;
    }

    public void EmitDrop(uint bb, EilPlace place)
    {
        var b = Begin(bb, EilOpCode.Drop);
        WritePlace(b, place);
    }

    public void EmitDropCond(uint bb, EilPlace place, uint flagVar)
    {
        var b = Begin(bb, EilOpCode.DropCond);
        WritePlace(b, place);
        WriteVarIndex(b, flagVar, activeBlock?.TempPatches);
        Flags |= EilBodyFlags.HasHiddenDropFlags;
    }

    public void EmitDropAuto(uint bb, EilPlace place)
    {
        var b = Begin(bb, EilOpCode.DropAuto);
        WritePlace(b, place);
    }

    public void EmitDropFlagSet(uint bb, uint flagVar, bool isLive)
    {
        var b = Begin(bb, EilOpCode.DropFlagSet);
        WriteVarIndex(b, flagVar, activeBlock?.TempPatches);
        b.Add(isLive ? (byte)1 : (byte)0);
        Flags |= EilBodyFlags.HasHiddenDropFlags;
    }

    // ---- Control flow, calls & exceptions ----
    public void EmitBr(uint bb, uint targetBb)
    {
        var b = Begin(bb, EilOpCode.Br);
        var blk = GetBlock(bb);
        blk.TerminatorOp = EilOpCode.Br;
        blk.TerminatorTargetsOffset = b.Count;
        blk.TerminatorTargets = [targetBb];
        VarInt.WriteUInt32(b, targetBb);
    }

    public void EmitBrIf(uint bb, EilOperand cond, uint thenBb, uint elseBb)
    {
        var b = Begin(bb, EilOpCode.BrIf);
        WriteOperand(b, cond);
        var blk = GetBlock(bb);
        blk.TerminatorOp = EilOpCode.BrIf;
        blk.TerminatorTargetsOffset = b.Count;
        blk.TerminatorTargets = [thenBb, elseBb];
        VarInt.WriteUInt32(b, thenBb);
        VarInt.WriteUInt32(b, elseBb);
    }

    public void EmitSwitch(uint bb, EilOperand scrut, uint defaultBb, ReadOnlySpan<(long CaseVal, uint TargetBb)> cases)
    {
        var b = Begin(bb, EilOpCode.Switch);
        WriteOperand(b, scrut);
        var blk = GetBlock(bb);
        blk.TerminatorOp = EilOpCode.Switch;
        blk.TerminatorTargetsOffset = b.Count;
        var targets = new uint[cases.Length + 1];
        var vals = new long[cases.Length];
        targets[0] = defaultBb;
        for (int i = 0; i < cases.Length; i++)
        {
            vals[i] = cases[i].CaseVal;
            targets[i + 1] = cases[i].TargetBb;
        }
        blk.TerminatorTargets = targets;
        blk.SwitchCaseVals = vals;
        VarInt.WriteUInt32(b, defaultBb);
        VarInt.WriteUInt32(b, (uint)cases.Length);
        foreach (var (caseVal, targetBb) in cases)
        {
            VarInt.WriteInt64(b, caseVal);
            VarInt.WriteUInt32(b, targetBb);
        }
    }

    public void EmitSelect(uint bb, EilPlace dst, EilOperand cond, EilOperand tVal, EilOperand fVal)
    {
        var b = Begin(bb, EilOpCode.Select);
        WritePlace(b, dst);
        WriteOperand(b, cond);
        WriteOperand(b, tVal);
        WriteOperand(b, fVal);
    }

    public void EmitCall(uint bb, EilPlace dst, MetaToken funcTok, IReadOnlyList<EilOperand> args)
    {
        var b = Begin(bb, EilOpCode.Call);
        WritePlace(b, dst);
        WriteToken(b, funcTok);
        WriteArgs(b, args);
    }

    public void EmitCallVirt(uint bb, EilPlace dst, MetaToken ownerType, ushort slot, IReadOnlyList<EilOperand> args)
    {
        var b = Begin(bb, EilOpCode.CallVirt);
        WritePlace(b, dst);
        WriteToken(b, ownerType);
        WriteU16(b, slot);
        WriteArgs(b, args);
    }

    public void EmitCallDyn(uint bb, EilPlace dst, EilOperand fat, MetaToken traitType, ushort slot, IReadOnlyList<EilOperand> args)
    {
        var b = Begin(bb, EilOpCode.CallDyn);
        WritePlace(b, dst);
        WriteOperand(b, fat);
        WriteToken(b, traitType);
        WriteU16(b, slot);
        WriteArgs(b, args);
    }

    public void EmitCallIndirect(uint bb, EilPlace dst, EilOperand fnPtr, MetaToken sigType, IReadOnlyList<EilOperand> args)
    {
        var b = Begin(bb, EilOpCode.CallIndirect);
        WritePlace(b, dst);
        WriteOperand(b, fnPtr);
        WriteToken(b, sigType);
        WriteArgs(b, args);
    }

    public void EmitCallExtern(uint bb, EilPlace dst, MetaToken importTok, IReadOnlyList<EilOperand> args)
    {
        var b = Begin(bb, EilOpCode.CallExtern);
        WritePlace(b, dst);
        WriteToken(b, importTok);
        WriteArgs(b, args);
    }

    public void EmitTailCall(uint bb, MetaToken funcTok, IReadOnlyList<EilOperand> args)
    {
        var b = Begin(bb, EilOpCode.TailCall);
        WriteToken(b, funcTok);
        WriteArgs(b, args);
    }

    public void EmitRet(uint bb, EilOperand value)
    {
        var b = Begin(bb, EilOpCode.Ret);
        WriteOperand(b, value);
    }

    public void EmitThrow(uint bb, EilOperand exc)
    {
        var b = Begin(bb, EilOpCode.Throw);
        WriteOperand(b, exc);
    }

    public void EmitCatchVal(uint bb, EilPlace dst, MetaToken excType)
    {
        var b = Begin(bb, EilOpCode.CatchVal);
        WritePlace(b, dst);
        WriteToken(b, excType);
    }

    // ---- Casts, dyn, optionals ----
    public void EmitCast(uint bb, EilOpCode op, EilPlace dst, EilOperand value, MetaToken targetType, byte? extraFlag = null)
    {
        var b = Begin(bb, op);
        WritePlace(b, dst);
        WriteOperand(b, value);
        WriteToken(b, targetType);
        if (extraFlag.HasValue)
            b.Add(extraFlag.Value);
    }

    public void EmitDynMake(uint bb, EilPlace dst, EilOperand dataPtr, MetaToken ownerType, MetaToken traitType)
    {
        var b = Begin(bb, EilOpCode.DynMake);
        WritePlace(b, dst);
        WriteOperand(b, dataPtr);
        WriteToken(b, ownerType);
        WriteToken(b, traitType);
    }

    public void EmitDynData(uint bb, EilPlace dst, EilOperand fat)
    {
        var b = Begin(bb, EilOpCode.DynData);
        WritePlace(b, dst);
        WriteOperand(b, fat);
    }

    public void EmitDynVTable(uint bb, EilPlace dst, EilOperand fat)
    {
        var b = Begin(bb, EilOpCode.DynVTable);
        WritePlace(b, dst);
        WriteOperand(b, fat);
    }

    public void EmitOptIsSome(uint bb, EilPlace dst, EilOperand opt)
    {
        var b = Begin(bb, EilOpCode.OptIsSome);
        WritePlace(b, dst);
        WriteOperand(b, opt);
    }

    public void EmitCmpIsNull(uint bb, EilPlace dst, EilOperand value)
    {
        var b = Begin(bb, EilOpCode.CmpIsNull);
        WritePlace(b, dst);
        WriteOperand(b, value);
    }

    // ---- Aggregates, variants, closures, packs ----
    public void EmitAggStruct(uint bb, EilPlace dst, MetaToken typeTok, IReadOnlyList<EilOperand> fields)
    {
        var b = Begin(bb, EilOpCode.AggStruct);
        WritePlace(b, dst);
        WriteToken(b, typeTok);
        WriteArgs(b, fields);
    }

    public void EmitAggTuple(uint bb, EilPlace dst, MetaToken tupleType, IReadOnlyList<EilOperand> elems)
    {
        var b = Begin(bb, EilOpCode.AggTuple);
        WritePlace(b, dst);
        WriteToken(b, tupleType);
        WriteArgs(b, elems);
    }

    public void EmitAggArray(uint bb, EilPlace dst, MetaToken elemType, IReadOnlyList<EilOperand> elems)
    {
        var b = Begin(bb, EilOpCode.AggArray);
        WritePlace(b, dst);
        WriteToken(b, elemType);
        WriteArgs(b, elems);
    }

    public void EmitAggArrayRepeat(uint bb, EilPlace dst, MetaToken elemType, EilOperand value, EilOperand count)
    {
        var b = Begin(bb, EilOpCode.AggArrayRepeat);
        WritePlace(b, dst);
        WriteToken(b, elemType);
        WriteOperand(b, value);
        WriteOperand(b, count);
    }

    public void EmitAggArrayWith(
        uint bb,
        EilPlace dst,
        MetaToken arrayType,
        EilOperand fillValue,
        EilOperand totalCount,
        IReadOnlyList<EilOperand> prefixElems)
    {
        var all = new EilOperand[prefixElems.Count + 2];
        all[0] = fillValue;
        all[1] = totalCount;
        for (int i = 0; i < prefixElems.Count; i++)
            all[i + 2] = prefixElems[i];
        var b = Begin(bb, EilOpCode.AggArrayWith);
        WritePlace(b, dst);
        WriteToken(b, arrayType);
        WriteArgs(b, all);
    }

    public void EmitAggSlice(uint bb, EilPlace dst, MetaToken elemType, EilOperand ptr, EilOperand len)
    {
        var b = Begin(bb, EilOpCode.AggSlice);
        WritePlace(b, dst);
        WriteToken(b, elemType);
        WriteOperand(b, ptr);
        WriteOperand(b, len);
    }

    public void EmitAggSlicePtr(uint bb, EilPlace dst, EilOperand slice)
    {
        var b = Begin(bb, EilOpCode.AggSlicePtr);
        WritePlace(b, dst);
        WriteOperand(b, slice);
    }

    public void EmitAggSliceLen(uint bb, EilPlace dst, EilOperand slice)
    {
        var b = Begin(bb, EilOpCode.AggSliceLen);
        WritePlace(b, dst);
        WriteOperand(b, slice);
    }

    public void EmitAggUntagged(uint bb, EilPlace dst, MetaToken innerType, EilOperand value)
    {
        var b = Begin(bb, EilOpCode.AggUntagged);
        WritePlace(b, dst);
        WriteToken(b, innerType);
        WriteOperand(b, value);
    }

    public void EmitPackMake(uint bb, EilPlace dst, MetaToken packType, IReadOnlyList<EilOperand> elems)
    {
        var b = Begin(bb, EilOpCode.PackMake);
        WritePlace(b, dst);
        WriteToken(b, packType);
        WriteArgs(b, elems);
    }

    public void EmitPackLen(uint bb, EilPlace dst, EilOperand pack)
    {
        var b = Begin(bb, EilOpCode.PackLen);
        WritePlace(b, dst);
        WriteOperand(b, pack);
    }

    public void EmitPackExpand(uint bb, EilPlace dst, EilOperand pack)
    {
        var b = Begin(bb, EilOpCode.PackExpand);
        WritePlace(b, dst);
        WriteOperand(b, pack);
    }

    public void EmitAggVariant(uint bb, EilPlace dst, MetaToken variantTok, IReadOnlyList<EilOperand> payload)
    {
        var b = Begin(bb, EilOpCode.AggVariant);
        WritePlace(b, dst);
        WriteToken(b, variantTok);
        WriteArgs(b, payload);
    }

    public void EmitAggDiscriminant(uint bb, EilPlace dst, EilPlace target)
    {
        var b = Begin(bb, EilOpCode.AggDiscriminant);
        WritePlace(b, dst);
        WritePlace(b, target);
    }

    public void EmitAggClosure(uint bb, EilPlace dst, MetaToken closureType, MetaToken invokeFunc, IReadOnlyList<EilOperand> captures)
    {
        var b = Begin(bb, EilOpCode.AggClosure);
        WritePlace(b, dst);
        WriteToken(b, closureType);
        WriteToken(b, invokeFunc);
        WriteArgs(b, captures);
    }

    public void EmitAggFnPtr(uint bb, EilPlace dst, MetaToken funcTok)
    {
        var b = Begin(bb, EilOpCode.AggFnPtr);
        WritePlace(b, dst);
        WriteToken(b, funcTok);
    }

    // ---- Memory / GC / layout ----
    public void EmitAllocStack(uint bb, EilPlace dst, MetaToken typeTok, EilOperand count)
    {
        var b = Begin(bb, EilOpCode.AllocStack);
        WritePlace(b, dst);
        WriteToken(b, typeTok);
        WriteOperand(b, count);
    }

    public void EmitAllocGcObj(uint bb, EilPlace dst, MetaToken classType)
    {
        var b = Begin(bb, EilOpCode.AllocGcObj);
        WritePlace(b, dst);
        WriteToken(b, classType);
        Flags |= EilBodyFlags.HasGcOps;
    }

    public void EmitAllocGcArray(uint bb, EilPlace dst, MetaToken elemType, EilOperand count)
    {
        var b = Begin(bb, EilOpCode.AllocGcArray);
        WritePlace(b, dst);
        WriteToken(b, elemType);
        WriteOperand(b, count);
        Flags |= EilBodyFlags.HasGcOps;
    }

    public void EmitMemCopy(uint bb, EilOperand dstPtr, EilOperand srcPtr, EilOperand byteLen, byte flags = 0)
    {
        var b = Begin(bb, EilOpCode.MemCopy);
        WriteOperand(b, dstPtr);
        WriteOperand(b, srcPtr);
        WriteOperand(b, byteLen);
        b.Add(flags);
    }

    public void EmitMemMove(uint bb, EilOperand dstPtr, EilOperand srcPtr, EilOperand byteLen, byte flags = 0)
    {
        var b = Begin(bb, EilOpCode.MemMove);
        WriteOperand(b, dstPtr);
        WriteOperand(b, srcPtr);
        WriteOperand(b, byteLen);
        b.Add(flags);
    }

    public void EmitMemFill(uint bb, EilOperand dstPtr, EilOperand byteVal, EilOperand byteLen)
    {
        var b = Begin(bb, EilOpCode.MemFill);
        WriteOperand(b, dstPtr);
        WriteOperand(b, byteVal);
        WriteOperand(b, byteLen);
    }

    public void EmitMemFence(uint bb, EilMemoryOrder order)
    {
        var b = Begin(bb, EilOpCode.MemFence);
        b.Add((byte)order);
    }

    public void EmitAtomicLoad(uint bb, EilPlace dst, EilOperand ptr, EilMemoryOrder order)
    {
        var b = Begin(bb, EilOpCode.AtomicLoadStore);
        b.Add(0); // load
        b.Add((byte)order);
        WritePlace(b, dst);
        WriteOperand(b, ptr);
    }

    public void EmitAtomicStore(uint bb, EilOperand ptr, EilOperand value, EilMemoryOrder order)
    {
        var b = Begin(bb, EilOpCode.AtomicLoadStore);
        b.Add(1); // store
        b.Add((byte)order);
        WriteOperand(b, ptr);
        WriteOperand(b, value);
    }

    public void EmitAtomicRmwCas(uint bb, EilPlace dst, EilOperand ptr, EilAtomicOp op, EilMemoryOrder order, EilOperand value, EilOperand? expected = null)
    {
        var b = Begin(bb, EilOpCode.AtomicRmwCas);
        b.Add((byte)op);
        b.Add((byte)order);
        WritePlace(b, dst);
        WriteOperand(b, ptr);
        WriteOperand(b, value);
        if (op == EilAtomicOp.Cas)
            WriteOperand(b, expected ?? EilOperand.Constant(EilConst.Int(MetaToken.Null, 0)));
    }

    public void EmitGcWriteBarrier(uint bb, EilPlace fieldPlace, EilOperand gcRef)
    {
        var b = Begin(bb, EilOpCode.GcWriteBarrier);
        WritePlace(b, fieldPlace);
        WriteOperand(b, gcRef);
        Flags |= EilBodyFlags.HasGcOps;
    }

    public void EmitPtrOffset(uint bb, EilPlace dst, EilOperand ptr, EilOperand count, MetaToken elemType)
    {
        var b = Begin(bb, EilOpCode.PtrOffset);
        WritePlace(b, dst);
        WriteOperand(b, ptr);
        WriteOperand(b, count);
        WriteToken(b, elemType);
    }

    public void EmitTypeQuery(uint bb, EilOpCode op, EilPlace dst, MetaToken tok, byte? queryKind = null)
    {
        var b = Begin(bb, op);
        WritePlace(b, dst);
        if (queryKind.HasValue)
            b.Add(queryKind.Value);
        WriteToken(b, tok);
    }

    public void EmitConstEval(uint bb, EilPlace dst, MetaToken templateTok)
    {
        var b = Begin(bb, EilOpCode.ConstEval);
        WritePlace(b, dst);
        WriteToken(b, templateTok);
    }

    public void EmitTargetDefined(uint bb, EilPlace dst, uint symbolUserStringOffset)
    {
        var b = Begin(bb, EilOpCode.TargetDefined);
        WritePlace(b, dst);
        VarInt.WriteUInt32(b, symbolUserStringOffset);
    }

    /// <summary>Serializes header and basic block stream into finalized EIL bytecode bytes.</summary>
    /// <summary>
    /// Folds trivial trampoline blocks (non-entry blocks whose sole instruction is <c>br @target</c>)
    /// by retargeting all predecessor terminators and removing unreachable blocks while compacting IDs.
    /// </summary>
    public void SimplifyTrampolineBlocks()
    {
        if (blocks.Count <= 1)
            return;

        // 1. Identify single-instruction `br @target` trampoline blocks (never redirect entry block 0).
        Dictionary<uint, uint>? redirect = null;
        for (int i = 1; i < blocks.Count; i++)
        {
            var blk = blocks[i];
            if (blk.InstCount == 1 && blk.TerminatorOp == EilOpCode.Br && blk.TerminatorTargets is { Length: 1 } t && t[0] != (uint)i)
            {
                redirect ??= [];
                redirect[(uint)i] = t[0];
            }
        }
        if (redirect is null)
            return;

        uint Resolve(uint bb)
        {
            int guard = 0;
            while (redirect.TryGetValue(bb, out uint next) && guard++ < blocks.Count)
                bb = next;
            return bb;
        }

        // 2. Retarget all terminators through transitive trampoline chains.
        foreach (var blk in blocks)
        {
            if (blk.TerminatorTargets is { } targets)
            {
                for (int i = 0; i < targets.Length; i++)
                    targets[i] = Resolve(targets[i]);
            }
        }

        // 3. Collect blocks reachable from entry block 0.
        var reachable = new bool[blocks.Count];
        var work = new Queue<uint>();
        reachable[0] = true;
        work.Enqueue(0);
        while (work.Count > 0)
        {
            uint cur = work.Dequeue();
            var targets = blocks[(int)cur].TerminatorTargets;
            if (targets is null) continue;
            foreach (uint t in targets)
            {
                if (t < (uint)reachable.Length && !reachable[t])
                {
                    reachable[t] = true;
                    work.Enqueue(t);
                }
            }
        }

        // 4. Compact reachable blocks into dense 0..M-1 indices.
        var oldToNew = new uint[blocks.Count];
        var kept = new List<BlockBuffer>(blocks.Count);
        for (int i = 0; i < blocks.Count; i++)
        {
            if (!reachable[i]) continue;
            oldToNew[i] = (uint)kept.Count;
            kept.Add(blocks[i]);
        }
        if (kept.Count == blocks.Count)
            return;

        // 5. Re-encode terminator target VarInts with compacted block IDs.
        foreach (var blk in kept)
        {
            if (blk.TerminatorTargets is null || blk.TerminatorTargetsOffset < 0)
                continue;
            blk.Bytes.RemoveRange(blk.TerminatorTargetsOffset, blk.Bytes.Count - blk.TerminatorTargetsOffset);
            switch (blk.TerminatorOp)
            {
                case EilOpCode.Br:
                    VarInt.WriteUInt32(blk.Bytes, oldToNew[blk.TerminatorTargets[0]]);
                    break;
                case EilOpCode.BrIf:
                    VarInt.WriteUInt32(blk.Bytes, oldToNew[blk.TerminatorTargets[0]]);
                    VarInt.WriteUInt32(blk.Bytes, oldToNew[blk.TerminatorTargets[1]]);
                    break;
                case EilOpCode.Switch:
                    VarInt.WriteUInt32(blk.Bytes, oldToNew[blk.TerminatorTargets[0]]);
                    int caseCount = blk.SwitchCaseVals?.Length ?? 0;
                    VarInt.WriteUInt32(blk.Bytes, (uint)caseCount);
                    for (int c = 0; c < caseCount; c++)
                    {
                        VarInt.WriteInt64(blk.Bytes, blk.SwitchCaseVals![c]);
                        VarInt.WriteUInt32(blk.Bytes, oldToNew[blk.TerminatorTargets[c + 1]]);
                    }
                    break;
            }
        }

        blocks.Clear();
        blocks.AddRange(kept);
    }

    public byte[] ToBytes()
    {
        FinalizeTemps();
        var outBytes = new List<byte>(EilBodyHeader.ByteSize + blocks.Count * 16);
        var hdr = new EilBodyHeader
        {
            Version = EilBodyHeader.CurrentVersion,
            Flags = Flags,
            ParamCount = ParamCount,
            VarCount = TotalVarCount,
            BlockCount = (uint)blocks.Count,
            TempCount = TempCount,
            Reserved = 0
        };
        Span<byte> hdrBytes = stackalloc byte[EilBodyHeader.ByteSize];
        MemoryMarshal.Write(hdrBytes, in hdr);
        outBytes.AddRange(hdrBytes);

        foreach (var blk in blocks)
        {
            VarInt.WriteUInt32(outBytes, (uint)blk.InstCount);
            outBytes.AddRange(blk.Bytes);
        }
        return [.. outBytes];
    }

    /// <summary>Returns the current byte offset of each basic block relative to the start of the serialized body.</summary>
    public uint[] ComputeBlockOffsets()
    {
        FinalizeTemps();
        var offsets = new uint[blocks.Count];
        uint pos = EilBodyHeader.ByteSize;
        var tmp = new List<byte>(4);
        for (int i = 0; i < blocks.Count; i++)
        {
            offsets[i] = pos;
            tmp.Clear();
            VarInt.WriteUInt32(tmp, (uint)blocks[i].InstCount);
            pos += (uint)tmp.Count + (uint)blocks[i].Bytes.Count;
        }
        return offsets;
    }

    private void FinalizeTemps()
    {
        if (tempsFinalized)
            return;
        tempsFinalized = true;
        if (TempCount == 0)
            return;

        uint tempBase = VarCount;
        foreach (var blk in blocks)
        {
            if (blk.TempPatches.Count == 0)
                continue;

            var rebuilt = new List<byte>(blk.Bytes.Count);
            int cursor = 0;
            foreach (var (offset, tempIdx) in blk.TempPatches)
            {
                if (offset > cursor)
                    rebuilt.AddRange(blk.Bytes.GetRange(cursor, offset - cursor));
                VarInt.WriteUInt32(rebuilt, tempBase + tempIdx);
                cursor = offset + 5;
            }
            if (cursor < blk.Bytes.Count)
                rebuilt.AddRange(blk.Bytes.GetRange(cursor, blk.Bytes.Count - cursor));

            blk.Bytes.Clear();
            blk.Bytes.AddRange(rebuilt);
            blk.TempPatches.Clear();
        }
    }

    private void EmitOpOnly(uint bb, EilOpCode op) => _ = Begin(bb, op);

    private List<byte> Begin(uint bb, EilOpCode op)
    {
        var blk = GetBlock(bb);
        activeBlock = blk;
        blk.InstCount++;
        blk.Bytes.Add((byte)op);
        if (EilOpCodeInfo.IsTerminator(op))
            blk.IsTerminated = true;
        return blk.Bytes;
    }

    private void WriteArgs(List<byte> b, IReadOnlyList<EilOperand> args)
    {
        VarInt.WriteUInt32(b, (uint)args.Count);
        for (int i = 0; i < args.Count; i++)
            WriteOperand(b, args[i]);
    }

    private void WritePlace(List<byte> b, EilPlace place)
    {
        var projs = place.Projections ?? [];
        int count = projs.Length;
        byte header = (byte)(((byte)place.RootKind & 0x3) | ((count < 63 ? count : 63) << 2));
        b.Add(header);
        if (count >= 63)
            VarInt.WriteUInt32(b, (uint)count);

        if (place.RootKind == EilPlaceRootKind.Var)
            WriteVarIndex(b, place.VarIndex, activeBlock?.TempPatches);
        else
            WriteToken(b, place.GlobalToken);

        for (int i = 0; i < count; i++)
        {
            ref readonly var p = ref projs[i];
            b.Add((byte)p.Kind);
            switch (p.Kind)
            {
                case EilPlaceProjKind.Field:
                case EilPlaceProjKind.FieldSpec:
                case EilPlaceProjKind.DynData:
                    WriteToken(b, p.Token);
                    break;
                case EilPlaceProjKind.Index:
                    WriteOperand(b, p.IndexOperand!);
                    b.Add(p.Flags);
                    break;
                case EilPlaceProjKind.DerefRef:
                case EilPlaceProjKind.DerefPtr:
                    break;
                case EilPlaceProjKind.Variant:
                    WriteToken(b, p.Token);
                    b.Add(p.Flags);
                    break;
                case EilPlaceProjKind.TupleElem:
                    VarInt.WriteUInt32(b, p.Index);
                    break;
                case EilPlaceProjKind.PackElem:
                    WriteOperand(b, p.IndexOperand!);
                    break;
                case EilPlaceProjKind.Slice:
                    WriteOperand(b, p.IndexOperand!);
                    WriteOperand(b, p.LenOperand!);
                    b.Add(p.Flags);
                    break;
            }
        }
    }

    private void WriteOperand(List<byte> b, EilOperand op)
    {
        b.Add((byte)op.Kind);
        switch (op.Kind)
        {
            case EilOperandKind.Copy:
            case EilOperandKind.Move:
            case EilOperandKind.CopyOrMove:
                WritePlace(b, op.Place);
                break;
            case EilOperandKind.Read:
                WritePlace(b, op.Place);
                b.Add(op.ReadFlags);
                break;
            case EilOperandKind.Const:
                WriteConst(b, op.Const);
                break;
        }
    }

    private static void WriteVarIndex(List<byte> b, uint varIndex, List<(int Offset, uint TempIdx)>? tempPatches)
    {
        if ((varIndex & TempVarBase) != 0)
        {
            if (tempPatches is null)
                throw new InvalidOperationException("Temporary variable emitted outside an active basic block.");
            tempPatches.Add((b.Count, varIndex & ~TempVarBase));
            b.Add(0);
            b.Add(0);
            b.Add(0);
            b.Add(0);
            b.Add(0);
            return;
        }
        VarInt.WriteUInt32(b, varIndex);
    }

    internal static void WriteConst(List<byte> b, EilConst c)
    {
        b.Add((byte)c.Kind);
        switch (c.Kind)
        {
            case EilConstKind.Int:
                WriteToken(b, c.TypeToken);
                VarInt.WriteInt64(b, c.IntValue);
                break;
            case EilConstKind.Float:
                WriteToken(b, c.TypeToken);
                b.Add(c.FloatWidth);
                if (c.FloatWidth == 2)
                {
                    Span<byte> h = stackalloc byte[2];
                    BinaryPrimitives.WriteHalfLittleEndian(h, (Half)c.FloatValue);
                    b.AddRange(h);
                }
                else if (c.FloatWidth == 4)
                {
                    Span<byte> f = stackalloc byte[4];
                    BinaryPrimitives.WriteSingleLittleEndian(f, (float)c.FloatValue);
                    b.AddRange(f);
                }
                else if (c.FloatWidth == 16)
                {
                    Span<byte> q = stackalloc byte[16];
                    BinaryPrimitives.WriteUInt128LittleEndian(q, c.FloatBits128);
                    b.AddRange(q);
                }
                else
                {
                    Span<byte> d = stackalloc byte[8];
                    BinaryPrimitives.WriteDoubleLittleEndian(d, c.FloatValue);
                    b.AddRange(d);
                }
                break;
            case EilConstKind.Str:
                WriteToken(b, c.TypeToken);
                VarInt.WriteUInt32(b, c.UserStringOffset);
                break;
            case EilConstKind.Null:
                WriteToken(b, c.TypeToken);
                break;
            case EilConstKind.Def:
                WriteToken(b, c.ConstToken);
                break;
            case EilConstKind.Init:
                b.Add((byte)c.InitKind);
                WriteToken(b, c.TypeToken);
                VarInt.WriteUInt32(b, c.BlobOffset);
                break;
            case EilConstKind.Param:
                WriteToken(b, c.TypeToken);
                VarInt.WriteUInt32(b, c.GenericParamIndex);
                break;
        }
    }

    internal static void WriteToken(List<byte> b, MetaToken tok) => WriteU32(b, tok.Raw);

    internal static void WriteU16(List<byte> b, ushort value)
    {
        Span<byte> s = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(s, value);
        b.AddRange(s);
    }

    internal static void WriteU32(List<byte> b, uint value)
    {
        Span<byte> s = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(s, value);
        b.AddRange(s);
    }
}

