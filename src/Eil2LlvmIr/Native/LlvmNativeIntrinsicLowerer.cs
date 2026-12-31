using System;
using System.Collections.Generic;
using EishoCodec.IL;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Intrinsics;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Native;

/// <summary>
/// Direct <c>llvm-c</c> equivalent of <see cref="LlvmIntrinsicLowerer"/>.
/// Lowers canonical <c>IntrinsicBinding.OpOrSysId</c> calls directly to LLVM IR instructions
/// via <see cref="LlvmCApi"/> with zero textual serialization.
/// </summary>
internal sealed class LlvmNativeIntrinsicLowerer
{
    private readonly TargetSpec target;
    private readonly SysMode sysMode;
    private readonly List<Eil2LlvmIrDiagnostic> diagnostics;

    public SysMode SysMode => sysMode;

    public LlvmNativeIntrinsicLowerer(TargetSpec target, SysMode sysMode, List<Eil2LlvmIrDiagnostic> diagnostics)
    {
        this.target = target;
        this.sysMode = sysMode;
        this.diagnostics = diagnostics;
    }

    public bool TryEmitCall(
        LlvmNativeBuilder nb,
        uint opId,
        bool wantsResult,
        LlvmTypeInfo dstType,
        IReadOnlyList<(LlvmValueRef Value, LlvmTypeInfo Type)> args,
        string context,
        out LlvmValueRef result,
        out LlvmTypeInfo emittedType)
    {
        var api = nb.Api;
        var b = nb.Builder;
        result = default;
        emittedType = dstType;

        if (args.Count >= 2 && LlvmIntrinsicLowerer.IsCompoundAssignOp(opId))
        {
            var ptrArg = args[0];
            var rhsArg = args[1];
            var elemLlvmTy = nb.Types.Resolve(rhsArg.Type.LlvmType);
            var cur = api.BuildLoad(b, elemLlvmTy, ptrArg.Value);
            var res = opId switch
            {
                EilIntrinsicOps.AddAssignWrap => api.BuildAdd(b, cur, rhsArg.Value),
                EilIntrinsicOps.SubAssignWrap => api.BuildSub(b, cur, rhsArg.Value),
                EilIntrinsicOps.MulAssignWrap => api.BuildMul(b, cur, rhsArg.Value),
                EilIntrinsicOps.DivAssignS => api.BuildSDiv(b, cur, rhsArg.Value),
                EilIntrinsicOps.DivAssignU => api.BuildUDiv(b, cur, rhsArg.Value),
                EilIntrinsicOps.RemAssignS => api.BuildSRem(b, cur, rhsArg.Value),
                EilIntrinsicOps.RemAssignU => api.BuildURem(b, cur, rhsArg.Value),
                EilIntrinsicOps.FAddAssign => api.BuildFAdd(b, cur, rhsArg.Value),
                EilIntrinsicOps.FSubAssign => api.BuildFSub(b, cur, rhsArg.Value),
                EilIntrinsicOps.FMulAssign => api.BuildFMul(b, cur, rhsArg.Value),
                EilIntrinsicOps.FDivAssign => api.BuildFDiv(b, cur, rhsArg.Value),
                EilIntrinsicOps.FRemAssign => api.BuildFRem(b, cur, rhsArg.Value),
                EilIntrinsicOps.BitAndAssign => api.BuildAnd(b, cur, rhsArg.Value),
                EilIntrinsicOps.BitOrAssign => api.BuildOr(b, cur, rhsArg.Value),
                EilIntrinsicOps.BitXorAssign => api.BuildXor(b, cur, rhsArg.Value),
                EilIntrinsicOps.ShlAssign => api.BuildShl(b, cur, rhsArg.Value),
                EilIntrinsicOps.ShrLAssign => api.BuildLShr(b, cur, rhsArg.Value),
                EilIntrinsicOps.ShrAAssign => api.BuildAShr(b, cur, rhsArg.Value),
                _ => throw new InvalidOperationException($"Unhandled compound assign intrinsic op 0x{opId:X}")
            };
            api.BuildStore(b, res, ptrArg.Value);
            emittedType = LlvmTypeInfo.Void();
            return true;
        }

        if (wantsResult && TryEmitAluOrCmp(nb, opId, dstType, args, out result, out emittedType))
            return true;

        emittedType = dstType;
        switch (opId)
        {
            case EilIntrinsicOps.SysExit:
            {
                var (fn, fnTy) = nb.GetOrAddFunction("__eisho_rt_exit", nb.VoidTy, [nb.I32Ty]);
                api.AddAttrAtIndex(fn, uint.MaxValue, api.CreateEnumAttr(nb.Context, "noreturn"));
                var code = args.Count > 0 ? CoerceToInt(nb, args[0].Value, args[0].Type, nb.I32Ty) : api.ConstInt(nb.I32Ty, 0);
                api.BuildCall(b, fnTy, fn, [code]);
                api.BuildUnreachable(b);
                return true;
            }
            case EilIntrinsicOps.SysTrap:
            {
                var (fn, fnTy) = nb.GetOrAddFunction("__eisho_rt_abort", nb.VoidTy, []);
                api.AddAttrAtIndex(fn, uint.MaxValue, api.CreateEnumAttr(nb.Context, "noreturn"));
                api.BuildCall(b, fnTy, fn, []);
                api.BuildUnreachable(b);
                return true;
            }
            case EilIntrinsicOps.SysWrite:
                return EmitSysReadWrite(nb, isWrite: true, wantsResult, args, context, out result);
            case EilIntrinsicOps.SysRead:
                return EmitSysReadWrite(nb, isWrite: false, wantsResult, args, context, out result);
            case EilIntrinsicOps.SysClose:
                return EmitSysClose(nb, wantsResult, args, context, out result);
            default:
                return false;
        }
    }

