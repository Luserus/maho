using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using Eil2LlvmIr.Diagnostics;

namespace Eil2LlvmIr.Mono;

/// <summary>Concrete specialization request for an open-generic EIL function body.</summary>
public sealed class MonomorphRequest
{
    public required MetaToken GenericFuncToken { get; init; }
    public required string[] GenericFuncPath { get; init; }
    public required EilMangleArg[] Args { get; init; }
    public bool ArgsAreTriviallyCopy { get; init; } = true;
    public bool ArgsAreTriviallyDrop { get; init; } = true;
    public Dictionary<uint, EilConst> ConstParamValues { get; init; } = [];
    public Dictionary<MetaToken, MetaToken> TypeSubstitutions { get; init; } = [];
}

/// <summary>Result of specializing an open-generic EIL function body.</summary>
public sealed record MonomorphResult(string MangledName, ulong InstHash, EilBody ConcreteBody);

/// <summary>
/// Standalone worklist-driven EIL monomorphizer ported from <c>src/Maho/Lowering/IL/Monomorphizer.cs</c>.
/// Specializes open-generic bodies (<c>copy_or_move</c>, <c>drop.auto</c>, <c>const.param</c>) with
/// compressed <see cref="EilMangler"/> symbol names, deduplication, and recursion depth guards (<c>EI1008</c>).
/// </summary>
public sealed class MonomorphizerEngine
{
    /// <summary>Maximum allowed generic specialization recursion depth before emitting <c>EI1008</c>.</summary>
    public int MaxDepth { get; }
    private readonly Dictionary<string, MonomorphResult> cache = new(StringComparer.Ordinal);
    private readonly Stack<string> activeStack = new();

    /// <summary>Cached specialized bodies keyed by mangled function name.</summary>
    public IReadOnlyDictionary<string, MonomorphResult> Cache => cache;

    /// <summary>Creates a new <see cref="MonomorphizerEngine"/> with the given recursion depth limit.</summary>
    public MonomorphizerEngine(int maxDepth = 128)
    {
        MaxDepth = Math.Max(1, maxDepth);
    }

