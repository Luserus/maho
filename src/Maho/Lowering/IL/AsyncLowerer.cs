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

/// <summary>Describes one hoisted sub-future or async-iterator field inside an async state-machine struct.</summary>
internal sealed record AsyncSubFutureInfo(
    Expression Syntax,
    MetaToken FieldToken,
    MetaToken InitFlagFieldToken,
    TypeRef ReceiverType,
    bool IsForAwait);

/// <summary>Metadata linking an <c>async func</c> to its compiler-synthesized <c>Future&lt;T&gt;</c> state-machine struct.</summary>
internal sealed record AsyncLoweringInfo(
    SymbolHandle OwnerCallable,
    MetaToken StateMachineTypeToken,
    MetaToken StateFieldToken,
    MetaToken PollFuncToken,
    IReadOnlyList<(uint Slot, MetaToken FieldToken, TypeRef Type, bool IsParam, MetaToken InitFlagFieldToken)> HoistedSlots,
    IReadOnlyList<AsyncSubFutureInfo> SubFutures,
    TypeRef OutputType,
    TypeRef PollEnumType,
    TypeRef ContextType,
    MetaToken ReadyVariantToken,
    MetaToken PendingVariantToken,
    long ReadyDiscriminant,
    long PendingDiscriminant,
    bool IsOpenGeneric = false,
    IReadOnlyList<SymbolHandle>? GenericParameters = null,
    MetaToken DropFuncToken = default);

/// <summary>Tracks an active EH region enclosing an <c>await</c> suspension point in an async state machine.</summary>
internal readonly record struct AsyncEhRegion(
    int TryId,
    uint TryStartBb,
    BlockExpression? FinallyBlock,
    bool InFinally);

/// <summary>Active state-machine lowering context attached to <see cref="IlLowerer.LowerState"/> while lowering an async function's <c>Poll</c> method.</summary>
internal sealed class AsyncLoweringState
{
    public AsyncLoweringInfo Info { get; }
    public uint SwitchDispatchBb { get; }
    public uint DoneBb { get; }
    public List<(long StateId, uint ResumeBb)> ResumeCases { get; } = [];
    public Dictionary<uint, MetaToken> OwningInitFlags { get; } = [];
    public Dictionary<Expression, AsyncSubFutureInfo> SubFuturesBySyntax { get; } = new(ReferenceEqualityComparer.Instance);
    public Stack<AsyncEhRegion> ActiveEhRegions { get; } = new();
    public Dictionary<long, BlockExpression[]> AwaitFinallyChains { get; } = [];
    public int NextTryId { get; set; } = 1;
    public int NextStateId { get; set; } = 1;

    public AsyncLoweringState(AsyncLoweringInfo info, uint switchDispatchBb, uint doneBb)
    {
        Info = info;
        SwitchDispatchBb = switchDispatchBb;
        DoneBb = doneBb;
        foreach (var (slot, _, _, _, initFlagTok) in info.HoistedSlots)
        {
            if (!initFlagTok.IsNull)
                OwningInitFlags[slot] = initFlagTok;
        }
        foreach (var sf in info.SubFutures)
            SubFuturesBySyntax[sf.Syntax] = sf;
    }
}

/// <summary>
/// Lowers <c>async func</c> functions containing <c>await</c> / <c>for await</c> into a compiler-synthesized
/// state-machine struct (<c>{ __state: Int32, &lt;hoisted params &amp; locals&gt;, &lt;sub-futures&gt; }</c>)
/// implementing <c>Future&lt;TOutput&gt;.Poll(this mut&amp;, cx: Context mut&amp;) -&gt; Poll&lt;TOutput&gt;</c>
/// (plus <c>Destructor.Drop</c> when holding owning values or enclosing <c>try</c>/<c>finally</c> blocks).
/// Zero new EIL opcodes are required.
/// </summary>
internal static class AsyncLowerer
{
    public const int DoneState = -1;

