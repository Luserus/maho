using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using EishoCodec.Tables;
using Maho.Lowering.Metadata;
using Maho.Resolution;
using Maho.Resolution.Ownership;
using Maho.Syntax;

namespace Maho.Lowering.IL;

/// <summary>Metadata linking a generator function/method to its compiler-synthesized state-machine struct and <c>Next</c> method.</summary>
internal sealed record GeneratorLoweringInfo(
    SymbolHandle OwnerCallable,
    MetaToken StateMachineTypeToken,
    MetaToken StateFieldToken,
    MetaToken NextFuncToken,
    IReadOnlyList<(uint Slot, MetaToken FieldToken, TypeRef Type, bool IsParam, MetaToken InitFlagFieldToken)> HoistedSlots,
    TypeRef ItemType,
    MetaToken SomeVariantToken,
    MetaToken NoneVariantToken,
    long SomeDiscriminant,
    long NoneDiscriminant,
    bool IsOpenGeneric = false,
    IReadOnlyList<SymbolHandle>? GenericParameters = null,
    MetaToken DropFuncToken = default);

/// <summary>Tracks an active EH region enclosing a <c>yield</c> suspension point in a generator.</summary>
internal readonly record struct GeneratorEhRegion(
    int TryId,
    uint TryStartBb,
    BlockExpression? FinallyBlock,
    bool InFinally);

/// <summary>Active state-machine lowering context attached to <see cref="IlLowerer.LowerState"/> while lowering a generator's <c>Next</c> method.</summary>
internal sealed class GeneratorLoweringState
{
    public GeneratorLoweringInfo Info { get; }
    public uint SwitchDispatchBb { get; }
    public uint DoneBb { get; }
    public List<(long StateId, uint ResumeBb)> ResumeCases { get; } = [];
    public Dictionary<uint, MetaToken> OwningInitFlags { get; } = [];
    public Stack<GeneratorEhRegion> ActiveEhRegions { get; } = new();
    public Dictionary<long, BlockExpression[]> YieldFinallyChains { get; } = [];
    public int NextTryId { get; set; } = 1;
    public int NextStateId { get; set; } = 1;

    public GeneratorLoweringState(GeneratorLoweringInfo info, uint switchDispatchBb, uint doneBb)
    {
        Info = info;
        SwitchDispatchBb = switchDispatchBb;
        DoneBb = doneBb;
        foreach (var (slot, _, _, _, initFlagTok) in info.HoistedSlots)
        {
            if (!initFlagTok.IsNull)
                OwningInitFlags[slot] = initFlagTok;
        }
    }
}

/// <summary>
/// Lowers generator functions containing <c>yield</c> / <c>yield break</c> into a plain compiler-synthesized
/// state-machine struct (<c>{ state: Int32, &lt;hoisted params &amp; locals&gt; }</c>) with a standard <c>switch</c>-based
/// <c>Iterator.Next(this mut&amp;) -&gt; Optional&lt;TItem&gt;</c> method — zero new EIL opcodes required.
/// </summary>
internal static class GeneratorLowerer
{
    public const int DoneState = -1;

    /// <summary>Returns whether <paramref name="body"/> contains a <c>yield</c> nested inside a <c>try</c> block with a <c>finally</c> clause.</summary>
    public static bool ContainsTryFinallyYield(FunctionBody? body) => body switch
    {
        FunctionBlockBody block => ContainsTryFinallyYieldInLocals(block.Locals, inTryFinally: false),
        _ => false
    };

    private static bool ContainsTryFinallyYieldInLocals(IReadOnlyList<Local>? locals, bool inTryFinally)
    {
        if (locals is null) return false;
        for (int i = 0; i < locals.Count; i++)
        {
            var loc = locals[i];
            if (loc is LocalYieldStatement && inTryFinally) return true;
            if (loc is LocalExpressionStatement es && ContainsTryFinallyYieldInExpr(es.Expression, inTryFinally)) return true;
            if (loc is LocalVariableDeclarationStatement vd && vd.Declaration.Declarator.Initializer?.Initializer is { } init &&
                ContainsTryFinallyYieldInExpr(init, inTryFinally)) return true;
            if (loc is LocalReturnStatement rs && rs.Statement.Expression is { } rx &&
                ContainsTryFinallyYieldInExpr(rx, inTryFinally)) return true;
        }
        return false;
    }

