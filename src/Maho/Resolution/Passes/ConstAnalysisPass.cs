using System.Collections.Generic;
using System.Linq;
using Maho.Resolution.Ownership;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Passes;

/// <summary>
/// Validates compile-time <c>const</c> boundaries according to the approved Const System rules:
/// <list type="bullet">
/// <item><description><c>const</c> types (<c>TypeFlags.Const</c>) are strictly compile-time only and cannot appear in runtime variables, non-<c>const</c> instance fields, runtime callable signatures, runtime expressions, or runtime <c>Function&lt;&gt;</c> references.</description></item>
/// <item><description><c>const</c> fields on types are automatically static/type-bound and require an initializer.</description></item>
/// <item><description><c>const func</c> accepts ordinary runtime parameters alongside optional <c>&lt;N : int&gt;</c>/<c>&lt;V : const T&gt;</c> generics; runtime-typed <c>const func</c>s can be called from runtime code, while inside <c>const func</c> / <c>const { ... }</c> non-<c>const</c> calls, <c>extern</c>, <c>unsafe</c>, mutable globals, and non-<c>const</c> destructors are disallowed.</description></item>
/// <item><description>Inside <c>const { ... }</c>, capturing runtime locals, normal parameters, or <c>this</c> is forbidden; only <c>const</c>/generic compile-time values and block-local variables are allowed.</description></item>
/// </list>
/// </summary>
internal sealed class ConstAnalysisPass : ResolutionPass
{
    private ResolutionContext context = null!;
    private OwnershipTypeClassifier ownership = null!;
    private SourceText? currentSource;
    private FunctionSymbol? currentFunction;
    private MethodSymbol? currentMethod;
    private int constContextDepth;
    private int constOnlyDepth;
    private readonly List<Scope> activeConstBlockScopes = [];
    private readonly HashSet<(int Start, int Length)> reportedSpans = [];
    private readonly HashSet<SyntaxNode> invalidConstNodes = [];
    private readonly Stack<SyntaxNode> activeConstRootStack = new();

    /// <summary>
    /// Incrementally validates <c>const</c> boundaries and folds compile-time subexpressions inside a single callable body.
    /// </summary>
    internal void CheckSingleBody(ResolutionContext ctx, Symbol callable, FunctionBlockBody body)
    {
        context = ctx;
        ownership = new OwnershipTypeClassifier(ctx);
        constContextDepth = 0;
        constOnlyDepth = 0;
        activeConstBlockScopes.Clear();
        reportedSpans.Clear();
        invalidConstNodes.Clear();
        activeConstRootStack.Clear();
        currentSource = body.GetSource();
        currentFunction = callable as FunctionSymbol;
        currentMethod = callable as MethodSymbol;
        CheckFunctionBody(body);
        currentFunction = null;
        currentMethod = null;
    }

