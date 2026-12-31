using System;
using System.Collections.Generic;
using EishoCodec;
using EishoCodec.IL;
using Maho.Lowering.Metadata;
using Maho.Resolution;
using Maho.Syntax;

namespace Maho.Lowering.IL;

internal sealed partial class IlLowerer
{
    private static bool TryLowerPlace(LowerState s, ref uint bb, Expression expr, out EilPlace place, out TypeRef placeType)
    {
        var res = s.Ctx.Resolution;
        placeType = TypeRef.Unresolved;

        // Check static field BEFORE lowering `ma.Expression` so we don't emit a dummy temp for the type receiver!
        if (expr is MemberAccessExpression staticMa &&
            res.ResolvedTree.TryGetReference(staticMa, out var staticMh) &&
            staticMh.Kind == SymbolKind.Field &&
            res.GetFieldSymbol(staticMh) is { } staticFs &&
            staticFs.Flags.HasFlag(VariableFlags.Static))
        {
            var sfTok = ResolveFieldToken(s.Ctx, staticMh);
            place = EilPlace.Global(sfTok);
            placeType = staticFs.Type;
            return !sfTok.IsNull;
        }

        switch (expr)
        {
            case ParenthesizedExpression paren:
                return TryLowerPlace(s, ref bb, paren.Expression, out place, out placeType);

            case SelfExpression:
                place = EilPlace.Var(0);
                s.VarTypes.TryGetValue(0, out placeType);
                return true;

            case IdentifierNameExpression id:
                {
                    string name = id.Identifier.Value;
                    if (res.ResolvedTree.TryGetReference(id, out var handle))
                    {
                        if (s.VarByHandle.TryGetValue(handle, out uint slotByH))
                        {
                            place = EilPlace.Var(slotByH);
                            if (!s.VarTypes.TryGetValue(slotByH, out placeType) || !placeType.IsResolved)
                                placeType = res.GetExpressionType(id) ?? TypeRef.Unresolved;
                            return true;
                        }
                        if (handle.Kind == SymbolKind.Field && res.GetFieldSymbol(handle) is { } fs)
                        {
                            var fTok = ResolveFieldToken(s.Ctx, handle);
                            if (!fTok.IsNull)
                            {
                                placeType = fs.Type;
                                if (fs.Flags.HasFlag(VariableFlags.Static))
                                {
                                    place = EilPlace.Global(fTok);
                                    return true;
                                }
                                if (s.VarSlots.TryGetValue("this", out uint thisSlot))
                                {
                                    var thisType = s.VarTypes.TryGetValue(thisSlot, out var tt) ? tt : TypeRef.Unresolved;
                                    bool isRefThis = thisType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType;
                                    place = isRefThis
                                        ? EilPlace.Var(thisSlot, EilPlaceProj.DerefRef(), EilPlaceProj.Field(fTok))
                                        : EilPlace.Var(thisSlot, EilPlaceProj.Field(fTok));
                                    return true;
                                }
                            }
                        }
                        if (handle.Kind == SymbolKind.GlobalVariable && s.Ctx.SymbolTokens.TryGetValue(handle, out var gTok))
                        {
                            place = EilPlace.Global(gTok);
                            if (res.GetGlobalVariableSymbol(handle) is { } gs) placeType = gs.Type;
                            return true;
                        }
                    }
                    if (s.VarSlots.TryGetValue(name, out uint slot))
                    {
                        place = EilPlace.Var(slot);
                        if (!s.VarTypes.TryGetValue(slot, out placeType) || !placeType.IsResolved)
                            placeType = res.GetExpressionType(id) ?? TypeRef.Unresolved;
                        return true;
                    }
                    place = default;
                    return false;
                }

            case UnaryExpression { OperatorToken.Kind: TokenKind.Asterisk } deref:
                {
                    bool isRawPtr = false;
                    if (TryLowerPlace(s, ref bb, deref.Operand, out var innerPlace, out var innerType))
                    {
                        isRawPtr = innerType.SpecialType is PointerSemanticType;
                        place = innerPlace.WithProj(isRawPtr ? EilPlaceProj.DerefPtr() : EilPlaceProj.DerefRef());
                        placeType = innerType.SpecialType switch
                        {
                            PointerSemanticType p => p.ElementType,
                            ReferenceSemanticType r => r.ElementType,
                            ManagedReferenceSemanticType mr => mr.ElementType,
                            _ => TypeRef.Unresolved
                        };
                        if (isRawPtr)
                            s.Body.Flags |= EilBodyFlags.HasUnsafeOps;
                        return true;
                    }
                    var ptrOp = LowerExpr(s, ref bb, deref.Operand);
                    uint tmp = s.AllocTemp(bb);
                    s.Body.EmitAssignInit(bb, EilPlace.Var(tmp), ptrOp);
                    place = EilPlace.Var(tmp, EilPlaceProj.DerefRef());
                    return true;
                }

            case MemberAccessExpression ma:
                {
                    if (res.ResolvedTree.TryGetTupleElementAccess(ma, out int elemIdx))
                    {
                        var recvPlace = LowerToPlace(s, ref bb, ma.Expression, out var recvType);
                        place = recvPlace.WithProj(EilPlaceProj.TupleElem((uint)elemIdx));
                        if (recvType.SpecialType is TupleSemanticType tup && elemIdx < tup.Elements.Count)
                            placeType = tup.Elements[elemIdx].Type;
                        return true;
                    }

                    // Arrow / auto-deref hops (e.g. Box<T>->field or ptr->field)
                    EilPlace basePlace = LowerToPlace(s, ref bb, ma.Expression, out var baseType);
                    if (res.ResolvedTree.TryGetArrowOperatorHops(ma, out var hops))
                    {
                        foreach (var hop in hops)
                        {
                            uint recvPtr = s.AllocTemp(bb, TypeRef.Reference(hop.WrapperType, false));
                            s.Body.EmitBorrow(bb, isMut: false, EilPlace.Var(recvPtr), basePlace, EilBorrowKind.EphemeralCall);
                            uint nextPtr = s.AllocTemp(bb, hop.RawReturnType);
                            var hopTypeArgs = ExtractWrapperTypeArgs(hop.WrapperType);
                            EmitResolvedCall(s, bb, EilPlace.Var(nextPtr), hop.OperatorHandle, [EilOperand.MoveVar(recvPtr)], hopTypeArgs);
                            s.Body.EmitBorrowEnd(bb, recvPtr);
                            bool isRaw = hop.RawReturnType.SpecialType is PointerSemanticType;
                            basePlace = EilPlace.Var(nextPtr, isRaw ? EilPlaceProj.DerefPtr() : EilPlaceProj.DerefRef());
                            baseType = hop.RawReturnType.SpecialType switch
                            {
                                PointerSemanticType p => p.ElementType,
                                ReferenceSemanticType r => r.ElementType,
                                _ => TypeRef.Unresolved
                            };
                        }
                    }
                    else if (baseType.SpecialType is PointerSemanticType pType)
                    {
                        basePlace = basePlace.WithProj(EilPlaceProj.DerefPtr());
                        baseType = pType.ElementType;
                        s.Body.Flags |= EilBodyFlags.HasUnsafeOps;
                    }
                    else if (baseType.SpecialType is ReferenceSemanticType rType)
                    {
                        basePlace = basePlace.WithProj(EilPlaceProj.DerefRef());
                        baseType = rType.ElementType;
                    }
                    else if (baseType.SpecialType is ManagedReferenceSemanticType mrType)
                    {
                        basePlace = basePlace.WithProj(EilPlaceProj.DerefRef());
                        baseType = mrType.ElementType;
                    }

                    if (res.ResolvedTree.TryGetReference(ma, out var memberHandle))
                    {
                        if (memberHandle.Kind == SymbolKind.Field)
                        {
                            var fTok = ResolveFieldToken(s.Ctx, memberHandle);
                            var fs = res.GetFieldSymbol(memberHandle);
                            if (fs is not null)
                                placeType = fs.Type;
                            if (fs is not null && fs.Flags.HasFlag(VariableFlags.Static))
                            {
                                place = EilPlace.Global(fTok);
                                return !fTok.IsNull;
                            }
                            place = basePlace.WithProj(EilPlaceProj.Field(fTok));
                            return !fTok.IsNull;
                        }
                        if (memberHandle.Kind == SymbolKind.GlobalVariable && s.Ctx.SymbolTokens.TryGetValue(memberHandle, out var gTok))
                        {
                            place = EilPlace.Global(gTok);
                            if (res.GetGlobalVariableSymbol(memberHandle) is { } gs) placeType = gs.Type;
                            return true;
                        }
                    }

                    place = default;
                    return false;
                }

            case IndexExpression idx:
                {
                    if (res.ResolvedTree.TryGetReference(idx, out var opHandle) &&
                        opHandle.Kind is SymbolKind.Function or SymbolKind.Function)
                    {
                        place = default;
                        return false; // Overloaded indexer; handled as call in LowerExpr / Assignment
                    }
                    var arrPlace = LowerToPlace(s, ref bb, idx.Expression, out var arrType);
                    EilOperand indexOp;
                    if (idx.Index is FromEndExpression fe)
                    {
                        var sliceVal = s.ReadPlace(arrPlace, arrType);
                        uint lenVar = s.AllocTemp(bb);
                        s.Body.EmitAggSliceLen(bb, EilPlace.Var(lenVar), sliceVal);
                        indexOp = LowerIndexBoundExpr(s, ref bb, fe, EilOperand.MoveVar(lenVar));
                    }
                    else
                    {
                        indexOp = LowerExpr(s, ref bb, idx.Index);
                    }
                    place = arrPlace.WithProj(EilPlaceProj.ArrayIndex(indexOp));
                    placeType = arrType.SpecialType switch
                    {
                        ArraySemanticType a => a.ElementType,
                        SliceSemanticType sl => sl.ElementType,
                        _ => TypeRef.Unresolved
                    };
                    return true;
                }

            case PackIndexExpression pi:
                {
                    if (res.ResolvedTree.TryGetPackIndexAccess(pi, out var info))
                    {
                        var ownerPlace = LowerToPlace(s, ref bb, pi.Expression, out _);
                        EilOperand idxOp = info.ConcreteIndex is { } ci
                            ? EilOperand.Constant(EilConst.Int(s.Ctx.USizeTypeToken, ci))
                            : EilOperand.Constant(EilConst.Param(s.Ctx.USizeTypeToken, 0));
                        place = ownerPlace.WithProj(EilPlaceProj.PackElem(idxOp));
                        placeType = info.Field.Type;
                        return true;
                    }
                    place = default;
                    return false;
                }

            case ScopeResolutionExpression sr:
                {
                    if (res.ResolvedTree.TryGetReference(sr, out var sh) &&
                        sh.Kind == SymbolKind.GlobalVariable &&
                        s.Ctx.SymbolTokens.TryGetValue(sh, out var gTok))
                    {
                        place = EilPlace.Global(gTok);
                        if (res.GetGlobalVariableSymbol(sh) is { } gs) placeType = gs.Type;
                        return true;
                    }
                    place = default;
                    return false;
                }

            default:
                place = default;
                return false;
        }
    }

