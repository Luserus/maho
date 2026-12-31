using System.Collections.Generic;
using System.Linq;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Resolution Pass 1: Symbol Discovery.
/// <para>
/// Walks all compilation units in the project syntax trees to discover and declare top-level and nested symbols
/// (namespaces, classes, structs, traits, enums, sum types, methods, fields, properties, functions, and macros).
/// Constructs the lexical <see cref="Scope"/> hierarchy, populates symbol tables, and binds syntax nodes to their scopes.
/// </para>
/// </summary>
internal sealed partial class SymbolDiscoveryPass : ResolutionPass
{
    private ResolutionContext context = null!;
    private SyntaxTree? currentTree;

    /// <summary>
    /// Executes symbol discovery across all syntax trees in the compilation.
    /// </summary>
    /// <param name="context">The shared compilation resolution context.</param>
    public override void Resolve(ResolutionContext context)
    {
        this.context = context;

        if (context.Options?.GlobalAliases is { Count: > 0 } globalAliases)
        {
            context.CurrentTreeFilePath = context.Options?.ProjectFilePath ?? "<global-aliases>";
            RegisterGlobalAliases(globalAliases);
        }

        List<SyntaxTree> topLevelTrees = [];
        foreach (var tree in context.SyntaxTrees)
        {
            if (tree.Root is CompilationUnit unit && unit.EnablesTopLevelStatements)
                topLevelTrees.Add(tree);
        }

        if (topLevelTrees.Count > 1)
        {
            foreach (var tree in topLevelTrees)
            {
                var unit = (CompilationUnit)tree.Root;
                TextSpan? span = null;
                foreach (var pragma in unit.Pragmas)
                {
                    if (pragma.Name.Value == "toplevel" && pragma.Value.Value == "enable")
                    {
                        span = pragma.HashToken.Span;
                        break;
                    }
                }
                span ??= unit.EndToken.Span;

                if (!context.Diagnostics.Diagnostics.Any(d =>
                        d.DiagnosticCode == "MH0161" &&
                        ReferenceEquals(d.Source, tree.SourceText)))
                {
                    context.Diagnostics.ReportMultipleTopLevelSources(span.Value, tree.SourceText);
                }
            }
        }

        // Pre-pass: register all file-header global usings across the compilation so file order never matters.
        foreach (var tree in context.SyntaxTrees)
        {
            currentTree = tree;
            context.CurrentTreeFilePath = tree.FilePath;
            foreach (var usingDirective in tree.Root.Usings)
            {
                if (usingDirective.IsGlobal)
                    ResolveUsingDirective(usingDirective, context.GlobalScope);
            }
        }

        foreach (var tree in context.SyntaxTrees)
        {
            currentTree = tree;
            context.CurrentTreeFilePath = tree.FilePath;
            ResolveCompilationUnit(tree.Root, topLevelTrees.Count == 1);
        }
        currentTree = null;
        context.CurrentTreeFilePath = null;
    }

    /// <summary>
    /// Parses and registers global alias declarations configured on the compilation options.
    /// </summary>
    private void RegisterGlobalAliases(IReadOnlyDictionary<string, string> globalAliases)
    {
        foreach (var (aliasName, target) in globalAliases)
        {
            string aliasSource = $"alias {aliasName} = {target};";
            var text = new SourceText(aliasSource, context.Options?.ProjectFilePath ?? "<global-aliases>");
            var dm = new DiagnosticsManager(text);
            var lexer = new Lexer(text, dm);
            lexer.Lex();
            var parser = new Parser(text, dm);
            var unit = parser.Parse(lexer.Tokens);

            if (dm.Diagnostics.Count > 0)
            {
                foreach (var diag in dm.Diagnostics)
                    context.Diagnostics?.Report(diag);

                continue;
            }

            if (unit.Members.Count > 0 && unit.Members[0] is TopLevelAliasDeclaration topAlias)
            {
                var symbol = ResolveTopLevelAliasDeclaration(topAlias.Alias, context.GlobalScope, context.GlobalNamespace);
                symbol.IsGlobalAlias = true;
            }
        }
    }

    /// <summary>
    /// Creates a file scope for <paramref name="unit"/>, resolves its using directives, optionally creates synthetic <c>&lt;ModuleInit&gt;</c>, and discovers top-level members.
    /// </summary>
    private void ResolveCompilationUnit(CompilationUnit unit, bool allowModuleInit)
    {
        var fileScope = context.CreateScope(context.GlobalScope);
        context.RegisterSyntaxScope(unit, fileScope);

        foreach (var externUsing in unit.ExternUsings)
            ResolveExternUsingDirective(externUsing, fileScope);

        foreach (var usingDirective in unit.Usings)
        {
            if (!usingDirective.IsGlobal)
                ResolveUsingDirective(usingDirective, fileScope);
        }

        foreach (var modAttrList in unit.ModuleAttributes)
        {
            foreach (var app in modAttrList.Attributes)
                context.ModuleAttributes.Add((app, fileScope));
        }

        FunctionSymbol? moduleInit = null;
        SymbolHandle moduleInitHandle = default;
        var moduleInitScope = fileScope;

        if (unit.EnablesTopLevelStatements && allowModuleInit)
        {
            moduleInitScope = context.CreateScope(fileScope);
            moduleInit = context.CreateFunctionSymbol(fileScope, new SymbolPart("<ModuleInit>"), context.GlobalNamespace, syntax: null, out moduleInitHandle);
            moduleInit.SpecialKind = SpecialFunctionKind.ModuleInit;
            ResolutionContext.BindChildScope(fileScope, moduleInitHandle, moduleInitScope);
        }

        ResolveTopLevelScope(unit.Members, fileScope, context.GlobalNamespace, moduleInit, moduleInitHandle, moduleInitScope);
    }

