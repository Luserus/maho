using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution.Layout;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>A full-fidelity representation of a type reference across symbols and declarations.</summary>
internal readonly struct TypeRef : IEquatable<TypeRef>
{
    public TypeRefKind Kind { get; }
    public SymbolHandle? Handle { get; }
    public SemanticType? SpecialType { get; }

    public bool IsSpecial => SpecialType is not null;

    public bool IsResolved => Kind switch
    {
        TypeRefKind.Resolved => SpecialType is null || SpecialType.IsResolved,
        TypeRefKind.Literal or TypeRefKind.Never or TypeRefKind.Lifetime or TypeRefKind.Self => true,
        TypeRefKind.Pointer or TypeRefKind.Reference or TypeRefKind.ManagedReference or TypeRefKind.Slice or
        TypeRefKind.Array or TypeRefKind.Optional or TypeRefKind.Tuple or
        TypeRefKind.Union or TypeRefKind.Untagged or TypeRefKind.Dyn or TypeRefKind.Opaque or TypeRefKind.Function or TypeRefKind.Alias or TypeRefKind.PackIndex or TypeRefKind.AssociatedTypeProjection => SpecialType is not null && SpecialType.IsResolved,
        _ => false
    };

    public bool IsUnresolved => Kind switch
    {
        TypeRefKind.Unresolved => true,
        TypeRefKind.Resolved => SpecialType is not null && !SpecialType.IsResolved && !SpecialType.IsError,
        TypeRefKind.Pointer or TypeRefKind.Reference or TypeRefKind.ManagedReference or TypeRefKind.Slice or
        TypeRefKind.Array or TypeRefKind.Optional or TypeRefKind.Tuple or
        TypeRefKind.Union or TypeRefKind.Untagged or TypeRefKind.Dyn or TypeRefKind.Opaque or TypeRefKind.Function or TypeRefKind.Alias or TypeRefKind.PackIndex or TypeRefKind.AssociatedTypeProjection => SpecialType is not null && !SpecialType.IsResolved && !SpecialType.IsError,
        _ => false
    };

    public bool IsInferred => Kind == TypeRefKind.Inferred;
    public bool IsTypeVar => Kind == TypeRefKind.TypeVar;
    public int TypeVarId => Kind == TypeRefKind.TypeVar && Handle is { } h ? (int)h.Token.Raw : -1;

    /// <summary>
    /// Determines whether this type represents the bottom <c>Never</c> type, optionally resolving
    /// the <c>Never</c> intrinsic through <paramref name="context"/> and unwrapping type aliases.
    /// </summary>
    public bool IsNever(ResolutionContext? context = null)
    {
        if (Kind == TypeRefKind.Never)
            return true;

        if (context is not null && Handle is { } h)
        {
            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Never, out var neverHandle) &&
                context.UnwrapAlias(h) == neverHandle)
                return true;
        }

        return false;
    }

    public bool IsLiteral => Kind == TypeRefKind.Literal;
    public CompileTimeLiteralType? AsLiteral => SpecialType as CompileTimeLiteralType;

    public bool IsDyn => Kind == TypeRefKind.Dyn;
    public bool IsOpaque => Kind == TypeRefKind.Opaque;
    public DynSemanticType? AsDyn => SpecialType as DynSemanticType;

    /// <summary>
    /// Determines whether this type has a statically known compile-time size (i.e. satisfies <c>Sized</c>).
    /// Indirections (<c>&amp;T</c>, <c>T&amp;</c>, <c>T*</c>, <c>dyn &amp;T</c>, <c>dyn T&amp;</c>, <c>Box&lt;T&gt;</c>)
    /// are always sized; slices, traits, bare <c>dyn Trait</c>, <c>Layout</c>/<c>Unsized</c> generic
    /// parameters, and structs with an unsized tail field are unsized.
    /// </summary>
    public bool IsSized(ResolutionContext context, HashSet<SymbolHandle>? visited = null)
    {
        if (Kind is TypeRefKind.Unresolved or TypeRefKind.Error or TypeRefKind.Inferred or TypeRefKind.Never or TypeRefKind.Literal or TypeRefKind.Function or TypeRefKind.Opaque)
            return true;

        if (SpecialType is not null)
        {
            switch (SpecialType)
            {
                case PointerSemanticType:
                case ReferenceSemanticType:
                case ManagedReferenceSemanticType:
                case AliasSemanticType:
                case OptionalSemanticType:
                case UntaggedSemanticType:
                case UnionSemanticType:
                case FunctionSemanticType:
                case CompileTimeLiteralType:
                case LifetimeSemanticType:
                case PackIndexSemanticType:
                    return true;

                case SliceSemanticType:
                    return false;

                case ArraySemanticType arr:
                    return arr.ElementType.IsSized(context, visited);

                case TupleSemanticType tuple:
                {
                    for (int i = 0; i < tuple.Elements.Count; i++)
                    {
                        if (!tuple.Elements[i].Type.IsSized(context, visited))
                            return false;
                    }
                    return true;
                }

                case DynSemanticType dyn:
                    return dyn.TargetType.SpecialType is AliasSemanticType or ReferenceSemanticType or PointerSemanticType;

                case ConformanceSemanticType conf:
                    return conf.TargetType.IsSized(context, visited);

                case OpaqueSemanticType:
                    return true;

                case GenericSemanticType gen:
                    return IsNamedTypeSized(context.UnwrapAlias(gen.TargetHandle), gen, context, visited);

                case SelfSemanticType selfSem:
                    if (selfSem.TraitHandle != default)
                    {
                        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Sized, out var sizedH) &&
                            IsSubtypeOf(selfSem.TraitHandle, sizedH, context))
                            return true;
                        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Managed, out var managedH) &&
                            IsSubtypeOf(selfSem.TraitHandle, managedH, context))
                            return true;
                    }
                    return true;

                case ProjectionSemanticType proj:
                    if (context.TryNormalizeAssociatedTypeProjection(proj, out var normProj))
                        return normProj.IsSized(context, visited);
                    if (context.GetAliasSymbol(proj.AssociatedTypeHandle) is { } assocSym)
                        return context.AreAssociatedBoundsSized(assocSym);
                    return true;
            }
        }

        if (Handle is { } rawHandle)
        {
            var handle = rawHandle.Kind == SymbolKind.GenericParameter ? rawHandle : context.UnwrapAlias(rawHandle);
            return IsNamedTypeSized(handle, null, context, visited);
        }

        return true;
    }

    /// <summary>
    /// Returns <c>true</c> only when the type is statically guaranteed to be <c>Unsized</c>
    /// (rejecting unconstrained <c>T : Layout</c> parameters which could still be instantiated with a <c>Sized</c> type).
    /// </summary>
    public bool IsKnownUnsized(ResolutionContext context)
    {
        if (IsSized(context))
            return false;

        if (Kind == TypeRefKind.Resolved &&
            SpecialType is null &&
            Handle is { Kind: SymbolKind.GenericParameter } gpH &&
            context.GetGenericParameterSymbol(gpH) is { } gp)
        {
            return gp.RequiresUnsized(context);
        }

        return true;
    }

    /// <summary>Determines whether a named type or generic instantiation is statically sized, checking tail fields recursively.</summary>
    private static bool IsNamedTypeSized(SymbolHandle handle, GenericSemanticType? genInst, ResolutionContext context, HashSet<SymbolHandle>? visited)
    {
        if (handle.Kind == SymbolKind.GenericParameter)
            return context.GetGenericParameterSymbol(handle)?.RequiresSized(context) ?? true;

        if (IsTraitHandle(handle, context))
            return DeclarationResolutionPass.IsManagedHandle(context, handle);

        if (IsIntrinsicHandle(handle, context, IntrinsicTypeKind.Slice) ||
            IsIntrinsicHandle(handle, context, IntrinsicTypeKind.Str))
            return false;

        if (IsIntrinsicHandle(handle, context, IntrinsicTypeKind.Array))
        {
            if (genInst is { TypeArguments.Count: > 0 })
                return genInst.TypeArguments[0].IsSized(context, visited);
            return true;
        }

        var rawSym = context.GetSymbol(handle);
        TypeKind? rawKind = rawSym switch
        {
            TypeSymbol ts => ts.TypeKind,
            _ => null
        };
        if (rawKind is TypeKind.Enum or TypeKind.Class)
            return true;

        if (rawKind is not TypeKind.Struct)
            return true;

        if (visited is not null && !visited.Add(handle))
            return true;

        if (!Maho.Resolution.Ownership.OwnershipTypeClassifier.TryGetLastInstanceField(context, handle, out var lastField) || lastField is null)
            return true;

        TypeRef tailType = lastField.Type;
        if (tailType.Kind is TypeRefKind.Unresolved or TypeRefKind.Error or TypeRefKind.Inferred or TypeRefKind.Never or TypeRefKind.Literal or TypeRefKind.Function or TypeRefKind.Opaque)
            return true;

        if (genInst is not null && genInst.TypeArguments.Count > 0)
        {
            IReadOnlyList<SymbolHandle> gpHandles = rawSym switch
            {
                TypeSymbol ts => ts.GenericParameters,
                _ => []
            };
            if (gpHandles.Count > 0)
            {
                if (tailType.SpecialType is null && tailType.Handle is { Kind: SymbolKind.GenericParameter } gpTail)
                {
                    for (int i = 0; i < gpHandles.Count && i < genInst.TypeArguments.Count; i++)
                    {
                        if (gpHandles[i] == gpTail)
                        {
                            tailType = genInst.TypeArguments[i];
                            break;
                        }
                    }
                }
                else
                {
                    var subs = new Dictionary<SymbolHandle, TypeRef>(Math.Min(gpHandles.Count, genInst.TypeArguments.Count));
                    for (int i = 0; i < gpHandles.Count && i < genInst.TypeArguments.Count; i++)
                        subs[gpHandles[i]] = genInst.TypeArguments[i];
                    tailType = tailType.Substitute(subs);
                }
            }
        }

        // Fast-path non-recursive tail types without allocating a visited HashSet.
        if (tailType.SpecialType is PointerSemanticType or ReferenceSemanticType or ManagedReferenceSemanticType or AliasSemanticType or OptionalSemanticType or UntaggedSemanticType or UnionSemanticType or FunctionSemanticType or CompileTimeLiteralType or LifetimeSemanticType or PackIndexSemanticType)
            return true;
        if (tailType.SpecialType is SliceSemanticType)
            return false;

        if (visited is null)
        {
            visited = [handle];
            return tailType.IsSized(context, visited);
        }
        return tailType.IsSized(context, visited);
    }

    /// <summary>Returns whether <paramref name="handle"/> refers to an trait type symbol.</summary>
    internal static bool IsTraitHandle(SymbolHandle handle, ResolutionContext context)
    {
        var sym = context.GetSymbol(handle);
        return sym switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Trait,
            _ => false
        };
    }

    /// <summary>Returns whether <paramref name="handle"/> matches the discovered intrinsic symbol of <paramref name="kind"/>.</summary>
    private static bool IsIntrinsicHandle(SymbolHandle handle, ResolutionContext context, IntrinsicTypeKind kind) =>
        context.DiscoveredIntrinsics.TryGet(kind, out var h) && handle == h;

    public bool IsError => Kind == TypeRefKind.Error || (SpecialType is not null && SpecialType.IsError);

    /// <summary>Initializes a <see cref="TypeRef"/> with its kind, optional symbol handle, and optional semantic type payload.</summary>
    private TypeRef(TypeRefKind kind, SymbolHandle? handle, SemanticType? specialType = null)
    {
        Kind = kind;
        Handle = handle;
        SpecialType = specialType;
    }

    public static TypeRef Unresolved => new TypeRef(TypeRefKind.Unresolved, null);
    public static TypeRef Inferred => new TypeRef(TypeRefKind.Inferred, null);
    public static TypeRef TypeVar(int id) => new TypeRef(TypeRefKind.TypeVar, new SymbolHandle(new EishoCodec.MetaToken((uint)id), -1));
    public static TypeRef Error => new TypeRef(TypeRefKind.Error, null);
    public static TypeRef Never => new TypeRef(TypeRefKind.Never, null);
    /// <summary>Creates a resolved <see cref="TypeRef"/> referencing the symbol <paramref name="handle"/>.</summary>
    public static TypeRef Resolved(SymbolHandle handle) => new TypeRef(TypeRefKind.Resolved, handle);
    public static TypeRef EmptyTuple { get; } = Tuple([]);

    public bool IsEmptyTuple => Kind == TypeRefKind.Tuple && SpecialType is TupleSemanticType { Elements.Count: 0 };

    /// <summary>Creates a compile-time literal <see cref="TypeRef"/> wrapping <paramref name="literal"/>.</summary>
    public static TypeRef Literal(CompileTimeLiteralType literal) =>
        new TypeRef(TypeRefKind.Literal, null, literal);

    /// <summary>Creates a compile-time literal <see cref="TypeRef"/> from a literal kind and raw source text.</summary>
    public static TypeRef Literal(CompileTimeLiteralKind kind, string rawText) =>
        Literal(new CompileTimeLiteralType(kind, rawText));

    /// <summary>Creates a raw pointer <see cref="TypeRef"/> (<c>T*</c> or <c>mut T*</c>).</summary>
    public static TypeRef Pointer(TypeRef element, bool isMutable = false) =>
        new TypeRef(TypeRefKind.Pointer, null, new PointerSemanticType(element, isMutable));

    /// <summary>Creates a reference <see cref="TypeRef"/> (<c>T&amp;</c>, <c>T mut&amp;</c>, or <c>T out&amp;</c>) with an optional lifetime.</summary>
    public static TypeRef Reference(TypeRef element, bool isMutable = false, LifetimeRef lifetime = default, bool isOut = false) =>
        new TypeRef(TypeRefKind.Reference, null, new ReferenceSemanticType(element, isMutable, lifetime, isOut));

    /// <summary>Creates a GC-tracked managed interior reference <see cref="TypeRef"/> (<c>ref T</c>, <c>ref mut T</c>, or <c>out T</c>).</summary>
    public static TypeRef ManagedReference(TypeRef element, bool isMutable = false, bool isOut = false) =>
        new TypeRef(TypeRefKind.ManagedReference, null, new ManagedReferenceSemanticType(element, isMutable, isOut));

    /// <summary>Creates a storage alias <see cref="TypeRef"/> (<c>&amp;T</c>, <c>mut &amp;T</c>, <c>out &amp;T</c>, <c>*T</c>, or <c>mut *T</c>).</summary>
    public static TypeRef Alias(TypeRef element, bool isMutable = false, bool isUnsafe = false, LifetimeRef lifetime = default, bool isRValue = false, bool isOut = false) =>
        new TypeRef(TypeRefKind.Alias, null, new AliasSemanticType(element, isMutable, isUnsafe, lifetime, isRValue, isOut));

    /// <summary>Creates a lifetime type argument <see cref="TypeRef"/> wrapping <paramref name="lifetime"/>.</summary>
    public static TypeRef Lifetime(LifetimeRef lifetime) =>
        new TypeRef(TypeRefKind.Lifetime, null, new LifetimeSemanticType(lifetime));

    /// <summary>Creates a variadic pack index <see cref="TypeRef"/> (<c>TElements...[N]</c>).</summary>
    public static TypeRef PackIndex(
        TypeRef packType,
        int? constantIndex,
        SymbolHandle? indexParamHandle,
        Expression? indexExpression,
        string indexDisplay,
        bool reduceConcreteTuple = true)
    {
        if (reduceConcreteTuple && packType.SpecialType is TupleSemanticType tuple && constantIndex is { } idx)
        {
            return idx >= 0 && idx < tuple.Elements.Count
                ? tuple.Elements[idx].Type
                : Error;
        }
        return new TypeRef(TypeRefKind.PackIndex, null, new PackIndexSemanticType(packType, constantIndex, indexParamHandle, indexExpression, indexDisplay));
    }

    /// <summary>Creates a slice <see cref="TypeRef"/> with the given element type, dimension, and optional intrinsic handle.</summary>
    public static TypeRef Slice(TypeRef element, int dimension = 1, SymbolHandle? sliceHandle = null) =>
        new TypeRef(TypeRefKind.Slice, sliceHandle, new SliceSemanticType(element, dimension));

    /// <summary>Creates a multi-dimensional fixed-size array <see cref="TypeRef"/> from size expressions.</summary>
    public static TypeRef Array(TypeRef element, IReadOnlyList<Expression> sizes, SymbolHandle? arrayHandle = null) =>
        new TypeRef(TypeRefKind.Array, arrayHandle, new ArraySemanticType(element, sizes));

    /// <summary>Creates a single-dimensional fixed-size array <see cref="TypeRef"/> from a size expression.</summary>
    public static TypeRef Array(TypeRef element, Expression size, SymbolHandle? arrayHandle = null) =>
        new TypeRef(TypeRefKind.Array, arrayHandle, new ArraySemanticType(element, size));

    /// <summary>Creates a single-dimensional fixed-size array <see cref="TypeRef"/> with a synthetic integer literal length.</summary>
    public static TypeRef Array(TypeRef element, int count, SymbolHandle? arrayHandle = null) =>
        new TypeRef(TypeRefKind.Array, arrayHandle, new ArraySemanticType(element, new LiteralExpression(Token.Create(new Text.SourceText(count.ToString()), default, TokenKind.Integer, [], [], MatchingKeywordKind.None, count.ToString()))));

    /// <summary>Creates an optional <see cref="TypeRef"/> (<c>T?</c>) with an optional intrinsic handle.</summary>
    public static TypeRef Optional(TypeRef element, SymbolHandle? optionalHandle = null) =>
        new TypeRef(TypeRefKind.Optional, optionalHandle, new OptionalSemanticType(element));

    /// <summary>
    /// Creates a tuple <see cref="TypeRef"/> holding the element types and optional intrinsic <c>Tuple</c> symbol handle.
    /// </summary>
    public static TypeRef Tuple(IReadOnlyList<TupleElement> elements, SymbolHandle? tupleHandle = null) =>
        new TypeRef(TypeRefKind.Tuple, tupleHandle, new TupleSemanticType(elements));

    /// <summary>Creates a union <see cref="TypeRef"/> from the given constituent types.</summary>
    public static TypeRef Union(IReadOnlyList<TypeRef> constituents, bool isUntagged = false)
    {
        var semantic = new UnionSemanticType(constituents, isUntagged);
        return new TypeRef(TypeRefKind.Union, null, semantic);
    }

    /// <summary>Creates a named or mixed structural union <see cref="TypeRef"/> (<c>(a: A | b: B)</c>).</summary>
    public static TypeRef Union(IReadOnlyList<UnionVariantEntry> namedVariants, bool isUntagged = false)
    {
        var semantic = new UnionSemanticType(namedVariants, isUntagged);
        return new TypeRef(TypeRefKind.Union, null, semantic);
    }

    /// <summary>Creates an untagged <see cref="TypeRef"/>, marking a union as untagged or wrapping <paramref name="inner"/>.</summary>
    public static TypeRef Untagged(TypeRef inner)
    {
        if (inner.SpecialType is UnionSemanticType u)
            return Union(u.NamedVariants, isUntagged: true);

        if (inner.Kind == TypeRefKind.Untagged)
            return inner;

        return new TypeRef(TypeRefKind.Untagged, null, new UntaggedSemanticType(inner));
    }

    /// <summary>Wraps <paramref name="targetType"/> in a <c>dyn</c> wrapper, preserving or upgrading explicitness without double-wrapping.</summary>
    public static TypeRef Dyn(TypeRef targetType, bool isExplicitDyn = false)
    {
        if (targetType.SpecialType is DynSemanticType existing)
        {
            if (isExplicitDyn && !existing.IsExplicitDyn)
                return new TypeRef(TypeRefKind.Dyn, existing.TargetType.Handle, new DynSemanticType(existing.TargetType, existing.ComposedTypes, isExplicitDyn: true, negativeBounds: existing.NegativeBounds, associatedBindings: existing.AssociatedBindings));
            return targetType;
        }
        return new TypeRef(TypeRefKind.Dyn, targetType.Handle, new DynSemanticType(targetType, isExplicitDyn: isExplicitDyn));
    }

    /// <summary>Creates a return-position-only opaque concrete <see cref="TypeRef"/> (<c>some Trait</c>) tied to <paramref name="ownerCallable"/>.</summary>
    public static TypeRef Opaque(TypeRef targetTrait, SymbolHandle ownerCallable) =>
        new(TypeRefKind.Opaque, targetTrait.Handle, new OpaqueSemanticType(targetTrait, ownerCallable));

    /// <summary>Creates a higher-ranked lifetime-quantified <see cref="TypeRef"/> (<c>for&lt;'a, ...&gt; Inner</c>).</summary>
    public static TypeRef Forall(int boundLifetimeCount, TypeRef innerType) =>
        new(TypeRefKind.Function, innerType.Handle, new ForallSemanticType(boundLifetimeCount, innerType));

    /// <summary>Creates a <c>dyn</c> <see cref="TypeRef"/> with composed positive bounds, optional negative bounds, and optional associated-type bindings.</summary>
    public static TypeRef Dyn(
        TypeRef targetType,
        IReadOnlyList<TypeRef>? composed,
        IReadOnlyList<TypeRef>? negativeBounds = null,
        IReadOnlyList<AssociatedTypeBinding>? associatedBindings = null,
        bool isExplicitDyn = false) =>
        new TypeRef(TypeRefKind.Dyn, targetType.Handle, new DynSemanticType(targetType, composed, isExplicitDyn: isExplicitDyn, negativeBounds: negativeBounds, associatedBindings: associatedBindings));

    /// <summary>
    /// Validates and wraps an explicitly <c>dyn</c>-modified type syntax (<c>dyn T&amp;</c>, <c>dyn &amp;T</c>, <c>dyn T*</c>, or <c>dyn T</c>).
    /// Rejects applying <c>dyn</c> to any <c>Unsized</c> type (such as traits, <c>Str</c>, slices, or tail-unsized structs)
    /// because their indirections already carry fat metadata implicitly; <c>dyn</c> is strictly for fat indirections over <c>Sized</c> types.
    /// </summary>
    internal static TypeRef CreateValidatedDynType(
        TypeRef inner,
        Maho.Syntax.PrefixModifiedType dynSyntax,
        ResolutionContext context,
        bool reportDiagnostics)
    {
        if (inner.IsError || inner.IsUnresolved)
            return inner;

        TypeRef pointee = inner.SpecialType switch
        {
            AliasSemanticType al => al.TargetType,
            ReferenceSemanticType rf => rf.ElementType,
            ManagedReferenceSemanticType mr => mr.ElementType,
            PointerSemanticType pt => pt.ElementType,
            _ => inner
        };

        if (!pointee.IsError && !pointee.IsUnresolved && DeclarationResolutionPass.IsManagedType(context, pointee))
        {
            if (reportDiagnostics)
            {
                context.Diagnostics.ReportInvalidTraitOrDynUsage(
                    dynSyntax.GetSpan() ?? default,
                    $"'dyn' cannot be used with managed type '{pointee.ToDisplayString(context)}'; managed traits and classes use thin heap references directly",
                    $"'dyn' is not allowed on managed type '{pointee.ToDisplayString(context)}'",
                    "remove 'dyn' and use the managed trait or class type directly",
                    dynSyntax.GetSource());
            }
            return Error;
        }

        if (!pointee.IsError && !pointee.IsUnresolved && !pointee.IsSized(context))
        {
            if (reportDiagnostics)
            {
                context.Diagnostics.ReportInvalidTraitOrDynUsage(
                    dynSyntax.GetSpan() ?? default,
                    $"'dyn' can only wrap indirections to Sized types; '{pointee.ToDisplayString(context)}' is Unsized and already uses fat references",
                    $"'dyn' is not allowed on Unsized type '{pointee.ToDisplayString(context)}'",
                    "remove 'dyn' (traits, 'Str', slices, and tail-unsized types carry fat metadata implicitly)",
                    dynSyntax.GetSource());
            }
            return Error;
        }

        return Dyn(inner, isExplicitDyn: true);
    }

    /// <summary>Wraps <paramref name="targetType"/> with an explicit trait <paramref name="conformance"/> annotation.</summary>
    public static TypeRef Conformance(TypeRef targetType, TraitConformance conformance) =>
        new TypeRef(TypeRefKind.Resolved, targetType.Handle, new ConformanceSemanticType(targetType, conformance));

    /// <summary>Strips an outer <see cref="ConformanceSemanticType"/> wrapper if present.</summary>
    public static TypeRef UnwrapConformance(TypeRef type) =>
        type.SpecialType is ConformanceSemanticType conf ? conf.TargetType : type;

    /// <summary>
    /// Attempts to extract an explicit <see cref="TraitConformance"/> annotation from <paramref name="type"/>,
    /// unwrapping any enclosing <c>dyn</c>, alias, reference, or pointer wrappers.
    /// </summary>
    public static bool TryGetExplicitConformance(TypeRef type, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TraitConformance? conformance)
    {
        while (type.SpecialType is DynSemanticType or AliasSemanticType or ReferenceSemanticType or PointerSemanticType)
        {
            type = type.SpecialType switch
            {
                DynSemanticType d => d.TargetType,
                AliasSemanticType a => a.TargetType,
                ReferenceSemanticType r => r.ElementType,
                PointerSemanticType p => p.ElementType,
                _ => type
            };
        }

        if (type.SpecialType is ConformanceSemanticType conf)
        {
            conformance = conf.Conformance;
            return true;
        }
        conformance = null;
        return false;
    }

    private static bool CheckDynAdditionalBounds(DynSemanticType targetDyn, TypeRef source, ResolutionContext context)
    {
        if (targetDyn.ComposedTypes.Count == 0 && targetDyn.NegativeBounds.Count == 0 && targetDyn.AssociatedBindings.Count == 0)
            return true;

        var solver = new Inference.TraitSolver(context);
        for (int i = 0; i < targetDyn.ComposedTypes.Count; i++)
        {
            if (targetDyn.ComposedTypes[i].Handle is { } bh &&
                solver.ProvePositive(source, bh) != Inference.TraitSolveStatus.Satisfied)
                return false;
        }
        for (int i = 0; i < targetDyn.NegativeBounds.Count; i++)
        {
            if (targetDyn.NegativeBounds[i].Handle is { } nh &&
                solver.ProveNegative(source, nh) != Inference.TraitSolveStatus.Satisfied)
                return false;
        }
        if (targetDyn.AssociatedBindings.Count > 0)
        {
            if (source.SpecialType is DynSemanticType srcDyn)
            {
                for (int i = 0; i < targetDyn.AssociatedBindings.Count; i++)
                {
                    var req = targetDyn.AssociatedBindings[i];
                    bool matched = false;
                    for (int j = 0; j < srcDyn.AssociatedBindings.Count; j++)
                    {
                        var have = srcDyn.AssociatedBindings[j];
                        if (string.Equals(req.Name, have.Name, StringComparison.Ordinal))
                        {
                            if (!context.AreTypesEqualWithActiveAssumptions(req.Type, have.Type))
                                return false;
                            matched = true;
                            break;
                        }
                    }
                    if (!matched)
                        return false;
                }
            }
            else if (targetDyn.TargetType.Handle is { } traitRawH)
            {
                var traitH = context.UnwrapAlias(traitRawH);
                var unwrappedSource = UnwrapDyn(source);
                for (int i = 0; i < targetDyn.AssociatedBindings.Count; i++)
                {
                    var req = targetDyn.AssociatedBindings[i];
                    if (!context.TryFindAssociatedTypeOnTraitHierarchy(traitH, req.Name, out var assocH, out var ownerTraitH))
                        return false;
                    var proj = new ProjectionSemanticType(unwrappedSource, ownerTraitH, TypeRef.Resolved(ownerTraitH), assocH, []);
                    if (context.TryNormalizeAssociatedTypeProjection(proj, out var norm))
                    {
                        if (!context.AreTypesEqualWithActiveAssumptions(req.Type, norm))
                            return false;
                    }
                    else
                    {
                        var projRef = TypeRef.Projection(unwrappedSource, ownerTraitH, TypeRef.Resolved(ownerTraitH), assocH, []);
                        if (!context.AreTypesEqualWithActiveAssumptions(req.Type, projRef))
                            return false;
                    }
                }
            }
        }
        return true;
    }

    /// <summary>Unwraps all outer <see cref="DynSemanticType"/> wrappers from <paramref name="type"/>.</summary>
    public static TypeRef UnwrapDyn(TypeRef type)
    {
        while (type.SpecialType is DynSemanticType dyn)
            type = dyn.TargetType;
        return type;
    }

    /// <summary>Returns whether <paramref name="type"/> or any nested indirection/conformance wrapper carries an explicit <c>dyn</c> modifier.</summary>
    public static bool HasExplicitDyn(TypeRef type) => type.SpecialType switch
    {
        DynSemanticType dyn => dyn.IsExplicitDyn || HasExplicitDyn(dyn.TargetType),
        AliasSemanticType al => HasExplicitDyn(al.TargetType),
        ReferenceSemanticType rf => HasExplicitDyn(rf.ElementType),
        PointerSemanticType ptr => HasExplicitDyn(ptr.ElementType),
        ManagedReferenceSemanticType mr => HasExplicitDyn(mr.ElementType),
        ConformanceSemanticType conf => HasExplicitDyn(conf.TargetType),
        _ => false
    };

    /// <summary>Creates a function <see cref="TypeRef"/> with the specified return and parameter types.</summary>
    public static TypeRef Function(TypeRef returnType, IReadOnlyList<TypeRef> parameterTypes) =>
        new TypeRef(TypeRefKind.Function, null, new FunctionSemanticType(returnType, parameterTypes));

    /// <summary>Creates a method callable <see cref="TypeRef"/> with the specified return and parameter types.</summary>
    public static TypeRef Method(TypeRef returnType, IReadOnlyList<TypeRef> parameterTypes) =>
        new TypeRef(TypeRefKind.Function, null, new FunctionSemanticType(returnType, parameterTypes, isMethod: true));

    /// <summary>Creates a generic type instantiation <see cref="TypeRef"/> for <paramref name="targetHandle"/>.</summary>
    public static TypeRef Generic(SymbolHandle targetHandle, string targetName, IReadOnlyList<TypeRef> typeArguments) =>
        new TypeRef(TypeRefKind.Resolved, targetHandle, new GenericSemanticType(targetHandle, targetName, typeArguments));

    /// <summary>Creates a synthetic derived-<c>Self</c> placeholder <see cref="TypeRef"/> bound to <paramref name="baseTypeHandle"/>.</summary>
    internal static TypeRef DerivedSelf(SymbolHandle baseTypeHandle) =>
        new TypeRef(TypeRefKind.Resolved, null, new DerivedSelfSemanticType(baseTypeHandle));

    /// <summary>Creates an trait <c>self</c> placeholder <see cref="TypeRef"/> optionally bound to <paramref name="traitHandle"/>.</summary>
    internal static TypeRef Self(SymbolHandle traitHandle = default) =>
        new TypeRef(TypeRefKind.Self, null, new SelfSemanticType(traitHandle));

    /// <summary>Creates an associated type projection <see cref="TypeRef"/> (e.g. <c>self.Item&lt;'a&gt;</c> or <c>T.Item</c>).</summary>
    internal static TypeRef Projection(
        TypeRef receiverType,
        SymbolHandle traitHandle,
        TypeRef? traitType,
        SymbolHandle associatedTypeHandle,
        IReadOnlyList<TypeRef> typeArguments) =>
        new(TypeRefKind.AssociatedTypeProjection, null, new ProjectionSemanticType(receiverType, traitHandle, traitType, associatedTypeHandle, typeArguments));

    /// <summary>Returns <see langword="true"/> if this type or any nested component references <see cref="SelfSemanticType"/> or an unpinned associated type projection.</summary>
    internal bool ContainsSelfOrProjection() => SpecialType switch
    {
        SelfSemanticType or ProjectionSemanticType => true,
        PointerSemanticType p => p.ElementType.ContainsSelfOrProjection(),
        ReferenceSemanticType r => r.ElementType.ContainsSelfOrProjection(),
        ManagedReferenceSemanticType mr => mr.ElementType.ContainsSelfOrProjection(),
        AliasSemanticType al => al.TargetType.ContainsSelfOrProjection(),
        SliceSemanticType s => s.ElementType.ContainsSelfOrProjection(),
        ArraySemanticType a => a.ElementType.ContainsSelfOrProjection(),
        OptionalSemanticType o => o.ElementType.ContainsSelfOrProjection(),
        TupleSemanticType t => t.Elements.Any(e => e.Type.ContainsSelfOrProjection()),
        UnionSemanticType u => u.Variants.Any(v => v.ContainsSelfOrProjection()),
        UntaggedSemanticType ut => ut.InnerType.ContainsSelfOrProjection(),
        DynSemanticType d => d.TargetType.ContainsSelfOrProjection(),
        ConformanceSemanticType c => c.TargetType.ContainsSelfOrProjection() || c.TraitType.ContainsSelfOrProjection(),
        FunctionSemanticType f => f.ReturnType.ContainsSelfOrProjection() || f.ParameterTypes.Any(p => p.ContainsSelfOrProjection()),
        ForallSemanticType fa => fa.InnerType.ContainsSelfOrProjection(),
        GenericSemanticType g => g.TypeArguments.Any(a => a.ContainsSelfOrProjection()),
        PackIndexSemanticType pi => pi.PackType.ContainsSelfOrProjection(),
        _ => false
    };

    /// <summary>Returns <see langword="true"/> if this type or any nested component references <see cref="SelfSemanticType"/>.</summary>
    internal bool ContainsSelf() => SpecialType switch
    {
        SelfSemanticType => true,
        PointerSemanticType p => p.ElementType.ContainsSelf(),
        ReferenceSemanticType r => r.ElementType.ContainsSelf(),
        ManagedReferenceSemanticType mr => mr.ElementType.ContainsSelf(),
        AliasSemanticType al => al.TargetType.ContainsSelf(),
        SliceSemanticType s => s.ElementType.ContainsSelf(),
        ArraySemanticType a => a.ElementType.ContainsSelf(),
        OptionalSemanticType o => o.ElementType.ContainsSelf(),
        TupleSemanticType t => t.Elements.Any(e => e.Type.ContainsSelf()),
        UnionSemanticType u => u.Variants.Any(v => v.ContainsSelf()),
        UntaggedSemanticType ut => ut.InnerType.ContainsSelf(),
        DynSemanticType d => d.TargetType.ContainsSelf(),
        ConformanceSemanticType c => c.TargetType.ContainsSelf() || c.TraitType.ContainsSelf(),
        FunctionSemanticType f => f.ReturnType.ContainsSelf() || f.ParameterTypes.Any(p => p.ContainsSelf()),
        ForallSemanticType fa => fa.InnerType.ContainsSelf(),
        GenericSemanticType g => g.TypeArguments.Any(a => a.ContainsSelf()),
        PackIndexSemanticType pi => pi.PackType.ContainsSelf(),
        ProjectionSemanticType pj => pj.ReceiverType.ContainsSelf() || pj.TypeArguments.Any(a => a.ContainsSelf()),
        _ => false
    };

    public bool IsFunction => Kind == TypeRefKind.Function;
    public FunctionSemanticType? AsFunction => SpecialType as FunctionSemanticType;

    public bool IsUntagged => Kind == TypeRefKind.Untagged || (SpecialType is UnionSemanticType u && u.IsUntagged);

    /// <summary>Implicitly wraps a <see cref="SymbolHandle"/> as a resolved <see cref="TypeRef"/>.</summary>
    public static implicit operator TypeRef(SymbolHandle handle) => Resolved(handle);

    /// <summary>Determines structural equality between this <see cref="TypeRef"/> and <paramref name="other"/>.</summary>
    public bool Equals(TypeRef other)
    {
        if (Kind != other.Kind)
            return false;

        if (SpecialType is not null && other.SpecialType is not null)
            return Equals(SpecialType, other.SpecialType);

        if (SpecialType is GenericSemanticType gen)
            return Nullable.Equals(gen.TargetHandle, other.Handle);

        if (other.SpecialType is GenericSemanticType otherGen)
            return Nullable.Equals(otherGen.TargetHandle, Handle);

        if (IsSpecial || other.IsSpecial)
            return false;

        return Nullable.Equals(Handle, other.Handle);
    }

    /// <summary>Determines whether the specified object is an equal <see cref="TypeRef"/>.</summary>
    public override bool Equals(object? obj) => obj is TypeRef other && Equals(other);

    /// <summary>Computes a hash code consistent with <see cref="Equals(TypeRef)"/>.</summary>
    public override int GetHashCode()
    {
        if (SpecialType is GenericSemanticType gen)
            return HashCode.Combine(Kind, gen.TargetHandle);

        return IsSpecial ? HashCode.Combine(Kind, SpecialType) : HashCode.Combine(Kind, Handle);
    }

    /// <summary>Checks whether two <see cref="TypeRef"/> values are equal.</summary>
    public static bool operator ==(TypeRef left, TypeRef right) => left.Equals(right);

    /// <summary>Checks whether two <see cref="TypeRef"/> values are not equal.</summary>
    public static bool operator !=(TypeRef left, TypeRef right) => !left.Equals(right);

    /// <summary>Checks whether a resolved <see cref="TypeRef"/> references the specified <see cref="SymbolHandle"/>.</summary>
    public static bool operator ==(TypeRef left, SymbolHandle right) => left.Kind == TypeRefKind.Resolved && left.Handle == right;

    /// <summary>Checks whether a <see cref="TypeRef"/> does not resolve to the specified <see cref="SymbolHandle"/>.</summary>
    public static bool operator !=(TypeRef left, SymbolHandle right) => !(left == right);

    /// <summary>Checks whether a <see cref="SymbolHandle"/> matches a resolved <see cref="TypeRef"/>.</summary>
    public static bool operator ==(SymbolHandle left, TypeRef right) => right == left;

    /// <summary>Checks whether a <see cref="SymbolHandle"/> does not match a resolved <see cref="TypeRef"/>.</summary>
    public static bool operator !=(SymbolHandle left, TypeRef right) => !(right == left);

    /// <summary>
    /// Gets the underlying type <see cref="SymbolHandle"/> (global or nested) referenced by this <see cref="TypeRef"/>,
    /// unwrapping any aliases transitively. Returns <c>null</c> if unresolved, a special semantic type, or not a type.
    /// </summary>
    public SymbolHandle? GetType(ResolutionContext context) => context.GetType(this);

    /// <summary>
    /// Unwraps any aliases transitively, returning the underlying <see cref="TypeRef"/>.
    /// </summary>
    public TypeRef UnwrapAlias(ResolutionContext context) => context.UnwrapAlias(this);

    /// <summary>
    /// Determines whether a value of type <paramref name="source"/> is assignable to this target type,
    /// accounting for subtyping, trait conformances, indirections, variance, unions, and compile-time literals.
    /// </summary>
    /// <param name="source">The source expression type being assigned or converted.</param>
    /// <param name="context">The resolution context providing symbol and conformance metadata.</param>
    /// <returns><c>true</c> if <paramref name="source"/> is assignable to this type; otherwise, <c>false</c>.</returns>
    public bool IsAssignableFrom(TypeRef source, ResolutionContext context) =>
        IsAssignableFromCore(source, context, allowConcreteSubtypeUpcast: false);

    /// <summary>
    /// Core assignability check supporting an optional <paramref name="allowConcreteSubtypeUpcast"/> mode
    /// used inside indirections and <c>dyn</c> targets.
    /// </summary>
    private bool IsAssignableFromCore(TypeRef source, ResolutionContext context, bool allowConcreteSubtypeUpcast)
    {
        if (SpecialType is ProjectionSemanticType tProj && context.TryNormalizeAssociatedTypeProjection(tProj, out var normTarget))
            return normTarget.IsAssignableFromCore(source, context, allowConcreteSubtypeUpcast);

        if (source.SpecialType is ProjectionSemanticType sProj && context.TryNormalizeAssociatedTypeProjection(sProj, out var normSource))
            return IsAssignableFromCore(normSource, context, allowConcreteSubtypeUpcast);

        if (Equals(source))
            return AreStructuralLifetimesAssignable(this, source, invariant: false, context);

        if (context.AreTypesEqualWithActiveAssumptions(this, source))
            return true;

        if (source.IsNever(context))
            return true;

        if (IsNever(context))
            return source.IsNever(context);

        if (SpecialType is UnionSemanticType targetUnion)
        {
            if (source.SpecialType is UnionSemanticType sourceUnion)
                return sourceUnion.Variants.All(sv => targetUnion.Variants.Any(tv => tv.IsAssignableFrom(sv, context)));

            return targetUnion.Variants.Any(v => v.IsAssignableFrom(source, context));
        }

        if (SpecialType is ConformanceSemanticType targetConformance)
        {
            if (source.SpecialType is ConformanceSemanticType sourceConformance)
                return Equals(source);

            return targetConformance.TargetType.IsAssignableFrom(source, context);
        }

        if (source.SpecialType is ConformanceSemanticType srcConformance)
        {
            return IsAssignableFromCore(srcConformance.TargetType, context, allowConcreteSubtypeUpcast);
        }

        if (SpecialType is LifetimeSemanticType targetLt && source.SpecialType is LifetimeSemanticType srcLt)
            return IsLifetimeAssignable(targetLt.Lifetime, srcLt.Lifetime, invariant: false, context);

        if (SpecialType is ForallSemanticType || source.SpecialType is ForallSemanticType)
            return Inference.VarianceSolver.CheckHigherRankedSubtype(context, source, this, out _);

        if (SpecialType is DynSemanticType targetDyn)
        {
            if (targetDyn.ComposedTypes.Count > 0 || targetDyn.NegativeBounds.Count > 0 || targetDyn.AssociatedBindings.Count > 0)
            {
                var unwrappedSource = UnwrapDyn(source);
                if (!targetDyn.TargetType.IsAssignableFromCore(unwrappedSource, context, allowConcreteSubtypeUpcast))
                    return false;
                return CheckDynAdditionalBounds(targetDyn, source, context);
            }

            if (TryUnwrapIndirection(targetDyn.TargetType, out var targetDynInner, out bool targetIsPtr))
            {
                if (source.SpecialType is DynSemanticType sourceDyn)
                {
                    if (TryUnwrapIndirection(sourceDyn.TargetType, out var srcDynInner, out bool srcIsPtr))
                        return targetIsPtr == srcIsPtr && IsElementAssignableWithUnsizing(targetDynInner, srcDynInner, context);

                    return !targetIsPtr && IsElementAssignableWithUnsizing(targetDynInner, sourceDyn.TargetType, context);
                }

                if (TryUnwrapIndirection(source, out var srcPlainInner, out bool srcPlainIsPtr))
                    return targetIsPtr == srcPlainIsPtr && IsElementAssignableWithUnsizing(targetDynInner, srcPlainInner, context);

                return !targetIsPtr && IsElementAssignableWithUnsizing(targetDynInner, source, context);
            }

            if (targetDyn.TargetType.SpecialType is DynSemanticType || IsManagedToUnmanagedTraitCoercion(targetDyn.TargetType, source, context))
                return false;

            if (source.SpecialType is DynSemanticType sourceDynPlain)
                return !IsManagedToUnmanagedTraitCoercion(targetDyn.TargetType, sourceDynPlain.TargetType, context) &&
                       targetDyn.TargetType.IsAssignableFromCore(sourceDynPlain.TargetType, context, allowConcreteSubtypeUpcast);

            return targetDyn.TargetType.IsAssignableFromCore(source, context, allowConcreteSubtypeUpcast);
        }

        // Trait object upcasting & multi-bound narrowing for ReferenceSemanticType:
        // e.g. `(Display + Send)&` -> `Display&` and `Sub&'a` -> `Super&'a`.
        if (SpecialType is ReferenceSemanticType targetRefForDyn &&
            source.SpecialType is ReferenceSemanticType sourceRefForDyn &&
            targetRefForDyn.ElementType.SpecialType is DynSemanticType targetElemDyn &&
            (sourceRefForDyn.ElementType.SpecialType is DynSemanticType || targetElemDyn.ComposedTypes.Count > 0 || targetElemDyn.NegativeBounds.Count > 0 || targetElemDyn.AssociatedBindings.Count > 0))
        {
            if (targetRefForDyn.IsMutable && !sourceRefForDyn.IsMutable)
                return false;
            if (!IsLifetimeAssignable(targetRefForDyn.Lifetime, sourceRefForDyn.Lifetime, invariant: false, context))
                return false;
            if (!targetElemDyn.TargetType.IsAssignableFromCore(UnwrapDyn(sourceRefForDyn.ElementType), context, allowConcreteSubtypeUpcast: true))
                return false;

            return CheckDynAdditionalBounds(targetElemDyn, sourceRefForDyn.ElementType, context);
        }

        if (SpecialType is AliasSemanticType targetAlias)
        {
            if (targetAlias.TargetType.SpecialType is DynSemanticType targetInnerDyn)
            {
                if (targetAlias.IsMutable &&
                    ((source.SpecialType is DynSemanticType srcDynMut && TryUnwrapIndirectionMutability(srcDynMut.TargetType, out bool srcDynMutFlag) && !srcDynMutFlag) ||
                     (source.SpecialType is not DynSemanticType && TryUnwrapIndirectionMutability(source, out bool srcMutFlag) && !srcMutFlag)))
                    return false;

                if (source.SpecialType is DynSemanticType srcDyn &&
                    TryUnwrapIndirection(srcDyn.TargetType, out var srcDynInner, out bool srcIsPtr) && !srcIsPtr)
                    return targetInnerDyn.TargetType.IsAssignableFromCore(srcDynInner, context, allowConcreteSubtypeUpcast: true) &&
                           CheckDynAdditionalBounds(targetInnerDyn, srcDynInner, context);

                if (TryUnwrapIndirection(source, out var srcIndirInner, out bool srcIndirPtr) && !srcIndirPtr)
                    return targetInnerDyn.TargetType.IsAssignableFromCore(srcIndirInner, context, allowConcreteSubtypeUpcast: true) &&
                           CheckDynAdditionalBounds(targetInnerDyn, srcIndirInner, context);
            }

            if (IsNonContiguousSplitBase(this, source, context, out _))
                return false;

            if (source.SpecialType is AliasSemanticType sourceAlias)
            {
                if (targetAlias.IsMutable && !sourceAlias.IsMutable)
                    return false;
                if (!IsLifetimeAssignable(targetAlias.Lifetime, sourceAlias.Lifetime, invariant: false, context))
                    return false;
                return targetAlias.IsMutable
                    ? AreInvariantPointeeAssignable(targetAlias.TargetType, sourceAlias.TargetType, context)
                    : IsElementAssignableWithUnsizing(targetAlias.TargetType, sourceAlias.TargetType, context);
            }

            if (source.SpecialType is ReferenceSemanticType sourceRefAsAlias)
            {
                if (targetAlias.IsMutable && !sourceRefAsAlias.IsMutable)
                    return false;
                if (!IsLifetimeAssignable(targetAlias.Lifetime, sourceRefAsAlias.Lifetime, invariant: false, context))
                    return false;
                return targetAlias.IsMutable
                    ? AreInvariantPointeeAssignable(targetAlias.TargetType, sourceRefAsAlias.ElementType, context)
                    : IsElementAssignableWithUnsizing(targetAlias.TargetType, sourceRefAsAlias.ElementType, context);
            }

            return !targetAlias.IsUnsafe && IsManagedToUnmanagedTraitCoercion(targetAlias.TargetType, source, context)
                ? false
                : IsElementAssignableWithUnsizing(targetAlias.TargetType, source, context);
        }

        if (source.SpecialType is AliasSemanticType srcAlias)
            return IsAssignableFromCore(srcAlias.TargetType, context, allowConcreteSubtypeUpcast);

        // Box<Concrete, A> -> Box<Trait, A> unsized coercion (same allocation, upgrades thin ptr to fat dyn ptr).
        if (SpecialType is GenericSemanticType tBox &&
            source.SpecialType is GenericSemanticType sBox &&
            tBox.TypeArguments.Count == 2 &&
            sBox.TypeArguments.Count == 2 &&
            Handle is { } tBoxH &&
            source.Handle is { } sBoxH &&
            context.UnwrapAlias(tBoxH) == context.UnwrapAlias(sBoxH) &&
            context.GetTypeSymbol(context.UnwrapAlias(tBoxH)) is { Name.Text: "Box" } &&
            tBox.TypeArguments[1].Equals(sBox.TypeArguments[1]))
        {
            var dstInner = tBox.TypeArguments[0];
            var srcInner = sBox.TypeArguments[0];
            var dstUnwrapped = dstInner;
            while (dstUnwrapped.SpecialType is AliasSemanticType or DynSemanticType)
                dstUnwrapped = dstUnwrapped.SpecialType is AliasSemanticType al ? al.TargetType : ((DynSemanticType)dstUnwrapped.SpecialType!).TargetType;
            bool dstIsTrait = dstUnwrapped.Handle is { } dih &&
                context.GetTypeSymbol(context.UnwrapAlias(dih)) is { TypeKind: TypeKind.Trait };
            if (dstIsTrait && IsElementAssignableWithUnsizing(dstUnwrapped, srcInner, context))
                return true;
        }

        // Opaque `some Trait` values are nominal per owning callable; two different callables are distinct types.
        if (SpecialType is OpaqueSemanticType dstOpaque)
            return source.SpecialType is OpaqueSemanticType srcOp && dstOpaque.Equals(srcOp);

        // Opaque `some Trait` values can be erased into a dynamic trait target when requested explicitly.
        if (source.SpecialType is OpaqueSemanticType srcOpaque &&
            SpecialType is not OpaqueSemanticType)
        {
            var tgt = SpecialType is DynSemanticType td ? td.TargetType : this;
            if (tgt.Handle is { } th &&
                context.GetTypeSymbol(context.UnwrapAlias(th)) is { TypeKind: TypeKind.Trait } &&
                tgt.IsAssignableFromCore(srcOpaque.TargetTrait, context, allowConcreteSubtypeUpcast: true))
            {
                return true;
            }
        }

        if (SpecialType is ReferenceSemanticType targetRef)
        {
            if (source.SpecialType is ReferenceSemanticType sourceRef)
            {
                if (targetRef.IsOut != sourceRef.IsOut)
                    return false;

                if (targetRef.IsMutable && !sourceRef.IsMutable)
                    return false;

                if (!IsLifetimeAssignable(targetRef.Lifetime, sourceRef.Lifetime, invariant: false, context))
                    return false;

                if (targetRef.ElementType.SpecialType is DynSemanticType targetDynElem)
                    return targetDynElem.TargetType.IsAssignableFromCore(sourceRef.ElementType, context, allowConcreteSubtypeUpcast: true);

                if (IsNonContiguousSplitBase(this, source, context, out _))
                    return false;

                if (IsManagedToUnmanagedTraitCoercion(targetRef.ElementType, sourceRef.ElementType, context))
                    return false;

                return targetRef.IsMutable
                    ? AreInvariantPointeeAssignable(targetRef.ElementType, sourceRef.ElementType, context)
                    : IsElementAssignableWithUnsizing(targetRef.ElementType, sourceRef.ElementType, context);
            }
        }

        if (SpecialType is ManagedReferenceSemanticType targetManagedRef)
        {
            if (source.SpecialType is ManagedReferenceSemanticType sourceManagedRef)
            {
                if (targetManagedRef.IsOut != sourceManagedRef.IsOut)
                    return false;

                if (targetManagedRef.IsMutable && !sourceManagedRef.IsMutable)
                    return false;

                return targetManagedRef.IsMutable
                    ? AreInvariantPointeeAssignable(targetManagedRef.ElementType, sourceManagedRef.ElementType, context)
                    : targetManagedRef.ElementType.IsAssignableFromCore(sourceManagedRef.ElementType, context, allowConcreteSubtypeUpcast: true);
            }
        }

        if (SpecialType is PointerSemanticType targetPtr)
        {
            if (source.SpecialType is PointerSemanticType sourcePtr)
            {
                if (targetPtr.IsMutable && !sourcePtr.IsMutable)
                    return false;

                if (targetPtr.ElementType.SpecialType is DynSemanticType targetDynElem)
                    return targetDynElem.TargetType.IsAssignableFromCore(sourcePtr.ElementType, context, allowConcreteSubtypeUpcast: true);

                if (IsNonContiguousSplitBase(this, source, context, out _))
                    return false;

                return IsElementAssignableWithUnsizing(targetPtr.ElementType, sourcePtr.ElementType, context);
            }
        }

        if (SpecialType is FunctionSemanticType targetFn && source.SpecialType is FunctionSemanticType srcFn2)
        {
            if (targetFn.IsMethod != srcFn2.IsMethod)
                return AreExactCallableSignaturesEqual(targetFn.ReturnType, targetFn.ParameterTypes, srcFn2.ReturnType, srcFn2.ParameterTypes, context);

            if (targetFn.ParameterTypes.Count == srcFn2.ParameterTypes.Count &&
                targetFn.ReturnType.IsAssignableFrom(srcFn2.ReturnType, context))
            {
                bool match = true;
                for (int i = 0; i < targetFn.ParameterTypes.Count; i++)
                {
                    if (!srcFn2.ParameterTypes[i].IsAssignableFrom(targetFn.ParameterTypes[i], context))
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return true;
            }
        }

        if (Handle is { } thisHandle && context.GetTypeSymbol(thisHandle) is ISumTypeSymbol sumType && sumType.UnionConstituents.Count > 0)
        {
            return sumType.UnionConstituents.Any(c => c.IsAssignableFrom(source, context));
        }

        if (Handle is { } targetH)
        {
            var unwrappedTargetH = context.UnwrapAlias(targetH);
            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Struct, out var structH) && unwrappedTargetH == structH)
            {
                if (source.IsFunction) return true;
                if (source.Handle is { } srcH)
                {
                    var unwrappedSrcH = context.UnwrapAlias(srcH);
                    if (unwrappedSrcH == structH) return true;
                    if (IsSubtypeOf(unwrappedSrcH, structH, context)) return true;
                }
            }

            if (source.Handle is { } srcH2)
            {
                var unwrappedSrcH2 = context.UnwrapAlias(srcH2);
                if (unwrappedSrcH2 == unwrappedTargetH)
                {
                    if (SpecialType is GenericSemanticType targetGen && source.SpecialType is GenericSemanticType srcGen)
                    {
                        if (targetGen.TypeArguments.Count == srcGen.TypeArguments.Count)
                        {
                            bool match = true;
                            for (int i = 0; i < targetGen.TypeArguments.Count; i++)
                            {
                                var targetArg = targetGen.TypeArguments[i];
                                var srcArg = srcGen.TypeArguments[i];
                                var variance = GetGenericParameterVariance(unwrappedTargetH, i, context);
                                bool argMatch = variance switch
                                {
                                    GenericParameterVariance.Covariant =>
                                        targetArg.IsAssignableFrom(srcArg, context) &&
                                        IsAbiCompatibleForGenericVariance(unwrappedTargetH, targetArg, srcArg, context),
                                    GenericParameterVariance.Contravariant =>
                                        srcArg.IsAssignableFrom(targetArg, context) &&
                                        IsAbiCompatibleForGenericVariance(unwrappedTargetH, srcArg, targetArg, context),
                                    _ =>
                                        AreInvariantTypeArgsEqual(targetArg, srcArg, context)
                                };
                                if (!argMatch)
                                {
                                    match = false;
                                    break;
                                }
                            }
                            if (match) return true;
                        }
                        return false;
                    }
                    return true;
                }

                bool targetIsTrait = context.GetSymbol(unwrappedTargetH) is TypeSymbol { TypeKind: TypeKind.Trait };
                bool targetIsClass = context.GetSymbol(unwrappedTargetH) is TypeSymbol { TypeKind: TypeKind.Class };
                if ((allowConcreteSubtypeUpcast || targetIsTrait || targetIsClass) &&
                    IsSubtypeOf(unwrappedSrcH2, unwrappedTargetH, context, superGen: SpecialType as GenericSemanticType))
                {
                    return true;
                }

                if (context.HasAnyConformance(unwrappedSrcH2, unwrappedTargetH, SpecialType as GenericSemanticType)) return true;

                if (context.TryGetOrSynthesizeTransferConformance(source, unwrappedTargetH) is { } synthTransferConf)
                {
                    if (SpecialType is not GenericSemanticType tg ||
                        synthTransferConf.TraitType.SpecialType is not GenericSemanticType sg ||
                        tg.TypeArguments.Count != sg.TypeArguments.Count ||
                        (tg.TypeArguments.Count > 0 && tg.TypeArguments[0].Equals(sg.TypeArguments[0])))
                    {
                        return true;
                    }
                }

                if (context.GetGenericParameterSymbol(unwrappedSrcH2) is { } srcGp)
                {
                    bool targetIsNonInherit = context.IsNonInheritTrait(unwrappedTargetH);
                    foreach (var constraint in srcGp.Constraints)
                    {
                        if (targetIsNonInherit &&
                            constraint.Handle is { } ch &&
                            context.GetSymbol(context.UnwrapAlias(ch)) is TypeSymbol { TypeKind: not TypeKind.Trait } &&
                            !context.IsSealedConcreteType(ch))
                        {
                            continue;
                        }
                        if (IsAssignableFromCore(constraint, context, allowConcreteSubtypeUpcast))
                            return true;
                    }
                }
            }
            else if (source.SpecialType is FunctionSemanticType srcFunc &&
                     context.DiscoveredIntrinsics.TryGet(srcFunc.IsMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function, out var fnIntrinsicH))
            {
                string fnIntrinsicName = srcFunc.IsMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function;
                if (IsSubtypeOf(fnIntrinsicH, unwrappedTargetH, context, superGen: SpecialType as GenericSemanticType))
                    return true;

                var fnAsGeneric = Generic(fnIntrinsicH, fnIntrinsicName, [srcFunc.ReturnType, .. srcFunc.ParameterTypes]);
                var lookup = context.ResolveTraitConformance(fnAsGeneric, this, null, null, default);
                if (lookup.Status == ResolutionContext.ConformanceLookupStatus.Found)
                    return true;
            }
        }

        if (SpecialType is GenericSemanticType genTarget)
        {
            var genTargetH = context.UnwrapAlias(genTarget.TargetHandle);
            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Function, out var fnH) && genTargetH == fnH &&
                source.SpecialType is FunctionSemanticType srcFn)
            {
                if (srcFn.IsMethod)
                    return genTarget.TypeArguments.Count >= 1 &&
                        AreExactCallableSignaturesEqual(genTarget.TypeArguments[0], genTarget.TypeArguments.Skip(1).ToList(), srcFn.ReturnType, srcFn.ParameterTypes, context);

                if (genTarget.TypeArguments.Count == srcFn.ParameterTypes.Count + 1 &&
                    genTarget.TypeArguments[0].IsAssignableFrom(srcFn.ReturnType, context))
                {
                    bool match = true;
                    for (int i = 0; i < srcFn.ParameterTypes.Count; i++)
                    {
                        if (!srcFn.ParameterTypes[i].IsAssignableFrom(genTarget.TypeArguments[i + 1], context))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match) return true;
                }
            }
        }

        if (source.SpecialType is GenericSemanticType genSource)
        {
            var genSourceH = context.UnwrapAlias(genSource.TargetHandle);
            if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Function, out var fnH2) && genSourceH == fnH2 &&
                SpecialType is FunctionSemanticType targetFn2)
            {
                if (targetFn2.IsMethod)
                    return genSource.TypeArguments.Count >= 1 &&
                        AreExactCallableSignaturesEqual(targetFn2.ReturnType, targetFn2.ParameterTypes, genSource.TypeArguments[0], genSource.TypeArguments.Skip(1).ToList(), context);

                if (genSource.TypeArguments.Count == targetFn2.ParameterTypes.Count + 1 &&
                    targetFn2.ReturnType.IsAssignableFrom(genSource.TypeArguments[0], context))
                {
                    bool match = true;
                    for (int i = 0; i < targetFn2.ParameterTypes.Count; i++)
                    {
                        if (!targetFn2.ParameterTypes[i].IsAssignableFrom(genSource.TypeArguments[i + 1], context))
                        {
                            match = false;
                            break;
                        }
                    }
                    if (match) return true;
                }
            }
        }

        if (source.IsLiteral && source.AsLiteral is { } lit)
        {
            if (Handle is { } targetHandle)
            {
                return lit.LiteralKind switch
                {
                    CompileTimeLiteralKind.Int => IsIntegerTypeSymbol(targetHandle, context),
                    CompileTimeLiteralKind.Float => IsFloatTypeSymbol(targetHandle, context),
                    CompileTimeLiteralKind.Str => IsStringTypeSymbol(targetHandle, context),
                    CompileTimeLiteralKind.Char => IsCharTypeSymbol(targetHandle, context),
                    _ => false
                };
            }
        }

        if (IsLiteral && AsLiteral is { } targetLit)
        {
            if (source.IsLiteral && source.AsLiteral is { } srcLit)
                return targetLit.LiteralKind == srcLit.LiteralKind;

            if (source.Handle is { } srcHandle)
            {
                return targetLit.LiteralKind switch
                {
                    CompileTimeLiteralKind.Int => IsIntegerTypeSymbol(srcHandle, context),
                    CompileTimeLiteralKind.Float => IsFloatTypeSymbol(srcHandle, context),
                    CompileTimeLiteralKind.Str => IsStringTypeSymbol(srcHandle, context),
                    CompileTimeLiteralKind.Char => IsCharTypeSymbol(srcHandle, context),
                    _ => false
                };
            }
        }

        return false;
    }

    /// <summary>Checks whether two callable signatures have identical parameter counts, parameter types, and return type (including lifetimes).</summary>
    private static bool AreExactCallableSignaturesEqual(
        TypeRef returnA,
        IReadOnlyList<TypeRef> paramsA,
        TypeRef returnB,
        IReadOnlyList<TypeRef> paramsB,
        ResolutionContext? context = null)
    {
        if (paramsA.Count != paramsB.Count || !returnA.Equals(returnB))
            return false;

        if (context is not null && !AreStructuralLifetimesAssignable(returnA, returnB, invariant: true, context))
            return false;

        for (int i = 0; i < paramsA.Count; i++)
        {
            if (!paramsA[i].Equals(paramsB[i]))
                return false;
            if (context is not null && !AreStructuralLifetimesAssignable(paramsA[i], paramsB[i], invariant: true, context))
                return false;
        }

        return true;
    }

    /// <summary>Returns whether <paramref name="handle"/> resolves to a built-in integer intrinsic type.</summary>
    private static bool IsIntegerTypeSymbol(SymbolHandle handle, ResolutionContext context)
    {
        handle = context.UnwrapAlias(handle);
        return context.DiscoveredIntrinsics.TryGetKind(handle, out var kind) && KnownIntrinsics.IsIntegerKind(kind);
    }

    /// <summary>Returns whether <paramref name="handle"/> resolves to a built-in floating-point intrinsic type.</summary>
    private static bool IsFloatTypeSymbol(SymbolHandle handle, ResolutionContext context)
    {
        handle = context.UnwrapAlias(handle);
        return context.DiscoveredIntrinsics.TryGetKind(handle, out var kind) && KnownIntrinsics.IsFloatKind(kind);
    }

    /// <summary>Returns whether <paramref name="handle"/> resolves to the intrinsic <c>Str</c> type.</summary>
    private static bool IsStringTypeSymbol(SymbolHandle handle, ResolutionContext context)
    {
        handle = context.UnwrapAlias(handle);
        return context.DiscoveredIntrinsics.TryGetKind(handle, out var kind) && kind == IntrinsicTypeKind.Str;
    }

    /// <summary>Returns whether <paramref name="handle"/> resolves to the intrinsic <c>Char</c> type.</summary>
    private static bool IsCharTypeSymbol(SymbolHandle handle, ResolutionContext context)
    {
        handle = context.UnwrapAlias(handle);
        return context.DiscoveredIntrinsics.TryGetKind(handle, out var kind) && kind == IntrinsicTypeKind.Char;
    }

    /// <summary>
    /// Determines whether <paramref name="subHandle"/> inherits from or implements <paramref name="superHandle"/>,
    /// respecting non-inherited trait rules and optional generic type arguments.
    /// </summary>
    internal static bool IsSubtypeOf(SymbolHandle subHandle, SymbolHandle superHandle, ResolutionContext context, HashSet<SymbolHandle>? visited = null, GenericSemanticType? superGen = null, bool isInheritedBase = false)
    {
        subHandle = context.UnwrapAlias(subHandle);
        superHandle = context.UnwrapAlias(superHandle);
        if (isInheritedBase && context.IsNonInheritTrait(superHandle))
            return false;

        if (subHandle == superHandle)
            return true;

        if (context.GetSymbol(subHandle) is not TypeSymbol { BaseTypes: { Count: > 0 } bases })
            return false;

        if (visited is not null && !visited.Add(subHandle))
            return false;

        // First pass: check direct bases without allocating visited set or recursing.
        bool anyNeedRecurse = false;
        for (int i = 0; i < bases.Count; i++)
        {
            var b = bases[i];
            if (b.Handle is not { } bHandle)
                continue;

            var unwrappedBHandle = context.UnwrapAlias(bHandle);
            if (unwrappedBHandle == superHandle)
            {
                if (isInheritedBase && context.IsNonInheritTrait(superHandle))
                    continue;

                if (superGen is not null && b.SpecialType is GenericSemanticType baseGen)
                {
                    if (superGen.TypeArguments.Count == baseGen.TypeArguments.Count)
                    {
                        bool match = true;
                        for (int j = 0; j < superGen.TypeArguments.Count; j++)
                        {
                            if (!superGen.TypeArguments[j].IsAssignableFrom(baseGen.TypeArguments[j], context))
                            {
                                match = false;
                                break;
                            }
                        }
                        if (match) return true;
                    }
                    continue;
                }
                return true;
            }

            if (!anyNeedRecurse && context.GetSymbol(unwrappedBHandle) is TypeSymbol { BaseTypes.Count: > 0 })
                anyNeedRecurse = true;
        }

        if (!anyNeedRecurse)
            return false;

        if (visited is null)
            visited = [subHandle];

        for (int i = 0; i < bases.Count; i++)
        {
            var b = bases[i];
            if (b.Handle is not { } bHandle)
                continue;

            var unwrappedBHandle = context.UnwrapAlias(bHandle);
            if (unwrappedBHandle == superHandle)
                continue;

            if (context.GetSymbol(unwrappedBHandle) is not TypeSymbol { TypeKind: var bKind, BaseTypes.Count: > 0 })
                continue;

            bool nextInherited = isInheritedBase || bKind != TypeKind.Trait;
            if (IsSubtypeOf(unwrappedBHandle, superHandle, context, visited, superGen, nextInherited))
                return true;
        }

        return false;
    }

    /// <summary>Unwraps one level of alias, reference, or pointer indirection and indicates whether it is a raw pointer.</summary>
    private static bool TryUnwrapIndirection(TypeRef type, out TypeRef element, out bool isPointer)
    {
        if (type.SpecialType is AliasSemanticType alias)
        {
            element = alias.TargetType;
            isPointer = false;
            return true;
        }

        if (type.SpecialType is ReferenceSemanticType rf)
        {
            element = rf.ElementType;
            isPointer = false;
            return true;
        }

        if (type.SpecialType is PointerSemanticType ptr)
        {
            element = ptr.ElementType;
            isPointer = true;
            return true;
        }

        element = default;
        isPointer = false;
        return false;
    }

    /// <summary>Extracts the mutability flag if <paramref name="type"/> is an alias, reference, or pointer indirection.</summary>
    private static bool TryUnwrapIndirectionMutability(TypeRef type, out bool isMutable)
    {
        if (type.SpecialType is AliasSemanticType al)
        {
            isMutable = al.IsMutable;
            return true;
        }
        if (type.SpecialType is ReferenceSemanticType rf)
        {
            isMutable = rf.IsMutable;
            return true;
        }
        if (type.SpecialType is PointerSemanticType pt)
        {
            isMutable = pt.IsMutable;
            return true;
        }
        isMutable = false;
        return false;
    }

    private static GenericParameterVariance GetGenericParameterVariance(SymbolHandle ownerHandle, int index, ResolutionContext context)
    {
        var ownerSym = context.GetSymbol(ownerHandle);
        IReadOnlyList<SymbolHandle> gpHandles = ownerSym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            _ => []
        };
        if ((uint)index >= (uint)gpHandles.Count)
            return GenericParameterVariance.Invariant;
        var gp = context.GetGenericParameterSymbol(gpHandles[index]);
        if (gp is null)
            return GenericParameterVariance.Invariant;
        if (gp.ParameterKind == GenericParameterKind.Lifetime && gp.Variance == GenericParameterVariance.Invariant)
            return Inference.VarianceSolver.GetInferredLifetimeVariance(context, ownerHandle, index);
        return gp.Variance;
    }

    private static bool IsAbiCompatibleForGenericVariance(SymbolHandle ownerHandle, TypeRef targetArg, TypeRef srcArg, ResolutionContext context)
    {
        if (targetArg.Equals(srcArg) || targetArg.Kind == TypeRefKind.Never || srcArg.Kind == TypeRefKind.Never)
            return true;

        if (targetArg.SpecialType is LifetimeSemanticType && srcArg.SpecialType is LifetimeSemanticType)
            return true;

        var t = UnwrapDyn(targetArg);
        var s = UnwrapDyn(srcArg);
        if (t.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType &&
            s.SpecialType is ReferenceSemanticType or ManagedReferenceSemanticType or PointerSemanticType)
        {
            return true;
        }

        bool targetIsTrait = targetArg.SpecialType is DynSemanticType ||
            (t.Handle is { } th && context.GetTypeSymbol(context.UnwrapAlias(th)) is { TypeKind: TypeKind.Trait });
        if (targetIsTrait)
            return true;

        bool targetIsClass = t.Handle is { } tch && context.GetTypeSymbol(context.UnwrapAlias(tch)) is { TypeKind: TypeKind.Class };
        bool srcIsClass = s.Handle is { } sch && context.GetTypeSymbol(context.UnwrapAlias(sch)) is { TypeKind: TypeKind.Class };
        if (targetIsClass && srcIsClass)
            return true;

        return false;
    }

    /// <summary>Checks lifetime assignability between structurally equal <see cref="TypeRef"/> values with variance rules.</summary>
    private static bool AreStructuralLifetimesAssignable(TypeRef target, TypeRef source, bool invariant, ResolutionContext context)
    {
        if (target.SpecialType is LifetimeSemanticType tLt && source.SpecialType is LifetimeSemanticType sLt)
            return IsLifetimeAssignable(tLt.Lifetime, sLt.Lifetime, invariant, context);

        if (target.SpecialType is ReferenceSemanticType tRef && source.SpecialType is ReferenceSemanticType sRef)
        {
            return IsLifetimeAssignable(tRef.Lifetime, sRef.Lifetime, invariant, context) &&
                   AreStructuralLifetimesAssignable(tRef.ElementType, sRef.ElementType, invariant || tRef.IsMutable, context);
        }

        if (target.SpecialType is AliasSemanticType tAl && source.SpecialType is AliasSemanticType sAl)
        {
            return (tAl.IsUnsafe || IsLifetimeAssignable(tAl.Lifetime, sAl.Lifetime, invariant, context)) &&
                   AreStructuralLifetimesAssignable(tAl.TargetType, sAl.TargetType, invariant || tAl.IsMutable, context);
        }

        if (target.SpecialType is PointerSemanticType tPtr && source.SpecialType is PointerSemanticType sPtr)
            return AreStructuralLifetimesAssignable(tPtr.ElementType, sPtr.ElementType, invariant || tPtr.IsMutable, context);

        if (target.SpecialType is OptionalSemanticType tOpt && source.SpecialType is OptionalSemanticType sOpt)
            return AreStructuralLifetimesAssignable(tOpt.ElementType, sOpt.ElementType, invariant, context);

        if (target.SpecialType is SliceSemanticType tSl && source.SpecialType is SliceSemanticType sSl)
            return AreStructuralLifetimesAssignable(tSl.ElementType, sSl.ElementType, invariant, context);

        if (target.SpecialType is ArraySemanticType tArr && source.SpecialType is ArraySemanticType sArr)
            return AreStructuralLifetimesAssignable(tArr.ElementType, sArr.ElementType, invariant, context);

        if (target.SpecialType is DynSemanticType tDyn && source.SpecialType is DynSemanticType sDyn)
            return AreStructuralLifetimesAssignable(tDyn.TargetType, sDyn.TargetType, invariant, context);

        if (target.SpecialType is TupleSemanticType tTup && source.SpecialType is TupleSemanticType sTup && tTup.Elements.Count == sTup.Elements.Count)
        {
            for (int i = 0; i < tTup.Elements.Count; i++)
            {
                if (!AreStructuralLifetimesAssignable(tTup.Elements[i].Type, sTup.Elements[i].Type, invariant, context))
                    return false;
            }
            return true;
        }

        if (target.SpecialType is GenericSemanticType tGen && source.SpecialType is GenericSemanticType sGen && tGen.TypeArguments.Count == sGen.TypeArguments.Count)
        {
            var ownerH = target.Handle is { } th ? context.UnwrapAlias(th) : default;
            for (int i = 0; i < tGen.TypeArguments.Count; i++)
            {
                var variance = ownerH != default
                    ? GetGenericParameterVariance(ownerH, i, context)
                    : GenericParameterVariance.Invariant;
                bool ok = variance switch
                {
                    GenericParameterVariance.Covariant =>
                        AreStructuralLifetimesAssignable(tGen.TypeArguments[i], sGen.TypeArguments[i], invariant, context),
                    GenericParameterVariance.Contravariant =>
                        AreStructuralLifetimesAssignable(sGen.TypeArguments[i], tGen.TypeArguments[i], invariant, context),
                    _ =>
                        AreStructuralLifetimesAssignable(tGen.TypeArguments[i], sGen.TypeArguments[i], invariant: true, context)
                };
                if (!ok)
                    return false;
            }
            return true;
        }

        if (target.SpecialType is FunctionSemanticType tFn && source.SpecialType is FunctionSemanticType sFn && tFn.ParameterTypes.Count == sFn.ParameterTypes.Count)
        {
            bool fnInv = invariant || tFn.IsMethod || sFn.IsMethod;
            if (!AreStructuralLifetimesAssignable(tFn.ReturnType, sFn.ReturnType, fnInv, context))
                return false;
            for (int i = 0; i < tFn.ParameterTypes.Count; i++)
            {
                if (!AreStructuralLifetimesAssignable(sFn.ParameterTypes[i], tFn.ParameterTypes[i], fnInv, context))
                    return false;
            }
            return true;
        }

        if (target.SpecialType is ProjectionSemanticType tProj && source.SpecialType is ProjectionSemanticType sProj && tProj.TypeArguments.Count == sProj.TypeArguments.Count)
        {
            if (!AreStructuralLifetimesAssignable(tProj.ReceiverType, sProj.ReceiverType, invariant, context))
                return false;
            for (int i = 0; i < tProj.TypeArguments.Count; i++)
            {
                if (!AreStructuralLifetimesAssignable(tProj.TypeArguments[i], sProj.TypeArguments[i], invariant: true, context))
                    return false;
            }
            return true;
        }

        return true;
    }

    /// <summary>Checks whether a source lifetime satisfies a target lifetime slot under covariance or invariance.</summary>
    private static bool IsLifetimeAssignable(LifetimeRef targetLt, LifetimeRef sourceLt, bool invariant, ResolutionContext context)
    {
        if (targetLt.Kind is LifetimeKind.None or LifetimeKind.Inferred or LifetimeKind.Elided)
            return true;

        if (sourceLt.Kind is LifetimeKind.None or LifetimeKind.Inferred)
            return true;

        if (invariant)
            return context.LifetimeOutlives(sourceLt, targetLt) && context.LifetimeOutlives(targetLt, sourceLt);

        return context.LifetimeOutlives(sourceLt, targetLt);
    }

    /// <summary>Checks mutable pointee assignability where embedded lifetimes remain invariant.</summary>
    private static bool AreInvariantTypeArgsEqual(TypeRef target, TypeRef source, ResolutionContext context)
    {
        if (target.Equals(source))
            return true;
        if (target.Kind != source.Kind)
            return false;
        if (target.Handle is { } th && source.Handle is { } sh && context.UnwrapAlias(th) != context.UnwrapAlias(sh))
            return false;
        if (target.SpecialType is ReferenceSemanticType tr && source.SpecialType is ReferenceSemanticType sr)
            return tr.IsMutable == sr.IsMutable &&
                   IsLifetimeAssignable(tr.Lifetime, sr.Lifetime, invariant: true, context) &&
                   AreInvariantTypeArgsEqual(tr.ElementType, sr.ElementType, context);
        if (target.SpecialType is PointerSemanticType tp && source.SpecialType is PointerSemanticType sp)
            return tp.IsMutable == sp.IsMutable && AreInvariantTypeArgsEqual(tp.ElementType, sp.ElementType, context);
        if (target.SpecialType is GenericSemanticType tg && source.SpecialType is GenericSemanticType sg)
        {
            if (tg.TargetHandle != sg.TargetHandle || tg.TypeArguments.Count != sg.TypeArguments.Count)
                return false;
            for (int i = 0; i < tg.TypeArguments.Count; i++)
                if (!AreInvariantTypeArgsEqual(tg.TypeArguments[i], sg.TypeArguments[i], context))
                    return false;
            return true;
        }
        return false;
    }

    private static bool AreInvariantPointeeAssignable(TypeRef targetElem, TypeRef sourceElem, ResolutionContext context)
    {
        if (targetElem.SpecialType is GenericSemanticType tg && sourceElem.SpecialType is GenericSemanticType sg &&
            context.UnwrapAlias(tg.TargetHandle) == context.UnwrapAlias(sg.TargetHandle))
        {
            return AreInvariantTypeArgsEqual(targetElem, sourceElem, context);
        }

        if (!IsElementAssignableWithUnsizing(targetElem, sourceElem, context))
            return false;

        return !targetElem.Equals(sourceElem) ||
               AreStructuralLifetimesAssignable(targetElem, sourceElem, invariant: true, context);
    }

    /// <summary>Returns whether converting <paramref name="sourceElem"/> to <paramref name="targetElem"/> would coerce a managed type into an unmanaged trait reference/dyn.</summary>
    private static bool IsManagedToUnmanagedTraitCoercion(TypeRef targetElem, TypeRef sourceElem, ResolutionContext context)
    {
        if (targetElem.IsError || targetElem.IsUnresolved || sourceElem.IsError || sourceElem.IsUnresolved)
            return false;

        if (!DeclarationResolutionPass.IsManagedType(context, sourceElem))
            return false;

        if (targetElem.Handle is not { } th)
            return false;

        var unwrapped = context.UnwrapAlias(th);
        return context.GetSymbol(unwrapped) switch
        {
            TypeSymbol ts => ts.TypeKind == TypeKind.Trait && !ts.Flags.HasFlag(TypeFlags.Managed),
            _ => false
        };
    }

    /// <summary>Checks element assignability inside indirections, allowing concrete subtype upcasts and unsizing coercion.</summary>
    private static bool IsElementAssignableWithUnsizing(TypeRef targetElem, TypeRef sourceElem, ResolutionContext context)
    {
        if (targetElem.IsAssignableFromCore(sourceElem, context, allowConcreteSubtypeUpcast: true))
            return true;

        return IsUnsizingCompatible(targetElem, sourceElem, context);
    }

    /// <summary>
    /// Determines whether <paramref name="source"/> can unsize into <paramref name="target"/>
    /// (for example, fixed-size arrays to slices or structs with an unsizable tail field).
    /// </summary>
    private static bool IsUnsizingCompatible(TypeRef target, TypeRef source, ResolutionContext context)
    {
        if (target.SpecialType is SliceSemanticType targetSlice && source.SpecialType is ArraySemanticType sourceArr)
            return targetSlice.Dimension == sourceArr.Dimension && targetSlice.ElementType.Equals(sourceArr.ElementType);

        if (target.SpecialType is DynSemanticType dynInner)
            return IsElementAssignableWithUnsizing(dynInner.TargetType, source, context) &&
                   CheckDynAdditionalBounds(dynInner, source, context);

        if (target.SpecialType is GenericSemanticType tGen && source.SpecialType is GenericSemanticType sGen)
        {
            var tHandle = context.UnwrapAlias(tGen.TargetHandle);
            if (tHandle != context.UnwrapAlias(sGen.TargetHandle) || tGen.TypeArguments.Count != sGen.TypeArguments.Count)
                return false;

            IReadOnlyList<SymbolHandle> gpHandles = context.GetSymbol(tHandle) switch
            {
                TypeSymbol ts => ts.GenericParameters,
                _ => []
            };
            if (gpHandles.Count == 0)
                return false;

            var allFields = Maho.Resolution.Ownership.OwnershipTypeClassifier.GetAllStructFields(context, tHandle);
            if (allFields.Count == 0)
                return false;

            var tSubs = new Dictionary<SymbolHandle, TypeRef>();
            var sSubs = new Dictionary<SymbolHandle, TypeRef>();
            for (int i = 0; i < gpHandles.Count && i < tGen.TypeArguments.Count; i++)
            {
                tSubs[gpHandles[i]] = tGen.TypeArguments[i];
                sSubs[gpHandles[i]] = sGen.TypeArguments[i];
            }

            for (int fIdx = 0; fIdx < allFields.Count; fIdx++)
            {
                var field = context.GetFieldSymbol(allFields[fIdx]);
                if (field is null)
                    return false;

                var tFieldType = field.Type.Substitute(tSubs);
                var sFieldType = field.Type.Substitute(sSubs);

                if (fIdx < allFields.Count - 1)
                {
                    if (!tFieldType.Equals(sFieldType))
                        return false;
                }
                else
                {
                    if (tFieldType.IsSized(context))
                        return false;
                    if (!tFieldType.Equals(sFieldType) && !IsUnsizingCompatible(tFieldType, sFieldType, context))
                        return false;
                }
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Detects whether an indirection conversion from <paramref name="source"/> to <paramref name="target"/>
    /// targets a non-contiguous split base type without an explicit <c>dyn</c> fat pointer/reference.
    /// </summary>
    public static bool IsNonContiguousSplitBase(TypeRef target, TypeRef source, ResolutionContext context, out string? baseName)
    {
        baseName = null;
        if (HasExplicitDyn(target))
            return false;

        TypeRef targetElem;
        TypeRef sourceElem;

        if (target.SpecialType is ReferenceSemanticType targetRef && source.SpecialType is ReferenceSemanticType sourceRef)
        {
            targetElem = targetRef.ElementType;
            sourceElem = sourceRef.ElementType;
        }
        else if (target.SpecialType is PointerSemanticType targetPtr && source.SpecialType is PointerSemanticType sourcePtr)
        {
            targetElem = targetPtr.ElementType;
            sourceElem = sourcePtr.ElementType;
        }
        else if (target.SpecialType is AliasSemanticType targetAlias)
        {
            targetElem = targetAlias.TargetType;
            sourceElem = source.SpecialType switch
            {
                AliasSemanticType srcAlias => srcAlias.TargetType,
                ReferenceSemanticType srcAliasRef => srcAliasRef.ElementType,
                _ => source
            };
        }
        else
            return false;

        if (targetElem.IsDyn)
            return false;

        if (targetElem.Handle is { } targetHandle && sourceElem.Handle is { } sourceHandle)
        {
            targetHandle = context.UnwrapAlias(targetHandle);
            sourceHandle = context.UnwrapAlias(sourceHandle);

            if (targetHandle != sourceHandle && IsSubtypeOf(sourceHandle, targetHandle, context))
            {
                if (!TypeContiguityAnalyzer.IsBaseContiguous(sourceHandle, targetHandle, context))
                {
                    baseName = context.GetTypeSymbol(targetHandle)?.Name.Text ?? "Base";
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// <summary>
    /// Recursively substitutes generic type and lifetime parameters in this <see cref="TypeRef"/>
    /// using the mappings in <paramref name="typeArgs"/>, optionally replacing <c>self</c> with <paramref name="selfReplacement"/>
    /// and normalizing associated type projections via <paramref name="context"/>.
    /// </summary>
    public TypeRef Substitute(Dictionary<SymbolHandle, TypeRef> typeArgs, TypeRef? selfReplacement = null, ResolutionContext? context = null)
    {
        if (typeArgs.Count == 0 && selfReplacement is null && context is null)
            return this;

        return TransformTypeRef(
            mapLeaf: null,
            tupleFlattenArgs: typeArgs,
            context: context,
            selfReplacement: selfReplacement);
    }

    /// <summary>Replaces all <see cref="SelfSemanticType"/> occurrences with <paramref name="replacement"/>.</summary>
    internal TypeRef SubstituteSelf(TypeRef replacement, ResolutionContext? context = null) =>
        TransformTypeRef(
            mapLeaf: null,
            tupleFlattenArgs: null,
            context: context,
            selfReplacement: replacement);

    /// <summary>Replaces <see cref="DerivedSelfSemanticType"/> placeholders originating from <paramref name="originBaseHandle"/> with <paramref name="replacement"/>.</summary>
    internal TypeRef SubstituteDerivedSelf(SymbolHandle originBaseHandle, TypeRef replacement) =>
        TransformTypeRef(
            leaf => leaf.SpecialType is DerivedSelfSemanticType derived && derived.BaseTypeHandle == originBaseHandle
                ? replacement
                : null,
            tupleFlattenArgs: null,
            context: null);

    private static bool SameNode(TypeRef a, TypeRef b)
        => a.Kind == b.Kind && a.Handle == b.Handle && ReferenceEquals(a.SpecialType, b.SpecialType);

    /// <summary>Recursively transforms this <see cref="TypeRef"/> with copy-on-write semantics (zero allocations when unchanged).</summary>
    private TypeRef TransformTypeRef(
        Func<TypeRef, TypeRef?>? mapLeaf,
        Dictionary<SymbolHandle, TypeRef>? tupleFlattenArgs,
        ResolutionContext? context = null,
        TypeRef? selfReplacement = null)
    {
        if (mapLeaf is not null)
        {
            if (mapLeaf(this) is { } direct)
                return direct;
        }
        else
        {
            if (selfReplacement is { } sr && SpecialType is SelfSemanticType)
                return sr;
            if (tupleFlattenArgs is { Count: > 0 } && Handle is { } lh && tupleFlattenArgs.TryGetValue(lh, out var substituted))
                return substituted;
        }

        if (SpecialType is null)
            return this;

        if (SpecialType is OptionalSemanticType o)
        {
            var elem = o.ElementType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(elem, o.ElementType) ? this : Optional(elem, Handle);
        }

        if (SpecialType is UnionSemanticType u)
        {
            List<TypeRef>? newVariants = null;
            for (int i = 0; i < u.Variants.Count; i++)
            {
                var orig = u.Variants[i];
                var v = orig.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                if (newVariants is null && !SameNode(v, orig))
                {
                    newVariants = new List<TypeRef>(u.Variants.Count);
                    for (int j = 0; j < i; j++) newVariants.Add(u.Variants[j]);
                }
                newVariants?.Add(v);
            }
            return newVariants is null ? this : Union(newVariants, u.IsUntagged);
        }

        if (SpecialType is PointerSemanticType p)
        {
            var elem = p.ElementType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            if (SameNode(elem, p.ElementType))
                return this;
            return elem.SpecialType is DynSemanticType d
                ? Dyn(Pointer(d.TargetType, p.IsMutable), d.IsExplicitDyn)
                : Pointer(elem, p.IsMutable);
        }

        if (SpecialType is ReferenceSemanticType r)
        {
            var elem = r.ElementType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            var lt = SubstituteLifetime(r.Lifetime, tupleFlattenArgs);
            if (SameNode(elem, r.ElementType) && lt.Equals(r.Lifetime))
                return this;
            return elem.SpecialType is DynSemanticType d
                ? Dyn(Reference(d.TargetType, r.IsMutable, lt, isOut: r.IsOut), d.IsExplicitDyn)
                : Reference(elem, r.IsMutable, lt, isOut: r.IsOut);
        }

        if (SpecialType is ManagedReferenceSemanticType mr)
        {
            var elem = mr.ElementType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(elem, mr.ElementType) ? this : ManagedReference(elem, mr.IsMutable, isOut: mr.IsOut);
        }

        if (SpecialType is AliasSemanticType al)
        {
            var target = al.TargetType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            var lt = SubstituteLifetime(al.Lifetime, tupleFlattenArgs);
            if (SameNode(target, al.TargetType) && lt.Equals(al.Lifetime))
                return this;
            return target.SpecialType is DynSemanticType d
                ? Dyn(Alias(d.TargetType, al.IsMutable, al.IsUnsafe, lt, al.IsRValue, al.IsOut), d.IsExplicitDyn)
                : Alias(target, al.IsMutable, al.IsUnsafe, lt, al.IsRValue, al.IsOut);
        }

        if (SpecialType is LifetimeSemanticType ltSem)
        {
            var lt = SubstituteLifetime(ltSem.Lifetime, tupleFlattenArgs);
            return lt.Equals(ltSem.Lifetime) ? this : Lifetime(lt);
        }

        if (SpecialType is SliceSemanticType s)
        {
            var elem = s.ElementType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(elem, s.ElementType) ? this : Slice(elem, s.Dimension, Handle);
        }

        if (SpecialType is ArraySemanticType a)
        {
            var elem = a.ElementType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(elem, a.ElementType) ? this : Array(elem, a.Sizes, Handle);
        }

        if (SpecialType is ForallSemanticType fa)
        {
            var inner = fa.InnerType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(inner, fa.InnerType) ? this : Forall(fa.BoundLifetimeCount, inner);
        }

        if (SpecialType is DynSemanticType dyn)
        {
            var target = dyn.TargetType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            if (dyn.ComposedTypes.Count == 0 && dyn.NegativeBounds.Count == 0 && dyn.AssociatedBindings.Count == 0)
                return SameNode(target, dyn.TargetType) ? this : Dyn(target, dyn.IsExplicitDyn);

            bool changed = !SameNode(target, dyn.TargetType);
            var newComposed = new List<TypeRef>(dyn.ComposedTypes.Count);
            for (int i = 0; i < dyn.ComposedTypes.Count; i++)
            {
                var c = dyn.ComposedTypes[i].TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                if (!SameNode(c, dyn.ComposedTypes[i])) changed = true;
                newComposed.Add(c);
            }
            var newNeg = new List<TypeRef>(dyn.NegativeBounds.Count);
            for (int i = 0; i < dyn.NegativeBounds.Count; i++)
            {
                var n = dyn.NegativeBounds[i].TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                if (!SameNode(n, dyn.NegativeBounds[i])) changed = true;
                newNeg.Add(n);
            }
            var newBindings = new List<AssociatedTypeBinding>(dyn.AssociatedBindings.Count);
            for (int i = 0; i < dyn.AssociatedBindings.Count; i++)
            {
                var bt = dyn.AssociatedBindings[i].Type.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                if (!SameNode(bt, dyn.AssociatedBindings[i].Type)) changed = true;
                newBindings.Add(new AssociatedTypeBinding(dyn.AssociatedBindings[i].Name, bt));
            }
            return changed ? Dyn(target, newComposed, newNeg, newBindings, dyn.IsExplicitDyn) : this;
        }

        if (SpecialType is OpaqueSemanticType op)
        {
            var target = op.TargetTrait.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(target, op.TargetTrait) ? this : Opaque(target, op.OwnerCallable);
        }

        if (SpecialType is ConformanceSemanticType conf)
        {
            var target = conf.TargetType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(target, conf.TargetType) ? this : Conformance(target, conf.Conformance);
        }

        if (SpecialType is TupleSemanticType t)
        {
            List<TupleElement>? newElements = null;
            for (int i = 0; i < t.Elements.Count; i++)
            {
                var elem = t.Elements[i];
                var sub = elem.Type.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                bool flatten = tupleFlattenArgs is not null &&
                               sub.SpecialType is TupleSemanticType subTuple &&
                               elem.Type.Handle is { } eh &&
                               tupleFlattenArgs.ContainsKey(eh);
                if (newElements is null && (flatten || !SameNode(sub, elem.Type)))
                {
                    newElements = new List<TupleElement>(t.Elements.Count);
                    for (int j = 0; j < i; j++) newElements.Add(t.Elements[j]);
                }
                if (newElements is not null)
                {
                    if (flatten && sub.SpecialType is TupleSemanticType ft)
                        newElements.AddRange(ft.Elements);
                    else
                        newElements.Add(new TupleElement(sub, elem.Name));
                }
            }
            return newElements is null ? this : Tuple(newElements, Handle);
        }

        if (SpecialType is UntaggedSemanticType untagged)
        {
            var inner = untagged.InnerType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            return SameNode(inner, untagged.InnerType) ? this : Untagged(inner);
        }

        if (SpecialType is GenericSemanticType gen)
        {
            List<TypeRef>? newArgs = null;
            for (int i = 0; i < gen.TypeArguments.Count; i++)
            {
                var orig = gen.TypeArguments[i];
                var sub = orig.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                if (newArgs is null && !SameNode(sub, orig))
                {
                    newArgs = new List<TypeRef>(gen.TypeArguments.Count);
                    for (int j = 0; j < i; j++) newArgs.Add(gen.TypeArguments[j]);
                }
                newArgs?.Add(sub);
            }
            return newArgs is null ? this : Generic(gen.TargetHandle, gen.TargetName, newArgs);
        }

        if (SpecialType is FunctionSemanticType fn)
        {
            var newRet = fn.ReturnType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            List<TypeRef>? newParams = null;
            for (int i = 0; i < fn.ParameterTypes.Count; i++)
            {
                var orig = fn.ParameterTypes[i];
                var sub = orig.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                if (newParams is null && !SameNode(sub, orig))
                {
                    newParams = new List<TypeRef>(fn.ParameterTypes.Count);
                    for (int j = 0; j < i; j++) newParams.Add(fn.ParameterTypes[j]);
                }
                newParams?.Add(sub);
            }
            if (newParams is null && SameNode(newRet, fn.ReturnType))
                return this;
            return new TypeRef(TypeRefKind.Function, null, new FunctionSemanticType(
                newRet,
                newParams ?? fn.ParameterTypes,
                fn.IsMethod));
        }

        if (SpecialType is ProjectionSemanticType proj)
        {
            var newRecv = proj.ReceiverType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            var newIfaceType = proj.TraitType?.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            List<TypeRef>? newArgs = null;
            for (int i = 0; i < proj.TypeArguments.Count; i++)
            {
                var orig = proj.TypeArguments[i];
                var sub = orig.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
                if (newArgs is null && !SameNode(sub, orig))
                {
                    newArgs = new List<TypeRef>(proj.TypeArguments.Count);
                    for (int j = 0; j < i; j++) newArgs.Add(proj.TypeArguments[j]);
                }
                newArgs?.Add(sub);
            }
            bool unchanged = SameNode(newRecv, proj.ReceiverType) &&
                             (newIfaceType is null && proj.TraitType is null ||
                              (newIfaceType is { } ni && proj.TraitType is { } pi && SameNode(ni, pi))) &&
                             newArgs is null;
            if (unchanged && context is null)
                return this;
            var rebuilt = unchanged ? proj : new ProjectionSemanticType(newRecv, proj.TraitHandle, newIfaceType, proj.AssociatedTypeHandle, newArgs ?? proj.TypeArguments);
            if (context is not null && context.TryNormalizeAssociatedTypeProjection(rebuilt, out var normalized))
                return normalized;
            return unchanged ? this : Projection(newRecv, proj.TraitHandle, newIfaceType, proj.AssociatedTypeHandle, newArgs ?? proj.TypeArguments);
        }

        if (SpecialType is PackIndexSemanticType packIdx)
        {
            var newPack = packIdx.PackType.TransformTypeRef(mapLeaf, tupleFlattenArgs, context, selfReplacement);
            int? resolvedConstIdx = packIdx.ConstantIndex;
            SymbolHandle? newIdxParamH = packIdx.IndexParamHandle;
            string newIdxDisplay = packIdx.IndexDisplay;

            if (resolvedConstIdx is null &&
                packIdx.IndexParamHandle is { } idxGpH &&
                tupleFlattenArgs is not null &&
                tupleFlattenArgs.TryGetValue(idxGpH, out var mappedIdx))
            {
                if (mappedIdx.SpecialType is CompileTimeLiteralType lit &&
                    lit.LiteralKind == CompileTimeLiteralKind.Int &&
                    long.TryParse(lit.RawText, out long parsedLong) &&
                    parsedLong >= int.MinValue &&
                    parsedLong <= int.MaxValue)
                {
                    resolvedConstIdx = (int)parsedLong;
                    newIdxParamH = null;
                    newIdxDisplay = lit.RawText ?? newIdxDisplay;
                }
                else
                {
                    newIdxParamH = mappedIdx.Handle;
                    newIdxDisplay = mappedIdx.ToString();
                }
            }

            if (newPack.SpecialType is TupleSemanticType tup && resolvedConstIdx is { } ci)
            {
                return ci >= 0 && ci < tup.Elements.Count ? tup.Elements[ci].Type : Error;
            }

            if (SameNode(newPack, packIdx.PackType) && resolvedConstIdx == packIdx.ConstantIndex && newIdxParamH == packIdx.IndexParamHandle)
                return this;
            return PackIndex(newPack, resolvedConstIdx, newIdxParamH, packIdx.IndexExpression, newIdxDisplay);
        }

        return this;
    }

    /// <summary>Returns a concise debug string representation of this <see cref="TypeRef"/>.</summary>
    public override string ToString() => Kind switch
    {
        TypeRefKind.Resolved => Handle.ToString() ?? "Resolved",
        TypeRefKind.Inferred => "var",
        TypeRefKind.TypeVar => $"?T{TypeVarId}",
        TypeRefKind.Never => "Never",
        TypeRefKind.Error => "<error>",
        TypeRefKind.Literal => SpecialType?.ToString() ?? "<literal>",
        TypeRefKind.Pointer or TypeRefKind.Reference or TypeRefKind.ManagedReference or TypeRefKind.Slice or
        TypeRefKind.Array or TypeRefKind.Optional or TypeRefKind.Tuple or
        TypeRefKind.Union or TypeRefKind.Untagged or TypeRefKind.Dyn or TypeRefKind.Opaque or TypeRefKind.Function or TypeRefKind.Alias or TypeRefKind.Lifetime or TypeRefKind.PackIndex or TypeRefKind.Self or TypeRefKind.AssociatedTypeProjection => SpecialType?.ToString() ?? Kind.ToString(),
        _ => "<unresolved>"
    };

    /// <summary>Formats this <see cref="TypeRef"/> as a human-readable type name for diagnostics and display.</summary>
    public string ToDisplayString(ResolutionContext? context = null)
    {
        if (Kind == TypeRefKind.Never)
            return "Never";

        if (context is not null && Kind == TypeRefKind.Resolved && SpecialType is null && Handle is { } handle)
        {
            if (context.GetTypeSymbol(handle) is { } typeSym)
            {
                return typeSym.SynthesizedClosureSignature is { } closureSig
                    ? FormatClosureSignature(closureSig, t => t.ToDisplayString(context))
                    : typeSym.Name.Text;
            }
            if (context.GetGenericParameterSymbol(handle) is { } gpSym)
                return gpSym.Name.Text;
            if (context.GetAliasSymbol(handle) is { } aliasSym)
                return aliasSym.Name.Text;
        }

        if (SpecialType is not null)
            return SpecialType.ToDisplayString(context);

        return ToString();
    }

    /// <summary>Formats an inner type using qualified or display formatting depending on <paramref name="includeModule"/>.</summary>
    private static string FormatQualifiedElement(TypeRef inner, ResolutionContext? context, bool includeModule) =>
        includeModule ? inner.ToQualifiedString(context, includeModule: true) : inner.ToDisplayString(context);

    /// <summary>
    /// Formats this <see cref="TypeRef"/> using fully qualified symbol names and intrinsic type names,
    /// optionally prefixing module names when <paramref name="includeModule"/> is <c>true</c>.
    /// </summary>
    public string ToQualifiedString(ResolutionContext? context = null, bool includeModule = false)
    {
        if (Kind == TypeRefKind.Never)
        {
            if (context is not null && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Never, out var neverH))
                return ResolutionContext.GetQualifiedSymbolName(neverH, context, includeModule);
            return "Std.Never";
        }

        if (Kind == TypeRefKind.Error)
            return "<error>";

        if (Kind == TypeRefKind.Inferred)
            return "var";

        if (Kind == TypeRefKind.TypeVar)
            return $"?T{TypeVarId}";

        if (Kind == TypeRefKind.Literal)
            return SpecialType?.ToDisplayString(context) ?? "literal";

        if (SpecialType is FunctionSemanticType fn)
        {
            string intrinsicName = fn.IsMethod ? KnownIntrinsics.Method : KnownIntrinsics.Function;
            string qualifiedFnName = (context != null && context.DiscoveredIntrinsics.TryGet(intrinsicName, out var fnH))
                ? ResolutionContext.GetQualifiedSymbolName(fnH, context, includeModule)
                : intrinsicName;

            var retStr = FormatQualifiedElement(fn.ReturnType, context, includeModule);
            var paramStrs = fn.ParameterTypes.Count > 0 ? ", " + string.Join(", ", fn.ParameterTypes.Select(p => FormatQualifiedElement(p, context, includeModule))) : "";
            return $"{qualifiedFnName}<{retStr}{paramStrs}>";
        }

        if (SpecialType is GenericSemanticType gen)
        {
            var targetName = ResolutionContext.GetQualifiedSymbolName(gen.TargetHandle, context, includeModule);
            return $"{targetName}<{string.Join(", ", gen.TypeArguments.Select(a => FormatQualifiedElement(a, context, includeModule)))}>";
        }

        if (SpecialType is OptionalSemanticType opt)
        {
            string qualifiedOptName = (context != null && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Optional, out var optH))
                ? ResolutionContext.GetQualifiedSymbolName(optH, context, includeModule)
                : KnownIntrinsics.Optional;
            return $"{qualifiedOptName}<{FormatQualifiedElement(opt.ElementType, context, includeModule)}>";
        }

        if (SpecialType is ArraySemanticType arr)
        {
            string qualifiedArrName = (context != null && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH))
                ? ResolutionContext.GetQualifiedSymbolName(arrH, context, includeModule)
                : KnownIntrinsics.Array;
            return $"{qualifiedArrName}<{FormatQualifiedElement(arr.ElementType, context, includeModule)}, {arr.FormatSizes()}>";
        }

        if (SpecialType is SliceSemanticType slice)
        {
            string qualifiedSliceName = (context != null && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH))
                ? ResolutionContext.GetQualifiedSymbolName(sliceH, context, includeModule)
                : KnownIntrinsics.Slice;
            return slice.Dimension > 1
                ? $"{qualifiedSliceName}<{FormatQualifiedElement(slice.ElementType, context, includeModule)}, {slice.Dimension}>"
                : $"{qualifiedSliceName}<{FormatQualifiedElement(slice.ElementType, context, includeModule)}>";
        }

        if (SpecialType is PointerSemanticType ptr)
        {
            string ptrIntrinsic = includeModule && ptr.IsMutable ? KnownIntrinsics.MutablePointer : KnownIntrinsics.Pointer;
            string qualifiedPtrName = (context != null &&
                (context.DiscoveredIntrinsics.TryGet(ptrIntrinsic, out var ptrH) ||
                 (includeModule && ptr.IsMutable && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Pointer, out ptrH))))
                ? ResolutionContext.GetQualifiedSymbolName(ptrH, context, includeModule)
                : ptrIntrinsic;
            return $"{qualifiedPtrName}<{FormatQualifiedElement(ptr.ElementType, context, includeModule)}>";
        }

        if (SpecialType is LifetimeSemanticType ltSem)
            return ltSem.Lifetime.ToDisplayString(context);

        if (SpecialType is ReferenceSemanticType refType)
        {
            string refIntrinsic = refType.IsOut
                ? KnownIntrinsics.OutReference
                : (includeModule && refType.IsMutable ? KnownIntrinsics.MutableReference : KnownIntrinsics.Reference);
            string qualifiedRefName = (context != null &&
                (context.DiscoveredIntrinsics.TryGet(refIntrinsic, out var refH) ||
                 (includeModule && refType.IsMutable && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Reference, out refH))))
                ? ResolutionContext.GetQualifiedSymbolName(refH, context, includeModule)
                : refIntrinsic;
            string ltArg = refType.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Bound or LifetimeKind.Placeholder
                ? $", {refType.Lifetime.ToDisplayString(context)}"
                : string.Empty;
            return $"{qualifiedRefName}<{FormatQualifiedElement(refType.ElementType, context, includeModule)}{ltArg}>";
        }

        if (SpecialType is ManagedReferenceSemanticType mrefType)
        {
            string refIntrinsic = mrefType.IsOut
                ? KnownIntrinsics.ManagedOutReference
                : (includeModule && mrefType.IsMutable ? KnownIntrinsics.MutableManagedReference : KnownIntrinsics.ManagedReference);
            string qualifiedRefName = (context != null &&
                (context.DiscoveredIntrinsics.TryGet(refIntrinsic, out var mrefH) ||
                 (includeModule && mrefType.IsMutable && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.ManagedReference, out mrefH))))
                ? ResolutionContext.GetQualifiedSymbolName(mrefH, context, includeModule)
                : refIntrinsic;
            return $"{qualifiedRefName}<{FormatQualifiedElement(mrefType.ElementType, context, includeModule)}>";
        }

        if (SpecialType is AliasSemanticType al)
        {
            string prefix = al.IsUnsafe ? (al.IsRValue ? "**" : "*") : (al.IsRValue ? "&&" : "&");
            string mutPrefix = al.IsMutable ? "mut " : string.Empty;
            string lt = !al.IsUnsafe && al.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Bound or LifetimeKind.Placeholder
                ? al.Lifetime.ToDisplayString(context) + " "
                : string.Empty;
            return $"{mutPrefix}{prefix}{lt}{FormatQualifiedElement(al.TargetType, context, includeModule)}";
        }

        if (SpecialType is TupleSemanticType tup)
        {
            if (includeModule && context != null && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH))
            {
                var qualTuple = ResolutionContext.GetQualifiedSymbolName(tupH, context, includeModule);
                return $"{qualTuple}<{string.Join(", ", tup.Elements.Select(e => FormatQualifiedElement(e.Type, context, includeModule)))}>";
            }

            if (tup.Elements.Count == 0)
                return "()";

            return $"({string.Join(", ", tup.Elements.Select(e => e.ToDisplayString(context)))})";
        }

        if (SpecialType is UnionSemanticType union)
            return includeModule
                ? $"({string.Join(" | ", union.Variants.Select(v => v.ToQualifiedString(context, includeModule: true)))})"
                : union.ToDisplayString(context);

        if (SpecialType is UntaggedSemanticType untagged)
            return $"untagged {untagged.InnerType.ToQualifiedString(context, includeModule)}";

        if (SpecialType is DynSemanticType dynType)
            return $"dyn {dynType.TargetType.ToQualifiedString(context, includeModule)}";

        if (SpecialType is OpaqueSemanticType opType)
            return $"some {opType.TargetTrait.ToQualifiedString(context, includeModule)}";

        if (SpecialType is ConformanceSemanticType conf)
            return string.IsNullOrEmpty(conf.Conformance.ModuleName)
                ? $"{conf.TargetType.ToQualifiedString(context, includeModule)} as {conf.TraitType.ToQualifiedString(context, includeModule)}"
                : $"{conf.TargetType.ToQualifiedString(context, includeModule)} as {conf.Conformance.ModuleName}::{conf.TraitType.ToQualifiedString(context, includeModule)}";

        if (Handle is { } handle)
        {
            if (context?.GetTypeSymbol(handle)?.SynthesizedClosureSignature is { } closureSig)
                return FormatClosureSignature(closureSig, t => t.ToQualifiedString(context, includeModule));
            return ResolutionContext.GetQualifiedSymbolName(handle, context, includeModule);
        }

        if (SpecialType is not null)
            return SpecialType.ToDisplayString(context);

        return ToString();
    }

    /// <summary>Formats this <see cref="TypeRef"/> using concise scope-relative label names for inlay hints and hover labels.</summary>
    public string ToLabelString(ResolutionContext? context = null, Scope? scope = null)
    {
        if (Kind == TypeRefKind.Never)
            return "Never";

        if (Kind == TypeRefKind.Error)
            return "<error>";

        if (Kind == TypeRefKind.Inferred)
            return "var";

        if (Kind == TypeRefKind.TypeVar)
            return $"?T{TypeVarId}";

        if (Kind == TypeRefKind.Literal)
            return SpecialType?.ToDisplayString(context) ?? "literal";

        if (SpecialType is FunctionSemanticType fn)
        {
            if (fn.IsMethod)
            {
                string delLabel = (context != null && context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Method, out var delH))
                    ? ResolutionContext.GetLabelSymbolName(delH, context, scope)
                    : KnownIntrinsics.Method;
                var retLabel = fn.ReturnType.ToLabelString(context, scope);
                var paramLabels = fn.ParameterTypes.Count > 0 ? ", " + string.Join(", ", fn.ParameterTypes.Select(p => p.ToLabelString(context, scope))) : "";
                return $"{delLabel}<{retLabel}{paramLabels}>";
            }

            return $"func({string.Join(", ", fn.ParameterTypes.Select(p => p.ToLabelString(context, scope)))}) -> {fn.ReturnType.ToLabelString(context, scope)}";
        }

        if (SpecialType is GenericSemanticType gen)
        {
            var targetLabel = ResolutionContext.GetLabelSymbolName(gen.TargetHandle, context, scope);
            return $"{targetLabel}<{string.Join(", ", gen.TypeArguments.Select(a => a.ToLabelString(context, scope)))}>";
        }

        if (SpecialType is OptionalSemanticType opt)
            return $"{opt.ElementType.ToLabelString(context, scope)}?";

        if (SpecialType is ArraySemanticType arr)
            return $"{arr.ElementType.ToLabelString(context, scope)}[{arr.Size}]";

        if (SpecialType is SliceSemanticType slice)
            return slice.Dimension == 1
                ? $"{slice.ElementType.ToLabelString(context, scope)}[]"
                : $"{slice.ElementType.ToLabelString(context, scope)}[{new string(',', slice.Dimension - 1)}]";

        if (SpecialType is PointerSemanticType ptr)
            return $"{ptr.ElementType.ToLabelString(context, scope)}*";

        if (SpecialType is ReferenceSemanticType refType)
        {
            string lt = refType.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Bound or LifetimeKind.Placeholder ? refType.Lifetime.ToDisplayString(context) : string.Empty;
            string mut = refType.IsMutable ? " mut&" : "&";
            return $"{refType.ElementType.ToLabelString(context, scope)}{mut}{lt}";
        }

        if (SpecialType is ManagedReferenceSemanticType mrefType)
        {
            string mut = mrefType.IsMutable ? " mut " : " ";
            return $"ref{mut}{mrefType.ElementType.ToLabelString(context, scope)}";
        }

        if (SpecialType is AliasSemanticType aliasLabel)
        {
            string prefix = aliasLabel.IsUnsafe ? (aliasLabel.IsRValue ? "**" : "*") : (aliasLabel.IsRValue ? "&&" : "&");
            string lt = !aliasLabel.IsUnsafe && aliasLabel.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Bound or LifetimeKind.Placeholder ? aliasLabel.Lifetime.ToDisplayString(context) + " " : string.Empty;
            return aliasLabel.IsMutable ? $"mut {prefix}{lt}{aliasLabel.TargetType.ToLabelString(context, scope)}" : $"{prefix}{lt}{aliasLabel.TargetType.ToLabelString(context, scope)}";
        }

        if (SpecialType is LifetimeSemanticType ltLabel)
            return ltLabel.Lifetime.ToDisplayString(context);

        if (SpecialType is PackIndexSemanticType packLabel)
            return $"{packLabel.PackType.ToLabelString(context, scope)}...[{packLabel.IndexDisplay}]";

        if (SpecialType is TupleSemanticType tup)
            return $"({string.Join(", ", tup.Elements.Select(e => e.Type.ToLabelString(context, scope) + (e.Name is not null ? " " + e.Name : ""))!)})";

        if (SpecialType is UnionSemanticType union)
            return $"({string.Join(" | ", union.Variants.Select(v => v.ToLabelString(context, scope)))})";

        if (SpecialType is UntaggedSemanticType untagged)
            return $"untagged {untagged.InnerType.ToLabelString(context, scope)}";

        if (SpecialType is DynSemanticType dynLabel)
            return $"dyn {dynLabel.TargetType.ToLabelString(context, scope)}";

        if (SpecialType is OpaqueSemanticType opLabel)
            return $"some {opLabel.TargetTrait.ToLabelString(context, scope)}";

        if (Handle is { } handle)
        {
            if (context?.GetTypeSymbol(handle)?.SynthesizedClosureSignature is { } closureSig)
                return FormatClosureSignature(closureSig, t => t.ToLabelString(context, scope));
            return ResolutionContext.GetLabelSymbolName(handle, context, scope);
        }

        if (SpecialType is not null)
            return SpecialType.ToDisplayString(context);

        return ToString();
    }

    /// <summary>Substitutes a lifetime parameter with its mapped <see cref="LifetimeSemanticType"/> if present in <paramref name="subs"/>.</summary>
    private static LifetimeRef SubstituteLifetime(LifetimeRef lt, Dictionary<SymbolHandle, TypeRef>? subs)
    {
        if (subs is not null &&
            lt.Kind == LifetimeKind.Param &&
            lt.ParameterHandle != default &&
            subs.TryGetValue(lt.ParameterHandle, out var mapped) &&
            mapped.SpecialType is LifetimeSemanticType mappedLt)
        {
            return mappedLt.Lifetime;
        }
        return lt;
    }

    /// <summary>Formats a synthesized closure signature using the provided per-type formatter.</summary>
    private static string FormatClosureSignature(
        (TypeRef ReturnType, IReadOnlyList<TypeRef> ParameterTypes) signature,
        Func<TypeRef, string> formatType) =>
        $"closure({string.Join(", ", signature.ParameterTypes.Select(formatType))}) -> {formatType(signature.ReturnType)}";
}
