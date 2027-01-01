using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution;
using Maho.Resolution.Passes;
using Maho.Syntax;
using Maho.Text;
using Maho.Tooling;

namespace Maho;

public sealed partial class SemanticModel
{
    /// <summary> Formats a resolved <see cref="Symbol"/> into a human-readable hover signature string. </summary>
    private string FormatSymbolHover(Symbol symbol, Dictionary<SymbolHandle, TypeRef>? typeArgs = null)
    {
        var ctx = Compilation.Context;
        return symbol switch
        {
            FunctionSymbol f => FormatCallableHover(f, f.GenericParameters, f.Parameters, f.ReturnType, f.Flags.HasFlag(FunctionFlags.Literal), typeArgs),
            TypeSymbol t => t.SynthesizedClosureSignature is { } sig
                ? $"(closure) closure({string.Join(", ", sig.ParameterTypes.Select(pt => FormatHoverTypeSub(pt, typeArgs)))}) -> {FormatHoverTypeSub(sig.ReturnType, typeArgs)}"
                : $"{(t.TypeKind != TypeKind.Class && t.Flags.HasFlag(TypeFlags.Managed) ? "managed " : "")}{t.TypeKind.ToString().ToLowerInvariant()} {ResolutionContext.GetQualifiedSymbolName(t, ctx, includeModule: true)}{FormatGenericParameterList(t.GenericParameters, typeArgs)}{FormatWhereClauses(t.GenericParameters, typeArgs)}",
            GlobalVariableSymbol g => $"(global) {FormatVariableDeclaration(g.Flags, ApplyHoverSub(g.Type, typeArgs), ResolutionContext.GetQualifiedSymbolName(g, ctx, includeModule: true))}",
            LocalVariableSymbol lv => $"(local) {FormatVariableDeclaration(lv.Flags, ApplyHoverSub(lv.Type, typeArgs), lv.Name.Text)}",
            ConstantSymbol c => $"(constant) {ResolutionContext.GetQualifiedSymbolName(c, ctx, includeModule: true)}: {FormatHoverTypeSub(c.Type, typeArgs)}{(c.Value.Kind != ConstantValueKind.None ? $" = {c.Value}" : "")}",
            FieldSymbol fld => $"(field) {FormatVariableDeclaration(fld.Flags, ApplyHoverSub(fld.Type, typeArgs), FormatHoverSymbolName(fld, typeArgs))}",
            ParameterSymbol p => $"(parameter) {FormatParameterDeclaration(p, includeReceiverType: true, typeArgs: typeArgs)}",
            PropertySymbol prop => $"(property) {FormatHoverSymbolName(prop, typeArgs)}: {FormatHoverTypeSub(prop.Type, typeArgs)}",
            EnumVariantSymbol ev => $"(variant) {ResolutionContext.GetQualifiedSymbolName(ev, ctx, includeModule: true)}",
            UnionVariantSymbol uv => $"(variant) {(uv.ContainingType != default ? $"{ResolutionContext.GetQualifiedSymbolName(uv.ContainingType, ctx, includeModule: true)}.{uv.Name.Text}" : uv.Name.Text)}: {FormatHoverTypeSub(uv.Type, typeArgs)}",
            MacroSymbol macro => $"(macro) ${macro.Name.Text}",
            ProcMacroSymbol pm => FormatProcMacroSignature(pm),
            GenericParameterSymbol gp => FormatGenericParameterHover(gp),
            AttributeSymbol attr => $"attribute {ResolutionContext.GetQualifiedSymbolName(attr, ctx, includeModule: true)}",
            ExtensionSymbol ext => $"extension{FormatGenericParameterList(ext.GenericParameters, typeArgs)} {FormatHoverTypeSub(ext.TargetTypeRef, typeArgs)}{FormatWhereClauses(ext.GenericParameters, typeArgs)}",
            AliasSymbol a => a.IsAbstractAssociatedType
                ? $"alias {ResolutionContext.GetAliasDeclarationQualifiedName(a, ctx, includeModule: true)}{FormatGenericParameterList(a.GenericParameters, typeArgs)}{(a.AssociatedBounds.Count > 0 ? $" : {string.Join(", ", a.AssociatedBounds.Select(b => FormatHoverTypeSub(b, typeArgs)))}" : "")}{FormatWhereClauses(a.GenericParameters, typeArgs)}"
                : $"alias {ResolutionContext.GetAliasDeclarationQualifiedName(a, ctx, includeModule: true)}{FormatGenericParameterList(a.GenericParameters, typeArgs)}{FormatWhereClauses(a.GenericParameters, typeArgs)} = {FormatHoverTypeSub(a.Target, typeArgs)}",
            LabelSymbol lbl => $"(label) {lbl.Name.Text}",
            _ => symbol.Name.Text
        };
    }

    private static TypeRef ApplyHoverSub(TypeRef type, Dictionary<SymbolHandle, TypeRef>? typeArgs) =>
        typeArgs is { Count: > 0 } ? type.Substitute(typeArgs) : type;

    private string FormatHoverTypeSub(TypeRef type, Dictionary<SymbolHandle, TypeRef>? typeArgs, HoverTypeVerbosity verbosity = HoverTypeVerbosity.Full) =>
        FormatHoverType(ApplyHoverSub(type, typeArgs), verbosity);

    /// <summary> Builds concrete generic type substitutions for a hover site from receiver type, extension target, constructor target, index/operator sites, explicit generic arguments, and call-site argument inference. </summary>
    private Dictionary<SymbolHandle, TypeRef>? BuildHoverTypeSubstitutions(SyntaxNode node, List<SyntaxNode> ancestors, Symbol symbol)
    {
        var ctx = Compilation.Context;
        var subs = new Dictionary<SymbolHandle, TypeRef>();

        MemberAccessExpression? maSite = node as MemberAccessExpression;
        CallExpression? callSite = node as CallExpression;
        ConstructorCallExpression? ctorSite = node as ConstructorCallExpression;
        ObjectCreationExpression? newSite = node as ObjectCreationExpression;
        IndexExpression? idxSite = node as IndexExpression;
        BinaryExpression? binSite = node as BinaryExpression;
        UnaryExpression? unarySite = node as UnaryExpression;
        CollectionConstructorModifier? withSite = node as CollectionConstructorModifier;
        CollectionExpression? colSite = node as CollectionExpression;

        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            var anc = ancestors[i];
            if (maSite is null && anc is MemberAccessExpression ma && !IsNodeWithin(node, ancestors, ma.Expression))
                maSite = ma;
            if (callSite is null && anc is CallExpression ce && IsNodeWithin(node, ancestors, ce.Callee))
                callSite = ce;
            if (ctorSite is null && anc is ConstructorCallExpression cce && !cce.Arguments.Any(a => IsNodeWithin(node, ancestors, a)))
                ctorSite = cce;
            if (newSite is null && anc is ObjectCreationExpression oce &&
                node is Token nwt && nwt.Span.Start == oce.Keyword.Span.Start && nwt.Span.Length == oce.Keyword.Span.Length)
                newSite = oce;
            if (idxSite is null && anc is IndexExpression ie && !IsNodeWithin(node, ancestors, ie.Expression) && !ie.Arguments.Any(a => IsNodeWithin(node, ancestors, a)))
                idxSite = ie;
            if (binSite is null && anc is BinaryExpression be && !IsNodeWithin(node, ancestors, be.LeftExpression) && !IsNodeWithin(node, ancestors, be.RightExpression))
                binSite = be;
            if (unarySite is null && anc is UnaryExpression ue && !IsNodeWithin(node, ancestors, ue.Operand))
                unarySite = ue;
            if (withSite is null && anc is CollectionConstructorModifier wm && !wm.Arguments.Any(a => IsNodeWithin(node, ancestors, a)))
                withSite = wm;
            if (colSite is null && anc is CollectionExpression col)
                colSite = col;
        }

        // Check owning ExtensionSymbol (e.g. `extension<R> String : IndexerGetter<R, Str&>` or `extension<T> Range<T, T> : Iterable<T, ...>`)
        ExtensionSymbol? ownerExt = null;
        if (symbol.EnclosingScope?.OwnerSymbol is { Kind: SymbolKind.Extension } extH && ctx.GetSymbol(extH) is ExtensionSymbol es)
            ownerExt = es;
        else if (symbol is FunctionSymbol msExt && msExt.Parent is { Kind: SymbolKind.Extension } pExtH && ctx.GetSymbol(pExtH) is ExtensionSymbol es2)
            ownerExt = es2;

        // 1. Owner generic type substitutions (from receiver / collection / constructor / unary / index / binary / call target)
        SymbolHandle ownerHandle = symbol switch
        {
            FunctionSymbol m when m.Parent is { } mp && mp != default => mp,
            PropertySymbol p when p.Parent is { } pp && pp != default => pp,
            FieldSymbol f when f.Parent is { } fp && fp != default => fp,
            EnumVariantSymbol ev when ev.ContainingType != default => ev.ContainingType,
            UnionVariantSymbol uv when uv.ContainingType != default => uv.ContainingType,
            TypeSymbol nt when nt.Parent is { } ntp && ntp != default => ntp,
            _ => default
        };

        TypeRef? receiverType = null;
        if (symbol is FunctionSymbol or PropertySymbol or FieldSymbol or EnumVariantSymbol or UnionVariantSymbol or TypeSymbol { IsNested: true })
        {
            if (withSite is not null && colSite is not null && ExpressionTypes.TryGetValue(colSite, out var wColTy))
                receiverType = wColTy;
            else if (colSite is not null && ExpressionTypes.TryGetValue(colSite, out var colTy))
                receiverType = colTy;
            else if (newSite is not null && ExpressionTypes.TryGetValue(newSite, out var newTy))
                receiverType = newTy;
            else if (ctorSite is not null && ExpressionTypes.TryGetValue(ctorSite, out var ctorTy))
                receiverType = ctorTy;
            else if (maSite?.Expression is not null && ExpressionTypes.TryGetValue(maSite.Expression, out var maRecvTy))
                receiverType = maRecvTy;
            else if (idxSite?.Expression is not null && ExpressionTypes.TryGetValue(idxSite.Expression, out var idxRecvTy))
                receiverType = idxRecvTy;
            else if (binSite?.LeftExpression is not null && ExpressionTypes.TryGetValue(binSite.LeftExpression, out var binRecvTy))
                receiverType = binRecvTy;
            else if (unarySite?.Operand is not null && ExpressionTypes.TryGetValue(unarySite.Operand, out var unRecvTy))
                receiverType = unRecvTy;
            else if (callSite?.Callee is not null && ExpressionTypes.TryGetValue(callSite.Callee, out var callRecvTy))
                receiverType = callRecvTy;
        }