    /// <summary>
    /// Iterates through top-level declarations/statements in a scope, tracking the active namespace.
    /// </summary>
    private NamespaceTrieNode ResolveTopLevelScope(IReadOnlyList<TopLevel> members, Scope scope, NamespaceTrieNode containingNamespace,
                                                   FunctionSymbol? moduleInit, SymbolHandle moduleInitHandle, Scope moduleInitScope)
    {
        var currentNamespace = containingNamespace;

        foreach (var member in members)
            currentNamespace = ResolveTopLevel(member, scope, currentNamespace, moduleInit, moduleInitHandle, moduleInitScope);

        return currentNamespace;
    }

    /// <summary>
    /// Dispatches symbol discovery for a single top-level declaration or statement and returns the resulting active namespace.
    /// </summary>
    private NamespaceTrieNode ResolveTopLevel(TopLevel topLevel, Scope scope, NamespaceTrieNode containingNamespace,
                                              FunctionSymbol? moduleInit, SymbolHandle moduleInitHandle, Scope moduleInitScope)
    {
        switch (topLevel)
        {
            case NamespaceDeclaration declaration:
                return ResolveNamespaceDeclaration(declaration, scope, containingNamespace, moduleInit, moduleInitHandle, moduleInitScope);
            case TopLevelBlockDeclaration block:
                {
                    Scope blockScope = context.CreateScope(scope);
                    context.RegisterSyntaxScope(block, blockScope);
                    ResolveTopLevelScope(block.Members, blockScope, containingNamespace, HasGlobalModifier(block) ? null : moduleInit, moduleInitHandle, moduleInitScope);
                    return containingNamespace;
                }
            case TopLevelExternUsingDirective externDirective:
                ResolveExternUsingDirective(externDirective.Directive, scope);
                return containingNamespace;
            case TopLevelUsingDirective directive:
                if (directive.Directive.IsGlobal)
                {
                    if (containingNamespace != context.GlobalNamespace)
                        context.Diagnostics.ReportGlobalDirectiveMustBeTopLevel(
                            directive.Directive.GlobalKeyword?.Span ?? directive.Directive.GetSpan() ?? default,
                            "using",
                            directive.Directive.GetSource());
                    else
                        ResolveUsingDirective(directive.Directive, context.GlobalScope);
                }
                else
                {
                    ResolveUsingDirective(directive.Directive, scope);
                }
                return containingNamespace;
            case TopLevelAttributeDeclaration declaration:
                ResolveTopLevelAttributeDeclaration(declaration.Attribute, scope, containingNamespace);
                return containingNamespace;
            case TopLevelTypeDeclaration declaration:
                ResolveTopLevelTypeDeclaration(declaration.Type, scope, containingNamespace);
                return containingNamespace;
            case TopLevelExtensionDeclaration declaration:
                ResolveTopLevelExtensionDeclaration(declaration.Extension, scope, containingNamespace);
                return containingNamespace;
            case TopLevelLiteralMacroDeclaration litDecl:
                context.RegisterSyntaxScope(litDecl.LiteralMacro, scope);
                return containingNamespace;
            case TopLevelMacroDeclaration declaration:
                ResolveTopLevelMacroDeclaration(declaration.Macro, scope, containingNamespace);
                return containingNamespace;
            case TopLevelProcMacroDeclaration declaration:
                ResolveTopLevelProcMacroDeclaration(declaration.ProcMacro, scope, containingNamespace);
                return containingNamespace;
            case TopLevelAliasDeclaration declaration:
                ResolveTopLevelAliasDeclaration(declaration.Alias, scope, containingNamespace);
                return containingNamespace;
            case TopLevelFunctionDeclaration declaration:
                ResolveTopLevelFunctionDeclaration(declaration.Function, scope, containingNamespace);
                return containingNamespace;
            case TopLevelConstantDeclaration declaration:
                ResolveTopLevelConstantDeclaration(declaration.Declaration, scope, containingNamespace);
                return containingNamespace;
            case TopLevelPropertyDeclaration declaration:
            {
                Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : scope;
                ResolvePropertyDeclaration(declaration.Property, ownerScope, containingType: null, containingNamespace: containingNamespace);
                return containingNamespace;
            }
            case TopLevelVariableDeclaration declaration:
                ResolveTopLevelVariableDeclaration(declaration.Declaration, scope, containingNamespace, moduleInit, moduleInitHandle, moduleInitScope);
                return containingNamespace;
            case TopLevelStatement statement:
                if (moduleInit is not null)
                {
                    DiscoverTopLevelLabels(statement, moduleInitScope, moduleInitHandle);
                }
                else if (currentTree is not null)
                {
                    var span = statement.GetSpan() ?? default;
                    bool alreadyReported =
                        currentTree.SyntaxDiagnostics.Diagnostics.Any(d => d.DiagnosticCode == "MH0160" && d.Span.Start == span.Start && d.Span.Length == span.Length) ||
                        context.Diagnostics.Diagnostics.Any(d => ReferenceEquals(d.Source, currentTree.SourceText) && d.DiagnosticCode == "MH0160" && d.Span.Start == span.Start && d.Span.Length == span.Length);
                    if (!alreadyReported)
                        context.Diagnostics.ReportTopLevelPragmaRequired(span, currentTree.SourceText);
                }
                return containingNamespace;
            default:
                return containingNamespace;
        }
    }

