using System.Collections.Generic;
using Maho.Syntax;

namespace Maho.Resolution;

/// <summary>
/// Represents a single scoped trait implementation attached to a type declaration or
/// <c>extension</c> block, carrying visibility, defining module, and concrete member bindings.
/// </summary>
internal sealed class TraitConformance
{
    public int SerialId { get; }
    public TypeRef TargetType { get; }
    public TypeRef TraitType { get; }
    public SymbolHandle TraitHandle { get; }
    public Accessibility Accessibility { get; }
    public SymbolHandle OwnerHandle { get; }
    public bool IsExtension { get; }
    public string ModuleName { get; }
    public int ModuleProjectId { get; }
    public BaseTypeItemSyntax? Syntax { get; }
    /// <summary> Optional trait template storing <c>derived Self</c> markers for automatic re-binding onto subclasses. </summary>
    public TypeRef? DerivedTraitTemplate { get; }
    /// <summary> Non-null when this conformance was implicitly synthesized by inheriting a <c>derived</c> conformance from a base type. </summary>
    public SymbolHandle? InheritedFromTypeHandle { get; }
    /// <summary> True when the compiler synthesized a default Copy/Move conformance without a user method body. </summary>
    public bool IsCompilerSynthesized { get; internal set; }

    /// <summary>
    /// Maps each trait member handle (method or property) to the concrete implementing
    /// member handle resolved for this conformance.
    /// </summary>
    public Dictionary<SymbolHandle, SymbolHandle> MethodMap { get; } = [];

    /// <summary>
    /// Maps each trait associated type <see cref="AliasSymbol"/> handle to the concrete
    /// implementing <see cref="AliasSymbol"/> handle resolved for this conformance.
    /// </summary>
    public Dictionary<SymbolHandle, SymbolHandle> AssociatedTypeMap { get; } = [];

    /// <summary>
    /// Maps each trait associated <see cref="ConstantSymbol"/> handle to the concrete
    /// implementing <see cref="ConstantSymbol"/> handle (or itself when using its default value).
    /// </summary>
    public Dictionary<SymbolHandle, SymbolHandle> ConstantMap { get; } = [];

    /// <summary>
    /// Initializes a new <see cref="TraitConformance"/> record binding a target type to an implemented trait.
    /// </summary>
    /// <param name="serialId">The deterministic declaration-order serial identifier.</param>
    /// <param name="targetType">The conforming target type.</param>
    /// <param name="traitType">The implemented trait type (including generic arguments).</param>
    /// <param name="traitHandle">The resolved handle of the trait symbol.</param>
    /// <param name="accessibility">The visibility level of this conformance.</param>
    /// <param name="ownerHandle">The handle of the owning type or extension block.</param>
    /// <param name="isExtension">Whether this conformance is declared via an <c>extension</c> block.</param>
    /// <param name="moduleName">The canonical name of the defining module.</param>
    /// <param name="moduleProjectId">The project identifier of the defining module.</param>
    /// <param name="syntax">The syntax node for the conformance item, if any.</param>
    /// <param name="derivedTraitTemplate">Optional template for <c>derived Self</c> conformances propagated to subclasses.</param>
    /// <param name="inheritedFromTypeHandle">The base type handle when synthesized from an inherited <c>derived</c> conformance.</param>
    public TraitConformance(
        int serialId,
        TypeRef targetType,
        TypeRef traitType,
        SymbolHandle traitHandle,
        Accessibility accessibility,
        SymbolHandle ownerHandle,
        bool isExtension,
        string moduleName,
        int moduleProjectId,
        BaseTypeItemSyntax? syntax,
        TypeRef? derivedTraitTemplate = null,
        SymbolHandle? inheritedFromTypeHandle = null)
    {
        SerialId = serialId;
        TargetType = targetType;
        TraitType = traitType;
        TraitHandle = traitHandle;
        Accessibility = accessibility;
        OwnerHandle = ownerHandle;
        IsExtension = isExtension;
        ModuleName = moduleName;
        ModuleProjectId = moduleProjectId;
        Syntax = syntax;
        DerivedTraitTemplate = derivedTraitTemplate;
        InheritedFromTypeHandle = inheritedFromTypeHandle;
    }
}