    private static EilPlace LowerToPlace(LowerState s, ref uint bb, Expression expr, out TypeRef type)
    {
        if (TryLowerPlace(s, ref bb, expr, out var p, out type))
            return p;

        var val = LowerExpr(s, ref bb, expr);
        type = s.Ctx.Resolution.GetExpressionType(expr) ?? TypeRef.Unresolved;
        uint tmp = s.AllocTemp(bb, type);
        s.Body.EmitAssignInit(bb, EilPlace.Var(tmp), val);
        return EilPlace.Var(tmp);
    }

    private static MetaToken ResolveFieldToken(LoweringContext ctx, SymbolHandle handle)
    {
        if (ctx.SymbolTokens.TryGetValue(handle, out var tok))
            return tok;
        if (ctx.ExternalMemberRefs.TryGetValue(handle, out var mr))
            return mr;
        var sym = ctx.Resolution.GetFieldSymbol(handle);
        if (sym is null)
            return MetaToken.Null;

        var parentTok = sym.Parent is { } ph ? MetadataLowerer.ResolveOwnerToken(ctx, ph) : MetaToken.Null;
        var refTok = ctx.Builder.MemberRefs.Add(new EishoCodec.Tables.MemberRefRow
        {
            Parent = parentTok,
            NameStr = ctx.Builder.Strings.Add(sym.Name.Text),
            SignatureBlob = sym.Type.IsResolved ? MetadataLowerer.EncodeType(ctx, sym.Type, isMethod: false) : 0,
            TargetKind = (ushort)TableId.FieldDef
        });
        ctx.ExternalMemberRefs[handle] = refTok;
        return refTok;
    }

