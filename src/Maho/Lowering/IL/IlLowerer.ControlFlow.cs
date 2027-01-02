using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using EishoCodec.Tables;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Lowering.IL;

internal sealed partial class IlLowerer
{
    private static bool LowerFunctionBody(LowerState s, ref uint bb, FunctionBody fnBody)
    {
        switch (fnBody)
        {
            case FunctionBlockBody block:
                foreach (var local in block.Locals)
                {
                    if (local is LocalStatement stmt && (LowerStatement(s, ref bb, stmt) || s.Body.IsBlockTerminated(bb)))
                        return true;
                }
                return s.Body.IsBlockTerminated(bb);

            case FunctionLambdaBody lambda:
                return LowerStatement(s, ref bb, lambda.Statement);

            default:
                return false;
        }
    }

    private static void LowerTupleDestructuringInit(
        LowerState s,
        ref uint bb,
        VariableDeclaration declaration,
        TupleName tupName,
        Expression initializer)
    {
        var rhs = LowerExpr(s, ref bb, initializer);
        if (s.Body.IsBlockTerminated(bb))
            return;
        var initType = s.Ctx.Resolution.GetExpressionType(initializer) ?? TypeRef.Unresolved;
        uint tupSlot = s.AllocTemp(bb, initType);
        s.Body.EmitAssignInit(bb, EilPlace.Var(tupSlot), rhs);
        List<uint>? tupSlots = null;
        s.TupleVarSlotsBySyntax?.TryGetValue(declaration, out tupSlots);
        var tupSem = initType.SpecialType as TupleSemanticType;
        for (int i = 0; i < tupName.Elements.Count; i++)
        {
            var elemId = tupName.Elements[i];
            string elemName = elemId is SimpleName esn ? esn.Name.Value : elemId.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(elemName) || elemName == "_")
                continue;
            var elemType = tupSem is not null && i < tupSem.Elements.Count ? tupSem.Elements[i].Type : TypeRef.Unresolved;
            uint elemSlot = tupSlots is not null && i < tupSlots.Count
                ? tupSlots[i]
                : s.EnsureVar(bb, elemName, type: elemType);
            s.Body.EmitAssignInit(
                bb,
                EilPlace.Var(elemSlot),
                s.ReadPlace(EilPlace.Var(tupSlot).WithProj(EilPlaceProj.TupleElem((uint)i)), elemType));
            RegisterLocalDropIfNeeded(s, bb, elemSlot);
        }
    }

    private static void LowerTopLevelMember(LowerState s, ref uint bb, TopLevel member)
    {
        switch (member)
        {
            case TopLevelExpressionStatement es:
                _ = LowerExpr(s, ref bb, es.Expression);
                break;

            case TopLevelVariableDeclaration vd:
                if (vd.Declaration.Declarator.Initializer is { } init)
                {
                    var decl = vd.Declaration.Declarator;
                    if (decl.Identifier is TupleName tupName)
                    {
                        LowerTupleDestructuringInit(s, ref bb, vd.Declaration, tupName, init.Initializer);
                        break;
                    }
                    string name = decl.Identifier is SimpleName sn ? sn.Name.Value : decl.Identifier.ToString() ?? string.Empty;
                    uint slot = s.LocalVarSlotsBySyntax is not null && s.LocalVarSlotsBySyntax.TryGetValue(vd.Declaration, out uint bySyn)
                        ? bySyn
                        : s.EnsureVar(bb, name);
                    var rhs = LowerExpr(s, ref bb, init.Initializer);
                    if (!s.Body.IsBlockTerminated(bb))
                    {
                        var rhsType = s.Ctx.Resolution.GetExpressionType(init.Initializer) ?? TypeRef.Unresolved;
                        if (s.VarTypes.TryGetValue(slot, out var dstVarType) && dstVarType.IsResolved && rhsType.IsResolved)
                        {
                            rhs = TryCoerceBoxUnsized(s, bb, rhs, rhsType, dstVarType);
                            rhs = TryCoerceTraitFatPtr(s, bb, init.Initializer, rhs, rhsType, dstVarType);
                        }
                        s.Body.EmitAssignInit(bb, EilPlace.Var(slot), rhs);
                        RegisterLocalDropIfNeeded(s, bb, slot);
                    }
                }
                break;

            case TopLevelReturnStatement rs:
                if (rs.Statement.Expression is { } re)
                {
                    var val = LowerExpr(s, ref bb, re);
                    if (!s.Body.IsBlockTerminated(bb))
                    {
                        val = ApplySecondaryImplicitCast(s, ref bb, re, val);
                        s.EmitScopeExit(bb, s.Scopes.Count, excludeVar: GetMovedVar(val));
                        s.Body.EmitRet(bb, val);
                    }
                }
                else
                {
                    s.EmitScopeExit(bb, s.Scopes.Count);
                    EmitUnitReturn(s, bb);
                }
                break;

            case TopLevelThrowStatement ts:
                {
                    var ex = ts.Statement.Expression is { } e
                        ? LowerExpr(s, ref bb, e)
                        : EilOperand.Constant(EilConst.Null(s.Ctx.I32TypeToken));
                    if (!s.Body.IsBlockTerminated(bb))
                        s.Body.EmitThrow(bb, ex);
                    break;
                }

            case TopLevelLabelStatement ls:
                {
                    uint labelBb = GetOrCreateLabelBlock(s, ls.Identifier.Value);
                    if (!s.Body.IsBlockTerminated(bb))
                        s.Body.EmitBr(bb, labelBb);
                    bb = labelBb;
                    break;
                }

            case TopLevelGotoStatement gs:
                {
                    uint targetBb = GetOrCreateLabelBlock(s, gs.Identifier.Value);
                    if (!s.Body.IsBlockTerminated(bb))
                        s.Body.EmitBr(bb, targetBb);
                    break;
                }

            case TopLevelBlockDeclaration blk:
                s.PushScope();
                foreach (var inner in blk.Members)
                {
                    if (s.Body.IsBlockTerminated(bb)) break;
                    LowerTopLevelMember(s, ref bb, inner);
                }
                if (!s.Body.IsBlockTerminated(bb))
                    s.EmitScopeExit(bb, 1);
                else
                    s.PopScopeOnly();
                break;
        }
    }

    private static EilOperand TryCoerceBoxUnsized(LowerState s, uint bb, EilOperand val, TypeRef srcType, TypeRef dstType)
    {
        if (dstType.SpecialType is not GenericSemanticType tBox ||
            srcType.SpecialType is not GenericSemanticType sBox ||
            tBox.TypeArguments.Count != 2 ||
            sBox.TypeArguments.Count != 2 ||
            dstType.Handle is not { } dstH ||
            srcType.Handle is not { } srcH)
        {
            return val;
        }
        var res = s.Ctx.Resolution;
        var dstUh = res.UnwrapAlias(dstH);
        if (dstUh != res.UnwrapAlias(srcH))
            return val;
        if (res.GetTypeSymbol(dstUh) is not { Name.Text: "Box" } boxSym)
            return val;

        var dstInner = tBox.TypeArguments[0];
        var srcInner = sBox.TypeArguments[0];
        if (dstInner.Equals(srcInner))
            return val;
        var dstTrait = dstInner;
        while (dstTrait.SpecialType is AliasSemanticType or DynSemanticType)
            dstTrait = dstTrait.SpecialType is AliasSemanticType al ? al.TargetType : ((DynSemanticType)dstTrait.SpecialType!).TargetType;
        if (dstTrait.Handle is not { } traitH || res.GetTypeSymbol(res.UnwrapAlias(traitH)) is not { TypeKind: TypeKind.Trait })
            return val;

        MetaToken ptrFieldTok = MetaToken.Null;
        MetaToken allocFieldTok = MetaToken.Null;
        foreach (var mod in res.GetAllModules())
        {
            for (int fi = 0; fi < mod.FieldSymbols.Count; fi++)
            {
                var fs = mod.FieldSymbols[fi];
                if (fs.Parent is not { } fp || res.GetTypeSymbol(fp) != boxSym)
                    continue;
                var fh = mod.MakeHandle(TableId.FieldDef, fi);
                if (fs.Name.Text == "pointer")
                    ptrFieldTok = ResolveFieldToken(s.Ctx, fh);
                else if (fs.Name.Text == "alloc")
                    allocFieldTok = ResolveFieldToken(s.Ctx, fh);
            }
            if (!ptrFieldTok.IsNull && !allocFieldTok.IsNull)
                break;
        }
        if (ptrFieldTok.IsNull || allocFieldTok.IsNull)
            return val;

        // Reuse the existing local slot directly when possible so its LocalVarDef TypeBlob stays intact for generic field types.
        uint boxSlot;
        if (val.Kind is EilOperandKind.Copy or EilOperandKind.Move or EilOperandKind.CopyOrMove &&
            val.Place.RootKind == EilPlaceRootKind.Var &&
            (val.Place.Projections is null || val.Place.Projections.Length == 0))
        {
            boxSlot = val.Place.VarIndex;
        }
        else
        {
            boxSlot = s.AllocTemp(bb, srcType);
            s.Body.EmitAssignInit(bb, EilPlace.Var(boxSlot), val);
        }

        var concreteTok = srcInner.SpecialType is OpaqueSemanticType srcOp &&
                            s.Ctx.SymbolTokens.TryGetValue(srcOp.OwnerCallable, out var genFnTok) &&
                            s.Ctx.Generators.TryGetValue(genFnTok, out var genInfo)
            ? genInfo.StateMachineTypeToken
            : ResolveTypeRefToken(s.Ctx, srcInner, s.IsOpenGeneric);
        var traitTok = ResolveTypeRefToken(s.Ctx, dstTrait, s.IsOpenGeneric);

        var ptrPlace = EilPlace.Var(boxSlot).WithProj(new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = ptrFieldTok });
        var allocPlace = EilPlace.Var(boxSlot).WithProj(new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = allocFieldTok });

        uint fatPtr = s.AllocTemp(bb);
        s.Body.EmitDynMake(bb, EilPlace.Var(fatPtr), EilOperand.Copy(ptrPlace), concreteTok, traitTok);

        var dstBoxTok = ResolveTypeRefToken(s.Ctx, dstType, s.IsOpenGeneric);
        uint coercedBox = s.AllocTemp(bb, dstType);
        s.Body.EmitAggStruct(bb, EilPlace.Var(coercedBox), dstBoxTok, [EilOperand.MoveVar(fatPtr), EilOperand.Move(allocPlace)]);
        return EilOperand.MoveVar(coercedBox);
    }

    private static EilOperand TryCoerceTraitFatPtr(LowerState s, uint bb, Expression srcExpr, EilOperand val, TypeRef srcType, TypeRef dstType)
    {
        if (TryUnwrapTraitTarget(s.Ctx.Resolution, dstType, out var traitH) &&
            !TryUnwrapTraitTarget(s.Ctx.Resolution, srcType, out _) &&
            TryResolveConcreteTypeOfExpr(s.Ctx.Resolution, srcExpr, out var concreteH))
        {
            var traitTok = Metadata.MetadataLowerer.GetOrCreateTypeToken(s.Ctx, traitH);
            var concreteTok = Metadata.MetadataLowerer.GetOrCreateTypeToken(s.Ctx, concreteH);
            if (!traitTok.IsNull && !concreteTok.IsNull)
            {
                uint dynTmp = s.AllocTemp(bb, dstType);
                s.Body.EmitDynMake(bb, EilPlace.Var(dynTmp), val, concreteTok, traitTok);
                return EilOperand.MoveVar(dynTmp);
            }
        }
        return val;
    }

    private static bool LowerStatement(LowerState s, ref uint bb, LocalStatement stmt)
    {
        switch (stmt)
        {
            case LocalReturnStatement ret:
                if (s.Async is { } asyncRet)
                {
                    EilOperand readyVal;
                    if (ret.Statement.Expression is { } aRetExpr)
                    {
                        readyVal = LowerExpr(s, ref bb, aRetExpr);
                        if (s.Body.IsBlockTerminated(bb))
                            return true;
                        readyVal = ApplySecondaryImplicitCast(s, ref bb, aRetExpr, readyVal);
                        var retExprType = s.Ctx.Resolution.GetExpressionType(aRetExpr) ?? TypeRef.Unresolved;
                        if (asyncRet.Info.OutputType.IsResolved && retExprType.IsResolved)
                        {
                            readyVal = TryCoerceBoxUnsized(s, bb, readyVal, retExprType, asyncRet.Info.OutputType);
                            readyVal = TryCoerceTraitFatPtr(s, bb, aRetExpr, readyVal, retExprType, asyncRet.Info.OutputType);
                        }
                    }
                    else
                    {
                        var unitTok = GetUnitTypeToken(s.Ctx);
                        uint uTmp = s.AllocTemp(bb);
                        s.Body.EmitAggTuple(bb, EilPlace.Var(uTmp), unitTok, []);
                        readyVal = EilOperand.MoveVar(uTmp);
                    }
                    if (asyncRet.ActiveEhRegions.Count > 0)
                    {
                        foreach (var region in asyncRet.ActiveEhRegions)
                        {
                            if (region.FinallyBlock is not null && !region.InFinally)
                            {
                                s.TryDepth++;
                                _ = LowerBlockExpr(s, ref bb, region.FinallyBlock);
                                s.TryDepth--;
                            }
                        }
                    }
                    if (!s.Body.IsBlockTerminated(bb))
                        AsyncLowerer.EmitReturnReady(s, bb, readyVal);
                    return true;
                }
                if (ret.Statement.Expression is { } retExpr)
                {
                    var val = LowerExpr(s, ref bb, retExpr);
                    if (!s.Body.IsBlockTerminated(bb))
                    {
                        val = ApplySecondaryImplicitCast(s, ref bb, retExpr, val);
                        uint? origMoved = GetMovedVar(val);
                        var retExprType = s.Ctx.Resolution.GetExpressionType(retExpr) ?? TypeRef.Unresolved;
                        if (s.CurrentReturnType.IsResolved && retExprType.IsResolved)
                        {
                            val = TryCoerceBoxUnsized(s, bb, val, retExprType, s.CurrentReturnType);
                            val = TryCoerceTraitFatPtr(s, bb, retExpr, val, retExprType, s.CurrentReturnType);
                        }
                        s.EmitScopeExitNoPop(bb, s.Scopes.Count, excludeVar: origMoved);
                        s.Body.EmitRet(bb, val);
                    }
                }
                else
                {
                    if (!s.Body.IsBlockTerminated(bb))
                    {
                        s.EmitScopeExitNoPop(bb, s.Scopes.Count);
                        EmitUnitReturn(s, bb);
                    }
                }
                return true;

            case LocalVariableDeclarationStatement varDecl:
                {
                    var decl = varDecl.Declaration.Declarator;
                    if (decl.Initializer is { } init)
                    {
                        if (decl.Identifier is TupleName tupName)
                        {
                            LowerTupleDestructuringInit(s, ref bb, varDecl.Declaration, tupName, init.Initializer);
                            return s.Body.IsBlockTerminated(bb);
                        }

                        string varName = decl.Identifier is SimpleName sn ? sn.Name.Value : decl.Identifier.ToString() ?? string.Empty;
                        uint slot = s.LocalVarSlotsBySyntax is not null && s.LocalVarSlotsBySyntax.TryGetValue(varDecl.Declaration, out uint bySyn)
                            ? bySyn
                            : s.EnsureVar(bb, varName);
                        var singleRhs = LowerExpr(s, ref bb, init.Initializer);
                        if (!s.Body.IsBlockTerminated(bb))
                        {
                            var rhsType = s.Ctx.Resolution.GetExpressionType(init.Initializer) ?? TypeRef.Unresolved;
                            if (s.VarTypes.TryGetValue(slot, out var dstVarType) && dstVarType.IsResolved && rhsType.IsResolved)
                            {
                                singleRhs = TryCoerceBoxUnsized(s, bb, singleRhs, rhsType, dstVarType);
                                singleRhs = TryCoerceTraitFatPtr(s, bb, init.Initializer, singleRhs, rhsType, dstVarType);
                            }
                            s.Body.EmitAssignInit(bb, EilPlace.Var(slot), singleRhs);
                            if (s.Generator is { } genInit && genInit.OwningInitFlags.TryGetValue(slot, out var initFlagTok))
                            {
                                var initPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = initFlagTok });
                                s.Body.EmitAssign(bb, initPlace, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 1)));
                            }
                            if (s.Async is { } asyncInit && asyncInit.OwningInitFlags.TryGetValue(slot, out var aInitFlagTok))
                            {
                                var initPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = aInitFlagTok });
                                s.Body.EmitAssign(bb, initPlace, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 1)));
                            }
                            if (TryGetGeneratorInfoForExpr(s, init.Initializer, out var initGen, out var initGenArgs))
                            {
                                s.GeneratorVarSlots[slot] = initGen;
                                s.GeneratorVarTypeArgs[slot] = initGenArgs;
                            }
                            else
                            {
                                s.GeneratorVarSlots.Remove(slot);
                                s.GeneratorVarTypeArgs.Remove(slot);
                            }
                            RegisterLocalDropIfNeeded(s, bb, slot);
                        }
                    }
                    return s.Body.IsBlockTerminated(bb);
                }

            case LocalExpressionStatement exprStmt:
                _ = LowerExpr(s, ref bb, exprStmt.Expression);
                return s.Body.IsBlockTerminated(bb);

            case LocalThrowStatement throwStmt:
                {
                    var exc = throwStmt.Statement.Expression is { } ex
                        ? LowerExpr(s, ref bb, ex)
                        : EilOperand.Constant(EilConst.Null(s.Ctx.I32TypeToken));
                    if (!s.Body.IsBlockTerminated(bb))
                        s.Body.EmitThrow(bb, exc);
                    return true;
                }

            case LocalLabelStatement lbl:
                {
                    uint labelBb = GetOrCreateLabelBlock(s, lbl.Identifier.Value);
                    if (!s.Body.IsBlockTerminated(bb))
                        s.Body.EmitBr(bb, labelBb);
                    bb = labelBb;
                    return false;
                }

            case LocalGotoStatement gt:
                {
                    uint targetBb = GetOrCreateLabelBlock(s, gt.Identifier.Value);
                    if (!s.Body.IsBlockTerminated(bb))
                        s.Body.EmitBr(bb, targetBb);
                    return true;
                }

            case LocalYieldStatement yld:
                if (s.Generator is { } gen)
                {
                    if (yld.IsBreak)
                    {
                        // Run enclosing finally blocks innermost-to-outermost (skipping any finally we are already inside).
                        if (gen.ActiveEhRegions.Count > 0)
                        {
                            foreach (var region in gen.ActiveEhRegions)
                            {
                                if (region.FinallyBlock is not null && !region.InFinally)
                                {
                                    s.TryDepth++;
                                    _ = LowerBlockExpr(s, ref bb, region.FinallyBlock);
                                    s.TryDepth--;
                                }
                            }
                        }
                        if (!s.Body.IsBlockTerminated(bb))
                            s.Body.EmitBr(bb, gen.DoneBb);
                        return true;
                    }
                    EilOperand yieldVal;
                    if (yld.Expression is not null)
                    {
                        yieldVal = LowerExpr(s, ref bb, yld.Expression);
                        if (s.Body.IsBlockTerminated(bb))
                            return true;
                    }
                    else
                    {
                        var unitTok = GetUnitTypeToken(s.Ctx);
                        uint u = s.AllocTemp(bb);
                        s.Body.EmitAggStruct(bb, EilPlace.Var(u), unitTok, []);
                        yieldVal = EilOperand.MoveVar(u);
                    }
                    int stateId = gen.NextStateId++;
                    uint resumeBb = s.Body.DefineBlock();
                    gen.ResumeCases.Add((stateId, resumeBb));

                    if (gen.ActiveEhRegions.Count > 0)
                    {
                        var finList = new List<BlockExpression>();
                        foreach (var region in gen.ActiveEhRegions)
                        {
                            if (region.FinallyBlock is not null && !region.InFinally)
                                finList.Add(region.FinallyBlock);
                        }
                        if (finList.Count > 0)
                            gen.YieldFinallyChains[stateId] = [.. finList];
                    }

                    GeneratorLowerer.SaveHoistedSlots(s, bb);
                    var statePlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = gen.Info.StateFieldToken });
                    s.Body.EmitAssign(bb, statePlace, EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, stateId)));

                    uint someTmp = s.AllocTemp(bb);
                    s.Body.EmitAggVariant(bb, EilPlace.Var(someTmp), gen.Info.SomeVariantToken, [yieldVal]);
                    s.Body.EmitRet(bb, EilOperand.MoveVar(someTmp));

                    bb = resumeBb;
                    GeneratorLowerer.ReloadHoistedSlots(s, bb, paramsOnly: false);
                    return false;
                }
                s.Ctx.Diagnostics.ReportUnsupportedYield(yld.GetSpan() ?? default, yld.GetSource());
                return false;

            case LocalEmptyStatement:
                if (!s.Body.IsBlockTerminated(bb))
                    s.Body.EmitNop(bb);
                return false;

            case LocalConditionalDirectiveStatement condStmt:
                return LowerConditionalDirective(s, ref bb, condStmt);

            default:
                s.Ctx.Diagnostics.ReportUnloweredStatement(stmt.GetType().Name, stmt.GetSpan() ?? default, stmt.GetSource());
                if (!s.Body.IsBlockTerminated(bb))
                    s.Body.EmitNop(bb);
                return false;
        }
    }

    private static EilOperand LowerBlockExpr(LowerState s, ref uint bb, BlockExpression block)
    {
        s.PushScope();
        foreach (var local in block.Locals)
        {
            if (local is LocalStatement st && (LowerStatement(s, ref bb, st) || s.Body.IsBlockTerminated(bb)))
            {
                s.PopScopeOnly();
                return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
            }
        }
        var result = block.FinalExpression is { } finalExpr
            ? LowerExpr(s, ref bb, finalExpr)
            : EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));

        if (!s.Body.IsBlockTerminated(bb))
            s.EmitScopeExit(bb, 1, excludeVar: GetMovedVar(result));
        else
            s.PopScopeOnly();
        return result;
    }

    private static uint? GetMovedVar(EilOperand op) =>
        op.Kind is EilOperandKind.Move or EilOperandKind.Copy or EilOperandKind.CopyOrMove &&
        op.Place.RootKind == EilPlaceRootKind.Var &&
        (op.Place.Projections is null || op.Place.Projections.Length == 0)
            ? op.Place.VarIndex
            : null;

    private static bool LowerConditionalDirective(LowerState s, ref uint bb, LocalConditionalDirectiveStatement condStmt)
    {
        uint? mergeBb = null;
        uint GetMergeBb() => mergeBb ??= s.Body.DefineBlock();
        bool hasElse = false;
        bool anyReachedMerge = false;
        bool definitelyTerminated = false;

        foreach (var br in condStmt.Branches)
        {
            if (definitelyTerminated)
                break;

            if (br.Condition is null)
            {
                hasElse = true;
                s.PushScope();
                bool term = false;
                foreach (var inner in br.Statements)
                {
                    if (LowerStatement(s, ref bb, inner) || s.Body.IsBlockTerminated(bb))
                    {
                        term = true;
                        break;
                    }
                }
                if (!term && !s.Body.IsBlockTerminated(bb))
                {
                    s.EmitScopeExit(bb, 1);
                    s.Body.EmitBr(bb, GetMergeBb());
                    anyReachedMerge = true;
                }
                else
                {
                    s.PopScopeOnly();
                }
                break;
            }

            var condOp = LowerConditionalCondition(s, ref bb, br.Condition);
            if (condOp.Kind == EilOperandKind.Const && condOp.Const.Kind == EilConstKind.Int)
            {
                if (condOp.Const.IntValue != 0)
                {
                    s.PushScope();
                    bool term = false;
                    foreach (var inner in br.Statements)
                    {
                        if (LowerStatement(s, ref bb, inner) || s.Body.IsBlockTerminated(bb))
                        {
                            term = true;
                            break;
                        }
                    }
                    if (!term && !s.Body.IsBlockTerminated(bb))
                    {
                        s.EmitScopeExit(bb, 1);
                        s.Body.EmitBr(bb, GetMergeBb());
                        anyReachedMerge = true;
                    }
                    else
                    {
                        s.PopScopeOnly();
                        definitelyTerminated = true;
                    }
                    hasElse = true; // short-circuited remaining branches
                    break;
                }
                continue;
            }

            uint thenBb = s.Body.DefineBlock();
            uint nextBb = s.Body.DefineBlock();
            s.Body.EmitBrIf(bb, condOp, thenBb, nextBb);

            uint curThen = thenBb;
            s.PushScope();
            bool thenTerm = false;
            foreach (var inner in br.Statements)
            {
                if (LowerStatement(s, ref curThen, inner) || s.Body.IsBlockTerminated(curThen))
                {
                    thenTerm = true;
                    break;
                }
            }
            if (!thenTerm && !s.Body.IsBlockTerminated(curThen))
            {
                s.EmitScopeExit(curThen, 1);
                s.Body.EmitBr(curThen, GetMergeBb());
                anyReachedMerge = true;
            }
            else
            {
                s.PopScopeOnly();
            }

            bb = nextBb;
        }

        if (!hasElse && !s.Body.IsBlockTerminated(bb))
        {
            s.Body.EmitBr(bb, GetMergeBb());
            anyReachedMerge = true;
        }

        if (anyReachedMerge && mergeBb is { } mbb)
        {
            bb = mbb;
            return false;
        }
        return true;
    }

    private static EilOperand LowerConditionalCondition(LowerState s, ref uint bb, ConditionalCondition cond)
    {
        switch (cond)
        {
            case LiteralConditionalCondition lit:
                return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, lit.Value ? 1 : 0));

            case ParenConditionalCondition paren:
                return LowerConditionalCondition(s, ref bb, paren.Inner);

            case SymbolConditionalCondition sym:
                if (s.LocalDefines is not null && s.LocalDefines.TryGetValue(sym.Name.Value, out bool localVal))
                    return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, localVal ? 1 : 0));
                {
                    uint usOff = s.Ctx.Builder.UserStrings.Add(sym.Name.Value);
                    uint tmp = s.AllocTemp(bb);
                    s.Body.EmitTargetDefined(bb, EilPlace.Var(tmp), usOff);
                    return EilOperand.CopyVar(tmp);
                }

            case NotConditionalCondition notCond:
                {
                    var inner = LowerConditionalCondition(s, ref bb, notCond.Operand);
                    if (inner.Kind == EilOperandKind.Const && inner.Const.Kind == EilConstKind.Int)
                        return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, inner.Const.IntValue == 0 ? 1 : 0));
                    uint res = s.AllocTemp(bb);
                    uint tBb = s.Body.DefineBlock();
                    uint fBb = s.Body.DefineBlock();
                    uint doneBb = s.Body.DefineBlock();
                    s.Body.EmitBrIf(bb, inner, fBb, tBb);
                    s.Body.EmitAssignInit(tBb, EilPlace.Var(res), EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 1)));
                    s.Body.EmitBr(tBb, doneBb);
                    s.Body.EmitAssignInit(fBb, EilPlace.Var(res), EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0)));
                    s.Body.EmitBr(fBb, doneBb);
                    bb = doneBb;
                    return EilOperand.CopyVar(res);
                }

            case BinaryConditionalCondition bin:
                {
                    bool isAnd = bin.OperatorToken.Kind == TokenKind.AmpersandAmpersand;
                    var left = LowerConditionalCondition(s, ref bb, bin.Left);
                    if (left.Kind == EilOperandKind.Const && left.Const.Kind == EilConstKind.Int)
                    {
                        bool lv = left.Const.IntValue != 0;
                        if (isAnd)
                            return lv ? LowerConditionalCondition(s, ref bb, bin.Right) : EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0));
                        return lv ? EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 1)) : LowerConditionalCondition(s, ref bb, bin.Right);
                    }
                    uint res = s.AllocTemp(bb);
                    uint rhsBb = s.Body.DefineBlock();
                    uint shortBb = s.Body.DefineBlock();
                    uint doneBb = s.Body.DefineBlock();
                    s.Body.EmitBrIf(bb, left, isAnd ? rhsBb : shortBb, isAnd ? shortBb : rhsBb);

                    uint curRhs = rhsBb;
                    var right = LowerConditionalCondition(s, ref curRhs, bin.Right);
                    s.Body.EmitAssignInit(curRhs, EilPlace.Var(res), right);
                    s.Body.EmitBr(curRhs, doneBb);

                    s.Body.EmitAssignInit(shortBb, EilPlace.Var(res), EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, isAnd ? 0 : 1)));
                    s.Body.EmitBr(shortBb, doneBb);

                    bb = doneBb;
                    return EilOperand.CopyVar(res);
                }

            default:
                return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0));
        }
    }

    private static void EmitConditionIsBindings(LowerState s, ref uint bb, Expression condition)
    {
        switch (condition)
        {
            case ParenthesizedExpression paren:
                EmitConditionIsBindings(s, ref bb, paren.Expression);
                break;
            case BinaryExpression bin when bin.OperatorToken.Kind == TokenKind.AmpersandAmpersand:
                EmitConditionIsBindings(s, ref bb, bin.LeftExpression);
                EmitConditionIsBindings(s, ref bb, bin.RightExpression);
                break;
            case IsExpression isExpr when isExpr.PatternBinding is not null:
                {
                    var res = s.Ctx.Resolution;
                    if (!res.ResolvedTree.TryGetIsCheckInfo(isExpr, out var isInfo) || isInfo.BindingHandle == default)
                        break;
                    if (!s.VarByHandle.TryGetValue(isInfo.BindingHandle, out uint dstSlot))
                        break;
                    var srcVal = LowerExpr(s, ref bb, isExpr.Expression);
                    if (s.Body.IsBlockTerminated(bb))
                        break;
                    var targetTok = ResolveTypeToken(s.Ctx, isExpr.Type, s.IsOpenGeneric);
                    if (isInfo.StaticResult == true)
                    {
                        s.Body.EmitAssignInit(bb, EilPlace.Var(dstSlot), srcVal);
                    }
                    else if (isInfo.IsDerefValueBinding)
                    {
                        uint ptrTmp = s.AllocTemp(bb);
                        s.Body.EmitCast(bb, EilOpCode.CastDowncast, EilPlace.Var(ptrTmp), srcVal, targetTok, extraFlag: 0);
                        s.Body.EmitAssignInit(bb, EilPlace.Var(dstSlot), EilOperand.Copy(EilPlace.Var(ptrTmp, EilPlaceProj.DerefPtr())));
                    }
                    else
                    {
                        s.Body.EmitCast(bb, EilOpCode.CastDowncast, EilPlace.Var(dstSlot), srcVal, targetTok, extraFlag: 0);
                    }
                    break;
                }
        }
    }

    private static EilOperand LowerIfExpr(LowerState s, ref uint bb, IfExpression ifExpr)
    {
        // Compile-time `const if` folding in concrete bodies.
        if (!s.IsOpenGeneric && s.Ctx.Resolution.ResolvedTree.TryGetConstIfBranchDecision(ifExpr, out bool thenTaken))
        {
            if (thenTaken)
                return LowerExpr(s, ref bb, ifExpr.ThenExpression);
            if (ifExpr.ElseExpression is { } constElse)
                return LowerExpr(s, ref bb, constElse.Expression);
            var unitTok = GetUnitTypeToken(s.Ctx);
            uint u = s.AllocTemp(bb);
            s.Body.EmitAggStruct(bb, EilPlace.Var(u), unitTok, []);
            return EilOperand.MoveVar(u);
        }

        var cond = LowerExpr(s, ref bb, ifExpr.Condition);
        if (s.Body.IsBlockTerminated(bb))
            return cond;

        bool isUnitIf = s.Ctx.Resolution.GetExpressionType(ifExpr) is { IsEmptyTuple: true } ||
                        (ifExpr.ElseExpression is null &&
                         (s.Ctx.Resolution.GetExpressionType(ifExpr) is null or { IsUnresolved: true }));
        uint thenBb = s.Body.DefineBlock();

        if (ifExpr.ElseExpression is null)
        {
            uint joinBb = s.Body.DefineBlock();
            s.Body.EmitBrIf(bb, cond, thenBb, joinBb);

            uint curThenOnly = thenBb;
            EmitConditionIsBindings(s, ref curThenOnly, ifExpr.Condition);
            _ = LowerExpr(s, ref curThenOnly, ifExpr.ThenExpression);
            if (!s.Body.IsBlockTerminated(curThenOnly))
                s.Body.EmitBr(curThenOnly, joinBb);

            bb = joinBb;
            return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
        }

        uint resultVar = isUnitIf ? 0 : s.AllocTemp(bb);
        uint elseBb = s.Body.DefineBlock();
        s.Body.EmitBrIf(bb, cond, thenBb, elseBb);

        uint curThen = thenBb;
        EmitConditionIsBindings(s, ref curThen, ifExpr.Condition);
        var thenVal = LowerExpr(s, ref curThen, ifExpr.ThenExpression);
        bool thenTerminated = s.Body.IsBlockTerminated(curThen);
        if (!thenTerminated && !isUnitIf)
            thenVal = ApplySecondaryImplicitCast(s, ref curThen, ifExpr.ThenExpression, thenVal);

        uint curElse = elseBb;
        var elseVal = LowerExpr(s, ref curElse, ifExpr.ElseExpression.Expression);
        bool elseTerminated = s.Body.IsBlockTerminated(curElse);
        if (!elseTerminated && !isUnitIf)
            elseVal = ApplySecondaryImplicitCast(s, ref curElse, ifExpr.ElseExpression.Expression, elseVal);

        if (!thenTerminated || !elseTerminated)
        {
            uint joinBb = s.Body.DefineBlock();
            if (!thenTerminated)
            {
                if (!isUnitIf)
                    s.Body.EmitAssignInit(curThen, EilPlace.Var(resultVar), thenVal);
                s.Body.EmitBr(curThen, joinBb);
            }
            if (!elseTerminated)
            {
                if (!isUnitIf)
                    s.Body.EmitAssignInit(curElse, EilPlace.Var(resultVar), elseVal);
                s.Body.EmitBr(curElse, joinBb);
            }
            bb = joinBb;
        }
        else
        {
            bb = curElse;
        }
        return isUnitIf
            ? EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)))
            : EilOperand.MoveVar(resultVar);
    }

    private static EilOperand LowerWhileExpr(LowerState s, ref uint bb, WhileExpression whileExpr)
    {
        uint headBb = s.Body.DefineBlock();
        s.Body.EmitBr(bb, headBb);

        uint curHead = headBb;
        var cond = LowerExpr(s, ref curHead, whileExpr.Condition);
        if (s.Body.IsBlockTerminated(curHead))
        {
            bb = curHead;
            return cond;
        }

        uint bodyBb = s.Body.DefineBlock();
        uint exitBb = s.Body.DefineBlock();
        s.Body.EmitBrIf(curHead, cond, bodyBb, exitBb);

        s.Loops.Push((headBb, exitBb, s.Scopes.Count));
        uint curBody = bodyBb;
        _ = LowerExpr(s, ref curBody, whileExpr.Body);
        if (!s.Body.IsBlockTerminated(curBody))
            s.Body.EmitBr(curBody, headBb);
        s.Loops.Pop();

        bb = exitBb;
        var unitTok = GetUnitTypeToken(s.Ctx);
        if (!unitTok.IsNull)
        {
            uint u = s.AllocTemp(bb);
            s.Body.EmitAggStruct(bb, EilPlace.Var(u), unitTok, []);
            return EilOperand.MoveVar(u);
        }
        return EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, 0));
    }

    private static bool TryGetGeneratorInfoForExpr(
        LowerState s,
        Expression expr,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out GeneratorLoweringInfo? info,
        out IReadOnlyList<TypeRef>? typeArgs)
    {
        info = null;
        typeArgs = null;
        if (s.Ctx.Generators.Count == 0)
            return false;
        while (expr is ParenthesizedExpression p)
            expr = p.Expression;

        var res = s.Ctx.Resolution;
        if (expr is CallExpression call)
        {
            SymbolHandle calleeHandle = default;
            if (!res.ResolvedTree.TryGetReference(call, out calleeHandle) &&
                !res.ResolvedTree.TryGetReference(call.Callee, out calleeHandle) &&
                call.Callee is MemberAccessExpression ma)
            {
                res.ResolvedTree.TryGetReference(ma, out calleeHandle);
            }
            if (calleeHandle != default &&
                s.Ctx.SymbolTokens.TryGetValue(calleeHandle, out var fnTok) &&
                s.Ctx.Generators.TryGetValue(fnTok, out info))
            {
                if (info.IsOpenGeneric)
                {
                    var boundRecv = call.Callee is MemberAccessExpression rma
                        ? res.GetExpressionType(rma.Expression) ?? TypeRef.Unresolved
                        : TypeRef.Unresolved;
                    typeArgs = CollectCallTypeArgs(res, call, calleeHandle, boundRecv);
                }
                return true;
            }
        }
        else if (expr is IdentifierNameExpression id)
        {
            if (res.ResolvedTree.TryGetReference(id, out var vh) &&
                s.VarByHandle.TryGetValue(vh, out uint slotByH) &&
                s.GeneratorVarSlots.TryGetValue(slotByH, out info))
            {
                s.GeneratorVarTypeArgs.TryGetValue(slotByH, out typeArgs);
                return true;
            }
            if (s.VarSlots.TryGetValue(id.Identifier.Value, out uint slotByName) &&
                s.GeneratorVarSlots.TryGetValue(slotByName, out info))
            {
                s.GeneratorVarTypeArgs.TryGetValue(slotByName, out typeArgs);
                return true;
            }
        }
        return false;
    }

    private static SymbolHandle FindAsyncTraitMethod(ResolutionContext res, TypeRef targetType, string shortName, string qualifiedName)
    {
        var unwrapped = targetType;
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

        if (unwrapped.Handle is not { } rawH)
            return default;
        var uH = res.UnwrapAlias(rawH);

        static SymbolHandle SearchScope(Scope? sc, string sName, string qName)
        {
            if (sc is null) return default;
            foreach (var (mh, ms) in sc.Symbols)
            {
                if (ms is FunctionSymbol m && (m.Name.Text == sName || m.Name.Text == qName))
                    return mh;
            }
            return default;
        }

        // Handle generic parameter bounded by Future<T> / AsyncIterator<T>.
        if (res.GetGenericParameterSymbol(uH) is { } gp)
        {
            foreach (var constraint in gp.Constraints)
            {
                var found = FindAsyncTraitMethod(res, constraint, shortName, qualifiedName);
                if (found != default)
                    return found;
            }
            return default;
        }

        var sym = res.GetTypeSymbol(uH);
        if (sym is null)
            return default;

        var direct = SearchScope(sym.EnclosingScope.GetChildScope(uH), shortName, qualifiedName);
        if (direct != default)
            return direct;

        foreach (var ext in res.ExtensionSymbols)
        {
            if (ext.TargetTypeHandle is not { } eth || res.UnwrapAlias(eth) != uH)
                continue;
            foreach (var (mh, ms) in ext.Scope.Symbols)
            {
                if (ms is FunctionSymbol m && (m.Name.Text == shortName || m.Name.Text == qualifiedName))
                    return mh;
            }
        }
        return default;
    }

    private static TypeRef ExtractSubstitutedPollOutput(ResolutionContext res, TypeRef targetType, FunctionSymbol pollFnSym)
    {
        var retType = pollFnSym.ReturnType;
        var unwrapped = TypeRef.UnwrapDyn(targetType);
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType or OpaqueSemanticType)
        {
            unwrapped = unwrapped.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                OpaqueSemanticType op => op.TargetTrait,
                _ => unwrapped
            };
        }
        if (unwrapped.SpecialType is GenericSemanticType gTarget &&
            unwrapped.Handle is { } rawH &&
            res.GetTypeSymbol(res.UnwrapAlias(rawH)) is { } tSym &&
            tSym.GenericParameters.Count == gTarget.TypeArguments.Count)
        {
            var subst = new Dictionary<SymbolHandle, TypeRef>(tSym.GenericParameters.Count);
            for (int i = 0; i < tSym.GenericParameters.Count; i++)
                subst[tSym.GenericParameters[i]] = gTarget.TypeArguments[i];
            retType = retType.Substitute(subst, context: res);
        }
        var unwrappedRet = TypeRef.UnwrapDyn(retType);
        return unwrappedRet.SpecialType is GenericSemanticType prg && prg.TypeArguments.Count >= 1
            ? prg.TypeArguments[0]
            : TypeRef.Unresolved;
    }

    private static EilOperand LowerAwaitExpr(LowerState s, ref uint bb, AwaitExpression awaitExpr)
    {
        var res = s.Ctx.Resolution;
        var futOp = LowerExpr(s, ref bb, awaitExpr.Operand);
        if (s.Body.IsBlockTerminated(bb))
            return futOp;

        var futType = res.GetExpressionType(awaitExpr.Operand) ?? TypeRef.Unresolved;
        var origFutUnwrapped = futType;
        while (origFutUnwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType)
            origFutUnwrapped = origFutUnwrapped.SpecialType is AliasSemanticType al ? al.TargetType : ((ReferenceSemanticType)origFutUnwrapped.SpecialType!).ElementType;
        AsyncLoweringInfo? directAsyncCallee = null;
        if (origFutUnwrapped.SpecialType is OpaqueSemanticType opFut &&
            s.Ctx.SymbolTokens.TryGetValue(opFut.OwnerCallable, out var opFnTok) &&
            s.Ctx.AsyncStateMachines.TryGetValue(opFnTok, out var opAsyncInfo))
        {
            directAsyncCallee = opAsyncInfo;
        }
        bool isDynReceiver = directAsyncCallee is null && (
            futType.SpecialType is DynSemanticType ||
            (futType.SpecialType is ReferenceSemanticType rf && rf.ElementType.SpecialType is DynSemanticType));
        var unwrapped = TypeRef.UnwrapDyn(futType);
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType)
            unwrapped = unwrapped.SpecialType is AliasSemanticType al ? al.TargetType : ((ReferenceSemanticType)unwrapped.SpecialType!).ElementType;
        if (directAsyncCallee is null && unwrapped.Handle is { } uhRaw && res.GetTypeSymbol(res.UnwrapAlias(uhRaw)) is { TypeKind: TypeKind.Trait })
            isDynReceiver = true;

        SymbolHandle pollMethodH = FindAsyncTraitMethod(res, unwrapped, "Poll", "Future.Poll");
        if (pollMethodH == default)
        {
            s.Ctx.Diagnostics.ReportMissingLoweringTarget("Future.Poll for await expression", awaitExpr.GetSpan() ?? default, awaitExpr.GetSource());
            return futOp;
        }

        var pollFnSym = res.GetFunctionSymbol(pollMethodH)!;
        var awaitedOutputType = res.GetExpressionType(awaitExpr) ?? ExtractSubstitutedPollOutput(res, unwrapped, pollFnSym);
        IReadOnlyList<TypeRef>? futTypeArgs = null;
        if (unwrapped.SpecialType is GenericSemanticType gFut && gFut.TypeArguments.Count > 0)
            futTypeArgs = gFut.TypeArguments;
        var resolvedPollEnumType = directAsyncCallee?.PollEnumType ?? pollFnSym.ReturnType;
        if (directAsyncCallee is null && futTypeArgs is not null &&
            unwrapped.Handle is { } gfRawH &&
            res.GetTypeSymbol(res.UnwrapAlias(gfRawH)) is { } gfSym &&
            gfSym.GenericParameters.Count == futTypeArgs.Count)
        {
            var pSubst = new Dictionary<SymbolHandle, TypeRef>(gfSym.GenericParameters.Count);
            for (int pi = 0; pi < gfSym.GenericParameters.Count; pi++)
                pSubst[gfSym.GenericParameters[pi]] = futTypeArgs[pi];
            resolvedPollEnumType = pollFnSym.ReturnType.Substitute(pSubst, context: res);
        }

        MetaToken readyVarTok = MetaToken.Null;
        long readyDisc = 0;
        var retUnwrapped = TypeRef.UnwrapDyn(pollFnSym.ReturnType);
        if (retUnwrapped.Handle is { } prH && res.GetTypeSymbol(res.UnwrapAlias(prH)) is ISumTypeSymbol pollEnum)
        {
            foreach (var vh in pollEnum.EnumVariants)
            {
                if (res.GetEnumVariantSymbol(vh) is { } ev && string.Equals(ev.Name.Text, "Ready", System.StringComparison.Ordinal))
                {
                    readyVarTok = ResolveVariantToken(s.Ctx, vh);
                    readyDisc = ev.DiscriminantValue;
                    break;
                }
            }
        }

        // True cooperative state-machine suspension inside `async func`.
        if (s.Async is { } asyncState && asyncState.SubFuturesBySyntax.TryGetValue(awaitExpr, out var sf))
        {
            var sfPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.FieldToken });
            s.Body.EmitAssignInit(bb, sfPlace, futOp);
            // If moved from a hoisted local/param, clear its init flag so Drop() / EmitReturnReady() won't double-drop it.
            if (futOp.Kind is EilOperandKind.Move or EilOperandKind.CopyOrMove or EilOperandKind.Copy &&
                futOp.Place.RootKind == EilPlaceRootKind.Var &&
                (futOp.Place.Projections is null || futOp.Place.Projections.Length == 0) &&
                asyncState.OwningInitFlags.TryGetValue(futOp.Place.VarIndex, out var srcFutFlag))
            {
                var srcFlagPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = srcFutFlag });
                s.Body.EmitAssign(bb, srcFlagPlace, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0)));
            }
            if (!sf.InitFlagFieldToken.IsNull)
            {
                var sfFlag = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.InitFlagFieldToken });
                s.Body.EmitAssign(bb, sfFlag, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 1)));
            }

            int stateId = asyncState.NextStateId++;
            uint pollBb = s.Body.DefineBlock();
            uint resumeBb = s.Body.DefineBlock();
            uint pendingBb = s.Body.DefineBlock();
            uint readyBb = s.Body.DefineBlock();
            asyncState.ResumeCases.Add((stateId, resumeBb));

            if (asyncState.ActiveEhRegions.Count > 0)
            {
                var finList = new List<BlockExpression>();
                foreach (var region in asyncState.ActiveEhRegions)
                {
                    if (region.FinallyBlock is not null && !region.InFinally)
                        finList.Add(region.FinallyBlock);
                }
                if (finList.Count > 0)
                    asyncState.AwaitFinallyChains[stateId] = [.. finList];
            }

            s.Body.EmitBr(bb, pollBb);

            // Resume block reloads hoisted locals/params and jumps directly back to pollBb.
            AsyncLowerer.ReloadHoistedSlots(s, resumeBb, paramsOnly: false);
            s.Body.EmitBr(resumeBb, pollBb);

            // Poll block forwards caller's real `cx` (param $1) to sub-future's Poll.
            uint futPtr = s.AllocTemp(pollBb);
            s.Body.EmitBorrow(pollBb, isMut: true, EilPlace.Var(futPtr), sfPlace, EilBorrowKind.AliasOrRef);
            uint pollResVar = s.AllocTemp(pollBb, resolvedPollEnumType);
            if (directAsyncCallee is not null)
                s.Body.EmitCall(pollBb, EilPlace.Var(pollResVar), directAsyncCallee.PollFuncToken, [EilOperand.MoveVar(futPtr), EilOperand.Copy(EilPlace.Var(1))]);
            else
                EmitResolvedCall(s, pollBb, EilPlace.Var(pollResVar), pollMethodH, [EilOperand.MoveVar(futPtr), EilOperand.Copy(EilPlace.Var(1))], typeArgs: futTypeArgs, isDynReceiver: isDynReceiver);
            s.Body.EmitBorrowEnd(pollBb, futPtr);

            uint discVar = s.AllocTemp(pollBb);
            s.Body.EmitAggDiscriminant(pollBb, EilPlace.Var(discVar), EilPlace.Var(pollResVar));
            s.Body.EmitSwitch(pollBb, EilOperand.MoveVar(discVar), pendingBb, [(readyDisc, readyBb)]);

            // Pending block suspends and returns Poll.Pending to the executor.
            AsyncLowerer.EmitSuspendPending(s, pendingBb, stateId);

            // Ready block extracts payload and drops the completed sub-future if owning.
            var readyPayload = EilPlace.Var(pollResVar, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = readyVarTok, Flags = 0 });
            var readyResult = s.ReadPlace(readyPayload, awaitedOutputType);
            if (!sf.InitFlagFieldToken.IsNull)
            {
                var sfFlag = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.InitFlagFieldToken });
                s.Body.EmitAssign(readyBb, sfFlag, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0)));
                s.Body.EmitDrop(readyBb, sfPlace);
            }
            bb = readyBb;
            return readyResult;
        }

        // Fallback polling loop when lowered outside an AsyncLowerer state machine.
        var futSlot = s.AllocTemp(bb, unwrapped);
        s.Body.EmitAssignInit(bb, EilPlace.Var(futSlot), futOp);

        TypeRef cxType = pollFnSym.Parameters.Count >= 2
            ? TypeRef.UnwrapDyn(res.GetParameterSymbol(pollFnSym.Parameters[1])?.Type ?? TypeRef.Unresolved)
            : TypeRef.Unresolved;
        if (cxType.SpecialType is ReferenceSemanticType cxRef)
            cxType = cxRef.ElementType;
        var cxTok = cxType.IsResolved ? ResolveTypeRefToken(s.Ctx, cxType, s.IsOpenGeneric) : s.Ctx.I32TypeToken;
        uint cxSlot = s.AllocTemp(bb, cxType);
        s.Body.EmitAssign(bb, EilPlace.Var(cxSlot), EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, cxTok)));

        uint fbPollLoopBb = s.Body.DefineBlock();
        uint fbReadyBb = s.Body.DefineBlock();
        s.Body.EmitBr(bb, fbPollLoopBb);

        uint fbFutPtr = s.AllocTemp(fbPollLoopBb);
        uint fbCxPtr = s.AllocTemp(fbPollLoopBb);
        s.Body.EmitBorrow(fbPollLoopBb, isMut: true, EilPlace.Var(fbFutPtr), EilPlace.Var(futSlot), EilBorrowKind.AliasOrRef);
        s.Body.EmitBorrow(fbPollLoopBb, isMut: true, EilPlace.Var(fbCxPtr), EilPlace.Var(cxSlot), EilBorrowKind.AliasOrRef);
        uint fbPollResVar = s.AllocTemp(fbPollLoopBb, resolvedPollEnumType);
        if (directAsyncCallee is not null)
            s.Body.EmitCall(fbPollLoopBb, EilPlace.Var(fbPollResVar), directAsyncCallee.PollFuncToken, [EilOperand.MoveVar(fbFutPtr), EilOperand.MoveVar(fbCxPtr)]);
        else
            EmitResolvedCall(s, fbPollLoopBb, EilPlace.Var(fbPollResVar), pollMethodH, [EilOperand.MoveVar(fbFutPtr), EilOperand.MoveVar(fbCxPtr)], typeArgs: futTypeArgs, isDynReceiver: isDynReceiver);
        s.Body.EmitBorrowEnd(fbPollLoopBb, fbCxPtr);
        s.Body.EmitBorrowEnd(fbPollLoopBb, fbFutPtr);

        uint fbDiscVar = s.AllocTemp(fbPollLoopBb);
        s.Body.EmitAggDiscriminant(fbPollLoopBb, EilPlace.Var(fbDiscVar), EilPlace.Var(fbPollResVar));
        s.Body.EmitSwitch(fbPollLoopBb, EilOperand.MoveVar(fbDiscVar), fbPollLoopBb, [(readyDisc, fbReadyBb)]);

        bb = fbReadyBb;
        var fbReadyPayload = EilPlace.Var(fbPollResVar, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = readyVarTok, Flags = 0 });
        var fbVal = s.ReadPlace(fbReadyPayload, awaitedOutputType);
        if (unwrapped.IsResolved && s.Classifier.RequiresDrop(unwrapped))
            s.Body.EmitDrop(bb, EilPlace.Var(futSlot));
        return fbVal;
    }

    /// <summary>Polls a <c>Future</c> operand produced by <c>(await new)</c> or <c>new await</c>.</summary>
    private static EilOperand EmitDirectAwaitOperand(
        LowerState s,
        ref uint bb,
        EilOperand futOp,
        TypeRef futType,
        TypeRef outputType,
        Maho.Text.TextSpan span,
        Maho.Text.SourceText? source,
        AsyncLoweringInfo? directAsyncCallee = null)
    {
        var res = s.Ctx.Resolution;
        bool isDynReceiver = directAsyncCallee is null && (
            futType.SpecialType is DynSemanticType ||
            (futType.SpecialType is ReferenceSemanticType rf && rf.ElementType.SpecialType is DynSemanticType));
        var unwrapped = TypeRef.UnwrapDyn(futType);
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType)
            unwrapped = unwrapped.SpecialType is AliasSemanticType al ? al.TargetType : ((ReferenceSemanticType)unwrapped.SpecialType!).ElementType;
        if (directAsyncCallee is null && unwrapped.Handle is { } uhRaw && res.GetTypeSymbol(res.UnwrapAlias(uhRaw)) is { TypeKind: TypeKind.Trait })
            isDynReceiver = true;

        SymbolHandle pollMethodH = default;
        FunctionSymbol? pollFnSym = null;
        if (directAsyncCallee is null)
        {
            pollMethodH = FindAsyncTraitMethod(res, unwrapped, "Poll", "Future.Poll");
            if (pollMethodH == default)
            {
                s.Ctx.Diagnostics.ReportMissingLoweringTarget("Future.Poll for await expression", span, source);
                return futOp;
            }
            pollFnSym = res.GetFunctionSymbol(pollMethodH)!;
        }

        var awaitedOutputType = outputType.IsResolved
            ? outputType
            : (directAsyncCallee is not null ? directAsyncCallee.OutputType : ExtractSubstitutedPollOutput(res, unwrapped, pollFnSym!));
        IReadOnlyList<TypeRef>? futTypeArgs = directAsyncCallee is null && unwrapped.SpecialType is GenericSemanticType gFut && gFut.TypeArguments.Count > 0
            ? gFut.TypeArguments
            : null;
        var resolvedPollEnumType = directAsyncCallee?.PollEnumType ?? pollFnSym!.ReturnType;
        if (directAsyncCallee is null && futTypeArgs is not null &&
            unwrapped.Handle is { } gfRawH &&
            res.GetTypeSymbol(res.UnwrapAlias(gfRawH)) is { } gfSym &&
            gfSym.GenericParameters.Count == futTypeArgs.Count)
        {
            var pSubst = new Dictionary<SymbolHandle, TypeRef>(gfSym.GenericParameters.Count);
            for (int pi = 0; pi < gfSym.GenericParameters.Count; pi++)
                pSubst[gfSym.GenericParameters[pi]] = futTypeArgs[pi];
            resolvedPollEnumType = pollFnSym!.ReturnType.Substitute(pSubst, context: res);
        }

        MetaToken readyVarTok = directAsyncCallee?.ReadyVariantToken ?? MetaToken.Null;
        long readyDisc = directAsyncCallee?.ReadyDiscriminant ?? 0;
        if (directAsyncCallee is null &&
            TypeRef.UnwrapDyn(pollFnSym!.ReturnType).Handle is { } prH &&
            res.GetTypeSymbol(res.UnwrapAlias(prH)) is ISumTypeSymbol pollEnum)
        {
            foreach (var vh in pollEnum.EnumVariants)
            {
                if (res.GetEnumVariantSymbol(vh) is { } ev && string.Equals(ev.Name.Text, "Ready", System.StringComparison.Ordinal))
                {
                    readyVarTok = ResolveVariantToken(s.Ctx, vh);
                    readyDisc = ev.DiscriminantValue;
                    break;
                }
            }
        }

        var futSlot = directAsyncCallee is not null ? s.AllocTemp(bb) : s.AllocTemp(bb, unwrapped);
        s.Body.EmitAssignInit(bb, EilPlace.Var(futSlot), futOp);

        TypeRef cxType = directAsyncCallee is not null
            ? directAsyncCallee.ContextType
            : (pollFnSym!.Parameters.Count >= 2
                ? TypeRef.UnwrapDyn(res.GetParameterSymbol(pollFnSym.Parameters[1])?.Type ?? TypeRef.Unresolved)
                : TypeRef.Unresolved);
        if (cxType.SpecialType is ReferenceSemanticType cxRef)
            cxType = cxRef.ElementType;
        var cxTok = cxType.IsResolved ? ResolveTypeRefToken(s.Ctx, cxType, s.IsOpenGeneric) : s.Ctx.I32TypeToken;
        uint cxSlot = s.AllocTemp(bb, cxType);
        s.Body.EmitAssign(bb, EilPlace.Var(cxSlot), EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, cxTok)));

        uint fbPollLoopBb = s.Body.DefineBlock();
        uint fbReadyBb = s.Body.DefineBlock();
        s.Body.EmitBr(bb, fbPollLoopBb);

        uint fbFutPtr = s.AllocTemp(fbPollLoopBb);
        uint fbCxPtr = s.AllocTemp(fbPollLoopBb);
        s.Body.EmitBorrow(fbPollLoopBb, isMut: true, EilPlace.Var(fbFutPtr), EilPlace.Var(futSlot), EilBorrowKind.AliasOrRef);
        s.Body.EmitBorrow(fbPollLoopBb, isMut: true, EilPlace.Var(fbCxPtr), EilPlace.Var(cxSlot), EilBorrowKind.AliasOrRef);
        uint fbPollResVar = s.AllocTemp(fbPollLoopBb, resolvedPollEnumType);
        if (directAsyncCallee is not null)
            s.Body.EmitCall(fbPollLoopBb, EilPlace.Var(fbPollResVar), directAsyncCallee.PollFuncToken, [EilOperand.MoveVar(fbFutPtr), EilOperand.MoveVar(fbCxPtr)]);
        else
            EmitResolvedCall(s, fbPollLoopBb, EilPlace.Var(fbPollResVar), pollMethodH, [EilOperand.MoveVar(fbFutPtr), EilOperand.MoveVar(fbCxPtr)], typeArgs: futTypeArgs, isDynReceiver: isDynReceiver);
        s.Body.EmitBorrowEnd(fbPollLoopBb, fbCxPtr);
        s.Body.EmitBorrowEnd(fbPollLoopBb, fbFutPtr);

        uint fbDiscVar = s.AllocTemp(fbPollLoopBb);
        s.Body.EmitAggDiscriminant(fbPollLoopBb, EilPlace.Var(fbDiscVar), EilPlace.Var(fbPollResVar));
        s.Body.EmitSwitch(fbPollLoopBb, EilOperand.MoveVar(fbDiscVar), fbPollLoopBb, [(readyDisc, fbReadyBb)]);

        bb = fbReadyBb;
        var fbReadyPayload = EilPlace.Var(fbPollResVar, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = readyVarTok, Flags = 0 });
        var fbVal = s.ReadPlace(fbReadyPayload, awaitedOutputType);
        if (directAsyncCallee is not null && !directAsyncCallee.DropFuncToken.IsNull)
            s.Body.EmitDrop(bb, EilPlace.Var(futSlot));
        else if (directAsyncCallee is null && unwrapped.IsResolved && s.Classifier.RequiresDrop(unwrapped))
            s.Body.EmitDrop(bb, EilPlace.Var(futSlot));
        return fbVal;
    }

    private static EilOperand LowerForExpr(LowerState s, ref uint bb, ForExpression forExpr)
    {
        var res = s.Ctx.Resolution;
        var unitTok = GetUnitTypeToken(s.Ctx);

        if (forExpr.IsAwait)
        {
            var streamOp = LowerExpr(s, ref bb, forExpr.Collection);
            if (s.Body.IsBlockTerminated(bb))
                return streamOp;

            var rawStreamType = res.GetExpressionType(forExpr.Collection) ?? TypeRef.Unresolved;
            bool isDynStream = rawStreamType.SpecialType is DynSemanticType ||
                (rawStreamType.SpecialType is ReferenceSemanticType srf && srf.ElementType.SpecialType is DynSemanticType);
            var streamType = TypeRef.UnwrapDyn(rawStreamType);
            while (streamType.SpecialType is AliasSemanticType or ReferenceSemanticType)
                streamType = streamType.SpecialType is AliasSemanticType al ? al.TargetType : ((ReferenceSemanticType)streamType.SpecialType!).ElementType;
            if (streamType.Handle is { } suh && res.GetTypeSymbol(res.UnwrapAlias(suh)) is { TypeKind: TypeKind.Trait })
                isDynStream = true;

            SymbolHandle pollNextH = FindAsyncTraitMethod(res, streamType, "PollNext", "AsyncIterator.PollNext");
            if (pollNextH == default)
            {
                s.Ctx.Diagnostics.ReportMissingLoweringTarget("AsyncIterator.PollNext for 'for await' loop", forExpr.GetSpan() ?? default, forExpr.GetSource());
                uint emptyU = s.AllocTemp(bb);
                s.Body.EmitAggStruct(bb, EilPlace.Var(emptyU), unitTok, []);
                return EilOperand.MoveVar(emptyU);
            }

            var pollFnSym = res.GetFunctionSymbol(pollNextH)!;
            MetaToken readyTok = MetaToken.Null;
            long readyDisc = 0;
            MetaToken someTok = MetaToken.Null;
            long someDisc = 0;
            if (TypeRef.UnwrapDyn(pollFnSym.ReturnType).Handle is { } prH && res.GetTypeSymbol(res.UnwrapAlias(prH)) is ISumTypeSymbol pollEnum)
            {
                foreach (var vh in pollEnum.EnumVariants)
                {
                    if (res.GetEnumVariantSymbol(vh) is { } ev && string.Equals(ev.Name.Text, "Ready", System.StringComparison.Ordinal))
                    {
                        readyTok = ResolveVariantToken(s.Ctx, vh);
                        readyDisc = ev.DiscriminantValue;
                        break;
                    }
                }
            }
            if (res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH) && res.GetTypeSymbol(optH) is ISumTypeSymbol optEnum)
            {
                foreach (var vh in optEnum.EnumVariants)
                {
                    if (res.GetEnumVariantSymbol(vh) is { } ev && string.Equals(ev.Name.Text, "Some", System.StringComparison.Ordinal))
                    {
                        someTok = ResolveVariantToken(s.Ctx, vh);
                        someDisc = ev.DiscriminantValue;
                        break;
                    }
                }
            }

            var optType = ExtractSubstitutedPollOutput(res, streamType, pollFnSym);
            IReadOnlyList<TypeRef>? streamTypeArgs = null;
            if (streamType.SpecialType is GenericSemanticType gStream && gStream.TypeArguments.Count > 0)
                streamTypeArgs = gStream.TypeArguments;
            var resolvedStreamPollType = pollFnSym.ReturnType;
            if (streamTypeArgs is not null &&
                streamType.Handle is { } gsRawH &&
                res.GetTypeSymbol(res.UnwrapAlias(gsRawH)) is { } gsSym &&
                gsSym.GenericParameters.Count == streamTypeArgs.Count)
            {
                var spSubst = new Dictionary<SymbolHandle, TypeRef>(gsSym.GenericParameters.Count);
                for (int pi = 0; pi < gsSym.GenericParameters.Count; pi++)
                    spSubst[gsSym.GenericParameters[pi]] = streamTypeArgs[pi];
                resolvedStreamPollType = pollFnSym.ReturnType.Substitute(spSubst, context: res);
            }
            var itemType = optType.SpecialType is GenericSemanticType optGen && optGen.TypeArguments.Count >= 1
                ? optGen.TypeArguments[0]
                : (optType.SpecialType is OptionalSemanticType optSem ? optSem.ElementType : TypeRef.Unresolved);

            uint headBb = s.Body.DefineBlock();
            uint readyBb = s.Body.DefineBlock();
            uint bodyBb = s.Body.DefineBlock();
            uint exitBb = s.Body.DefineBlock();

            bool isAsyncSm = s.Async is not null && s.Async.SubFuturesBySyntax.ContainsKey(forExpr);
            if (isAsyncSm)
            {
                var asyncState = s.Async!;
                var sf = asyncState.SubFuturesBySyntax[forExpr];
                var sfPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.FieldToken });
                s.Body.EmitAssignInit(bb, sfPlace, streamOp);
                // If moved from a hoisted local/param, clear its init flag so Drop() / EmitReturnReady() won't double-drop it.
                if (streamOp.Kind is EilOperandKind.Move or EilOperandKind.CopyOrMove or EilOperandKind.Copy &&
                    streamOp.Place.RootKind == EilPlaceRootKind.Var &&
                    (streamOp.Place.Projections is null || streamOp.Place.Projections.Length == 0) &&
                    asyncState.OwningInitFlags.TryGetValue(streamOp.Place.VarIndex, out var srcStreamFlag))
                {
                    var srcFlagPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = srcStreamFlag });
                    s.Body.EmitAssign(bb, srcFlagPlace, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0)));
                }
                if (!sf.InitFlagFieldToken.IsNull)
                {
                    var sfFlag = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.InitFlagFieldToken });
                    s.Body.EmitAssign(bb, sfFlag, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 1)));
                }

                int stateId = asyncState.NextStateId++;
                uint resumeBb = s.Body.DefineBlock();
                uint pendingBb = s.Body.DefineBlock();
                asyncState.ResumeCases.Add((stateId, resumeBb));

                if (asyncState.ActiveEhRegions.Count > 0)
                {
                    var finList = new List<BlockExpression>();
                    foreach (var region in asyncState.ActiveEhRegions)
                    {
                        if (region.FinallyBlock is not null && !region.InFinally)
                            finList.Add(region.FinallyBlock);
                    }
                    if (finList.Count > 0)
                        asyncState.AwaitFinallyChains[stateId] = [.. finList];
                }

                s.Body.EmitBr(bb, headBb);
                AsyncLowerer.ReloadHoistedSlots(s, resumeBb, paramsOnly: false);
                s.Body.EmitBr(resumeBb, headBb);

                uint sPtr = s.AllocTemp(headBb);
                s.Body.EmitBorrow(headBb, isMut: true, EilPlace.Var(sPtr), sfPlace, EilBorrowKind.AliasOrRef);
                uint pollRes = s.AllocTemp(headBb, resolvedStreamPollType);
                EmitResolvedCall(s, headBb, EilPlace.Var(pollRes), pollNextH, [EilOperand.MoveVar(sPtr), EilOperand.Copy(EilPlace.Var(1))], typeArgs: streamTypeArgs, isDynReceiver: isDynStream);
                s.Body.EmitBorrowEnd(headBb, sPtr);

                uint pDisc = s.AllocTemp(headBb);
                s.Body.EmitAggDiscriminant(headBb, EilPlace.Var(pDisc), EilPlace.Var(pollRes));
                s.Body.EmitSwitch(headBb, EilOperand.MoveVar(pDisc), pendingBb, [(readyDisc, readyBb)]);

                AsyncLowerer.EmitSuspendPending(s, pendingBb, stateId);

                var readyPayload = EilPlace.Var(pollRes, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = readyTok, Flags = 0 });
                uint optSlot = s.AllocTemp(readyBb, optType);
                s.Body.EmitAssignInit(readyBb, EilPlace.Var(optSlot), s.ReadPlace(readyPayload, optType));
                uint oDisc = s.AllocTemp(readyBb);
                s.Body.EmitAggDiscriminant(readyBb, EilPlace.Var(oDisc), EilPlace.Var(optSlot));
                s.Body.EmitSwitch(readyBb, EilOperand.MoveVar(oDisc), exitBb, [(someDisc, bodyBb)]);

                s.Loops.Push((headBb, exitBb, s.Scopes.Count));
                s.PushScope();
                uint curBody = bodyBb;
                if (forExpr.Declaration is { } aDecl && aDecl.Declarator.Identifier is SimpleName aSn)
                {
                    uint elemSlot = s.LocalVarSlotsBySyntax is not null && s.LocalVarSlotsBySyntax.TryGetValue(aDecl, out uint bySyn)
                        ? bySyn
                        : s.EnsureVar(curBody, aSn.Name.Value, type: itemType);
                    s.Body.EmitAssignInit(curBody, EilPlace.Var(elemSlot), s.ReadPlace(EilPlace.Var(optSlot, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = someTok, Flags = 0 }), itemType));
                }
                _ = LowerExpr(s, ref curBody, forExpr.Body);
                s.EmitScopeExitNoPop(curBody, 1);
                s.PopScopeOnly();
                if (!s.Body.IsBlockTerminated(curBody))
                    s.Body.EmitBr(curBody, headBb);
                s.Loops.Pop();

                bb = exitBb;
                if (!sf.InitFlagFieldToken.IsNull)
                {
                    var sfFlag = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = sf.InitFlagFieldToken });
                    s.Body.EmitAssign(bb, sfFlag, EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0)));
                    s.Body.EmitDrop(bb, sfPlace);
                }
                uint aUnitSm = s.AllocTemp(bb);
                s.Body.EmitAggStruct(bb, EilPlace.Var(aUnitSm), unitTok, []);
                return EilOperand.MoveVar(aUnitSm);
            }

            // Fallback polling loop when lowered outside an AsyncLowerer state machine.
            uint streamSlot = s.AllocTemp(bb, streamType);
            s.Body.EmitAssignInit(bb, EilPlace.Var(streamSlot), streamOp);

            TypeRef cxType = pollFnSym.Parameters.Count >= 2
                ? TypeRef.UnwrapDyn(res.GetParameterSymbol(pollFnSym.Parameters[1])?.Type ?? TypeRef.Unresolved)
                : TypeRef.Unresolved;
            if (cxType.SpecialType is ReferenceSemanticType cxRef)
                cxType = cxRef.ElementType;
            var cxTok = cxType.IsResolved ? ResolveTypeRefToken(s.Ctx, cxType, s.IsOpenGeneric) : s.Ctx.I32TypeToken;
            uint cxSlot = s.AllocTemp(bb, cxType);
            s.Body.EmitAssign(bb, EilPlace.Var(cxSlot), EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, cxTok)));

            s.Body.EmitBr(bb, headBb);

            uint fbSPtr = s.AllocTemp(headBb);
            uint fbCPtr = s.AllocTemp(headBb);
            s.Body.EmitBorrow(headBb, isMut: true, EilPlace.Var(fbSPtr), EilPlace.Var(streamSlot), EilBorrowKind.AliasOrRef);
            s.Body.EmitBorrow(headBb, isMut: true, EilPlace.Var(fbCPtr), EilPlace.Var(cxSlot), EilBorrowKind.AliasOrRef);
            uint fbPollRes = s.AllocTemp(headBb, resolvedStreamPollType);
            EmitResolvedCall(s, headBb, EilPlace.Var(fbPollRes), pollNextH, [EilOperand.MoveVar(fbSPtr), EilOperand.MoveVar(fbCPtr)], typeArgs: streamTypeArgs, isDynReceiver: isDynStream);
            s.Body.EmitBorrowEnd(headBb, fbCPtr);
            s.Body.EmitBorrowEnd(headBb, fbSPtr);

            uint fbPDisc = s.AllocTemp(headBb);
            s.Body.EmitAggDiscriminant(headBb, EilPlace.Var(fbPDisc), EilPlace.Var(fbPollRes));
            s.Body.EmitSwitch(headBb, EilOperand.MoveVar(fbPDisc), headBb, [(readyDisc, readyBb)]);

            var fbReadyPayload = EilPlace.Var(fbPollRes, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = readyTok, Flags = 0 });
            uint fbOptSlot = s.AllocTemp(readyBb, optType);
            s.Body.EmitAssignInit(readyBb, EilPlace.Var(fbOptSlot), s.ReadPlace(fbReadyPayload, optType));
            uint fbODisc = s.AllocTemp(readyBb);
            s.Body.EmitAggDiscriminant(readyBb, EilPlace.Var(fbODisc), EilPlace.Var(fbOptSlot));
            s.Body.EmitSwitch(readyBb, EilOperand.MoveVar(fbODisc), exitBb, [(someDisc, bodyBb)]);

            s.Loops.Push((headBb, exitBb, s.Scopes.Count));
            s.PushScope();
            uint fbCurBody = bodyBb;
            if (forExpr.Declaration is { } fbADecl && fbADecl.Declarator.Identifier is SimpleName fbASn)
            {
                uint elemSlot = s.LocalVarSlotsBySyntax is not null && s.LocalVarSlotsBySyntax.TryGetValue(fbADecl, out uint bySyn)
                    ? bySyn
                    : s.EnsureVar(fbCurBody, fbASn.Name.Value, type: itemType);
                s.Body.EmitAssignInit(fbCurBody, EilPlace.Var(elemSlot), s.ReadPlace(EilPlace.Var(fbOptSlot, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = someTok, Flags = 0 }), itemType));
            }
            _ = LowerExpr(s, ref fbCurBody, forExpr.Body);
            s.EmitScopeExitNoPop(fbCurBody, 1);
            s.PopScopeOnly();
            if (!s.Body.IsBlockTerminated(fbCurBody))
                s.Body.EmitBr(fbCurBody, headBb);
            s.Loops.Pop();

            bb = exitBb;
            if (streamType.IsResolved && s.Classifier.RequiresDrop(streamType))
                s.Body.EmitDrop(bb, EilPlace.Var(streamSlot));
            uint aUnit = s.AllocTemp(bb);
            s.Body.EmitAggStruct(bb, EilPlace.Var(aUnit), unitTok, []);
            return EilOperand.MoveVar(aUnit);
        }

        // Statically unroll `const for` in concrete bodies.
        if (!s.IsOpenGeneric && res.ResolvedTree.TryGetConstForElements(forExpr, out var constElems))
        {
            uint loopVar = s.AllocTemp(bb);
            if (forExpr.Declaration is { } cd && cd.Declarator.Identifier is SimpleName sn)
                s.VarSlots[sn.Name.Value] = loopVar;

            foreach (var elem in constElems)
            {
                EilOperand ev = elem.Kind switch
                {
                    ConstantValueKind.Int => EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, (long)elem.AsInt)),
                    ConstantValueKind.Bool => EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, elem.AsBool ? 1 : 0)),
                    ConstantValueKind.Str => EilOperand.Constant(EilConst.Str(s.Ctx.StrTypeToken, s.Ctx.Builder.UserStrings.Add(elem.AsStr))),
                    _ => EilOperand.Constant(EilConst.Null(s.Ctx.I32TypeToken))
                };
                s.Body.EmitAssign(bb, EilPlace.Var(loopVar), ev);
                _ = LowerExpr(s, ref bb, forExpr.Body);
                if (s.Body.IsBlockTerminated(bb))
                    break;
            }
            uint u = s.AllocTemp(bb);
            s.Body.EmitAggStruct(bb, EilPlace.Var(u), unitTok, []);
            return EilOperand.MoveVar(u);
        }

        // Runtime iterator loop over Iterable.Iterate / Iterator.Next -> Optional<T>.
        if (res.ResolvedTree.TryGetForLoopInfo(forExpr, out var forInfo))
        {
            bool isGeneratorLoop = TryGetGeneratorInfoForExpr(s, forExpr.Collection, out var forGenInfo, out var forGenTypeArgs);
            bool ownsGenDrop = isGeneratorLoop && forGenInfo is not null && !forGenInfo.DropFuncToken.IsNull && forExpr.Collection is CallExpression;
            if (ownsGenDrop)
                s.PushScope();
            uint iterVar = ownsGenDrop ? s.AllocLocal(bb, forInfo.IteratorType) : (isGeneratorLoop ? s.AllocTemp(bb) : s.AllocTemp(bb, forInfo.IteratorType));
            if (!isGeneratorLoop && forInfo.IterateMethod != default)
            {
                var colType = res.GetExpressionType(forExpr.Collection) ?? TypeRef.Unresolved;
                bool isAlreadyRef = TypeRef.UnwrapDyn(colType).SpecialType is ReferenceSemanticType or AliasSemanticType;
                EilOperand recvPtrOp;
                uint tempBorrow = 0;
                bool borrowedLocal = false;
                if (isAlreadyRef)
                {
                    recvPtrOp = LowerExpr(s, ref bb, forExpr.Collection);
                    if (s.Body.IsBlockTerminated(bb))
                        return recvPtrOp;
                }
                else
                {
                    var colPlace = LowerToPlace(s, ref bb, forExpr.Collection, out _);
                    tempBorrow = s.AllocTemp(bb);
                    s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(tempBorrow), colPlace, EilBorrowKind.AliasOrRef);
                    recvPtrOp = EilOperand.MoveVar(tempBorrow);
                    borrowedLocal = true;
                }
                EmitResolvedCall(s, bb, EilPlace.Var(iterVar), forInfo.IterateMethod, [recvPtrOp], forInfo.IterateTypeArgs);
                if (borrowedLocal)
                    s.Body.EmitBorrowEnd(bb, tempBorrow);
            }
            else
            {
                var iterVal = LowerExpr(s, ref bb, forExpr.Collection);
                if (s.Body.IsBlockTerminated(bb))
                    return iterVal;
                s.Body.EmitAssignInit(bb, EilPlace.Var(iterVar), iterVal);
                if (ownsGenDrop && forGenInfo is not null)
                {
                    var dropTok = forGenInfo.IsOpenGeneric && forGenTypeArgs is { Count: > 0 }
                        ? Metadata.MetadataLowerer.GetOrCreateMethodSpec(s.Ctx, forGenInfo.DropFuncToken, forGenTypeArgs, s.IsOpenGeneric)
                        : forGenInfo.DropFuncToken;
                    s.Scopes[^1].DirectDrops.Add((iterVar, dropTok));
                }
            }

            MetaToken someTok = MetaToken.Null;
            long someDisc = 0;
            if (isGeneratorLoop && forGenInfo is not null)
            {
                someTok = forGenInfo.SomeVariantToken;
                someDisc = forGenInfo.SomeDiscriminant;
            }
            else if (res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH) &&
                res.GetTypeSymbol(optH) is ISumTypeSymbol optEnum)
            {
                foreach (var vh in optEnum.EnumVariants)
                {
                    if (res.GetEnumVariantSymbol(vh) is { } ev && string.Equals(ev.Name.Text, "Some", System.StringComparison.Ordinal))
                    {
                        someTok = ResolveVariantToken(s.Ctx, vh);
                        someDisc = ev.DiscriminantValue;
                        break;
                    }
                }
            }

            uint headBb = s.Body.DefineBlock();
            uint bodyBb = s.Body.DefineBlock();
            uint exitBb = s.Body.DefineBlock();
            s.Body.EmitBr(bb, headBb);

            uint iterMutPtr = s.AllocTemp(headBb);
            s.Body.EmitBorrow(headBb, isMut: true, EilPlace.Var(iterMutPtr), EilPlace.Var(iterVar), EilBorrowKind.AliasOrRef);
            var optType = res.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optHandle)
                ? TypeRef.Optional(forInfo.ItemType, optHandle)
                : TypeRef.Unresolved;
            uint optVar = s.AllocTemp(headBb, optType);
            if (isGeneratorLoop && forGenInfo is not null)
            {
                var nextTok = forGenInfo.IsOpenGeneric && forGenTypeArgs is { Count: > 0 }
                    ? Metadata.MetadataLowerer.GetOrCreateMethodSpec(s.Ctx, forGenInfo.NextFuncToken, forGenTypeArgs, s.IsOpenGeneric)
                    : forGenInfo.NextFuncToken;
                s.Body.EmitCall(headBb, EilPlace.Var(optVar), nextTok, [EilOperand.MoveVar(iterMutPtr)]);
            }
            else
                EmitResolvedCall(s, headBb, EilPlace.Var(optVar), forInfo.NextMethod, [EilOperand.MoveVar(iterMutPtr)], forInfo.NextTypeArgs);
            s.Body.EmitBorrowEnd(headBb, iterMutPtr);

            uint discVar = s.AllocTemp(headBb);
            s.Body.EmitAggDiscriminant(headBb, EilPlace.Var(discVar), EilPlace.Var(optVar));
            s.Body.EmitSwitch(headBb, EilOperand.MoveVar(discVar), exitBb, [(someDisc, bodyBb)]);

            s.Loops.Push((headBb, exitBb, s.Scopes.Count));
            s.PushScope();
            uint curBody = bodyBb;
            var payloadPlace = EilPlace.Var(optVar, new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = someTok, Flags = 0 });
            if (forExpr.Declaration is { } decl)
            {
                if (decl.Declarator.Identifier is TupleName tupleName &&
                    forInfo.ItemType.SpecialType is TupleSemanticType tupSem)
                {
                    List<uint>? tupSlots = null;
                    s.TupleVarSlotsBySyntax?.TryGetValue(decl, out tupSlots);
                    for (int i = 0; i < tupleName.Elements.Count && i < tupSem.Elements.Count; i++)
                    {
                        var elemId = tupleName.Elements[i];
                        string elemName = elemId is SimpleName esn ? esn.Name.Value : elemId.ToString() ?? string.Empty;
                        if (string.IsNullOrEmpty(elemName) || elemName == "_")
                            continue;
                        uint elemSlot = tupSlots is not null && i < tupSlots.Count
                            ? tupSlots[i]
                            : s.EnsureVar(curBody, elemName, type: tupSem.Elements[i].Type);
                        s.Body.EmitAssignInit(curBody, EilPlace.Var(elemSlot), s.ReadPlace(payloadPlace.WithProj(EilPlaceProj.TupleElem((uint)i)), tupSem.Elements[i].Type));
                    }
                }
                else if (decl.Declarator.Identifier is SimpleName loopSn)
                {
                    uint elemVar = s.LocalVarSlotsBySyntax is not null && s.LocalVarSlotsBySyntax.TryGetValue(decl, out uint bySyn)
                        ? bySyn
                        : s.EnsureVar(curBody, loopSn.Name.Value, type: forInfo.ItemType);
                    s.Body.EmitAssignInit(curBody, EilPlace.Var(elemVar), s.ReadPlace(payloadPlace, forInfo.ItemType));
                }
            }
            _ = LowerExpr(s, ref curBody, forExpr.Body);
            s.EmitScopeExitNoPop(curBody, 1);
            s.PopScopeOnly();
            if (!s.Body.IsBlockTerminated(curBody))
                s.Body.EmitBr(curBody, headBb);
            s.Loops.Pop();

            bb = exitBb;
            if (ownsGenDrop)
                s.EmitScopeExit(bb, 1);
            uint unitVar = s.AllocTemp(bb);
            s.Body.EmitAggStruct(bb, EilPlace.Var(unitVar), unitTok, []);
            return EilOperand.MoveVar(unitVar);
        }

        // Fallback skeleton when loop metadata is absent (e.g. error recovery).
        uint fallbackIter = s.AllocTemp(bb);
        var fallbackColl = LowerExpr(s, ref bb, forExpr.Collection);
        if (s.Body.IsBlockTerminated(bb))
            return fallbackColl;
        s.Body.EmitAssignInit(bb, EilPlace.Var(fallbackIter), fallbackColl);
        uint fallbackExit = s.Body.DefineBlock();
        s.Body.EmitBr(bb, fallbackExit);
        bb = fallbackExit;
        uint fallbackUnit = s.AllocTemp(bb);
        s.Body.EmitAggStruct(bb, EilPlace.Var(fallbackUnit), unitTok, []);
        return EilOperand.MoveVar(fallbackUnit);
    }

    private static EilOperand LowerMatchExpr(LowerState s, ref uint bb, MatchExpression matchExpr)
    {
        var scrutVal = LowerExpr(s, ref bb, matchExpr.Expression);
        if (s.Body.IsBlockTerminated(bb))
            return scrutVal;

        var scrutType = s.Ctx.Resolution.GetExpressionType(matchExpr.Expression) ?? TypeRef.Unresolved;
        var matchResultType = s.Ctx.Resolution.GetExpressionType(matchExpr) ?? TypeRef.Unresolved;
        uint scrutVar = s.AllocTemp(bb, scrutType);
        s.Body.EmitAssignInit(bb, EilPlace.Var(scrutVar), scrutVal);
        uint resultVar = s.AllocTemp(bb, matchResultType);

        if (matchExpr.Arms.Count == 0)
            return EilOperand.MoveVar(resultVar);

        uint joinBb = s.Body.DefineBlock();
        bool anyFallsThrough = false;
        uint curTestBb = bb;

        for (int i = 0; i < matchExpr.Arms.Count; i++)
        {
            var arm = matchExpr.Arms[i];
            bool isLast = i == matchExpr.Arms.Count - 1;
            bool isUnguardedFallback = arm.GuardExpression is null && (isLast || arm.Pattern is WildcardPattern or VariablePattern);
            uint nextBb = s.Body.DefineBlock();
            uint matchPassBb;

            if (isUnguardedFallback)
            {
                matchPassBb = !s.Body.IsBlockTerminated(curTestBb) ? curTestBb : s.Body.DefineBlock();
            }
            else
            {
                matchPassBb = s.Body.DefineBlock();
                LowerPatternTest(s, curTestBb, arm.Pattern, EilPlace.Var(scrutVar), matchPassBb, nextBb);
            }

            uint curArm = matchPassBb;
            s.PushScope();
            BindPatternLocals(s, curArm, arm.Pattern, EilPlace.Var(scrutVar));

            if (arm.GuardExpression is not null)
            {
                var guardOp = LowerExpr(s, ref curArm, arm.GuardExpression);
                if (!s.Body.IsBlockTerminated(curArm))
                {
                    uint armBodyBb = s.Body.DefineBlock();
                    uint guardFailBb = s.Body.DefineBlock();
                    s.Body.EmitBrIf(curArm, guardOp, armBodyBb, guardFailBb);
                    s.EmitScopeExitNoPop(guardFailBb, 1);
                    s.Body.EmitBr(guardFailBb, nextBb);
                    curArm = armBodyBb;
                }
            }

            var armVal = LowerExpr(s, ref curArm, arm.Expression);
            if (!s.Body.IsBlockTerminated(curArm))
            {
                anyFallsThrough = true;
                s.EmitScopeExit(curArm, 1, excludeVar: GetMovedVar(armVal));
                s.Body.EmitAssignInit(curArm, EilPlace.Var(resultVar), armVal);
                s.Body.EmitBr(curArm, joinBb);
            }
            else
            {
                s.PopScopeOnly();
            }

            curTestBb = nextBb;
        }

        if (!s.Body.IsBlockTerminated(curTestBb))
            s.Body.EmitUnreachable(curTestBb);

        if (anyFallsThrough)
        {
            bb = joinBb;
        }
        else
        {
            s.Body.EmitUnreachable(joinBb);
            bb = joinBb;
        }
        return EilOperand.MoveVar(resultVar);
    }

    private static void LowerPatternTest(
        LowerState s,
        uint testBb,
        PatternSyntax pattern,
        EilPlace scrutPlace,
        uint passBb,
        uint failBb)
    {
        if (s.Body.IsBlockTerminated(testBb))
            return;

        var res = s.Ctx.Resolution;
        switch (pattern)
        {
            case WildcardPattern:
            case VariablePattern:
            case RestPattern:
                s.Body.EmitBr(testBb, passBb);
                return;

            case EnumVariantPattern evp:
                if (res.ResolvedTree.TryGetReference(evp, out var vHandle))
                {
                    if (vHandle.Kind == SymbolKind.Variable)
                    {
                        s.Body.EmitBr(testBb, passBb);
                        return;
                    }
                    uint discVar = s.AllocTemp(testBb);
                    s.Body.EmitAggDiscriminant(testBb, EilPlace.Var(discVar), scrutPlace);
                    long discVal = res.GetEnumVariantSymbol(vHandle)?.DiscriminantValue ?? 0;
                    uint subPassBb = evp.SubPatterns is { Count: > 0 } ? s.Body.DefineBlock() : passBb;
                    s.Body.EmitSwitch(testBb, EilOperand.MoveVar(discVar), failBb, [(discVal, subPassBb)]);
                    if (evp.SubPatterns is { Count: > 0 } subs)
                    {
                        var vTok = ResolveVariantToken(s.Ctx, vHandle);
                        uint cur = subPassBb;
                        for (int i = 0; i < subs.Count; i++)
                        {
                            bool isLastSub = i == subs.Count - 1;
                            uint nextSub = isLastSub ? passBb : s.Body.DefineBlock();
                            LowerPatternTest(s, cur, subs[i], scrutPlace.WithProj(new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = vTok, Flags = (byte)i }), nextSub, failBb);
                            cur = nextSub;
                        }
                    }
                    return;
                }
                s.Body.EmitBr(testBb, passBb);
                return;

            case LiteralPattern lp:
                {
                    var litOp = EmitLiteralValue(s.Ctx, lp.Literal);
                    if (!res.ResolvedTree.TryGetReference(lp, out var eqHandle))
                    {
                        s.Body.EmitBr(testBb, passBb);
                        return;
                    }
                    uint cmpVar = s.AllocTemp(testBb);
                    EmitResolvedCall(s, testBb, EilPlace.Var(cmpVar), eqHandle, [s.ReadPlace(scrutPlace), litOp]);
                    s.Body.EmitBrIf(testBb, EilOperand.MoveVar(cmpVar), passBb, failBb);
                    return;
                }

            case TypePattern tp:
                {
                    var targetTok = ResolveTypeToken(s.Ctx, tp.Type, s.IsOpenGeneric);
                    uint isVar = s.AllocTemp(testBb);
                    s.Body.EmitCast(testBb, EilOpCode.CastIsType, EilPlace.Var(isVar), s.ReadPlace(scrutPlace), targetTok);
                    s.Body.EmitBrIf(testBb, EilOperand.MoveVar(isVar), passBb, failBb);
                    return;
                }

            case OrPattern orPat:
                {
                    uint tryRightBb = s.Body.DefineBlock();
                    LowerPatternTest(s, testBb, orPat.Left, scrutPlace, passBb, tryRightBb);
                    LowerPatternTest(s, tryRightBb, orPat.Right, scrutPlace, passBb, failBb);
                    return;
                }

            case AndPattern andPat:
                {
                    uint tryRightBb = s.Body.DefineBlock();
                    LowerPatternTest(s, testBb, andPat.Left, scrutPlace, tryRightBb, failBb);
                    LowerPatternTest(s, tryRightBb, andPat.Right, scrutPlace, passBb, failBb);
                    return;
                }

            case NotPattern notPat:
                LowerPatternTest(s, testBb, notPat.Inner, scrutPlace, failBb, passBb);
                return;

            case RangePattern rng:
                {
                    if (!res.ResolvedTree.TryGetRangePatternOps(rng, out var rangeOps) ||
                        rangeOps.GeMethod == default ||
                        rangeOps.HiMethod == default)
                    {
                        s.Ctx.Diagnostics.ReportMissingLoweringTarget(
                            $"comparison operators for range pattern '{(rng.IsInclusive ? "..=" : "..")}'",
                            rng.GetSpan() ?? default,
                            rng.GetSource());
                        s.Body.EmitBr(testBb, failBb);
                        return;
                    }
                    var loOp = EmitLiteralValue(s.Ctx, rng.Start);
                    var hiOp = EmitLiteralValue(s.Ctx, rng.End);
                    uint loOk = s.AllocTemp(testBb);
                    EmitResolvedCall(s, testBb, EilPlace.Var(loOk), rangeOps.GeMethod, [s.ReadPlace(scrutPlace), loOp]);
                    uint checkHiBb = s.Body.DefineBlock();
                    s.Body.EmitBrIf(testBb, EilOperand.MoveVar(loOk), checkHiBb, failBb);
                    uint hiOk = s.AllocTemp(checkHiBb);
                    EmitResolvedCall(s, checkHiBb, EilPlace.Var(hiOk), rangeOps.HiMethod, [s.ReadPlace(scrutPlace), hiOp]);
                    s.Body.EmitBrIf(checkHiBb, EilOperand.MoveVar(hiOk), passBb, failBb);
                    return;
                }

            case TuplePattern tupPat:
                {
                    uint cur = testBb;
                    for (int i = 0; i < tupPat.Elements.Count; i++)
                    {
                        if (tupPat.Elements[i] is RestPattern)
                            break;
                        uint next = i == tupPat.Elements.Count - 1 ? passBb : s.Body.DefineBlock();
                        LowerPatternTest(s, cur, tupPat.Elements[i], scrutPlace.WithProj(EilPlaceProj.TupleElem((uint)i)), next, failBb);
                        cur = next;
                    }
                    if (cur != passBb && !s.Body.IsBlockTerminated(cur))
                        s.Body.EmitBr(cur, passBb);
                    return;
                }

            case SlicePattern slicePat:
                {
                    uint cur = testBb;
                    int restIdx = -1;
                    for (int i = 0; i < slicePat.Elements.Count; i++)
                    {
                        if (slicePat.Elements[i] is RestPattern) { restIdx = i; break; }
                    }
                    int countToCheck = restIdx >= 0 ? restIdx : slicePat.Elements.Count;
                    for (int i = 0; i < countToCheck; i++)
                    {
                        var idxOp = EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, i));
                        uint next = i == countToCheck - 1 ? passBb : s.Body.DefineBlock();
                        LowerPatternTest(s, cur, slicePat.Elements[i], scrutPlace.WithProj(EilPlaceProj.ArrayIndex(idxOp)), next, failBb);
                        cur = next;
                    }
                    if (cur != passBb && !s.Body.IsBlockTerminated(cur))
                        s.Body.EmitBr(cur, passBb);
                    return;
                }

            default:
                s.Body.EmitBr(testBb, passBb);
                return;
        }
    }

    private static void BindPatternLocals(LowerState s, uint bb, PatternSyntax pattern, EilPlace scrutPlace)
    {
        var res = s.Ctx.Resolution;
        switch (pattern)
        {
            case VariablePattern vp:
                {
                    SymbolHandle? vh = res.ResolvedTree.TryGetReference(vp, out var h) ? h : null;
                    uint slot = s.EnsureVar(bb, vp.Name.ToString() ?? "_", vh);
                    s.Body.EmitAssignInit(bb, EilPlace.Var(slot), s.ReadPlace(scrutPlace));
                    RegisterLocalDropIfNeeded(s, bb, slot);
                    break;
                }
            case RestPattern rp when rp.Binding is not null:
                {
                    SymbolHandle? rh = res.ResolvedTree.TryGetReference(rp, out var h) ? h : null;
                    uint slot = s.EnsureVar(bb, rp.Binding.Name.Value, rh);
                    s.Body.EmitAssignInit(bb, EilPlace.Var(slot), s.ReadPlace(scrutPlace));
                    break;
                }
            case TypePattern tp when tp.Variable is SimpleName tv && tv.Name.Value != "_":
                {
                    SymbolHandle? th = res.ResolvedTree.TryGetReference(tp, out var h) ? h : null;
                    uint slot = s.EnsureVar(bb, tv.Name.Value, th);
                    s.Body.EmitAssignInit(bb, EilPlace.Var(slot), s.ReadPlace(scrutPlace));
                    RegisterLocalDropIfNeeded(s, bb, slot);
                    break;
                }
            case OrPattern orPat:
                BindPatternLocals(s, bb, orPat.Left, scrutPlace);
                break;
            case AndPattern andPat:
                BindPatternLocals(s, bb, andPat.Left, scrutPlace);
                BindPatternLocals(s, bb, andPat.Right, scrutPlace);
                break;
            case TuplePattern tupPat:
                for (int i = 0; i < tupPat.Elements.Count; i++)
                {
                    if (tupPat.Elements[i] is RestPattern)
                        break;
                    BindPatternLocals(s, bb, tupPat.Elements[i], scrutPlace.WithProj(EilPlaceProj.TupleElem((uint)i)));
                }
                break;
            case SlicePattern slicePat:
                for (int i = 0; i < slicePat.Elements.Count; i++)
                {
                    if (slicePat.Elements[i] is RestPattern)
                        break;
                    var idxOp = EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, i));
                    BindPatternLocals(s, bb, slicePat.Elements[i], scrutPlace.WithProj(EilPlaceProj.ArrayIndex(idxOp)));
                }
                break;
            case EnumVariantPattern evp:
                {
                    if (evp.Kind == EnumVariantKind.Unit &&
                        evp.TypeQualifier is null &&
                        res.ResolvedTree.TryGetReference(evp, out var evh) &&
                        evh.Kind == SymbolKind.Variable)
                    {
                        uint slot = s.EnsureVar(bb, evp.Name.ToString() ?? "_", evh);
                        s.Body.EmitAssignInit(bb, EilPlace.Var(slot), s.ReadPlace(scrutPlace));
                        RegisterLocalDropIfNeeded(s, bb, slot);
                        break;
                    }
                    var vTok = res.ResolvedTree.TryGetReference(evp, out var vh) ? ResolveVariantToken(s.Ctx, vh) : MetaToken.Null;
                    if (evp.SubPatterns is { } subs)
                    {
                        for (int i = 0; i < subs.Count; i++)
                            BindPatternLocals(s, bb, subs[i], scrutPlace.WithProj(new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = vTok, Flags = (byte)i }));
                    }
                    if (evp.FieldPatterns is { } fps)
                    {
                        for (int i = 0; i < fps.Count; i++)
                            BindPatternLocals(s, bb, fps[i].Pattern, scrutPlace.WithProj(new EilPlaceProj { Kind = EilPlaceProjKind.Variant, Token = vTok, Flags = (byte)i }));
                    }
                    break;
                }
            case TypePattern tp when tp.Variable is { } v:
                {
                    uint slot = s.EnsureVar(bb, v.ToString() ?? "_");
                    var targetTok = ResolveTypeToken(s.Ctx, tp.Type, s.IsOpenGeneric);
                    s.Body.EmitCast(bb, EilOpCode.CastDowncast, EilPlace.Var(slot), s.ReadPlace(scrutPlace), targetTok);
                    RegisterLocalDropIfNeeded(s, bb, slot);
                    break;
                }
        }
    }

    private static EilOperand LowerTryExpr(LowerState s, ref uint bb, TryExpression tryExpr)
    {
        uint resultVar = s.AllocTemp(bb);
        uint tryStartBb = s.Body.DefineBlock();
        s.Body.EmitBr(bb, tryStartBb);

        bool anyFallsThrough = false;
        uint joinBb = 0;
        uint EnsureJoin()
        {
            if (!anyFallsThrough)
            {
                anyFallsThrough = true;
                joinBb = s.Body.DefineBlock();
            }
            return joinBb;
        }

        uint curTry = tryStartBb;
        int genTryId = 0;
        if (s.Generator is { } genTry)
        {
            genTryId = genTry.NextTryId++;
            genTry.ActiveEhRegions.Push(new GeneratorEhRegion(genTryId, tryStartBb, tryExpr.FinallyClause?.Block, InFinally: false));
        }
        int asyncTryId = 0;
        if (s.Async is { } asyncTry)
        {
            asyncTryId = asyncTry.NextTryId++;
            asyncTry.ActiveEhRegions.Push(new AsyncEhRegion(asyncTryId, tryStartBb, tryExpr.FinallyClause?.Block, InFinally: false));
        }
        s.TryDepth++;
        var tryVal = LowerBlockExpr(s, ref curTry, tryExpr.TryBlock);
        s.TryDepth--;
        if (s.Generator is { } genTryPop && genTryId != 0 && genTryPop.ActiveEhRegions.Count > 0)
            genTryPop.ActiveEhRegions.Pop();
        if (s.Async is { } asyncTryPop && asyncTryId != 0 && asyncTryPop.ActiveEhRegions.Count > 0)
            asyncTryPop.ActiveEhRegions.Pop();
        if (!s.Body.IsBlockTerminated(curTry))
        {
            if (tryExpr.FinallyClause is { } finNormal)
            {
                s.TryDepth++;
                _ = LowerBlockExpr(s, ref curTry, finNormal.Block);
                s.TryDepth--;
            }
            if (!s.Body.IsBlockTerminated(curTry))
            {
                s.Body.EmitAssignInit(curTry, EilPlace.Var(resultVar), tryVal);
                s.Body.EmitBr(curTry, EnsureJoin());
            }
        }
        uint tryEndBb = (uint)s.Body.BlockCount;

        foreach (var cc in tryExpr.CatchClauses)
        {
            uint handlerBb = s.Body.DefineBlock();
            var catchTok = cc.Type is not null ? ResolveTypeToken(s.Ctx, cc.Type, s.IsOpenGeneric) : MetaToken.Null;
            uint excVar = cc.VariableIdentifier is { } vid
                ? s.EnsureVar(handlerBb, vid.Value)
                : s.AllocTemp(handlerBb);
            s.Body.EmitCatchVal(handlerBb, EilPlace.Var(excVar), catchTok);

            uint curH = handlerBb;
            s.TryDepth++;
            var hVal = LowerBlockExpr(s, ref curH, cc.Block);
            s.TryDepth--;
            if (!s.Body.IsBlockTerminated(curH))
            {
                if (tryExpr.FinallyClause is { } finCatch)
                {
                    s.TryDepth++;
                    _ = LowerBlockExpr(s, ref curH, finCatch.Block);
                    s.TryDepth--;
                }
                if (!s.Body.IsBlockTerminated(curH))
                {
                    s.Body.EmitAssignInit(curH, EilPlace.Var(resultVar), hVal);
                    s.Body.EmitBr(curH, EnsureJoin());
                }
            }
            s.PendingClauses.Add(new PendingExceptionClause(
                ExceptionClauseKind.Catch,
                tryStartBb,
                tryEndBb,
                handlerBb,
                (uint)s.Body.BlockCount,
                catchTok));
        }

        if (tryExpr.FinallyClause is { } finClause)
        {
            uint finBb = s.Body.DefineBlock();
            uint curFin = finBb;
            if (s.Generator is { } genFin)
                genFin.ActiveEhRegions.Push(new GeneratorEhRegion(genTryId, finBb, finClause.Block, InFinally: true));
            if (s.Async is { } asyncFin)
                asyncFin.ActiveEhRegions.Push(new AsyncEhRegion(asyncTryId, finBb, finClause.Block, InFinally: true));
            s.TryDepth++;
            _ = LowerBlockExpr(s, ref curFin, finClause.Block);
            s.TryDepth--;
            if (s.Generator is { } genFinPop && genFinPop.ActiveEhRegions.Count > 0)
                genFinPop.ActiveEhRegions.Pop();
            if (s.Async is { } asyncFinPop && asyncFinPop.ActiveEhRegions.Count > 0)
                asyncFinPop.ActiveEhRegions.Pop();
            if (!s.Body.IsBlockTerminated(curFin))
                s.Body.EmitResume(curFin);
            s.PendingClauses.Add(new PendingExceptionClause(
                ExceptionClauseKind.Finally,
                tryStartBb,
                tryEndBb,
                finBb,
                (uint)s.Body.BlockCount,
                MetaToken.Null));
        }

        if (anyFallsThrough)
            bb = joinBb;
        else
            bb = curTry;
        return EilOperand.MoveVar(resultVar);
    }

    private static void PredeclareLabels(LowerState s, IReadOnlyList<Local> locals)
    {
        foreach (var l in locals)
        {
            if (l is LocalLabelStatement lbl)
                _ = GetOrCreateLabelBlock(s, lbl.Identifier.Value);
        }
    }

    private static uint GetOrCreateLabelBlock(LowerState s, string labelName)
    {
        if (s.Labels.TryGetValue(labelName, out uint existing))
            return existing;
        uint bb = s.Body.DefineBlock();
        s.Labels[labelName] = bb;
        return bb;
    }
}
