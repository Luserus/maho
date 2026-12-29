using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;

namespace Maho.Resolution;

internal sealed partial class SymbolDiscoveryPass
{
    /// <summary>
    /// Discovers a member method symbol, binds its scope, flags, explicit trait name, generic parameters, parameters, and body.
    /// </summary>
    private void ResolveMemberFunctionDeclaration(FunctionDeclaration declaration, Scope enclosingScope, SymbolHandle containingType)
    {
        var functionScope = context.CreateScope(enclosingScope);
        var symbolName = GetSpecialFunctionSymbolName(declaration);
        var symbol = context.CreateMemberMethodSymbol(enclosingScope, symbolName, containingType, declaration);
        symbol.SpecialKind = declaration.SpecialKind;
        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            functionScope.IsSink = true;

        ResolutionContext.BindChildScope(enclosingScope, symbol, functionScope);
        context.RegisterSyntaxScope(declaration.Body, functionScope);

        symbol.Flags = ResolveFunctionFlags(declaration.Signature.Modifiers);
        bool hasReceiver = declaration.Signature.Parameters.Count > 0 && declaration.Signature.Parameters[0].Declarator.IsReceiver;
        if (hasReceiver)
            symbol.Flags &= ~FunctionFlags.Static;
        else
            // A member without an explicit first `this` parameter cannot bind instance storage.
            // It is static by semantic shape; the `static` modifier remains accepted but optional.
            symbol.Flags |= FunctionFlags.Static;

        if (hasReceiver && declaration.Signature.Parameters[0].Declarator.Modifiers.Any(m => m.MatchingKind == MatchingKeywordKind.Untagged))
        {
            symbol.Flags |= FunctionFlags.Untagged;
        }

        if (declaration.Signature.Identifier is QualifiedName qual && qual.Parts.Count >= 2)
        {
            symbol.Flags |= FunctionFlags.TraitScoped;
            var ifaceParts = new SymbolPart[qual.Parts.Count - 1];
            for (int i = 0; i < ifaceParts.Length; i++)
                ifaceParts[i] = ResolutionContext.GetSymbolName(qual.Parts[i]).Last;
            symbol.ExplicitTraitName = new SymbolName(ifaceParts);
        }

        var genParams = ResolveGenericParameters(declaration.Signature.Identifier, functionScope, symbol);

        var handle = ResolutionContext.GetHandle(symbol);

        symbol.Parameters = DiscoverFunctionParameters(declaration, functionScope, symbol, genParams);
        symbol.GenericParameters = genParams;
        ResolveFunctionBody(declaration.Body, functionScope, handle, handle);
    }

    /// <summary>
    /// Discovers a local function symbol, binds its scope, flags, generic parameters, parameters, and body.
    /// </summary>
    private LocalFunctionSymbol ResolveLocalFunctionDeclaration(FunctionDeclaration declaration, Scope enclosingScope, SymbolHandle? containingMethod)
    {
        var functionScope = context.CreateScope(enclosingScope);
        var symbolName = GetSpecialFunctionSymbolName(declaration);
        var symbol = context.CreateLocalFunctionSymbol(enclosingScope, symbolName, containingMethod, declaration);
        symbol.SpecialKind = declaration.SpecialKind;
        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            functionScope.IsSink = true;

        ResolutionContext.BindChildScope(enclosingScope, symbol, functionScope);
        context.RegisterSyntaxScope(declaration.Body, functionScope);

        symbol.Flags = ResolveFunctionFlags(declaration.Signature.Modifiers) | FunctionFlags.Static;

        var genParams = ResolveGenericParameters(declaration.Signature.Identifier, functionScope, symbol);

        var handle = ResolutionContext.GetHandle(symbol);

        symbol.Parameters = DiscoverFunctionParameters(declaration, functionScope, symbol, genParams);
        symbol.GenericParameters = genParams;
        ResolveFunctionBody(declaration.Body, functionScope, handle, handle);

        return symbol;
    }

