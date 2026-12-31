using System;
using System.Collections.Generic;
using EishoCodec.IL;
using Eil2LlvmIr.Diagnostics;
using Eil2LlvmIr.Emit;
using Eil2LlvmIr.Layout;
using Eil2LlvmIr.Target;

namespace Eil2LlvmIr.Intrinsics;

/// <summary>
/// Lowers canonical <c>IntrinsicBinding.OpOrSysId</c> calls directly to inline LLVM IR instructions,
/// <c>libeirt</c> helpers (<c>@__eisho_rt_exit</c>, <c>@__eisho_rt_abort</c>), libc imports, or Linux raw syscalls.
/// </summary>
public sealed class LlvmIntrinsicLowerer
{
    private readonly TargetSpec target;
    private readonly SysMode sysMode;
    public SysMode SysMode => sysMode;
    private readonly HashSet<string> neededDeclares;
    private readonly List<Eil2LlvmIrDiagnostic> diagnostics;

    public LlvmIntrinsicLowerer(
        TargetSpec target,
        SysMode sysMode,
        HashSet<string> neededDeclares,
        List<Eil2LlvmIrDiagnostic> diagnostics)
    {
        this.target = target;
        this.sysMode = sysMode;
        this.neededDeclares = neededDeclares;
        this.diagnostics = diagnostics;
    }