    /// <summary>
    /// Binds an <c>extern using</c> module alias in <paramref name="scope"/> or reports an undefined extern module alias diagnostic.
    /// </summary>
    private void ResolveExternUsingDirective(ExternUsingDirective directive, Scope scope)
    {
        string alias = ResolutionContext.GetSymbolName(directive.AliasName).Last.Text;
        if (context.ExternAliasesByName.TryGetValue(alias, out var moduleSym))
        {
            scope.ExternModuleAliases[alias] = moduleSym;
        }
        else
        {
            context.Diagnostics.ReportUndefinedExternModuleAlias(
                directive.AliasName.GetSpan() ?? directive.GetSpan() ?? default,
                alias,
                directive.GetSource());
        }
    }

    /// <summary>
    /// Resolves a <c>using</c> directive (including module-qualified namespaces) and adds the target namespace to <paramref name="scope"/>.
    /// </summary>
    private void ResolveUsingDirective(UsingDirective directive, Scope scope)
    {
        if (directive.Namespace is ScopeQualifiedName scopeQualified)
        {
            var nsPath = context.GetScopedSymbolName(scopeQualified.MemberName);
            var nodes = context.ResolveScopedNamespaces(
                scopeQualified.Qualifier,
                nsPath,
                scope,
                directive.Namespace.GetSpan() ?? default,
                directive.GetSource(),
                reportAmbiguity: true);

            if (nodes.Count == 1)
            {
                if (directive.IsExtensionImport)
                {
                    scope.ExtensionImports.Add((nodes[0].Node, directive.TargetType));
                    return;
                }
                bool alreadyImported = IsNamespaceAlreadyInUsingChain(scope, nodes[0].Node);
                if (!alreadyImported)
                    scope.UsingNamespaces.Add(nodes[0].Node);
                if (!directive.IsGlobal && directive.GetSource() is not null)
                    context.RecordedUsings.Add(new ResolutionContext.UsingDirectiveRecord(directive, scope, nodes[0].Node, IsDuplicate: alreadyImported));
            }

            return;
        }

        var nsNode = GetOrDeclareNamespace(context.GlobalNamespace, directive.Namespace);
        if (directive.IsExtensionImport)
        {
            scope.ExtensionImports.Add((nsNode, directive.TargetType));
            return;
        }
        bool isDup = IsNamespaceAlreadyInUsingChain(scope, nsNode);
        if (!isDup)
            scope.UsingNamespaces.Add(nsNode);
        if (!directive.IsGlobal && directive.GetSource() is not null)
            context.RecordedUsings.Add(new ResolutionContext.UsingDirectiveRecord(directive, scope, nsNode, IsDuplicate: isDup));
    }