    /// <summary>
    /// Discovers a property symbol, resolves its flags, explicit trait qualification, and getter/setter accessor bodies.
    /// </summary>
    private void ResolvePropertyDeclaration(MemberPropertyDeclaration declaration, Scope enclosingScope, SymbolHandle? containingType = null, NamespaceTrieNode? containingNamespace = null)
    {
        bool hasBacking = declaration.Body.Accessors.Count > 0;
        foreach (var a in declaration.Body.Accessors)
        {
            if (a.Body is not FunctionEmptyBody)
            {
                hasBacking = false;
                break;
            }
        }

        var rawPropName = context.GetScopedSymbolName(declaration.Identifier).Last;
        var propNamePart = GetGenericName(declaration.Identifier) is not null
            ? new SymbolPart(rawPropName.Text, 0, rawPropName.SyntaxContext)
            : rawPropName;

        var symbol = context.CreatePropertySymbol(enclosingScope, propNamePart, containingType, hasBacking, declaration);
        symbol.Flags = ResolveFunctionFlags(declaration.Modifiers);
        if (containingType is null && containingNamespace is not null)
        {
            symbol.ContainingNamespace = containingNamespace;
            symbol.Flags |= FunctionFlags.Static;
            containingNamespace.RegisterSymbol(symbol);
        }
        symbol.GetterFlags = symbol.Flags;
        symbol.SetterFlags = symbol.Flags;

        Scope propertyScope = enclosingScope;
        if (GetGenericName(declaration.Identifier) is not null)
        {
            propertyScope = context.CreateScope(enclosingScope);
            if (symbol.Name.IsWildcard || enclosingScope.IsSink)
                propertyScope.IsSink = true;
            context.RegisterSyntaxScope(declaration, propertyScope);
            symbol.GenericParameters = ResolveGenericParameters(declaration.Identifier, propertyScope, symbol);
        }

        if (declaration.Identifier is QualifiedName qual && qual.Parts.Count >= 2)
        {
            symbol.Flags |= FunctionFlags.TraitScoped;
            var ifaceParts = new SymbolPart[qual.Parts.Count - 1];
            for (int i = 0; i < ifaceParts.Length; i++)
                ifaceParts[i] = ResolutionContext.GetSymbolName(qual.Parts[i]).Last;
            symbol.ExplicitTraitName = new SymbolName(ifaceParts);
        }

        foreach (var accessor in declaration.Body.Accessors)
        {
            var accFlags = accessor.Modifiers.Count > 0 ? ResolveFunctionFlags(accessor.Modifiers) : symbol.Flags;
            if (containingType is null && containingNamespace is not null)
                accFlags |= FunctionFlags.Static;
            if (accessor.Kind == PropertyAccessorKind.Get)
                symbol.GetterFlags = accFlags;
            else if (accessor.Kind == PropertyAccessorKind.Set)
                symbol.SetterFlags = accFlags;

            Scope accessorScope = context.CreateScope(propertyScope);
            if (symbol.Name.IsWildcard || enclosingScope.IsSink)
                accessorScope.IsSink = true;

            context.RegisterSyntaxScope(accessor.Body, accessorScope);

            if (!symbol.Flags.HasFlag(FunctionFlags.Static))
            {
                var propHandle = ResolutionContext.GetHandle(symbol);
                var receiverParam = context.CreateParameterSymbol(
                    accessorScope,
                    new SymbolPart("this"),
                    propHandle,
                    accessor.Receiver);

                if (accessor.Receiver is { } explicitRecv)
                {
                    receiverParam.Flags = ResolveVariableFlags(explicitRecv.Declarator.Modifiers);
                }
                else
                {
                    receiverParam.SynthesizedReceiverKind = accessor.Kind == PropertyAccessorKind.Set
                        ? ReceiverKind.MutReference
                        : ReceiverKind.Reference;
                }

                var receiverHandle = ResolutionContext.GetHandle(receiverParam);
                if (accessor.Kind == PropertyAccessorKind.Get)
                    symbol.GetterReceiver = receiverHandle;
                else if (accessor.Kind == PropertyAccessorKind.Set)
                    symbol.SetterReceiver = receiverHandle;
            }

            if (accessor.Kind == PropertyAccessorKind.Set)
            {
                var valueParam = context.CreateParameterSymbol(
                    accessorScope,
                    new SymbolPart("value"),
                    ResolutionContext.GetHandle(symbol),
                    syntax: null);
                symbol.SetterValueParameter = ResolutionContext.GetHandle(valueParam);
            }

            ResolveFunctionBody(accessor.Body, accessorScope, ResolutionContext.GetHandle(symbol), containingMethod: null);
        }
    }

    /// <summary>
    /// Creates parameter symbols for each parameter declared in an <see cref="AttributeSignature"/>.
    /// </summary>
    private List<SymbolHandle> DiscoverParameters(AttributeSignature signature, Scope scope, SymbolHandle containingAttribute)
    {
        if (signature.Parameters is not null)
        {
            var list = new List<SymbolHandle>(signature.Parameters.Parameters.Count);

            foreach (var param in signature.Parameters.Parameters)
            {
                var symbol = context.CreateParameterSymbol(scope, context.GetScopedSymbolName(param.Declarator.Identifier).Last, containingAttribute, param);
                list.Add(ResolutionContext.GetHandle(symbol));
            }

            return list;
        }

        return [];
    }

    /// <summary>
    /// Creates parameter symbols for each parameter declared in a <see cref="FunctionSignature"/>.
    /// </summary>
    private List<SymbolHandle> DiscoverParameters(FunctionSignature signature, Scope scope, SymbolHandle containingFunction) =>
        DiscoverParameters(signature.Parameters, scope, containingFunction);

    /// <summary>
    /// Discovers parameters for a function declaration, promoting a single compile-time literal parameter on <c>literal</c> functions to a generic parameter.
    /// </summary>
    internal List<SymbolHandle> DiscoverFunctionParameters(
        FunctionDeclaration declaration,
        Scope functionScope,
        Symbol fnSymbol,
        List<SymbolHandle> genericParameters)
    {
        var fnHandle = ResolutionContext.GetHandle(fnSymbol);
        var paramsList = declaration.Signature.Parameters;

        return DiscoverParameters(paramsList, functionScope, fnHandle);
    }