        if (ownerHandle != default && receiverType is { IsError: false, IsUnresolved: false } rt && ctx.GetSymbol(ctx.UnwrapAlias(ownerHandle)) is { } ownerSym)
        {
            var targetOwner = ctx.UnwrapAlias(ownerHandle);
            var candidate = rt;
            var matched = default(TypeRef);
            for (int depth = 0; depth < 8; depth++)
            {
                var unwrapped = UnwrapHoverReceiverType(candidate);
                if (ctx.GetType(unwrapped) is { } candH && ctx.UnwrapAlias(candH) == targetOwner)
                {
                    matched = unwrapped;
                    break;
                }
                if (unwrapped.SpecialType is FunctionSemanticType fnCand &&
                    ownerSym is TypeSymbol ots &&
                    ctx.DiscoveredIntrinsics.TryGet(fnCand.IsMethod ? IntrinsicTypeKind.Method : IntrinsicTypeKind.Function, out var intrFnH) &&
                    ctx.UnwrapAlias(intrFnH) == targetOwner)
                {
                    matched = unwrapped;
                    break;
                }
                if (!TryResolveArrowDerefTarget(ctx, candidate, out var next))
                    break;
                candidate = next;
            }

            if (!matched.IsError && !matched.IsUnresolved && matched.SpecialType is not null)
            {
                foreach (var (k, v) in BuildGenericSubstitutionsForType(ownerSym, matched, ctx))
                {
                    if (!v.IsError && !v.IsUnresolved && !v.IsInferred)
                        subs[k] = v;
                }
            }
        }

        // 1b. Extension generic parameter substitutions from receiver vs extension target type
        if (ownerExt is { GenericParameters.Count: > 0 } extOwner &&
            receiverType is { IsError: false, IsUnresolved: false } extRt &&
            !extOwner.TargetTypeRef.IsError && !extOwner.TargetTypeRef.IsUnresolved)
        {
            var extGpSet = new HashSet<SymbolHandle>(extOwner.GenericParameters);
            var targetH = ctx.GetType(UnwrapHoverReceiverType(extOwner.TargetTypeRef));
            var candidate = extRt;
            for (int depth = 0; depth < 8; depth++)
            {
                var unwrapped = UnwrapHoverReceiverType(candidate);
                if (targetH is not null && ctx.GetType(unwrapped) is { } candH && ctx.UnwrapAlias(candH) == ctx.UnwrapAlias(targetH.Value))
                {
                    UnifyHoverType(extOwner.TargetTypeRef, unwrapped, extGpSet, subs);
                    break;
                }
                if (targetH is null)
                {
                    UnifyHoverType(extOwner.TargetTypeRef, unwrapped, extGpSet, subs);
                    break;
                }
                if (!TryResolveArrowDerefTarget(ctx, candidate, out var next))
                    break;
                candidate = next;
            }
        }

        // 2. Direct hover on a TypeSymbol / NestedTypeSymbol at a ConstructorCallExpression or static member access site
        if (symbol is TypeSymbol)
        {
            IReadOnlyList<SymbolHandle> typeGps = symbol switch
            {
                TypeSymbol ts => ts.GenericParameters,
                _ => []
            };
            if (typeGps.Count > 0)
            {
                TypeRef? concreteSelf = null;
                if (ctorSite is not null && ExpressionTypes.TryGetValue(ctorSite, out var cTy))
                    concreteSelf = UnwrapHoverReceiverType(cTy);
                else if (maSite is not null && maSite.Expression is not null && ExpressionTypes.TryGetValue(maSite.Expression, out var mTy))
                    concreteSelf = UnwrapHoverReceiverType(mTy);

                if (concreteSelf is { IsError: false, IsUnresolved: false } cs &&
                    ctx.GetType(cs) is { } csH &&
                    ctx.UnwrapAlias(csH) == ctx.UnwrapAlias(FindSymbolHandle(symbol)))
                {
                    foreach (var (k, v) in BuildGenericSubstitutionsForType(symbol, cs, ctx))
                    {
                        if (!v.IsError && !v.IsUnresolved && !v.IsInferred)
                            subs[k] = v;
                    }
                }
            }
        }

        // 3. Method / function / extension generic parameter substitutions
        if (symbol is FunctionSymbol)
        {
            IReadOnlyList<SymbolHandle> fnGps = symbol switch
            {
                FunctionSymbol fs => fs.GenericParameters,
                _ => []
            };
            IReadOnlyList<SymbolHandle> fnParams = symbol switch
            {
                FunctionSymbol fs => fs.Parameters,
                _ => []
            };
            TypeRef fnRet = symbol switch
            {
                FunctionSymbol fs => fs.ReturnType,
                _ => TypeRef.Unresolved
            };

            var gpSet = new HashSet<SymbolHandle>(fnGps);
            if (ownerExt is { GenericParameters.Count: > 0 })
            {
                foreach (var egp in ownerExt.GenericParameters)
                    gpSet.Add(egp);
            }
            if (ownerHandle != default && ctx.GetSymbol(ctx.UnwrapAlias(ownerHandle)) is TypeSymbol ownerTs && ownerTs.GenericParameters.Count > 0)
            {
                foreach (var tgp in ownerTs.GenericParameters)
                    gpSet.Add(tgp);
            }

            if (gpSet.Count > 0)
            {
                bool isInstanceMethod = symbol is FunctionSymbol msInst && !msInst.Flags.HasFlag(FunctionFlags.Static) &&
                    fnParams.Count > 0 && ctx.GetParameterSymbol(fnParams[0])?.IsReceiver == true;

                // 3a. Indexer generic arguments from ResolvedTree (e.g. s[..] -> Get<RangeFull>)
                if (idxSite is not null)
                {
                    if (ctx.ResolvedTree.TryGetIndexCallTypeArguments(idxSite, out var idxTypeArgs))
                    {
                        if (ownerExt is { GenericParameters.Count: > 0 } extIdx)
                        {
                            for (int i = 0; i < extIdx.GenericParameters.Count && i < idxTypeArgs.Count; i++)
                            {
                                var ta = idxTypeArgs[i];
                                if (!ta.IsError && !ta.IsUnresolved && !ta.IsInferred && !subs.ContainsKey(extIdx.GenericParameters[i]))
                                    subs[extIdx.GenericParameters[i]] = ta;
                            }
                        }
                        else if (fnGps.Count > 0)
                        {
                            int startIdx = idxTypeArgs.Count > fnGps.Count ? idxTypeArgs.Count - fnGps.Count : 0;
                            for (int i = 0; i < fnGps.Count && startIdx + i < idxTypeArgs.Count; i++)
                            {
                                var ta = idxTypeArgs[startIdx + i];
                                if (!ta.IsError && !ta.IsUnresolved && !ta.IsInferred && !subs.ContainsKey(fnGps[i]))
                                    subs[fnGps[i]] = ta;
                            }
                        }
                    }

                    // Always also unify index arguments and return type against the method signature
                    UnifyCallArguments([.. idxSite.Arguments], isInstanceMethod ? 1 : 0, fnParams, gpSet, subs, ctx);
                    if (!fnRet.IsError && !fnRet.IsUnresolved &&
                        ExpressionTypes.TryGetValue(idxSite, out var idxRetType) &&
                        !idxRetType.IsError && !idxRetType.IsUnresolved && !idxRetType.IsInferred)
                    {
                        UnifyHoverType(fnRet, idxRetType, gpSet, subs);
                    }
                }

                // 3b. Call-site parameter & return unification (handles inferred generic functions/methods and Function.Invoke)
                if (callSite is not null)
                {
                    int paramStart = 0;
                    if (isInstanceMethod &&
                        (maSite is null || maSite.Expression is null ||
                         !(NodeSymbols.TryGetValue(maSite.Expression, out var recvSymH) &&
                           ctx.GetSymbol(recvSymH) is TypeSymbol or AliasSymbol)))
                    {
                        paramStart = 1;
                    }

                    UnifyCallArguments([.. callSite.Arguments], paramStart, fnParams, gpSet, subs, ctx);
                    if (!fnRet.IsError && !fnRet.IsUnresolved &&
                        ExpressionTypes.TryGetValue(callSite, out var callRetType) &&
                        !callRetType.IsError && !callRetType.IsUnresolved && !callRetType.IsInferred)
                    {
                        UnifyHoverType(fnRet, callRetType, gpSet, subs);
                    }
                }

                // 3c. Constructor call site
                if (ctorSite is not null)
                {
                    UnifyCallArguments([.. ctorSite.Arguments], isInstanceMethod ? 1 : 0, fnParams, gpSet, subs, ctx);
                    if (!fnRet.IsError && !fnRet.IsUnresolved &&
                        ExpressionTypes.TryGetValue(ctorSite, out var ctorRetType) &&
                        !ctorRetType.IsError && !ctorRetType.IsUnresolved && !ctorRetType.IsInferred)
                    {
                        UnifyHoverType(fnRet, ctorRetType, gpSet, subs);
                    }
                }

                // 3d. Collection `with(...)` modifier
                if (withSite is not null)
                {
                    UnifyCallArguments([.. withSite.Arguments], isInstanceMethod ? 1 : 0, fnParams, gpSet, subs, ctx);
                    if (colSite is not null && !fnRet.IsError && !fnRet.IsUnresolved &&
                        ExpressionTypes.TryGetValue(colSite, out var colRetType) &&
                        !colRetType.IsError && !colRetType.IsUnresolved && !colRetType.IsInferred)
                    {
                        UnifyHoverType(fnRet, colRetType, gpSet, subs);
                    }
                }

                // 3e. Binary operator site
                if (binSite is not null)
                {
                    var binArgs = new List<Expression>(2);
                    if (!isInstanceMethod && binSite.LeftExpression is not null)
                        binArgs.Add(binSite.LeftExpression);
                    if (binSite.RightExpression is not null)
                        binArgs.Add(binSite.RightExpression);
                    UnifyCallArguments(binArgs, isInstanceMethod ? 1 : 0, fnParams, gpSet, subs, ctx);
                    if (!fnRet.IsError && !fnRet.IsUnresolved &&
                        ExpressionTypes.TryGetValue(binSite, out var binRetType) &&
                        !binRetType.IsError && !binRetType.IsUnresolved && !binRetType.IsInferred)
                    {
                        UnifyHoverType(fnRet, binRetType, gpSet, subs);
                    }
                }

                // 3f. Unary operator site
                if (unarySite is not null)
                {
                    var unArgs = new List<Expression>(1);
                    if (!isInstanceMethod && unarySite.Operand is not null)
                        unArgs.Add(unarySite.Operand);
                    UnifyCallArguments(unArgs, isInstanceMethod ? 1 : 0, fnParams, gpSet, subs, ctx);
                    if (!fnRet.IsError && !fnRet.IsUnresolved &&
                        ExpressionTypes.TryGetValue(unarySite, out var unRetType) &&
                        !unRetType.IsError && !unRetType.IsUnresolved && !unRetType.IsInferred)
                    {
                        UnifyHoverType(fnRet, unRetType, gpSet, subs);
                    }
                }
            }
        }

