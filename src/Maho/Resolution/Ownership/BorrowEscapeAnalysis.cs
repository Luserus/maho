using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Ownership;

/// <summary>
/// Enforces the first escape boundary for safe borrows: a returned safe reference may not refer
/// to automatic local storage.  Parameter-origin and global-origin lifetime relationships are
/// preserved for the signature/lifetime-parameter pass rather than guessed here.
/// </summary>
internal sealed class BorrowEscapeAnalysis
{
    private readonly ResolutionContext context;
    private readonly OwnershipBody body;
    private readonly Dictionary<Symbol, Place> namedLoans = [];
    private readonly Dictionary<Expression, List<Place>> temporaryLoans = [];
    private readonly HashSet<Symbol> staticProvenanceLocals = [];
    private readonly Dictionary<SymbolHandle, Symbol> bodySymbolsByHandle = [];
    private readonly OwnershipTypeClassifier ownership;

    /// <summary>Initializes borrow escape and lifetime constraint analysis for a lowered ownership body.</summary>
    public BorrowEscapeAnalysis(ResolutionContext context, OwnershipBody body, OwnershipTypeClassifier? sharedOwnership = null)
    {
        this.context = context;
        this.body = body;
        ownership = sharedOwnership ?? new OwnershipTypeClassifier(context);
    }

    /// <summary>
    /// Rejects a returned safe borrow when its resolved referent is automatic local storage.
    /// </summary>
    /// <remarks>
    /// This is intentionally the first escape boundary, not a full lifetime-constraint solver.
    /// Parameter and global referents are retained for the future signature/interprocedural pass.
    /// </remarks>
    public void Analyze()
    {
        IndexLoans();

        // 1. Safe borrows of temporaries cannot escape statement to local variables
        foreach (var placeSym in body.PlaceTypes.Keys)
            if (placeSym is not TemporaryStorageSymbol && ResolutionContext.FindHandleInScope(placeSym) is { IsNull: false } ph)
                bodySymbolsByHandle[ph] = placeSym;

        foreach (var statement in body.Blocks.SelectMany(static block => block.Statements))
        {
            if (statement.Kind != OwnershipStatementKind.Borrow)
                continue;

            if (statement.LoanOwner is LocalVariableSymbol localOwner && statement.Place.Root is TemporaryStorageSymbol)
            {
                // Safe rvalue references (&&T / mut &&T) extend the temporary's lifetime to the local variable scope.
                if (TypeRef.UnwrapDyn(localOwner.Type).SpecialType is AliasSemanticType { IsRValue: true, IsUnsafe: false })
                    continue;

                context.Diagnostics.ReportBorrowEscapesTemporary(
                    statement.Span,
                    $"local variable '{localOwner.Name.Text}'",
                    statement.Source);
            }
        }

        // 2. Safe borrows cannot escape enclosing function
        if (ReturnsSafeBorrow())
        {
            foreach (var block in body.Blocks)
            {
                if (block.Terminator.ReturnExpression is { } returned)
                {
                    if (TryFindReferents(returned, out var referents))
                        ReportEscapingReferents(returned, referents, "enclosing function");

                    VerifyReturnLifetimeOutlives(returned);
                }
            }
        }

        // 3. Safe borrows cannot escape through throw statements
        foreach (var block in body.Blocks)
        {
            if (block.Terminator.ThrowExpression is { } thrown && TryFindReferents(thrown, out var referents))
                ReportEscapingReferents(thrown, referents, "enclosing function (via throw)");
        }

        // 4. Verify explicit lifetime constraints ('static / 'a : 'b) at call sites and assignments
        VerifyExplicitLifetimeConstraintsInBody();
    }

    /// <summary>Reports diagnostics for any temporary or local-variable referents in <paramref name="referents"/> escaping via <paramref name="expr"/>.</summary>
    private void ReportEscapingReferents(Expression expr, List<Place> referents, string temporaryScopeLabel)
    {
        foreach (var referent in referents)
        {
            if (referent.Root is TemporaryStorageSymbol)
            {
                context.Diagnostics.ReportBorrowEscapesTemporary(
                    expr.GetSpan() ?? default,
                    temporaryScopeLabel,
                    expr.GetSource());
            }
            else if (referent.Root is LocalVariableSymbol local)
            {
                Report(expr, local);
            }
        }
    }

    /// <summary>Determines whether the containing callable's return type contains any safe reference, safe alias, or lifetime-parameterized type.</summary>
    private bool ReturnsSafeBorrow() => ContainsSafeBorrowType(GetReturnType());