    /// <summary>
    /// Maps a type keyword token (<c>int</c>, <c>float</c>, <c>str</c>, <c>char</c>) to its <see cref="CompileTimeLiteralKind"/>.
    /// </summary>
    internal static bool TryGetCompileTimeLiteralKind(Token token, out CompileTimeLiteralKind kind)
    {
        switch (token.MatchingKind)
        {
            case MatchingKeywordKind.Int:
                kind = CompileTimeLiteralKind.Int;
                return true;
            case MatchingKeywordKind.Float:
                kind = CompileTimeLiteralKind.Float;
                return true;
            case MatchingKeywordKind.Str:
                kind = CompileTimeLiteralKind.Str;
                return true;
            case MatchingKeywordKind.Char:
                kind = CompileTimeLiteralKind.Char;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    /// <summary>
    /// Converts a <see cref="CompileTimeLiteralKind"/> into the corresponding <see cref="GenericParameterKind"/>.
    /// </summary>
    internal static GenericParameterKind ToGenericParameterKind(CompileTimeLiteralKind kind) => kind switch
    {
        CompileTimeLiteralKind.Int => GenericParameterKind.Integer,
        CompileTimeLiteralKind.Float => GenericParameterKind.Float,
        CompileTimeLiteralKind.Str => GenericParameterKind.Str,
        CompileTimeLiteralKind.Char => GenericParameterKind.Char,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>
    /// Creates <see cref="ParameterSymbol"/> entries for a separated parameter syntax list and resolves their modifier flags.
    /// </summary>
    private List<SymbolHandle> DiscoverParameters(SeparatedSyntaxList<Parameter> parameters, Scope scope, SymbolHandle containingSymbol)
    {
        var list = new List<SymbolHandle>(parameters.Count);
        foreach (var param in parameters)
        {
            var symbol = context.CreateParameterSymbol(scope, context.GetScopedSymbolName(param.Declarator.Identifier).Last, containingSymbol, param);
            symbol.Flags = ResolveVariableFlags(param.Declarator.Modifiers, Accessibility.Private);
            list.Add(ResolutionContext.GetHandle(symbol));
        }

        return list;
    }


    /// <summary>
    /// Incrementally re-discovers local variables, labels, and nested block scopes for a single callable body.
    /// </summary>
    internal void RediscoverSingleBody(ResolutionContext ctx, SymbolHandle callableHandle, FunctionBlockBody body, Scope bodyScope)
    {
        context = ctx;
        bodyScope.ClearBodyLocals();
        context.RegisterSyntaxScope(body, bodyScope);
        ResolveFunctionBody(body, bodyScope, callableHandle, callableHandle.Kind == SymbolKind.Method ? callableHandle : null);
    }

    /// <summary>
    /// Resolves all local declarations and nested expression scopes within a block <see cref="FunctionBody"/>.
    /// </summary>
    private void ResolveFunctionBody(FunctionBody body, Scope scope, SymbolHandle containingSymbol, SymbolHandle? containingMethod)
    {
        if (body is not FunctionBlockBody block)
            return;

        foreach (var local in block.Locals)
            ResolveLocal(local, scope, containingSymbol, containingMethod);
    }

    /// <summary>
    /// Discovers one or more <see cref="FieldSymbol"/> entries (including tuple destructuring fields), resolving direct/extension accessibility and initializer expressions.
    /// </summary>
    private void ResolveFieldDeclaration(VariableDeclaration declaration, Scope scope, SymbolHandle containingType)
    {
        var (dirAcc, extAcc) = ResolveFieldAccessibility(declaration.Modifiers);
        var declarator = declaration.Declarator;
        if (declarator.Initializer?.Initializer is { } initExpr)
            DiscoverBlockExpressions(initExpr, scope, containingType, containingMethod: null);
        if (declarator.Identifier is TupleName tupleName)
        {
            foreach (var elem in tupleName.Elements)
            {
                var symbol = context.CreateFieldSymbol(scope, context.GetScopedSymbolName(elem).Last, containingType, declaration);
                symbol.DirectAccessibility = dirAcc;
                symbol.ExtensionAccessibility = extAcc;
                symbol.Flags = ResolveVariableFlags(declaration.Modifiers, dirAcc);
            }
        }
        else
        {
            var symbol = context.CreateFieldSymbol(scope, context.GetScopedSymbolName(declarator.Identifier).Last, containingType, declaration);
            symbol.DirectAccessibility = dirAcc;
            symbol.ExtensionAccessibility = extAcc;
            symbol.Flags = ResolveVariableFlags(declaration.Modifiers, dirAcc);
            symbol.IsVariadicPack = declarator.IsVariadic;
        }
    }

    /// <summary>
    /// Discovers one or more <see cref="LocalVariableSymbol"/> entries for a local variable declaration and records syntax references.
    /// </summary>
    private List<LocalVariableSymbol> ResolveLocalVariableDeclaration(VariableDeclaration declaration, Scope scope, SymbolHandle containingSymbol)
    {
        var symbols = new List<LocalVariableSymbol>();
        var declarator = declaration.Declarator;
        if (declarator.Identifier is TupleName tupleName)
        {
            for (int i = 0; i < tupleName.Elements.Count; i++)
            {
                var elem = tupleName.Elements[i];
                var symbol = context.CreateLocalVariableSymbol(scope, context.GetScopedSymbolName(elem).Last, containingSymbol, declaration);
                symbol.Flags = ResolveVariableFlags(declaration.Modifiers);
                if (tupleName.GetMutKeyword(i) is not null)
                    symbol.Flags |= VariableFlags.Mut;
                symbols.Add(symbol);
                context.ResolvedTree.AddReference(declaration, ResolutionContext.GetHandle(symbol));
            }
        }
        else
        {
            var symbol = context.CreateLocalVariableSymbol(scope, context.GetScopedSymbolName(declarator.Identifier).Last, containingSymbol, declaration);
            symbol.Flags = ResolveVariableFlags(declaration.Modifiers);
            symbols.Add(symbol);
            context.ResolvedTree.AddReference(declaration, ResolutionContext.GetHandle(symbol));
        }

        return symbols;
    }

    /// <summary>
    /// Discovers a local constant symbol and walks its value expression for nested scopes/blocks.
    /// </summary>
    private void ResolveLocalConstantDeclaration(ConstantDeclaration declaration, Scope scope, SymbolHandle containingSymbol, SymbolHandle? containingMethod)
    {
        var namePart = context.GetScopedSymbolName(declaration.Identifier).Last;
        var symbol = context.CreateConstantSymbol(scope, namePart, containingNamespace: null, declaration);
        symbol.Parent = containingSymbol;
        symbol.Flags = ResolveVariableFlags(declaration.Modifiers) | VariableFlags.Const;
        context.ResolvedTree.AddReference(declaration, ResolutionContext.GetHandle(symbol));
        DiscoverBlockExpressions(declaration.Value, scope, containingSymbol, containingMethod);
    }

    /// <summary>
    /// Dispatches symbol discovery and nested expression scope registration for a single <see cref="Local"/> statement or declaration.
    /// </summary>
    private void ResolveLocal(Local local, Scope scope, SymbolHandle containingSymbol, SymbolHandle? containingMethod)
    {
        switch (local)
        {
            case LocalLabelStatement label:
                context.CreateLabelSymbol(scope, context.GetScopedSymbolPart(label.Identifier), containingSymbol, label);
                break;
            case LocalAliasDeclaration declaration:
                ResolveLocalAliasDeclaration(declaration.Alias, scope, containingSymbol);
                break;
            case LocalExternUsingDirective externDirective:
                ResolveExternUsingDirective(externDirective.Directive, scope);
                break;
            case LocalUsingDirective directive:
                if (directive.Directive.IsGlobal)
                    context.Diagnostics.ReportGlobalDirectiveMustBeTopLevel(
                        directive.Directive.GlobalKeyword?.Span ?? directive.Directive.GetSpan() ?? default,
                        "using",
                        directive.Directive.GetSource());
                else
                    ResolveUsingDirective(directive.Directive, scope);
                break;
            case LocalAttributeDeclaration declaration:
                RegisterLocalAttribute(containingSymbol, ResolveLocalAttributeDeclaration(declaration.Attribute, scope, containingMethod));
                break;
            case LocalTypeDeclaration declaration:
                RegisterLocalType(containingSymbol, ResolveLocalTypeDeclaration(declaration.Type, scope, containingMethod));
                break;
            case LocalFunctionDeclaration declaration:
                RegisterLocalFunction(containingSymbol, ResolveLocalFunctionDeclaration(declaration.Function, scope, containingMethod));
                break;
            case LocalConstantDeclaration declaration:
                ResolveLocalConstantDeclaration(declaration.Declaration, scope, containingSymbol, containingMethod);
                break;
            case LocalLiteralMacroDeclaration litDecl:
                context.RegisterSyntaxScope(litDecl.LiteralMacro, scope);
                break;
            case LocalMacroDeclaration declaration:
                ResolveLocalMacroDeclaration(declaration.Macro, scope, containingMethod);
                break;
            case LocalProcMacroDeclaration declaration:
                ResolveLocalProcMacroDeclaration(declaration.ProcMacro, scope, containingMethod);
                break;
            case LocalVariableDeclarationStatement declaration:
                if (declaration.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                    DiscoverBlockExpressions(initExpr, scope, containingSymbol, containingMethod);
                ResolveLocalVariableDeclaration(declaration.Declaration, scope, containingSymbol);
                break;
            case LocalReturnStatement retStmt:
                if (retStmt.Statement.Expression is not null)
                    DiscoverBlockExpressions(retStmt.Statement.Expression, scope, containingSymbol, containingMethod);
                break;
            case LocalThrowStatement throwStmt:
                if (throwStmt.Statement.Expression is not null)
                    DiscoverBlockExpressions(throwStmt.Statement.Expression, scope, containingSymbol, containingMethod);
                break;
            case LocalYieldStatement yieldStmt:
                if (yieldStmt.Expression is not null)
                    DiscoverBlockExpressions(yieldStmt.Expression, scope, containingSymbol, containingMethod);
                break;
            case LocalExpressionStatement exprStmt:
                DiscoverBlockExpressions(exprStmt.Expression, scope, containingSymbol, containingMethod);
                break;
            case LocalConditionalDirectiveStatement condStmt:
                foreach (var br in condStmt.Branches)
                {
                    Scope branchScope = context.CreateScope(scope);
                    context.RegisterSyntaxScope(br, branchScope);
                    foreach (var inner in br.Statements)
                        ResolveLocal(inner, branchScope, containingSymbol, containingMethod);
                }
                break;
        }
    }

    /// <summary>
    /// Recursively traverses an expression to create and bind lexical scopes for block, conditional, loop, match, try/catch, and lambda expressions.
    /// </summary>
    private void DiscoverBlockExpressions(Expression? expr, Scope scope, SymbolHandle containingSymbol, SymbolHandle? containingMethod)
    {
        if (expr is null)
            return;

        if (expr is ConstExpression constExpr)
        {
            DiscoverBlockExpressions(constExpr.Body, scope, containingSymbol, containingMethod);
            return;
        }

        if (expr is BlockExpression block)
        {
            Scope blockScope = context.CreateScope(scope);
            context.RegisterSyntaxScope(block, blockScope);

            foreach (var child in block.Locals)
                ResolveLocal(child, blockScope, containingSymbol, containingMethod);

            DiscoverBlockExpressions(block.FinalExpression, blockScope, containingSymbol, containingMethod);
            return;
        }

        if (expr is BinaryExpression bin)
        {
            DiscoverBlockExpressions(bin.LeftExpression, scope, containingSymbol, containingMethod);
            DiscoverBlockExpressions(bin.RightExpression, scope, containingSymbol, containingMethod);
        }
        else if (expr is ParenthesizedExpression paren)
        {
            DiscoverBlockExpressions(paren.Expression, scope, containingSymbol, containingMethod);
        }
        else if (expr is NameofExpression nameofExpr)
        {
            DiscoverBlockExpressions(nameofExpr.Argument, scope, containingSymbol, containingMethod);
        }
        else if (expr is UnaryExpression unary)
        {
            DiscoverBlockExpressions(unary.Operand, scope, containingSymbol, containingMethod);
        }
        else if (expr is CallExpression call)
        {
            DiscoverBlockExpressions(call.Callee, scope, containingSymbol, containingMethod);
            foreach (var arg in call.Arguments)
                DiscoverBlockExpressions(arg, scope, containingSymbol, containingMethod);
        }
        else if (expr is AssignmentExpression assign)
        {
            DiscoverBlockExpressions(assign.LhsExpression, scope, containingSymbol, containingMethod);
            DiscoverBlockExpressions(assign.RhsExpression, scope, containingSymbol, containingMethod);
        }
        else if (expr is IfExpression ifExpr)
        {
            Scope ifScope = ifExpr.Declaration is not null ? context.CreateScope(scope) : scope;
            if (ifExpr.Declaration is not null)
            {
                context.RegisterSyntaxScope(ifExpr, ifScope);
                if (ifExpr.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                    DiscoverBlockExpressions(initExpr, ifScope, containingSymbol, containingMethod);
                ResolveLocalVariableDeclaration(ifExpr.Declaration, ifScope, containingSymbol);
            }

            DiscoverBlockExpressions(ifExpr.Condition, ifScope, containingSymbol, containingMethod);

            var isBindings = new List<IsExpression>();
            CollectConditionIsBindings(ifExpr.Condition, isBindings);
            Scope thenScope = ifScope;
            if (isBindings.Count > 0)
            {
                thenScope = context.CreateScope(ifScope);
                context.RegisterSyntaxScope(ifExpr.ThenExpression, thenScope);
                foreach (var isBind in isBindings)
                {
                    if (isBind.PatternBinding is { } bindTok)
                    {
                        var bindSym = context.CreateLocalVariableSymbol(thenScope, context.GetScopedSymbolPart(bindTok), containingSymbol, null);
                        context.ResolvedTree.AddReference(isBind, ResolutionContext.GetHandle(bindSym));
                    }
                }
            }

            DiscoverBlockExpressions(ifExpr.ThenExpression, thenScope, containingSymbol, containingMethod);
            if (ifExpr.ElseExpression is not null)
                DiscoverBlockExpressions(ifExpr.ElseExpression.Expression, ifScope, containingSymbol, containingMethod);
        }
        else if (expr is ElseExpression elseExpr)
        {
            DiscoverBlockExpressions(elseExpr.Expression, scope, containingSymbol, containingMethod);
        }
        else if (expr is TupleExpression tuple)
        {
            DiscoverExpressionList(tuple.Arguments, scope, containingSymbol, containingMethod);
        }
        else if (expr is MemberAccessExpression member)
        {
            DiscoverBlockExpressions(member.Expression, scope, containingSymbol, containingMethod);
        }
        else if (expr is IndexExpression index)
        {
            DiscoverBlockExpressions(index.Expression, scope, containingSymbol, containingMethod);
            DiscoverExpressionList(index.Arguments, scope, containingSymbol, containingMethod);
        }
        else if (expr is GenericIndexExpression genIndex)
        {
            DiscoverBlockExpressions(genIndex.Expression, scope, containingSymbol, containingMethod);
        }
        else if (expr is PackIndexExpression packIndex)
        {
            DiscoverBlockExpressions(packIndex.Expression, scope, containingSymbol, containingMethod);
            DiscoverBlockExpressions(packIndex.IndexExpression, scope, containingSymbol, containingMethod);
        }
        else if (expr is ObjectInitializerExpression objInit)
        {
            DiscoverExpressionList(objInit.AllocationArguments, scope, containingSymbol, containingMethod);
            DiscoverTypeInitializer(objInit.Initializer, scope, containingSymbol, containingMethod);
        }
        else if (expr is ConstructorCallExpression ctor)
        {
            DiscoverExpressionList(ctor.AllocationArguments, scope, containingSymbol, containingMethod);
            DiscoverExpressionList(ctor.Arguments, scope, containingSymbol, containingMethod);
            if (ctor.Type is ModifiedType { Modifier: ArrayTypeModifier arrMod })
                DiscoverExpressionList(arrMod.Sizes, scope, containingSymbol, containingMethod);
            DiscoverTypeInitializer(ctor.WithClause?.Initializer, scope, containingSymbol, containingMethod);
        }
        else if (expr is ArrayCreationExpression arr)
        {
            DiscoverExpressionList(arr.AllocationArguments, scope, containingSymbol, containingMethod);
            DiscoverExpressionList(arr.Sizes, scope, containingSymbol, containingMethod);
            DiscoverTypeInitializer(arr.Initializer, scope, containingSymbol, containingMethod);
            DiscoverTypeInitializer(arr.WithClause?.Initializer, scope, containingSymbol, containingMethod);
        }
        else if (expr is CollectionExpression collection)
        {
            DiscoverExpressionList(collection.Expressions, scope, containingSymbol, containingMethod);
            foreach (var modifier in collection.Modifiers)
            {
                if (modifier is CollectionConstructorModifier ctorMod)
                    DiscoverExpressionList(ctorMod.Arguments, scope, containingSymbol, containingMethod);
            }
        }
        else if (expr is VariantCreationExpression variant)
        {
            DiscoverBlockExpressions(variant.Target, scope, containingSymbol, containingMethod);
            DiscoverTypeInitializer(variant.Initializer, scope, containingSymbol, containingMethod);
        }
        else if (expr is MultiTermExpression multiTerm)
        {
            DiscoverExpressionList(multiTerm.Terms, scope, containingSymbol, containingMethod);
        }
        else if (expr is MatchExpression match)
        {
            DiscoverBlockExpressions(match.Expression, scope, containingSymbol, containingMethod);
            foreach (var arm in match.Arms)
            {
                var armScope = context.CreateScope(scope);
                context.RegisterSyntaxScope(arm, armScope);
                DiscoverBlockExpressions(arm.Expression, armScope, containingSymbol, containingMethod);
            }
        }
        else if (expr is AsExpression asExpr)
        {
            DiscoverBlockExpressions(asExpr.Expression, scope, containingSymbol, containingMethod);
        }
        else if (expr is IsExpression isExpr)
        {
            DiscoverBlockExpressions(isExpr.Expression, scope, containingSymbol, containingMethod);
        }
        else if (expr is TypeAsExpression or TypeExpression)
        {
        }
        else if (expr is WhileExpression whileExpr)
        {
            Scope whileScope = whileExpr.Declaration is not null ? context.CreateScope(scope) : scope;
            if (whileExpr.Declaration is not null)
            {
                context.RegisterSyntaxScope(whileExpr, whileScope);
                if (whileExpr.Declaration.Declarator.Initializer?.Initializer is { } initExpr)
                    DiscoverBlockExpressions(initExpr, whileScope, containingSymbol, containingMethod);
                ResolveLocalVariableDeclaration(whileExpr.Declaration, whileScope, containingSymbol);
            }

            DiscoverBlockExpressions(whileExpr.Condition, whileScope, containingSymbol, containingMethod);
            DiscoverBlockExpressions(whileExpr.Body, whileScope, containingSymbol, containingMethod);
        }
        else if (expr is ForExpression forExpr)
        {
            var forScope = context.CreateScope(scope);
            context.RegisterSyntaxScope(forExpr, forScope);
            DiscoverBlockExpressions(forExpr.Collection, scope, containingSymbol, containingMethod);
            if (forExpr.Declaration is not null)
            {
                ResolveLocalVariableDeclaration(forExpr.Declaration, forScope, containingSymbol);
            }
            if (forExpr.VariableExpression is not null)
            {
                DiscoverBlockExpressions(forExpr.VariableExpression, scope, containingSymbol, containingMethod);
            }
            DiscoverBlockExpressions(forExpr.Body, forScope, containingSymbol, containingMethod);
        }
        else if (expr is TryExpression tryExpr)
        {
            DiscoverBlockExpressions(tryExpr.TryBlock, scope, containingSymbol, containingMethod);
            foreach (var catchClause in tryExpr.CatchClauses)
            {
                var catchScope = context.CreateScope(scope);
                context.RegisterSyntaxScope(catchClause, catchScope);
                if (catchClause.VariableIdentifier is { } varId && varId.Value != "_")
                {
                    var varPart = context.GetScopedSymbolPart(varId);
                    context.CreateLocalVariableSymbol(catchScope, varPart, containingSymbol, null);
                }
                DiscoverBlockExpressions(catchClause.Block, catchScope, containingSymbol, containingMethod);
            }
            if (tryExpr.FinallyClause is { } finallyClause)
            {
                DiscoverBlockExpressions(finallyClause.Block, scope, containingSymbol, containingMethod);
            }
        }
        else if (expr is LambdaExpression lambda)
        {
            Scope lambdaScope = context.CreateScope(scope);
            context.RegisterSyntaxScope(lambda, lambdaScope);

            foreach (var p in lambda.Parameters)
            {
                var paramPart = context.GetScopedSymbolName(p.Identifier).Last;
                context.CreateParameterSymbol(lambdaScope, paramPart, containingSymbol, null);
            }

            if (lambda.Body is BlockExpression lambdaBlock)
            {
                Scope blockScope = context.CreateScope(lambdaScope);
                context.RegisterSyntaxScope(lambdaBlock, blockScope);

                foreach (var child in lambdaBlock.Locals)
                    ResolveLocal(child, blockScope, containingSymbol, containingMethod);

                DiscoverBlockExpressions(lambdaBlock.FinalExpression, blockScope, containingSymbol, containingMethod);
            }
            else
            {
                DiscoverBlockExpressions(lambda.Body, lambdaScope, containingSymbol, containingMethod);
            }
        }
    }

    /// <summary>
    /// Traverses expressions inside a <see cref="TypeInitializer"/> for nested scopes and local declarations.
    /// </summary>
    private void DiscoverTypeInitializer(TypeInitializer? initializer, Scope scope, SymbolHandle containingSymbol, SymbolHandle? containingMethod)
    {
        if (initializer is not null)
            DiscoverExpressionList(initializer.Expressions, scope, containingSymbol, containingMethod);
    }

    /// <summary>
    /// Traverses each expression in a <see cref="SeparatedSyntaxList{Expression}"/> for nested scopes and local declarations.
    /// </summary>
    private void DiscoverExpressionList(SeparatedSyntaxList<Expression>? list, Scope scope, SymbolHandle containingSymbol, SymbolHandle? containingMethod)
    {
        if (list is null)
            return;

        foreach (var item in list)
            DiscoverBlockExpressions(item, scope, containingSymbol, containingMethod);
    }



    /// <summary>
    /// Registers a <see cref="LocalFunctionSymbol"/> on its owning function or method symbol.
    /// </summary>
    private void RegisterLocalFunction(SymbolHandle owner, LocalFunctionSymbol local)
    {
        if (owner.Kind is SymbolKind.Function)
            context.GetFunctionSymbol(owner)?.LocalFunctions.Add(ResolutionContext.GetHandle(local));
        else if (owner.Kind is SymbolKind.Method)
            context.GetMethodSymbol(owner)?.LocalFunctions.Add(ResolutionContext.GetHandle(local));
    }

    /// <summary>
    /// Registers a <see cref="LocalAttributeSymbol"/> on its owning function or method symbol.
    /// </summary>
    private void RegisterLocalAttribute(SymbolHandle owner, LocalAttributeSymbol local)
    {
        if (owner.Kind is SymbolKind.Function)
            context.GetFunctionSymbol(owner)?.LocalFunctions.Add(ResolutionContext.GetHandle(local));
        else if (owner.Kind is SymbolKind.Method)
            context.GetMethodSymbol(owner)?.LocalFunctions.Add(ResolutionContext.GetHandle(local));
    }

    /// <summary>
    /// Registers a <see cref="LocalTypeSymbol"/> on its owning function or method symbol.
    /// </summary>
    private void RegisterLocalType(SymbolHandle owner, LocalTypeSymbol local)
    {
        if (owner.Kind is SymbolKind.Function)
            context.GetFunctionSymbol(owner)?.LocalTypes.Add(ResolutionContext.GetHandle(local));
        else if (owner.Kind is SymbolKind.Method)
            context.GetMethodSymbol(owner)?.LocalTypes.Add(ResolutionContext.GetHandle(local));
    }

    /// <summary>
    /// Creates generic parameter symbols from the trailing <see cref="GenericName"/> of <paramref name="name"/>, if any.
    /// </summary>
    private static void CollectConditionIsBindings(Expression condition, List<IsExpression> results)
    {
        switch (condition)
        {
            case IsExpression isExpr when isExpr.PatternBinding is not null:
                results.Add(isExpr);
                break;
            case ParenthesizedExpression paren:
                CollectConditionIsBindings(paren.Expression, results);
                break;
            case BinaryExpression bin when bin.OperatorToken.Kind == TokenKind.AmpersandAmpersand:
                CollectConditionIsBindings(bin.LeftExpression, results);
                CollectConditionIsBindings(bin.RightExpression, results);
                break;
        }
    }

    private List<SymbolHandle> ResolveGenericParameters(NamedSyntax name, Scope scope, Symbol genericSymbol)
    {
        var genericName = GetGenericName(name);

        if (genericName is null)
            return [];

        return ResolveGenericParametersFromList(genericName.GenericParameters, scope, genericSymbol);
    }

    /// <summary>
    /// Creates <see cref="GenericParameterSymbol"/> entries for a syntax list of generic parameters.
    /// </summary>
    private List<SymbolHandle> ResolveGenericParametersFromList(SeparatedSyntaxList<GenericParameterSyntax> list, Scope scope, Symbol genericSymbol)
    {
        var genericParameters = new List<SymbolHandle>(list.Count);

        foreach (var genericParameter in list)
        {
            var symbol = context.CreateGenericParameterSymbol(scope, context.GetScopedSymbolPart(genericParameter.Identifier), genericSymbol, genericParameter.Kind, genericParameter.IsVariadic, genericParameter);
            symbol.Variance = genericParameter.Variance;
            genericParameters.Add(ResolutionContext.GetHandle(symbol));
        }

        return genericParameters;
    }

    /// <summary>
    /// Resolves a field's direct and extension accessibility pair from its modifier tokens (splitting around <c>ext</c> when present).
    /// </summary>
    public static (Accessibility Direct, Accessibility Extension) ResolveFieldAccessibility(IReadOnlyList<Token> modifiers)
    {
        int extIndex = -1;
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind == MatchingKeywordKind.Ext)
            {
                extIndex = i;
                break;
            }
        }

        if (extIndex < 0)
        {
            foreach (var mod in modifiers)
            {
                if (mod.MatchingKind == MatchingKeywordKind.Public)
                    return (Accessibility.Public, Accessibility.Public);
                if (mod.MatchingKind == MatchingKeywordKind.Internal)
                    return (Accessibility.Internal, Accessibility.Internal);
                if (mod.MatchingKind == MatchingKeywordKind.Protected)
                    return (Accessibility.Protected, Accessibility.Protected);
                if (mod.MatchingKind == MatchingKeywordKind.Private)
                    return (Accessibility.Private, Accessibility.Private);
            }
            return (Accessibility.Private, Accessibility.Private);
        }

        Accessibility direct = Accessibility.Private;
        for (int i = 0; i < extIndex; i++)
        {
            var kind = modifiers[i].MatchingKind;
            if (kind == MatchingKeywordKind.Public) direct = Accessibility.Public;
            else if (kind == MatchingKeywordKind.Internal) direct = Accessibility.Internal;
            else if (kind == MatchingKeywordKind.Protected) direct = Accessibility.Protected;
            else if (kind == MatchingKeywordKind.Private) direct = Accessibility.Private;
        }

        Accessibility? ext = null;
        for (int i = extIndex + 1; i < modifiers.Count; i++)
        {
            var kind = modifiers[i].MatchingKind;
            if (kind == MatchingKeywordKind.Public) ext = Accessibility.Public;
            else if (kind == MatchingKeywordKind.Internal) ext = Accessibility.Internal;
            else if (kind == MatchingKeywordKind.Protected) ext = Accessibility.Protected;
            else if (kind == MatchingKeywordKind.Private) ext = Accessibility.Private;
        }

        if (ext is null)
        {
            ext = (direct == Accessibility.Internal) ? Accessibility.Public : Accessibility.Internal;
        }

        return (direct, ext.Value);
    }

    /// <summary>
    /// Gets or declares the <see cref="NamespaceTrieNode"/> corresponding to <paramref name="name"/> under <paramref name="containingNamespace"/>.
    /// </summary>
    private static NamespaceTrieNode GetOrDeclareNamespace(NamespaceTrieNode containingNamespace, NamedSyntax name)
    {
        return name switch
        {
            SimpleName simpleName => ResolutionContext.GetOrDeclareNamespace(containingNamespace, new SymbolPart(simpleName.Name)),
            GenericName => containingNamespace,
            QualifiedName qualifiedName => GetOrDeclareQualifiedNamespace(containingNamespace, qualifiedName),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    /// <summary>
    /// Resolves the declaring namespace for a type or attribute, navigating from the global namespace when <paramref name="name"/> is qualified.
    /// </summary>
    private NamespaceTrieNode GetDeclaredTypeNamespace(NamedSyntax name, NamespaceTrieNode containingNamespace)
    {
        if (name is not QualifiedName qualifiedName || qualifiedName.Parts.Count < 2)
            return containingNamespace;

        NamespaceTrieNode current = context.GlobalNamespace;

        for (int index = 0; index < qualifiedName.Parts.Count - 1; index++)
            current = GetOrDeclareNamespace(current, qualifiedName.Parts[index]);

        return current;
    }

    /// <summary>
    /// Walks each segment of a <see cref="QualifiedName"/> to get or declare nested namespace nodes.
    /// </summary>
    private static NamespaceTrieNode GetOrDeclareQualifiedNamespace(NamespaceTrieNode containingNamespace, QualifiedName name)
    {
        NamespaceTrieNode current = containingNamespace;

        foreach (var part in name.Parts)
            current = GetOrDeclareNamespace(current, part);

        return current;
    }

    /// <summary>
    /// Extracts the <see cref="GenericName"/> from <paramref name="name"/> or its rightmost qualified part, or <c>null</c> if non-generic.
    /// </summary>
    private static GenericName? GetGenericName(NamedSyntax name)
    {
        return name switch
        {
            GenericName genericName => genericName,
            QualifiedName qualifiedName when qualifiedName.Parts.Count > 0 => GetGenericName(qualifiedName.Parts[^1]),
            _ => null
        };
    }

    /// <summary>
    /// Converts a syntax <see cref="Maho.TypeKind"/> value to the resolution <see cref="TypeKind"/>.
    /// </summary>
    private static TypeKind ToResolutionTypeKind(Maho.TypeKind kind)
    {
        return kind switch
        {
            Maho.TypeKind.Struct => TypeKind.Struct,
            Maho.TypeKind.Class => TypeKind.Class,
            Maho.TypeKind.Trait => TypeKind.Trait,
            Maho.TypeKind.Attribute => TypeKind.Attribute,
            Maho.TypeKind.Union => TypeKind.Union,
            Maho.TypeKind.Enum => TypeKind.Enum,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    /// <summary>
    /// Computes <see cref="TypeFlags"/> from modifier tokens and default sealing/closing rules for <paramref name="typeKind"/>.
    /// </summary>
    private static TypeFlags ResolveTypeFlags(IReadOnlyList<Token> modifiers, TypeKind typeKind)
    {
        var flags = typeKind == TypeKind.Trait ? TypeFlags.Closed : TypeFlags.Sealed;
        if (typeKind == TypeKind.Class)
            flags |= TypeFlags.Managed;

        foreach (var mod in modifiers)
        {
            if (mod.MatchingKind == MatchingKeywordKind.Unsealed)
            {
                flags &= ~(TypeFlags.Sealed | TypeFlags.Closed);
                continue;
            }

            if (mod.MatchingKind == MatchingKeywordKind.Closed)
            {
                flags = (flags & ~TypeFlags.Sealed) | TypeFlags.Closed;
                continue;
            }

            flags |= mod.MatchingKind switch
            {
                MatchingKeywordKind.Public => TypeFlags.Public,
                MatchingKeywordKind.Internal => TypeFlags.Internal,
                MatchingKeywordKind.Private => TypeFlags.Private,
                MatchingKeywordKind.Protected => TypeFlags.Protected,
                MatchingKeywordKind.Unsafe => TypeFlags.Unsafe,
                MatchingKeywordKind.Static => TypeFlags.Static,
                MatchingKeywordKind.Partial => TypeFlags.Partial,
                MatchingKeywordKind.Untagged => TypeFlags.Untagged,
                MatchingKeywordKind.NonInherit => TypeFlags.NonInherit,
                MatchingKeywordKind.Const => TypeFlags.Const,
                MatchingKeywordKind.ConstOnly => TypeFlags.Const | TypeFlags.ConstOnly,
                MatchingKeywordKind.Managed => TypeFlags.Managed,
                _ => TypeFlags.None
            };
        }

        return flags;
    }

    /// <summary>
    /// Computes <see cref="AttributeFlags"/> from an attribute declaration's modifier tokens.
    /// </summary>
    private static AttributeFlags ResolveAttributeFlags(IReadOnlyList<Token> modifiers)
    {
        var flags = AttributeFlags.None;

        foreach (var mod in modifiers)
        {
            flags |= mod.MatchingKind switch
            {
                MatchingKeywordKind.Public => AttributeFlags.Public,
                MatchingKeywordKind.Internal => AttributeFlags.Internal,
                MatchingKeywordKind.Intrinsic => AttributeFlags.Intrinsic,
                MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly => AttributeFlags.Const,
                _ => AttributeFlags.None
            };
        }

        return flags;
    }

    /// <summary>
    /// Computes <see cref="VariableFlags"/> from modifier tokens and an optional pre-resolved direct accessibility.
    /// </summary>
    private static VariableFlags ResolveVariableFlags(IReadOnlyList<Token> modifiers, Accessibility? directAccessibility = null)
    {
        var flags = VariableFlags.None;

        foreach (var mod in modifiers)
        {
            flags |= mod.MatchingKind switch
            {
                MatchingKeywordKind.Static => VariableFlags.Static,
                MatchingKeywordKind.Const => VariableFlags.Const | VariableFlags.Static,
                MatchingKeywordKind.Readonly => VariableFlags.Readonly,
                MatchingKeywordKind.Mut => VariableFlags.Mut,
                _ => VariableFlags.None
            };
        }

        if (directAccessibility is not null)
        {
            flags |= directAccessibility.Value switch
            {
                Accessibility.Public => VariableFlags.Public,
                Accessibility.Internal => VariableFlags.Internal,
                Accessibility.Protected => VariableFlags.Protected,
                _ => VariableFlags.Private
            };
        }
        else
        {
            foreach (var mod in modifiers)
            {
                flags |= mod.MatchingKind switch
                {
                    MatchingKeywordKind.Public => VariableFlags.Public,
                    MatchingKeywordKind.Internal => VariableFlags.Internal,
                    MatchingKeywordKind.Private => VariableFlags.Private,
                    MatchingKeywordKind.Protected => VariableFlags.Protected,
                    _ => VariableFlags.None
                };
            }
        }

        return flags;
    }

    /// <summary>
    /// Computes <see cref="FunctionFlags"/> from a callable's modifier tokens.
    /// </summary>
    private static FunctionFlags ResolveFunctionFlags(IReadOnlyList<Token> modifiers)
    {
        var flags = FunctionFlags.None;

        foreach (var mod in modifiers)
        {
            flags |= mod.MatchingKind switch
            {
                MatchingKeywordKind.Public => FunctionFlags.Public,
                MatchingKeywordKind.Private => FunctionFlags.Private,
                MatchingKeywordKind.Protected => FunctionFlags.Protected,
                MatchingKeywordKind.Internal => FunctionFlags.Internal,
                MatchingKeywordKind.Static => FunctionFlags.Static,
                MatchingKeywordKind.Virtual => FunctionFlags.Virtual,
                MatchingKeywordKind.Override => FunctionFlags.Override,
                MatchingKeywordKind.Unsafe => FunctionFlags.Unsafe,
                MatchingKeywordKind.UnsafeOnly => FunctionFlags.UnsafeOnly,
                MatchingKeywordKind.Partial => FunctionFlags.Partial,
                MatchingKeywordKind.Const => FunctionFlags.Const,
                MatchingKeywordKind.ConstOnly => FunctionFlags.Const | FunctionFlags.ConstOnly,
                MatchingKeywordKind.Extern => FunctionFlags.Extern,
                _ => FunctionFlags.None
            };
        }

        return flags;
    }

    /// <summary>
    /// Computes the <see cref="SymbolPart"/> for a function declaration, incrementing arity by 1 for <c>literal</c> functions whose single parameter promotes to a compile-time literal generic parameter.
    /// </summary>
    private SymbolPart GetSpecialFunctionSymbolName(FunctionDeclaration declaration)
    {
        return context.GetScopedSymbolName(declaration.Signature.Identifier).Last;
    }
}