    private static bool IsNamespaceAlreadyInUsingChain(Scope scope, NamespaceTrieNode nsNode)
    {
        for (var current = scope; current is not null; current = current.Parent)
        {
            if (current.UsingNamespaces.Contains(nsNode))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Returns whether <paramref name="block"/> has a <c>global</c> modifier.
    /// </summary>
    private static bool HasGlobalModifier(TopLevelBlockDeclaration block)
    {
        foreach (Token modifier in block.Modifiers)
            if (modifier.MatchingKind is MatchingKeywordKind.Global)
                return true;

        return false;
    }

    /// <summary>
    /// Discovers label symbols in a top-level statement for the synthetic <c>&lt;ModuleInit&gt;</c> function.
    /// </summary>
    private void DiscoverTopLevelLabels(TopLevelStatement statement, Scope scope, SymbolHandle containingFunction)
    {
        switch (statement)
        {
            case TopLevelLabelStatement label:
                context.CreateLabelSymbol(scope, context.GetScopedSymbolPart(label.Identifier), containingFunction, label, out _);
                break;
            case TopLevelExpressionStatement exprStmt:
                DiscoverBlockExpressions(exprStmt.Expression, scope, containingFunction, containingMethod: null);
                break;
            case TopLevelReturnStatement retStmt:
                DiscoverBlockExpressions(retStmt.Statement.Expression, scope, containingFunction, containingMethod: null);
                break;
            case TopLevelThrowStatement throwStmt:
                DiscoverBlockExpressions(throwStmt.Statement.Expression, scope, containingFunction, containingMethod: null);
                break;
        }
    }

    /// <summary>
    /// Declares a namespace node and resolves either a file-scoped or block-scoped namespace body.
    /// </summary>
    private NamespaceTrieNode ResolveNamespaceDeclaration(NamespaceDeclaration declaration, Scope scope, NamespaceTrieNode containingNamespace,
                                                           FunctionSymbol? moduleInit, SymbolHandle moduleInitHandle, Scope moduleInitScope)
    {
        var declaredNamespace = GetOrDeclareNamespace(containingNamespace, declaration.Name);

        if (declaration.Body is NamespaceEmptyBody)
        {
            scope.AddEnclosingNamespaceChain(declaredNamespace);
            return declaredNamespace;
        }

        var body = (NamespaceBlockBody)declaration.Body;
        var blockScope = context.CreateScope(scope);
        blockScope.AddEnclosingNamespaceChain(declaredNamespace);

        foreach (var externUsing in body.ExternUsings)
            ResolveExternUsingDirective(externUsing, blockScope);

        foreach (var usingDirective in body.Usings)
        {
            if (usingDirective.IsGlobal)
                context.Diagnostics.ReportGlobalDirectiveMustBeTopLevel(
                    usingDirective.GlobalKeyword?.Span ?? usingDirective.GetSpan() ?? default,
                    "using",
                    usingDirective.GetSource());
            else
                ResolveUsingDirective(usingDirective, blockScope);
        }

        context.RegisterSyntaxScope(body, blockScope);

        ResolveTopLevelScope(body.Members, blockScope, declaredNamespace, moduleInit, moduleInitHandle, moduleInitScope);
        return containingNamespace;
    }

    /// <summary>
    /// Discovers top-level variable symbols (as globals, or as locals of synthetic <c>&lt;ModuleInit&gt;</c> when top-level statements are enabled).
    /// </summary>
    private void ResolveTopLevelVariableDeclaration(VariableDeclaration declaration, Scope scope, NamespaceTrieNode containingNamespace,
                                                    FunctionSymbol? moduleInit, SymbolHandle moduleInitHandle, Scope moduleInitScope)
    {
        var flags = ResolveVariableFlags(declaration.Modifiers);
        context.RegisterSyntaxScope(declaration, moduleInit is null ? scope : moduleInitScope);
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : scope;

        if (moduleInit is null)
        {
            var declarator = declaration.Declarator;
            if (declarator.Identifier is TupleName tupleName)
            {
                foreach (var elem in tupleName.Elements)
                {
                    var symbol = context.CreateGlobalVariableSymbol(ownerScope, context.GetScopedSymbolName(elem).Last, containingNamespace, declaration, out _);
                    symbol.Flags = flags;
                }
            }
            else
            {
                var symbol = context.CreateGlobalVariableSymbol(ownerScope, context.GetScopedSymbolName(declarator.Identifier).Last, containingNamespace, declaration, out _);
                symbol.Flags = flags;
            }

            return;
        }

        var topDeclarator = declaration.Declarator;
        if (topDeclarator.Identifier is TupleName topTupleName)
        {
            foreach (var elem in topTupleName.Elements)
            {
                LocalVariableSymbol symbol = context.CreateLocalVariableSymbol(moduleInitScope, context.GetScopedSymbolName(elem).Last,
                                                                             moduleInitHandle, declaration, out _);
                symbol.Flags = flags;
            }
        }
        else
        {
            LocalVariableSymbol symbol = context.CreateLocalVariableSymbol(moduleInitScope, context.GetScopedSymbolName(topDeclarator.Identifier).Last,
                                                                         moduleInitHandle, declaration, out _);
            symbol.Flags = flags;
        }
    }

    /// <summary>
    /// Discovers a top-level type/symbol alias declaration and its generic parameters.
    /// </summary>
    private AliasSymbol ResolveTopLevelAliasDeclaration(AliasDeclaration declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        bool isGlobal = declaration.IsGlobal;
        if (isGlobal && containingNamespace != context.GlobalNamespace)
        {
            context.Diagnostics.ReportGlobalDirectiveMustBeTopLevel(
                declaration.Keyword.Span,
                "alias",
                declaration.GetSource());
            isGlobal = false;
        }

        Scope ownerScope = (isGlobal || containingNamespace == context.GlobalNamespace) ? context.GlobalScope : enclosingScope;
        NamespaceTrieNode ownerNs = isGlobal ? context.GlobalNamespace : containingNamespace;
        var aliasScope = context.CreateScope(enclosingScope);
        var symbol = context.CreateAliasSymbol(ownerScope, context.GetScopedSymbolName(declaration.Name).Last, ownerNs, declaration, out var aliasHandle);
        if (isGlobal)
            symbol.IsSourceGlobalAlias = true;
        ResolutionContext.BindChildScope(ownerScope, aliasHandle, aliasScope);
        context.RegisterSyntaxScope(declaration, aliasScope);
        symbol.GenericParameters = ResolveGenericParameters(declaration.Name, aliasScope, symbol);

        return symbol;
    }

    /// <summary>
    /// Discovers a member alias declaration inside a type and its generic parameters.
    /// </summary>
    private void ResolveMemberAliasDeclaration(AliasDeclaration declaration, Scope enclosingScope, SymbolHandle? containingType)
    {
        if (declaration.IsGlobal)
            context.Diagnostics.ReportGlobalDirectiveMustBeTopLevel(declaration.Keyword.Span, "alias", declaration.GetSource());

        var aliasScope = context.CreateScope(enclosingScope);
        var symbol = context.CreateAliasSymbol(enclosingScope, context.GetScopedSymbolName(declaration.Name).Last, containingType, declaration, out var aliasHandle);
        symbol.IsAbstractAssociatedType = declaration.Target is null;
        if (declaration.Name is QualifiedName qual && qual.Parts.Count >= 2)
        {
            symbol.Flags |= (ulong)FunctionFlags.TraitScoped;
            var ifaceParts = new SymbolPart[qual.Parts.Count - 1];
            for (int i = 0; i < ifaceParts.Length; i++)
                ifaceParts[i] = ResolutionContext.GetSymbolName(qual.Parts[i]).Last;
            symbol.ExplicitTraitName = new SymbolName(ifaceParts);
        }
        ResolutionContext.BindChildScope(enclosingScope, aliasHandle, aliasScope);
        context.RegisterSyntaxScope(declaration, aliasScope);
        symbol.GenericParameters = ResolveGenericParameters(declaration.Name, aliasScope, symbol);
    }

    /// <summary>
    /// Discovers a local alias declaration inside a function or block and its generic parameters.
    /// </summary>
    private void ResolveLocalAliasDeclaration(AliasDeclaration declaration, Scope enclosingScope, SymbolHandle? containingSymbol)
    {
        if (declaration.IsGlobal)
            context.Diagnostics.ReportGlobalDirectiveMustBeTopLevel(declaration.Keyword.Span, "alias", declaration.GetSource());

        var aliasScope = context.CreateScope(enclosingScope);
        var symbol = context.CreateAliasSymbol(enclosingScope, context.GetScopedSymbolName(declaration.Name).Last, containingSymbol, declaration, out var aliasHandle);
        ResolutionContext.BindChildScope(enclosingScope, aliasHandle, aliasScope);
        context.RegisterSyntaxScope(declaration, aliasScope);
        symbol.GenericParameters = ResolveGenericParameters(declaration.Name, aliasScope, symbol);
    }

    /// <summary>
    /// Registers a top-level declarative macro symbol and binds its syntax scope.
    /// </summary>
    private void ResolveTopLevelMacroDeclaration(MacroDeclaration declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : enclosingScope;
        context.CreateMacroSymbol(ownerScope, new SymbolPart(declaration.Name), containingNamespace, declaration, out _);
        context.RegisterSyntaxScope(declaration, enclosingScope);
    }

    /// <summary>
    /// Registers a member declarative macro symbol and binds its syntax scope.
    /// </summary>
    private void ResolveMemberMacroDeclaration(MacroDeclaration declaration, Scope enclosingScope, SymbolHandle? containingType)
    {
        context.CreateMacroSymbol(enclosingScope, new SymbolPart(declaration.Name), containingType, declaration, out _);
        context.RegisterSyntaxScope(declaration, enclosingScope);
    }

    /// <summary>
    /// Registers a local declarative macro symbol and binds its syntax scope.
    /// </summary>
    private void ResolveLocalMacroDeclaration(MacroDeclaration declaration, Scope enclosingScope, SymbolHandle? containingMethod)
    {
        context.CreateMacroSymbol(enclosingScope, new SymbolPart(declaration.Name), containingMethod, declaration, out _);
        context.RegisterSyntaxScope(declaration, enclosingScope);
    }

    /// <summary>
    /// Creates and initializes a top-level procedural macro symbol.
    /// </summary>
    private void ResolveTopLevelProcMacroDeclaration(ProcMacroDeclaration declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : enclosingScope;
        var symbol = context.CreateProcMacroSymbol(ownerScope, new SymbolPart(declaration.Name), containingNamespace, declaration, out var handle);
        InitializeProcMacroSymbol(handle, symbol, declaration, enclosingScope);
    }

    /// <summary>
    /// Creates and initializes a member procedural macro symbol.
    /// </summary>
    private void ResolveMemberProcMacroDeclaration(ProcMacroDeclaration declaration, Scope enclosingScope, SymbolHandle? containingType)
    {
        var symbol = context.CreateProcMacroSymbol(enclosingScope, new SymbolPart(declaration.Name), containingType, declaration, out var handle);
        InitializeProcMacroSymbol(handle, symbol, declaration, enclosingScope);
    }

    /// <summary>
    /// Creates and initializes a local procedural macro symbol.
    /// </summary>
    private void ResolveLocalProcMacroDeclaration(ProcMacroDeclaration declaration, Scope enclosingScope, SymbolHandle? containingMethod)
    {
        var symbol = context.CreateProcMacroSymbol(enclosingScope, new SymbolPart(declaration.Name), containingMethod, declaration, out var handle);
        InitializeProcMacroSymbol(handle, symbol, declaration, enclosingScope);
    }

    /// <summary>
    /// Binds scopes, flags, generic parameters, parameters, derive helpers, and body locals for a <see cref="ProcMacroSymbol"/>.
    /// </summary>
    private void InitializeProcMacroSymbol(SymbolHandle handle, ProcMacroSymbol symbol, ProcMacroDeclaration declaration, Scope enclosingScope)
    {
        var bodyScope = context.CreateScope(enclosingScope);
        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            bodyScope.IsSink = true;

        symbol.BodyScope = bodyScope;
        symbol.Flags = ResolveFunctionFlags(declaration.Modifiers) | FunctionFlags.Const;
        ResolutionContext.BindChildScope(symbol.EnclosingScope, handle, bodyScope);
        context.RegisterSyntaxScope(declaration, enclosingScope);
        context.RegisterSyntaxScope(declaration.Body, bodyScope);

        if (declaration.GenericParameters is { } genList)
            symbol.GenericParameters = ResolveGenericParametersFromList(genList, bodyScope, symbol);

        symbol.Parameters = DiscoverParameters(declaration.Parameters, bodyScope, handle);
        CollectDeriveHelperAttributes(symbol, declaration.Attributes);
        ResolveFunctionBody(declaration.Body, bodyScope, handle, handle);
    }

    /// <summary>
    /// Extracts <c>[DeriveHelper(...)]</c> attribute helper names from a procedural macro's attribute lists.
    /// </summary>
    private void CollectDeriveHelperAttributes(ProcMacroSymbol symbol, IReadOnlyList<AttributeListSyntax> attributes)
    {
        foreach (var list in attributes)
        {
            foreach (var app in list.Attributes)
            {
                if (app.Name is SimpleName sn && sn.Name.Matches(KnownIntrinsics.DeriveHelperAttribute))
                {
                    foreach (var arg in app.Arguments)
                    {
                        if (arg is NamedExpression ne)
                        {
                            symbol.DeriveHelpers.Add(ne.Identifier.Value);
                            context.DeriveHelperAttributes.Add(ne.Identifier.Value);
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Discovers a top-level attribute declaration, its flags, scope, and parameters.
    /// </summary>
    private void ResolveTopLevelAttributeDeclaration(AttributeSignature declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : enclosingScope;
        var attributeScope = context.CreateScope(enclosingScope);
        var declaredNamespace = GetDeclaredTypeNamespace(declaration.Name, containingNamespace);
        var symbol = context.CreateAttributeSymbol(ownerScope, context.GetScopedSymbolName(declaration.Name).Last, declaredNamespace, declaration, out var attrHandle);

        symbol.Flags = ResolveAttributeFlags(declaration.Modifiers);

        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            attributeScope.IsSink = true;

        ResolutionContext.BindChildScope(ownerScope, attrHandle, attributeScope);
        context.RegisterSyntaxScope(declaration, attributeScope);
        symbol.Parameters = DiscoverParameters(declaration, attributeScope, attrHandle);
    }

    /// <summary>
    /// Discovers a member attribute declaration inside a type, its flags, scope, and parameters.
    /// </summary>
    private void ResolveMemberAttributeDeclaration(AttributeSignature declaration, Scope enclosingScope, SymbolHandle? containingType)
    {
        var attributeScope = context.CreateScope(enclosingScope);
        var symbol = context.CreateMemberAttributeSymbol(enclosingScope, context.GetScopedSymbolName(declaration.Name).Last, containingType, declaration, out var attrHandle);

        symbol.Flags = ResolveAttributeFlags(declaration.Modifiers);

        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            attributeScope.IsSink = true;

        ResolutionContext.BindChildScope(enclosingScope, attrHandle, attributeScope);
        context.RegisterSyntaxScope(declaration, attributeScope);
        symbol.Parameters = DiscoverParameters(declaration, attributeScope, attrHandle);
    }

    /// <summary>
    /// Discovers a local attribute declaration inside a callable, its flags, scope, and parameters.
    /// </summary>
    private AttributeSymbol ResolveLocalAttributeDeclaration(AttributeSignature declaration, Scope enclosingScope, SymbolHandle? containingFunction, out SymbolHandle attrHandle)
    {
        var attributeScope = context.CreateScope(enclosingScope);
        var symbol = context.CreateLocalAttributeSymbol(enclosingScope, context.GetScopedSymbolName(declaration.Name).Last, containingFunction, declaration, out attrHandle);

        symbol.Flags = ResolveAttributeFlags(declaration.Modifiers);

        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            attributeScope.IsSink = true;

        ResolutionContext.BindChildScope(enclosingScope, attrHandle, attributeScope);
        context.RegisterSyntaxScope(declaration, attributeScope);
        symbol.Parameters = DiscoverParameters(declaration, attributeScope, attrHandle);

        return symbol;
    }

    /// <summary>
    /// Discovers a top-level type declaration, binds its scope and generic parameters, and resolves its members/variants.
    /// </summary>
    private void ResolveTopLevelTypeDeclaration(TypeDeclaration declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : enclosingScope;
        var typeScope = context.CreateScope(enclosingScope);
        var declaredNamespace = GetDeclaredTypeNamespace(declaration.Name, containingNamespace);
        var symbol = context.CreateTypeSymbol(ownerScope, context.GetScopedSymbolName(declaration.Name).Last, declaration.Kind,
                                                      declaredNamespace, declaration, out var typeHandle);
        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            typeScope.IsSink = true;

        symbol.Flags = ResolveTypeFlags(declaration.Modifiers, symbol.TypeKind);
        if (symbol is ISumTypeSymbol sumSymbol)
            sumSymbol.IsUntagged = symbol.Flags.HasFlag(TypeFlags.Untagged);
        ResolutionContext.BindChildScope(ownerScope, typeHandle, typeScope);
        context.RegisterSyntaxScope(declaration.Body, typeScope);

        symbol.GenericParameters = ResolveGenericParameters(declaration.Name, typeScope, symbol);

        ResolveTypeBody(declaration.Body, typeScope, typeHandle);
    }

    /// <summary>
    /// Discovers a nested type declaration inside a containing type and resolves its members/variants.
    /// </summary>
    private void ResolveMemberTypeDeclaration(TypeDeclaration declaration, Scope enclosingScope, SymbolHandle containingType)
    {
        var typeScope = context.CreateScope(enclosingScope);
        var symbol = context.CreateMemberTypeSymbol(enclosingScope, context.GetScopedSymbolName(declaration.Name).Last, declaration.Kind,
                                                                               containingType, declaration, out var typeHandle);
        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            typeScope.IsSink = true;

        symbol.Flags = ResolveTypeFlags(declaration.Modifiers, symbol.TypeKind);
        if (symbol is ISumTypeSymbol sumSymbol)
            sumSymbol.IsUntagged = symbol.Flags.HasFlag(TypeFlags.Untagged);
        ResolutionContext.BindChildScope(enclosingScope, typeHandle, typeScope);
        context.RegisterSyntaxScope(declaration.Body, typeScope);

        symbol.GenericParameters = ResolveGenericParameters(declaration.Name, typeScope, symbol);
        ResolveTypeBody(declaration.Body, typeScope, typeHandle);
    }

    /// <summary>
    /// Discovers a local type declaration inside a callable and resolves its members/variants.
    /// </summary>
    private TypeSymbol ResolveLocalTypeDeclaration(TypeDeclaration declaration, Scope enclosingScope, SymbolHandle? containingMethod, out SymbolHandle typeHandle)
    {
        var typeScope = context.CreateScope(enclosingScope);
        var symbol = context.CreateLocalTypeSymbol(enclosingScope, context.GetScopedSymbolName(declaration.Name).Last, declaration.Kind,
                                                                containingMethod, declaration, out typeHandle);
        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            typeScope.IsSink = true;

        symbol.Flags = ResolveTypeFlags(declaration.Modifiers, symbol.TypeKind);
        if (symbol is ISumTypeSymbol sumSymbol)
            sumSymbol.IsUntagged = symbol.Flags.HasFlag(TypeFlags.Untagged);
        ResolutionContext.BindChildScope(enclosingScope, typeHandle, typeScope);
        context.RegisterSyntaxScope(declaration.Body, typeScope);

        symbol.GenericParameters = ResolveGenericParameters(declaration.Name, typeScope, symbol);
        ResolveTypeBody(declaration.Body, typeScope, typeHandle);

        return symbol;
    }

    /// <summary>
    /// Discovers a top-level extension declaration, checks that it declares no fields, and catalogs its extension methods and properties.
    /// </summary>
    private void ResolveTopLevelExtensionDeclaration(ExtensionDeclaration declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : enclosingScope;
        var extScope = context.CreateScope(enclosingScope);

        var accessibility = Accessibility.Internal;
        foreach (var mod in declaration.Modifiers)
        {
            if (mod.MatchingKind == MatchingKeywordKind.Public)
                accessibility = Accessibility.Public;
            else if (mod.MatchingKind == MatchingKeywordKind.Internal)
                accessibility = Accessibility.Internal;
        }

        var namePart = new SymbolPart($"$ext_{declaration.TargetType.GetSpan()?.Start ?? 0}");
        var extSymbol = context.CreateExtensionSymbol(ownerScope, extScope, namePart, declaration.TargetType, declaration, out var extHandle);
        extSymbol.Accessibility = accessibility;

        ResolutionContext.BindChildScope(ownerScope, extHandle, extScope);
        context.RegisterSyntaxScope(declaration.Body, extScope);

        if (declaration.GenericParameters is not null)
        {
            extSymbol.GenericParameters = ResolveGenericParametersFromList(declaration.GenericParameters.Value, extScope, extSymbol);
        }

        if (declaration.Body is TypeBlockBody blockBody)
        {
            foreach (var member in blockBody.Members)
            {
                if (member is MemberFieldDeclaration fieldDecl)
                {
                    var span = fieldDecl.Declaration.Declarator.Identifier.GetSpan() ?? fieldDecl.Declaration.GetSpan() ?? default;
                    context.Diagnostics.ReportExtensionCannotDeclareFields(span, fieldDecl.Declaration.GetSource());
                }
            }
        }

        ResolveTypeBody(declaration.Body, extScope, extHandle);

        foreach (var (h, sym) in extScope.Symbols)
        {
            if (sym is FunctionSymbol)
                extSymbol.Methods.Add(h);
            else if (sym is PropertySymbol)
                extSymbol.Properties.Add(h);
        }
    }

    /// <summary>
    /// Resolves the block members or enum variants and associated members within a <see cref="TypeBody"/>.
    /// </summary>
    private void ResolveTypeBody(TypeBody body, Scope scope, SymbolHandle containingType)
    {
        if (body is TypeBlockBody block)
        {
            foreach (var member in block.Members)
                ResolveMember(member, scope, containingType);
        }
        else if (body is TypeEnumBody enumBody)
        {
            var sumType = context.GetSymbol(containingType) as ISumTypeSymbol;
            foreach (var variant in enumBody.Variants)
            {
                var variantName = ResolutionContext.GetSymbolName(variant.Name).Last;
                var variantSymbol = context.CreateEnumVariantSymbol(scope, variantName, variant.Kind, containingType, variant, out var variantHandle, variant.ExplicitValue);
                sumType?.EnumVariants.Add(variantHandle);

                var variantScope = context.CreateScope(scope);
                ResolutionContext.BindChildScope(scope, variantHandle, variantScope);
                context.RegisterSyntaxScope(variant, variantScope);

                if (variant is EnumTupleVariant tuple)
                {
                    variantSymbol.Parameters = DiscoverParameters(tuple.Parameters, variantScope, variantHandle);
                }
                else if (variant is EnumStructVariant structVar)
                {
                    foreach (var memberField in structVar.Fields)
                    {
                        ResolveFieldDeclaration(memberField.Declaration, variantScope, variantHandle);
                    }
                    foreach (var (fh, s) in variantScope.Symbols)
                    {
                        if (s.Kind == SymbolKind.Field)
                            variantSymbol.Fields.Add(fh);
                    }
                }
            }

            foreach (var member in enumBody.Members)
                ResolveMember(member, scope, containingType);
        }
        else if (body is TypeUnionBody unionBody)
        {
            var sumType = context.GetSymbol(containingType) as ISumTypeSymbol;
            int variantIndex = 0;
            foreach (var variant in unionBody.Variants)
            {
                var variantName = new SymbolPart(variant.Name);
                context.CreateUnionVariantSymbol(scope, variantName, variantIndex++, containingType, variant, out var variantHandle);
                sumType?.UnionVariants.Add(variantHandle);
            }

            foreach (var member in unionBody.Members)
                ResolveMember(member, scope, containingType);
        }
    }

    /// <summary>
    /// Dispatches symbol discovery for a single member declaration inside a type or extension body.
    /// </summary>
    private void ResolveMember(Member member, Scope scope, SymbolHandle containingType)
    {
        switch (member)
        {
            case MemberBlockDeclaration block:
                {
                    Scope blockScope = context.CreateScope(scope);
                    context.RegisterSyntaxScope(block, blockScope);
                    foreach (var child in block.Members)
                        ResolveMember(child, blockScope, containingType);
                    break;
                }
            case MemberAliasDeclaration declaration:
                ResolveMemberAliasDeclaration(declaration.Alias, scope, containingType);
                break;
            case MemberLiteralMacroDeclaration litDecl:
                context.RegisterSyntaxScope(litDecl.LiteralMacro, scope);
                break;
            case MemberMacroDeclaration declaration:
                ResolveMemberMacroDeclaration(declaration.Macro, scope, containingType);
                break;
            case MemberProcMacroDeclaration declaration:
                ResolveMemberProcMacroDeclaration(declaration.ProcMacro, scope, containingType);
                break;
            case MemberExternUsingDirective externDirective:
                ResolveExternUsingDirective(externDirective.Directive, scope);
                break;
            case MemberUsingDirective directive:
                if (directive.Directive.IsGlobal)
                    context.Diagnostics.ReportGlobalDirectiveMustBeTopLevel(
                        directive.Directive.GlobalKeyword?.Span ?? directive.Directive.GetSpan() ?? default,
                        "using",
                        directive.Directive.GetSource());
                else
                    ResolveUsingDirective(directive.Directive, scope);
                break;
            case MemberAttributeDeclaration declaration:
                ResolveMemberAttributeDeclaration(declaration.Attribute, scope, containingType);
                break;
            case MemberTypeDeclaration declaration:
                ResolveMemberTypeDeclaration(declaration.Type, scope, containingType);
                break;
            case MemberFunctionDeclaration declaration:
                ResolveMemberFunctionDeclaration(declaration.Function, scope, containingType);
                break;
            case MemberConstantDeclaration declaration:
                ResolveMemberConstantDeclaration(declaration.Declaration, scope, containingType);
                break;
            case MemberFieldDeclaration declaration:
                ResolveFieldDeclaration(declaration.Declaration, scope, containingType);
                break;
            case MemberPropertyDeclaration declaration:
                ResolvePropertyDeclaration(declaration, scope, containingType);
                break;
        }
    }

    /// <summary>
    /// Discovers a top-level constant symbol and walks its initializer expression for nested scopes/blocks.
    /// </summary>
    private void ResolveTopLevelConstantDeclaration(ConstantDeclaration declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : enclosingScope;
        var namePart = context.GetScopedSymbolName(declaration.Identifier).Last;
        var symbol = context.CreateConstantSymbol(ownerScope, namePart, containingNamespace, declaration, out var constHandle);
        symbol.Flags = ResolveVariableFlags(declaration.Modifiers) | VariableFlags.Const;
        context.RegisterSyntaxScope(declaration, enclosingScope);
        if (declaration.Value is not null)
            DiscoverBlockExpressions(declaration.Value, enclosingScope, constHandle, containingMethod: null);
    }

    /// <summary>
    /// Discovers a member constant symbol on a type and walks its initializer expression for nested scopes/blocks.
    /// </summary>
    private void ResolveMemberConstantDeclaration(ConstantDeclaration declaration, Scope scope, SymbolHandle containingType)
    {
        var namePart = context.GetScopedSymbolName(declaration.Identifier).Last;
        var symbol = context.CreateConstantSymbol(scope, namePart, containingNamespace: null, declaration, out _);
        symbol.Parent = containingType;
        symbol.Flags = ResolveVariableFlags(declaration.Modifiers) | VariableFlags.Const | VariableFlags.Static;
        symbol.IsAbstract = declaration.Value is null;
        if (declaration.Identifier is QualifiedName qual && qual.Parts.Count >= 2)
        {
            symbol.IsTraitScoped = true;
            var ifaceParts = new SymbolPart[qual.Parts.Count - 1];
            for (int i = 0; i < ifaceParts.Length; i++)
                ifaceParts[i] = ResolutionContext.GetSymbolName(qual.Parts[i]).Last;
            symbol.ExplicitTraitName = new SymbolName(ifaceParts);
        }
        if (declaration.Value is not null)
            DiscoverBlockExpressions(declaration.Value, scope, containingType, containingMethod: null);
    }

    /// <summary>
    /// Discovers a top-level function symbol, binds its scope, flags, generic parameters, parameters, and body.
    /// </summary>
    private void ResolveTopLevelFunctionDeclaration(FunctionDeclaration declaration, Scope enclosingScope, NamespaceTrieNode containingNamespace)
    {
        Scope ownerScope = containingNamespace == context.GlobalNamespace ? context.GlobalScope : enclosingScope;
        var functionScope = context.CreateScope(enclosingScope);
        var symbolName = GetSpecialFunctionSymbolName(declaration);
        var symbol = context.CreateFunctionSymbol(ownerScope, symbolName, containingNamespace, declaration, out var fnHandle);
        symbol.SpecialKind = declaration.SpecialKind;
        if (symbol.Name.IsWildcard || enclosingScope.IsSink)
            functionScope.IsSink = true;

        ResolutionContext.BindChildScope(ownerScope, fnHandle, functionScope);
        context.RegisterSyntaxScope(declaration.Body, functionScope);

        symbol.Flags = ResolveFunctionFlags(declaration.Signature.Modifiers);

        var genParams = ResolveGenericParameters(declaration.Signature.Identifier, functionScope, symbol);
        symbol.Parameters = DiscoverFunctionParameters(declaration, functionScope, fnHandle, symbol, genParams);
        symbol.GenericParameters = genParams;
        ResolveFunctionBody(declaration.Body, functionScope, fnHandle, containingMethod: null);
    }

}