    private static bool ContainsTryFinallyYieldInExpr(Expression expr, bool inTryFinally)
    {
        switch (expr)
        {
            case LambdaExpression:
                return false;
            case BlockExpression block:
                return ContainsTryFinallyYieldInLocals(block.Locals, inTryFinally) ||
                       (block.FinalExpression is { } fe && ContainsTryFinallyYieldInExpr(fe, inTryFinally));
            case TryExpression tryExpr:
                bool childFlag = inTryFinally || tryExpr.FinallyClause is not null;
                if (tryExpr.TryBlock is not null && ContainsTryFinallyYieldInExpr(tryExpr.TryBlock, childFlag)) return true;
                foreach (var c in tryExpr.CatchClauses)
                {
                    if (c.Block is not null && ContainsTryFinallyYieldInExpr(c.Block, childFlag)) return true;
                }
                return tryExpr.FinallyClause?.Block is not null && ContainsTryFinallyYieldInExpr(tryExpr.FinallyClause.Block, inTryFinally);
            case IfExpression ifExpr:
                return (ifExpr.ThenExpression is not null && ContainsTryFinallyYieldInExpr(ifExpr.ThenExpression, inTryFinally)) ||
                       (ifExpr.ElseExpression?.Expression is not null && ContainsTryFinallyYieldInExpr(ifExpr.ElseExpression.Expression, inTryFinally));
            case WhileExpression whileExpr:
                return whileExpr.Body is not null && ContainsTryFinallyYieldInExpr(whileExpr.Body, inTryFinally);
            case ForExpression forExpr:
                return forExpr.Body is not null && ContainsTryFinallyYieldInExpr(forExpr.Body, inTryFinally);
            case MatchExpression matchExpr:
                foreach (var arm in matchExpr.Arms)
                {
                    if (arm.Expression is not null && ContainsTryFinallyYieldInExpr(arm.Expression, inTryFinally)) return true;
                }
                return false;
            case ParenthesizedExpression paren:
                return ContainsTryFinallyYieldInExpr(paren.Expression, inTryFinally);
            default:
                return false;
        }
    }

    /// <summary>Returns whether <paramref name="body"/> directly contains a <c>yield</c> or <c>yield break</c> statement (excluding nested lambdas).</summary>
    public static bool ContainsYield(FunctionBody? body) => body switch
    {
        FunctionBlockBody block => ContainsYieldInLocals(block.Locals),
        FunctionLambdaBody lambda => lambda.Statement is LocalYieldStatement,
        _ => false
    };

    private static bool ContainsYieldInLocals(IReadOnlyList<Local>? locals)
    {
        if (locals is null)
            return false;
        for (int i = 0; i < locals.Count; i++)
        {
            if (ContainsYieldInLocal(locals[i]))
                return true;
        }
        return false;
    }

    private static bool ContainsYieldInLocal(Local local) => local switch
    {
        LocalYieldStatement => true,
        LocalExpressionStatement exprStmt => ContainsYieldInExpr(exprStmt.Expression),
        LocalVariableDeclarationStatement decl => decl.Declaration.Declarator.Initializer?.Initializer is { } init && ContainsYieldInExpr(init),
        LocalReturnStatement ret => ret.Statement.Expression is { } rx && ContainsYieldInExpr(rx),
        LocalConditionalDirectiveStatement cond => cond.Branches.Count > 0 && ContainsYieldInBranches(cond.Branches),
        _ => false
    };

    private static bool ContainsYieldInBranches(IReadOnlyList<ConditionalDirectiveBranch> branches)
    {
        foreach (var b in branches)
        {
            if (ContainsYieldInLocals(b.Statements))
                return true;
        }
        return false;
    }

