using System.Collections.Generic;
using System.Threading.Tasks;
using Maho.Resolution.Ownership;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Passes;

/// <summary>
/// Pass 10 of semantic resolution: Safety Analysis for <c>unsafeonly</c> operations and <c>unsafe</c> contexts.
/// <para>
/// Enforces that functions, methods, property accessors, operators, and generic/dyn trait conformances
/// marked <c>unsafeonly</c> are only used inside an active <c>unsafe</c> context (<c>unsafe { ... }</c>,
/// <c>unsafe</c>/<c>unsafeonly</c> callables, or <c>unsafe</c> types). Holding or moving values such as raw
/// pointers remains safe.
/// </para>
/// </summary>
internal sealed partial class SafetyAnalysisPass : ResolutionPass
{
    private ResolutionContext context = null!;
    private SourceText? currentSource;
    private int unsafeDepth;
    private readonly HashSet<(int Start, int Length, SymbolHandle Target)> reportedSites = [];

    /// <summary>
    /// Incrementally checks <c>unsafeonly</c> rules and unused/redundant diagnostics (<c>MH3005</c>, <c>MH4001</c>, <c>MH4002</c>) for a single callable body.
    /// </summary>
    internal void CheckSingleBody(ResolutionContext ctx, Symbol callable, FunctionBlockBody body)
    {
        context = ctx;
        currentSource = body.GetSource();
        reportedSites.Clear();
        int baseUnsafe = ctx.Options.GlobalUnsafeEnabled ? 1 : 0;

        if (callable is FunctionSymbol fn && fn.IsFreeFunction)
        {
            unsafeDepth = (baseUnsafe > 0 || fn.Flags.HasFlag(FunctionFlags.Unsafe) || fn.Flags.HasFlag(FunctionFlags.UnsafeOnly)) ? 1 : 0;
            CheckFunctionBody(body);
            var ownership = new OwnershipTypeClassifier(ctx);
            AnalyzeBodyUsage(fn.Parameters, fn.LocalVariables, body, checkParams: !fn.Flags.HasFlag(FunctionFlags.Exported), ownership);
        }
        else if (callable is FunctionSymbol method)
        {
            unsafeDepth = (baseUnsafe > 0 || IsParentUnsafe(method.Parent) || method.Flags.HasFlag(FunctionFlags.Unsafe) || method.Flags.HasFlag(FunctionFlags.UnsafeOnly)) ? 1 : 0;
            CheckFunctionBody(body);
            bool isTraitOrOverride =
                method.Flags.HasFlag(FunctionFlags.Override) ||
                method.Flags.HasFlag(FunctionFlags.TraitScoped) ||
                method.ExplicitTraitName is not null ||
                (method.Parent is { } ph && ctx.GetTypeSymbol(ph) is { TypeKind: TypeKind.Trait });
            var ownership = new OwnershipTypeClassifier(ctx);
            AnalyzeBodyUsage(method.Parameters, method.LocalVariables, body, checkParams: !isTraitOrOverride, ownership);
        }

        unsafeDepth = 0;
        currentSource = null;
    }

    /// <summary>
    /// Validates that <c>unsafeonly</c> operations and trait conformances only appear inside active <c>unsafe</c> contexts across the compilation.
    /// </summary>
    /// <param name="context">The shared compilation resolution context.</param>
    private const int ParallelThreshold = 16;

    private enum SafetyWorkKind : byte
    {
        TopLevelUnit,
        Constant,
        Global,
        Field,
        Function,
        Method,
        Property
    }

    private readonly struct SafetyWorkItem
    {
        public SafetyWorkKind Kind { get; init; }
        public object Target { get; init; }
    }

    public override void Resolve(ResolutionContext context)
    {
        this.context = context;
        CheckUnsafeTraitConformances();
        int baseUnsafe = context.Options.GlobalUnsafeEnabled ? 1 : 0;

        var items = new List<SafetyWorkItem>(
            context.SyntaxTrees.Count +
            context.ConstantSymbols.Count +
            context.GlobalVariableSymbols.Count +
            context.FieldSymbols.Count +
            context.FunctionSymbols.Count +
            context.PropertySymbols.Count);

        foreach (var tree in context.SyntaxTrees)
            if (tree.Root is CompilationUnit unit && unit.EnablesTopLevelStatements)
                items.Add(new SafetyWorkItem { Kind = SafetyWorkKind.TopLevelUnit, Target = tree });

        foreach (var constant in context.ConstantSymbols)
            if (constant.Syntax is not null)
                items.Add(new SafetyWorkItem { Kind = SafetyWorkKind.Constant, Target = constant });

        foreach (var global in context.GlobalVariableSymbols)
            if (global.Syntax is not null)
                items.Add(new SafetyWorkItem { Kind = SafetyWorkKind.Global, Target = global });

        foreach (var field in context.FieldSymbols)
            if (field.Syntax is not null)
                items.Add(new SafetyWorkItem { Kind = SafetyWorkKind.Field, Target = field });

        foreach (var fn in context.FunctionSymbols)
            if (fn.Syntax is not null && (fn.Parent is not null || (fn.Syntax.Body is { } body && body is not FunctionEmptyBody)))
                items.Add(new SafetyWorkItem { Kind = fn.Parent is not null ? SafetyWorkKind.Method : SafetyWorkKind.Function, Target = fn });

        foreach (var prop in context.PropertySymbols)
            if (prop.Syntax is not null)
                items.Add(new SafetyWorkItem { Kind = SafetyWorkKind.Property, Target = prop });

        if (items.Count < ParallelThreshold)
        {
            reportedSites.Clear();
            for (int i = 0; i < items.Count; i++)
                ProcessSafetyWorkItem(items[i], baseUnsafe);
        }
        else
        {
            int diagStart = context.Diagnostics.Count;
            var profiler = context.Profiler;
            Parallel.For(
                0,
                items.Count,
                () => (Worker: new SafetyAnalysisPass { context = context }, AllocStart: profiler is not null ? System.GC.GetAllocatedBytesForCurrentThread() : 0L),
                (i, _, state) =>
                {
                    state.Worker.ProcessSafetyWorkItem(items[i], baseUnsafe);
                    return state;
                },
                state =>
                {
                    if (profiler is not null)
                        profiler.RecordWorkerAlloc(System.GC.GetAllocatedBytesForCurrentThread() - state.AllocStart);
                });
            context.Diagnostics.SortSince(diagStart);
        }

        ReportUnusedAndRedundantDiagnostics();
        unsafeDepth = 0;
        currentSource = null;
    }

