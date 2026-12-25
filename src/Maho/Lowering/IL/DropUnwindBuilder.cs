using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using EishoCodec.Tables;

namespace Maho.Lowering.IL;

/// <summary>
/// Tracks live non-trivially-drop variables in declaration order and synthesizes LIFO
/// <see cref="ExceptionClauseKind.DropUnwind"/> landing pads ending with <see cref="EilOpCode.Resume"/>.
/// </summary>
internal sealed class DropUnwindBuilder
{
    private readonly List<(uint VarIndex, uint? DropFlagVar)> liveDrops = [];

    public bool HasActiveDrops => liveDrops.Count > 0;

    /// <summary>Registers a variable (and optional drop flag) to be dropped on unwind.</summary>
    public void Register(uint varIndex, uint? dropFlagVar = null) => liveDrops.Add((varIndex, dropFlagVar));

    /// <summary>Removes the most recent active unwind drop registration for <paramref name="varIndex"/>.</summary>
    public void Unregister(uint varIndex)
    {
        for (int i = liveDrops.Count - 1; i >= 0; i--)
        {
            if (liveDrops[i].VarIndex == varIndex)
            {
                liveDrops.RemoveAt(i);
                return;
            }
        }
    }

    /// <summary>Emits normal-path LIFO drops into <paramref name="bb"/> without clearing the list.</summary>
    public void EmitNormalDrops(EilBodyBuilder body, uint bb)
    {
        for (int i = liveDrops.Count - 1; i >= 0; i--)
        {
            var (varIdx, flagVar) = liveDrops[i];
            if (flagVar is { } fv)
                body.EmitDropCond(bb, EilPlace.Var(varIdx), fv);
            else
                body.EmitDrop(bb, EilPlace.Var(varIdx));
        }
    }

    /// <summary>
    /// Emits a <c>DropUnwind</c> landing-pad basic block dropping all currently active values in LIFO order
    /// and ending with <c>resume</c>. Returns the landing-pad block index (or <c>null</c> if none needed).
    /// </summary>
    public uint? EmitLandingPad(EilBodyBuilder body)
    {
        if (liveDrops.Count == 0)
            return null;

        uint padBb = body.DefineBlock();
        EmitNormalDrops(body, padBb);
        body.EmitResume(padBb);
        return padBb;
    }

    /// <summary>Records an <see cref="ExceptionClauseRow"/> protecting <c>[tryStartBb .. tryEndBb)</c>.</summary>
    public static void RecordClause(
        EishoBuilder builder,
        uint[] blockOffsets,
        uint totalBodyLength,
        uint tryStartBb,
        uint tryEndBb,
        uint handlerBb)
    {
        uint tryStart = blockOffsets[tryStartBb];
        uint tryEnd = tryEndBb < blockOffsets.Length ? blockOffsets[tryEndBb] : totalBodyLength;
        uint handlerStart = blockOffsets[handlerBb];
        uint handlerEnd = handlerBb + 1 < blockOffsets.Length ? blockOffsets[handlerBb + 1] : totalBodyLength;

        builder.ExceptionClauses.Add(new ExceptionClauseRow
        {
            Kind = ExceptionClauseKind.DropUnwind,
            TryOffset = tryStart,
            TryLength = tryEnd > tryStart ? tryEnd - tryStart : 0,
            HandlerOffset = handlerStart,
            HandlerLength = handlerEnd > handlerStart ? handlerEnd - handlerStart : 0,
            CatchTypeToken = MetaToken.Null
        });
    }
}