    /// <summary>Returns whether <paramref name="body"/> contains an <c>await</c> or <c>for await</c> outside nested lambdas.</summary>
    public static bool ContainsAwait(FunctionBody? body) => CollectAwaitSites(body).Count > 0;

    /// <summary>Returns whether <paramref name="body"/> contains an <c>await</c> or <c>for await</c> nested inside a <c>try</c> block with a <c>finally</c> clause.</summary>
    public static bool ContainsTryFinallyAwait(FunctionBody? body) => body switch
    {
        FunctionBlockBody block => ContainsTryFinallyAwaitInLocals(block.Locals, inTryFinally: false),
        FunctionLambdaBody lambda => ContainsTryFinallyAwaitInStmt(lambda.Statement, inTryFinally: false),
        _ => false
    };

    /// <summary>Collects every <c>await</c> and <c>for await</c> syntax node in <paramref name="body"/> in deterministic traversal order.</summary>
    public static List<(Expression Node, bool IsForAwait)> CollectAwaitSites(FunctionBody? body)
    {
        var sites = new List<(Expression, bool)>();
        switch (body)
        {
            case FunctionBlockBody block:
                CollectInLocals(block.Locals, sites);
                break;
            case FunctionLambdaBody lambda:
                CollectInStmt(lambda.Statement, sites);
                break;
        }
        return sites;
    }

    private static void CollectInLocals(IReadOnlyList<Local>? locals, List<(Expression, bool)> sites)
    {
        if (locals is null) return;
        for (int i = 0; i < locals.Count; i++)
        {
            if (locals[i] is LocalStatement stmt)
                CollectInStmt(stmt, sites);
        }
    }

    private static void CollectInStmt(LocalStatement stmt, List<(Expression, bool)> sites)
    {
        switch (stmt)
        {
            case LocalExpressionStatement es:
                CollectInExpr(es.Expression, sites);
                break;
            case LocalVariableDeclarationStatement vd:
                if (vd.Declaration.Declarator.Initializer?.Initializer is { } init)
                    CollectInExpr(init, sites);
                break;
            case LocalReturnStatement rs:
                if (rs.Statement.Expression is { } rx)
                    CollectInExpr(rx, sites);
                break;
            case LocalThrowStatement ts:
                if (ts.Statement.Expression is { } tx)
                    CollectInExpr(tx, sites);
                break;
            case LocalYieldStatement ys:
                if (ys.Expression is { } yx)
                    CollectInExpr(yx, sites);
                break;
            case LocalConditionalDirectiveStatement cond:
                foreach (var br in cond.Branches)
                {
                    foreach (var inner in br.Statements)
                        CollectInStmt(inner, sites);
                }
                break;
        }
    }

