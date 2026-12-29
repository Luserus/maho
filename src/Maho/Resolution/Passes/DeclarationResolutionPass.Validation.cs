using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution.Layout;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    /// <summary>
    /// Checks for duplicate top-level type, nested/local type, and type-vs-alias declarations
    /// within the same namespace or enclosing scope.
    /// </summary>
    private void CheckDuplicateTypeDeclarations()
    {
        // 1. Top-level types
        var topGroups = new Dictionary<(NamespaceTrieNode?, SymbolPart), List<TypeSymbol>>();

        foreach (var type in context.TypeSymbols)
        {
            if (type.Name.IsWildcard)
                continue;

            var key = (type.ContainingNamespace, type.Name);

            if (!topGroups.TryGetValue(key, out var list))
            {
                list = [];
                topGroups[key] = list;
            }

            list.Add(type);
        }

        foreach (var (_, group) in topGroups)
        {
            if (group.Count <= 1)
                continue;

            CheckTypeGroup(group);
        }

        // 2. Nested and local types
        var nestedGroups = new Dictionary<(Scope, SymbolPart), List<NestedTypeSymbol>>();
        foreach (var type in context.NestedTypeSymbols)
        {
            if (type.Name.IsWildcard)
                continue;

            var key = (type.EnclosingScope, type.Name);

            if (!nestedGroups.TryGetValue(key, out var list))
            {
                list = [];
                nestedGroups[key] = list;
            }

            list.Add(type);
        }

        foreach (var (_, group) in nestedGroups)
        {
            if (group.Count <= 1)
                continue;

            CheckNestedTypeGroup(group);
        }

        // 3. Types vs Aliases and duplicate Aliases in same namespace
        var aliasesByKey = new Dictionary<(NamespaceTrieNode Ns, SymbolPart Name, int Arity), AliasSymbol>();
        foreach (var alias in context.AliasSymbols)
        {
            if (alias.ContainingNamespace != null)
            {
                var key = (alias.ContainingNamespace, alias.Name, alias.GenericParameters.Count);
                if (aliasesByKey.TryGetValue(key, out var firstAlias))
                {
                    var span = alias.Syntax?.Name.GetSpan() ?? alias.Syntax?.GetSpan() ?? default;
                    var firstSpan = firstAlias.Syntax?.Name.GetSpan() ?? firstAlias.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportDuplicateAliasDeclaration(
                        alias.Name.ToString(),
                        span,
                        firstSpan,
                        alias.Syntax?.GetSource(),
                        firstAlias.Syntax?.GetSource());
                }
                else
                {
                    aliasesByKey[key] = alias;
                }

                var matchingTypes = alias.ContainingNamespace.GetSymbols(alias.Name);

                foreach (var sym in matchingTypes)
                {
                    if (sym is TypeSymbol typeSym)
                    {
                        var span = alias.Syntax?.Name.GetSpan() ?? alias.Syntax?.GetSpan() ?? default;
                        var firstSpan = typeSym.Syntax?.Name.GetSpan() ?? typeSym.Syntax?.GetSpan() ?? default;
                        context.Diagnostics.ReportDuplicateAliasDeclaration(
                            alias.Name.ToString(),
                            span,
                            firstSpan,
                            alias.Syntax?.GetSource(),
                            typeSym.Syntax?.GetSource());
                    }
                }
            }
        }
    }

    /// <summary>Validates a group of same-named top-level types for conflicting partial kinds or duplicate declarations.</summary>
    private void CheckTypeGroup(List<TypeSymbol> group)
    {
        bool allPartial = group.All(static t => t.Flags.HasFlag(TypeFlags.Partial));

        if (allPartial)
        {
            var first = group[0];

            for (int i = 1; i < group.Count; i++)
            {
                var cur = group[i];

                if (cur.TypeKind != first.TypeKind)
                {
                    var span = cur.Syntax?.Name.GetSpan() ?? cur.Syntax?.GetSpan() ?? default;
                    var firstSpan = first.Syntax?.Name.GetSpan() ?? first.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportConflictingPartialTypeKinds(
                        cur.Name.ToString(),
                        first.TypeKind.ToString().ToLowerInvariant(),
                        cur.TypeKind.ToString().ToLowerInvariant(),
                        span,
                        firstSpan,
                        cur.Syntax?.GetSource(),
                        first.Syntax?.GetSource());
                }
            }

            return;
        }

        var firstDecl = group[0];
        var firstDeclSpan = firstDecl.Syntax?.Name.GetSpan() ?? firstDecl.Syntax?.GetSpan() ?? default;

        for (int i = 1; i < group.Count; i++)
        {
            var redecl = group[i];
            var redeclSpan = redecl.Syntax?.Name.GetSpan() ?? redecl.Syntax?.GetSpan() ?? default;
            context.Diagnostics.ReportDuplicateTypeDeclaration(
                redecl.Name.ToString(),
                redeclSpan,
                firstDeclSpan,
                redecl.Syntax?.GetSource(),
                firstDecl.Syntax?.GetSource());
        }
    }

    /// <summary>Validates a group of same-named nested or local types for conflicting partial kinds or duplicate declarations.</summary>
    private void CheckNestedTypeGroup(List<NestedTypeSymbol> group)
    {
        var allPartial = group.All(static t => t.Flags.HasFlag(TypeFlags.Partial));

        if (allPartial)
        {
            var first = group[0];
            for (int i = 1; i < group.Count; i++)
            {
                var cur = group[i];

                if (cur.TypeKind != first.TypeKind)
                {
                    var span = cur.Syntax?.Name.GetSpan() ?? cur.Syntax?.GetSpan() ?? default;
                    var firstSpan = first.Syntax?.Name.GetSpan() ?? first.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportConflictingPartialTypeKinds(
                        cur.Name.ToString(),
                        first.TypeKind.ToString().ToLowerInvariant(),
                        cur.TypeKind.ToString().ToLowerInvariant(),
                        span,
                        firstSpan,
                        cur.Syntax?.GetSource(),
                        first.Syntax?.GetSource());
                }
            }

            return;
        }

        var firstDecl = group[0];
        var firstDeclSpan = firstDecl.Syntax?.Name.GetSpan() ?? firstDecl.Syntax?.GetSpan() ?? default;

        for (int i = 1; i < group.Count; i++)
        {
            var redecl = group[i];
            var redeclSpan = redecl.Syntax?.Name.GetSpan() ?? redecl.Syntax?.GetSpan() ?? default;
            context.Diagnostics.ReportDuplicateTypeDeclaration(
                redecl.Name.ToString(),
                redeclSpan,
                firstDeclSpan,
                redecl.Syntax?.GetSource(),
                firstDecl.Syntax?.GetSource());
        }
    }

    /// <summary>Detects and reports inheritance cycles across all top-level and nested types.</summary>
    private void CheckCyclicTypeHierarchies()
    {
        var reported = new HashSet<SymbolHandle>();

        foreach (var type in context.TypeSymbols)
        {
            var handle = ResolutionContext.GetHandle(type);

            if (!reported.Contains(handle) && HasInheritanceCycle(handle, [handle]))
            {
                reported.Add(handle);
                var span = type.Syntax?.Name.GetSpan() ?? type.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportCyclicTypeHierarchy(span, type.Name.ToString(), type.Syntax?.GetSource());
            }
        }

        foreach (var type in context.NestedTypeSymbols)
        {
            var handle = ResolutionContext.GetHandle(type);

            if (!reported.Contains(handle) && HasInheritanceCycle(handle, [handle]))
            {
                reported.Add(handle);
                var span = type.Syntax?.Name.GetSpan() ?? type.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportCyclicTypeHierarchy(span, type.Name.ToString(), type.Syntax?.GetSource());
            }
        }
    }

    /// <summary>Clears the contiguity cache and computes C3 linearized base lists for all top-level and nested types.</summary>
    private void LinearizeAndDeduplicateAllBases()
    {
        TypeContiguityAnalyzer.ClearCache();

        foreach (var type in context.TypeSymbols)
        {
            LinearizeType(type, ResolutionContext.GetHandle(type), b => type.LinearizedBases = b);
        }

        foreach (var type in context.NestedTypeSymbols)
        {
            LinearizeType(type, ResolutionContext.GetHandle(type), b => type.LinearizedBases = b);
        }
    }

    /// <summary>Computes C3 base linearization for a single type symbol, reporting a diagnostic if linearization fails.</summary>
    private void LinearizeType(Symbol typeSymbol, SymbolHandle handle, Action<List<SymbolHandle>> setLinearizedBases)
    {
        if (C3Linearizer.TryLinearize(handle, context, out var linearization))
        {
            setLinearizedBases(linearization);
        }
        else
        {
            var span = (typeSymbol as TypeSymbol)?.Syntax?.Name.GetSpan() ??
                       (typeSymbol as NestedTypeSymbol)?.Syntax?.Name.GetSpan() ?? default;
            var source = (typeSymbol as TypeSymbol)?.Syntax?.GetSource() ??
                         (typeSymbol as NestedTypeSymbol)?.Syntax?.GetSource();
            context.Diagnostics.ReportInconsistentInheritanceOrder(span, typeSymbol.Name.ToString(), source);
        }
    }

    /// <summary>
    /// Validates constructor base initializer clauses: rejects base clauses on non-constructors,
    /// checks base membership and duplicates, and enforces explicit initialization for bases without parameterless constructors.
    /// </summary>
    private void ValidateConstructorBaseInitializers()
    {
        // 1. Top-level functions cannot have base initializers
        foreach (var function in context.FunctionSymbols)
        {
            if (function.Syntax?.Signature.BaseClause is { } baseClause)
            {
                context.Diagnostics.ReportInvalidBaseInitializerOnOrdinaryFunction(
                    baseClause.GetSpan() ?? default,
                    function.Syntax.GetSource());
            }
        }

        // 2. Member methods
        foreach (var method in context.MethodSymbols)
        {
            if (method.Syntax is null)
                continue;

            bool isConstructor = ResolutionContext.IsConstructorMethod(context, method);
            var baseClause = method.Syntax.Signature.BaseClause;

            if (!isConstructor)
            {
                if (baseClause is not null)
                {
                    context.Diagnostics.ReportInvalidBaseInitializerOnOrdinaryFunction(
                        baseClause.GetSpan() ?? default,
                        method.Syntax.GetSource());
                }
                continue;
            }

            // Method IS a constructor
            if (method.Parent is not { } parentHandle)
                continue;

            var parentSym = context.GetSymbol(parentHandle);
            string parentName = parentSym?.Name.Text ?? "Type";
            IReadOnlyList<SymbolHandle> linearizedBases = parentSym switch
            {
                TypeSymbol ts => ts.LinearizedBases,
                NestedTypeSymbol nts => nts.LinearizedBases,
                _ => []
            };

            var validBaseHandles = new HashSet<SymbolHandle>(linearizedBases.Skip(1));
            var initializedBases = new HashSet<SymbolHandle>();

            if (baseClause is not null)
            {
                var scope = GetOwnedScope(method);
                foreach (var init in baseClause.Initializers)
                {
                    var targetType = ResolveType(init.BaseType, scope, reportDiagnostics: true);
                    if (targetType.Handle is { } targetHandle)
                    {
                        targetHandle = context.UnwrapAlias(targetHandle);
                        if (!validBaseHandles.Contains(targetHandle))
                        {
                            var targetName = context.GetTypeSymbol(targetHandle)?.Name.Text ?? targetType.ToString();
                            context.Diagnostics.ReportTypeIsNotBaseOf(
                                init.BaseType.GetSpan() ?? default,
                                targetName,
                                parentName,
                                method.Syntax.GetSource());
                        }
                        else
                        {
                            if (!initializedBases.Add(targetHandle))
                            {
                                var targetName = context.GetTypeSymbol(targetHandle)?.Name.Text ?? targetType.ToString();
                                context.Diagnostics.ReportDuplicateBaseInitializer(
                                    init.BaseType.GetSpan() ?? default,
                                    targetName,
                                    method.Syntax.GetSource());
                            }
                        }
                    }
                }
            }

            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structH);
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Enum, out var enumH);

            // Check if any base in the hierarchy requires explicit initialization
            foreach (var bHandle in validBaseHandles)
            {
                // Skip built-in Struct / Enum
                if (bHandle == structH || bHandle == enumH)
                    continue;

                if (context.GetSymbol(bHandle) is not { } bSym)
                    continue;

                if (bSym is TypeSymbol { TypeKind: TypeKind.Trait } or NestedTypeSymbol { TypeKind: TypeKind.Trait })
                    continue;

                // Check if bSym has constructors
                var bScope = GetOwnedScope(bSym);
                var constructors = bScope.Symbols.Values
                    .OfType<MethodSymbol>()
                    .Where(m => ResolutionContext.IsConstructorMethod(context, m))
                    .ToList();

                // If bSym declares at least one constructor, and none of them is parameterless (excluding receiver),
                // then it requires explicit initialization!
                if (constructors.Count > 0 && !constructors.Any(m => NonReceiverParameterCount(m) == 0))
                {
                    if (!initializedBases.Contains(bHandle))
                    {
                        var span = baseClause?.GetSpan() ??
                                   method.Syntax.Signature.Identifier.GetSpan() ??
                                   method.Syntax.GetSpan() ?? default;
                        context.Diagnostics.ReportBaseConstructorRequiresExplicitInit(
                            span,
                            bSym.Name.Text,
                            method.Syntax.GetSource());
                    }
                }
            }
        }
    }

    private int NonReceiverParameterCount(MethodSymbol method)
    {
        if (method.Parameters.Count > 0 &&
            context.GetParameterSymbol(method.Parameters[0]) is { IsReceiver: true })
        {
            return method.Parameters.Count - 1;
        }
        return method.Parameters.Count;
    }

    /// <summary>Recursively checks whether <paramref name="current"/> participates in an inheritance cycle along <paramref name="path"/>.</summary>
    private bool HasInheritanceCycle(SymbolHandle current, HashSet<SymbolHandle> path)
    {
        IReadOnlyList<TypeRef> baseTypes;

        if (current.Kind == SymbolKind.Type && context.GetTypeSymbol(current) is { } typeSym)
            baseTypes = typeSym.BaseTypes;
        else if (current.Kind == SymbolKind.NestedType && context.GetNestedTypeSymbol(current) is { } nestedTypeSym)
            baseTypes = nestedTypeSym.BaseTypes;
        else
            return false;

        foreach (var baseType in baseTypes)
        {
            var underlying = context.GetType(baseType);

            if (underlying is not { } baseHandle)
                continue;

            if (path.Contains(baseHandle))
                return true;

            path.Add(baseHandle);

            if (HasInheritanceCycle(baseHandle, path))
                return true;

            path.Remove(baseHandle);
        }

        return false;
    }

    /// <summary>Groups top-level functions and member/local methods by scope and name and validates duplicates and partial signatures.</summary>
    private void CheckDuplicateAndPartialFunctions()
    {
        // 1. Top-level functions
        var topGroups = new Dictionary<(NamespaceTrieNode?, SymbolPart), List<FunctionSignatureInfo>>();

        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Name.IsWildcard)
                continue;

            var key = (fn.ContainingNamespace, fn.Name);

            if (!topGroups.TryGetValue(key, out var list))
            {
                list = [];
                topGroups[key] = list;
            }

            list.Add(new FunctionSignatureInfo(fn, fn.Flags, fn.Syntax, fn.GenericParameters, fn.Parameters, fn.ReturnType));
        }

        foreach (var (_, group) in topGroups)
            ValidateFunctionSignatureGroup(group);

        // 2. Member & Local methods
        var methodGroups = new Dictionary<(Scope, SymbolPart, SymbolName?), List<FunctionSignatureInfo>>();

        foreach (var m in context.MethodSymbols)
        {
            if (m.Name.IsWildcard)
                continue;

            var key = (m.EnclosingScope, m.Name, m.ExplicitTraitName);

            if (!methodGroups.TryGetValue(key, out var list))
            {
                list = [];
                methodGroups[key] = list;
            }

            list.Add(new FunctionSignatureInfo(m, m.Flags, m.Syntax, m.GenericParameters, m.Parameters, m.ReturnType));
        }

        foreach (var (_, group) in methodGroups)
            ValidateFunctionSignatureGroup(group);
    }

    /// <summary>
    /// Validates a group of same-named functions or methods for receiver-only overloads,
    /// duplicate declarations, multiple partial bodies, and conflicting partial return types.
    /// </summary>
    private void ValidateFunctionSignatureGroup(List<FunctionSignatureInfo> group)
    {
        if (group.Count <= 1)
            return;

        // Check for conflicting methods differing solely by receiver
        for (int i = 0; i < group.Count; i++)
        {
            var fnA = group[i];
            bool hasReceiverA = fnA.Parameters.Count > 0 &&
                                context.GetParameterSymbol(fnA.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;
            if (!hasReceiverA)
                continue;

            var nonReceiverA = fnA.Parameters.Skip(1).ToList();

            for (int j = i + 1; j < group.Count; j++)
            {
                var fnB = group[j];
                bool hasReceiverB = fnB.Parameters.Count > 0 &&
                                    context.GetParameterSymbol(fnB.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;
                if (!hasReceiverB)
                    continue;

                var nonReceiverB = fnB.Parameters.Skip(1).ToList();

                if (SignaturesMatch(fnA.GenericParameters, nonReceiverA, fnB.GenericParameters, nonReceiverB))
                {
                    var recvA = context.GetParameterSymbol(fnA.Parameters[0])?.Syntax?.Declarator.ReceiverKind;
                    var recvB = context.GetParameterSymbol(fnB.Parameters[0])?.Syntax?.Declarator.ReceiverKind;

                    if (recvA != recvB)
                    {
                        var firstSpan = fnA.Syntax?.Signature.Identifier.GetSpan() ?? fnA.Syntax?.GetSpan() ?? default;
                        var redeclSpan = fnB.Syntax?.Signature.Identifier.GetSpan() ?? fnB.Syntax?.GetSpan() ?? default;
                        context.Diagnostics.ReportMethodOverloadSolelyByReceiver(
                            fnB.Symbol.Name.ToString(),
                            redeclSpan,
                            firstSpan,
                            fnB.Syntax?.GetSource(),
                            fnA.Syntax?.GetSource());
                    }
                }
            }
        }

        // Partition into sub-groups by parameter signature
        var subGroups = new List<List<FunctionSignatureInfo>>();

        foreach (var fn in group)
        {
            bool added = false;

            foreach (var sub in subGroups)
            {
                if (SignaturesMatch(sub[0].GenericParameters, sub[0].Parameters, fn.GenericParameters, fn.Parameters) &&
                    (!IsCastOperatorMethod(sub[0].Symbol) || !IsCastOperatorMethod(fn.Symbol) || sub[0].ReturnType.Equals(fn.ReturnType)))
                {
                    sub.Add(fn);
                    added = true;
                    break;
                }
            }

            if (!added)
                subGroups.Add([fn]);
        }

        foreach (var subGroup in subGroups)
        {
            if (subGroup.Count <= 1)
                continue;

            bool allPartial = subGroup.All(static f => f.Flags.HasFlag(FunctionFlags.Partial));

            if (allPartial)
            {
                // Partial function: unlimited without body allowed. At most one with body.
                var withBodies = new List<FunctionSignatureInfo>();
                foreach (var fn in subGroup)
                    if (fn.Syntax?.Body is not null and not FunctionEmptyBody)
                        withBodies.Add(fn);

                if (withBodies.Count > 1)
                {
                    var firstBody = withBodies[0];
                    var firstSpan = firstBody.Syntax?.Body.GetSpan() ?? firstBody.Syntax?.GetSpan() ?? default;

                    for (int i = 1; i < withBodies.Count; i++)
                    {
                        var redecl = withBodies[i];
                        var redeclSpan = redecl.Syntax?.Body.GetSpan() ?? redecl.Syntax?.GetSpan() ?? default;
                        var fnName = redecl.Symbol.Name.ToString();
                        context.Diagnostics.ReportMultiplePartialFunctionBodies(
                            fnName,
                            redeclSpan,
                            firstSpan,
                            redecl.Syntax?.GetSource(),
                            firstBody.Syntax?.GetSource());
                    }
                }

                // Check return type consistency
                var firstReturn = subGroup[0].ReturnType;
                var firstSyntax = subGroup[0].Syntax;

                for (int i = 1; i < subGroup.Count; i++)
                {
                    var cur = subGroup[i];
                    if (firstReturn != cur.ReturnType && (firstReturn.IsResolved || cur.ReturnType.IsResolved))
                    {
                        var span = cur.Syntax?.Signature.ReturnType.GetSpan() ?? cur.Syntax?.GetSpan() ?? default;
                        var firstSpan = firstSyntax?.Signature.ReturnType.GetSpan() ?? firstSyntax?.GetSpan() ?? default;
                        var fnName = cur.Symbol.Name.ToString();
                        context.Diagnostics.ReportConflictingPartialFunctionReturnTypes(
                            fnName,
                            span,
                            firstSpan,
                            cur.Syntax?.GetSource(),
                            firstSyntax?.GetSource());
                    }
                }
            }
            else
            {
                // Not all partial -> duplicate function declaration error
                var first = subGroup[0];
                var firstSpan = first.Syntax?.Signature.Identifier.GetSpan() ?? first.Syntax?.GetSpan() ?? default;

                for (int i = 1; i < subGroup.Count; i++)
                {
                    var redecl = subGroup[i];
                    var fnName = redecl.Symbol.Name.ToString();

                    if (fnName == "Main")
                    {
                        var earlierInSameFile = subGroup.Take(i).FirstOrDefault(prev => prev.Syntax?.GetSource() == redecl.Syntax?.GetSource());
                        if (earlierInSameFile.Symbol is null)
                        {
                            // First declaration of 'Main' in this file; multi-file Main is disambiguated by ValidateMainEntryPoints.
                            continue;
                        }
                    }

                    var redeclSpan = redecl.Syntax?.Signature.Identifier.GetSpan() ?? redecl.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportDuplicateFunctionDeclaration(
                        fnName,
                        redeclSpan,
                        firstSpan,
                        redecl.Syntax?.GetSource(),
                        first.Syntax?.GetSource());
                }
            }
        }
    }

    /// <summary>Determines whether <paramref name="symbol"/> is an explicit or implicit cast operator method.</summary>
    private bool IsCastOperatorMethod(Symbol symbol)
    {
        if (symbol is not MethodSymbol method)
            return false;

        if (method.ExplicitTraitName is { } ein)
        {
            return IsOperatorTraitName(OperatorKind.ExplicitCast, ein.Last) ||
                   IsOperatorTraitName(OperatorKind.ImplicitCast, ein.Last);
        }

        return IsOperatorMethodName(OperatorKind.ExplicitCast, method.Name) ||
               IsOperatorMethodName(OperatorKind.ImplicitCast, method.Name);
    }

    /// <summary>Determines whether <paramref name="name"/> matches any discovered operator trait for <paramref name="kind"/> without string materialization.</summary>
    private bool IsOperatorTraitName(OperatorKind kind, SymbolPart name)
    {
        if (!context.DiscoveredOperators.TryGetOperators(kind, out var ops))
            return false;
        foreach (var op in ops)
        {
            if (context.GetTypeSymbol(op.TraitHandle) is { } ifaceSym && ifaceSym.Name.MatchesName(name))
                return true;
        }
        return false;
    }

    /// <summary>Determines whether <paramref name="name"/> matches any discovered operator method for <paramref name="kind"/> without string materialization.</summary>
    private bool IsOperatorMethodName(OperatorKind kind, SymbolPart name)
    {
        if (!context.DiscoveredOperators.TryGetOperators(kind, out var ops))
            return false;
        foreach (var op in ops)
        {
            if (context.GetMethodSymbol(op.MethodHandle) is { } opMethod && opMethod.Name.MatchesName(name))
                return true;
        }
        return false;
    }

    /// <summary>Determines whether two function signatures have the same generic arity and matching parameter types.</summary>
    private bool SignaturesMatch(IReadOnlyList<SymbolHandle> genericParamsA, List<SymbolHandle> paramsA, IReadOnlyList<SymbolHandle> genericParamsB, List<SymbolHandle> paramsB)
    {
        if (genericParamsA.Count != genericParamsB.Count)
            return false;

        if (paramsA.Count != paramsB.Count)
            return false;

        for (int i = 0; i < paramsA.Count; i++)
        {
            var paramA = context.ParameterSymbols[paramsA[i].ID];
            var paramB = context.ParameterSymbols[paramsB[i].ID];

            if (!ParameterTypesMatch(paramA.Type, genericParamsA, paramB.Type, genericParamsB, paramA.Syntax, paramB.Syntax))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Compares two parameter types for signature equivalence, accounting for generic parameter positions,
    /// safe immutable aliases, compound semantic types, and fallback syntax text.
    /// </summary>
    private bool ParameterTypesMatch(TypeRef typeA, IReadOnlyList<SymbolHandle> genericParamsA, TypeRef typeB, IReadOnlyList<SymbolHandle> genericParamsB, Parameter? syntaxA, Parameter? syntaxB)
    {
        var unwrappedA = context.UnwrapAlias(typeA);
        var unwrappedB = context.UnwrapAlias(typeB);

        int genIndexA = -1;

        if (unwrappedA.IsResolved && unwrappedA.Handle is { } hA)
        {
            for (int k = 0; k < genericParamsA.Count; k++)
                if (genericParamsA[k] == hA)
                {
                    genIndexA = k;
                    break;
                }
        }

        int genIndexB = -1;

        if (unwrappedB.IsResolved && unwrappedB.Handle is { } hB)
        {
            for (int k = 0; k < genericParamsB.Count; k++)
                if (genericParamsB[k] == hB)
                {
                    genIndexB = k;
                    break;
                }
        }

        if (genIndexA >= 0 || genIndexB >= 0)
            return genIndexA == genIndexB;

        // Safe alias &T / mut &T shares the exact ABI representation of T& / T mut&.
        if (unwrappedA.SpecialType is AliasSemanticType { IsUnsafe: false } safeAlA &&
            unwrappedB.SpecialType is ReferenceSemanticType refBMatch)
        {
            return safeAlA.IsMutable == refBMatch.IsMutable &&
                   ParameterTypesMatch(safeAlA.TargetType, genericParamsA, refBMatch.ElementType, genericParamsB, null, null);
        }

        if (unwrappedB.SpecialType is AliasSemanticType { IsUnsafe: false } safeAlB &&
            unwrappedA.SpecialType is ReferenceSemanticType refAMatch)
        {
            return safeAlB.IsMutable == refAMatch.IsMutable &&
                   ParameterTypesMatch(refAMatch.ElementType, genericParamsA, safeAlB.TargetType, genericParamsB, null, null);
        }

        // An immutable safe alias &T at call-site Foo(v) can refer to both T and &T, causing ambiguity.
        if (unwrappedA.SpecialType is AliasSemanticType aliasA && !aliasA.IsMutable)
        {
            if (unwrappedB.SpecialType is AliasSemanticType aliasB)
            {
                if (aliasA.IsMutable == aliasB.IsMutable)
                    return ParameterTypesMatch(aliasA.TargetType, genericParamsA, aliasB.TargetType, genericParamsB, null, null);
                return false;
            }
            return ParameterTypesMatch(aliasA.TargetType, genericParamsA, unwrappedB, genericParamsB, null, null);
        }

        if (unwrappedB.SpecialType is AliasSemanticType aliasB2 && !aliasB2.IsMutable)
        {
            return ParameterTypesMatch(unwrappedA, genericParamsA, aliasB2.TargetType, genericParamsB, null, null);
        }

        if (unwrappedA.IsSpecial || unwrappedB.IsSpecial)
        {
            if (unwrappedA.Kind != unwrappedB.Kind)
                return false;

            return (unwrappedA.SpecialType, unwrappedB.SpecialType) switch
            {
                (PointerSemanticType pA, PointerSemanticType pB) =>
                    pA.IsMutable == pB.IsMutable && ParameterTypesMatch(pA.ElementType, genericParamsA, pB.ElementType, genericParamsB, null, null),
                (ReferenceSemanticType rA, ReferenceSemanticType rB) =>
                    rA.IsMutable == rB.IsMutable && ParameterTypesMatch(rA.ElementType, genericParamsA, rB.ElementType, genericParamsB, null, null),
                (SliceSemanticType sA, SliceSemanticType sB) =>
                    sA.Dimension == sB.Dimension && ParameterTypesMatch(sA.ElementType, genericParamsA, sB.ElementType, genericParamsB, null, null),
                (ArraySemanticType aA, ArraySemanticType aB) =>
                    aA.Dimension == aB.Dimension &&
                    ParameterTypesMatch(aA.ElementType, genericParamsA, aB.ElementType, genericParamsB, null, null) &&
                    (aA.Size == aB.Size || Nullable.Equals(aA.Size.GetSpan(), aB.Size.GetSpan())),
                (OptionalSemanticType oA, OptionalSemanticType oB) =>
                    ParameterTypesMatch(oA.ElementType, genericParamsA, oB.ElementType, genericParamsB, null, null),
                (TupleSemanticType tA, TupleSemanticType tB) when tA.Elements.Count == tB.Elements.Count =>
                    tA.Elements.Zip(tB.Elements).All(pair =>
                        ParameterTypesMatch(pair.First.Type, genericParamsA, pair.Second.Type, genericParamsB, null, null) &&
                        string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal)),
                (AliasSemanticType alA, AliasSemanticType alB) =>
                    alA.IsMutable == alB.IsMutable && ParameterTypesMatch(alA.TargetType, genericParamsA, alB.TargetType, genericParamsB, null, null),
                _ => unwrappedA.Equals(unwrappedB)
            };
        }

        if (unwrappedA.IsResolved && unwrappedB.IsResolved)
        {
            var targetA = context.GetType(unwrappedA) ?? unwrappedA.Handle;
            var targetB = context.GetType(unwrappedB) ?? unwrappedB.Handle;

            return targetA == targetB;
        }

        if (syntaxA?.Declarator.Type is { } sTypeA && syntaxB?.Declarator.Type is { } sTypeB)
        {
            var textA = sTypeA.GetSpan() is { } spA && sTypeA.GetSource() is { } srcA ? srcA.ToString(spA) : null;
            var textB = sTypeB.GetSpan() is { } spB && sTypeB.GetSource() is { } srcB ? srcB.ToString(spB) : null;

            if (textA != null && textB != null)
                return string.Equals(textA, textB, StringComparison.Ordinal);
        }

        return typeA == typeB;
    }

    /// <summary>Checks for duplicate declarations among globals, fields, parameters, and same-scope local variables (allowing inner-block shadowing).</summary>
    private void CheckDuplicateVariables()
    {
        // 1. Global variables
        var globalGroups = new Dictionary<(NamespaceTrieNode?, SymbolPart), List<GlobalVariableSymbol>>();
        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Name.IsWildcard)
                continue;
            AddToGroup(globalGroups, (global.ContainingNamespace, global.Name), global);
        }
        ReportDuplicateGroupList(globalGroups.Values, static (v, pass) => (pass.GetVariableIdentifierSpan(v.Syntax, v.Name), v.Syntax?.GetSource()), static v => v.Name);

        // 2. Fields in product types
        var fieldGroups = new Dictionary<(SymbolHandle?, SymbolPart), List<FieldSymbol>>();
        var variadicPacksByParent = new Dictionary<SymbolHandle, List<FieldSymbol>>();
        foreach (var field in context.FieldSymbols)
        {
            if (field.Name.IsWildcard)
                continue;
            AddToGroup(fieldGroups, (field.Parent, field.Name), field);
            if (field.IsVariadicPack && field.Parent is { } parentH)
            {
                if (!variadicPacksByParent.TryGetValue(parentH, out var packs))
                {
                    packs = [];
                    variadicPacksByParent[parentH] = packs;
                }
                packs.Add(field);
            }
        }
        ReportDuplicateGroupList(fieldGroups.Values, static (v, pass) => (pass.GetVariableIdentifierSpan(v.Syntax, v.Name), v.Syntax?.GetSource()), static v => v.Name);

        foreach (var (parentH, packs) in variadicPacksByParent)
        {
            var unwrappedParent = context.UnwrapAlias(parentH);
            if (context.GetSymbol(unwrappedParent) is not { } parentSym)
                continue;

            var parentScope = GetOwnedScope(parentSym);
            foreach (var sym in parentScope.Symbols.Values)
            {
                if (sym is not (FieldSymbol or PropertySymbol or MethodSymbol) || sym.Name.IsWildcard)
                    continue;
                if (sym is FieldSymbol fs && fs.IsVariadicPack)
                    continue;

                var symName = sym.Name.Text;
                foreach (var pack in packs)
                {
                    var packName = pack.Name.Text;
                    if (!IsPositiveUnpackedSuffix(symName, packName))
                        continue;

                    (TextSpan conflictSpan, SourceText? conflictSource) = sym switch
                    {
                        FieldSymbol cf => (GetVariableIdentifierSpan(cf.Syntax, cf.Name), cf.Syntax?.GetSource()),
                        PropertySymbol cp => (cp.Syntax?.Identifier.GetSpan() ?? cp.Syntax?.GetSpan() ?? default, cp.Syntax?.GetSource()),
                        MethodSymbol cm => (cm.Syntax?.Signature.Identifier.GetSpan() ?? cm.Syntax?.GetSpan() ?? default, cm.Syntax?.GetSource()),
                        _ => (default, null)
                    };
                    var packSpan = GetVariableIdentifierSpan(pack.Syntax, pack.Name);
                    context.Diagnostics.ReportVariadicFieldNameConflict(
                        conflictSpan,
                        symName,
                        packName,
                        packSpan,
                        conflictSource,
                        pack.Syntax?.GetSource());
                }
            }
        }

        // 3. Parameters and same-scope local variables (inner block scopes may still shadow outer blocks)
        var firstParamByScope = new Dictionary<(Scope, SymbolPart), ParameterSymbol>();
        var paramGroups = new Dictionary<(Scope, SymbolPart), List<ParameterSymbol>>();
        foreach (var param in context.ParameterSymbols)
        {
            if (param.Name.IsWildcard || param.EnclosingScope.IsSink || (param.IsReceiver && param.Syntax is null))
                continue;
            var key = (param.EnclosingScope, param.Name);
            firstParamByScope.TryAdd(key, param);
            AddToGroup(paramGroups, key, param);
        }
        ReportDuplicateGroupList(paramGroups.Values, static (p, pass) => (pass.GetParameterIdentifierSpan(p), p.Syntax?.GetSource()), static p => p.Name);

        var localGroups = new Dictionary<(Scope, SymbolPart), List<LocalVariableSymbol>>();
        foreach (var local in context.LocalVariableSymbols)
        {
            if (local.Name.IsWildcard || local.EnclosingScope.IsSink)
                continue;

            var key = (local.EnclosingScope, local.Name);
            if (firstParamByScope.TryGetValue(key, out var collidingParam))
            {
                var firstSpan = GetParameterIdentifierSpan(collidingParam);
                var redeclSpan = GetLocalVariableIdentifierSpan(local, out var redeclSource);
                context.Diagnostics.ReportDuplicateVariableDeclaration(
                    local.Name.ToString(),
                    redeclSpan,
                    firstSpan,
                    redeclSource,
                    collidingParam.Syntax?.GetSource());
                continue;
            }

            AddToGroup(localGroups, key, local);
        }
        ReportDuplicateGroupList(localGroups.Values, static (lv, pass) =>
        {
            var sp = pass.GetLocalVariableIdentifierSpan(lv, out var src);
            return (sp, src);
        }, static lv => lv.Name);
    }

    private static void AddToGroup<TKey, TVal>(Dictionary<TKey, List<TVal>> groups, TKey key, TVal value) where TKey : notnull
    {
        if (!groups.TryGetValue(key, out var list))
        {
            list = [];
            groups[key] = list;
        }
        list.Add(value);
    }

    private static bool IsPositiveUnpackedSuffix(string candidate, string packPrefix)
    {
        if (candidate.Length <= packPrefix.Length || !candidate.StartsWith(packPrefix, StringComparison.Ordinal))
            return false;

        int firstDigit = packPrefix.Length;
        if (candidate[firstDigit] is < '1' or > '9')
            return false;

        for (int i = firstDigit + 1; i < candidate.Length; i++)
        {
            if (candidate[i] is < '0' or > '9')
                return false;
        }
        return true;
    }

    private void ReportDuplicateGroupList<TSymbol>(
        IEnumerable<List<TSymbol>> groups,
        Func<TSymbol, DeclarationResolutionPass, (TextSpan Span, SourceText? Source)> getSpanAndSource,
        Func<TSymbol, SymbolPart> getName)
    {
        foreach (var group in groups)
        {
            if (group.Count <= 1)
                continue;

            var first = group[0];
            var (firstSpan, firstSource) = getSpanAndSource(first, this);

            for (int i = 1; i < group.Count; i++)
            {
                var redecl = group[i];
                var (redeclSpan, redeclSource) = getSpanAndSource(redecl, this);
                context.Diagnostics.ReportDuplicateVariableDeclaration(
                    getName(redecl).ToString(),
                    redeclSpan,
                    firstSpan,
                    redeclSource,
                    firstSource);
            }
        }
    }

    private TextSpan GetParameterIdentifierSpan(ParameterSymbol param)
    {
        if (param.Syntax is null)
            return default;
        var decl = param.Syntax.Declarator;
        return decl.Identifier.GetSpan() ?? decl.GetSpan() ?? param.Syntax.GetSpan() ?? default;
    }

    private TextSpan GetLocalVariableIdentifierSpan(LocalVariableSymbol local, out SourceText? source)
    {
        if (local.Syntax is not null)
        {
            source = local.Syntax.GetSource();
            return GetVariableIdentifierSpan(local.Syntax, local.Name);
        }

        if (local.DeclarationNode is VariablePattern vp)
        {
            source = vp.GetSource();
            return vp.Name.GetSpan() ?? vp.GetSpan() ?? default;
        }

        source = local.DeclarationNode?.GetSource();
        return local.DeclarationNode?.GetSpan() ?? default;
    }

    /// <summary>Returns the source span of the identifier matching <paramref name="name"/> in a variable or tuple-destructuring declaration.</summary>
    private TextSpan GetVariableIdentifierSpan(VariableDeclaration? syntax, SymbolPart name)
    {
        if (syntax != null)
        {
            var declarator = syntax.Declarator;
            if (declarator.Identifier is TupleName tupleName)
            {
                foreach (var elem in tupleName.Elements)
                    if (context.GetScopedSymbolName(elem).Last == name)
                        return elem.GetSpan() ?? declarator.GetSpan() ?? syntax.GetSpan() ?? default;
            }
            else if (context.GetScopedSymbolName(declarator.Identifier).Last == name)
                return declarator.Identifier.GetSpan() ?? declarator.GetSpan() ?? syntax.GetSpan() ?? default;

            return syntax.GetSpan() ?? default;
        }

        return default;
    }

    /// <summary>Checks for duplicate property declarations within the same scope.</summary>
    private void CheckDuplicateProperties()
    {
        var propGroups = new Dictionary<(Scope, SymbolPart), List<PropertySymbol>>();

        foreach (var prop in context.PropertySymbols)
        {
            if (prop.Name.IsWildcard)
                continue;

            var key = (prop.EnclosingScope, prop.Name);

            if (!propGroups.TryGetValue(key, out var list))
            {
                list = [];
                propGroups[key] = list;
            }

            list.Add(prop);
        }

        foreach (var (_, group) in propGroups)
        {
            if (group.Count <= 1)
                continue;

            var first = group[0];
            var firstSpan = first.Syntax?.Identifier.GetSpan() ?? first.Syntax?.GetSpan() ?? default;

            for (int i = 1; i < group.Count; i++)
            {
                var redecl = group[i];
                var redeclSpan = redecl.Syntax?.Identifier.GetSpan() ?? redecl.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportDuplicatePropertyDeclaration(
                    redecl.Name.ToString(),
                    redeclSpan,
                    firstSpan,
                    redecl.Syntax?.GetSource(),
                    first.Syntax?.GetSource());
            }
        }
    }

    /// <summary>
    /// Validates all <c>Main</c> declarations (rejecting member <c>Main</c> methods and invalid signatures)
    /// and selects or reports ambiguity for <see cref="ResolutionContext.EntryPoint"/>.
    /// </summary>
    private void ValidateMainEntryPoints()
    {
        // 1. Ensure 'Main' is not declared on any type (method)
        foreach (var m in context.MethodSymbols)
        {
            if (m.Name.MatchesText("Main") && m.Syntax is not null)
            {
                var span = m.Syntax.Signature.Identifier.GetSpan() ?? m.Syntax.GetSpan() ?? default;
                context.Diagnostics.ReportMainMustBeTopLevel(span, m.Syntax.GetSource());
            }
        }

        // 2. Discover and validate top-level Main functions
        var validMainCandidates = new List<FunctionSymbol>();

        foreach (var fn in context.FunctionSymbols)
        {
            if (!fn.Name.MatchesText("Main"))
                continue;

            // Synthetic top-level statements Main (syntax is null)
            if (fn.Syntax is null)
                continue;

            var span = fn.Syntax.Signature.Identifier.GetSpan() ?? fn.Syntax.GetSpan() ?? default;
            var source = fn.Syntax.GetSource();

            // Must not be generic
            if (fn.GenericParameters.Count > 0)
            {
                context.Diagnostics.ReportInvalidMainSignature(span, source);
                continue;
            }

            // Return type must be void (Unit) or int32 (Int32)
            bool isValidReturn = IsVoidType(fn.ReturnType) || IsInt32Type(fn.ReturnType);
            if (!isValidReturn)
            {
                context.Diagnostics.ReportInvalidMainSignature(span, source);
                continue;
            }

            // Parameters: 0 or 1 parameter of Array<Str> / Span<Str>
            if (fn.Parameters.Count == 0)
            {
                validMainCandidates.Add(fn);
            }
            else if (fn.Parameters.Count == 1)
            {
                var param = context.GetParameterSymbol(fn.Parameters[0]);
                var paramType = param?.Type ?? TypeRef.Error;
                if (IsValidStringCollectionParam(paramType))
                {
                    validMainCandidates.Add(fn);
                }
                else
                {
                    context.Diagnostics.ReportInvalidMainSignature(span, source);
                }
            }
            else
            {
                context.Diagnostics.ReportInvalidMainSignature(span, source);
            }
        }

        // 3. Disambiguate entry point
        if (validMainCandidates.Count == 1)
        {
            context.EntryPoint = ResolutionContext.GetHandle(validMainCandidates[0]);
        }
        else if (validMainCandidates.Count == 0)
        {
            foreach (var fn in context.FunctionSymbols)
            {
                if (fn.SpecialKind == SpecialFunctionKind.ModuleInit && fn.Syntax is null)
                {
                    context.EntryPoint = ResolutionContext.GetHandle(fn);
                    break;
                }
            }
        }
        else if (validMainCandidates.Count > 1)
        {
            var entryFileOption = context.Options.EntryFile;
            if (entryFileOption is not null)
            {
                var matching = validMainCandidates.Where(fn => MatchesEntryFile(fn, entryFileOption)).ToList();
                if (matching.Count == 1)
                {
                    context.EntryPoint = ResolutionContext.GetHandle(matching[0]);
                }
                else if (matching.Count > 1)
                {
                    var span = matching[0].Syntax?.Signature.Identifier.GetSpan() ?? default;
                    context.Diagnostics.ReportAmbiguousMainEntryPoint(
                        span,
                        $"ambiguous entry point: multiple 'Main' functions found in entry file '{entryFileOption}'",
                        matching[0].Syntax?.GetSource());
                }
                else
                {
                    var span = validMainCandidates[0].Syntax?.Signature.Identifier.GetSpan() ?? default;
                    context.Diagnostics.ReportAmbiguousMainEntryPoint(
                        span,
                        $"entry file '{entryFileOption}' does not declare a valid 'Main' entry point",
                        validMainCandidates[0].Syntax?.GetSource());
                }
            }
            else
            {
                var span = validMainCandidates[0].Syntax?.Signature.Identifier.GetSpan() ?? default;
                context.Diagnostics.ReportAmbiguousMainEntryPoint(
                    span,
                    "ambiguous entry point: multiple valid 'Main' functions found across compilation units; specify an entry file using the EntryFile configuration",
                    validMainCandidates[0].Syntax?.GetSource());
            }
        }
    }

    /// <summary>Determines whether <paramref name="t"/> represents the void (<c>Unit</c>) empty tuple type.</summary>
    private bool IsVoidType(TypeRef t) => t.IsEmptyTuple;

    /// <summary>Determines whether <paramref name="t"/> resolves to the registered <c>Int32</c> intrinsic type.</summary>
    private bool IsInt32Type(TypeRef t)
    {
        if (t.Handle is { } h)
        {
            var unwrapped = context.UnwrapAlias(h);
            return context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Int32, out var int32H) && unwrapped == int32H;
        }
        return false;
    }

    /// <summary>Determines whether <paramref name="paramType"/> is a valid reference or alias to a 1D slice of string references/aliases.</summary>
    private bool IsValidStringCollectionParam(TypeRef paramType)
    {
        TypeRef inner = paramType.SpecialType is DynSemanticType d ? d.TargetType : paramType;

        TypeRef? collectionTarget = inner.SpecialType switch
        {
            AliasSemanticType al => al.TargetType,
            ReferenceSemanticType rf => rf.ElementType,
            _ => null
        };

        if (collectionTarget is not { } target)
            return false;

        if (target.SpecialType is SliceSemanticType { Dimension: 1 } slice)
            return IsStrAliasType(slice.ElementType);

        if (target.SpecialType is GenericSemanticType gen &&
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH) &&
            context.UnwrapAlias(gen.TargetHandle) == sliceH &&
            gen.TypeArguments.Count >= 1)
            return IsStrAliasType(gen.TypeArguments[0]);

        return false;
    }

    /// <summary>Determines whether <paramref name="type"/> is an alias or reference to <c>Str</c>.</summary>
    private bool IsStrAliasType(TypeRef type) =>
        (type.SpecialType is AliasSemanticType al && IsStrType(al.TargetType)) ||
        (type.SpecialType is ReferenceSemanticType rf && IsStrType(rf.ElementType));

    /// <summary>Determines whether <paramref name="t"/> resolves to the registered <c>Str</c> intrinsic type.</summary>
    private bool IsStrType(TypeRef t)
    {
        if (t.Handle is { } h)
        {
            var unwrapped = context.UnwrapAlias(h);
            return context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Str, out var strH) && unwrapped == strH;
        }
        return false;
    }

    /// <summary>Determines whether <paramref name="fn"/> was declared in a file matching <paramref name="entryOption"/>.</summary>
    private static bool MatchesEntryFile(FunctionSymbol fn, string entryOption)
    {
        var path = fn.Syntax?.GetSource()?.FilePath;
        if (path is null)
            return false;

        return string.Equals(path, entryOption, System.StringComparison.Ordinal) ||
               string.Equals(System.IO.Path.GetFileName(path), entryOption, System.StringComparison.Ordinal);
    }

    /// <summary>
    /// Validates that every explicit default type on a generic parameter satisfies <c>Sized</c>/<c>Unsized</c>
    /// requirements and all declared generic constraints.
    /// </summary>
    private void ValidateGenericVariancePositions()
    {
        IEnumerable<Symbol> allTypes = context.TypeSymbols.Cast<Symbol>().Concat(context.NestedTypeSymbols);
        foreach (var typeSym in allTypes)
        {
            IReadOnlyList<SymbolHandle> gpHandles = typeSym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                NestedTypeSymbol nts => nts.GenericParameters,
                _ => []
            };
            if (gpHandles.Count == 0)
                continue;

            var variances = new Dictionary<SymbolHandle, GenericParameterVariance>();
            foreach (var gph in gpHandles)
            {
                var gp = context.GetGenericParameterSymbol(gph);
                if (gp is not null && gp.Variance != GenericParameterVariance.Invariant)
                    variances[gph] = gp.Variance;
            }
            if (variances.Count == 0)
                continue;

            bool ownerIsTrait = typeSym is TypeSymbol { TypeKind: TypeKind.Trait } or NestedTypeSymbol { TypeKind: TypeKind.Trait };
            var scope = GetOwnedScope(typeSym);
            foreach (var member in scope.Symbols.Values)
            {
                switch (member)
                {
                    case FieldSymbol fs when fs.DirectAccessibility == Accessibility.Public:
                        CheckTypeVariance(fs.Type, GenericParameterVariance.Covariant, fs.Name.Text, fs.Syntax?.GetSpan() ?? default, fs.Syntax?.GetSource(), allowMutRefOutput: false, variances);
                        break;

                    case PropertySymbol ps when ownerIsTrait || ps.Flags.HasFlag(FunctionFlags.Public):
                        bool hasGetter = ps.Syntax?.Body?.Accessors.Any(a => a.Kind == PropertyAccessorKind.Get) == true || ps.GetterFlags != FunctionFlags.None;
                        bool hasSetter = ps.Syntax?.Body?.Accessors.Any(a => a.Kind == PropertyAccessorKind.Set) == true;
                        if (hasGetter && !ps.Flags.HasFlag(FunctionFlags.UnsafeOnly) && !ps.GetterFlags.HasFlag(FunctionFlags.UnsafeOnly))
                            CheckTypeVariance(ps.Type, GenericParameterVariance.Covariant, ps.Name.Text, ps.Syntax?.GetSpan() ?? default, ps.Syntax?.GetSource(), allowMutRefOutput: false, variances);
                        if (hasSetter && !ps.Flags.HasFlag(FunctionFlags.UnsafeOnly) && !ps.SetterFlags.HasFlag(FunctionFlags.UnsafeOnly))
                            CheckTypeVariance(ps.Type, GenericParameterVariance.Contravariant, ps.Name.Text, ps.Syntax?.GetSpan() ?? default, ps.Syntax?.GetSource(), allowMutRefOutput: false, variances);
                        break;

                    case MethodSymbol ms:
                        if (ms.Flags.HasFlag(FunctionFlags.UnsafeOnly))
                            break;
                        if (ms.ExplicitTraitName is { } tn && tn.Last.Text == "Constructor")
                            break;
                        if (!ownerIsTrait && !ms.Flags.HasFlag(FunctionFlags.Public) && ms.ExplicitTraitName is null)
                            break;

                        bool hasMutReceiver = ms.Parameters.Count > 0 &&
                            context.GetParameterSymbol(ms.Parameters[0]) is { IsReceiver: true, ReceiverKind: ReceiverKind.MutReference or ReceiverKind.MutAlias or ReceiverKind.MutPointer or ReceiverKind.MutManagedReference };

                        foreach (var ph in ms.Parameters)
                        {
                            var p = context.GetParameterSymbol(ph);
                            if (p is null || p.IsReceiver)
                                continue;
                            CheckTypeVariance(p.Type, GenericParameterVariance.Contravariant, ms.Name.Text, p.Syntax?.GetSpan() ?? ms.Syntax?.GetSpan() ?? default, p.Syntax?.GetSource() ?? ms.Syntax?.GetSource(), allowMutRefOutput: false, variances);
                        }
                        if (ms.ReturnType.IsResolved)
                        {
                            CheckTypeVariance(ms.ReturnType, GenericParameterVariance.Covariant, ms.Name.Text, ms.Syntax?.GetSpan() ?? default, ms.Syntax?.GetSource(), allowMutRefOutput: hasMutReceiver, variances);
                        }
                        break;
                }
            }
        }
    }

    private void CheckTypeVariance(
        TypeRef type,
        GenericParameterVariance position,
        string memberName,
        TextSpan span,
        SourceText? source,
        bool allowMutRefOutput,
        Dictionary<SymbolHandle, GenericParameterVariance> variances)
    {
        if (type.IsError || type.IsUnresolved)
            return;

        if (type.Handle is { } h && variances.TryGetValue(context.UnwrapAlias(h), out var declared))
        {
            if (position == GenericParameterVariance.Invariant || position != declared)
            {
                string declLabel = declared == GenericParameterVariance.Covariant ? "covariant ('out')" : "contravariant ('in')";
                string posLabel = position switch
                {
                    GenericParameterVariance.Covariant => "covariant",
                    GenericParameterVariance.Contravariant => "contravariant",
                    _ => "invariant"
                };
                var gpSym = context.GetGenericParameterSymbol(context.UnwrapAlias(h));
                context.Diagnostics.ReportInvalidVariancePosition(
                    span,
                    gpSym?.Name.Text ?? "T",
                    declLabel,
                    posLabel,
                    memberName,
                    source);
            }
            return;
        }

        switch (type.SpecialType)
        {
            case ReferenceSemanticType rf:
                CheckTypeVariance(
                    rf.ElementType,
                    rf.IsMutable && !allowMutRefOutput ? GenericParameterVariance.Invariant : position,
                    memberName,
                    span,
                    source,
                    allowMutRefOutput: false,
                    variances);
                break;
            case ManagedReferenceSemanticType mr:
                CheckTypeVariance(
                    mr.ElementType,
                    mr.IsMutable && !allowMutRefOutput ? GenericParameterVariance.Invariant : position,
                    memberName,
                    span,
                    source,
                    allowMutRefOutput: false,
                    variances);
                break;
            case PointerSemanticType pt:
                CheckTypeVariance(
                    pt.ElementType,
                    pt.IsMutable && !allowMutRefOutput ? GenericParameterVariance.Invariant : position,
                    memberName,
                    span,
                    source,
                    allowMutRefOutput: false,
                    variances);
                break;
            case AliasSemanticType al:
                CheckTypeVariance(al.TargetType, position, memberName, span, source, allowMutRefOutput, variances);
                break;
            case DynSemanticType dn:
                CheckTypeVariance(dn.TargetType, position, memberName, span, source, allowMutRefOutput, variances);
                break;
            case OptionalSemanticType op:
                CheckTypeVariance(op.ElementType, position, memberName, span, source, allowMutRefOutput: false, variances);
                break;
            case SliceSemanticType sl:
                CheckTypeVariance(sl.ElementType, position, memberName, span, source, allowMutRefOutput: false, variances);
                break;
            case ArraySemanticType ar:
                CheckTypeVariance(ar.ElementType, position, memberName, span, source, allowMutRefOutput: false, variances);
                break;
            case TupleSemanticType tup:
                foreach (var el in tup.Elements)
                    CheckTypeVariance(el.Type, position, memberName, span, source, allowMutRefOutput: false, variances);
                break;
            case FunctionSemanticType fn:
                CheckTypeVariance(fn.ReturnType, position, memberName, span, source, allowMutRefOutput: false, variances);
                var flipped = position switch
                {
                    GenericParameterVariance.Covariant => GenericParameterVariance.Contravariant,
                    GenericParameterVariance.Contravariant => GenericParameterVariance.Covariant,
                    _ => GenericParameterVariance.Invariant
                };
                foreach (var p in fn.ParameterTypes)
                    CheckTypeVariance(p, flipped, memberName, span, source, allowMutRefOutput: false, variances);
                break;
            case GenericSemanticType gen:
                var ownerSym = context.GetSymbol(context.UnwrapAlias(gen.TargetHandle));
                IReadOnlyList<SymbolHandle> gpHandles = ownerSym switch
                {
                    TypeSymbol ts => ts.GenericParameters,
                    NestedTypeSymbol nts => nts.GenericParameters,
                    _ => []
                };
                for (int i = 0; i < gen.TypeArguments.Count; i++)
                {
                    var argVar = (uint)i < (uint)gpHandles.Count
                        ? (context.GetGenericParameterSymbol(gpHandles[i])?.Variance ?? GenericParameterVariance.Invariant)
                        : GenericParameterVariance.Invariant;
                    var combined = argVar switch
                    {
                        GenericParameterVariance.Covariant => position,
                        GenericParameterVariance.Contravariant => position switch
                        {
                            GenericParameterVariance.Covariant => GenericParameterVariance.Contravariant,
                            GenericParameterVariance.Contravariant => GenericParameterVariance.Covariant,
                            _ => GenericParameterVariance.Invariant
                        },
                        _ => GenericParameterVariance.Invariant
                    };
                    CheckTypeVariance(gen.TypeArguments[i], combined, memberName, span, source, allowMutRefOutput: false, variances);
                }
                break;
        }
    }

    private void ValidateGenericParameterDefaults()
    {
        foreach (var gp in context.GenericParameterSymbols)
        {
            if (gp.DefaultType is not { } def || !def.IsResolved || def.ContainsSelf())
                continue;

            var span = gp.Syntax?.DefaultType?.GetSpan() ?? gp.Syntax?.GetSpan() ?? default;
            if (gp.ParameterKind == GenericParameterKind.Type && gp.RequiresSized(context) && !def.IsSized(context))
            {
                context.Diagnostics.ReportGenericConstraintNotSized(
                    span,
                    def.ToDisplayString(context),
                    gp.Name.ToString(),
                    gp.GenericSymbol.Name.ToString(),
                    "Sized",
                    gp.Syntax?.GetSource());
            }

            if (gp.ParameterKind == GenericParameterKind.Type && gp.RequiresUnsized(context) && !def.IsKnownUnsized(context))
            {
                context.Diagnostics.ReportGenericConstraintNotSized(
                    span,
                    def.ToDisplayString(context),
                    gp.Name.ToString(),
                    gp.GenericSymbol.Name.ToString(),
                    "Unsized",
                    gp.Syntax?.GetSource());
            }

            foreach (var constraint in gp.Constraints)
            {
                if (constraint.Handle is { } ch && context.IsBuiltInLayoutTrait(ch))
                    continue;

                var check = context.CheckGenericConstraint(def, constraint, gp.EnclosingScope, default);
                switch (check.Status)
                {
                    case ResolutionContext.GenericConstraintCheckStatus.Inaccessible:
                        context.Diagnostics.ReportInaccessibleTraitConformance(
                            span,
                            def.ToDisplayString(context),
                            check.Conformance!.TraitType.ToDisplayString(context),
                            check.Conformance.Accessibility.ToString().ToLowerInvariant(),
                            gp.Syntax?.GetSource());
                        break;

                    case ResolutionContext.GenericConstraintCheckStatus.Ambiguous:
                        context.Diagnostics.ReportAmbiguousTraitConformance(
                            span,
                            def.ToDisplayString(context),
                            constraint.ToDisplayString(context),
                            check.AmbiguousCandidates!.Select(c => c.ModuleName).Distinct().ToList(),
                            gp.Syntax?.GetSource());
                        break;

                    case ResolutionContext.GenericConstraintCheckStatus.AmbiguousModule:
                        context.Diagnostics.ReportAmbiguousModuleMember(
                            span,
                            check.AmbiguousModuleName!,
                            constraint.ToDisplayString(context),
                            gp.Syntax?.GetSource());
                        break;

                    case ResolutionContext.GenericConstraintCheckStatus.Unsatisfied:
                        context.Diagnostics.ReportDefaultGenericConstraintViolation(
                            span,
                            gp.Name.ToString(),
                            def.ToDisplayString(context),
                            constraint.ToDisplayString(context),
                            gp.Syntax?.GetSource());
                        break;
                }
            }
        }
    }

    /// <summary>
    /// Validates sizedness and layout rules across types, globals, constants, functions, methods,
    /// properties, and attributes, including literal function and method signatures.
    /// </summary>
    private void ValidateTypeLayoutsAndSizedness()
    {
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedHandle);

        foreach (var type in context.TypeSymbols)
        {
            ValidateTypeSymbolLayout(type, ResolutionContext.GetHandle(type), sizedHandle);
        }

        foreach (var nested in context.NestedTypeSymbols)
        {
            ValidateTypeSymbolLayout(nested, ResolutionContext.GetHandle(nested), sizedHandle);
        }

        foreach (var global in context.GlobalVariableSymbols)
        {
            if (!global.Type.IsError && !global.Type.IsUnresolved && !global.Type.IsSized(context))
            {
                var span = global.Syntax?.Type?.GetSpan() ?? global.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportUnsizedTypeNotAllowed(span, global.Type.ToDisplayString(context), "as a global variable", global.Syntax?.GetSource());
            }
        }

        foreach (var constant in context.ConstantSymbols)
        {
            if (!constant.Type.IsError && !constant.Type.IsUnresolved && !constant.Type.IsInferred && !constant.Type.IsSized(context))
            {
                var span = constant.Syntax?.Type?.GetSpan() ?? constant.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportUnsizedTypeNotAllowed(span, constant.Type.ToDisplayString(context), "as a constant", constant.Syntax?.GetSource());
            }
        }

        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.SpecialKind is SpecialFunctionKind.Literal)
            {
                ValidateLiteralParameters(fn.Name.Text, fn.Parameters, fn.GenericParameters, fn.Syntax?.GetSource());
                ValidateLiteralReturnLifetimes(fn.Name.Text, fn.ReturnType, fn.GenericParameters, null, fn.Syntax?.Signature.ReturnType, fn.Syntax?.GetSource());
                if (fn.Syntax?.Signature.ArrowToken is not null)
                    ValidateCallableSizedness(fn.Parameters, fn.ReturnType, fn.Syntax.Signature.ReturnType, fn.Syntax.GetSource());
                else
                    ValidateParameterListSizedness(fn.Parameters, "as a parameter", fn.Syntax?.GetSource());
            }
            else
            {
                ValidateCallableSizedness(fn.Parameters, fn.ReturnType, fn.Syntax?.Signature.ReturnType, fn.Syntax?.GetSource());
            }
        }

        foreach (var method in context.MethodSymbols)
        {
            if (method.SpecialKind is SpecialFunctionKind.Literal)
            {
                if (ValidateLiteralMethodSignature(method))
                    ValidateCallableSizedness(method.Parameters, method.ReturnType, method.Syntax?.Signature.ReturnType, method.Syntax?.GetSource());
                else
                    ValidateParameterListSizedness(method.Parameters, "as a parameter", method.Syntax?.GetSource());
            }
            else
            {
                ValidateCallableSizedness(method.Parameters, method.ReturnType, method.Syntax?.Signature.ReturnType, method.Syntax?.GetSource());
            }
        }

        foreach (var prop in context.PropertySymbols)
        {
            if (!prop.Type.IsError && !prop.Type.IsUnresolved && !prop.Type.IsSized(context))
            {
                var span = prop.Syntax?.Type.GetSpan() ?? prop.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportUnsizedTypeNotAllowed(span, prop.Type.ToDisplayString(context), "as a property type", prop.Syntax?.GetSource());
            }
        }

        foreach (var attr in context.AttributeSymbols)
            ValidateParameterListSizedness(attr.Parameters, "as an attribute parameter", attr.Syntax?.GetSource());

        foreach (var nestedAttr in context.NestedAttributeSymbols)
            ValidateParameterListSizedness(nestedAttr.Parameters, "as an attribute parameter", nestedAttr.Syntax?.GetSource());
    }

    /// <summary>
    /// Validates parameter and return-type rules for a member or extension literal method,
    /// returning whether return-type sizedness checks should proceed.
    /// </summary>
    private bool ValidateLiteralMethodSignature(MethodSymbol method)
    {
        var source = method.Syntax?.GetSource();
        ValidateLiteralParameters(method.Name.Text, method.Parameters, method.GenericParameters, source);

        if (method.Parent is not { } parentHandle)
            return true;

        var parentSym = context.GetSymbol(parentHandle);
        TypeRef enclosingType;
        SymbolHandle? enclosingTypeHandle;
        if (parentSym is ExtensionSymbol ext)
        {
            enclosingType = ext.TargetTypeRef;
            enclosingTypeHandle = ext.TargetTypeHandle is { } eth ? context.UnwrapAlias(eth) : enclosingType.Handle is { } rh ? context.UnwrapAlias(rh) : null;
        }
        else
        {
            enclosingType = TypeRef.Resolved(parentHandle);
            enclosingTypeHandle = context.UnwrapAlias(parentHandle);
        }

        if (method.Syntax?.Signature.ArrowToken is null)
        {
            if (!enclosingType.IsError && !enclosingType.IsUnresolved && !enclosingType.IsSized(context))
            {
                var span = method.Syntax?.Signature.Identifier.GetSpan() ?? method.Syntax?.GetSpan() ?? default;
                var typeDisplay = enclosingType.ToDisplayString(context);
                context.Diagnostics.ReportInvalidLiteralFunction(
                    span,
                    $"unsized type '{typeDisplay}' cannot implicitly return itself by value from literal function '{method.Name.Text}'",
                    source,
                    help: $"specify an explicit sized indirection return type such as '-> {typeDisplay}&'");
                return false;
            }
            return true;
        }

        if (method.Syntax?.Signature.ArrowToken is not null)
            ValidateLiteralReturnLifetimes(method.Name.Text, method.ReturnType, method.GenericParameters, method.Parent, method.Syntax.Signature.ReturnType, source);

        if (!method.ReturnType.IsError && !method.ReturnType.IsUnresolved && method.ReturnType.IsSized(context) &&
            enclosingTypeHandle is { } targetH && !TypeRefContainsHandle(method.ReturnType, targetH))
        {
            var span = method.Syntax?.Signature.ReturnType.GetSpan() ?? method.Syntax?.Signature.Identifier.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidLiteralFunction(
                span,
                $"literal function '{method.Name.Text}' on '{enclosingType.ToDisplayString(context)}' must return '{enclosingType.ToDisplayString(context)}' or a sized indirection/wrapper over it, not '{method.ReturnType.ToDisplayString(context)}'",
                source);
        }

        return true;
    }

    /// <summary>Validates that a literal function or method declares at most one compile-time literal parameter.</summary>
    private void ValidateLiteralParameters(
        string methodName,
        IReadOnlyList<SymbolHandle> paramHandles,
        IReadOnlyList<SymbolHandle> genericParamHandles,
        SourceText? fallbackSource)
    {
        if (paramHandles.Count > 1)
        {
            var excessParam = context.GetParameterSymbol(paramHandles[1]);
            var span = excessParam?.Syntax?.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidLiteralFunction(
                span,
                $"literal function '{methodName}' can accept at most one compile-time literal parameter",
                excessParam?.Syntax?.GetSource() ?? fallbackSource);
            return;
        }

        if (paramHandles.Count == 1 && context.GetParameterSymbol(paramHandles[0]) is { } param)
        {
            var span = param.Syntax?.Declarator.Type.GetSpan() ?? param.Syntax?.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidLiteralFunction(
                span,
                $"literal function parameter '{param.Name.Text}' must have a compile-time literal type ('int', 'float', 'str', or 'char'), not '{param.Type.ToDisplayString(context)}'",
                param.Syntax?.GetSource() ?? fallbackSource,
                help: "replace the parameter type with 'int', 'float', 'str', or 'char'");
        }
    }

    /// <summary>
    /// Validates that any safe borrow returned from a <c>literal</c> function/method has either <c>'static</c> lifetime
    /// or a lifetime parameter explicitly declared on the literal function or its enclosing type.
    /// </summary>
    private void ValidateLiteralReturnLifetimes(
        string methodName,
        TypeRef returnType,
        IReadOnlyList<SymbolHandle> ownGenericParams,
        SymbolHandle? parentHandle,
        TypeSyntax? returnSyntax,
        SourceText? source)
    {
        if (returnType.IsError || returnType.IsUnresolved)
            return;

        var declaredLtParams = new HashSet<SymbolHandle>();
        foreach (var gpH in ownGenericParams)
        {
            if (context.GetGenericParameterSymbol(gpH)?.ParameterKind == GenericParameterKind.Lifetime)
                declaredLtParams.Add(gpH);
        }

        if (parentHandle is { } ph)
        {
            var parentSym = context.GetSymbol(ph);
            IReadOnlyList<SymbolHandle>? parentGps = parentSym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                NestedTypeSymbol nts => nts.GenericParameters,
                ExtensionSymbol ext => ext.GenericParameters,
                _ => null
            };
            if (parentGps is not null)
            {
                foreach (var gpH in parentGps)
                {
                    if (context.GetGenericParameterSymbol(gpH)?.ParameterKind == GenericParameterKind.Lifetime)
                        declaredLtParams.Add(gpH);
                }
            }
        }

        if (HasUngroundedLiteralBorrowLifetime(returnType, declaredLtParams))
        {
            var span = returnSyntax?.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidLiteralFunction(
                span,
                $"literal function '{methodName}' cannot return an ungrounded borrow '{returnType.ToDisplayString(context)}'",
                source,
                help: "use 'static on the returned borrow (e.g. '-> T&'static') or declare an explicit lifetime parameter '<'a>'");
        }
    }

    private static bool HasUngroundedLiteralBorrowLifetime(TypeRef type, HashSet<SymbolHandle> declaredLtParams)
    {
        if (type.SpecialType is ReferenceSemanticType r)
            return !IsGroundedLiteralLifetime(r.Lifetime, declaredLtParams) || HasUngroundedLiteralBorrowLifetime(r.ElementType, declaredLtParams);

        if (type.SpecialType is AliasSemanticType al && !al.IsUnsafe)
            return !IsGroundedLiteralLifetime(al.Lifetime, declaredLtParams) || HasUngroundedLiteralBorrowLifetime(al.TargetType, declaredLtParams);

        if (type.SpecialType is DynSemanticType dyn)
            return HasUngroundedLiteralBorrowLifetime(dyn.TargetType, declaredLtParams);

        if (type.SpecialType is OptionalSemanticType opt)
            return HasUngroundedLiteralBorrowLifetime(opt.ElementType, declaredLtParams);

        if (type.SpecialType is SliceSemanticType sl)
            return HasUngroundedLiteralBorrowLifetime(sl.ElementType, declaredLtParams);

        if (type.SpecialType is ArraySemanticType arr)
            return HasUngroundedLiteralBorrowLifetime(arr.ElementType, declaredLtParams);

        if (type.SpecialType is TupleSemanticType tup)
            return tup.Elements.Any(e => HasUngroundedLiteralBorrowLifetime(e.Type, declaredLtParams));

        if (type.SpecialType is GenericSemanticType gen)
        {
            foreach (var arg in gen.TypeArguments)
            {
                if (arg.SpecialType is LifetimeSemanticType lt && !IsGroundedLiteralLifetime(lt.Lifetime, declaredLtParams))
                    return true;
                if (HasUngroundedLiteralBorrowLifetime(arg, declaredLtParams))
                    return true;
            }
        }

        if (type.SpecialType is ProjectionSemanticType proj)
        {
            if (HasUngroundedLiteralBorrowLifetime(proj.ReceiverType, declaredLtParams))
                return true;
            foreach (var arg in proj.TypeArguments)
            {
                if (arg.SpecialType is LifetimeSemanticType lt && !IsGroundedLiteralLifetime(lt.Lifetime, declaredLtParams))
                    return true;
                if (HasUngroundedLiteralBorrowLifetime(arg, declaredLtParams))
                    return true;
            }
        }

        return false;
    }

    private static bool IsGroundedLiteralLifetime(LifetimeRef lt, HashSet<SymbolHandle> declaredLtParams) =>
        lt.IsStatic || (lt.Kind == LifetimeKind.Param && declaredLtParams.Contains(lt.ParameterHandle));

    /// <summary>Determines whether <paramref name="type"/> equals or wraps <paramref name="targetHandle"/> through indirections, wrappers, or generic arguments.</summary>
    private bool TypeRefContainsHandle(TypeRef type, SymbolHandle targetHandle)
    {
        if (type.Handle is { } h && context.UnwrapAlias(h) == targetHandle)
            return true;

        return type.SpecialType switch
        {
            ReferenceSemanticType r => TypeRefContainsHandle(r.ElementType, targetHandle),
            PointerSemanticType p => TypeRefContainsHandle(p.ElementType, targetHandle),
            AliasSemanticType a => TypeRefContainsHandle(a.TargetType, targetHandle),
            OptionalSemanticType o => TypeRefContainsHandle(o.ElementType, targetHandle),
            UntaggedSemanticType u => TypeRefContainsHandle(u.InnerType, targetHandle),
            GenericSemanticType g => context.UnwrapAlias(g.TargetHandle) == targetHandle || g.TypeArguments.Any(a => TypeRefContainsHandle(a, targetHandle)),
            _ => false
        };
    }

    /// <summary>Validates that all callable parameters (except trait <c>this</c> receivers) and return types are sized.</summary>
    private void ValidateCallableSizedness(
        IReadOnlyList<SymbolHandle> paramHandles,
        TypeRef returnType,
        TypeSyntax? returnSyntax,
        SourceText? source)
    {
        ValidateParameterListSizedness(paramHandles, "as a parameter", source);

        if (!returnType.IsError && !returnType.IsUnresolved && !returnType.IsSized(context))
        {
            var span = returnSyntax?.GetSpan() ?? default;
            context.Diagnostics.ReportUnsizedTypeNotAllowed(span, returnType.ToDisplayString(context), "as a return type", returnSyntax?.GetSource() ?? source);
        }
    }

    /// <summary>Validates that each non-trait-receiver parameter in <paramref name="paramHandles"/> has a sized type.</summary>
    private void ValidateParameterListSizedness(
        IReadOnlyList<SymbolHandle> paramHandles,
        string contextDescription,
        SourceText? fallbackSource)
    {
        foreach (var ph in paramHandles)
        {
            var param = context.GetParameterSymbol(ph);
            if (param is null || param.Type.IsError || param.Type.IsUnresolved)
                continue;

            // An trait method's `this` receiver represents the abstract implementing self type
            // (e.g. `CallableOnce.Invoke(this, ...)`), not an unsized value parameter at runtime.
            var ownerParentH = param.IsReceiver && param.ContainingSymbol is { } mH
                ? (context.GetMethodSymbol(mH)?.Parent ?? context.GetPropertySymbol(mH)?.Parent)
                : null;
            if (ownerParentH is { } pH &&
                context.GetSymbol(context.UnwrapAlias(pH)) is TypeSymbol { TypeKind: TypeKind.Trait } or NestedTypeSymbol { TypeKind: TypeKind.Trait })
            {
                continue;
            }

            if (!param.Type.IsSized(context))
            {
                var span = param.Syntax?.Declarator.Type.GetSpan() ?? param.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportUnsizedTypeNotAllowed(span, param.Type.ToDisplayString(context), contextDescription, param.Syntax?.GetSource() ?? fallbackSource);
            }
        }
    }

    /// <summary>
    /// Validates enum variant payload sizedness, static and non-tail field sizedness, <c>Sized</c> constraints
    /// on implemented traits, and single unsized-base rules for structs and classes.
    /// </summary>
    private void ValidateTypeSymbolLayout(Symbol typeSym, SymbolHandle handle, SymbolHandle sizedHandle)
    {
        TypeKind kind = typeSym switch
        {
            TypeSymbol ts => ts.TypeKind,
            NestedTypeSymbol nts => nts.TypeKind,
            _ => TypeKind.Struct
        };
        TypeFlags typeFlags = typeSym switch
        {
            TypeSymbol ts => ts.Flags,
            NestedTypeSymbol nts => nts.Flags,
            _ => TypeFlags.None
        };
        bool isManagedAggregate = kind == TypeKind.Class || typeFlags.HasFlag(TypeFlags.Managed);
        var declSyntax = (typeSym as TypeSymbol)?.Syntax ?? (typeSym as NestedTypeSymbol)?.Syntax;
        var declSource = declSyntax?.GetSource();

        if (kind == TypeKind.Union && isManagedAggregate && typeFlags.HasFlag(TypeFlags.Untagged))
        {
            context.Diagnostics.ReportUntaggedManagedUnionDisallowed(
                declSyntax?.Name.GetSpan() ?? default,
                typeSym.Name.Text,
                declSource);
        }

        if (typeSym is ISumTypeSymbol sumType)
        {
            foreach (var vh in sumType.EnumVariants)
            {
                if (context.GetSymbol(vh) is EnumVariantSymbol ev)
                {
                    foreach (var ph in ev.Parameters)
                    {
                        var param = context.GetParameterSymbol(ph);
                        if (param is not null && !param.Type.IsError && !param.Type.IsUnresolved)
                        {
                            var span = param.Syntax?.Declarator.Type.GetSpan() ?? param.Syntax?.GetSpan() ?? ev.Syntax?.GetSpan() ?? default;
                            var pSrc = param.Syntax?.GetSource() ?? ev.Syntax?.GetSource();
                            if (!param.Type.IsSized(context))
                                context.Diagnostics.ReportUnsizedTypeNotAllowed(span, param.Type.ToDisplayString(context), "as an enum variant payload", pSrc);
                            ValidateFieldOrVariantIsolation(param.Type, typeSym.Name.Text, param.Name.Text, isManagedAggregate, span, pSrc);
                        }
                    }
                    foreach (var fh in ev.Fields)
                    {
                        var f = context.GetFieldSymbol(fh);
                        if (f is not null && !f.Type.IsError && !f.Type.IsUnresolved)
                        {
                            var span = f.Syntax?.Type?.GetSpan() ?? f.Syntax?.GetSpan() ?? ev.Syntax?.GetSpan() ?? default;
                            var fSrc = f.Syntax?.GetSource() ?? ev.Syntax?.GetSource();
                            if (!f.Type.IsSized(context))
                                context.Diagnostics.ReportUnsizedTypeNotAllowed(span, f.Type.ToDisplayString(context), "as an enum variant payload", fSrc);
                            ValidateFieldOrVariantIsolation(f.Type, typeSym.Name.Text, f.Name.Text, isManagedAggregate, span, fSrc);
                        }
                    }
                }
            }
            foreach (var uvh in sumType.UnionVariants)
            {
                if (context.GetSymbol(uvh) is UnionVariantSymbol uv &&
                    !uv.Type.IsError && !uv.Type.IsUnresolved)
                {
                    var span = uv.Syntax?.Type.GetSpan() ?? uv.Syntax?.GetSpan() ?? default;
                    var uSrc = uv.Syntax?.GetSource();
                    if (!uv.Type.IsSized(context))
                        context.Diagnostics.ReportUnsizedTypeNotAllowed(span, uv.Type.ToDisplayString(context), "as a union variant", uSrc);
                    ValidateFieldOrVariantIsolation(uv.Type, typeSym.Name.Text, uv.Name.Text, isManagedAggregate, span, uSrc);
                }
            }
            return;
        }

        if (kind is not (TypeKind.Struct or TypeKind.Class))
            return;

        IReadOnlyList<TypeRef> baseTypes = typeSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            NestedTypeSymbol nts => nts.BaseTypes,
            _ => []
        };

        IReadOnlyList<SymbolHandle> fieldHandles = typeSym switch
        {
            ProductTypeSymbol p => p.Fields,
            MemberProductTypeSymbol mp => mp.Fields,
            _ => []
        };

        var syntax = declSyntax;
        var source = declSource;

        var instanceFields = new List<FieldSymbol>();
        foreach (var fh in fieldHandles)
        {
            var field = context.GetFieldSymbol(fh);
            if (field is null) continue;

            var fSpan = field.Syntax?.Type?.GetSpan() ?? field.Syntax?.GetSpan() ?? default;
            var fSrc = field.Syntax?.GetSource();
            if (!field.Type.IsError && !field.Type.IsUnresolved)
                ValidateFieldOrVariantIsolation(field.Type, typeSym.Name.Text, field.Name.Text, isManagedAggregate, fSpan, fSrc, isStaticField: field.Flags.HasFlag(VariableFlags.Static));

            if (field.Flags.HasFlag(VariableFlags.Static))
            {
                if (!field.Type.IsError && !field.Type.IsUnresolved && !field.Type.IsSized(context))
                {
                    context.Diagnostics.ReportUnsizedTypeNotAllowed(fSpan, field.Type.ToDisplayString(context), "as a static field", fSrc);
                }
            }
            else
            {
                instanceFields.Add(field);
            }
        }

        int lastNonTailCheck = isManagedAggregate ? instanceFields.Count : instanceFields.Count - 1;
        for (int i = 0; i < lastNonTailCheck; i++)
        {
            var field = instanceFields[i];
            if (!field.Type.IsError && !field.Type.IsUnresolved && !field.Type.IsSized(context))
            {
                var span = field.Syntax?.Type?.GetSpan() ?? field.Syntax?.GetSpan() ?? default;
                if (isManagedAggregate)
                    context.Diagnostics.ReportManagedTypeUnsizedFieldDisallowed(span, typeSym.Name.Text, field.Type.ToDisplayString(context), field.Syntax?.GetSource());
                else
                    context.Diagnostics.ReportUnsizedTypeNotAllowed(span, field.Type.ToDisplayString(context), "as a non-tail field (only the final field of a struct may be unsized)", field.Syntax?.GetSource());
            }
        }

        var unsizedBases = new List<TypeRef>();
        foreach (var b in baseTypes)
        {
            if (b.IsError || b.IsUnresolved || b.Handle is not { } bh)
                continue;

            var unwrappedB = context.UnwrapAlias(bh);
            var bSym = context.GetSymbol(unwrappedB);
            TypeKind bKind = bSym switch
            {
                TypeSymbol bts => bts.TypeKind,
                NestedTypeSymbol bnts => bnts.TypeKind,
                _ => TypeKind.Struct
            };

            if (bKind is TypeKind.Trait)
            {
                if (sizedHandle != default &&
                    !TypeRef.Resolved(handle).IsSized(context) &&
                    DeclarationResolutionPass.SatisfiesConstraint(context, unwrappedB, sizedHandle, []))
                {
                    var span = syntax?.Base?.GetSpan() ?? syntax?.Name.GetSpan() ?? default;
                    context.Diagnostics.ReportGenericConstraintNotSized(span, typeSym.Name.ToString(), "Self", b.ToDisplayString(context), "Sized", source);
                }
            }
            else if (!b.IsSized(context))
            {
                unsizedBases.Add(b);
            }
        }

        if (unsizedBases.Count > 1)
        {
            var span = syntax?.Base?.GetSpan() ?? syntax?.Name.GetSpan() ?? default;
            context.Diagnostics.ReportDerivedTypeAddsFieldsAfterUnsizedBase(
                span,
                typeSym.Name.ToString(),
                unsizedBases[1].ToDisplayString(context),
                "a type cannot inherit from multiple unsized base types",
                source);
        }
        else if (unsizedBases.Count == 1 && instanceFields.Count > 0)
        {
            var span = instanceFields[0].Syntax?.GetSpan() ?? syntax?.Name.GetSpan() ?? default;
            context.Diagnostics.ReportDerivedTypeAddsFieldsAfterUnsizedBase(
                span,
                typeSym.Name.ToString(),
                unsizedBases[0].ToDisplayString(context),
                "derived types cannot declare additional instance fields after an unsized base",
                instanceFields[0].Syntax?.GetSource() ?? source);
        }
    }

    /// <summary>
    /// Enforces managed/unmanaged field isolation: stack-only <c>ManagedReference</c> (<c>ref T</c>)
    /// cannot live in fields or variants, and unmanaged aggregates cannot store managed fields or variants.
    /// </summary>
    private void ValidateFieldOrVariantIsolation(
        TypeRef memberType,
        string ownerName,
        string memberName,
        bool isManagedAggregate,
        TextSpan span,
        SourceText? source,
        bool isStaticField = false)
    {
        if (ContainsManagedReference(context, memberType))
        {
            context.Diagnostics.ReportByRefTypeCannotBeStoredInField(
                span,
                memberType.ToDisplayString(context),
                isStaticField ? $"in static field '{memberName}'" : $"in member '{memberName}' of '{ownerName}'",
                source);
            return;
        }

        if (isManagedAggregate && !IsTypeStaticForManaged(context, memberType))
        {
            context.Diagnostics.ReportLifetimeMismatch(
                span,
                $"member '{memberName}' of managed type '{ownerName}' has non-'static' type '{memberType.ToDisplayString(context)}'",
                help: "use a 'static lifetime or an owned value type (such as 'String', 'Box<T>', or 'List<T>')",
                source: source);
            return;
        }

        if (!DeclarationResolutionPass.IsManagedType(context, memberType))
            return;

        if (isStaticField)
        {
            if (!isManagedAggregate)
            {
                context.UsesManagedRuntime = true;
                if (!context.Options.AllowManaged)
                    context.Diagnostics.ReportManagedRuntimeDisabled(span, $"static managed field '{ownerName}.{memberName}'", source);
            }
            return;
        }

        if (!isManagedAggregate)
        {
            context.Diagnostics.ReportUnmanagedTypeContainsManagedField(
                span,
                ownerName,
                memberName,
                memberType.ToDisplayString(context),
                source);
        }
    }

    /// <summary>
    /// Validates <c>AllowManaged = false</c> boundaries across globals and unmanaged callables/properties,
    /// while permitting <c>class</c> and <c>managed</c> type declarations to use managed parameters, returns, and instances inside their own members.
    /// </summary>
    private void ValidateAllowManagedBoundaries()
    {
        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Type.IsError || global.Type.IsUnresolved)
                continue;

            var gSpan = global.Syntax?.Type?.GetSpan() ?? global.Syntax?.GetSpan() ?? default;
            var gSrc = global.Syntax?.GetSource();

            if (ContainsManagedReference(context, global.Type))
            {
                context.Diagnostics.ReportByRefTypeCannotBeStoredInField(gSpan, global.Type.ToDisplayString(context), $"in global '{global.Name.Text}'", gSrc);
                continue;
            }

            if (DeclarationResolutionPass.IsManagedType(context, global.Type))
            {
                context.UsesManagedRuntime = true;
                if (!context.Options.AllowManaged)
                    context.Diagnostics.ReportManagedRuntimeDisabled(gSpan, $"global variable '{global.Name.Text}' of managed type '{global.Type.ToDisplayString(context)}'", gSrc);
            }
        }

        foreach (var fn in context.FunctionSymbols)
        {
            var fnHandle = ResolutionContext.GetHandle(fn);
            foreach (var ph in fn.Parameters)
            {
                if (context.GetParameterSymbol(ph) is not { } p || p.Type.IsError || p.Type.IsUnresolved)
                    continue;

                var pSpan = p.Syntax?.Declarator.Type.GetSpan() ?? p.Syntax?.GetSpan() ?? default;
                var pSrc = p.Syntax?.GetSource();
                CheckUnmanagedBoundaryParameter(p.Type, $"function '{fn.Name.Text}' parameter '{p.Name.Text}'", fnHandle, pSpan, pSrc);
            }

            if (!fn.ReturnType.IsError && !fn.ReturnType.IsUnresolved)
            {
                var rSpan = fn.Syntax?.Signature.ReturnType?.GetSpan() ?? fn.Syntax?.Signature.Identifier.GetSpan() ?? default;
                var rSrc = fn.Syntax?.GetSource();
                CheckUnmanagedBoundaryType(fn.ReturnType, $"return type of function '{fn.Name.Text}'", fnHandle, rSpan, rSrc);
            }
        }

        foreach (var method in context.MethodSymbols)
        {
            var mHandle = ResolutionContext.GetHandle(method);
            bool inManagedOwner = IsMemberInsideManagedOwner(method.Parent, out bool isClassInstanceMethod, method.Flags.HasFlag(FunctionFlags.Static));

            if (inManagedOwner)
            {
                if (isClassInstanceMethod || MethodSignatureUsesManaged(method))
                    context.MarkCallableUsesManaged(mHandle);
                continue;
            }

            foreach (var ph in method.Parameters)
            {
                if (context.GetParameterSymbol(ph) is not { } p || p.Type.IsError || p.Type.IsUnresolved)
                    continue;

                var pSpan = p.Syntax?.Declarator.Type.GetSpan() ?? p.Syntax?.GetSpan() ?? default;
                var pSrc = p.Syntax?.GetSource();
                CheckUnmanagedBoundaryParameter(p.Type, $"method '{method.Name.Text}' parameter '{p.Name.Text}'", mHandle, pSpan, pSrc);
            }

            if (!method.ReturnType.IsError && !method.ReturnType.IsUnresolved)
            {
                var rSpan = method.Syntax?.Signature.ReturnType?.GetSpan() ?? method.Syntax?.Signature.Identifier.GetSpan() ?? default;
                var rSrc = method.Syntax?.GetSource();
                CheckUnmanagedBoundaryType(method.ReturnType, $"return type of method '{method.Name.Text}'", mHandle, rSpan, rSrc);
            }
        }

        foreach (var prop in context.PropertySymbols)
        {
            if (prop.Type.IsError || prop.Type.IsUnresolved)
                continue;

            bool inManagedOwner = IsMemberInsideManagedOwner(prop.Parent, out bool isClassInstanceProp, prop.Flags.HasFlag(FunctionFlags.Static));
            if (inManagedOwner)
            {
                if (isClassInstanceProp || DeclarationResolutionPass.IsManagedType(context, prop.Type))
                    context.MarkCallableUsesManaged(ResolutionContext.GetHandle(prop));
                continue;
            }

            if (DeclarationResolutionPass.IsManagedType(context, prop.Type) || ContainsManagedReference(context, prop.Type))
            {
                context.UsesManagedRuntime = true;
                context.MarkCallableUsesManaged(ResolutionContext.GetHandle(prop));
                if (!context.Options.AllowManaged)
                {
                    var span = prop.Syntax?.Type.GetSpan() ?? prop.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportManagedRuntimeDisabled(span, $"property '{prop.Name.Text}' of managed type '{prop.Type.ToDisplayString(context)}'", prop.Syntax?.GetSource());
                }
            }
        }
    }

    /// <summary> Checks whether a callable owner handle belongs to a <c>class</c>, <c>managed</c> type, or managed extension. </summary>
    internal static bool IsOwnerHandleManaged(ResolutionContext context, SymbolHandle? ownerHandle)
    {
        if (ownerHandle is not { } oh || oh == default)
            return false;

        var sym = context.GetSymbol(oh);
        if (sym is ExtensionSymbol ext)
            return DeclarationResolutionPass.IsManagedType(context, ext.TargetTypeRef);

        return DeclarationResolutionPass.IsManagedHandle(context, oh);
    }

    private bool IsMemberInsideManagedOwner(SymbolHandle? parentHandle, out bool isClassInstanceMember, bool isStatic)
    {
        isClassInstanceMember = false;
        if (parentHandle is not { } ph || ph == default)
            return false;

        var sym = context.GetSymbol(ph);
        if (sym is ExtensionSymbol ext)
        {
            if (!isStatic && IsClassTypeRef(ext.TargetTypeRef))
                isClassInstanceMember = true;
            return DeclarationResolutionPass.IsManagedType(context, ext.TargetTypeRef);
        }

        if (!isStatic && sym is TypeSymbol { TypeKind: TypeKind.Class } or NestedTypeSymbol { TypeKind: TypeKind.Class })
            isClassInstanceMember = true;

        return DeclarationResolutionPass.IsManagedHandle(context, ph);
    }

    private bool IsClassTypeRef(TypeRef type)
    {
        if (type.Handle is not { } h)
            return false;
        var sym = context.GetSymbol(context.UnwrapAlias(h));
        return sym is TypeSymbol { TypeKind: TypeKind.Class } or NestedTypeSymbol { TypeKind: TypeKind.Class };
    }

    private bool MethodSignatureUsesManaged(MethodSymbol method)
    {
        if (DeclarationResolutionPass.IsManagedType(context, method.ReturnType) || ContainsManagedReference(context, method.ReturnType))
            return true;

        foreach (var ph in method.Parameters)
        {
            if (context.GetParameterSymbol(ph) is { } p &&
                (DeclarationResolutionPass.IsManagedType(context, p.Type) || ContainsManagedReference(context, p.Type)))
                return true;
        }
        return false;
    }

    private void CheckUnmanagedBoundaryParameter(TypeRef paramType, string desc, SymbolHandle ownerCallable, TextSpan span, SourceText? source)
    {
        if (IsConcreteManagedReference(paramType))
        {
            context.UsesManagedRuntime = true;
            context.MarkCallableUsesManaged(ownerCallable);
            if (!context.Options.AllowManaged)
                context.Diagnostics.ReportManagedRuntimeDisabled(span, $"concrete 'ref' on {desc}", source);
            return;
        }

        CheckUnmanagedBoundaryType(paramType, desc, ownerCallable, span, source);
    }

    private void CheckUnmanagedBoundaryType(TypeRef type, string desc, SymbolHandle ownerCallable, TextSpan span, SourceText? source)
    {
        if (DeclarationResolutionPass.IsManagedType(context, type))
        {
            context.UsesManagedRuntime = true;
            context.MarkCallableUsesManaged(ownerCallable);
            if (!context.Options.AllowManaged)
                context.Diagnostics.ReportManagedRuntimeDisabled(span, $"{desc} ('{type.ToDisplayString(context)}')", source);
        }
    }

    /// <summary> Returns whether <paramref name="type"/> is a non-generic concrete <c>ManagedReference</c> (<c>ref T</c> where <c>T</c> is not an <c>Object</c> generic parameter). </summary>
    private static bool IsConcreteManagedReference(TypeRef type)
    {
        if (type.SpecialType is ManagedReferenceSemanticType mref)
            return mref.ElementType.Handle is not { Kind: SymbolKind.GenericParameter };
        return false;
    }

    /// <summary> Returns whether <paramref name="type"/> is or contains a <c>ManagedReference</c> (<c>ref T</c>). </summary>
    internal static bool ContainsManagedReference(ResolutionContext context, TypeRef type)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred || type.IsLiteral)
            return false;

        if (type.SpecialType is ManagedReferenceSemanticType)
            return true;

        if (type.SpecialType is GenericSemanticType gen)
        {
            var th = context.UnwrapAlias(gen.TargetHandle);
            if ((context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.ManagedReference, out var mrefH) && th == mrefH) ||
                (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutableManagedReference, out var mmrefH) && th == mmrefH))
                return true;
            return false;
        }

        if (type.SpecialType is TupleSemanticType tup)
            return tup.Elements.Any(e => ContainsManagedReference(context, e.Type));

        if (type.SpecialType is ArraySemanticType arr)
            return ContainsManagedReference(context, arr.ElementType);

        if (type.SpecialType is OptionalSemanticType opt)
            return ContainsManagedReference(context, opt.ElementType);

        if (type.SpecialType is UnionSemanticType u)
            return u.Variants.Any(v => ContainsManagedReference(context, v));

        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> is safe to store on the managed heap without capturing
    /// non-<c>'static</c> borrows (checking explicit lifetimes as well as internal borrow fields on value types).
    /// </summary>
    internal static bool IsTypeStaticForManaged(ResolutionContext context, TypeRef type, HashSet<SymbolHandle>? visited = null)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred || type.IsLiteral)
            return true;

        if (!context.TypeOutlives(type, LifetimeRef.Static))
            return false;

        if (type.SpecialType is AliasSemanticType al)
            return IsTypeStaticForManaged(context, al.TargetType, visited);

        if (type.SpecialType is ReferenceSemanticType r)
            return r.Lifetime.IsStatic && IsTypeStaticForManaged(context, r.ElementType, visited);

        if (type.SpecialType is PointerSemanticType or ManagedReferenceSemanticType or FunctionSemanticType)
            return true;

        if (type.SpecialType is TupleSemanticType tup)
            return tup.Elements.All(e => IsTypeStaticForManaged(context, e.Type, visited));

        if (type.SpecialType is ArraySemanticType arr)
            return IsTypeStaticForManaged(context, arr.ElementType, visited);

        if (type.SpecialType is SliceSemanticType sl)
            return IsTypeStaticForManaged(context, sl.ElementType, visited);

        if (type.SpecialType is OptionalSemanticType opt)
            return IsTypeStaticForManaged(context, opt.ElementType, visited);

        if (type.SpecialType is UnionSemanticType u)
            return u.Variants.All(v => IsTypeStaticForManaged(context, v, visited));

        if (type.SpecialType is DynSemanticType dyn)
            return IsTypeStaticForManaged(context, dyn.TargetType, visited);

        if (type.SpecialType is GenericSemanticType gst)
        {
            foreach (var arg in gst.TypeArguments)
            {
                if (!IsTypeStaticForManaged(context, arg, visited))
                    return false;
            }
        }

        if (type.Handle is not { } h)
            return true;

        var unwrapped = context.UnwrapAlias(h);
        if (context.GetSymbol(unwrapped) is TypeSymbol { TypeKind: TypeKind.Class } or NestedTypeSymbol { TypeKind: TypeKind.Class }
            or TypeSymbol { TypeKind: TypeKind.Trait } or NestedTypeSymbol { TypeKind: TypeKind.Trait }
            or GenericParameterSymbol)
        {
            return true;
        }

        // Owning Destructor containers (e.g., Box<T>, List<T>, Dict<K, V>) store non-lifetime-parameterized
        // heap allocations freed on GC finalization; their generic arguments are already validated above.
        if (new Ownership.OwnershipTypeClassifier(context).HasExplicitDestructor(type))
            return true;

        visited ??= [];
        if (!visited.Add(unwrapped))
            return true;

        var fieldHandles = Ownership.OwnershipTypeClassifier.GetAllStructFields(context, unwrapped);
        foreach (var fh in fieldHandles)
        {
            if (context.GetFieldSymbol(fh) is { } fs && !fs.Flags.HasFlag(VariableFlags.Static))
            {
                if (!IsTypeStaticForManaged(context, fs.Type, visited))
                    return false;
            }
        }

        if (context.GetSymbol(unwrapped) is ISumTypeSymbol sumSym)
        {
            foreach (var v in sumSym.UnionConstituents)
            {
                if (!IsTypeStaticForManaged(context, v, visited))
                    return false;
            }
        }

        return true;
    }
}