    private static bool ContainsYieldInExpr(Expression expr)
    {
        switch (expr)
        {
            case LambdaExpression:
                return false; // Nested lambdas have their own body.
            case BlockExpression block:
                return ContainsYieldInLocals(block.Locals) ||
                       (block.FinalExpression is { } fe && ContainsYieldInExpr(fe));
            case IfExpression ifExpr:
                return (ifExpr.ThenExpression is not null && ContainsYieldInExpr(ifExpr.ThenExpression)) ||
                       (ifExpr.ElseExpression?.Expression is not null && ContainsYieldInExpr(ifExpr.ElseExpression.Expression));
            case WhileExpression whileExpr:
                return whileExpr.Body is not null && ContainsYieldInExpr(whileExpr.Body);
            case ForExpression forExpr:
                return forExpr.Body is not null && ContainsYieldInExpr(forExpr.Body);
            case MatchExpression matchExpr:
                foreach (var arm in matchExpr.Arms)
                {
                    if (arm.Expression is not null && ContainsYieldInExpr(arm.Expression))
                        return true;
                }
                return false;
            case TryExpression tryExpr:
                if (tryExpr.TryBlock is not null && ContainsYieldInExpr(tryExpr.TryBlock))
                    return true;
                foreach (var c in tryExpr.CatchClauses)
                {
                    if (c.Block is not null && ContainsYieldInExpr(c.Block))
                        return true;
                }
                return tryExpr.FinallyClause?.Block is not null && ContainsYieldInExpr(tryExpr.FinallyClause.Block);
            case ParenthesizedExpression paren:
                return ContainsYieldInExpr(paren.Expression);
            default:
                return false;
        }
    }

    /// <summary>Extracts the yielded item type <c>TItem</c> from a generator's <c>Iterator&lt;TItem&gt;</c> or <c>Iterable&lt;TItem, _&gt;</c> return type.</summary>
    public static bool TryExtractYieldItemType(ResolutionContext res, TypeRef returnType, out TypeRef itemType)
        => TryExtractYieldItemType(res, returnType, out itemType, out _, out _, out _);