    private static void CollectInExpr(Expression? expr, List<(Expression, bool)> sites)
    {
        if (expr is null) return;
        switch (expr)
        {
            case LambdaExpression:
                return;
            case AwaitExpression aw:
                CollectInExpr(aw.Operand, sites);
                sites.Add((aw, false));
                break;
            case ForExpression fe:
                CollectInExpr(fe.Collection, sites);
                if (fe.IsAwait)
                    sites.Add((fe, true));
                CollectInExpr(fe.Body, sites);
                break;
            case BlockExpression block:
                CollectInLocals(block.Locals, sites);
                CollectInExpr(block.FinalExpression, sites);
                break;
            case IfExpression ifExpr:
                CollectInExpr(ifExpr.Condition, sites);
                CollectInExpr(ifExpr.ThenExpression, sites);
                CollectInExpr(ifExpr.ElseExpression?.Expression, sites);
                break;
            case WhileExpression whileExpr:
                CollectInExpr(whileExpr.Condition, sites);
                CollectInExpr(whileExpr.Body, sites);
                break;
            case MatchExpression matchExpr:
                CollectInExpr(matchExpr.Expression, sites);
                foreach (var arm in matchExpr.Arms)
                {
                    CollectInExpr(arm.GuardExpression, sites);
                    CollectInExpr(arm.Expression, sites);
                }
                break;
            case TryExpression tryExpr:
                CollectInExpr(tryExpr.TryBlock, sites);
                foreach (var c in tryExpr.CatchClauses)
                    CollectInExpr(c.Block, sites);
                CollectInExpr(tryExpr.FinallyClause?.Block, sites);
                break;
            case ParenthesizedExpression pe:
                CollectInExpr(pe.Expression, sites);
                break;
            case BinaryExpression be:
                CollectInExpr(be.LeftExpression, sites);
                CollectInExpr(be.RightExpression, sites);
                break;
            case UnaryExpression ue:
                CollectInExpr(ue.Operand, sites);
                break;
            case AsExpression ae:
                CollectInExpr(ae.Expression, sites);
                break;
            case CallExpression ce:
                CollectInExpr(ce.Callee, sites);
                foreach (var arg in ce.Arguments)
                    CollectInExpr(arg, sites);
                break;
            case IndexExpression ie:
                CollectInExpr(ie.Expression, sites);
                foreach (var arg in ie.Arguments)
                    CollectInExpr(arg, sites);
                break;
            case MemberAccessExpression mae:
                CollectInExpr(mae.Expression, sites);
                break;
            case TupleExpression te:
                foreach (var el in te.Arguments)
                    CollectInExpr(el, sites);
                break;
            case CollectionExpression col:
                foreach (var el in col.Expressions)
                    CollectInExpr(el, sites);
                break;
            case ArrayCreationExpression arr:
                foreach (var el in arr.Sizes)
                    CollectInExpr(el, sites);
                break;
        }
    }

    private static bool ContainsTryFinallyAwaitInLocals(IReadOnlyList<Local>? locals, bool inTryFinally)
    {
        if (locals is null) return false;
        for (int i = 0; i < locals.Count; i++)
        {
            if (locals[i] is LocalStatement stmt && ContainsTryFinallyAwaitInStmt(stmt, inTryFinally))
                return true;
        }
        return false;
    }

    private static bool ContainsTryFinallyAwaitInStmt(LocalStatement stmt, bool inTryFinally) => stmt switch
    {
        LocalExpressionStatement es => ContainsTryFinallyAwaitInExpr(es.Expression, inTryFinally),
        LocalVariableDeclarationStatement vd => vd.Declaration.Declarator.Initializer?.Initializer is { } init &&
                                                ContainsTryFinallyAwaitInExpr(init, inTryFinally),
        LocalReturnStatement rs => rs.Statement.Expression is { } rx && ContainsTryFinallyAwaitInExpr(rx, inTryFinally),
        LocalThrowStatement ts => ts.Statement.Expression is { } tx && ContainsTryFinallyAwaitInExpr(tx, inTryFinally),
        _ => false
    };

