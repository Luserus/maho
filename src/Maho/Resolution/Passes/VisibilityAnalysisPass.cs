using System.Collections.Generic;
using System.Threading.Tasks;
using Maho.Resolution.Ownership;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Passes;

/// <summary>
/// Executes after all semantic typing, CFG analysis, and lifetime verification to enforce access control
/// boundaries (<c>private</c>, <c>protected</c>, <c>internal</c>, <c>public</c>) across member accesses,
/// function calls, properties, and type references.
/// </summary>
internal sealed class VisibilityAnalysisPass : ResolutionPass
{
    private ResolutionContext context = null!;
    private SymbolHandle? currentType;
    private ExtensionSymbol? currentExtension;
    private SymbolHandle? currentCallable;
    private Scope currentScope = null!;
    private SourceText? currentSource;

    /// <summary>
    /// Incrementally validates visibility rules for a single callable body.
    /// </summary>
    internal void CheckSingleBody(ResolutionContext ctx, SymbolHandle callableHandle, Symbol callable, FunctionBlockBody body, Scope bodyScope)
    {
        context = ctx;
        currentCallable = callableHandle;
        currentScope = bodyScope;
        currentSource = body.GetSource();
        currentExtension = null;

        if (callable is FunctionSymbol method && method.Parent is not null)
        {
            currentType = method.Parent;
            if (method.Parent is { } pH && context.GetSymbol(pH) is ExtensionSymbol extSym)
            {
                currentExtension = extSym;
                currentType = extSym.TargetTypeHandle;
            }
        }
        else
        {
            currentType = null;
        }

        CheckBody(body);
    }

    /// <summary>
    /// Validates visibility across top-level types, nested types, functions, methods, properties, and global variables.
    /// </summary>
    /// <param name="context">The shared compilation resolution context.</param>
    private const int ParallelThreshold = 16;

    private enum VisibilityWorkKind : byte
    {
        Type,
        Function,
        Property,
        Global,
        TopLevelUnit
    }

    private readonly struct VisibilityWorkItem
    {
        public VisibilityWorkKind Kind { get; init; }
        public SymbolHandle Handle { get; init; }
        public object Target { get; init; }
    }

    public override void Resolve(ResolutionContext context)
    {
        this.context = context;

        var items = new List<VisibilityWorkItem>(
            context.TypeSymbols.Count +
            context.FunctionSymbols.Count +
            context.PropertySymbols.Count +
            context.GlobalVariableSymbols.Count +
            context.SyntaxTrees.Count);

        for (int i = 0; i < context.TypeSymbols.Count; i++)
        {
            var type = context.TypeSymbols[i];
            if (type.Syntax is not null)
                items.Add(new VisibilityWorkItem { Kind = VisibilityWorkKind.Type, Handle = context.MakeHandle(EishoCodec.TableId.TypeDef, i), Target = type });
        }

        for (int i = 0; i < context.FunctionSymbols.Count; i++)
        {
            var fn = context.FunctionSymbols[i];
            if (fn.Syntax is not null)
                items.Add(new VisibilityWorkItem { Kind = VisibilityWorkKind.Function, Handle = context.MakeHandle(EishoCodec.TableId.FuncDef, i), Target = fn });
        }

        for (int i = 0; i < context.PropertySymbols.Count; i++)
        {
            var prop = context.PropertySymbols[i];
            if (prop.Syntax is not null)
                items.Add(new VisibilityWorkItem { Kind = VisibilityWorkKind.Property, Handle = context.MakeHandle(EishoCodec.TableId.PropertyDef, i), Target = prop });
        }

        foreach (var global in context.GlobalVariableSymbols)
            if (global.Syntax is not null)
                items.Add(new VisibilityWorkItem { Kind = VisibilityWorkKind.Global, Target = global });

        foreach (var tree in context.SyntaxTrees)
            if (tree.Root is CompilationUnit unit && unit.EnablesTopLevelStatements)
                items.Add(new VisibilityWorkItem { Kind = VisibilityWorkKind.TopLevelUnit, Target = tree });

        if (items.Count < ParallelThreshold)
        {
            for (int i = 0; i < items.Count; i++)
                ProcessWorkItem(items[i]);
            return;
        }

        int diagStart = context.Diagnostics.Count;
        var profiler = context.Profiler;
        Parallel.For(
            0,
            items.Count,
            () => (Worker: new VisibilityAnalysisPass { context = context }, AllocStart: profiler is not null ? System.GC.GetAllocatedBytesForCurrentThread() : 0L),
            (i, _, state) =>
            {
                state.Worker.ProcessWorkItem(items[i]);
                return state;
            },
            state =>
            {
                if (profiler is not null)
                    profiler.RecordWorkerAlloc(System.GC.GetAllocatedBytesForCurrentThread() - state.AllocStart);
            });

        context.Diagnostics.SortSince(diagStart);
    }

