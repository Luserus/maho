using System;
using System.Collections.Generic;
using System.Linq;
using EishoCodec;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Resolution Pass 3: Declaration Resolution.
/// <para>
/// Resolves declaration-owned references and signatures after all declarations have been discovered:
/// <list type="bullet">
/// <item><description>Resolves base types, trait implementations, and sum type constituents.</description></item>
/// <item><description>Resolves field and global variable declared types.</description></item>
/// <item><description>Resolves parameter types, return types, and generic parameter constraints on functions and methods.</description></item>
/// <item><description>Resolves attributes applied to types, functions, parameters, and variables.</description></item>
/// <item><description>Validates mutual exclusivity of operator semantics (such as Destructor vs. Copy and Copy vs. Move).</description></item>
/// </list>
/// </para>
/// </summary>
internal sealed partial class DeclarationResolutionPass : ResolutionPass
{
    private record struct FunctionSignatureInfo(Symbol Symbol, FunctionFlags Flags, FunctionDeclaration? Syntax, IReadOnlyList<SymbolHandle> GenericParameters, List<SymbolHandle> Parameters, TypeRef ReturnType);

    private ResolutionContext context = null!;
    private Symbol? currentTypeSymbol;
    private SymbolHandle currentTypeHandle;
    private readonly HashSet<SyntaxNode> resolvedBodies = [];
    private readonly Dictionary<TypeSyntax, (TypeRef Type, Scope Scope, byte Flags)> resolvedTypesFast = [];
    private Dictionary<(TypeSyntax, Scope, byte), TypeRef>? resolvedTypesOverflow;
    private readonly HashSet<VariableDeclarator> resolvedDeclarators = [];
    private readonly HashSet<AliasSymbol> resolvingAliases = [];
    private readonly HashSet<ParameterSymbol> resolvedParameters = [];
    private readonly Dictionary<(VariableDeclaration, Scope), List<SymbolHandle>> resolvedVariableAttributes = [];
    private readonly List<(TraitCombinationType Node, SymbolHandle PrimaryTraitHandle, string DisplayName, IReadOnlyList<AssociatedTypeBinding>? AssociatedBindings)> pendingObjectSafetyChecks = [];

    /// <summary>
    /// Resolves local variable declarations, type annotations, labels, and declaration-owned expressions
    /// for a single incrementally rediscovered callable body.
    /// </summary>
    internal void ResolveSingleBody(
        ResolutionContext context,
        SymbolHandle callableHandle,
        FunctionBlockBody body,
        Scope bodyScope,
        IReadOnlyList<LocalVariableSymbol> locals)
    {
        this.context = context;
        resolvedBodies.Clear();
        resolvedTypesFast.Clear();
        resolvedTypesOverflow?.Clear();
        resolvedDeclarators.Clear();
        resolvingAliases.Clear();
        resolvedParameters.Clear();
        resolvedVariableAttributes.Clear();
        pendingObjectSafetyChecks.Clear();

        currentTypeSymbol = context.GetSymbol(callableHandle) is FunctionSymbol { Parent: { } parentHandle }
            ? context.GetSymbol(parentHandle)
            : null;

        var prevTreePath = context.CurrentTreeFilePath;
        try
        {
            for (int i = 0; i < locals.Count; i++)
            {
                if (locals[i].Syntax?.GetSource()?.FilePath is { } localPath)
                    context.CurrentTreeFilePath = localPath;
                ResolveVariable(locals[i], locals[i].Syntax);
            }
        }
        finally
        {
            context.CurrentTreeFilePath = prevTreePath;
        }

        ResolveBodyOnce(body, bodyScope, callableHandle);
    }