    private static bool ContainsTryFinallyAwaitInExpr(Expression? expr, bool inTryFinally)
    {
        if (expr is null) return false;
        switch (expr)
        {
            case LambdaExpression:
                return false;
            case AwaitExpression aw:
                return inTryFinally || ContainsTryFinallyAwaitInExpr(aw.Operand, inTryFinally);
            case ForExpression fe:
                if (fe.IsAwait && inTryFinally) return true;
                return ContainsTryFinallyAwaitInExpr(fe.Collection, inTryFinally) ||
                       ContainsTryFinallyAwaitInExpr(fe.Body, inTryFinally);
            case BlockExpression block:
                return ContainsTryFinallyAwaitInLocals(block.Locals, inTryFinally) ||
                       ContainsTryFinallyAwaitInExpr(block.FinalExpression, inTryFinally);
            case TryExpression tryExpr:
                bool childFlag = inTryFinally || tryExpr.FinallyClause is not null;
                if (ContainsTryFinallyAwaitInExpr(tryExpr.TryBlock, childFlag)) return true;
                foreach (var c in tryExpr.CatchClauses)
                {
                    if (ContainsTryFinallyAwaitInExpr(c.Block, childFlag)) return true;
                }
                return ContainsTryFinallyAwaitInExpr(tryExpr.FinallyClause?.Block, inTryFinally);
            case IfExpression ifExpr:
                return ContainsTryFinallyAwaitInExpr(ifExpr.Condition, inTryFinally) ||
                       ContainsTryFinallyAwaitInExpr(ifExpr.ThenExpression, inTryFinally) ||
                       ContainsTryFinallyAwaitInExpr(ifExpr.ElseExpression?.Expression, inTryFinally);
            case WhileExpression whileExpr:
                return ContainsTryFinallyAwaitInExpr(whileExpr.Condition, inTryFinally) ||
                       ContainsTryFinallyAwaitInExpr(whileExpr.Body, inTryFinally);
            case MatchExpression matchExpr:
                if (ContainsTryFinallyAwaitInExpr(matchExpr.Expression, inTryFinally)) return true;
                foreach (var arm in matchExpr.Arms)
                {
                    if (ContainsTryFinallyAwaitInExpr(arm.GuardExpression, inTryFinally) ||
                        ContainsTryFinallyAwaitInExpr(arm.Expression, inTryFinally))
                        return true;
                }
                return false;
            case ParenthesizedExpression pe:
                return ContainsTryFinallyAwaitInExpr(pe.Expression, inTryFinally);
            case BinaryExpression be:
                return ContainsTryFinallyAwaitInExpr(be.LeftExpression, inTryFinally) ||
                       ContainsTryFinallyAwaitInExpr(be.RightExpression, inTryFinally);
            case UnaryExpression ue:
                return ContainsTryFinallyAwaitInExpr(ue.Operand, inTryFinally);
            case CallExpression ce:
                if (ContainsTryFinallyAwaitInExpr(ce.Callee, inTryFinally)) return true;
                foreach (var arg in ce.Arguments)
                {
                    if (ContainsTryFinallyAwaitInExpr(arg, inTryFinally)) return true;
                }
                return false;
            default:
                return false;
        }
    }

    /// <summary>Extracts the <c>Future&lt;TOutput&gt;</c> contract, <c>Poll&lt;TOutput&gt;</c> enum, and <c>Context</c> type for an <c>async func</c>.</summary>
    public static bool TryExtractAsyncFutureContract(
        ResolutionContext res,
        FunctionSymbol fn,
        out TypeRef outputType,
        out SymbolHandle futureTraitHandle,
        out SymbolHandle pollMethodHandle,
        out TypeRef futureTraitType,
        out TypeRef pollEnumType,
        out TypeRef contextType)
    {
        outputType = fn.ReturnType.IsResolved ? fn.ReturnType : TypeRef.EmptyTuple;
        futureTraitHandle = default;
        pollMethodHandle = default;
        futureTraitType = TypeRef.Unresolved;
        pollEnumType = TypeRef.Unresolved;
        contextType = TypeRef.Unresolved;

        if (!res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Future, out var futH) || futH == default)
            return false;
        futH = res.UnwrapAlias(futH);
        if (res.GetTypeSymbol(futH) is not TypeSymbol futSym)
            return false;

        var futScope = futSym.EnclosingScope.GetChildScope(futH);
        if (futScope is not null)
        {
            foreach (var (mh, ms) in futScope.Symbols)
            {
                if (ms is FunctionSymbol m && string.Equals(m.Name.Text, "Poll", StringComparison.Ordinal))
                {
                    pollMethodHandle = mh;
                    break;
                }
            }
        }
        if (pollMethodHandle == default)
            return false;

        var pollSym = res.GetFunctionSymbol(pollMethodHandle);
        if (pollSym is null)
            return false;

        futureTraitHandle = futH;
        futureTraitType = TypeRef.Generic(futH, futSym.Name.Text, [outputType]);

        // Substitute Future's TOutput generic parameter into Poll's return type (Poll<TOutput>).
        var subst = new Dictionary<SymbolHandle, TypeRef>();
        if (futSym.GenericParameters.Count >= 1)
            subst[futSym.GenericParameters[0]] = outputType;

