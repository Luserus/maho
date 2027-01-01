using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Text;

namespace Maho.Resolution;

/// <summary>
/// Resolution Pass 2: Intrinsic and Operator Discovery.
/// <para>
/// Responsible for:
/// 1. Inspecting imported libraries/projects and merging declared intrinsics and operators.
/// 2. Discovering and validating compiler-recognized attribute declarations (<c>IntrinsicType</c>, <c>OperatorFunction</c>, <c>IntrinsicFunction</c>).
/// 3. Discovering types decorated with <c>[IntrinsicType("...")]</c> and enforcing strict topological ABI layout contracts
///    (e.g., zero instance fields on primitive scalars; pointer/reference requiring <c>nuint</c> field; <c>Str</c> requiring <c>Int8&amp;</c> and <c>Int64</c> length).
/// 4. Discovering and cataloging operator traits and their methods in <see cref="DiscoveredOperators"/>.
/// 5. Discovering compiler intrinsic functions.
/// </para>
/// </summary>
internal sealed partial class IntrinsicDiscoveryPass : ResolutionPass
{
    private ResolutionContext context = null!;

    /// <summary>
    /// Executes the intrinsic and operator discovery pass over the compilation context.
    /// </summary>
    /// <param name="context">The shared compilation resolution context.</param>
    public override void Resolve(ResolutionContext context)
    {
        this.context = context;

        // 1. Linked metadata inspection
        ImportReferencedIntrinsics();

        // 1.5. Pre-evaluate pure constant symbols so intrinsic attributes and generic arguments can reference consts
        Passes.ConstantFoldingPass.PreEvaluateConstantSymbols(context);

        // 2. Discover & retroactively verify IntrinsicType attribute
        var candidateAttr = DiscoverAndValidateIntrinsicAttribute();

        // 3. Discover all types applying IntrinsicType and IntrinsicConstType
        DiscoverAndValidateIntrinsicTypes(candidateAttr);
        DiscoverAndValidateIntrinsicConstTypes();

        // 4-5. Discover and validate operator functions, intrinsic functions, const functions, properties, const properties, macros, and reflection attributes
        DiscoverAndValidateFunctionsAndProperties();
        DiscoverAndValidateIntrinsicMacros();
        DiscoverReflectionEffectAttributes();
    }

    /// <summary>
    /// Pre-expansion discovery pass locating compiler-recognized macro and helper attributes
    /// (<c>IntrinsicMacro</c>, <c>DeriveHelper</c>) across current and referenced syntax trees
    /// without requiring declarations when compilations omit them.
    /// </summary>
    internal static void DiscoverMacroAndAttributeIntrinsics(
        ResolutionContext context,
        HashSet<string> intrinsicMacroAttrNames,
        HashSet<string> deriveHelperAttrNames)
    {
        if (context.DiscoveredOperators.IntrinsicMacroAttribute is { } discMacroAttr)
            intrinsicMacroAttrNames.Add(discMacroAttr.Name.Text);

        if (context.DiscoveredOperators.DeriveHelperAttribute is { } discDeriveAttr)
            deriveHelperAttrNames.Add(discDeriveAttr.Name.Text);

        foreach (var project in context.ReferencedProjects)
        {
            if (project.DiscoveredOperators.IntrinsicMacroAttribute is { } projMacroAttr)
                intrinsicMacroAttrNames.Add(projMacroAttr.Name.Text);

            if (project.DiscoveredOperators.DeriveHelperAttribute is { } projDeriveAttr)
                deriveHelperAttrNames.Add(projDeriveAttr.Name.Text);

            foreach (var tree in project.SyntaxTrees)
                CollectAttributeIntrinsicsFromTopLevels(tree.Root.Members, intrinsicMacroAttrNames, deriveHelperAttrNames);
        }

        foreach (var tree in context.SyntaxTrees)
            CollectAttributeIntrinsicsFromTopLevels(tree.Root.Members, intrinsicMacroAttrNames, deriveHelperAttrNames);
    }

