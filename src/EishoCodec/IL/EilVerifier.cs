using System.Collections.Generic;

namespace EishoCodec.IL;

/// <summary>
/// Structural and ownership-boundary verifier for decoded EIL function bodies.
/// </summary>
public static class EilVerifier
{
    public static List<string> Verify(EilBody body, bool isConcrete = true, bool allowManaged = true, bool isUnsafe = true)
    {
        var errors = new List<string>();
        var hdr = body.Header;

        if (hdr.ParamCount > hdr.VarCount)
            errors.Add($"ParamCount ({hdr.ParamCount}) exceeds VarCount ({hdr.VarCount}).");
        if (hdr.ParamCount + hdr.TempCount > hdr.VarCount)
            errors.Add($"ParamCount ({hdr.ParamCount}) + TempCount ({hdr.TempCount}) exceeds VarCount ({hdr.VarCount}).");
        if (body.Blocks.Count == 0)
        {
            errors.Add("EIL body must contain at least one basic block (@0).");
            return errors;
        }
        if (isConcrete && hdr.Flags.HasFlag(EilBodyFlags.IsOpenGeneric))
            errors.Add("Concrete EIL body cannot have IsOpenGeneric flag set.");

        for (int bi = 0; bi < body.Blocks.Count; bi++)
        {
            var blk = body.Blocks[bi];
            if (blk.Instructions.Count == 0)
            {
                errors.Add($"Block @{bi} is empty (must end with a terminator).");
                continue;
            }

            for (int ii = 0; ii < blk.Instructions.Count; ii++)
            {
                var inst = blk.Instructions[ii];
                bool isLast = ii == blk.Instructions.Count - 1;
                bool isTerm = EilOpCodeInfo.IsTerminator(inst.OpCode);

                if (isTerm && !isLast)
                    errors.Add($"Block @{bi} inst {ii}: terminator '{EilOpCodeInfo.GetMnemonic(inst.OpCode)}' appears before end of block.");
                if (!isTerm && isLast)
                    errors.Add($"Block @{bi}: missing terminator (last op is '{EilOpCodeInfo.GetMnemonic(inst.OpCode)}').");

                if (inst.OpCode == EilOpCode.Br && inst.TargetBb >= hdr.BlockCount)
                    errors.Add($"Block @{bi}: br target @{inst.TargetBb} out of range ({hdr.BlockCount}).");
                if (inst.OpCode == EilOpCode.BrIf && (inst.TargetBb >= hdr.BlockCount || inst.ElseBb >= hdr.BlockCount))
                    errors.Add($"Block @{bi}: br.if target out of range (@{inst.TargetBb}, @{inst.ElseBb}).");
                if (inst.OpCode == EilOpCode.Switch)
                {
                    if (inst.TargetBb >= hdr.BlockCount)
                        errors.Add($"Block @{bi}: switch default target @{inst.TargetBb} out of range.");
                    foreach (var (_, tgt) in inst.SwitchCases)
                    {
                        if (tgt >= hdr.BlockCount)
                            errors.Add($"Block @{bi}: switch case target @{tgt} out of range.");
                    }
                }

                if (isConcrete && inst.OpCode == EilOpCode.DropAuto)
                    errors.Add($"Block @{bi}: open-generic 'drop.auto' is forbidden in concrete EIL.");

                if (!allowManaged && inst.OpCode is EilOpCode.AllocGcObj or EilOpCode.AllocGcArray or EilOpCode.GcBox or EilOpCode.GcUnbox or EilOpCode.GcWriteBarrier or EilOpCode.GcPin or EilOpCode.GcUnpin)
                    errors.Add($"Block @{bi}: GC opcode '{EilOpCodeInfo.GetMnemonic(inst.OpCode)}' requires AllowManaged.");

                if (!isUnsafe && inst.OpCode is EilOpCode.AssignRaw or EilOpCode.AddrOf)
                    errors.Add($"Block @{bi}: unsafe opcode '{EilOpCodeInfo.GetMnemonic(inst.OpCode)}' requires unsafe function.");

                if (inst.OpCode is EilOpCode.VarLive or EilOpCode.VarDead or EilOpCode.BorrowEnd or EilOpCode.DropFlagSet or EilOpCode.DropCond)
                {
                    if (inst.VarIndex >= hdr.VarCount)
                        errors.Add($"Block @{bi}: variable ${inst.VarIndex} out of range (VarCount={hdr.VarCount}).");
                }

                CheckPlace(inst.Dst, hdr.VarCount, bi, isUnsafe, errors);
                CheckPlace(inst.TargetPlace, hdr.VarCount, bi, isUnsafe, errors);
                foreach (var op in inst.Operands)
                {
                    if (isConcrete && op.Kind == EilOperandKind.CopyOrMove)
                        errors.Add($"Block @{bi}: open-generic 'copy_or_move' is forbidden in concrete EIL.");
                    if (isConcrete && op.Kind == EilOperandKind.Const && op.Const.Kind == EilConstKind.Param)
                        errors.Add($"Block @{bi}: open-generic 'const.param' is forbidden in concrete EIL.");
                    if (op.Kind is EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.CopyOrMove or EilOperandKind.Read)
                        CheckPlace(op.Place, hdr.VarCount, bi, isUnsafe, errors);
                }
            }
        }

        return errors;
    }

    private static void CheckPlace(EilPlace p, ushort varCount, int bi, bool isUnsafe, List<string> errors)
    {
        if (p.Projections is null)
            return;
        if (p.RootKind == EilPlaceRootKind.Var && p.VarIndex >= varCount)
            errors.Add($"Block @{bi}: place variable ${p.VarIndex} out of range (VarCount={varCount}).");
        foreach (var proj in p.Projections)
        {
            if (proj.Kind == EilPlaceProjKind.DerefPtr && !isUnsafe)
                errors.Add($"Block @{bi}: 'deref_ptr' requires unsafe function.");
        }
    }
}

