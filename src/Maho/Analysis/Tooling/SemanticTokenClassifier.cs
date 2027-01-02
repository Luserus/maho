using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Tooling;

/// <summary>
/// Produces strictly non-overlapping, single-line, source-ordered <see cref="SemanticTokenInfo"/> entries
/// for a <see cref="SemanticModel"/> by combining AST declarations, resolved symbol references,
/// preserved macro invocation sites, literal escape spans, and token/trivia stream fallbacks.
/// </summary>
internal sealed class SemanticTokenClassifier
{
    private static readonly string[] ControlKeywordModifiers = ["control"];

    private readonly SemanticModel model;
    private readonly Compilation compilation;
    private readonly ResolutionContext context;
    private readonly SyntaxTree tree;
    private readonly SourceText sourceText;
    private readonly List<CandidateSpan> candidates = [];
    private readonly HashSet<TextSpan> escapedIdentifierSpans = [];
    private bool inLiteralFunctionSignature;

    private readonly record struct CandidateSpan(
        int Start,
        int Length,
        string TokenType,
        IReadOnlyList<string>? Modifiers,
        int Priority);

    /// <summary>
    /// Initializes a new <see cref="SemanticTokenClassifier"/> for <paramref name="model"/> and indexes escaped <c>@</c> identifiers.
    /// </summary>
    public SemanticTokenClassifier(SemanticModel model)
    {
        this.model = model;
        compilation = model.Compilation;
        context = compilation.Context;
        tree = model.SyntaxTree;
        sourceText = tree.SourceText;

        if (tree.Tokens is { } treeTokens)
        {
            foreach (var token in treeTokens)
            {
                if (token.IsEscapedIdentifier &&
                    ReferenceEquals(token.Source, sourceText) &&
                    token.Span.Start > 0 &&
                    sourceText[token.Span.Start - 1] == '@')
                {
                    escapedIdentifierSpans.Add(token.Span);
                }
            }
        }
    }

    /// <summary>
    /// Runs all classification stages and returns ordered, single-line, non-overlapping semantic tokens.
    /// </summary>
    public IReadOnlyList<SemanticTokenInfo> Classify()
    {
        if (tree.Root.ModuleAttributes.Count > 0)
            ClassifyAttributeLists(tree.Root.ModuleAttributes);
        CollectAstDeclarationsAndKeywords(tree.Root);
        CollectResolvedNodeReferences();
        CollectMacroInvocationSites();
        CollectLiteralTokens();
        CollectTokenStreamAndTriviaFallbacks();

        return BuildOrderedNonOverlappingTokens();
    }

    /// <summary> Records a candidate semantic token span, expanding escaped <c>@</c> prefixes and validating bounds. </summary>
    private void AddCandidate(TextSpan span, string tokenType, IReadOnlyList<string>? modifiers = null, int priority = 100)
    {
        if (span.Length <= 0)
            return;

        if (escapedIdentifierSpans.Contains(span) && span.Start > 0 && sourceText[span.Start - 1] == '@')
            span = new TextSpan(span.Start - 1, span.Length + 1);

        if ((uint)span.Start >= (uint)sourceText.Length || (uint)span.End > (uint)sourceText.Length)
            return;

        candidates.Add(new CandidateSpan(span.Start, span.Length, tokenType, modifiers, priority));
    }

    /// <summary> Adds a candidate span for <paramref name="token"/> if it belongs to the current source text and is concrete. </summary>
    private void AddToken(Token? token, string tokenType, IReadOnlyList<string>? modifiers = null, int priority = 100)
    {
        if (token is null || !ReferenceEquals(token.Source, sourceText) || token.Kind is TokenKind.MissingToken or TokenKind.EndToken or TokenKind.NullToken)
            return;

        AddCandidate(token.Span, tokenType, modifiers, priority);
    }

    /// <summary> Returns whether <paramref name="node"/> originates from this classifier's source text rather than macro expansion. </summary>
    private bool BelongsToCurrentTree(SyntaxNode node)
    {
        var nodeSource = node.GetSource();
        return nodeSource is null || ReferenceEquals(nodeSource, sourceText);
    }

    // --- Stage 1: AST Walk for Declarations, Contextual Keywords, Modifiers, and Structural Tokens ---

    private void ClassifyConditionalCondition(ConditionalCondition condition)
    {
        switch (condition)
        {
            case SymbolConditionalCondition sym:
                AddToken(sym.Name, "variable", ["readonly"], priority: 110);
                break;
            case LiteralConditionalCondition lit:
                AddToken(lit.Literal, "keyword", priority: 110);
                break;
            case NotConditionalCondition notCond:
                AddToken(notCond.OperatorToken, "operator", priority: 110);
                ClassifyConditionalCondition(notCond.Operand);
                break;
            case BinaryConditionalCondition bin:
                ClassifyConditionalCondition(bin.Left);
                AddToken(bin.OperatorToken, "operator", priority: 110);
                ClassifyConditionalCondition(bin.Right);
                break;
            case ParenConditionalCondition paren:
                ClassifyConditionalCondition(paren.Inner);
                break;
        }
    }

    /// <summary> Stage 1: walks the AST to classify declarations, modifiers, contextual keywords, and structural tokens. </summary>
    private void CollectAstDeclarationsAndKeywords(SyntaxNode node)
    {
        if (!BelongsToCurrentTree(node))
            return;

        switch (node)
        {
            case PragmaDirective pragma:
                AddToken(pragma.HashToken, "keyword", priority: 110);
                AddToken(pragma.PragmaKeyword, "keyword", priority: 110);
                AddToken(pragma.Name, "keyword", priority: 110);
                AddToken(pragma.Value, "keyword", priority: 110);
                return;

            case DefineDirective defineDir:
                AddToken(defineDir.HashToken, "keyword", priority: 110);
                AddToken(defineDir.Keyword, "keyword", priority: 110);
                AddToken(defineDir.Name, "variable", ["declaration", "readonly"], priority: 110);
                return;

            case UsingDirective usingDir:
                if (usingDir.GlobalKeyword is { } globalKw)
                    AddToken(globalKw, "keyword", priority: 110);
                AddToken(usingDir.Keyword, "keyword", priority: 110);
                EmitNamedAs(usingDir.Namespace, "namespace", modifiers: null, priority: 105);
                return;

            case ExternUsingDirective extUsing:
                AddToken(extUsing.ExternKeyword, "keyword", priority: 110);
                AddToken(extUsing.AliasKeyword, "keyword", priority: 110);
                EmitNamedAs(extUsing.AliasName, "namespace", modifiers: null, priority: 105);
                return;

            case NamespaceDeclaration nsDecl:
                AddToken(nsDecl.Keyword, "keyword", priority: 110);
                EmitNamedAs(nsDecl.Name, "namespace", ["declaration"], priority: 115);
                CollectChildren(nsDecl.Body);
                return;

            case TypeDeclaration td:
                ClassifyAttributeLists(td.Attributes);
                ClassifyModifierTokens(td.Modifiers);
                AddToken(td.Keyword, "keyword", priority: 110);
                string typeKind = td.Kind switch
                {
                    TypeKind.Struct => "struct",
                    TypeKind.Class => "class",
                    TypeKind.Trait => "interface",
                    TypeKind.Enum => "enum",
                    TypeKind.Union => "type",
                    _ => "type"
                };
                EmitDeclarationNamed(td.Name, typeKind, IsDefaultLibrarySymbol(td) ? ["declaration", "defaultLibrary"] : ["declaration"]);
                if (td.DiscriminantType is not null)
                    CollectAstDeclarationsAndKeywords(td.DiscriminantType);
                if (td.Base is not null)
                    CollectAstDeclarationsAndKeywords(td.Base);
                foreach (var c in td.Constraints)
                    CollectAstDeclarationsAndKeywords(c);
                CollectAstDeclarationsAndKeywords(td.Body);
                return;

            case TypeEnumBody enumBody:
                foreach (var variant in enumBody.Variants)
                    CollectAstDeclarationsAndKeywords(variant);
                foreach (var member in enumBody.Members)
                    CollectAstDeclarationsAndKeywords(member);
                return;

            case TypeUnionBody unionBody:
                foreach (var variant in unionBody.Variants)
                    CollectAstDeclarationsAndKeywords(variant);
                foreach (var member in unionBody.Members)
                    CollectAstDeclarationsAndKeywords(member);
                return;

            case UnionVariantDeclaration unionVar:
                ClassifyAttributeLists(unionVar.Attributes);
                ClassifyModifierTokens(unionVar.Modifiers);
                AddToken(unionVar.Name, "enumMember", ["declaration"], priority: 110);
                CollectAstDeclarationsAndKeywords(unionVar.Type);
                return;

            case EnumUnitVariant unitVar:
                ClassifyAttributeLists(unitVar.Attributes);
                EmitDeclarationNamed(unitVar.Name, "enumMember", ["declaration"]);
                if (unitVar.ExplicitValue is not null)
                    CollectAstDeclarationsAndKeywords(unitVar.ExplicitValue);
                return;

            case EnumTupleVariant tupleVar:
                ClassifyAttributeLists(tupleVar.Attributes);
                EmitDeclarationNamed(tupleVar.Name, "enumMember", ["declaration"]);
                foreach (var p in tupleVar.Parameters)
                    CollectAstDeclarationsAndKeywords(p);
                if (tupleVar.ExplicitValue is not null)
                    CollectAstDeclarationsAndKeywords(tupleVar.ExplicitValue);
                return;

            case EnumStructVariant structVar:
                ClassifyAttributeLists(structVar.Attributes);
                EmitDeclarationNamed(structVar.Name, "enumMember", ["declaration"]);
                foreach (var f in structVar.Fields)
                    CollectAstDeclarationsAndKeywords(f);
                if (structVar.ExplicitValue is not null)
                    CollectAstDeclarationsAndKeywords(structVar.ExplicitValue);
                return;

            case FunctionDeclaration fd:
                ClassifyAttributeLists(fd.Attributes);
                bool prevLiteralSig = inLiteralFunctionSignature;
                inLiteralFunctionSignature = fd.SpecialKind is SpecialFunctionKind.Literal;
                CollectAstDeclarationsAndKeywords(fd.Signature);
                inLiteralFunctionSignature = prevLiteralSig;
                CollectAstDeclarationsAndKeywords(fd.Body);
                return;

            case FunctionSignature sig:
                ClassifyModifierTokens(sig.PreModifiers);
                AddToken(sig.FuncKeyword, "keyword", priority: 110);
                bool isMethod = model.GetSymbol(sig) is FunctionSymbol { IsMethod: true } ||
                                context.FunctionSymbols.Any(m => m.IsMethod && m.Syntax != null && ReferenceEquals(m.Syntax.Signature, sig));
                bool isStaticFn = sig.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Static);
                var fnMods = BuildDeclarationModifiers(isStatic: isStaticFn, isDefaultLib: sig.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Intrinsic));
                EmitDeclarationNamed(sig.Identifier, isMethod ? "method" : "function", fnMods);
                foreach (var p in sig.Parameters)
                    CollectAstDeclarationsAndKeywords(p);
                ClassifyModifierTokens(sig.PostModifiers);
                AddToken(sig.ArrowToken, "operator", priority: 100);
                CollectAstDeclarationsAndKeywords(sig.ReturnType);
                foreach (var c in sig.Constraints)
                    CollectAstDeclarationsAndKeywords(c);
                if (sig.BaseClause is not null)
                    CollectAstDeclarationsAndKeywords(sig.BaseClause);
                return;