    internal static MetaToken ResolveVariantToken(LoweringContext ctx, SymbolHandle handle)
    {
        if (ctx.SymbolTokens.TryGetValue(handle, out var tok))
            return tok;
        if (ctx.ExternalMemberRefs.TryGetValue(handle, out var existing))
            return existing;
        var sym = ctx.Resolution.GetSymbol(handle);
        if (sym is null)
            return MetaToken.Null;
        var parentTok = sym switch
        {
            EnumVariantSymbol ev => MetadataLowerer.GetOrCreateTypeToken(ctx, ev.ContainingType),
            UnionVariantSymbol uv => MetadataLowerer.GetOrCreateTypeToken(ctx, uv.ContainingType),
            _ => MetaToken.Null
        };
        var refTok = ctx.Builder.MemberRefs.Add(new EishoCodec.Tables.MemberRefRow
        {
            Parent = parentTok,
            NameStr = ctx.Builder.Strings.Add(sym.Name.Text),
            TargetKind = (ushort)TableId.VariantDef
        });
        ctx.ExternalMemberRefs[handle] = refTok;
        return refTok;
    }

    private static MetaToken ResolveTypeToken(LoweringContext ctx, TypeSyntax? syntax, bool isMethod)
    {
        if (syntax is null)
            return MetaToken.Null;
        if (ctx.Resolution.ResolvedTree.TryGetResolvedType(syntax, out var tref))
            return ResolveTypeRefToken(ctx, tref, isMethod);
        if (ctx.Resolution.ResolvedTree.TryGetReference(syntax, out var h))
            return MetadataLowerer.GetOrCreateTypeToken(ctx, h);
        return MetaToken.Null;
    }