        pollEnumType = subst.Count > 0
            ? pollSym.ReturnType.Substitute(subst, context: res)
            : pollSym.ReturnType;

        if (pollSym.Parameters.Count >= 2)
        {
            var rawCx = res.GetParameterSymbol(pollSym.Parameters[1])?.Type ?? TypeRef.Unresolved;
            rawCx = TypeRef.UnwrapDyn(rawCx);
            while (rawCx.SpecialType is AliasSemanticType or ReferenceSemanticType)
                rawCx = rawCx.SpecialType is AliasSemanticType al ? al.TargetType : ((ReferenceSemanticType)rawCx.SpecialType!).ElementType;
            contextType = rawCx;
        }

        return pollEnumType.IsResolved;
    }

    /// <summary>Extracts the <c>Ready</c> and <c>Pending</c> variant tokens and discriminants of a <c>Poll&lt;T&gt;</c> enum.</summary>
    public static bool TryResolvePollVariants(
        LoweringContext ctx,
        TypeRef pollEnumType,
        out MetaToken readyVarTok,
        out MetaToken pendingVarTok,
        out long readyDisc,
        out long pendingDisc)
    {
        readyVarTok = MetaToken.Null;
        pendingVarTok = MetaToken.Null;
        readyDisc = 0;
        pendingDisc = 1;

        var res = ctx.Resolution;
        var unwrapped = TypeRef.UnwrapDyn(pollEnumType);
        if (unwrapped.Handle is not { } rawH ||
            res.GetTypeSymbol(res.UnwrapAlias(rawH)) is not ISumTypeSymbol pollEnum)
        {
            return false;
        }

        bool foundReady = false;
        bool foundPending = false;
        foreach (var vh in pollEnum.EnumVariants)
        {
            if (res.GetEnumVariantSymbol(vh) is not { } ev)
                continue;
            if (string.Equals(ev.Name.Text, "Ready", StringComparison.Ordinal))
            {
                readyVarTok = IlLowerer.ResolveVariantToken(ctx, vh);
                readyDisc = ev.DiscriminantValue;
                foundReady = true;
            }
            else if (string.Equals(ev.Name.Text, "Pending", StringComparison.Ordinal))
            {
                pendingVarTok = IlLowerer.ResolveVariantToken(ctx, vh);
                pendingDisc = ev.DiscriminantValue;
                foundPending = true;
            }
        }
        return foundReady && foundPending;
    }

    /// <summary>Emits the factory body for the original <c>async func</c>, returning an initialized state-machine struct.</summary>
    public static void EmitFactoryBody(
        LoweringContext ctx,
        MetaToken funcTok,
        Symbol symbol,
        AsyncLoweringInfo info,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var parameters = symbol switch
        {
            FunctionSymbol fs => fs.Parameters,
            _ => []
        };

        var body = new EilBodyBuilder((ushort)parameters.Count, (ushort)parameters.Count, EilBodyFlags.None);
        uint bb = body.DefineBlock();

        var fieldVals = new List<EilOperand>(1 + info.HoistedSlots.Count + info.SubFutures.Count * 2)
        {
            EilOperand.Constant(EilConst.Int(ctx.I32TypeToken, 0)) // __state = 0 (initial)
        };

        static MetaToken SafeFieldTok(LoweringContext c, TypeRef fType, bool isOpenGen)
        {
            var tok = fType.IsResolved
                ? (fType.Handle is { Kind: SymbolKind.GenericParameter }
                    ? MetadataLowerer.GetOrCreateTypeSpec(c, fType, isMethod: isOpenGen)
                    : IlLowerer.ResolveTypeRefToken(c, fType, isMethod: isOpenGen))
                : c.I32TypeToken;
            return tok.IsNull ? c.I32TypeToken : tok;
        }

        foreach (var (slot, _, fieldType, isParam, initFlagTok) in info.HoistedSlots)
        {
            if (isParam && slot < (uint)parameters.Count)
            {
                fieldVals.Add(EilOperand.MoveVar(slot));
            }
            else
            {
                fieldVals.Add(EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, SafeFieldTok(ctx, fieldType, info.IsOpenGeneric))));
            }
            if (!initFlagTok.IsNull)
                fieldVals.Add(EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, isParam ? 1 : 0)));
        }

        foreach (var sf in info.SubFutures)
        {
            fieldVals.Add(EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, SafeFieldTok(ctx, sf.ReceiverType, info.IsOpenGeneric))));
            if (!sf.InitFlagFieldToken.IsNull)
                fieldVals.Add(EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, 0)));
        }

        uint smVar = body.AddTemp();
        body.EmitAggStruct(bb, EilPlace.Var(smVar), info.StateMachineTypeToken, fieldVals);
        body.EmitRet(bb, EilOperand.MoveVar(smVar));

        IlLowerer.FinalizeBodyForGenerator(ctx, funcTok, body, firstLocalVar: EishoFormat.NoneIndex, isOpenGeneric: info.IsOpenGeneric, pendingOpenOffsets);
    }

    internal sealed record AsyncDropPlan(
        Dictionary<long, BlockExpression[]> AwaitFinallyChains,
        AsyncLoweringInfo RemappedInfo,
        Dictionary<string, uint> VarSlots,
        Dictionary<SymbolHandle, uint> VarByHandle,
        Dictionary<uint, TypeRef> VarTypes,
        Dictionary<VariableDeclaration, uint> VarSlotsBySyntax,
        List<string?>? HoistedNames);

    /// <summary>Emits the <c>Poll(this mut&amp;, cx: Context mut&amp;) -&gt; Poll&lt;TOutput&gt;</c> state-machine step method.</summary>
    public static AsyncDropPlan EmitPollMethodBody(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        Symbol symbol,
        FunctionBody fnBody,
        AsyncLoweringInfo info,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets)
    {
        var b = ctx.Builder;
        var res = ctx.Resolution;

        // Param 0 is `this mut&`, param 1 is `cx: Context mut&`.
        // Hoisted params and locals occupy slots 2..N+1 inside Poll().
        var hoistedCount = info.HoistedSlots.Count;
        var body = new EilBodyBuilder(paramCount: 2, varCount: (ushort)(2 + hoistedCount), EilBodyFlags.None);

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
                uint pollSlot = (uint)(2 + i);
                remappedHoisted.Add((pollSlot, fieldTok, fieldType, isParam, initFlagTok));
                varTypes[pollSlot] = fieldType;

                uint typeBlob = fieldType.IsResolved ? MetadataLowerer.EncodeType(ctx, fieldType, isMethod: false) : 0;
                b.LocalVarDefs.Add(new LocalVarDefRow { TypeBlob = typeBlob, Flags = VarFlags.Mut });
                string? slotName = null;

                if (isParam && origSlot < (uint)parameters.Count)
                {
                    var ph = parameters[(int)origSlot];
                    if (res.GetParameterSymbol(ph) is { } ps)
                    {
                        varSlots[ps.Name.Text] = pollSlot;
                        varByHandle[ph] = pollSlot;
                        slotName = ps.Name.Text;
                    }
                }
                else if (!isParam)
                {
                    int localIdx = (int)origSlot - parameters.Count;
                    if (localIdx >= 0 && localIdx < locals.Count)
                    {
                        var ls = locals[localIdx];
                        varSlots[ls.Name.Text] = pollSlot;
                        varByHandle[res.MakeHandle(SymbolKind.Variable, localIdx)] = pollSlot;
                        slotName = ls.Name.Text;
                        if (ls.Syntax is { } declSyntax)
                            varSlotsBySyntax[declSyntax] = pollSlot;
                    }
                }
                hoistedNames!.Add(slotName);
            }

            var remappedInfo = info with { HoistedSlots = remappedHoisted };

            uint dispatchBb = body.DefineBlock();
            uint initialBb = body.DefineBlock();
            uint doneBb = body.DefineBlock();

            var asyncState = new AsyncLoweringState(remappedInfo, dispatchBb, doneBb);
            var state = new IlLowerer.LowerState(ctx, classifier, body, varSlots, varByHandle, varTypes, callableByName, [], isOpenGeneric: info.IsOpenGeneric)
            {
                LocalVarSlotsBySyntax = varSlotsBySyntax,
                CurrentReturnType = info.OutputType,
                Async = asyncState
            };

            uint curBb = initialBb;
            ReloadHoistedSlots(state, curBb, paramsOnly: true);

            if (fnBody is FunctionBlockBody block)
                IlLowerer.LowerLocalsForGenerator(state, ref curBb, block.Locals);
            else if (fnBody is FunctionLambdaBody lambda)
                IlLowerer.LowerStatementForGenerator(state, ref curBb, lambda.Statement);

            if (!body.IsBlockTerminated(curBb))
            {
                // Implicit fallthrough on unit-returning async func completes with Poll.Ready(()).
                var unitTok = IlLowerer.GetUnitTypeTokenForAsync(ctx);
                uint uTmp = state.AllocTemp(curBb);
                body.EmitAggTuple(curBb, EilPlace.Var(uTmp), unitTok, []);
                EmitReturnReady(state, curBb, EilOperand.MoveVar(uTmp));
            }

            // Done block (only reached when polled again after completion): return Poll.Pending.
            uint curDoneBb = doneBb;
            EmitGuardedFieldDrops(ctx, body, ref curDoneBb, remappedInfo);
            var statePlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = remappedInfo.StateFieldToken });
            body.EmitAssign(curDoneBb, statePlace, EilOperand.Constant(EilConst.Int(ctx.I32TypeToken, DoneState)));
            uint pendingTmp = state.AllocTemp(curDoneBb);
            body.EmitAggVariant(curDoneBb, EilPlace.Var(pendingTmp), remappedInfo.PendingVariantToken, []);
            body.EmitRet(curDoneBb, EilOperand.MoveVar(pendingTmp));

            // Dispatch block: switch on this->__state -> 0: initialBb, 1..N: resumeBb, default: doneBb.
            var cases = new List<(long, uint)>(1 + asyncState.ResumeCases.Count) { (0, initialBb) };
            foreach (var rc in asyncState.ResumeCases)
                cases.Add(rc);
            body.EmitSwitch(dispatchBb, EilOperand.Copy(statePlace), doneBb, [.. cases]);

            IlLowerer.FinalizeBodyForGenerator(ctx, remappedInfo.PollFuncToken, body, firstLocalVar, isOpenGeneric: info.IsOpenGeneric, pendingOpenOffsets, hoistedNames);
            return new AsyncDropPlan(asyncState.AwaitFinallyChains, remappedInfo, varSlots, varByHandle, varTypes, varSlotsBySyntax, hoistedNames);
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

    /// <summary>Completes the async state machine with <c>Poll.Ready(val)</c> after running guarded field drops.</summary>
    public static void EmitReturnReady(IlLowerer.LowerState s, uint bb, EilOperand readyValue)
    {
        if (s.Async is not { } a)
        {
            s.Body.EmitRet(bb, readyValue);
            return;
        }

        // Wrap payload first before dropping hoisted fields so locals/borrowed values are already moved into Poll.Ready.
        uint readyTmp = s.AllocTemp(bb, a.Info.PollEnumType);
        s.Body.EmitAggVariant(bb, EilPlace.Var(readyTmp), a.Info.ReadyVariantToken, [readyValue]);

        uint curBb = bb;
        EmitGuardedFieldDrops(s.Ctx, s.Body, ref curBb, a.Info);
        var statePlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = a.Info.StateFieldToken });
        s.Body.EmitAssign(curBb, statePlace, EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, DoneState)));
        s.Body.EmitRet(curBb, EilOperand.MoveVar(readyTmp));
    }

    /// <summary>Suspends the async state machine, saving hoisted slots and returning <c>Poll.Pending</c>.</summary>
    public static void EmitSuspendPending(IlLowerer.LowerState s, uint bb, int stateId)
    {
        if (s.Async is not { } a)
            return;
        SaveHoistedSlots(s, bb);
        var statePlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = a.Info.StateFieldToken });
        s.Body.EmitAssign(bb, statePlace, EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, stateId)));
        uint pendTmp = s.AllocTemp(bb, a.Info.PollEnumType);
        s.Body.EmitAggVariant(bb, EilPlace.Var(pendTmp), a.Info.PendingVariantToken, []);
        s.Body.EmitRet(bb, EilOperand.MoveVar(pendTmp));
    }

    /// <summary>Emits the synthesized <c>Drop(this mut&amp;) -&gt; ()</c> method for an async state machine.</summary>
    public static void EmitDropMethodBody(
        LoweringContext ctx,
        OwnershipTypeClassifier classifier,
        AsyncLoweringInfo info,
        Dictionary<string, MetaToken> callableByName,
        List<(uint BodyRowIndex, uint RelativeOffset)> pendingOpenOffsets,
        AsyncDropPlan? dropPlan = null)
    {
        var b = ctx.Builder;
        var activeInfo = dropPlan?.RemappedInfo ?? info;
        var hoistedCount = activeInfo.HoistedSlots.Count;
        var body = new EilBodyBuilder(paramCount: 1, varCount: (ushort)(1 + hoistedCount), EilBodyFlags.None);
        uint firstLocalVar = EishoFormat.NoneIndex;
        List<string?>? hoistedNames = null;
        if (dropPlan is { AwaitFinallyChains.Count: > 0 } && hoistedCount > 0)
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

        if (dropPlan is { AwaitFinallyChains.Count: > 0 })
        {
            var dropAsyncState = new AsyncLoweringState(activeInfo, entryBb, cleanupBb);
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
                Async = dropAsyncState
            };
            foreach (var (stateId, finChain) in dropPlan.AwaitFinallyChains)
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

    private static void EmitGuardedFieldDrops(LoweringContext ctx, EilBodyBuilder body, ref uint bb, AsyncLoweringInfo info)
    {
        for (int i = info.SubFutures.Count - 1; i >= 0; i--)
        {
            var sf = info.SubFutures[i];
            if (sf.InitFlagFieldToken.IsNull)
                continue;
            var flagPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.InitFlagFieldToken });
            var fieldPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.FieldToken });
            uint dropBb = body.DefineBlock();
            uint nextBb = body.DefineBlock();
            body.EmitBrIf(bb, EilOperand.Copy(flagPlace), dropBb, nextBb);
            body.EmitAssign(dropBb, flagPlace, EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, 0)));
            body.EmitDrop(dropBb, fieldPlace);
            body.EmitBr(dropBb, nextBb);
            bb = nextBb;
        }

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
        if (s.Async is not { } a)
            return;
        foreach (var (slot, fieldTok, fieldType, _, _) in a.Info.HoistedSlots)
        {
            var dstField = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = fieldTok });
            s.Body.EmitAssign(bb, dstField, s.ReadPlace(EilPlace.Var(slot), fieldType));
        }
    }

    /// <summary>Reloads hoisted params (and optionally locals) from the state-machine struct fields via <c>deref_ref($0)</c>.</summary>
    public static void ReloadHoistedSlots(IlLowerer.LowerState s, uint bb, bool paramsOnly)
    {
        if (s.Async is not { } a)
            return;
        foreach (var (slot, fieldTok, fieldType, isParam, _) in a.Info.HoistedSlots)
        {
            if (paramsOnly && !isParam)
                continue;
            var srcField = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = fieldTok });
            s.Body.EmitAssign(bb, EilPlace.Var(slot), s.ReadPlace(srcField, fieldType));
        }
    }
}
