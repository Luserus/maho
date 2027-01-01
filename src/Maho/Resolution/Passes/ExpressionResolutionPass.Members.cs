using System;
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
    /// and hides trait-scoped operator methods from standard instance access.
    /// Emits <c>MH2008</c> if the member is not found.
    /// </para>
    /// </summary>
    /// <param name="access">The member access expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved type of the member, or <see cref="TypeRef.Error"/>/<see cref="TypeRef.Unresolved"/> on failure.</returns>
    private readonly Dictionary<MemberAccessExpression, TypeRef> preResolvedMemberReceivers = [];

    private void TryReportSimplifiedNamespaceExpression(MemberAccessExpression access, Scope scope, SymbolPart leafPart, SymbolHandle resolvedHandle)
    {
        if (!leafPart.SyntaxContext.IsRoot)
            return;

        var qualifierParts = new List<SymbolPart>();
        var dots = new List<Token>();
        Expression cur = access.Expression;
        dots.Add(access.Dot);
        while (cur is MemberAccessExpression ma && namespaceChains.ContainsKey(ma))
        {
            qualifierParts.Add(new SymbolPart(ma.Identifier, 0, context.GetSyntaxContext(ma)));
            dots.Add(ma.Dot);
            cur = ma.Expression;
        }
        if (cur is IdentifierNameExpression rootId && namespaceChains.ContainsKey(rootId))
        {
            qualifierParts.Add(new SymbolPart(rootId.Identifier, 0, context.GetSyntaxContext(rootId)));
        }
        else
        {
            return;
        }

        qualifierParts.Reverse();
        dots.Reverse();

        if (!Scope.TryFindSimplifiedName(scope, qualifierParts, leafPart, resolvedHandle, typesOnly: false, out int dropCount, out string simplified))
            return;

        var startSpan = cur.GetSpan();
        if (startSpan is null || dropCount <= 0 || dropCount > dots.Count)
            return;
        var endSpan = dots[dropCount - 1].Span;
        var redundantSpan = Maho.Text.TextSpan.FromBounds(startSpan.Value.Start, endSpan.End);
        context.Diagnostics.ReportNameCanBeSimplified(redundantSpan, simplified, access.GetSource());
    }

    private TypeRef ResolveMemberAccess(MemberAccessExpression access, Scope scope, SymbolHandle containingFunction, TypeRef? receiverTypeOverride = null)
    {
        if (context.ResolvedTree.TryGetReference(access, out var existingRef))
        {
            if (context.GetExpressionType(access) is { IsUnresolved: false, IsError: false } cachedMemberType)
            {
                return cachedMemberType;
            }

            var existingSym = context.GetSymbol(existingRef);
            if (existingSym is EnumVariantSymbol ev)
            {
                var containerH = context.UnwrapAlias(ev.ContainingType);
                if (context.GetTypeSymbol(containerH) is { GenericParameters.Count: 0 } &&
                    ev.VariantKind is EnumVariantKind.Unit or EnumVariantKind.Struct)
                {
                    var evType = TypeRef.Resolved(containerH);
                    context.SetExpressionType(access, evType);
                    return evType;
                }
            }
            else if (existingSym is not null)
            {
                return GetTypeFromSymbol(existingSym);
            }
        }

        TypeRef? preResolvedReceiver = preResolvedMemberReceivers.Remove(access, out var preRecv) ? preRecv : null;
        var memberName = access.Identifier.Value;

        if (access.Expression is ExtensionQualifiedExpression extQual)
        {
            var qualTargetType = ResolveExpression(extQual.Target, scope, containingFunction);
            if (qualTargetType.IsError || qualTargetType.IsUnresolved)
                return qualTargetType;

            var allowedNamespaces = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var ns in extQual.Namespaces)
                allowedNamespaces.Add(ns.ToString() ?? string.Empty);

            var matches = new List<(FunctionSymbol Fn, ExtensionSymbol Ext, SymbolHandle Handle)>();
            for (int ei = 0; ei < context.ExtensionSymbols.Count; ei++)
            {
                var ext = context.ExtensionSymbols[ei];
                string? extNs = ext.EnclosingScope.GetNamespacePath();
                if (extNs is null || !allowedNamespaces.Contains(extNs))
                    continue;
                if (!ext.TargetTypeRef.IsAssignableFrom(qualTargetType, context) && !qualTargetType.IsAssignableFrom(ext.TargetTypeRef, context))
                    continue;
                var extScope = ext.EnclosingScope.GetChildScope(context.MakeHandle(EishoCodec.TableId.ExtensionDef, ei));
                if (extScope is null)
                    continue;
                foreach (var (mh, ms) in extScope.Symbols)
                {
                    if (ms is FunctionSymbol fn && string.Equals(fn.Name.Text, memberName, System.StringComparison.Ordinal))
                        matches.Add((fn, ext, mh));
                }
            }

            if (matches.Count == 1)
            {
                var (fn, _, mh) = matches[0];
                context.ResolvedTree.AddReference(access, mh);
                var fnType = FinalizeMethodMemberAccess(access, fn, qualTargetType, GetTypeFromSymbol(fn), isTypeAccess: false, scope, containingFunction);
                context.SetExpressionType(access, fnType);
                return fnType;
            }
            if (matches.Count > 1)
            {
                context.Diagnostics.ReportAmbiguousSymbolReference(
                    access.Identifier.Span,
                    memberName,
                    isCall: false,
                    BuildAmbiguityCandidates(matches.Select(m => m.Fn).ToList(), includeParamSignature: true),
                    access.GetSource());
                return TypeRef.Error;
            }
            context.Diagnostics.ReportMemberNotFound(
                access.Identifier.Span,
                memberName,
                qualTargetType.ToDisplayString(context),
                source: access.GetSource());
            return TypeRef.Error;
        }

        TypeRef receiverType;
        if (receiverTypeOverride is { } rto)
        {
            receiverType = rto;
        }
        else if (preResolvedReceiver is { } prr)
        {
            receiverType = prr;
        }
        else
        {
            bool addedReceiver = memberAccessReceivers.Add(access.Expression);
            try
            {
                receiverType = ResolveExpression(access.Expression, scope, containingFunction);
            }
            finally
            {
                if (addedReceiver)
                    memberAccessReceivers.Remove(access.Expression);
            }
        }

        // Unqualified / using-relative namespace chain: Std.IO.Console or IO.Console (under `using Std;`)
        if (namespaceChains.TryGetValue(access.Expression, out var rawNsMatches))
        {
            var syntaxContext = context.GetSyntaxContext(access);
            int arity = access.GenericArguments is { Count: > 0 } gArgs ? gArgs.Count : 0;
            var part = new SymbolPart(access.Identifier, arity, syntaxContext);
            var matchedSymbols = new List<SymbolEntry>();
            var deeperNamespaces = new List<NamespaceTrieNode>();
            var syntaxContexts = scope.GetSyntaxContexts();

            foreach (var nsNode in rawNsMatches)
            {
                var syms = nsNode.GetSymbols(part, syntaxContexts);
                for (int i = 0; i < syms.Count; i++)
                {
                    if (syms[i].Symbol is not MacroSymbol && !matchedSymbols.Contains(syms[i]))
                        matchedSymbols.Add(syms[i]);
                }

                if (arity == 0 && nsNode.Next.TryGetValue(part.WithoutSyntaxContext(), out var nextNs) && !deeperNamespaces.Contains(nextNs))
                    deeperNamespaces.Add(nextNs);
            }

            if (arity == 0 && (matchedSymbols.Count == 0 || matchedSymbols.Any(static s => s.Symbol is FunctionSymbol)))
            {
                foreach (var nsNode in rawNsMatches)
                {
                    var callables = nsNode.GetCallableSymbolsAnyArity(memberName, syntaxContext, syntaxContexts);
                    for (int i = 0; i < callables.Count; i++)
                    {
                        if (!matchedSymbols.Contains(callables[i]))
                            matchedSymbols.Add(callables[i]);
                    }
                }
            }

            if (matchedSymbols.Count > 0)
            {
                SymbolHandle h = default;
                Symbol? sym = null;
                if (matchedSymbols.Count == 1)
                {
                    (h, sym) = matchedSymbols[0];
                }
                else if (activeCallForCallee.TryGetValue(access, out var nsCallCtx))
                {
                    var callableEntries = new List<CallableOverloadEntry>(matchedSymbols.Count);
                    for (int mi = 0; mi < matchedSymbols.Count; mi++)
                    {
                        if (matchedSymbols[mi].Symbol is FunctionSymbol)
                            callableEntries.Add(new CallableOverloadEntry(matchedSymbols[mi].Symbol));
                    }
                    if (callableEntries.Count > 0)
                    {
                        if (!TrySelectCallableOverload(
                                callableEntries,
                                nsCallCtx,
                                isTypeAccess: true,
                                memberAccess: access,
                                explicitGenericArgs: access.GenericArguments,
                                scope,
                                containingFunction,
                                out var chosen))
                        {
                            return TypeRef.Error;
                        }
                        sym = chosen.Symbol;
                        for (int mi = 0; mi < matchedSymbols.Count; mi++)
                        {
                            if (ReferenceEquals(matchedSymbols[mi].Symbol, sym))
                            {
                                h = matchedSymbols[mi].Handle;
                                break;
                            }
                        }
                    }
                }

                if (sym is null)
                {
                    var uniqueSyms = new List<SymbolEntry>(matchedSymbols.Count);
                    for (int mi = 0; mi < matchedSymbols.Count; mi++)
                    {
                        var cand = matchedSymbols[mi];
                        bool seen = false;
                        for (int ui = 0; ui < uniqueSyms.Count; ui++)
                        {
                            if (uniqueSyms[ui].Handle == cand.Handle) { seen = true; break; }
                        }
                        if (!seen) uniqueSyms.Add(cand);
                    }
                    if (uniqueSyms.Count > 1)
                    {
                        bool allCallables = true;
                        var uniqueOnlySyms = new List<Symbol>(uniqueSyms.Count);
                        for (int ui = 0; ui < uniqueSyms.Count; ui++)
                        {
                            if (uniqueSyms[ui].Symbol is not FunctionSymbol) allCallables = false;
                            uniqueOnlySyms.Add(uniqueSyms[ui].Symbol);
                        }
                        context.Diagnostics.ReportAmbiguousSymbolReference(
                            access.Identifier.Span,
                            memberName,
                            isCall: false,
                            BuildAmbiguityCandidates(uniqueOnlySyms, includeParamSignature: allCallables),
                            access.GetSource());
                        return TypeRef.Error;
                    }
                    (h, sym) = uniqueSyms[0];
                }

                context.ResolvedTree.AddReference(access, h);
                if (matchedSymbols.Count == 1 && sym is not FunctionSymbol and not FunctionSymbol)
                    TryReportSimplifiedNamespaceExpression(access, scope, part, h);
                var resType = GetTypeFromSymbol(sym);

                if (access.GenericArguments is { Count: > 0 } ga)
                {
                    var resolvedArgs = new List<TypeRef>(ga.Count);
                    foreach (var arg in ga)
                        resolvedArgs.Add(ResolveTypeSyntax(arg, scope));
                    resType = ValidateAndInstantiateGenericSymbol(
                        h,
                        sym,
                        [.. ga],
                        resolvedArgs,
                        resType,
                        scope,
                        containingFunction);
                }

                if (sym is ConstantSymbol c && c.Value.Kind != ConstantValueKind.None &&
                    !(c.Parent != default && context.GetTypeSymbol(context.UnwrapAlias(c.Parent)) is { TypeKind: TypeKind.Trait }))
                    context.SetConstantValue(access, c.Value);
                context.SetExpressionType(access, resType);
                return resType;
            }

            if (deeperNamespaces.Count > 0)
            {
                namespaceChains[access] = deeperNamespaces;
                return TypeRef.Unresolved;
            }

            context.Diagnostics.ReportMemberNotFound(
                access.Identifier.Span,
                memberName,
                rawNsMatches[0].Name.Text,
                source: access.GetSource());
            return TypeRef.Error;
        }

        // Module-qualified namespace chain: ModA::Ns.Sub.Symbol or global::Ns.Symbol
        if (scopedNamespaceChains.TryGetValue(access.Expression, out var nsMatches))
        {
            var part = new SymbolPart(access.Identifier);
            var matchedModules = new List<(ResolutionContext Mod, SymbolEntry Entry)>();
            var deeperNamespaces = new List<(ResolutionContext Mod, NamespaceTrieNode Node)>();

            foreach (var (mod, nsNode) in nsMatches)
            {
                bool foundInThisMod = false;
                foreach (var entry in nsNode.GetSymbols(part))
                {
                    if (entry.Handle.ProjectId == mod.ProjectId)
                    {
                        matchedModules.Add((mod, entry));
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
                        var (mSpan, mSource) = ResolutionContext.GetSymbolDeclarationLocation(m.Entry.Symbol);
                        return new Diagnostics.AmbiguityCandidate(
                            ResolutionContext.GetQualifiedSymbolName(m.Entry.Symbol, m.Mod, includeModule: true),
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
                var (h, sym) = matchedModules[0].Entry;
                context.ResolvedTree.AddReference(access, h);
                if (sym is ConstantSymbol c && c.Value.Kind != ConstantValueKind.None &&
                    !(c.Parent != default && context.GetTypeSymbol(context.UnwrapAlias(c.Parent)) is { TypeKind: TypeKind.Trait }))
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

        // If receiver is an uncollapsed literal (or literal-tagged TypeVar), expose built-in const literal methods directly
        // or defer resolution until the literal receiver is collapsed.
        if (inference.HasActiveState)
            receiverType = inference.UnwrapLiteralTag(receiverType);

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

                var unwrappedOpRet = UnwrapArrowReturnType(opReturnType, receiverType);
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
        bool isStaticAccessOnType = access.Expression is TypeAsExpression or TypeExpression or SelfExpression;
        if (!isStaticAccessOnType)
        {
            if (access.Expression is NamedExpression namedExpr && namedExpr.Identifier.MatchingKind is not MatchingKeywordKind.This)
            {
                if (context.ResolvedTree.TryGetReference(namedExpr, out var namedH) &&
                    context.GetSymbol(namedH) is TypeSymbol or GenericParameterSymbol { ParameterKind: GenericParameterKind.Type })
                    isStaticAccessOnType = true;
                else if (receiverType.Kind == TypeRefKind.Resolved && receiverType.Handle is { } rh && context.GetTypeSymbol(rh) is { } ts && namedExpr.Identifier.Value == ts.Name.Text)
                    isStaticAccessOnType = true;
            }
            else if (access.Expression is ScopeResolutionExpression or MemberAccessExpression &&
                     context.ResolvedTree.TryGetReference(access.Expression, out var exprH) &&
                     context.GetSymbol(exprH) is TypeSymbol or GenericParameterSymbol { ParameterKind: GenericParameterKind.Type })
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

        DynSemanticType? pendingComposedDyn = null;
        for (int depth = 0; depth <= maxAutoDerefDepth; depth++)
        {
            var dynCheckTarget = currentType;
            while (dynCheckTarget.SpecialType is AliasSemanticType alDyn)
                dynCheckTarget = alDyn.TargetType;
            DynSemanticType? activeDyn = pendingComposedDyn ?? (dynCheckTarget.SpecialType as DynSemanticType);
            pendingComposedDyn = null;

            currentType = UnwrapAliasesAndDyn(currentType);

            if (TryResolveMemberOnReceiver(access, currentType, originalReceiverType, memberName, isStaticAccessOnType: false, scope, containingFunction, out var resolved))
                return resolved;

            if (activeDyn is { ComposedTypes.Count: > 0 })
            {
                for (int ci = 0; ci < activeDyn.ComposedTypes.Count; ci++)
                {
                    var compType = activeDyn.ComposedTypes[ci];
                    if (TryResolveMemberOnReceiver(access, UnwrapAliasesAndDyn(compType), originalReceiverType, memberName, isStaticAccessOnType: false, scope, containingFunction, out var compResolved))
                        return compResolved;
                }
            }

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
            var opRetDyn = opReturnType;
            DynSemanticType? foundComposedDyn = null;
            while (opRetDyn.SpecialType is AliasSemanticType or ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType or DynSemanticType)
            {
                if (opRetDyn.SpecialType is DynSemanticType dCand)
                {
                    if (dCand.ComposedTypes.Count > 0)
                        foundComposedDyn = dCand;
                    opRetDyn = dCand.TargetType;
                    continue;
                }
                opRetDyn = opRetDyn.SpecialType switch
                {
                    AliasSemanticType al => al.TargetType,
                    ReferenceSemanticType rf => rf.ElementType,
                    PointerSemanticType pt => pt.ElementType,
                    ManagedReferenceSemanticType mr => mr.ElementType,
                    _ => opRetDyn
                };
            }
            if (foundComposedDyn is null)
            {
                var curCheck = currentType;
                while (curCheck.SpecialType is AliasSemanticType or ReferenceSemanticType or PointerSemanticType or ManagedReferenceSemanticType or DynSemanticType)
                {
                    if (curCheck.SpecialType is DynSemanticType dc)
                    {
                        if (dc.ComposedTypes.Count > 0)
                            foundComposedDyn = dc;
                        curCheck = dc.TargetType;
                        continue;
                    }
                    curCheck = curCheck.SpecialType switch
                    {
                        AliasSemanticType al => al.TargetType,
                        ReferenceSemanticType rf => rf.ElementType,
                        PointerSemanticType pt => pt.ElementType,
                        ManagedReferenceSemanticType mr => mr.ElementType,
                        _ => curCheck
                    };
                }
            }
            pendingComposedDyn = foundComposedDyn;
            currentType = UnwrapArrowReturnType(opReturnType, currentType);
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

    /// <summary>
    /// Resolves tuple member field access: user-declared names on named tuples, or 1-based <c>item1..itemN</c> on unnamed tuples.
    /// </summary>
    private bool TryResolveTupleMemberAccess(
        MemberAccessExpression access,
        TupleSemanticType tuple,
        string memberName,
        out TypeRef resolvedType)
    {
        bool hasNamedElements = false;
        for (int i = 0; i < tuple.Elements.Count; i++)
        {
            if (tuple.Elements[i].Name is { } elemName)
            {
                hasNamedElements = true;
                if (string.Equals(elemName, memberName, StringComparison.Ordinal))
                {
                    context.ResolvedTree.AddTupleElementAccess(access, i);
                    resolvedType = tuple.Elements[i].Type;
                    return true;
                }
            }
        }

        if (!hasNamedElements && TryParseTupleItemIndex(memberName, tuple.Elements.Count, out int itemIdx))
        {
            context.ResolvedTree.AddTupleElementAccess(access, itemIdx);
            resolvedType = tuple.Elements[itemIdx].Type;
            return true;
        }

        resolvedType = TypeRef.Unresolved;
        return false;
    }


    /// <summary>Parses a 1-based unnamed tuple field name (<c>item1</c>.. <c>itemN</c>) into a 0-based index.</summary>
    private static bool TryParseTupleItemIndex(string memberName, int elementCount, out int zeroBasedIndex)
    {
        zeroBasedIndex = -1;
        if (memberName.Length < 5 || !memberName.StartsWith("item", StringComparison.Ordinal))
            return false;

        if (memberName[4] is < '1' or > '9')
            return false;

        if (!int.TryParse(memberName.AsSpan(4), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int oneBased) ||
            oneBased < 1 || oneBased > elementCount)
            return false;

        zeroBasedIndex = oneBased - 1;
        return true;
    }

    /// <summary>Unwraps leading <see cref="AliasSemanticType"/> and <see cref="DynSemanticType"/> layers for direct member access.</summary>
    private static TypeRef UnwrapAliasesAndDyn(TypeRef type)
    {
        while (type.SpecialType is AliasSemanticType or DynSemanticType or OpaqueSemanticType)
        {
            type = type.SpecialType switch
            {
                AliasSemanticType alias => alias.TargetType,
                DynSemanticType d => d.TargetType,
                OpaqueSemanticType op => op.TargetTrait,
                _ => type
            };
        }
        return type;
    }

    /// <summary>
    /// Unwraps <see cref="AliasSemanticType"/>, <see cref="DynSemanticType"/>, and at most one <see cref="ReferenceSemanticType"/>
    /// returned by an <c>Arrow</c>/<c>ArrowMut</c> operator.
    /// </summary>
    internal static TypeRef UnwrapArrowReturnType(TypeRef opReturnType, TypeRef? receiverType = null)
    {
        bool unwrapPointer = IsPointerArrowWrapper(receiverType);
        bool unwrappedIndirection = false;
        while (opReturnType.SpecialType is AliasSemanticType or DynSemanticType or OpaqueSemanticType ||
               (!unwrappedIndirection &&
                (opReturnType.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType ||
                 (unwrapPointer && opReturnType.SpecialType is PointerSemanticType))))
        {
            if (opReturnType.SpecialType is ReferenceSemanticType rf)
            {
                opReturnType = rf.ElementType;
                unwrappedIndirection = true;
            }
            else if (opReturnType.SpecialType is PointerSemanticType pt)
            {
                opReturnType = pt.ElementType;
                unwrappedIndirection = true;
            }
            else if (opReturnType.SpecialType is ManagedReferenceSemanticType mr)
            {
                opReturnType = mr.ElementType;
                unwrappedIndirection = true;
            }
            else
            {
                opReturnType = opReturnType.SpecialType switch
                {
                    AliasSemanticType al => al.TargetType,
                    DynSemanticType d => d.TargetType,
                    OpaqueSemanticType op => op.TargetTrait,
                    _ => opReturnType
                };
            }
        }
        return opReturnType;
    }

    private static bool IsPointerArrowWrapper(TypeRef? receiverType)
    {
        if (receiverType is not { } rec)
            return false;

        while (rec.SpecialType is AliasSemanticType or DynSemanticType)
        {
            rec = rec.SpecialType is AliasSemanticType al
                ? al.TargetType
                : ((DynSemanticType)rec.SpecialType!).TargetType;
        }

        return rec.SpecialType is PointerSemanticType;
    }

    /// <summary>
    /// Searches sum-type methods, explicit trait conformances, direct type hierarchy members, and visible extensions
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
                var declaredMethods = new List<FunctionSymbol>();
                if (sumType is not null)
                {
                    foreach (var methodHandle in sumType.Methods)
                    {
                        if (context.GetFunctionSymbol(methodHandle) is { } m && m.Name.Text == memberName)
                            declaredMethods.Add(m);
                    }
                }

                FunctionSymbol? declaredMethod = null;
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
                        declaredMethod = (FunctionSymbol)chosen.Symbol;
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

                    context.ResolvedTree.AddReference(access, FindHandle(declaredMethod));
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

                if (unionSemantic is { NamedVariants.Count: > 0 })
                {
                    for (int vi = 0; vi < unionSemantic.NamedVariants.Count; vi++)
                    {
                        var nv = unionSemantic.NamedVariants[vi];
                        if (nv.Name is not null && string.Equals(nv.Name, memberName, System.StringComparison.Ordinal))
                        {
                            if (!isUntagged)
                            {
                                context.Diagnostics.ReportTaggedUnionDirectFieldAccess(
                                    access.Identifier.Span,
                                    memberName,
                                    receiverType.ToDisplayString(context),
                                    access.GetSource());
                                resolvedType = TypeRef.Error;
                                return true;
                            }
                            resolvedType = nv.Type;
                            return true;
                        }
                    }
                }

                if (sumType is { UnionVariants.Count: > 0 })
                {
                    foreach (var uvHandle in sumType.UnionVariants)
                    {
                        if (context.GetUnionVariantSymbol(uvHandle) is { } uv && uv.Name.Text == memberName)
                        {
                            if (!isUntagged)
                            {
                                context.Diagnostics.ReportTaggedUnionDirectFieldAccess(
                                    access.Identifier.Span,
                                    memberName,
                                    receiverType.ToDisplayString(context),
                                    access.GetSource());
                                resolvedType = TypeRef.Error;
                                return true;
                            }

                            context.ResolvedTree.AddReference(access, uvHandle);
                            var variantType = uv.Type;
                            if (unwrapped.Handle is { } sumHandle && context.GetSymbol(sumHandle) is TypeSymbol sumTypeSym)
                            {
                                var recvSubst = BuildReceiverTypeSubstitutions(unwrapped, sumTypeSym);
                                if (recvSubst is not null && recvSubst.Count > 0)
                                    variantType = SubstituteTypeRef(variantType, recvSubst);
                            }
                            resolvedType = variantType;
                            return true;
                        }
                    }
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
            if (explicitConf.TraitType.Handle is { } confIfaceH)
            {
                var (ifaceMembers, ifaceAmbiguous, ifaceAmbiguities) = FindMembersInTypeHierarchy(confIfaceH, memberName, isExplicitTraitAccess: true, genericArity: memberGenericArity);
                if (ifaceAmbiguous && ifaceAmbiguities is not null)
                {
                    var ifaceSymObj = (Symbol?)context.GetTypeSymbol(confIfaceH) ?? context.GetSymbol(confIfaceH);
                    if (activeCallForCallee.TryGetValue(access, out var ifaceCallCtx) &&
                        ifaceAmbiguities.All(static s => s is FunctionSymbol))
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
                            BuildAmbiguityCandidates(ifaceAmbiguities, includeParamSignature: ifaceAmbiguities.All(static s => s is FunctionSymbol)));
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

                    var ifaceMemberHandle = FindHandle(ifaceMember);
                    Symbol targetMember = ifaceMember;
                    if (explicitConf.MethodMap.TryGetValue(ifaceMemberHandle, out var mappedImplH) &&
                        context.GetSymbol(mappedImplH) is { } mappedImpl)
                    {
                        targetMember = mappedImpl;
                    }

                    context.ResolvedTree.AddConformance(access, explicitConf);
                    context.ResolvedTree.AddReference(access, FindHandle(targetMember));
                    var retType = GetTypeFromSymbol(ifaceMember);
                    Dictionary<SymbolHandle, TypeRef> subst = [];
                    if (explicitConf.TraitType.SpecialType is GenericSemanticType ifaceGst &&
                        context.GetSymbol(confIfaceH) is TypeSymbol ifaceTs &&
                        ifaceTs.GenericParameters.Count == ifaceGst.TypeArguments.Count)
                    {
                        for (int i = 0; i < ifaceTs.GenericParameters.Count; i++)
                            subst[ifaceTs.GenericParameters[i]] = ifaceGst.TypeArguments[i];
                    }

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

                    var targetMemberOwnerH = targetMember switch
                    {
                        FunctionSymbol tm when tm.Parent is { } mp => context.UnwrapAlias(mp),
                        PropertySymbol tp when tp.Parent is { } pp => context.UnwrapAlias(pp),
                        _ => default
                    };
                    if (targetMemberOwnerH != default &&
                        targetMemberOwnerH != context.UnwrapAlias(confIfaceH))
                    {
                        if (context.GetTypeSymbol(targetMemberOwnerH) is { } targetOwnerTs &&
                            BuildReceiverTypeSubstitutions(unwrappedConfTarget, targetOwnerTs) is { Count: > 0 } ownerSubst)
                        {
                            foreach (var kv in ownerSubst)
                                subst[kv.Key] = kv.Value;
                        }
                        foreach (var kv in CollectBaseTypeSubstitutionsForMember(explicitConf.TraitType, targetMemberOwnerH))
                            subst[kv.Key] = kv.Value;
                    }

                    if (subst.Count > 0 || retType.ContainsSelfOrProjection())
                        retType = retType.Substitute(subst, unwrappedConfTarget, context);
                    if (access.GenericArguments is { Count: > 0 } expGenArgs)
                    {
                        var resolvedArgs = new List<TypeRef>(expGenArgs.Count);
                        foreach (var arg in expGenArgs)
                            resolvedArgs.Add(ResolveTypeSyntax(arg, scope));
                        retType = ValidateAndInstantiateGenericSymbol(
                            FindHandle(targetMember),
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

        // Resolve tuple element field access (.namedField on named tuples; .item1..itemN on unnamed tuples)
        if (!isStaticAccessOnType && receiverType.SpecialType is TupleSemanticType tupleRecv &&
            TryResolveTupleMemberAccess(access, tupleRecv, memberName, out resolvedType))
        {
            if (access.GenericArguments is { Count: > 0 } tupleElemGenArgs)
            {
                resolvedType = TryResolveGenericIndexer(access, resolvedType, [.. tupleElemGenArgs], scope, containingFunction, out var indexedTupleElem)
                    ? indexedTupleElem
                    : TypeRef.Error;
            }
            return true;
        }

        // Look up member on receiver type (filtering out TraitScoped methods)
        SymbolHandle? recvHandle = receiverType.Handle;
        if (recvHandle is null)
        {
            if (receiverType.SpecialType is ReferenceSemanticType refSemRecv)
            {
                string req = refSemRecv.IsOut ? KnownIntrinsics.OutReference : (refSemRecv.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference);
                if (context.DiscoveredIntrinsics.TryGet(req, out var refH))
                    recvHandle = refH;
            }
            else if (receiverType.SpecialType is PointerSemanticType ptrSemRecv)
            {
                string req = ptrSemRecv.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
                if (context.DiscoveredIntrinsics.TryGet(req, out var ptrH))
                    recvHandle = ptrH;
            }
            else if (receiverType.SpecialType is ManagedReferenceSemanticType mrefSemRecv)
            {
                string req = mrefSemRecv.IsMutable ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference;
                if (context.DiscoveredIntrinsics.TryGet(req, out var mrefH))
                    recvHandle = mrefH;
            }
            else if (receiverType.SpecialType is FunctionSemanticType fnRecv)
            {
                string reqFn = fnRecv.IsMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function;
                if (context.DiscoveredIntrinsics.TryGet(reqFn, out var fnH))
                    recvHandle = fnH;
                else if (context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null)
                    context.Diagnostics.ReportMissingIntrinsicForSyntax(access.Identifier.Span, fnRecv.IsMethod ? "method member access" : "function member access", reqFn, access.GetSource());
            }
        }

        if (recvHandle is not null)
        {
            bool isExplicitTraitAccess = access.Expression is TypeAsExpression;
            int genericArity = access.GenericArguments?.Count ?? 0;
            var (members, isAmbiguous, ambiguities) = FindMembersInTypeHierarchy(recvHandle.Value, memberName, isExplicitTraitAccess, genericArity);

            Symbol? member = null;
            if (isAmbiguous && ambiguities is not null)
            {
                var typeSymObj = (Symbol?)context.GetTypeSymbol(recvHandle.Value) ?? context.GetSymbol(recvHandle.Value);
                if (activeCallForCallee.TryGetValue(access, out var callCtx) &&
                    ambiguities.All(static s => s is FunctionSymbol))
                {
                    member = ResolveSiblingBaseCallCandidate(ambiguities, callCtx, isStaticAccessOnType && !isExplicitTraitAccess, access, typeSymObj?.Name.Text ?? receiverType.ToString(), scope, containingFunction);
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
                        BuildAmbiguityCandidates(ambiguities, includeParamSignature: ambiguities.All(static s => s is FunctionSymbol)));
                    resolvedType = TypeRef.Error;
                    return true;
                }
            }
            else if (members.Count > 0)
            {
                member = SelectDirectMemberCandidate(members, memberName, isStaticAccessOnType && !isExplicitTraitAccess, access, scope, containingFunction);
                if (member is null)
                {
                    resolvedType = TypeRef.Error;
                    return true;
                }
            }

            // Concrete variadic field unpacking (`obj.item1`, `obj.val2`, etc.)
            if (member is null && !isStaticAccessOnType && !isExplicitTraitAccess && receiverType.SpecialType is not TupleSemanticType)
            {
                if (TryResolveUnpackedVariadicFieldAccess(access, receiverType, recvHandle.Value, memberName, scope, containingFunction, out var unpackedFieldType))
                {
                    resolvedType = unpackedFieldType;
                    return true;
                }
            }

            if (member is not null)
            {
                if (member is FunctionSymbol method)
                {
                    bool isExistentialIfaceReceiver =
                        !isStaticAccessOnType &&
                        receiverType.Handle is { Kind: not SymbolKind.GenericParameter } rH &&
                        TypeRef.IsTraitHandle(context.UnwrapAlias(rH), context);

                    if (isExistentialIfaceReceiver)
                    {
                        var ifaceSym = context.GetSymbol(context.UnwrapAlias(receiverType.Handle!.Value));
                        string ifaceName = ifaceSym?.Name.Text ?? receiverType.ToDisplayString(context);
                        var dynBindings = FindDynAssociatedBindings(originalReceiverType) ?? FindDynAssociatedBindings(receiverType);

                        var effRet = Inference.ObjectSafetyValidator.SubstituteAssociatedBindings(context, method.ReturnType, dynBindings);
                        bool sigUsesSelf = effRet.ContainsSelfOrProjection() ||
                            method.Parameters.Skip(method.Flags.HasFlag(FunctionFlags.Static) ? 0 : 1)
                                .Any(pH => context.GetParameterSymbol(pH)?.Type is { } pt &&
                                    Inference.ObjectSafetyValidator.SubstituteAssociatedBindings(context, pt, dynBindings).ContainsSelfOrProjection());
                        if (sigUsesSelf)
                        {
                            context.Diagnostics.ReportDynSelfMethodCallNotAllowed(
                                access.Identifier.Span,
                                memberName,
                                ifaceName,
                                access.GetSource());
                            resolvedType = TypeRef.Error;
                            return true;
                        }

                        foreach (var gpH in method.GenericParameters)
                        {
                            var gpSym = context.GetGenericParameterSymbol(gpH);
                            if (gpSym is not null && gpSym.ParameterKind != GenericParameterKind.Lifetime)
                            {
                                context.Diagnostics.ReportTraitGenericMethodCallNotAllowed(
                                    access.Identifier.Span,
                                    memberName,
                                    ifaceName,
                                    gpSym.Name.Text,
                                    access.GetSource());
                                resolvedType = TypeRef.Error;
                                return true;
                            }
                        }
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

                context.ResolvedTree.AddReference(access, FindHandle(member));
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
                else if (member is UnionVariantSymbol uv)
                {
                    if (!ValidateStaticAccess(isMemberStatic: true))
                    {
                        resolvedType = TypeRef.Error;
                        return true;
                    }

                    if (!simpleAssignmentLhsTargets.Contains(access))
                    {
                        context.Diagnostics.ReportUnionVariantRequiresAssignment(
                            access.Identifier.Span,
                            memberName,
                            receiverType.ToDisplayString(context),
                            access.GetSource());
                        resolvedType = TypeRef.Error;
                        return true;
                    }

                    memberResultType = uv.Type;
                }

                var memberParentHandle = member switch
                {
                    FunctionSymbol ms when ms.Parent is { } mp => context.UnwrapAlias(mp),
                    FieldSymbol fs when fs.Parent is { } fp => context.UnwrapAlias(fp),
                    PropertySymbol ps when ps.Parent is { } pp => context.UnwrapAlias(pp),
                    EnumVariantSymbol evSym => context.UnwrapAlias(evSym.ContainingType),
                    UnionVariantSymbol uvSym => context.UnwrapAlias(uvSym.ContainingType),
                    _ => default
                };
                if (recvSubst is { Count: > 0 })
                {
                    memberResultType = memberResultType.Substitute(recvSubst, receiverType, context);
                }
                else if (context.GetGenericParameterSymbol(recvHandle.Value) is { } gpRecv)
                {
                    var subst = BuildConstraintMemberSubstitutions(gpRecv);
                    memberResultType = memberResultType.Substitute(subst, receiverType, context);
                }
                else if (memberParentHandle != default &&
                         context.UnwrapAlias(recvHandle.Value) != memberParentHandle)
                {
                    var inheritedSubst = CollectBaseTypeSubstitutionsForMember(receiverType, memberParentHandle);
                    memberResultType = memberResultType.Substitute(inheritedSubst, receiverType, context);
                }
                else if (memberResultType.ContainsSelfOrProjection() && !(inTraitConstantDefault && access.Expression is SelfExpression))
                {
                    var dynBindings = FindDynAssociatedBindings(originalReceiverType) ?? FindDynAssociatedBindings(receiverType);
                    var boundRet = Inference.ObjectSafetyValidator.SubstituteAssociatedBindings(context, memberResultType, dynBindings);
                    memberResultType = boundRet.ContainsSelfOrProjection()
                        ? boundRet.SubstituteSelf(receiverType, context)
                        : boundRet;
                }

                if (member is PropertySymbol propWithLts && propWithLts.GenericParameters.Count > 0)
                {
                    var propLtSubst = new Dictionary<SymbolHandle, TypeRef>(propWithLts.GenericParameters.Count);
                    var ltRef = originalReceiverType.SpecialType is ReferenceSemanticType origRef && origRef.Lifetime.Kind != LifetimeKind.None
                        ? origRef.Lifetime
                        : (receiverType.SpecialType is ReferenceSemanticType rRef && rRef.Lifetime.Kind != LifetimeKind.None ? rRef.Lifetime : LifetimeRef.Inferred);
                    foreach (var gpH in propWithLts.GenericParameters)
                    {
                        if (context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.Lifetime })
                            propLtSubst[gpH] = TypeRef.Lifetime(ltRef);
                    }
                    if (propLtSubst.Count > 0)
                        memberResultType = memberResultType.Substitute(propLtSubst, receiverType, context);
                }

                var specType = ApplyInheritedMethodReceiverDeduction(
                    access,
                    member,
                    memberParentHandle,
                    recvHandle.Value,
                    receiverType,
                    originalReceiverType,
                    isExplicitTraitAccess,
                    memberResultType);
                if (specType.IsError)
                {
                    resolvedType = TypeRef.Error;
                    return true;
                }
                memberResultType = specType;
                if (access.GenericArguments is { Count: > 0 } memGenArgs)
                {
                    bool memberAcceptsGenericArgs = member switch
                    {
                        FunctionSymbol ms => ms.GenericParameters.Count > 0,
                        TypeSymbol ts => ts.GenericParameters.Count > 0,
                        _ => false
                    };
                    if (memberAcceptsGenericArgs)
                    {
                        var resolvedArgs = new List<TypeRef>(memGenArgs.Count);
                        foreach (var arg in memGenArgs)
                            resolvedArgs.Add(ResolveTypeSyntax(arg, scope));
                        memberResultType = ValidateAndInstantiateGenericSymbol(
                            FindHandle(member),
                            member,
                            [.. memGenArgs],
                            resolvedArgs,
                            memberResultType,
                            scope,
                            containingFunction);
                    }
                    else
                    {
                        var fieldBaseType = FinalizeMethodMemberAccess(
                            access,
                            member,
                            receiverType,
                            memberResultType,
                            isTypeAccess: isStaticAccessOnType,
                            scope,
                            containingFunction);
                        resolvedType = TryResolveGenericIndexer(access, fieldBaseType, [.. memGenArgs], scope, containingFunction, out var indexedResult)
                            ? indexedResult
                            : TypeRef.Error;
                        return true;
                    }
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
                currentType = UnwrapArrowReturnType(mutRet, currentType);
                continue;
            }

            updatedHops.Add(hop);
            currentType = UnwrapArrowReturnType(hop.RawReturnType, currentType);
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
    private Dictionary<SymbolHandle, TypeRef>? BuildReceiverTypeSubstitutions(TypeRef receiverType, TypeSymbol recvTs)
    {
        if (recvTs.GenericParameters.Count == 0)
            return null;

        if (receiverType.SpecialType is GenericSemanticType recvGst &&
            recvGst.TypeArguments.Count > 0)
        {
            bool hasVariadic = (context.GetSymbol(recvTs.GenericParameters[^1]) as GenericParameterSymbol)?.IsVariadic == true;
            if (hasVariadic &&
                ResolutionContext.BuildGenericSubstitutionForVariadic(context, recvTs.GenericParameters, recvGst.TypeArguments) is { } variadicSubst)
            {
                return variadicSubst;
            }

            int count = System.Math.Min(recvTs.GenericParameters.Count, recvGst.TypeArguments.Count);
            var subst = new Dictionary<SymbolHandle, TypeRef>(count);
            for (int i = 0; i < count; i++)
                subst[recvTs.GenericParameters[i]] = recvGst.TypeArguments[i];
            return subst;
        }

        if (receiverType.SpecialType is TupleSemanticType &&
            recvTs.GenericParameters.Count == 1 &&
            context.GetGenericParameterSymbol(recvTs.GenericParameters[0]) is { IsVariadic: true })
        {
            return new Dictionary<SymbolHandle, TypeRef> { [recvTs.GenericParameters[0]] = receiverType };
        }

        TypeRef? singleArg = receiverType.SpecialType switch
        {
            OptionalSemanticType opt => opt.ElementType,
            ReferenceSemanticType rf => rf.ElementType,
            ManagedReferenceSemanticType mr => mr.ElementType,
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

        SymbolHandle? extLookupTarget = receiverType.SpecialType is null or GenericSemanticType &&
                                        receiverType.Handle is { Kind: not SymbolKind.GenericParameter } recvExtH
            ? context.UnwrapAlias(recvExtH)
            : null;
        var extCandidates = GetCandidateExtensionsForTarget(extLookupTarget);
        for (int ei = 0; ei < extCandidates.Count; ei++)
        {
            var ext = extCandidates[ei];
            // GetAllVisibleExtensions already filters referenced projects to Public extensions,
            // so any Internal extension yielded here belongs to the current project.
            scratchExtSubs.Clear();
            if (!TryUnifyExtensionTarget(ext.TargetTypeRef, receiverType, ext.GenericParameters, scratchExtSubs))
                continue;

            Dictionary<SymbolHandle, TypeRef>? typeArgs = null;
            Dictionary<SymbolHandle, TypeRef> GetTypeArgs() => typeArgs ??= new Dictionary<SymbolHandle, TypeRef>(scratchExtSubs);

            bool foundMethod = false;
            Symbol? fallbackInstanceCandidate = null;
            foreach (var mH in ext.Methods)
            {
                if (context.GetFunctionSymbol(mH) is { } m && m.Name.MatchesText(memberName))
                {
                    if (m.Flags.HasFlag(FunctionFlags.TraitScoped))
                        continue;

                    bool hasReceiver = m.Parameters.Count > 0 &&
                        context.GetParameterSymbol(m.Parameters[0])?.IsReceiver == true &&
                        !m.Flags.HasFlag(FunctionFlags.Static);

                    if (isStaticAccessOnType)
                    {
                        if (!hasReceiver)
                        {
                            matching.Add((ext, m, GetTypeArgs()));
                            foundMethod = true;
                        }
                        else
                        {
                            fallbackInstanceCandidate ??= m;
                        }
                    }
                    else if (hasReceiver)
                    {
                        matching.Add((ext, m, GetTypeArgs()));
                        foundMethod = true;
                    }
                }
            }

            if (!foundMethod && fallbackInstanceCandidate is not null)
                matching.Add((ext, fallbackInstanceCandidate, GetTypeArgs()));

            if (!foundMethod && fallbackInstanceCandidate is null)
            {
                foreach (var pH in ext.Properties)
                {
                    if (context.GetPropertySymbol(pH) is { } p && p.Name.MatchesText(memberName))
                    {
                        if (p.Flags.HasFlag(FunctionFlags.TraitScoped))
                            continue;

                        bool isPropStatic = p.Flags.HasFlag(FunctionFlags.Static);
                        if (isStaticAccessOnType == isPropStatic)
                        {
                            matching.Add((ext, p, GetTypeArgs()));
                            break;
                        }
                    }
                }
            }
        }

        if (matching.Count == 0)
            return null;

        if (matching.Count > 1)
        {
            // Prefer extensions explicitly imported via `using extension Ns for Type;` in active scopes.
            List<(ExtensionSymbol Extension, Symbol Member, Dictionary<SymbolHandle, TypeRef> TypeArgs)>? importedMatches = null;
            for (Scope? cur = scope; cur is not null; cur = cur.Parent)
            {
                if (cur.ExtensionImports.Count == 0)
                    continue;
                foreach (var (nsNode, targetSyntax) in cur.ExtensionImports)
                {
                    var parts = new List<string>();
                    for (NamespaceTrieNode? n = nsNode; n is not null && n.Parent is not null; n = n.Parent)
                        parts.Add(n.Name.Text);
                    parts.Reverse();
                    string impNs = string.Join(".", parts);
                    TypeRef? targetFilter = targetSyntax is not null ? ResolveTypeSyntax(targetSyntax, cur, reportDiagnostics: false) : null;
                    for (int mi = 0; mi < matching.Count; mi++)
                    {
                        var extNs = matching[mi].Extension.EnclosingScope.GetNamespacePath();
                        if (!string.Equals(extNs, impNs, System.StringComparison.Ordinal))
                            continue;
                        if (targetFilter is { IsResolved: true } tf &&
                            !tf.IsAssignableFrom(receiverType, context) &&
                            !receiverType.IsAssignableFrom(tf, context))
                            continue;
                        importedMatches ??= [];
                        if (!importedMatches.Contains(matching[mi]))
                            importedMatches.Add(matching[mi]);
                    }
                }
            }
            if (importedMatches is { Count: > 0 } && importedMatches.Count < matching.Count)
                matching = importedMatches;
        }

        var chosenEntry = matching[0];
        if (matching.Count > 1)
        {
            if (activeCallForCallee.TryGetValue(access, out var callCtx) &&
                matching.All(static m => m.Member is FunctionSymbol))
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
                    BuildAmbiguityCandidates(matching.Select(m => m.Member), includeParamSignature: matching.All(static m => m.Member is FunctionSymbol)));
                return TypeRef.Error;
            }
        }

        var (matchedExt, matchedMember, matchedArgs) = chosenEntry;
        context.ResolvedTree.AddReference(access, FindHandle(matchedMember));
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
    /// optionals, functions/methods, and concrete types) against <paramref name="actualType"/> and validates extension generic constraints.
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
        return TryUnifyExtensionTargetCore(context, targetPattern, actualType, genericParams, typeArgs) &&
               ValidateExtensionTargetConstraints(context, genericParams, typeArgs);
    }

    private static bool TryUnifyExtensionTargetCore(
        ResolutionContext context,
        TypeRef targetPattern,
        TypeRef actualType,
        IReadOnlyList<SymbolHandle> genericParams,
        Dictionary<SymbolHandle, TypeRef> typeArgs)
    {
        if (targetPattern.SpecialType is null && actualType.SpecialType is null &&
            targetPattern.Handle is { Kind: not SymbolKind.GenericParameter } concreteTargetH &&
            actualType.Handle is { } concreteActualH &&
            concreteTargetH != concreteActualH)
        {
            return false;
        }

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
                   TryUnifyExtensionTargetCore(context, targetSlice.ElementType, actualSlice.ElementType, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is GenericSemanticType targetSliceGen &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceGenH) &&
            context.UnwrapAlias(targetSliceGen.TargetHandle) == sliceGenH &&
            actualType.SpecialType is SliceSemanticType actualSliceForGen &&
            targetSliceGen.TypeArguments.Count >= 1)
        {
            return TryUnifyExtensionTargetCore(context, targetSliceGen.TypeArguments[0], actualSliceForGen.ElementType, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is ArraySemanticType targetArr &&
            actualType.SpecialType is ArraySemanticType actualArr)
        {
            return targetArr.Dimension == actualArr.Dimension &&
                   TryUnifyExtensionTargetCore(context, targetArr.ElementType, actualArr.ElementType, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is GenericSemanticType targetArrGen &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrGenH) &&
            context.UnwrapAlias(targetArrGen.TargetHandle) == arrGenH &&
            actualType.SpecialType is ArraySemanticType actualArrForGen &&
            targetArrGen.TypeArguments.Count >= 1)
        {
            return TryUnifyExtensionTargetCore(context, targetArrGen.TypeArguments[0], actualArrForGen.ElementType, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is PointerSemanticType targetPtr &&
            actualType.SpecialType is PointerSemanticType actualPtr)
        {
            return targetPtr.IsMutable == actualPtr.IsMutable &&
                   TryUnifyExtensionTargetCore(context, targetPtr.ElementType, actualPtr.ElementType, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is ReferenceSemanticType targetRef &&
            actualType.SpecialType is ReferenceSemanticType actualRef)
        {
            return targetRef.IsMutable == actualRef.IsMutable &&
                   TryUnifyExtensionTargetCore(context, targetRef.ElementType, actualRef.ElementType, genericParams, typeArgs);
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
                    if (!TryUnifyExtensionTargetCore(context, targetGst.TypeArguments[i], actualGst.TypeArguments[i], genericParams, typeArgs))
                        return false;
                }

                var tailElems = new List<TupleElement>(actualGst.TypeArguments.Count - fixedCount);
                for (int i = fixedCount; i < actualGst.TypeArguments.Count; i++)
                    tailElems.Add(new TupleElement(actualGst.TypeArguments[i], null));

                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH);
                var tailTuple = TypeRef.Tuple(tailElems, tupH != default ? tupH : null);
                return TryUnifyExtensionTargetCore(context, targetGst.TypeArguments[^1], tailTuple, genericParams, typeArgs);
            }

            if (targetGst.TypeArguments.Count != actualGst.TypeArguments.Count)
                return false;

            for (int i = 0; i < targetGst.TypeArguments.Count; i++)
            {
                if (!TryUnifyExtensionTargetCore(context, targetGst.TypeArguments[i], actualGst.TypeArguments[i], genericParams, typeArgs))
                    return false;
            }

            return true;
        }

        if (targetPattern.SpecialType is GenericSemanticType intrinsicGen)
        {
            return TryUnifyIntrinsicGenericExtensionTarget(context, targetPattern, intrinsicGen, actualType, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is OptionalSemanticType targetOpt &&
            actualType.SpecialType is OptionalSemanticType actualOpt)
        {
            return TryUnifyExtensionTargetCore(context, targetOpt.ElementType, actualOpt.ElementType, genericParams, typeArgs);
        }

        if (targetPattern.SpecialType is TupleSemanticType targetTup &&
            actualType.SpecialType is TupleSemanticType actualTup)
        {
            bool hasVariadicLast = targetTup.Elements.Count > 0 &&
                targetTup.Elements[^1].Type.Handle is { Kind: SymbolKind.GenericParameter } varGpH &&
                genericParams.Contains(varGpH) &&
                context.GetGenericParameterSymbol(varGpH) is { IsVariadic: true };

            if (hasVariadicLast)
            {
                int fixedCount = targetTup.Elements.Count - 1;
                if (actualTup.Elements.Count < fixedCount)
                    return false;

                for (int i = 0; i < fixedCount; i++)
                {
                    if (!TryUnifyExtensionTargetCore(context, targetTup.Elements[i].Type, actualTup.Elements[i].Type, genericParams, typeArgs))
                        return false;
                }

                var tailElems = new List<TupleElement>(actualTup.Elements.Count - fixedCount);
                for (int i = fixedCount; i < actualTup.Elements.Count; i++)
                    tailElems.Add(actualTup.Elements[i]);

                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH);
                var tailTuple = TypeRef.Tuple(tailElems, tupH != default ? tupH : null);
                return TryUnifyExtensionTargetCore(context, targetTup.Elements[^1].Type, tailTuple, genericParams, typeArgs);
            }

            if (targetTup.Elements.Count != actualTup.Elements.Count)
                return false;

            for (int i = 0; i < targetTup.Elements.Count; i++)
            {
                if (!TryUnifyExtensionTargetCore(context, targetTup.Elements[i].Type, actualTup.Elements[i].Type, genericParams, typeArgs))
                    return false;
            }

            return true;
        }

        if (targetPattern.SpecialType is FunctionSemanticType targetFn &&
            actualType.SpecialType is FunctionSemanticType actualFn &&
            targetFn.IsMethod == actualFn.IsMethod &&
            targetFn.ParameterTypes.Count == actualFn.ParameterTypes.Count)
        {
            if (!TryUnifyExtensionTargetCore(context, targetFn.ReturnType, actualFn.ReturnType, genericParams, typeArgs))
                return false;
            for (int i = 0; i < targetFn.ParameterTypes.Count; i++)
            {
                if (!TryUnifyExtensionTargetCore(context, targetFn.ParameterTypes[i], actualFn.ParameterTypes[i], genericParams, typeArgs))
                    return false;
            }
            return true;
        }

        if (targetPattern.Handle is { } targetH && actualType.Handle is { } actualH)
        {
            return targetH == actualH;
        }

        return targetPattern.Equals(actualType);
    }

    private static bool TryUnifyIntrinsicGenericExtensionTarget(
        ResolutionContext context,
        TypeRef targetPattern,
        GenericSemanticType targetGst,
        TypeRef actualType,
        IReadOnlyList<SymbolHandle> genericParams,
        Dictionary<SymbolHandle, TypeRef> typeArgs)
    {
        var targetH = context.UnwrapAlias(targetPattern.Handle ?? targetGst.TargetHandle);

        if (actualType.SpecialType is PointerSemanticType actualPtr &&
            context.DiscoveredIntrinsics.TryGet(actualPtr.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer, out var ptrH) &&
            targetH == context.UnwrapAlias(ptrH) &&
            targetGst.TypeArguments.Count == 1)
        {
            return TryUnifyExtensionTargetCore(context, targetGst.TypeArguments[0], actualPtr.ElementType, genericParams, typeArgs);
        }

        if (actualType.SpecialType is ReferenceSemanticType actualRef &&
            context.DiscoveredIntrinsics.TryGet(actualRef.IsOut ? KnownIntrinsics.OutReference : (actualRef.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference), out var refH) &&
            targetH == context.UnwrapAlias(refH) &&
            targetGst.TypeArguments.Count == 1)
        {
            return TryUnifyExtensionTargetCore(context, targetGst.TypeArguments[0], actualRef.ElementType, genericParams, typeArgs);
        }

        if (actualType.SpecialType is ManagedReferenceSemanticType actualMRef &&
            context.DiscoveredIntrinsics.TryGet(actualMRef.IsMutable ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference, out var mrefH) &&
            targetH == context.UnwrapAlias(mrefH) &&
            targetGst.TypeArguments.Count == 1)
        {
            return TryUnifyExtensionTargetCore(context, targetGst.TypeArguments[0], actualMRef.ElementType, genericParams, typeArgs);
        }

        if (actualType.SpecialType is OptionalSemanticType actualOpt &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH) &&
            targetH == context.UnwrapAlias(optH) &&
            targetGst.TypeArguments.Count == 1)
        {
            return TryUnifyExtensionTargetCore(context, targetGst.TypeArguments[0], actualOpt.ElementType, genericParams, typeArgs);
        }

        return false;
    }

    /// <summary>
    /// Validates that all bound generic arguments in <paramref name="typeArgs"/> satisfy the <c>Sized</c>, <c>Unsized</c>, <c>Layout</c>,
    /// and trait constraints declared on <paramref name="genericParams"/>.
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
        if (genericParams.Count == 0 || typeArgs.Count == 0)
            return true;

        foreach (var gpH in genericParams)
        {
            if (!typeArgs.TryGetValue(gpH, out var boundArg))
                continue;
            if (context.GetGenericParameterSymbol(gpH) is not { } gpSym)
                continue;

            bool hasUnsizedOrLayout = !gpSym.RequiresSized(context);
            if (gpSym.RequiresUnsized(context) && !boundArg.IsKnownUnsized(context))
                return false;
            if (gpSym.RequiresUnmanaged(context) &&
                (DeclarationResolutionPass.IsManagedType(context, boundArg) ||
                 (boundArg.Handle is { Kind: SymbolKind.GenericParameter } bGpH &&
                  context.GetGenericParameterSymbol(bGpH) is { } bGp &&
                  !bGp.RequiresUnmanaged(context))))
                return false;
            if (gpSym.RequiresManaged(context) && !DeclarationResolutionPass.IsManagedType(context, boundArg))
                return false;

            foreach (var tb in gpSym.TraitBounds)
            {
                if (tb.Polarity != EishoCodec.TraitBoundPolarity.Negative || tb.Trait.Handle is not { } negH)
                    continue;
                var unwrappedNeg = context.UnwrapAlias(negH);
                if (context.DiscoveredIntrinsics.TryGetKind(unwrappedNeg, out var nk) && nk is IntrinsicTypeKind.Sized or IntrinsicTypeKind.Managed)
                    continue;

                var negSolver = new Inference.TraitSolver(context);
                if (negSolver.ProveNegative(boundArg, unwrappedNeg) != Inference.TraitSolveStatus.Satisfied)
                    return false;
            }

            foreach (var constraint in gpSym.Constraints)
            {
                if (!constraint.IsResolved || constraint.Handle is not { } cH)
                    continue;

                if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH) && cH == sizedH)
                {
                    if (!boundArg.IsSized(context))
                        return false;
                    continue;
                }

                var effectiveConstraint = typeArgs.Count > 0 ? constraint.Substitute(typeArgs) : constraint;
                if (boundArg.SpecialType is PackIndexSemanticType packIdx)
                {
                    // A pack element `TElements...[N]` inherits the pack parameter's own constraints.
                    var packTarget = packIdx.PackType;
                    if (context.CheckGenericConstraint(packTarget, effectiveConstraint, scope: null, containingFunction: default).Status == ResolutionContext.GenericConstraintCheckStatus.Satisfied)
                        continue;
                    if (effectiveConstraint.Handle is { } effH &&
                        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structH) &&
                        effH == structH &&
                        !DeclarationResolutionPass.IsManagedType(context, packTarget))
                        continue;
                    return false;
                }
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

        targetType = UnwrapArrowReturnType(opReturnType, receiverType);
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
                string req = rSem.IsOut ? KnownIntrinsics.OutReference : (rSem.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference);
                if (context.DiscoveredIntrinsics.TryGet(req, out var refH))
                    handle = refH;
            }
            else if (type.SpecialType is PointerSemanticType pSem)
            {
                string req = pSem.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
                if (context.DiscoveredIntrinsics.TryGet(req, out var ptrH))
                    handle = ptrH;
            }
            else if (type.SpecialType is ManagedReferenceSemanticType mSem)
            {
                string req = mSem.IsMutable ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference;
                if (context.DiscoveredIntrinsics.TryGet(req, out var mrefH))
                    handle = mrefH;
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
        else if (type.SpecialType is ManagedReferenceSemanticType mrefSem && operandTypeSym is TypeSymbol tsMref && tsMref.GenericParameters.Count == 1)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef> { [tsMref.GenericParameters[0]] = mrefSem.ElementType };
        }
        else if (type.SpecialType is GenericSemanticType gst && operandTypeSym is TypeSymbol tsGen && tsGen.GenericParameters.Count == gst.TypeArguments.Count)
        {
            typeArgs = new Dictionary<SymbolHandle, TypeRef>();
            for (int i = 0; i < tsGen.GenericParameters.Count; i++)
                typeArgs[tsGen.GenericParameters[i]] = gst.TypeArguments[i];
        }

        if (TryGetOperatorsForType(context, operatorKind, type, out var candidates))
        {
            var typeScope = GetOwnedScope(operandTypeSym);
            IReadOnlyList<TypeRef> baseTypes = operandTypeSym switch
            {
                TypeSymbol ts => ts.BaseTypes,
                _ => []
            };

            bool IsOperandMutableForReceiver(FunctionSymbol? candidateMethod)
            {
                if (candidateMethod is not null && candidateMethod.Parameters.Count > 0 &&
                    context.GetParameterSymbol(candidateMethod.Parameters[0]) is { } p && p.IsReceiver)
                {
                    bool requiresMut = IsMutableReceiverKind(p.ReceiverKind);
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
                var ifaceSym = context.GetTypeSymbol(cand.TraitHandle);
                if (ifaceSym is null)
                    continue;

                // 1. Search method on operandTypeSym
                foreach (var sym in typeScope.Symbols.Values)
                {
                    if (sym is FunctionSymbol method)
                    {
                        bool isCandidate = false;
                        if (method.Flags.HasFlag(FunctionFlags.TraitScoped))
                        {
                            if (method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name))
                                isCandidate = true;
                        }
                        else if (baseTypes.Any(b => b.Handle == cand.TraitHandle))
                        {
                            if (context.GetFunctionSymbol(cand.MethodHandle) is { } opMethod &&
                                method.Name.MatchesName(opMethod.Name))
                            {
                                isCandidate = true;
                            }
                        }

                        if (isCandidate && IsOperandMutableForReceiver(method))
                        {
                            var rawRet = method.ReturnType;
                            elemType = typeArgs is not null ? SubstituteTypeRef(rawRet, typeArgs) : rawRet;
                            arrowMethodHandle = FindHandle(method);
                            return true;
                        }
                    }
                }

                // 2. If implemented via trait / inheritance, resolve using cand.MethodHandle and map trait type arguments
                if (TypeRef.IsSubtypeOf(handle.Value, cand.TraitHandle, context))
                {
                    if (context.GetFunctionSymbol(cand.MethodHandle) is { } m)
                    {
                        var confs = new List<TraitConformance>();
                        context.CollectConformancesForTarget(context.UnwrapAlias(handle.Value), confs);
                        var matchedConf = confs.OrderBy(c => c.InheritedFromTypeHandle is not null)
                            .FirstOrDefault(c => context.UnwrapAlias(c.TraitHandle) == context.UnwrapAlias(cand.TraitHandle));
                        var boundMethodH = matchedConf is not null && matchedConf.MethodMap.TryGetValue(cand.MethodHandle, out var mappedMethodH)
                            ? mappedMethodH
                            : cand.MethodHandle;
                        var checkMethod = context.GetFunctionSymbol(boundMethodH) ?? m;
                        if (!IsOperandMutableForReceiver(checkMethod))
                            continue;

                        Dictionary<SymbolHandle, TypeRef>? candTypeArgs = typeArgs;
                        if (ifaceSym.GenericParameters.Count > 0)
                        {
                            candTypeArgs = new Dictionary<SymbolHandle, TypeRef>();
                            var matchingBase = baseTypes.FirstOrDefault(b => b.Handle == cand.TraitHandle);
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
    private static readonly Dictionary<SymbolHandle, TypeRef> EmptyMemberTypeArgs = [];

    private Dictionary<SymbolHandle, TypeRef> CollectBaseTypeSubstitutionsForMember(TypeRef receiverType, SymbolHandle targetOwnerHandle)
    {
        if (receiverType.Handle is { } quickH &&
            context.UnwrapAlias(quickH) == targetOwnerHandle &&
            receiverType.SpecialType is not GenericSemanticType)
        {
            return EmptyMemberTypeArgs;
        }

        Dictionary<SymbolHandle, TypeRef>? result = null;
        HashSet<SymbolHandle>? visited = null;

        void Visit(TypeRef t, Dictionary<SymbolHandle, TypeRef> parentArgs)
        {
            if (t.Handle is not { } rawH)
                return;

            var h = context.UnwrapAlias(rawH);
            if (visited is not null)
            {
                if (!visited.Add(h))
                    return;
            }
            else if (h != targetOwnerHandle)
            {
                visited = [h];
            }

            var sym = context.GetSymbol(h);
            IReadOnlyList<SymbolHandle> gps = sym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                _ => []
            };
            Dictionary<SymbolHandle, TypeRef> subst = parentArgs;
            if (t.SpecialType is GenericSemanticType gst && gps.Count == gst.TypeArguments.Count && gps.Count > 0)
            {
                subst = parentArgs.Count == 0
                    ? new Dictionary<SymbolHandle, TypeRef>(gps.Count)
                    : new Dictionary<SymbolHandle, TypeRef>(parentArgs);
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
                _ => []
            };
            for (int bi = 0; bi < bases.Count; bi++)
                Visit(bases[bi], subst);
        }

        Visit(receiverType, EmptyMemberTypeArgs);
        return result ?? EmptyMemberTypeArgs;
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
            var callableEntries = new List<CallableOverloadEntry>(members.Count);
            for (int mi = 0; mi < members.Count; mi++)
            {
                if (members[mi] is FunctionSymbol)
                    callableEntries.Add(new CallableOverloadEntry(members[mi]));
            }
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

        var unique = new List<Symbol>(members.Count);
        for (int mi = 0; mi < members.Count; mi++)
        {
            var m = members[mi];
            var mh = FindHandle(m);
            bool seen = false;
            for (int ui = 0; ui < unique.Count; ui++)
            {
                if (FindHandle(unique[ui]) == mh) { seen = true; break; }
            }
            if (!seen) unique.Add(m);
        }
        if (unique.Count > 1)
        {
            bool allFn = true;
            for (int ui = 0; ui < unique.Count; ui++)
            {
                if (unique[ui] is not FunctionSymbol) { allFn = false; break; }
            }
            context.Diagnostics.ReportAmbiguousSymbolReference(
                access.Identifier.Span,
                memberName,
                isCall: false,
                BuildAmbiguityCandidates(unique, includeParamSignature: allFn),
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
    /// <param name="isExplicitTraitAccess">Whether trait-scoped members should be included.</param>
    /// <param name="genericArity">The explicit generic arity at the access site, or <c>0</c>.</param>
    /// <returns>The matched member (if unambiguous), an ambiguity flag, and any competing ambiguity candidates.</returns>
    private static IReadOnlyList<SymbolEntry> LookupScopeMembersIncludingGenericCallables(Scope scope, string memberName, int genericArity)
    {
        var syms = scope.GetLocalSymbols(new SymbolPart(memberName, genericArity));
        if (syms.Count == 0 && genericArity > 0)
        {
            var zeroArity = scope.GetLocalSymbols(new SymbolPart(memberName));
            if (zeroArity.Count > 0)
                return zeroArity;
            // Generic callables with inferred lifetime/default parameters may be registered under total arity > explicit turbofish count.
            return scope.GetLocalCallableSymbolsAnyArity(memberName);
        }

        if (genericArity == 0)
        {
            if (syms.Count == 0)
                return scope.GetLocalCallableSymbolsAnyArity(memberName);

            if (syms.Any(static s => s.Symbol is FunctionSymbol))
            {
                var anyArityCallables = scope.GetLocalCallableSymbolsAnyArity(memberName);
                if (anyArityCallables.Count > 0)
                {
                    List<SymbolEntry>? merged = null;
                    for (int i = 0; i < anyArityCallables.Count; i++)
                    {
                        var cand = anyArityCallables[i];
                        if (!syms.Contains(cand))
                        {
                            merged ??= [.. syms];
                            merged.Add(cand);
                        }
                    }
                    if (merged is not null)
                        return merged;
                }
            }
        }

        return syms;
    }

    private (Symbol? Member, bool IsAmbiguous, List<Symbol>? Ambiguities) FindMemberInTypeHierarchy(
        SymbolHandle typeHandle,
        string memberName,
        bool isExplicitTraitAccess,
        int genericArity = 0)
    {
        var (members, isAmbiguous, ambiguities) = FindMembersInTypeHierarchy(typeHandle, memberName, isExplicitTraitAccess, genericArity);
        return (members.Count > 0 ? members[0] : null, isAmbiguous, ambiguities);
    }

    /// <summary>
    /// Searches <paramref name="typeHandle"/>'s direct scope and then its linearized base hierarchy (or generic constraints)
    /// for accessible members matching <paramref name="memberName"/> and <paramref name="genericArity"/>, detecting sibling ambiguities.
    /// </summary>
    /// <param name="typeHandle">The receiver type or generic parameter handle.</param>
    /// <param name="memberName">The member name to find.</param>
    /// <param name="isExplicitTraitAccess">Whether trait-scoped members should be included.</param>
    /// <param name="genericArity">The explicit generic arity at the access site, or <c>0</c>.</param>
    /// <returns>The matched members (if unambiguous), an ambiguity flag, and any competing symbols across non-shadowed bases.</returns>
    private (IReadOnlyList<Symbol> Members, bool IsAmbiguous, List<Symbol>? Ambiguities) FindMembersInTypeHierarchy(
        SymbolHandle typeHandle,
        string memberName,
        bool isExplicitTraitAccess,
        int genericArity = 0)
    {
        typeHandle = context.UnwrapAlias(typeHandle);
        var typeSymObj = (Symbol?)context.GetTypeSymbol(typeHandle) ?? context.GetSymbol(typeHandle);
        if (typeSymObj is null)
            return ([], false, null);

        if (typeSymObj is not GenericParameterSymbol)
        {
            var recvScope = GetOwnedScope(typeSymObj);
            var directSyms = LookupScopeMembersIncludingGenericCallables(recvScope, memberName, genericArity);
            var directAccessible = FilterAccessibleMemberEntries(directSyms, isExplicitTraitAccess);

            if (directAccessible.Count > 0)
                return (directAccessible, false, null);
        }

        IReadOnlyList<SymbolHandle> bases = typeSymObj switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            _ => []
        };

        if (bases.Count <= 1)
        {
            IReadOnlyList<TypeRef> fallbackBases = typeSymObj switch
            {
                TypeSymbol ts => ts.BaseTypes,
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
            void AddTraitAndLinearBases(SymbolHandle constraintH)
            {
                var unwrapped = context.UnwrapAlias(constraintH);
                var sym = context.GetSymbol(unwrapped);
                bool constraintIsNonTrait = sym is TypeSymbol { TypeKind: not TypeKind.Trait };
                bool skipInheritedNonInherit = constraintIsNonTrait && !context.IsSealedConcreteType(unwrapped);

                if (!gpBases.Contains(unwrapped))
                    gpBases.Add(unwrapped);
                IReadOnlyList<SymbolHandle> lin = sym switch
                {
                    TypeSymbol ts => ts.LinearizedBases,
                    _ => []
                };
                foreach (var lb in lin)
                {
                    var uLb = context.UnwrapAlias(lb);
                    if (skipInheritedNonInherit && context.IsNonInheritTrait(uLb))
                        continue;
                    if (!gpBases.Contains(uLb))
                        gpBases.Add(uLb);
                }
            }

            foreach (var c in gpSym.Constraints)
            {
                if (c.Handle is { } ch)
                    AddTraitAndLinearBases(ch);
            }
            bases = gpBases;
        }

        if (bases.Count <= 1)
            return ([], false, null);

        bool allowTraitBaseLookup = isExplicitTraitAccess ||
            typeSymObj is GenericParameterSymbol ||
            typeSymObj is TypeSymbol { TypeKind: TypeKind.Trait };

        var candidateBases = new List<(SymbolHandle BaseHandle, IReadOnlyList<Symbol> Members)>();
        foreach (var bh in bases.Skip(1))
        {
            var unwrappedBh = context.UnwrapAlias(bh);
            var bSym = (Symbol?)context.GetTypeSymbol(unwrappedBh) ?? context.GetSymbol(unwrappedBh);
            if (bSym is null)
                continue;

            bool isTraitBase = bSym is TypeSymbol { TypeKind: TypeKind.Trait };
            if (isTraitBase && !allowTraitBaseLookup)
                continue;

            var bScope = GetOwnedScope(bSym);
            var bSyms = LookupScopeMembersIncludingGenericCallables(bScope, memberName, genericArity);
            var bAccessible = FilterAccessibleMemberEntries(bSyms, isExplicitTraitAccess);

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
        var nonShadowed = new List<(SymbolHandle BaseHandle, IReadOnlyList<Symbol> Members)>(candidateBases.Count);
        for (int i = 0; i < candidateBases.Count; i++)
        {
            var c1 = candidateBases[i];
            bool shadowed = false;
            for (int j = 0; j < candidateBases.Count; j++)
            {
                if (i == j)
                    continue;
                var c2 = candidateBases[j];
                if (c1.BaseHandle != c2.BaseHandle && TypeRef.IsSubtypeOf(c2.BaseHandle, c1.BaseHandle, context))
                {
                    shadowed = true;
                    break;
                }
            }
            if (!shadowed)
                nonShadowed.Add(c1);
        }

        if (nonShadowed.Count == 1)
            return (nonShadowed[0].Members, false, null);

        // Deduplicate identical member handles (e.g. from shared root base)
        var allMembers = new List<Symbol>();
        var seenHandles = new HashSet<SymbolHandle>();
        for (int i = 0; i < nonShadowed.Count; i++)
        {
            var members = nonShadowed[i].Members;
            for (int j = 0; j < members.Count; j++)
            {
                var m = members[j];
                if (seenHandles.Add(FindHandle(m)))
                    allMembers.Add(m);
            }
        }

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
        var argTypes = new List<TypeRef>(index.Arguments.Count);
        foreach (var arg in index.Arguments)
            argTypes.Add(ResolveExpression(arg, scope, containingFunction));

        if (targetType.IsLiteral)
        {
            targetType = CollapseLiteralToDefault(targetType);
            CollapseExpression(index.Expression, targetType, scope, containingFunction, allowDefaultUnconstrained: true);
        }

        var unwrapped = targetType;
        bool isMutableRef = false;
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType or DynSemanticType)
        {
            if (unwrapped.SpecialType is ReferenceSemanticType refT && refT.IsMutable)
                isMutableRef = true;
            unwrapped = unwrapped.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                DynSemanticType d => d.TargetType,
                _ => unwrapped
            };
        }

        if (unwrapped.SpecialType is SliceSemanticType or ArraySemanticType)
        {
            var elemType = unwrapped.SpecialType is SliceSemanticType ss
                ? ss.ElementType
                : ((ArraySemanticType)unwrapped.SpecialType!).ElementType;

            if (index.Arguments.Count == 1 && argTypes.Count == 1)
            {
                var argExpr = index.Arguments[0];
                var argType = argTypes[0];

                if (argType.IsLiteral)
                {
                    var target = CollapseLiteralToDefault(argType);
                    argType = CollapseExpression(argExpr, target, scope, containingFunction, allowDefaultUnconstrained: true);
                    argTypes[0] = argType;
                }

                if (IsSteppingRangeType(argType))
                {
                    context.Diagnostics.ReportTypeMismatch(
                        index.OpenBracketToken.Span,
                        "[]",
                        index.Expression.GetSpan() ?? default,
                        targetType.ToQualifiedString(context),
                        argExpr.GetSpan() ?? default,
                        argType.ToQualifiedString(context),
                        lhsLabel: targetType.ToLabelString(context, scope),
                        rhsLabel: argType.ToLabelString(context, scope),
                        opName: KnownIntrinsics.OpIndexerGetter,
                        source: index.GetSource());
                    return TypeRef.Error;
                }

                if (TryGetRangeIntrinsicKind(argType, out _))
                {
                    context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH);
                    var sliceType = TypeRef.Slice(elemType, dimension: 1, sliceHandle: sliceH != default ? sliceH : null);
                    return TypeRef.Reference(sliceType, isMutable: isMutableRef);
                }
            }

            return elemType;
        }

        if (unwrapped.SpecialType is PointerSemanticType ptrSemantic)
            return ptrSemantic.ElementType;

        // User-defined indexer (including Str, String, List, and custom types)
        if (TryResolveIndexer(targetType, index, argTypes, scope, containingFunction, out var indexerResult))
            return indexerResult;

        if (index.Arguments.Count == 1 && argTypes.Count == 1 &&
            !targetType.IsError && !targetType.IsUnresolved && !argTypes[0].IsError && !argTypes[0].IsUnresolved)
        {
            context.Diagnostics.ReportTypeMismatch(
                index.OpenBracketToken.Span,
                "[]",
                index.Expression.GetSpan() ?? default,
                targetType.ToQualifiedString(context),
                index.Arguments[0].GetSpan() ?? default,
                argTypes[0].ToQualifiedString(context),
                lhsLabel: targetType.ToLabelString(context, scope),
                rhsLabel: argTypes[0].ToLabelString(context, scope),
                opName: KnownIntrinsics.OpIndexerGetter,
                source: index.GetSource());
            return TypeRef.Error;
        }

        return TypeRef.Unresolved;
    }

    /// <summary>
    /// Attempts to resolve a user-defined indexer getter operator on the target type, matching argument types
    /// against both concrete and trait-bounded generic <c>IndexerGetter</c> declarations (including extensions).
    /// </summary>
    private bool TryResolveIndexer(
        TypeRef targetType,
        IndexExpression index,
        List<TypeRef> argTypes,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef result)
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

        if (!TryGetOperatorsForType(OperatorKind.IndexerGetter, unwrapped, out var candidates))
            return false;

        var recvTypeArgs = new Dictionary<SymbolHandle, TypeRef>();
        var recvTypeArgList = new List<TypeRef>();
        if (unwrapped.SpecialType is GenericSemanticType gst && typeSym is TypeSymbol ts && ts.GenericParameters.Count == gst.TypeArguments.Count)
        {
            for (int i = 0; i < ts.GenericParameters.Count; i++)
            {
                recvTypeArgs[ts.GenericParameters[i]] = gst.TypeArguments[i];
                recvTypeArgList.Add(gst.TypeArguments[i]);
            }
        }

        var candidateEntries = new List<(Scope Scope, ExtensionSymbol? Extension)> { (GetOwnedScope(unwrappedH, typeSym), null) };
        var targetConformances = new List<TraitConformance>();
        context.CollectConformancesForTarget(unwrappedH, targetConformances);
        for (int ci = 0; ci < targetConformances.Count; ci++)
        {
            var conf = targetConformances[ci];
            if (context.GetSymbol(conf.OwnerHandle) is ExtensionSymbol ext)
                candidateEntries.Add((ext.Scope, ext));
        }

        TypeRef singleArg = argTypes.Count == 1 ? argTypes[0] : TypeRef.Unresolved;
        Expression? singleArgExpr = index.Arguments.Count == 1 ? index.Arguments[0] : null;

        // First pass: exact/trait-bounded matches without collapsing literals; second pass: collapse literal to default type.
        for (int pass = 0; pass < 2; pass++)
        {
            foreach (var (candScope, ext) in candidateEntries)
            {
                foreach (var (methodH, sym) in candScope.Symbols)
                {
                    if (sym is not FunctionSymbol method)
                        continue;

                    foreach (var cand in candidates)
                    {
                        var ifaceSym = context.GetTypeSymbol(cand.TraitHandle);
                        if (ifaceSym is null)
                            continue;

                        bool isMatch = method.Flags.HasFlag(FunctionFlags.TraitScoped)
                            ? method.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name)
                            : context.GetFunctionSymbol(cand.MethodHandle) is { } opM && method.Name.MatchesName(opM.Name) &&
                              TypeRef.IsSubtypeOf(unwrappedH, cand.TraitHandle, context);
                        if (!isMatch)
                            continue;

                        // Determine index parameter type (skip receiver parameter if present).
                        int idxParamSlot = method.Parameters.Count > 0 && context.GetParameterSymbol(method.Parameters[0]) is { IsReceiver: true } ? 1 : 0;
                        if (method.Parameters.Count <= idxParamSlot || context.GetParameterSymbol(method.Parameters[idxParamSlot]) is not { } idxParam)
                            continue;

                        var subst = new Dictionary<SymbolHandle, TypeRef>(recvTypeArgs);
                        if (ext is not null && unwrapped.SpecialType is GenericSemanticType extRecvGst &&
                            ext.TargetTypeRef.SpecialType is GenericSemanticType extTargetGst &&
                            extTargetGst.TypeArguments.Count == extRecvGst.TypeArguments.Count)
                        {
                            for (int i = 0; i < extTargetGst.TypeArguments.Count; i++)
                            {
                                if (extTargetGst.TypeArguments[i].Handle is { Kind: SymbolKind.GenericParameter } gph)
                                    subst[gph] = extRecvGst.TypeArguments[i];
                            }
                        }

                        var paramType = subst.Count > 0 ? SubstituteTypeRef(idxParam.Type, subst) : idxParam.Type;
                        var candidateArg = singleArg;

                        if (paramType.Handle is { Kind: SymbolKind.GenericParameter } indexGpH &&
                            context.GetGenericParameterSymbol(indexGpH) is { } indexGp)
                        {
                            if (candidateArg.IsLiteral && pass == 1)
                            {
                                var defaultType = CollapseLiteralToDefault(candidateArg);
                                if (TypeSatisfiesConstraints(defaultType, indexGp.Constraints))
                                {
                                    candidateArg = CollapseExpression(singleArgExpr!, defaultType, scope, containingFunction, allowDefaultUnconstrained: true);
                                    argTypes[0] = candidateArg;
                                }
                            }

                            if (candidateArg.IsLiteral || candidateArg.IsUnresolved || candidateArg.IsError)
                                continue;

                            if (!TypeSatisfiesConstraints(candidateArg, indexGp.Constraints))
                                continue;

                            subst[indexGpH] = candidateArg;
                            context.ResolvedTree.AddReference(index, methodH);

                            var callTypeArgs = new List<TypeRef>();
                            if (ext is not null && ext.GenericParameters.Count > 0)
                            {
                                foreach (var gpH in ext.GenericParameters)
                                {
                                    if (subst.TryGetValue(gpH, out var mapped))
                                        callTypeArgs.Add(mapped);
                                }
                            }
                            else
                            {
                                callTypeArgs.AddRange(recvTypeArgList);
                                foreach (var gpH in method.GenericParameters)
                                {
                                    if (subst.TryGetValue(gpH, out var mapped))
                                        callTypeArgs.Add(mapped);
                                }
                            }
                            if (callTypeArgs.Count > 0)
                                context.ResolvedTree.AddIndexCallTypeArguments(index, callTypeArgs);

                            result = SubstituteTypeRef(method.ReturnType, subst);
                            return true;
                        }
                        else
                        {
                            if (candidateArg.IsLiteral)
                            {
                                if (pass == 0)
                                    continue;
                                if (singleArgExpr is not null && !paramType.IsUnresolved && !paramType.IsError &&
                                    IsLiteralCompatibleWith(candidateArg, paramType))
                                {
                                    candidateArg = CollapseExpression(singleArgExpr, paramType, scope, containingFunction, allowDefaultUnconstrained: true);
                                    argTypes[0] = candidateArg;
                                }
                                else
                                {
                                    continue;
                                }
                            }

                            if (pass == 0 && !candidateArg.IsUnresolved && !candidateArg.IsError &&
                                !IsAssignableOrImplicitCast(paramType, candidateArg, singleArgExpr))
                                continue;

                            if (pass == 1 && !candidateArg.IsUnresolved && !candidateArg.IsError &&
                                !IsAssignableOrImplicitCast(paramType, candidateArg, singleArgExpr))
                                continue;

                            context.ResolvedTree.AddReference(index, methodH);
                            if (recvTypeArgList.Count > 0)
                                context.ResolvedTree.AddIndexCallTypeArguments(index, recvTypeArgList);
                            result = subst.Count > 0 ? SubstituteTypeRef(method.ReturnType, subst) : method.ReturnType;
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary> Checks whether <paramref name="candidate"/> satisfies every trait bound in <paramref name="constraints"/>. </summary>
    private bool TypeSatisfiesConstraints(TypeRef candidate, IReadOnlyList<TypeRef> constraints)
    {
        foreach (var constraint in constraints)
        {
            if (constraint.Handle is not { } traitH)
                continue;
            var uh = context.UnwrapAlias(traitH);
            if (context.DiscoveredIntrinsics.TryGetKind(uh, out var ik) &&
                ik is IntrinsicTypeKind.Layout or IntrinsicTypeKind.Sized or IntrinsicTypeKind.Struct)
                continue;
            if (!TypeSatisfiesTrait(candidate, uh, depth: 0))
                return false;
        }
        return true;
    }

    /// <summary> Checks whether <paramref name="candidate"/> implements <paramref name="traitHandle"/> directly or via a conditional extension conformance. </summary>
    private bool TypeSatisfiesTrait(TypeRef candidate, SymbolHandle traitHandle, int depth)
    {
        if (depth > 4)
            return false;

        var unwrapped = candidate;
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

        if (unwrapped.Handle is not { } candH)
            return false;
        var candUh = context.UnwrapAlias(candH);

        if (TypeRef.IsSubtypeOf(candUh, traitHandle, context))
            return true;

        var candConformances = new List<TraitConformance>();
        context.CollectConformancesForTarget(candUh, candConformances);
        for (int ci = 0; ci < candConformances.Count; ci++)
        {
            var conf = candConformances[ci];
            if (context.UnwrapAlias(conf.TraitHandle) != traitHandle)
                continue;

                if (conf.TargetType.SpecialType is not GenericSemanticType tGst)
                    return true;

                if (unwrapped.SpecialType is not GenericSemanticType cGst ||
                    cGst.TypeArguments.Count != tGst.TypeArguments.Count)
                    continue;

                var extSym = context.GetSymbol(conf.OwnerHandle) as ExtensionSymbol;
                var match = true;
                for (int i = 0; i < tGst.TypeArguments.Count; i++)
                {
                    var ta = tGst.TypeArguments[i];
                    var ca = cGst.TypeArguments[i];
                    if (ta.Handle is { Kind: SymbolKind.GenericParameter } gpH)
                    {
                        if (context.GetGenericParameterSymbol(gpH) is { } gp &&
                            !TypeSatisfiesConstraints(ca, gp.Constraints))
                        {
                            match = false;
                            break;
                        }
                    }
                    else if (ta.AsLiteral is { } tLit && ca.AsLiteral is { } cLit)
                    {
                        if (tLit.LiteralKind != cLit.LiteralKind || tLit.RawText != cLit.RawText)
                        {
                            match = false;
                            break;
                        }
                    }
                    else if (ta.Handle is { } tah && ca.Handle is { } cah &&
                             context.UnwrapAlias(tah) != context.UnwrapAlias(cah))
                    {
                        match = false;
                        break;
                    }
                }

                if (match && extSym is not null)
                    return true;
                if (match)
                    return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves 1-based unpacked access (<c>obj.val1</c>, <c>obj.val2</c>, ...) to a variadic field pack
    /// (<c>val...: TPack...;</c>) declared on an instantiated generic struct/class.
    /// </summary>
    private bool TryResolveUnpackedVariadicFieldAccess(
        MemberAccessExpression access,
        TypeRef receiverType,
        SymbolHandle recvHandle,
        string memberName,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef resolvedType)
    {
        resolvedType = TypeRef.Unresolved;
        var recvTypeSym = context.GetSymbol(context.UnwrapAlias(recvHandle)) as TypeSymbol;
        if (recvTypeSym is null)
            return false;

        var ownerScope = GetOwnedScope(recvTypeSym);
        FieldSymbol? matchedPack = null;
        int zeroBasedIndex = -1;

        foreach (var sym in ownerScope.Symbols.Values)
        {
            if (sym is not FieldSymbol fs || !fs.IsVariadicPack || fs.Flags.HasFlag(VariableFlags.Static))
                continue;

            var prefix = fs.Name.Text;
            if (memberName.Length <= prefix.Length || !memberName.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            if (memberName[prefix.Length] is < '1' or > '9')
                continue;

            if (!int.TryParse(memberName.AsSpan(prefix.Length), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int oneBased) ||
                oneBased < 1)
                continue;

            matchedPack = fs;
            zeroBasedIndex = oneBased - 1;
            break;
        }

        if (matchedPack is null)
            return false;

        var recvSubst = BuildReceiverTypeSubstitutions(receiverType, recvTypeSym);
        var packType = recvSubst is { Count: > 0 }
            ? SubstituteTypeRef(matchedPack.Type, recvSubst)
            : matchedPack.Type;

        if (packType.SpecialType is not TupleSemanticType tuple || zeroBasedIndex >= tuple.Elements.Count)
            return false;

        context.ResolvedTree.AddReference(access, FindHandle(matchedPack));
        context.ResolvedTree.AddTupleElementAccess(access, zeroBasedIndex);
        resolvedType = tuple.Elements[zeroBasedIndex].Type;
        if (access.GenericArguments is { Count: > 0 } genArgs)
        {
            resolvedType = TryResolveGenericIndexer(access, resolvedType, [.. genArgs], scope, containingFunction, out var idxRes)
                ? idxRes
                : TypeRef.Error;
        }
        return true;
    }

    /// <summary> Resolves a variadic member pack indexing expression (<c>expr.item...[N]</c>). </summary>
    private TypeRef ResolvePackIndex(PackIndexExpression packIdx, Scope scope, SymbolHandle containingFunction)
    {
        var idxType = ResolveExpression(packIdx.IndexExpression, scope, containingFunction);
        var (constIdx, idxParamH, idxDisplay) = TryExtractExprPackIndexInfo(packIdx.IndexExpression, idxType);

        if (packIdx.Expression is MemberAccessExpression mae)
        {
            var recvType = ResolveExpression(mae.Expression, scope, containingFunction);
            if (recvType.IsError || recvType.IsUnresolved)
                return TypeRef.Error;

            var unwrapped = UnwrapAliasesAndDyn(recvType);
            while (unwrapped.SpecialType is ReferenceSemanticType or PointerSemanticType)
            {
                unwrapped = unwrapped.SpecialType is ReferenceSemanticType rf ? rf.ElementType : ((PointerSemanticType)unwrapped.SpecialType!).ElementType;
                unwrapped = UnwrapAliasesAndDyn(unwrapped);
            }

            if (unwrapped.Handle is { } recvH)
            {
                var recvSym = context.GetSymbol(context.UnwrapAlias(recvH));
                var recvTs = recvSym as TypeSymbol;
                var ownerScope = recvSym is not null ? GetOwnedScope(recvSym) : null;
                FieldSymbol? fieldSym = null;
                if (ownerScope is not null)
                {
                    foreach (var entry in ownerScope.GetLocalSymbols(new SymbolPart(mae.Identifier)))
                    {
                        if (entry.Symbol is FieldSymbol fs)
                        {
                            fieldSym = fs;
                            break;
                        }
                    }
                }
                if (fieldSym is not null)
                {
                    if (!fieldSym.IsVariadicPack)
                    {
                        context.Diagnostics.ReportPackIndexError(
                            mae.Identifier.Span,
                            $"cannot index non-pack field '{fieldSym.Name.Text}' with '...[...]'",
                            $"'{fieldSym.Name.Text}' is not a variadic field pack",
                            "declare the field pack as 'name...: TPack...;'",
                            packIdx.GetSource());
                        return TypeRef.Error;
                    }

                    var recvSubst = recvTs is not null ? BuildReceiverTypeSubstitutions(unwrapped, recvTs) : null;
                    var packType = recvSubst is { Count: > 0 }
                        ? SubstituteTypeRef(fieldSym.Type, recvSubst)
                        : fieldSym.Type;

                    var fieldH = FindHandle(fieldSym);
                    context.ResolvedTree.AddReference(mae, fieldH);
                    context.ResolvedTree.AddReference(packIdx, fieldH);
                    context.ResolvedTree.AddPackIndexAccess(packIdx, fieldSym, constIdx, idxParamH);

                    if (packType.SpecialType is TupleSemanticType tup)
                    {
                        bool hasVariadicElement = tup.Elements.Any(e =>
                            e.Type.Handle is { Kind: SymbolKind.GenericParameter } elemGpH &&
                            context.GetGenericParameterSymbol(elemGpH) is { IsVariadic: true });

                        if (hasVariadicElement)
                        {
                            if (constIdx is null && idxParamH is null)
                            {
                                context.Diagnostics.ReportPackIndexError(
                                    packIdx.IndexExpression.GetSpan() ?? packIdx.GetSpan() ?? default,
                                    $"variadic pack index '{idxDisplay}' must be a compile-time constant integer",
                                    "pack index must evaluate to a compile-time integer",
                                    null,
                                    packIdx.GetSource());
                                return TypeRef.Error;
                            }

                            var symbolicPack = tup.Elements.Count == 1 ? tup.Elements[0].Type : packType;
                            return TypeRef.PackIndex(symbolicPack, constIdx, idxParamH, packIdx.IndexExpression, idxDisplay, reduceConcreteTuple: false);
                        }

                        if (constIdx is null)
                        {
                            context.Diagnostics.ReportPackIndexError(
                                packIdx.IndexExpression.GetSpan() ?? packIdx.GetSpan() ?? default,
                                $"variadic pack index '{idxDisplay}' must be a compile-time constant integer",
                                "pack index must evaluate to a compile-time integer",
                                null,
                                packIdx.GetSource());
                            return TypeRef.Error;
                        }

                        if (constIdx.Value < 0 || constIdx.Value >= tup.Elements.Count)
                        {
                            context.Diagnostics.ReportPackIndexError(
                                packIdx.IndexExpression.GetSpan() ?? packIdx.GetSpan() ?? default,
                                $"pack index {constIdx.Value} is out of bounds for tuple of length {tup.Elements.Count}",
                                $"index {constIdx.Value} out of bounds [0..{tup.Elements.Count})",
                                null,
                                packIdx.GetSource());
                            return TypeRef.Error;
                        }

                        return tup.Elements[constIdx.Value].Type;
                    }

                    return TypeRef.PackIndex(packType, constIdx, idxParamH, packIdx.IndexExpression, idxDisplay);
                }
            }
        }

        ResolveExpression(packIdx.Expression, scope, containingFunction);
        context.Diagnostics.ReportPackIndexError(
            packIdx.GetSpan() ?? default,
            "variadic pack indexing '...[N]' requires a variadic field pack receiver (e.g. 'this.item...[N]')",
            "expected a variadic field pack before '...[...]'",
            null,
            packIdx.GetSource());
        return TypeRef.Error;
    }

    /// <summary> Resolves a postfix generic index expression (<c>expr&lt;Args...&gt;</c>). </summary>
    private TypeRef ResolveGenericIndex(GenericIndexExpression genIndex, Scope scope, SymbolHandle containingFunction)
    {
        var targetType = ResolveExpression(genIndex.Expression, scope, containingFunction);
        if (TryResolveGenericIndexer(genIndex, targetType, [.. genIndex.Arguments], scope, containingFunction, out var result))
            return result;

        return TypeRef.Error;
    }

    /// <summary>
    /// Attempts to dispatch <c>GenericGet</c> / <c>GenericGetMut</c> / <c>GenericSet</c> for a postfix <c>&lt;Args...&gt;</c>
    /// expression across direct type conformances and free <c>extension&lt;...&gt;</c> blocks.
    /// </summary>
    private bool TryResolveGenericIndexer(
        Expression site,
        TypeRef targetType,
        IReadOnlyList<TypeSyntax> keyArgSyntaxes,
        Scope scope,
        SymbolHandle containingFunction,
        out TypeRef result)
    {
        result = TypeRef.Unresolved;

        var resolvedKeyArgs = new List<TypeRef>(keyArgSyntaxes.Count);
        foreach (var arg in keyArgSyntaxes)
        {
            var kt = ResolveTypeSyntax(arg, scope);
            if (arg is ConstGenericArgument cga && !kt.IsLiteral)
            {
                var folded = Passes.ConstantFoldingPass.Evaluate(cga.Expression, context);
                if (folded.Kind == ConstantValueKind.Int)
                    kt = TypeRef.Literal(CompileTimeLiteralKind.Int, folded.AsInt.ToString());
                else if (folded.Kind == ConstantValueKind.Str)
                    kt = TypeRef.Literal(CompileTimeLiteralKind.Str, folded.AsStr);
                else if (folded.Kind == ConstantValueKind.Char)
                    kt = TypeRef.Literal(CompileTimeLiteralKind.Char, ((char)folded.AsChar).ToString());
                else if (folded.Kind == ConstantValueKind.Float)
                    kt = TypeRef.Literal(CompileTimeLiteralKind.Float, folded.AsFloat.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
            else if (arg is NamedExpressionGenericArgument nega && !kt.IsLiteral &&
                     context.ResolvedTree.TryGetReference(nega, out var nh) &&
                     context.GetSymbol(nh) is ConstantSymbol cs &&
                     cs.Value.Kind == ConstantValueKind.Int)
            {
                kt = TypeRef.Literal(CompileTimeLiteralKind.Int, cs.Value.AsInt.ToString());
            }
            resolvedKeyArgs.Add(kt);
        }

        if (targetType.IsLiteral)
            targetType = CollapseLiteralToDefault(targetType);

        if (targetType.IsError || targetType.IsUnresolved || targetType.IsInferred)
            return false;

        var unwrapped = UnwrapAliasesAndDyn(targetType);
        while (unwrapped.SpecialType is ReferenceSemanticType or PointerSemanticType)
        {
            unwrapped = unwrapped.SpecialType is ReferenceSemanticType rf ? rf.ElementType : ((PointerSemanticType)unwrapped.SpecialType!).ElementType;
            unwrapped = UnwrapAliasesAndDyn(unwrapped);
        }

        bool isSimpleAssignLhs = simpleAssignmentLhsTargets.Contains(site);
        bool isMutableTarget = mutableGenericIndexTargets.Contains(site);

        ReadOnlySpan<OperatorKind> opOrder = isSimpleAssignLhs
            ? [OperatorKind.GenericSet, OperatorKind.GenericGetMut, OperatorKind.GenericGet]
            : isMutableTarget
                ? [OperatorKind.GenericGetMut, OperatorKind.GenericGet]
                : [OperatorKind.GenericGet, OperatorKind.GenericGetMut];

        var unwrappedH = unwrapped.Handle is { } rh ? context.UnwrapAlias(rh) : default;
        var typeSym = unwrappedH != default ? (Symbol?)context.GetTypeSymbol(unwrappedH) ?? context.GetSymbol(unwrappedH) : null;

        List<TraitConformance>? allConformances = null;

        foreach (var opKind in opOrder)
        {
            if (!context.DiscoveredOperators.TryGetOperators(opKind, out var opCandidates) || opCandidates.Count == 0)
                continue;

            if (allConformances is null)
            {
                allConformances = [];
                if (unwrappedH != default)
                    context.CollectConformancesForTarget(unwrappedH, allConformances);
                else
                    allConformances.AddRange(context.Conformances);
            }

            foreach (var cand in opCandidates)
            {
                foreach (var conf in allConformances)
                {
                    if (context.UnwrapAlias(conf.TraitHandle) != context.UnwrapAlias(cand.TraitHandle))
                        continue;

                    if (conf.TraitType.SpecialType is not GenericSemanticType ifaceGst || ifaceGst.TypeArguments.Count < 1)
                        continue;

                    var extSym = context.GetSymbol(conf.OwnerHandle) as ExtensionSymbol;
                    IReadOnlyList<SymbolHandle> ownerGenericParams = extSym?.GenericParameters
                        ?? (typeSym as TypeSymbol)?.GenericParameters
                        ?? [];

                    Dictionary<SymbolHandle, TypeRef> typeArgs = [];
                    if (extSym is not null)
                    {
                        if (!TryUnifyExtensionTarget(context, extSym.TargetTypeRef, unwrapped, extSym.GenericParameters, typeArgs))
                            continue;
                    }
                    else if (typeSym is TypeSymbol recvTs)
                    {
                        if (BuildReceiverTypeSubstitutions(unwrapped, recvTs) is { } directSubst)
                        {
                            foreach (var kv in directSubst)
                                typeArgs[kv.Key] = kv.Value;
                        }
                    }

                    var keyPatterns = ifaceGst.TypeArguments.Skip(1).ToList();
                    if (!TryUnifyGenericKeyPatterns(keyPatterns, resolvedKeyArgs, ownerGenericParams, typeArgs))
                        continue;

                    FunctionSymbol? implMethod = null;
                    if (conf.MethodMap.TryGetValue(cand.MethodHandle, out var mappedMethodH))
                        implMethod = context.GetFunctionSymbol(mappedMethodH);

                    if (implMethod is null)
                    {
                        var ownerSym = context.GetSymbol(conf.OwnerHandle) ?? typeSym;
                        if (ownerSym is not null)
                        {
                            var ownerScope = GetOwnedScope(ownerSym);
                            var ifaceSym = context.GetTypeSymbol(cand.TraitHandle);
                            var candOpMethod = context.GetFunctionSymbol(cand.MethodHandle);
                            foreach (var sym in ownerScope.Symbols.Values)
                            {
                                if (sym is not FunctionSymbol m)
                                    continue;
                                bool match = m.Flags.HasFlag(FunctionFlags.TraitScoped)
                                    ? ifaceSym is not null && m.ExplicitTraitName is { } ein && ein.Last.MatchesName(ifaceSym.Name)
                                    : candOpMethod is not null && m.Name.MatchesName(candOpMethod.Name);
                                if (match)
                                {
                                    implMethod = m;
                                    break;
                                }
                            }
                        }
                    }

                    implMethod ??= context.GetFunctionSymbol(cand.MethodHandle);
                    if (implMethod is null)
                        continue;

                    if (opKind == OperatorKind.GenericSet)
                    {
                        TypeRef rawValType = ifaceGst.TypeArguments[0];
                        if (implMethod.Parameters.Count >= 2 && context.GetParameterSymbol(implMethod.Parameters[1]) is { } valParam)
                            rawValType = valParam.Type;

                        var substValType = typeArgs.Count > 0 ? SubstituteTypeRef(rawValType, typeArgs) : rawValType;
                        if (substValType.IsError && rawValType.Kind != TypeRefKind.Error)
                        {
                            ReportPackIndexSubstError(site, rawValType, typeArgs);
                            return false;
                        }

                        context.ResolvedTree.AddGenericIndexOperator(site, implMethod, isSetter: true, substValType);
                        context.ResolvedTree.AddSecondaryReference(site, FindHandle(implMethod));
                        result = substValType;
                        return true;
                    }
                    else
                    {
                        TypeRef rawRetType = ifaceGst.TypeArguments[0];
                        if (implMethod.ReturnType.Kind != TypeRefKind.Unresolved)
                            rawRetType = implMethod.ReturnType;

                        var substRetType = typeArgs.Count > 0 ? SubstituteTypeRef(rawRetType, typeArgs) : rawRetType;
                        if (substRetType.IsError && rawRetType.Kind != TypeRefKind.Error)
                        {
                            ReportPackIndexSubstError(site, rawRetType, typeArgs);
                            return false;
                        }

                        context.ResolvedTree.AddGenericIndexOperator(site, implMethod, isSetter: false, default);
                        context.ResolvedTree.AddSecondaryReference(site, FindHandle(implMethod));
                        result = substRetType;
                        return true;
                    }
                }
            }
        }

        string keySummary = string.Join(", ", resolvedKeyArgs.Select(a => a.ToLabelString(context, scope)));
        context.Diagnostics.ReportNoMatchingGenericIndexer(
            site.GetSpan() ?? default,
            targetType.ToQualifiedString(context),
            keySummary,
            targetType.ToLabelString(context, scope),
            site.GetSource());
        return false;
    }

    /// <summary> Reports a clear out-of-bounds <c>MH0600</c> diagnostic when substituting a <c>PackIndexSemanticType</c> fails. </summary>
    private void ReportPackIndexSubstError(Expression site, TypeRef rawType, Dictionary<SymbolHandle, TypeRef> typeArgs)
    {
        PackIndexSemanticType? packSem = rawType.SpecialType switch
        {
            PackIndexSemanticType p => p,
            ReferenceSemanticType rf when rf.ElementType.SpecialType is PackIndexSemanticType p => p,
            PointerSemanticType pt when pt.ElementType.SpecialType is PackIndexSemanticType p => p,
            AliasSemanticType al when al.TargetType.SpecialType is PackIndexSemanticType p => p,
            _ => null
        };
        if (packSem is not null)
        {
            var resolvedPack = packSem.PackType.Substitute(typeArgs);
            if (resolvedPack.SpecialType is TupleSemanticType tup)
            {
                string idxDesc = packSem.ConstantIndex?.ToString()
                    ?? (packSem.IndexParamHandle is { } ih && typeArgs.TryGetValue(ih, out var mv) ? mv.ToDisplayString(context) : packSem.IndexDisplay);
                context.Diagnostics.ReportPackIndexError(
                    site.GetSpan() ?? default,
                    $"tuple index {idxDesc} is out of bounds for tuple of length {tup.Elements.Count}",
                    $"index {idxDesc} out of bounds [0..{tup.Elements.Count})",
                    null,
                    site.GetSource());
                return;
            }
        }

        context.Diagnostics.ReportPackIndexError(
            site.GetSpan() ?? default,
            "invalid variadic pack index substitution",
            "pack index could not be evaluated",
            null,
            site.GetSource());
    }

    /// <summary>
    /// Unifies key type patterns from a <c>GenericGet</c>/<c>GenericGetMut</c>/<c>GenericSet</c> conformance against
    /// call-site key arguments, checking literal/constant/trait constraints on bound key parameters.
    /// </summary>
    private bool TryUnifyGenericKeyPatterns(
        IReadOnlyList<TypeRef> keyPatterns,
        IReadOnlyList<TypeRef> actualKeys,
        IReadOnlyList<SymbolHandle> ownerGenericParams,
        Dictionary<SymbolHandle, TypeRef> typeArgs)
    {
        bool hasVariadicPattern = keyPatterns.Count > 0 &&
            keyPatterns[^1].Handle is { Kind: SymbolKind.GenericParameter } varGpH &&
            ownerGenericParams.Contains(varGpH) &&
            context.GetGenericParameterSymbol(varGpH) is { IsVariadic: true };

        if (hasVariadicPattern)
        {
            int fixedCount = keyPatterns.Count - 1;
            if (actualKeys.Count < fixedCount)
                return false;

            for (int i = 0; i < fixedCount; i++)
            {
                if (!UnifySingleKey(keyPatterns[i], actualKeys[i]))
                    return false;
            }

            var tailElems = new List<TupleElement>(actualKeys.Count - fixedCount);
            for (int i = fixedCount; i < actualKeys.Count; i++)
                tailElems.Add(new TupleElement(actualKeys[i], null));
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH);
            if (!UnifySingleKey(keyPatterns[^1], TypeRef.Tuple(tailElems, tupH != default ? tupH : null)))
                return false;

            return ValidateExtensionTargetConstraints(context, ownerGenericParams, typeArgs);
        }

        if (keyPatterns.Count != actualKeys.Count)
            return false;

        for (int i = 0; i < keyPatterns.Count; i++)
        {
            if (!UnifySingleKey(keyPatterns[i], actualKeys[i]))
                return false;
        }

        return ValidateExtensionTargetConstraints(context, ownerGenericParams, typeArgs);

        bool UnifySingleKey(TypeRef pattern, TypeRef actual)
        {
            if (pattern.Handle is { Kind: SymbolKind.GenericParameter } gpH &&
                ownerGenericParams.Contains(gpH) &&
                context.GetGenericParameterSymbol(gpH) is { } gpSym)
            {
                if (GetExpectedLiteralKindName(gpSym.ParameterKind) is not null)
                {
                    if (!actual.IsLiteral || actual.AsLiteral is not { } lit || !MatchesLiteralParameterKind(gpSym.ParameterKind, lit.LiteralKind))
                        return false;
                }
                else if (gpSym.ParameterKind == GenericParameterKind.Lifetime && actual.Kind != TypeRefKind.Lifetime)
                {
                    return false;
                }
                else if (gpSym.ParameterKind == GenericParameterKind.Constant && gpSym.ConstantType.IsResolved)
                {
                    if (!gpSym.ConstantType.IsAssignableFrom(actual, context) &&
                        !(actual.IsLiteral && IsLiteralCompatibleWith(actual, gpSym.ConstantType)))
                    {
                        return false;
                    }
                }
            }

            return TryUnifyExtensionTarget(context, pattern, actual, ownerGenericParams, typeArgs);
        }
    }

    /// <summary> Extracts constant integer index or generic parameter handle from a resolved pack index expression. </summary>
    private (int? ConstIndex, SymbolHandle? ParamHandle, string Display) TryExtractExprPackIndexInfo(Expression expr, TypeRef exprType)
    {
        if (expr is ParenthesizedExpression paren)
            return TryExtractExprPackIndexInfo(paren.Expression, exprType);

        if (expr is LiteralExpression lit && lit.Literal.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
        {
            var text = lit.Literal.ValueWithoutSuffix;
            if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed))
                return (parsed, null, text);
            return (null, null, text);
        }

        if (expr is NamedExpression named && context.ResolvedTree.TryGetReference(named, out var h))
        {
            if (h.Kind == SymbolKind.GenericParameter)
                return (null, h, named.Identifier.Value);

            if (context.GetSymbol(h) is ConstantSymbol cs && cs.Value.Kind == ConstantValueKind.Int &&
                cs.Value.AsInt >= int.MinValue && cs.Value.AsInt <= int.MaxValue)
            {
                int val = (int)cs.Value.AsInt;
                return (val, null, val.ToString());
            }
        }

        if (context.TryGetConstantValue(expr, out var cv) && cv.Kind == ConstantValueKind.Int &&
            cv.AsInt >= int.MinValue && cv.AsInt <= int.MaxValue)
        {
            int val = (int)cv.AsInt;
            return (val, null, val.ToString());
        }

        if (exprType.IsLiteral && exprType.AsLiteral is { LiteralKind: CompileTimeLiteralKind.Int } intLit &&
            long.TryParse(intLit.RawText, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long lVal) &&
            lVal >= int.MinValue && lVal <= int.MaxValue)
        {
            return ((int)lVal, null, intLit.RawText);
        }

        return (null, null, expr.ToString() ?? "?");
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
    /// <param name="isExplicitTraitAccess">Whether the access is an explicit trait view cast.</param>
    /// <param name="memberType">The current resolved type of the member.</param>
    /// <returns>The specialized member <see cref="TypeRef"/>, or <see cref="TypeRef.Error"/> if inherited invocation rules are violated.</returns>
    private TypeRef ApplyInheritedMethodReceiverDeduction(
        MemberAccessExpression access,
        Symbol member,
        SymbolHandle memberParentHandle,
        SymbolHandle receiverHandle,
        TypeRef concreteReceiverType,
        TypeRef originalReceiverType,
        bool isExplicitTraitAccess,
        TypeRef memberType)
    {
        if (isExplicitTraitAccess || memberParentHandle == default)
            return memberType;

        if (member is not FunctionSymbol method ||
            method.Flags.HasFlag(FunctionFlags.Static) ||
            method.Flags.HasFlag(FunctionFlags.TraitScoped))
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

        if (parentSym is null or TypeSymbol { TypeKind: TypeKind.Trait })
            return memberType;

        if (method.Parameters.Count == 0 ||
            context.GetParameterSymbol(method.Parameters[0]) is not { IsReceiver: true } recvParam)
        {
            return memberType;
        }

        bool recvIsConcreteType = context.GetSymbol(unwrappedRecvH) is TypeSymbol;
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
            return fnType.IsMethod
                ? TypeRef.Method(fnType.ReturnType, newParams)
                : TypeRef.Function(fnType.ReturnType, newParams);
        }

        return memberType;
    }

    private static IReadOnlyList<AssociatedTypeBinding>? FindDynAssociatedBindings(TypeRef type)
    {
        while (true)
        {
            if (type.SpecialType is DynSemanticType d)
            {
                if (d.AssociatedBindings.Count > 0)
                    return d.AssociatedBindings;
                type = d.TargetType;
                continue;
            }
            if (type.SpecialType is AliasSemanticType a) { type = a.TargetType; continue; }
            if (type.SpecialType is ReferenceSemanticType r) { type = r.ElementType; continue; }
            if (type.SpecialType is PointerSemanticType p) { type = p.ElementType; continue; }
            return null;
        }
    }

    /// <summary>Replaces the underlying element type of an inherited receiver parameter wrapper with <paramref name="concreteChildType"/>.</summary>
    private static TypeRef DeduceInheritedReceiverParameterType(TypeRef origParamType, TypeRef concreteChildType) =>
        origParamType.SpecialType switch
        {
            ReferenceSemanticType rf => TypeRef.Reference(concreteChildType, rf.IsMutable, rf.Lifetime, isOut: rf.IsOut),
            PointerSemanticType ptr => TypeRef.Pointer(concreteChildType, ptr.IsMutable),
            AliasSemanticType al => TypeRef.Alias(concreteChildType, al.IsMutable, al.IsUnsafe, al.Lifetime, al.IsRValue, isOut: al.IsOut),
            DynSemanticType dyn => dyn.ComposedTypes.Count > 0 || dyn.NegativeBounds.Count > 0 || dyn.AssociatedBindings.Count > 0
                ? TypeRef.Dyn(
                    DeduceInheritedReceiverParameterType(dyn.TargetType, concreteChildType),
                    dyn.ComposedTypes,
                    dyn.NegativeBounds,
                    dyn.AssociatedBindings,
                    dyn.IsExplicitDyn)
                : TypeRef.Dyn(DeduceInheritedReceiverParameterType(dyn.TargetType, concreteChildType), dyn.IsExplicitDyn),
            _ => concreteChildType
        };
}
