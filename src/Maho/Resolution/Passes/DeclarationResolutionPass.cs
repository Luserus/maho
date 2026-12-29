using System;
using System.Collections.Generic;
using System.Linq;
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
    private readonly HashSet<SyntaxNode> resolvedBodies = [];
    private readonly Dictionary<(TypeSyntax, Scope, bool, bool, AliasAllowance), TypeRef> resolvedTypes = [];
    private readonly HashSet<VariableDeclarator> resolvedDeclarators = [];
    private readonly HashSet<AliasSymbol> resolvingAliases = [];
    private readonly HashSet<ParameterSymbol> resolvedParameters = [];
    private readonly Dictionary<(VariableDeclaration, Scope), List<SymbolHandle>> resolvedVariableAttributes = [];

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
        resolvedTypes.Clear();
        resolvedDeclarators.Clear();
        resolvingAliases.Clear();
        resolvedParameters.Clear();
        resolvedVariableAttributes.Clear();

        currentTypeSymbol = context.GetSymbol(callableHandle) is MethodSymbol { Parent: { } parentHandle }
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
        resolvedTypes.Clear();
        resolvedDeclarators.Clear();
        resolvedParameters.Clear();
        resolvedVariableAttributes.Clear();

        foreach (var attribute in context.AttributeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(attribute));
            ResolveAttributeDeclaration(attribute, attribute.Syntax);
        }

        foreach (var attribute in context.NestedAttributeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(attribute));
            ResolveAttributeDeclaration(attribute, attribute.Syntax);
        }

        foreach (var type in context.TypeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(type));
            ResolveType(type, type.Syntax);
        }

        foreach (var type in context.NestedTypeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(type));
            ResolveType(type, type.Syntax);
        }

        foreach (var alias in context.AliasSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(alias));
            ResolveAlias(alias);
        }

        foreach (var field in context.FieldSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(field));
            ResolveVariable(field, field.Syntax);
        }

        foreach (var function in context.FunctionSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(function));
            ResolveFunction(function);
        }

        foreach (var procMacro in context.ProcMacroSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(procMacro));
            ResolveProcMacro(procMacro);
        }

        foreach (var extension in context.ExtensionSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(extension));
            ResolveExtension(extension);
        }

        // Re-resolve aliases declared inside extensions now that extension TargetTypeRef is known (supports 'self').
        foreach (var alias in context.AliasSymbols)
        {
            if (alias.ContainingSymbol is { Kind: SymbolKind.Extension } &&
                alias.Target.IsUnresolved &&
                alias.Syntax?.Target is not null)
            {
                context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(alias));
                ResolveAlias(alias);
            }
        }

        foreach (var method in context.MethodSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(method));
            ResolveMethod(method);
        }

        foreach (var parameter in context.ParameterSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(parameter));
            ResolveParameter(parameter);
        }

        foreach (var global in context.GlobalVariableSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(global));
            ResolveVariable(global, global.Syntax);
        }

        foreach (var constant in context.ConstantSymbols)
        {
            context.CurrentTreeFilePath = constant.Syntax?.GetSource()?.FilePath ?? context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(constant));
            ResolveConstant(constant);
        }

        foreach (var local in context.LocalVariableSymbols)
        {
            context.CurrentTreeFilePath = local.Syntax?.GetSource()?.FilePath ?? context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(local));
            ResolveVariable(local, local.Syntax);
        }

        foreach (var property in context.PropertySymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(property));
            ResolveProperty(property);
        }

        // Resolve throwaway sink declarations so their signatures and bodies resolve error-free
        foreach (var attribute in context.SinkSymbols.AttributeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(attribute));
            ResolveAttributeDeclaration(attribute, attribute.Syntax);
        }

        foreach (var attribute in context.SinkSymbols.NestedAttributeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(attribute));
            ResolveAttributeDeclaration(attribute, attribute.Syntax);
        }

        foreach (var type in context.SinkSymbols.TypeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(type));
            ResolveType(type, type.Syntax);
        }

        foreach (var type in context.SinkSymbols.NestedTypeSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(type));
            ResolveType(type, type.Syntax);
        }

        foreach (var alias in context.SinkSymbols.AliasSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(alias));
            ResolveAlias(alias);
        }

        foreach (var function in context.SinkSymbols.FunctionSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(function));
            ResolveFunction(function);
        }

        foreach (var procMacro in context.SinkSymbols.ProcMacroSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(procMacro));
            ResolveProcMacro(procMacro);
        }

        foreach (var method in context.SinkSymbols.MethodSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(method));
            ResolveMethod(method);
        }

        foreach (var parameter in context.SinkSymbols.ParameterSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(parameter));
            ResolveParameter(parameter);
        }

        foreach (var global in context.SinkSymbols.GlobalVariableSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(global));
            ResolveVariable(global, global.Syntax);
        }

        foreach (var constant in context.SinkSymbols.ConstantSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(constant));
            ResolveConstant(constant);
        }

        foreach (var field in context.SinkSymbols.FieldSymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(field));
            ResolveVariable(field, field.Syntax);
        }

        foreach (var local in context.SinkLocalVariableSymbols)
        {
            context.CurrentTreeFilePath = local.Syntax?.GetSource()?.FilePath ?? context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(local));
            ResolveVariable(local, local.Syntax);
        }

        foreach (var property in context.SinkSymbols.PropertySymbols)
        {
            context.CurrentTreeFilePath = context.GetSymbolTreeFilePath(ResolutionContext.GetHandle(property));
            ResolveProperty(property);
        }

        foreach (var tree in context.SyntaxTrees)
        {
            context.CurrentTreeFilePath = tree.FilePath;
            ResolveTopLevelStatements(tree.Root);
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
            profiler.Measure("Decl.ValidateTypeLayoutsAndSizedness", "decl", ValidateTypeLayoutsAndSizedness);
            profiler.Measure("Decl.ValidateAllowManagedBoundaries", "decl", ValidateAllowManagedBoundaries);
            profiler.Measure("Decl.CheckDuplicateAndPartialFunctions", "decl", CheckDuplicateAndPartialFunctions);
            profiler.Measure("Decl.CheckDuplicateVariables", "decl", CheckDuplicateVariables);
            profiler.Measure("Decl.CheckDuplicateProperties", "decl", CheckDuplicateProperties);
            profiler.Measure("Decl.ValidateModuleConformanceUniqueness", "decl", ValidateModuleConformanceUniqueness);
            profiler.Measure("Decl.SynthesizeDerivedConformances", "decl", SynthesizeDerivedConformances);
            profiler.Measure("Decl.FlushDeferredGenericConstraintChecks", "decl", FlushDeferredGenericConstraintChecks);
            profiler.Measure("Decl.ValidateTraitImplementations", "decl", ValidateTraitImplementations);
            profiler.Measure("Decl.ValidateConstructorBaseInitializers", "decl", ValidateConstructorBaseInitializers);
            profiler.Measure("Decl.ValidateModifiers", "decl", ValidateModifiers);
            profiler.Measure("Decl.ValidateMethodOverrides", "decl", ValidateMethodOverrides);
            profiler.Measure("Decl.ValidateGenericParameterDefaults", "decl", ValidateGenericParameterDefaults);
            profiler.Measure("Decl.ValidateMainEntryPoints", "decl", ValidateMainEntryPoints);
            profiler.Measure("Decl.ResolveAndValidateModuleAttributes", "decl", ResolveAndValidateModuleAttributes);
            profiler.Measure("Decl.ValidateCallingConventionsAndExports", "decl", ValidateCallingConventionsAndExports);
        }
        else
        {
            CheckDuplicateTypeDeclarations();
            CheckCyclicTypeHierarchies();
            LinearizeAndDeduplicateAllBases();
            ValidateAllLifecycleOperatorCombinations();
            SynthesizeImplicitTransferConformances();
            ValidateTypeLayoutsAndSizedness();
            ValidateAllowManagedBoundaries();
            CheckDuplicateAndPartialFunctions();
            CheckDuplicateVariables();
            CheckDuplicateProperties();
            ValidateModuleConformanceUniqueness();
            SynthesizeDerivedConformances();
            FlushDeferredGenericConstraintChecks();
            ValidateTraitImplementations();
            ValidateConstructorBaseInitializers();
            ValidateModifiers();
            ValidateMethodOverrides();
            ValidateGenericParameterDefaults();
            ValidateGenericVariancePositions();
            ValidateMainEntryPoints();
            ResolveAndValidateModuleAttributes();
            ValidateCallingConventionsAndExports();
        }
    }

    /// <summary>Resolves top-level statements in <paramref name="root"/> under its synthetic <c>Main</c> function scope.</summary>
    private void ResolveTopLevelStatements(CompilationUnit root)
    {
        var scope = context.GetSyntaxScope(root, context.GlobalScope);
        SymbolHandle? main = null;
        Scope statementScope = scope;

        foreach (var function in context.FunctionSymbols)
        {
            if (function.Syntax is null && ReferenceEquals(function.EnclosingScope, scope))
            {
                main = ResolutionContext.GetHandle(function);
                statementScope = GetOwnedScope(function);
                break;
            }
        }

        if (main is null)
            return;

        foreach (var member in root.Members)
            ResolveTopLevel(member, statementScope, main.Value);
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

    /// <summary>Resolves applied attributes and parameter declarations on a nested attribute symbol.</summary>
    private void ResolveAttributeDeclaration(NestedAttributeSymbol symbol, AttributeSignature? syntax)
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
    private void ResolveType(TypeSymbol symbol, TypeDeclaration? syntax)
    {
        if (syntax is null)
            return;

        currentTypeSymbol = symbol;

        var scope = GetOwnedScope(symbol);
        var ownerHandle = ResolutionContext.GetHandle(symbol);
        var ownerSelfType = BuildSelfTypeRef(ownerHandle, symbol.Name.Text, symbol.GenericParameters);
        symbol.Attributes = ResolveAttributes(syntax.Attributes, symbol.EnclosingScope);
        symbol.BaseTypes = ResolveBaseTypes(syntax.Base, scope, ownerHandle, symbol.Name.Text, isExtension: false, ownerSelfType);
        ApplyImplicitBases(symbol, syntax);
        ValidateCallableImplementation(symbol.BaseTypes, ResolutionContext.GetHandle(symbol), symbol.Name.Text, syntax.Name.GetSpan() ?? default, syntax.GetSource());

        ResolveTypeConstraints(syntax.Constraints, symbol.GenericParameters, scope, ownerHandle: ResolutionContext.GetHandle(symbol));
        ResolveGenericParameterDeclarations(syntax.Name, symbol.GenericParameters, scope);

        if (symbol is ISumTypeSymbol sumType)
            ResolveSumType(sumType, symbol, syntax, scope);
        else
            PopulateProductMembers(symbol);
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
        var unwrappedOwnerH = context.UnwrapAlias(ownerHandle);
        bool isOwnerIntrinsic = !isExtension && context.DiscoveredIntrinsics.IsIntrinsicType(unwrappedOwnerH);
        (bool isOwnerTypeSym, TypeKind ownerKind) = !isExtension
            ? context.GetSymbol(ownerHandle) switch
            {
                TypeSymbol ots => (true, ots.TypeKind),
                NestedTypeSymbol onts => (true, onts.TypeKind),
                _ => (false, TypeKind.Struct)
            }
            : (false, TypeKind.Struct);
        bool isOwnerTrait = isOwnerTypeSym && ownerKind == TypeKind.Trait;

        for (int i = 0; i < baseClause.BaseTypes.Count; i++)
        {
            var item = baseClause.BaseTypes[i];
            var baseRef = ResolveType(item.Type, scope, isTraitBoundContext: true, implicitThisTarget: ownerTargetType, isConformanceOrConstraintContext: true);
            result.Add(baseRef);

            if (baseRef.IsError || baseRef.Handle is not { } rawBaseH)
                continue;

            var unwrappedBaseH = context.UnwrapAlias(rawBaseH);
            (bool isTypeSym, TypeKind baseKind, TypeFlags baseFlags, string baseDisplayName, TextSpan? baseDeclSpan, SourceText? baseDeclSource) = context.GetSymbol(unwrappedBaseH) switch
            {
                TypeSymbol ts => (true, ts.TypeKind, ts.Flags, ts.Name.Text, ts.Syntax?.Name.GetSpan(), ts.Syntax?.GetSource()),
                NestedTypeSymbol nts => (true, nts.TypeKind, nts.Flags, nts.Name.Text, nts.Syntax?.Name.GetSpan(), nts.Syntax?.GetSource()),
                _ => (false, TypeKind.Struct, TypeFlags.None, "", (TextSpan?)null, (SourceText?)null)
            };

            if (!isExtension && isOwnerTypeSym && !isOwnerTrait && isTypeSym && baseKind != TypeKind.Trait)
            {
                if (ownerKind == TypeKind.Class && baseKind != TypeKind.Class)
                {
                    context.Diagnostics.ReportInvalidCrossKindInheritance(
                        item.Type.GetSpan() ?? default,
                        ownerName,
                        "class",
                        baseDisplayName,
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
                            baseDisplayName,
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
                        baseDisplayName,
                        baseKind,
                        isClosed: isClosedCrossModuleViolation,
                        item.GetSource(),
                        baseDeclSpan,
                        baseDeclSource);
                    continue;
                }
            }

            bool isTrait = isTypeSym && baseKind == TypeKind.Trait;
            if (!isTrait)
                continue;

            bool isMarkerTrait = context.IsBuiltInLayoutTrait(unwrappedBaseH) ||
                (context.DiscoveredIntrinsics.TryGetKind(unwrappedBaseH, out var markerKind) &&
                 markerKind is IntrinsicTypeKind.Managed or IntrinsicTypeKind.Unmanaged or IntrinsicTypeKind.Transfer);

            if (!isMarkerTrait)
            {
                bool ownerIsManaged = !isExtension
                    ? IsManagedHandle(context, unwrappedOwnerH)
                    : IsManagedType(context, ownerTargetType);
                bool baseIsManagedTrait = baseFlags.HasFlag(TypeFlags.Managed);

                if (ownerIsManaged && !baseIsManagedTrait)
                {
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
    private void ValidateModuleConformanceUniqueness()
    {
        // Clarification #2 & #3: Within a single module, at most one non-private implementation of a given
        // (targetType, trait) may exist; multiple separate 'private' extensions are allowed.
        var nonPrivateByKey = new Dictionary<(SymbolHandle TargetH, SymbolHandle IfaceH), List<TraitConformance>>();

        foreach (var conf in context.Conformances)
        {
            if (conf.Accessibility == Accessibility.Private)
                continue;

            if (conf.TargetType.Handle is not { } rawTargetH)
                continue;

            var targetH = context.UnwrapAlias(rawTargetH);
            var key = (targetH, conf.TraitHandle);
            if (!nonPrivateByKey.TryGetValue(key, out var list))
            {
                list = [];
                nonPrivateByKey[key] = list;
            }
            list.Add(conf);
        }

        foreach (var (_, list) in nonPrivateByKey)
        {
            if (list.Count <= 1)
                continue;

            // Group further by exact target + trait instantiation so Foo : Bar<int32>, Bar<Str>
            // and Index<NUInt, false> vs Index<NUInt, true> remain distinct.
            var seen = new List<TraitConformance>();
            foreach (var conf in list)
            {
                bool matchesExisting = seen.Any(prev =>
                    prev.TargetType.Equals(conf.TargetType) && prev.TraitType.Equals(conf.TraitType));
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

    /// <summary>Applies implicit base types (<c>Struct</c>, <c>Enum</c>, <c>Class</c>, <c>Object</c>) to a top-level type symbol when applicable.</summary>
    private void ApplyImplicitBases(TypeSymbol symbol, TypeDeclaration? syntax)
    {
        var handle = ResolutionContext.GetHandle(symbol);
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

    /// <summary>Applies implicit base types to a nested type symbol when applicable.</summary>
    private void ApplyImplicitBases(NestedTypeSymbol symbol, TypeDeclaration? syntax)
    {
        var handle = ResolutionContext.GetHandle(symbol);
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
            return context.GetSymbol(ub) is TypeSymbol { TypeKind: TypeKind.Class } or NestedTypeSymbol { TypeKind: TypeKind.Class };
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
        foreach (var type in context.TypeSymbols)
        {
            if (type.Syntax is { } syn && type.TypeKind is not (TypeKind.Trait or TypeKind.Class))
            {
                ValidateTypeLifecycleCombinations(
                    type.BaseTypes,
                    type.LinearizedBases,
                    ResolutionContext.GetHandle(type),
                    type.Name.Text,
                    syn.Name.GetSpan() ?? default,
                    syn.GetSource());
            }
        }

        foreach (var type in context.NestedTypeSymbols)
        {
            if (type.Syntax is { } syn && type.TypeKind is not (TypeKind.Trait or TypeKind.Class))
            {
                ValidateTypeLifecycleCombinations(
                    type.BaseTypes,
                    type.LinearizedBases,
                    ResolutionContext.GetHandle(type),
                    type.Name.Text,
                    syn.Name.GetSpan() ?? default,
                    syn.GetSource());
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
        SourceText? source)
    {
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyIntrinsicH);
        context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveIntrinsicH);

        bool declaresDestructor = false;
        bool declaresCopy = false;
        bool declaresMove = false;

        var directTraits = new List<SymbolHandle>();
        var seenIface = new HashSet<SymbolHandle>();
        void CollectDirectTraits(TypeRef bt)
        {
            if (!bt.IsResolved || bt.Handle is not { } bh)
                return;
            var ubh = context.UnwrapAlias(bh);
            if (context.GetSymbol(ubh) is not (TypeSymbol { TypeKind: TypeKind.Trait } or NestedTypeSymbol { TypeKind: TypeKind.Trait }))
                return;
            if (!seenIface.Add(ubh))
                return;
            directTraits.Add(ubh);
            IReadOnlyList<TypeRef> next = context.GetSymbol(ubh) switch
            {
                TypeSymbol ts => ts.BaseTypes,
                NestedTypeSymbol nts => nts.BaseTypes,
                _ => []
            };
            foreach (var nb in next)
                CollectDirectTraits(nb);
        }

        foreach (var baseType in directBases)
            CollectDirectTraits(baseType);

        // Also check direct conformances (e.g., extensions implementing Copy on this type)
        var unwrappedTypeH = context.UnwrapAlias(typeHandle);
        foreach (var conf in context.Conformances)
        {
            if (conf.InheritedFromTypeHandle is not null)
                continue;
            if (conf.TargetType.Handle is { } cth && context.UnwrapAlias(cth) == unwrappedTypeH)
            {
                var cih = context.UnwrapAlias(conf.TraitHandle);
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
            if (bSym is TypeSymbol { TypeKind: TypeKind.Trait } or NestedTypeSymbol { TypeKind: TypeKind.Trait })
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

        void TrySynthesizeForType(Symbol sym, SymbolHandle typeHandle, TypeKind kind, IReadOnlyList<SymbolHandle> gps)
        {
            if (kind == TypeKind.Trait || sym.Name.IsWildcard)
                return;

            var unwrapped = context.UnwrapAlias(typeHandle);
            if (context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var intrKind) &&
                intrKind is IntrinsicTypeKind.Never or IntrinsicTypeKind.Struct or IntrinsicTypeKind.Enum)
                return;

            var selfRef = BuildSelfTypeRef(unwrapped, sym.Name.Text, gps);
            var ownConfs = new List<TraitConformance>();
            context.CollectConformancesForTarget(unwrapped, ownConfs);
            bool hasExplicitCopy = ownConfs.Any(c => !c.IsExtension && context.UnwrapAlias(c.TraitHandle) == copyH);
            bool hasExplicitMove = ownConfs.Any(c => !c.IsExtension && context.UnwrapAlias(c.TraitHandle) == moveH);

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

        foreach (var t in context.TypeSymbols)
            TrySynthesizeForType(t, ResolutionContext.GetHandle(t), t.TypeKind, t.GenericParameters);

        foreach (var nt in context.NestedTypeSymbols)
            TrySynthesizeForType(nt, ResolutionContext.GetHandle(nt), nt.TypeKind, nt.GenericParameters);
    }

    /// <summary>
    /// Validates that <c>Function</c> and <c>Method</c> types implement the <c>Callable</c> operator trait.
    /// </summary>
    private void ValidateCallableImplementation(IReadOnlyList<TypeRef> baseTypes, SymbolHandle typeHandle, string typeName, TextSpan span, SourceText? source)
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
            context.Diagnostics.ReportIntrinsicAbiMismatch(span, typeName, intrinsicKind, "must implement an operator trait marked with [OperatorFunction(\"Callable\")]", source);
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

    /// <summary>
    /// Resolves attributes, base types, implicit bases, callable requirements, generic constraints/parameters,
    /// and members or variants for a nested type symbol.
    /// </summary>
    private void ResolveType(NestedTypeSymbol symbol, TypeDeclaration? syntax)
    {
        if (syntax is null)
            return;

        currentTypeSymbol = symbol;

        var scope = GetOwnedScope(symbol);
        var ownerHandle = ResolutionContext.GetHandle(symbol);
        var ownerSelfType = BuildSelfTypeRef(ownerHandle, symbol.Name.Text, symbol.GenericParameters);
        symbol.Attributes = ResolveAttributes(syntax.Attributes, symbol.EnclosingScope);
        symbol.BaseTypes = ResolveBaseTypes(syntax.Base, scope, ownerHandle, symbol.Name.Text, isExtension: false, ownerSelfType);
        ApplyImplicitBases(symbol, syntax);
        ValidateCallableImplementation(symbol.BaseTypes, ResolutionContext.GetHandle(symbol), symbol.Name.Text, syntax.Name.GetSpan() ?? default, syntax.GetSource());

        ResolveTypeConstraints(syntax.Constraints, symbol.GenericParameters, scope, ownerHandle: ResolutionContext.GetHandle(symbol));
        ResolveGenericParameterDeclarations(syntax.Name, symbol.GenericParameters, scope);

        if (symbol is ISumTypeSymbol sumType)
            ResolveSumType(sumType, symbol, syntax, scope);
        else
            PopulateProductMembers(symbol);
    }

    /// <summary>Populates members and resolves discriminant, union constituents, and enum variant payloads for a sum type.</summary>
    private void ResolveSumType(ISumTypeSymbol sumType, Symbol symbol, TypeDeclaration syntax, Scope scope)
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
                    ResolveExpression(vSym.ExplicitValue, scope, ResolutionContext.GetHandle(symbol));

                var variantScope = GetOwnedScope(vSym);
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
    private void ResolveAlias(AliasSymbol symbol)
    {
        if (symbol.Syntax is null)
            return;

        var scope = GetOwnedScope(symbol);

        if (scope.Parent == context.GlobalScope && scope.UsingNamespaces.Count == 0)
        {
            foreach (var childNs in context.GlobalNamespace.Next.Values)
                scope.UsingNamespaces.Add(childNs);
        }

        ResolveTypeConstraints(symbol.Syntax.Constraints, symbol.GenericParameters, scope, symbol.SelfOutlivesLifetimes, ownerHandle: ResolutionContext.GetHandle(symbol));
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
        SymbolKind.NestedType => context.GetNestedTypeSymbol(handle)?.GenericParameters ?? [],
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

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Unmanaged, out var unmanagedH) && unwrappedRequired == unmanagedH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
                return context.GetGenericParameterSymbol(unwrappedCandidate)?.RequiresUnmanaged(context) == true;
            return !IsManagedHandle(context, unwrappedCandidate);
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Managed, out var managedH) && unwrappedRequired == managedH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
                return context.GetGenericParameterSymbol(unwrappedCandidate)?.RequiresManaged(context) == true;
            return IsManagedHandle(context, unwrappedCandidate);
        }

        var candidateSym = context.GetSymbol(unwrappedCandidate);
        bool candidateIsTrait = candidateSym is TypeSymbol { TypeKind: TypeKind.Trait }
            or NestedTypeSymbol { TypeKind: TypeKind.Trait };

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

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Unsized, out var unsizedH) && unwrappedRequired == unsizedH)
        {
            if (unwrappedCandidate.Kind == SymbolKind.GenericParameter)
            {
                var gpUnsized = context.GetGenericParameterSymbol(unwrappedCandidate);
                if (gpUnsized is null || gpUnsized.RequiresSized(context))
                    return false;
                if (gpUnsized.HasExplicitUnsized)
                    return true;
            }
            else if (!candidateIsTrait)
            {
                return TypeRef.Resolved(unwrappedCandidate).IsKnownUnsized(context);
            }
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
                                context.GetSymbol(uc) is TypeSymbol { TypeKind: not TypeKind.Trait } or NestedTypeSymbol { TypeKind: not TypeKind.Trait };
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
                                bool baseIsNonTrait = context.GetSymbol(ub) is TypeSymbol { TypeKind: not TypeKind.Trait } or NestedTypeSymbol { TypeKind: not TypeKind.Trait };
                                if (SatisfiesConstraint(context, baseHandle, required, visited, isInheritedTypeAncestor || baseIsNonTrait))
                                    return true;
                            }
                        }
                    }
                    if (!isInheritedTypeAncestor && context.HasAnyConformance(candidate, required))
                        return true;
                    break;
                case SymbolKind.NestedType:
                    if (context.GetNestedTypeSymbol(candidate) is { } nestedTypeSym)
                    {
                        foreach (var baseType in nestedTypeSym.BaseTypes)
                        {
                            if (baseType.IsResolved && baseType.Handle is { } baseHandle)
                            {
                                var ub = context.UnwrapAlias(baseHandle);
                                bool baseIsNonTrait = context.GetSymbol(ub) is TypeSymbol { TypeKind: not TypeKind.Trait } or NestedTypeSymbol { TypeKind: not TypeKind.Trait };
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
    /// Evaluates whether <paramref name="requiredHandle"/> is the <c>Managed</c> or <c>Unmanaged</c> category marker trait.
    /// </summary>
    internal static bool TrySatisfiesCategoryMarkerConstraint(
        ResolutionContext context,
        TypeRef argType,
        SymbolHandle requiredHandle,
        out bool satisfied)
    {
        var unwrappedRequired = context.UnwrapAlias(requiredHandle);

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Unmanaged, out var unmanagedH) && unwrappedRequired == unmanagedH)
        {
            satisfied = !IsManagedType(context, argType);
            return true;
        }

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
        visited ??= [];
        if (!visited.Add(unwrapped))
            return false;

        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Class || ts.Flags.HasFlag(TypeFlags.Managed),
            NestedTypeSymbol nts => nts.TypeKind == TypeKind.Class || nts.Flags.HasFlag(TypeFlags.Managed),
            GenericParameterSymbol gp => gp.RequiresManaged(context),
            _ => false
        };
    }

    /// <summary> Returns whether a constraint target relaxes the default <c>Struct + Unmanaged</c> bound on generic parameters. </summary>
    internal static bool ConstraintRelaxesUnmanagedDefault(ResolutionContext context, SymbolHandle constraintHandle)
    {
        var unwrapped = context.UnwrapAlias(constraintHandle);
        if (context.DiscoveredIntrinsics.TryGetKind(unwrapped, out var kind) &&
            kind is IntrinsicTypeKind.Layout or IntrinsicTypeKind.Unsized or IntrinsicTypeKind.Object or IntrinsicTypeKind.Class or IntrinsicTypeKind.Managed)
        {
            return true;
        }

        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Class || ts.Flags.HasFlag(TypeFlags.Managed),
            NestedTypeSymbol nts => nts.TypeKind == TypeKind.Class || nts.Flags.HasFlag(TypeFlags.Managed),
            GenericParameterSymbol gp => gp.RequiresManaged(context) || gp.HasExplicitObject || gp.HasExplicitClass,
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
            NestedTypeSymbol nts => nts.TypeKind == TypeKind.Class || nts.Flags.HasFlag(TypeFlags.Managed),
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

        if (argType.SpecialType is TupleSemanticType or ArraySemanticType or SliceSemanticType or PointerSemanticType or ReferenceSemanticType or FunctionSemanticType)
            return true;

        if (argType.Handle is not { } h)
            return true;

        var unwrapped = context.UnwrapAlias(h);
        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind is not (TypeKind.Class or TypeKind.Trait),
            NestedTypeSymbol nts => nts.TypeKind is not (TypeKind.Class or TypeKind.Trait),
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
            NestedTypeSymbol nts => nts.TypeKind == TypeKind.Class,
            GenericParameterSymbol gp => gp.HasExplicitClass ||
                (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Class, out var classH) &&
                 gp.Constraints.Any(c => c.Handle is { } ch && SatisfiesConstraint(context, ch, classH, []))),
            _ => false
        };
    }

    /// <summary>Resolves type constraints, target type, and implemented trait bases for an extension symbol.</summary>
    private void ResolveExtension(ExtensionSymbol ext)
    {
        if (ext.Syntax is null)
            return;

        if (ext.Syntax.Constraints.Count > 0)
        {
            ResolveTypeConstraints(ext.Syntax.Constraints, ext.GenericParameters, ext.Scope, ownerHandle: ResolutionContext.GetHandle(ext));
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
            var extHandle = ResolutionContext.GetHandle(ext);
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