    /// <summary>Recursively checks whether <paramref name="type"/> is or contains a safe reference, safe alias, or lifetime argument.</summary>
    private bool ContainsSafeBorrowType(TypeRef type, HashSet<SymbolHandle>? visited = null)
    {
        var unwrapped = TypeRef.UnwrapDyn(type);
        if (unwrapped.SpecialType is ReferenceSemanticType or AliasSemanticType { IsUnsafe: false })
            return true;

        if (unwrapped.SpecialType is OptionalSemanticType opt)
            return ContainsSafeBorrowType(opt.ElementType, visited);

        if (unwrapped.SpecialType is TupleSemanticType tuple)
            return tuple.Elements.Any(e => ContainsSafeBorrowType(e.Type, visited));

        if (unwrapped.SpecialType is GenericSemanticType genArgs &&
            genArgs.TypeArguments.Any(a => a.SpecialType is LifetimeSemanticType))
            return true;

        if (unwrapped.Handle is { } handle)
        {
            if (!ownership.RequiresDrop(unwrapped))
            {
                visited ??= [];
                var uH = context.UnwrapAlias(handle);
                if (!visited.Add(uH))
                    return false;
                foreach (var fh in OwnershipTypeClassifier.GetAllStructFields(context, uH))
                {
                    if (context.GetFieldSymbol(fh) is { } fs && ContainsSafeBorrowType(fs.Type, visited))
                        return true;
                }
            }
        }

        return false;
    }

    /// <summary>Returns the resolved return type of the containing callable, property getter, or global, or <see cref="TypeRef.Unresolved"/> if unavailable.</summary>
    private TypeRef GetReturnType() => context.GetSymbol(body.ContainingSymbol) switch
    {
        FunctionSymbol function => function.ReturnType,
        PropertySymbol prop => body.RootSyntax is PropertyAccessorDeclaration { Kind: PropertyAccessorKind.Set }
            ? TypeRef.EmptyTuple
            : prop.Type,
        GlobalVariableSymbol global => global.Type,
        _ => TypeRef.Unresolved
    };

    /// <summary>
    /// Builds reverse maps from named loan holders and address-of syntax to their referent places.
    /// </summary>
    /// <remarks>
    /// The maps preserve lowering provenance so return analysis does not need to reconstruct it
    /// from surface syntax after aliases and reborrows were normalized.
    /// </remarks>
    private void IndexLoans()
    {
        foreach (var placeSym in body.PlaceTypes.Keys)
            if (placeSym is not TemporaryStorageSymbol && ResolutionContext.FindHandleInScope(placeSym) is { IsNull: false } ph)
                bodySymbolsByHandle[ph] = placeSym;

        foreach (var statement in body.Blocks.SelectMany(static block => block.Statements))
        {
            if (statement.Kind != OwnershipStatementKind.Borrow)
                continue;
            if (statement.LoanOwner is { } owner)
                namedLoans[owner] = statement.Place;
            if (statement.Origin is Expression expression)
            {
                if (!temporaryLoans.TryGetValue(expression, out var list))
                {
                    list = [];
                    temporaryLoans[expression] = list;
                }
                list.Add(statement.Place);
            }
        }

        // Track locals whose borrows originate purely from 'static sources or declared 'static types
        var nonStaticLocals = new HashSet<Symbol>();
        var candidateLocals = new List<LocalVariableSymbol>();
        foreach (var local in body.PlaceTypes.Keys.OfType<LocalVariableSymbol>())
        {
            if (HasOnlyExplicitStaticLifetimes(local.Type))
            {
                staticProvenanceLocals.Add(local);
                continue;
            }
            if (local.Syntax?.Declarator.Initializer?.Initializer is { } initExpr &&
                !namedLoans.ContainsKey(local) &&
                !HasNonStaticBorrow(initExpr))
            {
                if (IsStaticExpression(initExpr) || (context.GetExpressionType(initExpr) is { } initType && HasOnlyExplicitStaticLifetimes(initType)))
                    candidateLocals.Add(local);
            }
            else if (namedLoans.ContainsKey(local))
            {
                nonStaticLocals.Add(local);
            }
        }

        // Invalidate candidates that are ever reassigned from non-static / local expressions
        foreach (var block in body.Blocks)
        {
            foreach (var stmt in block.Statements)
            {
                if (stmt.Origin is AssignmentExpression assign &&
                    TryResolveExprSymbol(assign.LhsExpression, out var lhsSym) &&
                    lhsSym is LocalVariableSymbol lhsLocal &&
                    !HasOnlyExplicitStaticLifetimes(lhsLocal.Type) &&
                    !IsStaticExpression(assign.RhsExpression))
                {
                    nonStaticLocals.Add(lhsLocal);
                }
            }
        }

        foreach (var cand in candidateLocals)
        {
            if (!nonStaticLocals.Contains(cand))
                staticProvenanceLocals.Add(cand);
        }

        bool HasNonStaticBorrow(Expression expr)
        {
            if (IsStaticExpression(expr))
                return false;
            var srcLts = new List<(LifetimeRef Lifetime, TextSpan Span, string Label, SourceText? Source)>();
            CollectExpressionSourceLifetimes(expr, srcLts);
            return BorrowsLocalOrTemporary(expr) || srcLts.Any(s => !s.Lifetime.IsStatic);
        }
    }