    private void ProcessSafetyWorkItem(in SafetyWorkItem item, int baseUnsafe)
    {
        switch (item.Kind)
        {
            case SafetyWorkKind.TopLevelUnit:
            {
                var tree = (SyntaxTree)item.Target;
                currentSource = tree.SourceText;
                unsafeDepth = baseUnsafe;
                CheckTopLevelStatements(((CompilationUnit)tree.Root).Members);
                break;
            }
            case SafetyWorkKind.Constant:
            {
                var constant = (ConstantSymbol)item.Target;
                var syntax = constant.Syntax!;
                currentSource = syntax.GetSource();
                unsafeDepth = (baseUnsafe > 0 || HasUnsafeModifier(syntax.Modifiers) || IsContainingTypeUnsafe(constant.Parent)) ? 1 : 0;
                if (syntax.Value is { } valExpr)
                    CheckExpression(valExpr, isAssignmentLhs: false);
                break;
            }
            case SafetyWorkKind.Global:
            {
                var global = (GlobalVariableSymbol)item.Target;
                var syntax = global.Syntax!;
                currentSource = syntax.GetSource();
                unsafeDepth = (baseUnsafe > 0 || HasUnsafeModifier(syntax.Modifiers)) ? 1 : 0;
                if (syntax.Declarator.Initializer?.Initializer is { } initExpr)
                    CheckExpression(initExpr, isAssignmentLhs: false);
                break;
            }
            case SafetyWorkKind.Field:
            {
                var field = (FieldSymbol)item.Target;
                var syntax = field.Syntax!;
                currentSource = syntax.GetSource();
                unsafeDepth = (baseUnsafe > 0 || HasUnsafeModifier(syntax.Modifiers) || IsContainingTypeUnsafe(field.Parent)) ? 1 : 0;
                if (syntax.Declarator.Initializer?.Initializer is { } initExpr)
                    CheckExpression(initExpr, isAssignmentLhs: false);
                break;
            }
            case SafetyWorkKind.Function:
            {
                var fn = (FunctionSymbol)item.Target;
                var syntax = fn.Syntax!;
                currentSource = syntax.GetSource();
                unsafeDepth = (baseUnsafe > 0 || fn.Flags.HasFlag(FunctionFlags.Unsafe) || fn.Flags.HasFlag(FunctionFlags.UnsafeOnly)) ? 1 : 0;
                CheckFunctionBody(syntax.Body);
                break;
            }
            case SafetyWorkKind.Method:
            {
                var method = (FunctionSymbol)item.Target;
                var syntax = method.Syntax!;
                currentSource = syntax.GetSource();
                bool typeUnsafe = IsParentUnsafe(method.Parent);
                unsafeDepth = (baseUnsafe > 0 || typeUnsafe || method.Flags.HasFlag(FunctionFlags.Unsafe) || method.Flags.HasFlag(FunctionFlags.UnsafeOnly)) ? 1 : 0;
                if (syntax.Signature.BaseClause is { } baseClause)
                {
                    foreach (var init in baseClause.Initializers)
                        foreach (var arg in init.Arguments)
                            CheckExpression(arg, isAssignmentLhs: false);
                }
                if (syntax.Body is { } body && body is not FunctionEmptyBody)
                    CheckFunctionBody(body);
                break;
            }
            case SafetyWorkKind.Property:
            {
                var prop = (PropertySymbol)item.Target;
                var syntax = prop.Syntax!;
                currentSource = syntax.GetSource();
                bool propOrTypeUnsafe = baseUnsafe > 0
                    || IsParentUnsafe(prop.Parent)
                    || prop.Flags.HasFlag(FunctionFlags.Unsafe)
                    || prop.Flags.HasFlag(FunctionFlags.UnsafeOnly);
                foreach (var acc in syntax.Body.Accessors)
                {
                    if (acc.Body is null || acc.Body is FunctionEmptyBody)
                        continue;
                    var accFlags = acc.Kind == PropertyAccessorKind.Get ? prop.GetterFlags : prop.SetterFlags;
                    unsafeDepth = (propOrTypeUnsafe || accFlags.HasFlag(FunctionFlags.Unsafe) || accFlags.HasFlag(FunctionFlags.UnsafeOnly)) ? 1 : 0;
                    CheckFunctionBody(acc.Body);
                }
                break;
            }
        }
    }