    /// <summary>Recursively scans top-level declarations for intrinsic macro/attribute declarations.</summary>
    private static void CollectAttributeIntrinsicsFromTopLevels(
        IEnumerable<Syntax.TopLevel> members,
        HashSet<string> intrinsicMacroAttrNames,
        HashSet<string> deriveHelperAttrNames)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case Syntax.TopLevelAttributeDeclaration attrDecl:
                    TryRecordRequiredMacroOrHelperAttribute(attrDecl.Attribute, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.TopLevelBlockDeclaration block:
                    CollectAttributeIntrinsicsFromTopLevels(block.Members, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.NamespaceDeclaration ns when ns.Body is Syntax.NamespaceBlockBody nsBody:
                    CollectAttributeIntrinsicsFromTopLevels(nsBody.Members, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.TopLevelTypeDeclaration typeDecl when typeDecl.Type.Body is Syntax.TypeBlockBody body:
                    CollectAttributeIntrinsicsFromMembers(body.Members, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.TopLevelFunctionDeclaration funcDecl when funcDecl.Function.Body is Syntax.FunctionBlockBody funcBody:
                    CollectAttributeIntrinsicsFromLocals(funcBody.Locals, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
            }
        }
    }

    /// <summary>Recursively scans type member declarations for intrinsic macro/attribute declarations.</summary>
    private static void CollectAttributeIntrinsicsFromMembers(
        IEnumerable<Syntax.Member> members,
        HashSet<string> intrinsicMacroAttrNames,
        HashSet<string> deriveHelperAttrNames)
    {
        foreach (var member in members)
        {
            switch (member)
            {
                case Syntax.MemberAttributeDeclaration attrDecl:
                    TryRecordRequiredMacroOrHelperAttribute(attrDecl.Attribute, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.MemberTypeDeclaration innerType when innerType.Type.Body is Syntax.TypeBlockBody innerBody:
                    CollectAttributeIntrinsicsFromMembers(innerBody.Members, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.MemberFunctionDeclaration methodDecl when methodDecl.Function.Body is Syntax.FunctionBlockBody methodBody:
                    CollectAttributeIntrinsicsFromLocals(methodBody.Locals, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
            }
        }
    }

    /// <summary>Recursively scans local declarations and nested blocks for intrinsic macro/attribute declarations.</summary>
    private static void CollectAttributeIntrinsicsFromLocals(
        IEnumerable<Syntax.Local> locals,
        HashSet<string> intrinsicMacroAttrNames,
        HashSet<string> deriveHelperAttrNames)
    {
        foreach (var local in locals)
        {
            switch (local)
            {
                case Syntax.LocalAttributeDeclaration attrDecl:
                    TryRecordRequiredMacroOrHelperAttribute(attrDecl.Attribute, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.LocalExpressionStatement exprStmt when exprStmt.Expression is Syntax.BlockExpression block:
                    CollectAttributeIntrinsicsFromLocals(block.Locals, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.LocalExpressionStatement constStmt when constStmt.Expression is Syntax.ConstExpression constExpr:
                    CollectAttributeIntrinsicsFromLocals(constExpr.Body.Locals, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.LocalFunctionDeclaration localFunc when localFunc.Function.Body is Syntax.FunctionBlockBody funcBody:
                    CollectAttributeIntrinsicsFromLocals(funcBody.Locals, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
                case Syntax.LocalTypeDeclaration localType when localType.Type.Body is Syntax.TypeBlockBody typeBody:
                    CollectAttributeIntrinsicsFromMembers(typeBody.Members, intrinsicMacroAttrNames, deriveHelperAttrNames);
                    break;
            }
        }
    }

    /// <summary>Records recognized macro-system attribute names from <paramref name="sig"/> when marked <c>intrinsic</c> or matching known names.</summary>
    private static void TryRecordRequiredMacroOrHelperAttribute(
        Syntax.AttributeSignature sig,
        HashSet<string> intrinsicMacroAttrNames,
        HashSet<string> deriveHelperAttrNames)
    {
        bool hasIntrinsicMod = sig.Modifiers.Any(static m => m.MatchingKind is Syntax.MatchingKeywordKind.Intrinsic);
        string name = GetTrailingAttributeName(sig.Name);
        if (name == KnownIntrinsics.IntrinsicMacroAttribute && (hasIntrinsicMod || (sig.Parameters?.Parameters.Count ?? 0) == 1))
            intrinsicMacroAttrNames.Add(name);
        else if (name == KnownIntrinsics.DeriveHelperAttribute && hasIntrinsicMod)
            deriveHelperAttrNames.Add(name);
    }

    /// <summary>Extracts the unqualified trailing segment name of an attribute name syntax node.</summary>
    private static string GetTrailingAttributeName(Syntax.NamedSyntax name) => name switch
    {
        Syntax.QualifiedName q when q.Parts.Count > 0 => GetTrailingAttributeName(q.Parts[^1]),
        Syntax.ScopeQualifiedName sq => GetTrailingAttributeName(sq.MemberName),
        _ => name.ToString() ?? string.Empty
    };

    /// <summary>
    /// Imports intrinsic attributes, types, and operator registrations from referenced external projects.
    /// </summary>
    private void ImportReferencedIntrinsics()
    {
        foreach (var project in context.ReferencedProjects)
        {
            if (context.DiscoveredIntrinsics.IntrinsicTypeAttribute is null && project.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null)
                context.DiscoveredIntrinsics.IntrinsicTypeAttribute = project.DiscoveredIntrinsics.IntrinsicTypeAttribute;

            if (context.DiscoveredIntrinsics.IntrinsicConstTypeAttribute is null && project.DiscoveredIntrinsics.IntrinsicConstTypeAttribute is not null)
                context.DiscoveredIntrinsics.IntrinsicConstTypeAttribute = project.DiscoveredIntrinsics.IntrinsicConstTypeAttribute;

            foreach (var (name, handle) in project.DiscoveredIntrinsics.All)
            {
                project.DiscoveredIntrinsics.TryGetDeclarationInfo(name, out var span, out var source);

                if (context.DiscoveredIntrinsics.TryGet(name, out var existingHandle))
                {
                    if (existingHandle != handle)
                    {
                        context.DiscoveredIntrinsics.TryGetDeclarationInfo(name, out var existingSpan, out var existingSource);
                        context.Diagnostics.ReportDuplicateIntrinsicType(name, span, existingSpan, source, existingSource);
                    }
                    continue;
                }

                context.DiscoveredIntrinsics.Register(name, handle, span, source);
            }

            foreach (var (name, handle) in project.DiscoveredIntrinsics.AllConst)
            {
                project.DiscoveredIntrinsics.TryGetConstDeclarationInfo(name, out var span, out var source);

                if (context.DiscoveredIntrinsics.TryGetConst(name, out var existingHandle))
                {
                    if (existingHandle != handle)
                    {
                        context.DiscoveredIntrinsics.TryGetConstDeclarationInfo(name, out var existingSpan, out var existingSource);
                        context.Diagnostics.ReportDuplicateIntrinsicType(name, span, existingSpan, source, existingSource);
                    }
                    continue;
                }

                context.DiscoveredIntrinsics.RegisterConst(name, handle, span, source);
            }

            if (context.DiscoveredOperators.OperatorFunctionAttribute is null && project.DiscoveredOperators.OperatorFunctionAttribute is not null)
                context.DiscoveredOperators.OperatorFunctionAttribute = project.DiscoveredOperators.OperatorFunctionAttribute;

            if (context.DiscoveredOperators.IntrinsicFunctionAttribute is null && project.DiscoveredOperators.IntrinsicFunctionAttribute is not null)
                context.DiscoveredOperators.IntrinsicFunctionAttribute = project.DiscoveredOperators.IntrinsicFunctionAttribute;

            if (context.DiscoveredOperators.IntrinsicPropertyAttribute is null && project.DiscoveredOperators.IntrinsicPropertyAttribute is not null)
                context.DiscoveredOperators.IntrinsicPropertyAttribute = project.DiscoveredOperators.IntrinsicPropertyAttribute;

            if (context.DiscoveredOperators.IntrinsicMacroAttribute is null && project.DiscoveredOperators.IntrinsicMacroAttribute is not null)
                context.DiscoveredOperators.IntrinsicMacroAttribute = project.DiscoveredOperators.IntrinsicMacroAttribute;

            if (context.DiscoveredOperators.DeriveHelperAttribute is null && project.DiscoveredOperators.DeriveHelperAttribute is not null)
                context.DiscoveredOperators.DeriveHelperAttribute = project.DiscoveredOperators.DeriveHelperAttribute;

            if (context.DiscoveredOperators.IntrinsicConstFuncAttribute is null && project.DiscoveredOperators.IntrinsicConstFuncAttribute is not null)
                context.DiscoveredOperators.IntrinsicConstFuncAttribute = project.DiscoveredOperators.IntrinsicConstFuncAttribute;

            if (context.DiscoveredOperators.IntrinsicConstPropertyAttribute is null && project.DiscoveredOperators.IntrinsicConstPropertyAttribute is not null)
                context.DiscoveredOperators.IntrinsicConstPropertyAttribute = project.DiscoveredOperators.IntrinsicConstPropertyAttribute;

            if (context.DiscoveredOperators.CallingConventionAttribute is null && project.DiscoveredOperators.CallingConventionAttribute is not null)
                context.DiscoveredOperators.CallingConventionAttribute = project.DiscoveredOperators.CallingConventionAttribute;

            if (context.DiscoveredOperators.ExportAttribute is null && project.DiscoveredOperators.ExportAttribute is not null)
                context.DiscoveredOperators.ExportAttribute = project.DiscoveredOperators.ExportAttribute;
            if (context.DiscoveredOperators.ImportAttribute is null && project.DiscoveredOperators.ImportAttribute is not null)
                context.DiscoveredOperators.ImportAttribute = project.DiscoveredOperators.ImportAttribute;

            if (context.DiscoveredOperators.ReflectsReadOnlyAttribute is null && project.DiscoveredOperators.ReflectsReadOnlyAttribute is not null)
                context.DiscoveredOperators.ReflectsReadOnlyAttribute = project.DiscoveredOperators.ReflectsReadOnlyAttribute;

            if (context.DiscoveredOperators.ReflectsEmitAttribute is null && project.DiscoveredOperators.ReflectsEmitAttribute is not null)
                context.DiscoveredOperators.ReflectsEmitAttribute = project.DiscoveredOperators.ReflectsEmitAttribute;

            if (context.DiscoveredOperators.MustUseAttribute is null && project.DiscoveredOperators.MustUseAttribute is not null)
                context.DiscoveredOperators.MustUseAttribute = project.DiscoveredOperators.MustUseAttribute;

            for (int fi = 0; fi < project.FunctionSymbols.Count; fi++)
            {
                var fn = project.FunctionSymbols[fi];
                if (fn.IntrinsicConstSignature is { } sig)
                {
                    var handle = project.MakeHandle(EishoCodec.TableId.FuncDef, fi);
                    if (project.DiscoveredOperators.TryGetBoundConstContract(handle, out var contract))
                        context.DiscoveredOperators.BindConstFunc(handle, sig, contract);
                    else
                        context.DiscoveredOperators.RegisterConstFunc(handle, sig);
                }
            }
            for (int pi = 0; pi < project.PropertySymbols.Count; pi++)
            {
                var p = project.PropertySymbols[pi];
                if (p.IntrinsicConstSignature is { } sig)
                {
                    var handle = project.MakeHandle(EishoCodec.TableId.PropertyDef, pi);
                    if (project.DiscoveredOperators.TryGetBoundConstContract(handle, out var contract))
                        context.DiscoveredOperators.BindConstFunc(handle, sig, contract);
                    else
                        context.DiscoveredOperators.RegisterConstFunc(handle, sig);
                }
            }

            foreach (var (opKind, list) in project.DiscoveredOperators.AllByKind)
            {
                foreach (var op in list)
                    context.DiscoveredOperators.Register(op.Kind, op.TraitHandle, op.MethodHandle, op.Span, op.Source);
            }

            foreach (var (h, propKind) in project.DiscoveredOperators.AllIntrinsicProperties)
                context.DiscoveredOperators.RegisterIntrinsicProperty(h, propKind);

            foreach (var (h, fnKind) in project.DiscoveredOperators.AllIntrinsicFunctions)
                context.DiscoveredOperators.RegisterIntrinsicFunction(h, fnKind);

            foreach (var (h, macroKind) in project.DiscoveredOperators.AllIntrinsicMacros)
                context.DiscoveredOperators.RegisterIntrinsicMacro(h, macroKind);
        }
    }

    /// <summary>
    /// Discovers compiler-recognized intrinsic attributes and retroactively verifies that their single parameter has type <c>Str&amp;</c>.
    /// </summary>
    private AttributeSymbol? DiscoverAndValidateIntrinsicAttribute()
    {
        AttributeSymbol? candidateAttr = null;

        // Check all attribute symbols (and nested)
        var allAttributes = context.AttributeSymbols;

        foreach (var symbol in allAttributes)
        {
            if (symbol is not AttributeSymbol attr)
                continue;

            bool isMarkedIntrinsic = attr.Flags.HasFlag(AttributeFlags.Intrinsic);

            if (isMarkedIntrinsic &&
                attr.Name.Text != KnownIntrinsics.IntrinsicTypeAttribute &&
                attr.Name.Text != KnownIntrinsics.OperatorFunctionAttribute &&
                attr.Name.Text != KnownIntrinsics.IntrinsicFunctionAttribute &&
                attr.Name.Text != KnownIntrinsics.IntrinsicPropertyAttribute &&
                attr.Name.Text != KnownIntrinsics.IntrinsicMacroAttribute &&
                attr.Name.Text != KnownIntrinsics.DeriveHelperAttribute &&
                attr.Name.Text != KnownIntrinsics.IntrinsicConstTypeAttribute &&
                attr.Name.Text != KnownIntrinsics.IntrinsicConstFuncAttribute &&
                attr.Name.Text != KnownIntrinsics.IntrinsicConstPropertyAttribute &&
                attr.Name.Text != KnownIntrinsics.CallingConventionAttribute &&
                attr.Name.Text != KnownIntrinsics.ExportAttribute &&
                attr.Name.Text != KnownIntrinsics.ImportAttribute &&
                attr.Name.Text != KnownIntrinsics.ReflectsReadOnlyAttribute &&
                attr.Name.Text != KnownIntrinsics.ReflectsEmitAttribute &&
                attr.Name.Text != KnownIntrinsics.MustUseAttribute &&
                attr.Name.Text != KnownIntrinsics.AllowUninit &&
                attr.Name.Text != KnownIntrinsics.WhenInitOnly)
            {
                var span = attr.Syntax?.Name.GetSpan() ?? default;
                context.Diagnostics.ReportUnknownIntrinsicAttribute(span, attr.Name.Text, attr.Syntax?.GetSource());
                continue;
            }

            if (attr.Name.Text == KnownIntrinsics.OperatorFunctionAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.OperatorFunctionAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.OperatorFunctionAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.IntrinsicFunctionAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.IntrinsicFunctionAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.IntrinsicFunctionAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.IntrinsicPropertyAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.IntrinsicPropertyAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.IntrinsicPropertyAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.IntrinsicMacroAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.IntrinsicMacroAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.IntrinsicMacroAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.DeriveHelperAttribute)
            {
                int paramCount = attr.Syntax?.Parameters?.Parameters.Count ?? 0;
                if (paramCount > 0 && isMarkedIntrinsic)
                {
                    var span = attr.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        span,
                        "must not declare parameters; derive helper names are supplied directly at application sites",
                        attr.Syntax?.GetSource(),
                        KnownIntrinsics.DeriveHelperAttribute);
                }
                else
                {
                    context.DiscoveredOperators.DeriveHelperAttribute = attr;
                }
            }
            else if (attr.Name.Text == KnownIntrinsics.IntrinsicConstTypeAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.IntrinsicConstTypeAttribute, isMarkedIntrinsic))
                    context.DiscoveredIntrinsics.IntrinsicConstTypeAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.IntrinsicConstFuncAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.IntrinsicConstFuncAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.IntrinsicConstFuncAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.IntrinsicConstPropertyAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.IntrinsicConstPropertyAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.IntrinsicConstPropertyAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.CallingConventionAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.CallingConventionAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.CallingConventionAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.ExportAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.ExportAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.ExportAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.MustUseAttribute)
            {
                if (HasSingleAttributeParameter(attr, KnownIntrinsics.MustUseAttribute, isMarkedIntrinsic))
                    context.DiscoveredOperators.MustUseAttribute = attr;
            }
            else if (attr.Name.Text == KnownIntrinsics.AllowUninit || attr.Name.Text == KnownIntrinsics.WhenInitOnly)
            {
                int paramCount = attr.Syntax?.Parameters?.Parameters.Count ?? 0;
                if (paramCount > 0 && isMarkedIntrinsic)
                {
                    var span = attr.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        span,
                        "must not declare parameters",
                        attr.Syntax?.GetSource(),
                        attr.Name.Text);
                }
            }
            else if (attr.Name.Text == KnownIntrinsics.ReflectsReadOnlyAttribute)
            {
                int paramCount = attr.Syntax?.Parameters?.Parameters.Count ?? 0;
                if (paramCount > 0 && isMarkedIntrinsic)
                {
                    var span = attr.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        span,
                        "must not declare parameters",
                        attr.Syntax?.GetSource(),
                        KnownIntrinsics.ReflectsReadOnlyAttribute);
                }
                else
                {
                    context.DiscoveredOperators.ReflectsReadOnlyAttribute = attr;
                }
            }
            else if (attr.Name.Text == KnownIntrinsics.ReflectsEmitAttribute)
            {
                int paramCount = attr.Syntax?.Parameters?.Parameters.Count ?? 0;
                if (paramCount > 0 && isMarkedIntrinsic)
                {
                    var span = attr.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        span,
                        "must not declare parameters",
                        attr.Syntax?.GetSource(),
                        KnownIntrinsics.ReflectsEmitAttribute);
                }
                else
                {
                    context.DiscoveredOperators.ReflectsEmitAttribute = attr;
                }
            }
            else if (attr.Name.Text == KnownIntrinsics.ImportAttribute)
            {
                int paramCount = attr.Syntax?.Parameters?.Parameters.Count ?? 0;
                if (paramCount != 2 && isMarkedIntrinsic)
                {
                    var span = attr.Syntax?.GetSpan() ?? default;
                    context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                        span,
                        "must accept exactly two parameters (library and symbol)",
                        attr.Syntax?.GetSource(),
                        KnownIntrinsics.ImportAttribute);
                }
                else
                {
                    context.DiscoveredOperators.ImportAttribute = attr;
                }
            }
            else if (attr.Name.Text == KnownIntrinsics.IntrinsicTypeAttribute)
            {
                if (context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null && context.DiscoveredIntrinsics.IntrinsicTypeAttribute != attr)
                {
                    var redeclSpan = attr.Syntax?.Name.GetSpan() ?? default;
                    var firstSpan = context.DiscoveredIntrinsics.IntrinsicTypeAttribute.Syntax?.Name.GetSpan() ?? default;
                    context.Diagnostics.ReportDuplicateDeclaration("attribute", attr.Name.Text, redeclSpan, firstSpan, attr.Syntax?.GetSource(), context.DiscoveredIntrinsics.IntrinsicTypeAttribute.Syntax?.GetSource());
                    continue;
                }

                if (candidateAttr is not null && candidateAttr != attr)
                {
                    var redeclSpan = attr.Syntax?.Name.GetSpan() ?? default;
                    var firstSpan = candidateAttr.Syntax?.Name.GetSpan() ?? default;
                    context.Diagnostics.ReportDuplicateDeclaration("attribute", attr.Name.Text, redeclSpan, firstSpan, attr.Syntax?.GetSource(), candidateAttr.Syntax?.GetSource());
                    continue;
                }

                int paramCount = attr.Syntax?.Parameters?.Parameters.Count ?? 0;

                if (paramCount != 1)
                {
                    if (isMarkedIntrinsic || paramCount > 0)
                    {
                        var span = attr.Syntax?.GetSpan() ?? default;
                        context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(span, "must accept exactly one parameter", attr.Syntax?.GetSource());
                    }

                    continue;
                }

                candidateAttr = attr;
            }
        }

        if (candidateAttr is null)
            return context.DiscoveredIntrinsics.IntrinsicTypeAttribute;

        // Find candidate Str type applying [IntrinsicType("Str")]
        var strCandidates = FindTypesApplyingIntrinsic(KnownIntrinsics.Str, candidateAttr);

        if (strCandidates.Count > 1)
        {
            var first = strCandidates[0];
            var second = strCandidates[1];
            context.Diagnostics.ReportDuplicateIntrinsicType(
                KnownIntrinsics.Str,
                GetSyntax(second.Symbol)?.GetSpan() ?? default,
                GetSyntax(first.Symbol)?.GetSpan() ?? default,
                GetSyntax(second.Symbol)?.GetSource(),
                GetSyntax(first.Symbol)?.GetSource());

            return null;
        }

        if (strCandidates.Count == 0)
        {
            // If IntrinsicType was marked with 'intrinsic' modifier, its parameter cannot be verified
            if (candidateAttr.Flags.HasFlag(AttributeFlags.Intrinsic))
            {
                var span = candidateAttr.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                    span,
                    "primitive 'Str' type marked with [IntrinsicType(\"Str\")] was not found",
                    candidateAttr.Syntax?.GetSource());
            }

            return null;
        }

        var candidateStr = strCandidates[0];
        var candidateStrHandle = ResolutionContext.FindHandleInScope(candidateStr.Symbol);

        // Retroactively verify candidateAttr's parameter type is Str& (Reference<Str>)
        if (candidateAttr.Parameters.Count == 1)
        {
            var paramSymbol = context.GetParameterSymbol(candidateAttr.Parameters[0]);
            var paramTypeSyntax = paramSymbol?.Syntax?.Declarator.Type;

            if (!IsReferenceToType(paramTypeSyntax, candidateAttr.EnclosingScope, candidateStrHandle))
            {
                var span = candidateAttr.Syntax?.Parameters?.Parameters[0].GetSpan() ?? candidateAttr.Syntax?.GetSpan() ?? default;
                context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                    span,
                    "parameter type must be 'Str&' matching the primitive 'Str' type marked with [IntrinsicType(\"Str\")]",
                    candidateAttr.Syntax?.GetSource());

                return null;
            }
        }

        ValidateStrIntrinsicAttribute(context.DiscoveredOperators.OperatorFunctionAttribute, KnownIntrinsics.OperatorFunctionAttribute, candidateStrHandle);
        ValidateStrIntrinsicAttribute(context.DiscoveredOperators.IntrinsicFunctionAttribute, KnownIntrinsics.IntrinsicFunctionAttribute, candidateStrHandle);
        ValidateStrIntrinsicAttribute(context.DiscoveredOperators.IntrinsicPropertyAttribute, KnownIntrinsics.IntrinsicPropertyAttribute, candidateStrHandle);
        ValidateStrIntrinsicAttribute(context.DiscoveredOperators.IntrinsicMacroAttribute, KnownIntrinsics.IntrinsicMacroAttribute, candidateStrHandle);
        ValidateStrIntrinsicAttribute(context.DiscoveredIntrinsics.IntrinsicConstTypeAttribute, KnownIntrinsics.IntrinsicConstTypeAttribute, candidateStrHandle);
        ValidateStrIntrinsicAttribute(context.DiscoveredOperators.IntrinsicConstFuncAttribute, KnownIntrinsics.IntrinsicConstFuncAttribute, candidateStrHandle);
        ValidateStrIntrinsicAttribute(context.DiscoveredOperators.IntrinsicConstPropertyAttribute, KnownIntrinsics.IntrinsicConstPropertyAttribute, candidateStrHandle);
        ValidateStrIntrinsicAttribute(context.DiscoveredOperators.MustUseAttribute, KnownIntrinsics.MustUseAttribute, candidateStrHandle);

        context.DiscoveredIntrinsics.IntrinsicTypeAttribute = candidateAttr;
        return candidateAttr;
    }