    /// <summary>Attempts to lower an <c>IntrinsicBinding</c> ALU, conversion, or OS syscall <paramref name="opId"/> directly to LLVM IR.</summary>
    public bool TryEmitCall(
        LlvmIrBuilder ir,
        uint opId,
        string? dstLocal,
        LlvmTypeInfo dstType,
        IReadOnlyList<(string Value, LlvmTypeInfo Type)> args,
        Func<string> nextTemp,
        string context,
        out LlvmTypeInfo emittedType)
    {
        emittedType = dstType;
        // In-place compound assignment intrinsics (void return, args[0] is mutable `this` ptr, args[1] is rhs value).
        if (args.Count >= 2 && IsCompoundAssignOp(opId))
        {
            var ptrArg = args[0];
            var rhsArg = args[1];
            string elemTy = rhsArg.Type.LlvmType;
            string cur = nextTemp();
            string res = nextTemp();
            ir.Line($"{cur} = load {elemTy}, ptr {ptrArg.Value}");
            string opExpr = opId switch
            {
                EilIntrinsicOps.AddAssignWrap => $"add {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.SubAssignWrap => $"sub {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.MulAssignWrap => $"mul {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.DivAssignS => $"sdiv {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.DivAssignU => $"udiv {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.RemAssignS => $"srem {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.RemAssignU => $"urem {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.FAddAssign => $"fadd {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.FSubAssign => $"fsub {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.FMulAssign => $"fmul {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.FDivAssign => $"fdiv {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.FRemAssign => $"frem {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.BitAndAssign => $"and {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.BitOrAssign => $"or {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.BitXorAssign => $"xor {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.ShlAssign => $"shl {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.ShrLAssign => $"lshr {elemTy} {cur}, {rhsArg.Value}",
                EilIntrinsicOps.ShrAAssign => $"ashr {elemTy} {cur}, {rhsArg.Value}",
                _ => throw new InvalidOperationException($"Unhandled compound assign intrinsic op 0x{opId:X}")
            };
            ir.Line($"{res} = {opExpr}");
            ir.Line($"store {elemTy} {res}, ptr {ptrArg.Value}");
            emittedType = LlvmTypeInfo.Void();
            return true;
        }
        // Pure ALU / bitwise / comparisons / conversions
        if (TryEmitAluOrCmp(ir, opId, dstLocal, dstType, args, nextTemp, out emittedType))
            return true;

        emittedType = dstType;

        // Tier-1 OS / runtime primitives
        switch (opId)
        {
            case EilIntrinsicOps.SysExit:
            {
                neededDeclares.Add("declare void @__eisho_rt_exit(i32) noreturn");
                string code = args.Count > 0 ? CoerceToInt(ir, args[0].Value, args[0].Type.LlvmType, "i32", nextTemp) : "0";
                ir.Line($"call void @__eisho_rt_exit(i32 {code})");
                ir.Line("unreachable");
                return true;
            }
            case EilIntrinsicOps.SysTrap:
            {
                neededDeclares.Add("declare void @__eisho_rt_abort() noreturn");
                ir.Line("call void @__eisho_rt_abort()");
                ir.Line("unreachable");
                return true;
            }
            case EilIntrinsicOps.SysWrite:
                return EmitSysReadWrite(ir, isWrite: true, dstLocal, args, nextTemp, context);
            case EilIntrinsicOps.SysRead:
                return EmitSysReadWrite(ir, isWrite: false, dstLocal, args, nextTemp, context);
            case EilIntrinsicOps.SysClose:
                return EmitSysClose(ir, dstLocal, args, nextTemp, context);
            default:
                return false;
        }
    }

    private bool TryEmitAluOrCmp(
        LlvmIrBuilder ir,
        uint opId,
        string? dst,
        LlvmTypeInfo dstType,
        IReadOnlyList<(string Value, LlvmTypeInfo Type)> args,
        Func<string> nextTemp,
        out LlvmTypeInfo emittedType)
    {
        emittedType = dstType;
        if (dst is null)
            return false;

        if (args.Count == 1)
        {
            var a = args[0];
            string? unary = opId switch
            {
                EilIntrinsicOps.NegWrap => $"sub {a.Type.LlvmType} 0, {a.Value}",
                EilIntrinsicOps.FNeg => $"fneg {a.Type.LlvmType} {a.Value}",
                EilIntrinsicOps.BitNot or EilIntrinsicOps.LogicalNot => $"xor {a.Type.LlvmType} {a.Value}, -1",
                EilIntrinsicOps.CastIntS => EmitIntCast(a.Type, dstType, a.Value, signed: true),
                EilIntrinsicOps.CastIntU => EmitIntCast(a.Type, dstType, a.Value, signed: false),
                EilIntrinsicOps.CastFloat => EmitFloatCast(a.Type, dstType, a.Value),
                EilIntrinsicOps.I2F => $"sitofp {a.Type.LlvmType} {a.Value} to {dstType.LlvmType}",
                EilIntrinsicOps.U2F => $"uitofp {a.Type.LlvmType} {a.Value} to {dstType.LlvmType}",
                EilIntrinsicOps.F2I => $"fptosi {a.Type.LlvmType} {a.Value} to {dstType.LlvmType}",
                EilIntrinsicOps.F2U => $"fptoui {a.Type.LlvmType} {a.Value} to {dstType.LlvmType}",
                _ => null
            };
            if (unary is not null)
            {
                ir.Line($"{dst} = {unary}");
                if (opId is EilIntrinsicOps.NegWrap or EilIntrinsicOps.FNeg or EilIntrinsicOps.BitNot or EilIntrinsicOps.LogicalNot ||
                    unary.StartsWith("select i1 true, ", StringComparison.Ordinal))
                    emittedType = a.Type;
                return true;
            }
            return false;
        }

        if (args.Count < 2)
            return false;

        var lhs = args[0];
        var rhs = args[1];
        bool isPtrCmp = opId is EilIntrinsicOps.PtrEq or EilIntrinsicOps.PtrNe
            or EilIntrinsicOps.PtrLt or EilIntrinsicOps.PtrLe
            or EilIntrinsicOps.PtrGt or EilIntrinsicOps.PtrGe or EilIntrinsicOps.RefEq;
        string ty = lhs.Type.LlvmType;
        string lhsVal = lhs.Value;
        string rhsVal = rhs.Value;

        if (!isPtrCmp && !IsFloatOp(opId) && ty == "ptr")
        {
            ty = dstType.LlvmType.StartsWith('i') && dstType.LlvmType != "i1" ? dstType.LlvmType : "i32";
            lhsVal = CoerceToInt(ir, lhs.Value, lhs.Type.LlvmType, ty, nextTemp);
        }
        if (!isPtrCmp && !IsFloatOp(opId) && rhs.Type.LlvmType != ty)
        {
            rhsVal = CoerceToInt(ir, rhs.Value, rhs.Type.LlvmType, ty, nextTemp);
        }
        if (!isPtrCmp && !IsFloatOp(opId) && ty.StartsWith('{'))
        {
            ty = dstType.LlvmType.StartsWith('i') && dstType.LlvmType != "i1" ? dstType.LlvmType : "i64";
            lhsVal = CoerceToInt(ir, lhsVal, lhs.Type.LlvmType, ty, nextTemp);
            rhsVal = CoerceToInt(ir, rhsVal, rhs.Type.LlvmType, ty, nextTemp);
        }

        string? expr = opId switch
        {
            EilIntrinsicOps.AddWrap => $"add {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.SubWrap => $"sub {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.MulWrap => $"mul {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.DivS => $"sdiv {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.DivU => $"udiv {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.RemS => $"srem {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.RemU => $"urem {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FAdd => $"fadd {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FSub => $"fsub {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FMul => $"fmul {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FDiv => $"fdiv {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FRem => $"frem {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.BitAnd or EilIntrinsicOps.LogicalAnd => $"and {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.BitOr or EilIntrinsicOps.LogicalOr => $"or {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.BitXor => $"xor {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.Shl => $"shl {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.ShrL => $"lshr {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.ShrA => $"ashr {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.IEq => $"icmp eq {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.INe => $"icmp ne {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.SLt => $"icmp slt {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.SLe => $"icmp sle {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.SGt => $"icmp sgt {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.SGe => $"icmp sge {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.ULt => $"icmp ult {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.ULe => $"icmp ule {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.UGt => $"icmp ugt {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.UGe => $"icmp uge {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FOEq => $"fcmp oeq {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FONe => $"fcmp one {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FOLt => $"fcmp olt {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FOLe => $"fcmp ole {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FOGt => $"fcmp ogt {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FOGe => $"fcmp oge {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FOrd => $"fcmp ord {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.FUno => $"fcmp uno {ty} {lhsVal}, {rhsVal}",
            EilIntrinsicOps.PtrEq or EilIntrinsicOps.RefEq => $"icmp eq ptr {lhs.Value}, {rhs.Value}",
            EilIntrinsicOps.PtrNe => $"icmp ne ptr {lhs.Value}, {rhs.Value}",
            EilIntrinsicOps.PtrLt => $"icmp ult ptr {lhs.Value}, {rhs.Value}",
            EilIntrinsicOps.PtrLe => $"icmp ule ptr {lhs.Value}, {rhs.Value}",
            EilIntrinsicOps.PtrGt => $"icmp ugt ptr {lhs.Value}, {rhs.Value}",
            EilIntrinsicOps.PtrGe => $"icmp uge ptr {lhs.Value}, {rhs.Value}",
            _ => null
        };
        if (expr is not null)
        {
            ir.Line($"{dst} = {expr}");
            if (expr.StartsWith("icmp ", StringComparison.Ordinal) || expr.StartsWith("fcmp ", StringComparison.Ordinal))
                emittedType = new LlvmTypeInfo("i1", 1, 1);
            else if (!isPtrCmp && ty.StartsWith('i'))
                emittedType = new LlvmTypeInfo(ty, int.Parse(ty[1..]) / 8, Math.Max(1, int.Parse(ty[1..]) / 8));
            return true;
        }
        return false;
    }

    private bool EmitSysReadWrite(
        LlvmIrBuilder ir,
        bool isWrite,
        string? dstLocal,
        IReadOnlyList<(string Value, LlvmTypeInfo Type)> args,
        Func<string> nextTemp,
        string context)
    {
        if (args.Count < 3)
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.UnsupportedSyscall,
                DiagnosticSeverity.Error,
                $"Sys.{(isWrite ? "Write" : "Read")} expects at least 3 arguments (handle, buf, len[, outCount]).",
                context));
            return false;
        }

        string resTmp = nextTemp();
        if (sysMode == SysMode.Libc)
        {
            string fn = isWrite ? "write" : "read";
            neededDeclares.Add($"declare {target.SizeIntType} @{fn}(i32, ptr, {target.SizeIntType})");
            string fd = CoerceToInt(ir, args[0].Value, args[0].Type.LlvmType, "i32", nextTemp);
            string len = CoerceToInt(ir, args[2].Value, args[2].Type.LlvmType, target.SizeIntType, nextTemp);
            ir.Line($"{resTmp} = call {target.SizeIntType} @{fn}(i32 {fd}, ptr {args[1].Value}, {target.SizeIntType} {len})");
        }
        else if (sysMode == SysMode.Syscall && target.Os == TargetOs.Linux && target.Arch == TargetArch.X86_64)
        {
            long sysNr = isWrite ? 1 : 0;
            string fd = CoerceToInt(ir, args[0].Value, args[0].Type.LlvmType, "i64", nextTemp);
            string len = CoerceToInt(ir, args[2].Value, args[2].Type.LlvmType, "i64", nextTemp);
            ir.Line($"{resTmp} = call i64 asm sideeffect \"syscall\", \"={{rax}},{{rax}},{{rdi}},{{rsi}},{{rdx}},~{{rcx}},~{{r11}},~{{memory}}\"(i64 {sysNr}, i64 {fd}, ptr {args[1].Value}, i64 {len})");
        }
        else if (sysMode == SysMode.Syscall && target.Os == TargetOs.Linux && target.Arch == TargetArch.AArch64)
        {
            long sysNr = isWrite ? 64 : 63;
            string fd = CoerceToInt(ir, args[0].Value, args[0].Type.LlvmType, "i64", nextTemp);
            string len = CoerceToInt(ir, args[2].Value, args[2].Type.LlvmType, "i64", nextTemp);
            ir.Line($"{resTmp} = call i64 asm sideeffect \"svc #0\", \"={{x0}},{{x8}},{{x0}},{{x1}},{{x2}},~{{memory}}\"(i64 {sysNr}, i64 {fd}, ptr {args[1].Value}, i64 {len})");
        }
        else
        {
            diagnostics.Add(new Eil2LlvmIrDiagnostic(
                DiagnosticCodes.UnsupportedSyscall,
                DiagnosticSeverity.Error,
                $"Sys.{(isWrite ? "Write" : "Read")} is not yet supported for target '{target.Triple}' with --sys-mode={sysMode}.",
                context));
            return false;
        }

        // Optional 4th parameter: outWritten / outRead pointer.
        if (args.Count >= 4)
        {
            string okCond = nextTemp();
            string isNonNull = nextTemp();
            string storeCond = nextTemp();
            string zeroOrN = nextTemp();
            ir.Line($"{okCond} = icmp sge {target.SizeIntType} {resTmp}, 0");
            ir.Line($"{isNonNull} = icmp ne ptr {args[3].Value}, null");
            ir.Line($"{storeCond} = and i1 {okCond}, {isNonNull}");
            ir.Line($"{zeroOrN} = select i1 {storeCond}, {target.SizeIntType} {resTmp}, {target.SizeIntType} 0");
            string writtenOk = nextTemp();
            string thenLbl = $"sys_store_{writtenOk.TrimStart('%')}";
            string endLbl = $"sys_done_{writtenOk.TrimStart('%')}";
            ir.Line($"br i1 {storeCond}, label %{thenLbl}, label %{endLbl}");
            ir.Label(thenLbl);
            ir.Line($"store {target.SizeIntType} {zeroOrN}, ptr {args[3].Value}");
            ir.Line($"br label %{endLbl}");
            ir.Label(endLbl);
        }

        if (dstLocal is not null)
        {
            // Returns SysError: 0 (Ok) on >= 0, 14 (IoError) on failure (full errno mapping lives in Std.Runtime.Platform).
            string ok = nextTemp();
            ir.Line($"{ok} = icmp sge {target.SizeIntType} {resTmp}, 0");
            ir.Line($"{dstLocal} = select i1 {ok}, i32 0, i32 14");
        }
        return true;
    }

    private bool EmitSysClose(
        LlvmIrBuilder ir,
        string? dstLocal,
        IReadOnlyList<(string Value, LlvmTypeInfo Type)> args,
        Func<string> nextTemp,
        string context)
    {
        if (args.Count < 1)
            return false;

        string resTmp = nextTemp();
        if (sysMode == SysMode.Libc)
        {
            neededDeclares.Add("declare i32 @close(i32)");
            string fd = CoerceToInt(ir, args[0].Value, args[0].Type.LlvmType, "i32", nextTemp);
            ir.Line($"{resTmp} = call i32 @close(i32 {fd})");
            if (dstLocal is not null)
            {
                string ok = nextTemp();
                ir.Line($"{ok} = icmp eq i32 {resTmp}, 0");
                ir.Line($"{dstLocal} = select i1 {ok}, i32 0, i32 14");
            }
            return true;
        }

        if (sysMode == SysMode.Syscall && target.Os == TargetOs.Linux && target.Arch is TargetArch.X86_64 or TargetArch.AArch64)
        {
            string fd = CoerceToInt(ir, args[0].Value, args[0].Type.LlvmType, "i64", nextTemp);
            if (target.Arch == TargetArch.X86_64)
                ir.Line($"{resTmp} = call i64 asm sideeffect \"syscall\", \"={{rax}},{{rax}},{{rdi}},~{{rcx}},~{{r11}},~{{memory}}\"(i64 3, i64 {fd})");
            else
                ir.Line($"{resTmp} = call i64 asm sideeffect \"svc #0\", \"={{x0}},{{x8}},{{x0}},~{{memory}}\"(i64 57, i64 {fd})");
            if (dstLocal is not null)
            {
                string ok = nextTemp();
                ir.Line($"{ok} = icmp eq i64 {resTmp}, 0");
                ir.Line($"{dstLocal} = select i1 {ok}, i32 0, i32 14");
            }
            return true;
        }

        diagnostics.Add(new Eil2LlvmIrDiagnostic(
            DiagnosticCodes.UnsupportedSyscall,
            DiagnosticSeverity.Error,
            $"Sys.Close is not yet supported for target '{target.Triple}' with --sys-mode={sysMode}.",
            context));
        return false;
    }

    private static string EmitIntCast(LlvmTypeInfo src, LlvmTypeInfo dst, string val, bool signed)
    {
        if (src.LlvmType == dst.LlvmType)
            return src.LlvmType.StartsWith('i') ? $"add {dst.LlvmType} {val}, 0" : $"select i1 true, {src.LlvmType} {val}, {src.LlvmType} {val}";
        if (!src.LlvmType.StartsWith('i') || !dst.LlvmType.StartsWith('i'))
        {
            if (src.IsSlice && dst.IsPointerLike)
                return $"extractvalue {src.LlvmType} {val}, 0";
            if (src.IsPointerLike && dst.LlvmType.StartsWith('i'))
                return $"ptrtoint ptr {val} to {dst.LlvmType}";
            if (src.LlvmType.StartsWith('i') && dst.IsPointerLike)
                return $"inttoptr {src.LlvmType} {val} to ptr";
            return $"select i1 true, {src.LlvmType} {val}, {src.LlvmType} {val}";
        }
        if (dst.Size > src.Size) return signed ? $"sext {src.LlvmType} {val} to {dst.LlvmType}" : $"zext {src.LlvmType} {val} to {dst.LlvmType}";
        return $"trunc {src.LlvmType} {val} to {dst.LlvmType}";
    }

    private static string EmitFloatCast(LlvmTypeInfo src, LlvmTypeInfo dst, string val)
    {
        if (src.LlvmType == dst.LlvmType)
            return src.IsFloat ? $"fadd {dst.LlvmType} {val}, 0.0" : $"select i1 true, {dst.LlvmType} {val}, {dst.LlvmType} {val}";
        return dst.Size > src.Size
            ? $"fpext {src.LlvmType} {val} to {dst.LlvmType}"
            : $"fptrunc {src.LlvmType} {val} to {dst.LlvmType}";
    }

    internal static bool IsCompoundAssignOp(uint opId) => opId is
        EilIntrinsicOps.AddAssignWrap or EilIntrinsicOps.SubAssignWrap or EilIntrinsicOps.MulAssignWrap
        or EilIntrinsicOps.DivAssignS or EilIntrinsicOps.DivAssignU
        or EilIntrinsicOps.RemAssignS or EilIntrinsicOps.RemAssignU
        or EilIntrinsicOps.FAddAssign or EilIntrinsicOps.FSubAssign or EilIntrinsicOps.FMulAssign
        or EilIntrinsicOps.FDivAssign or EilIntrinsicOps.FRemAssign
        or EilIntrinsicOps.BitAndAssign or EilIntrinsicOps.BitOrAssign or EilIntrinsicOps.BitXorAssign
        or EilIntrinsicOps.ShlAssign or EilIntrinsicOps.ShrLAssign or EilIntrinsicOps.ShrAAssign;

    internal static bool IsFloatOp(uint opId) => opId is
        EilIntrinsicOps.FAdd or EilIntrinsicOps.FSub or EilIntrinsicOps.FMul or EilIntrinsicOps.FDiv or EilIntrinsicOps.FRem
        or EilIntrinsicOps.FOEq or EilIntrinsicOps.FONe or EilIntrinsicOps.FOLt or EilIntrinsicOps.FOLe
        or EilIntrinsicOps.FOGt or EilIntrinsicOps.FOGe or EilIntrinsicOps.FOrd or EilIntrinsicOps.FUno;

    internal static bool IsBinaryNumericOp(uint opId) => opId is
        EilIntrinsicOps.AddWrap or EilIntrinsicOps.SubWrap or EilIntrinsicOps.MulWrap
        or EilIntrinsicOps.DivS or EilIntrinsicOps.DivU or EilIntrinsicOps.RemS or EilIntrinsicOps.RemU
        or EilIntrinsicOps.FAdd or EilIntrinsicOps.FSub or EilIntrinsicOps.FMul or EilIntrinsicOps.FDiv or EilIntrinsicOps.FRem
        or EilIntrinsicOps.BitAnd or EilIntrinsicOps.LogicalAnd or EilIntrinsicOps.BitOr or EilIntrinsicOps.LogicalOr or EilIntrinsicOps.BitXor
        or EilIntrinsicOps.Shl or EilIntrinsicOps.ShrL or EilIntrinsicOps.ShrA
        or EilIntrinsicOps.IEq or EilIntrinsicOps.INe
        or EilIntrinsicOps.SLt or EilIntrinsicOps.SLe or EilIntrinsicOps.SGt or EilIntrinsicOps.SGe
        or EilIntrinsicOps.ULt or EilIntrinsicOps.ULe or EilIntrinsicOps.UGt or EilIntrinsicOps.UGe
        or EilIntrinsicOps.FOEq or EilIntrinsicOps.FONe or EilIntrinsicOps.FOLt or EilIntrinsicOps.FOLe
        or EilIntrinsicOps.FOGt or EilIntrinsicOps.FOGe or EilIntrinsicOps.FOrd or EilIntrinsicOps.FUno;

    private static string CoerceToInt(LlvmIrBuilder ir, string value, string fromType, string toType, Func<string> nextTemp)
    {
        if (fromType == toType)
            return value;
        if (fromType == "ptr")
        {
            string tmp = nextTemp();
            ir.Line($"{tmp} = ptrtoint ptr {value} to {toType}");
            return tmp;
        }
        if (fromType.StartsWith('{') && fromType.EndsWith('}') && toType.StartsWith('i'))
        {
            string inner = fromType[1..^1].Trim();
            int comma = inner.IndexOf(',');
            string firstTy = (comma >= 0 ? inner[..comma] : inner).Trim();
            string p = nextTemp();
            ir.Line($"{p} = extractvalue {fromType} {value}, 0");
            if (firstTy == "ptr")
            {
                string tmp = nextTemp();
                ir.Line($"{tmp} = ptrtoint ptr {p} to {toType}");
                return tmp;
            }
            return CoerceInt(ir, p, firstTy, toType, nextTemp);
        }
        return CoerceInt(ir, value, fromType, toType, nextTemp);
    }

    private static string CoerceInt(LlvmIrBuilder ir, string value, string fromType, string toType, Func<string> nextTemp)
    {
        if (fromType == toType)
            return value;
        if (!fromType.StartsWith('i') || !toType.StartsWith('i'))
            return value;
        int fromBits = int.Parse(fromType[1..]);
        int toBits = int.Parse(toType[1..]);
        string tmp = nextTemp();
        ir.Line(toBits > fromBits
            ? $"{tmp} = zext {fromType} {value} to {toType}"
            : $"{tmp} = trunc {fromType} {value} to {toType}");
        return tmp;
    }
}

