using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    /// <summary>
    /// Validates trait conformance obligations across all top-level types, nested types, and extensions.
    /// </summary>
    private Dictionary<SymbolHandle, List<TraitConformance>>? directConformancesByOwner;
    private Dictionary<SymbolHandle, List<(SymbolHandle Handle, ExtensionSymbol Symbol)>>? extensionsByTargetCache;
    private HashSet<(SymbolHandle ExtHandle, SymbolHandle TraitHandle)>? extensionConformancePairs;
    private Dictionary<Scope, Dictionary<SymbolPart, List<(SymbolHandle Handle, FunctionSymbol Symbol)>>>? scopeMethodIndexCache;

    private void ValidateTraitImplementations()
    {
        var validatedTypes = new HashSet<SymbolHandle>();
        var byOwner = new Dictionary<SymbolHandle, List<TraitConformance>>();
        var extConfPairs = new HashSet<(SymbolHandle, SymbolHandle)>();
        foreach (var conf in context.Conformances)
        {
            if (conf.IsExtension)
            {
                extConfPairs.Add((conf.OwnerHandle, conf.TraitHandle));
                continue;
            }
            var ownerH = context.UnwrapAlias(conf.OwnerHandle);
            if (!byOwner.TryGetValue(ownerH, out var list))
            {
                list = [];
                byOwner[ownerH] = list;
            }
            list.Add(conf);
        }

        var extByTarget = new Dictionary<SymbolHandle, List<(SymbolHandle, ExtensionSymbol)>>();
        for (int ei = 0; ei < context.ExtensionSymbols.Count; ei++)
        {
            var ext = context.ExtensionSymbols[ei];
            if (ext.TargetTypeHandle is not { } targetH)
                continue;
            if (!extByTarget.TryGetValue(targetH, out var extList))
            {
                extList = [];
                extByTarget[targetH] = extList;
            }
            extList.Add((context.MakeHandle(EishoCodec.TableId.ExtensionDef, ei), ext));
        }

        directConformancesByOwner = byOwner;
        extensionsByTargetCache = extByTarget;
        extensionConformancePairs = extConfPairs;
        scopeMethodIndexCache = [];
        try
        {
            for (int ti = 0; ti < context.TypeSymbols.Count; ti++)
            {
                var type = context.TypeSymbols[ti];
                ValidateTypeTraitImplementations(type, context.MakeHandle(EishoCodec.TableId.TypeDef, ti), validatedTypes);
            }

            ValidateExtensionConformances();
            ValidateExplicitTraitDeclarations();
        }
        finally
        {
            directConformancesByOwner = null;
            extensionsByTargetCache = null;
            extensionConformancePairs = null;
            scopeMethodIndexCache = null;
        }
    }

    private IReadOnlyList<(SymbolHandle Handle, FunctionSymbol Symbol)> GetIndexedMethodsByName(Scope scope, SymbolPart methodName)
    {
        if (scopeMethodIndexCache is null)
        {
            var fallback = new List<(SymbolHandle Handle, FunctionSymbol Symbol)>();
            foreach (var (h, s) in scope.Symbols)
            {
                if (s is FunctionSymbol m && m.Name.MatchesName(methodName))
                    fallback.Add((h, m));
            }
            return fallback;
        }

        if (!scopeMethodIndexCache.TryGetValue(scope, out var index))
        {
            index = [with(SymbolPart.NameOnlyComparer.Instance)];
            foreach (var (h, s) in scope.Symbols)
            {
                if (s is not FunctionSymbol m)
                    continue;
                if (!index.TryGetValue(m.Name, out var list))
                {
                    list = [];
                    index[m.Name] = list;
                }
                list.Add((h, m));
            }
            scopeMethodIndexCache[scope] = index;
        }

        return index.TryGetValue(methodName, out var matches) ? matches : [];
    }

    /// <summary>
    /// Validates that every extension trait conformance satisfies all required methods and properties
    /// of the implemented trait and its transitive base traits.
    /// </summary>
    private void ValidateExtensionConformances()
    {
        foreach (var conf in context.Conformances)
        {
            if (!conf.IsExtension)
                continue;

            var extSym = context.GetSymbol(conf.OwnerHandle) as ExtensionSymbol;
            var targetH = conf.TargetType.Handle ?? context.ResolveTargetHandleForConformance(conf.TargetType);
            if (extSym is null || targetH == default)
                continue;

            var unwrappedTargetH = context.UnwrapAlias(targetH);

            var targetSym = context.GetTypeSymbol(unwrappedTargetH);
            if (targetSym is null)
                continue;

            var typeSpan = extSym.Syntax?.TargetType.GetSpan() ?? extSym.Syntax?.GetSpan() ?? default;
            var typeSource = extSym.Syntax?.GetSource();

            var implemented = new List<(SymbolHandle IfaceHandle, Dictionary<SymbolHandle, TypeRef> TypeArgs)>();
            CollectTraitChain(conf.TraitType, [], [], implemented, conf.TargetType);

            foreach (var (ifaceHandle, typeArgs) in implemented)
            {
                ValidateConformanceMembers(
                    targetSym,
                    unwrappedTargetH,
                    conf.OwnerHandle,
                    conf.TargetType,
                    extSym.Scope,
                    conf,
                    ifaceHandle,
                    typeArgs,
                    extSym.Name.Text,
                    typeSpan,
                    typeSource);
            }
        }
    }

    /// <summary>
    /// Collects direct and transitive trait obligations for <paramref name="typeSymbol"/> and validates each member.
    /// </summary>
    private void ValidateTypeTraitImplementations(Symbol typeSymbol, SymbolHandle typeHandle, HashSet<SymbolHandle> validatedTypes)
    {
        typeHandle = context.UnwrapAlias(typeHandle);
        if (!validatedTypes.Add(typeHandle))
            return;

        if (typeSymbol.Name.IsWildcard)
            return;

        TypeKind typeKind = typeSymbol switch
        {
            TypeSymbol ts => ts.TypeKind,
            _ => TypeKind.Struct
        };

        if (typeKind == TypeKind.Trait)
            return;

        var rootSelf = typeSymbol switch
        {
            TypeSymbol ts => BuildSelfTypeRef(typeHandle, ts.Name.Text, ts.GenericParameters),
            _ => TypeRef.Resolved(typeHandle)
        };

        IReadOnlyList<TraitConformance> directConformances = directConformancesByOwner is not null &&
            directConformancesByOwner.TryGetValue(typeHandle, out var indexedConfs)
            ? indexedConfs
            : context.Conformances.Where(c => !c.IsExtension && context.UnwrapAlias(c.OwnerHandle) == typeHandle).ToList();

        var obligations = new List<(SymbolHandle IfaceHandle, Dictionary<SymbolHandle, TypeRef> TypeArgs, TraitConformance? DirectConformance)>();
        var seenObligations = new Dictionary<SymbolHandle, List<Dictionary<SymbolHandle, TypeRef>>>();

        void AddObligation(SymbolHandle ih, Dictionary<SymbolHandle, TypeRef> args, TraitConformance? directConf)
        {
            if (!seenObligations.TryGetValue(ih, out var argList))
            {
                argList = [];
                seenObligations[ih] = argList;
            }
            else
            {
                for (int i = 0; i < argList.Count; i++)
                {
                    if (TypeArgMapsEqual(argList[i], args))
                        return;
                }
            }
            argList.Add(args);
            obligations.Add((ih, args, directConf));
        }

        foreach (var conf in directConformances)
        {
            var chain = new List<(SymbolHandle IfaceHandle, Dictionary<SymbolHandle, TypeRef> TypeArgs)>();
            CollectTraitChain(conf.TraitType, [], [], chain, rootSelf);
            for (int i = 0; i < chain.Count; i++)
                AddObligation(chain[i].IfaceHandle, chain[i].TypeArgs, i == 0 ? conf : null);
        }

        // Also cover any transitive traits from base traits when no conformance was registered.
        if (directConformances.Count == 0)
        {
            foreach (var (ih, args) in GetImplementedTraits(typeSymbol, rootSelf))
                AddObligation(ih, args, null);
        }

        if (obligations.Count == 0)
            return;

        var typeSpan = (typeSymbol as TypeSymbol)?.Syntax?.Name.GetSpan() ?? default;
        var typeSource = (typeSymbol as TypeSymbol)?.Syntax?.GetSource();

        foreach (var (ifaceHandle, typeArgs, directConf) in obligations)
        {
            var matchingConf = directConf ?? directConformances.FirstOrDefault(c => c.TraitHandle == ifaceHandle);

            ValidateConformanceMembers(
                typeSymbol,
                typeHandle,
                typeHandle,
                rootSelf,
                extensionScope: null,
                matchingConf,
                ifaceHandle,
                typeArgs,
                typeSymbol.Name.ToString(),
                typeSpan,
                typeSource);
        }
    }

    /// <summary>Compares two generic type-argument substitution maps for key/value equality.</summary>
    private static bool TypeArgMapsEqual(Dictionary<SymbolHandle, TypeRef> a, Dictionary<SymbolHandle, TypeRef> b)
    {
        if (a.Count != b.Count)
            return false;

        foreach (var (k, v) in a)
        {
            if (!b.TryGetValue(k, out var bv) || !v.Equals(bv))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Validates all required methods and properties of <paramref name="ifaceHandle"/> against a conforming type or extension,
    /// populating conformance method mappings, registering static constructors, and reporting missing or incompatible members.
    /// </summary>
    private void ValidateConformanceMembers(
        Symbol typeSymbol,
        SymbolHandle typeHandle,
        SymbolHandle ownerHandle,
        TypeRef ownerSelfType,
        Scope? extensionScope,
        TraitConformance? conformance,
        SymbolHandle ifaceHandle,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        string ownerName,
        TextSpan typeSpan,
        SourceText? typeSource)
    {
        var ifaceSym = context.GetTypeSymbol(ifaceHandle);
        if (ifaceSym is null)
            return;

        var ifaceScope = GetOwnedScope(ifaceHandle, ifaceSym);

        // 0. Validate Associated Types (must run before Methods/Properties so projections normalize against AssociatedTypeMap)
        foreach (var (ifacePropHandle, sym) in ifaceScope.Symbols)
        {
            if (sym is not AliasSymbol ifaceAlias)
                continue;

            if (TryFindImplementingAssociatedType(typeSymbol, typeHandle, ownerHandle, ownerSelfType, extensionScope, ifaceHandle, ifaceSym, ifaceAlias, typeArgs, typeSpan, typeSource, ownerName, out var implAliasHandle, out var implAlias))
            {
                if (conformance is not null && implAlias is not null)
                    conformance.AssociatedTypeMap[ifacePropHandle] = implAliasHandle;
                continue;
            }

            if (ifaceAlias.IsAbstractAssociatedType)
            {
                var ifaceMemberSpan = ifaceAlias.Syntax?.Name.GetSpan() ?? ifaceAlias.Syntax?.GetSpan() ?? default;
                var ifaceMemberSource = ifaceAlias.Syntax?.GetSource();
                context.Diagnostics.ReportUnimplementedTraitMember(
                    typeSpan,
                    ownerName,
                    ifaceSym.Name.ToString(),
                    $"alias {ifaceAlias.Name.Text}",
                    typeSource,
                    ifaceMemberSpan,
                    ifaceMemberSource);
            }
            else if (conformance is not null)
            {
                conformance.AssociatedTypeMap[ifacePropHandle] = ifacePropHandle;
            }
        }

        // 1. Validate Methods
        foreach (var (ifacePropHandle, sym) in ifaceScope.Symbols)
        {
            if (sym is FunctionSymbol ifaceMethod)
            {
                bool hasDefault = ifaceMethod.Flags.HasFlag(FunctionFlags.Intrinsic) ||
                                  (ifaceMethod.Syntax?.Body is not null && ifaceMethod.Syntax.Body is not FunctionEmptyBody);

                if (IsTraitMethodImplemented(typeSymbol, typeHandle, ownerHandle, ownerSelfType, extensionScope, ifaceHandle, ifaceSym, ifaceMethod, typeArgs, conformance?.InheritedFromTypeHandle, out var implMethodHandle, out var implementingMethod, out var selfReturnNeedsOverride))
                {
                    if (implementingMethod is not null)
                    {
                        if (conformance is not null)
                            conformance.MethodMap[ifacePropHandle] = implMethodHandle;

                        if (HasOperatorOnTrait(ifaceHandle, OperatorKind.Constructor) ||
                            HasOperatorOnTrait(ifaceHandle, OperatorKind.ManagedConstructor))
                        {
                            context.RegisterConstructorMethod(implMethodHandle);
                        }

                        if (conformance is null || !conformance.IsExtension)
                        {
                            if (HasOperatorOnTrait(ifaceHandle, OperatorKind.StaticConstructor) ||
                                HasOperatorOnTrait(ifaceHandle, OperatorKind.ManagedStaticConstructor))
                            {
                                var mHandle = implMethodHandle;
                                if (context.StaticConstructors.Any(existing => context.GetFunctionSymbol(existing)?.Parent == ownerHandle))
                                {
                                    var span = implementingMethod.Syntax?.Signature.Identifier.GetSpan() ?? default;
                                    context.Diagnostics.ReportDuplicateStaticConstructor(span, ownerName, implementingMethod.Syntax?.GetSource());
                                }
                                else
                                {
                                    context.StaticConstructors.Add(mHandle);
                                }
                            }
                        }
                    }
                    continue;
                }

                if (selfReturnNeedsOverride is not null)
                {
                    var baseOwnerName = selfReturnNeedsOverride.Parent is { } bh ? context.GetSymbol(bh)?.Name.Text ?? "base" : "base";
                    var baseRetDisplay = selfReturnNeedsOverride.ReturnType.ToDisplayString(context);
                    var baseMethodSpan = selfReturnNeedsOverride.Syntax?.Signature.Identifier.GetSpan() ?? selfReturnNeedsOverride.Syntax?.GetSpan();
                    var baseMethodSource = selfReturnNeedsOverride.Syntax?.GetSource();

                    context.Diagnostics.ReportDerivedSelfMethodNeedsOverride(
                        typeSpan,
                        ownerName,
                        baseOwnerName,
                        ifaceMethod.Name.ToString(),
                        baseRetDisplay,
                        conformance?.TraitType.ToDisplayString(context) ?? ifaceSym.Name.ToString(),
                        typeSource,
                        baseMethodSpan,
                        baseMethodSource);
                    continue;
                }

                if (hasDefault)
                {
                    if (conformance is not null)
                        conformance.MethodMap[ifacePropHandle] = ifacePropHandle;
                    continue;
                }

                // Compiler-synthesized fieldwise defaults for Copy<Self> and Move<Self>
                bool isTransferIntrinsic =
                    (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Copy, out var copyIntrH) && context.UnwrapAlias(ifaceHandle) == copyIntrH) ||
                    (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Move, out var moveIntrH) && context.UnwrapAlias(ifaceHandle) == moveIntrH);
                if (isTransferIntrinsic && extensionScope is null)
                {
                    if (conformance is not null)
                    {
                        conformance.MethodMap[ifacePropHandle] = ifacePropHandle;
                        conformance.IsCompilerSynthesized = true;
                    }
                    continue;
                }

                var ifaceMemberSpan = ifaceMethod.Syntax?.Signature.Identifier.GetSpan() ??
                                      ifaceMethod.Syntax?.GetSpan() ?? default;
                var ifaceMemberSource = ifaceMethod.Syntax?.GetSource();

                context.Diagnostics.ReportUnimplementedTraitMember(
                    typeSpan,
                    ownerName,
                    ifaceSym.Name.ToString(),
                    ifaceMethod.Name.ToString(),
                    typeSource,
                    ifaceMemberSpan,
                    ifaceMemberSource);
            }
            else if (sym is PropertySymbol ifaceProp)
            {
                // 2. Validate Properties
                bool requiresGetter = false;
                bool requiresSetter = false;

                if (ifaceProp.Syntax is { } propSyntax)
                {
                    foreach (var acc in propSyntax.Body.Accessors)
                    {
                        if (acc.Kind == PropertyAccessorKind.Get)
                        {
                            if (acc.Body is FunctionEmptyBody)
                                requiresGetter = true;
                        }
                        else if (acc.Kind == PropertyAccessorKind.Set)
                        {
                            if (acc.Body is FunctionEmptyBody)
                                requiresSetter = true;
                        }
                    }
                }

                // If neither getter nor setter is abstract (all have default implementations), skip
                if (!requiresGetter && !requiresSetter)
                    continue;

                var (isImplemented, detail) = CheckTraitPropertyImplemented(typeSymbol, typeHandle, ownerHandle, ownerSelfType, extensionScope, ifaceHandle, ifaceSym, ifaceProp, typeArgs, requiresGetter, requiresSetter, out var matchedPropHandle, out var matchedProp);
                if (!isImplemented)
                {
                    var ifaceMemberSpan = ifaceProp.Syntax?.Identifier.GetSpan() ??
                                          ifaceProp.Syntax?.GetSpan() ?? default;
                    var ifaceMemberSource = ifaceProp.Syntax?.GetSource();

                    context.Diagnostics.ReportUnimplementedTraitMember(
                        typeSpan,
                        ownerName,
                        ifaceSym.Name.ToString(),
                        ifaceProp.Name.ToString(),
                        typeSource,
                        ifaceMemberSpan,
                        ifaceMemberSource,
                        detail);
                }
                else if (conformance is not null && matchedProp is not null)
                {
                    conformance.MethodMap[ifacePropHandle] = matchedPropHandle;
                }
            }
        }
    }

    /// <summary>
    /// Collects candidate member scopes (extension scope, type scope, matching non-conflicting extensions,
    /// and inheritable non-trait base scopes) to search for trait implementations.
    /// </summary>
    private List<Scope> BuildCandidateImplementationScopes(Symbol typeSymbol, SymbolHandle typeHandle, SymbolHandle ownerHandle, Scope? extensionScope, SymbolHandle ifaceHandle)
    {
        var candidateScopes = new List<Scope>();
        if (extensionScope is not null)
            candidateScopes.Add(extensionScope);

        var typeH = typeHandle;
        candidateScopes.Add(GetOwnedScope(typeHandle, typeSymbol));

        if (extensionsByTargetCache is not null && extensionsByTargetCache.TryGetValue(typeH, out var targetExts))
        {
            for (int ei = 0; ei < targetExts.Count; ei++)
            {
                var (extH, ext) = targetExts[ei];
                if (extH == ownerHandle)
                    continue;

                // Do not pull methods from extensions that declare their own separate conformance to this trait.
                if (extensionConformancePairs is null || !extensionConformancePairs.Contains((extH, ifaceHandle)))
                    candidateScopes.Add(ext.Scope);
            }
        }

        IReadOnlyList<SymbolHandle> bases = typeSymbol switch
        {
            TypeSymbol ts => ts.LinearizedBases,
            _ => []
        };

        if (!context.IsNonInheritTrait(ifaceHandle))
        {
            foreach (var bh in bases.Skip(1))
            {
                var baseSym = context.GetTypeSymbol(bh);
                if (baseSym is not null && baseSym.TypeKind != TypeKind.Trait)
                    candidateScopes.Add(GetOwnedScope(bh, baseSym));
            }
        }

        return candidateScopes;
    }

    /// <summary>
    /// Searches candidate scopes for a method implementing <paramref name="ifaceMethod"/> under <paramref name="typeArgs"/>,
    /// handling variadic generics, receiver ABI equivalence, explicit trait scoping, and derived-self compatibility.
    /// </summary>
    private bool IsTraitMethodImplemented(
        Symbol typeSymbol,
        SymbolHandle typeHandle,
        SymbolHandle ownerHandle,
        TypeRef ownerSelfType,
        Scope? extensionScope,
        SymbolHandle ifaceHandle,
        TypeSymbol ifaceSym,
        FunctionSymbol ifaceMethod,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        SymbolHandle? derivedOriginHandle,
        out SymbolHandle implementingMethodHandle,
        out FunctionSymbol? implementingMethod,
        out FunctionSymbol? selfReturnNeedsOverride)
    {
        implementingMethodHandle = default;
        implementingMethod = null;
        selfReturnNeedsOverride = null;
        var candidateScopes = BuildCandidateImplementationScopes(typeSymbol, typeHandle, ownerHandle, extensionScope, ifaceHandle);

        bool isStatic = ifaceMethod.Flags.HasFlag(FunctionFlags.Static);
        var expectedReturn = ifaceMethod.ReturnType.Substitute(typeArgs, ownerSelfType, context);

        var expectedParamTypes = new List<TypeRef>();
        foreach (var ph in ifaceMethod.Parameters)
        {
            if (context.GetParameterSymbol(ph) is { } paramSym)
            {
                var subst = paramSym.Type.Substitute(typeArgs, ownerSelfType, context);
                bool isVariadicParam = paramSym.Syntax?.Declarator.Type is ModifiedType m && m.Modifier is VariadicTypeModifier;
                bool isVariadicGeneric = ifaceSym.GenericParameters.Count > 0 &&
                    (context.GetSymbol(ifaceSym.GenericParameters[^1]) as GenericParameterSymbol)?.IsVariadic == true &&
                    (paramSym.Type.Handle == ifaceSym.GenericParameters[^1] ||
                     (paramSym.Syntax?.Declarator.Type is SimpleType st &&
                      context.GetSymbol(ifaceSym.GenericParameters[^1]) is GenericParameterSymbol gpSym &&
                      st.Name.Value == gpSym.Name.Text));

                if ((isVariadicParam || isVariadicGeneric) && subst.SpecialType is TupleSemanticType tup)
                {
                    foreach (var elem in tup.Elements)
                    {
                        expectedParamTypes.Add(elem.Type);
                    }
                }
                else
                {
                    expectedParamTypes.Add(subst);
                }
            }
            else
            {
                expectedParamTypes.Add(TypeRef.Unresolved);
            }
        }

        foreach (var scope in candidateScopes)
        {
            foreach (var (methodHandle, method) in GetIndexedMethodsByName(scope, ifaceMethod.Name))
            {
                // Match static-ness
                if (method.Flags.HasFlag(FunctionFlags.Static) != isStatic)
                    continue;

                // Match explicit trait qualifier when trait-scoped
                if (method.Flags.HasFlag(FunctionFlags.TraitScoped))
                {
                    if (method.ExplicitTraitName is not { } ein || !ein.Last.MatchesName(ifaceSym.Name))
                        continue;
                }

                // Check receiver parameter compatibility
                bool ifaceHasReceiver = ifaceMethod.Parameters.Count > 0 &&
                                        context.GetParameterSymbol(ifaceMethod.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;
                bool methodHasReceiver = method.Parameters.Count > 0 &&
                                         context.GetParameterSymbol(method.Parameters[0])?.Syntax?.Declarator.IsReceiver == true;

                if (ifaceHasReceiver != methodHasReceiver)
                    continue;

                if (ifaceHasReceiver)
                {
                    var ifaceReceiverKind = context.GetParameterSymbol(ifaceMethod.Parameters[0])?.Syntax?.Declarator.ReceiverKind;
                    var methodReceiverKind = context.GetParameterSymbol(method.Parameters[0])?.Syntax?.Declarator.ReceiverKind;
                    if (NormalizeReceiverAbiKind(ifaceReceiverKind) != NormalizeReceiverAbiKind(methodReceiverKind))
                        continue;
                }

                // Check parameter count and generic arity
                if (method.Parameters.Count != expectedParamTypes.Count)
                    continue;

                if (method.GenericParameters.Count != ifaceMethod.GenericParameters.Count)
                    continue;

                Dictionary<SymbolHandle, TypeRef>? methodGenericSubst = null;
                if (ifaceMethod.GenericParameters.Count > 0)
                {
                    methodGenericSubst = new Dictionary<SymbolHandle, TypeRef>(ifaceMethod.GenericParameters.Count);
                    bool kindMatches = true;
                    for (int g = 0; g < ifaceMethod.GenericParameters.Count; g++)
                    {
                        var ifaceGp = context.GetGenericParameterSymbol(ifaceMethod.GenericParameters[g]);
                        var methodGp = context.GetGenericParameterSymbol(method.GenericParameters[g]);
                        if (ifaceGp?.ParameterKind != methodGp?.ParameterKind)
                        {
                            kindMatches = false;
                            break;
                        }
                        methodGenericSubst[method.GenericParameters[g]] = ifaceGp?.ParameterKind == GenericParameterKind.Lifetime
                            ? TypeRef.Lifetime(LifetimeRef.Param(ifaceMethod.GenericParameters[g]))
                            : TypeRef.Resolved(ifaceMethod.GenericParameters[g]);
                    }
                    if (!kindMatches || !AreLifetimeBoundsNoStricter(ifaceMethod.GenericParameters, method.GenericParameters, methodGenericSubst, out _))
                        continue;
                }

                // Must have a body or be intrinsic/extern
                if (method.Syntax?.Body is FunctionEmptyBody &&
                    !method.Flags.HasFlag(FunctionFlags.Intrinsic) &&
                    !method.Flags.HasFlag(FunctionFlags.Extern))
                    continue;

                bool isDeclaredDirectlyOnOwner = method.Parent is { } mp && context.UnwrapAlias(mp) == context.UnwrapAlias(ownerHandle);

                // Check parameter types (skipping receiver parameter if present)
                int startIdx = ifaceHasReceiver ? 1 : 0;
                // Check receiver lifetime compatibility (trait receiver has trait Self, so compare lifetimes rather than ElementType)
                if (ifaceHasReceiver && methodHasReceiver &&
                    context.GetParameterSymbol(ifaceMethod.Parameters[0]) is { } ifaceRecvP &&
                    context.GetParameterSymbol(method.Parameters[0]) is { } implRecvP)
                {
                    var effImplRecv = methodGenericSubst is not null ? implRecvP.Type.Substitute(methodGenericSubst) : implRecvP.Type;
                    var effIfaceRecv = ifaceRecvP.Type.Substitute(typeArgs);
                    if (!AreReceiverLifetimesCompatible(effImplRecv, effIfaceRecv, context))
                        continue;
                }

                bool paramsMatch = true;
                for (int i = startIdx; i < expectedParamTypes.Count; i++)
                {
                    var actualParamType = context.GetParameterSymbol(method.Parameters[i])?.Type ?? TypeRef.Unresolved;
                    if (methodGenericSubst is not null)
                        actualParamType = actualParamType.Substitute(methodGenericSubst);
                    bool equiv = IsTypeEquivalent(actualParamType, expectedParamTypes[i]) && actualParamType.IsAssignableFrom(expectedParamTypes[i], context);
                    if (!equiv &&
                        !(isDeclaredDirectlyOnOwner &&
                          method.Flags.HasFlag(FunctionFlags.Override) &&
                          (actualParamType.SpecialType is ReferenceSemanticType or PointerSemanticType) &&
                          actualParamType.IsAssignableFrom(expectedParamTypes[i], context)))
                    {
                        paramsMatch = false;
                        break;
                    }
                }

                // Check return type
                var actualReturnType = methodGenericSubst is not null ? method.ReturnType.Substitute(methodGenericSubst) : method.ReturnType;
                bool returnMatch = IsTypeEquivalent(actualReturnType, expectedReturn) && expectedReturn.IsAssignableFrom(actualReturnType, context);

                if (paramsMatch && returnMatch)
                {
                    implementingMethodHandle = methodHandle;
                    implementingMethod = method;
                    return true;
                }

                if (!isDeclaredDirectlyOnOwner && derivedOriginHandle is { } originH)
                {
                    var derivedMatch = CheckDerivedInheritedMethodCompatibility(
                        typeSymbol,
                        ownerHandle,
                        method,
                        expectedParamTypes,
                        expectedReturn,
                        methodGenericSubst,
                        startIdx,
                        originH);

                    if (derivedMatch == DerivedMethodMatchResult.Compatible)
                    {
                        implementingMethodHandle = methodHandle;
                        implementingMethod = method;
                        return true;
                    }

                    if (derivedMatch == DerivedMethodMatchResult.NeedsOverrideForSelfReturn)
                        selfReturnNeedsOverride ??= method;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Searches candidate scopes for a property matching <paramref name="ifaceProp"/> and verifies required getter/setter accessors.
    /// </summary>
    private (bool IsImplemented, string? Detail) CheckTraitPropertyImplemented(
        Symbol typeSymbol,
        SymbolHandle typeHandle,
        SymbolHandle ownerHandle,
        TypeRef ownerSelfType,
        Scope? extensionScope,
        SymbolHandle ifaceHandle,
        TypeSymbol ifaceSym,
        PropertySymbol ifaceProp,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        bool requiresGetter,
        bool requiresSetter,
        out SymbolHandle matchedPropHandle,
        out PropertySymbol? matchedProp)
    {
        var candidateScopes = BuildCandidateImplementationScopes(typeSymbol, typeHandle, ownerHandle, extensionScope, ifaceHandle);

        var expectedType = ifaceProp.Type.Substitute(typeArgs, ownerSelfType, context);
        matchedPropHandle = default;
        matchedProp = null;

        foreach (var scope in candidateScopes)
        {
            foreach (var (propH, s) in scope.Symbols)
            {
                if (s is not PropertySymbol prop)
                    continue;

                bool nameMatches = false;
                if (prop.Flags.HasFlag(FunctionFlags.TraitScoped))
                {
                    if (prop.ExplicitTraitName is { } ein &&
                        ein.Last.MatchesName(ifaceSym.Name) &&
                        prop.Name.MatchesName(ifaceProp.Name))
                    {
                        nameMatches = true;
                    }
                }
                else
                {
                    if (prop.Name.MatchesName(ifaceProp.Name))
                    {
                        nameMatches = true;
                    }
                }

                if (!nameMatches)
                    continue;

                if (!IsTypeEquivalent(prop.Type, expectedType))
                    continue;

                if (requiresGetter && !expectedType.IsAssignableFrom(prop.Type, context))
                    continue;
                if (requiresSetter && !prop.Type.IsAssignableFrom(expectedType, context))
                    continue;

                matchedPropHandle = propH;
                matchedProp = prop;
                break;
            }

            if (matchedProp is not null)
                break;
        }

        if (matchedProp is null)
            return (false, null);

        // Check required accessors
        bool hasGetter = false;
        bool hasSetter = false;

        if (matchedProp.Syntax is { } syntax)
        {
            foreach (var acc in syntax.Body.Accessors)
            {
                if (acc.Kind == PropertyAccessorKind.Get)
                    hasGetter = true;
                else if (acc.Kind == PropertyAccessorKind.Set)
                    hasSetter = true;
            }
        }

        if (requiresGetter && !hasGetter)
            return (false, "missing getter accessor");

        if (requiresSetter && !hasSetter)
            return (false, "missing setter accessor");

        if (requiresGetter && hasGetter &&
            ifaceProp.GetterReceiver is { } igH && context.GetParameterSymbol(igH) is { } igRecv &&
            matchedProp.GetterReceiver is { } mgH && context.GetParameterSymbol(mgH) is { } mgRecv &&
            NormalizeReceiverAbiKind(igRecv.ReceiverKind) != NormalizeReceiverAbiKind(mgRecv.ReceiverKind))
        {
            return (false, "getter receiver mode mismatch");
        }

        if (requiresSetter && hasSetter &&
            ifaceProp.SetterReceiver is { } isH && context.GetParameterSymbol(isH) is { } isRecv &&
            matchedProp.SetterReceiver is { } msH && context.GetParameterSymbol(msH) is { } msRecv &&
            NormalizeReceiverAbiKind(isRecv.ReceiverKind) != NormalizeReceiverAbiKind(msRecv.ReceiverKind))
        {
            return (false, "setter receiver mode mismatch");
        }

        return (true, null);
    }

    /// <summary>
    /// Collects all traits implemented directly or transitively by <paramref name="typeSymbol"/> along with their type arguments.
    /// </summary>
    private List<(SymbolHandle IfaceHandle, Dictionary<SymbolHandle, TypeRef> TypeArgs)> GetImplementedTraits(Symbol typeSymbol, TypeRef? rootSelfTarget = null)
    {
        var result = new List<(SymbolHandle, Dictionary<SymbolHandle, TypeRef>)>();
        var visited = new HashSet<SymbolHandle>();

        IReadOnlyList<TypeRef> rootBases = typeSymbol switch
        {
            TypeSymbol ts => ts.BaseTypes,
            _ => []
        };

        foreach (var rb in rootBases)
            CollectTraitChain(rb, [], visited, result, rootSelfTarget);

        return result;
    }

    /// <summary>
    /// Recursively walks an trait or base-type inheritance chain, propagating generic arguments
    /// and collecting implemented trait obligations while respecting non-inherit traits.
    /// </summary>
    private void CollectTraitChain(
        TypeRef typeRef,
        Dictionary<SymbolHandle, TypeRef> parentTypeArgs,
        HashSet<SymbolHandle> visited,
        List<(SymbolHandle IfaceHandle, Dictionary<SymbolHandle, TypeRef> TypeArgs)> result,
        TypeRef? rootSelfTarget = null,
        bool inheritedFromNonTrait = false)
    {
        if (typeRef.Handle is not { } h)
            return;

        var unwrappedH = context.UnwrapAlias(h);
        var sym = context.GetTypeSymbol(unwrappedH);
        if (sym is null || !visited.Add(unwrappedH))
            return;

        TypeKind? ifaceKind = sym switch
        {
            TypeSymbol ts => ts.TypeKind,
            _ => null
        };

        if (ifaceKind == TypeKind.Trait && inheritedFromNonTrait && context.IsNonInheritTrait(unwrappedH))
            return;

        bool traitIsManaged = sym switch
        {
            TypeSymbol tsTrait => tsTrait.Flags.HasFlag(TypeFlags.Managed),
            _ => false
        };
        if (ifaceKind == TypeKind.Trait &&
            inheritedFromNonTrait &&
            rootSelfTarget?.Handle is { } rootOwnerH &&
            DeclarationResolutionPass.IsManagedHandle(context, rootOwnerH) &&
            !traitIsManaged)
        {
            return;
        }

        IReadOnlyList<SymbolHandle> genericParams = sym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };

        var currentTypeArgs = new Dictionary<SymbolHandle, TypeRef>(parentTypeArgs);
        if (typeRef.SpecialType is GenericSemanticType gen)
        {
            bool hasVariadic = genericParams.Count > 0 &&
                (context.GetSymbol(genericParams[^1]) as GenericParameterSymbol)?.IsVariadic == true;

            if (genericParams.Count == gen.TypeArguments.Count)
            {
                for (int i = 0; i < genericParams.Count; i++)
                {
                    var subArg = gen.TypeArguments[i].Substitute(parentTypeArgs, rootSelfTarget, context);
                    if (rootSelfTarget is { } rst &&
                        context.GetGenericParameterSymbol(genericParams[i]) is { DefaultType: { } dt } &&
                        dt.ContainsSelf() &&
                        subArg.Handle is { } argH &&
                        context.GetSymbol(context.UnwrapAlias(argH)) is TypeSymbol { TypeKind: TypeKind.Trait })
                    {
                        subArg = dt.SubstituteSelf(rst, context);
                    }
                    currentTypeArgs[genericParams[i]] = subArg;
                }
            }
            else if (hasVariadic && gen.TypeArguments.Count >= genericParams.Count - 1)
            {
                int fixedCount = genericParams.Count - 1;
                for (int i = 0; i < fixedCount; i++)
                    currentTypeArgs[genericParams[i]] = gen.TypeArguments[i].Substitute(parentTypeArgs, rootSelfTarget, context);
                var variadicArgs = gen.TypeArguments.Skip(fixedCount).Select(a => a.Substitute(parentTypeArgs, rootSelfTarget, context)).ToList();
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH);
                currentTypeArgs[genericParams[^1]] = TypeRef.Tuple(variadicArgs.Select(a => new TupleElement(a, null)).ToList(), tupH != default ? tupH : null);
            }
        }

        if (ifaceKind == TypeKind.Trait)
            result.Add((unwrappedH, currentTypeArgs));

        IReadOnlyList<TypeRef> baseTypes = sym switch
        {
            TypeSymbol ts => ts.BaseTypes,
            _ => []
        };

        bool nextInherited = inheritedFromNonTrait || (ifaceKind != TypeKind.Trait);
        foreach (var bt in baseTypes)
            CollectTraitChain(bt, currentTypeArgs, visited, result, rootSelfTarget, nextInherited);
    }

    /// <summary>
    /// Verifies that lifetime parameters on an implementing or overriding method do not impose stricter outlives
    /// bounds than the corresponding trait or base method signature.
    /// </summary>
    private bool AreLifetimeBoundsNoStricter(
        IReadOnlyList<SymbolHandle> contractGps,
        IReadOnlyList<SymbolHandle> implGps,
        Dictionary<SymbolHandle, TypeRef> implToContractSubst,
        out string? reason)
    {
        for (int g = 0; g < contractGps.Count && g < implGps.Count; g++)
        {
            var contractGp = context.GetGenericParameterSymbol(contractGps[g]);
            var implGp = context.GetGenericParameterSymbol(implGps[g]);
            if (contractGp?.ParameterKind != GenericParameterKind.Lifetime || implGp is null)
                continue;

            foreach (var implBound in implGp.OutlivesLifetimes)
            {
                var effImplBound = SubstituteLifetime(implBound, implToContractSubst);
                bool covered = contractGp.OutlivesLifetimes.Any(cb =>
                    cb == effImplBound || (effImplBound.IsStatic && cb.IsStatic));
                if (!covered)
                {
                    reason = $"lifetime parameter '{implGp.Name.Text}' imposes stricter bound than base method";
                    return false;
                }
            }
        }
        reason = null;
        return true;
    }

    /// <summary>Substitutes a single <see cref="LifetimeRef"/> parameter handle using <paramref name="subst"/>.</summary>
    private static LifetimeRef SubstituteLifetime(LifetimeRef lt, IReadOnlyDictionary<SymbolHandle, TypeRef> subst) =>
        lt.Kind == LifetimeKind.Param &&
        subst.TryGetValue(lt.ParameterHandle, out var mapped) &&
        mapped.SpecialType is LifetimeSemanticType mlt
            ? mlt.Lifetime
            : lt;

    /// <summary>Verifies that an implementing method's receiver lifetime is at least as permissive as the trait method's receiver.</summary>
    private static bool AreReceiverLifetimesCompatible(TypeRef implRecv, TypeRef ifaceRecv, ResolutionContext context)
    {
        LifetimeRef? implLt = implRecv.SpecialType switch
        {
            ReferenceSemanticType r => r.Lifetime,
            AliasSemanticType { IsUnsafe: false } a => a.Lifetime,
            _ => null
        };
        LifetimeRef? ifaceLt = ifaceRecv.SpecialType switch
        {
            ReferenceSemanticType r => r.Lifetime,
            AliasSemanticType { IsUnsafe: false } a => a.Lifetime,
            _ => null
        };
        if (implLt is null || ifaceLt is null)
            return true;
        if (implLt.Value.Kind is LifetimeKind.None or LifetimeKind.Inferred or LifetimeKind.Elided)
            return true;
        return context.LifetimeOutlives(ifaceLt.Value, implLt.Value);
    }

    /// <summary>Checks structural equality of two <see cref="TypeRef"/> values after unwrapping type aliases.</summary>
    private bool IsTypeEquivalent(TypeRef a, TypeRef b)
    {
        var unwrapA = context.UnwrapAlias(a);
        var unwrapB = context.UnwrapAlias(b);
        if (unwrapA.Equals(unwrapB))
            return true;

        // Safe alias parameters (`&T` / `mut &T`) share the exact ABI of reference parameters (`T&` / `T mut&`).
        if (unwrapA.SpecialType is AliasSemanticType { IsUnsafe: false } alA &&
            unwrapB.SpecialType is ReferenceSemanticType refB)
        {
            return alA.IsMutable == refB.IsMutable &&
                   alA.Lifetime.Equals(refB.Lifetime) &&
                   IsTypeEquivalent(alA.TargetType, refB.ElementType);
        }

        if (unwrapA.SpecialType is ReferenceSemanticType refA &&
            unwrapB.SpecialType is AliasSemanticType { IsUnsafe: false } alB)
        {
            return refA.IsMutable == alB.IsMutable &&
                   refA.Lifetime.Equals(alB.Lifetime) &&
                   IsTypeEquivalent(refA.ElementType, alB.TargetType);
        }

        return false;
    }

    /// <summary>
    /// Normalizes <see cref="ReceiverKind.Alias"/> and <see cref="ReceiverKind.MutAlias"/> to their reference equivalents
    /// for receiver ABI comparison.
    /// </summary>
    private static ReceiverKind? NormalizeReceiverAbiKind(ReceiverKind? kind) => kind switch
    {
        ReceiverKind.Alias => ReceiverKind.Reference,
        ReceiverKind.MutAlias => ReceiverKind.MutReference,
        _ => kind
    };

    /// <summary>
    /// Validates that every explicit trait method or property (<c>Trait.Member</c>) belongs to a type
    /// or extension that actually implements the referenced trait.
    /// </summary>
    private void ValidateExplicitTraitDeclarations()
    {
        var implementedByOwnerCache = new Dictionary<SymbolHandle, HashSet<SymbolHandle>>();

        foreach (var method in context.FunctionSymbols)
        {
            if (!method.IsMethod || method.ExplicitTraitName is not { } ein || method.Name.IsWildcard || method.EnclosingScope.IsSink)
                continue;

            var span = method.Syntax?.Signature.Identifier.GetSpan() ?? method.Syntax?.GetSpan() ?? default;
            ValidateExplicitTraitMemberOwner(
                method.Parent,
                ein,
                method.Name.Text,
                "method",
                span,
                method.Syntax?.GetSource(),
                implementedByOwnerCache);
        }

        foreach (var prop in context.PropertySymbols)
        {
            if (prop.ExplicitTraitName is not { } ein || prop.Name.IsWildcard || prop.EnclosingScope.IsSink)
                continue;

            var span = prop.Syntax?.Identifier.GetSpan() ?? prop.Syntax?.GetSpan() ?? default;
            ValidateExplicitTraitMemberOwner(
                prop.Parent,
                ein,
                prop.Name.Text,
                "property",
                span,
                prop.Syntax?.GetSource(),
                implementedByOwnerCache);
        }
    }

    private void ValidateExplicitTraitMemberOwner(
        SymbolHandle? parentHandle,
        SymbolName explicitIfaceName,
        string memberName,
        string memberKind,
        TextSpan span,
        SourceText? source,
        Dictionary<SymbolHandle, HashSet<SymbolHandle>> implementedByOwnerCache)
    {
        if (parentHandle is not { } rawParentH)
            return;

        var parentSym = context.GetSymbol(rawParentH);
        if (parentSym is null)
            return;

        var implemented = GetAvailableTraitsForExplicitMember(rawParentH, parentSym, implementedByOwnerCache);
        foreach (var ifaceH in implemented)
        {
            if (ExplicitTraitNameMatches(explicitIfaceName, ifaceH))
                return;
        }

        string ownerDisplayName = parentSym is ExtensionSymbol extSym && !extSym.TargetTypeRef.IsUnresolved
            ? extSym.TargetTypeRef.ToDisplayString(context)
            : parentSym.Name.Text;

        string ifaceDisplayName = string.Join(".", explicitIfaceName.Parts.Select(p => p.Text));
        context.Diagnostics.ReportExplicitTraitNotImplemented(
            span,
            ownerDisplayName,
            ifaceDisplayName,
            memberName,
            memberKind,
            source);
    }

    private HashSet<SymbolHandle> GetAvailableTraitsForExplicitMember(
        SymbolHandle ownerHandle,
        Symbol ownerSym,
        Dictionary<SymbolHandle, HashSet<SymbolHandle>> cache)
    {
        if (ownerSym is ExtensionSymbol extSym)
        {
            if (cache.TryGetValue(ownerHandle, out var cachedExt))
                return cachedExt;

            var result = new HashSet<SymbolHandle>();
            var extVisited = new HashSet<SymbolHandle>();
            var extChain = new List<(SymbolHandle IfaceHandle, Dictionary<SymbolHandle, TypeRef> TypeArgs)>();

            foreach (var conf in context.Conformances)
            {
                if (conf.IsExtension && conf.OwnerHandle == ownerHandle)
                    CollectTraitChain(conf.TraitType, [], extVisited, extChain, conf.TargetType);
            }

            foreach (var baseIface in extSym.BaseTraits)
                CollectTraitChain(baseIface, [], extVisited, extChain, extSym.TargetTypeRef);

            foreach (var (ifaceH, _) in extChain)
                result.Add(ifaceH);

            if ((extSym.TargetTypeRef.Handle ?? extSym.TargetTypeHandle) is { } targetH)
            {
                var unwrappedTargetH = context.UnwrapAlias(targetH);
                var targetSym = context.GetTypeSymbol(unwrappedTargetH);
                if (targetSym is not null)
                {
                    foreach (var th in GetAvailableTraitsForExplicitMember(unwrappedTargetH, targetSym, cache))
                        result.Add(th);
                }
            }

            cache[ownerHandle] = result;
            return result;
        }

        var unwrappedOwnerH = context.UnwrapAlias(ownerHandle);
        if (cache.TryGetValue(unwrappedOwnerH, out var cachedType))
            return cachedType;

        var implemented = new HashSet<SymbolHandle>();
        var parts = CollectTypeParts(ownerHandle, ownerSym);
        foreach (var (partH, part) in parts)
        {
            var visited = new HashSet<SymbolHandle>();
            var chain = new List<(SymbolHandle IfaceHandle, Dictionary<SymbolHandle, TypeRef> TypeArgs)>();

            foreach (var conf in context.Conformances)
            {
                if (!conf.IsExtension && context.UnwrapAlias(conf.OwnerHandle) == partH)
                    CollectTraitChain(conf.TraitType, [], visited, chain);
            }

            foreach (var (ifaceH, _) in GetImplementedTraits(part))
                implemented.Add(ifaceH);

            foreach (var (ifaceH, _) in chain)
                implemented.Add(ifaceH);
        }

        cache[unwrappedOwnerH] = implemented;
        return implemented;
    }

    private List<(SymbolHandle Handle, Symbol Symbol)> CollectTypeParts(SymbolHandle ownerHandle, Symbol ownerSym)
    {
        var parts = new List<(SymbolHandle Handle, Symbol Symbol)> { (ownerHandle, ownerSym) };
        if (ownerSym is TypeSymbol ts && ts.Flags.HasFlag(TypeFlags.Partial))
        {
            for (int ti = 0; ti < context.TypeSymbols.Count; ti++)
            {
                var sibling = context.TypeSymbols[ti];
                if (!ReferenceEquals(sibling, ts) &&
                    sibling.Flags.HasFlag(TypeFlags.Partial) &&
                    sibling.ContainingNamespace == ts.ContainingNamespace &&
                    sibling.Name.Equals(ts.Name))
                {
                    parts.Add((context.MakeHandle(EishoCodec.TableId.TypeDef, ti), sibling));
                }
            }
        }

        return parts;
    }

    private bool ExplicitTraitNameMatches(SymbolName explicitIfaceName, SymbolHandle ifaceHandle)
    {
        var ifaceSym = context.GetTypeSymbol(ifaceHandle);
        if (ifaceSym is null)
            return false;

        var lastPart = explicitIfaceName.Last;
        if (!lastPart.MatchesName(ifaceSym.Name))
            return false;

        if (lastPart.Arity > 0)
        {
            int genCount = ifaceSym switch
            {
                TypeSymbol ts => ts.GenericParameters.Count,
                _ => 0
            };
            if (genCount != lastPart.Arity)
                return false;
        }

        if (explicitIfaceName.Parts.Count <= 1)
            return true;

        var ifaceQualifiers = CollectQualifierChain(ifaceSym);
        int needed = explicitIfaceName.Parts.Count - 1;
        if (ifaceQualifiers.Count < needed)
            return false;

        int offset = ifaceQualifiers.Count - needed;
        for (int i = 0; i < needed; i++)
        {
            if (!ifaceQualifiers[offset + i].MatchesName(explicitIfaceName.Parts[i]))
                return false;
        }

        return true;
    }

    private List<SymbolPart> CollectQualifierChain(Symbol ifaceSym)
    {
        var chain = new List<SymbolPart>();
        if (ifaceSym is TypeSymbol nts && nts.Parent is { } parentH)
        {
            if (context.GetSymbol(parentH) is { } parentSym)
            {
                chain.AddRange(CollectQualifierChain(parentSym));
                chain.Add(parentSym.Name);
                return chain;
            }
        }
        else if (ifaceSym is TypeSymbol ts)
        {
            var nsParts = new List<SymbolPart>();
            for (var ns = ts.ContainingNamespace; ns is { Parent: not null }; ns = ns.Parent)
            {
                if (ns.Name.Length > 0)
                    nsParts.Add(ns.Name);
            }
            nsParts.Reverse();
            chain.AddRange(nsParts);
        }

        return chain;
    }

    /// <summary>
    /// Searches candidate scopes for an associated <see cref="AliasSymbol"/> implementing <paramref name="ifaceAlias"/>,
    /// validating generic arity/kinds, lifetime/self bounds, and required trait/sizedness bounds.
    /// </summary>
    private bool TryFindImplementingAssociatedType(
        Symbol typeSymbol,
        SymbolHandle typeHandle,
        SymbolHandle ownerHandle,
        TypeRef ownerSelfType,
        Scope? extensionScope,
        SymbolHandle ifaceHandle,
        TypeSymbol ifaceSym,
        AliasSymbol ifaceAlias,
        Dictionary<SymbolHandle, TypeRef> typeArgs,
        TextSpan typeSpan,
        SourceText? typeSource,
        string ownerName,
        out SymbolHandle implementingAliasHandle,
        out AliasSymbol? implementingAlias)
    {
        implementingAliasHandle = default;
        implementingAlias = null;
        var candidateScopes = BuildCandidateImplementationScopes(typeSymbol, typeHandle, ownerHandle, extensionScope, ifaceHandle);

        SymbolHandle foundHandle = default;
        AliasSymbol? found = null;
        foreach (var scope in candidateScopes)
        {
            SymbolHandle arityMismatchHandle = default;
            AliasSymbol? arityMismatchCand = null;
            IEnumerable<(SymbolHandle Handle, Symbol Symbol)> candidates = scope.SymbolsByName.TryGetValue(ifaceAlias.Name, out var list)
                ? list.Select(static e => (e.Handle, e.Symbol))
                : scope.Symbols.Select(static kv => (kv.Key, kv.Value));

            foreach (var (candH, sym) in candidates)
            {
                if (sym is not AliasSymbol aliasCand || aliasCand.IsAbstractAssociatedType ||
                    !aliasCand.Name.MatchesName(ifaceAlias.Name))
                    continue;

                bool qualMatch = (aliasCand.Flags & (ulong)FunctionFlags.TraitScoped) == 0 ||
                    (aliasCand.ExplicitTraitName is { } expIface && ExplicitTraitNameMatches(expIface, ifaceHandle));
                if (!qualMatch)
                    continue;

                if (aliasCand.Name.Arity == ifaceAlias.Name.Arity)
                {
                    foundHandle = candH;
                    found = aliasCand;
                    break;
                }
                if (arityMismatchCand is null)
                {
                    arityMismatchHandle = candH;
                    arityMismatchCand = aliasCand;
                }
            }

            if (found is not null)
                break;

            if (arityMismatchCand is not null)
            {
                foundHandle = arityMismatchHandle;
                found = arityMismatchCand;
                break;
            }
        }

        if (found is null)
            return false;

        implementingAliasHandle = foundHandle;
        implementingAlias = found;
        var ifaceSpan = ifaceAlias.Syntax?.Name.GetSpan() ?? ifaceAlias.Syntax?.GetSpan();
        var ifaceSource = ifaceAlias.Syntax?.GetSource();
        var implSpan = found.Syntax?.Name.GetSpan() ?? found.Syntax?.GetSpan() ?? typeSpan;
        var implSource = found.Syntax?.GetSource() ?? typeSource;

        if (found.GenericParameters.Count != ifaceAlias.GenericParameters.Count)
        {
            context.Diagnostics.ReportAssociatedTypeSignatureMismatch(
                implSpan,
                ownerName,
                ifaceSym.Name.Text,
                ifaceAlias.Name.Text,
                $"expected {ifaceAlias.GenericParameters.Count} generic parameter(s), found {found.GenericParameters.Count}",
                implSource,
                ifaceSpan,
                ifaceSource);
            return true;
        }

        var aliasParamSubst = new Dictionary<SymbolHandle, TypeRef>(ifaceAlias.GenericParameters.Count);
        for (int i = 0; i < ifaceAlias.GenericParameters.Count; i++)
        {
            var ifaceGp = context.GetGenericParameterSymbol(ifaceAlias.GenericParameters[i]);
            var implGp = context.GetGenericParameterSymbol(found.GenericParameters[i]);
            if (ifaceGp?.ParameterKind != implGp?.ParameterKind)
            {
                context.Diagnostics.ReportAssociatedTypeSignatureMismatch(
                    implSpan,
                    ownerName,
                    ifaceSym.Name.Text,
                    ifaceAlias.Name.Text,
                    $"generic parameter '{implGp?.Name.Text}' kind does not match '{ifaceGp?.Name.Text}'",
                    implSource,
                    ifaceSpan,
                    ifaceSource);
                return true;
            }
            aliasParamSubst[found.GenericParameters[i]] = ifaceGp?.ParameterKind == GenericParameterKind.Lifetime
                ? TypeRef.Lifetime(LifetimeRef.Param(ifaceAlias.GenericParameters[i]))
                : TypeRef.Resolved(ifaceAlias.GenericParameters[i]);
        }

        if (ifaceAlias.GenericParameters.Count > 0 &&
            !AreLifetimeBoundsNoStricter(ifaceAlias.GenericParameters, found.GenericParameters, aliasParamSubst, out var ltDetail))
        {
            context.Diagnostics.ReportAssociatedTypeSignatureMismatch(
                implSpan,
                ownerName,
                ifaceSym.Name.Text,
                ifaceAlias.Name.Text,
                ltDetail ?? "implementing associated type imposes stricter lifetime bounds",
                implSource,
                ifaceSpan,
                ifaceSource);
            return true;
        }

        // Verify associated type bounds (: Sized, : Trait) against the concrete target
        var targetType = found.Target;
        if (!targetType.IsError && !targetType.IsUnresolved)
        {
            var combinedSubs = new Dictionary<SymbolHandle, TypeRef>(typeArgs);
            foreach (var (k, v) in aliasParamSubst)
                combinedSubs[k] = v;

            foreach (var bound in ifaceAlias.AssociatedBounds)
            {
                var effBound = bound.Substitute(combinedSubs, ownerSelfType, context);
                if (effBound.IsError || effBound.IsUnresolved)
                    continue;

                if (effBound.Handle is { } bh)
                {
                    var ub = context.UnwrapAlias(bh);
                    if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH) && ub == sizedH)
                    {
                        if (!targetType.IsSized(context))
                        {
                            context.Diagnostics.ReportAssociatedTypeBoundViolation(
                                implSpan,
                                ownerName,
                                ifaceAlias.Name.Text,
                                targetType.ToDisplayString(context),
                                effBound.ToDisplayString(context),
                                implSource,
                                ifaceSpan,
                                ifaceSource);
                        }
                        continue;
                    }
                    if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Unsized, out var unsizedH) && ub == unsizedH)
                    {
                        if (!targetType.IsKnownUnsized(context))
                        {
                            context.Diagnostics.ReportAssociatedTypeBoundViolation(
                                implSpan,
                                ownerName,
                                ifaceAlias.Name.Text,
                                targetType.ToDisplayString(context),
                                effBound.ToDisplayString(context),
                                implSource,
                                ifaceSpan,
                                ifaceSource);
                        }
                        continue;
                    }
                }

                var check = context.CheckGenericConstraint(targetType, effBound, found.EnclosingScope, containingFunction: default);
                if (check.Status != ResolutionContext.GenericConstraintCheckStatus.Satisfied)
                {
                    context.Diagnostics.ReportAssociatedTypeBoundViolation(
                        implSpan,
                        ownerName,
                        ifaceAlias.Name.Text,
                        targetType.ToDisplayString(context),
                        effBound.ToDisplayString(context),
                        implSource,
                        ifaceSpan,
                        ifaceSource);
                }
            }
        }

        return true;
    }
}