    /// <summary>Specializes an open-generic <paramref name="openBody"/> for <paramref name="request"/>, caching by mangled symbol name.</summary>
    public MonomorphResult? Specialize(
        EilBody openBody,
        MonomorphRequest request,
        List<Eil2LlvmIrDiagnostic> diagnostics)
    {
        string mangled = EilMangler.Mangle(request.GenericFuncPath, request.Args);
        if (cache.TryGetValue(mangled, out var cached))
            return cached;

        if (activeStack.Count >= MaxDepth || activeStack.Contains(mangled))
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.MonoDepthExceeded,
                DiagnosticSeverity.Error,
                $"Monomorphization recursion or depth limit ({MaxDepth}) exceeded for '{mangled}'.",
                mangled));
            return null;
        }

        activeStack.Push(mangled);
        try
        {
            ushort namedCount = openBody.Header.NamedVarCount;
            var concrete = new EilBodyBuilder(
                openBody.Header.ParamCount,
                namedCount,
                openBody.Header.Flags & ~EilBodyFlags.IsOpenGeneric);

            // Preserve original temp slot count by mapping decoded temp indices (>= namedCount) to fresh AddTemp() slots.
            var tempMap = new Dictionary<uint, uint>();
            uint RemapVar(uint idx)
            {
                if (idx < namedCount) return idx;
                if (!tempMap.TryGetValue(idx, out uint mapped))
                    tempMap[idx] = mapped = concrete.AddTemp();
                return mapped;
            }

            foreach (var srcBlk in openBody.Blocks)
            {
                uint dstBb = concrete.DefineBlock();
                foreach (var inst in srcBlk.Instructions)
                {
                    if (inst.OpCode == EilOpCode.DropAuto)
                    {
                        if (!request.ArgsAreTriviallyDrop)
                            concrete.EmitDrop(dstBb, RewritePlace(inst.TargetPlace, request, RemapVar));
                        continue;
                    }
                    EmitSpecialized(concrete, dstBb, inst, request, RemapVar);
                }
            }

            var decoded = EilReader.Decode(concrete.ToBytes());
            ulong instHash = EilMangler.ComputeInstHash(mangled);
            var result = new MonomorphResult(mangled, instHash, decoded);
            cache[mangled] = result;
            return result;
        }
        finally
        {
            activeStack.Pop();
        }
    }

    private static void EmitSpecialized(
        EilBodyBuilder dst,
        uint bb,
        EilInstruction inst,
        MonomorphRequest spec,
        Func<uint, uint> remapVar)
    {
        MetaToken Sub(MetaToken t) => spec.TypeSubstitutions.TryGetValue(t, out var r) ? r : t;
        EilPlace P(EilPlace p) => RewritePlace(p, spec, remapVar);
        EilOperand O(EilOperand o) => RewriteOperand(o, spec, remapVar);
        EilOperand[] Ops(EilOperand[] arr)
        {
            if (arr.Length == 0) return [];
            var res = new EilOperand[arr.Length];
            for (int i = 0; i < arr.Length; i++)
                res[i] = O(arr[i]);
            return res;
        }

        switch (inst.OpCode)
        {
            case EilOpCode.Nop: dst.EmitNop(bb); break;
            case EilOpCode.Unreachable: dst.EmitUnreachable(bb); break;
            case EilOpCode.Trap: dst.EmitTrap(bb, (EilTrapReason)inst.Flags); break;
            case EilOpCode.VarLive: dst.EmitVarLive(bb, remapVar(inst.VarIndex)); break;
            case EilOpCode.VarDead: dst.EmitVarDead(bb, remapVar(inst.VarIndex)); break;
            case EilOpCode.AssignInit: dst.EmitAssignInit(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.Assign: dst.EmitAssign(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.AssignRaw: dst.EmitAssignRaw(bb, P(inst.Dst), O(inst.Operands[0]), inst.Flags); break;
            case EilOpCode.BorrowShared: dst.EmitBorrow(bb, false, P(inst.Dst), P(inst.TargetPlace), (EilBorrowKind)inst.Flags); break;
            case EilOpCode.BorrowMut: dst.EmitBorrow(bb, true, P(inst.Dst), P(inst.TargetPlace), (EilBorrowKind)inst.Flags); break;
            case EilOpCode.Reborrow: dst.EmitReborrow(bb, P(inst.Dst), P(inst.TargetPlace), inst.Flags != 0); break;
            case EilOpCode.BorrowEnd: dst.EmitBorrowEnd(bb, remapVar(inst.VarIndex)); break;
            case EilOpCode.AddrOf: dst.EmitAddrOf(bb, P(inst.Dst), P(inst.TargetPlace), inst.Flags != 0); break;
            case EilOpCode.Drop: dst.EmitDrop(bb, P(inst.TargetPlace)); break;
            case EilOpCode.DropFlagSet: dst.EmitDropFlagSet(bb, remapVar(inst.VarIndex), inst.Flags != 0); break;
            case EilOpCode.DropCond: dst.EmitDropCond(bb, P(inst.TargetPlace), remapVar(inst.VarIndex)); break;
            case EilOpCode.Br: dst.EmitBr(bb, inst.TargetBb); break;
            case EilOpCode.BrIf: dst.EmitBrIf(bb, O(inst.Operands[0]), inst.TargetBb, inst.ElseBb); break;
            case EilOpCode.Switch: dst.EmitSwitch(bb, O(inst.Operands[0]), inst.TargetBb, inst.SwitchCases); break;
            case EilOpCode.Select: dst.EmitSelect(bb, P(inst.Dst), O(inst.Operands[0]), O(inst.Operands[1]), O(inst.Operands[2])); break;
            case EilOpCode.Ret: dst.EmitRet(bb, O(inst.Operands[0])); break;
            case EilOpCode.Call: dst.EmitCall(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.CallVirt: dst.EmitCallVirt(bb, P(inst.Dst), Sub(inst.Token), inst.Slot, Ops(inst.Operands)); break;
            case EilOpCode.CallDyn:
                dst.EmitCallDyn(bb, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), inst.Slot, inst.Operands.Length > 1 ? Ops(inst.Operands[1..]) : []);
                break;
            case EilOpCode.CallIndirect:
                dst.EmitCallIndirect(bb, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), inst.Operands.Length > 1 ? Ops(inst.Operands[1..]) : []);
                break;
            case EilOpCode.CallExtern: dst.EmitCallExtern(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.TailCall: dst.EmitTailCall(bb, Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.Throw: dst.EmitThrow(bb, O(inst.Operands[0])); break;
            case EilOpCode.Rethrow: dst.EmitRethrow(bb); break;
            case EilOpCode.Resume: dst.EmitResume(bb); break;
            case EilOpCode.AggStruct: dst.EmitAggStruct(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.AggTuple: dst.EmitAggTuple(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.AggArray: dst.EmitAggArray(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.AggArrayRepeat: dst.EmitAggArrayRepeat(bb, P(inst.Dst), Sub(inst.Token), O(inst.Operands[0]), O(inst.Operands[1])); break;
            case EilOpCode.AggArrayWith: dst.EmitAggArrayWith(bb, P(inst.Dst), Sub(inst.Token), O(inst.Operands[0]), O(inst.Operands[1]), Ops(inst.Operands[2..])); break;
            case EilOpCode.AggVariant: dst.EmitAggVariant(bb, P(inst.Dst), Sub(inst.Token), Ops(inst.Operands)); break;
            case EilOpCode.AggDiscriminant: dst.EmitAggDiscriminant(bb, P(inst.Dst), P(inst.TargetPlace)); break;
            case EilOpCode.AggSlice: dst.EmitAggSlice(bb, P(inst.Dst), Sub(inst.Token), O(inst.Operands[0]), O(inst.Operands[1])); break;
            case EilOpCode.AggSlicePtr: dst.EmitAggSlicePtr(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.AggSliceLen: dst.EmitAggSliceLen(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.PtrOffset: dst.EmitPtrOffset(bb, P(inst.Dst), O(inst.Operands[0]), O(inst.Operands[1]), Sub(inst.Token)); break;
            case EilOpCode.CastBit: dst.EmitCast(bb, EilOpCode.CastBit, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token)); break;
            case EilOpCode.CastPtr: dst.EmitCast(bb, EilOpCode.CastPtr, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token)); break;
            case EilOpCode.CastPtrInt: dst.EmitCast(bb, EilOpCode.CastPtrInt, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), inst.Flags); break;
            case EilOpCode.CastUpcast: dst.EmitCast(bb, EilOpCode.CastUpcast, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token)); break;
            case EilOpCode.CastDowncast: dst.EmitCast(bb, EilOpCode.CastDowncast, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), inst.Flags); break;
            case EilOpCode.CastIsType: dst.EmitCast(bb, EilOpCode.CastIsType, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token)); break;
            case EilOpCode.DynMake: dst.EmitDynMake(bb, P(inst.Dst), O(inst.Operands[0]), Sub(inst.Token), Sub(inst.SecondaryToken)); break;
            case EilOpCode.DynData: dst.EmitDynData(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.DynVTable: dst.EmitDynVTable(bb, P(inst.Dst), O(inst.Operands[0])); break;
            case EilOpCode.AggUntagged: dst.EmitAggUntagged(bb, P(inst.Dst), Sub(inst.Token), O(inst.Operands[0])); break;
            case EilOpCode.TypeSizeOf: dst.EmitTypeQuery(bb, EilOpCode.TypeSizeOf, P(inst.Dst), Sub(inst.Token)); break;
            case EilOpCode.TypeAlignOf: dst.EmitTypeQuery(bb, EilOpCode.TypeAlignOf, P(inst.Dst), Sub(inst.Token)); break;
            case EilOpCode.TypeStrideOf: dst.EmitTypeQuery(bb, EilOpCode.TypeStrideOf, P(inst.Dst), Sub(inst.Token)); break;
            case EilOpCode.TypeOffsetOf: dst.EmitTypeQuery(bb, EilOpCode.TypeOffsetOf, P(inst.Dst), Sub(inst.Token), inst.Flags); break;
            case EilOpCode.TypeTraitQuery: dst.EmitTypeQuery(bb, EilOpCode.TypeTraitQuery, P(inst.Dst), Sub(inst.Token), inst.Flags); break;
            case EilOpCode.TypeToken: dst.EmitTypeQuery(bb, EilOpCode.TypeToken, P(inst.Dst), Sub(inst.Token)); break;
            default: dst.EmitNop(bb); break;
        }
    }

    private static EilOperand RewriteOperand(EilOperand op, MonomorphRequest spec, Func<uint, uint> remapVar)
    {
        if (op.Kind == EilOperandKind.CopyOrMove)
        {
            var place = RewritePlace(op.Place, spec, remapVar);
            return spec.ArgsAreTriviallyCopy ? EilOperand.Copy(place) : EilOperand.Move(place);
        }
        if (op.Kind == EilOperandKind.Const && op.Const.Kind == EilConstKind.Param)
        {
            if (spec.ConstParamValues.TryGetValue(op.Const.GenericParamIndex, out var concrete))
                return EilOperand.Constant(concrete);
        }
        if (op.Kind == EilOperandKind.Const)
            return op;
        return new EilOperand { Kind = op.Kind, Place = RewritePlace(op.Place, spec, remapVar), ReadFlags = op.ReadFlags };
    }

    private static EilPlace RewritePlace(EilPlace place, MonomorphRequest spec, Func<uint, uint> remapVar)
    {
        var projs = place.Projections;
        EilPlaceProj[]? newProjs = null;
        if (projs is { Length: > 0 })
        {
            newProjs = new EilPlaceProj[projs.Length];
            for (int i = 0; i < projs.Length; i++)
            {
                var p = projs[i];
                var tok = spec.TypeSubstitutions.TryGetValue(p.Token, out var r) ? r : p.Token;
                var idxOp = p.IndexOperand is not null ? RewriteOperand(p.IndexOperand, spec, remapVar) : null;
                var lenOp = p.LenOperand is not null ? RewriteOperand(p.LenOperand, spec, remapVar) : null;
                newProjs[i] = new EilPlaceProj { Kind = p.Kind, Token = tok, Index = p.Index, IndexOperand = idxOp, LenOperand = lenOp, Flags = p.Flags };
            }
        }
        return place.RootKind == EilPlaceRootKind.Var
            ? new EilPlace { RootKind = EilPlaceRootKind.Var, VarIndex = remapVar(place.VarIndex), Projections = newProjs ?? [] }
            : new EilPlace { RootKind = EilPlaceRootKind.Global, GlobalToken = place.GlobalToken, Projections = newProjs ?? [] };
    }
}
