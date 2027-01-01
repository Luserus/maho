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
        KnownIntrinsics.ReflectsReadOnlyAttribute,
        KnownIntrinsics.ReflectsEmitAttribute,
        KnownIntrinsics.MustUseAttribute,
        KnownIntrinsics.AllowUninit,
        KnownIntrinsics.WhenInitOnly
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
            var dummyOwner = context.FunctionSymbols.Count > 0
                ? context.MakeHandle(EishoCodec.TableId.FuncDef, 0)
                : context.TypeSymbols.Count > 0
                    ? context.MakeHandle(EishoCodec.TableId.TypeDef, 0)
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
        foreach (var prop in context.PropertySymbols)
            RejectMisplacedAttributes(prop.Syntax?.Attributes, prop.EnclosingScope, "property", allowFieldTarget: true);
        foreach (var field in context.FieldSymbols)
            RejectMisplacedAttributes(field.Syntax?.Attributes, field.EnclosingScope, "field");
        foreach (var global in context.GlobalVariableSymbols)
            RejectMisplacedAttributes(global.Syntax?.Attributes, global.EnclosingScope, "variable");

        var exportedNames = new Dictionary<string, (TextSpan Span, SourceText? Source)>(StringComparer.Ordinal);

        foreach (var fn in context.FunctionSymbols)
        {
            if (fn.Syntax is null || fn.Syntax.Attributes.Count == 0)
                continue;
            if (!fn.IsFreeFunction && !fn.IsMethod)
                continue;

            ValidateCallableCallingConventionAndExport(fn, fn.Syntax, isTopLevel: fn.IsFreeFunction, exportedNames);
        }
    }

    private void RejectMisplacedAttributes(IReadOnlyList<AttributeListSyntax>? lists, Scope scope, string targetKind, bool allowFieldTarget = false)
    {
        if (lists is null || lists.Count == 0)
            return;

        for (int li = 0; li < lists.Count; li++)
        {
            var list = lists[li];
            if (list.IsModuleTarget)
            {
                context.Diagnostics.ReportModuleAttributePlacement(
                    list.TargetToken?.Span ?? list.OpenBracket.Span,
                    "'[module: ...]' attributes can only appear at the top of a source file before declarations",
                    list.GetSource());
                continue;
            }
            if (list.IsFieldTarget && !allowFieldTarget)
            {
                context.Diagnostics.ReportFieldAttributePlacement(
                    list.TargetToken?.Span ?? list.OpenBracket.Span,
                    $"'[field: ...]' can only be applied to a property with a backing field, not a {targetKind}",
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
        FunctionSymbol callable,
        FunctionDeclaration declSyntax,
        bool isTopLevel,
        Dictionary<string, (TextSpan Span, SourceText? Source)> exportedNames)
    {
        var attributeLists = declSyntax.Attributes;
        var modifiers = declSyntax.Signature.Modifiers;
        var body = declSyntax.Body;
        var scope = callable.EnclosingScope;
        var flags = callable.Flags;
        bool hasGenerics = callable.GenericParameters.Count > 0;
        var parameters = callable.Parameters;
        var returnType = callable.ReturnType;

        TextSpan? cachedNameSpan = null;
        SourceText? cachedSource = null;
        string? cachedName = null;
        TextSpan GetNameSpan() => cachedNameSpan ??= declSyntax.Signature.Identifier.GetSpan() ?? declSyntax.GetSpan() ?? default;
        SourceText? GetSource() => cachedSource ??= declSyntax.GetSource();
        string GetName() => cachedName ??= callable.Name.Text;

        bool hasInstanceReceiver = false;
        bool seenCC = false;
        bool seenExport = false;
        string? exportSymbol = null;
        CallingConventionKind abi = CallingConventionKind.Default;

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
            if (list.IsFieldTarget)
            {
                context.Diagnostics.ReportFieldAttributePlacement(
                    list.TargetToken?.Span ?? list.OpenBracket.Span,
                    "'[field: ...]' can only be applied to a property with a backing field, not a function or method",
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
                        context.Diagnostics.ReportInvalidCallingConvention(app.GetSpan() ?? GetNameSpan(), $"duplicate '[CallingConvention]' attribute on '{GetName()}'", GetSource());
                        continue;
                    }
                    seenCC = true;

                    var attrScope = context.GetSyntaxScope(declSyntax, scope);
                    var source = GetSource();
                    if (attrScope == context.GlobalScope && source is not null)
                    {
                        var ownerTree = context.SyntaxTrees.FirstOrDefault(t => ReferenceEquals(t.SourceText, source));
                        if (ownerTree is not null)
                            attrScope = context.GetSyntaxScope(ownerTree.Root, scope);
                    }
                    if (TryExtractCallingAbi(app, attrScope, out var parsedAbi))
                    {
                        abi = parsedAbi;
                        callable.CallingConvention = parsedAbi;
                    }
                }
                else if (attrName == KnownIntrinsics.ImportAttribute)
                {
                    if (app.Arguments.Count != 2 ||
                        app.Arguments[0] is not LiteralExpression libLit || libLit.Literal.Kind != TokenKind.String ||
                        app.Arguments[1] is not LiteralExpression symLit || symLit.Literal.Kind != TokenKind.String)
                    {
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                            app.GetSpan() ?? GetNameSpan(),
                            "requires two string literal arguments: library and symbol",
                            GetSource(),
                            KnownIntrinsics.ImportAttribute);
                    }
                    else
                    {
                        string lib = Maho.Resolution.Macros.MacroExpander.UnquoteStringLiteral(libLit.Literal.Value);
                        string sym = Maho.Resolution.Macros.MacroExpander.UnquoteStringLiteral(symLit.Literal.Value);
                        if (string.IsNullOrEmpty(lib) || string.IsNullOrEmpty(sym))
                        {
                            context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                                app.GetSpan() ?? GetNameSpan(),
                                "library and symbol names cannot be empty",
                                GetSource(),
                                KnownIntrinsics.ImportAttribute);
                        }
                    }
                }
                else if (attrName == KnownIntrinsics.ExportAttribute)
                {
                    if (seenExport)
                    {
                        context.Diagnostics.ReportInvalidExport(app.GetSpan() ?? GetNameSpan(), $"duplicate '[Export]' attribute on '{GetName()}'", GetSource());
                        continue;
                    }
                    seenExport = true;
                    callable.Flags |= FunctionFlags.Exported;

                    if (app.Arguments.Count != 1 || app.Arguments[0] is not LiteralExpression expLit || expLit.Literal.Kind != TokenKind.String)
                    {
                        context.Diagnostics.ReportInvalidExport(app.GetSpan() ?? GetNameSpan(), "'[Export]' requires a single string literal symbol name argument", GetSource());
                    }
                    else
                    {
                        string sym = Maho.Resolution.Macros.MacroExpander.UnquoteStringLiteral(expLit.Literal.Value);
                        if (string.IsNullOrEmpty(sym))
                            context.Diagnostics.ReportInvalidExport(app.GetSpan() ?? GetNameSpan(), "'[Export]' symbol name cannot be empty", GetSource());
                        else
                            exportSymbol = sym;
                    }
                }
            }
        }

        if (!seenExport && !(abi is CallingConventionKind.C or CallingConventionKind.StdCall or CallingConventionKind.FastCall or CallingConventionKind.SysV64 or CallingConventionKind.Win64 or CallingConventionKind.VectorCall))
            return;

        hasInstanceReceiver = HasInstanceReceiver(parameters);
        var nameSpan = GetNameSpan();
        var sourceFinal = GetSource();
        var name = GetName();

        if (seenExport)
        {
            if (!isTopLevel)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' must be declared at top level or inside a namespace", sourceFinal);

            if (flags.HasFlag(FunctionFlags.Extern))
                context.Diagnostics.ReportInvalidExport(nameSpan, $"extern import function '{name}' cannot be marked '[Export]'", sourceFinal);
            else if (flags.HasFlag(FunctionFlags.Intrinsic))
                context.Diagnostics.ReportInvalidExport(nameSpan, $"intrinsic function '{name}' cannot be marked '[Export]'", sourceFinal);
            else if (body is FunctionEmptyBody or null)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' must have a body", sourceFinal);

            foreach (var mod in modifiers)
            {
                if (mod.MatchingKind is MatchingKeywordKind.Public or MatchingKeywordKind.Internal or MatchingKeywordKind.Protected or MatchingKeywordKind.Private)
                    context.Diagnostics.ReportInvalidExport(mod.Span, $"exported function '{name}' cannot specify explicit visibility modifier '{mod.Value}'", sourceFinal);
            }

            if (hasInstanceReceiver)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' cannot have an instance 'this' receiver", sourceFinal);

            if (hasGenerics)
                context.Diagnostics.ReportInvalidExport(nameSpan, $"exported function '{name}' cannot declare generic parameters", sourceFinal);

            string effectiveExportName = exportSymbol ?? name;
            if (exportedNames.TryGetValue(effectiveExportName, out _))
                context.Diagnostics.ReportInvalidExport(nameSpan, $"duplicate exported symbol name '{effectiveExportName}' in this compilation", sourceFinal);
            else
                exportedNames[effectiveExportName] = (nameSpan, sourceFinal);
        }

        bool isForeignAbi = abi is CallingConventionKind.C or CallingConventionKind.StdCall or CallingConventionKind.FastCall or CallingConventionKind.SysV64 or CallingConventionKind.Win64 or CallingConventionKind.VectorCall;
        if (isForeignAbi && (flags.HasFlag(FunctionFlags.Extern) || seenExport))
        {
            if (hasInstanceReceiver)
                context.Diagnostics.ReportInvalidCallingConvention(nameSpan, $"'{abi}' calling convention on '{name}' cannot have an instance 'this' receiver", sourceFinal);
            if (hasGenerics)
                context.Diagnostics.ReportInvalidCallingConvention(nameSpan, $"'{abi}' calling convention on '{name}' cannot declare generic parameters", sourceFinal);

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
                        p.Syntax?.GetSource() ?? sourceFinal);
                }
            }

            if (!returnType.IsError && !returnType.IsUnresolved && IsForeignAbiManagedType(context, returnType))
            {
                var rSpan = declSyntax.Signature.ReturnType?.GetSpan() ?? nameSpan;
                context.Diagnostics.ReportInvalidCallingConvention(
                    rSpan,
                    $"'{abi}' calling convention on '{name}' cannot return managed type '{returnType.ToDisplayString(context)}'",
                    sourceFinal);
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
        abi = CallingConventionKind.Default;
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

        if (discriminant > (uint)CallingConventionKind.VectorCall || !Enum.IsDefined((CallingConventionKind)(byte)discriminant))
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
        var enumEntry = ResolveEnumPathSymbol(access.Expression, scope);
        if (enumEntry is not { Handle: var enumHandle, Symbol: var enumSym })
            return false;

        var enumType = TypeRef.Resolved(enumHandle);
        if (!IsUInt32DiscriminantEnum(enumType))
            return false;

        if (enumSym is not ISumTypeSymbol sym)
            return false;

        var variantSpan = access.Identifier.AsSpan();
        uint nextValue = 0;
        foreach (var vHandle in sym.EnumVariants)
        {
            if (context.GetEnumVariantSymbol(vHandle) is not { } variant)
                continue;

            if (variant.ExplicitValue is LiteralExpression lit &&
                lit.Literal.Kind is TokenKind.Integer or TokenKind.SuffixedInteger)
            {
                var rawLit = lit.Literal.AsSpan();
                var suffLen = lit.Literal.GetSuffixSpan().Length;
                if (suffLen > 0)
                    rawLit = rawLit[..^suffLen].TrimEnd((byte)'_');

                if (rawLit.IndexOf((byte)'_') < 0 &&
                    System.Buffers.Text.Utf8Parser.TryParse(rawLit, out uint fastVal, out int consumed) &&
                    consumed == rawLit.Length)
                {
                    nextValue = fastVal;
                }
                else if (uint.TryParse(lit.ValueWithoutSuffix.Replace("_", ""), out uint explicitVal))
                {
                    nextValue = explicitVal;
                }
            }

            if (variant.Name.MatchesText(variantSpan))
            {
                value = nextValue;
                return true;
            }
            nextValue++;
        }

        return false;
    }

    private SymbolEntry? ResolveEnumPathSymbol(Expression expr, Scope scope)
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
