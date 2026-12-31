using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    /// <summary>
    /// Recursively resolves symbol references, nested declarations, and type expressions within <paramref name="expression"/>.
    /// </summary>
    private void ResolveExpression(Expression? expression, Scope scope, SymbolHandle containingSymbol)
    {
        if (expression is null)
            return;

        switch (expression)
        {
            case NamedExpression named:
                ResolveNamedExpression(named, scope);
                break;
            case ScopeResolutionExpression scopeExpr:
                ResolveScopeResolutionExpression(scopeExpr, scope);
                break;
            case BinaryExpression binary:
                ResolveExpression(binary.LeftExpression, scope, containingSymbol);
                ResolveExpression(binary.RightExpression, scope, containingSymbol);
                break;
            case AssignmentExpression assignment:
                ResolveExpression(assignment.LhsExpression, scope, containingSymbol);
                ResolveExpression(assignment.RhsExpression, scope, containingSymbol);
                break;
            case UnaryExpression unary:
                ResolveExpression(unary.Operand, scope, containingSymbol);
                break;
            case FromEndExpression fromEnd:
                ResolveExpression(fromEnd.Operand, scope, containingSymbol);
                break;
            case RangeExpression range:
                if (range.Start is not null) ResolveExpression(range.Start, scope, containingSymbol);
                if (range.End is not null) ResolveExpression(range.End, scope, containingSymbol);
                if (range.Step is not null) ResolveExpression(range.Step, scope, containingSymbol);
                break;
            case ParenthesizedExpression parenthesized:
                ResolveExpression(parenthesized.Expression, scope, containingSymbol);
                break;
            case AsExpression asExpr:
                context.TryPrebindConformanceTrait(asExpr.Type, scope);
                ResolveType(asExpr.Type, scope, reportDiagnostics: !IsNonIndirectionTypeSyntax(asExpr.Type), isTraitBoundContext: IsNonIndirectionTypeSyntax(asExpr.Type));
                ResolveExpression(asExpr.Expression, scope, containingSymbol);
                break;
            case IsExpression isExpr:
                ResolveType(isExpr.Type, scope, reportDiagnostics: !IsNonIndirectionTypeSyntax(isExpr.Type), isTraitBoundContext: IsNonIndirectionTypeSyntax(isExpr.Type));
                ResolveExpression(isExpr.Expression, scope, containingSymbol);
                break;
            case TypeAsExpression typeAs:
                var resolvedTypeAsTarget = ResolveType(typeAs.TargetType, scope);
                context.TryPrebindConformanceTrait(typeAs.TraitType, scope);
                ResolveType(typeAs.TraitType, scope, isTraitBoundContext: true, implicitThisTarget: resolvedTypeAsTarget);
                break;
            case TypeExpression typeExpr:
                ResolveType(typeExpr.Type, scope);
                break;
            case TupleExpression tuple:
                foreach (var argument in tuple.Arguments)
                    ResolveExpression(argument, scope, containingSymbol);
                break;
            case CallExpression call:
                ResolveExpression(call.Callee, scope, containingSymbol);
                foreach (var argument in call.Arguments) ResolveExpression(argument, scope, containingSymbol);
                break;
            case IndexExpression index:
                ResolveExpression(index.Expression, scope, containingSymbol);
                foreach (var arg in index.Arguments)
                    ResolveExpression(arg, scope, containingSymbol);
                break;
            case GenericIndexExpression genIndex:
                ResolveExpression(genIndex.Expression, scope, containingSymbol);
                foreach (var arg in genIndex.Arguments)
                    ResolveType(arg, scope);
                break;
            case PackIndexExpression packIndex:
                ResolveExpression(packIndex.Expression, scope, containingSymbol);
                ResolveExpression(packIndex.IndexExpression, scope, containingSymbol);
                break;
            case MemberAccessExpression access:
                ResolveMemberAccess(access, scope, containingSymbol);
                break;
            case AwaitExpression awaitExpr:
                ResolveExpression(awaitExpr.Operand, scope, containingSymbol);
                break;
            case ExtensionQualifiedExpression extQual:
                ResolveExpression(extQual.Target, scope, containingSymbol);
                break;
            case NameofExpression nameofExpr:
                ResolveExpression(nameofExpr.Argument, scope, containingSymbol);
                break;
            case NamedArgumentExpression argument:
                ResolveExpression(argument.Value, scope, containingSymbol);
                break;
            case IfExpression conditional:
                Scope ifScope = conditional.Declaration is not null ? context.GetSyntaxScope(conditional, scope) : scope;
                if (conditional.Declaration is not null)
                {
                    ResolveDeclarationSyntax(conditional.Declaration, ifScope, containingSymbol);
                }
                ResolveExpression(conditional.Condition, ifScope, containingSymbol);
                ResolveExpression(conditional.ThenExpression, ifScope, containingSymbol);
                ResolveExpression(conditional.ElseExpression, ifScope, containingSymbol);
                break;
            case WhileExpression loop:
                Scope whileScope = loop.Declaration is not null ? context.GetSyntaxScope(loop, scope) : scope;
                if (loop.Declaration is not null)
                {
                    ResolveDeclarationSyntax(loop.Declaration, whileScope, containingSymbol);
                }
                ResolveExpression(loop.Condition, whileScope, containingSymbol);
                ResolveExpression(loop.Body, whileScope, containingSymbol);
                break;
            case ForExpression forExpr:
                Scope forScope = context.GetSyntaxScope(forExpr, scope);
                ResolveExpression(forExpr.Collection, scope, containingSymbol);
                if (forExpr.Declaration is not null)
                {
                    ResolveDeclarationSyntax(forExpr.Declaration, forScope, containingSymbol);
                }
                if (forExpr.VariableExpression is not null)
                {
                    ResolveExpression(forExpr.VariableExpression, scope, containingSymbol);
                }
                ResolveExpression(forExpr.Body, forScope, containingSymbol);
                break;
            case TryExpression tryExpr:
                ResolveExpression(tryExpr.TryBlock, scope, containingSymbol);
                foreach (var catchClause in tryExpr.CatchClauses)
                {
                    Scope catchScope = context.GetSyntaxScope(catchClause, scope);
                    if (catchClause.Type is not null && catchClause.VariableIdentifier is { } varId && varId.Value != "_")
                    {
                        var varPart = new SymbolPart(varId.Value);
                        if (catchScope.SymbolsByName.TryGetValue(varPart, out var symList) && symList.Count > 0 && symList[0].Symbol is LocalVariableSymbol local)
                        {
                            local.Type = ResolveType(catchClause.Type, catchScope);
                        }
                    }
                    ResolveExpression(catchClause.Block, catchScope, containingSymbol);
                }
                if (tryExpr.FinallyClause is { } finallyClause)
                {
                    ResolveExpression(finallyClause.Block, scope, containingSymbol);
                }
                break;
            case ElseExpression @else:
                ResolveExpression(@else.Expression, scope, containingSymbol);
                break;
            case ConstExpression constExpr:
                ResolveExpression(constExpr.Body, scope, containingSymbol);
                break;
            case BlockExpression block:
                Scope blockScope = context.GetSyntaxScope(block, scope);

                foreach (var local in block.Locals)
                    ResolveLocal(local, blockScope, containingSymbol);

                ResolveExpression(block.FinalExpression, blockScope, containingSymbol);
                break;
            case CollectionExpression collection:
                foreach (var item in collection.Expressions)
                    ResolveExpression(item, scope, containingSymbol);

                foreach (var modifier in collection.Modifiers)
                    if (modifier is CollectionConstructorModifier constructor)
                        foreach (var argument in constructor.Arguments)
                            ResolveExpression(argument, scope, containingSymbol);
                break;
            case MultiTermExpression multiTerm:
                foreach (var term in multiTerm.Terms)
                    ResolveExpression(term, scope, containingSymbol);
                break;
            case ConstructorCallExpression constructor:
                ResolveType(constructor.Type, scope);

                if (constructor.AllocationArguments is { } ctorAllocArgs)
                    foreach (var argument in ctorAllocArgs) ResolveExpression(argument, scope, containingSymbol);

                foreach (var argument in constructor.Arguments)
                    ResolveExpression(argument, scope, containingSymbol);

                ResolveInitializer(constructor.WithClause?.Initializer, scope, containingSymbol);
                break;
            case ObjectInitializerExpression objInit:
                ResolveType(objInit.Type, scope);

                if (objInit.AllocationArguments is { } initAllocArgs)
                    foreach (var argument in initAllocArgs) ResolveExpression(argument, scope, containingSymbol);

                foreach (var item in objInit.Initializer.Expressions)
                {
                    if (item is AssignmentExpression assign)
                        ResolveExpression(assign.RhsExpression, scope, containingSymbol);
                    else
                        ResolveExpression(item, scope, containingSymbol);
                }
                break;
            case DefaultExpression defaultExpr:
                if (defaultExpr.ExplicitType is not null)
                    ResolveType(defaultExpr.ExplicitType, scope);
                break;
            case ArrayCreationExpression array:
                if (array.AllocationArguments is { } arrAllocArgs)
                    foreach (var argument in arrAllocArgs) ResolveExpression(argument, scope, containingSymbol);
                ResolveType(array.Type, scope);
                foreach (var sz in array.Sizes) ResolveExpression(sz, scope, containingSymbol);
                ResolveInitializer(array.Initializer, scope, containingSymbol);
                ResolveInitializer(array.WithClause?.Initializer, scope, containingSymbol);
                break;
            case VariantCreationExpression variantCreation:
                ResolveExpression(variantCreation.Target, scope, containingSymbol);
                ResolveInitializer(variantCreation.Initializer, scope, containingSymbol);
                break;
            case MatchExpression match:
                ResolveMatchExpression(match, scope, containingSymbol);
                break;
        }
    }

    /// <summary>Resolves all expressions inside an optional <see cref="TypeInitializer"/> clause.</summary>
    private void ResolveInitializer(TypeInitializer? initializer, Scope scope, SymbolHandle containingFunction)
    {
        if (initializer is not null)
            foreach (var expression in initializer.Expressions)
                ResolveExpression(expression, scope, containingFunction);
    }

    /// <summary>Resolves a simple or generic identifier expression and records its symbol reference and generic arguments.</summary>
    private void ResolveNamedExpression(NamedExpression syntax, Scope scope)
    {
        var syntaxContext = context.GetSyntaxContext(syntax);
        var name = syntax is GenericNameExpression generic
            ? new SymbolPart(generic.Identifier, generic.GenericArguments.Count, syntaxContext)
            : new SymbolPart(syntax.Identifier, 0, syntaxContext);

        if (ResolveSingle(scope, new SymbolName(name)) is { } entry)
            context.ResolvedTree.AddReference(syntax, entry.Handle);

        if (syntax is GenericNameExpression genericName)
            foreach (var argument in genericName.GenericArguments)
                ResolveType(argument, scope);
    }

    /// <summary>
    /// Resolves a qualified <c>::</c> scope-resolution expression and records its target symbol reference when unambiguous.
    /// </summary>
    private void ResolveScopeResolutionExpression(ScopeResolutionExpression scopeExpr, Scope scope)
    {
        var syntaxContext = context.GetSyntaxContext(scopeExpr.Member);
        var part = scopeExpr.Member is GenericNameExpression generic
            ? new SymbolPart(generic.Identifier, generic.GenericArguments.Count, syntaxContext)
            : new SymbolPart(scopeExpr.Member.Identifier, 0, syntaxContext);

        var syms = context.ResolveScopedSymbols(
            scopeExpr.Qualifier,
            new SymbolName(part),
            scope,
            typesOnly: false,
            scopeExpr.GetSpan() ?? default,
            scopeExpr.GetSource(),
            reportAmbiguity: false,
            out _);

        if (syms.Count == 1)
        {
            var handle = syms[0].Handle;
            context.ResolvedTree.AddReference(scopeExpr, handle);
            context.ResolvedTree.AddReference(scopeExpr.Member, handle);
        }

        if (scopeExpr.Member is GenericNameExpression genericName)
        {
            foreach (var argument in genericName.GenericArguments)
                ResolveType(argument, scope);
        }
    }

    /// <summary>Resolves a named syntax node in <paramref name="scope"/> and binds it onto <paramref name="reference"/>.</summary>
    private void ResolveNamed(NamedSyntax syntax, Scope scope, SyntaxNode reference)
    {
        if (ResolveSingle(scope, context.GetScopedSymbolName(syntax)) is { } entry)
            context.ResolvedTree.AddReference(reference, entry.Handle);
    }

    /// <summary>
    /// Looks up a unique symbol (or merged partial type) by <paramref name="name"/> in <paramref name="scope"/>,
    /// falling back to the unqualified last name segment when qualified lookup yields none.
    /// </summary>
    private static SymbolEntry? ResolveSingle(Scope scope, SymbolName name)
    {
        var symbols = scope[name];

        if (symbols.Count is 1)
            return symbols[0];

        if (symbols.Count > 1 && AreSamePartialType(symbols))
            return symbols[0];

        if (name.IsQualified)
        {
            var unqualified = scope[name.Last];
            if (unqualified.Count is 1)
                return unqualified[0];
            if (unqualified.Count > 1 && AreSamePartialType(unqualified))
                return unqualified[0];
        }

        return null;
    }

    /// <summary>Returns <see langword="true"/> if <paramref name="syntax"/> represents a bare named or generic type rather than a pointer/reference wrapper.</summary>
    private static bool IsNonIndirectionTypeSyntax(TypeSyntax syntax)
    {
        while (syntax is GroupedType g)
            syntax = g.InnerType;

        return syntax is SimpleType or QualifiedType or GenericType or ScopeQualifiedType;
    }

    /// <summary>
    /// Resolves a member-access expression, eagerly binding explicit <c>Type as Trait</c> method lookups
    /// and unambiguous static type member accesses.
    /// </summary>
    private void ResolveMemberAccess(MemberAccessExpression access, Scope scope, SymbolHandle containingSymbol)
    {
        ResolveExpression(access.Expression, scope, containingSymbol);

        if (access.Expression is TypeAsExpression typeAs)
        {
            TypeSymbol? asTargetType = null;
            TypeSymbol? asTraitType = null;

            var targetRef = ResolveType(typeAs.TargetType, scope, reportDiagnostics: false);
            if (targetRef is { Handle: { } targetHandle } && context.GetTypeSymbol(targetHandle) is TypeSymbol ts)
                asTargetType = ts;

            var ifaceRef = ResolveType(typeAs.TraitType, scope, reportDiagnostics: false);
            if (ifaceRef is { Handle: { } ifaceHandle } && context.GetTypeSymbol(ifaceHandle) is TypeSymbol isym)
                asTraitType = isym;

            if (asTargetType is not null && asTraitType is not null)
            {
                var targetScope = targetRef.Handle is { } th ? GetOwnedScope(th, asTargetType) : asTargetType.EnclosingScope;
                if (targetScope is not null)
                {
                    var memberName = new SymbolPart(access.Identifier);
                    var candidates = targetScope.GetLocalSymbols(memberName);

                    var ifaceMatches = new List<SymbolHandle>();

                    // Priority 1: trait-scoped method matching trait name
                    foreach (var cand in candidates)
                    {
                        if (cand.Symbol is FunctionSymbol m && m.Flags.HasFlag(FunctionFlags.TraitScoped))
                        {
                            if (m.ExplicitTraitName is { } ein && ein.Last.Equals(asTraitType.Name))
                                ifaceMatches.Add(cand.Handle);
                        }
                    }

                    // Priority 2: ordinary method
                    if (ifaceMatches.Count == 0)
                    {
                        foreach (var cand in candidates)
                        {
                            if (cand.Symbol is FunctionSymbol m && !m.Flags.HasFlag(FunctionFlags.TraitScoped))
                                ifaceMatches.Add(cand.Handle);
                        }
                    }

                    if (ifaceMatches.Count == 1)
                    {
                        context.ResolvedTree.AddReference(access, ifaceMatches[0]);
                        return;
                    }
                }
            }
        }

        if (access.Expression is NamedExpression named)
        {
            var entry = ResolveSingle(scope, new SymbolName(new SymbolPart(named.Identifier.Value)));
            if (entry is { Handle: var typeH, Symbol: TypeSymbol typeSym })
            {
                var typeScope = GetOwnedScope(typeH, typeSym);
                if (typeScope is not null)
                {
                    var memberName = new SymbolPart(access.Identifier);
                    var variantSyms = typeScope.GetLocalSymbols(memberName);
                    var accessible = variantSyms.Where(cand =>
                    {
                        if (cand.Symbol is FunctionSymbol m)
                            return !m.Flags.HasFlag(FunctionFlags.TraitScoped) && m.Flags.HasFlag(FunctionFlags.Static);
                        if (cand.Symbol is PropertySymbol p)
                            return !p.Flags.HasFlag(FunctionFlags.TraitScoped) && p.Flags.HasFlag(FunctionFlags.Static);
                        if (cand.Symbol is FieldSymbol f)
                            return f.Flags.HasFlag(VariableFlags.Static);
                        return true;
                    }).ToList();
                    if (accessible.Count == 1 && variantSyms.Count == 1 &&
                        !(accessible[0].Symbol is FunctionSymbol mSym && mSym.Flags.HasFlag(FunctionFlags.Literal)) &&
                        accessible[0].Symbol is not UnionVariantSymbol)
                    {
                        context.ResolvedTree.AddReference(access, accessible[0].Handle);
                        return;
                    }
                }
            }
        }
    }

    /// <summary>Resolves the scrutinee, pattern-bound variables, and body expressions of a <c>match</c> expression.</summary>
    private void ResolveMatchExpression(MatchExpression match, Scope scope, SymbolHandle containingSymbol)
    {
        ResolveExpression(match.Expression, scope, containingSymbol);

        foreach (var arm in match.Arms)
        {
            var armScope = context.GetSyntaxScope(arm, scope);

            DeclarePatternVariables(arm.Pattern, armScope, containingSymbol);
            if (arm.GuardExpression is not null)
                ResolveExpression(arm.GuardExpression, armScope, containingSymbol);
            ResolveExpression(arm.Expression, armScope, containingSymbol);
        }
    }

    /// <summary>
    /// Declares local variable symbols introduced by pattern bindings in <paramref name="armScope"/> and resolves pattern literals/types.
    /// </summary>
    private void DeclarePatternVariables(PatternSyntax pattern, Scope armScope, SymbolHandle containingSymbol)
    {
        switch (pattern)
        {
            case VariablePattern varPat:
                var varSym = context.CreateLocalVariableSymbol(
                    armScope,
                    context.GetScopedSymbolName(varPat.Name).Last,
                    containingSymbol,
                    null,
                    out var varHandle);
                if (varPat.MutKeyword is not null)
                    varSym.Flags |= VariableFlags.Mut;
                varSym.DeclarationNode = varPat;
                context.ResolvedTree.AddReference(varPat, varHandle);
                break;

            case LiteralPattern lit:
                ResolveExpression(lit.Literal, armScope, containingSymbol);
                break;

            case RangePattern rng:
                ResolveExpression(rng.Start, armScope, containingSymbol);
                ResolveExpression(rng.End, armScope, containingSymbol);
                break;

            case OrPattern orPat:
                // Declare bindings from left alternative; Pass 5 validates both sides bind identical names.
                DeclarePatternVariables(orPat.Left, armScope, containingSymbol);
                break;

            case AndPattern andPat:
                DeclarePatternVariables(andPat.Left, armScope, containingSymbol);
                DeclarePatternVariables(andPat.Right, armScope, containingSymbol);
                break;

            case NotPattern:
                // Negated patterns may not introduce bindings (validated in Pass 5).
                break;

            case SlicePattern slicePat:
                foreach (var elem in slicePat.Elements)
                    DeclarePatternVariables(elem, armScope, containingSymbol);
                break;

            case TuplePattern tupPat:
                foreach (var elem in tupPat.Elements)
                    DeclarePatternVariables(elem, armScope, containingSymbol);
                break;

            case RestPattern restPat when restPat.Binding is not null:
                var restSym = context.CreateLocalVariableSymbol(
                    armScope,
                    context.GetScopedSymbolName(restPat.Binding).Last,
                    containingSymbol,
                    null,
                    out var restHandle);
                restSym.DeclarationNode = restPat;
                context.ResolvedTree.AddReference(restPat, restHandle);
                break;

            case EnumVariantPattern variantPat:
                if (variantPat.SubPatterns is { } subPatterns)
                {
                    foreach (var sub in subPatterns)
                        DeclarePatternVariables(sub, armScope, containingSymbol);
                }

                if (variantPat.FieldPatterns is { } fieldPatterns)
                {
                    foreach (var fp in fieldPatterns)
                        DeclarePatternVariables(fp.Pattern, armScope, containingSymbol);
                }
                break;

            case TypePattern typePat:
                if (typePat.Variable is not null &&
                    !(typePat.Variable is SimpleName discardVar && discardVar.Name.Value == "_"))
                {
                    var resolvedType = ResolveType(typePat.Type, armScope, reportDiagnostics: false);
                    var varSym2 = context.CreateLocalVariableSymbol(
                        armScope,
                        context.GetScopedSymbolName(typePat.Variable).Last,
                        containingSymbol,
                        null,
                        out var varHandle2);
                    if (typePat.MutKeyword is not null)
                        varSym2.Flags |= VariableFlags.Mut;
                    varSym2.DeclarationNode = typePat.Variable;
                    varSym2.Type = resolvedType;
                    context.ResolvedTree.AddReference(typePat.Variable, varHandle2);
                }
                break;
        }
    }

    /// <summary>Returns <see langword="true"/> if all entries in <paramref name="symbols"/> are partial declarations of the same type.</summary>
    private static bool AreSamePartialType(IReadOnlyList<SymbolEntry> symbols)
    {
        if (symbols.Count <= 1)
            return false;

        var first = symbols[0].Symbol;

        if (first is TypeSymbol firstType)
        {
            if (!firstType.Flags.HasFlag(TypeFlags.Partial))
                return false;

            for (int i = 1; i < symbols.Count; i++)
                if (symbols[i].Symbol is not TypeSymbol other || other.Name != firstType.Name || other.ContainingNamespace != firstType.ContainingNamespace || !other.Flags.HasFlag(TypeFlags.Partial))
                    return false;

            return true;
        }

        return false;
    }

}