            case Parameter param:
                ClassifyAttributeLists(param.Attributes);
                CollectAstDeclarationsAndKeywords(param.Declarator);
                if (param.Initializer is not null)
                    CollectAstDeclarationsAndKeywords(param.Initializer);
                return;

            case ParameterVariableDeclarator pvd:
                ClassifyModifierTokens(pvd.Modifiers);
                if (pvd.IsReceiver)
                {
                    // Receiver 'this' shares a synthetic type and name token at the same span; emit once as keyword.
                    EmitNamedAs(pvd.Identifier, "keyword", modifiers: null, priority: 120);
                }
                else
                {
                    if (inLiteralFunctionSignature &&
                        pvd.Type is SimpleType { Name.MatchingKind: MatchingKeywordKind.Int or MatchingKeywordKind.Float or MatchingKeywordKind.Str or MatchingKeywordKind.Char } litKindType)
                    {
                        AddToken(litKindType.Name, "keyword", priority: 125);
                    }
                    else
                    {
                        CollectAstDeclarationsAndKeywords(pvd.Type);
                    }
                    EmitDeclarationNamed(pvd.Identifier, "parameter", ["declaration"]);
                }
                return;

            case VariableDeclaration vd:
                ClassifyAttributeLists(vd.Attributes);
                ClassifyModifierTokens(vd.Modifiers);
                if (vd.LetKeyword is not null)
                    AddToken(vd.LetKeyword, "keyword", priority: 110);
                if (vd.Declarator.Identifier is TupleName tn && tn.MutKeywords is { } tnMuts)
                {
                    foreach (var mTok in tnMuts)
                    {
                        if (mTok is not null)
                            AddToken(mTok, "modifier", priority: 110);
                    }
                }
                if (vd.Type is not null)
                    CollectAstDeclarationsAndKeywords(vd.Type);
                bool isField = context.FieldSymbols.Any(f => ReferenceEquals(f.Syntax, vd));
                bool isStaticVar = vd.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Static);
                bool isReadonlyVar = vd.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Const or MatchingKeywordKind.Readonly);
                EmitDeclarationNamed(
                    vd.Declarator.Identifier,
                    isField ? "property" : "variable",
                    BuildDeclarationModifiers(isStatic: isStaticVar, isReadonly: isReadonlyVar));
                if (vd.Declarator.Initializer is not null)
                    CollectAstDeclarationsAndKeywords(vd.Declarator.Initializer);
                return;

            case ConstantDeclaration cd:
                ClassifyAttributeLists(cd.Attributes);
                ClassifyModifierTokens(cd.Modifiers);
                AddToken(cd.ConstKeyword, "keyword", priority: 110);
                if (cd.Type is not null)
                    CollectAstDeclarationsAndKeywords(cd.Type);
                EmitDeclarationNamed(cd.Identifier, "variable", ["declaration", "readonly"]);
                if (cd.EqualsToken is not null)
                    AddToken(cd.EqualsToken, "operator", priority: 100);
                if (cd.Value is not null)
                    CollectAstDeclarationsAndKeywords(cd.Value);
                return;

            case MemberPropertyDeclaration prop:
                ClassifyAttributeLists(prop.Attributes);
                ClassifyModifierTokens(prop.Modifiers);
                CollectAstDeclarationsAndKeywords(prop.Type);
                bool isStaticProp = prop.Modifiers.Any(m => m.MatchingKind is MatchingKeywordKind.Static);
                EmitDeclarationNamed(prop.Identifier, "property", BuildDeclarationModifiers(isStatic: isStaticProp));
                CollectAstDeclarationsAndKeywords(prop.Body);
                return;

            case PropertyAccessorDeclaration acc:
                ClassifyAttributeLists(acc.Attributes);
                ClassifyModifierTokens(acc.Modifiers);
                if (acc.Keyword.Kind is not TokenKind.EqualsGreaterThan)
                    AddToken(acc.Keyword, "keyword", priority: 110);
                if (acc.Receiver is not null)
                    CollectAstDeclarationsAndKeywords(acc.Receiver);
                CollectChildren(acc.Body);
                return;

            case AliasDeclaration alias:
                ClassifyAttributeLists(alias.Attributes);
                ClassifyModifierTokens(alias.Modifiers);
                AddToken(alias.Keyword, "keyword", priority: 110);
                EmitDeclarationNamed(alias.Name, "type", ["declaration"]);
                if (alias.Bounds is not null)
                    CollectAstDeclarationsAndKeywords(alias.Bounds);
                foreach (var c in alias.Constraints)
                    CollectAstDeclarationsAndKeywords(c);
                if (alias.EqualsToken is { } eqTok)
                    AddToken(eqTok, "operator", priority: 100);
                if (alias.Target is { } aliasTarget)
                    CollectAstDeclarationsAndKeywords(aliasTarget);
                return;

            case ExtensionDeclaration ext:
                ClassifyAttributeLists(ext.Attributes);
                ClassifyModifierTokens(ext.Modifiers);
                AddToken(ext.Keyword, "keyword", priority: 110);
                if (ext.GenericParameters is { } extGenParams)
                {
                    foreach (var gp in extGenParams)
                        CollectAstDeclarationsAndKeywords(gp);
                }
                CollectAstDeclarationsAndKeywords(ext.TargetType);
                if (ext.Base is not null)
                    CollectAstDeclarationsAndKeywords(ext.Base);
                foreach (var c in ext.Constraints)
                    CollectAstDeclarationsAndKeywords(c);
                CollectAstDeclarationsAndKeywords(ext.Body);
                return;

            case AttributeSignature attrSig:
                ClassifyAttributeLists(attrSig.Attributes);
                ClassifyModifierTokens(attrSig.Modifiers);
                AddToken(attrSig.Keyword, "keyword", priority: 110);
                EmitDeclarationNamed(attrSig.Name, "decorator", ["declaration"]);
                if (attrSig.Parameters is not null)
                    CollectAstDeclarationsAndKeywords(attrSig.Parameters);
                return;

            case AttributeApplication attrApp:
                bool isDeriveAttr = false;
                if (attrApp.IsMacroAttribute)
                {
                    AddToken(attrApp.DollarToken, "macro", priority: 115);
                    ClassifyMacroInvocationName(attrApp.Name);
                    isDeriveAttr = GetTrailingAttributeName(attrApp.Name) == "Derive";
                }
                else
                {
                    EmitNamedAs(attrApp.Name, "decorator", modifiers: null, priority: 105);
                }
                foreach (var arg in attrApp.Arguments)
                {
                    if (isDeriveAttr)
                        ClassifyDeriveAttributeArgument(arg);
                    else
                        CollectAstDeclarationsAndKeywords(arg);
                }
                return;

            case GenericParameterSyntax gp:
                if (gp.VarianceToken is not null)
                    AddToken(gp.VarianceToken, "modifier", priority: 115);
                AddToken(gp.Identifier, "typeParameter", ["declaration"], priority: 115);
                if (gp.ValueKindToken is not null)
                    AddToken(gp.ValueKindToken, "keyword", priority: 125);
                if (gp.ConstantType is not null)
                    CollectAstDeclarationsAndKeywords(gp.ConstantType);
                if (gp.DefaultType is not null)
                    CollectAstDeclarationsAndKeywords(gp.DefaultType);
                return;

            case TopLevelProcMacroDeclaration topProcMacro:
                CollectAstDeclarationsAndKeywords(topProcMacro.ProcMacro);
                return;

            case MemberProcMacroDeclaration memberProcMacro:
                CollectAstDeclarationsAndKeywords(memberProcMacro.ProcMacro);
                return;

            case LocalProcMacroDeclaration localProcMacro:
                CollectAstDeclarationsAndKeywords(localProcMacro.ProcMacro);
                return;

            case ProcMacroDeclaration procMacroDecl:
                ClassifyAttributeLists(procMacroDecl.Attributes);
                ClassifyModifierTokens(procMacroDecl.Modifiers);
                AddToken(procMacroDecl.ProcMacroKeyword, "keyword", priority: 115);
                if (procMacroDecl.KindKeyword is not null)
                    AddToken(procMacroDecl.KindKeyword, "keyword", priority: 115);
                if (procMacroDecl.DollarToken is not null)
                    AddToken(procMacroDecl.DollarToken, "macro", ["declaration"], priority: 118);
                AddToken(procMacroDecl.Name, "macro", ["declaration"], priority: 118);
                if (procMacroDecl.GenericParameters is { } pmGenParams)
                {
                    foreach (var gp in pmGenParams)
                        CollectAstDeclarationsAndKeywords(gp);
                }
                foreach (var p in procMacroDecl.Parameters)
                    CollectAstDeclarationsAndKeywords(p);
                AddToken(procMacroDecl.ArrowToken, "operator", priority: 100);
                CollectAstDeclarationsAndKeywords(procMacroDecl.ReturnType);
                CollectAstDeclarationsAndKeywords(procMacroDecl.Body);
                return;

            case MacroDeclaration macroDecl:
                ClassifyAttributeLists(macroDecl.Attributes);
                ClassifyModifierTokens(macroDecl.Modifiers);
                AddToken(macroDecl.MacroKeyword, "keyword", priority: 115);
                AddToken(macroDecl.DollarToken, "macro", ["declaration"], priority: 118);
                AddToken(macroDecl.Name, "macro", ["declaration"], priority: 118);
                foreach (var arm in macroDecl.Arms)
                    CollectAstDeclarationsAndKeywords(arm);
                return;

            case MacroArmSyntax arm:
                if (arm.Pattern is not null)
                    CollectChildren(arm.Pattern);
                AddToken(arm.ArrowToken, "operator", priority: 105);
                ClassifyMacroTemplateParameters(arm);
                return;

            case MacroPatternParameter mpp:
                AddToken(mpp.DollarToken, "parameter", ["declaration"], priority: 115);
                if (mpp.LiteralExpression is not null)
                    CollectAstDeclarationsAndKeywords(mpp.LiteralExpression);
                else
                    AddToken(mpp.Name, "parameter", ["declaration"], priority: 115);
                if (mpp.Kind != MacroParameterKind.Literal && mpp.ColonToken is not null)
                {
                    // Classify explicit fragment kind keyword ('expr', 'type', 'stmt', 'ident', 'token', 'tokens').
                    Token? kindTok = FindTokenImmediatelyAfter(mpp.ColonToken);
                    AddToken(kindTok, "keyword", priority: 115);
                }
                return;

            case LiteralMacroDeclaration litMacro:
                ClassifyAttributeLists(litMacro.Attributes);
                ClassifyModifierTokens(litMacro.Modifiers);
                AddToken(litMacro.LiteralKeyword, "keyword", priority: 115);
                AddToken(litMacro.Suffix, "macro", ["declaration"], priority: 118);
                AddToken(litMacro.KindToken, "keyword", priority: 115);
                AddToken(litMacro.ParameterIdentifier, "parameter", ["declaration"], priority: 115);
                CollectAstDeclarationsAndKeywords(litMacro.Body);
                return;

            case MacroInvocationExpression macroInv:
                AddToken(macroInv.DollarToken, "macro", priority: 118);
                ClassifyMacroInvocationName(macroInv.Name);
                return;

            case TopLevelBlockDeclaration topBlock:
                ClassifyModifierTokens(topBlock.Modifiers);
                foreach (var m in topBlock.Members)
                    CollectAstDeclarationsAndKeywords(m);
                return;

            case MemberBlockDeclaration memBlock:
                ClassifyModifierTokens(memBlock.Modifiers);
                foreach (var m in memBlock.Members)
                    CollectAstDeclarationsAndKeywords(m);
                return;

            case ConstExpression constExpr:
                AddToken(constExpr.ConstKeyword, "keyword", priority: 110);
                CollectAstDeclarationsAndKeywords(constExpr.Body);
                return;

            case BlockExpression blockExpr:
                ClassifyModifierTokens(blockExpr.Modifiers);
                foreach (var l in blockExpr.Locals)
                    CollectAstDeclarationsAndKeywords(l);
                if (blockExpr.FinalExpression is not null)
                    CollectAstDeclarationsAndKeywords(blockExpr.FinalExpression);
                return;

            case ScopeResolutionExpression scopeExpr:
                AddToken(scopeExpr.Qualifier, scopeExpr.Qualifier.MatchingKind is MatchingKeywordKind.Global ? "keyword" : ResolveQualifierTokenType(scopeExpr.Qualifier), priority: 95);
                AddToken(scopeExpr.ColonColonToken, "operator", priority: 95);
                CollectAstDeclarationsAndKeywords(scopeExpr.Member);
                return;

            case ScopeQualifiedType sqt:
                AddToken(sqt.Qualifier, sqt.Qualifier.MatchingKind is MatchingKeywordKind.Global ? "keyword" : ResolveQualifierTokenType(sqt.Qualifier), priority: 95);
                AddToken(sqt.ColonColonToken, "operator", priority: 95);
                CollectAstDeclarationsAndKeywords(sqt.MemberType);
                return;

            case ConstLiteralType clt:
                AddToken(clt.ConstKeyword, "modifier", priority: 125);
                AddToken(clt.LiteralKeyword, "keyword", priority: 125);
                return;

            case SimpleType st:
                if (st.Name.MatchingKind is MatchingKeywordKind.This)
                    AddToken(st.Name, "keyword", priority: 110);
                return;

            case SelfType selfType:
                AddToken(selfType.Keyword, "keyword", priority: 110);
                return;

            case FunctionTypeSyntax fts:
                AddToken(fts.FuncKeyword, "keyword", priority: 110);
                foreach (var pt in fts.ParameterTypes)
                    CollectAstDeclarationsAndKeywords(pt);
                AddToken(fts.ArrowToken, "operator", priority: 100);
                CollectAstDeclarationsAndKeywords(fts.ReturnType);
                return;

            case PrefixModifiedType pmt:
                CollectChildren(pmt.Modifier);
                CollectAstDeclarationsAndKeywords(pmt.Type);
                return;

            case DynTypeModifier dynMod:
                AddToken(dynMod.DynKeyword, "modifier", priority: 110);
                return;

            case SomeTypeModifier someMod:
                AddToken(someMod.SomeKeyword, "modifier", priority: 110);
                return;

            case UntaggedTypeModifier untaggedMod:
                AddToken(untaggedMod.UntaggedKeyword, "modifier", priority: 110);
                return;

            case ReferenceTypeModifier refMod:
                AddToken(refMod.MutToken, "modifier", priority: 110);
                AddLifetimeToken(refMod.Lifetime, priority: 110);
                return;

            case SafeAliasTypeModifier safeMod:
                AddToken(safeMod.MutToken, "modifier", priority: 110);
                AddLifetimeToken(safeMod.Lifetime, priority: 110);
                return;

            case ManagedReferenceTypeModifier managedRefMod:
                AddToken(managedRefMod.RefToken, "keyword", priority: 110);
                AddToken(managedRefMod.MutToken, "modifier", priority: 110);
                return;

            case LifetimeTypeSyntax lts:
                AddLifetimeToken(lts.Lifetime, priority: 105);
                return;

            case LifetimeConstraint lc:
                AddLifetimeToken(lc.Lifetime, priority: 105);
                return;

            case PointerTypeModifier ptrMod:
                AddToken(ptrMod.MutToken, "modifier", priority: 110);
                return;

            case BaseTypeItemSyntax baseItem:
                AddToken(baseItem.VisibilityModifier, "modifier", priority: 110);
                CollectAstDeclarationsAndKeywords(baseItem.Type);
                return;

            case TypeConstraintClause tcc:
                AddToken(tcc.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (tcc.GenericParameter is not null)
                    AddToken(tcc.GenericParameter.Name, "typeParameter", priority: 105);
                foreach (var c in tcc.Constraints)
                    CollectAstDeclarationsAndKeywords(c);
                return;

            case ConformanceQualifiedType conf:
                CollectAstDeclarationsAndKeywords(conf.TargetType);
                AddToken(conf.AsKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(conf.TraitType);
                return;

            case AsExpression asExpr:
                CollectAstDeclarationsAndKeywords(asExpr.Expression);
                if (asExpr.AsKeyword.Kind == TokenKind.Dot)
                    AddToken(asExpr.AsKeyword, "operator", priority: 100);
                else
                    AddToken(asExpr.AsKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(asExpr.Type);
                return;

            case IsExpression isExpr:
                CollectAstDeclarationsAndKeywords(isExpr.Expression);
                AddToken(isExpr.IsKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(isExpr.Type);
                if (isExpr.PatternBinding is { } bindTok)
                    AddToken(bindTok, "variable", priority: 100);
                return;

            case FromEndExpression fromEnd:
                AddToken(fromEnd.CaretToken, "operator", priority: 100);
                CollectAstDeclarationsAndKeywords(fromEnd.Operand);
                return;

            case RangeExpression range:
                if (range.Start is not null) CollectAstDeclarationsAndKeywords(range.Start);
                AddToken(range.DotDotToken, "operator", priority: 100);
                if (range.End is not null) CollectAstDeclarationsAndKeywords(range.End);
                if (range.StepDotDotToken is not null) AddToken(range.StepDotDotToken, "operator", priority: 100);
                if (range.Step is not null) CollectAstDeclarationsAndKeywords(range.Step);
                if (range.CheckedEndToken is not null) AddToken(range.CheckedEndToken, "operator", priority: 100);
                return;

            case UnaryExpression unary:
                AddToken(unary.OperatorToken, "operator", priority: 100);
                if (unary.MutToken is not null)
                    AddToken(unary.MutToken, "modifier", priority: 115);
                CollectAstDeclarationsAndKeywords(unary.Operand);
                return;

            case TypeAsExpression typeAs:
                CollectAstDeclarationsAndKeywords(typeAs.TargetType);
                AddToken(typeAs.AsKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(typeAs.TraitType);
                return;

            case TypeExpression typeExpr:
                CollectAstDeclarationsAndKeywords(typeExpr.Type);
                return;

            case ObjectInitializerExpression objInit:
                AddToken(objInit.Keyword, "keyword", priority: 110);
                if (objInit.AllocationArguments is { } allocArgs)
                    foreach (var aa in allocArgs) CollectAstDeclarationsAndKeywords(aa);
                CollectAstDeclarationsAndKeywords(objInit.Type);
                foreach (var expr in objInit.Initializer.Expressions)
                {
                    if (expr is AssignmentExpression { LhsExpression: IdentifierNameExpression fieldId } assign)
                    {
                        AddToken(fieldId.Identifier, "property", priority: 110);
                        AddToken(assign.EqualsOperator, "operator", priority: 100);
                        CollectAstDeclarationsAndKeywords(assign.RhsExpression);
                    }
                    else
                    {
                        CollectAstDeclarationsAndKeywords(expr);
                    }
                }
                return;

            case ObjectCreationExpression objCreate:
                if (objCreate is ConstructorCallExpression ctorAwait)
                {
                    if (ctorAwait.NewAwaitKeyword is not null)
                        AddToken(ctorAwait.NewAwaitKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                    if (ctorAwait.CtorAwaitKeyword is not null)
                        AddToken(ctorAwait.CtorAwaitKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                }
                AddToken(objCreate.Keyword, "keyword", priority: 110);
                CollectChildren(objCreate);
                return;

            case NameofExpression nameofExpr:
                AddToken(nameofExpr.Keyword, "keyword", priority: 110);
                CollectAstDeclarationsAndKeywords(nameofExpr.Argument);
                return;

            case DefaultExpression defExpr:
                AddToken(defExpr.DefaultKeyword, "keyword", priority: 110);
                if (defExpr.ExplicitType is not null)
                    CollectAstDeclarationsAndKeywords(defExpr.ExplicitType);
                return;

            case SelfExpression selfExpr:
                AddToken(selfExpr.Keyword, "keyword", priority: 110);
                return;

            case IfExpression ifExpr:
                if (ifExpr.ConstKeyword is { } constIfKw)
                    AddToken(constIfKw, "keyword", ControlKeywordModifiers, priority: 110);
                AddToken(ifExpr.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (ifExpr.Declaration is not null)
                    CollectAstDeclarationsAndKeywords(ifExpr.Declaration);
                CollectAstDeclarationsAndKeywords(ifExpr.Condition);
                CollectAstDeclarationsAndKeywords(ifExpr.ThenExpression);
                if (ifExpr.ElseExpression is not null)
                    CollectAstDeclarationsAndKeywords(ifExpr.ElseExpression);
                return;

            case ElseExpression elseExpr:
                AddToken(elseExpr.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(elseExpr.Expression);
                return;

            case WhileExpression whileExpr:
                AddToken(whileExpr.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (whileExpr.Declaration is not null)
                    CollectAstDeclarationsAndKeywords(whileExpr.Declaration);
                CollectAstDeclarationsAndKeywords(whileExpr.Condition);
                CollectAstDeclarationsAndKeywords(whileExpr.Body);
                return;

            case ForExpression forExpr:
                if (forExpr.ConstKeyword is { } constForKw)
                    AddToken(constForKw, "keyword", ControlKeywordModifiers, priority: 110);
                AddToken(forExpr.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (forExpr.AwaitKeyword is { } awaitForKw)
                    AddToken(awaitForKw, "keyword", ControlKeywordModifiers, priority: 110);
                if (forExpr.Declaration is not null)
                    CollectAstDeclarationsAndKeywords(forExpr.Declaration);
                if (forExpr.VariableExpression is not null)
                    CollectAstDeclarationsAndKeywords(forExpr.VariableExpression);
                AddToken(forExpr.InKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(forExpr.Collection);
                CollectAstDeclarationsAndKeywords(forExpr.Body);
                return;

            case AwaitExpression awaitExpr:
                AddToken(awaitExpr.AwaitKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(awaitExpr.Operand);
                return;

            case CollectionConstructorModifier colWith:
                AddToken(colWith.WithKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                foreach (var arg in colWith.Arguments)
                    CollectAstDeclarationsAndKeywords(arg);
                return;

            case MatchExpression matchExpr:
                AddToken(matchExpr.MatchKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(matchExpr.Expression);
                foreach (var arm in matchExpr.Arms)
                    CollectAstDeclarationsAndKeywords(arm);
                return;

            case MatchArm matchArm:
                CollectAstDeclarationsAndKeywords(matchArm.Pattern);
                AddToken(matchArm.ArrowToken, "operator", priority: 100);
                CollectAstDeclarationsAndKeywords(matchArm.Expression);
                return;

            case TryExpression tryExpr:
                AddToken(tryExpr.TryKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(tryExpr.TryBlock);
                foreach (var c in tryExpr.CatchClauses)
                    CollectAstDeclarationsAndKeywords(c);
                if (tryExpr.FinallyClause is not null)
                    CollectAstDeclarationsAndKeywords(tryExpr.FinallyClause);
                return;

            case CatchClause catchClause:
                AddToken(catchClause.CatchKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (catchClause.Type is not null)
                    CollectAstDeclarationsAndKeywords(catchClause.Type);
                if (catchClause.VariableIdentifier is not null)
                    AddToken(catchClause.VariableIdentifier, "variable", ["declaration"], priority: 115);
                CollectAstDeclarationsAndKeywords(catchClause.Block);
                return;

            case FinallyClause finallyClause:
                AddToken(finallyClause.FinallyKeyword, "keyword", ControlKeywordModifiers, priority: 110);
                CollectAstDeclarationsAndKeywords(finallyClause.Block);
                return;

            case ReturnStatement retStmt:
                if (retStmt.Keyword.Kind is TokenKind.EqualsGreaterThan)
                    AddToken(retStmt.Keyword, "operator", priority: 100);
                else
                    AddToken(retStmt.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (retStmt.Expression is not null)
                    CollectAstDeclarationsAndKeywords(retStmt.Expression);
                return;

            case ThrowStatement throwStmt:
                AddToken(throwStmt.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (throwStmt.Expression is not null)
                    CollectAstDeclarationsAndKeywords(throwStmt.Expression);
                return;

            case LocalYieldStatement yieldStmt:
                AddToken(yieldStmt.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                if (yieldStmt.Expression is not null)
                    CollectAstDeclarationsAndKeywords(yieldStmt.Expression);
                return;

            case TopLevelGotoStatement topGoto:
                AddToken(topGoto.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                AddToken(topGoto.Identifier, "label", priority: 110);
                return;

            case LocalGotoStatement localGoto:
                AddToken(localGoto.Keyword, "keyword", ControlKeywordModifiers, priority: 110);
                AddToken(localGoto.Identifier, "label", priority: 110);
                return;

            case TopLevelLabelStatement topLabel:
                AddToken(topLabel.Identifier, "label", ["declaration"], priority: 115);
                return;

            case LocalLabelStatement localLabel:
                AddToken(localLabel.Identifier, "label", ["declaration"], priority: 115);
                return;

            case LocalConditionalDirectiveStatement condStmt:
                foreach (var br in condStmt.Branches)
                {
                    AddToken(br.HashToken, "keyword", priority: 110);
                    AddToken(br.Keyword, "keyword", priority: 110);
                    if (br.Condition is not null)
                        ClassifyConditionalCondition(br.Condition);
                    foreach (var inner in br.Statements)
                        CollectAstDeclarationsAndKeywords(inner);
                }
                AddToken(condStmt.EndHashToken, "keyword", priority: 110);
                AddToken(condStmt.EndIfKeyword, "keyword", priority: 110);
                return;

            case LambdaExpression lambda:
                foreach (var p in lambda.Parameters)
                {
                    if (p.Type is not null)
                        CollectAstDeclarationsAndKeywords(p.Type);
                    EmitDeclarationNamed(p.Identifier, "parameter", ["declaration"]);
                }
                AddToken(lambda.ArrowToken, "operator", priority: 100);
                if (lambda.ReturnType is not null)
                    CollectAstDeclarationsAndKeywords(lambda.ReturnType);
                AddToken(lambda.EqualsGreaterThanToken, "operator", priority: 100);
                CollectAstDeclarationsAndKeywords(lambda.Body);
                return;

            case NamedArgumentExpression namedArg:
                AddToken(namedArg.Name, "parameter", priority: 108);
                CollectAstDeclarationsAndKeywords(namedArg.Value);
                return;

            case IdentifierNameExpression idExpr when idExpr.Identifier.MatchingKind is MatchingKeywordKind.This or MatchingKeywordKind.True or MatchingKeywordKind.False:
                AddToken(idExpr.Identifier, "keyword", priority: 110);
                return;

            case LiteralExpression litExpr when litExpr.Literal.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False:
                AddToken(litExpr.Literal, "keyword", priority: 115);
                return;

            case VariablePattern varPat:
                if (!model.NodeSymbols.ContainsKey(varPat))
                    EmitDeclarationNamed(varPat.Name, "variable", ["declaration"], priority: 105);
                return;

            case FieldPatternSyntax fieldPat:
                EmitNamedAs(fieldPat.FieldName, "property", modifiers: null, priority: 105);
                CollectAstDeclarationsAndKeywords(fieldPat.Pattern);
                return;

            default:
                CollectChildren(node);
                return;
        }
    }

    /// <summary> Recursively classifies all child syntax nodes of <paramref name="node"/>. </summary>
    private void CollectChildren(SyntaxNode node)
    {
        foreach (var (_, child) in SyntaxSpan.GetChildren(node))
            CollectAstDeclarationsAndKeywords(child);
    }

    /// <summary> Classifies all attribute application lists attached to a declaration. </summary>
    private void ClassifyAttributeLists(IReadOnlyList<AttributeListSyntax> lists)
    {
        foreach (var list in lists)
        {
            if (list.TargetToken is { } target)
                AddToken(target, "keyword", priority: 112);
            CollectAstDeclarationsAndKeywords(list);
        }
    }

    /// <summary> Emits <c>modifier</c> semantic tokens for a list of declaration modifier tokens. </summary>
    private void ClassifyModifierTokens(IReadOnlyList<Token> modifiers)
    {
        foreach (var mod in modifiers)
            AddToken(mod, "modifier", priority: 110);
    }

    // --- Stage 2: Resolved Symbol Bindings Mapped Strictly to Leaf Tokens ---

    /// <summary> Stage 2: emits semantic tokens for resolved symbol bindings mapped to their leaf syntax tokens. </summary>
    private void CollectResolvedNodeReferences()
    {
        foreach (var (node, handle) in model.NodeSymbols)
        {
            if (!BelongsToCurrentTree(node))
                continue;

            var symbol = context.GetSymbol(handle);
            var (tokenType, modifiers) = ClassifySymbol(handle, symbol);

            switch (node)
            {
                case IdentifierNameExpression idExpr:
                    if (idExpr.Identifier.MatchingKind is MatchingKeywordKind.This ||
                        IsContextualPropertyKeyword(idExpr, handle, symbol))
                        AddToken(idExpr.Identifier, "keyword", priority: 120);
                    else
                        AddToken(idExpr.Identifier, tokenType, modifiers, priority: 120);
                    break;

                case GenericNameExpression genExpr:
                    AddToken(genExpr.Identifier, tokenType, modifiers, priority: 120);
                    break;

                case MemberAccessExpression access:
                    AddToken(access.Identifier, tokenType, modifiers, priority: 120);
                    break;

                case ScopeResolutionExpression scopeExpr:
                    if (scopeExpr.Qualifier.MatchingKind is MatchingKeywordKind.Global)
                        AddToken(scopeExpr.Qualifier, "keyword", priority: 115);
                    else
                        AddToken(scopeExpr.Qualifier, ResolveQualifierTokenType(scopeExpr.Qualifier), priority: 115);
                    AddToken(scopeExpr.ColonColonToken, "operator", priority: 100);
                    EmitNamedExpressionLeaf(scopeExpr.Member, tokenType, modifiers, priority: 122);
                    break;

                case ScopeQualifiedType sqt:
                    if (sqt.Qualifier.MatchingKind is MatchingKeywordKind.Global)
                        AddToken(sqt.Qualifier, "keyword", priority: 115);
                    else
                        AddToken(sqt.Qualifier, ResolveQualifierTokenType(sqt.Qualifier), priority: 115);
                    AddToken(sqt.ColonColonToken, "operator", priority: 100);
                    break;

                case QualifiedType qt:
                    // Intermediate segments that aren't separately bound are likely namespaces or enclosing types.
                    if (qt.Left is SimpleType leftSimple && !model.NodeSymbols.ContainsKey(leftSimple))
                        AddToken(leftSimple.Name, ResolveQualifierTokenType(leftSimple.Name), priority: 108);
                    break;

                case SimpleType st:
                    if (st.Name.MatchingKind is not MatchingKeywordKind.Let and not MatchingKeywordKind.This
                        and not MatchingKeywordKind.Int and not MatchingKeywordKind.Float and not MatchingKeywordKind.Str)
                        AddToken(st.Name, tokenType, modifiers, priority: 120);
                    break;

                case GenericType gt:
                    AddToken(gt.Name, tokenType, modifiers, priority: 120);
                    break;

                case NamedExpressionGenericArgument namedGenArg:
                    AddToken(namedGenArg.Expression.Identifier, tokenType, modifiers, priority: 120);
                    break;

                case CallExpression call:
                    // Bind only the callee leaf identifier if the callee itself wasn't given a tighter binding.
                    EmitCalleeToken(call.Callee, tokenType, modifiers);
                    break;

                case ConstructorCallExpression:
                case ObjectInitializerExpression:
                case BinaryExpression:
                case UnaryExpression:
                case FromEndExpression:
                case RangeExpression:
                case AssignmentExpression:
                case IndexExpression:
                case GenericIndexExpression:
                case PackIndexExpression:
                case AsExpression:
                case ForExpression:
                case VariableDeclaration:
                case GenericParameterSyntax:
                case Parameter:
                    // Do not emit compound spans (their leaf tokens are handled individually).
                    break;

                case AttributeApplication attrApp:
                    if (attrApp.IsMacroAttribute)
                    {
                        AddToken(attrApp.DollarToken, "macro", priority: 120);
                        EmitNamedAs(attrApp.Name, "macro", modifiers: null, priority: 120);
                    }
                    else
                    {
                        EmitNamedAs(attrApp.Name, "decorator", modifiers, priority: 120);
                    }
                    break;

                case EnumVariantPattern variantPat:
                    if (variantPat.TypeQualifier is null && variantPat.Name is QualifiedName qn && qn.Parts.Count > 1)
                    {
                        for (int i = 0; i < qn.Parts.Count - 1; i++)
                            EmitNamedAs(qn.Parts[i], "enum", modifiers: null, priority: 118);
                        EmitNamedAs(qn.Parts[^1], tokenType, modifiers, priority: 122);
                    }
                    else
                    {
                        EmitNamedLeaf(variantPat.Name, tokenType, modifiers, priority: 122);
                    }
                    break;

                case VariablePattern varPat:
                    EmitNamedLeaf(varPat.Name, "variable", ["declaration"], priority: 120);
                    break;

                case SimpleName sn:
                    AddToken(sn.Name, tokenType, modifiers, priority: 120);
                    break;

                case LiteralExpression litExpr when litExpr.HasSuffix && model.LiteralInfos.ContainsKey(litExpr):
                    if (ReferenceEquals(litExpr.Literal.Source, sourceText))
                    {
                        int suffixLen = litExpr.Literal.GetSuffixSpan().Length;
                        if (suffixLen > 0 && suffixLen <= litExpr.Literal.Span.Length)
                            AddCandidate(new TextSpan(litExpr.Literal.Span.End - suffixLen, suffixLen), tokenType, modifiers, priority: 125);
                    }
                    break;

                case Token tok:
                    AddToken(tok, tokenType, modifiers, priority: 120);
                    break;

                default:
                    if (node is NamedExpression named)
                        EmitNamedExpressionLeaf(named, tokenType, modifiers, priority: 120);
                    break;
            }
        }
    }

    /// <summary>
    /// Returns whether <paramref name="idExpr"/> refers to the contextual <c>value</c> setter parameter
    /// or the contextual <c>field</c> backing field inside a property accessor.
    /// </summary>
    private bool IsContextualPropertyKeyword(IdentifierNameExpression idExpr, SymbolHandle handle, Symbol? symbol)
    {
        if (idExpr.Identifier.IsEscapedIdentifier)
            return false;

        return idExpr.Identifier.MatchingKind switch
        {
            MatchingKeywordKind.Value when symbol is ParameterSymbol ps &&
                ps.ContainingSymbol is { } parentH &&
                context.GetSymbol(parentH) is PropertySymbol prop &&
                prop.SetterValueParameter == handle => true,

            MatchingKeywordKind.Field when symbol is FieldSymbol fs &&
                fs.Parent is { } parentH &&
                context.GetSymbol(parentH) is PropertySymbol prop &&
                prop.BackingField == handle => true,

            _ => false
        };
    }

    /// <summary> Emits a token for the leaf callee identifier when the callee expression lacks its own tighter symbol binding. </summary>
    private void EmitCalleeToken(Expression callee, string tokenType, IReadOnlyList<string>? modifiers)
    {
        switch (callee)
        {
            case IdentifierNameExpression id when !model.NodeSymbols.ContainsKey(id):
                AddToken(id.Identifier, tokenType, modifiers, priority: 118);
                break;
            case GenericNameExpression gen when !model.NodeSymbols.ContainsKey(gen):
                AddToken(gen.Identifier, tokenType, modifiers, priority: 118);
                break;
            case MemberAccessExpression ma:
                AddToken(ma.Identifier, tokenType, modifiers, priority: 120);
                break;
            case ScopeResolutionExpression sr:
                EmitNamedExpressionLeaf(sr.Member, tokenType, modifiers, priority: 120);
                break;
        }
    }

    /// <summary> Emits the identifier token of a simple or generic <see cref="NamedExpression"/>. </summary>
    private void EmitNamedExpressionLeaf(NamedExpression expr, string tokenType, IReadOnlyList<string>? modifiers, int priority)
    {
        if (expr is IdentifierNameExpression id)
            AddToken(id.Identifier, tokenType, modifiers, priority);
        else if (expr is GenericNameExpression gen)
            AddToken(gen.Identifier, tokenType, modifiers, priority);
    }

    /// <summary> Emits declaration semantic tokens for a <see cref="NamedSyntax"/>, classifying qualifying segments separately. </summary>
    private void EmitDeclarationNamed(NamedSyntax name, string tokenType, IReadOnlyList<string>? modifiers, int priority = 122)
    {
        switch (name)
        {
            case SimpleName sn:
                AddToken(sn.Name, tokenType, modifiers, priority);
                break;
            case GenericName gn:
                AddToken(gn.Name, tokenType, modifiers, priority);
                foreach (var gp in gn.GenericParameters)
                    CollectAstDeclarationsAndKeywords(gp);
                break;
            case TupleName tn:
                foreach (var part in tn.Elements)
                    EmitDeclarationNamed(part, tokenType, modifiers, priority);
                break;
            case ScopeQualifiedName sqn:
                AddToken(sqn.Qualifier, sqn.Qualifier.MatchingKind is MatchingKeywordKind.Global ? "keyword" : "namespace", priority: 115);
                EmitDeclarationNamed(sqn.MemberName, tokenType, modifiers, priority);
                break;
            case QualifiedName qn when qn.Parts.Count > 0:
                for (int i = 0; i < qn.Parts.Count - 1; i++)
                    EmitNamedAs(qn.Parts[i], "type", modifiers: null, priority: 110);
                EmitDeclarationNamed(qn.Parts[^1], tokenType, modifiers, priority);
                break;
        }
    }

    /// <summary> Emits all identifier segments of a <see cref="NamedSyntax"/> using the specified token type and modifiers. </summary>
    private void EmitNamedAs(NamedSyntax name, string tokenType, IReadOnlyList<string>? modifiers, int priority)
    {
        switch (name)
        {
            case SimpleName sn:
                AddToken(sn.Name, tokenType, modifiers, priority);
                break;
            case GenericName gn:
                AddToken(gn.Name, tokenType, modifiers, priority);
                foreach (var gp in gn.GenericParameters)
                    CollectAstDeclarationsAndKeywords(gp);
                break;
            case QualifiedName qn:
                foreach (var part in qn.Parts)
                    EmitNamedAs(part, tokenType, modifiers, priority);
                break;
            case ScopeQualifiedName sqn:
                AddToken(sqn.Qualifier, sqn.Qualifier.MatchingKind is MatchingKeywordKind.Global ? "keyword" : "namespace", priority: 115);
                EmitNamedAs(sqn.MemberName, tokenType, modifiers, priority);
                break;
        }
    }

    /// <summary> Emits only the rightmost leaf identifier token of a <see cref="NamedSyntax"/>. </summary>
    private void EmitNamedLeaf(NamedSyntax name, string tokenType, IReadOnlyList<string>? modifiers, int priority)
    {
        switch (name)
        {
            case SimpleName sn:
                AddToken(sn.Name, tokenType, modifiers, priority);
                break;
            case GenericName gn:
                AddToken(gn.Name, tokenType, modifiers, priority);
                break;
            case QualifiedName qn when qn.Parts.Count > 0:
                EmitNamedLeaf(qn.Parts[^1], tokenType, modifiers, priority);
                break;
            case ScopeQualifiedName sqn:
                EmitNamedLeaf(sqn.MemberName, tokenType, modifiers, priority);
                break;
        }
    }

    /// <summary> Determines whether a qualifier token represents a namespace/module or a known type. </summary>
    private string ResolveQualifierTokenType(Token qualifier)
    {
        var name = qualifier.Value;
        if (context.GlobalNamespace.Next.ContainsKey(new SymbolPart(qualifier)) ||
            context.ExternAliasesByName.ContainsKey(name))
        {
            return "namespace";
        }

        var sym = context.TypeSymbols.FirstOrDefault(t => t.Name.Text == name);
        if (sym is not null)
            return ClassifyTypeKind(sym.TypeKind);

        return "namespace";
    }

    /// <summary> Maps a <see cref="SymbolHandle"/> and resolved <see cref="Symbol"/> to an LSP semantic token type and modifiers. </summary>
    private (string TokenType, IReadOnlyList<string>? Modifiers) ClassifySymbol(SymbolHandle handle, Symbol? symbol)
    {
        string tokenType = handle.Kind switch
        {
            SymbolKind.Function => symbol is FunctionSymbol { IsMethod: true } ? "method" : "function",
            SymbolKind.Type => symbol switch
            {
                TypeSymbol t => ClassifyTypeKind(t.TypeKind),
                _ => "type"
            },
            SymbolKind.GenericParameter => "typeParameter",
            SymbolKind.Namespace or SymbolKind.Module => "namespace",
            SymbolKind.Alias => "type",
            SymbolKind.Extension => "type",
            SymbolKind.GlobalVariable or SymbolKind.Variable => "variable",
            SymbolKind.Constant => "variable",
            SymbolKind.Parameter => "parameter",
            SymbolKind.Field or SymbolKind.Property => "property",
            SymbolKind.EnumVariant => "enumMember",
            SymbolKind.Macro or SymbolKind.ProcMacro => "macro",
            SymbolKind.Attribute => "decorator",
            SymbolKind.Label => "label",
            _ => "variable"
        };

        List<string>? mods = null;
        if (handle.Kind == SymbolKind.Constant ||
            (symbol is FieldSymbol roField && roField.Flags.HasFlag(VariableFlags.Readonly)) ||
            (symbol is LocalVariableSymbol lvs && lvs.Flags.HasFlag(VariableFlags.Const)) ||
            (symbol is GlobalVariableSymbol gvs && gvs.Flags.HasFlag(VariableFlags.Const)))
        {
            mods ??= [];
            mods.Add("readonly");
        }

        bool isStatic = symbol switch
        {
            FunctionSymbol f => f.Flags.HasFlag(FunctionFlags.Static),
            FieldSymbol fld => fld.Flags.HasFlag(VariableFlags.Static),
            PropertySymbol p => p.Flags.HasFlag(FunctionFlags.Static),
            GlobalVariableSymbol g => g.Flags.HasFlag(VariableFlags.Static),
            _ => false
        };
        if (isStatic)
        {
            mods ??= [];
            mods.Add("static");
        }

        if (IsDefaultLibrary(symbol))
        {
            mods ??= [];
            mods.Add("defaultLibrary");
        }

        return (tokenType, mods);
    }

    /// <summary> Maps a semantic <see cref="TypeKind"/> to its semantic token type name. </summary>
    private static string ClassifyTypeKind(TypeKind kind) => kind switch
    {
        TypeKind.Struct => "struct",
        TypeKind.Class => "class",
        TypeKind.Trait => "interface",
        TypeKind.Enum => "enum",
        _ => "type"
    };

    /// <summary> Checks whether a type declaration carries the <c>IntrinsicType</c> attribute. </summary>
    private bool IsDefaultLibrarySymbol(TypeDeclaration td) =>
        td.Attributes.Any(list => list.Attributes.Any(a => a.Name.ToString() == "IntrinsicType"));

    /// <summary> Returns whether <paramref name="symbol"/> is an intrinsic or resides in the <c>Std</c> namespace. </summary>
    private bool IsDefaultLibrary(Symbol? symbol) => symbol switch
    {
        TypeSymbol t => t.Flags.HasFlag(TypeFlags.Intrinsic) || IsInStdNamespace(t.ContainingNamespace),
        FunctionSymbol f => f.Flags.HasFlag(FunctionFlags.Intrinsic) || IsInStdNamespace(f.ContainingNamespace),
        _ => false
    };

    /// <summary> Checks whether <paramref name="ns"/> or any of its ancestor namespaces is named <c>Std</c>. </summary>
    private bool IsInStdNamespace(NamespaceTrieNode? ns)
    {
        var cur = ns;
        while (cur is not null && cur != context.GlobalNamespace)
        {
            if (cur.Name.Text == "Std")
                return true;
            cur = cur.Parent;
        }
        return false;
    }

    /// <summary> Builds the semantic token modifier list for a declaration, always including <c>declaration</c>. </summary>
    private static List<string> BuildDeclarationModifiers(bool isStatic = false, bool isReadonly = false, bool isDefaultLib = false)
    {
        var mods = new List<string>(3) { "declaration" };
        if (isReadonly)
            mods.Add("readonly");
        if (isStatic)
            mods.Add("static");
        if (isDefaultLib)
            mods.Add("defaultLibrary");
        return mods;
    }

    // --- Stage 3: Macro Invocation Sites ---

    /// <summary> Stage 3: emits high-priority <c>macro</c> tokens for preserved macro invocation sites. </summary>
    private void CollectMacroInvocationSites()
    {
        foreach (var site in model.MacroInvocations)
            AddCandidate(site.Span, "macro", priority: 125);
    }

    // --- Stage 4: Resolved Literal Spans ---

    /// <summary> Stage 4: emits string and escape-sequence tokens for resolved quoted literals. </summary>
    private void CollectLiteralTokens()
    {
        foreach (var (lit, info) in model.LiteralInfos)
        {
            if (!ReferenceEquals(lit.Literal.Source, sourceText))
                continue;

            var tokSpan = lit.Literal.Span;
            if (tokSpan.Length == 0 || tokSpan.End > sourceText.Length)
                continue;

            int suffixLen = lit.HasSuffix && (model.NodeSymbols.ContainsKey(lit) || HasSuffixMacroSite(tokSpan))
                ? lit.Literal.GetSuffixSpan().Length
                : 0;
            int litEnd = Math.Max(tokSpan.Start, tokSpan.End - suffixLen);
            EmitQuotedLiteralWithEscapes(tokSpan.Start, litEnd, info, priority: 120);
        }
    }

    /// <summary> Checks whether any literal-suffix macro invocation falls within <paramref name="literalSpan"/>. </summary>
    private bool HasSuffixMacroSite(TextSpan literalSpan) =>
        model.MacroInvocations.Any(m => m.IsLiteralSuffix && m.Span.Start >= literalSpan.Start && m.Span.End <= literalSpan.End);

    /// <summary> Splits a quoted literal span into <c>string</c> segments interleaved with <c>escapeSequence</c> spans. </summary>
    private void EmitQuotedLiteralWithEscapes(int start, int litEnd, ResolvedLiteralInfo info, int priority)
    {
        int cursor = start;

        foreach (var esc in info.EscapeSpans)
        {
            if (esc.Start < cursor || esc.End > litEnd)
                continue;

            if (esc.Start > cursor)
                AddCandidate(new TextSpan(cursor, esc.Start - cursor), "string", priority: priority);

            AddCandidate(esc, "escapeSequence", priority: priority + 1);
            cursor = esc.End;
        }

        if (litEnd > cursor)
            AddCandidate(new TextSpan(cursor, litEnd - cursor), "string", priority: priority);
    }

    // --- Stage 5: Token & Trivia Stream Fallbacks (Comments, Numbers, Operators, Macro Templates, Error Recovery) ---

    /// <summary>
    /// Stage 5: scans the raw token and trivia streams for comments, numeric/quoted literals, operators,
    /// macro invocations, lifetimes, and fallback keywords.
    /// </summary>
    private void CollectTokenStreamAndTriviaFallbacks()
    {
        if (tree.Tokens is not { } treeTokens)
            return;

        for (int i = 0; i < treeTokens.Count; i++)
        {
            var token = treeTokens[i];
            if (!ReferenceEquals(token.Source, sourceText))
                continue;

            EmitCommentTrivia(token.GetLeadingTriviaSpan());
            EmitCommentTrivia(token.GetTrailingTriviaSpan());

            if (token.Kind is TokenKind.EndToken or TokenKind.MissingToken or TokenKind.NullToken or TokenKind.BadToken)
                continue;

            switch (token.Kind)
            {
                case TokenKind.Integer or TokenKind.Float:
                    AddCandidate(token.Span, "number", priority: 90);
                    break;

                case TokenKind.SuffixedInteger or TokenKind.SuffixedFloat:
                    {
                        var suffixSpan = token.GetSuffixSpan();
                        int suffixLen = suffixSpan.Length;
                        int numLen = Math.Max(0, token.Span.Length - suffixLen);
                        if (numLen > 0)
                            AddCandidate(new TextSpan(token.Span.Start, numLen), "number", priority: 90);
                        if (suffixLen > 0)
                            AddCandidate(new TextSpan(token.Span.End - suffixLen, suffixLen), "macro", priority: 85);
                        break;
                    }

                case TokenKind.String or TokenKind.Char:
                    {
                        var info = LiteralEscapeParser.Parse(token);
                        EmitQuotedLiteralWithEscapes(token.Span.Start, token.Span.End, info, priority: 90);
                        break;
                    }

                case TokenKind.SuffixedString or TokenKind.SuffixedChar:
                    {
                        var suffixSpan = token.GetSuffixSpan();
                        int suffixLen = suffixSpan.Length;
                        int litEnd = Math.Max(token.Span.Start, token.Span.End - suffixLen);
                        var info = LiteralEscapeParser.Parse(token);
                        EmitQuotedLiteralWithEscapes(token.Span.Start, litEnd, info, priority: 90);
                        if (suffixLen > 0)
                            AddCandidate(new TextSpan(token.Span.End - suffixLen, suffixLen), "macro", priority: 85);
                        break;
                    }

                case TokenKind.Dollar when i + 1 < treeTokens.Count && treeTokens[i + 1].Kind is TokenKind.Identifier:
                    {
                        var next = treeTokens[i + 1];
                        if (ReferenceEquals(next.Source, sourceText) && IsAdjacentMacroIdentifier(token, next))
                        {
                            AddCandidate(TextSpan.FromBounds(token.Span.Start, next.Span.End), "macro", priority: 88);
                        }
                        break;
                    }

                case TokenKind.Identifier when token.IsEscapedIdentifier:
                    AddCandidate(token.Span, "variable", priority: 40);
                    break;

                case TokenKind.Lifetime:
                    AddLifetimeToken(token, priority: 90);
                    break;

                case TokenKind.Identifier when token.MatchingKind is not MatchingKeywordKind.None:
                    {
                        var (kwType, kwMods) = ClassifyFallbackKeyword(token.MatchingKind);
                        if (kwType is not null)
                            AddCandidate(token.Span, kwType, kwMods, priority: 40);
                        break;
                    }

                default:
                    if (IsOperatorTokenKind(token.Kind))
                        AddCandidate(token.Span, "operator", priority: 50);
                    break;
            }
        }
    }

    /// <summary> Emits <c>comment</c> semantic tokens (with <c>documentation</c> modifier for doc comments) from trivia. </summary>
    private void EmitCommentTrivia(ReadOnlySpan<SyntaxTrivia> trivia)
    {
        if (trivia.IsEmpty)
            return;

        foreach (var tr in trivia)
        {
            if (tr.Kind is not SyntaxTriviaKind.SingleLineComment and not SyntaxTriviaKind.MultiLineComment)
                continue;

            if ((uint)tr.Span.Start >= (uint)sourceText.Length || (uint)tr.Span.End > (uint)sourceText.Length || tr.Span.Length == 0)
                continue;

            var text = sourceText.AsSpan(tr.Span);
            bool isDoc = (tr.Kind is SyntaxTriviaKind.SingleLineComment && text.StartsWith("///"u8)) ||
                         (tr.Kind is SyntaxTriviaKind.MultiLineComment && text.StartsWith("/**"u8));
            AddCandidate(tr.Span, "comment", isDoc ? ["documentation"] : null, priority: 130);
        }
    }

    /// <summary> Checks whether <paramref name="ident"/> immediately follows <paramref name="dollar"/> (allowing an <c>@</c> escape prefix). </summary>
    private static bool IsAdjacentMacroIdentifier(Token dollar, Token ident) =>
        dollar.Span.End == ident.Span.Start ||
        (ident.IsEscapedIdentifier && dollar.Span.End + 1 == ident.Span.Start);

    /// <summary> Highlights <c>$param</c> substitutions inside a macro arm template that match declared pattern parameters. </summary>
    private void ClassifyMacroTemplateParameters(MacroArmSyntax arm)
    {
        if (arm.Pattern is null || arm.Template.Tokens.Count == 0)
            return;

        HashSet<string> paramNames = new(StringComparer.Ordinal);
        foreach (var param in arm.Pattern.Parameters)
        {
            if (param.DollarToken is null)
                continue;

            string name = param.Name.Value;
            paramNames.Add(name);
            if (param.IsVariadic && name.Length > 1 && name[^1] == 's')
                paramNames.Add(name[..^1]);
        }

        if (paramNames.Count == 0)
            return;

        var templateTokens = arm.Template.Tokens;
        for (int i = 0; i < templateTokens.Count - 1; i++)
        {
            var dollar = templateTokens[i];
            var next = templateTokens[i + 1];
            if (dollar.Kind is TokenKind.Dollar &&
                next.Kind is TokenKind.Identifier &&
                ReferenceEquals(dollar.Source, sourceText) &&
                ReferenceEquals(next.Source, sourceText) &&
                IsAdjacentMacroIdentifier(dollar, next) &&
                paramNames.Contains(next.Value))
            {
                AddCandidate(TextSpan.FromBounds(dollar.Span.Start, next.Span.End), "parameter", priority: 105);
            }
        }
    }

    /// <summary> Emits a <c>typeParameter</c> token for a lifetime token, tagging <c>'static</c> with the <c>static</c> modifier. </summary>
    private void AddLifetimeToken(Token? lifetime, int priority = 100)
    {
        if (lifetime is null || lifetime.Kind is not TokenKind.Lifetime)
            return;

        IReadOnlyList<string>? mods = lifetime.Value == "'static" ? ["static"] : null;
        AddToken(lifetime, "typeParameter", mods, priority);
    }

    /// <summary> Finds the token immediately following <paramref name="anchor"/> in the tree's token stream. </summary>
    private Token? FindTokenImmediatelyAfter(Token anchor)
    {
        if (tree.Tokens is not { } treeTokens)
            return null;

        for (int i = 0; i < treeTokens.Count - 1; i++)
        {
            if (treeTokens[i].Span.Start == anchor.Span.Start && ReferenceEquals(treeTokens[i].Source, sourceText))
                return treeTokens[i + 1];
        }

        return null;
    }

    /// <summary> Maps a lexer <see cref="MatchingKeywordKind"/> to a fallback semantic token type and modifier list. </summary>
    private static (string? TokenType, IReadOnlyList<string>? Modifiers) ClassifyFallbackKeyword(MatchingKeywordKind kind) => kind switch
    {
        MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or MatchingKeywordKind.Protected or
        MatchingKeywordKind.Unsealed or MatchingKeywordKind.Closed or MatchingKeywordKind.Auto or MatchingKeywordKind.Virtual or MatchingKeywordKind.Override or MatchingKeywordKind.NonInherit or MatchingKeywordKind.Static or
        MatchingKeywordKind.Partial or MatchingKeywordKind.Unsafe or MatchingKeywordKind.UnsafeOnly or MatchingKeywordKind.Mut or MatchingKeywordKind.Dyn or MatchingKeywordKind.Some or
        MatchingKeywordKind.Untagged or MatchingKeywordKind.Managed or MatchingKeywordKind.Extern or MatchingKeywordKind.Intrinsic or MatchingKeywordKind.Global or
        MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly or MatchingKeywordKind.Out or MatchingKeywordKind.Async => ("modifier", null),

        MatchingKeywordKind.If or MatchingKeywordKind.Else or MatchingKeywordKind.While or MatchingKeywordKind.For or
        MatchingKeywordKind.In or MatchingKeywordKind.Is or MatchingKeywordKind.Match or MatchingKeywordKind.Return or MatchingKeywordKind.Yield or
        MatchingKeywordKind.Await or MatchingKeywordKind.Break or MatchingKeywordKind.Goto or MatchingKeywordKind.Throw or MatchingKeywordKind.Try or
        MatchingKeywordKind.Catch or MatchingKeywordKind.Finally or MatchingKeywordKind.Where or MatchingKeywordKind.With or
        MatchingKeywordKind.As => ("keyword", ControlKeywordModifiers),

        MatchingKeywordKind.Using or MatchingKeywordKind.Namespace or MatchingKeywordKind.Attribute or
        MatchingKeywordKind.Struct or MatchingKeywordKind.Class or MatchingKeywordKind.Enum or MatchingKeywordKind.Union or
        MatchingKeywordKind.Trait or MatchingKeywordKind.New or MatchingKeywordKind.Macro or MatchingKeywordKind.ProcMacro or MatchingKeywordKind.Nameof or
        MatchingKeywordKind.Operator or MatchingKeywordKind.Prefix or MatchingKeywordKind.Postfix or MatchingKeywordKind.Literal or
        MatchingKeywordKind.True or MatchingKeywordKind.False or MatchingKeywordKind.Default or
        MatchingKeywordKind.This or MatchingKeywordKind.Func or MatchingKeywordKind.Let or MatchingKeywordKind.Ref or MatchingKeywordKind.Get or
        MatchingKeywordKind.Set or MatchingKeywordKind.Ext or MatchingKeywordKind.Extension or
        MatchingKeywordKind.Derive or MatchingKeywordKind.Int or MatchingKeywordKind.Float or
        MatchingKeywordKind.Str or MatchingKeywordKind.Field or MatchingKeywordKind.Value => ("keyword", null),

        _ => (null, null)
    };

    /// <summary> Returns whether <paramref name="kind"/> is an operator or punctuation token classified as <c>operator</c>. </summary>
    private static bool IsOperatorTokenKind(TokenKind kind) => kind is
        TokenKind.Plus or TokenKind.Minus or TokenKind.Asterisk or TokenKind.ForwardSlash or TokenKind.Percentage or
        TokenKind.Ampersand or TokenKind.VerticalBar or TokenKind.Caret or TokenKind.Tilde or TokenKind.ExclamationMark or
        TokenKind.Equals or TokenKind.LessThanSign or TokenKind.GreaterThanSign or TokenKind.QuestionMark or
        TokenKind.Colon or TokenKind.ColonColon or TokenKind.DotDot or TokenKind.DotDotEquals or TokenKind.DotDotDot or
        TokenKind.EqualsEquals or TokenKind.ExclamationEquals or TokenKind.EqualsGreaterThan or
        TokenKind.LessThanLessThanSigns or TokenKind.GreaterThanGreaterThanSigns or TokenKind.LessThanLessThanLessThanSigns or
        TokenKind.LessThanEquals or TokenKind.GreaterThanEquals or
        TokenKind.AmpersandAmpersand or TokenKind.VerticalBarVerticalBar or
        TokenKind.PlusEquals or TokenKind.MinusEquals or TokenKind.AsteriskEquals or
        TokenKind.ForwardSlashEquals or TokenKind.PercentageEquals
        or TokenKind.AmpersandEquals or TokenKind.VerticalBarEquals or TokenKind.CaretEquals
        or TokenKind.LessThanLessThanEquals or TokenKind.GreaterThanGreaterThanEquals
        or TokenKind.MinusGreaterThan;

    // --- Stage 6: Split Multiline Spans & Deduplicate Overlaps ---

    private static readonly Comparer<CandidateSpan> ByStartComparer =
        Comparer<CandidateSpan>.Create((a, b) => a.Start.CompareTo(b.Start));

    /// <summary> Stage 6: resolves overlapping candidate spans by priority/specificity and emits single-line tokens. </summary>
    private List<SemanticTokenInfo> BuildOrderedNonOverlappingTokens()
    {
        if (candidates.Count == 0)
            return [];

        // Higher priority wins; ties break toward narrower span so inner/specific tokens win.
        var prioritized = candidates
            .OrderByDescending(c => c.Priority)
            .ThenBy(c => c.Length)
            .ThenBy(c => c.Start)
            .ToList();

        var accepted = new List<CandidateSpan>(prioritized.Count);
        foreach (var candidate in prioritized)
        {
            int end = candidate.Start + candidate.Length;
            int idx = accepted.BinarySearch(candidate, ByStartComparer);
            if (idx >= 0)
                continue;

            int insertIdx = ~idx;
            if (insertIdx > 0)
            {
                var prev = accepted[insertIdx - 1];
                if (prev.Start + prev.Length > candidate.Start)
                    continue;
            }
            if (insertIdx < accepted.Count && accepted[insertIdx].Start < end)
                continue;

            accepted.Insert(insertIdx, candidate);
        }

        var result = new List<SemanticTokenInfo>(accepted.Count);
        foreach (var item in accepted)
            EmitSplitLines(item, result);

        return result;
    }

    /// <summary> Emits one <see cref="SemanticTokenInfo"/> per non-empty source line spanned by <paramref name="item"/>. </summary>
    private void EmitSplitLines(CandidateSpan item, List<SemanticTokenInfo> output)
    {
        int start = item.Start;
        int end = item.Start + item.Length;
        int startLine = sourceText.GetLineIndex(start);
        int endLine = sourceText.GetLineIndex(Math.Max(start, end - 1));

        if (startLine == endLine)
        {
            int col = start - sourceText.Lines[startLine].Start + 1;
            output.Add(new SemanticTokenInfo(startLine + 1, col, item.Length, item.TokenType, item.Modifiers));
            return;
        }

        for (int lineIdx = startLine; lineIdx <= endLine; lineIdx++)
        {
            var line = sourceText.Lines[lineIdx];
            int segStart = Math.Max(start, line.Start);
            int lineContentEnd = line.Start + line.Length;
            int segEnd = Math.Min(end, lineContentEnd);
            if (segEnd <= segStart)
                continue;

            int col = segStart - line.Start + 1;
            output.Add(new SemanticTokenInfo(lineIdx + 1, col, segEnd - segStart, item.TokenType, item.Modifiers));
        }
    }

    /// <summary> Classifies the name of a macro invocation, distinguishing leading namespace qualifiers from the macro leaf. </summary>
    private void ClassifyMacroInvocationName(NamedSyntax name)
    {
        switch (name)
        {
            case SimpleName s:
                AddToken(s.Name, "macro", priority: 118);
                break;
            case ScopeQualifiedName sqn:
                AddToken(sqn.Qualifier, sqn.Qualifier.MatchingKind is MatchingKeywordKind.Global ? "keyword" : "namespace", priority: 115);
                ClassifyMacroInvocationName(sqn.MemberName);
                break;
            case QualifiedName qn:
                for (int i = 0; i < qn.Parts.Count - 1; i++)
                    ClassifyNamespacePartTokens(qn.Parts[i]);
                if (qn.Parts.Count > 0)
                    ClassifyMacroInvocationName(qn.Parts[^1]);
                break;
            default:
                foreach (var tok in SyntaxTokenCollector.CollectTokens(name))
                    AddToken(tok, "macro", priority: 118);
                break;
        }
    }

    /// <summary> Emits <c>namespace</c> semantic tokens for a qualified macro path prefix part. </summary>
    private void ClassifyNamespacePartTokens(NamedSyntax part)
    {
        switch (part)
        {
            case SimpleName s:
                AddToken(s.Name, "namespace", priority: 112);
                break;
            default:
                foreach (var tok in SyntaxTokenCollector.CollectTokens(part))
                    AddToken(tok, "namespace", priority: 112);
                break;
        }
    }

    /// <summary> Extracts the trailing unqualified name from an attribute application name. </summary>
    private static string? GetTrailingAttributeName(NamedSyntax name) => name switch
    {
        SimpleName s => s.Name.Value,
        GenericName g => g.Name.Value,
        ScopeQualifiedName sq => GetTrailingAttributeName(sq.MemberName),
        QualifiedName q when q.Parts.Count > 0 => GetTrailingAttributeName(q.Parts[^1]),
        _ => null
    };

    /// <summary> Classifies an argument inside <c>[$Derive(...)]</c> so derive trait names render as <c>macro</c> tokens. </summary>
    private void ClassifyDeriveAttributeArgument(Expression arg)
    {
        switch (arg)
        {
            case IdentifierNameExpression idExpr:
                AddToken(idExpr.Identifier, "macro", priority: 118);
                break;
            case ScopeResolutionExpression srExpr:
                AddToken(srExpr.Qualifier, srExpr.Qualifier.MatchingKind is MatchingKeywordKind.Global ? "keyword" : "namespace", priority: 112);
                AddToken(srExpr.ColonColonToken, "operator", priority: 100);
                ClassifyDeriveAttributeArgument(srExpr.Member);
                break;
            default:
                CollectAstDeclarationsAndKeywords(arg);
                break;
        }
    }
}