    private void ProcessWorkItem(in VisibilityWorkItem item)
    {
        currentExtension = null;
        switch (item.Kind)
        {
            case VisibilityWorkKind.Type:
            {
                var type = (TypeSymbol)item.Target;
                currentType = item.Handle;
                currentScope = GetOwnedScope(item.Handle, type);
                currentSource = type.Syntax!.GetSource();
                foreach (var baseRef in type.BaseTypes)
                    CheckTypeRefAccessibility(baseRef, type.Syntax.Name.GetSpan() ?? default);
                CheckTypeMembers(type.Syntax);
                break;
            }
            case VisibilityWorkKind.Function:
            {
                var fn = (FunctionSymbol)item.Target;
                currentType = fn.Parent;
                if (fn.Parent is { } pH && context.GetSymbol(pH) is ExtensionSymbol extSym)
                {
                    currentExtension = extSym;
                    currentType = extSym.TargetTypeHandle;
                }
                currentCallable = item.Handle;
                currentScope = GetOwnedScope(item.Handle, fn);
                currentSource = fn.Syntax!.GetSource();
                CheckFunctionSignature(fn.Syntax.Signature);
                if (fn.Syntax.Body is { } body)
                    CheckBody(body);
                break;
            }
            case VisibilityWorkKind.Property:
            {
                var prop = (PropertySymbol)item.Target;
                currentType = prop.Parent;
                if (prop.Parent is { } pH && context.GetSymbol(pH) is ExtensionSymbol extSym)
                {
                    currentExtension = extSym;
                    currentType = extSym.TargetTypeHandle;
                }
                currentCallable = item.Handle;
                currentScope = prop.EnclosingScope;
                currentSource = prop.Syntax!.GetSource();
                CheckTypeSyntaxAccessibility(prop.Syntax.Type);
                foreach (var acc in prop.Syntax.Body.Accessors)
                {
                    if (acc.Body is { } body)
                    {
                        var accScope = context.GetSyntaxScope(acc.Body, currentScope);
                        var prevScope = currentScope;
                        currentScope = accScope;
                        CheckBody(body);
                        currentScope = prevScope;
                    }
                }
                break;
            }
            case VisibilityWorkKind.Global:
            {
                var global = (GlobalVariableSymbol)item.Target;
                currentType = null;
                currentCallable = null;
                currentScope = global.EnclosingScope;
                currentSource = global.Syntax!.GetSource();
                if (global.Syntax.Type is not null)
                    CheckTypeSyntaxAccessibility(global.Syntax.Type);
                if (global.Syntax.Declarator.Initializer?.Initializer is { } initExpr)
                    CheckExpression(initExpr, isAssignmentLhs: false);
                break;
            }
            case VisibilityWorkKind.TopLevelUnit:
            {
                var tree = (SyntaxTree)item.Target;
                currentType = null;
                currentCallable = null;
                currentScope = context.GlobalScope;
                currentSource = tree.SourceText;
                CheckTopLevelStatements(((CompilationUnit)tree.Root).Members);
                break;
            }
        }
    }