    /// <summary>
    /// Verifies that <paramref name="attr"/> declares a single parameter, reporting a diagnostic if marked intrinsic or non-empty with a mismatched arity.
    /// </summary>
    private bool HasSingleAttributeParameter(AttributeSymbol attr, string attributeName, bool isMarkedIntrinsic)
    {
        int paramCount = attr.Syntax?.Parameters?.Parameters.Count ?? 0;
        if (paramCount == 1)
            return true;

        if (isMarkedIntrinsic || paramCount > 0)
        {
            var span = attr.Syntax?.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                span,
                "must accept exactly one parameter",
                attr.Syntax?.GetSource(),
                attributeName);
        }

        return false;
    }

    /// <summary>
    /// Verifies that an intrinsic attribute's single parameter resolves to <c>Str&amp;</c> matching <paramref name="strHandle"/>.
    /// </summary>
    private void ValidateStrIntrinsicAttribute(AttributeSymbol? attr, string attributeName, SymbolHandle strHandle)
    {
        if (attr is null)
            return;

        if (attr.Parameters.Count != 1)
        {
            var span = attr.Syntax?.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                span,
                "must accept exactly one parameter",
                attr.Syntax?.GetSource(),
                attributeName);
            return;
        }

        var paramSymbol = context.GetParameterSymbol(attr.Parameters[0]);
        var paramTypeSyntax = paramSymbol?.Syntax?.Declarator.Type;
        if (!IsReferenceToType(paramTypeSyntax, attr.EnclosingScope, strHandle))
        {
            var span = attr.Syntax?.Parameters?.Parameters[0].GetSpan() ?? attr.Syntax?.GetSpan() ?? default;
            context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                span,
                "parameter type must be 'Str&' matching the primitive 'Str' type marked with [IntrinsicType(\"Str\")]",
                attr.Syntax?.GetSource(),
                attributeName);
        }
    }

    /// <summary>
    /// Collects all types annotated with <c>[IntrinsicType]</c>, reports unknown or duplicate intrinsics, and validates each intrinsic group in topological dependency order.
    /// </summary>
    private void DiscoverAndValidateIntrinsicTypes(AttributeSymbol? intrinsicAttr)
    {
        if (intrinsicAttr is null)
            return;

        // Collect all type declarations that apply an intrinsic attribute
        var applications = CollectIntrinsicApplications(intrinsicAttr);

        // Track declared intrinsic types in current compilation
        var typesByIntrinsic = new Dictionary<string, List<(SymbolHandle Handle, Symbol Symbol, TextSpan Span, SourceText? Source)>>(StringComparer.Ordinal);

        foreach (var app in applications)
        {
            if (!KnownIntrinsics.AllKnownTypes.Contains(app.IntrinsicLiteral))
            {
                context.Diagnostics.ReportUnknownIntrinsicType(app.ArgumentSpan, app.IntrinsicLiteral, app.Source);
                continue;
            }

            if (!typesByIntrinsic.TryGetValue(app.IntrinsicLiteral, out var list))
            {
                list = [];
                typesByIntrinsic[app.IntrinsicLiteral] = list;
            }

            list.Add((app.Handle, app.Symbol, app.Span, app.Source));
        }

        // Check for duplicates
        foreach (var (name, list) in typesByIntrinsic)
        {
            if (context.DiscoveredIntrinsics.Contains(name))
            {
                context.DiscoveredIntrinsics.TryGetDeclarationInfo(name, out var existingSpan, out var existingSource);

                foreach (var entry in list)
                    context.Diagnostics.ReportDuplicateIntrinsicType(name, entry.Span, existingSpan, entry.Source, existingSource);

                continue;
            }

            if (list.Count > 1)
            {
                var first = list[0];

                for (int i = 1; i < list.Count; i++)
                {
                    var redecl = list[i];
                    context.Diagnostics.ReportDuplicateIntrinsicType(name, redecl.Span, first.Span, redecl.Source, first.Source);
                }
            }
        }

        // Group 0: Layout / Sized / Unsized marker traits, Managed/Unmanaged & Object/Class hierarchy, & Transfer / Move / Copy traits
        ValidateLayoutTraits(typesByIntrinsic);
        ValidateManagedAndHierarchyIntrinsics(typesByIntrinsic);
        ValidateTransferTraits(typesByIntrinsic);

        // Group 1: Zero-instance-field primitives
        foreach (var name in KnownIntrinsics.ZeroInstanceFieldPrimitives)
        {
            if (typesByIntrinsic.TryGetValue(name, out var list) && list.Count == 1 && !context.DiscoveredIntrinsics.Contains(name))
            {
                var entry = list[0];

                if (VerifyZeroFieldPrimitiveContract(entry.Symbol, name))
                    context.DiscoveredIntrinsics.Register(name, entry.Handle, entry.Span, entry.Source);
            }
        }

        // Group 2: Slice and Array (zero instance fields; Slice required before Str)
        ValidateSlice(typesByIntrinsic);
        ValidateArray(typesByIntrinsic);

        // Group 3: Pointer and Reference (requires NUInt)
        ValidatePointerLike(KnownIntrinsics.Pointer, typesByIntrinsic);
        ValidatePointerLike(KnownIntrinsics.MutablePointer, typesByIntrinsic);
        ValidatePointerLike(KnownIntrinsics.Reference, typesByIntrinsic);
        ValidatePointerLike(KnownIntrinsics.MutableReference, typesByIntrinsic);
        ValidatePointerLike(KnownIntrinsics.OutReference, typesByIntrinsic);
        ValidatePointerLike(KnownIntrinsics.ManagedReference, typesByIntrinsic);
        ValidatePointerLike(KnownIntrinsics.MutableManagedReference, typesByIntrinsic);
        ValidatePointerLike(KnownIntrinsics.ManagedOutReference, typesByIntrinsic);

        // Enforce that Object and Class exist whenever any class declaration exists in the compilation.
        ValidateClassHierarchyIntrinsicsExist();

        // Group 4: Str (requires UInt8 and Slice)
        ValidateStr(typesByIntrinsic);

        // Group 5: Function and Method (requires NUInt)
        ValidateFunction(typesByIntrinsic);
        ValidateMethod(typesByIntrinsic);

        // Group 6: Optional and Ranges
        ValidateOptional(typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.Range, 2, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.RangeInclusive, 2, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.RangeFrom, 1, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.RangeFromChecked, 1, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.RangeFromCheckedInclusive, 1, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.RangeTo, 1, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.RangeToInclusive, 1, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.RangeFull, 0, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.SteppingRange, 3, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.SteppingRangeInclusive, 3, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.CheckedSteppingRange, 3, typesByIntrinsic);
        ValidateRangeType(KnownIntrinsics.CheckedSteppingRangeInclusive, 3, typesByIntrinsic);

        if (typesByIntrinsic.TryGetValue(KnownIntrinsics.TypeInfo, out var tiList) &&
            tiList.Count == 1 &&
            !context.DiscoveredIntrinsics.Contains(KnownIntrinsics.TypeInfo))
        {
            var entry = tiList[0];
            context.DiscoveredIntrinsics.Register(KnownIntrinsics.TypeInfo, entry.Handle, entry.Span, entry.Source);
        }

        if (typesByIntrinsic.TryGetValue(KnownIntrinsics.MaybeUninit, out var muList) &&
            muList.Count == 1 &&
            !context.DiscoveredIntrinsics.Contains(KnownIntrinsics.MaybeUninit))
        {
            var entry = muList[0];
            context.DiscoveredIntrinsics.Register(KnownIntrinsics.MaybeUninit, entry.Handle, entry.Span, entry.Source);
        }

        // Group 7: Async traits (Future, AsyncIterator) and ownership marker traits (PureDeref)
        ValidateAsyncTrait(KnownIntrinsics.Future, typesByIntrinsic);
        ValidateAsyncTrait(KnownIntrinsics.AsyncIterator, typesByIntrinsic);
        ValidateMarkerTrait(KnownIntrinsics.PureDeref, typesByIntrinsic);
    }

    private void ValidateMarkerTrait(
        string intrinsicName,
        Dictionary<string, List<(SymbolHandle Handle, Symbol Symbol, TextSpan Span, SourceText? Source)>> typesByIntrinsic)
    {
        if (!typesByIntrinsic.TryGetValue(intrinsicName, out var list) ||
            list.Count != 1 ||
            context.DiscoveredIntrinsics.Contains(intrinsicName))
        {
            return;
        }
        var entry = list[0];
        if (entry.Symbol is not TypeSymbol ts || ts.TypeKind != TypeKind.Trait)
        {
            context.Diagnostics.ReportIntrinsicAbiMismatch(entry.Span, entry.Symbol.Name.Text, intrinsicName, "must be declared as a trait", entry.Source);
            return;
        }
        if (ts.GenericParameters.Count != 0)
        {
            context.Diagnostics.ReportIntrinsicAbiMismatch(entry.Span, entry.Symbol.Name.Text, intrinsicName, "must not declare generic parameters", entry.Source);
            return;
        }
        context.DiscoveredIntrinsics.Register(intrinsicName, entry.Handle, entry.Span, entry.Source);
    }

    private void ValidateAsyncTrait(
        string intrinsicName,
        Dictionary<string, List<(SymbolHandle Handle, Symbol Symbol, TextSpan Span, SourceText? Source)>> typesByIntrinsic)
    {
        if (!typesByIntrinsic.TryGetValue(intrinsicName, out var list) ||
            list.Count != 1 ||
            context.DiscoveredIntrinsics.Contains(intrinsicName))
        {
            return;
        }
        var entry = list[0];
        if (entry.Symbol is not TypeSymbol ts || ts.TypeKind != TypeKind.Trait)
        {
            context.Diagnostics.ReportIntrinsicAbiMismatch(entry.Span, entry.Symbol.Name.Text, intrinsicName, "must be declared as a trait", entry.Source);
            return;
        }
        if (ts.GenericParameters.Count != 1)
        {
            context.Diagnostics.ReportIntrinsicAbiMismatch(entry.Span, entry.Symbol.Name.Text, intrinsicName, "must have exactly 1 generic parameter", entry.Source);
            return;
        }
        context.DiscoveredIntrinsics.Register(intrinsicName, entry.Handle, entry.Span, entry.Source);
    }

    /// <summary>
    /// Discovers types marked with <c>[IntrinsicConstType]</c>, ensures they are declared <c>constonly</c>, and registers them.
    /// </summary>
    private void DiscoverAndValidateIntrinsicConstTypes()
    {
        var constTypeAttr = context.DiscoveredIntrinsics.IntrinsicConstTypeAttribute;
        if (constTypeAttr is null)
            return;

        var applications = CollectIntrinsicApplications(constTypeAttr, KnownIntrinsics.IntrinsicConstTypeAttribute);
        foreach (var app in applications)
        {
            if (!KnownIntrinsics.AllKnownConstTypes.Contains(app.IntrinsicLiteral))
            {
                context.Diagnostics.ReportUnknownIntrinsicType(app.ArgumentSpan, app.IntrinsicLiteral, app.Source);
                continue;
            }

            bool isConstType = app.Symbol switch
            {
                TypeSymbol ts => ts.Flags.HasFlag(TypeFlags.ConstOnly),
                _ => false
            };

            if (!isConstType)
            {
                context.Diagnostics.ReportInvalidIntrinsicAttributeSignature(
                    app.Span,
                    $"type '{app.Symbol.Name.Text}' marked with [{KnownIntrinsics.IntrinsicConstTypeAttribute}] must be declared 'constonly'",
                    app.Source,
                    KnownIntrinsics.IntrinsicConstTypeAttribute);
                continue;
            }

            var handle = app.Handle;
            if (context.DiscoveredIntrinsics.TryGetConst(app.IntrinsicLiteral, out var existingHandle) && existingHandle != handle)
            {
                context.DiscoveredIntrinsics.TryGetConstDeclarationInfo(app.IntrinsicLiteral, out var existingSpan, out var existingSource);
                context.Diagnostics.ReportDuplicateIntrinsicType(app.IntrinsicLiteral, app.Span, existingSpan, app.Source, existingSource);
                continue;
            }

            context.DiscoveredIntrinsics.RegisterConst(app.IntrinsicLiteral, handle, app.Span, app.Source);
        }
    }
}