    /// <summary>
    /// Executes the merged pre-CFG compile-time <c>const</c> phase:
    /// (1) boundary validation, (2) constant folding &amp; <c>MahoConstEvaluator</c> evaluation
    /// (skipping expressions/bodies with boundary errors), and (3) post-fold reusable type validation.
    /// </summary>
    /// <param name="context">The active semantic resolution context.</param>
    public override void Resolve(ResolutionContext context)
    {
        this.context = context;
        ownership = new OwnershipTypeClassifier(context);
        constContextDepth = 0;
        constOnlyDepth = 0;
        activeConstBlockScopes.Clear();
        reportedSpans.Clear();
        invalidConstNodes.Clear();
        activeConstRootStack.Clear();

        ValidateTypeFieldSignatures();
        ValidateGlobalSignatures();
        ValidateCallableSignatures();
        ValidateAttributeSignatures();

        foreach (var tree in context.SyntaxTrees)
        {
            if (tree.Root is CompilationUnit unit && unit.EnablesTopLevelStatements)
            {
                currentSource = tree.SourceText;
                constContextDepth = 0;
                CheckTopLevelStatements(unit.Members);
            }
        }

        foreach (var constant in context.ConstantSymbols)
        {
            if (constant.Syntax is { } syntax)
            {
                currentSource = syntax.GetSource();
                constContextDepth = 1;
                constOnlyDepth = 1;
                activeConstRootStack.Push(syntax.Value);
                try { CheckExpression(syntax.Value); }
                finally
                {
                    activeConstRootStack.Pop();
                    constOnlyDepth = 0;
                    constContextDepth = 0;
                }
            }
        }

        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Syntax is { } syntax)
            {
                currentSource = syntax.GetSource();
                bool isConst = global.Flags.HasFlag(VariableFlags.Const);
                constContextDepth = isConst ? 1 : 0;
                constOnlyDepth = isConst ? 1 : 0;
                if (syntax.Declarator.Initializer?.Initializer is { } initExpr)
                {
                    activeConstRootStack.Push(initExpr);
                    try { CheckExpression(initExpr); }
                    finally { activeConstRootStack.Pop(); }
                }
                constOnlyDepth = 0;
                constContextDepth = 0;
            }
        }

        foreach (var field in context.FieldSymbols)
        {
            if (field.Syntax is { } syntax)
            {
                currentSource = syntax.GetSource();
                bool isConstField = field.Flags.HasFlag(VariableFlags.Const);
                bool isConstContext = IsConstType(field.Parent) || isConstField;
                constContextDepth = isConstContext ? 1 : 0;
                constOnlyDepth = isConstContext ? 1 : 0;
                if (syntax.Declarator.Initializer?.Initializer is { } initExpr)
                {
                    activeConstRootStack.Push(initExpr);
                    try { CheckExpression(initExpr); }
                    finally { activeConstRootStack.Pop(); }
                }
                constOnlyDepth = 0;
                constContextDepth = 0;
            }
        }

        foreach (var fn in context.FunctionSymbols)
        {
            if (context.IsPhase1Staging &&
                !fn.Flags.HasFlag(FunctionFlags.Const) &&
                !fn.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                !fn.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                fn.IntrinsicConstSignature is null)
                continue;

            if (fn.Syntax is { Body: { } body } syntax && body is not FunctionEmptyBody)
            {
                currentSource = syntax.GetSource();
                currentFunction = fn;
                currentMethod = null;
                constContextDepth = fn.Flags.HasFlag(FunctionFlags.Const) ? 1 : 0;
                constOnlyDepth = fn.Flags.HasFlag(FunctionFlags.ConstOnly) ? 1 : 0;
                activeConstRootStack.Push(body);
                try { CheckFunctionBody(body); }
                finally
                {
                    activeConstRootStack.Pop();
                    constOnlyDepth = 0;
                    constContextDepth = 0;
                    currentFunction = null;
                }
            }
        }

        foreach (var procMacro in context.ProcMacroSymbols)
        {
            if (procMacro.Syntax.Body is { } body && body is not FunctionEmptyBody)
            {
                currentSource = procMacro.Syntax.GetSource();
                currentFunction = null;
                currentMethod = null;
                constContextDepth = 1;
                constOnlyDepth = 1;
                activeConstRootStack.Push(body);
                try { CheckFunctionBody(body); }
                finally
                {
                    activeConstRootStack.Pop();
                    constOnlyDepth = 0;
                    constContextDepth = 0;
                }
            }
        }

        foreach (var method in context.MethodSymbols)
        {
            if (context.IsPhase1Staging &&
                !method.Flags.HasFlag(FunctionFlags.Const) &&
                !method.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                !method.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                method.IntrinsicConstSignature is null &&
                !IsConstType(method.Parent))
                continue;

            if (method.Syntax is { Body: { } body } syntax && body is not FunctionEmptyBody)
            {
                currentSource = syntax.GetSource();
                currentFunction = null;
                currentMethod = method;
                constContextDepth = method.Flags.HasFlag(FunctionFlags.Const) ? 1 : 0;
                constOnlyDepth = method.Flags.HasFlag(FunctionFlags.ConstOnly) ? 1 : 0;
                activeConstRootStack.Push(body);
                try { CheckFunctionBody(body); }
                finally
                {
                    activeConstRootStack.Pop();
                    constOnlyDepth = 0;
                    constContextDepth = 0;
                    currentMethod = null;
                }
            }
        }

        foreach (var prop in context.PropertySymbols)
        {
            if (context.IsPhase1Staging &&
                !prop.Flags.HasFlag(FunctionFlags.Const) &&
                !prop.Flags.HasFlag(FunctionFlags.ConstOnly) &&
                !prop.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                prop.IntrinsicConstSignature is null &&
                !IsConstType(prop.Parent))
                continue;

            if (prop.Syntax is { } syntax)
            {
                currentSource = syntax.GetSource();
                currentFunction = null;
                currentMethod = null;
                bool isConstOwner = prop.Flags.HasFlag(FunctionFlags.Const) || IsConstType(prop.Parent);
                foreach (var acc in syntax.Body.Accessors)
                {
                    if (acc.Body is { } body && body is not FunctionEmptyBody)
                    {
                        var accFlags = acc.Modifiers.Count > 0 ? prop.Flags : (acc.Kind == PropertyAccessorKind.Get ? prop.GetterFlags : prop.SetterFlags);
                        constContextDepth = (isConstOwner || accFlags.HasFlag(FunctionFlags.Const)) ? 1 : 0;
                        constOnlyDepth = (IsConstType(prop.Parent) || accFlags.HasFlag(FunctionFlags.ConstOnly)) ? 1 : 0;
                        activeConstRootStack.Push(body);
                        try { CheckFunctionBody(body); }
                        finally
                        {
                            activeConstRootStack.Pop();
                            constOnlyDepth = 0;
                            constContextDepth = 0;
                        }
                    }
                }
            }
        }

        // Step 2: Fold valid constant declarations, initializers, and expressions before CFG analysis.
        ConstantFoldingPass.FoldAll(context, invalidConstNodes);

        // Step 3: Validate reusable const declaration types (now including inferred `const X = ...;` constants).
        ValidateReusableConstDeclarations();
    }

    /// <summary>Validates reusable <c>const</c> declaration, global, and field types after type inference completes.</summary>
    private void ValidateReusableConstDeclarations()
    {
        foreach (var constant in context.ConstantSymbols)
        {
            if (constant.Syntax is { } syntax)
            {
                currentSource = syntax.GetSource();
                ValidateReusableConstType(constant.Type, constant.Name.Text, syntax.Value.GetSpan() ?? syntax.Identifier.GetSpan() ?? default, currentSource);
            }
        }

        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Syntax is { } syntax && global.Flags.HasFlag(VariableFlags.Const))
            {
                currentSource = syntax.GetSource();
                ValidateReusableConstType(global.Type, global.Name.Text, syntax.Declarator.Identifier.GetSpan() ?? default, currentSource);
            }
        }

        foreach (var field in context.FieldSymbols)
        {
            if (field.Syntax is { } syntax && field.Flags.HasFlag(VariableFlags.Const))
            {
                currentSource = syntax.GetSource();
                ValidateReusableConstType(field.Type, field.Name.Text, syntax.Declarator.Identifier.GetSpan() ?? default, currentSource);
            }
        }
    }

    /// <summary>
    /// Validates that <c>const</c> fields have initializers and non-<c>const</c> instance fields do not use compile-time-only types.
    /// </summary>
    private void ValidateTypeFieldSignatures()
    {
        foreach (var field in context.FieldSymbols)
        {
            if (field.Flags.HasFlag(VariableFlags.Const) && field.Syntax?.Declarator.Initializer is null)
            {
                ReportConstError(
                    field.Syntax?.Declarator.Identifier.GetSpan() ?? default,
                    $"const field '{field.Name.Text}' must have a compile-time constant initializer",
                    field.Syntax?.GetSource());
            }

            if (IsConstType(field.Parent))
                continue;

            if (!field.Flags.HasFlag(VariableFlags.Static) && field.Type.IsLiteral)
            {
                ReportConstError(
                    field.Syntax?.Type?.GetSpan() ?? field.Syntax?.Declarator.Identifier.GetSpan() ?? default,
                    $"compile-time literal type cannot be used in non-const struct field '{field.Name.Text}'; omit the type ('const {field.Name.Text} = ...;') or declare inside a 'const' type",
                    field.Syntax?.GetSource());
                continue;
            }

            if (field.Flags.HasFlag(VariableFlags.Const))
                continue;

            if (TryFindConstType(field.Type, out var constName))
            {
                ReportConstError(
                    field.Syntax?.Type?.GetSpan() ?? field.Syntax?.Declarator.Identifier.GetSpan() ?? default,
                    $"compile-time 'const' type '{constName}' cannot be used in non-const instance field '{field.Name.Text}'; mark the field 'const' to make it type-bound",
                    field.Syntax?.GetSource());
            }
        }
    }

    /// <summary>Validates that non-<c>const</c> globals do not have compile-time-only <c>const</c> types.</summary>
    private void ValidateGlobalSignatures()
    {
        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Flags.HasFlag(VariableFlags.Const))
                continue;

            if (TryFindConstType(global.Type, out var constName))
            {
                ReportConstError(
                    global.Syntax?.Type?.GetSpan() ?? global.Syntax?.Declarator.Identifier.GetSpan() ?? default,
                    $"compile-time 'const' type '{constName}' cannot be used for non-const global '{global.Name.Text}'",
                    global.Syntax?.GetSource());
            }
        }
    }

    /// <summary>
    /// Validates parameter, return, and property types across functions, methods, procedural macros, and properties.
    /// </summary>
    private void ValidateCallableSignatures()
    {
        foreach (var fn in context.FunctionSymbols)
        {
            ValidateCallableSignatureTypes(
                fn.Parameters,
                fn.ReturnType,
                isConstCallable: fn.Flags.HasFlag(FunctionFlags.Const),
                callableKind: "function",
                callableName: fn.Name.Text,
                signature: fn.Syntax?.Signature);
        }

        foreach (var method in context.MethodSymbols)
        {
            if (IsConstType(method.Parent) && !method.Flags.HasFlag(FunctionFlags.ConstOnly))
            {
                ReportConstError(
                    method.Syntax?.Signature.Identifier.GetSpan() ?? default,
                    $"method '{method.Name.Text}' declared in a compile-time 'const' type must be marked 'constonly'",
                    method.Syntax?.GetSource());
            }

            bool isConst = method.Flags.HasFlag(FunctionFlags.Const) || IsConstType(method.Parent);
            ValidateCallableSignatureTypes(
                method.Parameters,
                method.ReturnType,
                isConstCallable: isConst,
                callableKind: "method",
                callableName: method.Name.Text,
                signature: method.Syntax?.Signature);
        }

        foreach (var procMacro in context.ProcMacroSymbols)
        {
            ValidateCallableSignatureTypes(
                procMacro.Parameters,
                procMacro.ReturnType,
                isConstCallable: true,
                callableKind: "procedural macro",
                callableName: procMacro.Name.Text,
                signature: null,
                fallbackSpan: procMacro.Syntax.Name.Span,
                fallbackSource: procMacro.Syntax.GetSource());
        }

        foreach (var property in context.PropertySymbols)
        {
            bool isConst = property.Flags.HasFlag(FunctionFlags.Const) || IsConstType(property.Parent);
            if (!isConst && TryFindConstType(property.Type, out var constName))
            {
                ReportConstError(
                    property.Syntax?.Type.GetSpan() ?? property.Syntax?.Identifier.GetSpan() ?? default,
                    $"compile-time 'const' type '{constName}' cannot be used for non-const property '{property.Name.Text}'",
                    property.Syntax?.GetSource());
            }
        }
    }

    /// <summary>
    /// Validates that parameters and return types of a callable obey <c>const</c> / <c>constonly</c> rules.
    /// </summary>
    private void ValidateCallableSignatureTypes(
        IReadOnlyList<SymbolHandle> parameters,
        TypeRef returnType,
        bool isConstCallable,
        string callableKind,
        string callableName,
        FunctionSignature? signature,
        TextSpan fallbackSpan = default,
        SourceText? fallbackSource = null)
    {
        for (int i = 0; i < parameters.Count; i++)
        {
            if (context.GetParameterSymbol(parameters[i]) is { } p)
            {
                bool hasConstModifier = p.Syntax?.Declarator.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly) == true;
                if (hasConstModifier || p.Type.IsLiteral)
                {
                    ReportConstError(
                        p.Syntax?.Declarator.Type?.GetSpan() ?? p.Syntax?.Declarator.Identifier.GetSpan() ?? signature?.Identifier.GetSpan() ?? fallbackSpan,
                        $"'const' is not permitted on parameter '{p.Name.Text}' of {callableKind} '{callableName}'; use generic constant parameters such as '<N : int>' or '<V : const T>' instead",
                        signature?.GetSource() ?? fallbackSource);
                    continue;
                }

                if (!isConstCallable && TryFindConstType(p.Type, out var pConst))
                {
                    ReportConstError(
                        p.Syntax?.Declarator.Type?.GetSpan() ?? p.Syntax?.Declarator.Identifier.GetSpan() ?? signature?.Identifier.GetSpan() ?? fallbackSpan,
                        $"compile-time 'const' type '{pConst}' cannot be used as parameter '{p.Name.Text}' in non-const {callableKind} '{callableName}'",
                        signature?.GetSource() ?? fallbackSource);
                }
            }
        }

        if (isConstCallable)
            return;

        if (returnType.IsLiteral)
        {
            ReportConstError(
                signature?.ReturnType?.GetSpan() ?? signature?.Identifier.GetSpan() ?? fallbackSpan,
                $"compile-time literal return type requires 'const func' on {callableKind} '{callableName}'",
                signature?.GetSource() ?? fallbackSource);
            return;
        }

        if (TryFindConstType(returnType, out var retConst))
        {
            ReportConstError(
                signature?.ReturnType?.GetSpan() ?? signature?.Identifier.GetSpan() ?? fallbackSpan,
                $"compile-time 'const' type '{retConst}' cannot be used as return type of non-const {callableKind} '{callableName}'",
                signature?.GetSource() ?? fallbackSource);
        }
    }

    /// <summary>Validates that non-<c>const</c> attributes do not accept compile-time <c>const</c> parameter types.</summary>
    private void ValidateAttributeSignatures()
    {
        foreach (var attr in context.AttributeSymbols)
        {
            if (attr.Flags.HasFlag(AttributeFlags.Const))
                continue;

            foreach (var pH in attr.Parameters)
            {
                if (context.GetParameterSymbol(pH) is { } p && TryFindConstType(p.Type, out var constName))
                {
                    ReportConstError(
                        p.Syntax?.Declarator.Type?.GetSpan() ?? attr.Syntax?.Name.GetSpan() ?? default,
                        $"compile-time 'const' type '{constName}' requires 'const attribute'",
                        attr.Syntax?.GetSource());
                }
            }
        }
    }

    /// <summary>Walks top-level statements and nested namespaces to enforce runtime <c>const</c> boundaries.</summary>
    private void CheckTopLevelStatements(IReadOnlyList<TopLevel> members)
    {
        foreach (var m in members)
        {
            switch (m)
            {
                case TopLevelBlockDeclaration block:
                    CheckTopLevelStatements(block.Members);
                    break;
                case NamespaceDeclaration ns when ns.Body is NamespaceBlockBody nsBody:
                    CheckTopLevelStatements(nsBody.Members);
                    break;
                case TopLevelExpressionStatement es:
                    CheckExpression(es.Expression);
                    break;
                case TopLevelReturnStatement rs when rs.Statement.Expression is not null:
                    CheckExpression(rs.Statement.Expression);
                    break;
                case TopLevelThrowStatement ts when ts.Statement.Expression is not null:
                    CheckExpression(ts.Statement.Expression);
                    break;
            }
        }
    }

    /// <summary>Validates <c>const</c> constraints inside a function, method, or accessor body.</summary>
    private void CheckFunctionBody(FunctionBody body)
    {
        switch (body)
        {
            case FunctionBlockBody block:
                CheckLocals(block.Locals);
                break;
            case FunctionLambdaBody lambda:
                CheckLocal(lambda.Statement);
                break;
        }
    }

    /// <summary>Validates <c>const</c> constraints for each local statement in a block.</summary>
    private void CheckLocals(IReadOnlyList<Local> locals)
    {
        foreach (var local in locals)
            CheckLocal(local);
    }

    /// <summary>
    /// Validates variable declarations, local constants, and expression/control-flow statements against the active <c>const</c> depth.
    /// </summary>
    private void CheckLocal(Local local)
    {
        switch (local)
        {
            case LocalConditionalDirectiveStatement condStmt:
                foreach (var br in condStmt.Branches)
                    CheckLocals(br.Statements);
                break;
            case LocalVariableDeclarationStatement vs:
            {
                bool isConstVar = vs.Declaration.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Const);
                TypeRef varType = default;
                bool hasExplicitVarType = vs.Declaration.Type is not null && context.ResolvedTree.TryGetResolvedType(vs.Declaration.Type, out varType);
                if (constContextDepth == 0 && !isConstVar && hasExplicitVarType && TryFindConstType(varType, out var constName))
                {
                    ReportConstError(
                        vs.Declaration.Type?.GetSpan() ?? vs.Declaration.Declarator.Identifier.GetSpan() ?? default,
                        $"compile-time 'const' type '{constName}' cannot be stored in runtime variable '{vs.Declaration.Declarator.Identifier}'",
                        vs.GetSource() ?? currentSource);
                }
                else if (constContextDepth == 0 && !isConstVar &&
                         vs.Declaration.Declarator.Initializer?.Initializer is { } initForType &&
                         context.GetExpressionType(initForType) is { } initType &&
                         TryFindConstType(initType, out var initConstName))
                {
                    ReportConstError(
                        vs.Declaration.Declarator.Identifier.GetSpan() ?? initForType.GetSpan() ?? default,
                        $"compile-time 'const' type '{initConstName}' cannot be stored in runtime variable '{vs.Declaration.Declarator.Identifier}'",
                        vs.GetSource() ?? currentSource);
                }

                if (constContextDepth > 0 && hasExplicitVarType && HasNonConstDestructor(varType, out var dtorTypeName))
                {
                    ReportConstError(
                        vs.Declaration.Type?.GetSpan() ?? vs.Declaration.Declarator.Identifier.GetSpan() ?? default,
                        $"type '{dtorTypeName}' has a non-const Destructor and cannot be used inside a 'const' context",
                        vs.GetSource() ?? currentSource);
                }

                if (vs.Declaration.Declarator.Initializer?.Initializer is { } init)
                {
                    if (isConstVar) { constContextDepth++; constOnlyDepth++; }
                    try { CheckExpression(init); }
                    finally { if (isConstVar) { constOnlyDepth--; constContextDepth--; } }
                }
                break;
            }
            case LocalConstantDeclaration cs:
            {
                if (context.GetExpressionType(cs.Declaration.Value) is { } constValType)
                    ValidateReusableConstType(constValType, cs.Declaration.Identifier.ToString() ?? "", cs.Declaration.Identifier.GetSpan() ?? default, cs.GetSource() ?? currentSource);

                constContextDepth++;
                constOnlyDepth++;
                try { CheckExpression(cs.Declaration.Value); }
                finally { constOnlyDepth--; constContextDepth--; }
                break;
            }
            case LocalExpressionStatement es:
                CheckExpression(es.Expression);
                break;
            case LocalReturnStatement rs when rs.Statement.Expression is not null:
                CheckExpression(rs.Statement.Expression);
                break;
            case LocalYieldStatement ys when ys.Expression is not null:
                CheckExpression(ys.Expression);
                break;
            case LocalThrowStatement ts when ts.Statement.Expression is not null:
                CheckExpression(ts.Statement.Expression);
                break;
        }
    }

    /// <summary>
    /// Recursively validates an expression for <c>const</c> boundary violations, disallowed captures,
    /// <c>unsafe</c> blocks, and non-<c>const</c> calls or destructors.
    /// </summary>
    /// <param name="expr">The expression to inspect.</param>
    /// <param name="isCalleePosition">Whether <paramref name="expr"/> appears directly as a call target.</param>
    private void CheckExpression(Expression? expr, bool isCalleePosition = false)
    {
        if (expr is null)
            return;

        if (constContextDepth == 0 &&
            expr is NamedExpression or CallExpression or ConstructorCallExpression or ObjectInitializerExpression or VariantCreationExpression or DefaultExpression &&
            context.GetExpressionType(expr) is { } exprType &&
            TryFindConstType(exprType, out var exprConstName))
        {
            ReportConstError(
                expr.GetSpan() ?? default,
                $"compile-time 'const' type '{exprConstName}' can only be constructed or used inside a 'const' context",
                expr.GetSource() ?? currentSource);
        }

        if (constContextDepth > 0 && expr is not ConstExpression &&
            expr is ConstructorCallExpression or ObjectInitializerExpression or VariantCreationExpression or ObjectCreationExpression or DefaultExpression &&
            context.GetExpressionType(expr) is { } constructedType &&
            HasNonConstDestructor(constructedType, out var nonConstDtorName))
        {
            ReportConstError(
                expr.GetSpan() ?? default,
                $"type '{nonConstDtorName}' has a non-const Destructor and cannot be constructed inside a 'const' context",
                expr.GetSource() ?? currentSource);
        }

        switch (expr)
        {
            case ConstExpression constExpr:
            {
                if (context.GetExpressionType(constExpr) is { } ceType &&
                    HasNonConstDestructor(ceType, out var ceDtorName))
                {
                    ReportConstError(
                        constExpr.GetSpan() ?? default,
                        $"type '{ceDtorName}' has a non-const Destructor and cannot be returned from a 'const' block",
                        constExpr.GetSource() ?? currentSource);
                }

                constContextDepth++;
                constOnlyDepth++;
                activeConstRootStack.Push(constExpr);
                Scope? blockScope = null;
                if (context.ResolveSyntaxScope(constExpr.Body) is { } registeredScope)
                {
                    blockScope = registeredScope;
                    activeConstBlockScopes.Add(blockScope);
                }
                try
                {
                    CheckLocals(constExpr.Body.Locals);
                    if (constExpr.Body.FinalExpression is not null)
                        CheckExpression(constExpr.Body.FinalExpression);
                }
                finally
                {
                    activeConstRootStack.Pop();
                    if (blockScope is not null)
                        activeConstBlockScopes.RemoveAt(activeConstBlockScopes.Count - 1);
                    constOnlyDepth--;
                    constContextDepth--;
                }
                break;
            }

            case BlockExpression block:
                if (constContextDepth > 0 && block.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Unsafe))
                {
                    ReportConstError(
                        block.Modifiers.First(m => m.MatchingKind is MatchingKeywordKind.Unsafe).Span,
                        "'unsafe' blocks are not allowed inside a 'const' context",
                        block.GetSource() ?? currentSource);
                }
                CheckLocals(block.Locals);
                if (block.FinalExpression is not null)
                    CheckExpression(block.FinalExpression);
                break;

            case NamedExpression named:
                ValidateNamedReference(named, isCalleePosition);
                break;

            case ParenthesizedExpression paren:
                CheckExpression(paren.Expression, isCalleePosition);
                break;

            case UnaryExpression unary:
                if (context.ResolvedTree.TryGetReference(unary, out var unaryOp))
                    CheckCallableConstness(unaryOp, unary.OperatorToken.Span, unary.GetSource() ?? currentSource, isOperator: true);
                CheckExpression(unary.Operand);
                break;

            case FromEndExpression fromEnd:
                CheckExpression(fromEnd.Operand);
                break;

            case RangeExpression range:
                if (range.Start is not null) CheckExpression(range.Start);
                if (range.End is not null) CheckExpression(range.End);
                if (range.Step is not null) CheckExpression(range.Step);
                break;

            case BinaryExpression bin:
                if (context.ResolvedTree.TryGetReference(bin, out var binOp))
                    CheckCallableConstness(binOp, bin.OperatorToken.Span, bin.GetSource() ?? currentSource, isOperator: true);
                CheckExpression(bin.LeftExpression);
                CheckExpression(bin.RightExpression);
                break;

            case AssignmentExpression assign:
                CheckExpression(assign.LhsExpression);
                CheckExpression(assign.RhsExpression);
                break;

            case MemberAccessExpression access:
                if (context.GetExpressionType(access.Expression) is { IsLiteral: true } litRecvType &&
                    KnownIntrinsics.TryGetBuiltInConstLiteralMethodReturn(litRecvType.AsLiteral!.LiteralKind, access.Identifier.AsSpan(), out _))
                {
                    if (!isCalleePosition)
                    {
                        ReportConstError(
                            access.Identifier.Span,
                            $"compile-time-only built-in literal method '{access.Identifier.Value}' cannot be referenced as a runtime value or 'Function<>'",
                            access.GetSource() ?? currentSource);
                    }
                }
                else if (context.ResolvedTree.TryGetReference(access, out var memSym))
                {
                    CheckCallableConstness(memSym, access.Identifier.Span, access.GetSource() ?? currentSource);
                    if (constContextDepth == 0 && !isCalleePosition)
                        CheckCompileTimeOnlyCallableValueRef(memSym, access.Identifier.Span, access.GetSource() ?? currentSource);
                }
                CheckExpression(access.Expression);
                break;

            case IndexExpression index:
                if (context.ResolvedTree.TryGetReference(index, out var idxSym))
                    CheckCallableConstness(idxSym, index.GetSpan() ?? default, index.GetSource() ?? currentSource);
                CheckExpression(index.Expression);
                foreach (var arg in index.Arguments)
                    CheckExpression(arg);
                break;

            case GenericIndexExpression genIndex:
                if (context.ResolvedTree.TryGetGenericIndexOperator(genIndex, out var genOpInfo))
                    CheckCallableConstness(ResolutionContext.GetHandle(genOpInfo.Method), genIndex.GetSpan() ?? default, genIndex.GetSource() ?? currentSource);
                CheckExpression(genIndex.Expression);
                break;

            case PackIndexExpression packIndex:
                CheckExpression(packIndex.Expression);
                CheckExpression(packIndex.IndexExpression);
                break;

            case CallExpression call:
                if (call.Callee is MemberAccessExpression callLitAccess &&
                    context.GetExpressionType(callLitAccess.Expression) is { IsLiteral: true } callLitRecv &&
                    KnownIntrinsics.TryGetBuiltInConstLiteralMethodReturn(callLitRecv.AsLiteral!.LiteralKind, callLitAccess.Identifier.AsSpan(), out _))
                {
                    var callSpan = call.Callee.GetSpan() ?? call.GetSpan() ?? default;
                    var callSource = call.GetSource() ?? currentSource;
                    if (constContextDepth == 0)
                    {
                        ReportConstError(
                            callSpan,
                            $"'constonly' built-in literal method '{callLitAccess.Identifier.Value}' cannot be called in runtime code",
                            callSource);
                    }
                    else if (constOnlyDepth == 0)
                    {
                        ReportConstError(
                            callSpan,
                            $"cannot call 'constonly' built-in literal method '{callLitAccess.Identifier.Value}' from a dual-mode 'const' function; wrap in 'const {{ ... }}' or mark enclosing callable 'constonly'",
                            callSource);
                    }
                }
                else if (context.ResolvedTree.TryGetReference(call, out var callSym))
                    CheckCallableConstness(callSym, call.Callee.GetSpan() ?? call.GetSpan() ?? default, call.GetSource() ?? currentSource);
                else if (call.Callee is NamedExpression && context.ResolvedTree.TryGetReference(call.Callee, out var calleeSym))
                    CheckCallableConstness(calleeSym, call.Callee.GetSpan() ?? call.GetSpan() ?? default, call.GetSource() ?? currentSource);
                CheckExpression(call.Callee, isCalleePosition: true);
                foreach (var arg in call.Arguments)
                    CheckExpression(arg);
                break;

            case ConstructorCallExpression ctorCall:
                if (context.ResolvedTree.TryGetReference(ctorCall, out var ctorSym))
                    CheckCallableConstness(ctorSym, ctorCall.GetSpan() ?? default, ctorCall.GetSource() ?? currentSource);
                if (ctorCall.AllocationArguments is not null)
                    foreach (var a in ctorCall.AllocationArguments) CheckExpression(a);
                foreach (var a in ctorCall.Arguments) CheckExpression(a);
                if (ctorCall.WithClause is not null)
                    foreach (var a in ctorCall.WithClause.Initializer.Expressions) CheckExpression(a);
                break;

            case ObjectInitializerExpression objInit:
                if (objInit.AllocationArguments is not null)
                    foreach (var a in objInit.AllocationArguments) CheckExpression(a);
                foreach (var a in objInit.Initializer.Expressions) CheckExpression(a);
                break;

            case VariantCreationExpression variantCreate:
                foreach (var a in variantCreate.Initializer.Expressions) CheckExpression(a);
                break;

            case ArrayCreationExpression arrCreate:
                if (arrCreate.AllocationArguments is not null)
                    foreach (var a in arrCreate.AllocationArguments) CheckExpression(a);
                foreach (var s in arrCreate.Sizes) CheckExpression(s);
                if (arrCreate.Initializer is not null)
                    foreach (var e in arrCreate.Initializer.Expressions) CheckExpression(e);
                if (arrCreate.WithClause is not null)
                    foreach (var e in arrCreate.WithClause.Initializer.Expressions) CheckExpression(e);
                break;

            case CollectionExpression collection:
                foreach (var item in collection.Expressions) CheckExpression(item);
                break;

            case TupleExpression tuple:
                foreach (var item in tuple.Arguments) CheckExpression(item);
                break;

            case IfExpression ifExpr:
                if (ifExpr.IsConst)
                {
                    constContextDepth++;
                    try
                    {
                        if (ifExpr.Declaration?.Declarator.Initializer?.Initializer is { } ifInit)
                            CheckExpression(ifInit);
                        CheckExpression(ifExpr.Condition);
                    }
                    finally
                    {
                        constContextDepth--;
                    }

                    bool hasDecision = context.ResolvedTree.TryGetConstIfBranchDecision(ifExpr, out bool constIfTaken);
                    if (!hasDecision)
                    {
                        var foldedCond = Passes.ConstantFoldingPass.Evaluate(ifExpr.Condition, context);
                        if (foldedCond.Kind == ConstantValueKind.Bool)
                        {
                            constIfTaken = foldedCond.AsBool;
                            context.ResolvedTree.SetConstIfBranchDecision(ifExpr, constIfTaken);
                            hasDecision = true;
                        }
                        else if (context.GetExpressionType(ifExpr.Condition) is { IsError: false, IsUnresolved: false })
                        {
                            ReportConstError(
                                ifExpr.Condition.GetSpan() ?? ifExpr.Keyword.Span,
                                "'const if' condition must evaluate to a compile-time constant 'Bool'",
                                ifExpr.GetSource() ?? currentSource);
                        }
                    }

                    if (hasDecision)
                    {
                        if (constIfTaken)
                            CheckExpression(ifExpr.ThenExpression);
                        else if (ifExpr.ElseExpression is not null)
                            CheckExpression(ifExpr.ElseExpression.Expression);
                        break;
                    }
                }
                else
                {
                    if (ifExpr.Declaration?.Declarator.Initializer?.Initializer is { } ifInit)
                        CheckExpression(ifInit);
                    CheckExpression(ifExpr.Condition);
                }

                CheckExpression(ifExpr.ThenExpression);
                if (ifExpr.ElseExpression is not null)
                    CheckExpression(ifExpr.ElseExpression.Expression);
                break;

            case WhileExpression whileExpr:
                if (whileExpr.Declaration?.Declarator.Initializer?.Initializer is { } wInit)
                    CheckExpression(wInit);
                CheckExpression(whileExpr.Condition);
                CheckExpression(whileExpr.Body);
                break;

            case ForExpression forExpr:
                if (forExpr.IsConst)
                {
                    constContextDepth++;
                    try
                    {
                        CheckExpression(forExpr.Collection);
                    }
                    finally
                    {
                        constContextDepth--;
                    }

                    var colVal = Passes.ConstantFoldingPass.Evaluate(forExpr.Collection, context);
                    if (colVal.Kind == ConstantValueKind.Aggregate && colVal.AsAggregate.Elements is { } elems)
                    {
                        context.ResolvedTree.SetConstForElements(forExpr, elems);
                    }
                    else if (context.GetExpressionType(forExpr.Collection) is { IsError: false, IsUnresolved: false } &&
                             colVal.Kind == ConstantValueKind.None)
                    {
                        ReportConstError(
                            forExpr.Collection.GetSpan() ?? forExpr.Keyword.Span,
                            "'const for' collection must evaluate to a compile-time constant sequence",
                            forExpr.GetSource() ?? currentSource);
                    }
                }
                else
                {
                    CheckExpression(forExpr.Collection);
                }
                CheckExpression(forExpr.Body);
                break;

            case MatchExpression matchExpr:
                CheckExpression(matchExpr.Expression);
                foreach (var arm in matchExpr.Arms)
                    CheckExpression(arm.Expression);
                break;

            case TryExpression tryExpr:
                CheckExpression(tryExpr.TryBlock);
                foreach (var c in tryExpr.CatchClauses)
                    CheckExpression(c.Block);
                if (tryExpr.FinallyClause is not null)
                    CheckExpression(tryExpr.FinallyClause.Block);
                break;

            case AsExpression asExpr:
                CheckExpression(asExpr.Expression);
                break;

            case IsExpression isExpr:
                CheckExpression(isExpr.Expression);
                break;

            case LambdaExpression lambda:
                CheckExpression(lambda.Body);
                break;
        }
    }

    /// <summary>
    /// Validates a named reference against compile-time-only callable value rules, non-<c>const</c> globals,
    /// and runtime captures inside <c>const</c> blocks.
    /// </summary>
    private void ValidateNamedReference(NamedExpression named, bool isCalleePosition)
    {
        if (context.ResolvedTree.TryGetReference(named, out var refHandle))
        {
            if (constOnlyDepth == 0 && !isCalleePosition)
                CheckCompileTimeOnlyCallableValueRef(refHandle, named.GetSpan() ?? default, named.GetSource() ?? currentSource);
        }

        if (!context.ResolvedTree.TryGetReference(named, out var handle))
        {
            if (activeConstBlockScopes.Count > 0 && named.Identifier.MatchingKind is MatchingKeywordKind.This)
            {
                ReportConstError(named.GetSpan() ?? default, "cannot capture runtime 'this' inside a 'const' block", named.GetSource() ?? currentSource);
            }
            return;
        }

        var sym = ResolveSymbol(handle);

        // Accessing non-const globals is forbidden anywhere in const context (const func or const { ... }).
        if (constContextDepth > 0 && sym is GlobalVariableSymbol globalSym && !globalSym.Flags.HasFlag(VariableFlags.Const))
        {
            ReportConstError(
                named.GetSpan() ?? default,
                $"cannot access non-const global '{globalSym.Name.Text}' inside a 'const' context",
                named.GetSource() ?? currentSource);
            return;
        }

        if (activeConstBlockScopes.Count == 0)
            return;

        if (named.Identifier.MatchingKind is MatchingKeywordKind.This)
        {
            ReportConstError(
                named.GetSpan() ?? default,
                "cannot capture runtime 'this' inside a 'const' block",
                named.GetSource() ?? currentSource);
            return;
        }

        if (sym is LocalVariableSymbol localVar)
        {
            if (!localVar.Flags.HasFlag(VariableFlags.Const) && !IsDeclaredInsideActiveConstBlock(localVar.EnclosingScope))
            {
                ReportConstError(
                    named.GetSpan() ?? default,
                    $"cannot capture runtime local variable '{localVar.Name.Text}' inside a 'const' block",
                    named.GetSource() ?? currentSource);
            }
        }
        else if (sym is ParameterSymbol paramSym)
        {
            if (!IsDeclaredInsideActiveConstBlock(paramSym.EnclosingScope))
            {
                ReportConstError(
                    named.GetSpan() ?? default,
                    $"cannot capture runtime parameter '{paramSym.Name.Text}' inside a 'const' block",
                    named.GetSource() ?? currentSource);
            }
        }
    }

    /// <summary>
    /// Reports an error when a compile-time-only callable or property is referenced as a runtime value
    /// outside an eligible <c>const</c> or <c>constonly</c> context.
    /// </summary>
    private void CheckCompileTimeOnlyCallableValueRef(SymbolHandle handle, TextSpan span, SourceText? source)
    {
        var sym = context.GetSymbol(handle);
        bool isConstOnly = sym switch
        {
            MethodSymbol m => m.Flags.HasFlag(FunctionFlags.ConstOnly) || m.IntrinsicConstSignature is not null,
            FunctionSymbol fn => fn.Flags.HasFlag(FunctionFlags.ConstOnly) || fn.IntrinsicConstSignature is not null,
            ProcMacroSymbol => true,
            _ => false
        };
        bool isCompileTimeOnly = isConstOnly || sym switch
        {
            MethodSymbol m => IsCompileTimeOnlyCallable(m.Parameters, m.ReturnType, m.Parent, m.Flags, m.IntrinsicConstSignature, m.Flags.HasFlag(FunctionFlags.Static)),
            FunctionSymbol fn => IsCompileTimeOnlyCallable(fn.Parameters, fn.ReturnType, null, fn.Flags, fn.IntrinsicConstSignature, isStatic: true),
            PropertySymbol p => TryFindConstType(p.Type, out _) || IsConstType(p.Parent),
            ProcMacroSymbol => true,
            _ => false
        };

        if (!isCompileTimeOnly)
            return;

        if (constContextDepth == 0 || isConstOnly)
        {
            ReportConstError(
                span,
                $"compile-time-only callable '{sym!.Name.Text}' cannot be referenced as a runtime value or 'Function<>'",
                source);
        }
    }

    /// <summary>
    /// Determines whether a callable signature is compile-time-only due to <c>constonly</c>,
    /// intrinsic const signatures, or use of <c>const</c> types in its receiver, parameters, or return type.
    /// </summary>
    private bool IsCompileTimeOnlyCallable(
        IReadOnlyList<SymbolHandle> parameters,
        TypeRef returnType,
        SymbolHandle? parent,
        FunctionFlags flags,
        string? intrinsicConstSig,
        bool isStatic)
    {
        if (flags.HasFlag(FunctionFlags.ConstOnly) || intrinsicConstSig is not null)
            return true;

        if ((!isStatic && IsConstType(parent)) || TryFindConstType(returnType, out _))
            return true;

        for (int i = 0; i < parameters.Count; i++)
        {
            if (context.GetParameterSymbol(parameters[i]) is { } p && TryFindConstType(p.Type, out _))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a symbol handle, looking up function- or method-scoped local variables directly when applicable.
    /// </summary>
    private Symbol? ResolveSymbol(SymbolHandle handle)
    {
        if (handle.Kind == SymbolKind.Variable)
        {
            if (currentFunction is not null && handle.ID.Value >= 0 && handle.ID.Value < currentFunction.LocalVariables.Count)
                return currentFunction.LocalVariables[handle.ID.Value];
            if (currentMethod is not null && handle.ID.Value >= 0 && handle.ID.Value < currentMethod.LocalVariables.Count)
                return currentMethod.LocalVariables[handle.ID.Value];
        }

        return context.GetSymbol(handle);
    }

    /// <summary>
    /// Checks whether invoking or accessing <paramref name="handle"/> is permitted at the current
    /// <c>const</c> / <c>constonly</c> nesting depth, reporting diagnostics on mismatches.
    /// </summary>
    private void CheckCallableConstness(SymbolHandle handle, TextSpan span, SourceText? source, bool isOperator = false)
    {
        var sym = context.GetSymbol(handle);
        if (sym is null)
            return;

        bool isConstCallable;
        bool isCompileTimeOnly = false;
        bool isConstOnlyCallable = false;
        string kind;
        string name = sym.Name.Text;

        switch (sym)
        {
            case PropertySymbol prop:
                isConstCallable = prop.Flags.HasFlag(FunctionFlags.Const) || prop.IntrinsicConstSignature is not null || IsBuiltInConstLengthProperty(prop);
                isCompileTimeOnly = TryFindConstType(prop.Type, out _) || IsConstType(prop.Parent) || prop.IntrinsicConstSignature is not null;
                isConstOnlyCallable = prop.Flags.HasFlag(FunctionFlags.ConstOnly) || prop.IntrinsicConstSignature is not null;
                kind = "property";
                break;
            case MethodSymbol method:
                isConstCallable = method.Flags.HasFlag(FunctionFlags.Const) || method.IntrinsicConstSignature is not null;
                isCompileTimeOnly = IsCompileTimeOnlyCallable(method.Parameters, method.ReturnType, method.Parent, method.Flags, method.IntrinsicConstSignature, method.Flags.HasFlag(FunctionFlags.Static));
                isConstOnlyCallable = method.Flags.HasFlag(FunctionFlags.ConstOnly) || method.IntrinsicConstSignature is not null;
                kind = "method";
                break;
            case FunctionSymbol fn:
                isConstCallable = fn.Flags.HasFlag(FunctionFlags.Const) || fn.IntrinsicConstSignature is not null;
                isCompileTimeOnly = IsCompileTimeOnlyCallable(fn.Parameters, fn.ReturnType, null, fn.Flags, fn.IntrinsicConstSignature, isStatic: true);
                isConstOnlyCallable = fn.Flags.HasFlag(FunctionFlags.ConstOnly) || fn.IntrinsicConstSignature is not null;
                kind = "function";
                break;
            case ProcMacroSymbol:
                isConstCallable = true;
                isCompileTimeOnly = true;
                isConstOnlyCallable = true;
                kind = "procedural macro";
                break;
            default:
                return;
        }

        if (constContextDepth == 0)
        {
            if (isConstOnlyCallable)
                ReportConstError(span, $"'constonly' {kind} '{name}' cannot be called in runtime code", source);
            else if (isCompileTimeOnly)
                ReportConstError(span, $"compile-time-only {kind} '{name}' using a 'const' type cannot be called in runtime code", source);
            return;
        }

        if (!isConstCallable)
        {
            if (isOperator && sym is MethodSymbol opMethod && IsBuiltInConstOperatorType(opMethod.Parent))
                return;

            ReportConstError(span, $"cannot call non-const {kind} '{name}' inside a 'const' context", source);
            return;
        }

        if (isConstOnlyCallable && constOnlyDepth == 0)
        {
            ReportConstError(
                span,
                $"cannot call 'constonly' {kind} '{name}' from a dual-mode 'const' function; wrap in 'const {{ ... }}' or mark enclosing callable 'constonly'",
                source);
        }
    }

    /// <summary>
    /// Reports an error if a reusable <c>const</c> binding attempts to store a move-only type with a destructor.
    /// </summary>
    private void ValidateReusableConstType(TypeRef type, string bindingName, TextSpan span, SourceText? source)
    {
        if (type.IsError || type.IsUnresolved || type.IsLiteral)
            return;

        if (ownership.RequiresDrop(type) && ownership.Classify(type) != OwnershipKind.Copy)
        {
            ReportConstError(
                span,
                $"reusable 'const' binding '{bindingName}' cannot store move type '{type.ToDisplayString(context)}' with a Destructor; use an inline 'const {{ ... }}' expression instead",
                source);
        }

        var lts = new List<LifetimeRef>();
        ResolutionContext.CollectBorrowLifetimes(type, lts, includeNone: false, excludeStatic: true);
        if (lts.Count > 0)
        {
            ReportConstError(
                span,
                $"'const' binding '{bindingName}' cannot contain non-'static borrow lifetime '{lts[0].ToDisplayString(context)}'",
                source);
        }
    }

    /// <summary>
    /// Determines whether <paramref name="type"/> or any of its fields/elements has a non-<c>const</c> destructor.
    /// </summary>
    private bool HasNonConstDestructor(TypeRef type, out string offendingTypeName)
    {
        var visited = new HashSet<SymbolHandle>();
        return HasNonConstDestructorCore(type, visited, out offendingTypeName);
    }

    /// <summary>
    /// Recursively walks <paramref name="type"/> with cycle detection to locate any non-<c>const</c> destructor.
    /// </summary>
    private bool HasNonConstDestructorCore(TypeRef type, HashSet<SymbolHandle> visited, out string offendingTypeName)
    {
        offendingTypeName = "";
        if (type.IsError || type.IsUnresolved || type.IsLiteral || !ownership.RequiresDrop(type))
            return false;

        if (type.Handle is { } handle)
        {
            var unwrapped = context.UnwrapAlias(handle);
            if (!visited.Add(unwrapped))
                return false;

            if (HasDirectNonConstDrop(unwrapped))
            {
                offendingTypeName = context.GetSymbol(unwrapped)?.Name.Text ?? type.ToDisplayString(context);
                return true;
            }

            // Recurse non-static instance fields transitively.
            foreach (var mH in ownership.GetAllStructFields(type))
            {
                if (context.GetFieldSymbol(mH) is { } field && !field.Flags.HasFlag(VariableFlags.Static))
                {
                    if (HasNonConstDestructorCore(field.Type, visited, out offendingTypeName))
                        return true;
                }
            }
        }

        if (type.SpecialType is not null)
        {
            switch (type.SpecialType)
            {
                case ArraySemanticType arr:
                    return HasNonConstDestructorCore(arr.ElementType, visited, out offendingTypeName);
                case OptionalSemanticType opt:
                    return HasNonConstDestructorCore(opt.ElementType, visited, out offendingTypeName);
                case TupleSemanticType tup:
                    foreach (var e in tup.Elements)
                        if (HasNonConstDestructorCore(e.Type, visited, out offendingTypeName))
                            return true;
                    break;
                case UnionSemanticType un:
                    foreach (var v in un.Variants)
                        if (HasNonConstDestructorCore(v, visited, out offendingTypeName))
                            return true;
                    break;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="typeHandle"/> implements a <see cref="OperatorKind.Destructor"/>
    /// conformance method that is not marked <c>const</c>.
    /// </summary>
    private bool HasDirectNonConstDrop(SymbolHandle typeHandle)
    {
        var dtorOps = context.DiscoveredOperators.GetOperators(OperatorKind.Destructor).ToList();
        if (dtorOps.Count == 0)
            return false;

        var dtorIfaceHandles = dtorOps.Select(static op => op.TraitHandle).ToHashSet();
        var dtorMethodHandles = dtorOps.Select(static op => op.MethodHandle).ToHashSet();

        foreach (var conf in context.Conformances)
        {
            if (conf.TargetType.Handle is { } th && context.UnwrapAlias(th) == typeHandle &&
                dtorIfaceHandles.Contains(context.UnwrapAlias(conf.TraitType.Handle ?? default)))
            {
                foreach (var kv in conf.MethodMap)
                {
                    if (dtorMethodHandles.Contains(kv.Key) &&
                        context.GetMethodSymbol(kv.Value) is { } implMethod &&
                        !implMethod.Flags.HasFlag(FunctionFlags.Const))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="declScope"/> is enclosed by an active <c>const</c> block scope.</summary>
    private bool IsDeclaredInsideActiveConstBlock(Scope? declScope)
    {
        while (declScope is not null)
        {
            for (int i = activeConstBlockScopes.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(declScope, activeConstBlockScopes[i]))
                    return true;
            }
            declScope = declScope.Parent;
        }
        return false;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="typeHandle"/> refers to a type marked <see cref="TypeFlags.ConstOnly"/>.</summary>
    private bool IsConstType(SymbolHandle? typeHandle)
    {
        if (typeHandle is null)
            return false;

        return context.GetSymbol(typeHandle.Value) switch
        {
            TypeSymbol ts => ts.Flags.HasFlag(TypeFlags.ConstOnly),
            NestedTypeSymbol nts => nts.Flags.HasFlag(TypeFlags.ConstOnly),
            _ => false
        };
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="typeHandle"/> is a built-in scalar or string intrinsic
    /// whose operators are implicitly usable in <c>const</c> expressions.
    /// </summary>
    private bool IsBuiltInConstOperatorType(SymbolHandle? typeHandle)
    {
        if (typeHandle is not { } handle)
            return false;

        if (!context.DiscoveredIntrinsics.TryGetKind(context.UnwrapAlias(handle), out var kind))
            return false;

        return KnownIntrinsics.IsIntegerKind(kind) ||
               KnownIntrinsics.IsFloatKind(kind) ||
               kind is IntrinsicTypeKind.Bool or IntrinsicTypeKind.Char or IntrinsicTypeKind.Str;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="prop"/> is a built-in compile-time-evaluable length property.</summary>
    private bool IsBuiltInConstLengthProperty(PropertySymbol prop) =>
        context.DiscoveredOperators.TryGetIntrinsicPropertyKind(ResolutionContext.GetHandle(prop), out var propKind) &&
        propKind is IntrinsicPropertyKind.StrLength or IntrinsicPropertyKind.SliceLength or IntrinsicPropertyKind.ArrayLength;

    /// <summary>
    /// Recursively inspects <paramref name="type"/> for any nested or referenced <see cref="TypeFlags.ConstOnly"/> type.
    /// </summary>
    private bool TryFindConstType(TypeRef type, out string constTypeName)
    {
        if (type.IsError || type.IsUnresolved)
        {
            constTypeName = "";
            return false;
        }

        if (type.Handle is { } handle && IsConstType(handle))
        {
            var sym = context.GetSymbol(handle);
            constTypeName = sym?.Name.Text ?? type.ToDisplayString(context);
            return true;
        }

        if (type.SpecialType is not null)
        {
            switch (type.SpecialType)
            {
                case GenericSemanticType gst:
                    if (IsConstType(gst.TargetHandle))
                    {
                        constTypeName = gst.TargetName;
                        return true;
                    }
                    foreach (var arg in gst.TypeArguments)
                        if (TryFindConstType(arg, out constTypeName))
                            return true;
                    break;
                case PointerSemanticType ptr:
                    return TryFindConstType(ptr.ElementType, out constTypeName);
                case ReferenceSemanticType r:
                    return TryFindConstType(r.ElementType, out constTypeName);
                case SliceSemanticType s:
                    return TryFindConstType(s.ElementType, out constTypeName);
                case ArraySemanticType a:
                    return TryFindConstType(a.ElementType, out constTypeName);
                case OptionalSemanticType opt:
                    return TryFindConstType(opt.ElementType, out constTypeName);
                case UnionSemanticType u:
                    foreach (var el in u.Variants)
                        if (TryFindConstType(el, out constTypeName))
                            return true;
                    break;
                case TupleSemanticType tup:
                    foreach (var el in tup.Elements)
                        if (TryFindConstType(el.Type, out constTypeName))
                            return true;
                    break;
            }
        }

        constTypeName = "";
        return false;
    }

    /// <summary>Reports a <c>const</c> boundary diagnostic once per source span.</summary>
    private void ReportConstError(TextSpan span, string message, SourceText? source)
    {
        if (activeConstRootStack.Count > 0)
            invalidConstNodes.Add(activeConstRootStack.Peek());

        if (!reportedSpans.Add((span.Start, span.Length)))
            return;

        context.Diagnostics.ReportInvalidConstExpression(span, message, source ?? currentSource);
    }
}
