using System;
using System.Text;

namespace EishoCodec.IL;

/// <summary>
/// Formats decoded EIL function bodies into 1:1 human-readable text using <c>module::Namespace::Type</c>
/// (or raw <c>Table#N</c> tokens when <paramref name="rawTokens"/> is <c>true</c>),
/// <c>var $N</c>, <c>@N:</c> blocks, and explicit <c>deref_ref</c> / <c>deref_ptr</c>.
/// </summary>
public static class EilTextFormatter
{
    public static string FormatBody(
        EilBody body,
        string funcDisplayName,
        Func<MetaToken, string>? tokenResolver = null,
        Func<uint, string>? userStringResolver = null,
        bool rawTokens = false)
    {
        var sb = new StringBuilder();
        string Tok(MetaToken t) => rawTokens || tokenResolver is null ? t.ToNamedString() : tokenResolver(t);
        string UStr(uint off) => userStringResolver is null ? $"ustr#{off}" : $"\"{Escape(userStringResolver(off))}\"";

        bool isOpen = body.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric);
        sb.Append(isOpen ? "func open " : "func ");
        sb.Append(funcDisplayName);
        sb.Append(" (");
        for (int p = 0; p < body.Header.ParamCount; p++)
        {
            if (p > 0) sb.Append(", ");
            sb.Append($"${p}");
        }
        sb.Append(')');
        if (body.Header.Flags != EilBodyFlags.None)
            sb.Append($" flags [{body.Header.Flags}]");
        sb.AppendLine(" {");

        for (int v = body.Header.ParamCount; v < body.Header.VarCount; v++)
            sb.AppendLine($"    var ${v}");