    /// <summary>
    /// Resolves a returned or thrown expression to all places borrowed by a direct temporary
    /// borrow, a named alias/reference holder, or a delegate/composite capture map.
    /// </summary>
    private bool TryFindReferents(Expression expr, out List<Place> referents)
    {
        if (temporaryLoans.TryGetValue(expr, out var directLoans) && directLoans.Count > 0)
        {
            referents = directLoans;
            return true;
        }

        foreach (var placeSym in body.PlaceTypes.Keys)
            if (placeSym is not TemporaryStorageSymbol && ResolutionContext.FindHandleInScope(placeSym) is { IsNull: false } ph)
                bodySymbolsByHandle[ph] = placeSym;

        foreach (var statement in body.Blocks.SelectMany(static block => block.Statements))
        {
            if (statement.Kind != OwnershipStatementKind.Use || !ReferenceEquals(statement.Origin, expr))
                continue;

            if (body.ReferentMap.TryGetValue(statement.Place.Root, out var mapEntries) && mapEntries.Count > 0)
            {
                referents = mapEntries.Select(static entry => entry.Referent).ToList();
                return true;
            }

            if (namedLoans.TryGetValue(statement.Place.Root, out var singleReferent))
            {
                referents = [singleReferent];
                return true;
            }
        }

        referents = [];
        return false;
    }

    /// <summary>Reports the return site and the local declaration whose storage would escape.</summary>
    private void Report(Expression returned, LocalVariableSymbol local)
    {
        TextSpan localSpan = local.Syntax?.GetSpan() ?? default;
        context.Diagnostics.ReportBorrowEscapesLocal(
            returned.GetSpan() ?? default,
            local.Name.Text,
            localSpan,
            returned.GetSource(),
            local.Syntax?.GetSource());
    }