    internal static MetaToken ResolveTypeRefToken(LoweringContext ctx, TypeRef tref, bool isMethod)
    {
        if (tref.IsEmptyTuple)
            return GetUnitTypeToken(ctx);
        if (tref.SpecialType is not null)
            return MetadataLowerer.GetOrCreateTypeSpec(ctx, tref, isMethod);
        if (tref.Handle is { } h)
            return MetadataLowerer.GetOrCreateTypeToken(ctx, h);
        if (tref.IsResolved)
            return MetadataLowerer.GetOrCreateTypeSpec(ctx, tref, isMethod);
        return MetaToken.Null;
    }

    private static void EmitResolvedCall(
        LowerState s,
        uint bb,
        EilPlace dst,
        SymbolHandle handle,
        IReadOnlyList<EilOperand> args,
        IReadOnlyList<TypeRef>? typeArgs = null,
        bool isDynReceiver = false)
    {
        var tok = MetadataLowerer.ResolveCallableToken(s.Ctx, handle);
        if (tok.IsNull)
        {
            s.Body.EmitAggStruct(bb, dst, GetUnitTypeToken(s.Ctx), []);
            return;
        }

        var sym = s.Ctx.Resolution.GetSymbol(handle);
        FunctionFlags flags = sym switch
        {
            FunctionSymbol fs => fs.Flags,
            _ => FunctionFlags.None
        };

        if (flags.HasFlag(FunctionFlags.Extern))
        {
            s.Body.EmitCallExtern(bb, dst, tok, args);
            return;
        }

        if (isDynReceiver && args.Count > 0 && s.Ctx.MemberDispatchMap.TryGetValue(handle, out var dInfo))
        {
            var extraArgs = args.Count > 1 ? new EilOperand[args.Count - 1] : [];
            for (int i = 1; i < args.Count; i++)
                extraArgs[i - 1] = args[i];
            s.Body.EmitCallDyn(bb, dst, args[0], dInfo.TraitToken, dInfo.Slot, extraArgs);
            return;
        }

        if (flags.HasFlag(FunctionFlags.Virtual) && s.Ctx.MemberDispatchMap.TryGetValue(handle, out var vInfo))
        {
            s.Body.EmitCallVirt(bb, dst, vInfo.TraitToken, vInfo.Slot, args);
            return;
        }

        if (typeArgs is { Count: > 0 })
            tok = MetadataLowerer.GetOrCreateMethodSpec(s.Ctx, tok, typeArgs, s.IsOpenGeneric);

        s.Body.EmitCall(bb, dst, tok, args);
    }