    /// <summary>
    /// Executes declaration resolution across all discovered symbols.
    /// </summary>
    /// <param name="context">The shared compilation resolution context.</param>
    public override void Resolve(ResolutionContext context)
    {
        this.context = context;
        resolvedBodies.Clear();
        resolvedTypesFast.Clear();
        resolvedTypesOverflow?.Clear();
        resolvedDeclarators.Clear();
        resolvedParameters.Clear();
        resolvedVariableAttributes.Clear();
        pendingObjectSafetyChecks.Clear();

        // Pre-size core AST dictionaries once per project to avoid repeated resize Entry[] copies.
        int declEstimate = context.TypeSymbols.Count * 8 + context.FunctionSymbols.Count * 6 + context.FieldSymbols.Count * 2 + context.ParameterSymbols.Count * 2;
        if (declEstimate > 64)
        {
            resolvedTypesFast.EnsureCapacity(declEstimate);
            context.ResolvedTree.EnsureCapacity(declEstimate * 2);
            context.EnsureExpressionTypeCapacity(declEstimate);
        }

        for (int i = 0; i < context.AttributeSymbols.Count; i++)
        {
            var attribute = context.AttributeSymbols[i];
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(context.MakeHandle(TableId.AttrDef, i));
            ResolveAttributeDeclaration(attribute, attribute.Syntax);
        }

        // Resolve generic type constraints for all nominal types before resolving base clauses
        // so file ordering never causes a base trait instantiation to see unresolved constraints.
        for (int i = 0; i < context.TypeSymbols.Count; i++)
        {
            var type = context.TypeSymbols[i];
            if (type.Syntax is null || type.GenericParameters.Count == 0)
                continue;
            var typeHandle = context.MakeHandle(TableId.TypeDef, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(typeHandle);
            var tScope = GetOwnedScope(typeHandle, type);
            ResolveTypeConstraints(type.Syntax.Constraints, type.GenericParameters, tScope, ownerHandle: typeHandle);
        }

        for (int i = 0; i < context.TypeSymbols.Count; i++)
        {
            var type = context.TypeSymbols[i];
            var typeHandle = context.MakeHandle(TableId.TypeDef, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(typeHandle);
            ResolveType(typeHandle, type, type.Syntax, skipConstraints: type.GenericParameters.Count > 0);
        }

        for (int i = 0; i < context.AliasSymbols.Count; i++)
        {
            var alias = context.AliasSymbols[i];
            var aliasHandle = context.MakeHandle(TableId.AliasDef, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(aliasHandle);
            ResolveAlias(aliasHandle, alias);
        }

        for (int i = 0; i < context.FieldSymbols.Count; i++)
        {
            var field = context.FieldSymbols[i];
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(context.MakeHandle(TableId.FieldDef, i));
            ResolveVariable(field, field.Syntax);
        }

        for (int i = 0; i < context.FunctionSymbols.Count; i++)
        {
            var function = context.FunctionSymbols[i];
            if (!function.IsFreeFunction)
                continue;
            var fnHandle = context.MakeHandle(TableId.FuncDef, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(fnHandle);
            ResolveFunction(fnHandle, function);
        }

        for (int i = 0; i < context.ProcMacroSymbols.Count; i++)
        {
            var procMacro = context.ProcMacroSymbols[i];
            var pmHandle = context.MakeHandle(SymbolKind.ProcMacro, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(pmHandle);
            ResolveProcMacro(pmHandle, procMacro);
        }

        for (int i = 0; i < context.ExtensionSymbols.Count; i++)
        {
            var extension = context.ExtensionSymbols[i];
            var extHandle = context.MakeHandle(TableId.ExtensionDef, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(extHandle);
            ResolveExtension(extHandle, extension);
        }

        // Re-resolve aliases declared inside extensions now that extension TargetTypeRef is known (supports 'self').
        for (int i = 0; i < context.AliasSymbols.Count; i++)
        {
            var alias = context.AliasSymbols[i];
            if (alias.ContainingSymbol is { Kind: SymbolKind.Extension } &&
                alias.Target.IsUnresolved &&
                alias.Syntax?.Target is not null)
            {
                var aliasHandle = context.MakeHandle(TableId.AliasDef, i);
                context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(aliasHandle);
                ResolveAlias(aliasHandle, alias);
            }
        }

        for (int i = 0; i < context.FunctionSymbols.Count; i++)
        {
            var method = context.FunctionSymbols[i];
            if (!method.IsMethod && !method.IsLocal)
                continue;
            var mHandle = context.MakeHandle(TableId.FuncDef, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(mHandle);
            ResolveMethod(mHandle, method);
        }

        for (int i = 0; i < context.ParameterSymbols.Count; i++)
        {
            var parameter = context.ParameterSymbols[i];
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(context.MakeHandle(TableId.ParamDef, i));
            ResolveParameter(parameter);
        }

        for (int i = 0; i < context.GlobalVariableSymbols.Count; i++)
        {
            var global = context.GlobalVariableSymbols[i];
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(context.MakeHandle(TableId.GlobalDef, i));
            ResolveVariable(global, global.Syntax);
        }

        for (int i = 0; i < context.ConstantSymbols.Count; i++)
        {
            var constant = context.ConstantSymbols[i];
            context.CurrentTreeFilePath = constant.Syntax?.GetSource()?.FilePath ?? context.GetSymbolTreeFilePath(context.MakeHandle(TableId.ConstDef, i));
            ResolveConstant(constant);
        }

        foreach (var local in context.LocalVariableSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(local);
            ResolveVariable(local, local.Syntax);
        }

        for (int i = 0; i < context.PropertySymbols.Count; i++)
        {
            var property = context.PropertySymbols[i];
            var propHandle = context.MakeHandle(TableId.PropertyDef, i);
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(propHandle);
            ResolveProperty(propHandle, property);
        }

        // Resolve throwaway sink declarations so their signatures and bodies resolve error-free
        foreach (var attribute in context.SinkSymbols.AttributeSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(attribute);
            ResolveAttributeDeclaration(attribute, attribute.Syntax);
        }

        foreach (var type in context.SinkSymbols.TypeSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(type);
            SymbolHandle typeHandle = default;
            foreach (var (h, s) in type.EnclosingScope.Symbols)
            {
                if (ReferenceEquals(s, type))
                {
                    typeHandle = h;
                    break;
                }
            }
            ResolveType(typeHandle, type, type.Syntax);
        }

        foreach (var alias in context.SinkSymbols.AliasSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(alias);
            SymbolHandle aliasHandle = default;
            foreach (var (h, s) in alias.EnclosingScope.Symbols)
            {
                if (ReferenceEquals(s, alias))
                {
                    aliasHandle = h;
                    break;
                }
            }
            ResolveAlias(aliasHandle, alias);
        }

        foreach (var function in context.SinkSymbols.FunctionSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(function);
            var fnHandle = FindSymbolHandle(function);
            if (function.IsFreeFunction)
                ResolveFunction(fnHandle, function);
            else
                ResolveMethod(fnHandle, function);
        }

        foreach (var procMacro in context.SinkSymbols.ProcMacroSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(procMacro);
            ResolveProcMacro(FindSymbolHandle(procMacro), procMacro);
        }

        foreach (var parameter in context.SinkSymbols.ParameterSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(parameter);
            ResolveParameter(parameter);
        }

        foreach (var global in context.SinkSymbols.GlobalVariableSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(global);
            ResolveVariable(global, global.Syntax);
        }

        foreach (var constant in context.SinkSymbols.ConstantSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(constant);
            ResolveConstant(constant);
        }

        foreach (var field in context.SinkSymbols.FieldSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(field);
            ResolveVariable(field, field.Syntax);
        }

        foreach (var local in context.SinkLocalVariableSymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(local);
            ResolveVariable(local, local.Syntax);
        }

        foreach (var property in context.SinkSymbols.PropertySymbols)
        {
            context.CurrentTreeFilePath = ResolutionContext.GetSymbolSourceFilePath(property);
            ResolveProperty(FindSymbolHandle(property), property);
        }

        foreach (var tree in context.SyntaxTrees)
        {
            context.CurrentTreeFilePath = tree.FilePath;
            ResolveTopLevelStatements(tree.Root);
        }

        // Validate trait-object safety after all trait method return/parameter types are resolved.
        for (int i = 0; i < pendingObjectSafetyChecks.Count; i++)
        {
            var (node, traitH, displayName, assocBindings) = pendingObjectSafetyChecks[i];
            if (!Inference.ObjectSafetyValidator.IsObjectSafe(context, traitH, out var objReason, out _, assocBindings))
            {
                context.Diagnostics.ReportTraitNotObjectSafe(
                    node.PrimaryType.GetSpan() ?? default,
                    displayName,
                    objReason!,
                    node.GetSource());
            }
        }
        pendingObjectSafetyChecks.Clear();

        // Populate implied outlives bounds for all resolved callables (including GAT methods).
        var impTypeOutlives = new List<Inference.ImpliedBounds.TypeOutlivesBound>();
        var impLtOutlives = new List<Inference.ImpliedBounds.LifetimeOutlivesBound>();
        for (int i = 0; i < context.FunctionSymbols.Count; i++)
        {
            var fn = context.FunctionSymbols[i];
            impTypeOutlives.Clear();
            impLtOutlives.Clear();
            Inference.ImpliedBounds.CollectForCallable(context, fn, impTypeOutlives, impLtOutlives);
            if (impTypeOutlives.Count > 0 || impLtOutlives.Count > 0)
            {
                context.SetImpliedBounds(
                    context.MakeHandle(TableId.FuncDef, i),
                    new List<Inference.ImpliedBounds.TypeOutlivesBound>(impTypeOutlives),
                    new List<Inference.ImpliedBounds.LifetimeOutlivesBound>(impLtOutlives));
            }
        }

        context.CurrentTreeFilePath = null;

        var profiler = context.Profiler;
        if (profiler is not null)
        {
            profiler.Measure("Decl.CheckDuplicateTypeDeclarations", "decl", CheckDuplicateTypeDeclarations);
            profiler.Measure("Decl.CheckCyclicTypeHierarchies", "decl", CheckCyclicTypeHierarchies);
            profiler.Measure("Decl.LinearizeAndDeduplicateAllBases", "decl", LinearizeAndDeduplicateAllBases);
            profiler.Measure("Decl.ValidateAllLifecycleOperatorCombinations", "decl", ValidateAllLifecycleOperatorCombinations);
            profiler.Measure("Decl.SynthesizeImplicitTransferConformances", "decl", SynthesizeImplicitTransferConformances);
            profiler.Measure("Decl.ValidateAllowManagedBoundaries", "decl", ValidateAllowManagedBoundaries);
            profiler.Measure("Decl.ValidateModuleConformanceUniqueness", "decl", ValidateModuleConformanceUniqueness);
            profiler.Measure("Decl.SynthesizeDerivedConformances", "decl", SynthesizeDerivedConformances);
            profiler.Measure("Decl.FlushDeferredGenericConstraintChecks", "decl", FlushDeferredGenericConstraintChecks);
            profiler.Measure("Decl.ResolveAndValidateModuleAttributes", "decl", ResolveAndValidateModuleAttributes);
            profiler.Measure("Decl.ValidateCallingConventionsAndExports", "decl", ValidateCallingConventionsAndExports);

            int diagStart = context.Diagnostics.Count;
            if (context.TypeSymbols.Count >= 16)
            {
                System.Threading.Tasks.Parallel.Invoke(
                    () => profiler.Measure("Decl.ValidateTraitImplementations", "decl", ValidateTraitImplementations),
                    () =>
                    {
                        profiler.Measure("Decl.ValidateTypeLayoutsAndSizedness", "decl", ValidateTypeLayoutsAndSizedness);
                        profiler.Measure("Decl.CheckDuplicateAndPartialFunctions", "decl", CheckDuplicateAndPartialFunctions);
                    },
                    () =>
                    {
                        profiler.Measure("Decl.CheckDuplicateVariables", "decl", CheckDuplicateVariables);
                        profiler.Measure("Decl.CheckDuplicateProperties", "decl", CheckDuplicateProperties);
                        profiler.Measure("Decl.ValidateModifiers", "decl", ValidateModifiers);
                        profiler.Measure("Decl.ValidateMethodOverrides", "decl", ValidateMethodOverrides);
                        profiler.Measure("Decl.ValidateGenericParameterDefaults", "decl", ValidateGenericParameterDefaults);
                        profiler.Measure("Decl.ValidateMainEntryPoints", "decl", ValidateMainEntryPoints);
                    });
                context.Diagnostics.SortSince(diagStart);
            }
            else
            {
                profiler.Measure("Decl.ValidateTraitImplementations", "decl", ValidateTraitImplementations);
                profiler.Measure("Decl.ValidateTypeLayoutsAndSizedness", "decl", ValidateTypeLayoutsAndSizedness);
                profiler.Measure("Decl.CheckDuplicateAndPartialFunctions", "decl", CheckDuplicateAndPartialFunctions);
                profiler.Measure("Decl.CheckDuplicateVariables", "decl", CheckDuplicateVariables);
                profiler.Measure("Decl.CheckDuplicateProperties", "decl", CheckDuplicateProperties);
                profiler.Measure("Decl.ValidateModifiers", "decl", ValidateModifiers);
                profiler.Measure("Decl.ValidateMethodOverrides", "decl", ValidateMethodOverrides);
                profiler.Measure("Decl.ValidateGenericParameterDefaults", "decl", ValidateGenericParameterDefaults);
                profiler.Measure("Decl.ValidateMainEntryPoints", "decl", ValidateMainEntryPoints);
            }
            profiler.Measure("Decl.ValidateConstructorBaseInitializers", "decl", ValidateConstructorBaseInitializers);
        }
        else
        {
            CheckDuplicateTypeDeclarations();
            CheckCyclicTypeHierarchies();
            LinearizeAndDeduplicateAllBases();
            ValidateAllLifecycleOperatorCombinations();
            SynthesizeImplicitTransferConformances();
            ValidateAllowManagedBoundaries();
            ValidateModuleConformanceUniqueness();
            SynthesizeDerivedConformances();
            FlushDeferredGenericConstraintChecks();
            ResolveAndValidateModuleAttributes();
            ValidateCallingConventionsAndExports();

            int diagStart = context.Diagnostics.Count;
            if (context.TypeSymbols.Count >= 16)
            {
                System.Threading.Tasks.Parallel.Invoke(
                    ValidateTraitImplementations,
                    () =>
                    {
                        ValidateTypeLayoutsAndSizedness();
                        CheckDuplicateAndPartialFunctions();
                    },
                    () =>
                    {
                        CheckDuplicateVariables();
                        CheckDuplicateProperties();
                        ValidateModifiers();
                        ValidateMethodOverrides();
                        ValidateGenericParameterDefaults();
                        ValidateGenericVariancePositions();
                        ValidateMainEntryPoints();
                    });
                context.Diagnostics.SortSince(diagStart);
            }
            else
            {
                ValidateTraitImplementations();
                ValidateTypeLayoutsAndSizedness();
                CheckDuplicateAndPartialFunctions();
                CheckDuplicateVariables();
                CheckDuplicateProperties();
                ValidateModifiers();
                ValidateMethodOverrides();
                ValidateGenericParameterDefaults();
                ValidateGenericVariancePositions();
                ValidateMainEntryPoints();
            }
            ValidateConstructorBaseInitializers();
        }
    }

    /// <summary>Resolves top-level statements in <paramref name="root"/> under its synthetic <c>&lt;ModuleInit&gt;</c> function scope.</summary>
    private void ResolveTopLevelStatements(CompilationUnit root)
    {
        var scope = context.GetSyntaxScope(root, context.GlobalScope);
        SymbolHandle? moduleInit = null;
        Scope statementScope = scope;

        for (int i = 0; i < context.FunctionSymbols.Count; i++)
        {
            var function = context.FunctionSymbols[i];
            if (function.Syntax is null && ReferenceEquals(function.EnclosingScope, scope))
            {
                moduleInit = context.MakeHandle(TableId.FuncDef, i);
                statementScope = GetOwnedScope(moduleInit.Value, function);
                break;
            }
        }

        if (moduleInit is null)
            return;

        foreach (var member in root.Members)
            ResolveTopLevel(member, statementScope, moduleInit.Value);
    }

    /// <summary>Recursively resolves top-level block, namespace, expression, return, and <c>goto</c> nodes.</summary>
    private void ResolveTopLevel(TopLevel node, Scope scope, SymbolHandle containingFunction)
    {
        switch (node)
        {
            case TopLevelBlockDeclaration block:
                {
                    var blockScope = context.GetSyntaxScope(block, scope);
                    foreach (var member in block.Members)
                        ResolveTopLevel(member, blockScope, containingFunction);
                    break;
                }
            case NamespaceDeclaration declaration when declaration.Body is NamespaceBlockBody body:
                {
                    var blockScope = context.GetSyntaxScope(body, scope);
                    foreach (var member in body.Members)
                        ResolveTopLevel(member, blockScope, containingFunction);
                    break;
                }
            case TopLevelExpressionStatement statement:
                ResolveExpression(statement.Expression, scope, containingFunction);
                break;
            case TopLevelReturnStatement statement:
                ResolveExpression(statement.Statement.Expression, scope, containingFunction);
                break;
            case TopLevelGotoStatement statement:
                ResolveLabelReference(statement, context.GetScopedSymbolPart(statement.Identifier), containingFunction);
                break;
        }
    }

    /// <summary>Resolves applied attributes and parameter declarations on a top-level attribute symbol.</summary>
    private void ResolveAttributeDeclaration(AttributeSymbol symbol, AttributeSignature? syntax)
    {
        if (syntax is null)
            return;

        symbol.Attributes = ResolveAttributes(syntax.Attributes, symbol.EnclosingScope);

        foreach (var handle in symbol.Parameters)
        {
            if (context.GetParameterSymbol(handle) is { } parameter)
                ResolveParameter(parameter);
        }
    }

    /// <summary>
    /// Resolves attributes, base types, implicit bases, callable requirements, generic constraints/parameters,
    /// and members or variants for a top-level type symbol.
    /// </summary>
    private void ResolveType(SymbolHandle ownerHandle, TypeSymbol symbol, TypeDeclaration? syntax, bool skipConstraints = false)
    {
        if (syntax is null)
            return;

        currentTypeSymbol = symbol;
        currentTypeHandle = ownerHandle;

        var scope = GetOwnedScope(ownerHandle, symbol);
        var ownerSelfType = BuildSelfTypeRef(ownerHandle, symbol.Name.Text, symbol.GenericParameters);
        symbol.Attributes = ResolveAttributes(syntax.Attributes, symbol.EnclosingScope);
        symbol.BaseTypes = ResolveBaseTypes(syntax.Base, scope, ownerHandle, symbol.Name.Text, isExtension: false, ownerSelfType);
        ApplyImplicitBases(ownerHandle, symbol, syntax);
        ValidateCallableImplementation(symbol.BaseTypes, ownerHandle, symbol, syntax);

        if (!skipConstraints)
            ResolveTypeConstraints(syntax.Constraints, symbol.GenericParameters, scope, ownerHandle: ownerHandle);
        ResolveGenericParameterDeclarations(syntax.Name, symbol.GenericParameters, scope);

        if (symbol is ISumTypeSymbol sumType)
            ResolveSumType(ownerHandle, sumType, symbol, syntax, scope);
        else
            PopulateProductMembers(ownerHandle, symbol);
    }

    /// <summary>Constructs the self <see cref="TypeRef"/> for a type symbol, including generic parameters when present.</summary>
    private TypeRef BuildSelfTypeRef(SymbolHandle handle, string name, IReadOnlyList<SymbolHandle> genericParams) =>
        ResolutionContext.BuildOwnerSelfTypeRef(handle, name, genericParams);

    /// <summary>
    /// Resolves a type or extension base clause, validating sealed/closed inheritance, duplicate traits,
    /// extracting <c>self</c>-rebindable trait templates, and registering trait conformances.
    /// </summary>
    private List<TypeRef> ResolveBaseTypes(
        TypeBaseClause? baseClause,
        Scope scope,
        SymbolHandle ownerHandle,
        string ownerName,
        bool isExtension,
        TypeRef ownerTargetType)
    {
        if (baseClause is null || baseClause.BaseTypes.Count == 0)
            return [];

        var result = new List<TypeRef>(baseClause.BaseTypes.Count);
        var seenTraitsInClause = new List<(SymbolHandle IfaceH, TypeRef TraitType)>();
        var negativeTraitsInClause = new List<(SymbolHandle IfaceH, TypeRef TraitType)>();
        var unwrappedOwnerH = context.UnwrapAlias(ownerHandle);
        bool isOwnerIntrinsic = !isExtension && context.DiscoveredIntrinsics.IsIntrinsicType(unwrappedOwnerH);
        (bool isOwnerTypeSym, TypeKind ownerKind) = !isExtension
            ? context.GetSymbol(ownerHandle) switch
            {
                TypeSymbol ots => (true, ots.TypeKind),
                _ => (false, TypeKind.Struct)
            }
            : (false, TypeKind.Struct);
        bool isOwnerTrait = isOwnerTypeSym && ownerKind == TypeKind.Trait;

        for (int i = 0; i < baseClause.BaseTypes.Count; i++)
        {
            var item = baseClause.BaseTypes[i];
            var baseRef = ResolveType(item.Type, scope, isTraitBoundContext: true, implicitThisTarget: ownerTargetType, isConformanceOrConstraintContext: true);

            if (item.Polarity == EishoCodec.TraitBoundPolarity.Relaxed)
            {
                context.Diagnostics.ReportInvalidPolarityBound(
                    item.PolarityToken?.Span ?? item.GetSpan() ?? default,
                    "relaxed bound '?' is only allowed in 'where' clauses, not in base/impl clauses",
                    item.GetSource());
                continue;
            }

            if (item.Polarity == EishoCodec.TraitBoundPolarity.Negative)
            {
                if (baseRef.IsError || baseRef.Handle is not { } negRawH)
                    continue;
                var negUnwrappedH = context.UnwrapAlias(negRawH);
                if (context.GetSymbol(negUnwrappedH) is not TypeSymbol { TypeKind: TypeKind.Trait })
                {
                    context.Diagnostics.ReportInvalidPolarityBound(
                        item.GetSpan() ?? item.Type.GetSpan() ?? default,
                        $"negative impl '!' can only be applied to traits, not '{baseRef.ToDisplayString(context)}'",
                        item.GetSource());
                    continue;
                }

                if (seenTraitsInClause.Any(s => s.IfaceH == negUnwrappedH))
                {
                    context.Diagnostics.ReportContradictoryPolarityBounds(
                        item.GetSpan() ?? default,
                        $"'{ownerName}' cannot both implement and opt out of '{baseRef.ToDisplayString(context)}'",
                        item.GetSource());
                    continue;
                }

                // Check against already-registered positive conformances on the same owner type (same module or cross-module).
                if (HasPositiveConformanceOnOwner(ownerTargetType, negUnwrappedH))
                {
                    context.Diagnostics.ReportContradictoryPolarityBounds(
                        item.GetSpan() ?? default,
                        $"'{ownerName}' cannot opt out of '{baseRef.ToDisplayString(context)}' because it already implements it",
                        item.GetSource());
                    continue;
                }

                negativeTraitsInClause.Add((negUnwrappedH, baseRef));
                if (!isExtension && context.GetSymbol(ownerHandle) is TypeSymbol negOwnerType)
                    negOwnerType.NegativeBases.Add(baseRef);
                else if (isExtension && context.GetExtensionSymbol(ownerHandle) is { } negExt)
                    negExt.NegativeBases.Add(baseRef);
                continue;
            }

            result.Add(baseRef);

            if (baseRef.IsError || baseRef.Handle is not { } rawBaseH)
                continue;

            var unwrappedBaseH = context.UnwrapAlias(rawBaseH);
            if (negativeTraitsInClause.Any(n => n.IfaceH == unwrappedBaseH))
            {
                context.Diagnostics.ReportContradictoryPolarityBounds(
                    item.GetSpan() ?? default,
                    $"'{ownerName}' cannot both implement and opt out of '{baseRef.ToDisplayString(context)}'",
                    item.GetSource());
                continue;
            }

            // Decision #6: explicit `: !Trait` on an auto trait or intrinsic marker forbids positive impls (same or downstream module).
            if (HasDisallowedPositiveAgainstNegativeImpl(ownerTargetType, unwrappedBaseH))
            {
                context.Diagnostics.ReportContradictoryPolarityBounds(
                    item.GetSpan() ?? default,
                    $"cannot implement '{baseRef.ToDisplayString(context)}' for '{ownerName}' because it declares '!{baseRef.ToDisplayString(context)}'",
                    item.GetSource());
                continue;
            }
            var baseTypeSym = context.GetSymbol(unwrappedBaseH) as TypeSymbol;
            bool isTypeSym = baseTypeSym is not null;
            TypeKind baseKind = baseTypeSym?.TypeKind ?? TypeKind.Struct;
            TypeFlags baseFlags = baseTypeSym?.Flags ?? TypeFlags.None;

            if (!isExtension && isOwnerTypeSym && !isOwnerTrait && isTypeSym && baseKind != TypeKind.Trait)
            {
                if (ownerKind == TypeKind.Class && baseKind != TypeKind.Class)
                {
                    context.Diagnostics.ReportInvalidCrossKindInheritance(
                        item.Type.GetSpan() ?? default,
                        ownerName,
                        "class",
                        baseTypeSym!.Name.Text,
                        baseKind.ToString().ToLowerInvariant(),
                        item.GetSource());
                    continue;
                }

                if (ownerKind != TypeKind.Class && baseKind == TypeKind.Class)
                {
                    bool isStructToObjectIntrinsic =
                        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structIntrH) &&
                        unwrappedOwnerH == structIntrH &&
                        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Object, out var objIntrH) &&
                        unwrappedBaseH == objIntrH;

                    if (!isStructToObjectIntrinsic)
                    {
                        context.Diagnostics.ReportInvalidCrossKindInheritance(
                            item.Type.GetSpan() ?? default,
                            ownerName,
                            ownerKind.ToString().ToLowerInvariant(),
                            baseTypeSym!.Name.Text,
                            "class",
                            item.GetSource());
                        continue;
                    }
                }
            }

            if (isTypeSym && !isOwnerIntrinsic)
            {
                bool isSealedViolation = baseFlags.HasFlag(TypeFlags.Sealed);
                bool isClosedCrossModuleViolation = !isSealedViolation &&
                    baseFlags.HasFlag(TypeFlags.Closed) &&
                    !context.IsDeclaredInCurrentProject(unwrappedBaseH);

                if (isSealedViolation || isClosedCrossModuleViolation)
                {
                    context.Diagnostics.ReportCannotDeriveFromSealedOrClosedType(
                        item.Type.GetSpan() ?? default,
                        baseTypeSym!.Name.Text,
                        baseKind,
                        isClosed: isClosedCrossModuleViolation,
                        item.GetSource(),
                        baseTypeSym.Syntax?.Name.GetSpan(),
                        baseTypeSym.Syntax?.GetSource());
                    continue;
                }
            }

            bool isTrait = isTypeSym && baseKind == TypeKind.Trait;
            if (!isTrait)
                continue;

            bool isMarkerTrait = context.IsBuiltInLayoutTrait(unwrappedBaseH) ||
                (context.DiscoveredIntrinsics.TryGetKind(unwrappedBaseH, out var markerKind) &&
                 markerKind is IntrinsicTypeKind.Managed or IntrinsicTypeKind.Transfer or IntrinsicTypeKind.PureDeref);

            if (!isMarkerTrait)
            {
                bool ownerIsManaged = !isExtension
                    ? IsManagedHandle(context, unwrappedOwnerH)
                    : IsManagedType(context, ownerTargetType);
                bool baseIsManagedTrait = baseFlags.HasFlag(TypeFlags.Managed);

                if (ownerIsManaged && !baseIsManagedTrait)
                {
                    string baseDisplayName = baseTypeSym!.Name.Text;
                    context.Diagnostics.ReportManagedTraitSegregationError(
                        item.Type.GetSpan() ?? default,
                        $"managed type '{ownerName}' cannot implement unmanaged trait '{baseDisplayName}'",
                        $"unmanaged trait '{baseDisplayName}' cannot be implemented by a managed type",
                        $"declare '{baseDisplayName}' as a 'managed trait' (or use its managed trait counterpart)",
                        item.GetSource());
                    continue;
                }

                if (!isExtension && isOwnerTrait && !ownerIsManaged && baseIsManagedTrait)
                {
                    string baseDisplayName = baseTypeSym!.Name.Text;
                    context.Diagnostics.ReportManagedTraitSegregationError(
                        item.Type.GetSpan() ?? default,
                        $"unmanaged trait '{ownerName}' cannot inherit from managed trait '{baseDisplayName}'",
                        $"cannot inherit managed trait '{baseDisplayName}'",
                        $"mark '{ownerName}' as 'managed trait' or remove '{baseDisplayName}'",
                        item.GetSource());
                    continue;
                }
            }

            // Clarification #1: A single type or extension definition cannot implement the same trait twice
            // in its base list (even with different visibilities).
            bool duplicateInClause = false;
            foreach (var (prevH, prevType) in seenTraitsInClause)
            {
                if (prevH == unwrappedBaseH && prevType.Equals(baseRef))
                {
                    duplicateInClause = true;
                    break;
                }
            }

            if (duplicateInClause)
            {
                context.Diagnostics.ReportConflictingTraitConformance(
                    item.GetSpan() ?? default,
                    ownerName,
                    baseRef.ToDisplayString(context),
                    "an trait cannot appear more than once in the same base list",
                    item.GetSource());
                continue;
            }

            seenTraitsInClause.Add((unwrappedBaseH, baseRef));

            Accessibility acc = item.VisibilityModifier?.MatchingKind switch
            {
                MatchingKeywordKind.Public => Accessibility.Public,
                MatchingKeywordKind.Internal => Accessibility.Internal,
                MatchingKeywordKind.Protected => Accessibility.Protected,
                MatchingKeywordKind.Private => Accessibility.Private,
                _ => Accessibility.Public
            };

            TypeRef? derivedTemplate = (!isExtension && !isOwnerTrait)
                ? BuildSelfDerivedTraitTemplate(item.Type, baseRef, unwrappedOwnerH, unwrappedBaseH)
                : null;

            context.RegisterConformance(
                ownerTargetType,
                baseRef,
                unwrappedBaseH,
                acc,
                ownerHandle,
                isExtension,
                item,
                derivedTemplate);
        }

        return result;
    }

    /// <summary>
    /// Validates that at most one non-private conformance exists within the current module
    /// for each target type and trait instantiation pair.
    /// </summary>
    private bool HasPositiveConformanceOnOwner(TypeRef ownerTargetType, SymbolHandle traitH)
    {
        if (ownerTargetType.Handle is not { } rawOwnerH)
            return false;
        var uOwner = context.UnwrapAlias(rawOwnerH);
        foreach (var conf in context.Conformances)
        {
            if (conf.TargetType.Handle is { } ctH && context.UnwrapAlias(ctH) == uOwner &&
                context.UnwrapAlias(conf.TraitHandle) == traitH)
            {
                return true;
            }
        }
        return false;
    }

    private bool HasDisallowedPositiveAgainstNegativeImpl(TypeRef ownerTargetType, SymbolHandle traitH)
    {
        var traitSym = context.GetTypeSymbol(traitH);
        bool isAutoOrIntrinsic = traitSym?.Flags.HasFlag(TypeFlags.Auto) == true ||
                                 (context.DiscoveredIntrinsics.TryGetKind(traitH, out var ik) &&
                                  ik is IntrinsicTypeKind.Sized or IntrinsicTypeKind.Managed or IntrinsicTypeKind.Copy or IntrinsicTypeKind.Move);
        if (!isAutoOrIntrinsic)
            return false;

        SymbolHandle ownerH = default;
        if (ownerTargetType.SpecialType is GenericSemanticType g)
            ownerH = context.UnwrapAlias(g.TargetHandle);
        else if (ownerTargetType.Handle is { } rh)
            ownerH = context.UnwrapAlias(rh);

        if (ownerH != default && context.GetSymbol(ownerH) is TypeSymbol ts)
        {
            for (int i = 0; i < ts.NegativeBases.Count; i++)
            {
                if (ts.NegativeBases[i].Handle is { } nbh && context.UnwrapAlias(nbh) == traitH)
                    return true;
            }
        }

        // Check same-module negative extensions on the exact target.
        for (int i = 0; i < context.ExtensionSymbols.Count; i++)
        {
            var ext = context.ExtensionSymbols[i];
            if (ext.NegativeBases.Count == 0 || ext.GenericParameters.Count > 0)
                continue;
            if (!ext.TargetTypeRef.Equals(ownerTargetType))
                continue;
            for (int nb = 0; nb < ext.NegativeBases.Count; nb++)
            {
                if (ext.NegativeBases[nb].Handle is { } nbh && context.UnwrapAlias(nbh) == traitH)
                    return true;
            }
        }

        return false;
    }

    private void ValidateModuleConformanceUniqueness()
    {
        // Phase 2: Within a single module, reject non-private overlapping implementations of the same (target, trait)
        // across BOTH handle and non-handle targets (tuples, slices, arrays, pointers, references, functions),
        // while allowing mutually exclusive polarity bounds (e.g. `where T : Copy` vs `where T : !Copy`).
        var nonPrivateByTrait = new Dictionary<SymbolHandle, List<TraitConformance>>();

        foreach (var conf in context.Conformances)
        {
            if (conf.Accessibility == Accessibility.Private)
                continue;

            var key = context.UnwrapAlias(conf.TraitHandle);
            if (!nonPrivateByTrait.TryGetValue(key, out var list))
            {
                list = [];
                nonPrivateByTrait[key] = list;
            }
            list.Add(conf);
        }

        foreach (var (_, list) in nonPrivateByTrait)
        {
            if (list.Count <= 1)
                continue;

            var seen = new List<TraitConformance>();
            foreach (var conf in list)
            {
                bool matchesExisting = false;
                for (int i = 0; i < seen.Count; i++)
                {
                    var prev = seen[i];
                    if (!prev.TraitType.Equals(conf.TraitType))
                        continue;

                    if (AreConformanceTargetsOverlapping(prev, conf))
                    {
                        matchesExisting = true;
                        break;
                    }
                }

                if (!matchesExisting)
                {
                    seen.Add(conf);
                    continue;
                }

                var span = conf.Syntax?.GetSpan() ?? default;
                var source = conf.Syntax?.GetSource();
                context.Diagnostics.ReportConflictingTraitConformance(
                    span,
                    conf.TargetType.ToDisplayString(context),
                    conf.TraitType.ToDisplayString(context),
                    $"multiple non-private implementations visible within module '{context.ModuleName}'",
                    source);
            }
        }
    }

    private bool AreConformanceTargetsOverlapping(TraitConformance a, TraitConformance b)
    {
        if (a.TargetType.Equals(b.TargetType))
        {
            if (a.TargetType.Handle is { Kind: SymbolKind.GenericParameter } gpA &&
                b.TargetType.Handle is { Kind: SymbolKind.GenericParameter } gpB &&
                context.GetGenericParameterSymbol(gpA) is { } symA &&
                context.GetGenericParameterSymbol(gpB) is { } symB)
            {
                if (ArePolarityBoundsMutuallyExclusive(symA, symB))
                    return false;
                return AreNormalizedGenericBoundsEqual(symA, symB);
            }
            return true;
        }

        // Two bare generic blanket parameters (distinct GenericParameter handles) targeting the same trait:
        // reject as MH0565 only when their normalized bounds are equivalent; distinct bounds are handled
        // by specificity subsumption or lookup-time MH0567 ambiguity (matching UnifiedOperatorResolutionTests).
        if (a.TargetType.Handle is { Kind: SymbolKind.GenericParameter } rawGpA &&
            b.TargetType.Handle is { Kind: SymbolKind.GenericParameter } rawGpB &&
            context.GetGenericParameterSymbol(rawGpA) is { } gSymA &&
            context.GetGenericParameterSymbol(rawGpB) is { } gSymB)
        {
            if (ArePolarityBoundsMutuallyExclusive(gSymA, gSymB))
                return false;
            return AreNormalizedGenericBoundsEqual(gSymA, gSymB);
        }

        return false;
    }

    private bool AreNormalizedGenericBoundsEqual(GenericParameterSymbol a, GenericParameterSymbol b)
    {
        if (a.GetEffectiveSizedPolarity(context) != b.GetEffectiveSizedPolarity(context))
            return false;
        if (a.GetEffectiveManagedPolarity(context) != b.GetEffectiveManagedPolarity(context))
            return false;
        if (a.RequiresStruct(context) != b.RequiresStruct(context))
            return false;
        if (a.RequiresClass(context) != b.RequiresClass(context))
            return false;

        // Compare non-intrinsic explicit trait bounds as normalized (handle, polarity) sets.
        var setA = new HashSet<(SymbolHandle, EishoCodec.TraitBoundPolarity)>();
        for (int i = 0; i < a.TraitBounds.Count; i++)
        {
            var tb = a.TraitBounds[i];
            if (tb.Trait.Handle is { } h)
                setA.Add((context.UnwrapAlias(h), tb.Polarity));
        }

        var setB = new HashSet<(SymbolHandle, EishoCodec.TraitBoundPolarity)>();
        for (int i = 0; i < b.TraitBounds.Count; i++)
        {
            var tb = b.TraitBounds[i];
            if (tb.Trait.Handle is { } h)
                setB.Add((context.UnwrapAlias(h), tb.Polarity));
        }

        return setA.SetEquals(setB);
    }

    private bool ArePolarityBoundsMutuallyExclusive(GenericParameterSymbol a, GenericParameterSymbol b)
    {
        // Built-in Sized / !Sized exclusivity.
        var sizedA = a.GetEffectiveSizedPolarity(context);
        var sizedB = b.GetEffectiveSizedPolarity(context);
        if ((sizedA == EishoCodec.TraitBoundPolarity.Positive && sizedB == EishoCodec.TraitBoundPolarity.Negative) ||
            (sizedA == EishoCodec.TraitBoundPolarity.Negative && sizedB == EishoCodec.TraitBoundPolarity.Positive))
            return true;

        // Built-in Managed / !Managed exclusivity.
        var managedA = a.GetEffectiveManagedPolarity(context);
        var managedB = b.GetEffectiveManagedPolarity(context);
        if ((managedA == EishoCodec.TraitBoundPolarity.Positive && managedB == EishoCodec.TraitBoundPolarity.Negative) ||
            (managedA == EishoCodec.TraitBoundPolarity.Negative && managedB == EishoCodec.TraitBoundPolarity.Positive))
            return true;

        // Built-in Class vs Struct exclusivity (`Class` cannot be `Struct` and vice versa).
        bool aClass = a.RequiresClass(context);
        bool bClass = b.RequiresClass(context);
        bool aStruct = a.RequiresStruct(context);
        bool bStruct = b.RequiresStruct(context);
        if ((aClass && bStruct) || (bClass && aStruct))
            return true;

        // Explicit positive vs negative bound on the same trait.
        for (int i = 0; i < a.TraitBounds.Count; i++)
        {
            var ba = a.TraitBounds[i];
            if (ba.Polarity == EishoCodec.TraitBoundPolarity.Relaxed || ba.Trait.Handle is not { } ha)
                continue;
            var uha = context.UnwrapAlias(ha);

            for (int j = 0; j < b.TraitBounds.Count; j++)
            {
                var bb = b.TraitBounds[j];
                if (bb.Polarity == EishoCodec.TraitBoundPolarity.Relaxed || bb.Trait.Handle is not { } hb)
                    continue;
                if (context.UnwrapAlias(hb) != uha)
                    continue;
                if ((ba.Polarity == EishoCodec.TraitBoundPolarity.Positive && bb.Polarity == EishoCodec.TraitBoundPolarity.Negative) ||
                    (ba.Polarity == EishoCodec.TraitBoundPolarity.Negative && bb.Polarity == EishoCodec.TraitBoundPolarity.Positive))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Applies implicit base types (<c>Struct</c>, <c>Enum</c>, <c>Class</c>, <c>Object</c>) to a top-level type symbol when applicable.</summary>
    private void ApplyImplicitBases(SymbolHandle handle, TypeSymbol symbol, TypeDeclaration? syntax)
    {
        switch (symbol.TypeKind)
        {
            case TypeKind.Struct:
                ApplyImplicitStructBasesCore(handle, symbol.Name.Text, symbol.BaseTypes, syntax, b => symbol.BaseTypes = b);
                break;
            case TypeKind.Enum:
                ApplyImplicitEnumBasesCore(handle, symbol.Name.Text, symbol.BaseTypes, syntax, b => symbol.BaseTypes = b);
                break;
            case TypeKind.Union:
                ApplyImplicitUnionBasesCore(symbol.BaseTypes, b => symbol.BaseTypes = b);
                break;
            case TypeKind.Class:
                ApplyImplicitClassBasesCore(handle, symbol.BaseTypes, b => symbol.BaseTypes = b);
                break;
        }
    }

    /// <summary>
    /// Implements implicit deriving rules for structs:
    /// <list type="bullet">
    ///   <item><description><c>Struct</c> implicitly derives <c>Object</c> when <c>Object</c> is declared.</description></item>
    ///   <item><description>All other structs (excluding <c>Never</c>) implicitly derive from <c>Struct</c>.</description></item>
    /// </list>
    /// </summary>
    private void ApplyImplicitStructBasesCore(SymbolHandle handle, string typeName, IReadOnlyList<TypeRef> existingBases, TypeDeclaration? syntax, Action<List<TypeRef>> setBaseTypes)
    {
        bool isStruct = context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structH) && handle == structH;
        bool isObjectDeclared = context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Object, out var objH);

        if (isStruct)
        {
            if (isObjectDeclared && objH != default && !existingBases.Any(b => b.Handle == objH))
            {
                var updated = InsertImplicitStructOrEnumBase(existingBases, TypeRef.Resolved(objH));
                setBaseTypes(updated);
            }
            return;
        }

        bool isNever = context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Never, out var neverH) && handle == neverH;
        if (isNever)
            return;

        // All other structs derive from Struct
        if (structH != default)
        {
            var structRef = TypeRef.Resolved(structH);
            if (!existingBases.Any(b => b.Handle == structH))
            {
                var updated = InsertImplicitStructOrEnumBase(existingBases, structRef);
                setBaseTypes(updated);
            }
        }
        else if (context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null)
        {
            var span = syntax?.Name.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "struct declaration", KnownIntrinsics.Struct, syntax?.GetSource());
        }
    }

    /// <summary>Inserts an implicit <c>Struct</c> or <c>Enum</c> base immediately after any explicit non-trait bases.</summary>
    private List<TypeRef> InsertImplicitStructOrEnumBase(IReadOnlyList<TypeRef> existingBases, TypeRef implicitBaseRef)
    {
        int lastNonTraitIndex = -1;
        for (int i = 0; i < existingBases.Count; i++)
        {
            if (existingBases[i].Handle is { } baseH)
            {
                var baseSym = context.GetSymbol(context.UnwrapAlias(baseH));
                if (baseSym is not null && !IsTraitSymbol(baseSym))
                    lastNonTraitIndex = i;
            }
        }

        var updated = new List<TypeRef>(existingBases.Count + 1);
        updated.AddRange(existingBases);
        updated.Insert(lastNonTraitIndex + 1, implicitBaseRef);
        return updated;
    }

    /// <summary>
    /// Implements implicit deriving rules for enums: all user-defined enum declarations implicitly derive from <c>Enum</c>.
    /// </summary>
    private void ApplyImplicitEnumBasesCore(SymbolHandle handle, string typeName, IReadOnlyList<TypeRef> existingBases, TypeDeclaration? syntax, Action<List<TypeRef>> setBaseTypes)
    {
        bool isEnum = context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Enum, out var enumH) && handle == enumH;

        if (isEnum)
            return;

        if (enumH != default)
        {
            var enumRef = TypeRef.Resolved(enumH);
            if (!existingBases.Any(b => b.Handle == enumH))
            {
                var updated = InsertImplicitStructOrEnumBase(existingBases, enumRef);
                setBaseTypes(updated);
            }
        }
        else if (context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null)
        {
            var span = syntax?.Name.GetSpan() ?? default;
            context.Diagnostics.ReportMissingIntrinsicForSyntax(span, "enum declaration", KnownIntrinsics.Enum, syntax?.GetSource());
        }
    }

    /// <summary>Implicitly derives user union declarations from <c>Struct</c> when declared.</summary>
    private void ApplyImplicitUnionBasesCore(IReadOnlyList<TypeRef> existingBases, Action<List<TypeRef>> setBaseTypes)
    {
        if (!context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structH) || structH == default)
            return;

        if (!existingBases.Any(b => b.Handle == structH))
            setBaseTypes(InsertImplicitStructOrEnumBase(existingBases, TypeRef.Resolved(structH)));
    }

    /// <summary>Implicitly derives <c>Class</c> from <c>Object</c> and user classes without an explicit class base from <c>Class</c>.</summary>
    private void ApplyImplicitClassBasesCore(SymbolHandle handle, IReadOnlyList<TypeRef> existingBases, Action<List<TypeRef>> setBaseTypes)
    {
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Object, out var objectH);
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Class, out var classRootH);

        if (handle == objectH)
            return;

        if (handle == classRootH)
        {
            if (objectH != default && !existingBases.Any(b => b.Handle == objectH))
                setBaseTypes(InsertImplicitStructOrEnumBase(existingBases, TypeRef.Resolved(objectH)));
            return;
        }

        bool hasExplicitClassBase = existingBases.Any(b =>
        {
            if (b.Handle is not { } bh)
                return false;
            var ub = context.UnwrapAlias(bh);
            return context.GetSymbol(ub) is TypeSymbol { TypeKind: TypeKind.Class };
        });

        if (hasExplicitClassBase)
            return;

        var targetBaseH = classRootH != default ? classRootH : objectH;
        if (targetBaseH != default && !existingBases.Any(b => b.Handle == targetBaseH))
            setBaseTypes(InsertImplicitStructOrEnumBase(existingBases, TypeRef.Resolved(targetBaseH)));
    }

