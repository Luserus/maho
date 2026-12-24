using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using EishoCodec.Tables;

namespace Maho.Lowering.IL;

/// <summary>Specialization rules fed to <see cref="Monomorphizer.SpecializeFunction"/>.</summary>
internal sealed class MonomorphSpec
{
    public required MetaToken GenericFuncToken { get; init; }
    public MetaToken OwnerInstToken { get; init; } = MetaToken.Null;
    public required string[] GenericFuncPath { get; init; }
    public required EilMangleArg[] Args { get; init; }
    public bool ArgsAreTriviallyCopy { get; init; } = true;
    public bool ArgsAreTriviallyDrop { get; init; } = true;
    public Dictionary<uint, EilConst> ConstParamValues { get; init; } = [];
    public Dictionary<MetaToken, MetaToken> TypeSubstitutions { get; init; } = [];
    public uint GenericArgsBlob { get; init; }
    public uint ConcreteSigBlob { get; init; }
    public bool IsExported { get; init; }
}

/// <summary>
/// Specializes open-generic EIL function bodies into concrete <c>FuncInst</c> / <c>TypeInst</c> entries
/// with deterministic compressed <see cref="EilMangler"/> symbol names, <c>InstHash</c>, and <c>IsComdat</c>.
/// </summary>
internal static class Monomorphizer
{
    /// <summary>Ensures a deduplicated <see cref="TypeInstRow"/> exists for <paramref name="genericTypePath"/> + <paramref name="args"/>.</summary>
    public static MetaToken GetOrCreateTypeInst(
        LoweringContext ctx,
        MetaToken genericTypeToken,
        string[] genericTypePath,
        EilMangleArg[] args,
        TypeInstFlags flags = TypeInstFlags.IsFullySpecialized | TypeInstFlags.IsComdat,
        uint genericArgsBlob = 0)
    {
        var b = ctx.Builder;
        string mangled = EilMangler.Mangle(genericTypePath, args);
        ulong instHash = EilMangler.ComputeInstHash(mangled);
        uint mangledOff = b.Strings.Add(mangled);

        for (int i = 0; i < b.TypeInsts.Count; i++)
        {
            var existing = b.TypeInsts[i];
            if (existing.InstHash == instHash &&
                existing.GenericType == genericTypeToken &&
                existing.MangledNameStr == mangledOff)
            {
                return MetaToken.Make(TableId.TypeInst, (uint)i);
            }
        }

        return b.TypeInsts.Add(new TypeInstRow
        {
            GenericType = genericTypeToken,
            GenericArgsBlob = genericArgsBlob,
            MangledNameStr = mangledOff,
            Flags = flags,
            InstHash = instHash,
            LayoutRow = EishoFormat.NoneIndex,
            VTableRow = EishoFormat.NoneIndex,
            FirstFieldInst = (uint)b.FieldInsts.Count,
            FirstMethodInst = (uint)b.FuncInsts.Count,
            FirstConformance = (uint)b.TraitConformances.Count,
            FirstNestedInst = (uint)b.TypeInsts.Count
        });
    }

    /// <summary>
    /// Specializes a decoded open-generic <paramref name="openBody"/> into concrete EIL bytes,
    /// emits a <see cref="FunctionBodyRow"/> and <see cref="FuncInstRow"/>, and returns the <c>FuncInst</c> token.
    /// </summary>
    public static MetaToken SpecializeFunction(
        LoweringContext ctx,
        EilBody openBody,
        MonomorphSpec spec)
    {
        var b = ctx.Builder;
        string mangled = EilMangler.Mangle(spec.GenericFuncPath, spec.Args);
        ulong instHash = EilMangler.ComputeInstHash(mangled);
        uint mangledOff = b.Strings.Add(mangled);

        for (int i = 0; i < b.FuncInsts.Count; i++)
        {
            var existing = b.FuncInsts[i];
            if (existing.InstHash == instHash &&
                existing.GenericFunc == spec.GenericFuncToken &&
                existing.MangledNameStr == mangledOff)
            {
                return MetaToken.Make(TableId.FuncInst, (uint)i);
            }
        }

        var concrete = new EilBodyBuilder(
            openBody.Header.ParamCount,
            openBody.Header.VarCount,
            openBody.Header.Flags & ~EilBodyFlags.IsOpenGeneric);

        foreach (var srcBlk in openBody.Blocks)
        {
            uint dstBb = concrete.DefineBlock();
            foreach (var inst in srcBlk.Instructions)
            {
                if (inst.OpCode == EilOpCode.DropAuto)
                {
                    if (!spec.ArgsAreTriviallyDrop)
                        concrete.EmitDrop(dstBb, RewritePlace(inst.TargetPlace, spec));
                    continue;
                }

                EmitSpecializedInstruction(concrete, dstBb, inst, spec);
            }
        }

        byte[] bytes = concrete.ToBytes();
        var (relOff, length) = b.Il.AppendConcrete(bytes);

        uint bodyRow = (uint)b.FunctionBodies.Count;
        b.FunctionBodies.Add(new FunctionBodyRow
        {
            IlOffset = relOff,
            IlLength = length,
            MaxStackOrRegs = concrete.VarCount,
            BodyFlags = FunctionBodyFlags.None,
            FirstLocalVar = EishoFormat.NoneIndex,
            FirstExceptionClause = EishoFormat.NoneIndex,
            FirstLocalFunc = EishoFormat.NoneIndex,
            FirstLocalType = EishoFormat.NoneIndex,
            DeferredConstRow = EishoFormat.NoneIndex
        });

        var instFlags = FuncInstFlags.HasBody | FuncInstFlags.IsComdat;
        if (spec.IsExported) instFlags |= FuncInstFlags.IsExported;

        return b.FuncInsts.Add(new FuncInstRow
        {
            GenericFunc = spec.GenericFuncToken,
            OwnerInst = spec.OwnerInstToken,
            GenericArgsBlob = spec.GenericArgsBlob,
            MangledNameStr = mangledOff,
            InstHash = instHash,
            Flags = instFlags,
            BodyRow = bodyRow,
            OwnershipRow = EishoFormat.NoneIndex,
            ConcreteSigBlob = spec.ConcreteSigBlob
        });
    }

