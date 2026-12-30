using System;
using System.Collections.Generic;
using System.Text;
using EishoCodec.Heaps;

namespace EishoCodec.IL;

/// <summary>Encodes and decodes per-body declared local variable name lists stored in <c>LocalScopeRow.NamesBlob</c>.</summary>
public static class EilLocalNamesCodec
{
    public static byte[] Encode(IReadOnlyList<uint> nameStrOffsets)
    {
        var buf = new List<byte>(nameStrOffsets.Count * 4 + 4);
        VarInt.WriteUInt32(buf, (uint)nameStrOffsets.Count);
        for (int i = 0; i < nameStrOffsets.Count; i++)
            VarInt.WriteUInt32(buf, nameStrOffsets[i]);
        return [.. buf];
    }

    public static uint[] Decode(ReadOnlySpan<byte> blob)
    {
        if (blob.IsEmpty)
            return [];
        int pos = 0;
        uint count = VarInt.ReadUInt32(blob, ref pos);
        var result = new uint[count];
        for (int i = 0; i < result.Length && pos < blob.Length; i++)
            result[i] = VarInt.ReadUInt32(blob, ref pos);
        return result;
    }
}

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
        bool rawTokens = false,
        IReadOnlyList<string?>? varNames = null,
        IReadOnlyList<string?>? varTypes = null,
        string? returnType = null)
    {
        var sb = new StringBuilder();
        ushort namedEnd = body.Header.NamedVarCount;
        string[]? resolvedNames = null;
        if (varNames is { Count: > 0 })
        {
            resolvedNames = new string[namedEnd];
            var used = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < namedEnd; i++)
            {
                string? raw = i < varNames.Count ? varNames[i] : null;
                if (string.IsNullOrWhiteSpace(raw))
                {
                    resolvedNames[i] = $"${i}";
                }
                else if (used.TryGetValue(raw, out int count))
                {
                    used[raw] = count + 1;
                    resolvedNames[i] = $"${raw}_{count + 1}";
                }
                else
                {
                    used[raw] = 1;
                    resolvedNames[i] = $"${raw}";
                }
            }
        }
        string SlotName(uint idx) => idx < namedEnd
            ? (resolvedNames is not null ? resolvedNames[idx] : $"${idx}")
            : $"%{idx - namedEnd}";
        string? SlotType(int idx) => varTypes is not null && idx < varTypes.Count ? varTypes[idx] : null;
        string Tok(MetaToken t) => rawTokens || tokenResolver is null ? t.ToNamedString() : tokenResolver(t);
        string UStr(uint off) => userStringResolver is null ? $"ustr#{off}" : $"\"{Escape(userStringResolver(off))}\"";

        bool isOpen = body.Header.Flags.HasFlag(EilBodyFlags.IsOpenGeneric);
        sb.Append(isOpen ? "func open " : "func ");
        sb.Append(funcDisplayName);
        sb.Append(" (");
        for (int p = 0; p < body.Header.ParamCount; p++)
        {
            if (p > 0) sb.Append(", ");
            sb.Append(SlotName((uint)p));
            if (SlotType(p) is { Length: > 0 } pTy)
                sb.Append($": {pTy}");
        }
        sb.Append(')');
        if (body.Header.Flags != EilBodyFlags.None)
            sb.Append($" flags [{body.Header.Flags}]");
        if (!string.IsNullOrWhiteSpace(returnType))
            sb.Append($" -> {returnType}");
        sb.AppendLine(" {");

        for (int v = body.Header.ParamCount; v < namedEnd; v++)
        {
            sb.Append($"    var {SlotName((uint)v)}");
            if (SlotType(v) is { Length: > 0 } lTy)
                sb.Append($": {lTy}");
            sb.AppendLine();
        }

        foreach (var blk in body.Blocks)
        {
            sb.AppendLine();
            sb.AppendLine($"@{blk.Index}:");
            foreach (var inst in blk.Instructions)
                sb.AppendLine("    " + FormatInst(inst, Tok, UStr, SlotName));
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string FormatInst(EilInstruction inst, Func<MetaToken, string> tok, Func<uint, string> ustr, Func<uint, string> slot)
    {
        string mn = EilOpCodeInfo.GetMnemonic(inst.OpCode);
        return inst.OpCode switch
        {
            EilOpCode.Nop or EilOpCode.Unreachable or EilOpCode.DebugBreak or EilOpCode.HintGcSafe or EilOpCode.Rethrow or EilOpCode.Resume => mn,
            EilOpCode.Trap => $"{mn} {(EilTrapReason)inst.Flags}",
            EilOpCode.HintBranch or EilOpCode.HintInline or EilOpCode.MemFence => $"{mn} {inst.Flags}",
            EilOpCode.DebugLoc => $"{mn} file#{inst.DebugFileRow}, {inst.DebugLine}:{inst.DebugCol}",
            EilOpCode.Assume or EilOpCode.Ret or EilOpCode.Throw => $"{mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}",
            EilOpCode.AssertInit or EilOpCode.Drop or EilOpCode.DropAuto => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr, slot)}",
            EilOpCode.VarLive or EilOpCode.VarDead or EilOpCode.BorrowEnd or EilOpCode.GcUnpin => $"{mn} {slot(inst.VarIndex)}",
            EilOpCode.DropCond => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr, slot)}, {slot(inst.VarIndex)}",
            EilOpCode.DropFlagSet => $"{mn} {slot(inst.VarIndex)}, {inst.Flags}",
            EilOpCode.AssignInit or EilOpCode.Assign => $"{mn} {FormatPlace(inst.Dst, tok, ustr, slot)}, {FormatOp(inst.Operands[0], tok, ustr, slot)}",
            EilOpCode.AssignRaw => $"{mn} {FormatPlace(inst.Dst, tok, ustr, slot)}, {FormatOp(inst.Operands[0], tok, ustr, slot)}, {inst.Flags}",
            EilOpCode.BorrowShared or EilOpCode.BorrowMut or EilOpCode.Reborrow or EilOpCode.AddrOf
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatPlace(inst.TargetPlace, tok, ustr, slot)}, {inst.Flags}",
            EilOpCode.Br => $"{mn} @{inst.TargetBb}",
            EilOpCode.BrIf => $"{mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, @{inst.TargetBb}, @{inst.ElseBb}",
            EilOpCode.Switch => FormatSwitch(inst, tok, ustr, slot),
            EilOpCode.Select => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {FormatOp(inst.Operands[1], tok, ustr, slot)}, {FormatOp(inst.Operands[2], tok, ustr, slot)}",
            EilOpCode.Call or EilOpCode.CallExtern => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)} ({FormatOps(inst.Operands, tok, ustr, slot)})",
            EilOpCode.CallVirt => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)}, {inst.Slot} ({FormatOps(inst.Operands, tok, ustr, slot)})",
            EilOpCode.CallDyn => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {tok(inst.Token)}, {inst.Slot} ({FormatOps(inst.Operands[1..], tok, ustr, slot)})",
            EilOpCode.CallIndirect => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {tok(inst.Token)} ({FormatOps(inst.Operands[1..], tok, ustr, slot)})",
            EilOpCode.TailCall => $"{mn} {tok(inst.Token)} ({FormatOps(inst.Operands, tok, ustr, slot)})",
            EilOpCode.AggStruct or EilOpCode.AggTuple or EilOpCode.AggArray or EilOpCode.AggVariant or EilOpCode.PackMake
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)} ({FormatOps(inst.Operands, tok, ustr, slot)})",
            EilOpCode.AggArrayRepeat or EilOpCode.AggSlice
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)}, {FormatOp(inst.Operands[0], tok, ustr, slot)}, {FormatOp(inst.Operands[1], tok, ustr, slot)}",
            EilOpCode.AggArrayWith
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)} fill({FormatOp(inst.Operands[0], tok, ustr, slot)}), count({FormatOp(inst.Operands[1], tok, ustr, slot)}) [{FormatOps(inst.Operands[2..], tok, ustr, slot)}]",
            EilOpCode.AggUntagged or EilOpCode.AllocStack or EilOpCode.AllocGcArray
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)}, {FormatOp(inst.Operands[0], tok, ustr, slot)}",
            EilOpCode.PackLen or EilOpCode.PackExpand
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}",
            EilOpCode.MemCopy or EilOpCode.MemMove
                => $"{mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {FormatOp(inst.Operands[1], tok, ustr, slot)}, {FormatOp(inst.Operands[2], tok, ustr, slot)}, {inst.Flags}",
            EilOpCode.MemFill
                => $"{mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {FormatOp(inst.Operands[1], tok, ustr, slot)}, {FormatOp(inst.Operands[2], tok, ustr, slot)}",
            EilOpCode.AtomicLoadStore
                => (inst.Flags & 0x01) == 0
                    ? $"{FormatPlace(inst.Dst, tok, ustr, slot)} = atomic.load {(EilMemoryOrder)(inst.Flags >> 1)}, {FormatOp(inst.Operands[0], tok, ustr, slot)}"
                    : $"atomic.store {(EilMemoryOrder)(inst.Flags >> 1)}, {FormatOp(inst.Operands[0], tok, ustr, slot)}, {FormatOp(inst.Operands[1], tok, ustr, slot)}",
            EilOpCode.AtomicRmwCas
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = atomic.{(EilAtomicOp)(inst.Flags & 0x0F)} {(EilMemoryOrder)(inst.Flags >> 4)}, {FormatOps(inst.Operands, tok, ustr, slot)}",
            EilOpCode.AggClosure => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)}, {tok(inst.SecondaryToken)} ({FormatOps(inst.Operands, tok, ustr, slot)})",
            EilOpCode.AggFnPtr or EilOpCode.AllocGcObj or EilOpCode.CatchVal or EilOpCode.TypeSizeOf or EilOpCode.TypeAlignOf or EilOpCode.TypeStrideOf or EilOpCode.TypeOffsetOf or EilOpCode.TypeToken or EilOpCode.FuncToken or EilOpCode.FieldToken or EilOpCode.ConstEval or EilOpCode.InstMethodSpec
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {tok(inst.Token)}",
            EilOpCode.TypeTraitQuery => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {(EilTraitQuery)inst.Flags}, {tok(inst.Token)}",
            EilOpCode.TargetDefined => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {ustr(inst.UserStringOffset)}",
            EilOpCode.DynMake => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {tok(inst.Token)}, {tok(inst.SecondaryToken)}",
            EilOpCode.GcWriteBarrier => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr, slot)}, {FormatOp(inst.Operands[0], tok, ustr, slot)}",
            EilOpCode.AggDiscriminant => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatPlace(inst.TargetPlace, tok, ustr, slot)}",
            EilOpCode.AggDiscriminantSet => $"{mn} {FormatPlace(inst.TargetPlace, tok, ustr, slot)}, {tok(inst.Token)}",
            EilOpCode.PtrOffset or EilOpCode.PtrDiff => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {FormatOp(inst.Operands[1], tok, ustr, slot)}, {tok(inst.Token)}",
            EilOpCode.CastBit or EilOpCode.CastPtr or EilOpCode.CastUpcast or EilOpCode.CastIsType or EilOpCode.OptSome or EilOpCode.GcBox or EilOpCode.GcUnbox
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {tok(inst.Token)}",
            EilOpCode.CastPtrInt or EilOpCode.CastDowncast
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {tok(inst.Token)}, {inst.Flags}",
            EilOpCode.CmpIsNull or EilOpCode.DynData or EilOpCode.DynVTable or EilOpCode.OptIsSome or EilOpCode.AggSlicePtr or EilOpCode.AggSliceLen or EilOpCode.GcPin
                => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}",
            EilOpCode.OptUnwrap => $"{FormatPlace(inst.Dst, tok, ustr, slot)} = {mn} {FormatOp(inst.Operands[0], tok, ustr, slot)}, {inst.Flags}",
            _ => mn
        };
    }

    private static string FormatSwitch(EilInstruction inst, Func<MetaToken, string> tok, Func<uint, string> ustr, Func<uint, string> slot)
    {
        var sb = new StringBuilder();
        sb.Append($"switch {FormatOp(inst.Operands[0], tok, ustr, slot)}, @{inst.TargetBb}, [");
        for (int i = 0; i < inst.SwitchCases.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append($"{inst.SwitchCases[i].CaseVal} => @{inst.SwitchCases[i].TargetBb}");
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static string FormatOps(EilOperand[] ops, Func<MetaToken, string> tok, Func<uint, string> ustr, Func<uint, string> slot)
    {
        if (ops.Length == 0) return string.Empty;
        var parts = new string[ops.Length];
        for (int i = 0; i < ops.Length; i++)
            parts[i] = FormatOp(ops[i], tok, ustr, slot);
        return string.Join(", ", parts);
    }

    private static string FormatOp(EilOperand op, Func<MetaToken, string> tok, Func<uint, string> ustr, Func<uint, string> slot) => op.Kind switch
    {
        EilOperandKind.Copy => $"copy {FormatPlace(op.Place, tok, ustr, slot)}",
        EilOperandKind.Move => $"move {FormatPlace(op.Place, tok, ustr, slot)}",
        EilOperandKind.CopyOrMove => $"copy_or_move {FormatPlace(op.Place, tok, ustr, slot)}",
        EilOperandKind.Read => $"read {FormatPlace(op.Place, tok, ustr, slot)}, {op.ReadFlags}",
        EilOperandKind.Const => FormatConst(op.Const, tok, ustr),
        _ => "?"
    };

    private static string FormatConst(EilConst c, Func<MetaToken, string> tok, Func<uint, string> ustr) => c.Kind switch
    {
        EilConstKind.Int => $"const.int {tok(c.TypeToken)}, {c.IntValue}",
        EilConstKind.Float => c.FloatWidth == 16
            ? $"const.float128 {tok(c.TypeToken)}, 0x{c.FloatBits128:X32}"
            : $"const.float {tok(c.TypeToken)}, {c.FloatValue}",
        EilConstKind.Str => $"const.str {tok(c.TypeToken)}, {ustr(c.UserStringOffset)}",
        EilConstKind.Null => $"const.null {tok(c.TypeToken)}",
        EilConstKind.Def => $"const.def {tok(c.ConstToken)}",
        EilConstKind.Init => $"const.init {c.InitKind}, {tok(c.TypeToken)}, Blob#{c.BlobOffset}",
        EilConstKind.Param => $"const.param {tok(c.TypeToken)}, {c.GenericParamIndex}",
        _ => "const.?"
    };

    private static string FormatPlace(EilPlace place, Func<MetaToken, string> tok, Func<uint, string> ustr, Func<uint, string> slot)
    {
        string s = place.RootKind == EilPlaceRootKind.Var ? slot(place.VarIndex) : tok(place.GlobalToken);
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
                EilPlaceProjKind.Index => $"{s}[{FormatOp(p.IndexOperand!, tok, ustr, slot)}]",
                EilPlaceProjKind.PackElem => $"{s}.pack({FormatOp(p.IndexOperand!, tok, ustr, slot)})",
                EilPlaceProjKind.Slice => $"{s}[{FormatOp(p.IndexOperand!, tok, ustr, slot)}..{FormatOp(p.LenOperand!, tok, ustr, slot)}]",
                EilPlaceProjKind.DynData => $"dyn_data({s}, {tok(p.Token)})",
                _ => s
            };
        }
        return s;
    }

    private static string Escape(string value)
        => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r");
}