    /// <summary>
    /// Validates lifecycle operator exclusivity rules (Destructor NAND Copy MH0561 and Copy NAND Move MH0562)
    /// across direct trait declarations, linearized ancestor bases, fields, and extensions.
    /// </summary>
    private void ValidateAllLifecycleOperatorCombinations()
    {
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyIntrinsicH);
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveIntrinsicH);

        var confsByTarget = new Dictionary<SymbolHandle, List<SymbolHandle>>();
        for (int ci = 0; ci < context.Conformances.Count; ci++)
        {
            var conf = context.Conformances[ci];
            if (conf.InheritedFromTypeHandle is not null || conf.TargetType.Handle is not { } cth)
                continue;
            var uTarget = context.UnwrapAlias(cth);
            if (!confsByTarget.TryGetValue(uTarget, out var list))
            {
                list = [];
                confsByTarget[uTarget] = list;
            }
            list.Add(context.UnwrapAlias(conf.TraitHandle));
        }

        var directTraits = new List<SymbolHandle>();
        var seenIface = new HashSet<SymbolHandle>();
        for (int i = 0; i < context.TypeSymbols.Count; i++)
        {
            var type = context.TypeSymbols[i];
            if (type.Syntax is { } syn && type.TypeKind is not (TypeKind.Trait or TypeKind.Class))
            {
                directTraits.Clear();
                seenIface.Clear();
                ValidateTypeLifecycleCombinations(
                    type.BaseTypes,
                    type.LinearizedBases,
                    context.MakeHandle(TableId.TypeDef, i),
                    type.Name.Text,
                    syn.Name.GetSpan() ?? default,
                    syn.GetSource(),
                    copyIntrinsicH,
                    moveIntrinsicH,
                    confsByTarget,
                    directTraits,
                    seenIface);
            }
        }
    }

    /// <summary>
    /// Validates lifecycle operator exclusivity (<c>Destructor</c> NAND <c>Copy</c> and <c>Copy</c> NAND <c>Move</c>)
    /// for a single concrete type, including its linearized ancestors and instance fields.
    /// </summary>
    private void ValidateTypeLifecycleCombinations(
        IReadOnlyList<TypeRef> directBases,
        IReadOnlyList<SymbolHandle> linearizedBases,
        SymbolHandle typeHandle,
        string typeName,
        TextSpan span,
        SourceText? source,
        SymbolHandle copyIntrinsicH,
        SymbolHandle moveIntrinsicH,
        Dictionary<SymbolHandle, List<SymbolHandle>> confsByTarget,
        List<SymbolHandle> directTraits,
        HashSet<SymbolHandle> seenIface)
    {
        bool declaresDestructor = false;
        bool declaresCopy = false;
        bool declaresMove = false;

        void CollectDirectTraits(TypeRef bt)
        {
            if (!bt.IsResolved || bt.Handle is not { } bh)
                return;
            var ubh = context.UnwrapAlias(bh);
            if (context.GetSymbol(ubh) is not (TypeSymbol { TypeKind: TypeKind.Trait }))
                return;
            if (!seenIface.Add(ubh))
                return;
            directTraits.Add(ubh);
            IReadOnlyList<TypeRef> next = context.GetSymbol(ubh) switch
            {
                TypeSymbol ts => ts.BaseTypes,
                _ => []
            };
            for (int ni = 0; ni < next.Count; ni++)
                CollectDirectTraits(next[ni]);
        }

        for (int bi = 0; bi < directBases.Count; bi++)
            CollectDirectTraits(directBases[bi]);

        // Also check direct conformances (e.g., extensions implementing Copy on this type)
        var unwrappedTypeH = context.UnwrapAlias(typeHandle);
        if (confsByTarget.TryGetValue(unwrappedTypeH, out var targetTraits))
        {
            for (int ti = 0; ti < targetTraits.Count; ti++)
            {
                var cih = targetTraits[ti];
                if (HasOperatorOnTrait(cih, OperatorKind.Destructor) || HasOperatorOnTrait(cih, OperatorKind.Finalizer))
                    declaresDestructor = true;
                else if (HasOperatorOnTrait(cih, OperatorKind.Move) || (moveIntrinsicH != default && cih == moveIntrinsicH))
                    declaresMove = true;
                if (HasOperatorOnTrait(cih, OperatorKind.Copy) || (copyIntrinsicH != default && cih == copyIntrinsicH))
                    declaresCopy = true;
            }
        }

        foreach (var ifaceH in directTraits)
        {
            if (HasOperatorOnTrait(ifaceH, OperatorKind.Destructor) || HasOperatorOnTrait(ifaceH, OperatorKind.Finalizer))
                declaresDestructor = true;
            else if (HasOperatorOnTrait(ifaceH, OperatorKind.Move) || (moveIntrinsicH != default && ifaceH == moveIntrinsicH))
                declaresMove = true;
            if (HasOperatorOnTrait(ifaceH, OperatorKind.Copy) || (copyIntrinsicH != default && ifaceH == copyIntrinsicH))
                declaresCopy = true;
        }

        if (HasOperatorOnType(typeHandle, OperatorKind.Destructor) || HasOperatorOnType(typeHandle, OperatorKind.Finalizer))
            declaresDestructor = true;
        if (HasOperatorOnType(typeHandle, OperatorKind.Copy))
            declaresCopy = true;
        if (HasOperatorOnType(typeHandle, OperatorKind.Move))
            declaresMove = true;

        if (declaresDestructor && declaresCopy)
        {
            context.Diagnostics.ReportDestructorNandCopy(span, typeName, source);
            return;
        }

        if (!declaresCopy)
            return;

        if (declaresMove)
        {
            context.Diagnostics.ReportCopyNandMove(span, typeName, source);
            return;
        }

        // One-way Move lock: any Move/Destructor ancestor or Move field forbids : Copy on derived/composite type.
        var classifier = new Ownership.OwnershipTypeClassifier(context);
        foreach (var bh in linearizedBases.Skip(1))
        {
            var ubh = context.UnwrapAlias(bh);
            var bSym = context.GetSymbol(ubh);
            if (bSym is TypeSymbol { TypeKind: TypeKind.Trait })
                continue;
            if (context.DiscoveredIntrinsics.TryGetKind(ubh, out var intrKind) &&
                intrKind is IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
                continue;

            if (classifier.Classify(TypeRef.Resolved(ubh)) == Ownership.OwnershipKind.Move)
            {
                context.Diagnostics.ReportCopyNandMove(span, typeName, source);
                return;
            }
        }

        foreach (var fh in Ownership.OwnershipTypeClassifier.GetAllStructFields(context, typeHandle))
        {
            if (context.GetFieldSymbol(fh) is { } field &&
                !field.Flags.HasFlag(VariableFlags.Static) &&
                classifier.Classify(field.Type) == Ownership.OwnershipKind.Move)
            {
                context.Diagnostics.ReportCopyNandMove(span, typeName, source);
                return;
            }
        }
    }

    /// <summary>
    /// Synthesizes implicit <c>Copy</c> or <c>Move</c> conformances for concrete non-generic types
    /// (and generic types with unconditional <c>Move</c>) lacking explicit transfer conformances.
    /// </summary>
    private void SynthesizeImplicitTransferConformances()
    {
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyH);
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveH);
        if (copyH == default && moveH == default)
            return;

        var classifier = new Ownership.OwnershipTypeClassifier(context);
        var ownConfs = new List<TraitConformance>();

        void TrySynthesizeForType(Symbol sym, SymbolHandle typeHandle, TypeKind kind, IReadOnlyList<SymbolHandle> gps)
        {
            if (kind == TypeKind.Trait || sym.Name.IsWildcard)
                return;

            var unwrapped = context.UnwrapAlias(typeHandle);
            if (context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var intrKind) &&
                intrKind is IntrinsicTypeKind.Never or IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
                return;

            var selfRef = BuildSelfTypeRef(unwrapped, sym.Name.Text, gps);
            ownConfs.Clear();
            context.CollectConformancesForTarget(unwrapped, ownConfs);
            bool hasExplicitCopy = false;
            bool hasExplicitMove = false;
            for (int ci = 0; ci < ownConfs.Count; ci++)
            {
                var c = ownConfs[ci];
                if (c.IsExtension)
                    continue;
                var traitH = context.UnwrapAlias(c.TraitHandle);
                if (traitH == copyH)
                    hasExplicitCopy = true;
                else if (traitH == moveH)
                    hasExplicitMove = true;
            }

            bool hasUnconditionalMove = classifier.HasExplicitLifecycle(selfRef);
            if (gps.Count > 0 && !hasUnconditionalMove)
            {
                // Ownership of generic aggregates without Destructor/Move depends on instantiation;
                // ResolutionContext.TryGetOrSynthesizeTransferConformance handles instantiated uses.
                return;
            }

            var kindClass = classifier.Classify(selfRef);
            SymbolHandle targetIfaceH = kindClass == Ownership.OwnershipKind.Copy ? copyH : moveH;
            if (targetIfaceH == default)
                return;
            if ((targetIfaceH == copyH && hasExplicitCopy) || (targetIfaceH == moveH && hasExplicitMove))
                return;

            var ifaceSym = context.GetTypeSymbol(targetIfaceH);
            string ifaceName = ifaceSym?.Name.Text ?? (targetIfaceH == copyH ? "Copy" : "Move");
            TypeRef ifaceTypeRef = ifaceSym is { GenericParameters.Count: > 0 }
                ? TypeRef.Generic(targetIfaceH, ifaceName, [selfRef])
                : TypeRef.Resolved(targetIfaceH);

            var synth = context.RegisterConformance(
                selfRef,
                ifaceTypeRef,
                targetIfaceH,
                Accessibility.Public,
                unwrapped,
                isExtension: false,
                syntax: null);
            synth.IsCompilerSynthesized = true;
        }

        for (int i = 0; i < context.TypeSymbols.Count; i++)
        {
            var t = context.TypeSymbols[i];
            TrySynthesizeForType(t, context.MakeHandle(TableId.TypeDef, i), t.TypeKind, t.GenericParameters);
        }

    }

    /// <summary>
    /// Validates that <c>Function</c> and <c>Method</c> types implement the <c>Callable</c> operator trait.
    /// </summary>
    private void ValidateCallableImplementation(IReadOnlyList<TypeRef> baseTypes, SymbolHandle typeHandle, TypeSymbol symbol, TypeDeclaration syntax)
    {
        bool isFunction = context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Function, out var fnH) && typeHandle == fnH;
        bool isMethod = context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Method, out var delH) && typeHandle == delH;
        if (!isFunction && !isMethod)
            return;

        bool implementsCallable = false;
        foreach (var baseType in baseTypes)
        {
            if (baseType.Handle is { } ifaceHandle && HasOperatorOnTrait(ifaceHandle, OperatorKind.Callable))
            {
                implementsCallable = true;
                break;
            }
        }

        if (!implementsCallable)
        {
            string intrinsicKind = isMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function;
            context.Diagnostics.ReportIntrinsicAbiMismatch(syntax.Name.GetSpan() ?? default, symbol.Name.Text, intrinsicKind, "must implement an operator trait marked with [OperatorFunction(\"Callable\")]", syntax.GetSource());
        }
    }

    /// <summary>Determines whether <paramref name="ifaceHandle"/> is registered as an operator trait for <paramref name="opKind"/>.</summary>
    private bool HasOperatorOnTrait(SymbolHandle ifaceHandle, OperatorKind opKind)
    {
        var list = context.DiscoveredOperators.GetOperators(opKind);
        foreach (var op in list)
        {
            if (op.TraitHandle == ifaceHandle)
                return true;
        }
        return false;
    }

    /// <summary>Determines whether <paramref name="typeHandle"/> directly matches a registered operator trait for <paramref name="opKind"/>.</summary>
    private bool HasOperatorOnType(SymbolHandle typeHandle, OperatorKind opKind)
    {
        var list = context.DiscoveredOperators.GetOperators(opKind);
        foreach (var op in list)
        {
            if (op.TraitHandle == typeHandle)
                return true;
        }
        return false;
    }

    /// <summary>Populates members and resolves discriminant, union constituents, and enum variant payloads for a sum type.</summary>
    private void ResolveSumType(SymbolHandle ownerHandle, ISumTypeSymbol sumType, Symbol symbol, TypeDeclaration syntax, Scope scope)
    {
        PopulateSumTypeMembers(sumType, scope);

        if (syntax.DiscriminantType is not null)
            sumType.DiscriminantType = ResolveType(syntax.DiscriminantType, scope);

        if (sumType.UnionVariants.Count > 0)
        {
            sumType.UnionConstituents.Clear();
            foreach (var variantHandle in sumType.UnionVariants)
            {
                if (context.GetUnionVariantSymbol(variantHandle) is { } uv && uv.Syntax is { } uvSyntax)
                {
                    uv.Attributes = ResolveAttributes(uvSyntax.Attributes, scope);
                    uv.Type = ResolveType(uvSyntax.Type, scope);
                    sumType.UnionConstituents.Add(uv.Type);
                }
            }
        }

        foreach (var variantHandle in sumType.EnumVariants)
        {
            if (context.GetEnumVariantSymbol(variantHandle) is { } vSym)
            {
                if (vSym.ExplicitValue is not null)
                    ResolveExpression(vSym.ExplicitValue, scope, ownerHandle);

                var variantScope = GetOwnedScope(variantHandle, vSym);
                foreach (var paramHandle in vSym.Parameters)
                {
                    if (context.GetParameterSymbol(paramHandle) is { } pSym && pSym.Syntax is { } pSyntax)
                        pSym.Type = ResolveType(pSyntax.Declarator.Type, variantScope);
                }
                foreach (var fieldHandle in vSym.Fields)
                {
                    if (context.GetFieldSymbol(fieldHandle) is { } fSym && fSym.Syntax is { } fSyntax && fSyntax.Type is not null)
                        fSym.Type = ResolveType(fSyntax.Type, variantScope);
                }
            }
        }
    }

    /// <summary>Resolves generic constraints, generic parameters, and the target type of an alias symbol, verifying constraint compatibility.</summary>
    private void ResolveAlias(SymbolHandle aliasHandle, AliasSymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        var scope = GetOwnedScope(aliasHandle, symbol);

        if (scope.Parent == context.GlobalScope && scope.UsingNamespaces.Count == 0)
        {
            foreach (var childNs in context.GlobalNamespace.Next.Values)
                scope.UsingNamespaces.Add(childNs);
        }

        ResolveTypeConstraints(symbol.Syntax.Constraints, symbol.GenericParameters, scope, symbol.SelfOutlivesLifetimes, ownerHandle: aliasHandle);
        ResolveGenericParameterDeclarations(symbol.Syntax.Name, symbol.GenericParameters, scope);

        bool isOwnedByTrait = symbol.ContainingSymbol is { } csH &&
            context.GetTypeSymbol(csH) is { TypeKind: TypeKind.Trait };

        if (symbol.Syntax.Bounds is { } boundsClause)
        {
            symbol.AssociatedBounds.Clear();
            foreach (var baseItem in boundsClause.BaseTypes)
                symbol.AssociatedBounds.Add(ResolveType(baseItem.Type, scope, isTraitBoundContext: true, isConformanceOrConstraintContext: true));
        }

        if (symbol.Syntax.Target is null)
        {
            symbol.IsAbstractAssociatedType = true;
            if (!isOwnedByTrait)
            {
                context.Diagnostics.ReportAbstractAliasOutsideTrait(
                    symbol.Syntax.Keyword.Span,
                    symbol.Name.Text,
                    symbol.Syntax.GetSource());
                symbol.Target = TypeRef.Error;
                return;
            }
            symbol.HasCompatibleConstraints = true;
            symbol.Target = TypeRef.Unresolved;
            return;
        }

        var target = ResolveType(symbol.Syntax.Target, scope, reportDiagnostics: !symbol.IsGlobalAlias);

        symbol.HasCompatibleConstraints = target.IsResolved &&
            ((target.IsSpecial && target.SpecialType is not GenericSemanticType) ||
             (target.Handle is { } handle && AliasConstraintsAreCompatible(handle, symbol.Syntax.Target, scope)));
        symbol.Target = symbol.HasCompatibleConstraints ? target : (symbol.IsGlobalAlias && !target.IsResolved ? TypeRef.Unresolved : TypeRef.Error);
    }

    /// <summary>Checks whether generic arguments supplied to an alias target satisfy the target declaration's sizedness and trait constraints.</summary>
    private bool AliasConstraintsAreCompatible(SymbolHandle target, TypeSyntax targetSyntax, Scope scope)
    {
        var targetParameters = GetGenericParameters(target);
        var targetArguments = GetGenericArguments(targetSyntax);

        if (targetParameters.Count == 0)
            return true;
        if (targetArguments.Count != targetParameters.Count)
            return false;

        var genericArgSubst = new Dictionary<SymbolHandle, TypeRef>(targetParameters.Count);
        var resolvedArgs = new List<TypeRef>(targetParameters.Count);
        for (int index = 0; index < targetParameters.Count; index++)
        {
            var argType = ResolveType(targetArguments[index], scope, reportDiagnostics: false);
            resolvedArgs.Add(argType);
            if (!argType.IsError && !argType.IsUnresolved)
                genericArgSubst[targetParameters[index]] = argType;
        }

        for (int index = 0; index < targetParameters.Count; index++)
        {
            if (targetParameters[index].Kind is not SymbolKind.GenericParameter ||
                context.GetGenericParameterSymbol(targetParameters[index]) is not { } parameter)
                return false;

            if (parameter.ParameterKind != GenericParameterKind.Type || targetArguments[index] is LiteralGenericArgument)
                continue;

            var argType = resolvedArgs[index];
            if (argType.IsError || argType.IsUnresolved)
                return false;

            if (parameter.RequiresSized(context) && !argType.IsSized(context))
                return false;
            if (parameter.RequiresUnsized(context) && !argType.IsKnownUnsized(context))
                return false;

            foreach (var constraint in parameter.Constraints)
            {
                var effectiveConstraint = genericArgSubst.Count > 0 ? constraint.Substitute(genericArgSubst) : constraint;
                if (context.CheckGenericConstraint(argType, effectiveConstraint, scope, containingFunction: default).Status != ResolutionContext.GenericConstraintCheckStatus.Satisfied)
                    return false;
            }
        }

        return true;
    }

    /// <summary>Returns the generic parameter handles declared on a type, nested type, or alias symbol.</summary>
    private IReadOnlyList<SymbolHandle> GetGenericParameters(SymbolHandle handle) => handle.Kind switch
    {
        SymbolKind.Type => context.GetTypeSymbol(handle)?.GenericParameters ?? [],
        SymbolKind.Alias => context.GetAliasSymbol(handle)?.GenericParameters ?? [],
        _ => []
    };

    /// <summary>Extracts generic type argument syntax nodes from a type syntax node, unwrapping qualifiers and modifiers.</summary>
    private static IReadOnlyList<TypeSyntax> GetGenericArguments(TypeSyntax syntax)
    {
        switch (syntax)
        {
            case GenericType generic:
                var arguments = new List<TypeSyntax>(generic.GenericArguments.Count);

                foreach (var argument in generic.GenericArguments)
                    arguments.Add(argument);

                return arguments;
            case QualifiedType qualified:
                return GetGenericArguments(qualified.Right);
            case ModifiedType modified:
                return GetGenericArguments(modified.Type);
            case PrefixModifiedType prefixModified:
                return GetGenericArguments(prefixModified.Type);
            case GroupedType grouped:
                return GetGenericArguments(grouped.InnerType);
            default:
                return [];
        }
    }

    /// <summary>
    /// Recursively determines whether <paramref name="candidate"/> satisfies the <paramref name="required"/>
    /// type or built-in layout/ownership constraint (<c>Layout</c>, <c>Sized</c>, <c>Unsized</c>, <c>Transfer</c>, <c>Copy</c>, <c>Move</c>).
    /// </summary>
    internal static bool SatisfiesConstraint(ResolutionContext context, SymbolHandle candidate, SymbolHandle required, HashSet<SymbolHandle> visited, bool isInheritedTypeAncestor = false)
    {
        if (candidate == required)
            return true;

        var unwrappedCandidate = candidate.Kind == SymbolKind.GenericParameter ? candidate : context.UnwrapAlias(candidate);
        var unwrappedRequired = required.Kind == SymbolKind.GenericParameter ? required : context.UnwrapAlias(required);
        if (isInheritedTypeAncestor && context.IsNonInheritTrait(unwrappedRequired))
            return false;

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Layout, out var layoutH) && unwrappedRequired == layoutH)
            return true;

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Managed, out var managedH) && unwrappedRequired == managedH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
                return context.GetGenericParameterSymbol(unwrappedCandidate)?.RequiresManaged(context) == true;
            return IsManagedHandle(context, unwrappedCandidate);
        }

        var candidateSym = context.GetSymbol(unwrappedCandidate);
        bool candidateIsTrait = candidateSym is TypeSymbol { TypeKind: TypeKind.Trait };

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Object, out var objectH) && unwrappedRequired == objectH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
                return context.GetGenericParameterSymbol(unwrappedCandidate)?.RequiresSized(context) ?? true;
            return !candidateIsTrait || IsManagedHandle(context, unwrappedCandidate);
        }

        if (!visited.Add(candidate))
            return false;

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH) && unwrappedRequired == sizedH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
                return context.GetGenericParameterSymbol(unwrappedCandidate)?.RequiresSized(context) ?? true;
            if (!candidateIsTrait)
                return TypeRef.Resolved(unwrappedCandidate).IsSized(context);
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structH) && unwrappedRequired == structH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
                return context.GetGenericParameterSymbol(unwrappedCandidate)?.RequiresStruct(context) == true;
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Transfer, out var transferH) && unwrappedRequired == transferH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter || !candidateIsTrait)
                return true;
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyH) && unwrappedRequired == copyH)
        {
            if (!candidateIsTrait && unwrappedCandidate.Kind != SymbolKind.GenericParameter)
            {
                if (!isInheritedTypeAncestor || context.IsSealedConcreteType(unwrappedCandidate))
                    return new Ownership.OwnershipTypeClassifier(context).Classify(TypeRef.Resolved(unwrappedCandidate)) == Ownership.OwnershipKind.Copy;
                return false;
            }
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveH) && unwrappedRequired == moveH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
            {
                if (context.GetGenericParameterSymbol(unwrappedCandidate)?.RequiresCopy(context) == true)
                    return false;
            }
            else if (!candidateIsTrait)
            {
                if (!isInheritedTypeAncestor || context.IsSealedConcreteType(unwrappedCandidate))
                    return new Ownership.OwnershipTypeClassifier(context).Classify(TypeRef.Resolved(unwrappedCandidate)) == Ownership.OwnershipKind.Move;
                return false;
            }
        }

        switch (candidate.Kind)
        {
            case SymbolKind.GenericParameter:
                if (context.GetGenericParameterSymbol(candidate) is { } gp)
                {
                    foreach (var constraint in gp.Constraints)
                    {
                        if (constraint.IsResolved && constraint.Handle is { } constraintHandle)
                        {
                            var uc = context.UnwrapAlias(constraintHandle);
                            bool constraintIsNonTraitType = uc.Kind != SymbolKind.GenericParameter &&
                                context.GetSymbol(uc) is TypeSymbol { TypeKind: not TypeKind.Trait };
                            bool nextInherited = isInheritedTypeAncestor || (constraintIsNonTraitType && !context.IsSealedConcreteType(uc));
                            if (SatisfiesConstraint(context, constraintHandle, required, visited, nextInherited))
                                return true;
                        }
                    }
                }
                break;
                case SymbolKind.Type:
                    if (context.GetTypeSymbol(candidate) is { } typeSym)
                    {
                        foreach (var baseType in typeSym.BaseTypes)
                        {
                            if (baseType.IsResolved && baseType.Handle is { } baseHandle)
                            {
                                var ub = context.UnwrapAlias(baseHandle);
                                bool baseIsNonTrait = context.GetSymbol(ub) is TypeSymbol { TypeKind: not TypeKind.Trait };
                                if (SatisfiesConstraint(context, baseHandle, required, visited, isInheritedTypeAncestor || baseIsNonTrait))
                                    return true;
                            }
                        }
                    }
                    if (!isInheritedTypeAncestor && context.HasAnyConformance(candidate, required))
                        return true;
                    break;
            case SymbolKind.Alias when context.GetAliasSymbol(candidate)?.Target is { IsResolved: true, Handle: { } target }:
                return SatisfiesConstraint(context, target, required, visited, isInheritedTypeAncestor);
        }

        return false;
    }

    /// <summary>
    /// Checks whether <paramref name="requiredHandle"/> is an ownership transfer hierarchy intrinsic
    /// (<c>Transfer</c>, <c>Copy</c>, or <c>Move</c>) and evaluates whether <paramref name="argType"/> satisfies it.
    /// </summary>
    internal static bool TrySatisfiesTransferHierarchyConstraint(
        ResolutionContext context,
        TypeRef argType,
        SymbolHandle requiredHandle,
        out bool satisfied)
    {
        var unwrappedRequired = context.UnwrapAlias(requiredHandle);

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Transfer, out var transferH) && unwrappedRequired == transferH)
        {
            satisfied = true;
            return true;
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyH) && unwrappedRequired == copyH)
        {
            if (argType.Handle is { Kind: SymbolKind.GenericParameter } gpH)
                satisfied = context.GetGenericParameterSymbol(gpH)?.RequiresCopy(context) == true;
            else
                satisfied = new Ownership.OwnershipTypeClassifier(context).Classify(argType) == Ownership.OwnershipKind.Copy;
            return true;
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveH) && unwrappedRequired == moveH)
        {
            if (argType.Handle is { Kind: SymbolKind.GenericParameter } gpH)
                satisfied = context.GetGenericParameterSymbol(gpH)?.RequiresMoveOnly(context) == true;
            else
                satisfied = new Ownership.OwnershipTypeClassifier(context).Classify(argType) == Ownership.OwnershipKind.Move;
            return true;
        }

        satisfied = false;
        return false;
    }

    /// <summary>
    /// Evaluates whether <paramref name="requiredHandle"/> is the <c>Managed</c> category marker trait.
    /// </summary>
    internal static bool TrySatisfiesCategoryMarkerConstraint(
        ResolutionContext context,
        TypeRef argType,
        SymbolHandle requiredHandle,
        out bool satisfied)
    {
        var unwrappedRequired = context.UnwrapAlias(requiredHandle);

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Managed, out var managedH) && unwrappedRequired == managedH)
        {
            satisfied = IsManagedType(context, argType);
            return true;
        }

        satisfied = false;
        return false;
    }

    /// <summary> Returns whether <paramref name="type"/> is GC-managed (<c>class</c>, <c>managed</c> aggregate/trait, <c>ManagedReference</c>, or managed tuple/array). </summary>
    internal static bool IsManagedType(ResolutionContext context, TypeRef type, HashSet<SymbolHandle>? visited = null)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred || type.IsLiteral)
            return false;

        if (type.SpecialType is AliasSemanticType aliasSem)
            return IsManagedType(context, aliasSem.TargetType, visited);

        if (type.SpecialType is PointerSemanticType or ReferenceSemanticType or FunctionSemanticType)
            return false;

        if (type.SpecialType is ManagedReferenceSemanticType)
            return true;

        if (type.SpecialType is TupleSemanticType tup)
            return tup.Elements.Any(e => IsManagedType(context, e.Type, visited));

        if (type.SpecialType is ArraySemanticType arr)
            return IsManagedType(context, arr.ElementType, visited);

        if (type.SpecialType is SliceSemanticType slice)
            return IsManagedType(context, slice.ElementType, visited);

        if (type.SpecialType is GenericSemanticType gen)
        {
            if (IsManagedHandle(context, gen.TargetHandle, visited))
                return true;

            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.ManagedReference, out var mrefH) && context.UnwrapAlias(gen.TargetHandle) == mrefH)
                return true;
            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.MutableManagedReference, out var mmrefH) && context.UnwrapAlias(gen.TargetHandle) == mmrefH)
                return true;

            return false;
        }

        if (type.SpecialType is DynSemanticType dynSem)
            return IsManagedType(context, dynSem.TargetType, visited);

        return type.Handle is { } h && IsManagedHandle(context, h, visited);
    }

    /// <summary> Returns whether <paramref name="handle"/> identifies a GC-managed type or managed-constrained generic parameter. </summary>
    internal static bool IsManagedHandle(ResolutionContext context, SymbolHandle handle, HashSet<SymbolHandle>? visited = null)
    {
        var unwrapped = context.UnwrapAlias(handle);
        if (visited is not null && !visited.Add(unwrapped))
            return false;

        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Class || ts.Flags.HasFlag(TypeFlags.Managed),
            GenericParameterSymbol gp => gp.RequiresManaged(context),
            _ => false
        };
    }

    /// <summary> Returns whether a constraint target requires <c>Managed</c> or <c>Class</c>/<c>Object</c>. </summary>
    internal static bool ConstraintRelaxesUnmanagedDefault(ResolutionContext context, SymbolHandle constraintHandle)
    {
        var unwrapped = context.UnwrapAlias(constraintHandle);
        if (context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var kind) &&
            kind is IntrinsicTypeKind.Object or IntrinsicTypeKind.Class or IntrinsicTypeKind.Managed)
        {
            return true;
        }

        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Class || ts.Flags.HasFlag(TypeFlags.Managed),
            GenericParameterSymbol gp => gp.RequiresManaged(context) || gp.RequiresClass(context),
            _ => false
        };
    }

    /// <summary> Returns whether an explicit constraint handle binds directly to <c>Managed</c>, <c>Class</c>, a <c>class</c>, or a <c>managed trait</c>. </summary>
    internal static bool IsManagedConstraintTarget(ResolutionContext context, SymbolHandle constraintHandle)
    {
        var unwrapped = context.UnwrapAlias(constraintHandle);
        if (context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var kind) &&
            kind is IntrinsicTypeKind.Managed or IntrinsicTypeKind.Class)
        {
            return true;
        }

        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Class || ts.Flags.HasFlag(TypeFlags.Managed),
            _ => false
        };
    }

    /// <summary> Returns whether <paramref name="argType"/> satisfies a <c>Struct</c> category bound (value type, primitive, tuple, pointer, reference, or value-constrained generic parameter). </summary>
    internal static bool IsStructTypeArgument(ResolutionContext context, TypeRef argType)
    {
        if (argType.IsError || argType.IsUnresolved || argType.IsInferred || argType.IsLiteral)
            return true;

        if (argType.SpecialType is AliasSemanticType aliasSem)
            return IsStructTypeArgument(context, aliasSem.TargetType);

        if (argType.SpecialType is DynSemanticType)
            return false;

        if (argType.SpecialType is OpaqueSemanticType op)
            return !IsManagedType(context, op.TargetTrait);

        if (argType.SpecialType is TupleSemanticType or ArraySemanticType or SliceSemanticType or PointerSemanticType or ReferenceSemanticType or FunctionSemanticType)
            return true;

        if (argType.Handle is not { } h)
            return true;

        var unwrapped = context.UnwrapAlias(h);
        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind is not (TypeKind.Class or TypeKind.Trait),
            GenericParameterSymbol gp => gp.RequiresStruct(context) || (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structH) && gp.Constraints.Any(c => c.Handle is { } ch && SatisfiesConstraint(context, ch, structH, []))),
            _ => true
        };
    }

    /// <summary> Returns whether <paramref name="argType"/> satisfies a <c>Class</c> category bound (class type excluding <c>Object</c>, or <c>Class</c>-constrained generic parameter). </summary>
    internal static bool IsClassTypeArgument(ResolutionContext context, TypeRef argType)
    {
        if (argType.IsError || argType.IsUnresolved || argType.IsInferred || argType.IsLiteral)
            return true;

        if (argType.SpecialType is AliasSemanticType aliasSem)
            return IsClassTypeArgument(context, aliasSem.TargetType);

        if (argType.Handle is not { } h)
            return false;

        var unwrapped = context.UnwrapAlias(h);
        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Object, out var objH) && unwrapped == objH)
            return false;

        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Class,
            GenericParameterSymbol gp => gp.RequiresClass(context) ||
                (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Class, out var classH) &&
                 gp.Constraints.Any(c => c.Handle is { } ch && SatisfiesConstraint(context, ch, classH, []))),
            _ => false
        };
    }

    private static SymbolHandle FindSymbolHandle(Symbol symbol)
    {
        foreach (var (h, s) in symbol.EnclosingScope.Symbols)
        {
            if (ReferenceEquals(s, symbol))
                return h;
        }
        return default;
    }

    /// <summary>Resolves type constraints, target type, and implemented trait bases for an extension symbol.</summary>
    private void ResolveExtension(SymbolHandle extHandle, ExtensionSymbol ext)
    {
        if (ext.Syntax is null)
            return;

        if (ext.Syntax.Constraints.Count > 0)
        {
            ResolveTypeConstraints(ext.Syntax.Constraints, ext.GenericParameters, ext.Scope, ownerHandle: extHandle);
        }

        var resolvedTarget = ResolveType(ext.Syntax.TargetType, ext.Scope, allowInference: false, allowAlias: AliasAllowance.All);
        if (!resolvedTarget.IsError && TypeRef.UnwrapDyn(resolvedTarget).SpecialType is AliasSemanticType)
        {
            context.Diagnostics.ReportAliasNotAllowedAsExtensionTarget(
                ext.Syntax.TargetType.GetSpan() ?? ext.Syntax.GetSpan() ?? default,
                ext.Syntax.GetSource());
            resolvedTarget = TypeRef.Error;
        }
        ext.TargetTypeRef = resolvedTarget;
        ext.TargetTypeHandle = ext.TargetTypeRef.Handle;

        if (ext.Syntax.Base is not null)
        {
            var resolvedBases = ResolveBaseTypes(ext.Syntax.Base, ext.Scope, extHandle, ext.Name.Text, isExtension: true, ext.TargetTypeRef);
            foreach (var b in resolvedBases)
            {
                if (b.Handle is { } bHandle && context.GetSymbol(bHandle) is TypeSymbol bTypeSym)
                {
                    if (bTypeSym.TypeKind != TypeKind.Trait)
                    {
                        var span = ext.Syntax.Base.GetSpan() ?? default;
                        context.Diagnostics.ReportExtensionCannotSpecifyBaseStruct(span, bTypeSym.Name.Text, ext.Syntax.GetSource());
                        continue;
                    }
                }

                ext.BaseTraits.Add(b);
            }
        }
    }

}