    /// <summary> Checks top-level executable statements for accessibility violations. </summary>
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
                    if (varStmt.Declaration.Type is not null)
                        CheckTypeSyntaxAccessibility(varStmt.Declaration.Type);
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
    /// Checks field type annotations and field initializers inside a type declaration for accessibility violations.
    /// </summary>
    private void CheckTypeMembers(TypeDeclaration typeDecl)
    {
        if (typeDecl.Body is TypeBlockBody blockBody)
        {
            foreach (var member in blockBody.Members)
            {
                if (member is MemberFieldDeclaration memberVar)
                {
                    if (memberVar.Declaration.Type is not null)
                        CheckTypeSyntaxAccessibility(memberVar.Declaration.Type);

                    if (memberVar.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                        CheckExpression(initExpr, isAssignmentLhs: false);
                }
            }
        }
        else if (typeDecl.Body is TypeUnionBody unionBody)
        {
            foreach (var variant in unionBody.Variants)
                CheckTypeSyntaxAccessibility(variant.Type);
        }
    }

    /// <summary>
    /// Checks parameter and return type annotations in a <see cref="FunctionSignature"/> for accessibility violations.
    /// </summary>
    private void CheckFunctionSignature(FunctionSignature signature)
    {
        if (signature.ReturnType is not null)
            CheckTypeSyntaxAccessibility(signature.ReturnType);

        foreach (var p in signature.Parameters)
        {
            if (p.Declarator.Type is not null)
                CheckTypeSyntaxAccessibility(p.Declarator.Type);
        }
    }

    /// <summary>
    /// Checks a function or accessor body for accessibility violations.
    /// </summary>
    private void CheckBody(FunctionBody body)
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
    /// Checks local variable declarations, return expressions, and expression statements for accessibility violations.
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
                    if (varStmt.Declaration.Type is not null)
                        CheckTypeSyntaxAccessibility(varStmt.Declaration.Type);
                    if (varStmt.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                        CheckExpression(initExpr, isAssignmentLhs: false);
                    break;
                case LocalReturnStatement retStmt:
                    if (retStmt.Statement.Expression is { } retExpr)
                        CheckExpression(retExpr, isAssignmentLhs: false);
                    break;
                case LocalConditionalDirectiveStatement condStmt:
                    foreach (var br in condStmt.Branches)
                        CheckLocals(br.Statements);
                    break;
            }
        }
    }

    /// <summary>
    /// Recursively checks an expression for inaccessible member accesses, calls, types, and piecewise struct initializations.
    /// </summary>
    private void CheckExpression(Expression expr, bool isAssignmentLhs)
    {
        switch (expr)
        {
            case MemberAccessExpression access:
                CheckMemberAccess(access, isAssignmentLhs);
                CheckExpression(access.Expression, isAssignmentLhs: false);
                break;

            case AssignmentExpression assignment:
                CheckExpression(assignment.LhsExpression, isAssignmentLhs: true);
                CheckExpression(assignment.RhsExpression, isAssignmentLhs: false);
                break;

            case CallExpression call:
                if ((context.ResolvedTree.TryGetReference(call, out var callTargetHandle) ||
                     context.ResolvedTree.TryGetReference(call.Callee, out callTargetHandle)) &&
                    context.GetSymbol(callTargetHandle) is { } targetCallable)
                {
                    CheckSymbolAccessibility(targetCallable, call.GetSpan() ?? default);
                }
                CheckExpression(call.Callee, isAssignmentLhs: false);
                foreach (var arg in call.Arguments)
                    CheckExpression(arg, isAssignmentLhs: false);
                break;

            case BinaryExpression binary:
                if (binary.OperatorToken.Kind == TokenKind.Equals)
                {
                    CheckExpression(binary.LeftExpression, isAssignmentLhs: true);
                    CheckExpression(binary.RightExpression, isAssignmentLhs: false);
                }
                else
                {
                    CheckExpression(binary.LeftExpression, isAssignmentLhs: false);
                    CheckExpression(binary.RightExpression, isAssignmentLhs: false);
                }
                break;

            case UnaryExpression unary:
                CheckExpression(unary.Operand, isAssignmentLhs: false);
                break;

            case FromEndExpression fromEnd:
                CheckExpression(fromEnd.Operand, isAssignmentLhs: false);
                break;

            case RangeExpression range:
                if (range.Start is not null) CheckExpression(range.Start, isAssignmentLhs: false);
                if (range.End is not null) CheckExpression(range.End, isAssignmentLhs: false);
                if (range.Step is not null) CheckExpression(range.Step, isAssignmentLhs: false);
                break;

            case ParenthesizedExpression paren:
                CheckExpression(paren.Expression, isAssignmentLhs);
                break;

            case IfExpression ifExpr:
                CheckExpression(ifExpr.Condition, isAssignmentLhs: false);
                if (context.ResolvedTree.TryGetConstIfBranchDecision(ifExpr, out bool constIfTaken))
                {
                    if (constIfTaken)
                        CheckExpression(ifExpr.ThenExpression, isAssignmentLhs: false);
                    else if (ifExpr.ElseExpression is { } constElseExpr)
                        CheckExpression(constElseExpr.Expression, isAssignmentLhs: false);
                }
                else
                {
                    CheckExpression(ifExpr.ThenExpression, isAssignmentLhs: false);
                    if (ifExpr.ElseExpression is { } elseExpr)
                        CheckExpression(elseExpr.Expression, isAssignmentLhs: false);
                }
                break;

            case WhileExpression whileExpr:
                CheckExpression(whileExpr.Condition, isAssignmentLhs: false);
                CheckExpression(whileExpr.Body, isAssignmentLhs: false);
                break;

            case TryExpression tryExpr:
                CheckExpression(tryExpr.TryBlock, isAssignmentLhs: false);
                foreach (var catchClause in tryExpr.CatchClauses)
                {
                    if (catchClause.Type is not null)
                        CheckTypeSyntaxAccessibility(catchClause.Type);
                    CheckExpression(catchClause.Block, isAssignmentLhs: false);
                }
                if (tryExpr.FinallyClause is { } finallyClause)
                    CheckExpression(finallyClause.Block, isAssignmentLhs: false);
                break;

            case ConstExpression constExpr:
                CheckExpression(constExpr.Body, isAssignmentLhs: false);
                break;

            case BlockExpression blockExpr:
                CheckLocals(blockExpr.Locals);
                if (blockExpr.FinalExpression is not null)
                    CheckExpression(blockExpr.FinalExpression, isAssignmentLhs: false);
                break;

            case AsExpression asExpr:
                CheckExpression(asExpr.Expression, isAssignmentLhs: false);
                CheckTypeSyntaxAccessibility(asExpr.Type);
                break;

            case IsExpression isExpr:
                CheckExpression(isExpr.Expression, isAssignmentLhs: false);
                CheckTypeSyntaxAccessibility(isExpr.Type);
                break;

            case ObjectInitializerExpression objInit:
                CheckTypeSyntaxAccessibility(objInit.Type);
                if (objInit.AllocationArguments is { } allocArgs)
                {
                    foreach (var a in allocArgs)
                        CheckExpression(a, isAssignmentLhs: false);
                }

                TypeRef targetInitType = context.ResolvedTree.TryGetReference(objInit.Type, out var targetTypeHandle)
                    ? TypeRef.Resolved(targetTypeHandle)
                    : (context.GetExpressionType(objInit) ?? TypeRef.Unresolved);
                if (TryFindInaccessibleField(context, targetInitType, currentType, currentExtension, out var badField))
                {
                    context.Diagnostics.ReportStructCannotBePiecewiseInitialized(
                        objInit.Type.GetSpan() ?? objInit.GetSpan() ?? default,
                        targetInitType.ToDisplayString(context),
                        badField!.Name.Text,
                        objInit.GetSource());
                }

                foreach (var entry in objInit.Initializer.Expressions)
                {
                    if (entry is AssignmentExpression assign && assign.EqualsOperator.Kind == TokenKind.Equals)
                        CheckExpression(assign.RhsExpression, isAssignmentLhs: false);
                    else
                        CheckExpression(entry, isAssignmentLhs: false);
                }
                break;

            case ConstructorCallExpression ctorCall:
                CheckTypeSyntaxAccessibility(ctorCall.Type);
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

            case DefaultExpression defExpr:
                if (defExpr.ExplicitType is not null)
                    CheckTypeSyntaxAccessibility(defExpr.ExplicitType);
                break;

            case TypeExpression typeExpr:
                CheckTypeSyntaxAccessibility(typeExpr.Type);
                break;

            case TypeAsExpression typeAs:
                CheckTypeSyntaxAccessibility(typeAs.TargetType);
                CheckTypeSyntaxAccessibility(typeAs.TraitType);
                break;

            case NamedExpression named:
                if (context.ResolvedTree.TryGetReference(named, out var namedH))
                {
                    var sym = context.GetSymbol(namedH);
                    if (sym is FieldSymbol or GlobalVariableSymbol or FunctionSymbol or ConstantSymbol)
                        CheckSymbolAccessibility(sym, named.GetSpan() ?? default);
                }
                break;

            case ScopeResolutionExpression scopeExpr:
                if (context.ResolvedTree.TryGetReference(scopeExpr, out var scopeH))
                {
                    var sym = context.GetSymbol(scopeH);
                    if (sym is not null)
                        CheckSymbolAccessibility(sym, scopeExpr.GetSpan() ?? default);
                }
                break;
        }
    }

    /// <summary>
    /// Checks accessibility of a resolved member access (distinguishing property getter vs. setter flags).
    /// </summary>
    private void CheckMemberAccess(MemberAccessExpression access, bool isAssignmentLhs)
    {
        if (!context.ResolvedTree.TryGetReference(access, out var memberHandle))
            return;

        var memberSymbol = context.GetSymbol(memberHandle);
        if (memberSymbol is null)
            return;

        var span = access.Identifier.Span;

        if (memberSymbol is PropertySymbol prop)
        {
            var accessorName = isAssignmentLhs ? $"{prop.Name.Text}.set" : $"{prop.Name.Text}.get";
            Accessibility acc;
            if (prop.Flags.HasFlag(FunctionFlags.TraitScoped) ||
                prop.ExplicitTraitName is not null ||
                (prop.Parent is { } ph && context.GetSymbol(ph) is TypeSymbol { TypeKind: TypeKind.Trait }))
            {
                acc = GetAccessibility(prop, context);
            }
            else
            {
                var declTypeH = GetDeclaringTypeHandle(prop);
                if (currentExtension is not null && declTypeH is not null && currentExtension.TargetTypeHandle == declTypeH)
                {
                    acc = prop.ExtensionAccessibility;
                }
                else
                {
                    var flags = isAssignmentLhs ? prop.SetterFlags : prop.GetterFlags;
                    acc = GetFunctionAccessibility(flags, isTopLevel: false);
                }
            }
            CheckAccessibility(prop, acc, span, accessorName);
            return;
        }

        CheckSymbolAccessibility(memberSymbol, span);
    }

    /// <summary>
    /// Checks accessibility of <paramref name="targetSymbol"/> using field effective accessibility rules when applicable.
    /// </summary>
    private void CheckSymbolAccessibility(Symbol targetSymbol, TextSpan span)
    {
        if (targetSymbol is FieldSymbol field)
        {
            if (TryGetFieldEffectiveAccessibility(context, field, currentType, currentExtension, out var fieldAcc))
                CheckAccessibility(field, fieldAcc, span);
            return;
        }

        if (targetSymbol is FunctionSymbol method && method.IsMethod &&
            !method.Flags.HasFlag(FunctionFlags.TraitScoped) &&
            method.ExplicitTraitName is null)
        {
            var declTypeH = GetDeclaringTypeHandle(method);
            if (currentExtension is not null && declTypeH is not null && currentExtension.TargetTypeHandle == declTypeH)
            {
                CheckAccessibility(method, method.ExtensionAccessibility, span);
                return;
            }
        }

        var acc = GetAccessibility(targetSymbol, context);
        CheckAccessibility(targetSymbol, acc, span);
    }

    /// <summary>
    /// Resolves the enclosing type and optional extension symbol for <paramref name="containingSymbol"/>.
    /// </summary>
    internal static void ResolveEnclosingContext(
        ResolutionContext context,
        SymbolHandle containingSymbol,
        out SymbolHandle? currentType,
        out ExtensionSymbol? currentExtension)
    {
        currentType = null;
        currentExtension = null;

        var sym = context.GetSymbol(containingSymbol);
        SymbolHandle? parent = sym switch
        {
            FunctionSymbol m => m.Parent,
            PropertySymbol p => p.Parent,
            TypeSymbol => containingSymbol,
            _ => null
        };

        if (parent is { } pH)
        {
            if (context.GetSymbol(pH) is ExtensionSymbol extSym)
            {
                currentExtension = extSym;
                currentType = extSym.TargetTypeHandle;
            }
            else
            {
                currentType = pH;
            }
        }
    }

    /// <summary>
    /// Searches all fields of <paramref name="structType"/> and returns the first field inaccessible from <paramref name="currentType"/> / <paramref name="currentExtension"/>.
    /// </summary>
    internal static bool TryFindInaccessibleField(
        ResolutionContext context,
        TypeRef structType,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out FieldSymbol? inaccessibleField)
    {
        inaccessibleField = null;
        if (structType.Handle is not { } typeH)
            return false;

        foreach (var fh in OwnershipTypeClassifier.GetAllStructFields(context, typeH))
        {
            if (context.GetFieldSymbol(fh) is { } fs &&
                !IsFieldAccessibleFrom(context, fs, currentType, currentExtension))
            {
                inaccessibleField = fs;
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="field"/> is accessible from <paramref name="currentType"/> / <paramref name="currentExtension"/>.
    /// </summary>
    internal static bool IsFieldAccessibleFrom(
        ResolutionContext context,
        FieldSymbol field,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension)
    {
        if (!TryGetFieldEffectiveAccessibility(context, field, currentType, currentExtension, out var acc))
            return true;

        if (acc == Accessibility.Public)
            return true;

        if (acc == Accessibility.Internal)
            return field.ProjectId == 0 || field.ProjectId == context.ProjectId;

        var declTypeHandle = GetDeclaringTypeHandle(field);
        if (declTypeHandle is null)
            return true;

        if (acc == Accessibility.Protected)
            return currentType is not null && IsOrDerivesFrom(context, currentType.Value, declTypeHandle.Value);

        if (acc == Accessibility.Private)
            return currentType is not null && IsWithinTypeHierarchy(context, currentType.Value, declTypeHandle.Value);

        return true;
    }

    /// <summary>
    /// Computes the effective accessibility of <paramref name="field"/> from <paramref name="currentType"/> / <paramref name="currentExtension"/>, returning <c>false</c> when accessed directly within its declaring type.
    /// </summary>
    private static bool TryGetFieldEffectiveAccessibility(
        ResolutionContext context,
        FieldSymbol field,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out Accessibility effectiveAccessibility)
    {
        var declTypeHandle = GetDeclaringTypeHandle(field);
        if (currentExtension is not null && declTypeHandle is not null && currentExtension.TargetTypeHandle == declTypeHandle)
        {
            effectiveAccessibility = field.ExtensionAccessibility;
            return true;
        }

        if (currentType is not null && declTypeHandle is not null && currentType == declTypeHandle && currentExtension is null)
        {
            effectiveAccessibility = Accessibility.Public;
            return false;
        }

        effectiveAccessibility = field.DirectAccessibility;
        return true;
    }

    /// <summary>
    /// Returns whether <paramref name="targetSymbol"/> is visible from a reference located within
    /// <paramref name="currentType"/> / <paramref name="currentExtension"/>.
    /// </summary>
    internal static bool IsSymbolAccessibleFrom(
        ResolutionContext context,
        Symbol targetSymbol,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension)
    {
        if (targetSymbol is FieldSymbol field)
            return IsFieldAccessibleFrom(context, field, currentType, currentExtension);

        if (targetSymbol is PropertySymbol prop &&
            !prop.Flags.HasFlag(FunctionFlags.TraitScoped) &&
            prop.ExplicitTraitName is null &&
            !(prop.Parent is { } ph && context.GetSymbol(ph) is TypeSymbol { TypeKind: TypeKind.Trait }))
        {
            var declTypeH = GetDeclaringTypeHandle(prop);
            if (currentExtension is not null && declTypeH is not null && currentExtension.TargetTypeHandle == declTypeH)
                return IsAccessibilitySatisfied(context, prop, prop.ExtensionAccessibility, currentType, currentExtension);

            var getterAcc = GetFunctionAccessibility(prop.GetterFlags, isTopLevel: false);
            var setterAcc = GetFunctionAccessibility(prop.SetterFlags, isTopLevel: false);
            return IsAccessibilitySatisfied(context, prop, getterAcc, currentType, currentExtension) ||
                   IsAccessibilitySatisfied(context, prop, setterAcc, currentType, currentExtension);
        }

        if (targetSymbol is FunctionSymbol method && method.IsMethod &&
            !method.Flags.HasFlag(FunctionFlags.TraitScoped) &&
            method.ExplicitTraitName is null)
        {
            var declTypeH = GetDeclaringTypeHandle(method);
            if (currentExtension is not null && declTypeH is not null && currentExtension.TargetTypeHandle == declTypeH)
                return IsAccessibilitySatisfied(context, method, method.ExtensionAccessibility, currentType, currentExtension);
        }

        var acc = GetAccessibility(targetSymbol, context);
        return IsAccessibilitySatisfied(context, targetSymbol, acc, currentType, currentExtension);
    }

    /// <summary>
    /// Evaluates whether <paramref name="acc"/> permits access to <paramref name="targetSymbol"/> from <paramref name="currentType"/> / <paramref name="currentExtension"/>.
    /// </summary>
    private static bool IsAccessibilitySatisfied(
        ResolutionContext context,
        Symbol targetSymbol,
        Accessibility acc,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension)
    {
        if (acc == Accessibility.Public)
            return true;

        if (acc == Accessibility.Internal)
            return targetSymbol.ProjectId == 0 || targetSymbol.ProjectId == context.ProjectId;

        var declTypeHandle = GetDeclaringTypeHandle(targetSymbol);
        if (declTypeHandle is null)
            return true;

        if (acc == Accessibility.Protected)
            return currentType is not null && IsOrDerivesFrom(context, currentType.Value, declTypeHandle.Value);

        if (acc == Accessibility.Private)
        {
            if (currentExtension is not null && ReferenceEquals(context.GetSymbol(declTypeHandle.Value), currentExtension))
                return true;

            if (currentExtension is not null && currentExtension.TargetTypeHandle == declTypeHandle)
                return false;

            return currentType is not null && IsWithinTypeHierarchy(context, currentType.Value, declTypeHandle.Value);
        }

        return true;
    }

    /// <summary>
    /// Verifies that <paramref name="acc"/> is satisfied for <paramref name="targetSymbol"/> from the current context, reporting an access diagnostic otherwise.
    /// </summary>
    private void CheckAccessibility(Symbol targetSymbol, Accessibility acc, TextSpan span, string? memberNameOverride = null)
    {
        if (acc == Accessibility.Public)
            return;

        var memberName = memberNameOverride ?? targetSymbol.Name.Text;
        var declaringTypeName = GetDeclaringTypeName(targetSymbol);

        if (acc == Accessibility.Internal)
        {
            if (targetSymbol.ProjectId != 0 && targetSymbol.ProjectId != context.ProjectId)
            {
                context.Diagnostics.ReportCannotAccessInternalMember(span, memberName, declaringTypeName, currentSource);
            }
            return;
        }

        if (acc == Accessibility.Protected)
        {
            var declTypeHandle = GetDeclaringTypeHandle(targetSymbol);
            if (declTypeHandle is null)
                return;

            if (currentType is null || !IsOrDerivesFrom(context, currentType.Value, declTypeHandle.Value))
            {
                var curTypeName = currentType is { } cth ? context.GetSymbol(cth)?.Name.Text ?? "<unknown>" : "<top-level>";
                context.Diagnostics.ReportCannotAccessProtectedMember(span, memberName, declaringTypeName, curTypeName, currentSource);
            }
            return;
        }

        if (acc == Accessibility.Private)
        {
            var declTypeHandle = GetDeclaringTypeHandle(targetSymbol);
            if (declTypeHandle is null)
                return;

            if (currentExtension is not null && ReferenceEquals(context.GetSymbol(declTypeHandle.Value), currentExtension))
                return;

            if ((currentExtension is not null && currentExtension.TargetTypeHandle == declTypeHandle) ||
                currentType is null || !IsWithinTypeHierarchy(context, currentType.Value, declTypeHandle.Value))
            {
                context.Diagnostics.ReportCannotAccessPrivateMember(span, memberName, declaringTypeName, currentSource);
            }
        }
    }

    /// <summary>
    /// Recursively checks accessibility of a resolved <see cref="TypeRef"/> and any generic type arguments.
    /// </summary>
    private void CheckTypeRefAccessibility(TypeRef typeRef, TextSpan span)
    {
        if (typeRef.Handle is { } th)
        {
            var sym = context.GetSymbol(th);
            if (sym is not null)
            {
                var acc = GetAccessibility(sym, context);
                if (acc != Accessibility.Public)
                {
                    var typeName = sym.Name.Text;
                    if (acc == Accessibility.Internal && !context.IsDeclaredInCurrentProject(th))
                    {
                        context.Diagnostics.ReportCannotAccessInaccessibleType(span, typeName, "internal", currentSource);
                    }
                    else if (acc == Accessibility.Protected)
                    {
                        var declTypeHandle = GetDeclaringTypeHandle(sym);
                        if (declTypeHandle is not null && (currentType is null || !IsOrDerivesFrom(context, currentType.Value, declTypeHandle.Value)))
                            context.Diagnostics.ReportCannotAccessInaccessibleType(span, typeName, "protected", currentSource);
                    }
                    else if (acc == Accessibility.Private)
                    {
                        var declTypeHandle = GetDeclaringTypeHandle(sym);
                        if (declTypeHandle is not null && (currentType is null || !IsWithinTypeHierarchy(context, currentType.Value, declTypeHandle.Value)))
                            context.Diagnostics.ReportCannotAccessInaccessibleType(span, typeName, "private", currentSource);
                    }
                }
            }
        }

        if (typeRef.SpecialType is GenericSemanticType gen)
        {
            foreach (var arg in gen.TypeArguments)
                CheckTypeRefAccessibility(arg, span);
        }
    }

    /// <summary>
    /// Checks accessibility of a type syntax node if it has a resolved symbol reference.
    /// </summary>
    private void CheckTypeSyntaxAccessibility(TypeSyntax syntax)
    {
        if (context.ResolvedTree.TryGetReference(syntax, out var th))
            CheckTypeRefAccessibility(TypeRef.Resolved(th), syntax.GetSpan() ?? default);
    }

    /// <summary>
    /// Returns whether <paramref name="typeH"/> is equal to or derives from (or is nested within a type deriving from) <paramref name="targetBaseH"/>.
    /// </summary>
    private static bool IsOrDerivesFrom(ResolutionContext context, SymbolHandle typeH, SymbolHandle targetBaseH)
    {
        if (typeH == targetBaseH)
            return true;

        var sym = context.GetTypeSymbol(typeH);
        if (sym is not null)
        {
            if (sym.LinearizedBases.Contains(targetBaseH))
                return true;
            if (sym.Parent is { } pH && IsOrDerivesFrom(context, pH, targetBaseH))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="currentH"/> and <paramref name="declaringH"/> are the same type or one is nested within the other.
    /// </summary>
    private static bool IsWithinTypeHierarchy(ResolutionContext context, SymbolHandle currentH, SymbolHandle declaringH)
    {
        if (currentH == declaringH)
            return true;

        // Check if currentH is enclosed in declaringH
        for (var cur = currentH; ;)
        {
            if (context.GetTypeSymbol(cur) is { Parent: { } pH })
            {
                if (pH == declaringH) return true;
                cur = pH;
            }
            else
            {
                break;
            }
        }

        // Check if declaringH is enclosed in currentH
        for (var decl = declaringH; ;)
        {
            if (context.GetTypeSymbol(decl) is { Parent: { } pH })
            {
                if (pH == currentH) return true;
                decl = pH;
            }
            else
            {
                break;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the handle of the type (or parent) declaring <paramref name="symbol"/>, or <c>null</c> for top-level symbols.
    /// </summary>
    private static SymbolHandle? GetDeclaringTypeHandle(Symbol symbol) => symbol switch
    {
        FunctionSymbol { IsLocal: true } => null,
        TypeSymbol { IsLocal: true } => null,
        FunctionSymbol m => m.Parent,
        FieldSymbol f => f.Parent,
        PropertySymbol p => p.Parent,
        TypeSymbol t => t.Parent,
        EnumVariantSymbol ev => ev.ContainingType,
        UnionVariantSymbol uv => uv.ContainingType,
        _ => null
    };

    /// <summary>
    /// Returns the display name of the declaring type for <paramref name="symbol"/>, falling back to the symbol's own name.
    /// </summary>
    private string GetDeclaringTypeName(Symbol symbol)
    {
        var parentH = GetDeclaringTypeHandle(symbol);
        if (parentH is { } pH && context.GetSymbol(pH) is { } parentSym)
            return parentSym.Name.Text;

        return symbol.Name.Text;
    }

    /// <summary>
    /// Computes the declared <see cref="Accessibility"/> of <paramref name="symbol"/>, accounting for trait-scoped members and enum parent types.
    /// </summary>
    internal static Accessibility GetAccessibility(Symbol symbol, ResolutionContext context)
    {
        if (symbol is FunctionSymbol ms && ms.Parent is not null)
        {
            if (ms.Flags.HasFlag(FunctionFlags.TraitScoped) || ms.ExplicitTraitName is not null)
                return GetTraitScopedAccessibility(symbol, ms.Parent, context);

            if (ms.Parent is { } ifaceH)
            {
                if (context.GetSymbol(ifaceH) is TypeSymbol { TypeKind: TypeKind.Trait } ts)
                    return GetTypeAccessibility(ts.Flags, isTopLevel: !ts.IsNested);
            }
        }

        if (symbol is PropertySymbol ifaceProp)
        {
            if (ifaceProp.Flags.HasFlag(FunctionFlags.TraitScoped) || ifaceProp.ExplicitTraitName is not null)
                return GetTraitScopedAccessibility(symbol, ifaceProp.Parent, context);

            if (ifaceProp.Parent is { } ifacePropH)
            {
                if (context.GetSymbol(ifacePropH) is TypeSymbol { TypeKind: TypeKind.Trait } ts)
                    return GetTypeAccessibility(ts.Flags, isTopLevel: !ts.IsNested);
            }
        }

        if (symbol is ConstantSymbol ifaceConst)
        {
            if (ifaceConst.IsTraitScoped || ifaceConst.ExplicitTraitName is not null)
                return GetTraitScopedAccessibility(symbol, ifaceConst.Parent != default ? ifaceConst.Parent : null, context);

            if (ifaceConst.Parent != default &&
                context.GetSymbol(ifaceConst.Parent) is TypeSymbol { TypeKind: TypeKind.Trait } ts)
                return GetTypeAccessibility(ts.Flags, isTopLevel: !ts.IsNested);
        }

        return symbol switch
        {
            FunctionSymbol fn => GetFunctionAccessibility(fn.Flags, isTopLevel: fn.IsFreeFunction),
            FieldSymbol f => GetVariableAccessibility(f.Flags),
            PropertySymbol p => GetFunctionAccessibility(p.Flags, isTopLevel: p.Parent is null),
            TypeSymbol t => GetTypeAccessibility(t.Flags, isTopLevel: !t.IsNested),
            GlobalVariableSymbol g => GetVariableAccessibility(g.Flags, isTopLevel: true),
            EnumVariantSymbol ev => context.GetSymbol(ev.ContainingType) is TypeSymbol pts
                ? GetTypeAccessibility(pts.Flags, !pts.IsNested)
                : Accessibility.Public,
            UnionVariantSymbol uv => context.GetSymbol(uv.ContainingType) is TypeSymbol upts
                ? GetTypeAccessibility(upts.Flags, !upts.IsNested)
                : Accessibility.Public,
            _ => Accessibility.Public
        };
    }

    /// <summary>
    /// Resolves the effective accessibility of an trait-scoped member from its conformance or parent type/extension.
    /// </summary>
    private static Accessibility GetTraitScopedAccessibility(
        Symbol symbol,
        SymbolHandle? parentHandle,
        ResolutionContext context)
    {
        SymbolHandle symHandle = default;
        foreach (var (h, s) in symbol.EnclosingScope.Symbols)
        {
            if (ReferenceEquals(s, symbol))
            {
                symHandle = h;
                break;
            }
        }
        foreach (var conf in context.Conformances)
        {
            if (conf.MethodMap.ContainsValue(symHandle))
                return conf.Accessibility;
        }

        if (parentHandle is { } ph)
        {
            var parentSym = context.GetSymbol(ph);
            if (parentSym is ExtensionSymbol ext)
                return ext.Accessibility;
            if (parentSym is TypeSymbol ts)
                return GetTypeAccessibility(ts.Flags, isTopLevel: !ts.IsNested);
        }

        return Accessibility.Public;
    }

    /// <summary>
    /// Converts <see cref="TypeFlags"/> to <see cref="Accessibility"/>.
    /// </summary>
    private static Accessibility GetTypeAccessibility(TypeFlags flags, bool isTopLevel) =>
        AccessibilityExtensions.FromTypeFlags(flags, isTopLevel);

    /// <summary>
    /// Converts <see cref="FunctionFlags"/> to <see cref="Accessibility"/>.
    /// </summary>
    private static Accessibility GetFunctionAccessibility(FunctionFlags flags, bool isTopLevel) =>
        AccessibilityExtensions.FromFunctionFlags(flags, isTopLevel);

    /// <summary>
    /// Converts <see cref="VariableFlags"/> to <see cref="Accessibility"/>.
    /// </summary>
    private static Accessibility GetVariableAccessibility(VariableFlags flags, bool isTopLevel = false) =>
        AccessibilityExtensions.FromVariableFlags(flags, isTopLevel);

    /// <summary>
    /// Returns the child scope owned by <paramref name="symbol"/>, falling back to its enclosing scope.
    /// </summary>
    private static Scope GetOwnedScope(SymbolHandle handle, Symbol symbol) =>
        symbol.EnclosingScope.GetChildScope(handle) ?? symbol.EnclosingScope;
}
