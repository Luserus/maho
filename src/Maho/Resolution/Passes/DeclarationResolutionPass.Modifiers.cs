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

    /// <summary>Maps a modifier keyword kind to its canonical ordering category.</summary>
    private static ModifierCategory GetModifierCategory(MatchingKeywordKind kind) => kind switch
    {
        MatchingKeywordKind.Public or MatchingKeywordKind.Internal or MatchingKeywordKind.Protected or MatchingKeywordKind.Private => ModifierCategory.Visibility,
        MatchingKeywordKind.Extern or MatchingKeywordKind.Intrinsic => ModifierCategory.Linkage,
        MatchingKeywordKind.Static => ModifierCategory.Storage,
        MatchingKeywordKind.Virtual or MatchingKeywordKind.Override or MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed => ModifierCategory.Polymorphism,
        MatchingKeywordKind.NonInherit => ModifierCategory.Inheritance,
        MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly => ModifierCategory.Safety,
        MatchingKeywordKind.Partial => ModifierCategory.Partial,
        MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly or MatchingKeywordKind.Readonly or MatchingKeywordKind.Mut => ModifierCategory.Mutability,
        MatchingKeywordKind.Managed or MatchingKeywordKind.Untagged => ModifierCategory.Layout,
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
            if (type.Syntax is not null)
            {
                bool isSumType = type.TypeKind is TypeKind.Enum or TypeKind.Union;
                var allowed = new HashSet<MatchingKeywordKind>
                {
                    MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Static,
                    MatchingKeywordKind.Unsealed, MatchingKeywordKind.Closed, MatchingKeywordKind.Unsafe,
                    MatchingKeywordKind.Partial, MatchingKeywordKind.ConstOnly, MatchingKeywordKind.Managed
                };
                if (type.TypeKind == TypeKind.Union)
                    allowed.Add(MatchingKeywordKind.Untagged);
                if (type.TypeKind == TypeKind.Trait)
                    allowed.Add(MatchingKeywordKind.NonInherit);

                string itemKind = isSumType ? (type.TypeKind == TypeKind.Enum ? "enum" : "union") : (type.TypeKind == TypeKind.Struct ? "struct" : type.TypeKind == TypeKind.Class ? "class" : "trait");

                ValidateModifierList(
                    type.Syntax.Modifiers,
                    allowed: allowed,
                    itemKind: itemKind,
                    name: type.Name.Text,
                    span: type.Syntax.Name.GetSpan() ?? default,
                    source: type.Syntax.GetSource());

                if (type.TypeKind == TypeKind.Class)
                {
                    foreach (var mod in type.Syntax.Modifiers)
                    {
                        if (mod.MatchingKind == MatchingKeywordKind.Managed)
                            context.Diagnostics.ReportRedundantManagedModifier(mod.Span, type.Name.Text, type.Syntax.GetSource());
                    }
                }
            }
        }

        // 2. Nested types
        foreach (var type in context.NestedTypeSymbols)
        {
            if (type.Syntax is not null)
            {
                bool isSumType = type.TypeKind is TypeKind.Enum or TypeKind.Union;
                var allowed = new HashSet<MatchingKeywordKind>
                {
                    MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Protected, MatchingKeywordKind.Private,
                    MatchingKeywordKind.Static, MatchingKeywordKind.Unsealed, MatchingKeywordKind.Closed, MatchingKeywordKind.Unsafe,
                    MatchingKeywordKind.Partial, MatchingKeywordKind.ConstOnly, MatchingKeywordKind.Managed
                };
                if (type.TypeKind == TypeKind.Union)
                    allowed.Add(MatchingKeywordKind.Untagged);
                if (type.TypeKind == TypeKind.Trait)
                    allowed.Add(MatchingKeywordKind.NonInherit);

                string itemKind = isSumType ? (type.TypeKind == TypeKind.Enum ? "nested enum" : "nested union") : (type.TypeKind == TypeKind.Struct ? "nested struct" : type.TypeKind == TypeKind.Class ? "nested class" : "nested trait");

                ValidateModifierList(
                    type.Syntax.Modifiers,
                    allowed: allowed,
                    itemKind: itemKind,
                    name: type.Name.Text,
                    span: type.Syntax.Name.GetSpan() ?? default,
                    source: type.Syntax.GetSource());

                if (type.TypeKind == TypeKind.Class)
                {
                    foreach (var mod in type.Syntax.Modifiers)
                    {
                        if (mod.MatchingKind == MatchingKeywordKind.Managed)
                            context.Diagnostics.ReportRedundantManagedModifier(mod.Span, type.Name.Text, type.Syntax.GetSource());
                    }
                }
            }
        }

        // 3. Top-level functions
        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Syntax is not null)
            {
                ValidateModifierList(
                    fn.Syntax.Signature.Modifiers,
                    allowed: [MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Extern, MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Partial, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly],
                    itemKind: "function",
                    name: fn.Name.Text,
                    span: fn.Syntax.Signature.Identifier.GetSpan() ?? default,
                    source: fn.Syntax.GetSource());
            }
        }

        // 4. Methods
        foreach (var method in context.MethodSymbols)
        {
            if (method.Syntax is not null)
            {
                var parentSym = method.Parent is { } pH ? context.GetSymbol(pH) : null;
                bool isTrait = (parentSym as TypeSymbol)?.TypeKind == TypeKind.Trait || (parentSym as NestedTypeSymbol)?.TypeKind == TypeKind.Trait;
                if (isTrait)
                {
                    ValidateModifierList(
                        method.Syntax.Signature.Modifiers,
                        allowed: [MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly],
                        itemKind: "trait method",
                        name: method.Name.Text,
                        span: method.Syntax.Signature.Identifier.GetSpan() ?? default,
                        source: method.Syntax.GetSource());
                }
                else
                {
                    bool isExplicitTraitImpl = method.ExplicitTraitName is not null;
                    ValidateModifierList(
                        method.Syntax.Signature.Modifiers,
                        allowed: isExplicitTraitImpl
                            ? [MatchingKeywordKind.Extern, MatchingKeywordKind.Virtual, MatchingKeywordKind.Override, MatchingKeywordKind.Unsealed, MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Partial, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly]
                            : [MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Protected, MatchingKeywordKind.Private, MatchingKeywordKind.Extern, MatchingKeywordKind.Virtual, MatchingKeywordKind.Override, MatchingKeywordKind.Unsealed, MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Partial, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly],
                        itemKind: isExplicitTraitImpl ? "explicit trait method implementation" : "method",
                        name: method.Name.Text,
                        span: method.Syntax.Signature.Identifier.GetSpan() ?? default,
                        source: method.Syntax.GetSource());
                }
            }
        }

        // 5. Properties
        foreach (var prop in context.PropertySymbols)
        {
            if (prop.Syntax is not null)
            {
                var parentSym = prop.Parent is { } pH ? context.GetSymbol(pH) : null;
                bool isTrait = (parentSym as TypeSymbol)?.TypeKind == TypeKind.Trait || (parentSym as NestedTypeSymbol)?.TypeKind == TypeKind.Trait;
                bool isExplicitTraitProp = prop.ExplicitTraitName is not null;
                if (isTrait)
                {
                    ValidateModifierList(
                        prop.Syntax.Modifiers,
                        allowed: [MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Static, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly],
                        itemKind: "trait property",
                        name: prop.Name.Text,
                        span: prop.Syntax.Identifier.GetSpan() ?? default,
                        source: prop.Syntax.GetSource());
                }
                else
                {
                    ValidateModifierList(
                        prop.Syntax.Modifiers,
                        allowed: isExplicitTraitProp
                            ? [MatchingKeywordKind.Virtual, MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly]
                            : [MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Protected, MatchingKeywordKind.Private, MatchingKeywordKind.Static, MatchingKeywordKind.Virtual, MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly],
                        itemKind: isExplicitTraitProp ? "explicit trait property implementation" : "property",
                        name: prop.Name.Text,
                        span: prop.Syntax.Identifier.GetSpan() ?? default,
                        source: prop.Syntax.GetSource());
                }

                bool disallowVisibilityOnAccessors = isTrait || isExplicitTraitProp;
                foreach (var acc in prop.Syntax.Body.Accessors)
                {
                    ValidateModifierList(
                        acc.Modifiers,
                        allowed: disallowVisibilityOnAccessors
                            ? [MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly]
                            : [MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Protected, MatchingKeywordKind.Private, MatchingKeywordKind.Unsafe, MatchingKeywordKind.UnsafeOnly, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly],
                        itemKind: isTrait ? "trait property accessor" : isExplicitTraitProp ? "explicit trait property accessor" : "property accessor",
                        name: acc.Kind == PropertyAccessorKind.Get ? "get" : "set",
                        span: acc.GetSpan() ?? default,
                        source: acc.GetSource());

                    if (prop.Flags.HasFlag(FunctionFlags.Static) && acc.Receiver is { } staticRecv)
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
        }

        // 6. Global variables
        foreach (var global in context.GlobalVariableSymbols)
        {
            if (global.Syntax is not null)
            {
                ValidateModifierList(
                    global.Syntax.Modifiers,
                    allowed: [MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Static, MatchingKeywordKind.Const, MatchingKeywordKind.Mut, MatchingKeywordKind.Unsafe],
                    itemKind: "global variable",
                    name: global.Name.Text,
                    span: global.Syntax.Declarator.Identifier.GetSpan() ?? default,
                    source: global.Syntax.GetSource(),
                    requireStatic: true);
            }
        }

        // 7. Fields
        foreach (var field in context.FieldSymbols)
        {
            if (field.Syntax is not null)
            {
                bool isStaticField = false;
                for (int m = 0; m < field.Syntax.Modifiers.Count; m++)
                {
                    if (field.Syntax.Modifiers[m].MatchingKind == MatchingKeywordKind.Static)
                    {
                        isStaticField = true;
                        break;
                    }
                }
                HashSet<MatchingKeywordKind> allowedFieldMods =
                [
                    MatchingKeywordKind.Public,
                    MatchingKeywordKind.Internal,
                    MatchingKeywordKind.Protected,
                    MatchingKeywordKind.Private,
                    MatchingKeywordKind.Ext,
                    MatchingKeywordKind.Static,
                    MatchingKeywordKind.Const,
                    MatchingKeywordKind.Unsafe
                ];
                if (isStaticField)
                    allowedFieldMods.Add(MatchingKeywordKind.Mut);
                else
                    allowedFieldMods.Add(MatchingKeywordKind.Readonly);

                ValidateModifierList(
                    field.Syntax.Modifiers,
                    allowed: allowedFieldMods,
                    itemKind: isStaticField ? "static field" : "instance field",
                    name: field.Name.Text,
                    span: field.Syntax.Declarator.Identifier.GetSpan() ?? default,
                    source: field.Syntax.GetSource(),
                    isField: true);
            }
        }

        // 7a. Local variables (reject 'readonly' outside instance fields)
        foreach (var local in context.LocalVariableSymbols)
        {
            if (local.Syntax is { Modifiers.Count: > 0 })
            {
                ValidateModifierList(
                    local.Syntax.Modifiers,
                    allowed: [MatchingKeywordKind.Mut, MatchingKeywordKind.Unsafe],
                    itemKind: "local variable",
                    name: local.Name.Text,
                    span: local.Syntax.Declarator.Identifier.GetSpan() ?? default,
                    source: local.Syntax.GetSource());
            }
        }

        // 7b. Extensions
        foreach (var ext in context.ExtensionSymbols)
        {
            if (ext.Syntax is not null)
            {
                ValidateModifierList(
                    ext.Syntax.Modifiers,
                    allowed: [MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Unsafe],
                    itemKind: "extension",
                    name: ext.Name.Text,
                    span: ext.Syntax.Keyword.Span,
                    source: ext.Syntax.GetSource());
            }
        }

        // 7b. Constants
        foreach (var constant in context.ConstantSymbols)
        {
            if (constant.Syntax is not null)
            {
                ValidateModifierList(
                    constant.Syntax.Modifiers,
                    allowed: [MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Protected, MatchingKeywordKind.Private, MatchingKeywordKind.Static, MatchingKeywordKind.Unsafe],
                    itemKind: "constant",
                    name: constant.Name.Text,
                    span: constant.Syntax.Identifier.GetSpan() ?? default,
                    source: constant.Syntax.GetSource());
            }
        }

        // 8. Attributes
        foreach (var attr in context.AttributeSymbols)
        {
            if (attr.Syntax is not null)
            {
                ValidateModifierList(
                    attr.Syntax.Modifiers,
                    allowed: [MatchingKeywordKind.Intrinsic, MatchingKeywordKind.Public, MatchingKeywordKind.Internal, MatchingKeywordKind.Const, MatchingKeywordKind.ConstOnly],
                    itemKind: "attribute",
                    name: attr.Name.Text,
                    span: attr.Syntax.Name.GetSpan() ?? default,
                    source: attr.Syntax.GetSource());
            }
        }

        // 9. Parameters
        foreach (var param in context.ParameterSymbols)
        {
            if (param.Syntax?.Declarator.Modifiers is { Count: > 0 } pMods)
            {
                bool isReceiver = param.Syntax.Declarator.IsReceiver;
                var ownerParentH = param.ContainingSymbol switch
                {
                    { Kind: SymbolKind.Method } mh => context.GetMethodSymbol(mh)?.Parent,
                    { Kind: SymbolKind.Property } ph => context.GetPropertySymbol(ph)?.Parent,
                    _ => null
                };
                var parentType = ownerParentH is { } ptH ? context.GetSymbol(ptH) : null;
                bool isInsideUnion = (parentType as TypeSymbol)?.TypeKind == TypeKind.Union
                                  || (parentType as NestedTypeSymbol)?.TypeKind == TypeKind.Union;

                var allowed = new HashSet<MatchingKeywordKind> { MatchingKeywordKind.Mut };
                if (isReceiver && isInsideUnion)
                {
                    allowed.Add(MatchingKeywordKind.Untagged);
                }

                ValidateModifierList(
                    pMods,
                    allowed: allowed,
                    itemKind: isReceiver ? "receiver parameter" : "parameter",
                    name: param.Name.Text,
                    span: param.Syntax.Declarator.Identifier.GetSpan() ?? default,
                    source: param.Syntax.GetSource());
            }
        }
    }

    /// <summary>
    /// Validates a declaration's modifier token list against allowed modifiers, duplicate/conflict rules,
    /// required <c>static</c> linkage, field <c>ext</c> visibility placement, and canonical ordering.
    /// </summary>
    private void ValidateModifierList(
        IReadOnlyList<Token> modifiers,
        HashSet<MatchingKeywordKind> allowed,
        string itemKind,
        string name,
        TextSpan span,
        SourceText? source,
        bool requireStatic = false,
        bool isField = false)
    {
        if (requireStatic)
        {
            bool hasStatic = false;
            foreach (var mod in modifiers)
            {
                if (mod.MatchingKind == MatchingKeywordKind.Static)
                {
                    hasStatic = true;
                    break;
                }
            }
            if (!hasStatic)
            {
                context.Diagnostics.ReportGlobalMissingStatic(span, name, source);
            }
        }

        if (modifiers.Count == 0)
            return;

        int extIndex = -1;
        if (isField)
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

        var seenKinds = new HashSet<MatchingKeywordKind>();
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

            // 1. Check if allowed
            if (!allowed.Contains(kind))
            {
                context.Diagnostics.ReportInvalidModifier(mod.Span, mod.Value, itemKind, name, source);
                continue;
            }

            // 2. Check duplicate
            var category = GetModifierCategory(kind);
            if (isField && extIndex >= 0 && category == ModifierCategory.Visibility)
            {
                // Visibility on a field with 'ext' can appear before and after 'ext'
                if (i < extIndex)
                {
                    if (seenVisibilityBeforeExt is not null)
                    {
                        context.Diagnostics.ReportConflictingModifiers(mod.Span, seenVisibilityBeforeExt.Value, mod.Value, name, source);
                        continue;
                    }
                    seenVisibilityBeforeExt = mod;
                }
                else
                {
                    if (seenVisibilityAfterExt is not null)
                    {
                        context.Diagnostics.ReportConflictingModifiers(mod.Span, seenVisibilityAfterExt.Value, mod.Value, name, source);
                        continue;
                    }
                    seenVisibilityAfterExt = mod;
                }
            }
            else
            {
                if (!seenKinds.Add(kind))
                {
                    context.Diagnostics.ReportDuplicateModifier(mod.Span, mod.Value, name, source);
                    continue;
                }

                // 3. Check conflicts
                if (category == ModifierCategory.Visibility)
                {
                    if (seenVisibilityBeforeExt is not null)
                        context.Diagnostics.ReportConflictingModifiers(mod.Span, seenVisibilityBeforeExt.Value, mod.Value, name, source);
                    else
                        seenVisibilityBeforeExt = mod;
                }
            }

            if (kind == MatchingKeywordKind.Const)
            {
                if (seenMut is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenMut.Value, mod.Value, name, source);
                else if (seenReadonly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenReadonly.Value, mod.Value, name, source);
                else if (seenExtern is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenExtern.Value, mod.Value, name, source);
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, name, source);
                else
                    seenConst = mod;
            }
            else if (kind == MatchingKeywordKind.ConstOnly)
            {
                if (seenMut is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenMut.Value, mod.Value, name, source);
                else if (seenReadonly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenReadonly.Value, mod.Value, name, source);
                else if (seenExtern is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenExtern.Value, mod.Value, name, source);
                else if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, name, source);
                else
                    seenConstOnly = mod;
            }
            else if (kind == MatchingKeywordKind.Extern)
            {
                if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, name, source);
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, name, source);
                else
                    seenExtern = mod;
            }
            else if (kind == MatchingKeywordKind.Readonly)
            {
                if (seenMut is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenMut.Value, mod.Value, name, source);
                else if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, name, source);
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, name, source);
                else
                    seenReadonly = mod;
            }
            else if (kind == MatchingKeywordKind.Mut)
            {
                if (seenReadonly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenReadonly.Value, mod.Value, name, source);
                else if (seenConst is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConst.Value, mod.Value, name, source);
                else if (seenConstOnly is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenConstOnly.Value, mod.Value, name, source);
                else
                    seenMut = mod;
            }
            else if (category == ModifierCategory.Polymorphism)
            {
                if (seenPolymorphism is not null)
                    context.Diagnostics.ReportConflictingModifiers(mod.Span, seenPolymorphism.Value, mod.Value, name, source);
                else
                    seenPolymorphism = mod;
            }

            // 4. Check canonical ordering
            if (category != ModifierCategory.None)
            {
                if (category < lastCategory)
                {
                    context.Diagnostics.ReportModifierOutOfOrder(mod.Span, mod.Value, name, CanonicalOrderString, source);
                }
                else
                {
                    lastCategory = category;
                }
            }
        }
    }
}