    /// <summary>
    /// Returns whether the enclosing parent symbol (or an extension's target type) is declared <c>unsafe</c>.
    /// </summary>
    private bool IsParentUnsafe(SymbolHandle? parentHandle)
    {
        if (parentHandle is not { } ph)
            return false;

        var sym = context.GetSymbol(ph);
        if (sym is ExtensionSymbol ext)
        {
            bool extUnsafe = ext.Syntax is not null && HasUnsafeModifier(ext.Syntax.Modifiers);
            return extUnsafe || IsContainingTypeUnsafe(ext.TargetTypeHandle);
        }

        return IsContainingTypeUnsafe(ph);
    }

    /// <summary>
    /// Returns whether <paramref name="typeHandle"/> refers to an <c>unsafe</c> type, nested type, or extension.
    /// </summary>
    private void CheckUnsafeTraitConformances()
    {
        for (int i = 0; i < context.Conformances.Count; i++)
        {
            var conf = context.Conformances[i];
            if (conf.ModuleProjectId != context.ProjectId || conf.IsCompilerSynthesized || conf.InheritedFromTypeHandle is not null)
                continue;

            var traitH = context.UnwrapAlias(conf.TraitHandle);
            if (context.GetTypeSymbol(traitH) is not { TypeKind: TypeKind.Trait } traitSym ||
                !traitSym.Flags.HasFlag(TypeFlags.Unsafe))
            {
                continue;
            }

            if (context.GetSymbol(conf.OwnerHandle) is TypeSymbol { TypeKind: TypeKind.Trait })
                continue;

            if (conf.Syntax?.UnsafeModifier is not null || IsContainingTypeUnsafe(conf.OwnerHandle))
                continue;

            var ownerSym = context.GetSymbol(conf.OwnerHandle);
            SyntaxNode? ownerSyntax = ownerSym switch
            {
                TypeSymbol ts => ts.Syntax,
                ExtensionSymbol ext => ext.Syntax,
                _ => null
            };
            var span = conf.Syntax?.GetSpan() ?? ownerSyntax?.GetSpan() ?? default;
            var source = conf.Syntax?.GetSource() ?? ownerSyntax?.GetSource();
            string implName = conf.TargetType.ToDisplayString(context);

            if (conf.MethodMap.Count == 0)
            {
                context.Diagnostics.ReportUnsafeTraitRequiresUnsafeImpl(span, implName, traitSym.Name.Text, hasMethods: false, source);
                continue;
            }

            foreach (var (_, concreteH) in conf.MethodMap)
            {
                var concreteSym = context.GetSymbol(concreteH);
                if (concreteSym is FunctionSymbol fn &&
                    !fn.Flags.HasFlag(FunctionFlags.Unsafe) &&
                    !fn.Flags.HasFlag(FunctionFlags.UnsafeOnly))
                {
                    context.Diagnostics.ReportUnsafeTraitRequiresUnsafeImpl(
                        fn.Syntax?.Signature.Identifier.GetSpan() ?? span,
                        implName,
                        traitSym.Name.Text,
                        hasMethods: true,
                        fn.Syntax?.GetSource() ?? source);
                }
                else if (concreteSym is PropertySymbol prop &&
                    !prop.Flags.HasFlag(FunctionFlags.Unsafe) &&
                    !prop.Flags.HasFlag(FunctionFlags.UnsafeOnly))
                {
                    context.Diagnostics.ReportUnsafeTraitRequiresUnsafeImpl(
                        prop.Syntax?.Identifier.GetSpan() ?? span,
                        implName,
                        traitSym.Name.Text,
                        hasMethods: true,
                        prop.Syntax?.GetSource() ?? source);
                }
            }
        }
    }

    private bool IsContainingTypeUnsafe(SymbolHandle? typeHandle)
    {
        if (typeHandle is not { } th)
            return false;

        return context.GetSymbol(th) switch
        {
            TypeSymbol ts => ts.Flags.HasFlag(TypeFlags.Unsafe),
            ExtensionSymbol ext => ext.Syntax is not null && HasUnsafeModifier(ext.Syntax.Modifiers),
            _ => false
        };
    }

