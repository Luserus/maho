using System;
using System.Collections.Generic;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    private enum ModifierCategory : byte
    {
        None = 0,
        Visibility = 1,
        Linkage = 2,
        Storage = 3,
        Polymorphism = 4,
        Inheritance = 5,
        Safety = 6,
        Partial = 7,
        Mutability = 8,
        Layout = 9
    }

    private static UInt128 ModBit(MatchingKeywordKind k) => UInt128.One << (int)k;

    private static readonly UInt128 AllowedTypeBase =
        ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) | ModBit(MatchingKeywordKind.Static) |
        ModBit(MatchingKeywordKind.Unsealed) | ModBit(MatchingKeywordKind.Closed) | ModBit(MatchingKeywordKind.Unsafe) |
        ModBit(MatchingKeywordKind.Partial) | ModBit(MatchingKeywordKind.ConstOnly) | ModBit(MatchingKeywordKind.Managed);
    private static readonly UInt128 AllowedNestedBits = ModBit(MatchingKeywordKind.Protected) | ModBit(MatchingKeywordKind.Private);
    private static readonly UInt128 AllowedFreeFunc =
        ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) | ModBit(MatchingKeywordKind.Extern) |
        ModBit(MatchingKeywordKind.Unsafe) | ModBit(MatchingKeywordKind.UnsafeOnly) | ModBit(MatchingKeywordKind.Partial) |
        ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.ConstOnly) | ModBit(MatchingKeywordKind.Async);
    private static readonly UInt128 AllowedTraitMethod =
        ModBit(MatchingKeywordKind.Unsafe) | ModBit(MatchingKeywordKind.UnsafeOnly) |
        ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.ConstOnly) | ModBit(MatchingKeywordKind.Async);
    private static readonly UInt128 AllowedExplicitTraitMethod =
        ModBit(MatchingKeywordKind.Extern) | ModBit(MatchingKeywordKind.Virtual) | ModBit(MatchingKeywordKind.Override) |
        ModBit(MatchingKeywordKind.Unsealed) | ModBit(MatchingKeywordKind.Unsafe) | ModBit(MatchingKeywordKind.UnsafeOnly) |
        ModBit(MatchingKeywordKind.Partial) | ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.ConstOnly) |
        ModBit(MatchingKeywordKind.Async);
    private static readonly UInt128 AllowedMethod =
        AllowedExplicitTraitMethod | ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) |
        ModBit(MatchingKeywordKind.Protected) | ModBit(MatchingKeywordKind.Private) | ModBit(MatchingKeywordKind.Ext);
    private static readonly UInt128 AllowedTraitProp =
        ModBit(MatchingKeywordKind.Unsafe) | ModBit(MatchingKeywordKind.UnsafeOnly) | ModBit(MatchingKeywordKind.Static) |
        ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.ConstOnly);
    private static readonly UInt128 AllowedExplicitTraitProp =
        ModBit(MatchingKeywordKind.Virtual) | ModBit(MatchingKeywordKind.Unsafe) | ModBit(MatchingKeywordKind.UnsafeOnly) |
        ModBit(MatchingKeywordKind.Static) | ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.ConstOnly);
    private static readonly UInt128 AllowedProp =
        AllowedExplicitTraitProp | ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) |
        ModBit(MatchingKeywordKind.Protected) | ModBit(MatchingKeywordKind.Private) | ModBit(MatchingKeywordKind.Ext);
    private static readonly UInt128 AllowedAccessorNoVis =
        ModBit(MatchingKeywordKind.Unsafe) | ModBit(MatchingKeywordKind.UnsafeOnly) |
        ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.ConstOnly);
    private static readonly UInt128 AllowedAccessor =
        AllowedAccessorNoVis | ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) |
        ModBit(MatchingKeywordKind.Protected) | ModBit(MatchingKeywordKind.Private);
    private static readonly UInt128 AllowedGlobal =
        ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) | ModBit(MatchingKeywordKind.Static) |
        ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.Mut) | ModBit(MatchingKeywordKind.Unsafe);
    private static readonly UInt128 AllowedFieldBase =
        ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) | ModBit(MatchingKeywordKind.Protected) |
        ModBit(MatchingKeywordKind.Private) | ModBit(MatchingKeywordKind.Ext) | ModBit(MatchingKeywordKind.Static) |
        ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.Unsafe);
    private static readonly UInt128 AllowedStaticField = AllowedFieldBase | ModBit(MatchingKeywordKind.Mut);
    private static readonly UInt128 AllowedInstanceField = AllowedFieldBase | ModBit(MatchingKeywordKind.Readonly);
    private static readonly UInt128 AllowedLocal = ModBit(MatchingKeywordKind.Mut) | ModBit(MatchingKeywordKind.Unsafe);
    private static readonly UInt128 AllowedExtension =
        ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) | ModBit(MatchingKeywordKind.Unsafe);
    private static readonly UInt128 AllowedTraitConst = ModBit(MatchingKeywordKind.Unsafe);
    private static readonly UInt128 AllowedExplicitTraitConst = ModBit(MatchingKeywordKind.Unsafe);
    private static readonly UInt128 AllowedConstant =
        ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) | ModBit(MatchingKeywordKind.Protected) |
        ModBit(MatchingKeywordKind.Private) | ModBit(MatchingKeywordKind.Static) | ModBit(MatchingKeywordKind.Unsafe);
    private static readonly UInt128 AllowedAttribute =
        ModBit(MatchingKeywordKind.Intrinsic) | ModBit(MatchingKeywordKind.Public) | ModBit(MatchingKeywordKind.Internal) |
        ModBit(MatchingKeywordKind.Const) | ModBit(MatchingKeywordKind.ConstOnly);
    private static readonly UInt128 AllowedParam = ModBit(MatchingKeywordKind.Mut);
    private static readonly UInt128 AllowedUnionReceiverParam = ModBit(MatchingKeywordKind.Mut) | ModBit(MatchingKeywordKind.Untagged);

    /// <summary>Maps a modifier keyword kind to its canonical ordering category.</summary>
    private static ModifierCategory GetModifierCategory(MatchingKeywordKind kind) => kind switch
    {
        MatchingKeywordKind.Public or MatchingKeywordKind.Internal or MatchingKeywordKind.Protected or MatchingKeywordKind.Private => ModifierCategory.Visibility,
        MatchingKeywordKind.Extern or MatchingKeywordKind.Intrinsic => ModifierCategory.Linkage,
        MatchingKeywordKind.Static => ModifierCategory.Storage,
        MatchingKeywordKind.Virtual or MatchingKeywordKind.Override or MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed or MatchingKeywordKind.Auto => ModifierCategory.Polymorphism,
        MatchingKeywordKind.NonInherit => ModifierCategory.Inheritance,
        MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly => ModifierCategory.Safety,
        MatchingKeywordKind.Partial => ModifierCategory.Partial,
        MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly or MatchingKeywordKind.Readonly or MatchingKeywordKind.Mut => ModifierCategory.Mutability,
        MatchingKeywordKind.Managed or MatchingKeywordKind.Untagged => ModifierCategory.Layout,
        MatchingKeywordKind.Async => ModifierCategory.Partial,
        _ => ModifierCategory.None
    };

    private const string CanonicalOrderString = "[visibility] [extern|intrinsic] [static] [virtual|override|unsealed|closed] [noninherit] [unsafe|unsafeonly] [partial] [const|constonly|readonly|mut] [managed|untagged]";

    /// <summary>
    /// Validates modifier lists across all declared types, functions, methods, properties,
    /// accessors, globals, fields, extensions, constants, attributes, and parameters.
    /// </summary>
    private void ValidateModifiers()
    {
        // 1. Top-level types
        foreach (var type in context.TypeSymbols)
        {
            if (type.Syntax is { Modifiers.Count: > 0 } syntax)
            {
                UInt128 allowed = AllowedTypeBase;
                if (type.IsNested)
                    allowed |= AllowedNestedBits;
                if (type.TypeKind == TypeKind.Union)
                    allowed |= ModBit(MatchingKeywordKind.Untagged);
                if (type.TypeKind == TypeKind.Trait)
                    allowed |= ModBit(MatchingKeywordKind.NonInherit) | ModBit(MatchingKeywordKind.Auto);

                string baseKind = type.TypeKind switch
                {
                    TypeKind.Enum => "enum",
                    TypeKind.Union => "union",
                    TypeKind.Struct => "struct",
                    TypeKind.Class => "class",
                    _ => "trait"
                };
                string itemKind = type.IsNested ? $"nested {baseKind}" : baseKind;

                ValidateModifierList(syntax.Modifiers, allowed, itemKind, type, syntax);

                if (type.TypeKind == TypeKind.Class)
                {
                    foreach (var mod in syntax.Modifiers)
                    {
                        if (mod.MatchingKind == MatchingKeywordKind.Managed)
                            context.Diagnostics.ReportRedundantManagedModifier(mod.Span, type.Name.Text, syntax.GetSource());
                    }
                }
            }
        }

        // 3 & 4. Top-level functions and methods
        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Syntax is not { Signature.Modifiers.Count: > 0 } syntax)
                continue;

            if (fn.IsFreeFunction)
            {
                ValidateModifierList(syntax.Signature.Modifiers, AllowedFreeFunc, "function", fn, syntax);
            }
            else if (fn.IsMethod)
            {
                var parentSym = fn.Parent is { } pH ? context.GetSymbol(pH) : null;
                bool isTrait = (parentSym as TypeSymbol)?.TypeKind == TypeKind.Trait;
                if (isTrait)
                {
                    ValidateModifierList(syntax.Signature.Modifiers, AllowedTraitMethod, "trait method", fn, syntax);
                }
                else
                {
                    bool isExplicitTraitImpl = fn.ExplicitTraitName is not null;
                    ValidateModifierList(
                        syntax.Signature.Modifiers,
                        isExplicitTraitImpl ? AllowedExplicitTraitMethod : AllowedMethod,
                        isExplicitTraitImpl ? "explicit trait method implementation" : "method",
                        fn,
                        syntax);
                }
            }
        }

        // 5. Properties
        foreach (var prop in context.PropertySymbols)
        {
            if (prop.Syntax is not { } propSyntax)
                continue;

            var parentSym = prop.Parent is { } pH ? context.GetSymbol(pH) : null;
            bool isTrait = (parentSym as TypeSymbol)?.TypeKind == TypeKind.Trait;
            bool isExplicitTraitProp = prop.ExplicitTraitName is not null;

            if (propSyntax.Modifiers.Count > 0)
            {
                if (isTrait)
                    ValidateModifierList(propSyntax.Modifiers, AllowedTraitProp, "trait property", prop, propSyntax);
                else
                    ValidateModifierList(
                        propSyntax.Modifiers,
                        isExplicitTraitProp ? AllowedExplicitTraitProp : AllowedProp,
                        isExplicitTraitProp ? "explicit trait property implementation" : "property",
                        prop,
                        propSyntax);
            }

            bool disallowVisibilityOnAccessors = isTrait || isExplicitTraitProp;
            bool isStaticProp = prop.Flags.HasFlag(FunctionFlags.Static);
            foreach (var acc in propSyntax.Body.Accessors)
            {
                if (acc.Modifiers.Count > 0)
                {
                    ValidateModifierList(
                        acc.Modifiers,
                        disallowVisibilityOnAccessors ? AllowedAccessorNoVis : AllowedAccessor,
                        isTrait ? "trait property accessor" : isExplicitTraitProp ? "explicit trait property accessor" : "property accessor",
                        acc.Kind == PropertyAccessorKind.Get ? "get" : "set",
                        acc);
                }

                if (isStaticProp && acc.Receiver is { } staticRecv)
                {
                    context.Diagnostics.ReportConflictingModifiers(
                        staticRecv.GetSpan() ?? acc.GetSpan() ?? default,
                        "static",
                        "this",
                        prop.Name.Text,
                        acc.GetSource());
                }
            }
        }

        // 6. Global variables
        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Syntax is { } gSyntax)
            {
                ValidateModifierList(gSyntax.Modifiers, AllowedGlobal, "global variable", global, gSyntax, requireStatic: true);
            }
        }

        // 7. Fields
        foreach (var field in context.FieldSymbols)
        {
            if (field.Syntax is { Modifiers.Count: > 0 } fSyntax)
            {
                bool isStaticField = false;
                for (int m = 0; m < fSyntax.Modifiers.Count; m++)
                {
                    if (fSyntax.Modifiers[m].MatchingKind == MatchingKeywordKind.Static)
                    {
                        isStaticField = true;
                        break;
                    }
                }
                ValidateModifierList(
                    fSyntax.Modifiers,
                    isStaticField ? AllowedStaticField : AllowedInstanceField,
                    isStaticField ? "static field" : "instance field",
                    field,
                    fSyntax,
                    isField: true);
            }
        }

        // 7a. Local variables (reject 'readonly' outside instance fields)
        foreach (var local in context.LocalVariableSymbols)
        {
            if (local.Syntax is { Modifiers.Count: > 0 } lSyntax)
                ValidateModifierList(lSyntax.Modifiers, AllowedLocal, "local variable", local, lSyntax);
        }

        // 7b. Extensions
        foreach (var ext in context.ExtensionSymbols)
        {
            if (ext.Syntax is { Modifiers.Count: > 0 } eSyntax)
                ValidateModifierList(eSyntax.Modifiers, AllowedExtension, "extension", ext, eSyntax);
        }

        // 7b. Constants
        foreach (var constant in context.ConstantSymbols)
        {
            if (constant.Syntax is not { } cSyntax)
                continue;

            var parentSym = constant.Parent != default ? context.GetSymbol(constant.Parent) : null;
            bool isTrait = (parentSym as TypeSymbol)?.TypeKind == TypeKind.Trait;
            bool isExplicitTraitConst = constant.ExplicitTraitName is not null;

            if (cSyntax.Modifiers.Count > 0)
            {
                if (isTrait)
                    ValidateModifierList(cSyntax.Modifiers, AllowedTraitConst, "trait constant", constant, cSyntax);
                else if (isExplicitTraitConst)
                    ValidateModifierList(cSyntax.Modifiers, AllowedExplicitTraitConst, "explicit trait constant implementation", constant, cSyntax);
                else
                    ValidateModifierList(cSyntax.Modifiers, AllowedConstant, "constant", constant, cSyntax);
            }

            if (constant.IsAbstract && !isTrait)
            {
                context.Diagnostics.ReportInvalidConstExpression(
                    cSyntax.Identifier.GetSpan() ?? cSyntax.GetSpan() ?? default,
                    $"constant '{constant.Name.Text}' must have an initializer outside of a trait",
                    cSyntax.GetSource());
            }
            else if (constant.IsAbstract && cSyntax.Type is null)
            {
                context.Diagnostics.ReportInvalidConstExpression(
                    cSyntax.Identifier.GetSpan() ?? cSyntax.GetSpan() ?? default,
                    $"abstract trait constant '{constant.Name.Text}' must declare an explicit type",
                    cSyntax.GetSource());
            }
        }

        // 8. Attributes
        foreach (var attr in context.AttributeSymbols)
        {
            if (attr.Syntax is { Modifiers.Count: > 0 } aSyntax)
                ValidateModifierList(aSyntax.Modifiers, AllowedAttribute, "attribute", attr, aSyntax);
        }

        // 9. Parameters
        foreach (var param in context.ParameterSymbols)
        {
            if (param.Syntax?.Declarator.Modifiers is { Count: > 0 } pMods)
            {
                bool isReceiver = param.Syntax.Declarator.IsReceiver;
                var ownerParentH = param.ContainingSymbol switch
                {
                    { Kind: SymbolKind.Function } mh => context.GetFunctionSymbol(mh)?.Parent,
                    { Kind: SymbolKind.Property } ph => context.GetPropertySymbol(ph)?.Parent,
                    _ => null
                };
                var parentType = ownerParentH is { } ptH ? context.GetSymbol(ptH) : null;
                bool isInsideUnion = (parentType as TypeSymbol)?.TypeKind == TypeKind.Union;

                ValidateModifierList(
                    pMods,
                    isReceiver && isInsideUnion ? AllowedUnionReceiverParam : AllowedParam,
                    isReceiver ? "receiver parameter" : "parameter",
                    param,
                    param.Syntax);
            }
        }
    }

    private void ValidateModifierList(
        IReadOnlyList<Token> modifiers,
        UInt128 allowed,
        string itemKind,
        Symbol symbol,
        SyntaxNode syntax,
        bool requireStatic = false,
        bool isField = false)
    {
        if (requireStatic)
        {
            bool hasStatic = false;
            for (int i = 0; i < modifiers.Count; i++)
            {
                if (modifiers[i].MatchingKind == MatchingKeywordKind.Static)
                {
                    hasStatic = true;
                    break;
                }
            }
            if (!hasStatic)
            {
                var span = (symbol as GlobalVariableSymbol)?.Syntax?.Declarator.Identifier.GetSpan() ?? syntax.GetSpan() ?? default;
                context.Diagnostics.ReportGlobalMissingStatic(span, symbol.Name.Text, syntax.GetSource());
            }
        }

        if (modifiers.Count == 0)
            return;

        ValidateModifierListCore(modifiers, allowed, itemKind, symbol, explicitName: null, syntax, isField);
    }

    private void ValidateModifierList(
        IReadOnlyList<Token> modifiers,
        UInt128 allowed,
        string itemKind,
        string name,
        SyntaxNode syntax)
    {
        if (modifiers.Count == 0)
            return;

        ValidateModifierListCore(modifiers, allowed, itemKind, symbol: null, explicitName: name, syntax, isField: false);
    }

    /// <summary>
    /// Validates a declaration's modifier token list against allowed modifiers, duplicate/conflict rules,
    /// field <c>ext</c> visibility placement, and canonical ordering.
    /// </summary>
    private void ValidateModifierListCore(
        IReadOnlyList<Token> modifiers,
        UInt128 allowed,
        string itemKind,
        Symbol? symbol,
        string? explicitName,
        SyntaxNode syntax,
        bool isField)
    {
        string? cachedName = explicitName;
        SourceText? cachedSource = null;
        string GetName() => cachedName ??= symbol!.Name.Text;
        SourceText? GetSource() => cachedSource ??= syntax.GetSource();

        bool allowExt = isField || (allowed & ModBit(MatchingKeywordKind.Ext)) != 0;
        int extIndex = -1;
        if (allowExt)
        {
            for (int i = 0; i < modifiers.Count; i++)
            {
                if (modifiers[i].MatchingKind == MatchingKeywordKind.Ext)
                {
                    extIndex = i;
                    break;
                }
            }
        }

        UInt128 seenKinds = 0;
        Token? seenVisibilityBeforeExt = null;
        Token? seenVisibilityAfterExt = null;
        Token? seenConst = null;
        Token? seenConstOnly = null;
        Token? seenReadonly = null;
        Token? seenMut = null;
        Token? seenExtern = null;
        Token? seenPolymorphism = null;

        var lastCategory = ModifierCategory.None;

        for (int i = 0; i < modifiers.Count; i++)
        {
            var mod = modifiers[i];
            var kind = mod.MatchingKind;
            var bit = ModBit(kind);

            // 1. Check if allowed
            if ((allowed & bit) == 0)
            {
                context.Diagnostics.ReportInvalidModifier(mod.Span, mod.Value, itemKind, GetName(), GetSource());
                continue;
            }

            // 2. Check duplicate
            var category = GetModifierCategory(kind);
            if (allowExt && extIndex >= 0 && category == ModifierCategory.Visibility)
            {
                // Visibility on a member with 'ext' can appear before and after 'ext'
                if (i < extIndex)
                {
                    if (seenVisibilityBeforeExt is not null)
                    {
                        context.Diagnostics.ReportConflictingModifiers(mod.Span, seenVisibilityBeforeExt.Value, mod.Value, GetName(), GetSource());
                        continue;
                    }
                    seenVisibilityBeforeExt = mod;
                }
                else
                {
                    if (seenVisibilityAfterExt is not null)
                    {
                        context.Diagnostics.ReportConflictingModifiers(mod.Span, seenVisibilityAfterExt.Value, mod.Value, GetName(), GetSource());
                        continue;
                    }
                    seenVisibilityAfterExt = mod;
                }
            }
            else
            {
                if ((seenKinds & bit) != 0)
                {
                    context.Diagnostics.ReportDuplicateModifier(mod.Span, mod.Value, GetName(), GetSource());
                    continue;
                }
                seenKinds |= bit;

                // 3. Check conflicts
                if (category == ModifierCategory.Visibility)
                {
                    if (seenVisibilityBeforeExt is not null)
                        context.Diagnostics.ReportConflictingModifiers(mod.Span, seenVisibilityBeforeExt.Value, mod.Value, GetName(), GetSource());
                    else
                        seenVisibilityBeforeExt = mod;
                }
            }

            if (kind == MatchingKeywordKind.Const)
            {
                if (seenMut is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenMut.Value, mod.Value, GetName(), GetSource());
                else if (seenReadonly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenReadonly.Value, mod.Value, GetName(), GetSource());
                else if (seenExtern is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenExtern.Value, mod.Value, GetName(), GetSource());
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, GetName(), GetSource());
                else
                    seenConst = mod;
            }
            else if (kind == MatchingKeywordKind.ConstOnly)
            {
                if (seenMut is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenMut.Value, mod.Value, GetName(), GetSource());
                else if (seenReadonly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenReadonly.Value, mod.Value, GetName(), GetSource());
                else if (seenExtern is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenExtern.Value, mod.Value, GetName(), GetSource());
                else if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, GetName(), GetSource());
                else
                    seenConstOnly = mod;
            }
            else if (kind == MatchingKeywordKind.Extern)
            {
                if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, GetName(), GetSource());
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, GetName(), GetSource());
                else
                    seenExtern = mod;
            }
            else if (kind == MatchingKeywordKind.Readonly)
            {
                if (seenMut is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenMut.Value, mod.Value, GetName(), GetSource());
                else if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, GetName(), GetSource());
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, GetName(), GetSource());
                else
                    seenReadonly = mod;
            }
            else if (kind == MatchingKeywordKind.Mut)
            {
                if (seenReadonly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenReadonly.Value, mod.Value, GetName(), GetSource());
                else if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, GetName(), GetSource());
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, GetName(), GetSource());
                else
                    seenMut = mod;
            }
            else if (category == ModifierCategory.Polymorphism)
            {
                if (seenPolymorphism is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenPolymorphism.Value, mod.Value, GetName(), GetSource());
                else
                    seenPolymorphism = mod;
            }

            // 4. Check canonical ordering
            if (category != ModifierCategory.None)
            {
                if (category < lastCategory)
                {
                    context.Diagnostics.ReportModifierOutOfOrder(mod.Span, mod.Value, GetName(), CanonicalOrderString, GetSource());
                }
                else
                {
                    lastCategory = category;
                }
            }
        }
    }
}