    private static EilOperand EmitLiteralValue(LoweringContext ctx, LiteralExpression lit)
    {
        var res = ctx.Resolution;
        if (res.ResolvedTree.TryGetReference(lit, out var litOpHandle) &&
            litOpHandle.Kind is SymbolKind.Function or SymbolKind.Function)
        {
            // Custom or intrinsic literal suffix overload — fall through to typed constant for built-in scalars.
            var intr = res.GetSymbol(litOpHandle) switch
            {
                FunctionSymbol fs => fs.IntrinsicSignature,
                _ => null
            };
            if (intr is not null)
                return LowerBuiltInLiteral(ctx, lit, intr);
        }
        return LowerBuiltInLiteral(ctx, lit, null);
    }

    private static EilOperand LowerBuiltInLiteral(LoweringContext ctx, LiteralExpression lit, string? intrSig)
    {
        var exprType = ctx.Resolution.GetExpressionType(lit);
        if (lit.Literal.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
        {
            if (intrSig is not null && intrSig.StartsWith("Float", StringComparison.Ordinal))
            {
                double dv = double.TryParse(lit.ValueWithoutSuffix.Replace("_", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedD) ? parsedD : 0.0;
                if (TryResolveScalarLiteralToken(ctx, exprType, out var floatTok, out var floatKind))
                {
                    if (floatKind == IntrinsicTypeKind.Float32)
                        return EilOperand.Constant(EilConst.Float32(floatTok, (float)dv));
                    if (floatKind == IntrinsicTypeKind.Float16)
                        return EilOperand.Constant(EilConst.Float16(floatTok, (Half)dv));
                    if (floatKind == IntrinsicTypeKind.Float64)
                        return EilOperand.Constant(EilConst.Float64(floatTok, dv));
                }
                return EilOperand.Constant(EilConst.Float64(ctx.F64TypeToken, dv));
            }
            if (TryParseInt(lit.ValueWithoutSuffix, out long v, out bool isUnsignedWide))
            {
                MetaToken typeTok;
                if (TryResolveScalarLiteralToken(ctx, exprType, out var resolvedIntTok, out var intKind) &&
                    intKind is IntrinsicTypeKind.Int8 or IntrinsicTypeKind.UInt8 or IntrinsicTypeKind.Int16 or IntrinsicTypeKind.UInt16
                        or IntrinsicTypeKind.Int32 or IntrinsicTypeKind.UInt32 or IntrinsicTypeKind.Int64 or IntrinsicTypeKind.UInt64
                        or IntrinsicTypeKind.NInt or IntrinsicTypeKind.NUInt)
                {
                    typeTok = resolvedIntTok;
                }
                else if (isUnsignedWide && !ctx.U64TypeToken.IsNull)
                {
                    typeTok = ctx.U64TypeToken;
                }
                else if (v is > int.MaxValue or < int.MinValue && !ctx.I64TypeToken.IsNull)
                {
                    typeTok = ctx.I64TypeToken;
                }
                else
                {
                    typeTok = ctx.I32TypeToken;
                }
                return EilOperand.Constant(EilConst.Int(typeTok, v));
            }
            return EilOperand.Constant(EilConst.Int(ctx.I32TypeToken, 0));
        }
        if (lit.Literal.Kind is TokenKind.Float or TokenKind.SuffixedFloat)
        {
            double d = double.TryParse(lit.ValueWithoutSuffix.Replace("_", ""), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsedF) ? parsedF : 0.0;
            if (TryResolveScalarLiteralToken(ctx, exprType, out var floatTok, out var floatKind))
            {
                if (floatKind == IntrinsicTypeKind.Float32)
                    return EilOperand.Constant(EilConst.Float32(floatTok, (float)d));
                if (floatKind == IntrinsicTypeKind.Float16)
                    return EilOperand.Constant(EilConst.Float16(floatTok, (Half)d));
                if (floatKind == IntrinsicTypeKind.Float64)
                    return EilOperand.Constant(EilConst.Float64(floatTok, d));
            }
            return EilOperand.Constant(EilConst.Float64(ctx.F64TypeToken, d));
        }
        if (lit.Literal.Kind is TokenKind.Char or TokenKind.SuffixedChar)
        {
            string ch = UnquoteLiteral(lit.ValueWithoutSuffix, '\'');
            return EilOperand.Constant(EilConst.Int(ctx.CharTypeToken, ch.Length > 0 ? char.ConvertToUtf32(ch, 0) : 0));
        }
        if (lit.Literal.Kind is TokenKind.String or TokenKind.SuffixedString)
            return EilOperand.Constant(EilConst.Str(ctx.StrTypeToken, ctx.Builder.UserStrings.Add(UnquoteLiteral(lit.ValueWithoutSuffix, '"'))));
        if (lit.Literal.MatchingKind == MatchingKeywordKind.True)
            return EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, 1));
        if (lit.Literal.MatchingKind == MatchingKeywordKind.False)
            return EilOperand.Constant(EilConst.Int(ctx.BoolTypeToken, 0));
        return EilOperand.Constant(EilConst.Null(ctx.I32TypeToken));
    }

