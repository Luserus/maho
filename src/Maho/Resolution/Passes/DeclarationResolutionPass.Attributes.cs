using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class DeclarationResolutionPass
{
    private static readonly HashSet<string> DeclarationOnlyIntrinsicAttributes =
    [
        with(StringComparer.Ordinal),
        KnownIntrinsics.IntrinsicTypeAttribute,
        KnownIntrinsics.OperatorFunctionAttribute,
        KnownIntrinsics.IntrinsicFunctionAttribute,
        KnownIntrinsics.IntrinsicPropertyAttribute,
        KnownIntrinsics.IntrinsicMacroAttribute,
        KnownIntrinsics.DeriveHelperAttribute,
        KnownIntrinsics.IntrinsicConstTypeAttribute,
        KnownIntrinsics.IntrinsicConstFuncAttribute,
        KnownIntrinsics.IntrinsicConstPropertyAttribute,
        KnownIntrinsics.CallingConventionAttribute,
        KnownIntrinsics.ExportAttribute,
        KnownIntrinsics.ImportAttribute,
        KnownIntrinsics.ReflectsReadonlyAttribute,
        KnownIntrinsics.ReflectsEmitAttribute
    ];

    /// <summary> Resolves and validates <c>[module: ...]</c> attributes across all compilation units. </summary>
    private void ResolveAndValidateModuleAttributes()
    {
        foreach (var (app, scope) in context.ModuleAttributes)
        {
            ResolveNamed(app.Name, scope, app);
            string attrName = ResolutionContext.GetSymbolName(app.Name).Last.Text;
            if (DeclarationOnlyIntrinsicAttributes.Contains(attrName))
            {
                context.Diagnostics.ReportModuleAttributePlacement(
                    app.Name.GetSpan() ?? app.GetSpan() ?? default,
                    $"intrinsic attribute '{attrName}' can only target declarations, not '[module: ...]'",
                    app.GetSource());
            }

            // Resolve attribute argument expressions so diagnostics/types/hover work even in types-only modules (zero functions).
            var dummyOwner = context.FunctionSymbols.FirstOrDefault() is { } df
                ? ResolutionContext.GetHandle(df)
                : context.TypeSymbols.FirstOrDefault() is { } dt
                    ? ResolutionContext.GetHandle(dt)
                    : default;
            foreach (var arg in app.Arguments)
            {
                ResolveExpression(arg, scope, dummyOwner);
            }
        }
    }

    /// <summary>
    /// Validates <c>[CallingConvention]</c> and <c>[Export]</c> intrinsic attributes, rejects
    /// <c>[module: ...]</c> on declarations, and enforces C-family ABI and export uniqueness rules.
    /// </summary>
    private void ValidateCallingConventionsAndExports()
    {
        // Validate [CallingConvention] attribute signature itself expects a UInt32-discriminant enum.
        if (context.DiscoveredOperators.CallingConventionAttribute is { } ccAttr &&
            ccAttr.Flags.HasFlag(AttributeFlags.Intrinsic) &&
            ccAttr.Syntax?.Parameters?.Parameters is { Count: 1 } ccParams)
        {
            var paramType = ResolveType(ccParams[0].Declarator.Type, ccAttr.EnclosingScope, reportDiagnostics: false);
            if (paramType.IsResolved && !IsUInt32DiscriminantEnum(paramType))
            {
                context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                    ccParams[0].GetSpan() ?? ccAttr.Syntax.GetSpan() ?? default,
                    "parameter type must be an enum backed by 'UInt32'",
                    ccAttr.Syntax.GetSource(),
                    KnownIntrinsics.CallingConventionAttribute);
            }
        }

        // Reject [module: ...] on non-module declarations and reject [CallingConvention]/[Export] on non-callables.
        foreach (var type in context.TypeSymbols)
            RejectMisplacedAttributes(type.Syntax?.Attributes, type.EnclosingScope, "type");
        foreach (var type in context.NestedTypeSymbols)
            RejectMisplacedAttributes(type.Syntax?.Attributes, type.EnclosingScope, "type");
        foreach (var prop in context.PropertySymbols)
            RejectMisplacedAttributes(prop.Syntax?.Attributes, prop.EnclosingScope, "property");
        foreach (var field in context.FieldSymbols)
            RejectMisplacedAttributes(field.Syntax?.Attributes, field.EnclosingScope, "field");
        foreach (var global in context.GlobalVariableSymbols)
            RejectMisplacedAttributes(global.Syntax?.Attributes, global.EnclosingScope, "variable");

        var exportedNames = new Dictionary<string, (TextSpan Span, SourceText? Source)>(StringComparer.Ordinal);

        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Syntax is null)
                continue;

            ValidateCallableCallingConventionAndExport(
                fn.Syntax,
                fn.Syntax.Attributes,
                fn.Syntax.Signature.Modifiers,
                fn.Syntax.Body,
                fn.Syntax.Signature.Identifier.GetSpan() ?? fn.Syntax.GetSpan() ?? default,
                fn.Syntax.GetSource(),
                fn.EnclosingScope,
                fn.Name.Text,
                fn.Flags,
                fn.GenericParameters.Count > 0,
                fn.Parameters,
                fn.ReturnType,
                isTopLevel: true,
                onCallingConvention: cc => fn.CallingConvention = cc,
                onExported: () => fn.Flags |= FunctionFlags.Exported,
                exportedNames);
        }

        foreach (var method in context.MethodSymbols)
        {
            if (method.Syntax is null)
                continue;

            ValidateCallableCallingConventionAndExport(
                method.Syntax,
                method.Syntax.Attributes,
                method.Syntax.Signature.Modifiers,
                method.Syntax.Body,
                method.Syntax.Signature.Identifier.GetSpan() ?? method.Syntax.GetSpan() ?? default,
                method.Syntax.GetSource(),
                method.EnclosingScope,
                method.Name.Text,
                method.Flags,
                method.GenericParameters.Count > 0,
                method.Parameters,
                method.ReturnType,
                isTopLevel: false,
                onCallingConvention: cc => method.CallingConvention = cc,
                onExported: () => method.Flags |= FunctionFlags.Exported,
                exportedNames);
        }
    }

    private void RejectMisplacedAttributes(IReadOnlyList<AttributeListSyntax>? lists, Scope scope, string targetKind)
    {
        if (lists is null)
            return;

        foreach (var list in lists)
        {
            if (list.IsModuleTarget)
            {
                context.Diagnostics.ReportModuleAttributePlacement(
                    list.TargetToken?.Span ?? list.OpenBracket.Span,
                    "'[module: ...]' attributes can only appear at the top of a source file before declarations",
                    list.GetSource());
                continue;
            }

            foreach (var app in list.Attributes)
            {
                string name = ResolutionContext.GetSymbolName(app.Name).Last.Text;
                if (name == KnownIntrinsics.CallingConventionAttribute)
                    context.Diagnostics.ReportInvalidCallingConvention(app.GetSpan() ?? default, $"'[CallingConvention]' cannot be applied to a {targetKind}", app.GetSource());
                else if (name == KnownIntrinsics.ExportAttribute)
                    context.Diagnostics.ReportInvalidExport(app.GetSpan() ?? default, $"'[Export]' cannot be applied to a {targetKind}", app.GetSource());
            }
        }
    }

    private void ValidateCallableCallingConventionAndExport(
        FunctionDeclaration declSyntax,
        IReadOnlyList<AttributeListSyntax> attributeLists,
        IReadOnlyList<Token> modifiers,
        FunctionBody? body,
        TextSpan nameSpan,
        SourceText? source,
        Scope scope,
        string name,
        FunctionFlags flags,
        bool hasGenerics,
        IReadOnlyList<SymbolHandle> parameters,
        TypeRef returnType,
        bool isTopLevel,
        Action<CallingConventionKind> onCallingConvention,
        Action onExported,
        Dictionary<string, (TextSpan Span, SourceText? Source)> exportedNames)
    {
        bool hasInstanceReceiver = HasInstanceReceiver(parameters);
        bool seenCC = false;
        bool seenExport = false;
        string? exportSymbol = null;
        CallingConventionKind abi = CallingConventionKind.Maho;

        foreach (var list in attributeLists)
        {
            if (list.IsModuleTarget)
            {
                context.Diagnostics.ReportModuleAttributePlacement(
                    list.TargetToken?.Span ?? list.OpenBracket.Span,
                    "'[module: ...]' attributes can only appear at the top of a source file before declarations",
                    list.GetSource());
                continue;
            }

            foreach (var app in list.Attributes)
            {
                string attrName = ResolutionContext.GetSymbolName(app.Name).Last.Text;
                if (attrName == KnownIntrinsics.CallingConventionAttribute)
                {
                    if (seenCC)
                    {
                        context.Diagnostics.ReportInvalidCallingConvention(app.GetSpan() ?? nameSpan, $"duplicate '[CallingConvention]' attribute on '{name}'", source);
                        continue;
                    }
                    seenCC = true;

                    var attrScope = context.GetSyntaxScope(declSyntax, scope);
                    if (attrScope == context.GlobalScope && source is not null)
                    {
                        var ownerTree = context.SyntaxTrees.FirstOrDefault(t => ReferenceEquals(t.SourceText, source));
                        if (ownerTree is not null)
                            attrScope = context.GetSyntaxScope(ownerTree.Root, scope);
                    }
                    if (TryExtractCallingAbi(app, attrScope, out var parsedAbi))
                    {
                        abi = parsedAbi;
                        onCallingConvention(parsedAbi);
                    }
                }
                else if (attrName == KnownIntrinsics.ImportAttribute)
                {
                    if (app.Arguments.Count != 2 ||
                        app.Arguments[0] is not LiteralExpression libLit || libLit.Literal.Kind != TokenKind.String ||
                        app.Arguments[1] is not LiteralExpression symLit || symLit.Literal.Kind != TokenKind.String)
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            app.GetSpan() ?? nameSpan,
                            "requires two string literal arguments: library and symbol",
                            source,
                            KnownIntrinsics.ImportAttribute);
                    }
                    else
                    {
                        string lib = Maho.Resolution.Macros.MacroExpander.UnquoteStringLiteral(libLit.Literal.Value);
                        string sym = Maho.Resolution.Macros.MacroExpander.UnquoteStringLiteral(symLit.Literal.Value);
                        if (string.IsNullOrEmpty(lib) || string.IsNullOrEmpty(sym))
                        {
                            context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                                app.GetSpan() ?? nameSpan,
                                "library and symbol names cannot be empty",
                                source,
                                KnownIntrinsics.ImportAttribute);
                        }
                    }
                }
                else if (attrName == KnownIntrinsics.ExportAttribute)
                {
                    if (seenExport)
                    {
                        context.Diagnostics.ReportInvalidExport(app.GetSpan() ?? nameSpan, $"duplicate '[Export]' attribute on '{name}'", source);
                        continue;
                    }
                    seenExport = true;
                    onExported();

                    if (app.Arguments.Count != 1 || app.Arguments[0] is not LiteralExpression expLit || expLit.Literal.Kind != TokenKind.String)
                    {
                        context.Diagnostics.ReportInvalidExport(app.GetSpan() ?? nameSpan, "'[Export]' requires a single string literal symbol name argument", source);
                    }
                    else
                    {
                        string sym = Maho.Resolution.Macros.MacroExpander.UnquoteStringLiteral(expLit.Literal.Value);
                        if (string.IsNullOrEmpty(sym))
                            context.Diagnostics.ReportInvalidExport(app.GetSpan() ?? nameSpan, "'[Export]' symbol name cannot be empty", source);
                        else
                            exportSymbol = sym;
                    }
                }
            }
        }

        if (seenExport)
        {
            if (!isTopLevel)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' must be declared at top level or inside a namespace", source);

            if (flags.HasFlag(FunctionFlags.Extern))
                context.Diagnostics.ReportInvalidExport(nameSpan, $"extern import function '{name}' cannot be marked '[Export]'", source);
            else if (flags.HasFlag(FunctionFlags.Intrinsic))
                context.Diagnostics.ReportInvalidExport(nameSpan, $"intrinsic function '{name}' cannot be marked '[Export]'", source);
            else if (body is FunctionEmptyBody or null)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' must have a body", source);

            foreach (var mod in modifiers)
            {
                if (mod.MatchingKind is MatchingKeywordKind.Public or MatchingKeywordKind.Internal or MatchingKeywordKind.Protected or MatchingKeywordKind.Private)
                    context.Diagnostics.ReportInvalidExport(mod.Span, $"exported function '{name}' cannot specify explicit visibility modifier '{mod.Value}'", source);
            }

            if (hasInstanceReceiver)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' cannot have an instance 'this' receiver", source);

            if (hasGenerics)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' cannot declare generic parameters", source);

            string effectiveExportName = exportSymbol ?? name;
            if (exportedNames.TryGetValue(effectiveExportName, out _))
                context.Diagnostics.ReportInvalidExport(nameSpan, $"duplicate exported symbol name '{effectiveExportName}' in this compilation", source);
            else
                exportedNames[effectiveExportName] = (nameSpan, source);
        }

        bool isForeignAbi = abi is CallingConventionKind.C or CallingConventionKind.StdCall or CallingConventionKind.FastCall or CallingConventionKind.SysV64 or CallingConventionKind.Win64 or CallingConventionKind.VectorCall;
        if (isForeignAbi && (flags.HasFlag(FunctionFlags.Extern) || seenExport))
        {
            if (hasInstanceReceiver)
                context.Diagnostics.ReportInvalidCallingConvention(nameSpan, $"'{abi}' calling convention on '{name}' cannot have an instance 'this' receiver", source);
            if (hasGenerics)
                context.Diagnostics.ReportInvalidCallingConvention(nameSpan, $"'{abi}' calling convention on '{name}' cannot declare generic parameters", source);

            foreach (var pHandle in parameters)
            {
                if (context.GetParameterSymbol(pHandle) is not { } p || p.IsReceiver || p.Type.IsError || p.Type.IsUnresolved)
                    continue;

                if (IsForeignAbiManagedType(context, p.Type))
                {
                    var pSpan = p.Syntax?.Declarator.Type.GetSpan() ?? p.Syntax?.GetSpan() ?? nameSpan;
                    context.Diagnostics.ReportInvalidCallingConvention(
                        pSpan,
                        $"'{abi}' calling convention on '{name}' cannot use managed type '{p.Type.ToDisplayString(context)}' in parameter '{p.Name.Text}'",
                        p.Syntax?.GetSource() ?? source);
                }
            }

            if (!returnType.IsError && !returnType.IsUnresolved && IsForeignAbiManagedType(context, returnType))
            {
                var rSpan = declSyntax.Signature.ReturnType?.GetSpan() ?? nameSpan;
                context.Diagnostics.ReportInvalidCallingConvention(
                    rSpan,
                    $"'{abi}' calling convention on '{name}' cannot return managed type '{returnType.ToDisplayString(context)}'",
                    source);
            }
        }
    }

    /// <summary>Returns whether <paramref name="type"/> is or contains a GC-managed type disallowed across foreign ABIs (raw pointers remain permitted).</summary>
    private static bool IsForeignAbiManagedType(ResolutionContext context, TypeRef type, HashSet<SymbolHandle>? visited = null)
    {
        if (type.IsError || type.IsUnresolved || type.IsInferred || type.IsLiteral)
            return false;

        if (type.SpecialType is AliasSemanticType aliasSem)
            return IsForeignAbiManagedType(context, aliasSem.TargetType, visited);

        if (type.SpecialType is PointerSemanticType)
            return false;

        if (type.SpecialType is ManagedReferenceSemanticType)
            return true;

        if (type.SpecialType is TupleSemanticType tup)
            return tup.Elements.Any(e => IsForeignAbiManagedType(context, e.Type, visited));

        if (type.SpecialType is ArraySemanticType arr)
            return IsForeignAbiManagedType(context, arr.ElementType, visited);

        if (type.SpecialType is SliceSemanticType slice)
            return IsForeignAbiManagedType(context, slice.ElementType, visited);

        if (type.SpecialType is OptionalSemanticType opt)
            return IsForeignAbiManagedType(context, opt.ElementType, visited);

        if (type.SpecialType is UnionSemanticType u)
            return u.Variants.Any(v => IsForeignAbiManagedType(context, v, visited));

        return DeclarationResolutionPass.IsManagedType(context, type, visited) ||
               ContainsManagedReference(context, type);
    }

    private bool HasInstanceReceiver(IReadOnlyList<SymbolHandle> parameters)
    {
        foreach (var pHandle in parameters)
        {
            if (context.GetParameterSymbol(pHandle) is { } p && p.IsReceiver)
                return true;
        }
        return false;
    }

    private bool TryExtractCallingAbi(AttributeApplication app, Scope scope, out CallingConventionKind abi)
    {
        abi = CallingConventionKind.Maho;
        var span = app.GetSpan() ?? default;
        var source = app.GetSource();

        if (app.Arguments.Count != 1)
        {
            context.Diagnostics.ReportInvalidCallingConvention(span, "'[CallingConvention]' requires exactly one 'CallingAbi' enum argument", source);
            return false;
        }

        var arg = app.Arguments[0];
        if (arg is not MemberAccessExpression memberAccess ||
            !TryResolveEnumVariantDiscriminant(memberAccess, scope, out uint discriminant))
        {
            context.Diagnostics.ReportInvalidCallingConvention(arg.GetSpan() ?? span, "'[CallingConvention]' argument must be a constant 'CallingAbi' enum variant (e.g. 'CallingAbi.C')", source);
            return false;
        }

        if (!Enum.IsDefined(typeof(CallingConventionKind), discriminant))
        {
            context.Diagnostics.ReportInvalidCallingConvention(arg.GetSpan() ?? span, $"unknown calling convention discriminant value '{discriminant}'", source);
            return false;
        }

        abi = (CallingConventionKind)discriminant;
        return true;
    }

    private bool TryResolveEnumVariantDiscriminant(MemberAccessExpression access, Scope scope, out uint value)
    {
        value = 0;
        var enumSym = ResolveEnumPathSymbol(access.Expression, scope);
        if (enumSym is null)
            return false;

        var enumType = TypeRef.Resolved(ResolutionContext.GetHandle(enumSym));
        if (!IsUInt32DiscriminantEnum(enumType))
            return false;

        if (enumSym is not ISumTypeSymbol sym)
            return false;

        string variantName = access.Identifier.Value;
        uint nextValue = 0;
        foreach (var vHandle in sym.EnumVariants)
        {
            if (context.GetEnumVariantSymbol(vHandle) is not { } variant)
                continue;

            if (variant.ExplicitValue is LiteralExpression lit &&
                lit.Literal.Kind is TokenKind.Integer or TokenKind.SuffixedInteger &&
                uint.TryParse(lit.ValueWithoutSuffix.Replace("_", ""), out uint explicitVal))
            {
                nextValue = explicitVal;
            }

            if (variant.Name.Text == variantName)
            {
                value = nextValue;
                return true;
            }
            nextValue++;
        }

        return false;
    }

    private Symbol? ResolveEnumPathSymbol(Expression expr, Scope scope)
    {
        var parts = new List<SymbolPart>();
        Expression? cur = expr;
        while (cur is MemberAccessExpression ma)
        {
            parts.Add(context.GetScopedSymbolPart(ma.Identifier));
            cur = ma.Expression;
        }
        if (cur is NamedExpression id)
            parts.Add(context.GetScopedSymbolPart(id.Identifier));
        else
            return null;

        parts.Reverse();
        return ResolveSingle(scope, new SymbolName(parts.ToArray()));
    }
}