    /// <summary>Extracts the yielded item type <c>TItem</c> and matched <c>Iterator</c> trait contract details from a generator's return type.</summary>
    public static bool TryExtractYieldItemType(
        ResolutionContext res,
        TypeRef returnType,
        out TypeRef itemType,
        out SymbolHandle iterTraitHandle,
        out SymbolHandle iterNextMethodHandle,
        out TypeRef iterTraitType)
    {
        itemType = TypeRef.Unresolved;
        iterTraitHandle = default;
        iterNextMethodHandle = default;
        iterTraitType = TypeRef.Unresolved;
        var unwrapped = returnType;
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType or DynSemanticType or OpaqueSemanticType)
        {
            unwrapped = unwrapped.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                DynSemanticType d => d.TargetType,
                OpaqueSemanticType op => op.TargetTrait,
                _ => unwrapped
            };
        }

        if (unwrapped.Handle is not { } h)
            return false;
        var uh = res.UnwrapAlias(h);

        bool TryCheckTrait(TypeRef candidate, out TypeRef found, out SymbolHandle foundTraitH, out SymbolHandle foundNextH, out TypeRef foundTraitType)
        {
            found = TypeRef.Unresolved;
            foundTraitH = default;
            foundNextH = default;
            foundTraitType = TypeRef.Unresolved;
            if (candidate.SpecialType is not GenericSemanticType cgst || cgst.TypeArguments.Count == 0 || candidate.Handle is not { } ch)
                return false;
            var cuh = res.UnwrapAlias(ch);
            if (res.DiscoveredOperators.TryGetOperators(OperatorKind.Iterator, out var itOps))
            {
                foreach (var op in itOps)
                {
                    if (res.UnwrapAlias(op.TraitHandle) == cuh || TypeRef.IsSubtypeOf(cuh, op.TraitHandle, res))
                    {
                        found = cgst.TypeArguments[0];
                        foundTraitH = op.TraitHandle;
                        foundNextH = op.MethodHandle;
                        foundTraitType = candidate;
                        return true;
                    }
                }
            }
            if (res.DiscoveredOperators.TryGetOperators(OperatorKind.Iterable, out var iterOps))
            {
                foreach (var op in iterOps)
                {
                    if (res.UnwrapAlias(op.TraitHandle) == cuh || TypeRef.IsSubtypeOf(cuh, op.TraitHandle, res))
                    {
                        found = cgst.TypeArguments[0];
                        if (itOps is { Count: > 0 })
                        {
                            foundTraitH = itOps[0].TraitHandle;
                            foundNextH = itOps[0].MethodHandle;
                            foundTraitType = TypeRef.Generic(
                                foundTraitH,
                                res.GetSymbol(foundTraitH)?.Name.Text ?? "Iterator",
                                [found]);
                        }
                        return true;
                    }
                }
            }
            return false;
        }

        if (TryCheckTrait(unwrapped, out itemType, out iterTraitHandle, out iterNextMethodHandle, out iterTraitType))
            return true;

        var retSym = res.GetSymbol(uh);
        IReadOnlyList<TypeRef> bases = retSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            GenericParameterSymbol gp => gp.Constraints,
            _ => []
        };
        foreach (var bt in bases)
        {
            if (TryCheckTrait(bt, out itemType, out iterTraitHandle, out iterNextMethodHandle, out iterTraitType))
                return true;
        }

        return false;
    }

    /// <summary>Emits the factory body for the original generator callable, returning an initialized state-machine struct.</summary>
    public static void EmitFactoryBody(
        LoweringContext ctx,
        MetaToken funcTok,
        Symbol symbol,
        GeneratorLoweringInfo info,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var res = ctx.Resolution;
        var parameters = symbol switch
        {
            FunctionSymbol fs => fs.Parameters,
            _ => []
        };

        var body = new EilBodyBuilder((ushort)parameters.Count, (ushort)parameters.Count, EilBodyFlags.None);
        uint bb = body.DefineBlock();

        var fieldVals = new List<EilOperand>(1 + info.HoistedSlots.Count)
        {
            EilOperand.Constant(EilConst.Int(ctx.I32TypeToken, 0)) // state = 0 (initial)
        };

        foreach (var (slot, _, fieldType, isParam, initFlagTok) in info.HoistedSlots)
        {
            if (isParam && slot < (uint)parameters.Count)
            {
                fieldVals.Add(EilOperand.MoveVar(slot));
            }
            else
            {
                var fieldTok = fieldType.IsResolved
                    ? (fieldType.Handle is { Kind: SymbolKind.GenericParameter }
                        ? MetadataLowerer.GetOrCreateTypeSpec(ctx, fieldType, isMethod: true)
                        : IlLowerer.ResolveTypeRefToken(ctx, fieldType, isMethod: true))
                    : ctx.I32TypeToken;
                if (fieldTok.IsNull)
                    fieldTok = ctx.I32TypeToken;
                fieldVals.Add(EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, fieldTok)));
            }
            if (!initFlagTok.IsNull)
            {
                // Owning parameters are initialized immediately; owning locals start uninitialized.
                fieldVals.Add(EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, isParam ? 1 : 0)));
            }
        }

        uint smVar = body.AddTemp();
        body.EmitAggStruct(bb, EilPlace.Var(smVar), info.StateMachineTypeToken, fieldVals);
        body.EmitRet(bb, EilOperand.MoveVar(smVar));

        IlLowerer.FinalizeBodyForGenerator(ctx, funcTok, body, firstLocalVar: EishoFormat.NoneIndex, isOpenGeneric: info.IsOpenGeneric, pendingOpenOffsets);
    }

    internal sealed record GeneratorDropPlan(
        Dictionary<long, BlockExpression[]> YieldFinallyChains,
        GeneratorLoweringInfo RemappedInfo,
        Dictionary<string, uint> VarSlots,
        Dictionary<SymbolHandle, uint> VarByHandle,
        Dictionary<uint, TypeRef> VarTypes,
        Dictionary<VariableDeclaration, uint> VarSlotsBySyntax,
        List<string?>? HoistedNames);

    /// <summary>Emits the <c>Next(this mut&amp;) -&gt; Optional&lt;TItem&gt;</c> state-machine step method for a generator.</summary>
    public static GeneratorDropPlan EmitNextMethodBody(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        Symbol symbol,
        FunctionBody fnBody,
        GeneratorLoweringInfo info,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var b = ctx.Builder;
        var res = ctx.Resolution;

        // Parameter 0 is `this mut&` pointing to the state-machine struct.
        // Hoisted params and locals occupy slots 1..N inside Next().
        var hoistedCount = info.HoistedSlots.Count;
        var body = new EilBodyBuilder(paramCount: 1, varCount: (ushort)(1 + hoistedCount), EilBodyFlags.None);

        var varSlots = new Dictionary<string, uint>(StringComparer.Ordinal);
        var varByHandle = new Dictionary<SymbolHandle, uint>();
        var varTypes = new Dictionary<uint, TypeRef>();
        var varSlotsBySyntax = new Dictionary<VariableDeclaration, uint>();

        var parameters = symbol switch
        {
            FunctionSymbol fs => fs.Parameters,
            _ => []
        };
        var locals = symbol switch
        {
            FunctionSymbol fs => fs.LocalVariables,
            _ => []
        };

        var savedGpIndices = info.GenericParameters is { Count: > 0 }
            ? new Dictionary<SymbolHandle, (bool Had, uint Old)>()
            : null;
        if (savedGpIndices is not null && info.GenericParameters is { } smGps)
        {
            for (int gi = 0; gi < smGps.Count; gi++)
            {
                var gh = smGps[gi];
                savedGpIndices[gh] = (ctx.GenericParamIndices.TryGetValue(gh, out uint prev), prev);
                ctx.GenericParamIndices[gh] = (uint)gi;
            }
        }
        try
        {
        uint firstLocalVar = hoistedCount > 0 ? (uint)b.LocalVarDefs.Count : EishoFormat.NoneIndex;
        var hoistedNames = hoistedCount > 0 ? new List<string?>(hoistedCount) : null;
        var remappedHoisted = new List<(uint Slot, MetaToken FieldToken, TypeRef Type, bool IsParam, MetaToken InitFlagFieldToken)>(hoistedCount);
        for (int i = 0; i < hoistedCount; i++)
        {
            var (origSlot, fieldTok, fieldType, isParam, initFlagTok) = info.HoistedSlots[i];
            uint nextSlot = (uint)(1 + i);
            remappedHoisted.Add((nextSlot, fieldTok, fieldType, isParam, initFlagTok));
            varTypes[nextSlot] = fieldType;

            uint typeBlob = fieldType.IsResolved ? MetadataLowerer.EncodeType(ctx, fieldType, isMethod: false) : 0;
            b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = typeBlob, Flags = VarFlags.Mut });
            string? slotName = null;

            if (isParam && origSlot < (uint)parameters.Count)
            {
                var ph = parameters[(int)origSlot];
                if (res.GetParameterSymbol(ph) is { } ps)
                {
                    varSlots[ps.Name.Text] = nextSlot;
                    varByHandle[ph] = nextSlot;
                    slotName = ps.Name.Text;
                }
            }
            else if (!isParam)
            {
                int localIdx = (int)origSlot - parameters.Count;
                if (localIdx >= 0 && localIdx < locals.Count)
                {
                    var ls = locals[localIdx];
                    varSlots[ls.Name.Text] = nextSlot;
                    varByHandle[res.MakeHandle(SymbolKind.Variable, localIdx)] = nextSlot;
                    slotName = ls.Name.Text;
                    if (ls.Syntax is { } declSyntax)
                        varSlotsBySyntax[declSyntax] = nextSlot;
                }
            }
            hoistedNames!.Add(slotName);
        }

        var remappedInfo = info with { HoistedSlots = remappedHoisted };

        uint dispatchBb = body.DefineBlock();
        uint initialBb = body.DefineBlock();
        uint doneBb = body.DefineBlock();

        var genState = new GeneratorLoweringState(remappedInfo, dispatchBb, doneBb);
        var state = new IlLowerer.LowerState(ctx, classifier, body, varSlots, varByHandle, varTypes, callableByName, [], isOpenGeneric: info.IsOpenGeneric)
        {
            LocalVarSlotsBySyntax = varSlotsBySyntax,
            Generator = genState
        };

        // Load hoisted state in initialBb (state == 0). Declared slots start live at entry.
        uint curBb = initialBb;
        ReloadHoistedSlots(state, curBb, paramsOnly: true);

        // Lower original generator body with yield interception active.
        if (fnBody is FunctionBlockBody block)
            IlLowerer.LowerLocalsForGenerator(state, ref curBb, block.Locals);
        else if (fnBody is FunctionLambdaBody lambda)
            IlLowerer.LowerStatementForGenerator(state, ref curBb, lambda.Statement);

        // Normal fallthrough transitions to DoneState and returns None.
        if (!body.IsBlockTerminated(curBb))
            body.EmitBr(curBb, doneBb);

        // Done block: drop any still-live owning fields, store state = DoneState, and return Optional.None.
        uint curDoneBb = doneBb;
        EmitGuardedFieldDrops(ctx, body, ref curDoneBb, remappedInfo);
        var statePlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = remappedInfo.StateFieldToken });
        body.EmitAssign(curDoneBb, statePlace, EilOperand.Constant(EilConst.Int(ctx.I32TypeToken, DoneState)));
        uint noneTmp = state.AllocTemp(curDoneBb);
        body.EmitAggVariant(curDoneBb, EilPlace.Var(noneTmp), remappedInfo.NoneVariantToken, []);
        body.EmitRet(curDoneBb, EilOperand.MoveVar(noneTmp));

        // Dispatch block: switch on this.state -> 0: initialBb, 1..N: resumeBb, default: doneBb.
        var cases = new List<(long, uint)>(1 + genState.ResumeCases.Count) { (0, initialBb) };
        foreach (var rc in genState.ResumeCases)
            cases.Add(rc);
        body.EmitSwitch(dispatchBb, EilOperand.Copy(statePlace), doneBb, [.. cases]);

        IlLowerer.FinalizeBodyForGenerator(ctx, remappedInfo.NextFuncToken, body, firstLocalVar, isOpenGeneric: info.IsOpenGeneric, pendingOpenOffsets, hoistedNames);
        return new GeneratorDropPlan(genState.YieldFinallyChains, remappedInfo, varSlots, varByHandle, varTypes, varSlotsBySyntax, hoistedNames);
        }
        finally
        {
            if (savedGpIndices is not null)
            {
                foreach (var (gh, (had, old)) in savedGpIndices)
                {
                    if (had) ctx.GenericParamIndices[gh] = old;
                    else ctx.GenericParamIndices.Remove(gh);
                }
            }
        }
    }

    /// <summary>Emits the synthesized <c>Drop(this mut&amp;) -&gt; ()</c> method for a generator holding owning locals/parameters or active <c>finally</c> blocks.</summary>
    public static void EmitDropMethodBody(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        Symbol symbol,
        GeneratorLoweringInfo info,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets,
        GeneratorDropPlan? dropPlan = null)
    {
        var b = ctx.Builder;
        var activeInfo = dropPlan?.RemappedInfo ?? info;
        var hoistedCount = activeInfo.HoistedSlots.Count;
        var body = new EilBodyBuilder(paramCount: 1, varCount: (ushort)(1 + hoistedCount), EilBodyFlags.None);
        uint firstLocalVar = EishoFormat.NoneIndex;
        List<string?>? hoistedNames = null;
        if (dropPlan is { YieldFinallyChains.Count: > 0 } && hoistedCount > 0)
        {
            firstLocalVar = (uint)b.LocalVarDefs.Count;
            hoistedNames = dropPlan.HoistedNames;
            foreach (var (_, _, fieldType, _, _) in activeInfo.HoistedSlots)
            {
                uint typeBlob = fieldType.IsResolved ? MetadataLowerer.EncodeType(ctx, fieldType, isMethod: false) : 0;
                b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = typeBlob, Flags = VarFlags.Mut });
            }
        }
        uint entryBb = body.DefineBlock();
        uint cleanupBb = body.DefineBlock();
        uint exitBb = body.DefineBlock();

        var statePlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = activeInfo.StateFieldToken });
        var dropCases = new List<(long, uint)> { (DoneState, exitBb) };

        if (dropPlan is { YieldFinallyChains.Count: > 0 })
        {
            var dropGenState = new GeneratorLoweringState(activeInfo, entryBb, cleanupBb);
            var dropState = new IlLowerer.LowerState(
                ctx,
                classifier,
                body,
                new Dictionary<string, uint>(dropPlan.VarSlots, StringComparer.Ordinal),
                new Dictionary<SymbolHandle, uint>(dropPlan.VarByHandle),
                new Dictionary<uint, TypeRef>(dropPlan.VarTypes),
                callableByName,
                [],
                isOpenGeneric: activeInfo.IsOpenGeneric)
            {
                LocalVarSlotsBySyntax = dropPlan.VarSlotsBySyntax,
                Generator = dropGenState
            };
            foreach (var (stateId, finChain) in dropPlan.YieldFinallyChains)
            {
                uint finEntryBb = body.DefineBlock();
                dropCases.Add((stateId, finEntryBb));
                uint curFin = finEntryBb;
                ReloadHoistedSlots(dropState, curFin, paramsOnly: false);
                foreach (var finBlock in finChain)
                {
                    if (!body.IsBlockTerminated(curFin))
                        _ = IlLowerer.LowerBlockExprForGenerator(dropState, ref curFin, finBlock);
                }
                if (!body.IsBlockTerminated(curFin))
                    body.EmitBr(curFin, cleanupBb);
            }
        }

        body.EmitSwitch(entryBb, EilOperand.Copy(statePlace), cleanupBb, [.. dropCases]);

        uint curCleanup = cleanupBb;
        EmitGuardedFieldDrops(ctx, body, ref curCleanup, activeInfo);
        body.EmitAssign(curCleanup, statePlace, EilOperand.Constant(EilConst.Int(ctx.I32TypeToken, DoneState)));
        body.EmitBr(curCleanup, exitBb);

        var unitTok = ctx.TupleTypeDefToken;
        if (!unitTok.IsNull)
        {
            uint u = body.AddTemp();
            body.EmitAggTuple(exitBb, EilPlace.Var(u), unitTok, []);
            body.EmitRet(exitBb, EilOperand.MoveVar(u));
        }
        else
        {
            body.EmitRet(exitBb, EilOperand.Constant(EilConst.Int(ctx.I32TypeToken, 0)));
        }

        IlLowerer.FinalizeBodyForGenerator(ctx, activeInfo.DropFuncToken, body, firstLocalVar: firstLocalVar, isOpenGeneric: activeInfo.IsOpenGeneric, pendingOpenOffsets, hoistedNames);
    }

    private static void EmitGuardedFieldDrops(LoweringContext ctx, EilBodyBuilder body, ref uint bb, GeneratorLoweringInfo info)
    {
        for (int i = info.HoistedSlots.Count - 1; i >= 0; i--)
        {
            var (_, fieldTok, _, _, initFlagTok) = info.HoistedSlots[i];
            if (initFlagTok.IsNull)
                continue;
            var flagPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = initFlagTok });
            var fieldPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = fieldTok });
            uint dropBb = body.DefineBlock();
            uint nextBb = body.DefineBlock();
            body.EmitBrIf(bb, EilOperand.Copy(flagPlace), dropBb, nextBb);
            body.EmitAssign(dropBb, flagPlace, EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, 0)));
            body.EmitDrop(dropBb, fieldPlace);
            body.EmitBr(dropBb, nextBb);
            bb = nextBb;
        }
    }

    /// <summary>Saves all hoisted params/locals into the state-machine struct fields via <c>deref_ref($0)</c>.</summary>
    public static void SaveHoistedSlots(IlLowerer.LowerState s, uint bb)
    {
        if (s.Generator is not { } g)
            return;
        foreach (var (slot, fieldTok, fieldType, _, _) in g.Info.HoistedSlots)
        {
            var dstField = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = fieldTok });
            s.Body.EmitAssign(bb, dstField, s.ReadPlace(EilPlace.Var(slot), fieldType));
        }
    }

    /// <summary>Reloads hoisted params (and optionally locals) from the state-machine struct fields via <c>deref_ref($0)</c>.</summary>
    public static void ReloadHoistedSlots(IlLowerer.LowerState s, uint bb, bool paramsOnly)
    {
        if (s.Generator is not { } g)
            return;
        foreach (var (slot, fieldTok, fieldType, isParam, _) in g.Info.HoistedSlots)
        {
            if (paramsOnly && !isParam)
                continue;
            var srcField = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = fieldTok });
            s.Body.EmitAssign(bb, EilPlace.Var(slot), s.ReadPlace(srcField, fieldType));
        }
    }
}
