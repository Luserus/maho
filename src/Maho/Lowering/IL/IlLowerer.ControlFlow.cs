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
                    string name = decl.Identifier is SimpleName sn ? sn.Name.Value : decl.Identifier.ToString() ?? string.Empty;
                    uint slot = s.EnsureVar(bb, name);
                    var rhs = LowerExpr(s, ref bb, init.Initializer);
                    if (!s.Body.IsBlockTerminated(bb))
                        s.Body.EmitAssignInit(bb, EilPlace.Var(slot), rhs);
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

    private static bool LowerStatement(LowerState s, ref uint bb, LocalStatement stmt)
    {
        switch (stmt)
        {
            case LocalReturnStatement ret:
                if (ret.Statement.Expression is { } retExpr)
                {
                    var val = LowerExpr(s, ref bb, retExpr);
                    if (!s.Body.IsBlockTerminated(bb))
                    {
                        val = ApplySecondaryImplicitCast(s, ref bb, retExpr, val);
                        uint? origMoved = GetMovedVar(val);
                        var retExprType = s.Ctx.Resolution.GetExpressionType(retExpr) ?? TypeRef.Unresolved;
                        if (s.CurrentReturnType.IsResolved && retExprType.IsResolved)
                            val = TryCoerceBoxUnsized(s, bb, val, retExprType, s.CurrentReturnType);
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
                            var rhs = LowerExpr(s, ref bb, init.Initializer);
                            if (!s.Body.IsBlockTerminated(bb))
                            {
                                var initType = s.Ctx.Resolution.GetExpressionType(init.Initializer) ?? TypeRef.Unresolved;
                                uint tupSlot = s.AllocTemp(bb, initType);
                                s.Body.EmitAssignInit(bb, EilPlace.Var(tupSlot), rhs);
                                for (int i = 0; i < tupName.Elements.Count; i++)
                                {
                                    var elemId = tupName.Elements[i];
                                    string elemName = elemId is SimpleName esn ? esn.Name.Value : elemId.ToString() ?? string.Empty;
                                    if (string.IsNullOrEmpty(elemName) || elemName == "_")
                                        continue;
                                    uint elemSlot = s.EnsureVar(bb, elemName);
                                    s.Body.EmitAssignInit(
                                        bb,
                                        EilPlace.Var(elemSlot),
                                        EilOperand.CopyOrMove(EilPlace.Var(tupSlot).WithProj(EilPlaceProj.TupleElem((uint)i))));
                                    RegisterLocalDropIfNeeded(s, bb, elemSlot);
                                }
                            }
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
                                singleRhs = TryCoerceBoxUnsized(s, bb, singleRhs, rhsType, dstVarType);
                            s.Body.EmitAssignInit(bb, EilPlace.Var(slot), singleRhs);
                            if (s.Generator is { } genInit && genInit.OwningInitFlags.TryGetValue(slot, out var initFlagTok))
                            {
                                var initPlace = EilPlace.Var(0, EilPlaceProj.DerefRef(), new EilPlaceProj { Kind = EilPlaceProjKind.Field, Token = initFlagTok });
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
                    if (s.TryDepth > 0)
                    {
                        s.Ctx.Diagnostics.ReportError(
                            "EI0005",
                            "'yield' inside 'try'/'catch'/'finally' blocks is not yet supported",
                            yld.GetSpan() ?? default,
                            yld.GetSource());
                        return false;
                    }
                    if (yld.IsBreak)
                    {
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

    private static EilOperand LowerForExpr(LowerState s, ref uint bb, ForExpression forExpr)
    {
        var res = s.Ctx.Resolution;
        var unitTok = GetUnitTypeToken(s.Ctx);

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
        var res = s.Ctx.Resolution;
        var scrutVal = LowerExpr(s, ref bb, matchExpr.Expression);
        if (s.Body.IsBlockTerminated(bb))
            return scrutVal;

        uint scrutVar = s.AllocTemp(bb);
        s.Body.EmitAssignInit(bb, EilPlace.Var(scrutVar), scrutVal);
        uint resultVar = s.AllocTemp(bb);

        if (matchExpr.Arms.Count == 0)
            return EilOperand.MoveVar(resultVar);

        uint joinBb = s.Body.DefineBlock();
        bool anyFallsThrough = false;
        uint curTestBb = bb;

        for (int i = 0; i < matchExpr.Arms.Count; i++)
        {
            var arm = matchExpr.Arms[i];
            bool isLast = i == matchExpr.Arms.Count - 1;
            bool isFallbackArm = isLast || arm.Pattern is WildcardPattern or VariablePattern;
            uint armBb;
            uint nextBb;

            if (isFallbackArm)
            {
                armBb = !s.Body.IsBlockTerminated(curTestBb) ? curTestBb : s.Body.DefineBlock();
                nextBb = armBb;
            }
            else if (arm.Pattern is EnumVariantPattern evp && res.ResolvedTree.TryGetReference(evp, out var vHandle))
            {
                armBb = s.Body.DefineBlock();
                nextBb = s.Body.DefineBlock();
                uint discVar = s.AllocTemp(curTestBb);
                s.Body.EmitAggDiscriminant(curTestBb, EilPlace.Var(discVar), EilPlace.Var(scrutVar));
                long discVal = res.GetEnumVariantSymbol(vHandle)?.DiscriminantValue ?? 0;
                s.Body.EmitSwitch(curTestBb, EilOperand.MoveVar(discVar), nextBb, [(discVal, armBb)]);
            }
            else if (arm.Pattern is LiteralPattern lp)
            {
                armBb = s.Body.DefineBlock();
                nextBb = s.Body.DefineBlock();
                var litOp = EmitLiteralValue(s.Ctx, lp.Literal);
                uint cmpVar = s.AllocTemp(curTestBb);
                if (s.Ctx.IntrinsicFuncsByOpId.TryGetValue(EilIntrinsicOps.IEq, out var eqTok))
                    s.Body.EmitCall(curTestBb, EilPlace.Var(cmpVar), eqTok, [EilOperand.CopyVar(scrutVar), litOp]);
                else
                    s.Body.EmitCmpIsNull(curTestBb, EilPlace.Var(cmpVar), EilOperand.CopyVar(scrutVar));
                s.Body.EmitBrIf(curTestBb, EilOperand.MoveVar(cmpVar), armBb, nextBb);
            }
            else if (arm.Pattern is TypePattern tp)
            {
                armBb = s.Body.DefineBlock();
                nextBb = s.Body.DefineBlock();
                var targetTok = ResolveTypeToken(s.Ctx, tp.Type, s.IsOpenGeneric);
                uint isVar = s.AllocTemp(curTestBb);
                s.Body.EmitCast(curTestBb, EilOpCode.CastIsType, EilPlace.Var(isVar), EilOperand.CopyVar(scrutVar), targetTok);
                s.Body.EmitBrIf(curTestBb, EilOperand.MoveVar(isVar), armBb, nextBb);
            }
            else
            {
                armBb = !s.Body.IsBlockTerminated(curTestBb) ? curTestBb : s.Body.DefineBlock();
                nextBb = s.Body.DefineBlock();
            }

            uint curArm = armBb;
            s.PushScope();
            BindPatternLocals(s, curArm, arm.Pattern, EilPlace.Var(scrutVar));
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

        if (anyFallsThrough)
        {
            bb = joinBb;
        }
        else
        {
            // All arms terminated; still ensure joinBb has a terminator.
            s.Body.EmitUnreachable(joinBb);
            bb = joinBb;
        }
        return EilOperand.MoveVar(resultVar);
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
        s.TryDepth++;
        var tryVal = LowerBlockExpr(s, ref curTry, tryExpr.TryBlock);
        s.TryDepth--;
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
            s.TryDepth++;
            _ = LowerBlockExpr(s, ref curFin, finClause.Block);
            s.TryDepth--;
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