    /// <summary>
    /// Returns whether <paramref name="modifiers"/> contains an <c>unsafe</c> or <c>unsafeonly</c> keyword.
    /// </summary>
    private static bool HasUnsafeModifier(IReadOnlyList<Token> modifiers)
    {
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind is MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks top-level executable statements for <c>unsafeonly</c> operations.
    /// </summary>
    private void CheckTopLevelStatements(IReadOnlyList<TopLevel> members)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case TopLevelExpressionStatement exprStmt:
                    CheckExpression(exprStmt.Expression, isAssignmentLhs: false);
                    break;
                case TopLevelVariableDeclaration varStmt:
                    if (varStmt.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                        CheckExpression(initExpr, isAssignmentLhs: false);
                    break;
                case TopLevelReturnStatement retStmt when retStmt.Statement.Expression is { } retExpr:
                    CheckExpression(retExpr, isAssignmentLhs: false);
                    break;
                case TopLevelThrowStatement throwStmt when throwStmt.Statement.Expression is { } throwExpr:
                    CheckExpression(throwExpr, isAssignmentLhs: false);
                    break;
            }
        }
    }

    /// <summary>
    /// Checks a function or method body for <c>unsafeonly</c> operations.
    /// </summary>
    private void CheckFunctionBody(FunctionBody body)
    {
        switch (body)
        {
            case FunctionBlockBody block:
                CheckLocals(block.Locals);
                break;
            case FunctionLambdaBody lambda:
                CheckLocals([lambda.Statement]);
                break;
        }
    }

    /// <summary>
    /// Checks local statements in a block for <c>unsafeonly</c> operations and trait conformances.
    /// </summary>
    private void CheckLocals(IReadOnlyList<Local> locals)
    {
        foreach (var local in locals)
        {
            switch (local)
            {
                case LocalExpressionStatement exprStmt:
                    CheckExpression(exprStmt.Expression, isAssignmentLhs: false);
                    break;
                case LocalVariableDeclarationStatement varStmt:
                    CheckConformanceAtNode(varStmt.Declaration);
                    if (varStmt.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                        CheckExpression(initExpr, isAssignmentLhs: false);
                    break;
                case LocalConstantDeclaration constStmt:
                    CheckConformanceAtNode(constStmt.Declaration);
                    CheckExpression(constStmt.Declaration.Value, isAssignmentLhs: false);
                    break;
                case LocalReturnStatement retStmt when retStmt.Statement.Expression is { } retExpr:
                    CheckExpression(retExpr, isAssignmentLhs: false);
                    break;
                case LocalThrowStatement throwStmt when throwStmt.Statement.Expression is { } throwExpr:
                    CheckExpression(throwExpr, isAssignmentLhs: false);
                    break;
                case LocalYieldStatement yieldStmt:
                    CheckExpression(yieldStmt.Expression, isAssignmentLhs: false);
                    break;
                case LocalConditionalDirectiveStatement condStmt:
                    foreach (var br in condStmt.Branches)
                        CheckLocals(br.Statements);
                    break;
                // Local functions and local types have their own symbols checked independently
                case LocalFunctionDeclaration:
                case LocalTypeDeclaration:
                    break;
            }
        }
    }

    /// <summary>
    /// Recursively traverses <paramref name="expr"/> to verify <c>unsafeonly</c> calls, operators, dereferences, and conformances, tracking nested <c>unsafe</c> blocks and lambda boundaries.
    /// </summary>
    private void CheckExpression(Expression? expr, bool isAssignmentLhs)
    {
        if (expr is null)
            return;

        CheckConformanceAtNode(expr);

        switch (expr)
        {
            case ConstExpression constExpr:
                CheckExpression(constExpr.Body, isAssignmentLhs: false);
                break;

            case BlockExpression block:
            {
                bool entersUnsafe = HasUnsafeModifier(block.Modifiers);
                if (entersUnsafe) unsafeDepth++;
                try
                {
                    CheckLocals(block.Locals);
                    if (block.FinalExpression is not null)
                        CheckExpression(block.FinalExpression, isAssignmentLhs: false);
                }
                finally
                {
                    if (entersUnsafe) unsafeDepth--;
                }
                break;
            }

            case LambdaExpression lambda:
            {
                // Closures do not inherit an enclosing unsafe context so they cannot smuggle unsafe operations out to safe callers.
                int savedDepth = unsafeDepth;
                unsafeDepth = 0;
                try
                {
                    CheckExpression(lambda.Body, isAssignmentLhs: false);
                }
                finally
                {
                    unsafeDepth = savedDepth;
                }
                break;
            }

            case CallExpression call:
            {
                bool handledViaCallee = false;
                SymbolHandle callTargetHandle = default;
                bool hasCallTarget = context.ResolvedTree.TryGetReference(call, out callTargetHandle);
                if (hasCallTarget)
                {
                    if (context.ResolvedTree.TryGetReference(call.Callee, out var calleeRef) && calleeRef == callTargetHandle)
                        handledViaCallee = true;

                    if (!handledViaCallee && context.GetSymbol(callTargetHandle) is { } targetSym)
                        CheckCallableUnsafeOnly(targetSym, call.GetSpan() ?? default, isAssignmentLhs: false, isOperator: false);
                }
                else
                {
                    hasCallTarget = context.ResolvedTree.TryGetReference(call.Callee, out callTargetHandle);
                }

                if (hasCallTarget &&
                    context.DiscoveredOperators.TryGetIntrinsicFunctionKind(callTargetHandle, out var fnKind) &&
                    fnKind == IntrinsicFunctionKind.Transmute &&
                    call.Arguments.Count == 1)
                {
                    var (srcType, dstType) = KnownIntrinsics.ResolveTransmuteCallTypes(call, context);
                    bool hasTypeVar = (srcType.Handle is { } sh && sh.Kind == SymbolKind.GenericParameter) ||
                                      (dstType.Handle is { } dh && dh.Kind == SymbolKind.GenericParameter) ||
                                      srcType.Kind == TypeRefKind.Unresolved || dstType.Kind == TypeRefKind.Unresolved;
                    if (!hasTypeVar && !KnownIntrinsics.IsValidTransmutePair(srcType, dstType, context, out _, out _, out _, out _, out _))
                    {
                        context.Diagnostics.ReportInvalidTransmute(
                            call.GetSpan() ?? default,
                            srcType.ToDisplayString(context),
                            dstType.ToDisplayString(context),
                            currentSource);
                    }
                }

                CheckExpression(call.Callee, isAssignmentLhs: false);
                foreach (var arg in call.Arguments)
                    CheckExpression(arg, isAssignmentLhs: false);
                break;
            }

            case MemberAccessExpression access:
            {
                if (context.ResolvedTree.TryGetArrowOperatorHops(access, out var arrowHops))
                {
                    foreach (var hop in arrowHops)
                    {
                        if (context.GetSymbol(hop.OperatorHandle) is { } arrowSym)
                            CheckCallableUnsafeOnly(arrowSym, access.Dot.Span, isAssignmentLhs: false, isOperator: true);
                    }
                }
                else if (context.ResolvedTree.TryGetArrowOperatorReference(access, out var arrowHandle) &&
                         context.GetSymbol(arrowHandle) is { } arrowSym)
                {
                    CheckCallableUnsafeOnly(arrowSym, access.Dot.Span, isAssignmentLhs: false, isOperator: true);
                }

                if (context.ResolvedTree.TryGetReference(access, out var memberHandle) &&
                    context.GetSymbol(memberHandle) is { } memberSym)
                {
                    if (memberSym is UnionVariantSymbol && unsafeDepth == 0)
                    {
                        bool isStaticUnionAccess = access.Expression is TypeAsExpression or TypeExpression ||
                            (context.ResolvedTree.TryGetReference(access.Expression, out var exprSymH) &&
                             context.GetSymbol(exprSymH) is TypeSymbol);
                        if (!isStaticUnionAccess)
                        {
                            context.Diagnostics.ReportUnsafeOnlyRequiresUnsafeContext(
                                access.Identifier.Span,
                                "union variant access",
                                $"untagged union field '.{access.Identifier.Value}'",
                                access.GetSource() ?? currentSource);
                        }
                    }

                    CheckCallableUnsafeOnly(memberSym, access.Identifier.Span, isAssignmentLhs, isOperator: false);
                }

                if (access.GenericArguments is { Count: > 0 } memberGenArgs)
                    CheckTypeSyntaxConformances(memberGenArgs);

                CheckExpression(access.Expression, isAssignmentLhs: false);
                break;
            }

            case UnaryExpression unary:
            {
                if (context.ResolvedTree.TryGetReference(unary, out var unaryOpHandle) &&
                    context.GetSymbol(unaryOpHandle) is { } unaryOpSym)
                {
                    CheckCallableUnsafeOnly(unaryOpSym, unary.OperatorToken.Span, isAssignmentLhs: false, isOperator: true);
                }

                CheckExpression(unary.Operand, isAssignmentLhs: false);
                break;
            }

            case BinaryExpression binary:
            {
                if (context.ResolvedTree.TryGetReference(binary, out var binOpHandle) &&
                    context.GetSymbol(binOpHandle) is { } binOpSym)
                {
                    CheckCallableUnsafeOnly(binOpSym, binary.OperatorToken.Span, isAssignmentLhs: false, isOperator: true);
                }

                bool lhsAssign = binary.OperatorToken.Kind == TokenKind.Equals;
                CheckExpression(binary.LeftExpression, isAssignmentLhs: lhsAssign);
                CheckExpression(binary.RightExpression, isAssignmentLhs: false);
                break;
            }

            case FromEndExpression fromEnd:
                CheckExpression(fromEnd.Operand, isAssignmentLhs: false);
                break;

            case RangeExpression range:
                if (range.Start is not null) CheckExpression(range.Start, isAssignmentLhs: false);
                if (range.End is not null) CheckExpression(range.End, isAssignmentLhs: false);
                if (range.Step is not null) CheckExpression(range.Step, isAssignmentLhs: false);
                break;

            case AssignmentExpression assign:
                CheckExpression(assign.LhsExpression, isAssignmentLhs: true);
                CheckExpression(assign.RhsExpression, isAssignmentLhs: false);
                break;

            case IndexExpression index:
            {
                if (context.ResolvedTree.TryGetReference(index, out var idxHandle) &&
                    context.GetSymbol(idxHandle) is { } idxSym)
                {
                    CheckCallableUnsafeOnly(idxSym, index.GetSpan() ?? default, isAssignmentLhs: false, isOperator: true);
                }

                CheckExpression(index.Expression, isAssignmentLhs: false);
                foreach (var arg in index.Arguments)
                    CheckExpression(arg, isAssignmentLhs: false);
                break;
            }

            case GenericIndexExpression genIndex:
            {
                if (context.ResolvedTree.TryGetGenericIndexOperator(genIndex, out var genOpInfo))
                {
                    CheckCallableUnsafeOnly(genOpInfo.Method, genIndex.GetSpan() ?? default, isAssignmentLhs: genOpInfo.IsSetter, isOperator: true);
                }
                else if (context.ResolvedTree.TryGetReference(genIndex, out var idxHandle) &&
                         context.GetSymbol(idxHandle) is { } idxSym)
                {
                    CheckCallableUnsafeOnly(idxSym, genIndex.GetSpan() ?? default, isAssignmentLhs: false, isOperator: true);
                }

                CheckExpression(genIndex.Expression, isAssignmentLhs: false);
                break;
            }

            case PackIndexExpression packIndex:
            {
                CheckExpression(packIndex.Expression, isAssignmentLhs: false);
                CheckExpression(packIndex.IndexExpression, isAssignmentLhs: false);
                break;
            }

            case AsExpression asExpr:
            {
                if (context.ResolvedTree.TryGetReference(asExpr, out var castHandle) &&
                    context.GetSymbol(castHandle) is { } castSym)
                {
                    CheckCallableUnsafeOnly(castSym, asExpr.AsKeyword.Span, isAssignmentLhs: false, isOperator: true);
                }

                CheckExpression(asExpr.Expression, isAssignmentLhs: false);
                break;
            }

            case IsExpression isExpr:
                CheckExpression(isExpr.Expression, isAssignmentLhs: false);
                break;

            case LiteralExpression lit:
                if (context.ResolvedTree.TryGetReference(lit, out var litOpHandle) &&
                    context.GetSymbol(litOpHandle) is { } litOpSym)
                {
                    CheckCallableUnsafeOnly(litOpSym, lit.GetSpan() ?? default, isAssignmentLhs: false, isOperator: false);
                }
                break;

            case GenericNameExpression genericName:
                if (context.ResolvedTree.TryGetReference(genericName, out var genHandle) &&
                    context.GetSymbol(genHandle) is { } genSym)
                {
                    CheckCallableUnsafeOnly(genSym, genericName.GetSpan() ?? default, isAssignmentLhs, isOperator: false);
                }
                CheckTypeSyntaxConformances(genericName.GenericArguments);
                break;

            case NamedExpression named:
                if (context.ResolvedTree.TryGetReference(named, out var namedHandle) &&
                    context.GetSymbol(namedHandle) is { } namedSym)
                {
                    CheckCallableUnsafeOnly(namedSym, named.GetSpan() ?? default, isAssignmentLhs, isOperator: false);
                }
                break;

            case ScopeResolutionExpression scopeExpr:
                if (context.ResolvedTree.TryGetReference(scopeExpr, out var scopeHandle) &&
                    context.GetSymbol(scopeHandle) is { } scopeSym)
                {
                    CheckCallableUnsafeOnly(scopeSym, scopeExpr.GetSpan() ?? default, isAssignmentLhs, isOperator: false);
                }
                if (scopeExpr.Member is GenericNameExpression scopedGen)
                    CheckTypeSyntaxConformances(scopedGen.GenericArguments);
                break;

            case ParenthesizedExpression paren:
                CheckExpression(paren.Expression, isAssignmentLhs);
                break;

            case IfExpression ifExpr:
                if (ifExpr.Declaration?.Declarator.Initializer?.Initializer is { } ifInit)
                    CheckExpression(ifInit, isAssignmentLhs: false);
                CheckExpression(ifExpr.Condition, isAssignmentLhs: false);
                if (context.ResolvedTree.TryGetConstIfBranchDecision(ifExpr, out bool constIfTaken))
                {
                    if (constIfTaken)
                        CheckExpression(ifExpr.ThenExpression, isAssignmentLhs: false);
                    else if (ifExpr.ElseExpression is { } takenElse)
                        CheckExpression(takenElse.Expression, isAssignmentLhs: false);
                    break;
                }
                CheckExpression(ifExpr.ThenExpression, isAssignmentLhs: false);
                if (ifExpr.ElseExpression is { } elseExpr)
                    CheckExpression(elseExpr.Expression, isAssignmentLhs: false);
                break;

            case WhileExpression whileExpr:
                if (whileExpr.Declaration?.Declarator.Initializer?.Initializer is { } whileInit)
                    CheckExpression(whileInit, isAssignmentLhs: false);
                CheckExpression(whileExpr.Condition, isAssignmentLhs: false);
                CheckExpression(whileExpr.Body, isAssignmentLhs: false);
                break;

            case ForExpression forExpr:
                CheckExpression(forExpr.VariableExpression, isAssignmentLhs: false);
                CheckExpression(forExpr.Collection, isAssignmentLhs: false);
                CheckExpression(forExpr.Body, isAssignmentLhs: false);
                break;

            case MatchExpression matchExpr:
                CheckExpression(matchExpr.Expression, isAssignmentLhs: false);
                foreach (var arm in matchExpr.Arms)
                {
                    if (arm.GuardExpression is not null)
                        CheckExpression(arm.GuardExpression, isAssignmentLhs: false);
                    CheckExpression(arm.Expression, isAssignmentLhs: false);
                }
                break;

            case AwaitExpression awaitExpr:
                CheckExpression(awaitExpr.Operand, isAssignmentLhs: false);
                break;

            case ExtensionQualifiedExpression extQual:
                CheckExpression(extQual.Target, isAssignmentLhs: false);
                break;

            case TryExpression tryExpr:
                CheckExpression(tryExpr.TryBlock, isAssignmentLhs: false);
                foreach (var catchClause in tryExpr.CatchClauses)
                    CheckExpression(catchClause.Block, isAssignmentLhs: false);
                if (tryExpr.FinallyClause is { } finallyClause)
                    CheckExpression(finallyClause.Block, isAssignmentLhs: false);
                break;

            case TupleExpression tupleExpr:
                foreach (var elem in tupleExpr.Arguments)
                    CheckExpression(elem, isAssignmentLhs: false);
                break;

            case ArrayCreationExpression arrExpr:
                if (context.ResolvedTree.TryGetAllocationOperatorReference(arrExpr, out var arrAllocHandle) &&
                    context.GetSymbol(arrAllocHandle) is { } arrAllocSym)
                {
                    CheckCallableUnsafeOnly(arrAllocSym, arrExpr.GetSpan() ?? default, isAssignmentLhs: false, isOperator: true);
                }
                if (arrExpr.AllocationArguments is { } arrAllocArgs)
                {
                    foreach (var a in arrAllocArgs)
                        CheckExpression(a, isAssignmentLhs: false);
                }
                foreach (var dim in arrExpr.Sizes)
                    CheckExpression(dim, isAssignmentLhs: false);
                if (arrExpr.Initializer is { } arrInit)
                {
                    foreach (var elem in arrInit.Expressions)
                        CheckExpression(elem, isAssignmentLhs: false);
                }
                if (arrExpr.WithClause is { } arrWithClause)
                {
                    foreach (var entry in arrWithClause.Initializer.Expressions)
                        CheckExpression(entry is AssignmentExpression a ? a.RhsExpression : entry, isAssignmentLhs: false);
                }
                break;

            case CollectionExpression colExpr:
                foreach (var item in colExpr.Expressions)
                    CheckExpression(item, isAssignmentLhs: false);
                break;

            case ObjectInitializerExpression objInit:
                if (context.ResolvedTree.TryGetAllocationOperatorReference(objInit, out var initAllocHandle) &&
                    context.GetSymbol(initAllocHandle) is { } initAllocSym)
                {
                    CheckCallableUnsafeOnly(initAllocSym, objInit.GetSpan() ?? default, isAssignmentLhs: false, isOperator: true);
                }
                if (objInit.AllocationArguments is { } initAllocArgs)
                {
                    foreach (var a in initAllocArgs)
                        CheckExpression(a, isAssignmentLhs: false);
                }
                foreach (var entry in objInit.Initializer.Expressions)
                {
                    if (entry is AssignmentExpression entryAssign && entryAssign.EqualsOperator.Kind == TokenKind.Equals)
                        CheckExpression(entryAssign.RhsExpression, isAssignmentLhs: false);
                    else
                        CheckExpression(entry, isAssignmentLhs: false);
                }
                break;

            case ConstructorCallExpression ctorCall:
                if (context.ResolvedTree.TryGetAllocationOperatorReference(ctorCall, out var ctorAllocHandle) &&
                    context.GetSymbol(ctorAllocHandle) is { } ctorAllocSym)
                {
                    CheckCallableUnsafeOnly(ctorAllocSym, ctorCall.GetSpan() ?? default, isAssignmentLhs: false, isOperator: true);
                }
                if (context.ResolvedTree.TryGetReference(ctorCall, out var ctorHandle) &&
                    context.GetSymbol(ctorHandle) is { } ctorSym)
                {
                    CheckCallableUnsafeOnly(ctorSym, ctorCall.GetSpan() ?? default, isAssignmentLhs: false, isOperator: false);
                }
                if (ctorCall.AllocationArguments is { } ctorAllocArgs)
                {
                    foreach (var a in ctorAllocArgs)
                        CheckExpression(a, isAssignmentLhs: false);
                }
                foreach (var arg in ctorCall.Arguments)
                    CheckExpression(arg, isAssignmentLhs: false);
                if (ctorCall.WithClause is { } withClause)
                {
                    foreach (var entry in withClause.Initializer.Expressions)
                        CheckExpression(entry is AssignmentExpression a ? a.RhsExpression : entry, isAssignmentLhs: false);
                }
                break;

            case VariantCreationExpression variantExpr:
                CheckExpression(variantExpr.Target, isAssignmentLhs: false);
                foreach (var entry in variantExpr.Initializer.Expressions)
                    CheckExpression(entry is AssignmentExpression a ? a.RhsExpression : entry, isAssignmentLhs: false);
                break;

            case MultiTermExpression multiTerm:
                foreach (var term in multiTerm.Terms)
                    CheckExpression(term, isAssignmentLhs: false);
                break;

            case NamedArgumentExpression namedArg:
                CheckExpression(namedArg.Value, isAssignmentLhs);
                break;

            case NameofExpression:
            case DefaultExpression:
            case TypeExpression:
            case TypeAsExpression:
                break;
        }
    }

    /// <summary>
    /// Checks type arguments and nested type syntax nodes for <c>unsafeonly</c> trait conformance implementations when outside an <c>unsafe</c> context.
    /// </summary>
    private void CheckTypeSyntaxConformances(IEnumerable<TypeSyntax> typeSyntaxes)
    {
        if (unsafeDepth > 0)
            return;

        foreach (var ts in typeSyntaxes)
        {
            CheckConformanceAtNode(ts);
            switch (ts)
            {
                case GenericType genericType:
                    CheckTypeSyntaxConformances(genericType.GenericArguments);
                    break;
                case ScopeQualifiedType scopeQual:
                    CheckTypeSyntaxConformances([scopeQual.MemberType]);
                    break;
                case QualifiedType qualType:
                    CheckTypeSyntaxConformances([qualType.Left, qualType.Right]);
                    break;
                case GroupedType grouped:
                    CheckTypeSyntaxConformances([grouped.InnerType]);
                    break;
                case ModifiedType modified:
                    CheckTypeSyntaxConformances([modified.Type]);
                    break;
                case PrefixModifiedType prefixMod:
                    CheckTypeSyntaxConformances([prefixMod.Type]);
                    break;
            }
        }
    }

    /// <summary>
    /// Reports a diagnostic if a conformance attached to <paramref name="node"/> uses an <c>unsafeonly</c> implementation outside an <c>unsafe</c> context.
    /// </summary>
    private void CheckConformanceAtNode(SyntaxNode node)
    {
        if (unsafeDepth > 0)
            return;

        if (!context.ResolvedTree.TryGetConformance(node, out var conformance) || conformance is null)
            return;

        foreach (var implHandle in conformance.MethodMap.Values)
        {
            if (context.GetSymbol(implHandle) is FunctionSymbol implMethod &&
                implMethod.Flags.HasFlag(FunctionFlags.UnsafeOnly))
            {
                var span = node.GetSpan() ?? default;
                if (!reportedSites.Add((span.Start, span.Length, implHandle)))
                    return;

                context.Diagnostics.ReportUnsafeOnlyRequiresUnsafeContext(
                    span,
                    "trait conformance member",
                    implMethod.Name.Text,
                    node.GetSource() ?? currentSource,
                    implMethod.Syntax?.Signature.Identifier.GetSpan(),
                    implMethod.Syntax?.GetSource());
                return;
            }
        }
    }

    /// <summary>
    /// Checks whether <paramref name="target"/> (function, method, or accessed property) is <c>unsafeonly</c> and reports a diagnostic if called outside an <c>unsafe</c> context.
    /// </summary>
    private void CheckCallableUnsafeOnly(Symbol target, TextSpan span, bool isAssignmentLhs, bool isOperator)
    {
        if (unsafeDepth > 0)
            return;

        switch (target)
        {
            case FunctionSymbol fn when fn.Flags.HasFlag(FunctionFlags.UnsafeOnly):
                ReportUnsafeOnlySite(target, fn.Name.Text, span, isOperator ? "operator" : "function", fn.Syntax?.Signature.Identifier.GetSpan(), fn.Syntax?.GetSource());
                break;

            case FunctionSymbol method when method.Flags.HasFlag(FunctionFlags.UnsafeOnly):
                ReportUnsafeOnlySite(target, method.Name.Text, span, isOperator ? "operator" : "method", method.Syntax?.Signature.Identifier.GetSpan(), method.Syntax?.GetSource());
                break;

            case PropertySymbol prop:
            {
                var accFlags = isAssignmentLhs ? prop.SetterFlags : prop.GetterFlags;
                if (prop.Flags.HasFlag(FunctionFlags.UnsafeOnly) || accFlags.HasFlag(FunctionFlags.UnsafeOnly))
                {
                    string accName = isAssignmentLhs ? $"{prop.Name.Text}.set" : $"{prop.Name.Text}.get";
                    ReportUnsafeOnlySite(target, accName, span, "property accessor", prop.Syntax?.Identifier.GetSpan(), prop.Syntax?.GetSource());
                }
                break;
            }
        }
    }

    /// <summary>
    /// Deduplicates and reports an <c>unsafeonly</c>-outside-unsafe-context diagnostic for <paramref name="target"/>.
    /// </summary>
    private void ReportUnsafeOnlySite(
        Symbol target,
        string displayName,
        TextSpan span,
        string kind,
        TextSpan? declSpan,
        SourceText? declSource)
    {
        var handle = ResolutionContext.FindHandleInScope(target);
        if (!reportedSites.Add((span.Start, span.Length, handle)))
            return;

        context.Diagnostics.ReportUnsafeOnlyRequiresUnsafeContext(
            span,
            kind,
            displayName,
            currentSource,
            declSpan,
            declSource);
    }
}