    private bool TryEmitAluOrCmp(
        LlvmNativeBuilder nb,
        uint opId,
        LlvmTypeInfo dstType,
        IReadOnlyList<(LlvmValueRef Value, LlvmTypeInfo Type)> args,
        out LlvmValueRef result,
        out LlvmTypeInfo emittedType)
    {
        var api = nb.Api;
        var b = nb.Builder;
        result = default;
        emittedType = dstType;

        if (args.Count == 1)
        {
            var a = args[0];
            var aTy = nb.Types.Resolve(a.Type.LlvmType);
            var dTy = dstType.IsZst ? aTy : nb.Types.Resolve(dstType.LlvmType);
            switch (opId)
            {
                case EilIntrinsicOps.NegWrap:
                    result = api.BuildSub(b, api.ConstInt(aTy, 0), a.Value);
                    emittedType = a.Type;
                    return true;
                case EilIntrinsicOps.FNeg:
                    result = api.BuildFNeg(b, a.Value);
                    emittedType = a.Type;
                    return true;
                case EilIntrinsicOps.BitNot:
                case EilIntrinsicOps.LogicalNot:
                    result = api.BuildXor(b, a.Value, api.ConstInt(aTy, ulong.MaxValue, signExtend: true));
                    emittedType = a.Type;
                    return true;
                case EilIntrinsicOps.CastIntS:
                    result = EmitIntCast(nb, a.Value, a.Type, dstType, signed: true, out emittedType);
                    return true;
                case EilIntrinsicOps.CastIntU:
                    result = EmitIntCast(nb, a.Value, a.Type, dstType, signed: false, out emittedType);
                    return true;
                case EilIntrinsicOps.CastFloat:
                    if (a.Type.LlvmType == dstType.LlvmType)
                    {
                        result = a.Value;
                        emittedType = a.Type;
                    }
                    else
                    {
                        result = dstType.Size > a.Type.Size ? api.BuildFPExt(b, a.Value, dTy) : api.BuildFPTrunc(b, a.Value, dTy);
                    }
                    return true;
                case EilIntrinsicOps.I2F:
                    result = api.BuildSIToFP(b, a.Value, dTy);
                    return true;
                case EilIntrinsicOps.U2F:
                    result = api.BuildUIToFP(b, a.Value, dTy);
                    return true;
                case EilIntrinsicOps.F2I:
                    result = api.BuildFPToSI(b, a.Value, dTy);
                    return true;
                case EilIntrinsicOps.F2U:
                    result = api.BuildFPToUI(b, a.Value, dTy);
                    return true;
                default:
                    return false;
            }
        }

        if (args.Count < 2)
            return false;

        var lhs = args[0];
        var rhs = args[1];
        bool isPtrCmp = opId is EilIntrinsicOps.PtrEq or EilIntrinsicOps.PtrNe
            or EilIntrinsicOps.PtrLt or EilIntrinsicOps.PtrLe
            or EilIntrinsicOps.PtrGt or EilIntrinsicOps.PtrGe or EilIntrinsicOps.RefEq;
        bool isFloat = LlvmIntrinsicLowerer.IsFloatOp(opId);

        string tyStr = lhs.Type.LlvmType;
        var lhsVal = lhs.Value;
        var rhsVal = rhs.Value;

        if (!isPtrCmp && !isFloat && (tyStr == "ptr" || tyStr.StartsWith('{')))
        {
            tyStr = dstType.LlvmType.StartsWith('i') && dstType.LlvmType != "i1" ? dstType.LlvmType : (tyStr == "ptr" ? "i32" : "i64");
            var intTy = nb.Types.Resolve(tyStr);
            lhsVal = CoerceToInt(nb, lhsVal, lhs.Type, intTy);
            rhsVal = CoerceToInt(nb, rhsVal, rhs.Type, intTy);
        }
        else if (!isPtrCmp && !isFloat && rhs.Type.LlvmType != tyStr)
        {
            rhsVal = CoerceToInt(nb, rhsVal, rhs.Type, nb.Types.Resolve(tyStr));
        }

        bool isCmp = false;
        switch (opId)
        {
            case EilIntrinsicOps.AddWrap: result = api.BuildAdd(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.SubWrap: result = api.BuildSub(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.MulWrap: result = api.BuildMul(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.DivS: result = api.BuildSDiv(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.DivU: result = api.BuildUDiv(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.RemS: result = api.BuildSRem(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.RemU: result = api.BuildURem(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.FAdd: result = api.BuildFAdd(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.FSub: result = api.BuildFSub(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.FMul: result = api.BuildFMul(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.FDiv: result = api.BuildFDiv(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.FRem: result = api.BuildFRem(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.BitAnd:
            case EilIntrinsicOps.LogicalAnd:
                result = api.BuildAnd(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.BitOr:
            case EilIntrinsicOps.LogicalOr:
                result = api.BuildOr(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.BitXor: result = api.BuildXor(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.Shl: result = api.BuildShl(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.ShrL: result = api.BuildLShr(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.ShrA: result = api.BuildAShr(b, lhsVal, rhsVal); break;
            case EilIntrinsicOps.IEq: result = api.BuildICmp(b, LlvmIntPredicate.Eq, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.INe: result = api.BuildICmp(b, LlvmIntPredicate.Ne, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.SLt: result = api.BuildICmp(b, LlvmIntPredicate.Slt, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.SLe: result = api.BuildICmp(b, LlvmIntPredicate.Sle, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.SGt: result = api.BuildICmp(b, LlvmIntPredicate.Sgt, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.SGe: result = api.BuildICmp(b, LlvmIntPredicate.Sge, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.ULt: result = api.BuildICmp(b, LlvmIntPredicate.Ult, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.ULe: result = api.BuildICmp(b, LlvmIntPredicate.Ule, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.UGt: result = api.BuildICmp(b, LlvmIntPredicate.Ugt, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.UGe: result = api.BuildICmp(b, LlvmIntPredicate.Uge, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FOEq: result = api.BuildFCmp(b, LlvmRealPredicate.Oeq, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FONe: result = api.BuildFCmp(b, LlvmRealPredicate.One, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FOLt: result = api.BuildFCmp(b, LlvmRealPredicate.Olt, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FOLe: result = api.BuildFCmp(b, LlvmRealPredicate.Ole, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FOGt: result = api.BuildFCmp(b, LlvmRealPredicate.Ogt, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FOGe: result = api.BuildFCmp(b, LlvmRealPredicate.Oge, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FOrd: result = api.BuildFCmp(b, LlvmRealPredicate.Ord, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.FUno: result = api.BuildFCmp(b, LlvmRealPredicate.Uno, lhsVal, rhsVal); isCmp = true; break;
            case EilIntrinsicOps.PtrEq or EilIntrinsicOps.RefEq: result = api.BuildICmp(b, LlvmIntPredicate.Eq, lhs.Value, rhs.Value); isCmp = true; break;
            case EilIntrinsicOps.PtrNe: result = api.BuildICmp(b, LlvmIntPredicate.Ne, lhs.Value, rhs.Value); isCmp = true; break;
            case EilIntrinsicOps.PtrLt: result = api.BuildICmp(b, LlvmIntPredicate.Ult, lhs.Value, rhs.Value); isCmp = true; break;
            case EilIntrinsicOps.PtrLe: result = api.BuildICmp(b, LlvmIntPredicate.Ule, lhs.Value, rhs.Value); isCmp = true; break;
            case EilIntrinsicOps.PtrGt: result = api.BuildICmp(b, LlvmIntPredicate.Ugt, lhs.Value, rhs.Value); isCmp = true; break;
            case EilIntrinsicOps.PtrGe: result = api.BuildICmp(b, LlvmIntPredicate.Uge, lhs.Value, rhs.Value); isCmp = true; break;
            default:
                return false;
        }

        if (isCmp)
            emittedType = new LlvmTypeInfo("i1", 1, 1);
        else if (!isPtrCmp && tyStr.StartsWith('i'))
        {
            int bits = int.Parse(tyStr[1..]);
            emittedType = new LlvmTypeInfo(tyStr, Math.Max(1, bits / 8), Math.Max(1, bits / 8));
        }
        return true;
    }

    private bool EmitSysReadWrite(
        LlvmNativeBuilder nb,
        bool isWrite,
        bool wantsResult,
        IReadOnlyList<(LlvmValueRef Value, LlvmTypeInfo Type)> args,
        string context,
        out LlvmValueRef result)
    {
        var api = nb.Api;
        var b = nb.Builder;
        result = default;
        if (args.Count < 3)
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.UnsupportedSyscall, DiagnosticSeverity.Error,
                $"Sys.{(isWrite ? "Write" : "Read")} expects at least 3 arguments.", context));
            return false;
        }

        var sizeTy = nb.Types.Resolve(target.SizeIntType);
        LlvmValueRef resVal;
        if (sysMode == SysMode.Libc)
        {
            string fnName = isWrite ? "write" : "read";
            var (fn, fnTy) = nb.GetOrAddFunction(fnName, sizeTy, [nb.I32Ty, nb.PtrTy, sizeTy]);
            var fd = CoerceToInt(nb, args[0].Value, args[0].Type, nb.I32Ty);
            var len = CoerceToInt(nb, args[2].Value, args[2].Type, sizeTy);
            resVal = api.BuildCall(b, fnTy, fn, [fd, args[1].Value, len]);
        }
        else if (sysMode == SysMode.Syscall && target.Os == TargetOs.Linux && target.Arch is TargetArch.X86_64 or TargetArch.AArch64)
        {
            var fd = CoerceToInt(nb, args[0].Value, args[0].Type, nb.I64Ty);
            var len = CoerceToInt(nb, args[2].Value, args[2].Type, nb.I64Ty);
            var asmTy = api.FunctionType(nb.I64Ty, [nb.I64Ty, nb.I64Ty, nb.PtrTy, nb.I64Ty]);
            var (asmStr, constraints, sysNr) = target.Arch == TargetArch.X86_64
                ? ("syscall", "={rax},{rax},{rdi},{rsi},{rdx},~{rcx},~{r11},~{memory}", isWrite ? 1UL : 0UL)
                : ("svc #0", "={x0},{x8},{x0},{x1},{x2},~{memory}", isWrite ? 64UL : 63UL);
            var asm = api.GetInlineAsm(asmTy, asmStr, constraints, hasSideEffects: true);
            resVal = api.BuildCall(b, asmTy, asm, [api.ConstInt(nb.I64Ty, sysNr), fd, args[1].Value, len]);
        }
        else
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.UnsupportedSyscall, DiagnosticSeverity.Error,
                $"Sys.{(isWrite ? "Write" : "Read")} unsupported for '{target.Triple}' / {sysMode}.", context));
            return false;
        }

        if (args.Count >= 4)
        {
            var zero = api.ConstInt(sizeTy, 0);
            var okCond = api.BuildICmp(b, LlvmIntPredicate.Sge, resVal, zero);
            var nonNull = api.BuildICmp(b, LlvmIntPredicate.Ne, args[3].Value, api.ConstNull(nb.PtrTy));
            var storeCond = api.BuildAnd(b, okCond, nonNull);
            var curFn = api.GetInsertBlock(b);
            _ = curFn;
            // Insert store conditionally using current function.
            var zeroOrN = api.BuildSelect(b, storeCond, resVal, zero);
            // Store unconditionally when outPtr is non-null: select keeps old value? No, safe branch via parent not exposed;
            // use a safe stack fallback pointer if null to avoid extra C-ABI symbol.
            var fallback = api.BuildAlloca(b, sizeTy);
            var destPtr = api.BuildSelect(b, storeCond, args[3].Value, fallback);
            api.BuildStore(b, zeroOrN, destPtr);
        }

        if (wantsResult)
        {
            var ok = api.BuildICmp(b, LlvmIntPredicate.Sge, resVal, api.ConstInt(sizeTy, 0));
            result = api.BuildSelect(b, ok, api.ConstInt(nb.I32Ty, 0), api.ConstInt(nb.I32Ty, 14));
        }
        return true;
    }

    private bool EmitSysClose(
        LlvmNativeBuilder nb,
        bool wantsResult,
        IReadOnlyList<(LlvmValueRef Value, LlvmTypeInfo Type)> args,
        string context,
        out LlvmValueRef result)
    {
        var api = nb.Api;
        var b = nb.Builder;
        result = default;
        if (args.Count < 1) return false;

        if (sysMode == SysMode.Libc)
        {
            var (fn, fnTy) = nb.GetOrAddFunction("close", nb.I32Ty, [nb.I32Ty]);
            var fd = CoerceToInt(nb, args[0].Value, args[0].Type, nb.I32Ty);
            var resVal = api.BuildCall(b, fnTy, fn, [fd]);
            if (wantsResult)
            {
                var ok = api.BuildICmp(b, LlvmIntPredicate.Eq, resVal, api.ConstInt(nb.I32Ty, 0));
                result = api.BuildSelect(b, ok, api.ConstInt(nb.I32Ty, 0), api.ConstInt(nb.I32Ty, 14));
            }
            return true;
        }
        if (sysMode == SysMode.Syscall && target.Os == TargetOs.Linux && target.Arch is TargetArch.X86_64 or TargetArch.AArch64)
        {
            var fd = CoerceToInt(nb, args[0].Value, args[0].Type, nb.I64Ty);
            var asmTy = api.FunctionType(nb.I64Ty, [nb.I64Ty, nb.I64Ty]);
            var (asmStr, constraints, sysNr) = target.Arch == TargetArch.X86_64
                ? ("syscall", "={rax},{rax},{rdi},~{rcx},~{r11},~{memory}", 3UL)
                : ("svc #0", "={x0},{x8},{x0},~{memory}", 57UL);
            var asm = api.GetInlineAsm(asmTy, asmStr, constraints, hasSideEffects: true);
            var resVal = api.BuildCall(b, asmTy, asm, [api.ConstInt(nb.I64Ty, sysNr), fd]);
            if (wantsResult)
            {
                var ok = api.BuildICmp(b, LlvmIntPredicate.Eq, resVal, api.ConstInt(nb.I64Ty, 0));
                result = api.BuildSelect(b, ok, api.ConstInt(nb.I32Ty, 0), api.ConstInt(nb.I32Ty, 14));
            }
            return true;
        }

        diagnostics.Add(new Eil2LlvmIrDiagnostic(
            DiagnosticCodes.UnsupportedSyscall, DiagnosticSeverity.Error,
            $"Sys.Close unsupported for '{target.Triple}' / {sysMode}.", context));
        return false;
    }

    private static LlvmValueRef EmitIntCast(LlvmNativeBuilder nb, LlvmValueRef val, LlvmTypeInfo src, LlvmTypeInfo dst, bool signed, out LlvmTypeInfo emitted)
    {
        var api = nb.Api;
        var b = nb.Builder;
        emitted = dst;
        if (src.LlvmType == dst.LlvmType)
        {
            emitted = src;
            return val;
        }
        var dTy = nb.Types.Resolve(dst.LlvmType);
        if (src.IsSlice && dst.IsPointerLike)
            return api.BuildExtractValue(b, val, 0);
        if (src.IsPointerLike && dst.LlvmType.StartsWith('i'))
            return api.BuildPtrToInt(b, val, dTy);
        if (src.LlvmType.StartsWith('i') && dst.IsPointerLike)
            return api.BuildIntToPtr(b, val, dTy);
        if (!src.LlvmType.StartsWith('i') || !dst.LlvmType.StartsWith('i'))
        {
            emitted = src;
            return val;
        }
        if (dst.Size > src.Size)
            return signed ? api.BuildSExt(b, val, dTy) : api.BuildZExt(b, val, dTy);
        return api.BuildTrunc(b, val, dTy);
    }

    public static LlvmValueRef CoerceToInt(LlvmNativeBuilder nb, LlvmValueRef val, LlvmTypeInfo fromTy, LlvmTypeRef toIntTy)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var valTy = api.TypeOf(val);
        if (valTy == toIntTy)
            return val;
        var kind = api.GetTypeKind(valTy);
        if (kind == LlvmTypeKind.Pointer)
            return api.BuildPtrToInt(b, val, toIntTy);
        if (kind == LlvmTypeKind.Struct)
        {
            var first = api.BuildExtractValue(b, val, 0);
            var fKind = api.GetTypeKind(api.TypeOf(first));
            if (fKind == LlvmTypeKind.Pointer)
                return api.BuildPtrToInt(b, first, toIntTy);
            if (fKind == LlvmTypeKind.Integer)
                return CoerceIntWidth(nb, first, toIntTy);
        }
        if (kind == LlvmTypeKind.Integer)
            return CoerceIntWidth(nb, val, toIntTy);
        return api.ConstInt(toIntTy, 0);
    }

    public static LlvmValueRef CoerceIntWidth(LlvmNativeBuilder nb, LlvmValueRef val, LlvmTypeRef toIntTy)
    {
        var api = nb.Api;
        var b = nb.Builder;
        var fromTy = api.TypeOf(val);
        if (fromTy == toIntTy)
            return val;
        if (api.GetTypeKind(fromTy) != LlvmTypeKind.Integer || api.GetTypeKind(toIntTy) != LlvmTypeKind.Integer)
            return val;
        uint fromBits = api.GetIntTypeWidth(fromTy);
        uint toBits = api.GetIntTypeWidth(toIntTy);
        return toBits > fromBits ? api.BuildZExt(b, val, toIntTy) : api.BuildTrunc(b, val, toIntTy);
    }
}
