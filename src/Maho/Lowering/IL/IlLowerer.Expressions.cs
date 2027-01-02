using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.Heaps;
using EishoCodec.IL;
using EishoCodec.Tables;
using Maho.Lowering.Metadata;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Lowering.IL;

internal sealed partial class IlLowerer
{
    private static bool TryLowerConstantValue(LoweringContext ctx, Expression expr, SymbolHandle handle, out EilOperand operand)
    {
        var cv = ctx.Resolution.TryGetConstantValue(expr, out var exprCv) && exprCv.Kind != ConstantValueKind.None
            ? exprCv
            : (ctx.Resolution.GetSymbol(handle) is ConstantSymbol cs ? cs.Value : ConstantValue.None);
        var constType = ctx.Resolution.GetSymbol(handle) is ConstantSymbol cSym ? cSym.Type : TypeRef.Unresolved;
        MetaToken typeTok = constType.Handle is { } th ? MetadataLowerer.GetOrCreateTypeToken(ctx, th) : MetaToken.Null;

        operand = default!;
        switch (cv.Kind)
        {
            case ConstantValueKind.Int:
                if (cv.AsInt < long.MinValue || cv.AsInt > ulong.MaxValue)
                    return false;
                long i64 = cv.AsInt >= 0
                    ? unchecked((long)(ulong)cv.AsInt)
                    : (long)cv.AsInt;
                operand = EilOperand.Constant(EilConst.Int(typeTok.IsNull ? ctx.I32TypeToken : typeTok, i64));
                return true;
            case ConstantValueKind.Float:
                if (constType.Handle is { } fth && ctx.Resolution.DiscoveredIntrinsics.TryGetKind(fth, out var fKind))
                {
                    if (fKind == IntrinsicTypeKind.Float16)
                    {
                        operand = EilOperand.Constant(EilConst.Float16(typeTok, (Half)cv.AsFloat));
                        return true;
                    }
                    if (fKind == IntrinsicTypeKind.Float32)
                    {
                        operand = EilOperand.Constant(EilConst.Float32(typeTok, (float)cv.AsFloat));
                        return true;
                    }
                    if (fKind == IntrinsicTypeKind.Float64)
                    {
                        operand = EilOperand.Constant(EilConst.Float64(typeTok, cv.AsFloat));
                        return true;
                    }
                    if (fKind == IntrinsicTypeKind.Float128)
                        return false;
                }
                operand = EilOperand.Constant(EilConst.Float64(typeTok.IsNull ? ctx.F64TypeToken : typeTok, cv.AsFloat));
                return true;
            case ConstantValueKind.Float128:
                operand = EilOperand.Constant(EilConst.Float128(typeTok, cv.AsFloat128Bits));
                return true;
            case ConstantValueKind.Bool:
                operand = EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, cv.AsBool ? 1 : 0));
                return true;
            case ConstantValueKind.Str:
                operand = EilOperand.Constant(EilConst.Str(ctx.StrTypeToken, ctx.Builder.UserStrings.Add(cv.AsStr)));
                return true;
            default:
                operand = default!;
                return false;
        }
    }

    private static int? TryFoldArrayTotalLength(LoweringContext ctx, ArraySemanticType arr)
    {
        if (arr.Sizes.Count == 0)
            return null;
        long total = 1;
        foreach (var sizeExpr in arr.Sizes)
        {
            var folded = Maho.Resolution.Passes.ConstantFoldingPass.Evaluate(sizeExpr, ctx.Resolution);
            if (folded.Kind != ConstantValueKind.Int &&
                sizeExpr is NamedExpression named &&
                ctx.Resolution.ResolvedTree.TryGetReference(named, out var h) &&
                ctx.Resolution.GetSymbol(h) is ConstantSymbol cs &&
                cs.Value.Kind == ConstantValueKind.Int)
            {
                folded = cs.Value;
            }
            if (folded.Kind != ConstantValueKind.Int)
                folded = Maho.Resolution.Passes.ConstantFoldingPass.EvaluateWithoutTypes(sizeExpr, ctx.Resolution.GlobalScope, ctx.Resolution);
            if (folded.Kind != ConstantValueKind.Int || folded.AsInt < 0 || folded.AsInt > int.MaxValue)
                return null;
            total *= (long)folded.AsInt;
            if (total > int.MaxValue)
                return null;
        }
        return (int)total;
    }

    private static EilOperand LowerExpr(LowerState s, ref uint bb, Expression expr)
    {
        var res = s.Ctx.Resolution;

        switch (expr)
        {
            case LiteralExpression lit:
                return EmitLiteralValue(s.Ctx, lit);

            case SelfExpression:
                return s.ReadPlace(EilPlace.Var(0));

            case IdentifierNameExpression id:
                {
                    string name = id.Identifier.Value;
                    if (string.Equals(name, "true", StringComparison.Ordinal))
                        return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 1));
                    if (string.Equals(name, "false", StringComparison.Ordinal))
                        return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0));
                    if (s.ConstParams.TryGetValue(name, out var cp))
                        return EilOperand.Constant(EilConst.Param(cp.TypeTok, cp.Index));

                    if (res.ResolvedTree.TryGetReference(id, out var handle))
                    {
                        if (s.VarByHandle.TryGetValue(handle, out uint slotByH))
                        {
                            var opH = s.ReadPlace(EilPlace.Var(slotByH));
                            s.MarkMoved(bb, opH);
                            return opH;
                        }
                        if (handle.Kind == SymbolKind.Constant)
                        {
                            if (s.Ctx.SymbolTokens.TryGetValue(handle, out var cTok))
                                return EilOperand.Constant(EilConst.Def(cTok));
                            if (TryLowerConstantValue(s.Ctx, id, handle, out var cOp))
                                return cOp;
                            var cRefTok = MetadataLowerer.ResolveConstantToken(s.Ctx, handle);
                            if (!cRefTok.IsNull)
                                return EilOperand.Constant(EilConst.Def(cRefTok));
                        }
                        if (handle.Kind == SymbolKind.Field && TryLowerPlace(s, ref bb, id, out var fPlace, out var fType))
                        {
                            var opF = s.ReadPlace(fPlace, fType);
                            s.MarkMoved(bb, opF);
                            return opF;
                        }
                        if (handle.Kind == SymbolKind.Property && res.GetPropertySymbol(handle) is { } idGetPropSym)
                        {
                            if (idGetPropSym.IntrinsicSignature is not null)
                            {
                                if (string.Equals(idGetPropSym.IntrinsicSignature, "Slice.Length", StringComparison.Ordinal) &&
                                    s.VarSlots.TryGetValue("this", out uint sliceThisSlot))
                                {
                                    var thisType = s.VarTypes.TryGetValue(sliceThisSlot, out var st) ? st : TypeRef.Unresolved;
                                    var slicePlace = thisType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType
                                        ? EilPlace.Var(sliceThisSlot, EilPlaceProj.DerefRef())
                                        : EilPlace.Var(sliceThisSlot);
                                    uint sDst = s.AllocTemp(bb);
                                    s.Body.EmitAggSliceLen(bb, EilPlace.Var(sDst), s.ReadPlace(slicePlace, thisType));
                                    return EilOperand.MoveVar(sDst);
                                }
                                s.Ctx.Diagnostics.ReportMissingLoweringTarget($"intrinsic property '{idGetPropSym.IntrinsicSignature}'", id.GetSpan() ?? default, id.GetSource());
                                return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                            }

                            var getterTok = MetadataLowerer.ResolvePropertyAccessorToken(s.Ctx, handle, isSetter: false);
                            if (!getterTok.IsNull)
                            {
                                bool isStaticProp = idGetPropSym.Flags.HasFlag(FunctionFlags.Static) || idGetPropSym.GetterFlags.HasFlag(FunctionFlags.Static);
                                uint dst = s.AllocTemp(bb);
                                if (isStaticProp)
                                {
                                    s.Body.EmitCall(bb, EilPlace.Var(dst), getterTok, []);
                                    return EilOperand.MoveVar(dst);
                                }
                                if (s.VarSlots.TryGetValue("this", out uint thisSlot))
                                {
                                    var thisType = s.VarTypes.TryGetValue(thisSlot, out var tt) ? tt : TypeRef.Unresolved;
                                    if (thisType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType)
                                    {
                                        s.Body.EmitCall(bb, EilPlace.Var(dst), getterTok, [EilOperand.Copy(EilPlace.Var(thisSlot))]);
                                    }
                                    else
                                    {
                                        uint recvPtr = s.AllocTemp(bb);
                                        s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), EilPlace.Var(thisSlot), EilBorrowKind.EphemeralCall);
                                        s.Body.EmitCall(bb, EilPlace.Var(dst), getterTok, [EilOperand.MoveVar(recvPtr)]);
                                        s.Body.EmitBorrowEnd(bb, recvPtr);
                                    }
                                    return EilOperand.MoveVar(dst);
                                }
                            }
                        }
                        if (handle.Kind == SymbolKind.GlobalVariable && s.Ctx.SymbolTokens.TryGetValue(handle, out var gTok))
                            return s.ReadPlace(EilPlace.Global(gTok));
                        if (handle.Kind is SymbolKind.Function)
                        {
                            var fnTok = MetadataLowerer.ResolveCallableToken(s.Ctx, handle);
                            if (!fnTok.IsNull)
                            {
                                uint tmp = s.AllocTemp(bb);
                                s.Body.EmitAggFnPtr(bb, EilPlace.Var(tmp), fnTok);
                                return EilOperand.MoveVar(tmp);
                            }
                        }
                        if (handle.Kind is SymbolKind.EnumVariant or SymbolKind.UnionVariant)
                        {
                            var vTok = ResolveVariantToken(s.Ctx, handle);
                            uint tmp = s.AllocTemp(bb);
                            s.Body.EmitAggVariant(bb, EilPlace.Var(tmp), vTok, []);
                            return EilOperand.MoveVar(tmp);
                        }
                    }

                    if (s.VarSlots.TryGetValue(name, out uint v))
                    {
                        var opV = s.ReadPlace(EilPlace.Var(v));
                        s.MarkMoved(bb, opV);
                        return opV;
                    }
                    if (s.Callables.TryGetValue(name, out var fnByName))
                    {
                        uint tmp = s.AllocTemp(bb);
                        s.Body.EmitAggFnPtr(bb, EilPlace.Var(tmp), fnByName);
                        return EilOperand.MoveVar(tmp);
                    }
                    s.Ctx.Diagnostics.ReportMissingLoweringTarget($"identifier '{name}'", id.GetSpan() ?? default, id.GetSource());
                    return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                }

            case ParenthesizedExpression paren:
                return LowerExpr(s, ref bb, paren.Expression);

            case UnaryExpression unary:
                {
                    if (unary.OperatorToken.Kind == TokenKind.Ampersand)
                    {
                        var targetPlace = LowerToPlace(s, ref bb, unary.Operand, out _);
                        if (!res.ResolvedTree.TryGetReference(unary, out var addrHandle))
                        {
                            if (unary.IsOutAddressOf)
                            {
                                uint outPtrVar = s.AllocTemp(bb);
                                s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(outPtrVar), targetPlace, EilBorrowKind.AliasOrRef);
                                TrackBorrow(s, outPtrVar);
                                return EilOperand.MoveVar(outPtrVar);
                            }
                            s.Ctx.Diagnostics.ReportMissingLoweringTarget($"address-of operator '{unary.OperatorToken.Value}'", unary.OperatorToken.Span, unary.GetSource());
                            return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                        }

                        if (TryGetIntrinsicFuncKind(res, addrHandle, out var addrKind) &&
                            addrKind is IntrinsicFunctionKind.StructAddressOf or IntrinsicFunctionKind.StructAddressOfMut or IntrinsicFunctionKind.StructAddressOfOut)
                        {
                            uint ptrVar = s.AllocTemp(bb);
                            s.Body.EmitBorrow(bb, unary.IsMutableAddressOf || unary.IsOutAddressOf, EilPlace.Var(ptrVar), targetPlace, EilBorrowKind.AliasOrRef);
                            TrackBorrow(s, ptrVar);
                            return EilOperand.MoveVar(ptrVar);
                        }

                        uint recvPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, unary.IsMutableAddressOf || unary.IsOutAddressOf, EilPlace.Var(recvPtr), targetPlace, EilBorrowKind.EphemeralCall);
                        var addrRetType = res.GetExpressionType(unary);
                        uint addrDst = addrRetType.HasValue ? s.AllocTemp(bb, addrRetType.Value) : s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(addrDst), addrHandle, [EilOperand.MoveVar(recvPtr)], ExtractGenericTypeArgs(res, unary.Operand));
                        s.Body.EmitBorrowEnd(bb, recvPtr);
                        return EilOperand.MoveVar(addrDst);
                    }
                    if (unary.IsOutManagedReference)
                    {
                        var outTarget = LowerToPlace(s, ref bb, unary.Operand, out _);
                        uint outPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(outPtr), outTarget, EilBorrowKind.AliasOrRef);
                        TrackBorrow(s, outPtr);
                        return EilOperand.MoveVar(outPtr);
                    }
                    if (unary.OperatorToken.Kind == TokenKind.Asterisk)
                    {
                        if (!res.ResolvedTree.TryGetReference(unary, out var derefHandle))
                        {
                            s.Ctx.Diagnostics.ReportMissingLoweringTarget("dereference operator '*'", unary.OperatorToken.Span, unary.GetSource());
                            return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                        }

                        if (TryGetIntrinsicFuncKind(res, derefHandle, out var derefKind) && IsIntrinsicDerefKind(derefKind))
                        {
                            var derefPlace = LowerToPlace(s, ref bb, unary, out var derefType);
                            return s.ReadPlace(derefPlace, derefType);
                        }

                        var dOperand = LowerExpr(s, ref bb, unary.Operand);
                        if (s.Body.IsBlockTerminated(bb))
                            return dOperand;
                        var dRetType = res.GetExpressionType(unary);
                        uint dDst = dRetType.HasValue ? s.AllocTemp(bb, dRetType.Value) : s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(dDst), derefHandle, [dOperand], ExtractGenericTypeArgs(res, unary.Operand));
                        return EilOperand.MoveVar(dDst);
                    }

                    var operand = LowerExpr(s, ref bb, unary.Operand);
                    if (s.Body.IsBlockTerminated(bb))
                        return operand;

                    if (res.ResolvedTree.TryGetReference(unary, out var uHandle))
                    {
                        var uRetType = res.GetExpressionType(unary);
                        uint tmp = uRetType.HasValue ? s.AllocTemp(bb, uRetType.Value) : s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(tmp), uHandle, [operand], ExtractGenericTypeArgs(res, unary.Operand));
                        return EilOperand.MoveVar(tmp);
                    }

                    s.Ctx.Diagnostics.ReportMissingLoweringTarget($"unary operator '{unary.OperatorToken.Value}'", unary.OperatorToken.Span, unary.GetSource());
                    return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                }

            case BinaryExpression bin:
                {
                    if (!res.ResolvedTree.TryGetReference(bin, out var opHandle))
                    {
                        s.Ctx.Diagnostics.ReportMissingLoweringTarget($"binary operator '{bin.OperatorToken.Value}'", bin.OperatorToken.Span, bin.GetSource());
                        return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                    }

                    // C++ semantics: short-circuit ONLY for intrinsic Bool.LogicalAnd / Bool.LogicalOr.
                    // User-defined LogicalAnd / LogicalOr are eager method calls, and bitwise & / | NEVER short-circuit.
                    if (bin.OperatorToken.Kind is TokenKind.AmpersandAmpersand or TokenKind.VerticalBarVerticalBar &&
                        TryGetIntrinsicFuncKind(res, opHandle, out var logKind) &&
                        logKind is IntrinsicFunctionKind.BoolLogicalAnd or IntrinsicFunctionKind.BoolLogicalOr)
                    {
                        bool isAnd = logKind == IntrinsicFunctionKind.BoolLogicalAnd;
                        var lhs = LowerExpr(s, ref bb, bin.LeftExpression);
                        if (s.Body.IsBlockTerminated(bb))
                            return lhs;

                        uint resVar = s.AllocTemp(bb);
                        uint rhsBb = s.Body.DefineBlock();
                        uint shortBb = s.Body.DefineBlock();
                        uint joinBb = s.Body.DefineBlock();

                        if (isAnd)
                            s.Body.EmitBrIf(bb, lhs, rhsBb, shortBb);
                        else
                            s.Body.EmitBrIf(bb, lhs, shortBb, rhsBb);

                        s.Body.EmitAssignInit(shortBb, EilPlace.Var(resVar), EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, isAnd ? 0 : 1)));
                        s.Body.EmitBr(shortBb, joinBb);

                        uint curRhs = rhsBb;
                        var rhs = LowerExpr(s, ref curRhs, bin.RightExpression);
                        if (!s.Body.IsBlockTerminated(curRhs))
                        {
                            s.Body.EmitAssignInit(curRhs, EilPlace.Var(resVar), rhs);
                            s.Body.EmitBr(curRhs, joinBb);
                        }
                        bb = joinBb;
                        return EilOperand.MoveVar(resVar);
                    }

                    var left = LowerExpr(s, ref bb, bin.LeftExpression);
                    if (s.Body.IsBlockTerminated(bb))
                        return left;
                    var right = LowerExpr(s, ref bb, bin.RightExpression);
                    if (s.Body.IsBlockTerminated(bb))
                        return right;

                    var binRetType = res.GetExpressionType(bin);
                    uint tmp = binRetType.HasValue ? s.AllocTemp(bb, binRetType.Value) : s.AllocTemp(bb);
                    EmitResolvedCall(s, bb, EilPlace.Var(tmp), opHandle, [left, right]);
                    return EilOperand.MoveVar(tmp);
                }

            case AssignmentExpression assign:
                {
                    bool isCompound = assign.EqualsOperator.Kind is TokenKind.PlusEquals or TokenKind.MinusEquals
                        or TokenKind.AsteriskEquals or TokenKind.ForwardSlashEquals or TokenKind.PercentageEquals
                        or TokenKind.AmpersandEquals or TokenKind.VerticalBarEquals or TokenKind.CaretEquals
                        or TokenKind.LessThanLessThanEquals or TokenKind.GreaterThanGreaterThanEquals;
                    if (isCompound)
                    {
                        if (TryLowerPlace(s, ref bb, assign.LhsExpression, out var cPlace, out var cType))
                        {
                            var rhs = LowerExpr(s, ref bb, assign.RhsExpression);
                            if (s.Body.IsBlockTerminated(bb))
                                return rhs;
                            if (res.ResolvedTree.TryGetReference(assign, out var opHandle))
                            {
                                uint recvPtr = s.AllocTemp(bb);
                                s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(recvPtr), cPlace, EilBorrowKind.EphemeralCall);
                                uint tmp = s.AllocTemp(bb);
                                EmitResolvedCall(s, bb, EilPlace.Var(tmp), opHandle, [EilOperand.MoveVar(recvPtr), rhs]);
                                s.Body.EmitBorrowEnd(bb, recvPtr);
                            }
                            else
                            {
                                s.Ctx.Diagnostics.ReportMissingLoweringTarget($"compound assignment '{assign.EqualsOperator.Value}'", assign.EqualsOperator.Span, assign.GetSource());
                            }
                            return s.ReadPlace(cPlace, cType);
                        }
                        s.Ctx.Diagnostics.ReportMissingLoweringTarget($"compound assignment target '{assign.EqualsOperator.Value}'", assign.GetSpan() ?? default, assign.GetSource());
                        return LowerExpr(s, ref bb, assign.RhsExpression);
                    }

                    // Unqualified property setter call inside a type or extension member (e.g. `Prop = rhs;`)
                    if (assign.LhsExpression is IdentifierNameExpression propId &&
                        res.ResolvedTree.TryGetReference(propId, out var idPropH) &&
                        idPropH.Kind == SymbolKind.Property &&
                        res.GetPropertySymbol(idPropH) is { } idSetPropSym)
                    {
                        var setterTok = MetadataLowerer.ResolvePropertyAccessorToken(s.Ctx, idPropH, isSetter: true);
                        if (!setterTok.IsNull)
                        {
                            bool isStaticProp = idSetPropSym.Flags.HasFlag(FunctionFlags.Static) || idSetPropSym.SetterFlags.HasFlag(FunctionFlags.Static);
                            var rhs = LowerExpr(s, ref bb, assign.RhsExpression);
                            if (s.Body.IsBlockTerminated(bb))
                                return rhs;
                            uint tmp = s.AllocTemp(bb);
                            if (isStaticProp)
                            {
                                s.Body.EmitCall(bb, EilPlace.Var(tmp), setterTok, [rhs]);
                            }
                            else if (s.VarSlots.TryGetValue("this", out uint thisSlot))
                            {
                                var thisType = s.VarTypes.TryGetValue(thisSlot, out var tt) ? tt : TypeRef.Unresolved;
                                if (thisType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType)
                                {
                                    s.Body.EmitCall(bb, EilPlace.Var(tmp), setterTok, [EilOperand.Copy(EilPlace.Var(thisSlot)), rhs]);
                                }
                                else
                                {
                                    uint recvPtr = s.AllocTemp(bb);
                                    s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(recvPtr), EilPlace.Var(thisSlot), EilBorrowKind.EphemeralCall);
                                    s.Body.EmitCall(bb, EilPlace.Var(tmp), setterTok, [EilOperand.MoveVar(recvPtr), rhs]);
                                    s.Body.EmitBorrowEnd(bb, recvPtr);
                                }
                            }
                            return rhs;
                        }
                    }

                    // Property setter call (static properties omit receiver `this`)
                    if (assign.LhsExpression is MemberAccessExpression propMa &&
                        res.ResolvedTree.TryGetReference(propMa, out var propH) &&
                        propH.Kind == SymbolKind.Property &&
                        res.GetPropertySymbol(propH) is { } setPropSym)
                    {
                        var setterTok = MetadataLowerer.ResolvePropertyAccessorToken(s.Ctx, propH, isSetter: true);
                        if (!setterTok.IsNull)
                        {
                            bool isStaticProp = setPropSym.Flags.HasFlag(FunctionFlags.Static) || setPropSym.SetterFlags.HasFlag(FunctionFlags.Static);
                            var rhs = LowerExpr(s, ref bb, assign.RhsExpression);
                            if (s.Body.IsBlockTerminated(bb))
                                return rhs;
                            uint tmp = s.AllocTemp(bb);
                            if (isStaticProp)
                            {
                                s.Body.EmitCall(bb, EilPlace.Var(tmp), setterTok, [rhs]);
                            }
                            else
                            {
                                var recvPlace = LowerToPlace(s, ref bb, propMa.Expression, out var recvType);
                                if (recvType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or AliasSemanticType)
                                {
                                    var recvOp = s.ReadPlace(recvPlace, recvType);
                                    s.Body.EmitCall(bb, EilPlace.Var(tmp), setterTok, [recvOp, rhs]);
                                }
                                else
                                {
                                    uint recvPtr = s.AllocTemp(bb);
                                    s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                                    s.Body.EmitCall(bb, EilPlace.Var(tmp), setterTok, [EilOperand.MoveVar(recvPtr), rhs]);
                                    s.Body.EmitBorrowEnd(bb, recvPtr);
                                }
                            }
                            return rhs;
                        }
                    }

                    // Generic indexer setter
                    if (assign.LhsExpression is GenericIndexExpression gi &&
                        res.ResolvedTree.TryGetGenericSetterMethod(gi, out var gSet))
                    {
                        var rhs = LowerExpr(s, ref bb, assign.RhsExpression);
                        if (s.Body.IsBlockTerminated(bb))
                            return rhs;
                        var recvPlace = LowerToPlace(s, ref bb, gi.Expression, out _);
                        uint recvPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                        uint tmp = s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(tmp), ResolutionContext.FindHandleInScope(gSet.Method), [EilOperand.MoveVar(recvPtr), rhs]);
                        s.Body.EmitBorrowEnd(bb, recvPtr);
                        return rhs;
                    }

                    // Overloaded indexer setter
                    if (assign.LhsExpression is IndexExpression idxAssign &&
                        res.ResolvedTree.TryGetReference(idxAssign, out var setH) &&
                        setH.Kind is SymbolKind.Function or SymbolKind.Function)
                    {
                        var rhs = LowerExpr(s, ref bb, assign.RhsExpression);
                        if (s.Body.IsBlockTerminated(bb))
                            return rhs;
                        var recvPlace = LowerToPlace(s, ref bb, idxAssign.Expression, out _);
                        uint recvPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                        var args = new List<EilOperand>(idxAssign.Arguments.Count + 2) { EilOperand.MoveVar(recvPtr) };
                        foreach (var a in idxAssign.Arguments)
                            args.Add(LowerExpr(s, ref bb, a));
                        args.Add(rhs);
                        uint tmp = s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(tmp), setH, args);
                        s.Body.EmitBorrowEnd(bb, recvPtr);
                        return rhs;
                    }

                    // General place assignment (local, global, field, deref, array index, tuple elem)
                    if (TryLowerPlace(s, ref bb, assign.LhsExpression, out var dstPlace, out var dstType))
                    {
                        var rhs = LowerExpr(s, ref bb, assign.RhsExpression);
                        if (s.Body.IsBlockTerminated(bb))
                            return rhs;
                        EmitAssignWithLifecycle(s, bb, dstPlace, rhs, dstType);
                        return s.ReadPlace(dstPlace, dstType);
                    }

                    if (assign.LhsExpression is IdentifierNameExpression lhsId)
                    {
                        uint slot = s.EnsureVar(bb, lhsId.Identifier.Value);
                        var rhs = LowerExpr(s, ref bb, assign.RhsExpression);
                        if (s.Body.IsBlockTerminated(bb))
                            return rhs;
                        s.Body.EmitAssign(bb, EilPlace.Var(slot), rhs);
                        return s.ReadPlace(EilPlace.Var(slot));
                    }

                    s.Ctx.Diagnostics.ReportMissingLoweringTarget("assignment target", assign.GetSpan() ?? default, assign.GetSource());
                    return LowerExpr(s, ref bb, assign.RhsExpression);
                }

            case MemberAccessExpression ma:
                {
                    // Escaping bound method value -> closure wrapping receiver + method
                    if (res.ResolvedTree.TryGetBoundMethodClosure(ma, out var boundInfo) && !res.ResolvedTree.IsBoundMethodCall(ma))
                    {
                        var recvPlace = LowerToPlace(s, ref bb, ma.Expression, out _);
                        uint capPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(capPtr), recvPlace, EilBorrowKind.AliasOrRef);
                        var closureTok = MetadataLowerer.GetOrCreateTypeToken(s.Ctx, boundInfo.ClosureTypeHandle);
                        var methodTok = MetadataLowerer.ResolveCallableToken(s.Ctx, ResolutionContext.FindHandleInScope(boundInfo.Method));
                        uint dst = s.AllocTemp(bb);
                        s.Body.EmitAggClosure(bb, EilPlace.Var(dst), closureTok, methodTok, [EilOperand.MoveVar(capPtr)]);
                        return EilOperand.MoveVar(dst);
                    }

                    // Property getter call (static properties omit receiver `this`)
                    if (res.ResolvedTree.TryGetReference(ma, out var propH) && propH.Kind == SymbolKind.Property)
                    {
                        if (res.GetPropertySymbol(propH) is { } ps && ps.IntrinsicSignature is not null)
                        {
                            // Intrinsic slice/array Length property
                            if (string.Equals(ps.IntrinsicSignature, "Slice.Length", StringComparison.Ordinal))
                            {
                                var recv = LowerExpr(s, ref bb, ma.Expression);
                                uint dst = s.AllocTemp(bb);
                                s.Body.EmitAggSliceLen(bb, EilPlace.Var(dst), recv);
                                return EilOperand.MoveVar(dst);
                            }
                            s.Ctx.Diagnostics.ReportMissingLoweringTarget($"intrinsic property '{ps.IntrinsicSignature}'", ma.GetSpan() ?? default, ma.GetSource());
                            return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                        }

                        var getterTok = MetadataLowerer.ResolvePropertyAccessorToken(s.Ctx, propH, isSetter: false);
                        if (!getterTok.IsNull && res.GetPropertySymbol(propH) is { } getPropSym)
                        {
                            bool isStaticProp = getPropSym.Flags.HasFlag(FunctionFlags.Static) || getPropSym.GetterFlags.HasFlag(FunctionFlags.Static);
                            uint dst = s.AllocTemp(bb);
                            if (isStaticProp)
                            {
                                if (getPropSym.Parent is { } propOwnerH &&
                                    res.GetTypeSymbol(res.UnwrapAlias(propOwnerH)) is { TypeKind: TypeKind.Trait } &&
                                    res.GetExpressionType(ma.Expression) is { } recvTy &&
                                    recvTy.Kind != TypeRefKind.Unresolved && !recvTy.IsError)
                                {
                                    getterTok = MetadataLowerer.GetOrCreateMethodSpec(s.Ctx, getterTok, [recvTy], s.IsOpenGeneric);
                                }
                                s.Body.EmitCall(bb, EilPlace.Var(dst), getterTok, []);
                            }
                            else
                            {
                                var recvPlace = LowerToPlace(s, ref bb, ma.Expression, out var recvType);
                                if (recvType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or AliasSemanticType)
                                {
                                    var recvOp = s.ReadPlace(recvPlace, recvType);
                                    s.Body.EmitCall(bb, EilPlace.Var(dst), getterTok, [recvOp]);
                                }
                                else
                                {
                                    uint recvPtr = s.AllocTemp(bb);
                                    s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                                    s.Body.EmitCall(bb, EilPlace.Var(dst), getterTok, [EilOperand.MoveVar(recvPtr)]);
                                    s.Body.EmitBorrowEnd(bb, recvPtr);
                                }
                            }
                            return EilOperand.MoveVar(dst);
                        }
                    }

                    // Enum unit variant accessed as Type.Variant
                    if (res.ResolvedTree.TryGetReference(ma, out var vh) && vh.Kind is SymbolKind.EnumVariant or SymbolKind.UnionVariant)
                    {
                        var vTok = ResolveVariantToken(s.Ctx, vh);
                        uint dst = s.AllocTemp(bb);
                        s.Body.EmitAggVariant(bb, EilPlace.Var(dst), vTok, []);
                        return EilOperand.MoveVar(dst);
                    }

                    // Constant accessed as Type.Const (or T.Const / self.Const on a trait bound)
                    if (res.ResolvedTree.TryGetReference(ma, out var ch) && ch.Kind == SymbolKind.Constant)
                    {
                        var cSym = res.GetConstantSymbol(ch);
                        if (cSym is not null &&
                            cSym.Parent != default &&
                            res.GetTypeSymbol(res.UnwrapAlias(cSym.Parent)) is { TypeKind: TypeKind.Trait } &&
                            res.GetExpressionType(ma.Expression) is { } recvTy &&
                            recvTy.Kind != TypeRefKind.Unresolved && !recvTy.IsError)
                        {
                            var traitTok = MetadataLowerer.ResolveOwnerToken(s.Ctx, res.UnwrapAlias(cSym.Parent));
                            var constTok = MetadataLowerer.ResolveConstantToken(s.Ctx, ch);
                            if (!constTok.IsNull)
                            {
                                var specTok = MetadataLowerer.GetOrCreateConstSpec(s.Ctx, traitTok, constTok, [recvTy], s.IsOpenGeneric);
                                return EilOperand.Constant(EilConst.Def(specTok));
                            }
                        }
                        if (s.Ctx.SymbolTokens.TryGetValue(ch, out var cTok))
                            return EilOperand.Constant(EilConst.Def(cTok));
                        if (TryLowerConstantValue(s.Ctx, ma, ch, out var cOp))
                            return cOp;
                        var cRefTok = MetadataLowerer.ResolveConstantToken(s.Ctx, ch);
                        if (!cRefTok.IsNull)
                            return EilOperand.Constant(EilConst.Def(cRefTok));
                    }

                    // Static/free function or method value accessed as Type.Method
                    if (res.ResolvedTree.TryGetReference(ma, out var mh) && mh.Kind is SymbolKind.Function)
                    {
                        var fnTok = MetadataLowerer.ResolveCallableToken(s.Ctx, mh);
                        if (!fnTok.IsNull)
                        {
                            uint dst = s.AllocTemp(bb);
                            s.Body.EmitAggFnPtr(bb, EilPlace.Var(dst), fnTok);
                            return EilOperand.MoveVar(dst);
                        }
                    }

                    if (TryLowerPlace(s, ref bb, ma, out var p, out var pt))
                        return s.ReadPlace(p, pt);

                    // Named variant read on an untagged structural union: `u.i`
                    var uExprType = res.GetExpressionType(ma.Expression) ?? TypeRef.Unresolved;
                    var uInner = uExprType;
                    while (uInner.SpecialType is AliasSemanticType alU)
                        uInner = alU.TargetType;
                    if (uInner.SpecialType is UntaggedSemanticType untagU)
                        uInner = untagU.InnerType;
                    if (uInner.SpecialType is UnionSemanticType uSem)
                    {
                        foreach (var nv in uSem.NamedVariants)
                        {
                            if (string.Equals(nv.Name, ma.Identifier.Value, StringComparison.Ordinal))
                            {
                                var uOp = LowerExpr(s, ref bb, ma.Expression);
                                if (s.Body.IsBlockTerminated(bb))
                                    return uOp;
                                var nvTok = ResolveTypeRefToken(s.Ctx, nv.Type, s.IsOpenGeneric);
                                uint dst = s.AllocTemp(bb, nv.Type);
                                s.Body.EmitCast(bb, EilOpCode.CastBit, EilPlace.Var(dst), uOp, nvTok);
                                return EilOperand.MoveVar(dst);
                            }
                        }
                    }

                    s.Ctx.Diagnostics.ReportMissingLoweringTarget($"member access '.{ma.Identifier.Value}'", ma.GetSpan() ?? default, ma.GetSource());
                    return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                }

            case IndexExpression idx:
                {
                    if (res.ResolvedTree.TryGetReference(idx, out var getH) && getH.Kind is SymbolKind.Function or SymbolKind.Function)
                    {
                        var recvPlace = LowerToPlace(s, ref bb, idx.Expression, out var idxRecvType);
                        uint recvPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                        var args = new List<EilOperand>(idx.Arguments.Count + 1) { EilOperand.MoveVar(recvPtr) };
                        foreach (var a in idx.Arguments)
                            args.Add(LowerExpr(s, ref bb, a));
                        List<TypeRef>? idxTypeArgs = null;
                        if (res.ResolvedTree.TryGetIndexCallTypeArguments(idx, out var explicitIdxArgs) && explicitIdxArgs.Count > 0)
                        {
                            idxTypeArgs = new List<TypeRef>(explicitIdxArgs);
                        }
                        else
                        {
                            var recvCur = idxRecvType;
                            if (recvCur.SpecialType is ReferenceSemanticType rr) recvCur = rr.ElementType;
                            if (recvCur.SpecialType is GenericSemanticType rg && rg.TypeArguments.Count > 0)
                                idxTypeArgs = new List<TypeRef>(rg.TypeArguments);
                        }
                        uint dst = s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(dst), getH, args, idxTypeArgs);
                        s.Body.EmitBorrowEnd(bb, recvPtr);
                        return EilOperand.MoveVar(dst);
                    }

                    // Built-in Slice / Array range slicing: arr[start..end], arr[..end], arr[start..], arr[..], etc.
                    if (idx.Arguments.Count == 1 && idx.Arguments[0] is RangeExpression rangeArg && !rangeArg.HasStep)
                    {
                        return LowerBuiltInRangeSlice(s, ref bb, idx, rangeArg);
                    }

                    var place = LowerToPlace(s, ref bb, idx, out var elemType);
                    return s.ReadPlace(place, elemType);
                }

            case FromEndExpression fromEnd:
                {
                    var operand = LowerExpr(s, ref bb, fromEnd.Operand);
                    var feType = res.GetExpressionType(fromEnd) ?? TypeRef.Unresolved;
                    var feTok = feType.IsResolved ? ResolveTypeRefToken(s.Ctx, feType, s.IsOpenGeneric) : GetUnitTypeToken(s.Ctx);
                    uint dst = s.AllocTemp(bb, feType);
                    s.Body.EmitAggStruct(bb, EilPlace.Var(dst), feTok, [operand]);
                    return EilOperand.MoveVar(dst);
                }

            case RangeExpression range:
                {
                    var rType = res.GetExpressionType(range) ?? TypeRef.Unresolved;
                    var rTok = rType.IsResolved ? ResolveTypeRefToken(s.Ctx, rType, s.IsOpenGeneric) : GetUnitTypeToken(s.Ctx);
                    var fields = new List<EilOperand>(3);
                    if (range.HasStep)
                    {
                        if (range.Start is not null)
                            fields.Add(LowerExpr(s, ref bb, range.Start));
                        else
                        {
                            var endType = range.End is not null ? (res.GetExpressionType(range.End) ?? TypeRef.Unresolved) : TypeRef.Unresolved;
                            var zeroTok = endType.IsResolved ? ResolveTypeRefToken(s.Ctx, endType, s.IsOpenGeneric) : s.Ctx.USizeTypeToken;
                            fields.Add(EilOperand.Constant(EilConst.Int(zeroTok, 0)));
                        }
                        if (range.End is not null)
                            fields.Add(LowerExpr(s, ref bb, range.End));
                        if (range.Step is not null)
                            fields.Add(LowerExpr(s, ref bb, range.Step));
                    }
                    else
                    {
                        if (range.Start is not null)
                            fields.Add(LowerExpr(s, ref bb, range.Start));
                        if (range.End is not null)
                            fields.Add(LowerExpr(s, ref bb, range.End));
                    }
                    uint dst = s.AllocTemp(bb, rType);
                    s.Body.EmitAggStruct(bb, EilPlace.Var(dst), rTok, fields);
                    return EilOperand.MoveVar(dst);
                }

            case GenericIndexExpression gi:
                {
                    if (res.ResolvedTree.TryGetGenericIndexOperator(gi, out var gInfo))
                    {
                        var recvPlace = LowerToPlace(s, ref bb, gi.Expression, out _);
                        uint recvPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                        uint dst = s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(dst), ResolutionContext.FindHandleInScope(gInfo.Method), [EilOperand.MoveVar(recvPtr)]);
                        s.Body.EmitBorrowEnd(bb, recvPtr);
                        return EilOperand.MoveVar(dst);
                    }
                    s.Ctx.Diagnostics.ReportMissingLoweringTarget("generic index operator", gi.GetSpan() ?? default, gi.GetSource());
                    return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                }

            case GenericNameExpression gn:
                {
                    if (gn.GenericArguments.Count == 1 &&
                        res.ResolvedTree.TryGetGenericIndexOperator(gn, out _) &&
                        res.ResolvedTree.TryGetReference(gn, out var gnH) &&
                        s.VarByHandle.TryGetValue(gnH, out uint tupleSlot))
                    {
                        uint elemIdx = 0;
                        string argText = gn.GenericArguments[0].ToString() ?? "0";
                        _ = uint.TryParse(argText.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out elemIdx);
                        return s.ReadPlace(EilPlace.Var(tupleSlot, new EilPlaceProj { Kind = EilPlaceProjKind.TupleElem, Index = elemIdx }));
                    }
                    s.Ctx.Diagnostics.ReportUnloweredExpression(gn.GetType().Name, gn.GetSpan() ?? default, gn.GetSource());
                    return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                }

            case PackIndexExpression pi:
                {
                    if (TryLowerPlace(s, ref bb, pi, out var p, out var pt))
                        return s.ReadPlace(p, pt);
                    s.Ctx.Diagnostics.ReportMissingLoweringTarget("pack index expression", pi.GetSpan() ?? default, pi.GetSource());
                    return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                }

            case ScopeResolutionExpression sr:
                {
                    if (res.ResolvedTree.TryGetReference(sr, out var sh))
                    {
                        if (sh.Kind == SymbolKind.Constant && s.Ctx.SymbolTokens.TryGetValue(sh, out var cTok))
                            return EilOperand.Constant(EilConst.Def(cTok));
                        if (sh.Kind == SymbolKind.GlobalVariable && s.Ctx.SymbolTokens.TryGetValue(sh, out var gTok))
                            return s.ReadPlace(EilPlace.Global(gTok));
                        if (sh.Kind is SymbolKind.EnumVariant or SymbolKind.UnionVariant)
                        {
                            uint dst = s.AllocTemp(bb);
                            s.Body.EmitAggVariant(bb, EilPlace.Var(dst), ResolveVariantToken(s.Ctx, sh), []);
                            return EilOperand.MoveVar(dst);
                        }
                        if (sh.Kind is SymbolKind.Function)
                        {
                            var fnTok = MetadataLowerer.ResolveCallableToken(s.Ctx, sh);
                            uint dst = s.AllocTemp(bb);
                            s.Body.EmitAggFnPtr(bb, EilPlace.Var(dst), fnTok);
                            return EilOperand.MoveVar(dst);
                        }
                    }
                    s.Ctx.Diagnostics.ReportMissingLoweringTarget($"scope resolution '{sr.Qualifier.Value}::{sr.Member.Identifier.Value}'", sr.GetSpan() ?? default, sr.GetSource());
                    return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                }

            case CallExpression call:
                return LowerCallExpr(s, ref bb, call);

            case ConstructorCallExpression ctorCall:
                return LowerConstructorCall(s, ref bb, ctorCall);

            case ObjectInitializerExpression objInit:
                return LowerObjectInitializer(s, ref bb, objInit);

            case ArrayCreationExpression arrCreate:
                return LowerArrayCreation(s, ref bb, arrCreate);

            case VariantCreationExpression varCreate:
                return LowerVariantCreation(s, ref bb, varCreate);

            case TupleExpression tuple:
                {
                    if (tuple.Arguments.Count == 0)
                    {
                        var unitTok = GetUnitTypeToken(s.Ctx);
                        uint u = s.AllocTemp(bb);
                        s.Body.EmitAggTuple(bb, EilPlace.Var(u), unitTok, []);
                        return EilOperand.MoveVar(u);
                    }
                    var elems = new List<EilOperand>(tuple.Arguments.Count);
                    foreach (var a in tuple.Arguments)
                    {
                        var ev = LowerExpr(s, ref bb, a);
                        if (s.Body.IsBlockTerminated(bb))
                            return ev;
                        elems.Add(ev);
                    }
                    var tupTok = res.GetExpressionType(tuple) is { IsResolved: true } tupTy
                        ? ResolveTypeRefToken(s.Ctx, tupTy, s.IsOpenGeneric)
                        : GetUnitTypeToken(s.Ctx);
                    uint dst = s.AllocTemp(bb);
                    s.Body.EmitAggTuple(bb, EilPlace.Var(dst), tupTok, elems);
                    return EilOperand.MoveVar(dst);
                }

            case CollectionExpression coll:
                {
                    var colType = res.GetExpressionType(coll);
                    if (res.ResolvedTree.TryGetReference(coll, out var addMethodH) &&
                        addMethodH.Kind is SymbolKind.Function or SymbolKind.Function)
                    {
                        var typeTok = colType is { IsResolved: true }
                            ? ResolveTypeRefToken(s.Ctx, colType.Value, s.IsOpenGeneric)
                            : GetUnitTypeToken(s.Ctx);
                        uint dst = s.AllocTemp(bb);
                        if (colType is { IsResolved: true })
                            s.VarTypes[dst] = colType.Value;
                        s.Body.EmitAssign(bb, EilPlace.Var(dst), EilOperand.Constant(EilConst.Init(EilConstInitKind.Default, typeTok)));

                        List<TypeRef>? colTypeArgs = colType?.SpecialType is GenericSemanticType cg && cg.TypeArguments.Count > 0
                            ? [.. cg.TypeArguments]
                            : null;

                        foreach (var mod in coll.Modifiers)
                        {
                            if (mod is CollectionConstructorModifier withMod &&
                                res.ResolvedTree.TryGetReference(withMod, out var withMethodH) &&
                                withMethodH.Kind is SymbolKind.Function or SymbolKind.Function)
                            {
                                var withArgs = new List<EilOperand>(withMod.Arguments.Count + 1);
                                uint recvPtr = s.AllocTemp(bb);
                                s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(recvPtr), EilPlace.Var(dst), EilBorrowKind.EphemeralCall);
                                withArgs.Add(EilOperand.MoveVar(recvPtr));
                                foreach (var arg in withMod.Arguments)
                                {
                                    var av = LowerExpr(s, ref bb, arg);
                                    if (s.Body.IsBlockTerminated(bb))
                                        return av;
                                    withArgs.Add(av);
                                }
                                uint tmp = s.AllocTemp(bb);
                                EmitResolvedCall(s, bb, EilPlace.Var(tmp), withMethodH, withArgs, colTypeArgs);
                                s.Body.EmitBorrowEnd(bb, recvPtr);
                            }
                        }

                        foreach (var item in coll.Expressions)
                        {
                            IReadOnlyList<Expression> terms = item is MultiTermExpression mt ? [.. mt.Terms] : [item];
                            var addArgs = new List<EilOperand>(terms.Count + 1);
                            uint recvPtr = s.AllocTemp(bb);
                            s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(recvPtr), EilPlace.Var(dst), EilBorrowKind.EphemeralCall);
                            addArgs.Add(EilOperand.MoveVar(recvPtr));
                            foreach (var term in terms)
                            {
                                var tv = LowerExpr(s, ref bb, term);
                                if (s.Body.IsBlockTerminated(bb))
                                    return tv;
                                addArgs.Add(tv);
                            }
                            uint tmp = s.AllocTemp(bb);
                            EmitResolvedCall(s, bb, EilPlace.Var(tmp), addMethodH, addArgs, colTypeArgs);
                            s.Body.EmitBorrowEnd(bb, recvPtr);
                        }

                        return EilOperand.MoveVar(dst);
                    }

                    var elems = new List<EilOperand>(coll.Expressions.Count);
                    foreach (var e in coll.Expressions)
                    {
                        EilOperand ev;
                        if (e is MultiTermExpression mt)
                        {
                            var termOps = new List<EilOperand>(mt.Terms.Count);
                            foreach (var term in mt.Terms)
                            {
                                var tv = LowerExpr(s, ref bb, term);
                                if (s.Body.IsBlockTerminated(bb))
                                    return tv;
                                termOps.Add(tv);
                            }
                            var elemType = res.GetExpressionType(mt);
                            if (elemType is not { IsResolved: true })
                            {
                                elemType = colType?.SpecialType switch
                                {
                                    ArraySemanticType arrS => arrS.ElementType,
                                    SliceSemanticType slS => slS.ElementType,
                                    _ => null
                                };
                            }
                            var tupleTok = elemType is { IsResolved: true }
                                ? ResolveTypeRefToken(s.Ctx, elemType.Value, s.IsOpenGeneric)
                                : s.Ctx.TupleTypeDefToken;
                            uint tDst = s.AllocTemp(bb);
                            s.Body.EmitAggTuple(bb, EilPlace.Var(tDst), tupleTok, termOps);
                            ev = EilOperand.MoveVar(tDst);
                        }
                        else
                        {
                            ev = LowerExpr(s, ref bb, e);
                            if (s.Body.IsBlockTerminated(bb))
                                return ev;
                        }
                        elems.Add(ev);
                    }
                    var arrTok = colType is { IsResolved: true }
                        ? ResolveTypeRefToken(s.Ctx, colType.Value, s.IsOpenGeneric)
                        : GetUnitTypeToken(s.Ctx);

                    CollectionConstructorModifier? arrWithMod = null;
                    foreach (var mod in coll.Modifiers)
                    {
                        if (mod is CollectionConstructorModifier wm && wm.Arguments.Count == 1)
                        {
                            arrWithMod = wm;
                            break;
                        }
                    }

                    if (arrWithMod is not null && colType?.SpecialType is ArraySemanticType fixedArrWith)
                    {
                        int? totalLen = TryFoldArrayTotalLength(s.Ctx, fixedArrWith);
                        var fillExpr = arrWithMod.Arguments[0];
                        if (totalLen is { } total && elems.Count >= total)
                        {
                            uint fullDst = s.AllocTemp(bb);
                            if (colType is { IsResolved: true })
                                s.VarTypes[fullDst] = colType.Value;
                            // All slots initialized by explicit elements; skip with(...).
                            s.Body.EmitAggArray(bb, EilPlace.Var(fullDst), arrTok, elems);
                            return EilOperand.MoveVar(fullDst);
                        }
                        if (totalLen is { } totalFill && totalFill > 0)
                        {
                            var fillOp = LowerExpr(s, ref bb, fillExpr);
                            if (s.Body.IsBlockTerminated(bb))
                                return fillOp;

                            uint withDst = s.AllocTemp(bb);
                            if (colType is { IsResolved: true })
                                s.VarTypes[withDst] = colType.Value;

                            // Preserve exact with(...) + Uninit semantics as a single atomic IL instruction.
                            s.Body.EmitAggArrayWith(
                                bb,
                                EilPlace.Var(withDst),
                                arrTok,
                                fillOp,
                                EilOperand.Constant(EilConst.Int(s.Ctx.I64TypeToken, totalFill)),
                                elems);
                            return EilOperand.MoveVar(withDst);
                        }
                    }

                    uint arrDst = s.AllocTemp(bb);
                    if (colType is { IsResolved: true })
                        s.VarTypes[arrDst] = colType.Value;
                    s.Body.EmitAggArray(bb, EilPlace.Var(arrDst), arrTok, elems);
                    return EilOperand.MoveVar(arrDst);
                }

            case MultiTermExpression mt:
                {
                    var termOps = new List<EilOperand>(mt.Terms.Count);
                    foreach (var term in mt.Terms)
                    {
                        var tv = LowerExpr(s, ref bb, term);
                        if (s.Body.IsBlockTerminated(bb))
                            return tv;
                        termOps.Add(tv);
                    }
                    var mtType = res.GetExpressionType(mt);
                    var tupleTok = mtType is { IsResolved: true }
                        ? ResolveTypeRefToken(s.Ctx, mtType.Value, s.IsOpenGeneric)
                        : s.Ctx.TupleTypeDefToken;
                    uint dst = s.AllocTemp(bb);
                    s.Body.EmitAggTuple(bb, EilPlace.Var(dst), tupleTok, termOps);
                    return EilOperand.MoveVar(dst);
                }

            case NamedArgumentExpression na:
                return LowerExpr(s, ref bb, na.Value);

            case AsExpression asExpr:
                {
                    if (res.ResolvedTree.TryGetReference(asExpr, out var castHandle) &&
                        castHandle.Kind is SymbolKind.Function or SymbolKind.Function)
                    {
                        var castSym = res.GetSymbol(castHandle);
                        bool needsBorrow = false;
                        List<TypeRef>? castTypeArgs = null;
                        TypeRef? srcType = res.GetExpressionType(asExpr.Expression);
                        if (castSym is FunctionSymbol castMs &&
                            !castMs.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                            castMs.Parameters.Count > 0 &&
                            res.GetParameterSymbol(castMs.Parameters[0]) is { IsReceiver: true } recvP &&
                            recvP.Type.SpecialType is ReferenceSemanticType or AliasSemanticType &&
                            srcType is { SpecialType: not (ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType) })
                        {
                            needsBorrow = true;
                        }
                        if (srcType is { SpecialType: GenericSemanticType srcGen } && srcGen.TypeArguments.Count > 0)
                            castTypeArgs = [.. srcGen.TypeArguments];

                        if (needsBorrow)
                        {
                            var recvPlace = LowerToPlace(s, ref bb, asExpr.Expression, out var recvType);
                            if (s.Body.IsBlockTerminated(bb))
                                return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                            if (castTypeArgs is null && recvType.SpecialType is GenericSemanticType rg && rg.TypeArguments.Count > 0)
                                castTypeArgs = [.. rg.TypeArguments];
                            uint recvPtr = s.AllocTemp(bb);
                            s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                            uint dstB = s.AllocTemp(bb);
                            EmitResolvedCall(s, bb, EilPlace.Var(dstB), castHandle, [EilOperand.MoveVar(recvPtr)], castTypeArgs);
                            s.Body.EmitBorrowEnd(bb, recvPtr);
                            return EilOperand.MoveVar(dstB);
                        }

                        var valCall = LowerExpr(s, ref bb, asExpr.Expression);
                        if (s.Body.IsBlockTerminated(bb))
                            return valCall;
                        uint dst = s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(dst), castHandle, [valCall], castTypeArgs);
                        return EilOperand.MoveVar(dst);
                    }

                    var val = LowerExpr(s, ref bb, asExpr.Expression);
                    if (s.Body.IsBlockTerminated(bb))
                        return val;

                    var targetTok = ResolveTypeToken(s.Ctx, asExpr.Type, s.IsOpenGeneric);
                    if (res.ResolvedTree.TryGetConformance(asExpr, out var conf) && conf is not null)
                    {
                        var traitTok = MetadataLowerer.GetOrCreateTypeToken(s.Ctx, conf.TraitHandle);
                        var ownerTok = MetadataLowerer.ResolveOwnerToken(s.Ctx, conf.OwnerHandle);
                        uint dst = s.AllocTemp(bb);
                        s.Body.EmitDynMake(bb, EilPlace.Var(dst), val, ownerTok, traitTok);
                        return EilOperand.MoveVar(dst);
                    }
                    uint cDst = s.AllocTemp(bb);
                    s.Body.EmitCast(bb, EilOpCode.CastBit, EilPlace.Var(cDst), val, targetTok);
                    return EilOperand.MoveVar(cDst);
                }

            case DefaultExpression def:
                {
                    var typeTok = def.ExplicitType is not null ? ResolveTypeToken(s.Ctx, def.ExplicitType, s.IsOpenGeneric) : GetUnitTypeToken(s.Ctx);
                    return EilOperand.Constant(EilConst.Init(EilConstInitKind.Default, typeTok));
                }

            case NameofExpression no:
                {
                    string text = no.Argument switch
                    {
                        IdentifierNameExpression id => id.Identifier.Value,
                        MemberAccessExpression ma => ma.Identifier.Value,
                        _ => no.Argument.ToString() ?? string.Empty
                    };
                    return EilOperand.Constant(EilConst.Str(s.Ctx.StrTypeToken, s.Ctx.Builder.UserStrings.Add(text)));
                }

            case ConstExpression ce:
                {
                    if (s.IsOpenGeneric)
                    {
                        uint dst = s.AllocTemp(bb);
                        s.Body.EmitConstEval(bb, EilPlace.Var(dst), MetaToken.Null);
                        return EilOperand.MoveVar(dst);
                    }
                    return LowerExpr(s, ref bb, ce.Body);
                }

            case LambdaExpression lam:
                return LowerLambdaExpr(s, ref bb, lam);

            case OutLetExpression outLet:
                {
                    var elemType = res.GetExpressionType(outLet) is { } outExprTy
                        ? (TypeRef.UnwrapDyn(outExprTy).SpecialType switch
                        {
                            ReferenceSemanticType rf => rf.ElementType,
                            ManagedReferenceSemanticType mrf => mrf.ElementType,
                            AliasSemanticType al => al.TargetType,
                            _ => outExprTy
                        })
                        : TypeRef.Unresolved;
                    uint localSlot = outLet.IsDiscard
                        ? s.AllocTemp(bb, elemType)
                        : s.EnsureVar(bb, outLet.Identifier.Value, type: elemType);
                    uint ptrVar = s.AllocTemp(bb);
                    s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(ptrVar), EilPlace.Var(localSlot), EilBorrowKind.AliasOrRef);
                    TrackBorrow(s, ptrVar);
                    return EilOperand.MoveVar(ptrVar);
                }

            case BlockExpression block:
                return LowerBlockExpr(s, ref bb, block);

            case IfExpression ifExpr:
                return LowerIfExpr(s, ref bb, ifExpr);

            case WhileExpression whileExpr:
                return LowerWhileExpr(s, ref bb, whileExpr);

            case ForExpression forExpr:
                return LowerForExpr(s, ref bb, forExpr);

            case AwaitExpression awaitExpr:
                return LowerAwaitExpr(s, ref bb, awaitExpr);

            case ExtensionQualifiedExpression extQual:
                return LowerExpr(s, ref bb, extQual.Target);

            case MatchExpression matchExpr:
                return LowerMatchExpr(s, ref bb, matchExpr);

            case TryExpression tryExpr:
                return LowerTryExpr(s, ref bb, tryExpr);

            case TypeExpression te:
                {
                    var tok = ResolveTypeToken(s.Ctx, te.Type, s.IsOpenGeneric);
                    uint dst = s.AllocTemp(bb);
                    s.Body.EmitTypeQuery(bb, EilOpCode.TypeToken, EilPlace.Var(dst), tok);
                    return EilOperand.MoveVar(dst);
                }

            case IsExpression isExpr:
                {
                    if (res.ResolvedTree.TryGetIsCheckInfo(isExpr, out var isInfo) && isInfo.StaticResult is { } staticBool)
                        return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, staticBool ? 1 : 0));

                    EilOperand operand;
                    if (isInfo is not null && isInfo.MetadataFieldHandle != default)
                    {
                        var exprType = res.GetExpressionType(isExpr.Expression);
                        bool isBuiltinCarrier = exprType?.SpecialType is ReferenceSemanticType or PointerSemanticType;
                        if (!isBuiltinCarrier)
                        {
                            var carrierPlace = LowerToPlace(s, ref bb, isExpr.Expression, out _);
                            if (s.Body.IsBlockTerminated(bb))
                                return EilOperand.Constant(EilConst.Int(s.Ctx.BoolTypeToken, 0));
                            var fieldTok = ResolveFieldToken(s.Ctx, isInfo.MetadataFieldHandle);
                            uint metaTmp = s.AllocTemp(bb);
                            s.Body.EmitAssignInit(bb, EilPlace.Var(metaTmp), EilOperand.Copy(carrierPlace.WithProj(EilPlaceProj.Field(fieldTok))));
                            operand = EilOperand.MoveVar(metaTmp);
                        }
                        else
                        {
                            operand = LowerExpr(s, ref bb, isExpr.Expression);
                        }
                    }
                    else
                    {
                        operand = LowerExpr(s, ref bb, isExpr.Expression);
                    }

                    if (s.Body.IsBlockTerminated(bb))
                        return operand;
                    var targetTok = ResolveTypeToken(s.Ctx, isExpr.Type, s.IsOpenGeneric);
                    uint dst = s.AllocTemp(bb);
                    s.Body.EmitCast(bb, EilOpCode.CastIsType, EilPlace.Var(dst), operand, targetTok);
                    return EilOperand.MoveVar(dst);
                }

            case TypeAsExpression ta:
                {
                    var tok = ResolveTypeToken(s.Ctx, ta.TargetType, s.IsOpenGeneric);
                    uint dst = s.AllocTemp(bb);
                    s.Body.EmitTypeQuery(bb, EilOpCode.TypeToken, EilPlace.Var(dst), tok);
                    return EilOperand.MoveVar(dst);
                }

            case MacroInvocationExpression macro:
                s.Ctx.Diagnostics.ReportUnexpandedMacroInLowering(macro.Name.ToString() ?? "$macro", macro.GetSpan() ?? default, macro.GetSource());
                return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));

            default:
                s.Ctx.Diagnostics.ReportUnloweredExpression(expr.GetType().Name, expr.GetSpan() ?? default, expr.GetSource());
                return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
        }
    }

    private static EilOperand LowerCallExpr(LowerState s, ref uint bb, CallExpression call)
    {
        var res = s.Ctx.Resolution;
        var args = new List<EilOperand>(call.Arguments.Count + 1);

        // Prepend receiver for bound instance method calls (e.g., obj.Method(a) or box->Method(a)).
        TypeRef boundRecvType = TypeRef.Unresolved;
        bool recvIsFatTraitRef = false;
        bool unwrappedStaticTraitAs = false;
        if (call.Callee is MemberAccessExpression ma && res.ResolvedTree.IsBoundMethodCall(ma))
        {
            Expression recvExpr = ma.Expression;
            if (recvExpr is AsExpression traitAs && traitAs.AsKeyword.Kind == TokenKind.Dot)
            {
                SymbolHandle preH = default;
                bool hasPre = res.ResolvedTree.TryGetReference(call, out preH) ||
                              res.ResolvedTree.TryGetReference(ma, out preH);
                if (hasPre &&
                    preH.Kind == SymbolKind.Function &&
                    res.GetFunctionSymbol(preH) is { Parent: { } preParent } &&
                    res.GetTypeSymbol(preParent) is not { TypeKind: TypeKind.Trait })
                {
                    recvExpr = traitAs.Expression;
                    unwrappedStaticTraitAs = true;
                }
            }
            var recvPlace = LowerToPlace(s, ref bb, recvExpr, out boundRecvType);
            if (res.ResolvedTree.TryGetArrowOperatorHops(ma, out var arrowHops))
            {
                foreach (var hop in arrowHops)
                {
                    uint hopRecvPtr = s.AllocTemp(bb, TypeRef.Reference(hop.WrapperType, false));
                    s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(hopRecvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                    uint nextPtr = s.AllocTemp(bb, hop.RawReturnType);
                    List<TypeRef>? hopTypeArgs = ExtractWrapperTypeArgs(hop.WrapperType);
                    EmitResolvedCall(s, bb, EilPlace.Var(nextPtr), hop.OperatorHandle, [EilOperand.MoveVar(hopRecvPtr)], hopTypeArgs);
                    s.Body.EmitBorrowEnd(bb, hopRecvPtr);
                    bool isRaw = hop.RawReturnType.SpecialType is PointerSemanticType;
                    bool isFatTrait = hop.RawReturnType.SpecialType is DynSemanticType ||
                        (hop.RawReturnType.SpecialType is ReferenceSemanticType rr &&
                         (rr.ElementType.SpecialType is DynSemanticType ||
                          (rr.ElementType.Handle is { } rrh && res.GetTypeSymbol(res.UnwrapAlias(rrh)) is { TypeKind: TypeKind.Trait })));
                    if (isFatTrait)
                    {
                        // Fat trait references ({ data_ptr, vtable_ptr }) must stay intact for dynamic dispatch.
                        recvPlace = EilPlace.Var(nextPtr);
                        recvIsFatTraitRef = true;
                    }
                    else
                    {
                        recvPlace = EilPlace.Var(nextPtr, isRaw ? EilPlaceProj.DerefPtr() : EilPlaceProj.DerefRef());
                        recvIsFatTraitRef = false;
                    }
                    boundRecvType = hop.RawReturnType.SpecialType switch
                    {
                        PointerSemanticType p => p.ElementType,
                        ReferenceSemanticType r => r.ElementType,
                        DynSemanticType d => d.TargetType,
                        _ => TypeRef.Unresolved
                    };
                }
            }
            // Check whether the resolved method takes `this` by value rather than by reference.
            bool passReceiverByValue = false;
            SymbolHandle recvCalleeH = default;
            bool hasRecvCallee = res.ResolvedTree.TryGetReference(call, out recvCalleeH);
            if (!hasRecvCallee && call.Callee is GenericNameExpression rGn)
                hasRecvCallee = res.ResolvedTree.TryGetReference(rGn, out recvCalleeH);
            if (!hasRecvCallee && call.Callee is MemberAccessExpression rMa)
                hasRecvCallee = res.ResolvedTree.TryGetReference(rMa, out recvCalleeH);
            if (hasRecvCallee &&
                recvCalleeH.Kind == SymbolKind.Function &&
                res.GetFunctionSymbol(recvCalleeH) is { Parameters.Count: > 0 } recvMethod &&
                res.GetParameterSymbol(recvMethod.Parameters[0]) is { IsReceiver: true } recvParam)
            {
                var pTy = recvParam.Type.SpecialType;
                if (pTy is not (ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType or AliasSemanticType))
                    passReceiverByValue = true;
            }

            if (passReceiverByValue)
            {
                uint recvVal = s.AllocTemp(bb, boundRecvType);
                var readPlace = boundRecvType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType
                    ? recvPlace.WithProj(EilPlaceProj.DerefRef())
                    : recvPlace;
                s.Body.EmitAssignInit(bb, EilPlace.Var(recvVal), EilOperand.CopyOrMove(readPlace));
                args.Add(EilOperand.MoveVar(recvVal));
            }
            else
            {
                if (recvIsFatTraitRef)
                {
                    args.Add(EilOperand.Copy(recvPlace));
                }
                else
                {
                    if (unwrappedStaticTraitAs &&
                        boundRecvType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType)
                    {
                        args.Add(EilOperand.Copy(recvPlace));
                    }
                    else
                    {
                        uint recvPtr = s.AllocTemp(bb);
                        if (boundRecvType.SpecialType is PointerSemanticType)
                            s.Body.EmitAssignInit(bb, EilPlace.Var(recvPtr), EilOperand.CopyOrMove(recvPlace));
                        else
                            s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), recvPlace, EilBorrowKind.EphemeralCall);
                        args.Add(EilOperand.MoveVar(recvPtr));
                    }
                }
            }
        }

        // Prepend implicit `this` for unqualified instance method calls inside a type or extension member (e.g. `Helper(x)`).
        // Skip when the callee identifier names a local/parameter variable (e.g. `init()` invoking `F : CallableOnce<T>`).
        bool calleeIsLocalOrParam = call.Callee is IdentifierNameExpression calLocalId &&
            ((res.ResolvedTree.TryGetReference(calLocalId, out var calLocalH) && s.VarByHandle.ContainsKey(calLocalH)) ||
             s.VarSlots.ContainsKey(calLocalId.Identifier.Value));
        if (!calleeIsLocalOrParam &&
            call.Callee is IdentifierNameExpression or GenericNameExpression &&
            s.VarSlots.TryGetValue("this", out uint implicitThisSlot))
        {
            SymbolHandle impCalleeH = default;
            bool hasImpCallee = res.ResolvedTree.TryGetReference(call, out impCalleeH);
            if (!hasImpCallee)
                hasImpCallee = res.ResolvedTree.TryGetReference(call.Callee, out impCalleeH);

            if (hasImpCallee &&
                impCalleeH.Kind == SymbolKind.Function &&
                res.GetFunctionSymbol(impCalleeH) is { IsMethod: true } impMethod &&
                !impMethod.Flags.HasFlag(FunctionFlags.Static))
            {
                var thisType = s.VarTypes.TryGetValue(implicitThisSlot, out var tt) ? tt : TypeRef.Unresolved;
                boundRecvType = thisType;
                bool passReceiverByValue = impMethod.Parameters.Count > 0 &&
                    res.GetParameterSymbol(impMethod.Parameters[0]) is { IsReceiver: true } impRecvParam &&
                    impRecvParam.Type.SpecialType is not (ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType or AliasSemanticType);

                if (passReceiverByValue)
                {
                    uint recvVal = s.AllocTemp(bb, thisType);
                    var readPlace = thisType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType
                        ? EilPlace.Var(implicitThisSlot, EilPlaceProj.DerefRef())
                        : EilPlace.Var(implicitThisSlot);
                    s.Body.EmitAssignInit(bb, EilPlace.Var(recvVal), EilOperand.CopyOrMove(readPlace));
                    args.Add(EilOperand.MoveVar(recvVal));
                }
                else if (thisType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType)
                {
                    args.Add(EilOperand.Copy(EilPlace.Var(implicitThisSlot)));
                }
                else
                {
                    uint recvPtr = s.AllocTemp(bb);
                    s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), EilPlace.Var(implicitThisSlot), EilBorrowKind.EphemeralCall);
                    args.Add(EilOperand.MoveVar(recvPtr));
                }
            }
        }

        // Resolve the callee handle early so direct arguments passed to `&T` / `mut &T` / `&&T` / `mut &&T`
        // alias parameters can be borrowed into ephemeral call pointers.
        SymbolHandle callHandle = default;
        bool hasCallHandle = res.ResolvedTree.TryGetReference(call, out callHandle);
        if (!hasCallHandle && call.Callee is GenericNameExpression calGn)
            hasCallHandle = res.ResolvedTree.TryGetReference(calGn, out callHandle);
        if (!hasCallHandle && call.Callee is MemberAccessExpression calMa)
            hasCallHandle = res.ResolvedTree.TryGetReference(calMa, out callHandle);
        if (!hasCallHandle && call.Callee is IdentifierNameExpression calId)
            hasCallHandle = res.ResolvedTree.TryGetReference(calId, out callHandle);
        if (!hasCallHandle && call.Callee is ScopeResolutionExpression calSr)
            hasCallHandle = res.ResolvedTree.TryGetReference(calSr, out callHandle);

        int argRecvSkip = args.Count;
        IReadOnlyList<SymbolHandle>? calleeParamHandles = null;
        if (hasCallHandle && callHandle.Kind is SymbolKind.Function)
        {
            calleeParamHandles = res.GetSymbol(callHandle) switch
            {
                FunctionSymbol fs => fs.Parameters,
                _ => null
            };
        }

        List<uint>? ephemeralArgBorrows = null;
        for (int argIdx = 0; argIdx < call.Arguments.Count; argIdx++)
        {
            var a = call.Arguments[argIdx];
            AliasSemanticType? safeAliasParam = null;
            if (calleeParamHandles is not null && argIdx + argRecvSkip < calleeParamHandles.Count &&
                res.GetParameterSymbol(calleeParamHandles[argIdx + argRecvSkip]) is { } pSym &&
                TypeRef.UnwrapDyn(pSym.Type).SpecialType is AliasSemanticType { IsUnsafe: false } aParam)
            {
                safeAliasParam = aParam;
            }

            if (safeAliasParam is not null &&
                !IsFatSliceType(res, safeAliasParam.TargetType))
            {
                var argExprType = res.GetExpressionType(a) ?? TypeRef.Unresolved;
                bool argAlreadyIndir = TypeRef.UnwrapDyn(argExprType).SpecialType is
                    ReferenceSemanticType or AliasSemanticType or ManagedReferenceSemanticType or PointerSemanticType;

                if (safeAliasParam.IsRValue)
                {
                    var rvalOp = LowerExpr(s, ref bb, a);
                    if (s.Body.IsBlockTerminated(bb))
                        return rvalOp;
                    uint tmpVal = s.AllocTemp(bb, safeAliasParam.TargetType);
                    s.Body.EmitAssignInit(bb, EilPlace.Var(tmpVal), rvalOp);
                    uint argPtr = s.AllocTemp(bb, TypeRef.Alias(safeAliasParam.TargetType, safeAliasParam.IsMutable, isUnsafe: false, safeAliasParam.Lifetime, isRValue: true));
                    s.Body.EmitBorrow(bb, isMut: safeAliasParam.IsMutable, EilPlace.Var(argPtr), EilPlace.Var(tmpVal), EilBorrowKind.EphemeralCall);
                    ephemeralArgBorrows ??= [];
                    ephemeralArgBorrows.Add(argPtr);
                    args.Add(EilOperand.MoveVar(argPtr));
                    continue;
                }
                else if (!argAlreadyIndir && !IsTraitTargetType(res, safeAliasParam.TargetType))
                {
                    EilPlace argPlace;
                    if (!TryLowerPlace(s, ref bb, a, out argPlace, out _))
                    {
                        var valOp = LowerExpr(s, ref bb, a);
                        if (s.Body.IsBlockTerminated(bb))
                            return valOp;
                        uint tmpVal = s.AllocTemp(bb, safeAliasParam.TargetType);
                        s.Body.EmitAssignInit(bb, EilPlace.Var(tmpVal), valOp);
                        argPlace = EilPlace.Var(tmpVal);
                    }
                    else if (s.Body.IsBlockTerminated(bb))
                    {
                        return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
                    }
                    uint argPtr = s.AllocTemp(bb, TypeRef.Alias(safeAliasParam.TargetType, safeAliasParam.IsMutable));
                    s.Body.EmitBorrow(bb, isMut: safeAliasParam.IsMutable, EilPlace.Var(argPtr), argPlace, EilBorrowKind.EphemeralCall);
                    ephemeralArgBorrows ??= [];
                    ephemeralArgBorrows.Add(argPtr);
                    args.Add(EilOperand.MoveVar(argPtr));
                    continue;
                }
            }

            var argVal = LowerExpr(s, ref bb, a);
            if (s.Body.IsBlockTerminated(bb))
                return argVal;
            args.Add(argVal);
        }

        if (hasCallHandle)
        {
            if (callHandle.Kind is SymbolKind.EnumVariant or SymbolKind.UnionVariant)
            {
                uint vDst = s.AllocTemp(bb);
                s.Body.EmitAggVariant(bb, EilPlace.Var(vDst), ResolveVariantToken(s.Ctx, callHandle), args);
                return EilOperand.MoveVar(vDst);
            }
            if (callHandle.Kind is SymbolKind.Function)
            {
                if (TryGetIntrinsicFuncKind(res, callHandle, out var callIntr) &&
                    callIntr == IntrinsicFunctionKind.MemoryZeroed)
                {
                    var zeroRetType = res.GetExpressionType(call) ?? TypeRef.Unresolved;
                    var zeroTok = zeroRetType.IsResolved
                        ? ResolveTypeRefToken(s.Ctx, zeroRetType, s.IsOpenGeneric)
                        : GetUnitTypeToken(s.Ctx);
                    uint zDst = s.AllocTemp(bb, zeroRetType);
                    s.Body.EmitAssignInit(bb, EilPlace.Var(zDst), EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, zeroTok)));
                    return EilOperand.MoveVar(zDst);
                }

                if (callHandle.Kind is SymbolKind.Function &&
                    calleeIsLocalOrParam &&
                    args.Count == call.Arguments.Count)
                {
                    var callableOp = LowerExpr(s, ref bb, call.Callee);
                    if (s.Body.IsBlockTerminated(bb))
                        return callableOp;
                    args.Insert(0, callableOp);
                }

                var callTypeArgs = CollectCallTypeArgs(res, call, callHandle, boundRecvType);
                uint dst = s.AllocTemp(bb);
                EmitResolvedCall(s, bb, EilPlace.Var(dst), callHandle, args, callTypeArgs, isDynReceiver: recvIsFatTraitRef);
                if (ephemeralArgBorrows is not null)
                {
                    foreach (uint bp in ephemeralArgBorrows)
                        s.Body.EmitBorrowEnd(bb, bp);
                }
                return EilOperand.MoveVar(dst);
            }
        }

        if (call.Callee is GenericNameExpression cgn && s.Callables.TryGetValue(cgn.Identifier.Value, out var gnTok))
        {
            uint dst = s.AllocTemp(bb);
            s.Body.EmitCall(bb, EilPlace.Var(dst), gnTok, args);
            return EilOperand.MoveVar(dst);
        }
        if (call.Callee is IdentifierNameExpression cid && s.Callables.TryGetValue(cid.Identifier.Value, out var fnTok))
        {
            uint dst = s.AllocTemp(bb);
            s.Body.EmitCall(bb, EilPlace.Var(dst), fnTok, args);
            return EilOperand.MoveVar(dst);
        }

        var fnVal = LowerExpr(s, ref bb, call.Callee);
        if (s.Body.IsBlockTerminated(bb))
            return fnVal;
        TypeRef retType = res.GetExpressionType(call) ?? TypeRef.Unresolved;
        MetaToken retTok = retType.IsResolved ? ResolveTypeRefToken(s.Ctx, retType, s.IsOpenGeneric) : GetUnitTypeToken(s.Ctx);
        if (retTok.IsNull)
            retTok = GetUnitTypeToken(s.Ctx);
        uint indDst = s.AllocTemp(bb, retType);
        s.Body.EmitCallIndirect(bb, EilPlace.Var(indDst), fnVal, retTok, args);
        return EilOperand.MoveVar(indDst);
    }

    internal static List<TypeRef>? ExtractWrapperTypeArgs(TypeRef wrapperType) => wrapperType.SpecialType switch
    {
        GenericSemanticType hg when hg.TypeArguments.Count > 0 => [.. hg.TypeArguments],
        ReferenceSemanticType rs => [rs.ElementType],
        PointerSemanticType ps => [ps.ElementType],
        ManagedReferenceSemanticType mrs => [mrs.ElementType],
        _ => null
    };

    private static List<TypeRef>? CollectCallTypeArgs(ResolutionContext res, CallExpression call, SymbolHandle callHandle, TypeRef boundRecvType)
    {
        List<TypeRef>? list = null;

        // 1. Generic receiver type args (e.g. List<UInt8>.PushSliceCopy, Dict<String, Int32>.Insert, Metadata<UInt8>.SizeOf).
        var recvCur = boundRecvType;
        if (recvCur.SpecialType is ReferenceSemanticType rr) recvCur = rr.ElementType;
        // Blanket `extension<T> T where ...` methods (such as `TypeInfo.GetTypeInfo`) bind `T` to the whole receiver type,
        // even when the receiver is non-generic (`Player`) or itself generic (`List<Int32>`).
        if (recvCur.IsResolved &&
            res.GetSymbol(callHandle) is FunctionSymbol extMethod &&
            extMethod.Parent is { Kind: SymbolKind.Extension } extH &&
            res.GetSymbol(extH) is ExtensionSymbol extSym &&
            extSym.GenericParameters.Count == 1 &&
            extSym.TargetTypeRef.Handle is { } extTargetH &&
            extTargetH == extSym.GenericParameters[0])
        {
            list = [recvCur];
        }
        else if (recvCur.SpecialType is GenericSemanticType rg && rg.TypeArguments.Count > 0)
        {
            list = [.. rg.TypeArguments];
        }
        else if (recvCur.SpecialType is SliceSemanticType rslice)
        {
            var dimLit = TypeRef.Literal(CompileTimeLiteralKind.Int, rslice.Dimension.ToString(System.Globalization.CultureInfo.InvariantCulture));
            list = [rslice.ElementType, dimLit];
        }
        else if (recvCur.SpecialType is ArraySemanticType rarr)
        {
            var dimLit = TypeRef.Literal(CompileTimeLiteralKind.Int, rarr.Sizes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (rarr.Sizes.Count > 0 && rarr.Sizes[0] is LiteralExpression szLit)
                list = [rarr.ElementType, TypeRef.Literal(CompileTimeLiteralKind.Int, szLit.Literal.Value), dimLit];
            else
                list = [rarr.ElementType, dimLit];
        }
        else if (call.Callee is MemberAccessExpression ma &&
                 ma.Expression is GenericNameExpression gnRecv && gnRecv.GenericArguments.Count > 0)
        {
            list ??= [];
            foreach (var ta in gnRecv.GenericArguments)
            {
                if (res.ResolvedTree.TryGetResolvedType(ta, out var rt))
                    list.Add(rt);
            }
            if (res.ResolvedTree.TryGetReference(gnRecv, out var gnH) &&
                res.GetTypeSymbol(gnH) is { } gnTypeSym &&
                gnTypeSym.GenericParameters.Count > list.Count)
            {
                for (int gi = list.Count; gi < gnTypeSym.GenericParameters.Count; gi++)
                {
                    if (res.GetGenericParameterSymbol(gnTypeSym.GenericParameters[gi])?.DefaultType is { } defTy)
                        list.Add(defTy);
                }
            }
        }

        // 2. Explicit turbofish method/function type args (e.g. ReallocCheckedSliceIn::<UInt8, GlobalAllocator>, Console.TryWriteLine::<T>).
        bool hasExplicitCallArgs = false;
        if (call.Callee is GenericNameExpression calGn && calGn.GenericArguments.Count > 0)
        {
            list ??= [];
            hasExplicitCallArgs = true;
            foreach (var ta in calGn.GenericArguments)
            {
                if (res.ResolvedTree.TryGetResolvedType(ta, out var rt))
                    list.Add(rt);
            }
        }
        else if (call.Callee is MemberAccessExpression calMa && calMa.GenericArguments is { Count: > 0 } memGenArgs)
        {
            list ??= [];
            hasExplicitCallArgs = true;
            foreach (var ta in memGenArgs)
            {
                if (res.ResolvedTree.TryGetResolvedType(ta, out var rt))
                    list.Add(rt);
            }
        }

        // 3. Inferred generic method/function type args (e.g. Console.WriteLine(b.x) -> WriteLine<Int32>).
        if (!hasExplicitCallArgs)
        {
            var sym = res.GetSymbol(callHandle);
            IReadOnlyList<SymbolHandle> gpHandles = sym switch
            {
                FunctionSymbol fs => fs.GenericParameters,
                _ => []
            };
            if (gpHandles.Count > 0)
            {
                IReadOnlyList<SymbolHandle> paramHandles = sym switch
                {
                    FunctionSymbol fs => fs.Parameters,
                    _ => []
                };
                bool isStatic = sym is not FunctionSymbol { IsMethod: true } ms2 || ms2.Flags.HasFlag(FunctionFlags.Static);
                int recvSkip = (!isStatic && paramHandles.Count > 0 && res.GetParameterSymbol(paramHandles[0])?.IsReceiver == true &&
                                call.Callee is MemberAccessExpression maRecv && res.ResolvedTree.IsBoundMethodCall(maRecv))
                    ? 1 : 0;

                var subs = new Dictionary<SymbolHandle, TypeRef>();
                for (int i = 0; i < call.Arguments.Count && (i + recvSkip) < paramHandles.Count; i++)
                {
                    if (res.GetParameterSymbol(paramHandles[i + recvSkip]) is not { } pSym)
                        continue;
                    if (res.GetExpressionType(call.Arguments[i]) is not { } argType)
                        continue;
                    UnifyTypeForLowering(pSym.Type, argType, subs);
                }

                if (subs.Count < gpHandles.Count && res.GetExpressionType(call) is { } callRetTy)
                {
                    TypeRef? declRetTy = sym switch
                    {
                        FunctionSymbol fs => fs.ReturnType,
                        _ => null
                    };
                    if (declRetTy is { } drt)
                        UnifyTypeForLowering(drt, callRetTy, subs);
                }

                if (subs.Count > 0)
                {
                    foreach (var gpH in gpHandles)
                    {
                        if (subs.TryGetValue(gpH, out var inferredTy))
                        {
                            list ??= [];
                            list.Add(inferredTy);
                        }
                        else if (res.GetGenericParameterSymbol(gpH)?.DefaultType is { } defTy)
                        {
                            list ??= [];
                            list.Add(defTy);
                        }
                    }
                }
            }
        }

        return list is { Count: > 0 } ? list : null;
    }

    private static void UnifyTypeForLowering(TypeRef pattern, TypeRef actual, Dictionary<SymbolHandle, TypeRef> subs)
    {
        if (actual.IsError || actual.IsUnresolved || actual.IsLiteral || actual.IsInferred)
            return;

        pattern = TypeRef.UnwrapConformance(TypeRef.UnwrapDyn(pattern));
        var unwrappedActual = TypeRef.UnwrapConformance(TypeRef.UnwrapDyn(actual));

        if (pattern.Handle is { Kind: SymbolKind.GenericParameter } gpH)
        {
            if (unwrappedActual.Handle == gpH || actual.Handle == gpH)
                return;
            subs.TryAdd(gpH, actual);
            return;
        }

        if (pattern.SpecialType is ReferenceSemanticType pr && unwrappedActual.SpecialType is ReferenceSemanticType ar)
            UnifyTypeForLowering(pr.ElementType, ar.ElementType, subs);
        else if (pattern.SpecialType is PointerSemanticType pp && unwrappedActual.SpecialType is PointerSemanticType ap)
            UnifyTypeForLowering(pp.ElementType, ap.ElementType, subs);
        else if (pattern.SpecialType is OptionalSemanticType po && unwrappedActual.SpecialType is OptionalSemanticType ao)
            UnifyTypeForLowering(po.ElementType, ao.ElementType, subs);
        else if (pattern.SpecialType is ArraySemanticType pa && unwrappedActual.SpecialType is ArraySemanticType aa)
            UnifyTypeForLowering(pa.ElementType, aa.ElementType, subs);
        else if (pattern.SpecialType is SliceSemanticType ps && unwrappedActual.SpecialType is SliceSemanticType as_)
            UnifyTypeForLowering(ps.ElementType, as_.ElementType, subs);
        else if (pattern.SpecialType is TupleSemanticType pt && unwrappedActual.SpecialType is TupleSemanticType at && pt.Elements.Count == at.Elements.Count)
        {
            for (int i = 0; i < pt.Elements.Count; i++)
                UnifyTypeForLowering(pt.Elements[i].Type, at.Elements[i].Type, subs);
        }
        else if (pattern.SpecialType is GenericSemanticType pg && unwrappedActual.SpecialType is GenericSemanticType ag && pg.TypeArguments.Count == ag.TypeArguments.Count)
        {
            for (int i = 0; i < pg.TypeArguments.Count; i++)
                UnifyTypeForLowering(pg.TypeArguments[i], ag.TypeArguments[i], subs);
        }
        else if (pattern.SpecialType is FunctionSemanticType pf && unwrappedActual.SpecialType is FunctionSemanticType af && pf.ParameterTypes.Count == af.ParameterTypes.Count)
        {
            UnifyTypeForLowering(pf.ReturnType, af.ReturnType, subs);
            for (int i = 0; i < pf.ParameterTypes.Count; i++)
                UnifyTypeForLowering(pf.ParameterTypes[i], af.ParameterTypes[i], subs);
        }
    }

    private static EilOperand LowerConstructorCall(LowerState s, ref uint bb, ConstructorCallExpression ctorCall)
    {
        var res = s.Ctx.Resolution;
        var typeTok = ResolveTypeToken(s.Ctx, ctorCall.Type, s.IsOpenGeneric);
        uint objVar = s.AllocTemp(bb);

        bool isClass = res.ResolvedTree.TryGetResolvedType(ctorCall.Type, out var ct) &&
                       ct.Handle is { } ch &&
                       res.GetTypeSymbol(ch) is { TypeKind: TypeKind.Class };

        if (res.ResolvedTree.TryGetAllocationOperatorReference(ctorCall, out var allocOp))
        {
            if (TryGetIntrinsicFuncKind(res, allocOp, out var allocKind) && allocKind == IntrinsicFunctionKind.ClassNew)
            {
                s.Body.EmitAllocGcObj(bb, EilPlace.Var(objVar), typeTok);
            }
            else if (TryGetIntrinsicFuncKind(res, allocOp, out var structAllocKind) && structAllocKind == IntrinsicFunctionKind.StructNew)
            {
                s.Body.EmitAggStruct(bb, EilPlace.Var(objVar), typeTok, []);
            }
            else
            {
                var allocArgs = new List<EilOperand>();
                if (ctorCall.AllocationArguments is { Count: > 0 } aa)
                {
                    foreach (var a in aa)
                        allocArgs.Add(LowerExpr(s, ref bb, a));
                }
                EmitResolvedCall(s, bb, EilPlace.Var(objVar), allocOp, allocArgs);
            }
        }
        else
        {
            s.Ctx.Diagnostics.ReportMissingLoweringTarget("'new' allocation operator", ctorCall.GetSpan() ?? default, ctorCall.GetSource());
            return EilOperand.Constant(EilConst.Null(GetUnitTypeToken(s.Ctx)));
        }

        if (ctorCall.IsUninit)
        {
            if (ctorCall.NewAwaitKeyword is not null &&
                res.ResolvedTree.TryGetAllocationOperatorReference(ctorCall, out var uninitAwaitOp) &&
                res.GetFunctionSymbol(uninitAwaitOp) is { } uninitAwaitFn)
            {
                var awaitedType = res.GetExpressionType(ctorCall) ?? TypeRef.Unresolved;
                return EmitDirectAwaitOperand(s, ref bb, EilOperand.MoveVar(objVar), uninitAwaitFn.ReturnType, awaitedType, ctorCall.GetSpan() ?? default, ctorCall.GetSource());
            }
            return EilOperand.MoveVar(objVar);
        }

        if (ctorCall.NewAwaitKeyword is not null &&
            res.ResolvedTree.TryGetAllocationOperatorReference(ctorCall, out var newAwaitOp) &&
            res.GetFunctionSymbol(newAwaitOp) is { } newAwaitFn)
        {
            var innerTarget = res.GetExpressionType(ctorCall) ?? TypeRef.Unresolved;
            var awaitedObj = EmitDirectAwaitOperand(s, ref bb, EilOperand.MoveVar(objVar), newAwaitFn.ReturnType, innerTarget, ctorCall.GetSpan() ?? default, ctorCall.GetSource());
            objVar = s.AllocTemp(bb, innerTarget);
            s.Body.EmitAssign(bb, EilPlace.Var(objVar), awaitedObj);
        }

        var args = new List<EilOperand>(ctorCall.Arguments.Count + 1);
        foreach (var a in ctorCall.Arguments)
        {
            var av = LowerExpr(s, ref bb, a);
            if (s.Body.IsBlockTerminated(bb))
                return av;
            args.Add(av);
        }

        if (res.ResolvedTree.TryGetReference(ctorCall, out var ctorHandle) && ctorHandle.Kind == SymbolKind.Function)
        {
            if (TryGetIntrinsicFuncKind(res, ctorHandle, out var ctorKind) &&
                ctorKind is IntrinsicFunctionKind.StructDefaultInit or IntrinsicFunctionKind.ClassDefaultInit)
            {
                EmitDefaultInit(s, ref bb, objVar, typeTok, res.ResolvedTree.TryGetResolvedType(ctorCall.Type, out var initTy) ? initTy : TypeRef.Unresolved, isClass);
            }
            else
            {
                List<TypeRef>? ctorTypeArgs = res.ResolvedTree.TryGetResolvedType(ctorCall.Type, out var cTypeRef) &&
                                              cTypeRef.SpecialType is GenericSemanticType cGen && cGen.TypeArguments.Count > 0
                    ? new List<TypeRef>(cGen.TypeArguments)
                    : null;
                uint ctorPtr = s.AllocTemp(bb);
                s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(ctorPtr), EilPlace.Var(objVar), EilBorrowKind.EphemeralCall);
                args.Insert(0, EilOperand.MoveVar(ctorPtr));
                uint ignored = s.AllocTemp(bb);
                EmitResolvedCall(s, bb, EilPlace.Var(ignored), ctorHandle, args, ctorTypeArgs);
                if (ctorCall.CtorAwaitKeyword is not null &&
                    res.GetFunctionSymbol(ctorHandle) is { } ctorAwaitFn)
                {
                    AsyncLoweringInfo? ctorAsyncInfo =
                        s.Ctx.SymbolTokens.TryGetValue(ctorHandle, out var ctorFnTok) &&
                        s.Ctx.AsyncStateMachines.TryGetValue(ctorFnTok, out var foundAsync)
                            ? foundAsync
                            : null;
                    EmitDirectAwaitOperand(
                        s,
                        ref bb,
                        EilOperand.MoveVar(ignored),
                        ctorAwaitFn.ReturnType,
                        TypeRef.EmptyTuple,
                        ctorCall.GetSpan() ?? default,
                        ctorCall.GetSource(),
                        ctorAsyncInfo);
                }
                s.Body.EmitBorrowEnd(bb, ctorPtr);
            }
        }

        if (ctorCall.WithClause is { } wc)
            ApplyInitializerFields(s, ref bb, EilPlace.Var(objVar), wc.Initializer);

        return EilOperand.MoveVar(objVar);
    }

    private static EilOperand LowerObjectInitializer(LowerState s, ref uint bb, ObjectInitializerExpression objInit)
    {
        var typeTok = ResolveTypeToken(s.Ctx, objInit.Type, s.IsOpenGeneric);
        uint objVar = s.AllocTemp(bb);
        s.Body.EmitAggStruct(bb, EilPlace.Var(objVar), typeTok, []);
        ApplyInitializerFields(s, ref bb, EilPlace.Var(objVar), objInit.Initializer);
        return EilOperand.MoveVar(objVar);
    }

    private static EilOperand LowerVariantCreation(LowerState s, ref uint bb, VariantCreationExpression varCreate)
    {
        var res = s.Ctx.Resolution;
        var vTok = res.ResolvedTree.TryGetReference(varCreate.Target, out var vh)
            ? ResolveVariantToken(s.Ctx, vh)
            : MetaToken.Null;

        var fields = new List<EilOperand>(varCreate.Initializer.Expressions.Count);
        foreach (var e in varCreate.Initializer.Expressions)
        {
            var valExpr = e is AssignmentExpression ae ? ae.RhsExpression : e;
            var fv = LowerExpr(s, ref bb, valExpr);
            if (s.Body.IsBlockTerminated(bb))
                return fv;
            fields.Add(fv);
        }
        uint dst = s.AllocTemp(bb);
        s.Body.EmitAggVariant(bb, EilPlace.Var(dst), vTok, fields);
        return EilOperand.MoveVar(dst);
    }

    private static EilOperand LowerArrayCreation(LowerState s, ref uint bb, ArrayCreationExpression arrCreate)
    {
        var elemTok = ResolveTypeToken(s.Ctx, arrCreate.Type, s.IsOpenGeneric);
        uint dst = s.AllocTemp(bb);
        if (arrCreate.Initializer is { } init)
        {
            var elems = new List<EilOperand>(init.Expressions.Count);
            foreach (var e in init.Expressions)
            {
                var ev = LowerExpr(s, ref bb, e);
                if (s.Body.IsBlockTerminated(bb))
                    return ev;
                elems.Add(ev);
            }
            s.Body.EmitAggArray(bb, EilPlace.Var(dst), elemTok, elems);
        }
        else if (arrCreate.Size is { } sizeExpr)
        {
            var countOp = LowerExpr(s, ref bb, sizeExpr);
            s.Body.EmitAllocGcArray(bb, EilPlace.Var(dst), elemTok, countOp);
        }
        else
        {
            s.Body.EmitAggArray(bb, EilPlace.Var(dst), elemTok, []);
        }
        return EilOperand.MoveVar(dst);
    }

    private static void ApplyInitializerFields(LowerState s, ref uint bb, EilPlace objPlace, TypeInitializer init)
    {
        var res = s.Ctx.Resolution;
        foreach (var e in init.Expressions)
        {
            if (e is AssignmentExpression ae)
            {
                var rhs = LowerExpr(s, ref bb, ae.RhsExpression);
                if (s.Body.IsBlockTerminated(bb))
                    return;
                if (res.ResolvedTree.TryGetReference(ae.LhsExpression, out var fh) && fh.Kind == SymbolKind.Field)
                    s.Body.EmitAssignInit(bb, objPlace.WithProj(EilPlaceProj.Field(ResolveFieldToken(s.Ctx, fh))), rhs);
                else
                    s.Body.EmitAssignInit(bb, objPlace, rhs);
            }
        }
    }

    private static EilOperand LowerLambdaExpr(LowerState s, ref uint bb, LambdaExpression lam)
    {
        var res = s.Ctx.Resolution;
        var captures = new List<EilOperand>();
        if (res.ResolvedTree.TryGetLambdaCaptures(lam, out var capList))
        {
            foreach (var cap in capList)
            {
                var ch = ResolutionContext.FindHandleInScope(cap.Symbol);
                if (s.VarByHandle.TryGetValue(ch, out uint slot))
                {
                    if (cap.IsMove)
                        captures.Add(EilOperand.MoveVar(slot));
                    else
                    {
                        uint ptrVar = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, cap.IsMutable, EilPlace.Var(ptrVar), EilPlace.Var(slot), EilBorrowKind.AliasOrRef);
                        captures.Add(EilOperand.MoveVar(ptrVar));
                    }
                }
            }
        }

        if (captures.Count == 0 && s.Ctx.LambdaFuncTokens.TryGetValue(lam, out var lamFuncTok))
        {
            uint fnDst = s.AllocTemp(bb, res.GetExpressionType(lam) ?? TypeRef.Unresolved);
            s.Body.EmitAggFnPtr(bb, EilPlace.Var(fnDst), lamFuncTok);
            s.LambdaCounter++;
            return EilOperand.MoveVar(fnDst);
        }

        MetaToken closureTok = res.ResolvedTree.TryGetLambdaClosureType(lam, out var cType)
            ? ResolveTypeRefToken(s.Ctx, cType, s.IsOpenGeneric)
            : GetUnitTypeToken(s.Ctx);
        uint dst = s.AllocTemp(bb, cType);
        s.Body.EmitAggClosure(bb, EilPlace.Var(dst), closureTok, MetaToken.Null, captures);
        s.LambdaCounter++;
        return EilOperand.MoveVar(dst);
    }

    private static EilOperand LowerBuiltInRangeSlice(LowerState s, ref uint bb, IndexExpression idx, RangeExpression range)
    {
        var res = s.Ctx.Resolution;
        var srcType = res.GetExpressionType(idx.Expression) ?? TypeRef.Unresolved;
        var unwrapped = srcType;
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType or DynSemanticType)
        {
            unwrapped = unwrapped.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                DynSemanticType d => d.TargetType,
                _ => unwrapped
            };
        }

        TypeRef elemType = unwrapped.SpecialType switch
        {
            SliceSemanticType sl => sl.ElementType,
            ArraySemanticType arr => arr.ElementType,
            _ => TypeRef.Unresolved
        };
        var elemTok = elemType.IsResolved ? ResolveTypeRefToken(s.Ctx, elemType, s.IsOpenGeneric) : GetUnitTypeToken(s.Ctx);

        uint basePtrVar = s.AllocTemp(bb);
        EilOperand lenOp;
        if (unwrapped.SpecialType is ArraySemanticType arrType)
        {
            var curRef = srcType;
            while (curRef.SpecialType is AliasSemanticType al)
                curRef = al.TargetType;

            if (curRef.SpecialType is ReferenceSemanticType or PointerSemanticType)
            {
                var refOp = LowerExpr(s, ref bb, idx.Expression);
                s.Body.EmitAssign(bb, EilPlace.Var(basePtrVar), refOp);
            }
            else if (TryLowerPlace(s, ref bb, idx.Expression, out var arrPlace, out _))
            {
                s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(basePtrVar), arrPlace, EilBorrowKind.AliasOrRef);
            }
            else
            {
                var arrVal = LowerExpr(s, ref bb, idx.Expression);
                uint arrTmp = s.AllocTemp(bb, srcType);
                s.Body.EmitAssign(bb, EilPlace.Var(arrTmp), arrVal);
                s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(basePtrVar), EilPlace.Var(arrTmp), EilBorrowKind.AliasOrRef);
            }

            int totalLen = TryFoldArrayTotalLength(s.Ctx, arrType) ?? 0;
            lenOp = EilOperand.Constant(EilConst.Int(s.Ctx.USizeTypeToken, totalLen));
        }
        else
        {
            var srcSlice = LowerExpr(s, ref bb, idx.Expression);
            s.Body.EmitAggSlicePtr(bb, EilPlace.Var(basePtrVar), srcSlice);

            uint lenVar = s.AllocTemp(bb);
            s.Body.EmitAggSliceLen(bb, EilPlace.Var(lenVar), srcSlice);
            lenOp = EilOperand.MoveVar(lenVar);
        }

        var startOp = range.Start is not null
            ? LowerIndexBoundExpr(s, ref bb, range.Start, lenOp)
            : EilOperand.Constant(EilConst.Int(s.Ctx.USizeTypeToken, 0));

        var endOp = range.End is not null
            ? LowerIndexBoundExpr(s, ref bb, range.End, lenOp)
            : lenOp;

        if (range.IsInclusive && range.End is not null)
            endOp = EmitSizeBinOp(s, ref bb, EilIntrinsicOps.AddWrap, endOp, EilOperand.Constant(EilConst.Int(s.Ctx.USizeTypeToken, 1)));

        var newLenOp = EmitSizeBinOp(s, ref bb, EilIntrinsicOps.SubWrap, endOp, startOp);

        uint subPtrVar = s.AllocTemp(bb);
        s.Body.EmitPtrOffset(bb, EilPlace.Var(subPtrVar), EilOperand.MoveVar(basePtrVar), startOp, elemTok);

        var retType = res.GetExpressionType(idx) ?? TypeRef.Unresolved;
        uint sliceDst = s.AllocTemp(bb, retType);
        s.Body.EmitAggSlice(bb, EilPlace.Var(sliceDst), elemTok, EilOperand.MoveVar(subPtrVar), newLenOp);
        return EilOperand.MoveVar(sliceDst);
    }

    internal static EilOperand LowerIndexBoundExpr(LowerState s, ref uint bb, Expression expr, EilOperand sliceLenOp)
    {
        if (expr is FromEndExpression fe)
        {
            var offOp = LowerExpr(s, ref bb, fe.Operand);
            return EmitSizeBinOp(s, ref bb, EilIntrinsicOps.SubWrap, sliceLenOp, offOp);
        }
        return LowerExpr(s, ref bb, expr);
    }

    internal static EilOperand EmitSizeBinOp(LowerState s, ref uint bb, uint opId, EilOperand lhs, EilOperand rhs)
    {
        MetaToken fnTok = opId switch
        {
            EilIntrinsicOps.AddWrap when !s.Ctx.USizeAddFuncToken.IsNull => s.Ctx.USizeAddFuncToken,
            EilIntrinsicOps.SubWrap when !s.Ctx.USizeSubFuncToken.IsNull => s.Ctx.USizeSubFuncToken,
            _ => MetaToken.Null
        };
        if (fnTok.IsNull)
        {
            s.Ctx.Diagnostics.ReportMissingLoweringTarget(
                opId == EilIntrinsicOps.AddWrap ? "NUInt.Add(NUInt)" : "NUInt.Subtract(NUInt)",
                default);
            return EilOperand.Constant(EilConst.Null(s.Ctx.USizeTypeToken));
        }
        uint dst = s.AllocTemp(bb);
        s.Body.EmitCall(bb, EilPlace.Var(dst), fnTok, [lhs, rhs]);
        return EilOperand.MoveVar(dst);
    }

    private static bool TryGetIntrinsicFuncKind(ResolutionContext res, SymbolHandle handle, out IntrinsicFunctionKind kind)
    {
        kind = IntrinsicFunctionKind.None;
        if (res.GetFunctionSymbol(handle) is { } fn && fn.IntrinsicSignature is { } sig)
            return KnownIntrinsics.TryGetIntrinsicFunctionKind(sig, out kind);
        return false;
    }

    private static bool IsIntrinsicDerefKind(IntrinsicFunctionKind kind) =>
        kind is IntrinsicFunctionKind.ReferenceDeref
            or IntrinsicFunctionKind.MutableReferenceDeref
            or IntrinsicFunctionKind.OutReferenceDeref
            or IntrinsicFunctionKind.PointerDeref
            or IntrinsicFunctionKind.MutablePointerDeref
            or IntrinsicFunctionKind.ManagedReferenceDeref
            or IntrinsicFunctionKind.MutableManagedReferenceDeref;

    private static List<TypeRef>? ExtractGenericTypeArgs(ResolutionContext res, Expression operandExpr)
    {
        if (res.GetExpressionType(operandExpr) is not { } uOpType)
            return null;
        var cur = uOpType;
        if (cur.SpecialType is ReferenceSemanticType rr)
            cur = rr.ElementType;
        if (cur.SpecialType is OptionalSemanticType opt)
            return [opt.ElementType];
        if (cur.SpecialType is GenericSemanticType ug && ug.TypeArguments.Count > 0)
            return [.. ug.TypeArguments];
        return null;
    }

    private static void EmitDefaultInit(LowerState s, ref uint bb, uint objVar, MetaToken typeTok, TypeRef typeRef, bool isClass)
    {
        if (!isClass)
            s.Body.EmitAssignInit(bb, EilPlace.Var(objVar), EilOperand.Constant(EilConst.Init(EilConstInitKind.ZeroInit, typeTok)));

        var res = s.Ctx.Resolution;
        if (typeRef.Handle is not { } th || res.GetTypeSymbol(res.UnwrapAlias(th)) is not ProductTypeSymbol ts)
            return;

        foreach (var fh in ts.Fields)
        {
            if (res.GetFieldSymbol(fh) is not { } fs || fs.Flags.HasFlag(VariableFlags.Static))
                continue;

            var fieldTok = ResolveFieldToken(s.Ctx, fh);
            var fieldPlace = EilPlace.Var(objVar).WithProj(EilPlaceProj.Field(fieldTok));
            if (fs.Syntax?.Declarator.Initializer?.Initializer is { } fieldInit)
            {
                var initVal = LowerExpr(s, ref bb, fieldInit);
                if (!s.Body.IsBlockTerminated(bb))
                    s.Body.EmitAssignInit(bb, fieldPlace, initVal);
            }
            else if (fs.Type.Handle is { } fth &&
                     res.GetTypeSymbol(res.UnwrapAlias(fth)) is ProductTypeSymbol fts)
            {
                // Run nested field's non-default zero-arg Constructor<>.Init if explicitly defined on the type.
                foreach (var fCtorH in fts.Methods)
                {
                    if (res.GetFunctionSymbol(fCtorH) is { } fm &&
                        ResolutionContext.IsConstructorMethod(res, fm) &&
                        fm.Parameters.Count == 1 &&
                        !(fm.IntrinsicSignature is { } fsig && KnownIntrinsics.TryGetIntrinsicFunctionKind(fsig, out var fk) &&
                          fk is IntrinsicFunctionKind.StructDefaultInit or IntrinsicFunctionKind.ClassDefaultInit))
                    {
                        uint fPtr = s.AllocTemp(bb);
                        s.Body.EmitBorrow(bb, isMut: true, EilPlace.Var(fPtr), fieldPlace, EilBorrowKind.EphemeralCall);
                        uint ignored = s.AllocTemp(bb);
                        EmitResolvedCall(s, bb, EilPlace.Var(ignored), fCtorH, [EilOperand.MoveVar(fPtr)]);
                        s.Body.EmitBorrowEnd(bb, fPtr);
                        break;
                    }
                }
            }
        }
    }

    private static bool IsFatSliceType(ResolutionContext res, TypeRef type)
    {
        var t = TypeRef.UnwrapDyn(type);
        if (t.SpecialType is SliceSemanticType)
            return true;
        if (t.Handle is { } h)
        {
            var sym = res.GetTypeSymbol(res.UnwrapAlias(h));
            if (sym?.Name.Text is "Str" or "Slice")
                return true;
        }
        return false;
    }

    private static bool IsTraitTargetType(ResolutionContext res, TypeRef type)
    {
        var t = TypeRef.UnwrapDyn(type);
        if (t.SpecialType is DynSemanticType)
            return true;
        if (t.Handle is { } h && res.GetTypeSymbol(res.UnwrapAlias(h)) is { TypeKind: TypeKind.Trait })
            return true;
        return false;
    }

    internal static EilOperand ApplySecondaryImplicitCast(LowerState s, ref uint bb, Expression expr, EilOperand value)
    {
        var res = s.Ctx.Resolution;
        if (!res.ResolvedTree.SecondaryReferences.TryGetValue(expr, out var secList))
            return value;

        SymbolHandle castH = default;
        bool found = false;
        foreach (var h in secList)
        {
            if (h.Kind == SymbolKind.Function &&
                res.GetFunctionSymbol(h) is { } ms &&
                (ms.Name.Text == KnownIntrinsics.OpImplicitCast ||
                 ms.ExplicitTraitName?.Last.Text == KnownIntrinsics.OpImplicitCast))
            {
                castH = h;
                found = true;
                break;
            }
        }
        if (!found)
            return value;

        var castSym = res.GetFunctionSymbol(castH);
        bool needsBorrow = castSym is not null &&
            !castSym.Flags.HasFlag(FunctionFlags.Intrinsic) &&
            castSym.Parameters.Count > 0 &&
            res.GetParameterSymbol(castSym.Parameters[0]) is { IsReceiver: true } recvP &&
            recvP.Type.SpecialType is ReferenceSemanticType or AliasSemanticType &&
            (res.GetExpressionType(expr)?.SpecialType is not (ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType or AliasSemanticType));

        if (needsBorrow)
        {
            var srcType = res.GetExpressionType(expr) ?? TypeRef.Unresolved;
            uint tmpVal = s.AllocTemp(bb, srcType);
            s.Body.EmitAssignInit(bb, EilPlace.Var(tmpVal), value);
            uint recvPtr = s.AllocTemp(bb);
            s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), EilPlace.Var(tmpVal), EilBorrowKind.EphemeralCall);
            uint dstB = s.AllocTemp(bb);
            EmitResolvedCall(s, bb, EilPlace.Var(dstB), castH, [EilOperand.MoveVar(recvPtr)]);
            s.Body.EmitBorrowEnd(bb, recvPtr);
            return EilOperand.MoveVar(dstB);
        }

        uint dst = s.AllocTemp(bb);
        EmitResolvedCall(s, bb, EilPlace.Var(dst), castH, [value]);
        return EilOperand.MoveVar(dst);
    }
}
