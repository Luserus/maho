using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Resolves a member access expression (<c>receiver.member</c>).
    /// <para>
    /// Handles static vs instance member access, sum type safety rules (preventing ordinary instance method
    /// invocations on untagged sum types <c>MH0608</c> and variant-level method calls on sum types <c>MH0609</c>),
    /// and hides interface-scoped operator methods from standard instance access.
    /// Emits <c>MH2008</c> if the member is not found.
    /// </para>
    /// </summary>
    /// <param name="access">The member access expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved type of the member, or <see cref="TypeRef.Error"/>/<see cref="TypeRef.Unresolved"/> on failure.</returns>
    private TypeRef ResolveMemberAccess(MemberAccessExpression access, Scope scope, SymbolHandle containingFunction, TypeRef? receiverTypeOverride = null)
    {
        if (context.ResolvedTree.TryGetReference(access, out var existingRef))
        {
            var existingSym = context.GetSymbol(existingRef);
            if (existingSym is not null)
                return GetTypeFromSymbol(existingSym);
        }

        var receiverType = receiverTypeOverride ?? ResolveExpression(access.Expression, scope, containingFunction);
        var memberName = access.Identifier.Value;

        // Module-qualified namespace chain: ModA::Ns.Sub.Symbol or global::Ns.Symbol
        if (scopedNamespaceChains.TryGetValue(access.Expression, out var nsMatches))
        {
            var part = new SymbolPart(access.Identifier);
            var matchedModules = new List<(ResolutionContext Mod, Symbol Sym)>();
            var deeperNamespaces = new List<(ResolutionContext Mod, NamespaceTrieNode Node)>();

            foreach (var (mod, nsNode) in nsMatches)
            {
                bool foundInThisMod = false;
                foreach (var s in nsNode.GetSymbols(part))
                {
                    if (s.ProjectId == mod.ProjectId)
                    {
                        matchedModules.Add((mod, s));
                        foundInThisMod = true;
                        break;
                    }
                }

                if (!foundInThisMod && nsNode.Next.TryGetValue(part, out var nextNs) &&
                    ResolutionContext.HasOwnedSymbolsInSubtree(nextNs, mod.ProjectId))
                {
                    deeperNamespaces.Add((mod, nextNs));
                }
            }

            if (matchedModules.Count > 1)
            {
                var candidates = matchedModules
                    .Select(m =>
                    {
                        var (mSpan, mSource) = ResolutionContext.GetSymbolDeclarationLocation(m.Sym);
                        return new Diagnostics.AmbiguityCandidate(
                            ResolutionContext.GetQualifiedSymbolName(m.Sym, m.Mod, includeModule: true),
                            mSpan,
                            mSource);
                    })
                    .ToList();
                context.Diagnostics.ReportAmbiguousModuleMember(
                    access.Identifier.Span,
                    access.Expression is ScopeResolutionExpression sr ? sr.Qualifier.Value : memberName,
                    memberName,
                    access.GetSource(),
                    candidates);
                return TypeRef.Error;
            }

            if (matchedModules.Count == 1)
            {
                var sym = matchedModules[0].Sym;
                var h = ResolutionContext.GetHandle(sym);
                context.ResolvedTree.AddReference(access, h);
                if (sym is ConstantSymbol c && c.Value.Kind != ConstantValueKind.None)
                    context.SetConstantValue(access, c.Value);
                return GetTypeFromSymbol(sym);
            }

            if (deeperNamespaces.Count > 0)
            {
                scopedNamespaceChains[access] = deeperNamespaces;
                return TypeRef.Unresolved;
            }

            context.Diagnostics.ReportMemberNotFound(
                access.Identifier.Span,
                memberName,
                nsMatches[0].Node.Name.Text,
                source: access.GetSource());
            return TypeRef.Error;
        }

        // If receiver is an uncollapsed literal, expose built-in const literal methods directly
        // or defer resolution until the literal receiver is collapsed.
        if (receiverType.IsLiteral)
        {
            if (KnownIntrinsics.TryGetBuiltInConstLiteralMethodReturn(
                    receiverType.AsLiteral!.LiteralKind,
                    access.Identifier.AsSpan(),
                    out var litRetKind))
            {
                var fnType = TypeRef.Function(TypeRef.Literal(litRetKind, ""), []);
                context.SetExpressionType(access, fnType);
                return fnType;
            }

            return receiverType;
        }

        // Suppress cascading errors when receiver type is error or unresolved
        if (receiverType.IsError || receiverType.IsUnresolved)
        {
            return TypeRef.Error;
        }

        bool isArrowAccess = access.Dot.Kind == TokenKind.MinusGreaterThan && access.Expression is not TypeAsExpression and not TypeExpression;
        TypeRef originalReceiverType = receiverType;

        if (isArrowAccess)
        {
            if (TryResolveIndirectMemberAccessOperator(receiverType, out var opReturnType, out var arrowMethodHandle))
            {
                context.ResolvedTree.SetArrowOperatorHops(
                    access,
                    [new ResolvedTree.ArrowHopInfo(receiverType, arrowMethodHandle, opReturnType)],
                    opReturnType);

                if (access.Identifier.Kind is TokenKind.MinusGreaterThan)
                    return opReturnType;

                var unwrappedOpRet = UnwrapArrowReturnType(opReturnType);
                receiverType = TypeRef.TryGetExplicitConformance(originalReceiverType, out var origArrowConf)
                    ? TypeRef.Conformance(unwrappedOpRet, origArrowConf)
                    : unwrappedOpRet;
            }
            else
            {
                context.Diagnostics.ReportMemberNotFound(
                    access.Dot.Span,
                    "->",
                    receiverType.ToQualifiedString(context),
                    labelTypeName: receiverType.ToLabelString(context, scope),
                    source: access.GetSource());
                return TypeRef.Error;
            }
        }
        else
        {
            receiverType = UnwrapAliasesAndDyn(receiverType);
        }

        // Check if access.Expression is a TypeSymbol (static access / enum variant)
        bool isStaticAccessOnType = access.Expression is TypeAsExpression or TypeExpression;
        if (!isStaticAccessOnType)
        {
            if (access.Expression is NamedExpression namedExpr && namedExpr.Identifier.MatchingKind is not MatchingKeywordKind.This)
            {
                if (context.ResolvedTree.TryGetReference(namedExpr, out var namedH) && context.GetSymbol(namedH) is TypeSymbol or NestedTypeSymbol)
                    isStaticAccessOnType = true;
                else if (receiverType.Kind == TypeRefKind.Resolved && receiverType.Handle is { } rh && context.GetTypeSymbol(rh) is { } ts && namedExpr.Identifier.Value == ts.Name.Text)
                    isStaticAccessOnType = true;
            }
            else if (access.Expression is ScopeResolutionExpression or MemberAccessExpression &&
                     context.ResolvedTree.TryGetReference(access.Expression, out var exprH) &&
                     context.GetSymbol(exprH) is TypeSymbol or NestedTypeSymbol)
            {
                isStaticAccessOnType = true;
            }
        }

        if (isArrowAccess || isStaticAccessOnType || access.Dot.Kind != TokenKind.Dot)
        {
            if (TryResolveMemberOnReceiver(access, receiverType, originalReceiverType, memberName, isStaticAccessOnType, scope, containingFunction, out var resolved))
                return resolved;

            context.Diagnostics.ReportMemberNotFound(
                access.Identifier.Span,
                memberName,
                originalReceiverType.ToQualifiedString(context),
                labelTypeName: originalReceiverType.ToLabelString(context, scope),
                source: access.GetSource());
            return TypeRef.Error;
        }

        const int maxAutoDerefDepth = 16;
        List<ResolvedTree.ArrowHopInfo>? autoDerefHops = null;
        HashSet<TypeRef>? visitedTypes = null;
        TypeRef currentType = receiverType;

        for (int depth = 0; depth <= maxAutoDerefDepth; depth++)
        {
            currentType = UnwrapAliasesAndDyn(currentType);

            if (TryResolveMemberOnReceiver(access, currentType, originalReceiverType, memberName, isStaticAccessOnType: false, scope, containingFunction, out var resolved))
                return resolved;

            if (depth == maxAutoDerefDepth || TypeRef.TryGetExplicitConformance(currentType, out _))
                break;

            visitedTypes ??= [];
            if (!visitedTypes.Add(currentType))
                break;

            bool resolvedArrow = TryResolveIndirectMemberAccessOperator(
                context,
                currentType,
                out var opReturnType,
                out var arrowMethodHandle,
                OperatorKind.IndirectMemberAccess);
            if (!resolvedArrow)
            {
                bool isHopMutable = depth == 0
                    ? EvaluatePlaceWritability(access.Expression, currentType, scope, containingFunction, allowUninitLocal: false, isAssignmentTarget: false)
                    : autoDerefHops is { Count: > 0 } && IsTypeMutableIndirection(autoDerefHops[^1].RawReturnType);
                if (isHopMutable)
                {
                    resolvedArrow = TryResolveIndirectMemberAccessOperator(
                        context,
                        currentType,
                        out opReturnType,
                        out arrowMethodHandle,
                        OperatorKind.IndirectMemberAccessMut,
                        allowMutableReceiverOnValuePlace: true);
                }
            }

            if (!resolvedArrow)
                break;

            autoDerefHops ??= [];
            autoDerefHops.Add(new ResolvedTree.ArrowHopInfo(currentType, arrowMethodHandle, opReturnType));
            context.ResolvedTree.SetArrowOperatorHops(access, autoDerefHops, opReturnType);
            currentType = UnwrapArrowReturnType(opReturnType);
        }

        if (autoDerefHops is { Count: > 0 })
            context.ResolvedTree.ClearArrowOperatorHops(access);

        context.Diagnostics.ReportMemberNotFound(
            access.Identifier.Span,
            memberName,
            originalReceiverType.ToQualifiedString(context),
            labelTypeName: originalReceiverType.ToLabelString(context, scope),
            source: access.GetSource());
        return TypeRef.Error;
    }

    /// <summary>Unwraps leading <see cref="AliasSemanticType"/> and <see cref="DynSemanticType"/> layers for direct member access.</summary>
    private static TypeRef UnwrapAliasesAndDyn(TypeRef type)
    {
        while (type.SpecialType is AliasSemanticType or DynSemanticType)
        {
            type = type.SpecialType is AliasSemanticType alias
                ? alias.TargetType
                : ((DynSemanticType)type.SpecialType!).TargetType;
        }
        return type;
    }

    /// <summary>
    /// Unwraps <see cref="AliasSemanticType"/>, <see cref="DynSemanticType"/>, and at most one <see cref="ReferenceSemanticType"/>
    /// returned by an <c>Arrow</c>/<c>ArrowMut</c> operator.
    /// </summary>
    internal static TypeRef UnwrapArrowReturnType(TypeRef opReturnType)
    {
        bool unwrappedRef = false;
        while (opReturnType.SpecialType is AliasSemanticType or DynSemanticType ||
               (!unwrappedRef && opReturnType.SpecialType is ReferenceSemanticType))
        {
            if (opReturnType.SpecialType is ReferenceSemanticType rf)
            {
                opReturnType = rf.ElementType;
                unwrappedRef = true;
            }
            else
            {
                opReturnType = opReturnType.SpecialType is AliasSemanticType al
                    ? al.TargetType
                    : ((DynSemanticType)opReturnType.SpecialType!).TargetType;
            }
        }
        return opReturnType;
    }

    /// <summary>
    /// Searches sum-type methods, explicit interface conformances, direct type hierarchy members, and visible extensions
    /// on a single unwrapped <paramref name="receiverType"/>, returning <see langword="false"/> if no member was found.
    /// </summary>
    private bool TryResolveMemberOnReceiver(
        MemberAccessExpression access,
        TypeRef receiverType,
        TypeRef originalReceiverType,
        string memberName,
        bool isStaticAccessOnType,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef resolvedType)
    {
        resolvedType = TypeRef.Unresolved;

        // Untagged union and sum type member safety checks (instance members only!)
        if (!isStaticAccessOnType)
        {
            var unwrapped = receiverType;
            bool isUntagged = unwrapped.IsUntagged;
            ISumTypeSymbol? sumType = null;
            UnionSemanticType? unionSemantic = unwrapped.SpecialType as UnionSemanticType;

            if (unwrapped.Kind == TypeRefKind.Untagged && unwrapped.SpecialType is UntaggedSemanticType untagged)
                unwrapped = untagged.InnerType;

            if (unwrapped.Handle is { } handle && context.GetTypeSymbol(handle) is ISumTypeSymbol s)
                sumType = s;

            if (sumType is not null || unionSemantic is not null)
            {
                var declaredMethods = new List<MethodSymbol>();
                if (sumType is not null)
                {
                    foreach (var methodHandle in sumType.Methods)
                    {
                        if (context.GetMethodSymbol(methodHandle) is { } m && m.Name.Text == memberName)
                            declaredMethods.Add(m);
                    }
                }

                MethodSymbol? declaredMethod = null;
                if (declaredMethods.Count == 1)
                {
                    declaredMethod = declaredMethods[0];
                }
                else if (declaredMethods.Count > 1)
                {
                    if (activeCallForCallee.TryGetValue(access, out var sumCallCtx))
                    {
                        var entries = declaredMethods.Select(m => new CallableOverloadEntry(m)).ToList();
                        if (!TrySelectCallableOverload(
                                entries,
                                sumCallCtx,
                                isTypeAccess: false,
                                access,
                                access.GenericArguments,
                                scope,
                                containingFunction,
                                out var chosen))
                        {
                            resolvedType = TypeRef.Error;
                            return true;
                        }
                        declaredMethod = (MethodSymbol)chosen.Symbol;
                    }
                    else
                    {
                        context.Diagnostics.ReportAmbiguousSymbolReference(
                            access.Identifier.Span,
                            memberName,
                            isCall: false,
                            BuildAmbiguityCandidates(declaredMethods, includeParamSignature: true),
                            access.GetSource());
                        resolvedType = TypeRef.Error;
                        return true;
                    }
                }

                if (declaredMethod is not null)
                {
                    if (declaredMethod.Flags.HasFlag(FunctionFlags.Static))
                    {
                        context.Diagnostics.ReportCannotAccessStaticMemberOnInstance(
                            access.Identifier.Span,
                            memberName,
                            (sumType as Symbol)?.Name.Text ?? receiverType.ToDisplayString(context),
                            access.GetSource());
                        resolvedType = TypeRef.Error;
                        return true;
                    }

                    // MH0608: Calling ordinary instance method on untagged sum type without @untagged flag
                    if (isUntagged && !declaredMethod.Flags.HasFlag(FunctionFlags.Untagged))
                    {
                        context.Diagnostics.ReportUntaggedMethodMismatch(
                            access.Identifier.Span,
                            memberName,
                            receiverType.ToDisplayString(context),
                            access.GetSource());
                    }

                    context.ResolvedTree.AddReference(access, ResolutionContext.GetHandle(declaredMethod));
                    resolvedType = FinalizeMethodMemberAccess(
                        access,
                        declaredMethod,
                        receiverType,
                        GetTypeFromSymbol(declaredMethod),
                        isTypeAccess: false,
                        scope,
                        containingFunction);
                    return true;
                }

                // MH0609: Calling variant-level method directly on sum type instance
                bool foundOnVariant = false;
                if (sumType is not null)
                {
                    if (sumType.UnionConstituents.Count > 0)
                    {
                        foreach (var constituent in sumType.UnionConstituents)
                        {
                            if (constituent.Handle is { } ch && context.GetTypeSymbol(ch) is { } cTypeSym)
                            {
                                var cScope = GetOwnedScope(cTypeSym);
                                if (cScope[new SymbolName(new SymbolPart(memberName))].Count > 0)
                                {
                                    foundOnVariant = true;
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        foreach (var vHandle in sumType.EnumVariants)
                        {
                            if (context.GetEnumVariantSymbol(vHandle) is { } vSym)
                            {
                                var vScope = GetOwnedScope(vSym);
                                if (vScope[new SymbolName(new SymbolPart(memberName))].Count > 0)
                                {
                                    foundOnVariant = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                else if (unionSemantic is not null)
                {
                    foreach (var constituent in unionSemantic.Variants)
                    {
                        if (constituent.Handle is { } ch && context.GetTypeSymbol(ch) is { } cTypeSym)
                        {
                            var cScope = GetOwnedScope(cTypeSym);
                            if (cScope[new SymbolName(new SymbolPart(memberName))].Count > 0)
                            {
                                foundOnVariant = true;
                                break;
                            }
                        }
                    }
                }

                if (foundOnVariant)
                {
                    context.Diagnostics.ReportDirectVariantMethodInvocation(
                        access.Identifier.Span,
                        memberName,
                        receiverType.ToDisplayString(context),
                        access.GetSource());
                }
            }
        }

        if (TypeRef.TryGetExplicitConformance(receiverType, out var explicitConf))
        {
            int memberGenericArity = access.GenericArguments?.Count ?? 0;
            if (explicitConf.InterfaceType.Handle is { } confIfaceH)
            {
                var (ifaceMembers, ifaceAmbiguous, ifaceAmbiguities) = FindMembersInTypeHierarchy(confIfaceH, memberName, isExplicitInterfaceAccess: true, genericArity: memberGenericArity);
                if (ifaceAmbiguous && ifaceAmbiguities is not null)
                {
                    var ifaceSymObj = (Symbol?)context.GetTypeSymbol(confIfaceH) ?? context.GetSymbol(confIfaceH);
                    if (activeCallForCallee.TryGetValue(access, out var ifaceCallCtx) &&
                        ifaceAmbiguities.All(static s => s is MethodSymbol or FunctionSymbol))
                    {
                        ifaceMembers = ResolveSiblingBaseCallCandidate(ifaceAmbiguities, ifaceCallCtx, isStaticAccessOnType, access, ifaceSymObj?.Name.Text ?? receiverType.ToDisplayString(context), scope, containingFunction) is { } resolvedBaseSym
                            ? [resolvedBaseSym]
                            : [];
                        if (ifaceMembers.Count == 0)
                        {
                            resolvedType = TypeRef.Error;
                            return true;
                        }
                    }
                    else
                    {
                        context.Diagnostics.ReportAmbiguousMemberAccess(
                            access.Identifier.Span,
                            memberName,
                            ifaceSymObj?.Name.Text ?? receiverType.ToDisplayString(context),
                            access.GetSource(),
                            BuildAmbiguityCandidates(ifaceAmbiguities, includeParamSignature: ifaceAmbiguities.All(static s => s is MethodSymbol or FunctionSymbol)));
                        resolvedType = TypeRef.Error;
                        return true;
                    }
                }

                if (ifaceMembers.Count > 0)
                {
                    Symbol? ifaceMember = SelectDirectMemberCandidate(ifaceMembers, memberName, isStaticAccessOnType, access, scope, containingFunction);
                    if (ifaceMember is null)
                    {
                        resolvedType = TypeRef.Error;
                        return true;
                    }

                    var ifaceMemberHandle = ResolutionContext.GetHandle(ifaceMember);
                    Symbol targetMember = ifaceMember;
                    if (explicitConf.MethodMap.TryGetValue(ifaceMemberHandle, out var mappedImplH) &&
                        context.GetSymbol(mappedImplH) is { } mappedImpl)
                    {
                        targetMember = mappedImpl;
                    }

                    context.ResolvedTree.AddConformance(access, explicitConf);
                    context.ResolvedTree.AddReference(access, ResolutionContext.GetHandle(targetMember));
                    var retType = GetTypeFromSymbol(targetMember);
                    Dictionary<SymbolHandle, TypeRef> subst = [];
                    if (explicitConf.InterfaceType.SpecialType is GenericSemanticType ifaceGst &&
                        context.GetSymbol(confIfaceH) is TypeSymbol ifaceTs &&
                        ifaceTs.GenericParameters.Count == ifaceGst.TypeArguments.Count)
                    {
                        for (int i = 0; i < ifaceTs.GenericParameters.Count; i++)
                            subst[ifaceTs.GenericParameters[i]] = ifaceGst.TypeArguments[i];
                    }

                    var targetMemberOwnerH = targetMember switch
                    {
                        MethodSymbol tm when tm.Parent is { } mp => context.UnwrapAlias(mp),
                        PropertySymbol tp when tp.Parent is { } pp => context.UnwrapAlias(pp),
                        _ => default
                    };
                    if (targetMemberOwnerH != default &&
                        targetMemberOwnerH != context.UnwrapAlias(confIfaceH))
                    {
                        foreach (var kv in CollectBaseTypeSubstitutionsForMember(explicitConf.InterfaceType, targetMemberOwnerH))
                            subst[kv.Key] = kv.Value;

                        if (context.GetSymbol(targetMemberOwnerH) is TypeSymbol ownerIfaceTs)
                        {
                            var unwrappedConfTarget = explicitConf.TargetType;
                            while (unwrappedConfTarget.SpecialType is ReferenceSemanticType or AliasSemanticType or ConformanceSemanticType or DynSemanticType)
                            {
                                unwrappedConfTarget = unwrappedConfTarget.SpecialType switch
                                {
                                    ReferenceSemanticType rf => rf.ElementType,
                                    AliasSemanticType al => al.TargetType,
                                    ConformanceSemanticType ct => ct.TargetType,
                                    DynSemanticType dy => dy.TargetType,
                                    _ => unwrappedConfTarget
                                };
                            }
                            foreach (var gpH in ownerIfaceTs.GenericParameters)
                            {
                                if (context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.This })
                                    subst[gpH] = unwrappedConfTarget;
                            }
                        }
                    }

                    if (subst.Count > 0)
                        retType = SubstituteTypeRef(retType, subst);
                    if (access.GenericArguments is { Count: > 0 } expGenArgs)
                    {
                        var resolvedArgs = new List<TypeRef>(expGenArgs.Count);
                        foreach (var arg in expGenArgs)
                            resolvedArgs.Add(ResolveTypeSyntax(arg, scope));
                        retType = ValidateAndInstantiateGenericSymbol(
                            ResolutionContext.GetHandle(targetMember),
                            targetMember,
                            [.. expGenArgs],
                            resolvedArgs,
                            retType,
                            scope,
                            containingFunction);
                    }
                    resolvedType = FinalizeMethodMemberAccess(
                        access,
                        targetMember,
                        receiverType,
                        retType,
                        isTypeAccess: isStaticAccessOnType,
                        scope,
                        containingFunction);
                    return true;
                }
            }

            receiverType = TypeRef.UnwrapConformance(receiverType);
        }

        // Look up member on receiver type (filtering out InterfaceScoped methods)
        SymbolHandle? recvHandle = receiverType.Handle;
        if (recvHandle is null)
        {
            if (receiverType.SpecialType is ReferenceSemanticType refSemRecv)
            {
                string req = refSemRecv.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference;
                if (context.DiscoveredIntrinsics.TryGet(req, out var refH))
                    recvHandle = refH;
            }
            else if (receiverType.SpecialType is PointerSemanticType ptrSemRecv)
            {
                string req = ptrSemRecv.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
                if (context.DiscoveredIntrinsics.TryGet(req, out var ptrH))
                    recvHandle = ptrH;
            }
            else if (receiverType.SpecialType is FunctionSemanticType fnRecv)
            {
                string reqFn = fnRecv.IsDelegate ? KnownIntrinsics.Delegate : KnownIntrinsics.Function;
                if (context.DiscoveredIntrinsics.TryGet(reqFn, out var fnH))
                    recvHandle = fnH;
                else if (context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null)
                    context.Diagnostics.ReportMissingIntrinsicForSyntax(access.Identifier.Span, fnRecv.IsDelegate ? "delegate member access" : "function member access", reqFn, access.GetSource());
            }
        }

        if (recvHandle is not null)
        {
            bool isExplicitInterfaceAccess = access.Expression is TypeAsExpression;
            int genericArity = access.GenericArguments?.Count ?? 0;
            var (members, isAmbiguous, ambiguities) = FindMembersInTypeHierarchy(recvHandle.Value, memberName, isExplicitInterfaceAccess, genericArity);

            Symbol? member = null;
            if (isAmbiguous && ambiguities is not null)
            {
                var typeSymObj = (Symbol?)context.GetTypeSymbol(recvHandle.Value) ?? context.GetSymbol(recvHandle.Value);
                if (activeCallForCallee.TryGetValue(access, out var callCtx) &&
                    ambiguities.All(static s => s is MethodSymbol or FunctionSymbol))
                {
                    member = ResolveSiblingBaseCallCandidate(ambiguities, callCtx, isStaticAccessOnType && !isExplicitInterfaceAccess, access, typeSymObj?.Name.Text ?? receiverType.ToString(), scope, containingFunction);
                    if (member is null)
                    {
                        resolvedType = TypeRef.Error;
                        return true;
                    }
                }
                else
                {
                    context.Diagnostics.ReportAmbiguousMemberAccess(
                        access.Identifier.Span,
                        memberName,
                        typeSymObj?.Name.Text ?? receiverType.ToString(),
                        access.GetSource(),
                        BuildAmbiguityCandidates(ambiguities, includeParamSignature: ambiguities.All(static s => s is MethodSymbol or FunctionSymbol)));
                    resolvedType = TypeRef.Error;
                    return true;
                }
            }
            else if (members.Count > 0)
            {
                member = SelectDirectMemberCandidate(members, memberName, isStaticAccessOnType && !isExplicitInterfaceAccess, access, scope, containingFunction);
                if (member is null)
                {
                    resolvedType = TypeRef.Error;
                    return true;
                }
            }

            if (member is not null)
            {
                if (member is MethodSymbol method)
                {
                    bool isExistentialIfaceReceiver =
                        receiverType.Handle is { Kind: not SymbolKind.GenericParameter } rH &&
                        TypeRef.IsInterfaceHandle(context.UnwrapAlias(rH), context);

                    if (isExistentialIfaceReceiver &&
                        method.GenericParameters.Any(gpH => context.GetGenericParameterSymbol(gpH)?.ParameterKind == GenericParameterKind.This))
                    {
                        var ifaceSym = context.GetSymbol(context.UnwrapAlias(receiverType.Handle!.Value));
                        context.Diagnostics.ReportDynThisGenericMethodCallNotAllowed(
                            access.Identifier.Span,
                            memberName,
                            ifaceSym?.Name.Text ?? receiverType.ToDisplayString(context),
                            access.GetSource());
                        resolvedType = TypeRef.Error;
                        return true;
                    }

                    bool isMethodStatic = method.Flags.HasFlag(FunctionFlags.Static);
                    if (isMethodStatic && !isStaticAccessOnType && !ValidateStaticAccess(isMethodStatic))
                    {
                        resolvedType = TypeRef.Error;
                        return true;
                    }
                }
                else if (member is FieldSymbol field)
                {
                    if (!ValidateStaticAccess(field.Flags.HasFlag(VariableFlags.Static)))
                    {
                        resolvedType = TypeRef.Error;
                        return true;
                    }
                }
                else if (member is PropertySymbol prop)
                {
                    if (!ValidateStaticAccess(prop.Flags.HasFlag(FunctionFlags.Static)))
                    {
                        resolvedType = TypeRef.Error;
                        return true;
                    }
                }

                bool ValidateStaticAccess(bool isMemberStatic)
                {
                    if (isStaticAccessOnType && !isMemberStatic)
                    {
                        var typeSymObj = (Symbol?)context.GetTypeSymbol(recvHandle.Value) ?? context.GetSymbol(recvHandle.Value);
                        context.Diagnostics.ReportCannotAccessInstanceMemberOnType(
                            access.Identifier.Span,
                            memberName,
                            typeSymObj?.Name.Text ?? receiverType.ToString(),
                            access.GetSource());
                        return false;
                    }
                    if (!isStaticAccessOnType && isMemberStatic)
                    {
                        var typeSymObj = (Symbol?)context.GetTypeSymbol(recvHandle.Value) ?? context.GetSymbol(recvHandle.Value);
                        context.Diagnostics.ReportCannotAccessStaticMemberOnInstance(
                            access.Identifier.Span,
                            memberName,
                            typeSymObj?.Name.Text ?? receiverType.ToString(),
                            access.GetSource());
                        return false;
                    }
                    return true;
                }

                context.ResolvedTree.AddReference(access, ResolutionContext.GetHandle(member));
                var memberResultType = GetTypeFromSymbol(member);
                var recvTypeSym = context.GetSymbol(recvHandle.Value) as TypeSymbol;
                var recvSubst = recvTypeSym is not null
                    ? BuildReceiverTypeSubstitutions(receiverType, recvTypeSym)
                    : null;

                if (member is EnumVariantSymbol ev)
                {
                    if (!ValidateStaticAccess(isMemberStatic: true))
                    {
                        resolvedType = TypeRef.Error;
                        return true;
                    }

                    if (recvTypeSym is null || recvTypeSym.GenericParameters.Count == 0 || (recvSubst is not null && recvSubst.Count == recvTypeSym.GenericParameters.Count))
                    {
                        if (ev.VariantKind == EnumVariantKind.Unit || ev.VariantKind == EnumVariantKind.Struct)
                        {
                            memberResultType = receiverType;
                        }
                        else if (ev.VariantKind == EnumVariantKind.Tuple)
                        {
                            var varParams = new List<TypeRef>(ev.Parameters.Count);
                            foreach (var pH in ev.Parameters)
                                varParams.Add(context.GetParameterSymbol(pH)?.Type ?? TypeRef.Unresolved);
                            memberResultType = TypeRef.Function(receiverType, varParams);
                        }
                    }
                }

                var memberParentHandle = member switch
                {
                    MethodSymbol ms when ms.Parent is { } mp => context.UnwrapAlias(mp),
                    FieldSymbol fs when fs.Parent is { } fp => context.UnwrapAlias(fp),
                    PropertySymbol ps when ps.Parent is { } pp => context.UnwrapAlias(pp),
                    EnumVariantSymbol evSym => context.UnwrapAlias(evSym.ContainingType),
                    _ => default
                };
                if (recvSubst is { Count: > 0 })
                {
                    memberResultType = SubstituteTypeRef(memberResultType, recvSubst);
                }
                else if (context.GetGenericParameterSymbol(recvHandle.Value) is { } gpRecv)
                {
                    var subst = BuildConstraintMemberSubstitutions(gpRecv);
                    if (subst.Count > 0)
                        memberResultType = SubstituteTypeRef(memberResultType, subst);
                }
                else if (memberParentHandle != default &&
                         context.UnwrapAlias(recvHandle.Value) != memberParentHandle)
                {
                    var inheritedSubst = CollectBaseTypeSubstitutionsForMember(receiverType, memberParentHandle);
                    if (inheritedSubst.Count > 0)
                        memberResultType = SubstituteTypeRef(memberResultType, inheritedSubst);
                }

                var specType = ApplyInheritedMethodReceiverDeduction(
                    access,
                    member,
                    memberParentHandle,
                    recvHandle.Value,
                    receiverType,
                    originalReceiverType,
                    isExplicitInterfaceAccess,
                    memberResultType);
                if (specType.IsError)
                {
                    resolvedType = TypeRef.Error;
                    return true;
                }
                memberResultType = specType;
                if (access.GenericArguments is { Count: > 0 } memGenArgs)
                {
                    var resolvedArgs = new List<TypeRef>(memGenArgs.Count);
                    foreach (var arg in memGenArgs)
                        resolvedArgs.Add(ResolveTypeSyntax(arg, scope));
                    memberResultType = ValidateAndInstantiateGenericSymbol(
                        ResolutionContext.GetHandle(member),
                        member,
                        [.. memGenArgs],
                        resolvedArgs,
                        memberResultType,
                        scope,
                        containingFunction);
                }
                resolvedType = FinalizeMethodMemberAccess(
                    access,
                    member,
                    receiverType,
                    memberResultType,
                    isTypeAccess: isStaticAccessOnType,
                    scope,
                    containingFunction);
                return true;
            }
        }

        var extResult = TryResolveExtensionMember(access, receiverType, memberName, isStaticAccessOnType, scope, containingFunction);
        if (extResult is not null)
        {
            resolvedType = extResult.Value;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Upgrades recorded <c>Arrow</c> hops on <paramref name="access"/> (and nested inner member accesses)
    /// to <c>ArrowMut</c> (<see cref="OperatorKind.IndirectMemberAccessMut"/>) when writable, returning whether any hop upgraded.
    /// </summary>
    private bool TryUpgradeArrowHopsToMutable(
        MemberAccessExpression access,
        Scope? scope,
        SymbolHandle containingFunction,
        out TypeRef upgradedTargetType)
    {
        upgradedTargetType = TypeRef.Unresolved;

        if (access.Expression is MemberAccessExpression innerAccess)
            TryUpgradeArrowHopsToMutable(innerAccess, scope, containingFunction, out _);

        if (!context.ResolvedTree.TryGetArrowOperatorHops(access, out var hops) || hops.Count == 0)
            return false;

        bool baseWritable = EvaluatePlaceWritability(
            access.Expression,
            hops[0].WrapperType,
            scope,
            containingFunction,
            allowUninitLocal: false,
            isAssignmentTarget: false);

        var updatedHops = new List<ResolvedTree.ArrowHopInfo>(hops.Count);
        bool anyUpgraded = false;
        TypeRef currentType = hops[0].WrapperType;

        for (int i = 0; i < hops.Count; i++)
        {
            var hop = hops[i];
            bool canMutateThisHop = i == 0
                ? baseWritable
                : IsTypeMutableIndirection(updatedHops[i - 1].RawReturnType);

            if (!IsTypeMutableIndirection(hop.RawReturnType) &&
                canMutateThisHop &&
                TryResolveIndirectMemberAccessOperator(
                    context,
                    currentType,
                    out var mutRet,
                    out var mutHandle,
                    OperatorKind.IndirectMemberAccessMut,
                    allowMutableReceiverOnValuePlace: true))
            {
                updatedHops.Add(new ResolvedTree.ArrowHopInfo(currentType, mutHandle, mutRet));
                anyUpgraded = true;
                currentType = UnwrapArrowReturnType(mutRet);
                continue;
            }

            updatedHops.Add(hop);
            currentType = UnwrapArrowReturnType(hop.RawReturnType);
        }

        if (anyUpgraded)
            context.ResolvedTree.SetArrowOperatorHops(access, updatedHops, updatedHops[^1].RawReturnType);

        upgradedTargetType = updatedHops[^1].RawReturnType;
        return anyUpgraded;
    }

    /// <summary>
    /// Builds a generic parameter substitution map for <paramref name="recvTs"/> from a generic or structural wrapper <paramref name="receiverType"/>.
    /// </summary>
    /// <param name="receiverType">The concrete receiver semantic type.</param>
    /// <param name="recvTs">The resolved receiver type symbol.</param>
    /// <returns>A substitution dictionary mapping generic parameter handles to type arguments, or <see langword="null"/> if not generic.</returns>
    private static Dictionary<SymbolHandle, TypeRef>? BuildReceiverTypeSubstitutions(TypeRef receiverType, TypeSymbol recvTs)
    {
        if (recvTs.GenericParameters.Count == 0)
            return null;

        if (receiverType.SpecialType is GenericSemanticType recvGst &&
            recvGst.TypeArguments.Count > 0)
        {
            int count = System.Math.Min(recvTs.GenericParameters.Count, recvGst.TypeArguments.Count);
            var subst = new Dictionary<SymbolHandle, TypeRef>(count);
            for (int i = 0; i < count; i++)
                subst[recvTs.GenericParameters[i]] = recvGst.TypeArguments[i];
            return subst;
        }

        TypeRef? singleArg = receiverType.SpecialType switch
        {
            OptionalSemanticType opt => opt.ElementType,
            ReferenceSemanticType rf => rf.ElementType,
            PointerSemanticType ptr => ptr.ElementType,
            SliceSemanticType slice => slice.ElementType,
            ArraySemanticType arr => arr.ElementType,
            _ => null
        };
        if (singleArg is { } arg)
            return new Dictionary<SymbolHandle, TypeRef> { [recvTs.GenericParameters[0]] = arg };

        return null;
    }

    /// <summary>
    /// Searches visible extensions unifying with <paramref name="receiverType"/> for a matching method or property named <paramref name="memberName"/>,
    /// resolving overloads or reporting ambiguity (<c>MH0172</c>) if multiple extensions match.
    /// </summary>
    /// <param name="access">The member access expression syntax node.</param>
    /// <param name="receiverType">The resolved receiver type.</param>
    /// <param name="memberName">The accessed member identifier.</param>
    /// <param name="isStaticAccessOnType">Whether the member is accessed statically on a type.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved member type if an extension member matched; otherwise <see langword="null"/>.</returns>
    private TypeRef? TryResolveExtensionMember(
        MemberAccessExpression access,
        TypeRef receiverType,
        string memberName,
        bool isStaticAccessOnType,
        Scope scope,
        SymbolHandle containingFunction)
    {
        List<(ExtensionSymbol Extension, Symbol Member, Dictionary<SymbolHandle, TypeRef> TypeArgs)> matching = [];

        foreach (var ext in context.ExtensionSymbols)
        {
            if (ext.Accessibility == Accessibility.Internal && !context.IsDeclaredInCurrentProject(ResolutionContext.GetHandle(ext)))
                continue;

            Dictionary<SymbolHandle, TypeRef> typeArgs = [];
            if (!TryUnifyExtensionTarget(ext.TargetTypeRef, receiverType, ext.GenericParameters, typeArgs))
                continue;

            bool foundMethod = false;
            Symbol? fallbackInstanceCandidate = null;
            foreach (var mH in ext.Methods)
            {
                if (context.GetMethodSymbol(mH) is { } m && m.Name.Text == memberName)
                {
                    if (m.Flags.HasFlag(FunctionFlags.InterfaceScoped))
                        continue;

                    bool hasReceiver = m.Parameters.Count > 0 &&
                        context.GetParameterSymbol(m.Parameters[0])?.IsReceiver == true &&
                        !m.Flags.HasFlag(FunctionFlags.Static);

                    if (isStaticAccessOnType)
                    {
                        if (!hasReceiver)
                        {
                            matching.Add((ext, m, typeArgs));
                            foundMethod = true;
                        }
                        else
                        {
                            fallbackInstanceCandidate ??= m;
                        }
                    }
                    else if (hasReceiver)
                    {
                        matching.Add((ext, m, typeArgs));
                        foundMethod = true;
                    }
                }
            }

            if (!foundMethod && fallbackInstanceCandidate is not null)
                matching.Add((ext, fallbackInstanceCandidate, typeArgs));

            if (!foundMethod && fallbackInstanceCandidate is null)
            {
                foreach (var pH in ext.Properties)
                {
                    if (context.GetPropertySymbol(pH) is { } p && p.Name.Text == memberName)
                    {
                        if (p.Flags.HasFlag(FunctionFlags.InterfaceScoped))
                            continue;

                        bool isPropStatic = p.Flags.HasFlag(FunctionFlags.Static);
                        if (isStaticAccessOnType == isPropStatic)
                        {
                            matching.Add((ext, p, typeArgs));
                            break;
                        }
                    }
                }
            }
        }

        if (matching.Count == 0)
            return null;

        var chosenEntry = matching[0];
        if (matching.Count > 1)
        {
            if (activeCallForCallee.TryGetValue(access, out var callCtx) &&
                matching.All(static m => m.Member is MethodSymbol or FunctionSymbol))
            {
                var entries = matching
                    .Select(static m => new CallableOverloadEntry(m.Member, m.TypeArgs, m.Extension))
                    .ToList();
                if (!TrySelectCallableOverload(
                        entries,
                        callCtx,
                        isTypeAccess: isStaticAccessOnType,
                        access,
                        access.GenericArguments,
                        scope,
                        containingFunction,
                        out var selectedEntry,
                        isExtensionSet: true))
                {
                    return TypeRef.Error;
                }
                chosenEntry = matching.First(m => m.Member == selectedEntry.Symbol);
            }
            else
            {
                context.Diagnostics.ReportAmbiguousExtensionMethod(
                    access.Identifier.Span,
                    memberName,
                    access.GetSource(),
                    BuildAmbiguityCandidates(matching.Select(m => m.Member), includeParamSignature: matching.All(static m => m.Member is MethodSymbol or FunctionSymbol)));
                return TypeRef.Error;
            }
        }

        var (matchedExt, matchedMember, matchedArgs) = chosenEntry;
        context.ResolvedTree.AddReference(access, ResolutionContext.GetHandle(matchedMember));
        var memberType = GetTypeFromSymbol(matchedMember);
        if (matchedArgs.Count > 0)
            memberType = SubstituteTypeRef(memberType, matchedArgs);
        return FinalizeMethodMemberAccess(
            access,
            matchedMember,
            receiverType,
            memberType,
            isTypeAccess: isStaticAccessOnType,
            scope,
            containingFunction);
    }

    /// <summary>
    /// Unifies an extension's target type pattern against <paramref name="actualType"/>, binding generic parameters in <paramref name="typeArgs"/>.
    /// </summary>
    /// <param name="targetPattern">The target type pattern declared on the extension.</param>
    /// <param name="actualType">The concrete receiver type being matched.</param>
    /// <param name="genericParams">The extension's generic parameter handles.</param>
    /// <param name="typeArgs">Dictionary receiving bound generic type arguments.</param>
    /// <returns><see langword="true"/> if <paramref name="actualType"/> matches <paramref name="targetPattern"/> and satisfies constraints; otherwise <see langword="false"/>.</returns>
    private bool TryUnifyExtensionTarget(
        TypeRef targetPattern,
        TypeRef actualType,
        IReadOnlyList<SymbolHandle> genericParams,
        Dictionary<SymbolHandle, TypeRef> typeArgs) =>
        TryUnifyExtensionTarget(context, targetPattern, actualType, genericParams, typeArgs);

    /// <summary>
    /// Unifies an extension's target type pattern (including slices, arrays, pointers, references, generics with optional variadics,
    /// optionals, functions/delegates, and concrete types) against <paramref name="actualType"/> and validates extension generic constraints.
    /// </summary>
    /// <param name="context">The active resolution context.</param>
    /// <param name="targetPattern">The target type pattern declared on the extension.</param>
    /// <param name="actualType">The concrete type being matched.</param>
    /// <param name="genericParams">The extension's generic parameter handles.</param>
    /// <param name="typeArgs">Dictionary receiving bound generic type arguments.</param>
    /// <returns><see langword="true"/> if unification and constraint checks succeed; otherwise <see langword="false"/>.</returns>
    internal static bool TryUnifyExtensionTarget(
        ResolutionContext context,
        TypeRef targetPattern,
        TypeRef actualType,
        IReadOnlyList<SymbolHandle> genericParams,
        Dictionary<SymbolHandle, TypeRef> typeArgs)
    {
        if (targetPattern.Handle is { } th && genericParams.Contains(th))
        {
            if (typeArgs.TryGetValue(th, out var existing))
                return existing.Equals(actualType);
            typeArgs[th] = actualType;
            return true;
        }

        if (targetPattern.SpecialType is SliceSemanticType targetSlice &&
            actualType.SpecialType is SliceSemanticType actualSlice)
        {
            return targetSlice.Dimension == actualSlice.Dimension &&
                   TryUnifyExtensionTarget(context, targetSlice.ElementType, actualSlice.ElementType, genericParams, typeArgs) &&
                   ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is ArraySemanticType targetArr &&
            actualType.SpecialType is ArraySemanticType actualArr)
        {
            return targetArr.Dimension == actualArr.Dimension &&
                   TryUnifyExtensionTarget(context, targetArr.ElementType, actualArr.ElementType, genericParams, typeArgs) &&
                   ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is PointerSemanticType targetPtr &&
            actualType.SpecialType is PointerSemanticType actualPtr)
        {
            return targetPtr.IsMutable == actualPtr.IsMutable &&
                   TryUnifyExtensionTarget(context, targetPtr.ElementType, actualPtr.ElementType, genericParams, typeArgs) &&
                   ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is ReferenceSemanticType targetRef &&
            actualType.SpecialType is ReferenceSemanticType actualRef)
        {
            return targetRef.IsMutable == actualRef.IsMutable &&
                   TryUnifyExtensionTarget(context, targetRef.ElementType, actualRef.ElementType, genericParams, typeArgs) &&
                   ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is GenericSemanticType targetGst &&
            actualType.SpecialType is GenericSemanticType actualGst)
        {
            if (context.UnwrapAlias(targetPattern.Handle ?? targetGst.TargetHandle) !=
                context.UnwrapAlias(actualType.Handle ?? actualGst.TargetHandle))
                return false;

            bool hasVariadicLast = targetGst.TypeArguments.Count > 0 &&
                targetGst.TypeArguments[^1].Handle is { Kind: SymbolKind.GenericParameter } varGpH &&
                genericParams.Contains(varGpH) &&
                context.GetGenericParameterSymbol(varGpH) is { IsVariadic: true };

            if (hasVariadicLast)
            {
                int fixedCount = targetGst.TypeArguments.Count - 1;
                if (actualGst.TypeArguments.Count < fixedCount)
                    return false;

                for (int i = 0; i < fixedCount; i++)
                {
                    if (!TryUnifyExtensionTarget(context, targetGst.TypeArguments[i], actualGst.TypeArguments[i], genericParams, typeArgs))
                        return false;
                }

                var tailElems = new List<TupleElement>(actualGst.TypeArguments.Count - fixedCount);
                for (int i = fixedCount; i < actualGst.TypeArguments.Count; i++)
                    tailElems.Add(new TupleElement(actualGst.TypeArguments[i], null));

                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH);
                var tailTuple = TypeRef.Tuple(tailElems, tupH != default ? tupH : null);
                if (!TryUnifyExtensionTarget(context, targetGst.TypeArguments[^1], tailTuple, genericParams, typeArgs))
                    return false;

                return ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
            }

            if (targetGst.TypeArguments.Count != actualGst.TypeArguments.Count)
                return false;

            for (int i = 0; i < targetGst.TypeArguments.Count; i++)
            {
                if (!TryUnifyExtensionTarget(context, targetGst.TypeArguments[i], actualGst.TypeArguments[i], genericParams, typeArgs))
                    return false;
            }

            return ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is OptionalSemanticType targetOpt &&
            actualType.SpecialType is OptionalSemanticType actualOpt)
        {
            return TryUnifyExtensionTarget(context, targetOpt.ElementType, actualOpt.ElementType, genericParams, typeArgs) &&
                   ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is FunctionSemanticType targetFn &&
            actualType.SpecialType is FunctionSemanticType actualFn &&
            targetFn.IsDelegate == actualFn.IsDelegate &&
            targetFn.ParameterTypes.Count == actualFn.ParameterTypes.Count)
        {
            if (!TryUnifyExtensionTarget(context, targetFn.ReturnType, actualFn.ReturnType, genericParams, typeArgs))
                return false;
            for (int i = 0; i < targetFn.ParameterTypes.Count; i++)
            {
                if (!TryUnifyExtensionTarget(context, targetFn.ParameterTypes[i], actualFn.ParameterTypes[i], genericParams, typeArgs))
                    return false;
            }
            return ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        if (targetPattern.Handle is { } targetH && actualType.Handle is { } actualH)
        {
            return targetH == actualH && ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
        }

        return targetPattern.Equals(actualType) && ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
    }

    /// <summary>
    /// Validates that all bound generic arguments in <paramref name="typeArgs"/> satisfy the <c>Sized</c>, <c>Unsized</c>, <c>Layout</c>,
    /// and interface constraints declared on <paramref name="genericParams"/>.
    /// </summary>
    /// <param name="context">The active resolution context.</param>
    /// <param name="genericParams">The extension's generic parameter handles.</param>
    /// <param name="typeArgs">The bound generic argument map.</param>
    /// <returns><see langword="true"/> if all bound constraints are satisfied; otherwise <see langword="false"/>.</returns>
    internal static bool ValidateExtensionTargetConstraints(
        ResolutionContext context,
        IReadOnlyList<SymbolHandle> genericParams,
        Dictionary<SymbolHandle, TypeRef> typeArgs)
    {
        foreach (var gpH in genericParams)
        {
            if (!typeArgs.TryGetValue(gpH, out var boundArg))
                continue;
            if (context.GetGenericParameterSymbol(gpH) is not { } gpSym)
                continue;

            bool hasUnsizedOrLayout = gpSym.HasExplicitUnsized;
            foreach (var constraint in gpSym.Constraints)
            {
                if (!constraint.IsResolved || constraint.Handle is not { } cH)
                    continue;

                if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Layout, out var layoutH) && cH == layoutH)
                {
                    hasUnsizedOrLayout = true;
                    continue;
                }

                if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH) && cH == sizedH)
                {
                    if (!boundArg.IsSized(context))
                        return false;
                    continue;
                }

                if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Unsized, out var unsizedH) && cH == unsizedH)
                {
                    hasUnsizedOrLayout = true;
                    if (!boundArg.IsKnownUnsized(context))
                        return false;
                    continue;
                }

                var effectiveConstraint = typeArgs.Count > 0 ? constraint.Substitute(typeArgs) : constraint;
                if (context.CheckGenericConstraint(boundArg, effectiveConstraint, scope: null, containingFunction: default).Status != ResolutionContext.GenericConstraintCheckStatus.Satisfied)
                    return false;
            }

            if (!hasUnsizedOrLayout && gpSym.RequiresSized(context) && !boundArg.IsSized(context))
                return false;
        }

        return true;
    }

    /// <summary>Resolves the indirect member access (<c>-&gt;</c>) operator on <paramref name="type"/> and returns its result element type.</summary>
    private bool TryResolveIndirectMemberAccessOperator(TypeRef type, out TypeRef elemType) =>
        TryResolveIndirectMemberAccessOperator(context, type, out elemType, out _);

    /// <summary>Resolves the indirect member access (<c>-&gt;</c>) operator on <paramref name="type"/>, returning its result type and method handle.</summary>
    private bool TryResolveIndirectMemberAccessOperator(TypeRef type, out TypeRef elemType, out SymbolHandle arrowMethodHandle) =>
        TryResolveIndirectMemberAccessOperator(context, type, out elemType, out arrowMethodHandle);

    /// <summary>
    /// Resolves the dereferenced receiver target type for an indirect (<c>-&gt;</c>) member access.
    /// </summary>
    internal static bool TryResolveIndirectTargetType(ResolutionContext context, TypeRef receiverType, out TypeRef targetType)
    {
        targetType = TypeRef.Unresolved;
        if (!TryResolveIndirectMemberAccessOperator(context, receiverType, out var opReturnType, out _))
            return false;

        targetType = UnwrapArrowReturnType(opReturnType);
        return !targetType.IsError && !targetType.IsUnresolved;
    }

    /// <summary>
    /// Resolves the <see cref="OperatorKind.IndirectMemberAccess"/> or <see cref="OperatorKind.IndirectMemberAccessMut"/>
    /// operator method on <paramref name="type"/>, validating mutable-receiver requirements and substituting generic type arguments into the return type.
    /// </summary>
    internal static bool TryResolveIndirectMemberAccessOperator(
        ResolutionContext context,
        TypeRef type,
        out TypeRef elemType,
        out SymbolHandle arrowMethodHandle,
        OperatorKind operatorKind = OperatorKind.IndirectMemberAccess,
        bool allowMutableReceiverOnValuePlace = false)
    {
        elemType = TypeRef.Unresolved;
        arrowMethodHandle = default;
        type = TypeRef.UnwrapDyn(TypeRef.UnwrapConformance(type));
        var handle = type.Handle;
        if (handle is null)
        {
            if (type.SpecialType is ReferenceSemanticType rSem)
            {
                string req = rSem.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference;
                if (context.DiscoveredIntrinsics.TryGet(req, out var refH))
                    handle = refH;
            }
            else if (type.SpecialType is PointerSemanticType pSem)
            {
                string req = pSem.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
                if (context.DiscoveredIntrinsics.TryGet(req, out var ptrH))
                    handle = ptrH;
            }
        }

        if (handle is null)
            return false;

        var operandTypeSym = (Symbol?)context.GetTypeSymbol(handle.Value) ?? context.GetSymbol(handle.Value);
        if (operandTypeSym is null)
            return false;

        Dictionary<SymbolHandle, TypeRef>? typeArgs = null;
        if (type.SpecialType is ReferenceSemanticType refSem && operandTypeSym is TypeSymbol tsRef && tsRef.GenericParameters.Count == 1)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef> { [tsRef.GenericParameters[0]] = refSem.ElementType };
        }
        else if (type.SpecialType is PointerSemanticType ptrSem && operandTypeSym is TypeSymbol tsPtr && tsPtr.GenericParameters.Count == 1)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef> { [tsPtr.GenericParameters[0]] = ptrSem.ElementType };
        }
        else if (type.SpecialType is GenericSemanticType gst && operandTypeSym is TypeSymbol tsGen && tsGen.GenericParameters.Count == gst.TypeArguments.Count)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef>();
            for (int i = 0; i < tsGen.GenericParameters.Count; i++)
                typeArgs[tsGen.GenericParameters[i]] = gst.TypeArguments[i];
        }

        if (context.DiscoveredOperators.TryGetOperators(operatorKind, out var candidates))
        {
            var typeScope = GetOwnedScope(operandTypeSym);
            IReadOnlyList<TypeRef> baseTypes = operandTypeSym switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };

            bool IsOperandMutableForReceiver(MethodSymbol? candidateMethod)
            {
                if (candidateMethod is not null && candidateMethod.Parameters.Count > 0 &&
                    context.GetParameterSymbol(candidateMethod.Parameters[0]) is { } p && p.IsReceiver)
                {
                    bool requiresMut = p.ReceiverKind is ReceiverKind.MutAlias or ReceiverKind.MutReference or ReceiverKind.MutPointer or ReceiverKind.MutUnsafeAlias;
                    if (!requiresMut)
                        return true;
                }
                else if (operatorKind != OperatorKind.IndirectMemberAccessMut)
                {
                    return true;
                }

                if (allowMutableReceiverOnValuePlace)
                    return true;

                if (type.SpecialType is ReferenceSemanticType rSem)
                    return rSem.IsMutable;
                if (type.SpecialType is PointerSemanticType pSem)
                    return pSem.IsMutable;
                if (type.SpecialType is AliasSemanticType aSem)
                    return aSem.IsMutable;
                if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutablePointer, out var mpH) && type.Handle == mpH)
                    return true;
                if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutableReference, out var mrH) && type.Handle == mrH)
                    return true;

                return false;
            }

            foreach (var cand in candidates)
            {
                var ifaceSym = context.GetTypeSymbol(cand.InterfaceHandle);
                if (ifaceSym is null)
                    continue;

                // 1. Search method on operandTypeSym
                foreach (var sym in typeScope.Symbols.Values)
                {
                    if (sym is MethodSymbol method)
                    {
                        bool isCandidate = false;
                        if (method.Flags.HasFlag(FunctionFlags.InterfaceScoped))
                        {
                            if (method.ExplicitInterfaceName is { } ein && ein.Last.MatchesName(ifaceSym.Name))
                                isCandidate = true;
                        }
                        else if (baseTypes.Any(b => b.Handle == cand.InterfaceHandle))
                        {
                            if (context.GetMethodSymbol(cand.MethodHandle) is { } opMethod &&
                                method.Name.MatchesName(opMethod.Name))
                            {
                                isCandidate = true;
                            }
                        }

                        if (isCandidate && IsOperandMutableForReceiver(method))
                        {
                            var rawRet = method.ReturnType;
                            elemType = typeArgs is not null ? SubstituteTypeRef(rawRet, typeArgs) : rawRet;
                            arrowMethodHandle = ResolutionContext.GetHandle(method);
                            return true;
                        }
                    }
                }

                // 2. If implemented via interface / inheritance, resolve using cand.MethodHandle and map interface type arguments
                if (TypeRef.IsSubtypeOf(handle.Value, cand.InterfaceHandle, context))
                {
                    if (context.GetMethodSymbol(cand.MethodHandle) is { } m)
                    {
                        var confs = new List<InterfaceConformance>();
                        context.CollectConformancesForTarget(context.UnwrapAlias(handle.Value), confs);
                        var matchedConf = confs.OrderBy(c => c.InheritedFromTypeHandle is not null)
                            .FirstOrDefault(c => context.UnwrapAlias(c.InterfaceHandle) == context.UnwrapAlias(cand.InterfaceHandle));
                        var boundMethodH = matchedConf is not null && matchedConf.MethodMap.TryGetValue(cand.MethodHandle, out var mappedMethodH)
                            ? mappedMethodH
                            : cand.MethodHandle;
                        var checkMethod = context.GetMethodSymbol(boundMethodH) ?? m;
                        if (!IsOperandMutableForReceiver(checkMethod))
                            continue;

                        Dictionary<SymbolHandle, TypeRef>? candTypeArgs = typeArgs;
                        if (ifaceSym.GenericParameters.Count > 0)
                        {
                            candTypeArgs = new Dictionary<SymbolHandle, TypeRef>();
                            var matchingBase = baseTypes.FirstOrDefault(b => b.Handle == cand.InterfaceHandle);
                            if (matchingBase.SpecialType is GenericSemanticType bGen && bGen.TypeArguments.Count == ifaceSym.GenericParameters.Count)
                            {
                                for (int i = 0; i < ifaceSym.GenericParameters.Count; i++)
                                {
                                    var substituted = typeArgs is not null ? SubstituteTypeRef(bGen.TypeArguments[i], typeArgs) : bGen.TypeArguments[i];
                                    candTypeArgs[ifaceSym.GenericParameters[i]] = substituted;
                                }
                            }
                            else if (typeArgs is not null)
                            {
                                candTypeArgs = typeArgs;
                            }
                        }

                        var rawRet = m.ReturnType;
                        elemType = candTypeArgs is not null ? SubstituteTypeRef(rawRet, candTypeArgs) : rawRet;
                        arrowMethodHandle = boundMethodH;
                        return true;
                    }
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Traverses <paramref name="receiverType"/>'s inheritance hierarchy to compute generic parameter substitutions
    /// for an inherited member owned by <paramref name="targetOwnerHandle"/>.
    /// </summary>
    /// <param name="receiverType">The derived receiver semantic type.</param>
    /// <param name="targetOwnerHandle">The unwrapped handle of the ancestor type declaring the member.</param>
    /// <returns>A substitution map for the ancestor's generic parameters.</returns>
    private Dictionary<SymbolHandle, TypeRef> CollectBaseTypeSubstitutionsForMember(TypeRef receiverType, SymbolHandle targetOwnerHandle)
    {
        var result = new Dictionary<SymbolHandle, TypeRef>();
        var visited = new HashSet<SymbolHandle>();

        void Visit(TypeRef t, Dictionary<SymbolHandle, TypeRef> parentArgs)
        {
            if (t.Handle is not { } rawH)
                return;

            var h = context.UnwrapAlias(rawH);
            if (!visited.Add(h))
                return;

            var subst = new Dictionary<SymbolHandle, TypeRef>(parentArgs);
            var sym = context.GetSymbol(h);
            IReadOnlyList<SymbolHandle> gps = sym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                NestedTypeSymbol nts => nts.GenericParameters,
                _ => []
            };
            if (t.SpecialType is GenericSemanticType gst && gps.Count == gst.TypeArguments.Count)
            {
                for (int i = 0; i < gps.Count; i++)
                    subst[gps[i]] = SubstituteTypeRef(gst.TypeArguments[i], parentArgs);
            }

            if (h == targetOwnerHandle)
            {
                result = subst;
                return;
            }

            IReadOnlyList<TypeRef> bases = sym switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };
            foreach (var b in bases)
                Visit(b, subst);
        }

        Visit(receiverType, []);
        return result;
    }

    /// <summary>
    /// Selects a single member from <paramref name="members"/>, running callable overload resolution when invoked as a call
    /// or reporting ambiguity if multiple distinct non-callable members exist.
    /// </summary>
    /// <param name="members">The candidate member symbols found in the type hierarchy.</param>
    /// <param name="memberName">The accessed member identifier.</param>
    /// <param name="isTypeAccess">Whether the member is accessed statically on a type.</param>
    /// <param name="access">The member access expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The selected member <see cref="Symbol"/>, or <see langword="null"/> if ambiguous.</returns>
    private Symbol? SelectDirectMemberCandidate(
        IReadOnlyList<Symbol> members,
        string memberName,
        bool isTypeAccess,
        MemberAccessExpression access,
        Scope scope,
        SymbolHandle containingFunction)
    {
        if (members.Count == 1)
            return members[0];

        if (activeCallForCallee.TryGetValue(access, out var callCtx))
        {
            var callableEntries = members
                .Where(static s => s is MethodSymbol or FunctionSymbol)
                .Select(static s => new CallableOverloadEntry(s))
                .ToList();
            if (callableEntries.Count > 0)
            {
                if (!TrySelectCallableOverload(
                        callableEntries,
                        callCtx,
                        isTypeAccess,
                        access,
                        access.GenericArguments,
                        scope,
                        containingFunction,
                        out var chosen))
                {
                    return null;
                }
                return chosen.Symbol;
            }
        }

        var unique = members
            .GroupBy(static s => ResolutionContext.GetHandle(s))
            .Select(static g => g.First())
            .ToList();
        if (unique.Count > 1)
        {
            context.Diagnostics.ReportAmbiguousSymbolReference(
                access.Identifier.Span,
                memberName,
                isCall: false,
                BuildAmbiguityCandidates(unique, includeParamSignature: unique.All(static s => s is MethodSymbol or FunctionSymbol)),
                access.GetSource());
            return null;
        }

        return unique[0];
    }

    /// <summary>
    /// Resolves an ambiguous set of inherited sibling base members at a call site via callable overload selection.
    /// </summary>
    /// <param name="ambiguities">The competing member symbols from non-shadowed base types.</param>
    /// <param name="callCtx">The enclosing call expression.</param>
    /// <param name="isTypeAccess">Whether the call is a static type access.</param>
    /// <param name="access">The member access expression syntax node.</param>
    /// <param name="receiverTypeName">Display name of the receiver type for diagnostics.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The selected member symbol, or <see langword="null"/> if still ambiguous.</returns>
    private Symbol? ResolveSiblingBaseCallCandidate(
        IReadOnlyList<Symbol> ambiguities,
        CallExpression callCtx,
        bool isTypeAccess,
        MemberAccessExpression access,
        string receiverTypeName,
        Scope scope,
        SymbolHandle containingFunction)
    {
        var entries = ambiguities.Select(static s => new CallableOverloadEntry(s)).ToList();
        return TrySelectCallableOverload(
            entries,
            callCtx,
            isTypeAccess,
            access,
            access.GenericArguments,
            scope,
            containingFunction,
            out var chosen,
            isSiblingBaseSet: true,
            siblingTypeName: receiverTypeName)
            ? chosen.Symbol
            : null;
    }

    /// <summary>
    /// Looks up the first matching member named <paramref name="memberName"/> in <paramref name="typeHandle"/>'s type hierarchy.
    /// </summary>
    /// <param name="typeHandle">The receiver type handle.</param>
    /// <param name="memberName">The member name to find.</param>
    /// <param name="isExplicitInterfaceAccess">Whether interface-scoped members should be included.</param>
    /// <param name="genericArity">The explicit generic arity at the access site, or <c>0</c>.</param>
    /// <returns>The matched member (if unambiguous), an ambiguity flag, and any competing ambiguity candidates.</returns>
    private (Symbol? Member, bool IsAmbiguous, List<Symbol>? Ambiguities) FindMemberInTypeHierarchy(
        SymbolHandle typeHandle,
        string memberName,
        bool isExplicitInterfaceAccess,
        int genericArity = 0)
    {
        var (members, isAmbiguous, ambiguities) = FindMembersInTypeHierarchy(typeHandle, memberName, isExplicitInterfaceAccess, genericArity);
        return (members.Count > 0 ? members[0] : null, isAmbiguous, ambiguities);
    }

    /// <summary>
    /// Searches <paramref name="typeHandle"/>'s direct scope and then its linearized base hierarchy (or generic constraints)
    /// for accessible members matching <paramref name="memberName"/> and <paramref name="genericArity"/>, detecting sibling ambiguities.
    /// </summary>
    /// <param name="typeHandle">The receiver type or generic parameter handle.</param>
    /// <param name="memberName">The member name to find.</param>
    /// <param name="isExplicitInterfaceAccess">Whether interface-scoped members should be included.</param>
    /// <param name="genericArity">The explicit generic arity at the access site, or <c>0</c>.</param>
    /// <returns>The matched members (if unambiguous), an ambiguity flag, and any competing symbols across non-shadowed bases.</returns>
    private (IReadOnlyList<Symbol> Members, bool IsAmbiguous, List<Symbol>? Ambiguities) FindMembersInTypeHierarchy(
        SymbolHandle typeHandle,
        string memberName,
        bool isExplicitInterfaceAccess,
        int genericArity = 0)
    {
        typeHandle = context.UnwrapAlias(typeHandle);
        var typeSymObj = (Symbol?)context.GetTypeSymbol(typeHandle) ?? context.GetSymbol(typeHandle);
        if (typeSymObj is null)
            return ([], false, null);

        var recvScope = GetOwnedScope(typeSymObj);
        var directSyms = recvScope.GetLocalSymbols(new SymbolPart(memberName, genericArity));
        if (directSyms.Count == 0 && genericArity > 0)
            directSyms = recvScope.GetLocalSymbols(new SymbolPart(memberName));
        else if (directSyms.Count == 0 && genericArity == 0)
            directSyms = recvScope.GetLocalCallableSymbolsAnyArity(memberName);
        var directAccessible = FilterAccessibleMembers(directSyms, isExplicitInterfaceAccess);

        if (directAccessible.Count > 0)
            return (directAccessible, false, null);

        IReadOnlyList<SymbolHandle> bases = typeSymObj switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            NestedTypeSymbol nts => nts.LinearizedBases,
            _ => []
        };

        if (bases.Count <= 1)
        {
            IReadOnlyList<TypeRef> fallbackBases = typeSymObj switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };

            if (fallbackBases.Count > 0)
            {
                var fbList = new List<SymbolHandle> { typeHandle };
                foreach (var fb in fallbackBases)
                {
                    if (fb.Handle is { } fbh)
                        fbList.Add(context.UnwrapAlias(fbh));
                }
                bases = fbList;
            }
        }

        if (bases.Count <= 1 && typeSymObj is GenericParameterSymbol gpSym)
        {
            var gpBases = new List<SymbolHandle> { typeHandle };
            void AddInterfaceAndLinearBases(SymbolHandle constraintH)
            {
                var unwrapped = context.UnwrapAlias(constraintH);
                var sym = context.GetSymbol(unwrapped);
                bool constraintIsNonInterface = sym is TypeSymbol { TypeKind: not TypeKind.Interface }
                    or NestedTypeSymbol { TypeKind: not TypeKind.Interface };
                bool skipInheritedNonInherit = constraintIsNonInterface && !context.IsSealedConcreteType(unwrapped);

                if (!gpBases.Contains(unwrapped))
                    gpBases.Add(unwrapped);
                IReadOnlyList<SymbolHandle> lin = sym switch
                {
                    TypeSymbol ts => ts.LinearizedBases,
                    NestedTypeSymbol nts => nts.LinearizedBases,
                    _ => []
                };
                foreach (var lb in lin)
                {
                    var uLb = context.UnwrapAlias(lb);
                    if (skipInheritedNonInherit && context.IsNonInheritInterface(uLb))
                        continue;
                    if (!gpBases.Contains(uLb))
                        gpBases.Add(uLb);
                }
            }

            if (gpSym.ParameterKind == GenericParameterKind.This &&
                gpSym.GenericSymbol is TypeSymbol { TypeKind: TypeKind.Interface } or NestedTypeSymbol { TypeKind: TypeKind.Interface })
            {
                AddInterfaceAndLinearBases(ResolutionContext.GetHandle(gpSym.GenericSymbol));
            }
            foreach (var c in gpSym.Constraints)
            {
                if (c.Handle is { } ch)
                    AddInterfaceAndLinearBases(ch);
            }
            bases = gpBases;
        }

        if (bases.Count <= 1)
            return ([], false, null);

        bool allowInterfaceBaseLookup = isExplicitInterfaceAccess ||
            typeSymObj is GenericParameterSymbol ||
            typeSymObj is TypeSymbol { TypeKind: TypeKind.Interface } ||
            typeSymObj is NestedTypeSymbol { TypeKind: TypeKind.Interface };

        var candidateBases = new List<(SymbolHandle BaseHandle, IReadOnlyList<Symbol> Members)>();
        foreach (var bh in bases.Skip(1))
        {
            var unwrappedBh = context.UnwrapAlias(bh);
            var bSym = (Symbol?)context.GetTypeSymbol(unwrappedBh) ?? context.GetSymbol(unwrappedBh);
            if (bSym is null)
                continue;

            bool isInterfaceBase = bSym is TypeSymbol { TypeKind: TypeKind.Interface } ||
                                   bSym is NestedTypeSymbol { TypeKind: TypeKind.Interface };
            if (isInterfaceBase && !allowInterfaceBaseLookup)
                continue;

            var bScope = GetOwnedScope(bSym);
            var bSyms = bScope.GetLocalSymbols(new SymbolPart(memberName, genericArity));
            if (bSyms.Count == 0 && genericArity > 0)
                bSyms = bScope.GetLocalSymbols(new SymbolPart(memberName));
            else if (bSyms.Count == 0 && genericArity == 0)
                bSyms = bScope.GetLocalCallableSymbolsAnyArity(memberName);
            var bAccessible = FilterAccessibleMembers(bSyms, isExplicitInterfaceAccess);

            if (bAccessible.Count > 0)
            {
                candidateBases.Add((unwrappedBh, bAccessible));
            }
        }

        if (candidateBases.Count == 0)
            return ([], false, null);

        if (candidateBases.Count == 1)
            return (candidateBases[0].Members, false, null);

        // Filter out candidates where BaseHandle is a supertype of another candidate's base handle
        var nonShadowed = candidateBases.Where(c1 =>
            !candidateBases.Any(c2 => c1.BaseHandle != c2.BaseHandle && TypeRef.IsSubtypeOf(c2.BaseHandle, c1.BaseHandle, context))
        ).ToList();

        if (nonShadowed.Count == 1)
            return (nonShadowed[0].Members, false, null);

        // Deduplicate identical member handles (e.g. from shared root base)
        var allMembers = nonShadowed
            .SelectMany(c => c.Members)
            .GroupBy(m => ResolutionContext.GetHandle(m))
            .Select(g => g.First())
            .ToList();

        if (allMembers.Count == 1)
            return (allMembers, false, null);

        return ([], true, allMembers);
    }

    /// <summary>
    /// Builds a generic substitution map from instantiated generic constraints declared on generic parameter <paramref name="gp"/>.
    /// </summary>
    /// <param name="gp">The generic parameter symbol whose constraints to inspect.</param>
    /// <returns>A substitution dictionary mapping constraint generic parameters to their concrete type arguments.</returns>
    private Dictionary<SymbolHandle, TypeRef> BuildConstraintMemberSubstitutions(GenericParameterSymbol gp)
    {
        var subst = new Dictionary<SymbolHandle, TypeRef>();
        foreach (var c in gp.Constraints)
        {
            if (c.SpecialType is GenericSemanticType gst && c.Handle is { } ch)
            {
                IReadOnlyList<SymbolHandle> gps = context.GetSymbol(context.UnwrapAlias(ch)) switch
                {
                    TypeSymbol ts => ts.GenericParameters,
                    NestedTypeSymbol nts => nts.GenericParameters,
                    _ => []
                };
                for (int i = 0; i < gps.Count && i < gst.TypeArguments.Count; i++)
                    subst[gps[i]] = gst.TypeArguments[i];
            }
        }
        return subst;
    }

    /// <summary>
    /// Resolves the semantic type of an indexer expression (<c>target[index]</c>).
    /// Supports built-in indexing for arrays, spans, and pointers, as well as user-defined indexer operators.
    /// </summary>
    /// <param name="index">The index expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The element type of the indexed target, or <see cref="TypeRef.Unresolved"/> on failure.</returns>
    private TypeRef ResolveIndex(IndexExpression index, Scope scope, SymbolHandle containingFunction)
    {
        var targetType = ResolveExpression(index.Expression, scope, containingFunction);
        foreach (var arg in index.Arguments)
            ResolveExpression(arg, scope, containingFunction);

        if (targetType.IsLiteral)
        {
            targetType = CollapseLiteralToDefault(targetType);
            CollapseExpression(index.Expression, targetType, scope, containingFunction, allowDefaultUnconstrained: true);
        }

        var unwrapped = targetType;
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

        if (unwrapped.SpecialType is SliceSemanticType sliceSemantic)
            return sliceSemantic.ElementType;
        if (unwrapped.SpecialType is ArraySemanticType arraySemantic)
            return arraySemantic.ElementType;
        if (unwrapped.SpecialType is PointerSemanticType ptrSemantic)
            return ptrSemantic.ElementType;

        // User-defined indexer (including Str, collections, and custom types)
        if (TryResolveIndexer(targetType, index, out var indexerResult))
            return indexerResult;

        return TypeRef.Unresolved;
    }

    /// <summary>
    /// Attempts to resolve a user-defined indexer getter operator on the target type.
    /// </summary>
    /// <param name="targetType">The type being indexed.</param>
    /// <param name="index">The index expression syntax node.</param>
    /// <param name="result">The return type of the indexer method.</param>
    /// <returns><see langword="true"/> if a matching indexer was found; otherwise <see langword="false"/>.</returns>
    private bool TryResolveIndexer(TypeRef targetType, IndexExpression index, out TypeRef result)
    {
        result = TypeRef.Unresolved;
        var unwrapped = targetType;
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

        if (unwrapped.Handle is not { } handle)
            return false;

        var unwrappedH = context.UnwrapAlias(handle);
        var typeSym = (Symbol?)context.GetTypeSymbol(unwrappedH) ?? context.GetSymbol(unwrappedH);
        if (typeSym is null)
            return false;

        if (!context.DiscoveredOperators.TryGetOperators(OperatorKind.IndexerGetter, out var candidates))
            return false;

        Dictionary<SymbolHandle, TypeRef>? typeArgs = null;
        if (unwrapped.SpecialType is GenericSemanticType gst && typeSym is TypeSymbol ts && ts.GenericParameters.Count == gst.TypeArguments.Count)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef>(ts.GenericParameters.Count);
            for (int i = 0; i < ts.GenericParameters.Count; i++)
                typeArgs[ts.GenericParameters[i]] = gst.TypeArguments[i];
        }

        var candidateScopes = new List<Scope> { GetOwnedScope(typeSym) };
        foreach (var conf in context.Conformances)
        {
            if (conf.TargetType.Handle is { } cth && context.UnwrapAlias(cth) == unwrappedH &&
                context.GetSymbol(conf.OwnerHandle) is ExtensionSymbol ext)
            {
                candidateScopes.Add(GetOwnedScope(ext));
            }
        }

        foreach (var scope in candidateScopes)
        {
            foreach (var sym in scope.Symbols.Values)
            {
                if (sym is not MethodSymbol method)
                    continue;

                foreach (var cand in candidates)
                {
                    var ifaceSym = context.GetTypeSymbol(cand.InterfaceHandle);
                    if (ifaceSym is null)
                        continue;

                    bool isMatch = method.Flags.HasFlag(FunctionFlags.InterfaceScoped)
                        ? method.ExplicitInterfaceName is { } ein && ein.Last.MatchesName(ifaceSym.Name)
                        : context.GetMethodSymbol(cand.MethodHandle) is { } opM && method.Name.MatchesName(opM.Name) &&
                          TypeRef.IsSubtypeOf(unwrappedH, cand.InterfaceHandle, context);
                    if (!isMatch)
                        continue;

                    context.ResolvedTree.AddReference(index, ResolutionContext.GetHandle(method));
                    result = typeArgs is not null ? SubstituteTypeRef(method.ReturnType, typeArgs) : method.ReturnType;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Validates and records specialization when an inherited instance method is invoked on a derived receiver type,
    /// enforcing destructor-value and base-contiguity rules and substituting the <c>this</c> receiver parameter type.
    /// </summary>
    /// <param name="access">The member access expression syntax node.</param>
    /// <param name="member">The resolved member symbol.</param>
    /// <param name="memberParentHandle">The unwrapped handle of the member's declaring parent.</param>
    /// <param name="receiverHandle">The receiver type handle.</param>
    /// <param name="concreteReceiverType">The unwrapped concrete receiver type.</param>
    /// <param name="originalReceiverType">The original receiver type before unwrapping aliases/<c>dyn</c>.</param>
    /// <param name="isExplicitInterfaceAccess">Whether the access is an explicit interface view cast.</param>
    /// <param name="memberType">The current resolved type of the member.</param>
    /// <returns>The specialized member <see cref="TypeRef"/>, or <see cref="TypeRef.Error"/> if inherited invocation rules are violated.</returns>
    private TypeRef ApplyInheritedMethodReceiverDeduction(
        MemberAccessExpression access,
        Symbol member,
        SymbolHandle memberParentHandle,
        SymbolHandle receiverHandle,
        TypeRef concreteReceiverType,
        TypeRef originalReceiverType,
        bool isExplicitInterfaceAccess,
        TypeRef memberType)
    {
        if (isExplicitInterfaceAccess || memberParentHandle == default)
            return memberType;

        if (member is not MethodSymbol method ||
            method.Flags.HasFlag(FunctionFlags.Static) ||
            method.Flags.HasFlag(FunctionFlags.InterfaceScoped))
        {
            return memberType;
        }

        var unwrappedRecvH = context.UnwrapAlias(receiverHandle);
        var effectiveParentH = context.UnwrapAlias(memberParentHandle);
        var parentSym = context.GetSymbol(effectiveParentH);
        if (parentSym is ExtensionSymbol extSym)
        {
            if (extSym.TargetTypeHandle is not { } extTargetH)
                return memberType;
            effectiveParentH = context.UnwrapAlias(extTargetH);
            parentSym = context.GetSymbol(effectiveParentH);
        }

        if (unwrappedRecvH == effectiveParentH)
            return memberType;

        if (parentSym is null or TypeSymbol { TypeKind: TypeKind.Interface } or NestedTypeSymbol { TypeKind: TypeKind.Interface })
            return memberType;

        if (method.Parameters.Count == 0 ||
            context.GetParameterSymbol(method.Parameters[0]) is not { IsReceiver: true } recvParam)
        {
            return memberType;
        }

        bool recvIsConcreteType = context.GetSymbol(unwrappedRecvH) is TypeSymbol or NestedTypeSymbol;
        if (recvIsConcreteType && recvParam.ReceiverKind == ReceiverKind.Value)
        {
            var ownership = new Maho.Resolution.Ownership.OwnershipTypeClassifier(context);
            if (ownership.HasOwnDestructor(TypeRef.Resolved(unwrappedRecvH)))
            {
                string childName = context.GetSymbol(unwrappedRecvH)?.Name.Text ?? "Derived";
                string baseName = parentSym.Name.Text;
                context.Diagnostics.ReportInheritanceOrOverrideError(
                    access.Identifier.Span,
                    $"cannot call inherited 'this' value method '{baseName}.{method.Name.Text}' on '{childName}' because '{childName}' declares a 'Destructor'",
                    access.GetSource(),
                    method.Syntax?.Signature.Identifier.GetSpan(),
                    method.Syntax?.GetSource(),
                    "inherited 'this' value method declared here",
                    $"redeclare '{method.Name.Text}' on '{childName}' or change '{baseName}.{method.Name.Text}' to take 'this&' or 'this mut&'");
                return TypeRef.Error;
            }
        }

        if (recvIsConcreteType &&
            recvParam.ReceiverKind != ReceiverKind.Value &&
            !TypeRef.HasExplicitDyn(originalReceiverType) &&
            !Layout.TypeContiguityAnalyzer.IsBaseContiguous(unwrappedRecvH, effectiveParentH, context))
        {
            context.Diagnostics.ReportNonContiguousBaseConversion(
                access.GetSpan() ?? access.Identifier.Span,
                parentSym.Name.Text,
                access.GetSource());
            return TypeRef.Error;
        }

        TypeRef targetSelfType = concreteReceiverType.Handle is { } ch && context.UnwrapAlias(ch) == unwrappedRecvH
            ? concreteReceiverType
            : TypeRef.Resolved(unwrappedRecvH);

        context.ResolvedTree.SetInheritedMethodSpecialization(
            access,
            new ResolvedTree.InheritedMethodSpecialization(method, targetSelfType));

        if (memberType.SpecialType is FunctionSemanticType fnType && fnType.ParameterTypes.Count > 0)
        {
            var newParams = new List<TypeRef>(fnType.ParameterTypes);
            newParams[0] = DeduceInheritedReceiverParameterType(fnType.ParameterTypes[0], targetSelfType);
            return fnType.IsDelegate
                ? TypeRef.Delegate(fnType.ReturnType, newParams)
                : TypeRef.Function(fnType.ReturnType, newParams);
        }

        return memberType;
    }

    /// <summary>Replaces the underlying element type of an inherited receiver parameter wrapper with <paramref name="concreteChildType"/>.</summary>
    private static TypeRef DeduceInheritedReceiverParameterType(TypeRef origParamType, TypeRef concreteChildType) =>
        origParamType.SpecialType switch
        {
            ReferenceSemanticType rf => TypeRef.Reference(concreteChildType, rf.IsMutable, rf.Lifetime),
            PointerSemanticType ptr => TypeRef.Pointer(concreteChildType, ptr.IsMutable),
            AliasSemanticType al => TypeRef.Alias(concreteChildType, al.IsMutable, al.IsUnsafe, al.Lifetime),
            DynSemanticType dyn => TypeRef.Dyn(DeduceInheritedReceiverParameterType(dyn.TargetType, concreteChildType), dyn.IsExplicitDyn),
            _ => concreteChildType
        };
}