        return subs.Count > 0 ? subs : null;
    }

    private void UnifyCallArguments(
        IReadOnlyList<Expression> arguments,
        int paramStart,
        IReadOnlyList<SymbolHandle> fnParams,
        HashSet<SymbolHandle> gpSet,
        Dictionary<SymbolHandle, TypeRef> subs,
        ResolutionContext ctx)
    {
        for (int pi = paramStart, ai = 0; pi < fnParams.Count; pi++)
        {
            if (ctx.GetParameterSymbol(fnParams[pi]) is not { } p)
                continue;

            if (p.Type.Handle is { Kind: SymbolKind.GenericParameter } varGpH &&
                gpSet.Contains(varGpH) &&
                ctx.GetGenericParameterSymbol(varGpH)?.IsVariadic == true)
            {
                if (!subs.ContainsKey(varGpH))
                {
                    var packElems = new List<TupleElement>();
                    for (int k = ai; k < arguments.Count; k++)
                    {
                        if (!ExpressionTypes.TryGetValue(arguments[k], out var kType) ||
                            kType.IsError || kType.IsUnresolved || kType.IsInferred)
                        {
                            packElems = null!;
                            break;
                        }
                        var concrete = kType.SpecialType is ReferenceSemanticType kr ? kr.ElementType : kType;
                        packElems.Add(new TupleElement(concrete, null));
                    }
                    if (packElems is not null)
                        subs[varGpH] = TypeRef.Tuple(packElems);
                }
                break;
            }

            if (ai >= arguments.Count)
                break;

            if (ExpressionTypes.TryGetValue(arguments[ai], out var argType) &&
                !argType.IsError && !argType.IsUnresolved && !argType.IsInferred)
            {
                UnifyHoverType(p.Type, argType, gpSet, subs);
            }
            ai++;
        }
    }

    private static bool IsNodeWithin(SyntaxNode target, List<SyntaxNode> targetAncestors, SyntaxNode? container)
    {
        if (container is null)
            return false;
        if (ReferenceEquals(target, container))
            return true;
        foreach (var anc in targetAncestors)
        {
            if (ReferenceEquals(anc, container))
                return true;
        }
        return false;
    }

    private static TypeRef UnwrapHoverReceiverType(TypeRef type)
    {
        while (true)
        {
            if (type.SpecialType is ReferenceSemanticType r)
                type = r.ElementType;
            else if (type.SpecialType is ManagedReferenceSemanticType mr)
                type = mr.ElementType;
            else if (type.SpecialType is PointerSemanticType p)
                type = p.ElementType;
            else if (type.SpecialType is AliasSemanticType a)
                type = a.TargetType;
            else
                return type;
        }
    }

    private static void UnifyHoverType(TypeRef pattern, TypeRef actual, HashSet<SymbolHandle> targetGps, Dictionary<SymbolHandle, TypeRef> subs)
    {
        if (pattern.IsError || pattern.IsUnresolved || actual.IsError || actual.IsUnresolved || actual.IsInferred)
            return;

        if (pattern.Handle is { Kind: SymbolKind.GenericParameter } gpH && targetGps.Contains(gpH))
        {
            if (!subs.ContainsKey(gpH))
            {
                var concrete = actual.SpecialType is ReferenceSemanticType ar ? ar.ElementType : actual;
                if (!concrete.IsError && !concrete.IsUnresolved && !concrete.IsInferred)
                    subs[gpH] = concrete;
            }
            return;
        }

        if (pattern.SpecialType is ReferenceSemanticType pr && actual.SpecialType is ReferenceSemanticType actRef)
        {
            UnifyHoverType(pr.ElementType, actRef.ElementType, targetGps, subs);
            return;
        }
        if (pattern.SpecialType is ReferenceSemanticType prOnly)
        {
            UnifyHoverType(prOnly.ElementType, actual, targetGps, subs);
            return;
        }
        if (pattern.SpecialType is PointerSemanticType pp && actual.SpecialType is PointerSemanticType ap)
        {
            UnifyHoverType(pp.ElementType, ap.ElementType, targetGps, subs);
            return;
        }
        if (pattern.SpecialType is OptionalSemanticType po && actual.SpecialType is OptionalSemanticType ao)
        {
            UnifyHoverType(po.ElementType, ao.ElementType, targetGps, subs);
            return;
        }
        if (pattern.SpecialType is SliceSemanticType ps && actual.SpecialType is SliceSemanticType asl)
        {
            UnifyHoverType(ps.ElementType, asl.ElementType, targetGps, subs);
            return;
        }
        if (pattern.SpecialType is ArraySemanticType pa && actual.SpecialType is ArraySemanticType aa)
        {
            UnifyHoverType(pa.ElementType, aa.ElementType, targetGps, subs);
            return;
        }
        if (pattern.SpecialType is TupleSemanticType pt && actual.SpecialType is TupleSemanticType at)
        {
            int count = Math.Min(pt.Elements.Count, at.Elements.Count);
            for (int i = 0; i < count; i++)
                UnifyHoverType(pt.Elements[i].Type, at.Elements[i].Type, targetGps, subs);
            return;
        }
        if (pattern.SpecialType is GenericSemanticType pg && actual.SpecialType is GenericSemanticType ag && pg.TypeArguments.Count == ag.TypeArguments.Count)
        {
            for (int i = 0; i < pg.TypeArguments.Count; i++)
                UnifyHoverType(pg.TypeArguments[i], ag.TypeArguments[i], targetGps, subs);
            return;
        }
        if (pattern.SpecialType is FunctionSemanticType pf && actual.SpecialType is FunctionSemanticType af)
        {
            UnifyHoverType(pf.ReturnType, af.ReturnType, targetGps, subs);
            int count = Math.Min(pf.ParameterTypes.Count, af.ParameterTypes.Count);
            for (int i = 0; i < count; i++)
                UnifyHoverType(pf.ParameterTypes[i], af.ParameterTypes[i], targetGps, subs);
        }
    }

    /// <summary> Formats a resolved <see cref="ProcMacroSymbol"/> signature for hover, completion, and signature help display. </summary>
    private string FormatProcMacroSignature(ProcMacroSymbol pm)
    {
        var ctx = Compilation.Context;
        string kindPart = pm.MacroKind switch
        {
            ProcMacroKind.Attribute => " attribute",
            ProcMacroKind.Derive => " derive",
            _ => ""
        };
        string prefix = pm.MacroKind == ProcMacroKind.Derive ? "" : "$";
        string qualName = ResolutionContext.GetQualifiedSymbolName(pm, ctx, includeModule: true);
        return $"procmacro{kindPart} {prefix}{qualName}{FormatGenericParameterList(pm.GenericParameters)}({FormatParameterList(pm.Parameters)}) -> {FormatHoverType(pm.ReturnType)}{FormatWhereClauses(pm.GenericParameters)}";
    }

    /// <summary> Formats a <see cref="ProcMacroDeclaration"/> signature when no resolved symbol is needed (e.g. expanded macro sites). </summary>
    private static string FormatProcMacroDeclarationHeader(ProcMacroDeclaration pm)
    {
        string kindPart = pm.MacroKind switch
        {
            ProcMacroKind.Attribute => " attribute",
            ProcMacroKind.Derive => " derive",
            _ => ""
        };
        string prefix = pm.DollarToken is not null ? "$" : "";
        string genPart = pm.GenericParameters is { Count: > 0 } gps
            ? $"<{string.Join(", ", gps.Select(gp => gp.Identifier.Value))}>"
            : "";
        string paramPart = string.Join(", ", pm.Parameters.Select(p =>
            $"{GetNameText(p.Declarator.Identifier)}: {p.Declarator.Type}"));
        return $"procmacro{kindPart} {prefix}{pm.Name.Value}{genPart}({paramPart}) -> {pm.ReturnType}";
    }

    /// <summary> Formats a function or method signature for hover display, including generic parameters and where clauses. </summary>
    /// <summary> Formats a symbol's qualified name, substituting extension target generic parameters when present. </summary>
    private string FormatHoverSymbolName(Symbol symbol, Dictionary<SymbolHandle, TypeRef>? typeArgs)
    {
        var ctx = Compilation.Context;
        if (typeArgs is { Count: > 0 })
        {
            if (symbol is FunctionSymbol m && m.Parent is { Kind: SymbolKind.Extension } mExtH && ctx.GetSymbol(mExtH) is ExtensionSymbol mExt)
                return $"{FormatHoverTypeSub(mExt.TargetTypeRef, typeArgs)}.{m.Name.Text}";
            if (symbol is PropertySymbol prop && prop.Parent is { Kind: SymbolKind.Extension } pExtH && ctx.GetSymbol(pExtH) is ExtensionSymbol pExt)
                return $"{FormatHoverTypeSub(pExt.TargetTypeRef, typeArgs)}.{prop.Name.Text}";
            if (symbol is FieldSymbol fld && fld.Parent is { Kind: SymbolKind.Extension } fExtH && ctx.GetSymbol(fExtH) is ExtensionSymbol fExt)
                return $"{FormatHoverTypeSub(fExt.TargetTypeRef, typeArgs)}.{fld.Name.Text}";
        }
        return ResolutionContext.GetQualifiedSymbolName(symbol, ctx, includeModule: true);
    }

    private string FormatCallableHover(
        Symbol callable,
        IReadOnlyList<SymbolHandle> gpHandles,
        IReadOnlyList<SymbolHandle> paramHandles,
        TypeRef returnType,
        bool isLiteral,
        Dictionary<SymbolHandle, TypeRef>? typeArgs = null)
    {
        string kw = isLiteral ? "literal" : "func";
        string qualName = FormatHoverSymbolName(callable, typeArgs);
        return $"{kw} {qualName}{FormatGenericParameterList(gpHandles, typeArgs)}({FormatParameterList(paramHandles, typeArgs)}) -> {FormatHoverTypeSub(returnType, typeArgs, activeReturnVerbosity)}{FormatWhereClauses(gpHandles, typeArgs)}";
    }

    /// <summary> Resolves hover info for a literal expression, distinguishing the literal suffix macro from the literal value. </summary>
    private bool TryResolveLiteralHover(
        SyntaxNode node,
        List<SyntaxNode> ancestors,
        int offset,
        out HoverInfo? hover)
    {
        LiteralExpression? litExpr = node as LiteralExpression
            ?? (ancestors.Count > 0 ? ancestors[^1] as LiteralExpression : null);
        if (litExpr is null)
        {
            hover = null;
            return false;
        }

        int suffixLen = litExpr.HasSuffix ? litExpr.Literal.GetSuffixSpan().Length : 0;
        if (suffixLen > 0 && suffixLen <= litExpr.Literal.Span.Length)
        {
            var suffixSpan = new TextSpan(litExpr.Literal.Span.End - suffixLen, suffixLen);
            if (offset >= suffixSpan.Start && offset <= litExpr.Literal.Span.End)
            {
                if (NodeSymbols.TryGetValue(litExpr, out var litSymH) &&
                    ResolveBoundSymbol(litExpr, ancestors, litSymH) is { } suffixSym)
                {
                    var suffixSubs = BuildHoverTypeSubstitutions(litExpr, ancestors, suffixSym);
                    hover = new HoverInfo(
                        TextSpanInfo.FromSpan(suffixSpan, SyntaxTree.SourceText),
                        FormatSymbolHover(suffixSym, suffixSubs),
                        GetQualifiedSymbolType(suffixSym, suffixSubs),
                        GetSymbolDocumentation(suffixSym));
                    return true;
                }

                hover = null;
                return true;
            }
        }

        var valueSpan = suffixLen > 0 && suffixLen <= litExpr.Literal.Span.Length
            ? new TextSpan(litExpr.Literal.Span.Start, litExpr.Literal.Span.Length - suffixLen)
            : litExpr.Literal.Span;

        if (ExpressionTypes.TryGetValue(litExpr, out var litType) &&
            !litType.IsError &&
            !litType.IsUnresolved &&
            !litType.IsInferred)
        {
            string formatted = FormatHoverType(litType);
            hover = new HoverInfo(
                TextSpanInfo.FromSpan(valueSpan, SyntaxTree.SourceText),
                formatted,
                formatted,
                null);
            return true;
        }

        hover = null;
        return true;
    }

    /// <summary> Formats a <see cref="TypeRef"/> for hover tooltips using the default full qualification verbosity. </summary>
    private string FormatHoverType(TypeRef type) => FormatHoverType(type, HoverTypeVerbosity.Full);

    /// <summary> Formats a <see cref="TypeRef"/> for hover tooltips using <paramref name="verbosity"/>. </summary>
    private string FormatHoverType(TypeRef type, HoverTypeVerbosity verbosity)
    {
        if (type.SpecialType is FunctionSemanticType { IsMethod: false } fn)
            return $"func({string.Join(", ", fn.ParameterTypes.Select(t => FormatHoverType(t, verbosity)))}) -> {FormatHoverType(fn.ReturnType, verbosity)}";

        return verbosity switch
        {
            HoverTypeVerbosity.Short => type.ToDisplayString(Compilation.Context),
            HoverTypeVerbosity.Qualified => type.ToQualifiedString(Compilation.Context, includeModule: false),
            _ => type.ToQualifiedString(Compilation.Context, includeModule: true)
        };
    }

    /// <summary> Formats a bracketed <c>&lt;...&gt;</c> generic parameter list from the given parameter handles. </summary>
    private string FormatGenericParameterList(IReadOnlyList<SymbolHandle> genericParameterHandles, Dictionary<SymbolHandle, TypeRef>? typeArgs = null)
    {
        if (genericParameterHandles.Count == 0)
            return string.Empty;

        var parts = new List<string>(genericParameterHandles.Count);
        foreach (var gpH in genericParameterHandles)
        {
            if (typeArgs is not null && typeArgs.TryGetValue(gpH, out var concrete) && !concrete.IsError && !concrete.IsUnresolved)
            {
                if (Compilation.Context.GetGenericParameterSymbol(gpH)?.IsVariadic == true &&
                    concrete.SpecialType is TupleSemanticType tup)
                {
                    foreach (var elem in tup.Elements)
                        parts.Add(FormatHoverType(elem.Type));
                }
                else
                {
                    parts.Add(FormatHoverType(concrete));
                }
            }
            else if (Compilation.Context.GetGenericParameterSymbol(gpH) is { } gp)
            {
                parts.Add(FormatGenericParameterSignature(gp));
            }
        }
        return parts.Count > 0 ? $"<{string.Join(", ", parts)}>" : string.Empty;
    }

    /// <summary> Formats a single generic parameter declaration, including kind annotations, variadic suffix, and default. </summary>
    private string FormatGenericParameterSignature(GenericParameterSymbol gp)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(gp.Name.Text);
        if (gp.ParameterKind == GenericParameterKind.Integer)
            sb.Append(" : int");
        else if (gp.ParameterKind == GenericParameterKind.Float)
            sb.Append(" : float");
        else if (gp.ParameterKind == GenericParameterKind.Str)
            sb.Append(" : str");
        else if (gp.ParameterKind == GenericParameterKind.Char)
            sb.Append(" : char");
        if (gp.IsVariadic)
            sb.Append("...");
        if (gp.DefaultType is { } dt && !dt.IsError && !dt.IsUnresolved)
            sb.Append(" = ").Append(FormatHoverType(dt));
        return sb.ToString();
    }

    /// <summary> Formats a generic type parameter and all active explicit, implicit, and lifetime constraints for hover display. </summary>
    private string FormatGenericParameterHover(GenericParameterSymbol gp)
    {
        var ctx = Compilation.Context;
        var bounds = new List<string>();
        var seenHandles = new HashSet<SymbolHandle>();

        foreach (var c in gp.Constraints)
        {
            if (c.IsError || c.IsUnresolved)
                continue;
            if (c.IsResolved && c.Handle is { } ch)
                seenHandles.Add(ch);
            bounds.Add(FormatHoverType(c));
        }

        if (gp.ParameterKind == GenericParameterKind.Type)
        {
            void AddImplicit(IntrinsicTypeKind kind, string prefix = "")
            {
                if (ctx.DiscoveredIntrinsics.TryGet(kind, out var h) && seenHandles.Add(h))
                {
                    if (ctx.GetSymbol(h) is { } sym)
                        bounds.Add(prefix + ResolutionContext.GetQualifiedSymbolName(sym, ctx, includeModule: true));
                }
            }

            if (gp.RequiresSized(ctx))
                AddImplicit(IntrinsicTypeKind.Sized);
            else if (gp.RequiresUnsized(ctx))
                AddImplicit(IntrinsicTypeKind.Sized, "!");
            else
                AddImplicit(IntrinsicTypeKind.Sized, "?");

            if (gp.RequiresManaged(ctx))
                AddImplicit(IntrinsicTypeKind.Managed);
            else if (gp.RequiresUnmanaged(ctx))
                AddImplicit(IntrinsicTypeKind.Managed, "!");
            else
                AddImplicit(IntrinsicTypeKind.Managed, "?");

            if (gp.RequiresStruct(ctx))
                AddImplicit(IntrinsicTypeKind.Struct);
        }

        foreach (var lt in gp.OutlivesLifetimes)
            bounds.Add(lt.ToString());

        string sig = FormatGenericParameterSignature(gp);
        return bounds.Count == 0
            ? $"(type parameter) {sig}"
            : $"(type parameter) {sig} where {gp.Name.Text} : {string.Join(", ", bounds)}";
    }

    /// <summary> Formats space-separated <c>where</c> constraint clauses for all constrained generic parameters. </summary>
    private string FormatWhereClauses(IReadOnlyList<SymbolHandle> genericParameterHandles, Dictionary<SymbolHandle, TypeRef>? typeArgs = null)
    {
        if (genericParameterHandles.Count == 0)
            return string.Empty;

        var clauses = new List<string>();
        foreach (var gpH in genericParameterHandles)
        {
            if (typeArgs is not null && typeArgs.ContainsKey(gpH))
                continue;
            if (Compilation.Context.GetGenericParameterSymbol(gpH) is not { } gp)
                continue;
            string single = FormatWhereClauseForParameter(gp);
            if (!string.IsNullOrEmpty(single))
                clauses.Add(single);
        }
        return clauses.Count > 0 ? " " + string.Join(" ", clauses) : string.Empty;
    }

    /// <summary> Formats the <c>where</c> constraint clause for a single generic parameter, or empty if unconstrained. </summary>
    private string FormatWhereClauseForParameter(GenericParameterSymbol gp)
    {
        var constraints = gp.Constraints
            .Where(c => !c.IsError && !c.IsUnresolved)
            .Select(FormatHoverType)
            .ToList();
        return constraints.Count > 0
            ? $"where {gp.Name.Text} : {string.Join(", ", constraints)}"
            : string.Empty;
    }

    /// <summary> Formats a variable or field declaration with <c>static</c>/<c>mut</c> modifiers, name, and qualified type (<c>name: Type</c>). </summary>
    private string FormatVariableDeclaration(VariableFlags flags, TypeRef type, string name)
    {
        var prefix = new List<string>();
        if (flags.HasFlag(VariableFlags.Static))
            prefix.Add("static");
        if (flags.HasFlag(VariableFlags.Mut) && type.SpecialType is not AliasSemanticType { IsMutable: true })
            prefix.Add("mut");
        string modifiers = prefix.Count > 0 ? string.Join(" ", prefix) + " " : string.Empty;
        return $"{modifiers}{name}: {FormatHoverType(type)}";
    }

    /// <summary> Formats a comma-separated parameter list from the given parameter symbol handles. </summary>
    private string FormatParameterList(IReadOnlyList<SymbolHandle> parameterHandles, Dictionary<SymbolHandle, TypeRef>? typeArgs = null)
    {
        var parts = new List<string>(parameterHandles.Count);
        foreach (var pH in parameterHandles)
        {
            if (Compilation.Context.GetParameterSymbol(pH) is not { } p)
                continue;

            if (!p.IsReceiver &&
                typeArgs is not null &&
                p.Type.Handle is { Kind: SymbolKind.GenericParameter } varGpH &&
                Compilation.Context.GetGenericParameterSymbol(varGpH)?.IsVariadic == true &&
                typeArgs.TryGetValue(varGpH, out var packType) &&
                packType.SpecialType is TupleSemanticType tup)
            {
                if (tup.Elements.Count == 1)
                {
                    parts.Add($"{p.Name.Text}: {FormatHoverType(tup.Elements[0].Type, activeParamVerbosity)}");
                }
                else
                {
                    for (int i = 0; i < tup.Elements.Count; i++)
                        parts.Add($"{p.Name.Text}{i}: {FormatHoverType(tup.Elements[i].Type, activeParamVerbosity)}");
                }
                continue;
            }

            parts.Add(FormatParameterDeclaration(p, includeReceiverType: false, typeArgs: typeArgs));
        }
        return string.Join(", ", parts);
    }

    /// <summary> Formats a single parameter declaration, rendering receiver <c>this</c> variants when applicable. </summary>
    private string FormatParameterDeclaration(ParameterSymbol p, bool includeReceiverType, Dictionary<SymbolHandle, TypeRef>? typeArgs = null)
    {
        if (p.IsReceiver)
        {
            if (includeReceiverType)
                return $"this: {FormatHoverTypeSub(p.Type, typeArgs, activeParamVerbosity)}";

            return p.ReceiverKind switch
            {
                ReceiverKind.Value => "this",
                ReceiverKind.Reference => "this&",
                ReceiverKind.MutReference => "this mut&",
                ReceiverKind.Pointer => "this*",
                ReceiverKind.MutPointer => "this mut*",
                ReceiverKind.Alias => "&this",
                ReceiverKind.MutAlias => "mut &this",
                ReceiverKind.UnsafeAlias => "*this",
                ReceiverKind.MutUnsafeAlias => "mut *this",
                ReceiverKind.ManagedReference => "ref this",
                ReceiverKind.MutManagedReference => "ref mut this",
                _ => "this"
            };
        }

        return $"{p.Name.Text}: {FormatHoverTypeSub(p.Type, typeArgs, activeParamVerbosity)}";
    }

    /// <summary> Returns the fully module-qualified type string for a symbol, or <see langword="null"/> if not typed. </summary>
    private string? GetQualifiedSymbolType(Symbol symbol, Dictionary<SymbolHandle, TypeRef>? typeArgs = null) => symbol switch
    {
        FunctionSymbol f => FormatFunctionFirstClassType(ApplyHoverSub(f.ReturnType, typeArgs), f.Parameters, f.EnclosingScope, isMethod: f.IsMethod && !f.Flags.HasFlag(FunctionFlags.Static), typeArgs),
        TypeSymbol t => t.SynthesizedClosureSignature is { } sig
            ? $"closure({string.Join(", ", sig.ParameterTypes.Select(pt => ApplyHoverSub(pt, typeArgs).ToQualifiedString(Compilation.Context, includeModule: true)))}) -> {ApplyHoverSub(sig.ReturnType, typeArgs).ToQualifiedString(Compilation.Context, includeModule: true)}"
            : ResolutionContext.GetQualifiedSymbolName(t, Compilation.Context, includeModule: true),
        GlobalVariableSymbol g => FormatValueSymbolQualifiedType(ApplyHoverSub(g.Type, typeArgs), g.EnclosingScope),
        LocalVariableSymbol lv => FormatValueSymbolQualifiedType(ApplyHoverSub(lv.Type, typeArgs), lv.EnclosingScope),
        ConstantSymbol c => ApplyHoverSub(c.Type, typeArgs).ToQualifiedString(Compilation.Context, includeModule: true),
        FieldSymbol fld => FormatValueSymbolQualifiedType(ApplyHoverSub(fld.Type, typeArgs), fld.EnclosingScope),
        ParameterSymbol p => FormatValueSymbolQualifiedType(ApplyHoverSub(p.Type, typeArgs), p.EnclosingScope),
        PropertySymbol prop => FormatValueSymbolQualifiedType(ApplyHoverSub(prop.Type, typeArgs), prop.EnclosingScope),
        EnumVariantSymbol ev => ev.ContainingType != default
            ? ResolutionContext.GetQualifiedSymbolName(ev.ContainingType, Compilation.Context, includeModule: true)
            : null,
        _ => null
    };

    /// <summary> Formats a value symbol's type, expanding first-class function or method types when applicable. </summary>
    private string FormatValueSymbolQualifiedType(TypeRef type, Scope scope)
    {
        if (type.SpecialType is FunctionSemanticType fn)
            return FormatFunctionFirstClassType(fn.ReturnType, fn.ParameterTypes, scope, fn.IsMethod);

        return type.ToQualifiedString(Compilation.Context, includeModule: true);
    }

    /// <summary> Formats a callable symbol's signature as a qualified <c>Function&lt;...&gt;</c> or <c>Method&lt;...&gt;</c> type. </summary>
    private string FormatFunctionFirstClassType(TypeRef returnType, IReadOnlyList<SymbolHandle> parameterHandles, Scope scope, bool isMethod, Dictionary<SymbolHandle, TypeRef>? typeArgs = null)
    {
        var paramTypes = new List<TypeRef>(parameterHandles.Count);
        foreach (var pH in parameterHandles)
        {
            if (Compilation.Context.GetParameterSymbol(pH) is not { } p)
                continue;

            if (!p.IsReceiver &&
                typeArgs is not null &&
                p.Type.Handle is { Kind: SymbolKind.GenericParameter } varGpH &&
                Compilation.Context.GetGenericParameterSymbol(varGpH)?.IsVariadic == true &&
                typeArgs.TryGetValue(varGpH, out var packType) &&
                packType.SpecialType is TupleSemanticType tup)
            {
                foreach (var elem in tup.Elements)
                    paramTypes.Add(elem.Type);
                continue;
            }

            paramTypes.Add(ApplyHoverSub(p.Type, typeArgs));
        }

        return FormatFunctionFirstClassType(returnType, paramTypes, scope, isMethod);
    }

    /// <summary> Formats return and parameter types as a qualified <c>Function&lt;...&gt;</c> or <c>Method&lt;...&gt;</c> type. </summary>
    private string FormatFunctionFirstClassType(TypeRef returnType, IReadOnlyList<TypeRef> parameterTypes, Scope scope, bool isMethod)
    {
        var ctx = Compilation.Context;
        string intrinsicName = isMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function;
        string fnTypeName = (ctx.DiscoveredIntrinsics.TryGet(intrinsicName, out var fnH))
            ? ResolutionContext.GetQualifiedSymbolName(fnH, ctx, includeModule: true)
            : intrinsicName;

        var args = new List<string>(1 + parameterTypes.Count)
        {
            returnType.ToQualifiedString(ctx, includeModule: true)
        };
        foreach (var paramType in parameterTypes)
            args.Add(paramType.ToQualifiedString(ctx, includeModule: true));

        return $"{fnTypeName}<{string.Join(", ", args)}>";
    }

    /// <summary> Extracts leading comment trivia from <paramref name="symbol"/>'s declaration syntax as documentation text. </summary>
    /// <summary> Extracts leading documentation comments for the declaration syntax of <paramref name="symbol"/>. </summary>
    private string? GetSymbolDocumentation(Symbol symbol) =>
        GetSyntaxDocumentation(GetSymbolDeclarationSyntax(symbol));

    /// <summary> Extracts leading single-line or multi-line comments from the first token of <paramref name="syntax"/> or preceding token trailing trivia. </summary>
    private string? GetSyntaxDocumentation(SyntaxNode? syntax)
    {
        if (syntax == null)
            return null;

        var token = SyntaxSpan.GetFirstToken(syntax);
        if (token is null)
            return null;

        var source = syntax.GetSource() ?? token.Source;
        if (source is null)
            return null;

        var docLines = new List<string>();
        if (token.HasLeadingTrivia)
        {
            foreach (var tr in token.GetLeadingTriviaSpan())
            {
                if (tr.Kind is SyntaxTriviaKind.SingleLineComment or SyntaxTriviaKind.MultiLineComment)
                    docLines.Add(source.ToString(tr.Span).TrimStart('/', '*', ' '));
            }
        }

        // Lexer attaches inter-token whitespace, newlines, and comments to the previous token's TrailingTrivia.
        if (docLines.Count == 0 && TryFindPreviousToken(source, token, out var prevToken) &&
            prevToken is { HasTrailingTrivia: true })
        {
            var trailing = prevToken.GetTrailingTriviaSpan();
            int startIdx = 0;
            while (startIdx < trailing.Length && trailing[startIdx].Kind != SyntaxTriviaKind.EndOfLine)
                startIdx++;

            for (int i = startIdx + 1; i < trailing.Length; i++)
            {
                var tr = trailing[i];
                if (tr.Kind is SyntaxTriviaKind.SingleLineComment or SyntaxTriviaKind.MultiLineComment)
                    docLines.Add(source.ToString(tr.Span).TrimStart('/', '*', ' '));
            }
        }

        return docLines.Count > 0 ? string.Join(Environment.NewLine, docLines) : null;
    }

    /// <summary> Locates the token immediately preceding <paramref name="token"/> within its originating syntax tree. </summary>
    private bool TryFindPreviousToken(SourceText source, Token token, out Token? prevToken)
    {
        prevToken = null;
        TokenStream? maybeTokens = ReferenceEquals(source, SyntaxTree.SourceText)
            ? SyntaxTree.Tokens
            : Compilation.SyntaxTrees.FirstOrDefault(t => ReferenceEquals(t.SourceText, source))?.Tokens;

        if (maybeTokens is not { } tokens || tokens.Count == 0)
            return false;

        int targetStart = token.Span.Start;
        int lo = 0, hi = tokens.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            int cmp = tokens[mid].Span.Start.CompareTo(targetStart);
            if (cmp < 0)
            {
                lo = mid + 1;
            }
            else if (cmp > 0)
            {
                hi = mid - 1;
            }
            else
            {
                if (mid > 0)
                {
                    prevToken = tokens[mid - 1];
                    return true;
                }
                return false;
            }
        }

        return false;
    }

    /// <summary> Extracts exact source text for a syntax node (e.g. type annotation) instead of its CLR class name. </summary>
    private string? FormatSyntaxText(SyntaxNode? node)
    {
        if (node is null)
            return null;
        if (node.GetSpan() is { } span && span.Length > 0)
        {
            var src = node.GetSource() ?? SyntaxTree.SourceText;
            if (span.Start >= 0 && span.End <= src.Length)
                return src.ToString(span).Trim();
        }
        return null;
    }

    /// <summary> Extracts a plain dot-joined text representation from a <see cref="NamedSyntax"/> node. </summary>
    private static string GetNameText(NamedSyntax? name) => name switch
    {
        SimpleName s => s.Name.Value,
        GenericName g => g.Name.Value,
        QualifiedName q => string.Join(".", q.Parts.Select(GetNameText)),
        _ => name?.ToString() ?? string.Empty
    };

    /// <summary>
    /// Creates a document symbol only when it has a non-empty name (or falls back for containers with valid children)
    /// and clamps selection spans inside the enclosing range for LSP compliance during incomplete edits.
    /// </summary>
    private DocumentSymbolInfo? TryCreateDocumentSymbol(
        string? name,
        string kind,
        TextSpan span,
        TextSpan selectionSpan,
        string? detail = null,
        List<DocumentSymbolInfo>? children = null)
    {
        bool hasChildren = children is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(name))
        {
            if (!hasChildren)
                return null;
            name = "<unnamed>";
        }

        if (selectionSpan.Start < span.Start || selectionSpan.End > span.End)
            selectionSpan = span;

        return new DocumentSymbolInfo(
            name,
            kind,
            TextSpanInfo.FromSpan(span, SyntaxTree.SourceText),
            TextSpanInfo.FromSpan(selectionSpan, SyntaxTree.SourceText),
            detail,
            hasChildren ? children : null);
    }

    /// <summary> Creates a <see cref="DocumentSymbolInfo"/> via <see cref="TryCreateDocumentSymbol"/> and appends it to <paramref name="results"/>. </summary>
    private void AddDocumentSymbol(
        List<DocumentSymbolInfo> results,
        string? name,
        string kind,
        TextSpan span,
        TextSpan selectionSpan,
        string? detail = null,
        List<DocumentSymbolInfo>? children = null)
    {
        if (TryCreateDocumentSymbol(name, kind, span, selectionSpan, detail, children) is { } sym)
            results.Add(sym);
    }

    /// <summary> Walks top-level syntax members owned by this file and extracts hierarchical outline document symbols. </summary>
    private void ExtractDocumentSymbols(IEnumerable<TopLevel> members, List<DocumentSymbolInfo> results)
    {
        foreach (var member in members)
        {
            if (member.GetSource() is { } memSrc && !ReferenceEquals(memSrc, SyntaxTree.SourceText))
                continue;

            switch (member)
            {
                case NamespaceDeclaration nsDecl:
                    {
                        var span = nsDecl.GetSpan() ?? default;
                        var nameSpan = nsDecl.Name.GetSpan() ?? span;
                        var children = new List<DocumentSymbolInfo>();
                        if (nsDecl.Body is NamespaceBlockBody nsBlock)
                            ExtractDocumentSymbols(nsBlock.Members, children);
                        AddDocumentSymbol(results, GetNameText(nsDecl.Name), "namespace", span, nameSpan, null, children);
                        break;
                    }
                case TopLevelTypeDeclaration topType:
                    {
                        if (BuildTypeDocumentSymbol(topType.Type) is { } typeSym)
                            results.Add(typeSym);
                        break;
                    }
                case TopLevelFunctionDeclaration topFn:
                    {
                        var fn = topFn.Function;
                        var span = fn.GetSpan() ?? default;
                        var nameSpan = fn.Signature.Identifier.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(fn.Signature.Identifier), "function", span, nameSpan, FormatSyntaxText(fn.Signature.ReturnType));
                        break;
                    }
                case TopLevelPropertyDeclaration topProp:
                    {
                        var pd = topProp.Property;
                        var span = pd.GetSpan() ?? default;
                        var nameSpan = pd.Identifier.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(pd.Identifier), "property", span, nameSpan, FormatSyntaxText(pd.Type));
                        break;
                    }
                case TopLevelVariableDeclaration topVar:
                    {
                        var varDecl = topVar.Declaration;
                        var span = varDecl.GetSpan() ?? default;
                        var nameSpan = varDecl.Declarator.Identifier.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(varDecl.Declarator.Identifier), "variable", span, nameSpan, FormatSyntaxText(varDecl.Type));
                        break;
                    }
                case TopLevelConstantDeclaration topConst:
                    {
                        var cd = topConst.Declaration;
                        var span = cd.GetSpan() ?? default;
                        var nameSpan = cd.Identifier.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(cd.Identifier), "constant", span, nameSpan, FormatSyntaxText(cd.Type));
                        break;
                    }
                case TopLevelMacroDeclaration topMacro:
                    AddMacroDocumentSymbol(results, topMacro.Macro);
                    break;
                case TopLevelProcMacroDeclaration topProcMacro:
                    AddProcMacroDocumentSymbol(results, topProcMacro.ProcMacro);
                    break;
                case TopLevelAliasDeclaration topAlias:
                    {
                        var ad = topAlias.Alias;
                        var span = ad.GetSpan() ?? default;
                        var nameSpan = ad.Name.GetSpan() ?? span;
                        AddDocumentSymbol(results, GetNameText(ad.Name), "type", span, nameSpan, FormatSyntaxText(ad.Target));
                        break;
                    }
                case TopLevelExtensionDeclaration topExt:
                    {
                        var ed = topExt.Extension;
                        var span = ed.GetSpan() ?? default;
                        var nameSpan = ed.TargetType.GetSpan() ?? span;
                        var children = new List<DocumentSymbolInfo>();
                        ExtractTypeBodyMembers(ed.Body, children);
                        var targetText = FormatSyntaxText(ed.TargetType) ?? string.Empty;
                        var extName = string.IsNullOrWhiteSpace(targetText) ? string.Empty : $"extension {targetText}";
                        AddDocumentSymbol(results, extName, "struct", span, nameSpan, null, children);
                        break;
                    }
            }
        }
    }

    /// <summary> Builds a <see cref="DocumentSymbolInfo"/> for a <see cref="TypeDeclaration"/> and its body members. </summary>
    private DocumentSymbolInfo? BuildTypeDocumentSymbol(TypeDeclaration td)
    {
        var span = td.GetSpan() ?? default;
        var nameSpan = td.Name.GetSpan() ?? span;
        var children = new List<DocumentSymbolInfo>();
        ExtractTypeBodyMembers(td.Body, children);

        return TryCreateDocumentSymbol(
            GetNameText(td.Name),
            td.Kind.ToString().ToLowerInvariant(),
            span,
            nameSpan,
            null,
            children);
    }

    /// <summary> Extracts document symbols for enum variants and nested type body members. </summary>
    private void ExtractTypeBodyMembers(TypeBody body, List<DocumentSymbolInfo> children)
    {
        if (body is TypeEnumBody enumBody)
        {
            foreach (var variant in enumBody.Variants)
            {
                var vSpan = variant.GetSpan() ?? default;
                var vNameSpan = variant.Name.GetSpan() ?? vSpan;
                AddDocumentSymbol(children, GetNameText(variant.Name), "enumMember", vSpan, vNameSpan);
            }
            ExtractMemberListSymbols(enumBody.Members, children);
        }
        else if (body is TypeUnionBody unionBody)
        {
            foreach (var variant in unionBody.Variants)
            {
                var vSpan = variant.GetSpan() ?? default;
                AddDocumentSymbol(children, variant.Name.Value, "enumMember", vSpan, variant.Name.Span, FormatSyntaxText(variant.Type));
            }
            ExtractMemberListSymbols(unionBody.Members, children);
        }
        else if (body is TypeBlockBody block)
        {
            ExtractMemberListSymbols(block.Members, children);
        }
    }

    /// <summary> Extracts document symbols for methods, fields, properties, constants, and nested types in a type body. </summary>
    private void ExtractMemberListSymbols(IEnumerable<Member> members, List<DocumentSymbolInfo> children)
    {
        foreach (var m in members)
        {
            switch (m)
            {
                case MemberTypeDeclaration memType:
                    if (BuildTypeDocumentSymbol(memType.Type) is { } nestedSym)
                        children.Add(nestedSym);
                    break;
                case MemberFunctionDeclaration memFn:
                    {
                        var fn = memFn.Function;
                        var mSpan = fn.GetSpan() ?? default;
                        var mNameSpan = fn.Signature.Identifier.GetSpan() ?? mSpan;
                        AddDocumentSymbol(children, GetNameText(fn.Signature.Identifier), "method", mSpan, mNameSpan, FormatSyntaxText(fn.Signature.ReturnType));
                        break;
                    }
                case MemberFieldDeclaration memFld:
                    {
                        var fld = memFld.Declaration;
                        var fSpan = fld.GetSpan() ?? default;
                        var fNameSpan = fld.Declarator.Identifier.GetSpan() ?? fSpan;
                        AddDocumentSymbol(children, GetNameText(fld.Declarator.Identifier), "field", fSpan, fNameSpan, FormatSyntaxText(fld.Type));
                        break;
                    }
                case MemberPropertyDeclaration memProp:
                    {
                        var pSpan = memProp.GetSpan() ?? default;
                        var pNameSpan = memProp.Identifier.GetSpan() ?? pSpan;
                        AddDocumentSymbol(children, GetNameText(memProp.Identifier), "property", pSpan, pNameSpan, FormatSyntaxText(memProp.Type));
                        break;
                    }
                case MemberConstantDeclaration memConst:
                    {
                        var cd = memConst.Declaration;
                        var cSpan = cd.GetSpan() ?? default;
                        var cNameSpan = cd.Identifier.GetSpan() ?? cSpan;
                        AddDocumentSymbol(children, GetNameText(cd.Identifier), "constant", cSpan, cNameSpan, FormatSyntaxText(cd.Type));
                        break;
                    }
                case MemberMacroDeclaration memMacro:
                    AddMacroDocumentSymbol(children, memMacro.Macro);
                    break;
                case MemberProcMacroDeclaration memProcMacro:
                    AddProcMacroDocumentSymbol(children, memProcMacro.ProcMacro);
                    break;
            }
        }
    }

    /// <summary> Adds a declarative macro outline symbol into <paramref name="target"/>. </summary>
    private void AddMacroDocumentSymbol(List<DocumentSymbolInfo> target, MacroDeclaration md)
    {
        var span = md.GetSpan() ?? default;
        var nameSpan = md.Name.GetSpan() ?? span;
        var macroName = string.IsNullOrWhiteSpace(md.Name.Value) ? string.Empty : "$" + md.Name.Value;
        AddDocumentSymbol(target, macroName, "macro", span, nameSpan);
    }

    /// <summary> Adds a procedural macro outline symbol into <paramref name="target"/>. </summary>
    private void AddProcMacroDocumentSymbol(List<DocumentSymbolInfo> target, ProcMacroDeclaration pm)
    {
        var span = pm.GetSpan() ?? default;
        var nameSpan = pm.Name.GetSpan() ?? span;
        var pmName = pm.DollarToken is not null && !string.IsNullOrWhiteSpace(pm.Name.Value) ? "$" + pm.Name.Value : pm.Name.Value;
        AddDocumentSymbol(target, pmName, "macro", span, nameSpan);
    }

    /// <summary> Returns whether <paramref name="c"/> is a valid identifier character (letter, digit, or underscore). </summary>
    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary> Converts a zero-based character offset in <see cref="SyntaxTree"/> into a 1-based line and column. </summary>
    private (int Line, int Column) GetLineCol(int offset)
    {
        var text = SyntaxTree.SourceText;
        int clamped = Math.Clamp(offset, 0, text.Length);
        int line = text.GetLineIndex(clamped) + 1;
        int col = clamped - text.Lines[line - 1].Start + 1;
        return (line, col);
    }

    /// <summary>
    /// Resolves the lexical scope, enclosing type/extension, type-position flag, and staticness at the cursor position.
    /// </summary>
    private (Scope Scope, SymbolHandle? CurrentType, ExtensionSymbol? CurrentExtension, bool InTypePosition, bool IsStaticContext)
        ResolveCursorContext(int line, int column, int offset)
    {
        var context = Compilation.Context;
        var fileScope = context.GetSyntaxScope(SyntaxTree.Root, context.GlobalScope);
        Scope scope = fileScope;
        SymbolHandle enclosingSym = default;
        bool inTypePos = false;
        bool isStatic = true;

        var hit = FindNodeAndAncestorsAt(line, column);
        if (hit is not null)
        {
            var chain = new List<SyntaxNode>(hit.Value.Ancestors.Count + 1);
            chain.AddRange(hit.Value.Ancestors);
            chain.Add(hit.Value.Node);

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                var node = chain[i];
                if (ReferenceEquals(scope, fileScope))
                {
                    scope = context.GetSyntaxScope(node, scope);
                    if (ReferenceEquals(scope, fileScope) && node is FunctionDeclaration fd)
                        scope = context.GetSyntaxScope(fd.Body, scope);
                }

                if (enclosingSym == default && FindDeclaredSymbol(node) is { } declSym)
                {
                    if (declSym is FunctionSymbol or PropertySymbol or TypeSymbol or ExtensionSymbol)
                    {
                        enclosingSym = FindSymbolHandle(declSym);
                        isStatic = declSym switch
                        {
                            FunctionSymbol m when m.IsMethod => m.Flags.HasFlag(FunctionFlags.Static),
                            PropertySymbol p => p.Flags.HasFlag(FunctionFlags.Static),
                            _ => true
                        };
                    }
                }

                if (node is ArrayTypeModifier arrMod &&
                    offset >= arrMod.LeftBracket.Span.End &&
                    (arrMod.RightBracket.Kind == TokenKind.MissingToken || offset <= arrMod.RightBracket.Span.Start))
                {
                    inTypePos = false;
                    break;
                }

                if (node is TypeSyntax or TypeConstraint && !IsSpeculativeStatementStartType(node, chain, i))
                    inTypePos = true;
            }
        }

        // Also check lexical tokens immediately preceding cursor for incomplete declarations/type positions (e.g. 'Int32 ' -> identifier, '-> ' or ': ' -> type)
        if (!inTypePos && offset > 0)
            inTypePos = LooksLikeTypeAnnotationPosition(offset);

        VisibilityAnalysisPass.ResolveEnclosingContext(context, enclosingSym, out var curType, out var curExt);
        return (scope, curType, curExt, inTypePos, isStatic);
    }

    /// <summary>
    /// Checks whether a <see cref="TypeSyntax"/> node is actually an incomplete statement-start variable declaration
    /// parsed speculatively while typing an expression.
    /// </summary>
    private bool IsSpeculativeStatementStartType(SyntaxNode node, IReadOnlyList<SyntaxNode> chain, int nodeIndex)
    {
        if (node is not TypeSyntax)
            return false;

        for (int j = nodeIndex - 1; j >= 0; j--)
        {
            if (chain[j] is LocalVariableDeclarationStatement localDecl)
                return IsSpeculativeUnclosedVarDecl(localDecl.Declaration, localDecl.Semicolon);

            if (chain[j] is TopLevelVariableDeclaration topVar)
                return IsSpeculativeUnclosedVarDecl(topVar.Declaration, topVar.Semicolon);

            if (chain[j] is FunctionDeclaration or TypeDeclaration or Parameter)
                return false;
        }

        return false;
    }

    /// <summary> Returns whether a <see cref="VariableDeclaration"/> lacks modifiers and is missing a semicolon or split across lines. </summary>
    private bool IsSpeculativeUnclosedVarDecl(VariableDeclaration vd, Token semicolon)
    {
        if (vd.Modifiers.Count > 0)
            return false;
        if (semicolon.Kind == TokenKind.MissingToken)
            return true;
        if (vd.Type?.GetSpan() is { } tSpan && vd.Declarator.GetSpan() is { } dSpan)
        {
            var src = SyntaxTree.SourceText;
            return src.GetLineIndex(Math.Clamp(tSpan.End, 0, src.Length)) < src.GetLineIndex(Math.Clamp(dSpan.Start, 0, src.Length));
        }
        return false;
    }

    /// <summary> Checks whether text preceding <paramref name="offset"/> ends at a type annotation separator (<c>-&gt;</c> or <c>:</c>). </summary>
    private bool LooksLikeTypeAnnotationPosition(int offset)
    {
        var text = SyntaxTree.SourceText;
        int pos = offset - 1;
        while (pos >= 0 && IsIdentifierByte(text[pos]))
            pos--;
        while (pos >= 0 && (text[pos] == ' ' || text[pos] == '\t'))
            pos--;
        if (pos >= 1 && text[pos] == '>' && text[pos - 1] == '-')
            return IsReturnArrowAtOffset(pos - 1);
        if (pos >= 0 && text[pos] == ':' && (pos == 0 || text[pos - 1] != ':'))
            return IsColonTypeAnnotationAtOffset(pos);
        return false;
    }

    /// <summary> Verifies that a <c>:</c> token at <paramref name="colonOffset"/> introduces a trailing type annotation. </summary>
    private bool IsColonTypeAnnotationAtOffset(int colonOffset)
    {
        var (ln, col) = GetLineCol(colonOffset + 1);
        var hit = FindNodeAndAncestorsAt(ln, col);
        if (hit is null)
            return false;

        foreach (var node in hit.Value.Ancestors.Prepend(hit.Value.Node))
        {
            if (node is VariableDeclaration or ConstantDeclaration or MemberPropertyDeclaration or UnionVariantDeclaration or ParameterVariableDeclarator or LambdaParameterSyntax or TupleTypeElement or CatchClause or TypePattern)
                return true;
        }
        return false;
    }

    /// <summary> Verifies that a <c>-&gt;</c> token at <paramref name="arrowStartOffset"/> belongs to a function signature or function type. </summary>
    private bool IsReturnArrowAtOffset(int arrowStartOffset)
    {
        var (ln, col) = GetLineCol(arrowStartOffset + 1);
        var hit = FindNodeAndAncestorsAt(ln, col);
        if (hit is null)
            return false;

        foreach (var node in hit.Value.Ancestors.Prepend(hit.Value.Node))
        {
            if (node is FunctionSignature sig && sig.ArrowToken is { } arr &&
                arr.Span.Start <= arrowStartOffset && arrowStartOffset < arr.Span.End)
                return true;
            if (node is FunctionTypeSyntax fts && fts.ArrowToken is { } ftArr &&
                ftArr.Span.Start <= arrowStartOffset && arrowStartOffset < ftArr.Span.End)
                return true;
        }
        return false;
    }

    /// <summary> Adds global-namespace completions for the module or extern qualifier preceding <c>::</c> at <paramref name="colonColonStart"/>. </summary>
    private void AddScopeResolutionCompletions(
        int colonColonStart,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        string? qualifier = ReadIdentifierBefore(colonColonStart);
        if (string.IsNullOrEmpty(qualifier))
            return;

        var context = Compilation.Context;
        foreach (var mod in ResolveCompletionModuleTargets(context, qualifier))
            AddNamespaceCompletions(mod, mod.GlobalNamespace, currentType, currentExtension, typesOnly: false, results, seen);
    }

    /// <summary> Reads the identifier token immediately preceding <paramref name="offset"/>, skipping horizontal whitespace. </summary>
    private string? ReadIdentifierBefore(int offset)
    {
        var text = SyntaxTree.SourceText;
        int end = offset;
        while (end > 0 && (text[end - 1] == ' ' || text[end - 1] == '\t'))
            end--;
        int start = end;
        while (start > 0 && IsIdentifierByte(text[start - 1]))
            start--;
        return start < end ? text.ToString(new TextSpan(start, end - start)) : null;
    }

    /// <summary> Resolves a qualified namespace path preceding a dot at <paramref name="dotOffset"/> across all matching modules and populates completions. </summary>
    private bool TryAddNamespaceCompletionsBefore(
        int dotOffset,
        Scope scope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        bool typesOnly,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var chain = ReadQualifiedIdentifierChainBefore(dotOffset, out string? modQualifier);
        if (chain.Count == 0)
            return false;

        var context = Compilation.Context;
        if (modQualifier is not null)
        {
            bool matched = false;
            foreach (var mod in ResolveCompletionModuleTargets(context, modQualifier))
            {
                if (WalkNamespaceNode(mod.GlobalNamespace, chain) is { } found &&
                    ResolutionContext.HasOwnedSymbolsInSubtree(found, mod.ProjectId))
                {
                    AddNamespaceCompletions(mod, found, currentType, currentExtension, typesOnly, results, seen);
                    matched = true;
                }
            }
            return matched;
        }

        bool foundAny = false;
        foreach (var mod in GetAllSearchModules(context))
        {
            if (WalkNamespaceNode(mod.GlobalNamespace, chain) is { } globalFound &&
                ResolutionContext.HasOwnedSymbolsInSubtree(globalFound, mod.ProjectId))
            {
                AddNamespaceCompletions(mod, globalFound, currentType, currentExtension, typesOnly, results, seen);
                foundAny = true;
            }
        }

        if (!foundAny)
        {
            var searchMods = GetAllSearchModules(context).ToList();
            foreach (var dir in GetActiveSearchNamespaces().Skip(1))
            {
                if (WalkNamespaceNode(dir, chain) is { } subFound)
                {
                    foreach (var mod in searchMods)
                    {
                        if (ResolutionContext.HasOwnedSymbolsInSubtree(subFound, mod.ProjectId))
                        {
                            AddNamespaceCompletions(mod, subFound, currentType, currentExtension, typesOnly, results, seen);
                            foundAny = true;
                        }
                    }
                }
            }
        }

        return foundAny;
    }

    /// <summary> Walks down a <see cref="NamespaceTrieNode"/> along the specified segment names. </summary>
    private static NamespaceTrieNode? WalkNamespaceNode(NamespaceTrieNode root, IReadOnlyList<string> parts)
    {
        var cur = root;
        foreach (var part in parts)
        {
            if (!cur.Next.TryGetValue(new SymbolPart(part), out var next))
                return null;
            cur = next;
        }
        return cur;
    }

    /// <summary>
    /// Scans backward from <paramref name="opOffset"/> to read a chain of <c>.</c> and <c>-&gt;</c> member segments
    /// and any leading <c>::</c> module qualifier.
    /// </summary>
    private List<(string Name, bool FollowsArrow)> ReadMemberAccessChainBefore(int opOffset, out string? moduleQualifier)
    {
        moduleQualifier = null;
        var text = SyntaxTree.SourceText;
        var parts = new List<(string Name, bool FollowsArrow)>();
        int pos = opOffset;

        while (true)
        {
            while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                pos--;
            if (pos > 0 && text[pos - 1] == ')')
            {
                int parenDepth = 1;
                pos--;
                while (pos > 0 && parenDepth > 0)
                {
                    pos--;
                    if (text[pos] == ')') parenDepth++;
                    else if (text[pos] == '(') parenDepth--;
                }
                while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                    pos--;
            }
            if (pos > 0 && text[pos - 1] == '>')
            {
                int depth = 1;
                pos--;
                while (pos > 0 && depth > 0)
                {
                    pos--;
                    if (text[pos] == '>') depth++;
                    else if (text[pos] == '<') depth--;
                }
                while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                    pos--;
            }
            int end = pos;
            while (pos > 0 && IsIdentifierByte(text[pos - 1]))
                pos--;
            if (pos == end)
                break;

            string ident = text.ToString(new TextSpan(pos, end - pos));
            int sepEnd = pos;
            while (sepEnd > 0 && (text[sepEnd - 1] == ' ' || text[sepEnd - 1] == '\t'))
                sepEnd--;
            if (sepEnd >= 2 && text[sepEnd - 1] == ':' && text[sepEnd - 2] == ':')
            {
                parts.Add((ident, false));
                moduleQualifier = ReadIdentifierBefore(sepEnd - 2);
                break;
            }
            if (sepEnd >= 2 && text[sepEnd - 1] == '>' && text[sepEnd - 2] == '-')
            {
                parts.Add((ident, true));
                pos = sepEnd - 2;
                continue;
            }
            if (sepEnd >= 1 && text[sepEnd - 1] == '.')
            {
                parts.Add((ident, false));
                pos = sepEnd - 1;
                continue;
            }

            parts.Add((ident, false));
            break;
        }

        parts.Reverse();
        return parts;
    }

    /// <summary> Reads a dot-separated identifier chain preceding <paramref name="dotOffset"/> along with an optional module qualifier. </summary>
    private List<string> ReadQualifiedIdentifierChainBefore(int dotOffset, out string? moduleQualifier)
    {
        var chain = ReadMemberAccessChainBefore(dotOffset, out moduleQualifier);
        return chain.Select(c => c.Name).ToList();
    }

    /// <summary>
    /// Resolves the receiver type, staticness, and explicit trait flag preceding a <c>.</c> or <c>-&gt;</c> operator,
    /// using AST bindings first and lexical chain resolution as fallback for incomplete edits.
    /// </summary>
    private bool TryResolveMemberReceiverBefore(
        int opOffset,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out TypeRef receiverType,
        out bool isStaticAccess,
        out bool isExplicitTraitAccess)
    {
        receiverType = TypeRef.Unresolved;
        isStaticAccess = false;
        isExplicitTraitAccess = false;

        int probeOffset = opOffset - 1;
        while (probeOffset >= 0 && (SyntaxTree.SourceText[probeOffset] == ' ' || SyntaxTree.SourceText[probeOffset] == '\t'))
            probeOffset--;
        if (probeOffset < 0)
            return false;

        var (ln, col) = GetLineCol(probeOffset);
        var hit = FindNodeAndAncestorsAt(ln, col);
        if (hit is not null)
        {
            Expression? receiver = null;
            var mae = hit.Value.Ancestors.Prepend(hit.Value.Node)
                .OfType<MemberAccessExpression>()
                .FirstOrDefault(m => m.Dot.Span.Start == opOffset);
            if (mae is not null)
                receiver = mae.Expression;
            else
                receiver = hit.Value.Ancestors.Prepend(hit.Value.Node).OfType<Expression>()
                    .FirstOrDefault(e => e.GetSpan() is { } sp && sp.End <= opOffset);

            if (receiver is TypeAsExpression typeAs &&
                ExpressionTypes.TryGetValue(typeAs, out var ifaceType))
            {
                receiverType = ifaceType;
                isStaticAccess = false;
                isExplicitTraitAccess = true;
                return true;
            }

            if (receiver is TypeExpression typeExpr &&
                ExpressionTypes.TryGetValue(typeExpr, out var explicitType))
            {
                receiverType = explicitType;
                isStaticAccess = true;
                return true;
            }

            if (receiver is not null)
            {
                if (NodeSymbols.TryGetValue(receiver, out var symH) &&
                    Compilation.Context.GetSymbol(symH) is TypeSymbol or AliasSymbol)
                {
                    receiverType = ExpressionTypes.TryGetValue(receiver, out var staticTyped) && !staticTyped.IsUnresolved && !staticTyped.IsError
                        ? staticTyped
                        : TypeRef.Resolved(symH);
                    isStaticAccess = true;
                    return true;
                }

                if (ExpressionTypes.TryGetValue(receiver, out var exprType) &&
                    !exprType.IsUnresolved && !exprType.IsError && !exprType.IsInferred && !exprType.IsLiteral)
                {
                    receiverType = exprType;
                    isStaticAccess = receiver is NamedExpression ne && ne.Identifier.MatchingKind is not MatchingKeywordKind.This &&
                        exprType.Handle is { } eh && Compilation.Context.GetTypeSymbol(eh)?.Name.Text == ne.Identifier.Value;
                    return true;
                }

                if (receiver is LiteralExpression litExpr &&
                    TryResolveLiteralCompletionReceiverType(
                        litExpr.Literal.Kind is TokenKind.Float ? CompileTimeLiteralKind.Float
                            : litExpr.Literal.Kind is TokenKind.String ? CompileTimeLiteralKind.Str
                            : litExpr.Literal.Kind is TokenKind.Char ? CompileTimeLiteralKind.Char
                            : CompileTimeLiteralKind.Int,
                        opOffset,
                        hit.Value.Ancestors,
                        cursorScope,
                        out var litReceiverType))
                {
                    receiverType = litReceiverType;
                    isStaticAccess = false;
                    return true;
                }
            }
        }

        if (TryLexLiteralKindBefore(probeOffset, out var lexicalLitKind) &&
            TryResolveLiteralCompletionReceiverType(
                lexicalLitKind,
                opOffset,
                hit?.Ancestors,
                cursorScope,
                out var lexLitReceiverType))
        {
            receiverType = lexLitReceiverType;
            isStaticAccess = false;
            return true;
        }

        // Lexical fallback when AST did not bind incomplete member access (e.g. 'Int32.', 'list.', or 'map.entries.')
        var memberChain = ReadMemberAccessChainBefore(opOffset, out string? modQualifier);
        if (memberChain.Count == 0)
            return false;

        if (!memberChain.Any(c => c.FollowsArrow) &&
            TryResolveTypeByChain(memberChain.Select(c => c.Name).ToList(), modQualifier, cursorScope, currentType, currentExtension, out var resolvedStaticType))
        {
            // Prefer local value/variable binding if root is a local/parameter in single-hop or instance chain
            if (modQualifier is not null || !TryResolveRootValueReceiver(memberChain[0].Name, cursorScope, currentType, currentExtension, out _, out _, out _))
            {
                receiverType = resolvedStaticType;
                isStaticAccess = true;
                return true;
            }
        }

        if (modQualifier is null && TryResolveValueMemberChain(memberChain, cursorScope, currentType, currentExtension, out _, out receiverType, out isStaticAccess))
            return true;

        return false;
    }

    /// <summary>
    /// Attempts to resolve a value member symbol when a qualified expression was speculatively parsed as an unresolved variable type.
    /// </summary>
    private Symbol? TryResolveSpeculativeTypeMemberSymbol(SyntaxNode node, IReadOnlyList<SyntaxNode> ancestors)
    {
        SimpleType? targetSimple = node as SimpleType;
        if (targetSimple is null && node is Token && ancestors.Count > 0 && ancestors[^1] is SimpleType parentSimple)
            targetSimple = parentSimple;
        if (targetSimple is null)
            return null;

        int simpleIdx = ancestors.Count;
        for (int k = ancestors.Count - 1; k >= 0; k--)
        {
            if (ReferenceEquals(ancestors[k], targetSimple))
            {
                simpleIdx = k;
                break;
            }
        }

        bool inUnresolvedVarDeclType = false;
        var qualifiedChain = new List<(string Name, bool FollowsArrow)>();
        TypeSyntax prevNode = targetSimple;

        for (int i = simpleIdx - 1; i >= 0; i--)
        {
            var anc = ancestors[i];
            if (anc is QualifiedType qt)
            {
                if (ReferenceEquals(qt.Right, prevNode))
                {
                    CollectQualifiedLeftParts(qt.Left, qualifiedChain);
                    prevNode = qt;
                    continue;
                }
                if (ReferenceEquals(qt.Left, prevNode))
                {
                    prevNode = qt;
                    continue;
                }
            }

            if (anc is VariableDeclaration vd && ReferenceEquals(vd.Type, prevNode))
            {
                if (i - 1 >= 0 && ancestors[i - 1] is LocalVariableDeclarationStatement or TopLevelVariableDeclaration)
                {
                    inUnresolvedVarDeclType = !NodeSymbols.ContainsKey(prevNode) &&
                        !NodeSymbols.ContainsKey(targetSimple);
                }
            }
            break;
        }

        if (!inUnresolvedVarDeclType)
            return null;

        qualifiedChain.Add((targetSimple.Name.Value, false));

        var context = Compilation.Context;
        Scope scope = context.GetSyntaxScope(SyntaxTree.Root, context.GlobalScope);
        var rootScope = scope;
        SymbolHandle enclosingSym = default;
        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            var anc = ancestors[i];
            if (ReferenceEquals(scope, rootScope))
                scope = context.GetSyntaxScope(anc, scope);
            if (enclosingSym == default && FindDeclaredSymbol(anc) is { } decl &&
                decl is FunctionSymbol or PropertySymbol or TypeSymbol or ExtensionSymbol)
            {
                enclosingSym = FindSymbolHandle(decl);
            }
        }

        VisibilityAnalysisPass.ResolveEnclosingContext(context, enclosingSym, out var curType, out var curExt);
        return TryResolveValueMemberChain(qualifiedChain, scope, curType, curExt, out var resolvedSym, out _, out _)
            ? resolvedSym
            : null;
    }

    /// <summary> Collects simple name segments from the left-hand side of a <see cref="QualifiedType"/> tree. </summary>
    private static void CollectQualifiedLeftParts(TypeSyntax left, List<(string Name, bool FollowsArrow)> parts)
    {
        if (left is QualifiedType qt)
        {
            CollectQualifiedLeftParts(qt.Left, parts);
            CollectQualifiedLeftParts(qt.Right, parts);
        }
        else if (left is SimpleType st)
        {
            parts.Add((st.Name.Value, false));
        }
    }

    /// <summary> Resolves a chain of value/member accesses starting from a lexical root identifier. </summary>
    private bool TryResolveValueMemberChain(
        IReadOnlyList<(string Name, bool FollowsArrow)> memberChain,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out Symbol? lastSymbol,
        out TypeRef receiverType,
        out bool isStaticAccess)
    {
        lastSymbol = null;
        receiverType = TypeRef.Unresolved;
        isStaticAccess = false;

        if (memberChain.Count == 0 ||
            !TryResolveRootValueReceiver(memberChain[0].Name, cursorScope, currentType, currentExtension, out lastSymbol, out var curType, out bool curStatic))
        {
            return false;
        }

        for (int i = 1; i < memberChain.Count; i++)
        {
            var (segName, followsArrow) = memberChain[i];
            if (followsArrow)
            {
                if (!ExpressionResolutionPass.TryResolveIndirectTargetType(Compilation.Context, curType, out curType))
                    return false;
                curStatic = false;
            }

            if (!TryResolveMemberTypeOn(curType, curStatic, segName, currentType, currentExtension, out lastSymbol, out var nextType, out bool nextStatic))
                return false;

            curType = nextType;
            curStatic = nextStatic;
        }

        receiverType = curType;
        isStaticAccess = curStatic;
        return true;
    }

    /// <summary> Resolves the root identifier of a value member chain from <c>this</c>, enclosing scopes, or current type members. </summary>
    private bool TryResolveRootValueReceiver(
        string ident,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out Symbol? rootSymbol,
        out TypeRef receiverType,
        out bool isStaticAccess)
    {
        rootSymbol = null;
        receiverType = TypeRef.Unresolved;
        isStaticAccess = false;

        if (ident == "this" && currentType is { } ct)
        {
            rootSymbol = Compilation.Context.GetSymbol(ct);
            receiverType = TypeRef.Resolved(ct);
            return true;
        }

        var part = new SymbolPart(ident);
        for (Scope? s = cursorScope; s is not null; s = s.Parent)
        {
            foreach (var (_, sym) in s.GetLocalSymbols(part))
            {
                if (sym is TypeSymbol or AliasSymbol)
                    continue;
                if (TryGetSymbolValueType(sym, out var valType))
                {
                    rootSymbol = sym;
                    receiverType = valType;
                    return true;
                }
            }
        }

        if (currentType is { } enclosingTypeH &&
            Compilation.Context.GetSymbol(enclosingTypeH) is { } ownerSym)
        {
            var ownerScope = ownerSym.EnclosingScope.GetChildScope(enclosingTypeH) ?? ownerSym.EnclosingScope;
            foreach (var (_, memSym) in ownerScope.GetLocalSymbols(part))
            {
                if (VisibilityAnalysisPass.IsSymbolAccessibleFrom(Compilation.Context, memSym, currentType, currentExtension) &&
                    TryGetSymbolValueType(memSym, out var memType))
                {
                    rootSymbol = memSym;
                    receiverType = memType;
                    isStaticAccess = memSym is FieldSymbol fld ? fld.Flags.HasFlag(VariableFlags.Static)
                        : memSym is PropertySymbol prop && prop.Flags.HasFlag(FunctionFlags.Static);
                    return true;
                }
            }
        }

        return false;
    }

}
