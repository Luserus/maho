using System.Collections.Generic;
using Maho.Resolution.Inference;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>Per-worker reusable flat-array, trail-backed unification context (zero allocation on normal bodies, zero locks).</summary>
    private readonly InferenceContext inference = new();

    /// <summary>Checks whether a compile-time literal tag is compatible with <paramref name="targetType"/>.</summary>
    private bool IsLiteralCompatibleForUnify(CompileTimeLiteralType lit, TypeRef targetType)
    {
        if (targetType.IsLiteral)
            return targetType.AsLiteral?.LiteralKind == lit.LiteralKind;
        return GetMatchingLiteralMethods(targetType, lit.LiteralKind).Count > 0;
    }

    /// <summary>
    /// Returns the uncollapsed literal type if <paramref name="type"/> is an uncollapsed literal
    /// or an unbound literal-tagged inference variable (<c>let x = 1;</c>).
    /// </summary>
    private bool TryGetUncollapsedLiteralType(TypeRef type, out TypeRef literalType)
    {
        if (ContainsUncollapsedLiteral(type))
        {
            literalType = type;
            return true;
        }
        if (type.IsTypeVar)
        {
            int root = inference.FindTypeVar(type.TypeVarId);
            if (!inference.TryGetBoundType(root, out _) &&
                inference.GetTypeVarLiteral(root) is { } tvLit)
            {
                literalType = TypeRef.Literal(tvLit);
                return true;
            }
        }
        literalType = default;
        return false;
    }

    /// <summary>Attempts to unify two types via <see cref="inference"/> and reports structured diagnostics on conflict or cycle.</summary>
    private bool TryUnifyInference(
        TypeRef lhs,
        TypeRef rhs,
        TextSpan span,
        SourceText? source,
        Scope scope,
        LocalVariableSymbol? localHint = null)
    {
        if (inference.TryUnify(lhs, rhs, context, IsLiteralCompatibleForUnify, out var failure))
            return true;

        var lhsResolved = inference.ResolveDeep(lhs);
        var rhsResolved = inference.ResolveDeep(rhs);

        switch (failure)
        {
            case UnifyFailureKind.OccursCheck:
            {
                string varName = localHint?.Name.Text ?? lhsResolved.ToDisplayString(context);
                string typeDisp = rhsResolved.ToDisplayString(context);
                context.Diagnostics.ReportInfiniteType(span, varName, typeDisp, source);
                return false;
            }
            case UnifyFailureKind.LiteralKindMismatch:
            case UnifyFailureKind.TypeMismatch:
            default:
            {
                context.Diagnostics.ReportAssignmentTypeMismatch(
                    span,
                    rhsResolved.ToQualifiedString(context),
                    lhsResolved.ToQualifiedString(context),
                    rhsLabel: rhsResolved.ToLabelString(context, scope),
                    lhsLabel: lhsResolved.ToLabelString(context, scope),
                    source: source);
                return false;
            }
        }
    }

    /// <summary>
    /// Finalizes all type inference variables, deferred literal collapses, and lazy <c>let x;</c> locals at the end of a callable body.
    /// Guarantees that every <see cref="LocalVariableSymbol.Type"/> and tracked expression is concrete (or <see cref="TypeRef.Uninferred"/>
    /// for completely unused lazy locals) before ownership and IL lowering run.
    /// </summary>
    private bool isFinalizingBodyInference;

    private void FinalizeBodyInference(Scope scope, SymbolHandle containingFunction)
    {
        if (!inference.HasActiveState)
        {
            CollapseRemainingLocals(scope, containingFunction);
            return;
        }

        // 1. Default any remaining unconstrained literal-tagged type variables to canonical defaults.
        for (int id = 0; id < inference.TypeVarCount; id++)
        {
            if (inference.FindTypeVar(id) != id)
                continue;
            if (inference.TryGetBoundType(id, out _))
                continue;
            if (inference.GetTypeVarLiteral(id) is { } lit)
            {
                var defaultType = CollapseLiteralToDefault(TypeRef.Literal(lit));
                if (!defaultType.IsInferred && !defaultType.IsError && !defaultType.IsUnresolved)
                    inference.TryUnify(TypeRef.TypeVar(id), defaultType, context, IsLiteralCompatibleForUnify, out _);
            }
        }

        // 2. Process deferred obligations in two stages:
        //    (2a) collapse literal expressions and lazy literal locals first so enclosing target types propagate cleanly;
        //    (2b) resolve any remaining deferred binary operators that were not already bound during collapsing.
        if (inference.HasDeferredObligations)
        {
            var obligations = inference.DeferredObligations;
            for (int i = 0; i < obligations.Count; i++)
            {
                var ob = obligations[i];
                switch (ob.Kind)
                {
                    case DeferredObligationKind.LiteralExprCollapse:
                    {
                        var resolvedTarget = inference.ResolveDeep(ob.PrimaryType);
                        if (!resolvedTarget.IsTypeVar && !InferenceContext.ContainsTypeVar(resolvedTarget) &&
                            !resolvedTarget.IsError && !resolvedTarget.IsUnresolved && !resolvedTarget.IsInferred)
                        {
                            var collapsed = CollapseExpression(ob.Node, resolvedTarget, ob.Scope, ob.ContainingFunction, allowDefaultUnconstrained: true);
                            if (collapsed.IsError)
                            {
                                context.Diagnostics.ReportAssignmentTypeMismatch(
                                    ob.Span,
                                    ob.SecondaryType.ToQualifiedString(context),
                                    resolvedTarget.ToQualifiedString(context),
                                    rhsLabel: ob.SecondaryType.ToLabelString(context, ob.Scope),
                                    lhsLabel: resolvedTarget.ToLabelString(context, ob.Scope),
                                    source: ob.Source);
                            }
                        }
                        break;
                    }
                    case DeferredObligationKind.LiteralLocalCollapse when ob.Local is not null:
                    {
                        var resolvedTarget = inference.ResolveDeep(ob.PrimaryType);
                        if (!resolvedTarget.IsTypeVar && !InferenceContext.ContainsTypeVar(resolvedTarget) &&
                            !resolvedTarget.IsError && !resolvedTarget.IsUnresolved && !resolvedTarget.IsInferred)
                        {
                            ob.Local.Type = resolvedTarget;
                            CollapseExpression(ob.Node, resolvedTarget, ob.Scope, ob.ContainingFunction, allowDefaultUnconstrained: true);
                            uncollapsedLocals.Remove(ob.Local);
                        }
                        break;
                    }
                }
            }

            for (int i = 0; i < obligations.Count; i++)
            {
                var ob = obligations[i];
                if (ob.Kind != DeferredObligationKind.BinaryOperator || ob.Node is not BinaryExpression binExpr)
                    continue;
                if (context.ResolvedTree.TryGetReference(binExpr, out _))
                    continue;
                var resolvedLhs = inference.ResolveDeep(ob.PrimaryType);
                var resolvedRhs = inference.ResolveDeep(ob.SecondaryType);
                if (resolvedLhs.IsTypeVar)
                    resolvedLhs = inference.UnwrapLiteralTag(resolvedLhs);
                if (resolvedRhs.IsTypeVar)
                    resolvedRhs = inference.UnwrapLiteralTag(resolvedRhs);
                if (!resolvedLhs.IsTypeVar && !resolvedRhs.IsTypeVar &&
                    !resolvedLhs.IsError && !resolvedRhs.IsError)
                {
                    bool prevFinalizing = isFinalizingBodyInference;
                    isFinalizingBodyInference = true;
                    try
                    {
                        var reRes = ResolveBinary(binExpr, ob.Scope, ob.ContainingFunction);
                        context.SetExpressionType(binExpr, reRes);
                    }
                    finally
                    {
                        isFinalizingBodyInference = prevFinalizing;
                    }
                }
            }
        }

        // 3. Commit final concrete types (or unit `()` for completely unused lazy locals) onto every lazy LocalVariableSymbol.
        var lazyLocals = inference.LazyLocals;
        for (int i = 0; i < lazyLocals.Count; i++)
        {
            var entry = lazyLocals[i];
            var resolved = inference.ResolveDeep(TypeRef.TypeVar(entry.VarId));

            if (resolved.IsTypeVar || InferenceContext.ContainsTypeVar(resolved))
            {
                if (resolved.IsTypeVar && inference.GetTypeVarLiteral(resolved.TypeVarId) is { } litObj)
                {
                    var defaultLit = CollapseLiteralToDefault(TypeRef.Literal(litObj));
                    entry.Local.Type = defaultLit; // Keeps TypeRef.Inferred when no Int32/Float64 intrinsic exists (e.g. minimal parser tests)
                }
                else if (!entry.IsUsed)
                {
                    // Unused lazy `let x;` resolves to unit `()` (ZST, valid IL, MH3005 warning, NO MH2008 error).
                    entry.Local.Type = TypeRef.EmptyTuple;
                }
                else
                {
                    var span = entry.Declaration.Declarator.Identifier.GetSpan() ?? entry.Declaration.GetSpan() ?? default;
                    context.Diagnostics.ReportCannotInferType(span, entry.Local.Name.Text, entry.Declaration.GetSource());
                    entry.Local.Type = TypeRef.Error;
                }
                continue;
            }

            if (resolved.IsLiteral)
                resolved = CollapseLiteralToDefault(resolved);

            entry.Local.Type = resolved;
            if (!resolved.IsError && !resolved.IsUnresolved && !resolved.IsInferred)
            {
                var declSpan = entry.Declaration.Declarator.Identifier.GetSpan() ?? entry.Declaration.GetSpan() ?? default;
                if (!resolved.IsSized(context))
                {
                    context.Diagnostics.ReportUnsizedTypeNotAllowed(
                        declSpan,
                        resolved.ToDisplayString(context),
                        "as a local variable",
                        entry.Declaration.GetSource());
                }
                else
                {
                    CheckManagedLocalVariableBoundary(resolved, declSpan, entry.Local.Name.Text, entry.ContainingFunction, entry.Declaration.GetSource());
                }
            }
        }

        // 4. Rewrite cached expression types in ResolvedTree for every tracked expression containing a TypeVar.
        var tracked = inference.TrackedExpressions;
        for (int i = 0; i < tracked.Count; i++)
        {
            var (expr, _) = tracked[i];
            if (context.GetExpressionType(expr) is { } curType && InferenceContext.ContainsTypeVar(curType))
            {
                var finalType = inference.ResolveDeep(curType);
                if (finalType.IsTypeVar)
                    finalType = inference.GetTypeVarLiteral(finalType.TypeVarId) is { } litObj
                        ? CollapseLiteralToDefault(TypeRef.Literal(litObj))
                        : TypeRef.EmptyTuple;
                else if (finalType.IsLiteral)
                    finalType = CollapseLiteralToDefault(finalType);
                context.SetExpressionType(expr, finalType);
            }
        }

        // 5. Collapse any remaining legacy uncollapsed locals and release per-body inference state (keeping capacity).
        CollapseRemainingLocals(scope, containingFunction);
        inference.Clear();
    }
}

