using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution;
using Maho.Resolution.Ownership;
using Maho.Resolution.Passes;
using Maho.Syntax;
using Maho.Text;
using Maho.Tooling;

namespace Maho;

public sealed partial class SemanticModel
{
    /// <summary>
    /// Resolves the accessible field, property, or nested type member <paramref name="memberName"/> on <paramref name="ownerType"/>,
    /// walking base types, matching extensions, and owning indirection pointee types while guarding against cycles.
    /// </summary>
    /// <summary> Normalizes a built-in reference or pointer type into its intrinsic wrapper type with preserved inner type argument. </summary>
    private static TypeRef NormalizeIndirectIntrinsicType(ResolutionContext context, TypeRef type)
    {
        if (type.SpecialType is not (ReferenceSemanticType or PointerSemanticType))
            return type;

        string req = type.SpecialType switch
        {
            ReferenceSemanticType r => r.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference,
            PointerSemanticType p => p.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer,
            _ => KnownIntrinsics.Reference
        };
        if (!context.DiscoveredIntrinsics.TryGet(req, out var intrinsicH))
            return type;

        TypeRef inner = type.SpecialType switch
        {
            ReferenceSemanticType r => r.ElementType,
            PointerSemanticType p => p.ElementType,
            _ => TypeRef.Unresolved
        };
        if (!inner.IsError && !inner.IsUnresolved &&
            context.GetSymbol(intrinsicH) is TypeSymbol intrinsicSym &&
            intrinsicSym.GenericParameters.Count > 0)
        {
            return TypeRef.Generic(intrinsicH, intrinsicSym.Name.Text, [inner]);
        }

        return TypeRef.Resolved(intrinsicH);
    }

    /// <summary>
    /// Resolves the next dereferenced target type for member completion/lookup by checking
    /// <c>Arrow</c> (<c>-&gt;</c>), <c>ArrowMut</c>, built-in reference/pointer types, and owning-indirection contracts.
    /// </summary>
    private static bool TryResolveArrowDerefTarget(ResolutionContext context, TypeRef currentType, out TypeRef targetType)
    {
        if (ExpressionResolutionPass.TryResolveIndirectTargetType(context, currentType, out targetType))
            return true;

        if (ExpressionResolutionPass.TryResolveIndirectMemberAccessOperator(
                context, currentType, out var mutReturnType, out _, OperatorKind.IndirectMemberAccessMut))
        {
            targetType = ExpressionResolutionPass.UnwrapArrowReturnType(mutReturnType, currentType);
            if (!targetType.IsError && !targetType.IsUnresolved)
                return true;
        }

        if (currentType.SpecialType is ReferenceSemanticType refSem)
        {
            targetType = refSem.ElementType;
            return !targetType.IsError && !targetType.IsUnresolved;
        }

        if (currentType.SpecialType is ManagedReferenceSemanticType mrefSem)
        {
            targetType = mrefSem.ElementType;
            return !targetType.IsError && !targetType.IsUnresolved;
        }

        if (currentType.SpecialType is PointerSemanticType ptrSem)
        {
            targetType = ptrSem.ElementType;
            return !targetType.IsError && !targetType.IsUnresolved;
        }

        return new OwnershipTypeClassifier(context).IsOwningIndirection(currentType, out targetType);
    }

    /// <summary> Resolves a named member on <paramref name="ownerType"/>, walking base types, extensions, and bounded auto-deref targets. </summary>
    private bool TryResolveMemberTypeOn(
        TypeRef ownerType,
        bool isStaticAccess,
        string memberName,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out Symbol? memberSymbol,
        out TypeRef memberType,
        out bool memberIsStatic,
        HashSet<SymbolHandle>? visitedTypes = null,
        HashSet<TypeRef>? visitedDerefTypes = null,
        int derefDepth = 0)
    {
        memberSymbol = null;
        memberType = TypeRef.Unresolved;
        memberIsStatic = false;
        var context = Compilation.Context;

        ownerType = UnwrapForMemberCompletion(ownerType);
        if (ownerType.IsError || ownerType.IsUnresolved)
            return false;

        var rawOwnerType = ownerType;
        if (!isStaticAccess)
            ownerType = NormalizeIndirectIntrinsicType(context, ownerType);

        var handle = ownerType.Handle is { Kind: SymbolKind.GenericParameter } gpH
            ? gpH
            : context.GetType(ownerType);
        if (!handle.HasValue)
            return false;

        visitedTypes ??= [];
        var unwrappedH = context.UnwrapAlias(handle.Value);
        if (!visitedTypes.Add(unwrappedH))
            return false;

        var ownerSym = context.GetSymbol(unwrappedH);
        if (ownerSym is null)
            return false;

        var typeArgs = BuildGenericSubstitutionsForType(ownerSym, ownerType, context);
        var ownerScope = ownerSym.EnclosingScope.GetChildScope(unwrappedH) ?? ownerSym.EnclosingScope;

        foreach (var (_, sym) in ownerScope.GetLocalSymbols(new SymbolPart(memberName)))
        {
            if (TryExtractMemberType(sym, isStaticAccess, currentType, currentExtension, typeArgs, out memberType, out memberIsStatic))
            {
                memberSymbol = sym;
                return true;
            }
        }

        IReadOnlyList<TypeRef> baseTypes = ownerSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            GenericParameterSymbol gp => gp.Constraints,
            _ => []
        };
        foreach (var baseType in baseTypes)
        {
            if (baseType.Handle is { } bh &&
                TypeRef.IsTraitHandle(context.UnwrapAlias(bh), context) &&
                unwrappedH.Kind != SymbolKind.GenericParameter)
                continue;
            var subBase = typeArgs.Count > 0 ? baseType.Substitute(typeArgs) : baseType;
            if (TryResolveMemberTypeOn(subBase, isStaticAccess, memberName, currentType, currentExtension, out memberSymbol, out memberType, out memberIsStatic, visitedTypes, visitedDerefTypes, derefDepth))
                return true;
        }

        for (int ei = 0; ei < context.ExtensionSymbols.Count; ei++)
        {
            var ext = context.ExtensionSymbols[ei];
            if (ext.Accessibility == Accessibility.Internal && !context.IsDeclaredInCurrentProject(context.MakeHandle(EishoCodec.TableId.ExtensionDef, ei)))
                continue;
            if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                continue;

            var extArgs = new Dictionary<SymbolHandle, TypeRef>();
            bool matched = ExpressionResolutionPass.TryUnifyExtensionTarget(context, ext.TargetTypeRef, ownerType, ext.GenericParameters, extArgs) ||
                           (isStaticAccess && ext.TargetTypeHandle is { } eth && context.UnwrapAlias(eth) == unwrappedH);
            if (!matched)
                continue;

            foreach (var (_, sym) in ext.Scope.GetLocalSymbols(new SymbolPart(memberName)))
            {
                if (TryExtractMemberType(sym, isStaticAccess, currentType, currentExtension, extArgs, out memberType, out memberIsStatic))
                {
                    memberSymbol = sym;
                    return true;
                }
            }
        }

        if (!isStaticAccess && derefDepth < 16)
        {
            visitedDerefTypes ??= [];
            if (visitedDerefTypes.Add(rawOwnerType) &&
                TryResolveArrowDerefTarget(context, rawOwnerType, out var targetType))
            {
                if (TryResolveMemberTypeOn(targetType, isStaticAccess: false, memberName, currentType, currentExtension, out memberSymbol, out memberType, out memberIsStatic, visitedTypes: null, visitedDerefTypes, derefDepth + 1))
                    return true;
            }
        }