    private static void EmitSpecializedInstruction(EilBodyBuilder dst, uint bb, EilInstruction inst, MonomorphSpec spec)
    {
        MetaToken Sub(MetaToken t) => spec.TypeSubstitutions.TryGetValue(t, out var rep) ? rep : t;
        EilPlace P(EilPlace p) => RewritePlace(p, spec);
        EilOperand O(EilOperand o) => RewriteOperand(o, spec);
        EilOperand[] Ops(EilOperand[] arr)
        {
            if (arr.Length == 0) return [];
            var res = new EilOperand[arr.Length];
            for (int i = 0; i < arr.Length; i++) res[i] = O(arr[i]);
            return res;
        }

        switch (inst.OpCode)
        {
            case EilOpCode.Nop: dst.EmitNop(bb); break;
            case EilOpCode.Unreachable: dst.EmitUnreachable(bb); break;
            case EilOpCode.Trap: dst.EmitTrap(bb, (EilTrapReason)inst.Flags); break;
            case EilOpCode.DebugBreak: dst.EmitDebugBreak(bb); break;
            case EilOpCode.HintGcSafe: dst.EmitHintGcSafe(bb); break;
            case EilOpCode.Rethrow: dst.EmitRethrow(bb); break;
            case EilOpCode.Resume: dst.EmitResume(bb); break;
            case EilOpCode.VarLive: dst.EmitVarLive(bb, inst.VarIndex); break;
            case EilOpCode.VarDead: dst.EmitVarDead(bb, inst.VarIndex); break;
            case EilOpCode.BorrowEnd: dst.EmitBorrowEnd(bb, inst.VarIndex); break;
            case EilOpCode.Drop: dst.EmitDrop(bb, P(inst.TargetPlace)); break;
            case EilOpCode.DropCond: dst.EmitDropCond(bb, P(inst.TargetPlace), inst.VarIndex); break;
            case EilOpCode.DropFlagSet: dst.EmitDropFlagSet(bb, inst.VarIndex, inst.Flags != 0); break;
            case EilOpCode.AssignInit: dst.EmitAssignInit(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.Assign: dst.EmitAssign(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.AssignRaw: dst.EmitAssignRaw(bb, P(inst.Dst), O(inst.Operands[0]), inst.Flags); break;
            case EilOpCode.BorrowShared: dst.EmitBorrow(bb, false, P(inst.Dst), P(inst.TargetPlace), (EilBorrowKind)inst.Flags); break;
            case EilOpCode.BorrowMut: dst.EmitBorrow(bb, true, P(inst.Dst), P(inst.TargetPlace), (EilBorrowKind)inst.Flags); break;
            case EilOpCode.Reborrow: dst.EmitReborrow(bb, P(inst.Dst), P(inst.TargetPlace), inst.Flags != 0); break;
            case EilOpCode.AddrOf: dst.EmitAddrOf(bb, P(inst.Dst), P(inst.TargetPlace), inst.Flags != 0); break;
            case EilOpCode.Br: dst.EmitBr(bb, inst.TargetBb); break;
            case EilOpCode.BrIf: dst.EmitBrIf(bb, O(inst.Operands[0]), inst.TargetBb, inst.ElseBb); break;
            case EilOpCode.Switch: dst.EmitSwitch(bb, O(inst.Operands[0]), inst.TargetBb, inst.SwitchCases); break;
            case EilOpCode.Call: dst.EmitCall(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.CallVirt: dst.EmitCallVirt(bb, P(inst.Dst), Sub(inst.Token), inst.Slot, Ops(inst.Operands)); break;
            case EilOpCode.CallDyn: dst.EmitCallDyn(bb, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), inst.Slot, Ops(inst.Operands[1..])); break;
            case EilOpCode.CallIndirect: dst.EmitCallIndirect(bb, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), Ops(inst.Operands[1..])); break;
            case EilOpCode.CallExtern: dst.EmitCallExtern(bb, P(inst.Dst), inst.Token, Ops(inst.Operands)); break;
            case EilOpCode.TailCall: dst.EmitTailCall(bb, Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.Ret: dst.EmitRet(bb, O(inst.Operands[0])); break;
            case EilOpCode.Throw: dst.EmitThrow(bb, O(inst.Operands[0])); break;
            case EilOpCode.CatchVal: dst.EmitCatchVal(bb, P(inst.Dst), Sub(inst.Token)); break;
            case EilOpCode.AggStruct: dst.EmitAggStruct(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.AggTuple: dst.EmitAggTuple(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.AggArray: dst.EmitAggArray(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.AggVariant: dst.EmitAggVariant(bb, P(inst.Dst), inst.Token, Ops(inst.Operands)); break;
            case EilOpCode.AggDiscriminant: dst.EmitAggDiscriminant(bb, P(inst.Dst), P(inst.TargetPlace)); break;
            case EilOpCode.AggClosure: dst.EmitAggClosure(bb, P(inst.Dst), Sub(inst.Token), Sub(inst.SecondaryToken), Ops(inst.Operands)); break;
            case EilOpCode.AggFnPtr: dst.EmitAggFnPtr(bb, P(inst.Dst), Sub(inst.Token)); break;
            case EilOpCode.AllocGcObj: dst.EmitAllocGcObj(bb, P(inst.Dst), Sub(inst.Token)); break;
            case EilOpCode.GcWriteBarrier: dst.EmitGcWriteBarrier(bb, P(inst.TargetPlace), O(inst.Operands[0])); break;
            case EilOpCode.DynMake: dst.EmitDynMake(bb, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), Sub(inst.SecondaryToken)); break;
            case EilOpCode.PtrOffset: dst.EmitPtrOffset(bb, P(inst.Dst), O(inst.Operands[0]), O(inst.Operands[1]), Sub(inst.Token)); break;
            default: dst.EmitNop(bb); break;
        }
    }

    private static EilPlace RewritePlace(EilPlace p, MonomorphSpec spec)
    {
        if (p.Projections is null || p.Projections.Length == 0)
            return p;
        var next = new EilPlaceProj[p.Projections.Length];
        for (int i = 0; i < p.Projections.Length; i++)
        {
            var pr = p.Projections[i];
            next[i] = new EilPlaceProj
            {
                Kind = pr.Kind,
                Token = spec.TypeSubstitutions.TryGetValue(pr.Token, out var rep) ? rep : pr.Token,
                Index = pr.Index,
                Flags = pr.Flags,
                IndexOperand = pr.IndexOperand is not null ? RewriteOperand(pr.IndexOperand, spec) : null,
                LenOperand = pr.LenOperand is not null ? RewriteOperand(pr.LenOperand, spec) : null
            };
        }
        return new EilPlace { RootKind = p.RootKind, VarIndex = p.VarIndex, GlobalToken = p.GlobalToken, Projections = next };
    }

    private static EilOperand RewriteOperand(EilOperand op, MonomorphSpec spec)
    {
        if (op.Kind == EilOperandKind.CopyOrMove)
        {
            var resolvedKind = spec.ArgsAreTriviallyCopy ? EilOperandKind.Copy : EilOperandKind.Move;
            return new EilOperand { Kind = resolvedKind, Place = RewritePlace(op.Place, spec) };
        }
        if (op.Kind == EilOperandKind.Const && op.Const.Kind == EilConstKind.Param)
        {
            if (spec.ConstParamValues.TryGetValue(op.Const.GenericParamIndex, out var folded))
                return EilOperand.Constant(folded);
            var rep = spec.TypeSubstitutions.TryGetValue(op.Const.TypeToken, out var r) ? r : op.Const.TypeToken;
            return EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, rep));
        }
        if (op.Kind == EilOperandKind.Const && spec.TypeSubstitutions.TryGetValue(op.Const.TypeToken, out var subTok))
        {
            var c = op.Const;
            return EilOperand.Constant(new EilConst
            {
                Kind = c.Kind,
                TypeToken = subTok,
                IntValue = c.IntValue,
                FloatWidth = c.FloatWidth,
                FloatValue = c.FloatValue,
                UserStringOffset = c.UserStringOffset,
                ConstToken = c.ConstToken,
                InitKind = c.InitKind,
                BlobOffset = c.BlobOffset,
                GenericParamIndex = c.GenericParamIndex
            });
        }
        if (op.Kind is EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.Read)
            return new EilOperand { Kind = op.Kind, Place = RewritePlace(op.Place, spec), ReadFlags = op.ReadFlags };
        return op;
    }
}
