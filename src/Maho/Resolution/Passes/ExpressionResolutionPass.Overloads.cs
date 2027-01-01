using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    private readonly Dictionary<Expression, CallExpression> activeCallForCallee = [];
    private readonly Dictionary<CallExpression, List<TypeRef?>> preResolvedCallArgs = [];

    private readonly record struct CallableOverloadEntry(
        Symbol Symbol,
        Dictionary<SymbolHandle, TypeRef>? Substitutions = null,
        ExtensionSymbol? Extension = null);

    private readonly record struct OverloadEvaluation(
        CallableOverloadEntry Entry,
        FunctionSemanticType Signature,
        bool IsCallable,
        bool ArityMatches,
        bool StaticAccessMatches,
        bool MutabilityMatches,
        bool GenericMatches,
        bool IsViable,
        int ExactCount,
        int AssignableCount,
        int ImplicitCount,
        int[] ArgRanks,
        int[] ParamSpecificity,
        bool IsNonGeneric);

    /// <summary>
    /// Resolves the argument at <paramref name="index"/> of <paramref name="call"/>, reusing any pre-probed result cached during overload resolution.
    /// </summary>
    /// <param name="call">The call expression.</param>
    /// <param name="index">The zero-based argument index.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved argument <see cref="TypeRef"/>.</returns>
    private TypeRef ResolveCallArgument(CallExpression call, int index, Scope scope, SymbolHandle containingFunction)
    {
        if (preResolvedCallArgs.TryGetValue(call, out var cached) &&
            index >= 0 && index < cached.Count &&
            cached[index] is { } resolved)
        {
            return resolved;
        }

        return ResolveExpression(call.Arguments[index], scope, containingFunction);
    }

    /// <summary>Builds diagnostic ambiguity candidate entries for a set of competing symbols.</summary>
    private List<AmbiguityCandidate> BuildAmbiguityCandidates(IEnumerable<Symbol> symbols, bool includeParamSignature = false) =>
        ResolutionContext.BuildAmbiguityCandidates(context, symbols, includeParamSignature);

    /// <summary>
    /// Filters member lookup results to exclude trait-scoped methods and properties unless performing explicit trait access.
    /// </summary>
    /// <param name="symbols">The raw candidate member symbols.</param>
    /// <param name="isExplicitTraitAccess">Whether the access targets an explicit trait view.</param>
    /// <returns>The accessible subset of <paramref name="symbols"/>.</returns>
    private static List<Symbol> FilterAccessibleMembers(IReadOnlyList<Symbol> symbols, bool isExplicitTraitAccess)
    {
        var accessible = new List<Symbol>(symbols.Count);
        foreach (var cand in symbols)
        {
            if (cand is FunctionSymbol m)
            {
                if (isExplicitTraitAccess || !m.Flags.HasFlag(FunctionFlags.TraitScoped))
                    accessible.Add(cand);
            }
            else if (cand is PropertySymbol p)
            {
                if (isExplicitTraitAccess || !p.Flags.HasFlag(FunctionFlags.TraitScoped))
                    accessible.Add(cand);
            }
            else if (!isExplicitTraitAccess)
            {
                accessible.Add(cand);
            }
        }
        return accessible;
    }

    private static List<Symbol> FilterAccessibleMemberEntries(IReadOnlyList<SymbolEntry> entries, bool isExplicitTraitAccess)
    {
        if (entries.Count == 0)
            return [];
        var accessible = new List<Symbol>(entries.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            var cand = entries[i].Symbol;
            if (cand is FunctionSymbol m)
            {
                if (isExplicitTraitAccess || !m.Flags.HasFlag(FunctionFlags.TraitScoped))
                    accessible.Add(cand);
            }
            else if (cand is PropertySymbol p)
            {
                if (isExplicitTraitAccess || !p.Flags.HasFlag(FunctionFlags.TraitScoped))
                    accessible.Add(cand);
            }
            else if (!isExplicitTraitAccess)
            {
                accessible.Add(cand);
            }
        }
        return accessible;
    }

    /// <summary>
    /// Selects the best matching callable overload from <paramref name="entries"/> for <paramref name="call"/>.
    /// Reports ambiguity (<c>MH2043</c>, <c>MH0172</c>, or <c>MH0556</c>) if multiple equally specific overloads match.
    /// Returns <see langword="false"/> only when ambiguity already emitted an error diagnostic.
    /// </summary>
    private bool TrySelectCallableOverload(
        IReadOnlyList<CallableOverloadEntry> entries,
        CallExpression call,
        bool isTypeAccess,
        MemberAccessExpression? memberAccess,
        SeparatedSyntaxList<TypeSyntax>? explicitGenericArgs,
        Scope scope,
        SymbolHandle containingFunction,
        out CallableOverloadEntry selected,
        bool isSiblingBaseSet = false,
        string? siblingTypeName = null,
        bool isExtensionSet = false)
    {
        if (entries.Count == 1)
        {
            selected = entries[0];
            return true;
        }

        int argCount = call.Arguments.Count;
        int explicitGenCount = explicitGenericArgs?.Count ?? 0;

        // Pass 1: filter cheaply by arity & static/instance accessibility BEFORE resolving arguments,
        // so target-typed literal/closure expectations remain intact when arity already disambiguates.
        var arityViable = new List<(CallableOverloadEntry Entry, int RecvSkip, bool StaticOk, bool GenericOk)>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.Symbol is not (FunctionSymbol))
                continue;

            var (paramHandles, gpHandles, isStaticMethod) = GetCallableShape(entry.Symbol);
            bool hasReceiver = entry.Symbol is FunctionSymbol && !isStaticMethod && paramHandles.Count > 0 &&
                context.GetParameterSymbol(paramHandles[0])?.IsReceiver == true;

            bool staticOk = memberAccess is null || (isTypeAccess ? (isStaticMethod || (hasReceiver && argCount >= 1)) : !isStaticMethod);
            int recvSkip = (memberAccess is not null && !isTypeAccess && hasReceiver) ||
                           (memberAccess is null && hasReceiver && IsBoundUnqualifiedCall(entry.Symbol))
                ? 1 : 0;

            var (minArgs, maxArgs) = ComputeParameterCountBounds(paramHandles, recvSkip);
            bool arityOk = argCount >= minArgs && argCount <= maxArgs;
            bool genericOk = explicitGenCount == 0 || IsExplicitGenericArityCompatible(gpHandles, explicitGenCount);

            if (arityOk && staticOk && genericOk)
                arityViable.Add((entry, recvSkip, staticOk, genericOk));
        }

        if (arityViable.Count == 1 && !isSiblingBaseSet)
        {
            selected = arityViable[0].Entry;
            return true;
        }

        // Resolve non-deferred call arguments once when multiple arity candidates compete
        var probedArgs = ProbeNonDeferredArguments(call, scope, containingFunction);
        var evaluated = new List<OverloadEvaluation>(entries.Count);

        foreach (var entry in entries)
        {
            if (entry.Symbol is not (FunctionSymbol))
                continue;

            evaluated.Add(EvaluateOverloadCandidate(
                entry,
                call,
                probedArgs,
                isTypeAccess,
                memberAccess,
                explicitGenericArgs,
                scope,
                containingFunction));
        }

        var viable = new List<OverloadEvaluation>(evaluated.Count);
        for (int i = 0; i < evaluated.Count; i++)
        {
            if (evaluated[i].IsViable)
                viable.Add(evaluated[i]);
        }
        if (viable.Count == 0)
        {
            for (int i = 0; i < evaluated.Count; i++)
            {
                var e = evaluated[i];
                if (e.IsCallable && e.ArityMatches && e.StaticAccessMatches && e.GenericMatches)
                    viable.Add(e);
            }
        }

        if (viable.Count == 1)
        {
            selected = viable[0].Entry;
            return true;
        }

        if (viable.Count > 1)
        {
            var best = FilterNonDominatedOverloads(viable);
            if (best.Count == 1)
            {
                selected = best[0].Entry;
                return true;
            }

            // Genuine ambiguity between 2+ equally specific overloads
            var ambigCandidates = BuildAmbiguityCandidates(best.Select(b => b.Entry.Symbol), includeParamSignature: true);
            TextSpan errSpan = memberAccess?.Identifier.Span ?? call.Callee.GetSpan() ?? call.GetSpan() ?? default;
            if (isSiblingBaseSet && memberAccess is not null)
            {
                context.Diagnostics.ReportAmbiguousMemberAccess(
                    errSpan,
                    memberAccess.Identifier.Value,
                    siblingTypeName ?? "Type",
                    call.GetSource(),
                    ambigCandidates);
            }
            else if (isExtensionSet && memberAccess is not null)
            {
                context.Diagnostics.ReportAmbiguousExtensionMethod(
                    errSpan,
                    memberAccess.Identifier.Value,
                    call.GetSource(),
                    ambigCandidates);
            }
            else
            {
                string calleeName = memberAccess?.Identifier.Value ?? entries[0].Symbol.Name.Text;
                context.Diagnostics.ReportAmbiguousSymbolReference(
                    errSpan,
                    calleeName,
                    isCall: true,
                    ambigCandidates,
                    call.GetSource());
            }

            selected = default;
            return false;
        }

        // 0 viable candidates: pick closest arity/accessibility candidate so standard error reporting fires
        var closest = evaluated
            .OrderByDescending(static e => e.StaticAccessMatches)
            .ThenByDescending(static e => e.GenericMatches)
            .ThenByDescending(static e => e.ArityMatches)
            .ThenBy(e => Math.Abs((GetExpectedArgCountForFallback(e.Entry.Symbol, isTypeAccess, memberAccess is not null)) - argCount))
            .FirstOrDefault();

        selected = closest.Entry.Symbol is not null ? closest.Entry : entries[0];
        return true;
    }

    /// <summary>
    /// Evaluates a single callable overload candidate against a call site, checking static/instance access,
    /// receiver mutability, parameter arity, explicit or inferred generic arguments, and per-argument conversion ranks.
    /// </summary>
    /// <param name="entry">The candidate callable entry and any extension/receiver substitutions.</param>
    /// <param name="call">The call expression syntax node.</param>
    /// <param name="probedArgs">Pre-probed non-deferred arguments and deferred lambda arities.</param>
    /// <param name="isTypeAccess">Whether the call is invoked on a type rather than an instance.</param>
    /// <param name="memberAccess">The enclosing member access expression, if any.</param>
    /// <param name="explicitGenericArgs">Explicit generic type arguments provided at the call site, if any.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>An <see cref="OverloadEvaluation"/> summarizing viability and specificity.</returns>
    private OverloadEvaluation EvaluateOverloadCandidate(
        CallableOverloadEntry entry,
        CallExpression call,
        IReadOnlyList<(bool IsLambda, int LambdaParamCount, TypeRef ArgType)> probedArgs,
        bool isTypeAccess,
        MemberAccessExpression? memberAccess,
        SeparatedSyntaxList<TypeSyntax>? explicitGenericArgs,
        Scope scope,
        SymbolHandle containingFunction)
    {
        var (paramHandles, gpHandles, isStaticMethod) = GetCallableShape(entry.Symbol);
        var rawType = GetTypeFromSymbol(entry.Symbol);
        if (entry.Substitutions is { Count: > 0 })
            rawType = SubstituteTypeRef(rawType, entry.Substitutions);

        if (!TryAsFunctionSemanticType(rawType, out var fnSig))
        {
            return new OverloadEvaluation(entry, default!, false, false, false, false, false, false, 0, 0, 0, [], [], gpHandles.Count == 0);
        }

        bool hasReceiver = entry.Symbol is FunctionSymbol && !isStaticMethod && paramHandles.Count > 0 &&
            context.GetParameterSymbol(paramHandles[0])?.IsReceiver == true;
        bool staticOk = memberAccess is null || (isTypeAccess ? (isStaticMethod || (hasReceiver && call.Arguments.Count >= 1)) : !isStaticMethod);

        int recvSkip = (memberAccess is not null && !isTypeAccess && hasReceiver) ||
                       (memberAccess is null && hasReceiver && IsBoundUnqualifiedCall(entry.Symbol))
            ? 1 : 0;

        bool mutOk = true;
        if (memberAccess is not null && !isTypeAccess && hasReceiver && entry.Symbol is FunctionSymbol mSym &&
            context.GetParameterSymbol(paramHandles[0]) is { IsReceiver: true } recvParam &&
            IsMutableReceiverKind(recvParam.ReceiverKind))
        {
            mutOk = IsMemberAccessReceiverMutableForMutMethod(memberAccess, scope, containingFunction);
        }

        var (minArgs, maxArgs) = ComputeParameterCountBounds(paramHandles, recvSkip);
        bool arityOk = call.Arguments.Count >= minArgs && call.Arguments.Count <= maxArgs;

        var allParams = fnSig.ParameterTypes;
        int expectedParamCount = Math.Max(0, allParams.Count - recvSkip);
        Dictionary<SymbolHandle, TypeRef>? genericSubst = null;
        bool genericOk = true;

        if (explicitGenericArgs is { Count: > 0 } expGenList)
        {
            if (!IsExplicitGenericArityCompatible(gpHandles, expGenList.Count))
            {
                genericOk = false;
            }
            else if (TryMapExplicitCallableGenericArguments(
                gpHandles,
                expGenList.Count,
                idx => expGenList[idx] is LifetimeTypeSyntax,
                out var paramIndices))
            {
                genericSubst = new Dictionary<SymbolHandle, TypeRef>(gpHandles.Count);
                for (int i = 0; i < expGenList.Count; i++)
                {
                    int gpIdx = paramIndices[i];
                    var resolvedGen = ResolveTypeSyntax(expGenList[i], scope, reportDiagnostics: false);
                    if (context.GetGenericParameterSymbol(gpHandles[gpIdx]) is { } gpSym &&
                        GetExpectedLiteralKindName(gpSym.ParameterKind) is not null)
                    {
                        if (!resolvedGen.IsLiteral || resolvedGen.AsLiteral is not { } lit ||
                            !MatchesLiteralParameterKind(gpSym.ParameterKind, lit.LiteralKind))
                        {
                            genericOk = false;
                        }
                    }
                    genericSubst[gpHandles[gpIdx]] = resolvedGen;
                }
            }
            else
            {
                genericOk = false;
            }
        }
        else if (gpHandles.Count > 0)
        {
            genericSubst = new Dictionary<SymbolHandle, TypeRef>();
            // Subpass 1: unify concrete non-literal arguments first so they drive inference before literals/return type.
            for (int i = 0; i < call.Arguments.Count && i < expectedParamCount; i++)
            {
                if (!probedArgs[i].IsLambda &&
                    !probedArgs[i].ArgType.IsError &&
                    !probedArgs[i].ArgType.IsUnresolved &&
                    !TryGetUncollapsedLiteralType(probedArgs[i].ArgType, out _))
                {
                    UnifyTypeForCallInference(allParams[recvSkip + i], probedArgs[i].ArgType, genericSubst);
                }
            }

            // Subpass 2: use expected return type to infer remaining unbound parameters (e.g. Transmute(bits)).
            if (expectedExpressionTypes.TryGetValue(call, out var expRet) && !expRet.IsLiteral && !expRet.IsInferred)
                UnifyTypeForCallInference(fnSig.ReturnType, expRet, genericSubst);

            // Subpass 2b: speculatively unify uncollapsed literal arguments (including lazy `let` literal bindings)
            // against still-unbound generic parameters using their default type, matching Pass 1c in Calls.cs.
            for (int i = 0; i < call.Arguments.Count && i < expectedParamCount; i++)
            {
                if (probedArgs[i].IsLambda ||
                    probedArgs[i].ArgType.IsError ||
                    probedArgs[i].ArgType.IsUnresolved ||
                    !TryGetUncollapsedLiteralType(probedArgs[i].ArgType, out var litArgType))
                {
                    continue;
                }

                var rawParam = allParams[recvSkip + i];
                var curParam = genericSubst.Count > 0 ? SubstituteTypeRef(rawParam, genericSubst) : rawParam;
                if (curParam.Handle is { Kind: SymbolKind.GenericParameter } gpLit &&
                    ContainsHandle(gpHandles, gpLit))
                {
                    var defLit = CollapseLiteralToDefault(litArgType);
                    if (!defLit.IsError && !defLit.IsUnresolved && !ContainsUncollapsedLiteral(defLit))
                        UnifyTypeForCallInference(rawParam, defLit, genericSubst);
                }
                else if (!curParam.IsError && !curParam.IsUnresolved && IsLiteralCompatibleWith(litArgType, curParam))
                {
                    UnifyTypeForCallInference(rawParam, curParam, genericSubst);
                }
            }

            // Fill default type arguments for still-unbound parameters.
            foreach (var gpH in gpHandles)
            {
                if (genericSubst.ContainsKey(gpH))
                    continue;

                if (context.GetGenericParameterSymbol(gpH) is { } gpSym)
                {
                    if (gpSym.ParameterKind == GenericParameterKind.Lifetime)
                    {
                        genericSubst[gpH] = TypeRef.Lifetime(LifetimeRef.Inferred);
                    }
                    else if (gpSym.DefaultType is { IsResolved: true } def)
                    {
                        genericSubst[gpH] = def;
                    }
                    else if (gpSym.Syntax?.DefaultType is null && GetExpectedLiteralKindName(gpSym.ParameterKind) is not null)
                    {
                        genericOk = false;
                    }
                }
            }

            // Check generic type constraints speculatively (no diagnostics) so e.g. `where T : TraitA` vs `where T : TraitB` disambiguates cleanly.
            if (genericOk && entry.Symbol is FunctionSymbol)
            {
                var orderedArgs = new List<TypeRef>(gpHandles.Count);
                for (int i = 0; i < gpHandles.Count; i++)
                    orderedArgs.Add(genericSubst.TryGetValue(gpHandles[i], out var subT) ? subT : TypeRef.Unresolved);

                if (!context.ValidateGenericTypeArgumentConformances(
                        FindHandle(entry.Symbol),
                        [],
                        orderedArgs,
                        scope,
                        containingFunction,
                        reportDiagnostics: false,
                        fallbackSyntax: call,
                        initialSubst: genericSubst))
                {
                    genericOk = false;
                }
            }
        }

        int exactCount = 0;
        int assignCount = 0;
        int implicitCount = 0;
        var ranks = new int[call.Arguments.Count];
        var specificity = new int[call.Arguments.Count];
        IReadOnlyList<SymbolHandle>? gpFilter = gpHandles.Count > 0 ? gpHandles : null;
        bool allArgsMatch = arityOk && staticOk && genericOk;

        if (allArgsMatch)
        {
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                if (i < expectedParamCount)
                    specificity[i] = ComputePatternSpecificity(allParams[recvSkip + i], gpFilter);
                if (i >= expectedParamCount)
                {
                    ranks[i] = 1;
                    implicitCount++;
                    continue;
                }

                TypeRef paramType = genericSubst is { Count: > 0 }
                    ? SubstituteTypeRef(allParams[recvSkip + i], genericSubst)
                    : allParams[recvSkip + i];

                if (probedArgs[i].IsLambda)
                {
                    if (TryAsFunctionSemanticType(paramType, out var lambdaFn) &&
                        lambdaFn.ParameterTypes.Count == probedArgs[i].LambdaParamCount)
                    {
                        ranks[i] = 2;
                        assignCount++;
                    }
                    else
                    {
                        allArgsMatch = false;
                        break;
                    }
                    continue;
                }

                var argType = probedArgs[i].ArgType;
                if (argType.IsError || argType.IsUnresolved)
                {
                    ranks[i] = 2;
                    assignCount++;
                    continue;
                }

                if (TryGetUncollapsedLiteralType(argType, out var matchLitType))
                {
                    if (IsLiteralCompatibleWith(matchLitType, paramType))
                    {
                        ranks[i] = 2;
                        assignCount++;
                    }
                    else
                    {
                        allArgsMatch = false;
                        break;
                    }
                }
                else if (paramType.Equals(argType))
                {
                    ranks[i] = 3;
                    exactCount++;
                }
                else if (paramType.IsAssignableFrom(argType, context))
                {
                    ranks[i] = 2;
                    assignCount++;
                }
                else if (TryResolveImplicitCast(argType, paramType, out _))
                {
                    ranks[i] = 1;
                    implicitCount++;
                }
                else
                {
                    allArgsMatch = false;
                    break;
                }
            }
        }

        bool isViable = allArgsMatch && mutOk;
        return new OverloadEvaluation(
            entry,
            fnSig,
            IsCallable: true,
            ArityMatches: arityOk,
            StaticAccessMatches: staticOk,
            MutabilityMatches: mutOk,
            GenericMatches: genericOk,
            IsViable: isViable,
            ExactCount: exactCount,
            AssignableCount: assignCount,
            ImplicitCount: implicitCount,
            ArgRanks: ranks,
            ParamSpecificity: specificity,
            IsNonGeneric: gpHandles.Count == 0);
    }

    /// <summary>
    /// Evaluates and caches non-deferred call arguments once before overload scoring while deferring lambda arguments
    /// (recording only their parameter counts) so target-typed inference remains intact.
    /// </summary>
    /// <param name="call">The call expression whose arguments to probe.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>A per-argument list describing whether each argument is a deferred lambda and its resolved type.</returns>
    private List<(bool IsLambda, int LambdaParamCount, TypeRef ArgType)> ProbeNonDeferredArguments(
        CallExpression call,
        Scope scope,
        SymbolHandle containingFunction)
    {
        var result = new List<(bool IsLambda, int LambdaParamCount, TypeRef ArgType)>(call.Arguments.Count);
        var cached = new List<TypeRef?>(call.Arguments.Count);

        for (int i = 0; i < call.Arguments.Count; i++)
        {
            var arg = call.Arguments[i];
            if (IsDeferredCallableArgument(arg) && UnwrapLambdaFromArgument(arg) is { } lambda)
            {
                result.Add((true, lambda.Parameters.Count, TypeRef.Unresolved));
                cached.Add(null);
            }
            else
            {
                var argType = ResolveCallArgument(call, i, scope, containingFunction);
                result.Add((false, 0, argType));
                cached.Add(argType);
            }
        }

        preResolvedCallArgs[call] = cached;
        return result;
    }

    /// <summary>Unwraps parenthesized and address-of expressions to extract a deferred <see cref="LambdaExpression"/> argument, if any.</summary>
    private static LambdaExpression? UnwrapLambdaFromArgument(Expression expr)
    {
        while (expr is ParenthesizedExpression or UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand })
        {
            expr = expr is ParenthesizedExpression p ? p.Expression : ((UnaryExpression)expr).Operand;
        }
        return expr as LambdaExpression;
    }

    /// <summary>
    /// Filters <paramref name="viable"/> to retain only candidates that are not strictly dominated by another viable overload.
    /// </summary>
    /// <param name="viable">The list of viable overload evaluations.</param>
    /// <returns>The non-dominated subset of <paramref name="viable"/>.</returns>
    private List<OverloadEvaluation> FilterNonDominatedOverloads(List<OverloadEvaluation> viable)
    {
        var nonDominated = new List<OverloadEvaluation>();
        for (int i = 0; i < viable.Count; i++)
        {
            bool isDominated = false;
            for (int j = 0; j < viable.Count; j++)
            {
                if (i == j) continue;
                if (StrictlyBeatsOverload(viable[j], viable[i]))
                {
                    isDominated = true;
                    break;
                }
            }
            if (!isDominated)
                nonDominated.Add(viable[i]);
        }
        return nonDominated;
    }

    /// <summary>
    /// Determines whether <paramref name="candidate"/> strictly beats <paramref name="other"/> by having at least as good
    /// conversion ranks on every argument and strictly better on at least one, breaking ties in favor of non-generic overloads.
    /// </summary>
    /// <param name="candidate">The candidate overload.</param>
    /// <param name="other">The competing overload.</param>
    /// <returns><see langword="true"/> if <paramref name="candidate"/> strictly dominates <paramref name="other"/>; otherwise <see langword="false"/>.</returns>
    private static bool StrictlyBeatsOverload(OverloadEvaluation candidate, OverloadEvaluation other)
    {
        int n = Math.Min(candidate.ArgRanks.Length, other.ArgRanks.Length);
        bool strictlyBetter = false;
        for (int i = 0; i < n; i++)
        {
            if (candidate.ArgRanks[i] < other.ArgRanks[i])
                return false;
            if (candidate.ArgRanks[i] > other.ArgRanks[i])
                strictlyBetter = true;
        }

        if (strictlyBetter)
            return true;

        // If argument conversions tie equally, non-generic overloads win over generic overloads
        if (candidate.IsNonGeneric && !other.IsNonGeneric)
            return true;
        if (!candidate.IsNonGeneric && other.IsNonGeneric)
            return false;

        // Break ties between generic overloads by per-argument structural pattern specificity
        // (e.g. `List<T>` beats `T`, `T&` beats `T`, `(T, Int32)` beats `(T, U)`), while keeping
        // incomparable shapes like `(T, Int32)` vs `(Int32, T)` genuinely ambiguous.
        int spN = Math.Min(candidate.ParamSpecificity.Length, other.ParamSpecificity.Length);
        bool moreSpecific = false;
        for (int i = 0; i < spN; i++)
        {
            if (candidate.ParamSpecificity[i] < other.ParamSpecificity[i])
                return false;
            if (candidate.ParamSpecificity[i] > other.ParamSpecificity[i])
                moreSpecific = true;
        }
        return moreSpecific;
    }

    /// <summary>Computes structural concreteness score for a parameter pattern relative to the callable's generic parameters.</summary>
    private static int ComputePatternSpecificity(TypeRef pattern, IReadOnlyList<SymbolHandle>? gpList)
    {
        pattern = TypeRef.UnwrapConformance(TypeRef.UnwrapDyn(pattern));
        if (pattern.Handle is { Kind: SymbolKind.GenericParameter } gpH && (gpList is null || ContainsHandle(gpList, gpH)))
            return 0;

        if (pattern.SpecialType is ReferenceSemanticType r)
            return 1 + ComputePatternSpecificity(r.ElementType, gpList);
        if (pattern.SpecialType is AliasSemanticType a)
            return 1 + ComputePatternSpecificity(a.TargetType, gpList);
        if (pattern.SpecialType is PointerSemanticType p)
            return 1 + ComputePatternSpecificity(p.ElementType, gpList);
        if (pattern.SpecialType is OptionalSemanticType o)
            return 1 + ComputePatternSpecificity(o.ElementType, gpList);
        if (pattern.SpecialType is ArraySemanticType arr)
            return 1 + ComputePatternSpecificity(arr.ElementType, gpList);
        if (pattern.SpecialType is SliceSemanticType sl)
            return 1 + ComputePatternSpecificity(sl.ElementType, gpList);
        if (pattern.SpecialType is TupleSemanticType tup)
        {
            int s = 2;
            for (int i = 0; i < tup.Elements.Count; i++)
                s += ComputePatternSpecificity(tup.Elements[i].Type, gpList);
            return s;
        }
        if (pattern.SpecialType is FunctionSemanticType fn)
        {
            int s = 2 + ComputePatternSpecificity(fn.ReturnType, gpList);
            for (int i = 0; i < fn.ParameterTypes.Count; i++)
                s += ComputePatternSpecificity(fn.ParameterTypes[i], gpList);
            return s;
        }
        if (pattern.SpecialType is GenericSemanticType g)
        {
            int s = 2;
            for (int i = 0; i < g.TypeArguments.Count; i++)
                s += ComputePatternSpecificity(g.TypeArguments[i], gpList);
            return s;
        }

        // Concrete non-generic type
        return 100;
    }

    /// <summary>Extracts the value parameter handles, generic parameter handles, and static flag for a callable symbol.</summary>
    private (IReadOnlyList<SymbolHandle> Parameters, IReadOnlyList<SymbolHandle> GenericParameters, bool IsStatic) GetCallableShape(Symbol sym) =>
        sym switch
        {
            FunctionSymbol fn => (fn.Parameters, fn.GenericParameters, fn.IsFreeFunction || fn.Flags.HasFlag(FunctionFlags.Static)),
            _ => ([], [], true)
        };

    /// <summary>Checks whether an unqualified call to <paramref name="sym"/> implicitly binds the enclosing <c>this</c> receiver.</summary>
    private bool IsBoundUnqualifiedCall(Symbol sym) =>
        sym is FunctionSymbol m && !m.Flags.HasFlag(FunctionFlags.Static) &&
        m.Parameters.Count > 0 && context.GetParameterSymbol(m.Parameters[0])?.IsReceiver == true;

    /// <summary>
    /// Computes the minimum required and maximum accepted argument counts for <paramref name="paramHandles"/>, skipping <paramref name="recvSkip"/> receiver parameters.
    /// </summary>
    /// <param name="paramHandles">The callable's parameter handles.</param>
    /// <param name="recvSkip">Number of leading receiver parameters already bound by the call syntax.</param>
    /// <returns>The inclusive <c>(MinArgs, MaxArgs)</c> bounds.</returns>
    private (int MinArgs, int MaxArgs) ComputeParameterCountBounds(IReadOnlyList<SymbolHandle> paramHandles, int recvSkip)
    {
        int min = 0;
        bool isVariadic = false;
        int total = Math.Max(0, paramHandles.Count - recvSkip);
        for (int i = recvSkip; i < paramHandles.Count; i++)
        {
            if (context.GetParameterSymbol(paramHandles[i]) is { } p)
            {
                if (IsVariadicParameter(p))
                    isVariadic = true;
                else if (!HasDefaultValue(p))
                    min++;
            }
        }
        return (min, isVariadic ? int.MaxValue : total);
    }

    /// <summary>Computes the expected explicit argument count of <paramref name="sym"/> for fallback closest-overload error reporting.</summary>
    private int GetExpectedArgCountForFallback(Symbol sym, bool isTypeAccess, bool isMemberAccess)
    {
        var (paramHandles, _, isStatic) = GetCallableShape(sym);
        bool hasRecv = sym is FunctionSymbol && !isStatic && paramHandles.Count > 0 &&
            context.GetParameterSymbol(paramHandles[0])?.IsReceiver == true;
        int skip = ((isMemberAccess && !isTypeAccess && hasRecv) || (!isMemberAccess && hasRecv)) ? 1 : 0;
        return Math.Max(0, paramHandles.Count - skip);
    }

    /// <summary>Checks whether <paramref name="explicitCount"/> explicit generic arguments satisfy the arity bounds of <paramref name="gpHandles"/>.</summary>
    private bool IsExplicitGenericArityCompatible(IReadOnlyList<SymbolHandle> gpHandles, int explicitCount)
    {
        if (gpHandles.Count == 0)
            return explicitCount == 0;

        bool hasVariadic = false;
        int minRequired = 0;
        foreach (var gpH in gpHandles)
        {
            if (context.GetGenericParameterSymbol(gpH) is { } gp)
            {
                if (gp.IsVariadic) hasVariadic = true;
                else if (gp.Syntax?.DefaultType is null && gp.ParameterKind != GenericParameterKind.Lifetime) minRequired++;
            }
        }
        return explicitCount >= minRequired && (hasVariadic || explicitCount <= gpHandles.Count);
    }
}
