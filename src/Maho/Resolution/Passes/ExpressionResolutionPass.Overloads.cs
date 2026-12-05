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
        bool IsNonGeneric);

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

    private List<AmbiguityCandidate> BuildAmbiguityCandidates(IEnumerable<Symbol> symbols, bool includeParamSignature = false) =>
        ResolutionContext.BuildAmbiguityCandidates(context, symbols, includeParamSignature);

    private static List<Symbol> FilterAccessibleMembers(IReadOnlyList<Symbol> symbols, bool isExplicitInterfaceAccess)
    {
        var accessible = new List<Symbol>(symbols.Count);
        foreach (var cand in symbols)
        {
            if (cand is MethodSymbol m)
            {
                if (isExplicitInterfaceAccess || !m.Flags.HasFlag(FunctionFlags.InterfaceScoped))
                    accessible.Add(cand);
            }
            else if (cand is PropertySymbol p)
            {
                if (isExplicitInterfaceAccess || !p.Flags.HasFlag(FunctionFlags.InterfaceScoped))
                    accessible.Add(cand);
            }
            else if (!isExplicitInterfaceAccess)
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
            if (entry.Symbol is not (FunctionSymbol or MethodSymbol))
                continue;

            var (paramHandles, gpHandles, isStaticMethod) = GetCallableShape(entry.Symbol);
            bool hasReceiver = entry.Symbol is MethodSymbol && !isStaticMethod && paramHandles.Count > 0 &&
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
            if (entry.Symbol is not (FunctionSymbol or MethodSymbol))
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

        var viable = evaluated.Where(static e => e.IsViable).ToList();
        if (viable.Count == 0)
            viable = evaluated.Where(static e => e.IsCallable && e.ArityMatches && e.StaticAccessMatches && e.GenericMatches).ToList();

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
            return new OverloadEvaluation(entry, default!, false, false, false, false, false, false, 0, 0, 0, [], gpHandles.Count == 0);
        }

        bool hasReceiver = entry.Symbol is MethodSymbol && !isStaticMethod && paramHandles.Count > 0 &&
            context.GetParameterSymbol(paramHandles[0])?.IsReceiver == true;
        bool staticOk = memberAccess is null || (isTypeAccess ? (isStaticMethod || (hasReceiver && call.Arguments.Count >= 1)) : !isStaticMethod);

        int recvSkip = (memberAccess is not null && !isTypeAccess && hasReceiver) ||
                       (memberAccess is null && hasReceiver && IsBoundUnqualifiedCall(entry.Symbol))
            ? 1 : 0;

        bool mutOk = true;
        if (memberAccess is not null && !isTypeAccess && hasReceiver && entry.Symbol is MethodSymbol mSym &&
            context.GetParameterSymbol(paramHandles[0]) is { IsReceiver: true } recvParam &&
            IsMutableReceiverKind(recvParam.ReceiverKind))
        {
            mutOk = IsMemberAccessReceiverMutableForMutMethod(memberAccess, scope, containingFunction);
        }

        var (minArgs, maxArgs) = ComputeParameterCountBounds(paramHandles, recvSkip);
        bool arityOk = call.Arguments.Count >= minArgs && call.Arguments.Count <= maxArgs;

        IReadOnlyList<TypeRef> expectedParams = fnSig.ParameterTypes.Skip(recvSkip).ToList();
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
            for (int i = 0; i < call.Arguments.Count && i < expectedParams.Count; i++)
            {
                if (!probedArgs[i].IsLambda && !probedArgs[i].ArgType.IsError && !probedArgs[i].ArgType.IsUnresolved)
                    UnifyTypeForCallInference(expectedParams[i], probedArgs[i].ArgType, genericSubst);
            }
            foreach (var gpH in gpHandles)
            {
                if (!genericSubst.ContainsKey(gpH) &&
                    context.GetGenericParameterSymbol(gpH) is { } gpSym &&
                    gpSym.ParameterKind != GenericParameterKind.This &&
                    gpSym.Syntax?.DefaultType is null &&
                    GetExpectedLiteralKindName(gpSym.ParameterKind) is not null)
                {
                    genericOk = false;
                }
            }
        }

        int exactCount = 0;
        int assignCount = 0;
        int implicitCount = 0;
        var ranks = new int[call.Arguments.Count];
        bool allArgsMatch = arityOk && staticOk && genericOk;

        if (allArgsMatch)
        {
            for (int i = 0; i < call.Arguments.Count; i++)
            {
                if (i >= expectedParams.Count)
                {
                    ranks[i] = 1;
                    implicitCount++;
                    continue;
                }

                TypeRef paramType = genericSubst is { Count: > 0 }
                    ? SubstituteTypeRef(expectedParams[i], genericSubst)
                    : expectedParams[i];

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

                if (ContainsUncollapsedLiteral(argType))
                {
                    if (IsLiteralCompatibleWith(argType, paramType))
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
            IsNonGeneric: gpHandles.Count == 0);
    }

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

    private static LambdaExpression? UnwrapLambdaFromArgument(Expression expr)
    {
        while (expr is ParenthesizedExpression or UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand })
        {
            expr = expr is ParenthesizedExpression p ? p.Expression : ((UnaryExpression)expr).Operand;
        }
        return expr as LambdaExpression;
    }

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

        return false;
    }

    private (IReadOnlyList<SymbolHandle> Parameters, IReadOnlyList<SymbolHandle> GenericParameters, bool IsStatic) GetCallableShape(Symbol sym) =>
        sym switch
        {
            FunctionSymbol fn => (fn.Parameters, fn.GenericParameters, true),
            MethodSymbol m => (m.Parameters, m.GenericParameters, m.Flags.HasFlag(FunctionFlags.Static)),
            _ => ([], [], true)
        };

    private bool IsBoundUnqualifiedCall(Symbol sym) =>
        sym is MethodSymbol m && !m.Flags.HasFlag(FunctionFlags.Static) &&
        m.Parameters.Count > 0 && context.GetParameterSymbol(m.Parameters[0])?.IsReceiver == true;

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

    private int GetExpectedArgCountForFallback(Symbol sym, bool isTypeAccess, bool isMemberAccess)
    {
        var (paramHandles, _, isStatic) = GetCallableShape(sym);
        bool hasRecv = sym is MethodSymbol && !isStatic && paramHandles.Count > 0 &&
            context.GetParameterSymbol(paramHandles[0])?.IsReceiver == true;
        int skip = ((isMemberAccess && !isTypeAccess && hasRecv) || (!isMemberAccess && hasRecv)) ? 1 : 0;
        return Math.Max(0, paramHandles.Count - skip);
    }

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
                else if (gp.Syntax?.DefaultType is null && gp.ParameterKind is not GenericParameterKind.This and not GenericParameterKind.Lifetime) minRequired++;
            }
        }
        return explicitCount >= minRequired && (hasVariadic || explicitCount <= gpHandles.Count);
    }
}