    private static bool TryResolveScalarLiteralToken(LoweringContext ctx, TypeRef? exprType, out MetaToken token, out IntrinsicTypeKind kind)
    {
        token = MetaToken.Null;
        kind = default;
        if (exprType is not { IsLiteral: false, IsError: false, IsUnresolved: false, IsInferred: false, Handle: { } h })
            return false;
        var unwrapped = ctx.Resolution.UnwrapAlias(h);
        if (!ctx.Resolution.DiscoveredIntrinsics.TryGetKind(unwrapped, out kind))
            return false;
        token = MetadataLowerer.GetOrCreateTypeToken(ctx, unwrapped);
        return !token.IsNull;
    }

    private static string UnquoteLiteral(string raw, char quote)
    {
        if (raw.Length >= 2 && raw[0] == quote && raw[^1] == quote)
            raw = raw[1..^1];
        if (!raw.Contains('\\'))
            return raw;

        var sb = new System.Text.StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\\' && i + 1 < raw.Length)
            {
                char next = raw[++i];
                switch (next)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case '0': sb.Append('\0'); break;
                    case '\\': sb.Append('\\'); break;
                    case '"': sb.Append('"'); break;
                    case '\'': sb.Append('\''); break;
                    case 'x' when i + 2 < raw.Length &&
                        byte.TryParse(raw.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out byte hb):
                        sb.Append((char)hb);
                        i += 2;
                        break;
                    default:
                        sb.Append(next);
                        break;
                }
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static bool TryParseInt(string raw, out long value, out bool isUnsignedWide)
    {
        isUnsignedWide = false;
        string cleaned = raw.Replace("_", "");
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(cleaned[2..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out ulong hu))
            {
                isUnsignedWide = hu > long.MaxValue;
                value = unchecked((long)hu);
                return true;
            }
            value = 0;
            return false;
        }
        if (cleaned.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
        {
            ulong bu = 0;
            string bits = cleaned[2..];
            if (bits.Length == 0 || bits.Length > 64)
            {
                value = 0;
                return false;
            }
            foreach (char c in bits)
            {
                if (c is not ('0' or '1'))
                {
                    value = 0;
                    return false;
                }
                bu = (bu << 1) | (uint)(c - '0');
            }
            isUnsignedWide = bu > long.MaxValue;
            value = unchecked((long)bu);
            return true;
        }
        if (long.TryParse(cleaned, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value))
            return true;
        if (ulong.TryParse(cleaned, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out ulong uv))
        {
            isUnsignedWide = true;
            value = unchecked((long)uv);
            return true;
        }
        return false;
    }
}