        return false;
    }

    /// <summary> Extracts the substituted type and staticness of a field, property, method return, or nested type member if accessible. </summary>
    private bool TryExtractMemberType(
        Symbol sym,
        bool isStaticAccess,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        out TypeRef memberType,
        out bool memberIsStatic)
    {
        memberType = TypeRef.Unresolved;
        memberIsStatic = false;
        var context = Compilation.Context;

        if (sym is FieldSymbol f && f.Flags.HasFlag(VariableFlags.Static) == isStaticAccess &&
            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, f, currentType, currentExtension))
        {
            memberType = typeArgs.Count > 0 ? f.Type.Substitute(typeArgs) : f.Type;
            return !memberType.IsError && !memberType.IsUnresolved;
        }

        if (sym is PropertySymbol p &&
            !p.Flags.HasFlag(FunctionFlags.TraitScoped) && p.ExplicitTraitName is null &&
            p.Flags.HasFlag(FunctionFlags.Static) == isStaticAccess &&
            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, p, currentType, currentExtension))
        {
            memberType = typeArgs.Count > 0 ? p.Type.Substitute(typeArgs) : p.Type;
            return !memberType.IsError && !memberType.IsUnresolved;
        }

        if (sym is FunctionSymbol m &&
            !m.Flags.HasFlag(FunctionFlags.TraitScoped) && m.ExplicitTraitName is null &&
            m.Flags.HasFlag(FunctionFlags.Static) == isStaticAccess &&
            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, m, currentType, currentExtension))
        {
            memberType = typeArgs.Count > 0 ? m.ReturnType.Substitute(typeArgs) : m.ReturnType;
            return !memberType.IsError && !memberType.IsUnresolved;
        }

        if (isStaticAccess && sym is TypeSymbol { IsNested: true } nt &&
            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, nt, currentType, currentExtension))
        {
            memberType = TypeRef.Resolved(FindSymbolHandle(nt));
            memberIsStatic = true;
            return true;
        }

        return false;
    }

    /// <summary> Resolves a type symbol from a qualified identifier chain and optional module qualifier. </summary>
    private bool TryResolveTypeByChain(
        IReadOnlyList<string> chain,
        string? modQualifier,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        out TypeRef typeRef)
    {
        typeRef = TypeRef.Unresolved;
        var context = Compilation.Context;

        if (modQualifier is not null)
        {
            foreach (var mod in ResolveCompletionModuleTargets(context, modQualifier))
            {
                var parts = chain.Select(c => new SymbolPart(c)).ToArray();
                var hits = mod.GlobalScope.ResolveType(new SymbolName(parts));
                if (hits.Count == 0 && chain.Count > 1)
                {
                    var ns = WalkNamespaceNode(mod.GlobalNamespace, chain.Take(chain.Count - 1).ToList());
                    if (ns is not null)
                        hits = ns.GetSymbols(new SymbolPart(chain[^1])).Where(s => s.Handle.ProjectId == mod.ProjectId).ToList();
                }
                if (hits.Count > 0)
                {
                    typeRef = TypeRef.Resolved(context.UnwrapAlias(hits[0].Handle));
                    return true;
                }
            }
            return false;
        }

        if (chain.Count == 1)
        {
            if (chain[0] == "self")
            {
                var selfType = context.ResolveEnclosingSelfType(cursorScope, default, out _, out _);
                if (!selfType.IsError && !selfType.IsUnresolved)
                {
                    typeRef = selfType;
                    return true;
                }
            }

            var part = new SymbolPart(chain[0]);
            foreach (var (symH, sym) in cursorScope.GetTypeSymbols(part))
            {
                if (sym is GenericParameterSymbol)
                {
                    typeRef = TypeRef.Resolved(symH);
                    return true;
                }
                if (sym is TypeSymbol or AliasSymbol &&
                    VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                {
                    typeRef = TypeRef.Resolved(context.UnwrapAlias(symH));
                    return true;
                }
            }

            foreach (var ns in GetActiveSearchNamespaces())
            {
                foreach (var (symH, sym) in ns.GetSymbols(part))
                {
                    if (sym is TypeSymbol or AliasSymbol &&
                        VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    {
                        typeRef = TypeRef.Resolved(context.UnwrapAlias(symH));
                        return true;
                    }
                }
            }

            foreach (var mod in GetAllSearchModules(context))
            {
                foreach (var (symH, sym) in mod.GlobalScope.GetLocalSymbols(part))
                {
                    if (sym is TypeSymbol or AliasSymbol &&
                        VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    {
                        typeRef = TypeRef.Resolved(context.UnwrapAlias(symH));
                        return true;
                    }
                }
            }
        }
        else
        {
            var prefixParts = chain.Take(chain.Count - 1).ToList();
            var leafPart = new SymbolPart(chain[^1]);
            foreach (var mod in GetAllSearchModules(context))
            {
                var ns = WalkNamespaceNode(mod.GlobalNamespace, prefixParts);
                if (ns is not null)
                {
                    foreach (var (symH, sym) in ns.GetSymbols(leafPart))
                    {
                        if (sym is TypeSymbol or AliasSymbol &&
                            VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                        {
                            typeRef = TypeRef.Resolved(context.UnwrapAlias(symH));
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary> Recursively unwraps <see cref="AliasSymbol"/> targets to the underlying resolved symbol. </summary>
    private Symbol UnwrapAliasSymbol(Symbol sym)
    {
        if (sym is AliasSymbol al && al.Target.Handle is { } th && Compilation.Context.GetSymbol(th) is { } target)
            return UnwrapAliasSymbol(target);
        return sym;
    }

    /// <summary> Extracts the value <see cref="TypeRef"/> of a variable, parameter, field, property, or constant symbol. </summary>
    private static bool TryGetSymbolValueType(Symbol sym, out TypeRef type)
    {
        switch (sym)
        {
            case LocalVariableSymbol lv: type = lv.Type; return !type.IsUnresolved && !type.IsError;
            case ParameterSymbol p: type = p.Type; return !type.IsUnresolved && !type.IsError;
            case FieldSymbol f: type = f.Type; return !type.IsUnresolved && !type.IsError;
            case PropertySymbol prop: type = prop.Type; return !type.IsUnresolved && !type.IsError;
            case GlobalVariableSymbol g: type = g.Type; return !type.IsUnresolved && !type.IsError;
            case ConstantSymbol c: type = c.Type; return !type.IsUnresolved && !type.IsError;
            default: type = TypeRef.Unresolved; return false;
        }
    }

    /// <summary> Adds completion items for child namespaces and accessible symbols owned by <paramref name="nsNode"/>. </summary>
    private void AddNamespaceCompletions(
        ResolutionContext moduleContext,
        NamespaceTrieNode nsNode,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        bool typesOnly,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        foreach (var (part, childNs) in nsNode.Next)
        {
            if (ResolutionContext.HasOwnedSymbolsInSubtree(childNs, moduleContext.ProjectId) && seen.Add(part.Text))
                results.Add(new CompletionItemInfo(part.Text, "namespace", $"namespace {part.Text}"));
        }

        foreach (var (symH, sym) in nsNode.Symbols)
        {
            if (symH.ProjectId != moduleContext.ProjectId)
                continue;
            if (typesOnly && sym is not (TypeSymbol or AliasSymbol))
                continue;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(Compilation.Context, sym, currentType, currentExtension))
                continue;

            AddSymbolCompletionItem(sym, null, results, seen);
        }
    }

    /// <summary>
    /// Collects accessible member completions for <paramref name="type"/> across direct members, enum variants,
    /// base types, visible extensions, and owning indirection dereferences.
    /// </summary>
    /// <summary>
    /// Populates member completion items for <paramref name="type"/>, including base types, extensions,
    /// and bounded <c>Arrow</c>/<c>ArrowMut</c>/owning-indirection auto-deref forwarding.
    /// </summary>
    private void AddTypeMemberCompletions(
        TypeRef type,
        bool isStaticAccess,
        bool isExplicitTraitAccess,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        List<CompletionItemInfo> results,
        HashSet<string> seen,
        HashSet<SymbolHandle>? visitedTypes = null,
        HashSet<TypeRef>? visitedDerefTypes = null,
        int derefDepth = 0)
    {
        var context = Compilation.Context;
        type = UnwrapForMemberCompletion(type);
        if (type.IsError || type.IsUnresolved)
            return;

        if (!isStaticAccess && !isExplicitTraitAccess && type.SpecialType is TupleSemanticType tupleSem)
        {
            bool hasNamed = tupleSem.Elements.Any(static e => e.Name is not null);
            if (hasNamed)
            {
                foreach (var elem in tupleSem.Elements)
                {
                    if (elem.Name is { } elemName && seen.Add(elemName))
                        results.Add(new CompletionItemInfo(elemName, "field", elem.Type.ToDisplayString(context)));
                }
            }
            else
            {
                for (int i = 0; i < tupleSem.Elements.Count; i++)
                {
                    string itemName = $"item{i + 1}";
                    if (seen.Add(itemName))
                        results.Add(new CompletionItemInfo(itemName, "field", tupleSem.Elements[i].Type.ToDisplayString(context)));
                }
            }
        }

        var rawType = type;
        if (!isStaticAccess && !isExplicitTraitAccess)
            type = NormalizeIndirectIntrinsicType(context, type);

        SymbolHandle? handle = type.SpecialType is SelfSemanticType selfSem && selfSem.TraitHandle != default
            ? selfSem.TraitHandle
            : type.Handle is { Kind: SymbolKind.GenericParameter } gpH
                ? gpH
                : context.GetType(type);
        if (!handle.HasValue)
            return;

        visitedTypes ??= [];
        var unwrappedH = context.UnwrapAlias(handle.Value);
        if (!visitedTypes.Add(unwrappedH))
            return;

        var ownerSym = context.GetSymbol(unwrappedH);
        if (ownerSym is null)
            return;

        bool isTraitOwner = ownerSym is TypeSymbol { TypeKind: TypeKind.Trait };
        bool allowTraitMethods = isExplicitTraitAccess || isTraitOwner || unwrappedH.Kind == SymbolKind.GenericParameter;

        var typeArgs = BuildGenericSubstitutionsForType(ownerSym, type, context);
        var ownerScope = ownerSym.EnclosingScope.GetChildScope(unwrappedH) ?? ownerSym.EnclosingScope;

        foreach (var sym in ownerScope.Symbols.Values)
            AddMemberSymbolCompletion(sym, isStaticAccess, allowTraitMethods, currentType, currentExtension, typeArgs, results, seen);

        // Include enum variants directly owned by enum / sum types on static type access
        if (isStaticAccess)
        {
            foreach (var ev in context.EnumVariantSymbols)
            {
                if (context.UnwrapAlias(ev.ContainingType) == unwrappedH &&
                    VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, ev, currentType, currentExtension) &&
                    seen.Add(ev.Name.Text))
                {
                    string detail;
                    if (ev.Parameters.Count > 0)
                    {
                        var payload = ev.Parameters
                            .Select(h => context.GetParameterSymbol(h))
                            .Where(p => p is not null)
                            .Select(p => SubstituteAndFormat(p!.Type, typeArgs));
                        detail = $"{ownerSym.Name.Text}.{ev.Name.Text}({string.Join(", ", payload)})";
                    }
                    else if (ev.Fields.Count > 0)
                    {
                        var fields = ev.Fields
                            .Select(h => context.GetFieldSymbol(h))
                            .Where(f => f is not null)
                            .Select(f => $"{SubstituteAndFormat(f!.Type, typeArgs)} {f.Name.Text}");
                        detail = $"{ownerSym.Name.Text}.{ev.Name.Text} {{ {string.Join(", ", fields)} }}";
                    }
                    else
                    {
                        detail = $"{ownerSym.Name.Text}.{ev.Name.Text}";
                    }
                    results.Add(new CompletionItemInfo(ev.Name.Text, "enumMember", detail, GetSymbolDocumentation(ev)));
                }
            }
        }

        // Base types (skip trait bases on concrete types unless viewing explicitly as trait)
        IReadOnlyList<TypeRef> baseTypes = ownerSym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            GenericParameterSymbol gp => gp.Constraints,
            _ => []
        };
        foreach (var baseType in baseTypes)
        {
            if (baseType.Handle is { } bh &&
                TypeRef.IsTraitHandle(context.UnwrapAlias(bh), context) &&
                !isExplicitTraitAccess &&
                !isTraitOwner &&
                unwrappedH.Kind != SymbolKind.GenericParameter)
            {
                continue;
            }

            var subBase = typeArgs.Count > 0 ? baseType.Substitute(typeArgs) : baseType;
            AddTypeMemberCompletions(subBase, isStaticAccess, isExplicitTraitAccess, currentType, currentExtension, results, seen, visitedTypes, visitedDerefTypes, derefDepth);
        }

        // Matching extensions (filtered by extension visibility & explicit-trait hiding)
        if (!isExplicitTraitAccess)
        {
            for (int ei = 0; ei < context.ExtensionSymbols.Count; ei++)
            {
                var ext = context.ExtensionSymbols[ei];
                if (ext.Accessibility == Accessibility.Internal && !context.IsDeclaredInCurrentProject(context.MakeHandle(EishoCodec.TableId.ExtensionDef, ei)))
                    continue;
                if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                    continue;

                var extArgs = new Dictionary<SymbolHandle, TypeRef>();
                bool matched = ExpressionResolutionPass.TryUnifyExtensionTarget(context, ext.TargetTypeRef, type, ext.GenericParameters, extArgs) ||
                               (isStaticAccess && ext.TargetTypeHandle is { } eth && context.UnwrapAlias(eth) == unwrappedH);
                if (!matched)
                    continue;

                var extScope = ext.Scope;
                foreach (var sym in extScope.Symbols.Values)
                    AddMemberSymbolCompletion(sym, isStaticAccess, allowTraitMethods: false, currentType, currentExtension, extArgs, results, seen);
            }
        }

        // Bounded Arrow / ArrowMut / owning-indirection auto-deref forwarding
        if (!isStaticAccess && !isExplicitTraitAccess && derefDepth < 16)
        {
            visitedDerefTypes ??= [];
            if (visitedDerefTypes.Add(rawType) &&
                TryResolveArrowDerefTarget(context, rawType, out var targetType))
            {
                AddTypeMemberCompletions(targetType, isStaticAccess: false, isExplicitTraitAccess: false, currentType, currentExtension, results, seen, visitedTypes: null, visitedDerefTypes, derefDepth + 1);
            }
        }
    }

    /// <summary> Unwraps alias, <c>dyn</c>, and <c>untagged</c> type wrappers to expose the underlying member-bearing type. </summary>
    private static TypeRef UnwrapForMemberCompletion(TypeRef type)
    {
        while (type.SpecialType is AliasSemanticType or DynSemanticType or UntaggedSemanticType ||
               type.Kind == TypeRefKind.Untagged)
        {
            if (type.SpecialType is AliasSemanticType al)
                type = al.TargetType;
            else if (type.SpecialType is DynSemanticType dyn)
                type = dyn.TargetType;
            else if (type.SpecialType is UntaggedSemanticType unt)
                type = unt.InnerType;
            else
                break;
        }
        return type;
    }

    /// <summary> Builds a mapping from generic parameter handles on <paramref name="ownerSym"/> to concrete arguments on <paramref name="type"/>. </summary>
    private static Dictionary<SymbolHandle, TypeRef> BuildGenericSubstitutionsForType(Symbol ownerSym, TypeRef type, ResolutionContext? context = null)
    {
        var subs = new Dictionary<SymbolHandle, TypeRef>();
        IReadOnlyList<SymbolHandle> gpHandles = ownerSym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };
        if (gpHandles.Count == 0)
            return subs;

        IReadOnlyList<TypeRef>? args = type.SpecialType switch
        {
            GenericSemanticType gst => gst.TypeArguments,
            FunctionSemanticType fn => [fn.ReturnType, .. fn.ParameterTypes],
            OptionalSemanticType opt => [opt.ElementType],
            SliceSemanticType sl => [sl.ElementType],
            ArraySemanticType arr => [arr.ElementType],
            PointerSemanticType ptr => [ptr.ElementType],
            ReferenceSemanticType r => [r.ElementType],
            _ => null
        };
        if (args is null)
            return subs;

        bool lastIsVariadic = context is not null &&
            gpHandles[^1].Kind == SymbolKind.GenericParameter &&
            context.GetGenericParameterSymbol(gpHandles[^1])?.IsVariadic == true;

        int fixedCount = lastIsVariadic ? gpHandles.Count - 1 : gpHandles.Count;
        for (int i = 0; i < fixedCount && i < args.Count; i++)
            subs[gpHandles[i]] = args[i];

        if (lastIsVariadic && args.Count >= fixedCount)
        {
            var packElems = new List<TupleElement>(args.Count - fixedCount);
            for (int i = fixedCount; i < args.Count; i++)
                packElems.Add(new TupleElement(args[i], null));
            subs[gpHandles[^1]] = TypeRef.Tuple(packElems);
        }

        return subs;
    }

    /// <summary> Filters and formats a single type member symbol into completion results if visible and matching static/trait rules. </summary>
    private void AddMemberSymbolCompletion(
        Symbol sym,
        bool isStaticAccess,
        bool allowTraitMethods,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;

        if (sym is FunctionSymbol m && m.IsMethod)
        {
            if (ResolutionContext.IsConstructorMethod(context, m))
                return;
            if (!allowTraitMethods && (m.Flags.HasFlag(FunctionFlags.TraitScoped) || m.ExplicitTraitName is not null))
                return;
            if (m.Flags.HasFlag(FunctionFlags.Static) != isStaticAccess)
                return;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, m, currentType, currentExtension))
                return;

            AddMethodCompletionItem(m, typeArgs, results, seen);
            return;
        }

        if (sym is PropertySymbol p)
        {
            if (!allowTraitMethods && (p.Flags.HasFlag(FunctionFlags.TraitScoped) || p.ExplicitTraitName is not null))
                return;
            if (p.Flags.HasFlag(FunctionFlags.Static) != isStaticAccess)
                return;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, p, currentType, currentExtension))
                return;

            if (seen.Add(p.Name.Text))
                results.Add(new CompletionItemInfo(p.Name.Text, "property", SubstituteAndFormat(p.Type, typeArgs), GetSymbolDocumentation(p), SortText: $"1_{p.Name.Text}"));
            return;
        }

        if (sym is FieldSymbol f)
        {
            if (f.Name.Text.StartsWith('<'))
                return;
            if (f.Flags.HasFlag(VariableFlags.Static) != isStaticAccess)
                return;
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, f, currentType, currentExtension))
                return;

            if (seen.Add(f.Name.Text))
                results.Add(new CompletionItemInfo(f.Name.Text, "field", SubstituteAndFormat(f.Type, typeArgs), GetSymbolDocumentation(f), SortText: $"1_{f.Name.Text}"));
            return;
        }

        if ((isStaticAccess && sym is ConstantSymbol or EnumVariantSymbol or AliasSymbol) ||
            (!isStaticAccess && sym is ConstantSymbol))
        {
            if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                return;

            AddSymbolCompletionItem(sym, typeArgs, results, seen);
        }
    }

    /// <summary> Formats a <see cref="FunctionSymbol"/> signature with substituted type arguments and adds a completion item. </summary>
    private void AddMethodCompletionItem(
        FunctionSymbol m,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;
        if (!seen.Add(m.Name.Text))
            return;

        var paramParts = new List<string>(m.Parameters.Count);
        foreach (var pH in m.Parameters)
        {
            if (context.GetParameterSymbol(pH) is not { } p)
                continue;
            if (p.IsReceiver)
                continue;
            paramParts.Add($"{SubstituteAndFormat(p.Type, typeArgs)} {p.Name.Text}");
        }

        string detail = $"func {m.Name.Text}({string.Join(", ", paramParts)}) -> {SubstituteAndFormat(m.ReturnType, typeArgs)}";
        results.Add(new CompletionItemInfo(m.Name.Text, "method", detail, GetSymbolDocumentation(m), SortText: $"2_{m.Name.Text}"));
    }

    /// <summary> Walks enclosing lexical scopes from <paramref name="cursorScope"/> to collect visible locals, parameters, constants, and <c>this</c>. </summary>
    private void AddLexicalScopeCompletions(
        Scope cursorScope,
        int cursorOffset,
        bool isStaticContext,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;
        var fileScope = context.GetSyntaxScope(SyntaxTree.Root, context.GlobalScope);
        if (ReferenceEquals(cursorScope, fileScope))
        {
            for (int fi = 0; fi < context.FunctionSymbols.Count; fi++)
            {
                var fn = context.FunctionSymbols[fi];
                if (fn.Syntax is null && ReferenceEquals(fn.EnclosingScope, fileScope) &&
                    fileScope.GetChildScope(context.MakeHandle(EishoCodec.TableId.FuncDef, fi)) is { } topMainScope)
                {
                    CollectScopeLocals(topMainScope, cursorOffset, results, seen);
                }
            }
        }

        for (Scope? s = cursorScope; s is not null && !ReferenceEquals(s, context.GlobalScope); s = s.Parent)
            CollectScopeLocals(s, cursorOffset, results, seen);

        if (!isStaticContext && (currentType is not null || currentExtension is not null) && seen.Add("this"))
            results.Add(new CompletionItemInfo("this", "keyword", "this", SortText: "0_this"));
    }

    /// <summary> Adds locals, parameters, and local constants from scope <paramref name="s"/> declared before <paramref name="cursorOffset"/>. </summary>
    private void CollectScopeLocals(Scope s, int cursorOffset, List<CompletionItemInfo> results, HashSet<string> seen)
    {
        foreach (var sym in s.Symbols.Values)
        {
            if (sym is LocalVariableSymbol lv)
            {
                if (lv.Name.Text == "_")
                    continue;
                var declSource = lv.DeclarationNode?.GetSource() ?? lv.Syntax?.GetSource();
                var declSpan = lv.Syntax?.Declarator.GetSpan() ?? lv.DeclarationNode?.GetSpan() ?? lv.Syntax?.GetSpan();
                if (declSpan.HasValue && ReferenceEquals(declSource, SyntaxTree.SourceText))
                {
                    if (declSpan.Value.Start > cursorOffset)
                        continue;
                    if (lv.Syntax?.Declarator.Initializer?.GetSpan() is { } initSpan &&
                        initSpan.Start <= cursorOffset && cursorOffset <= initSpan.End)
                    {
                        continue;
                    }
                }
                AddSymbolCompletionItem(lv, null, results, seen);
            }
            else if (sym is ParameterSymbol p)
            {
                if (p.IsReceiver)
                    continue;
                AddSymbolCompletionItem(p, null, results, seen);
            }
            else if (sym is ConstantSymbol c && c.Parent != default)
            {
                AddSymbolCompletionItem(c, null, results, seen);
            }
        }
    }

    /// <summary> Adds generic parameters and accessible static/instance members from the enclosing type or extension. </summary>
    private void AddEnclosingTypeCompletions(
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        bool isStaticContext,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;
        if (currentExtension is not null)
        {
            foreach (var gpH in currentExtension.GenericParameters)
            {
                if (context.GetGenericParameterSymbol(gpH) is { } gp && seen.Add(gp.Name.Text))
                    results.Add(new CompletionItemInfo(gp.Name.Text, "typeParameter", gp.Name.Text));
            }
        }

        if (currentType is not { } th)
            return;

        if (context.GetSymbol(th) is TypeSymbol ts)
        {
            foreach (var gpH in ts.GenericParameters)
            {
                if (context.GetGenericParameterSymbol(gpH) is { } gp && seen.Add(gp.Name.Text))
                    results.Add(new CompletionItemInfo(gp.Name.Text, "typeParameter", gp.Name.Text));
            }
        }

        var typeRef = TypeRef.Resolved(th);
        if (!isStaticContext)
            AddTypeMemberCompletions(typeRef, isStaticAccess: false, isExplicitTraitAccess: false, currentType, currentExtension, results, seen);
        AddTypeMemberCompletions(typeRef, isStaticAccess: true, isExplicitTraitAccess: false, currentType, currentExtension, results, seen);
    }

    /// <summary>
    /// Adds completions from active <c>using</c> namespaces, global module scopes, module/extern aliases, and local type parameters.
    /// </summary>
    private void AddActiveNamespaceAndTypeCompletions(
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        bool includeValues,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;

        var searchMods = GetAllSearchModules(context).ToList();
        foreach (var ns in GetActiveSearchNamespaces())
        {
            foreach (var (part, childNs) in ns.Next)
            {
                if (seen.Contains(part.Text))
                    continue;
                foreach (var mod in searchMods)
                {
                    if (ResolutionContext.HasOwnedSymbolsInSubtree(childNs, mod.ProjectId))
                    {
                        if (seen.Add(part.Text))
                            results.Add(new CompletionItemInfo(part.Text, "namespace", $"namespace {part.Text}", SortText: $"7_{part.Text}"));
                        break;
                    }
                }
            }

            foreach (var (_, sym) in ns.Symbols)
            {
                if (!includeValues && sym is not (TypeSymbol or AliasSymbol or GenericParameterSymbol))
                    continue;
                if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    continue;
                AddSymbolCompletionItem(sym, null, results, seen);
            }
        }

        // Also include accessible top-level symbols & child namespaces from current and referenced modules
        foreach (var mod in searchMods)
        {
            foreach (var sym in mod.GlobalScope.Symbols.Values)
            {
                if (!includeValues && sym is not (TypeSymbol or AliasSymbol))
                    continue;
                if (!VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                    continue;
                AddSymbolCompletionItem(sym, null, results, seen);
            }

            foreach (var (part, childNs) in mod.GlobalNamespace.Next)
            {
                if (ResolutionContext.HasOwnedSymbolsInSubtree(childNs, mod.ProjectId) && seen.Add(part.Text))
                    results.Add(new CompletionItemInfo(part.Text, "namespace", $"namespace {part.Text}", SortText: $"7_{part.Text}"));
            }
        }

        for (Scope? s = cursorScope; s is not null; s = s.Parent)
        {
            foreach (var aliasName in s.ExternModuleAliases.Keys)
            {
                if (seen.Add(aliasName))
                    results.Add(new CompletionItemInfo(aliasName, "module", $"extern {aliasName}", SortText: $"7_{aliasName}"));
            }
        }

        // Local type / generic parameters in enclosing scopes (e.g. generic function type parameters <T>)
        for (Scope? s = cursorScope; s is not null && !ReferenceEquals(s, context.GlobalScope); s = s.Parent)
        {
            foreach (var sym in s.Symbols.Values)
            {
                if (sym is GenericParameterSymbol or TypeSymbol or AliasSymbol &&
                    VisibilityAnalysisPass.IsSymbolAccessibleFrom(context, sym, currentType, currentExtension))
                {
                    AddSymbolCompletionItem(sym, null, results, seen);
                }
            }
        }
    }

    /// <summary> Returns the root module and all global-visible referenced module contexts available for completion lookup. </summary>
    private static IEnumerable<ResolutionContext> GetAllSearchModules(ResolutionContext root) =>
        root.GetGlobalModules();

    /// <summary> Resolves a <c>::</c> qualifier (<c>global</c> or active <c>extern alias</c>) to matching module contexts. </summary>
    private static IEnumerable<ResolutionContext> ResolveCompletionModuleTargets(ResolutionContext context, string qualifier)
    {
        if (string.Equals(qualifier, "global", StringComparison.Ordinal))
            return context.GetGlobalModules();

        var matches = new List<ResolutionContext>();
        if (context.ExternAliasesByName.TryGetValue(qualifier, out var extMod))
            matches.Add(extMod.SourceContext);

        return matches;
    }

    /// <summary> Enumerates the global, <c>using</c>-imported, and file-declared namespace trie nodes active in this tree. </summary>
    private IEnumerable<NamespaceTrieNode> GetActiveSearchNamespaces()
    {
        var context = Compilation.Context;
        var searchMods = GetAllSearchModules(context).ToList();
        var yieldSet = new HashSet<NamespaceTrieNode>();

        foreach (var mod in searchMods)
        {
            if (yieldSet.Add(mod.GlobalNamespace))
                yield return mod.GlobalNamespace;
        }

        if (SyntaxTree.Root is CompilationUnit unit)
        {
            var activeAliases = new HashSet<string>(
                unit.ExternUsings.Select(eu => eu.AliasName.ToString() ?? ""),
                StringComparer.Ordinal);
            foreach (var usingDir in unit.Usings)
            {
                if (usingDir.Namespace is ScopeQualifiedName sqnUsing)
                {
                    var parts = ExtractNameParts(sqnUsing.MemberName);
                    IEnumerable<ResolutionContext> targets = sqnUsing.Qualifier.MatchingKind == MatchingKeywordKind.Global
                        ? searchMods
                        : activeAliases.Contains(sqnUsing.Qualifier.Value)
                            ? ResolveCompletionModuleTargets(context, sqnUsing.Qualifier.Value)
                            : [];
                    foreach (var mod in targets)
                    {
                        if (WalkNamespaceNode(mod.GlobalNamespace, parts) is { } usedNs && yieldSet.Add(usedNs))
                            yield return usedNs;
                    }
                    continue;
                }

                var plainParts = ExtractNameParts(usingDir.Namespace);
                foreach (var mod in searchMods)
                {
                    if (WalkNamespaceNode(mod.GlobalNamespace, plainParts) is { } usedNs && yieldSet.Add(usedNs))
                        yield return usedNs;
                }
            }
            foreach (var member in unit.Members)
            {
                if (member is NamespaceDeclaration nsDecl)
                {
                    var parts = ExtractNameParts(nsDecl.Name);
                    foreach (var mod in searchMods)
                    {
                        if (WalkNamespaceNode(mod.GlobalNamespace, parts) is { } fileNs && yieldSet.Add(fileNs))
                            yield return fileNs;
                    }
                }
            }
        }
    }

    /// <summary> Flattens a <see cref="NamedSyntax"/> tree into ordered identifier segment strings. </summary>
    private static List<string> ExtractNameParts(NamedSyntax name) => name switch
    {
        SimpleName sn => [sn.Name.Value],
        GenericName gn => [gn.Name.Value],
        QualifiedName qn => qn.Parts.SelectMany(ExtractNameParts).ToList(),
        ScopeQualifiedName sqn => ExtractNameParts(sqn.MemberName),
        _ => []
    };

    /// <summary> Adds context-appropriate Maho language keywords for either type position or expression/statement position. </summary>
    private static void AddCompletionKeywords(bool inTypePosition, List<CompletionItemInfo> results, HashSet<string> seen)
    {
        string[] keywords = inTypePosition
            ? ["mut", "dyn", "derive", "func", "global", "self"]
            : [
                "func", "struct", "class", "trait", "enum", "union", "extension", "alias", "const",
                "macro", "procmacro",
                "if", "else", "match", "return", "yield", "let", "mut", "global", "self",
                "while", "for", "in", "using", "namespace",
                "new", "as", "where", "public", "private", "internal", "protected",
                "true", "false", "default"
            ];

        foreach (var kw in keywords)
        {
            if (seen.Add(kw))
                results.Add(new CompletionItemInfo(kw, "keyword", "keyword", SortText: $"8_{kw}"));
        }
    }

    /// <summary> Formats a resolved <see cref="Symbol"/> into a <see cref="CompletionItemInfo"/> and adds it if not already seen. </summary>
    private void AddSymbolCompletionItem(
        Symbol sym,
        Dictionary<SymbolHandle, TypeRef>? typeArgs,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        if (sym is FunctionSymbol m && m.IsMethod)
        {
            AddMethodCompletionItem(m, typeArgs ?? [], results, seen);
            return;
        }

        string label = sym.Name.Text;
        if (string.IsNullOrEmpty(label) || !seen.Add(label))
            return;

        var context = Compilation.Context;
        string? doc = GetSymbolDocumentation(sym);

        switch (sym)
        {
            case FunctionSymbol f:
                {
                    var pStr = string.Join(", ", f.Parameters
                        .Select(h => context.GetParameterSymbol(h))
                        .Where(p => p is not null)
                        .Select(p => $"{p!.Type.ToDisplayString(context)} {p.Name.Text}"));
                    results.Add(new CompletionItemInfo(label, "function", $"func {label}({pStr}) -> {f.ReturnType.ToDisplayString(context)}", doc, SortText: $"3_{label}"));
                    break;
                }
            case TypeSymbol t:
                if (t.SynthesizedClosureSignature is not null)
                    return;
                results.Add(new CompletionItemInfo(label, TypeKindToCompletionKind(t.TypeKind), ResolutionContext.GetQualifiedSymbolName(t, context, includeModule: true), doc, SortText: $"{(t.IsNested ? "5" : "6")}_{label}"));
                break;
            case AliasSymbol a:
                results.Add(new CompletionItemInfo(
                    label,
                    "type",
                    a.IsAbstractAssociatedType ? $"alias {a.Name.Text}" : a.Target.ToDisplayString(context),
                    doc,
                    SortText: $"{(a.ContainingSymbol.HasValue ? "5" : "6")}_{label}"));
                break;
            case GenericParameterSymbol gp:
                results.Add(new CompletionItemInfo(label, "typeParameter", label, doc, SortText: $"5_{label}"));
                break;
            case LocalVariableSymbol lv:
                results.Add(new CompletionItemInfo(label, "variable", lv.Type.ToDisplayString(context), doc, SortText: $"0_{label}"));
                break;
            case ParameterSymbol p:
                results.Add(new CompletionItemInfo(label, "variable", p.Type.ToDisplayString(context), doc, SortText: $"0_{label}"));
                break;
            case GlobalVariableSymbol g:
                results.Add(new CompletionItemInfo(label, "variable", g.Type.ToDisplayString(context), doc, SortText: $"0_{label}"));
                break;
            case ConstantSymbol c:
                results.Add(new CompletionItemInfo(label, "constant", c.Type.ToDisplayString(context), doc, SortText: $"4_{label}"));
                break;
            case FieldSymbol fld:
                results.Add(new CompletionItemInfo(label, "field", SubstituteAndFormat(fld.Type, typeArgs), doc, SortText: $"1_{label}"));
                break;
            case PropertySymbol prop:
                results.Add(new CompletionItemInfo(label, "property", SubstituteAndFormat(prop.Type, typeArgs), doc, SortText: $"1_{label}"));
                break;
            case EnumVariantSymbol ev:
                results.Add(new CompletionItemInfo(label, "enumMember", label, doc, SortText: $"5_{label}"));
                break;
            case MacroSymbol ms:
                AddMacroCompletionItem(ms, prefixWithDollar: true, results, seen);
                break;
            case ProcMacroSymbol pm:
                AddProcMacroCompletionItem(pm, prefixWithDollar: pm.MacroKind != ProcMacroKind.Derive, results, seen);
                break;
        }
    }

    /// <summary> Adds a declarative macro completion item, optionally prefixed with <c>$</c>. </summary>
    private void AddMacroCompletionItem(MacroSymbol m, bool prefixWithDollar, List<CompletionItemInfo> results, HashSet<string> seen)
    {
        string insert = prefixWithDollar ? "$" + m.Name.Text : m.Name.Text;
        if (!seen.Add(insert))
            return;
        results.Add(new CompletionItemInfo(insert, "macro", $"macro ${m.Name.Text}", GetSymbolDocumentation(m), SortText: $"4_{insert}"));
    }

    /// <summary> Adds a procedural macro completion item, optionally prefixed with <c>$</c>. </summary>
    private void AddProcMacroCompletionItem(ProcMacroSymbol pm, bool prefixWithDollar, List<CompletionItemInfo> results, HashSet<string> seen)
    {
        bool needsDollar = prefixWithDollar && pm.MacroKind != ProcMacroKind.Derive;
        string insert = needsDollar ? "$" + pm.Name.Text : pm.Name.Text;
        if (!seen.Add(insert))
            return;
        results.Add(new CompletionItemInfo(insert, "macro", FormatProcMacroSignature(pm), GetSymbolDocumentation(pm), SortText: $"4_{insert}"));
    }

    /// <summary>
    /// Detects <c>$</c>, <c>[$</c>, and <c>[$Derive(</c> completion contexts at <paramref name="offset"/>
    /// and populates matching declarative/procedural macros.
    /// </summary>
    private bool TryAddMacroCompletionsAtOffset(
        SourceText source,
        int identStart,
        int offset,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension,
        List<CompletionItemInfo> results,
        HashSet<string> seen)
    {
        var context = Compilation.Context;

        // 1. Inside [$Derive(...)] trait argument list -> suggest procmacro derive traits
        if (IsInsideDeriveAttributeArgs(source, offset))
        {
            foreach (var pm in GetAccessibleProcMacros(ProcMacroKind.Derive, cursorScope, currentType, currentExtension))
                AddProcMacroCompletionItem(pm, prefixWithDollar: false, results, seen);
            return true;
        }

        // 2. Right after '$' -> suggest attribute proc macros after '[' or function/declarative macros elsewhere
        if (identStart > 0 && source[identStart - 1] == '$')
        {
            bool isAttributeMacroContext = IsInsideAttributeBracketBeforeDollar(source, identStart - 1);
            if (isAttributeMacroContext)
            {
                foreach (var pm in GetAccessibleProcMacros(ProcMacroKind.Attribute, cursorScope, currentType, currentExtension))
                    AddProcMacroCompletionItem(pm, prefixWithDollar: false, results, seen);
            }
            else
            {
                foreach (var pm in GetAccessibleProcMacros(ProcMacroKind.Function, cursorScope, currentType, currentExtension))
                    AddProcMacroCompletionItem(pm, prefixWithDollar: false, results, seen);

                foreach (var m in GetAccessibleDeclarativeMacros(cursorScope))
                    AddMacroCompletionItem(m, prefixWithDollar: false, results, seen);
            }
            return true;
        }

        return false;
    }

    /// <summary> Enumerates procedural macros of <paramref name="kind"/> accessible from the current compilation context. </summary>
    private IEnumerable<ProcMacroSymbol> GetAccessibleProcMacros(
        ProcMacroKind kind,
        Scope cursorScope,
        SymbolHandle? currentType,
        ExtensionSymbol? currentExtension)
    {
        var context = Compilation.Context;
        var yielded = new HashSet<SymbolHandle>();

        for (int pmi = 0; pmi < context.ProcMacroSymbols.Count; pmi++)
        {
            var pm = context.ProcMacroSymbols[pmi];
            if (pm.MacroKind != kind)
                continue;
            if (pm.ContainingSymbol is { } cs && cs != currentType &&
                pm.Syntax.Modifiers.Any(mod => mod.MatchingKind == MatchingKeywordKind.Private))
            {
                continue;
            }
            var h = context.MakeHandle(SymbolKind.ProcMacro, pmi);
            if (yielded.Add(h))
                yield return pm;
        }

        foreach (var ext in context.ReferencedProjects)
        {
            for (int pmi = 0; pmi < ext.ProcMacroSymbols.Count; pmi++)
            {
                var pm = ext.ProcMacroSymbols[pmi];
                if (pm.MacroKind != kind)
                    continue;
                var h = ext.MakeHandle(SymbolKind.ProcMacro, pmi);
                if (pm.Syntax.Modifiers.Any(mod => mod.MatchingKind == MatchingKeywordKind.Public) && yielded.Add(h))
                    yield return pm;
            }
        }
    }

    /// <summary> Enumerates declarative macros available across the current module and its referenced modules. </summary>
    private IEnumerable<MacroSymbol> GetAccessibleDeclarativeMacros(Scope cursorScope)
    {
        var context = Compilation.Context;
        var yielded = new HashSet<string>(StringComparer.Ordinal);

        for (Scope? s = cursorScope; s is not null; s = s.Parent)
        {
            foreach (var sym in s.Symbols.Values)
            {
                if (sym is MacroSymbol ms && yielded.Add(ms.Name.Text))
                    yield return ms;
            }
        }

        foreach (var mod in GetAllSearchModules(context))
        {
            foreach (var m in mod.MacroSymbols)
            {
                bool isPublic = m.Syntax.Modifiers.Any(modTok => modTok.MatchingKind == MatchingKeywordKind.Public);
                if ((ReferenceEquals(mod, context) || isPublic) && yielded.Add(m.Name.Text))
                    yield return m;
            }
        }
    }

    /// <summary> Checks whether a leading <c>$</c> sits immediately inside an attribute bracket list (<c>[</c> or comma). </summary>
    private static bool IsInsideAttributeBracketBeforeDollar(SourceText source, int dollarOffset)
    {
        int i = dollarOffset - 1;
        while (i >= 0 && IsAsciiWhiteSpace(source[i]))
            i--;
        return i >= 0 && (source[i] == (byte)'[' || source[i] == (byte)',');
    }

    private static bool IsAsciiWhiteSpace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    private static bool IsIdentifierByte(byte b) =>
        (b >= (byte)'a' && b <= (byte)'z') || (b >= (byte)'A' && b <= (byte)'Z') ||
        (b >= (byte)'0' && b <= (byte)'9') || b == (byte)'_' || b >= 0x80;

    /// <summary> Checks whether <paramref name="offset"/> is positioned inside a <c>[$Derive(...)]</c> argument list. </summary>
    private static bool IsInsideDeriveAttributeArgs(SourceText source, int offset)
    {
        int parenDepth = 0;
        int i = offset - 1;
        while (i >= 0)
        {
            byte c = source[i];
            if (c == (byte)')') parenDepth++;
            else if (c == (byte)'(')
            {
                if (parenDepth == 0)
                {
                    int end = i;
                    while (end > 0 && (source[end - 1] == (byte)' ' || source[end - 1] == (byte)'\t'))
                        end--;
                    int start = end;
                    while (start > 0 && IsIdentifierByte(source[start - 1]))
                        start--;
                    if (start >= end || !source.AsSpan(start, end - start).SequenceEqual("Derive"u8))
                        return false;
                    if (start > 0 && source[start - 1] == (byte)'$')
                        start--;
                    while (start > 0 && IsAsciiWhiteSpace(source[start - 1]))
                        start--;
                    return start > 0 && (source[start - 1] == (byte)'[' || source[start - 1] == (byte)',');
                }
                parenDepth--;
            }
            else if (c is (byte)';' or (byte)'{' or (byte)'}' or (byte)']')
            {
                return false;
            }
            i--;
        }
        return false;
    }

    /// <summary> Maps a semantic <see cref="TypeKind"/> to an LSP completion item kind string. </summary>
    private static string TypeKindToCompletionKind(TypeKind kind) => kind switch
    {
        TypeKind.Class => "class",
        TypeKind.Trait => "trait",
        TypeKind.Enum => "enum",
        TypeKind.Union => "union",
        _ => "struct"
    };

    /// <summary> Applies optional generic type substitutions to <paramref name="type"/> and formats it for display. </summary>
    private string SubstituteAndFormat(TypeRef type, Dictionary<SymbolHandle, TypeRef>? typeArgs)
    {
        var effective = typeArgs is { Count: > 0 } ? type.Substitute(typeArgs) : type;
        return effective.ToDisplayString(Compilation.Context);
    }

    /// <summary> Builds a <see cref="SignatureItemInfo"/> describing parameters and return type for a callable symbol. </summary>
    private SignatureItemInfo CreateSignatureItem(Symbol symbol, bool omitReceiver = false)
    {
        var parameters = new List<ParameterItemInfo>();
        string label = symbol.Name.Text;

        if (symbol is FunctionSymbol m)
        {
            var labelParams = new List<string>(m.Parameters.Count);
            foreach (var h in m.Parameters)
            {
                if (Compilation.Context.GetParameterSymbol(h) is not { } p)
                    continue;
                string pLabel = $"{p.Name.Text}: {p.Type.ToDisplayString(Compilation.Context)}";
                labelParams.Add(pLabel);
                if (!omitReceiver || !m.IsMethod || !p.IsReceiver)
                    parameters.Add(new ParameterItemInfo(pLabel, null));
            }
            label = $"func {m.Name.Text}({string.Join(", ", labelParams)}) -> {m.ReturnType.ToDisplayString(Compilation.Context)}";
        }
        else if (symbol is ProcMacroSymbol pm)
        {
            foreach (var h in pm.Parameters)
            {
                if (Compilation.Context.GetParameterSymbol(h) is { } p)
                    parameters.Add(new ParameterItemInfo($"{p.Name.Text}: {p.Type.ToDisplayString(Compilation.Context)}", null));
            }
            label = FormatProcMacroSignature(pm);
        }

        return new SignatureItemInfo(label, null, parameters);
    }

    /// <summary>
    /// Resolves hover tooltip information for module/extern/global qualifiers or namespace path segments at <paramref name="offset"/>.
    /// </summary>
    private HoverInfo? TryResolveScopeOrNamespaceHover(SyntaxNode node, List<SyntaxNode> ancestors, int offset)
    {
        var context = Compilation.Context;

        // 1. Qualifier token in ScopeResolutionExpression or ScopeQualifiedType (global::, extern::, OtherModule::)
        Token? qualifier = null;
        if (node is ScopeResolutionExpression sr && offset >= sr.Qualifier.Span.Start && offset <= sr.Qualifier.Span.End)
            qualifier = sr.Qualifier;
        else if (node is ScopeQualifiedType sq && offset >= sq.Qualifier.Span.Start && offset <= sq.Qualifier.Span.End)
            qualifier = sq.Qualifier;
        else if (node is Token tok && ancestors.Count > 0)
        {
            if (ancestors[^1] is ScopeResolutionExpression srAnc && tok.Span.Equals(srAnc.Qualifier.Span))
                qualifier = srAnc.Qualifier;
            else if (ancestors[^1] is ScopeQualifiedType sqAnc && tok.Span.Equals(sqAnc.Qualifier.Span))
                qualifier = sqAnc.Qualifier;
        }

        if (qualifier is { } q)
        {
            var qSpan = TextSpanInfo.FromSpan(q.Span, SyntaxTree.SourceText);
            if (q.MatchingKind == MatchingKeywordKind.Global)
                return new HoverInfo(qSpan, "global", null, null);
            if (context.ExternAliasesByName.TryGetValue(q.Value, out var extMod))
            {
                string targetLabel = extMod.SourceContext.ModuleName is { Length: > 0 } modName
                    ? $"extern {q.Value} -> module {modName}"
                    : $"extern {q.Value}";
                return new HoverInfo(qSpan, targetLabel, null, null);
            }
            return null;
        }

        // 2. Namespace identifier in ScopeResolutionExpression, MemberAccessExpression, QualifiedName, QualifiedType, or UsingDirective
        Token? identTok = node switch
        {
            IdentifierNameExpression ine => ine.Identifier,
            NamedExpression ne => ne.Identifier,
            SimpleName sn => sn.Name,
            SimpleType st => st.Name,
            Token t when t.Kind == TokenKind.Identifier => t,
            _ => null
        };
        if (identTok is not { } idTok)
            return null;

        var parts = new List<string>();
        string? explicitModQualifier = null;
        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            if (ancestors[i] is ScopeResolutionExpression srAnc)
            {
                explicitModQualifier = srAnc.Qualifier.Value;
                break;
            }
            if (ancestors[i] is ScopeQualifiedType sqAnc)
            {
                explicitModQualifier = sqAnc.Qualifier.Value;
                break;
            }
            if (ancestors[i] is MemberAccessExpression or QualifiedName or QualifiedType or UsingDirective or NamespaceDeclaration)
                continue;
            break;
        }

        int probeEnd = idTok.Span.End;
        var text = SyntaxTree.SourceText;
        int pos = idTok.Span.Start;
        parts.Add(idTok.Value);
        while (pos > 0)
        {
            while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                pos--;
            if (pos >= 2 && text[pos - 1] == ':' && text[pos - 2] == ':')
            {
                if (ReadIdentifierBefore(pos - 2) is { } modQ)
                    explicitModQualifier ??= modQ;
                break;
            }
            if (pos > 0 && text[pos - 1] == '.')
            {
                pos--;
                if (ReadIdentifierBefore(pos) is { } prevId)
                {
                    parts.Add(prevId);
                    while (pos > 0 && (text[pos - 1] == ' ' || text[pos - 1] == '\t'))
                        pos--;
                    pos -= prevId.Length;
                    continue;
                }
            }
            break;
        }
        parts.Reverse();

        if (parts.Count == 0 || probeEnd == 0)
            return null;

        IEnumerable<ResolutionContext> searchMods = !string.IsNullOrEmpty(explicitModQualifier)
            ? ResolveCompletionModuleTargets(context, explicitModQualifier)
            : GetAllSearchModules(context);

        foreach (var mod in searchMods)
        {
            if (WalkNamespaceNode(mod.GlobalNamespace, parts) is { } found &&
                ResolutionContext.HasOwnedSymbolsInSubtree(found, mod.ProjectId))
            {
                string nsPath = string.Join(".", parts);
                string display = mod.ProjectId != context.ProjectId && mod.ModuleName is { Length: > 0 } nsModName
                    ? $"namespace {nsModName}::{nsPath}"
                    : $"namespace {nsPath}";
                return new HoverInfo(TextSpanInfo.FromSpan(idTok.Span, text), display, null, null);
            }
        }

        // Fall back to `using`-relative namespaces in the enclosing lexical scope (e.g. `IO` in `IO.Console` under `using Std;`).
        if (string.IsNullOrEmpty(explicitModQualifier))
        {
            Scope scope = context.GetSyntaxScope(SyntaxTree.Root, context.GlobalScope);
            for (int i = 0; i < ancestors.Count; i++)
                scope = context.GetSyntaxScope(ancestors[i], scope);
            scope = context.GetSyntaxScope(node, scope);

            var candidates = Scope.ResolveNamespaces(scope, new SymbolPart(parts[0]));
            foreach (var startNs in candidates)
            {
                NamespaceTrieNode? cur = startNs;
                for (int i = 1; i < parts.Count && cur is not null; i++)
                    cur = cur.Next.TryGetValue(new SymbolPart(parts[i]), out var next) ? next : null;

                if (cur is null)
                    continue;

                var fullParts = new List<string>();
                for (var n = cur; n is not null && n.Parent is not null; n = n.Parent)
                    fullParts.Add(n.Name.Text);
                fullParts.Reverse();
                string fullPath = string.Join(".", fullParts);

                string display = $"namespace {fullPath}";
                foreach (var mod in GetAllSearchModules(context))
                {
                    if (WalkNamespaceNode(mod.GlobalNamespace, fullParts) is { } modNode &&
                        ResolutionContext.HasOwnedSymbolsInSubtree(modNode, mod.ProjectId))
                    {
                        display = mod.ProjectId != context.ProjectId && mod.ModuleName is { Length: > 0 } fullModName
                            ? $"namespace {fullModName}::{fullPath}"
                            : $"namespace {fullPath}";
                        break;
                    }
                }
                return new HoverInfo(TextSpanInfo.FromSpan(idTok.Span, text), display, null, null);
            }
        }

        return null;
    }

    /// <summary> Inspects characters immediately before <paramref name="probeOffset"/> to detect an unattached string, char, int, or float literal. </summary>
    private bool TryLexLiteralKindBefore(int probeOffset, out CompileTimeLiteralKind kind)
    {
        kind = CompileTimeLiteralKind.Int;
        var text = SyntaxTree.SourceText;
        if (probeOffset < 0 || probeOffset >= text.Length)
            return false;

        byte last = text[probeOffset];
        if (last == (byte)'"')
        {
            int backslashes = 0;
            int j = probeOffset - 1;
            while (j >= 0 && text[j] == (byte)'\\')
            {
                backslashes++;
                j--;
            }
            if (backslashes % 2 == 0)
            {
                kind = CompileTimeLiteralKind.Str;
                return true;
            }
            return false;
        }

        if (last == (byte)'\'')
        {
            kind = CompileTimeLiteralKind.Char;
            return true;
        }

        if (last < (byte)'0' || last > (byte)'9')
            return false;

        int i = probeOffset;
        bool hasInternalDot = false;
        while (i > 0)
        {
            byte prev = text[i - 1];
            if ((prev >= (byte)'0' && prev <= (byte)'9') || prev == (byte)'_' || prev is (byte)'x' or (byte)'X' or (byte)'b' or (byte)'B' or (byte)'o' or (byte)'O' ||
                (prev >= (byte)'a' && prev <= (byte)'f') || (prev >= (byte)'A' && prev <= (byte)'F'))
            {
                i--;
            }
            else if (prev == (byte)'.' && i - 2 >= 0 && text[i - 2] >= (byte)'0' && text[i - 2] <= (byte)'9')
            {
                hasInternalDot = true;
                i--;
            }
            else
            {
                break;
            }
        }

        if (i > 0 && IsIdentifierByte(text[i - 1]))
            return false;

        kind = hasInternalDot ? CompileTimeLiteralKind.Float : CompileTimeLiteralKind.Int;
        return true;
    }

    /// <summary>
    /// Determines the receiver <see cref="TypeRef"/> for dot-completion after a literal, preferring compatible contextual types over defaults.
    /// </summary>
    private bool TryResolveLiteralCompletionReceiverType(
        CompileTimeLiteralKind litKind,
        int opOffset,
        IReadOnlyList<SyntaxNode>? ancestors,
        Scope cursorScope,
        out TypeRef receiverType)
    {
        var context = Compilation.Context;

        if (ancestors is not null)
        {
            TypeRef? contextualType = FindContextualExpectedTypeForLiteral(ancestors, opOffset, cursorScope);
            if (contextualType is { } ct && !ct.IsError && !ct.IsUnresolved && !ct.IsInferred && !ct.IsLiteral)
            {
                if (litKind == CompileTimeLiteralKind.Str && ct.SpecialType is ReferenceSemanticType r &&
                    context.DiscoveredIntrinsics.TryGet(KnownIntrinsics.Str, out var strH) &&
                    r.ElementType.Handle is { } rH && context.UnwrapAlias(rH) == strH)
                {
                    receiverType = TypeRef.Resolved(strH);
                    return true;
                }

                if (IsLiteralKindCompatibleForCompletion(litKind, ct))
                {
                    receiverType = ct;
                    return true;
                }
            }
        }

        string defaultIntrinsic = litKind switch
        {
            CompileTimeLiteralKind.Float => KnownIntrinsics.Float64,
            CompileTimeLiteralKind.Str => KnownIntrinsics.Str,
            CompileTimeLiteralKind.Char => KnownIntrinsics.Char,
            CompileTimeLiteralKind.Bool => KnownIntrinsics.Bool,
            _ => KnownIntrinsics.Int32
        };

        if (context.DiscoveredIntrinsics.TryGet(defaultIntrinsic, out var defHandle))
        {
            receiverType = TypeRef.Resolved(defHandle);
            return true;
        }

        receiverType = TypeRef.Unresolved;
        return false;
    }

    /// <summary> Infers an expected target type for a literal from an enclosing variable declaration, assignment, or return statement. </summary>
    private TypeRef? FindContextualExpectedTypeForLiteral(IReadOnlyList<SyntaxNode> ancestors, int opOffset, Scope cursorScope)
    {
        for (int i = ancestors.Count - 1; i >= 0; i--)
        {
            var anc = ancestors[i];
            if (anc is VariableDeclaration vd &&
                vd.Declarator.Initializer is { } init &&
                init.GetSpan() is { } initSpan && opOffset >= initSpan.Start)
            {
                if (FindDeclaredSymbol(vd) is { } declSym && TryGetSymbolValueType(declSym, out var symT) && !symT.IsInferred && !symT.IsLiteral)
                    return symT;
                if (vd.Type is not null && NodeSymbols.TryGetValue(vd.Type, out var typeH))
                    return TypeRef.Resolved(typeH);
            }
            else if (anc is AssignmentExpression assign &&
                assign.RhsExpression.GetSpan() is { } rhsSpan && opOffset >= rhsSpan.Start &&
                ExpressionTypes.TryGetValue(assign.LhsExpression, out var lhsType))
            {
                return lhsType;
            }
            else if (anc is FunctionDeclaration fnDecl && FindDeclaredSymbol(fnDecl) is { } fnSym)
            {
                bool inReturn = ancestors.Skip(i + 1).Any(a => a is ReturnStatement or LocalReturnStatement or TopLevelReturnStatement);
                if (inReturn)
                {
                    return fnSym switch
                    {
                        FunctionSymbol f => f.ReturnType,
                        _ => null
                    };
                }
            }
        }
        return null;
    }

    /// <summary> Checks whether <paramref name="targetType"/> has a matching literal method for <paramref name="litKind"/>. </summary>
    private bool IsLiteralKindCompatibleForCompletion(CompileTimeLiteralKind litKind, TypeRef targetType) =>
        ExpressionResolutionPass.GetMatchingLiteralMethods(Compilation.Context, targetType, litKind).Count > 0;
}