        foreach (var blk in body.Blocks)
        {
            sb.AppendLine();
            sb.AppendLine($"@{blk.Index}:");
            foreach (var inst in blk.Instructions)
                sb.AppendLine("    " + FormatInst(inst, Tok, UStr));
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string FormatInst(EilInstruction inst, Func<MetaToken, string> tok, Func<uint, string> ustr)
    {
        string mn = EilOpCodeInfo.GetMnemonic(inst.OpCode);
        return inst.OpCode switch
        {
            EilOpCode.Nop or EilOpCode.Unreachable or EilOpCode.DebugBreak or EilOpCode.HintGcSafe or EilOpCode.Rethrow or EilOpCode.Resume => mn,
            EilOpCode.Trap => $"{mn} {(EilTrapReason)inst.Flags}",
            EilOpCode.HintBranch or EilOpCode.HintInline or EilOpCode.MemFence => $"{mn} {inst.Flags}",
            EilOpCode.DebugLoc => $"{mn} file#{inst.DebugFileRow}, {inst.DebugLine}:{inst.DebugCol}",
            EilOpCode.Assume or EilOpCode.Ret or EilOpCode.Throw => $"{mn} {FormatOp(inst.Operands[0], tok, ustr)}",
            EilOpCode.AssertInit or EilOpCode.Drop or EilOpCode.DropAuto => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr)}",
            EilOpCode.VarLive or EilOpCode.VarDead or EilOpCode.BorrowEnd or EilOpCode.GcUnpin => $"{mn} ${inst.VarIndex}",
            EilOpCode.DropCond => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr)}, ${inst.VarIndex}",
            EilOpCode.DropFlagSet => $"{mn} ${inst.VarIndex}, {inst.Flags}",
            EilOpCode.AssignInit or EilOpCode.Assign => $"{mn} {FormatPlace(inst.Dst, tok, ustr)}, {FormatOp(inst.Operands[0], tok, ustr)}",
            EilOpCode.AssignRaw => $"{mn} {FormatPlace(inst.Dst, tok, ustr)}, {FormatOp(inst.Operands[0], tok, ustr)}, {inst.Flags}",
            EilOpCode.BorrowShared or EilOpCode.BorrowMut or EilOpCode.Reborrow or EilOpCode.AddrOf
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatPlace(inst.TargetPlace, tok, ustr)}, {inst.Flags}",
            EilOpCode.Br => $"{mn} @{inst.TargetBb}",
            EilOpCode.BrIf => $"{mn} {FormatOp(inst.Operands[0], tok, ustr)}, @{inst.TargetBb}, @{inst.ElseBb}",
            EilOpCode.Switch => FormatSwitch(inst, tok, ustr),
            EilOpCode.Select => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {FormatOp(inst.Operands[1], tok, ustr)}, {FormatOp(inst.Operands[2], tok, ustr)}",
            EilOpCode.Call or EilOpCode.CallExtern => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {tok(inst.Token)} ({FormatOps(inst.Operands, tok, ustr)})",
            EilOpCode.CallVirt => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {tok(inst.Token)}, {inst.Slot} ({FormatOps(inst.Operands, tok, ustr)})",
            EilOpCode.CallDyn => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {tok(inst.Token)}, {inst.Slot} ({FormatOps(inst.Operands[1..], tok, ustr)})",
            EilOpCode.CallIndirect => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {tok(inst.Token)} ({FormatOps(inst.Operands[1..], tok, ustr)})",
            EilOpCode.TailCall => $"{mn} {tok(inst.Token)} ({FormatOps(inst.Operands, tok, ustr)})",
            EilOpCode.AggStruct or EilOpCode.AggTuple or EilOpCode.AggArray or EilOpCode.AggVariant or EilOpCode.PackMake
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {tok(inst.Token)} ({FormatOps(inst.Operands, tok, ustr)})",
            EilOpCode.AggArrayRepeat or EilOpCode.AggSlice
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {tok(inst.Token)}, {FormatOp(inst.Operands[0], tok, ustr)}, {FormatOp(inst.Operands[1], tok, ustr)}",
            EilOpCode.AggUntagged or EilOpCode.AllocStack or EilOpCode.AllocGcArray
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {tok(inst.Token)}, {FormatOp(inst.Operands[0], tok, ustr)}",
            EilOpCode.PackLen or EilOpCode.PackExpand
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}",
            EilOpCode.MemCopy or EilOpCode.MemMove
                => $"{mn} {FormatOp(inst.Operands[0], tok, ustr)}, {FormatOp(inst.Operands[1], tok, ustr)}, {FormatOp(inst.Operands[2], tok, ustr)}, {inst.Flags}",
            EilOpCode.MemFill
                => $"{mn} {FormatOp(inst.Operands[0], tok, ustr)}, {FormatOp(inst.Operands[1], tok, ustr)}, {FormatOp(inst.Operands[2], tok, ustr)}",
            EilOpCode.AtomicLoadStore
                => (inst.Flags & 0x01) == 0
                    ? $"{FormatPlace(inst.Dst, tok, ustr)} = atomic.load {(EilMemoryOrder)(inst.Flags >> 1)}, {FormatOp(inst.Operands[0], tok, ustr)}"
                    : $"atomic.store {(EilMemoryOrder)(inst.Flags >> 1)}, {FormatOp(inst.Operands[0], tok, ustr)}, {FormatOp(inst.Operands[1], tok, ustr)}",
            EilOpCode.AtomicRmwCas
                => $"{FormatPlace(inst.Dst, tok, ustr)} = atomic.{(EilAtomicOp)(inst.Flags & 0x0F)} {(EilMemoryOrder)(inst.Flags >> 4)}, {FormatOps(inst.Operands, tok, ustr)}",
            EilOpCode.AggClosure => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {tok(inst.Token)}, {tok(inst.SecondaryToken)} ({FormatOps(inst.Operands, tok, ustr)})",
            EilOpCode.AggFnPtr or EilOpCode.AllocGcObj or EilOpCode.CatchVal or EilOpCode.TypeSizeOf or EilOpCode.TypeAlignOf or EilOpCode.TypeStrideOf or EilOpCode.TypeOffsetOf or EilOpCode.TypeToken or EilOpCode.FuncToken or EilOpCode.FieldToken or EilOpCode.ConstEval or EilOpCode.InstMethodSpec
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {tok(inst.Token)}",
            EilOpCode.TypeTraitQuery => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {(EilTraitQuery)inst.Flags}, {tok(inst.Token)}",
            EilOpCode.DynMake => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {tok(inst.Token)}, {tok(inst.SecondaryToken)}",
            EilOpCode.GcWriteBarrier => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr)}, {FormatOp(inst.Operands[0], tok, ustr)}",
            EilOpCode.AggDiscriminant => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatPlace(inst.TargetPlace, tok, ustr)}",
            EilOpCode.AggDiscriminantSet => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr)}, {tok(inst.Token)}",
            EilOpCode.PtrOffset or EilOpCode.PtrDiff => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {FormatOp(inst.Operands[1], tok, ustr)}, {tok(inst.Token)}",
            EilOpCode.CastBit or EilOpCode.CastPtr or EilOpCode.CastUpcast or EilOpCode.CastIsType or EilOpCode.OptSome or EilOpCode.GcBox or EilOpCode.GcUnbox
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {tok(inst.Token)}",
            EilOpCode.CastPtrInt or EilOpCode.CastDowncast
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {tok(inst.Token)}, {inst.Flags}",
            EilOpCode.CmpIsNull or EilOpCode.DynData or EilOpCode.DynVTable or EilOpCode.OptIsSome or EilOpCode.AggSlicePtr or EilOpCode.AggSliceLen or EilOpCode.GcPin
                => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}",
            EilOpCode.OptUnwrap => $"{FormatPlace(inst.Dst, tok, ustr)} = {mn} {FormatOp(inst.Operands[0], tok, ustr)}, {inst.Flags}",
            _ => mn
        };
    }

    private static string FormatSwitch(EilInstruction inst, Func<MetaToken, string> tok, Func<uint, string> ustr)
    {
        var sb = new StringBuilder();
        sb.Append($"switch {FormatOp(inst.Operands[0], tok, ustr)}, @{inst.TargetBb}, [");
        for (int i = 0; i < inst.SwitchCases.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append($"{inst.SwitchCases[i].CaseVal} => @{inst.SwitchCases[i].TargetBb}");
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string FormatOps(EilOperand[] ops, Func<MetaToken, string> tok, Func<uint, string> ustr)
    {
        if (ops.Length == 0) return string.Empty;
        var parts = new string[ops.Length];
        for (int i = 0; i < ops.Length; i++)
            parts[i] = FormatOp(ops[i], tok, ustr);
        return string.Join(", ", parts);
    }

    private static string FormatOp(EilOperand op, Func<MetaToken, string> tok, Func<uint, string> ustr) => op.Kind switch
    {
        EilOperandKind.Copy => $"copy {FormatPlace(op.Place, tok, ustr)}",
        EilOperandKind.Move => $"move {FormatPlace(op.Place, tok, ustr)}",
        EilOperandKind.CopyOrMove => $"copy_or_move {FormatPlace(op.Place, tok, ustr)}",
        EilOperandKind.Read => $"read {FormatPlace(op.Place, tok, ustr)}, {op.ReadFlags}",
        EilOperandKind.Const => FormatConst(op.Const, tok, ustr),
        _ => "?"
    };

    private static string FormatConst(EilConst c, Func<MetaToken, string> tok, Func<uint, string> ustr) => c.Kind switch
    {
        EilConstKind.Int => $"const.int {tok(c.TypeToken)}, {c.IntValue}",
        EilConstKind.Float => $"const.float {tok(c.TypeToken)}, {c.FloatValue}",
        EilConstKind.Str => $"const.str {tok(c.TypeToken)}, {ustr(c.UserStringOffset)}",
        EilConstKind.Null => $"const.null {tok(c.TypeToken)}",
        EilConstKind.Def => $"const.def {tok(c.ConstToken)}",
        EilConstKind.Init => $"const.init {c.InitKind}, {tok(c.TypeToken)}, Blob#{c.BlobOffset}",
        EilConstKind.Param => $"const.param {tok(c.TypeToken)}, {c.GenericParamIndex}",
        _ => "const.?"
    };

    private static string FormatPlace(EilPlace place, Func<MetaToken, string> tok, Func<uint, string> ustr)
    {
        string s = place.RootKind == EilPlaceRootKind.Var ? $"${place.VarIndex}" : tok(place.GlobalToken);
        var projs = place.Projections ?? [];
        for (int i = 0; i < projs.Length; i++)
        {
            ref readonly var p = ref projs[i];
            s = p.Kind switch
            {
                EilPlaceProjKind.Field or EilPlaceProjKind.FieldSpec => $"{s}.{tok(p.Token)}",
                EilPlaceProjKind.DerefRef => $"deref_ref({s})",
                EilPlaceProjKind.DerefPtr => $"deref_ptr({s})",
                EilPlaceProjKind.Variant => $"{s}.variant({tok(p.Token)}, {p.Flags})",
                EilPlaceProjKind.TupleElem => $"{s}.tuple({p.Index})",
                EilPlaceProjKind.Index => $"{s}[{FormatOp(p.IndexOperand!, tok, ustr)}]",
                EilPlaceProjKind.PackElem => $"{s}.pack({FormatOp(p.IndexOperand!, tok, ustr)})",
                EilPlaceProjKind.Slice => $"{s}[{FormatOp(p.IndexOperand!, tok, ustr)}..{FormatOp(p.LenOperand!, tok, ustr)}]",
                EilPlaceProjKind.DynData => $"dyn_data({s}, {tok(p.Token)})",
                _ => s
            };
        }
        return s;
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
}
