using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using Maho.Resolution;

namespace Maho.Lowering.IL;

internal sealed partial class IlLowerer
{
    /// <summary>Tracks locals, drop flags, and active loans owned by a single lexical scope.</summary>
    internal sealed class ScopeFrame
    {
        public readonly List<(uint VarIndex, uint? DropFlagVar, bool IsOpenGenericType)> Drops = [];
        public readonly List<(uint VarIndex, MetaToken DropFuncToken)> DirectDrops = [];
        public readonly List<uint> Borrows = [];
    }

    private static void RegisterLocalDropIfNeeded(LowerState s, uint bb, uint varIndex)
    {
        if (s.Generator is { } genOwner && genOwner.OwningInitFlags.ContainsKey(varIndex))
            return; // Owned by the synthesized generator state machine's Drop() method.
        if (s.Async is { } asyncOwner && asyncOwner.OwningInitFlags.ContainsKey(varIndex))
            return; // Owned by the synthesized async state machine's Drop() method.
        if (!s.VarTypes.TryGetValue(varIndex, out var type) || !type.IsResolved)
            return;

        bool isGenericParam = type.Handle is { Kind: SymbolKind.GenericParameter };
        if (s.IsOpenGeneric && isGenericParam)
        {
            s.Scopes[^1].Drops.Add((varIndex, null, true));
            return;
        }

        if (!s.Classifier.RequiresDrop(type))
            return;

        uint df = s.AllocLocal(bb);
        s.Body.EmitDropFlagSet(bb, df, isLive: true);
        s.DropFlagByVar[varIndex] = df;
        uint? dropFlagVar = df;
        s.Scopes[^1].Drops.Add((varIndex, dropFlagVar, false));
        s.DropUnwind.Register(varIndex, dropFlagVar);
    }

    private static void TrackBorrow(LowerState s, uint loanVar)
    {
        if (s.Scopes.Count > 0)
            s.Scopes[^1].Borrows.Add(loanVar);
    }

    private static void EmitAssignWithLifecycle(LowerState s, uint bb, EilPlace dst, EilOperand rhs, TypeRef dstType)
    {
        if (dstType.IsResolved && s.Classifier.RequiresDrop(dstType))
            s.Body.EmitAssign(bb, dst, rhs);
        else
            s.Body.EmitAssignInit(bb, dst, rhs);

        if (dst.RootKind == EilPlaceRootKind.Var && (dst.Projections is null || dst.Projections.Length == 0) &&
            s.DropFlagByVar.TryGetValue(dst.VarIndex, out uint dstDf))
        {
            s.Body.EmitDropFlagSet(bb, dstDf, isLive: true);
        }

        if (dst.RootKind == EilPlaceRootKind.Var && dst.Projections is { Length: > 0 } &&
            dstType.Handle is { } h && s.Ctx.Resolution.GetTypeSymbol(h) is { TypeKind: TypeKind.Class })
        {
            s.Body.EmitGcWriteBarrier(bb, dst, rhs);
        }
    }
}

/// <summary>Ownership and lexical scope drop helpers for <see cref="IlLowerer.LowerState"/>.</summary>
internal static class LowerStateOwnershipExtensions
{
    /// <summary>Emits borrow-end and LIFO drop instructions for the top <paramref name="popCount"/> scopes and pops them.</summary>
    public static void EmitScopeExit(this IlLowerer.LowerState s, uint bb, int popCount, uint? excludeVar = null)
    {
        s.EmitScopeExitNoPop(bb, popCount, excludeVar);
        for (int i = 0; i < popCount && s.Scopes.Count > 0; i++)
            s.Scopes.RemoveAt(s.Scopes.Count - 1);
    }

    /// <summary>Emits borrow-end and LIFO drop instructions for the top <paramref name="depthCount"/> scopes without popping them.</summary>
    public static void EmitScopeExitNoPop(this IlLowerer.LowerState s, uint bb, int depthCount, uint? excludeVar = null)
    {
        int start = s.Scopes.Count - 1;
        int end = System.Math.Max(0, s.Scopes.Count - depthCount);
        for (int si = start; si >= end; si--)
        {
            var frame = s.Scopes[si];
            for (int bi = frame.Borrows.Count - 1; bi >= 0; bi--)
                s.Body.EmitBorrowEnd(bb, frame.Borrows[bi]);

            for (int ddi = frame.DirectDrops.Count - 1; ddi >= 0; ddi--)
            {
                var (varIdx, dropFuncTok) = frame.DirectDrops[ddi];
                if (excludeVar == varIdx)
                    continue;
                uint selfRef = s.AllocTemp(bb);
                s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(selfRef), EilPlace.Var(varIdx), EilBorrowKind.AliasOrRef);
                uint dropDst = s.AllocTemp(bb);
                s.Body.EmitCall(bb, EilPlace.Var(dropDst), dropFuncTok, [EilOperand.MoveVar(selfRef)]);
                s.Body.EmitBorrowEnd(bb, selfRef);
                s.Body.EmitVarDead(bb, varIdx);
            }

            for (int di = frame.Drops.Count - 1; di >= 0; di--)
            {
                var (varIdx, flagVar, isOpenGenericType) = frame.Drops[di];
                if (excludeVar == varIdx)
                    continue;
                if (isOpenGenericType)
                    s.Body.EmitDropAuto(bb, EilPlace.Var(varIdx));
                else if (flagVar is { } fv)
                    s.Body.EmitDropCond(bb, EilPlace.Var(varIdx), fv);
                else
                    s.Body.EmitDrop(bb, EilPlace.Var(varIdx));
                s.Body.EmitVarDead(bb, varIdx);
            }
        }
    }
}