    /// <summary>Verifies that source lifetimes of <paramref name="returned"/> outlive the declared return lifetime.</summary>
    private void VerifyReturnLifetimeOutlives(Expression returned)
    {
        var retType = GetReturnType();
        var retLifetimes = new List<LifetimeRef>();
        CollectExplicitOrElidedLifetimes(retType, retLifetimes);
        if (retLifetimes.Count == 0)
            return;

        if (IsStaticExpression(returned))
            return;

        var sources = new List<(LifetimeRef Lifetime, TextSpan Span, string Label, SourceText? Source)>();
        CollectExpressionSourceLifetimes(returned, sources);

        foreach (var reqRetLt in retLifetimes)
        {
            if (reqRetLt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
                continue;

            foreach (var (srcLt, srcSpan, label, srcSource) in sources)
            {
                if (srcLt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
                    continue;

                if (!context.LifetimeOutlives(srcLt, reqRetLt))
                {
                    string srcName = srcLt.ToDisplayString(context);
                    string dstName = reqRetLt.ToDisplayString(context);
                    context.Diagnostics.ReportLifetimeMismatch(
                        returned.GetSpan() ?? default,
                        $"lifetime may not live long enough: returning {label} with lifetime '{srcName}', but return type requires '{dstName}'",
                        srcLt.Kind == LifetimeKind.Param && reqRetLt.Kind == LifetimeKind.Param
                            ? $"consider adding bound 'where {srcName} : {dstName}' or using the same lifetime parameter"
                            : null,
                        srcSpan.Length > 0 ? srcSpan : null,
                        srcSpan.Length > 0 ? $"{label} has lifetime '{srcName}'" : null,
                        returned.GetSource(),
                        srcSource);
                }
            }
        }
    }

    /// <summary>Walks all syntax roots in the body to verify explicit lifetime bounds at calls and assignments.</summary>
    private void VerifyExplicitLifetimeConstraintsInBody()
    {
        var visitedNodes = new HashSet<SyntaxNode>();
        if (body.RootSyntax is { } rootSyntax && visitedNodes.Add(rootSyntax))
            InspectSyntaxTreeForLifetimeConstraints(rootSyntax, visitedNodes);

        foreach (var local in body.PlaceTypes.Keys.OfType<LocalVariableSymbol>())
        {
            if (local.Syntax?.Declarator.Initializer?.Initializer is { } initExpr)
            {
                CheckDestinationLifetimeConstraints(
                    local.Type,
                    initExpr,
                    local.Syntax.GetSpan() ?? initExpr.GetSpan() ?? default,
                    local.Syntax.GetSource());
            }
        }

        foreach (var block in body.Blocks)
        {
            foreach (var stmt in block.Statements)
            {
                if (stmt.Origin is { } origin && visitedNodes.Add(origin))
                    InspectSyntaxTreeForLifetimeConstraints(origin, visitedNodes);
            }

            if (block.Terminator.ReturnExpression is { } retExpr && visitedNodes.Add(retExpr))
                InspectSyntaxTreeForLifetimeConstraints(retExpr, visitedNodes);

            if (block.Terminator.ThrowExpression is { } throwExpr && visitedNodes.Add(throwExpr))
                InspectSyntaxTreeForLifetimeConstraints(throwExpr, visitedNodes);

            if (block.Terminator.Condition is { } condExpr && visitedNodes.Add(condExpr))
                InspectSyntaxTreeForLifetimeConstraints(condExpr, visitedNodes);
        }
    }

    /// <summary>Recursively visits syntax nodes in <paramref name="root"/> (stopping at nested lambdas or local functions) to check call and assignment lifetime constraints.</summary>
    private void InspectSyntaxTreeForLifetimeConstraints(SyntaxNode root, HashSet<SyntaxNode> visited)
    {
        if (root is LambdaExpression or LocalFunctionDeclaration)
            return;

        if (root is CallExpression call)
            CheckCallLifetimeConstraints(call);
        else if (root is AssignmentExpression assign && assign.EqualsOperator.Kind == TokenKind.Equals)
            CheckAssignmentLifetimeConstraints(assign);

        foreach (var (_, child) in SyntaxSpan.GetChildren(root))
        {
            if (visited.Add(child))
                InspectSyntaxTreeForLifetimeConstraints(child, visited);
        }
    }

    /// <summary>Validates <c>'static</c> requirements and generic lifetime outlives bounds (<c>'a : 'b</c>) at a call site.</summary>
    private void CheckCallLifetimeConstraints(CallExpression call)
    {
        if (!TryGetCallTarget(call, out var calleeSym, out var paramHandles, out var gpHandles))
            return;

        bool isBoundMethod = calleeSym is FunctionSymbol &&
            call.Callee is MemberAccessExpression &&
            !context.ResolvedTree.IsUnboundTypeMethodCall(call) &&
            paramHandles.Count > 0 &&
            context.GetParameterSymbol(paramHandles[0])?.IsReceiver == true;

        int paramOffset = isBoundMethod ? 1 : 0;

        // Track actual lifetimes bound to callee generic lifetime parameters at this call site
        var boundCallerLifetimes = new Dictionary<SymbolHandle, (LifetimeRef Lifetime, TextSpan Span, SourceText? Source, bool IsLocalOrTemp)>();

        if (isBoundMethod && call.Callee is MemberAccessExpression memberAccess)
        {
            CheckCallArgumentLifetimeSlot(
                paramHandles[0],
                memberAccess.Expression,
                boundCallerLifetimes);
        }

        for (int argIdx = 0; argIdx < call.Arguments.Count && argIdx + paramOffset < paramHandles.Count; argIdx++)
        {
            CheckCallArgumentLifetimeSlot(
                paramHandles[argIdx + paramOffset],
                call.Arguments[argIdx],
                boundCallerLifetimes);
        }

        // Verify declared outlives constraints ('a : 'b) among the callee's generic lifetime parameters
        foreach (var gpH in gpHandles)
        {
            if (context.GetGenericParameterSymbol(gpH) is not { ParameterKind: GenericParameterKind.Lifetime } gp ||
                gp.OutlivesLifetimes.Count == 0)
                continue;

            if (!boundCallerLifetimes.TryGetValue(gpH, out var actualA))
                continue;

            foreach (var bound in gp.OutlivesLifetimes)
            {
                if (bound.IsStatic && (actualA.IsLocalOrTemp || (actualA.Lifetime.Kind != LifetimeKind.None && !actualA.Lifetime.IsStatic)))
                {
                    context.Diagnostics.ReportLifetimeMismatch(
                        actualA.Span,
                        $"lifetime bound '{gp.Name.Text} : 'static' violated: argument does not live for 'static",
                        source: actualA.Source);
                    continue;
                }

                if (bound.Kind == LifetimeKind.Param && boundCallerLifetimes.TryGetValue(bound.ParameterHandle, out var actualB))
                {
                    if (actualA.IsLocalOrTemp && actualB.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param)
                    {
                        context.Diagnostics.ReportLifetimeMismatch(
                            actualA.Span,
                            $"local borrow does not outlive required bound '{actualB.Lifetime.ToDisplayString(context)}'",
                            source: actualA.Source);
                    }
                    else if (!actualA.IsLocalOrTemp &&
                             !actualB.IsLocalOrTemp &&
                             actualA.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided &&
                             actualB.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided &&
                             !context.LifetimeOutlives(actualA.Lifetime, actualB.Lifetime))
                    {
                        string ltAStr = actualA.Lifetime.ToDisplayString(context);
                        string ltBStr = actualB.Lifetime.ToDisplayString(context);
                        context.Diagnostics.ReportLifetimeMismatch(
                            actualA.Span,
                            $"lifetime '{ltAStr}' does not outlive '{ltBStr}' as required by '{calleeSym.Name.Text}'",
                            ltAStr.StartsWith('\'') && ltBStr.StartsWith('\'') && actualA.Lifetime.Kind == LifetimeKind.Param && actualB.Lifetime.Kind == LifetimeKind.Param
                                ? $"consider adding 'where {ltAStr} : {ltBStr}'"
                                : null,
                            source: actualA.Source);
                    }
                }
            }
        }
    }

    /// <summary>Validates that the right-hand side of an assignment outlives any <c>'static</c> or lifetime-parameterized destination.</summary>
    private void CheckAssignmentLifetimeConstraints(AssignmentExpression assign)
    {
        var lhsType = context.GetExpressionType(assign.LhsExpression);
        if (lhsType is null)
            return;

        CheckDestinationLifetimeConstraints(
            lhsType.Value,
            assign.RhsExpression,
            assign.GetSpan() ?? default,
            assign.GetSource());
    }

    /// <summary>Validates that <paramref name="rhsExpr"/> outlives every <c>'static</c> or parameter lifetime slot in <paramref name="targetType"/>.</summary>
    private void CheckDestinationLifetimeConstraints(
        TypeRef targetType,
        Expression rhsExpr,
        TextSpan fallbackSpan,
        SourceText? fallbackSource)
    {
        var dstLifetimes = new List<LifetimeRef>();
        CollectExplicitOrElidedLifetimes(targetType, dstLifetimes);
        if (dstLifetimes.Count == 0)
            return;

        if (IsStaticExpression(rhsExpr))
            return;

        bool rhsIsLocalOrTemp = BorrowsLocalOrTemporary(rhsExpr);
        var rhsSources = new List<(LifetimeRef Lifetime, TextSpan Span, string Label, SourceText? Source)>();
        CollectExpressionSourceLifetimes(rhsExpr, rhsSources);

        foreach (var dstLt in dstLifetimes)
        {
            if (dstLt.Kind is not (LifetimeKind.Static or LifetimeKind.Param))
                continue;

            if (dstLt.IsStatic && rhsIsLocalOrTemp)
            {
                context.Diagnostics.ReportLifetimeMismatch(
                    rhsExpr.GetSpan() ?? fallbackSpan,
                    "cannot assign a borrow of local or temporary storage to a 'static destination",
                    source: fallbackSource);
                return;
            }

            foreach (var (srcLt, _, label, _) in rhsSources)
            {
                if (srcLt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
                    continue;

                if (!context.LifetimeOutlives(srcLt, dstLt))
                {
                    string srcStr = srcLt.ToDisplayString(context);
                    string dstStr = dstLt.ToDisplayString(context);
                    context.Diagnostics.ReportLifetimeMismatch(
                        rhsExpr.GetSpan() ?? fallbackSpan,
                        $"cannot assign {label} with lifetime '{srcStr}' into target expecting '{dstStr}'",
                        srcLt.Kind == LifetimeKind.Param && dstLt.Kind == LifetimeKind.Param
                            ? $"consider adding 'where {srcStr} : {dstStr}'"
                            : null,
                        source: fallbackSource);
                }
            }
        }
    }

    /// <summary>Validates all lifetime positions of a single call argument or receiver against <paramref name="paramHandle"/>.</summary>
    private void CheckCallArgumentLifetimeSlot(
        SymbolHandle paramHandle,
        Expression argExpr,
        Dictionary<SymbolHandle, (LifetimeRef Lifetime, TextSpan Span, SourceText? Source, bool IsLocalOrTemp)> boundCallerLifetimes)
    {
        var paramSym = context.GetParameterSymbol(paramHandle);
        if (paramSym is null)
            return;

        var paramLifetimes = new List<LifetimeRef>();
        CollectExplicitOrElidedLifetimes(paramSym.Type, paramLifetimes);
        if (paramLifetimes.Count == 0)
            return;

        bool argIsLocalOrTemp = BorrowsLocalOrTemporary(argExpr);
        var argSources = new List<(LifetimeRef Lifetime, TextSpan Span, string Label, SourceText? Source)>();
        if (!argIsLocalOrTemp && !IsStaticExpression(argExpr))
            CollectExpressionSourceLifetimes(argExpr, argSources);

        foreach (var paramLt in paramLifetimes)
        {
            if (paramLt.IsStatic)
            {
                if (argIsLocalOrTemp)
                {
                    context.Diagnostics.ReportLifetimeMismatch(
                        argExpr.GetSpan() ?? default,
                        $"borrowed value does not live long enough for parameter '{paramSym.Name.Text}' which requires 'static",
                        "pass a borrow of static/global storage or change parameter to accept a shorter lifetime",
                        source: argExpr.GetSource());
                }
                else
                {
                    foreach (var (srcLt, _, _, _) in argSources)
                    {
                        if (srcLt.Kind is not (LifetimeKind.None or LifetimeKind.Inferred) && !srcLt.IsStatic)
                        {
                            context.Diagnostics.ReportLifetimeMismatch(
                                argExpr.GetSpan() ?? default,
                                $"argument with lifetime '{srcLt.ToDisplayString(context)}' does not live long enough for 'static parameter '{paramSym.Name.Text}'",
                                null,
                                source: argExpr.GetSource());
                        }
                    }
                }
            }
            else if (paramLt.Kind == LifetimeKind.Param)
            {
                if (argIsLocalOrTemp)
                {
                    boundCallerLifetimes.TryAdd(paramLt.ParameterHandle, (LifetimeRef.None, argExpr.GetSpan() ?? default, argExpr.GetSource(), true));
                }
                else if (argSources.Count > 0)
                {
                    var (srcLt, _, _, srcText) = argSources[0];
                    boundCallerLifetimes.TryAdd(paramLt.ParameterHandle, (srcLt, argExpr.GetSpan() ?? default, argExpr.GetSource() ?? srcText, false));
                }
                else if (IsStaticExpression(argExpr))
                {
                    boundCallerLifetimes.TryAdd(paramLt.ParameterHandle, (LifetimeRef.Static, argExpr.GetSpan() ?? default, argExpr.GetSource(), false));
                }
            }
        }
    }

    /// <summary>Resolves the target function or method symbol along with its parameter and generic parameter handles for <paramref name="call"/>.</summary>
    private bool TryGetCallTarget(
        CallExpression call,
        out Symbol calleeSym,
        out IReadOnlyList<SymbolHandle> paramHandles,
        out IReadOnlyList<SymbolHandle> gpHandles)
    {
        calleeSym = null!;
        paramHandles = [];
        gpHandles = [];

        if (context.ResolvedTree.TryGetReference(call.Callee, out var h) && context.GetSymbol(h) is { } sym)
            calleeSym = sym;
        else if (call.Callee is ScopeResolutionExpression sr && context.ResolvedTree.TryGetReference(sr.Member, out var srH) && context.GetSymbol(srH) is { } srSym)
            calleeSym = srSym;
        else
            return false;

        switch (calleeSym)
        {
            case FunctionSymbol fn:
                paramHandles = fn.Parameters;
                gpHandles = fn.GenericParameters;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Determines whether <paramref name="expr"/> borrows local-variable or temporary storage.</summary>
    private bool BorrowsLocalOrTemporary(Expression expr)
    {
        if (IsStaticExpression(expr))
            return false;

        if (temporaryLoans.TryGetValue(expr, out var direct) &&
            direct.Any(p => p.Root is LocalVariableSymbol or TemporaryStorageSymbol))
            return true;

        Expression unwrapped = expr;
        while (unwrapped is ParenthesizedExpression paren)
            unwrapped = paren.Expression;

        if (unwrapped is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } addr)
        {
            if (TryResolveExprSymbol(addr.Operand, out var opSym) && opSym is LocalVariableSymbol local)
            {
                if (namedLoans.TryGetValue(local, out var refPlace))
                    return refPlace.Root is LocalVariableSymbol or TemporaryStorageSymbol;
                return true;
            }
            if (addr.Operand is not NamedExpression and not MemberAccessExpression)
                return true;
        }

        if (TryResolveExprSymbol(unwrapped, out var symH) && symH is LocalVariableSymbol locVar)
        {
            if (body.ReferentMap.TryGetValue(locVar, out var entries) &&
                entries.Any(e => e.Referent.Root is LocalVariableSymbol or TemporaryStorageSymbol))
                return true;
            if (namedLoans.TryGetValue(locVar, out var refPlace))
                return refPlace.Root is LocalVariableSymbol or TemporaryStorageSymbol;
        }

        return unwrapped switch
        {
            ObjectInitializerExpression objInit => objInit.Initializer.Expressions.Any(e => BorrowsLocalOrTemporary(e is AssignmentExpression ae ? ae.RhsExpression : e)),
            ConstructorCallExpression ctorCall => ctorCall.Arguments.Any(BorrowsLocalOrTemporary) ||
                (ctorCall.WithClause?.Initializer.Expressions.Any(e => BorrowsLocalOrTemporary(e is AssignmentExpression ae ? ae.RhsExpression : e)) ?? false),
            ArrayCreationExpression arrCreate => (arrCreate.Initializer?.Expressions.Any(e => BorrowsLocalOrTemporary(e is AssignmentExpression ae ? ae.RhsExpression : e)) ?? false) ||
                (arrCreate.WithClause?.Initializer.Expressions.Any(e => BorrowsLocalOrTemporary(e is AssignmentExpression ae ? ae.RhsExpression : e)) ?? false),
            TupleExpression tup => tup.Arguments.Any(BorrowsLocalOrTemporary),
            CollectionExpression col => col.Expressions.Any(BorrowsLocalOrTemporary),
            IfExpression ifExpr => BorrowsLocalOrTemporary(ifExpr.ThenExpression) || (ifExpr.ElseExpression is { } eb && BorrowsLocalOrTemporary(eb.Expression)),
            LambdaExpression lambda => LambdaBorrowsLocalStorage(lambda),
            _ => false
        };
    }

    private bool LambdaBorrowsLocalStorage(LambdaExpression lambda)
    {
        if (!context.ResolvedTree.TryGetLambdaCaptures(lambda, out var captures))
            return false;

        foreach (var cap in captures)
        {
            if (cap.Symbol is LocalVariableSymbol local)
            {
                if (!cap.IsMove && !staticProvenanceLocals.Contains(local))
                    return true;
                if (namedLoans.TryGetValue(local, out var p) && p.Root is LocalVariableSymbol or TemporaryStorageSymbol)
                    return true;
                if (body.ReferentMap.TryGetValue(local, out var refs) && refs.Any(r => r.Referent.Root is LocalVariableSymbol or TemporaryStorageSymbol))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Collects the source lifetimes, spans, and descriptive labels contributing to <paramref name="expr"/>.</summary>
    private void CollectExpressionSourceLifetimes(
        Expression expr,
        List<(LifetimeRef Lifetime, TextSpan Span, string Label, SourceText? Source)> result,
        HashSet<SyntaxNode>? visited = null)
    {
        visited ??= [];
        while (expr is ParenthesizedExpression paren)
            expr = paren.Expression;

        if (!visited.Add(expr))
            return;

        if (IsStaticExpression(expr))
        {
            result.Add((LifetimeRef.Static, expr.GetSpan() ?? default, "static value", expr.GetSource()));
            return;
        }

        if (expr is IfExpression ifExpr)
        {
            CollectExpressionSourceLifetimes(ifExpr.ThenExpression, result, visited);
            if (ifExpr.ElseExpression is { } elseBranch)
                CollectExpressionSourceLifetimes(elseBranch.Expression, result, visited);
            return;
        }

        if (expr is ConstExpression constExpr && constExpr.Body.FinalExpression is { } constFinal)
        {
            CollectExpressionSourceLifetimes(constFinal, result, visited);
            return;
        }

        if (expr is BlockExpression blockExpr && blockExpr.FinalExpression is { } finalExpr)
        {
            CollectExpressionSourceLifetimes(finalExpr, result, visited);
            return;
        }

        if (expr is TupleExpression tupExpr)
        {
            foreach (var elem in tupExpr.Arguments)
                CollectExpressionSourceLifetimes(elem, result, visited);
            return;
        }

        if (expr is ObjectInitializerExpression objInit)
        {
            foreach (var entry in objInit.Initializer.Expressions)
                CollectExpressionSourceLifetimes(entry is AssignmentExpression ae ? ae.RhsExpression : entry, result, visited);
            return;
        }

        if (expr is ConstructorCallExpression ctorCall)
        {
            foreach (var arg in ctorCall.Arguments)
                CollectExpressionSourceLifetimes(arg, result, visited);
            if (ctorCall.WithClause is { } wc)
            {
                foreach (var entry in wc.Initializer.Expressions)
                    CollectExpressionSourceLifetimes(entry is AssignmentExpression ae ? ae.RhsExpression : entry, result, visited);
            }
            return;
        }

        if (expr is ArrayCreationExpression arrCreate)
        {
            if (arrCreate.Initializer is { } ai)
            {
                foreach (var entry in ai.Expressions)
                    CollectExpressionSourceLifetimes(entry is AssignmentExpression ae ? ae.RhsExpression : entry, result, visited);
            }
            if (arrCreate.WithClause is { } awc)
            {
                foreach (var entry in awc.Initializer.Expressions)
                    CollectExpressionSourceLifetimes(entry is AssignmentExpression ae ? ae.RhsExpression : entry, result, visited);
            }
            return;
        }

        if (expr is CollectionExpression colExpr)
        {
            foreach (var elem in colExpr.Expressions)
                CollectExpressionSourceLifetimes(elem, result, visited);
            return;
        }

        if (expr is LambdaExpression lambda)
        {
            if (context.ResolvedTree.TryGetLambdaCaptures(lambda, out var captures))
            {
                foreach (var cap in captures)
                {
                    if (cap.Symbol is ParameterSymbol capParam)
                    {
                        var lts = new List<LifetimeRef>();
                        CollectExplicitOrElidedLifetimes(capParam.Type, lts);
                        foreach (var lt in lts)
                            result.Add((lt, expr.GetSpan() ?? default, $"captured parameter '{capParam.Name.Text}'", expr.GetSource()));
                    }
                    else if (cap.Symbol is LocalVariableSymbol capLocal)
                    {
                        var lts = new List<LifetimeRef>();
                        CollectExplicitOrElidedLifetimes(capLocal.Type, lts);
                        foreach (var lt in lts)
                        {
                            if (lt.Kind is LifetimeKind.Static or LifetimeKind.Param)
                                result.Add((lt, expr.GetSpan() ?? default, $"captured local '{capLocal.Name.Text}'", expr.GetSource()));
                        }
                        if (body.ReferentMap.TryGetValue(capLocal, out var capRefs))
                        {
                            foreach (var (rPlace, _) in capRefs)
                            {
                                if (rPlace.Root is ParameterSymbol rp)
                                {
                                    var rpLts = new List<LifetimeRef>();
                                    CollectExplicitOrElidedLifetimes(rp.Type, rpLts);
                                    foreach (var lt in rpLts)
                                        result.Add((lt, expr.GetSpan() ?? default, $"captured borrow from '{rp.Name.Text}'", expr.GetSource()));
                                }
                            }
                        }
                    }
                }
            }
            return;
        }

        if (expr is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand or TokenKind.Asterisk } unary)
        {
            CollectExpressionSourceLifetimes(unary.Operand, result, visited);
            return;
        }

        if (TryResolveExprSymbol(expr, out var sym))
        {
            if (sym is ParameterSymbol paramSym)
            {
                var lts = new List<LifetimeRef>();
                CollectExplicitOrElidedLifetimes(paramSym.Type, lts);
                foreach (var lt in lts)
                    result.Add((lt, expr.GetSpan() ?? default, $"parameter '{paramSym.Name.Text}'", expr.GetSource()));
                return;
            }

            if (sym is LocalVariableSymbol localSym)
            {
                if (body.ReferentMap.TryGetValue(localSym, out var entries) && entries.Count > 0)
                {
                    foreach (var (referent, _) in entries)
                    {
                        if (referent.Root is ParameterSymbol paramRef)
                        {
                            var lts = new List<LifetimeRef>();
                            CollectExplicitOrElidedLifetimes(paramRef.Type, lts);
                            foreach (var lt in lts)
                                result.Add((lt, expr.GetSpan() ?? default, $"borrow from '{paramRef.Name.Text}'", expr.GetSource()));
                        }
                    }
                    return;
                }

                if (namedLoans.TryGetValue(localSym, out var singleRef) && singleRef.Root is ParameterSymbol singleParam)
                {
                    var lts = new List<LifetimeRef>();
                    CollectExplicitOrElidedLifetimes(singleParam.Type, lts);
                    foreach (var lt in lts)
                        result.Add((lt, expr.GetSpan() ?? default, $"borrow from '{singleParam.Name.Text}'", expr.GetSource()));
                    return;
                }

                var localLts = new List<LifetimeRef>();
                CollectExplicitOrElidedLifetimes(localSym.Type, localLts);
                foreach (var lt in localLts)
                {
                    if (lt.Kind is LifetimeKind.Static or LifetimeKind.Param)
                        result.Add((lt, expr.GetSpan() ?? default, $"local '{localSym.Name.Text}'", expr.GetSource()));
                }
                if (localLts.Count == 0 && staticProvenanceLocals.Contains(localSym))
                    result.Add((LifetimeRef.Static, expr.GetSpan() ?? default, $"local '{localSym.Name.Text}'", expr.GetSource()));
                return;
            }

            if (sym is ConstantSymbol || (sym is GlobalVariableSymbol globalSym && !globalSym.Flags.HasFlag(VariableFlags.Mut)))
            {
                result.Add((LifetimeRef.Static, expr.GetSpan() ?? default, $"static '{sym.Name.Text}'", expr.GetSource()));
                return;
            }
        }

        if (expr is MemberAccessExpression member &&
            TryResolveExprSymbol(member.Expression, out var recvSym) &&
            recvSym is ParameterSymbol recvParam)
        {
            var lts = new List<LifetimeRef>();
            CollectExplicitOrElidedLifetimes(recvParam.Type, lts);
            foreach (var lt in lts)
                result.Add((lt, expr.GetSpan() ?? default, $"parameter '{recvParam.Name.Text}'", expr.GetSource()));
            return;
        }

        if (context.GetExpressionType(expr) is { } exprType)
        {
            var exprLts = new List<LifetimeRef>();
            CollectExplicitOrElidedLifetimes(exprType, exprLts);
            foreach (var lt in exprLts)
            {
                if (lt.Kind is LifetimeKind.Static or LifetimeKind.Param)
                    result.Add((lt, expr.GetSpan() ?? default, "expression", expr.GetSource()));
            }
        }
    }

    /// <summary>Determines whether <paramref name="expr"/> denotes static storage (a <c>nameof</c>, string literal, <c>'static</c> local, or immutable global/const).</summary>
    private bool IsStaticExpression(Expression expr)
    {
        while (expr is ParenthesizedExpression paren)
            expr = paren.Expression;

        if (expr is NameofExpression)
            return true;

        if (expr is LiteralExpression lit)
        {
            if (lit.Literal.Kind == TokenKind.String)
                return true;
            if (lit.Literal.Kind == TokenKind.SuffixedString && context.GetExpressionType(lit) is { } litType)
                return HasOnlyExplicitStaticLifetimes(litType);
            return false;
        }

        if (expr is UnaryExpression { OperatorToken.Kind: TokenKind.Ampersand } addr)
            return IsStaticExpression(addr.Operand);

        if (TryResolveExprSymbol(expr, out var sym))
        {
            if (sym is ConstantSymbol || (sym is GlobalVariableSymbol g && !g.Flags.HasFlag(VariableFlags.Mut)))
                return true;
            if (sym is LocalVariableSymbol local && staticProvenanceLocals.Contains(local))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves <paramref name="expr"/> to its referenced symbol, including function-local symbols indexed in <see cref="bodySymbolsByHandle"/>.
    /// </summary>
    private bool TryResolveExprSymbol(Expression expr, out Symbol symbol)
    {
        if (context.ResolvedTree.TryGetReference(expr, out var h))
        {
            if (bodySymbolsByHandle.TryGetValue(h, out var localSym))
            {
                symbol = localSym;
                return true;
            }
            if (context.GetSymbol(h) is { } resolvedSym)
            {
                symbol = resolvedSym;
                return true;
            }
        }
        symbol = null!;
        return false;
    }

    private static bool HasOnlyExplicitStaticLifetimes(TypeRef type)
    {
        var lts = new List<LifetimeRef>();
        ResolutionContext.CollectBorrowLifetimes(type, lts, includeNone: true, excludeStatic: false);
        return lts.Count > 0 && lts.All(static lt => lt.IsStatic);
    }

    /// <summary>Collects explicit and elided borrow lifetimes from <paramref name="type"/> into <paramref name="result"/>.</summary>
    private static void CollectExplicitOrElidedLifetimes(TypeRef type, List<LifetimeRef> result) =>
        ResolutionContext.CollectBorrowLifetimes(type, result, includeNone: false, excludeStatic: false);
}
