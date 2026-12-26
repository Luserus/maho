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
                        s.EmitScopeExitNoPop(bb, s.Scopes.Count, excludeVar: GetMovedVar(val));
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
                        string varName = decl.Identifier is SimpleName sn ? sn.Name.Value : decl.Identifier.ToString() ?? string.Empty;
                        uint slot = s.LocalVarSlotsBySyntax is not null && s.LocalVarSlotsBySyntax.TryGetValue(varDecl.Declaration, out uint bySyn)
                            ? bySyn
                            : s.EnsureVar(bb, varName);
                        var rhs = LowerExpr(s, ref bb, init.Initializer);
                        if (!s.Body.IsBlockTerminated(bb))
                        {
                            s.Body.EmitAssignInit(bb, EilPlace.Var(slot), rhs);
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

        uint resultVar = s.AllocTemp(bb);
        uint thenBb = s.Body.DefineBlock();
        uint elseBb = s.Body.DefineBlock();
        s.Body.EmitBrIf(bb, cond, thenBb, elseBb);

        uint curThen = thenBb;
        var thenVal = LowerExpr(s, ref curThen, ifExpr.ThenExpression);
        bool thenTerminated = s.Body.IsBlockTerminated(curThen);

        uint curElse = elseBb;
        EilOperand? elseVal = null;
        if (ifExpr.ElseExpression is { } elseExpr)
            elseVal = LowerExpr(s, ref curElse, elseExpr.Expression);
        bool elseTerminated = s.Body.IsBlockTerminated(curElse);

        if (!thenTerminated || !elseTerminated)
        {
            uint joinBb = s.Body.DefineBlock();
            if (!thenTerminated)
            {
                s.Body.EmitAssignInit(curThen, EilPlace.Var(resultVar), thenVal);
                s.Body.EmitBr(curThen, joinBb);
            }
            if (!elseTerminated)
            {
                if (elseVal is not null)
                    s.Body.EmitAssignInit(curElse, EilPlace.Var(resultVar), elseVal);
                s.Body.EmitBr(curElse, joinBb);
            }
            bb = joinBb;
        }
        else
        {
            bb = curElse;
        }
        return EilOperand.MoveVar(resultVar);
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
                    Maho.Resolution.ConstantValueKind.Int => EilOperand.Constant(EilConst.Int(s.Ctx.I32TypeToken, (long)elem.AsInt)),
                    Maho.Resolution.ConstantValueKind.Bool => EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, elem.AsBool ? 1 : 0)),
                    Maho.Resolution.ConstantValueKind.Str => EilOperand.Constant(EilConst.Str(s.Ctx.StrTypeToken, s.Ctx.Builder.UserStrings.Add(elem.AsStr))),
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

        // Standard iterator loop skeleton over Iterable.Iterate / Iterator.Next.
        uint iterVar = s.AllocTemp(bb);
        var collVal = LowerExpr(s, ref bb, forExpr.Collection);
        if (s.Body.IsBlockTerminated(bb))
            return collVal;
        s.Body.EmitAssignInit(bb, EilPlace.Var(iterVar), collVal);

        uint headBb = s.Body.DefineBlock();
        uint bodyBb = s.Body.DefineBlock();
        uint exitBb = s.Body.DefineBlock();
        s.Body.EmitBr(bb, headBb);

        uint hasNext = s.AllocTemp(headBb);
        s.Body.EmitCmpIsNull(headBb, EilPlace.Var(hasNext), EilOperand.CopyVar(iterVar));
        s.Body.EmitBrIf(headBb, EilOperand.MoveVar(hasNext), exitBb, bodyBb);

        s.Loops.Push((headBb, exitBb, s.Scopes.Count));
        uint curBody = bodyBb;
        if (forExpr.Declaration is { } decl && decl.Declarator.Identifier is SimpleName loopSn)
        {
            uint elemVar = s.EnsureVar(curBody, loopSn.Name.Value);
            s.Body.EmitAssignInit(curBody, EilPlace.Var(elemVar), EilOperand.CopyVar(iterVar));
        }
        _ = LowerExpr(s, ref curBody, forExpr.Body);
        if (!s.Body.IsBlockTerminated(curBody))
            s.Body.EmitBr(curBody, headBb);
        s.Loops.Pop();

        bb = exitBb;
        uint unitVar = s.AllocTemp(bb);
        s.Body.EmitAggStruct(bb, EilPlace.Var(unitVar), unitTok, []);
        return EilOperand.MoveVar(unitVar);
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
            uint armBb = s.Body.DefineBlock();
            uint nextBb = isLast ? armBb : s.Body.DefineBlock();

            if (arm.Pattern is WildcardPattern or VariablePattern || isLast)
            {
                if (!s.Body.IsBlockTerminated(curTestBb))
                    s.Body.EmitBr(curTestBb, armBb);
            }
            else if (arm.Pattern is EnumVariantPattern evp && res.ResolvedTree.TryGetReference(evp, out var vHandle))
            {
                uint discVar = s.AllocTemp(curTestBb);
                s.Body.EmitAggDiscriminant(curTestBb, EilPlace.Var(discVar), EilPlace.Var(scrutVar));
                long discVal = res.GetEnumVariantSymbol(vHandle)?.DiscriminantValue ?? 0;
                s.Body.EmitSwitch(curTestBb, EilOperand.MoveVar(discVar), nextBb, [(discVal, armBb)]);
            }
            else if (arm.Pattern is LiteralPattern lp)
            {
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
                var targetTok = ResolveTypeToken(s.Ctx, tp.Type, s.IsOpenGeneric);
                uint isVar = s.AllocTemp(curTestBb);
                s.Body.EmitCast(curTestBb, EilOpCode.CastIsType, EilPlace.Var(isVar), EilOperand.CopyVar(scrutVar), targetTok);
                s.Body.EmitBrIf(curTestBb, EilOperand.MoveVar(isVar), armBb, nextBb);
            }
            else
            {
                s.Body.EmitBr(curTestBb, armBb);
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
        var tryVal = LowerBlockExpr(s, ref curTry, tryExpr.TryBlock);
        if (!s.Body.IsBlockTerminated(curTry))
        {
            if (tryExpr.FinallyClause is { } finNormal)
                _ = LowerBlockExpr(s, ref curTry, finNormal.Block);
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
            var hVal = LowerBlockExpr(s, ref curH, cc.Block);
            if (!s.Body.IsBlockTerminated(curH))
            {
                if (tryExpr.FinallyClause is { } finCatch)
                    _ = LowerBlockExpr(s, ref curH, finCatch.Block);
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
            _ = LowerBlockExpr(s, ref curFin, finClause.Block);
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
