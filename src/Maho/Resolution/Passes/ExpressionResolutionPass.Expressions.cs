using System;
using System.Collections.Generic;
using System.Linq;
using Maho.Resolution.Inference;
using Maho.Resolution.Passes;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution;

internal sealed partial class ExpressionResolutionPass
{
    /// <summary>
    /// Recursively resolves the semantic type of an AST expression node within a lexical scope.
    /// Dispatches each expression syntax node to its specialized resolver, caches the resolved type
    /// in the resolution context, and returns the computed <see cref="TypeRef"/>.
    /// </summary>
    /// <param name="expr">The AST expression node to resolve.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved semantic type of the expression.</returns>
    private TypeRef ResolveExpression(Expression? expr, Scope scope, SymbolHandle containingFunction)
    {
        if (expr is null)
            return TypeRef.Unresolved;

        TypeRef result = TypeRef.Unresolved;

        switch (expr)
        {
            case LiteralExpression lit:
                result = ResolveLiteral(lit, scope, containingFunction);
                break;

            case NamedExpression named:
                result = ResolveNamed(named, scope, containingFunction);
                break;

            case ScopeResolutionExpression scopeExpr:
                result = ResolveScopeResolution(scopeExpr, scope, containingFunction);
                break;

            case ParenthesizedExpression paren:
                if (expectedExpressionTypes.TryGetValue(paren, out var parenExpected))
                    expectedExpressionTypes[paren.Expression] = parenExpected;
                result = ResolveExpression(paren.Expression, scope, containingFunction);
                break;

            case TupleExpression tuple:
                TupleSemanticType? expectedTuple = null;
                if (expectedExpressionTypes.TryGetValue(tuple, out var tupleExpected) &&
                    TypeRef.UnwrapDyn(tupleExpected).SpecialType is TupleSemanticType ets &&
                    ets.Elements.Count == tuple.Arguments.Count)
                {
                    expectedTuple = ets;
                }
                var elements = new List<TupleElement>(tuple.Arguments.Count);
                for (int i = 0; i < tuple.Arguments.Count; i++)
                {
                    if (expectedTuple is not null)
                        expectedExpressionTypes[tuple.Arguments[i]] = expectedTuple.Elements[i].Type;
                    var argType = ResolveExpression(tuple.Arguments[i], scope, containingFunction);
                    elements.Add(new TupleElement(argType, null));
                }
                if (tuple.Arguments.Count > 0 && context.DiscoveredIntrinsics.IntrinsicTypeAttribute is not null && !context.DiscoveredIntrinsics.Contains(KnownIntrinsics.Tuple))
                {
                    context.Diagnostics.ReportMissingIntrinsicForSyntax(tuple.GetSpan() ?? default, "tuple expression", KnownIntrinsics.Tuple, tuple.GetSource());
                }
                SymbolHandle? tupleIntrinsicHandle = null;
                if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tH))
                    tupleIntrinsicHandle = tH;
                result = TypeRef.Tuple(elements, tupleIntrinsicHandle);
                break;

            case BinaryExpression binary:
                result = ResolveBinary(binary, scope, containingFunction);
                break;

            case UnaryExpression unary:
                result = ResolveUnary(unary, scope, containingFunction);
                break;

            case OutLetExpression outLet:
                result = ResolveOutLet(outLet, scope, containingFunction);
                break;

            case NamedArgumentExpression namedArg:
                if (expectedExpressionTypes.TryGetValue(namedArg, out var expNamedArg))
                    expectedExpressionTypes[namedArg.Value] = expNamedArg;
                result = ResolveExpression(namedArg.Value, scope, containingFunction);
                break;

            case FromEndExpression fromEnd:
                result = ResolveFromEnd(fromEnd, scope, containingFunction);
                break;

            case RangeExpression range:
                result = ResolveRange(range, scope, containingFunction);
                break;

            case AssignmentExpression assignment:
                result = ResolveAssignment(assignment, scope, containingFunction);
                break;

            case CallExpression call:
                result = ResolveCall(call, scope, containingFunction);
                break;

            case MemberAccessExpression access:
                result = ResolveMemberAccess(access, scope, containingFunction);
                break;

            case IndexExpression index:
                result = ResolveIndex(index, scope, containingFunction);
                break;

            case GenericIndexExpression genIndex:
                result = ResolveGenericIndex(genIndex, scope, containingFunction);
                break;

            case PackIndexExpression packIndex:
                result = ResolvePackIndex(packIndex, scope, containingFunction);
                break;

            case IfExpression conditional:
                result = ResolveIf(conditional, scope, containingFunction);
                break;

            case WhileExpression loop:
                result = ResolveWhile(loop, scope, containingFunction);
                break;

            case ForExpression forExpr:
                result = ResolveFor(forExpr, scope, containingFunction);
                break;

            case AwaitExpression awaitExpr:
                result = ResolveAwait(awaitExpr, scope, containingFunction);
                break;

            case ExtensionQualifiedExpression extQual:
                context.Diagnostics.ReportDanglingExtensionQualification(
                    extQual.LessThan.Span,
                    extQual.GetSource());
                ResolveExpression(extQual.Target, scope, containingFunction);
                result = TypeRef.Error;
                break;

            case TryExpression tryExpr:
                result = ResolveTry(tryExpr, scope, containingFunction);
                break;

            case ConstExpression constExpr:
                constValueDepth++;
                try { result = ResolveExpression(constExpr.Body, scope, containingFunction); }
                finally { constValueDepth--; }
                break;

            case BlockExpression block:
                result = ResolveBlock(block, scope, containingFunction);
                break;

            case MatchExpression match:
                result = ResolveMatch(match, scope, containingFunction);
                break;

            case ConstructorCallExpression constructorCall:
                result = ResolveConstructorCall(constructorCall, scope, containingFunction);
                break;

            case ObjectInitializerExpression objInit:
                result = ResolveObjectInitializer(objInit, scope, containingFunction);
                break;

            case DefaultExpression defaultExpr:
                result = ResolveDefaultExpression(defaultExpr, scope);
                break;

            case SelfExpression selfExpr:
                result = ResolveSelfExpression(selfExpr, scope, containingFunction);
                break;

            case TypeAsExpression typeAs:
                result = ResolveTypeAs(typeAs, scope, containingFunction);
                break;

            case TypeExpression typeExpr:
                result = ResolveTypeSyntax(typeExpr.Type, scope);
                break;

            case AsExpression asExpr:
                result = ResolveAs(asExpr, scope, containingFunction);
                break;

            case IsExpression isExpr:
                result = ResolveIs(isExpr, scope, containingFunction);
                break;

            case ArrayCreationExpression arrayCreation:
                result = ResolveArrayCreation(arrayCreation, scope, containingFunction);
                break;

            case CollectionExpression collection:
                result = ResolveCollection(collection, scope, containingFunction);
                break;

            case MultiTermExpression multiTerm:
                var termElements = new List<TupleElement>(multiTerm.Terms.Count);
                foreach (var term in multiTerm.Terms)
                {
                    var tType = ResolveExpression(term, scope, containingFunction);
                    termElements.Add(new TupleElement(tType, null));
                }
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var mtTupleHandle);
                result = TypeRef.Tuple(termElements, mtTupleHandle != default ? mtTupleHandle : null);
                break;

            case VariantCreationExpression variantCreation:
                result = ResolveVariantCreation(variantCreation, scope, containingFunction);
                break;

            case NameofExpression nameofExpr:
                ResolveExpression(nameofExpr.Argument, scope, containingFunction);
                result = hStr is { } hs ? TypeRef.Reference(TypeRef.Resolved(hs), lifetime: LifetimeRef.Static) : TypeRef.Unresolved;
                break;

            case MacroInvocationExpression macroInv:
                result = ResolveIntrinsicMacroExpression(macroInv, scope);
                break;

            case LambdaExpression lambda:
                result = ResolveLambda(lambda, scope, containingFunction);
                break;

            default:
                break;
        }

        context.SetExpressionType(expr, result);
        if (inference.HasActiveState && InferenceContext.ContainsTypeVar(result))
            inference.TrackExpression(expr, -1);
        return result;
    }

    /// <summary>
    /// Validates a variant-creation expression (<c>Enum.Variant { field = value }</c>), rejecting non-variant
    /// and non-struct-variant targets (<c>MH0630</c>) while type-checking initializer fields.
    /// </summary>
    private TypeRef ResolveVariantCreation(VariantCreationExpression variantCreation, Scope scope, SymbolHandle containingFunction)
    {
        var targetType = ResolveExpression(variantCreation.Target, scope, containingFunction);
        bool hasRef = context.ResolvedTree.TryGetReference(variantCreation.Target, out var targetHandle);
        Symbol? targetSym = hasRef ? context.GetSymbol(targetHandle) : null;

        if (targetSym is not EnumVariantSymbol ev || ev.VariantKind != EnumVariantKind.Struct)
        {
            if (targetSym is EnumVariantSymbol nonStructEv && (targetType.IsError || targetType.IsUnresolved))
                targetType = TypeRef.Resolved(nonStructEv.ContainingType);

            if (!targetType.IsError && !targetType.IsUnresolved)
            {
                bool isTypeTarget = targetSym is TypeSymbol;
                bool isNonStructVariant = targetSym is EnumVariantSymbol;
                string display = isNonStructVariant
                    ? targetSym!.Name.Text
                    : targetType.ToDisplayString(context);
                var span = variantCreation.Target.GetSpan() ?? variantCreation.GetSpan() ?? default;
                context.Diagnostics.ReportInvalidVariantCreationTarget(
                    span,
                    display,
                    isTypeTarget,
                    isNonStructVariant,
                    variantCreation.GetSource());
            }

            foreach (var entry in variantCreation.Initializer.Expressions)
            {
                var exprToResolve = entry is AssignmentExpression assign && assign.EqualsOperator.Kind == TokenKind.Equals
                    ? assign.RhsExpression
                    : entry;
                ResolveExpression(exprToResolve, scope, containingFunction);
            }

            return TypeRef.Error;
        }

        if (targetType.IsError || targetType.IsUnresolved)
            targetType = TypeRef.Resolved(ev.ContainingType);

        var variantFields = new List<FieldSymbol>(ev.Fields.Count);
        foreach (var fh in ev.Fields)
        {
            if (context.GetFieldSymbol(fh) is { } fs)
                variantFields.Add(fs);
        }

        Dictionary<SymbolHandle, TypeRef> genericSubs = BuildGenericSubstitutionMap(targetType);
        var initializedFields = new HashSet<SymbolHandle>();
        string variantDisplay = $"{targetType.ToDisplayString(context)}.{ev.Name.Text}";

        foreach (var entry in variantCreation.Initializer.Expressions)
        {
            if (entry is not AssignmentExpression assign || assign.EqualsOperator.Kind != TokenKind.Equals)
            {
                ResolveExpression(entry, scope, containingFunction);
                continue;
            }

            if (assign.LhsExpression is not IdentifierNameExpression fieldIdent)
            {
                ResolveExpression(assign.RhsExpression, scope, containingFunction);
                continue;
            }

            string fieldName = fieldIdent.Identifier.Value;
            FieldSymbol? matchedField = variantFields.FirstOrDefault(f => f.Name.Text == fieldName);
            if (matchedField is null)
            {
                context.Diagnostics.ReportMemberNotFound(
                    fieldIdent.Identifier.Span,
                    fieldName,
                    variantDisplay,
                    labelTypeName: variantDisplay,
                    source: variantCreation.GetSource());
                ResolveExpression(assign.RhsExpression, scope, containingFunction);
                continue;
            }

            var fieldHandle = FindHandle(matchedField);
            context.ResolvedTree.AddReference(fieldIdent, fieldHandle);

            if (!initializedFields.Add(fieldHandle))
            {
                context.Diagnostics.ReportDuplicateInitializerField(
                    fieldIdent.Identifier.Span,
                    variantDisplay,
                    fieldName,
                    variantCreation.GetSource());
            }

            var fieldType = genericSubs.Count > 0 ? matchedField.Type.Substitute(genericSubs) : matchedField.Type;
            if (!fieldType.IsInferred && !fieldType.IsUnresolved && !fieldType.IsError && !fieldType.IsLiteral)
                expectedExpressionTypes[assign.RhsExpression] = fieldType;

            var rhsType = ResolveExpression(assign.RhsExpression, scope, containingFunction);
            context.SetExpressionType(assign.LhsExpression, fieldType);
            context.SetExpressionType(assign, fieldType);

            if (rhsType.IsLiteral && !fieldType.IsError && !fieldType.IsUnresolved)
            {
                var collapsed = CollapseExpression(assign.RhsExpression, fieldType, scope, containingFunction);
                if (collapsed.IsError)
                {
                    context.Diagnostics.ReportAssignmentTypeMismatch(
                        assign.RhsExpression.GetSpan() ?? default,
                        rhsType.ToQualifiedString(context),
                        fieldType.ToQualifiedString(context),
                        rhsLabel: rhsType.ToLabelString(context, scope),
                        lhsLabel: fieldType.ToLabelString(context, scope),
                        source: variantCreation.GetSource());
                }
            }
            else if (!rhsType.IsError && !rhsType.IsUnresolved && !rhsType.IsInferred &&
                     !fieldType.IsError && !fieldType.IsUnresolved && !fieldType.IsInferred &&
                     !IsAssignableOrImplicitCast(fieldType, rhsType, assign.RhsExpression))
            {
                context.Diagnostics.ReportAssignmentTypeMismatch(
                    assign.RhsExpression.GetSpan() ?? default,
                    rhsType.ToQualifiedString(context),
                    fieldType.ToQualifiedString(context),
                    rhsLabel: rhsType.ToLabelString(context, scope),
                    lhsLabel: fieldType.ToLabelString(context, scope),
                    source: variantCreation.GetSource());
            }
            else if (!rhsType.IsError && !rhsType.IsUnresolved && !rhsType.IsInferred &&
                     !fieldType.IsError && !fieldType.IsUnresolved && !fieldType.IsInferred)
            {
                ValidateConformanceConversion(rhsType, fieldType, assign.RhsExpression, scope, containingFunction);
            }
        }

        foreach (var field in variantFields)
        {
            var fh = FindHandle(field);
            if (!initializedFields.Contains(fh))
            {
                context.Diagnostics.ReportDirectInitializerMissingField(
                    variantCreation.Initializer.RightBrace.Span,
                    variantDisplay,
                    field.Name.Text,
                    variantCreation.GetSource());
            }
        }

        return targetType;
    }

    /// <summary>
    /// Resolves the semantic type of a literal expression.
    /// <para>
    /// Maho applies strict literal typing rules:
    /// 1. Canonical booleans (<c>true</c>, <c>false</c>) immediately resolve to canonical <c>bool</c>.
    /// 2. Suffixed literals (e.g. <c>10km</c>, <c>42px</c>) match user-defined literal conversion functions marked with <see cref="FunctionFlags.Literal"/>.
    /// 3. Unsuffixed literals return unconstrained compile-time literal types (<see cref="CompileTimeLiteralType"/>)
    ///    preserving their source token kind until an lvalue context or explicit annotation collapses them.
    /// </para>
    /// </summary>
    /// <param name="lit">The literal expression node.</param>
    /// <returns>The resolved or uncollapsed literal <see cref="TypeRef"/>.</returns>
    private TypeRef ResolveLiteral(LiteralExpression lit, Scope scope, SymbolHandle containingFunction)
    {
        // 1. Canonical booleans cannot be overloaded or uncollapsed
        if (lit.Literal.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False)
            return boolType;

        // 2. Validate escape sequences and Unicode scalar counts uniformly for unsuffixed & suffixed quoted literals
        if (lit.Literal.Kind is TokenKind.String or TokenKind.SuffixedString or TokenKind.Char or TokenKind.SuffixedChar)
        {
            ValidateAndRecordQuotedLiteral(lit);
        }

        // 3. Suffixed literals dispatch to custom literal conversion methods or functions
        if (lit.HasSuffix)
        {
            var suffixSpan = lit.Literal.GetSuffixSpan();
            var litKind = GetCompileTimeLiteralKind(lit.Literal.Kind);
            bool sawMatchingSuffixName = false;

            // Search current project first (all visibilities), then visible referenced modules (public only).
            IEnumerable<(ResolutionContext Module, bool ExternalOnlyPublic)> searchModules =
                [(context, false), .. context.GetGlobalModules()
                    .Where(m => !ReferenceEquals(m, context) && m.ProjectId != context.ProjectId)
                    .Select(m => (m, true))];

            foreach (var (mod, externalPublicOnly) in searchModules)
            {
                // Check for literal methods declared on types or extensions
                foreach (var m in mod.FunctionSymbols)
                {
                    if (!m.IsMethod || !m.Flags.HasFlag(FunctionFlags.Literal))
                        continue;

                    if (externalPublicOnly && !IsExternalLiteralSymbolAccessible(mod, m))
                        continue;

                    bool matches = m.Name.MatchesText(suffixSpan) ||
                                   (m.LiteralSuffix is { } ls && SourceText.Utf8EqualsUtf16(suffixSpan, ls.AsSpan()));

                    if (matches)
                    {
                        sawMatchingSuffixName = true;
                        if (LiteralMethodMatchesKind(context, m.GenericParameters, m.Parameters, litKind))
                        {
                            var mHandle = FindHandle(m);
                            context.ResolvedTree.AddReference(lit, mHandle);
                            return InstantiateLiteralReturnType(lit, mHandle, m.GenericParameters, m.ReturnType, scope, containingFunction);
                        }
                    }
                }

                // Check for file-level literal functions
                foreach (var fn in mod.FunctionSymbols)
                {
                    if (!fn.Flags.HasFlag(FunctionFlags.Literal))
                        continue;

                    if (externalPublicOnly && VisibilityAnalysisPass.GetAccessibility(fn, mod) != Accessibility.Public)
                        continue;

                    bool matches = fn.Name.MatchesText(suffixSpan) ||
                                   (fn.LiteralSuffix is { } ls && SourceText.Utf8EqualsUtf16(suffixSpan, ls.AsSpan()));

                    if (matches)
                    {
                        sawMatchingSuffixName = true;
                        if (LiteralMethodMatchesKind(context, fn.GenericParameters, fn.Parameters, litKind))
                        {
                            var fnHandle = FindHandle(fn);
                            context.ResolvedTree.AddReference(lit, fnHandle);
                            return InstantiateLiteralReturnType(lit, fnHandle, fn.GenericParameters, fn.ReturnType, scope, containingFunction);
                        }
                    }
                }
            }

            context.Diagnostics.ReportUnresolvedLiteralSuffix(
                lit.GetSpan() ?? default,
                suffixSpan.ToString(),
                litKind,
                sawMatchingSuffixName,
                lit.GetSource());
            return TypeRef.Error;
        }

        // 4. Unsuffixed literals yield uncollapsed compile-time literal types
        return TypeRef.Literal(GetCompileTimeLiteralKind(lit.Literal.Kind), lit.Literal.Value);
    }

    /// <summary>Returns whether an external literal method and its enclosing declaration are <see cref="Accessibility.Public"/>.</summary>
    private static bool IsExternalLiteralSymbolAccessible(ResolutionContext mod, FunctionSymbol method)
    {
        if (VisibilityAnalysisPass.GetAccessibility(method, mod) != Accessibility.Public)
            return false;

        if (method.Parent is not { } ph || ph == default)
            return true;

        return mod.GetSymbol(ph) is { } parentSym &&
               VisibilityAnalysisPass.GetAccessibility(parentSym, mod) == Accessibility.Public;
    }

    /// <summary>Maps a literal token kind (suffixed or unsuffixed) to its <see cref="CompileTimeLiteralKind"/>.</summary>
    private static CompileTimeLiteralKind GetCompileTimeLiteralKind(TokenKind kind) => kind switch
    {
        TokenKind.Float or TokenKind.SuffixedFloat => CompileTimeLiteralKind.Float,
        TokenKind.String or TokenKind.SuffixedString => CompileTimeLiteralKind.Str,
        TokenKind.Char or TokenKind.SuffixedChar => CompileTimeLiteralKind.Char,
        _ => CompileTimeLiteralKind.Int
    };

    /// <summary>
    /// Parses escape sequences for a quoted string or character literal, records its parsed metadata in <see cref="ResolutionContext"/>,
    /// and reports invalid escapes or multi-scalar character literal diagnostics.
    /// </summary>
    /// <param name="lit">The quoted literal expression syntax node.</param>
    private void ValidateAndRecordQuotedLiteral(LiteralExpression lit)
    {
        var info = Text.LiteralEscapeParser.Parse(lit.Literal);
        context.SetLiteralInfo(lit, info);

        var source = lit.GetSource();
        foreach (var err in info.Errors)
        {
            if (err.Kind == Text.LiteralEscapeErrorKind.InvalidUnicodeEscape)
                context.Diagnostics.ReportInvalidUnicodeEscape(err.Span, err.Detail, source);
            else
                context.Diagnostics.ReportInvalidEscapeSequence(err.Span, err.Detail, source);
        }

        if (lit.Literal.Kind is TokenKind.Char or TokenKind.SuffixedChar && info.ScalarCount > 1)
        {
            context.Diagnostics.ReportInvalidCharacterLiteralLength(
                lit.Literal.Span,
                info.ScalarCount,
                source);
        }
    }

    /// <summary>
    /// Finds all methods decorated with <see cref="FunctionFlags.Literal"/> on the specified target type
    /// that are capable of converting a compile-time literal into that type.
    /// </summary>
    /// <param name="targetType">The destination type to search.</param>
    /// <param name="kind">The kind of compile-time literal being converted.</param>
    /// <returns>A list of matching literal conversion method symbols.</returns>
    private List<FunctionSymbol> GetMatchingLiteralMethods(TypeRef targetType, CompileTimeLiteralKind kind)
    {
        var key = (targetType, kind);
        if (literalMethodsCache.TryGetValue(key, out var cached))
            return cached;

        var result = new List<FunctionSymbol>();
        TypeRef lookupType = targetType;
        bool requireCompatibleReturn = false;
        if (targetType.Handle is null)
        {
            if (targetType.SpecialType is ReferenceSemanticType rf)
            {
                lookupType = rf.ElementType;
                requireCompatibleReturn = true;
            }
            else if (targetType.SpecialType is AliasSemanticType al)
            {
                lookupType = al.TargetType;
                requireCompatibleReturn = true;
            }
        }

        if (lookupType.Handle is { } rawHandle)
        {
            var handle = context.UnwrapAlias(rawHandle);
            if (context.GetTypeSymbol(handle) is { } typeSym)
            {
                var scope = typeSym.EnclosingScope.GetChildScope(handle) ?? typeSym.EnclosingScope;
                foreach (var sym in scope.Symbols.Values)
                {
                    if (sym is FunctionSymbol method && method.Flags.HasFlag(FunctionFlags.Literal) &&
                        LiteralMethodMatchesKind(context, method.GenericParameters, method.Parameters, kind) &&
                        IsLiteralReturnCompatibleWithTarget(context, method.ReturnType, targetType, requireCompatibleReturn))
                    {
                        result.Add(method);
                    }
                }

                var extCandidates = GetCandidateExtensionsForTarget(handle);
                for (int ei = 0; ei < extCandidates.Count; ei++)
                {
                    var ext = extCandidates[ei];
                    if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                        continue;

                    scratchExtSubs.Clear();
                    bool matched = TryUnifyExtensionTarget(context, ext.TargetTypeRef, lookupType, ext.GenericParameters, scratchExtSubs) ||
                                   (ext.TargetTypeHandle is { } eth && context.UnwrapAlias(eth) == handle);
                    if (!matched)
                        continue;

                    foreach (var sym in ext.Scope.Symbols.Values)
                    {
                        if (sym is FunctionSymbol method && method.Flags.HasFlag(FunctionFlags.Literal) &&
                            LiteralMethodMatchesKind(context, method.GenericParameters, method.Parameters, kind) &&
                            IsLiteralReturnCompatibleWithTarget(context, method.ReturnType, targetType, requireCompatibleReturn))
                        {
                            result.Add(method);
                        }
                    }
                }
            }
        }

        literalMethodsCache[key] = result;
        return result;
    }

    /// <summary>
    /// Finds all <see cref="FunctionFlags.Literal"/> conversion methods on <paramref name="targetType"/> and its matching extensions
    /// whose literal kind and return type match <paramref name="kind"/> and <paramref name="targetType"/>.
    /// </summary>
    /// <param name="context">The active resolution context.</param>
    /// <param name="targetType">The destination type to search.</param>
    /// <param name="kind">The kind of compile-time literal being converted.</param>
    /// <returns>A list of matching literal conversion method symbols.</returns>
    internal static List<FunctionSymbol> GetMatchingLiteralMethods(ResolutionContext context, TypeRef targetType, CompileTimeLiteralKind kind)
    {
        var result = new List<FunctionSymbol>();

        // When targetType is an indirection wrapper (e.g. Str& or &Str), look up literal methods on the
        // underlying type whose explicit return type produces or converts to targetType (e.g. `-> Str&`).
        TypeRef lookupType = targetType;
        bool requireCompatibleReturn = false;
        if (targetType.Handle is null)
        {
            if (targetType.SpecialType is ReferenceSemanticType rf)
            {
                lookupType = rf.ElementType;
                requireCompatibleReturn = true;
            }
            else if (targetType.SpecialType is AliasSemanticType al)
            {
                lookupType = al.TargetType;
                requireCompatibleReturn = true;
            }
        }

        var rawHandle = lookupType.Handle;
        if (rawHandle is null)
            return result;

        var handle = context.UnwrapAlias(rawHandle.Value);
        if (context.GetTypeSymbol(handle) is not { } typeSym)
            return result;

        var scope = typeSym.EnclosingScope.GetChildScope(handle) ?? typeSym.EnclosingScope;
        foreach (var sym in scope.Symbols.Values)
        {
            if (sym is FunctionSymbol method && method.Flags.HasFlag(FunctionFlags.Literal) &&
                LiteralMethodMatchesKind(context, method.GenericParameters, method.Parameters, kind) &&
                IsLiteralReturnCompatibleWithTarget(context, method.ReturnType, targetType, requireCompatibleReturn))
            {
                result.Add(method);
            }
        }

        foreach (var ext in GetAllVisibleExtensions(context))
        {
            if (ext.TargetTypeRef.IsError || ext.TargetTypeRef.IsUnresolved)
                continue;

            var extArgs = new Dictionary<SymbolHandle, TypeRef>();
            bool matched = TryUnifyExtensionTarget(context, ext.TargetTypeRef, lookupType, ext.GenericParameters, extArgs) ||
                           (ext.TargetTypeHandle is { } eth && context.UnwrapAlias(eth) == handle);
            if (!matched)
                continue;

            foreach (var sym in ext.Scope.Symbols.Values)
            {
                if (sym is FunctionSymbol method && method.Flags.HasFlag(FunctionFlags.Literal) &&
                    LiteralMethodMatchesKind(context, method.GenericParameters, method.Parameters, kind) &&
                    IsLiteralReturnCompatibleWithTarget(context, method.ReturnType, targetType, requireCompatibleReturn))
                {
                    result.Add(method);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Checks whether a literal method's <paramref name="returnType"/> is compatible with <paramref name="targetType"/>,
    /// including matching reference-to-alias return conversions when <paramref name="targetType"/> is an indirection wrapper.
    /// </summary>
    /// <param name="context">The active resolution context.</param>
    /// <param name="returnType">The return type declared by the literal method.</param>
    /// <param name="targetType">The destination type expected at the literal site.</param>
    /// <param name="requireCompatibleReturn">Whether exact or alias-compatible return matching is required instead of unwrapped handle matching.</param>
    /// <returns><see langword="true"/> if the return type is compatible; otherwise <see langword="false"/>.</returns>
    private static bool IsLiteralReturnCompatibleWithTarget(
        ResolutionContext context,
        TypeRef returnType,
        TypeRef targetType,
        bool requireCompatibleReturn)
    {
        if (returnType.IsError || returnType.IsUnresolved)
            return false;

        if (targetType.IsAssignableFrom(returnType, context))
            return true;

        if (targetType.SpecialType is AliasSemanticType targetAlias &&
            returnType.SpecialType is ReferenceSemanticType retRef &&
            retRef.IsMutable == targetAlias.IsMutable &&
            (targetAlias.Lifetime.Kind is LifetimeKind.None or LifetimeKind.Inferred ||
             context.LifetimeOutlives(retRef.Lifetime, targetAlias.Lifetime)) &&
            (retRef.ElementType.Equals(targetAlias.TargetType) ||
             (retRef.ElementType.Handle is { } rElemH &&
              targetAlias.TargetType.Handle is { } tElemH &&
              context.UnwrapAlias(rElemH) == context.UnwrapAlias(tElemH))))
        {
            return true;
        }

        return !requireCompatibleReturn &&
               targetType.Handle is { } tH &&
               returnType.Handle is { } rH &&
               context.UnwrapAlias(tH) == context.UnwrapAlias(rH);
    }

    /// <summary>
    /// Instantiates any declared lifetime generic parameters on a matched literal callable from the
    /// expected target type (defaulting to <c>'static</c>) and validates declared generic bounds.
    /// </summary>
    private TypeRef InstantiateLiteralReturnType(
        LiteralExpression lit,
        SymbolHandle callableHandle,
        IReadOnlyList<SymbolHandle> gpHandles,
        TypeRef rawReturnType,
        Scope scope,
        SymbolHandle containingFunction)
    {
        if (gpHandles.Count == 0)
            return rawReturnType;

        var subst = new Dictionary<SymbolHandle, TypeRef>();
        if (expectedExpressionTypes.TryGetValue(lit, out var expectedType) && !expectedType.IsError && !expectedType.IsUnresolved)
            UnifyLiteralReturnLifetimes(rawReturnType, expectedType, subst);

        var resolvedArgs = new List<TypeRef>(gpHandles.Count);
        foreach (var gpH in gpHandles)
        {
            if (context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.Lifetime })
            {
                if (!subst.TryGetValue(gpH, out var mapped))
                {
                    mapped = TypeRef.Lifetime(LifetimeRef.Static);
                    subst[gpH] = mapped;
                }
                resolvedArgs.Add(mapped);
            }
            else
            {
                resolvedArgs.Add(TypeRef.Literal(GetCompileTimeLiteralKind(lit.Literal.Kind), lit.Literal.Value));
            }
        }

        context.ValidateGenericTypeArgumentConformances(
            callableHandle,
            [],
            resolvedArgs,
            scope,
            containingFunction,
            reportDiagnostics: true,
            fallbackSyntax: lit,
            initialSubst: subst);

        return subst.Count > 0 ? rawReturnType.Substitute(subst) : rawReturnType;
    }

    private static void UnifyLiteralReturnLifetimes(TypeRef pattern, TypeRef actual, Dictionary<SymbolHandle, TypeRef> subst)
    {
        if (pattern.SpecialType is ReferenceSemanticType pr && actual.SpecialType is ReferenceSemanticType ar)
        {
            if (pr.Lifetime.Kind == LifetimeKind.Param && ar.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided)
                subst.TryAdd(pr.Lifetime.ParameterHandle, TypeRef.Lifetime(ar.Lifetime));
            UnifyLiteralReturnLifetimes(pr.ElementType, ar.ElementType, subst);
        }
        else if (pattern.SpecialType is AliasSemanticType pa && actual.SpecialType is AliasSemanticType aa)
        {
            if (!pa.IsUnsafe && pa.Lifetime.Kind == LifetimeKind.Param && aa.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided)
                subst.TryAdd(pa.Lifetime.ParameterHandle, TypeRef.Lifetime(aa.Lifetime));
            UnifyLiteralReturnLifetimes(pa.TargetType, aa.TargetType, subst);
        }
        else if (pattern.SpecialType is LifetimeSemanticType pl && actual.SpecialType is LifetimeSemanticType al)
        {
            if (pl.Lifetime.Kind == LifetimeKind.Param && al.Lifetime.Kind is LifetimeKind.Static or LifetimeKind.Param or LifetimeKind.Elided)
                subst.TryAdd(pl.Lifetime.ParameterHandle, actual);
        }
        else if (pattern.SpecialType is GenericSemanticType pg && actual.SpecialType is GenericSemanticType ag && pg.TypeArguments.Count == ag.TypeArguments.Count)
        {
            for (int i = 0; i < pg.TypeArguments.Count; i++)
                UnifyLiteralReturnLifetimes(pg.TypeArguments[i], ag.TypeArguments[i], subst);
        }
        else if (pattern.SpecialType is TupleSemanticType pt && actual.SpecialType is TupleSemanticType at && pt.Elements.Count == at.Elements.Count)
        {
            for (int i = 0; i < pt.Elements.Count; i++)
                UnifyLiteralReturnLifetimes(pt.Elements[i].Type, at.Elements[i].Type, subst);
        }
        else if (pattern.SpecialType is OptionalSemanticType po && actual.SpecialType is OptionalSemanticType ao)
        {
            UnifyLiteralReturnLifetimes(po.ElementType, ao.ElementType, subst);
        }
    }

    /// <summary>
    /// Checks whether a literal function or method's parameters and generic parameters accept a compile-time literal of <paramref name="kind"/>.
    /// </summary>
    /// <param name="context">The active resolution context.</param>
    /// <param name="genericParameters">The callable's generic parameter handles.</param>
    /// <param name="parameters">The callable's value parameter handles.</param>
    /// <param name="kind">The compile-time literal kind.</param>
    /// <returns><see langword="true"/> if the signature accepts <paramref name="kind"/>; otherwise <see langword="false"/>.</returns>
    private static bool LiteralMethodMatchesKind(
        ResolutionContext context,
        IReadOnlyList<SymbolHandle> genericParameters,
        IReadOnlyList<SymbolHandle> parameters,
        CompileTimeLiteralKind kind)
    {
        if (parameters.Count != 0)
            return false;

        if (genericParameters.Count == 0)
            return true;

        var expectedKind = SymbolDiscoveryPass.ToGenericParameterKind(kind);
        bool allLifetimes = true;
        foreach (var gpH in genericParameters)
        {
            if (context.GetGenericParameterSymbol(gpH) is { } gp)
            {
                if (gp.ParameterKind == expectedKind)
                    return true;
                if (gp.ParameterKind != GenericParameterKind.Lifetime)
                    allLifetimes = false;
            }
        }

        return allLifetimes;
    }

    /// <summary>
    /// Resolves an identifier or named expression within the current lexical scope.
    /// Handles canonical booleans (<c>true</c>, <c>false</c>), <c>this</c> self-references in instance methods,
    /// hygienic symbol lookup, and binding references into the resolution tree.
    /// </summary>
    /// <param name="named">The named expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved type of the named symbol, or <see cref="TypeRef.Unresolved"/> if not found.</returns>
    private TypeRef ResolveNamed(NamedExpression named, Scope scope, SymbolHandle containingFunction = default)
    {
        // 1. Reserved boolean literal keywords
        if (named.Identifier.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False)
            return boolType;

        // 2. 'this' receiver expression inside non-static member functions
        if (named.Identifier.MatchingKind is MatchingKeywordKind.This)
        {
            var thisSyms = scope[new SymbolName(new SymbolPart(named.Identifier, 0, context.GetSyntaxContext(named)))];
            if (thisSyms.Count > 0 && thisSyms[0].Symbol is ParameterSymbol thisParam)
            {
                context.ResolvedTree.AddReference(named, thisSyms[0].Handle);
                return GetExpressionTypeFromSymbol(thisParam);
            }

            var containingSym = context.GetSymbol(containingFunction);
            SymbolHandle? parentHandle = containingSym switch
            {
                FunctionSymbol m when m.IsMethod && !m.Flags.HasFlag(FunctionFlags.Static) => m.Parent,
                PropertySymbol p when !p.Flags.HasFlag(FunctionFlags.Static) => p.Parent,
                _ => null
            };

            if (parentHandle is not null)
            {
                if (lambdaCapturedSymbols.Count > 0 && containingSym is not null)
                    lambdaCapturedSymbols.Peek().Add(containingSym);

                context.ResolvedTree.AddReference(named, parentHandle.Value);
                return TypeRef.Resolved(parentHandle.Value);
            }
            return TypeRef.Unresolved;
        }

        // Unescaped contextual 'field' inside property accessors ALWAYS refers unambiguously to the backing FieldSymbol.
        if (named is not GenericNameExpression &&
            named.Identifier.MatchingKind == MatchingKeywordKind.Field &&
            !named.Identifier.IsEscapedIdentifier &&
            currentAccessorKind is PropertyAccessorKind.Get or PropertyAccessorKind.Set &&
            context.GetSymbol(containingFunction) is PropertySymbol fieldProp)
        {
            if (fieldProp.BackingField is { } bfH && context.GetFieldSymbol(bfH) is { } bfSym)
            {
                context.ResolvedTree.AddReference(named, bfH);
                return bfSym.Type;
            }
            context.Diagnostics.ReportError("MH2020", $"Property '{fieldProp.Name.Text}' cannot use contextual 'field' because it has no backing storage.", named.Identifier.Span, source: named.GetSource());
            return TypeRef.Error;
        }

        // 3. Lexical scope lookup with hygiene tracking (includes synthesized setter 'value' parameter)
        var syntaxContext = context.GetSyntaxContext(named);
        var part = named is GenericNameExpression generic
            ? new SymbolPart(generic.Identifier, generic.GenericArguments.Count, syntaxContext)
            : new SymbolPart(named.Identifier, 0, syntaxContext);

        var syms = scope[new SymbolName(part)];
        if (named is not GenericNameExpression)
        {
            if (syms.Count == 0)
            {
                syms = scope.GetCallableSymbolsAnyArity(named.Identifier.Value, syntaxContext);
            }
            else if (syms.Any(static s => s.Symbol is FunctionSymbol))
            {
                var anyArityCallables = scope.GetCallableSymbolsAnyArity(named.Identifier.Value, syntaxContext);
                if (anyArityCallables.Count > 0)
                {
                    List<SymbolEntry>? merged = null;
                    for (int i = 0; i < anyArityCallables.Count; i++)
                    {
                        var cand = anyArityCallables[i];
                        if (!syms.Contains(cand))
                        {
                            merged ??= [.. syms];
                            merged.Add(cand);
                        }
                    }
                    if (merged is not null)
                        syms = merged;
                }
            }
        }

        // Inside an extension method/property, unqualified names also resolve against the target type's members (and base types).
        bool resolvedFromExtensionTarget = false;
        ExtensionSymbol? enclosingExtForTarget = null;
        if (syms.Count == 0 &&
            TryLookupExtensionTargetMembers(containingFunction, part, named is not GenericNameExpression, out var extTargetSyms, out enclosingExtForTarget))
        {
            syms = extTargetSyms;
            resolvedFromExtensionTarget = true;
        }

        // Generic indexer fallback on values (e.g. `tup<0>`, `ob<10, "hello">`):
        // if `name<args>` did not resolve as a generic symbol of matching arity, look up a 0-arity value symbol
        // and apply postfix generic indexing (`GenericGet` / `GenericGetMut` / `GenericSet`) to its value.
        if (syms.Count == 0 && named is GenericNameExpression genericIdxNamed)
        {
            var valuePart = new SymbolPart(genericIdxNamed.Identifier, 0, syntaxContext);
            var valueSyms = scope[new SymbolName(valuePart)]
                .Where(static s => s.Symbol is LocalVariableSymbol or ParameterSymbol or GlobalVariableSymbol or FieldSymbol or PropertySymbol)
                .ToList();
            if (valueSyms.Count == 1)
            {
                var (valSymH, valSym) = valueSyms[0];
                if (!HasAccessibleInstanceMemberTarget(valSym, containingFunction, out var reqOwnerH))
                {
                    var ownerSym = (Symbol?)context.GetTypeSymbol(reqOwnerH) ?? context.GetSymbol(reqOwnerH);
                    context.Diagnostics.ReportCannotAccessInstanceMemberOnType(
                        named.Identifier.Span,
                        valSym.Name.Text,
                        ownerSym?.Name.Text ?? "Type",
                        named.GetSource());
                    return TypeRef.Error;
                }

                context.ResolvedTree.AddReference(named, valSymH);
                var receiverValType = GetExpressionTypeFromSymbol(valSym);
                if (TryResolveGenericIndexer(named, receiverValType, [.. genericIdxNamed.GenericArguments], scope, containingFunction, out var indexedResult))
                    return indexedResult;

                return TypeRef.Error;
            }
        }
        static bool IsAccessibleNamedSymbol(Symbol s) =>
            s is not MacroSymbol &&
            (s is FunctionSymbol m ? !m.Flags.HasFlag(FunctionFlags.TraitScoped) :
             s is PropertySymbol p ? !p.Flags.HasFlag(FunctionFlags.TraitScoped) : true);

        IReadOnlyList<SymbolEntry> accessibleSyms;
        if (syms.Count == 0)
        {
            accessibleSyms = syms;
        }
        else if (syms.Count == 1)
        {
            accessibleSyms = IsAccessibleNamedSymbol(syms[0].Symbol) ? syms : [];
        }
        else
        {
            List<SymbolEntry>? filtered = null;
            for (int i = 0; i < syms.Count; i++)
            {
                if (!IsAccessibleNamedSymbol(syms[i].Symbol))
                {
                    if (filtered is null)
                    {
                        filtered = new List<SymbolEntry>(syms.Count - 1);
                        for (int k = 0; k < i; k++)
                            filtered.Add(syms[k]);
                    }
                    continue;
                }
                filtered?.Add(syms[i]);
            }
            accessibleSyms = filtered ?? syms;
        }

        SymbolHandle symHandle = default;
        Symbol? sym = null;
        if (accessibleSyms.Count == 1)
        {
            (symHandle, sym) = accessibleSyms[0];
        }
        else if (accessibleSyms.Count > 1)
        {
            if (activeCallForCallee.TryGetValue(named, out var callCtx))
            {
                List<CallableOverloadEntry>? callableEntries = null;
                for (int i = 0; i < accessibleSyms.Count; i++)
                {
                    if (accessibleSyms[i].Symbol is FunctionSymbol)
                        (callableEntries ??= new List<CallableOverloadEntry>(accessibleSyms.Count)).Add(new CallableOverloadEntry(accessibleSyms[i].Symbol));
                }
                if (callableEntries is { Count: > 0 })
                {
                    if (!TrySelectCallableOverload(
                            callableEntries,
                            callCtx,
                            isTypeAccess: false,
                            memberAccess: null,
                            explicitGenericArgs: named is GenericNameExpression gNamed ? (SeparatedSyntaxList<TypeSyntax>?)gNamed.GenericArguments : null,
                            scope,
                            containingFunction,
                            out var chosen))
                    {
                        return TypeRef.Error;
                    }
                    sym = chosen.Symbol;
                    for (int i = 0; i < accessibleSyms.Count; i++)
                    {
                        if (ReferenceEquals(accessibleSyms[i].Symbol, sym))
                        {
                            symHandle = accessibleSyms[i].Handle;
                            break;
                        }
                    }
                }
            }

            if (sym is null)
            {
                var uniqueSyms = new List<SymbolEntry>(accessibleSyms.Count);
                for (int i = 0; i < accessibleSyms.Count; i++)
                {
                    var cand = accessibleSyms[i];
                    bool dup = false;
                    for (int k = 0; k < uniqueSyms.Count; k++)
                    {
                        if (uniqueSyms[k].Handle == cand.Handle)
                        {
                            dup = true;
                            break;
                        }
                    }
                    if (!dup)
                        uniqueSyms.Add(cand);
                }
                if (uniqueSyms.Count > 1)
                {
                    bool allCallables = true;
                    var rawSyms = new List<Symbol>(uniqueSyms.Count);
                    for (int i = 0; i < uniqueSyms.Count; i++)
                    {
                        var us = uniqueSyms[i].Symbol;
                        if (us is not FunctionSymbol)
                            allCallables = false;
                        rawSyms.Add(us);
                    }
                    context.Diagnostics.ReportAmbiguousSymbolReference(
                        named.Identifier.Span,
                        named.Identifier.Value,
                        isCall: false,
                        BuildAmbiguityCandidates(rawSyms, includeParamSignature: allCallables),
                        named.GetSource());
                    return TypeRef.Error;
                }
                (symHandle, sym) = uniqueSyms[0];
            }
        }
        if (sym is not null)
        {
            if (!HasAccessibleInstanceMemberTarget(sym, containingFunction, out var reqOwnerHandle))
            {
                var ownerSym = (Symbol?)context.GetTypeSymbol(reqOwnerHandle) ?? context.GetSymbol(reqOwnerHandle);
                context.Diagnostics.ReportCannotAccessInstanceMemberOnType(
                    named.Identifier.Span,
                    sym.Name.Text,
                    ownerSym?.Name.Text ?? "Type",
                    named.GetSource());
                return TypeRef.Error;
            }

            if (lambdaCapturedSymbols.Count > 0 && activeLambdaScopes.Count > 0)
            {
                var curLambdaScope = activeLambdaScopes.Peek();
                if (sym is LocalVariableSymbol or ParameterSymbol)
                {
                    if (!IsEnclosedBy(sym.EnclosingScope, curLambdaScope))
                        lambdaCapturedSymbols.Peek().Add(sym);
                }
            }

            context.ResolvedTree.AddReference(named, symHandle);

            var resType = GetExpressionTypeFromSymbol(sym);
            if (resolvedFromExtensionTarget && enclosingExtForTarget is not null)
            {
                resType = ApplyExtensionTargetMemberSubstitutions(sym, resType, containingFunction, enclosingExtForTarget);
            }
            else if (sym is PropertySymbol propWithLts && propWithLts.GenericParameters.Count > 0 && named is not GenericNameExpression)
            {
                resType = SubstitutePropertyReceiverLifetimes(propWithLts, resType, containingFunction, targetType: null);
            }
            if (named is GenericNameExpression genericExpr)
            {
                var resolvedArgs = new List<TypeRef>(genericExpr.GenericArguments.Count);
                foreach (var arg in genericExpr.GenericArguments)
                    resolvedArgs.Add(ResolveTypeSyntax(arg, scope));
                resType = ValidateAndInstantiateGenericSymbol(
                    symHandle,
                    sym,
                    [.. genericExpr.GenericArguments],
                    resolvedArgs,
                    resType,
                    scope,
                    containingFunction);
            }

            if (sym is FunctionSymbol &&
                HasFlagLiteral(sym) &&
                named is not GenericNameExpression &&
                !directCallCallees.Contains(named))
            {
                ReportMissingLiteralGenericArgument(named.Identifier.Span, sym, named.GetSource());
                return TypeRef.Error;
            }

            if (sym is ConstantSymbol c && c.Value.Kind != ConstantValueKind.None)
                context.SetConstantValue(named, c.Value);
            return resType;
        }

        // 4. Fallback check for previously recorded resolution tree references
        if (context.ResolvedTree.TryGetReference(named, out var handle))
            return GetTypeFromHandle(handle);

        // 5. Namespace chain root when used as receiver of a member access (e.g. `Std.IO.Console` or `IO.Console` under `using Std;`)
        if (named is IdentifierNameExpression &&
            memberAccessReceivers.Contains(named) &&
            !directCallCallees.Contains(named))
        {
            var nsNodes = Scope.ResolveNamespaces(scope, part);
            if (nsNodes.Count > 0)
            {
                namespaceChains[named] = nsNodes;
                return TypeRef.Unresolved;
            }
        }

        if (named.Identifier.Matches("_"))
            return TypeRef.Unresolved;

        if (reportedUnresolvedNames.Add(named))
            context.Diagnostics.ReportNameNotFound(named.Identifier.Span, named.Identifier.Value, named.GetSource());

        return TypeRef.Error;
    }

    /// <summary>
    /// Verifies that an unqualified reference to an instance member <paramref name="memberSym"/> occurs within a compatible
    /// instance context on <paramref name="containingFunction"/>'s owner type or subtype.
    /// </summary>
    /// <param name="memberSym">The referenced member symbol.</param>
    /// <param name="containingFunction">Handle to the enclosing callable.</param>
    /// <param name="requiredOwnerHandle">Receives the unwrapped handle of the type that owns <paramref name="memberSym"/>.</param>
    /// <returns><see langword="true"/> if access is valid (static member or compatible <c>this</c> receiver); otherwise <see langword="false"/>.</returns>
    private bool HasAccessibleInstanceMemberTarget(Symbol memberSym, SymbolHandle containingFunction, out SymbolHandle requiredOwnerHandle)
    {
        SymbolHandle? memberParent = memberSym switch
        {
            FieldSymbol f when !f.Flags.HasFlag(VariableFlags.Static) && !f.Flags.HasFlag(VariableFlags.Const) => f.Parent,
            PropertySymbol p when !p.Flags.HasFlag(FunctionFlags.Static) => p.Parent,
            FunctionSymbol m when m.IsMethod && !m.Flags.HasFlag(FunctionFlags.Static) => m.Parent,
            _ => null
        };
        if (memberParent is not { } rawReqParent)
        {
            requiredOwnerHandle = default;
            return true;
        }

        var unwrappedReq = context.UnwrapAlias(rawReqParent);
        if (context.GetSymbol(unwrappedReq) is ExtensionSymbol reqExt && reqExt.TargetTypeHandle is { } reqExtTarget)
            unwrappedReq = context.UnwrapAlias(reqExtTarget);
        requiredOwnerHandle = unwrappedReq;

        var containingSym = context.GetSymbol(containingFunction);
        SymbolHandle? rawThisOwner = containingSym switch
        {
            FunctionSymbol m when m.IsMethod && (!m.Flags.HasFlag(FunctionFlags.Static) || ResolutionContext.IsConstructorMethod(context, m)) => m.Parent,
            PropertySymbol p when !p.Flags.HasFlag(FunctionFlags.Static) => p.Parent,
            _ => null
        };
        if (rawThisOwner is null)
            return false;

        var unwrappedThis = context.UnwrapAlias(rawThisOwner.Value);
        if (context.GetSymbol(unwrappedThis) is ExtensionSymbol thisExt && thisExt.TargetTypeHandle is { } thisExtTarget)
            unwrappedThis = context.UnwrapAlias(thisExtTarget);

        return unwrappedReq == unwrappedThis || TypeRef.IsSubtypeOf(unwrappedThis, unwrappedReq, context);
    }

    /// <summary>
    /// Looks up unqualified member symbols on the target type (and its base types) of the enclosing <see cref="ExtensionSymbol"/>.
    /// </summary>
    private bool TryLookupExtensionTargetMembers(
        SymbolHandle containingFunction,
        SymbolPart part,
        bool includeAnyArityCallables,
        out List<SymbolEntry> results,
        out ExtensionSymbol? enclosingExt)
    {
        results = [];
        enclosingExt = null;

        var containingSym = context.GetSymbol(containingFunction);
        SymbolHandle? parentHandle = containingSym switch
        {
            FunctionSymbol m when m.Parent is not null => m.Parent,
            PropertySymbol p => p.Parent,
            _ => null
        };
        if (parentHandle is not { Kind: SymbolKind.Extension } extH ||
            context.GetSymbol(extH) is not ExtensionSymbol ext)
        {
            return false;
        }

        enclosingExt = ext;
        var rawTargetH = ext.TargetTypeHandle ?? ext.TargetTypeRef.Handle;
        if (rawTargetH is null)
            return false;

        var targetH = context.UnwrapAlias(rawTargetH.Value);
        var visited = new HashSet<SymbolHandle>();
        var queue = new Queue<SymbolHandle>();
        queue.Enqueue(targetH);

        while (queue.Count > 0)
        {
            var curH = context.UnwrapAlias(queue.Dequeue());
            if (!visited.Add(curH))
                continue;

            var curSym = context.GetSymbol(curH);
            if (curSym is null)
                continue;

            var typeScope = curSym.EnclosingScope.GetChildScope(curH);
            if (typeScope is not null)
            {
                var matched = typeScope[new SymbolName(part)];
                foreach (var s in matched)
                {
                    if (s.Symbol is not MacroSymbol &&
                        (s.Symbol is FunctionSymbol m ? !m.Flags.HasFlag(FunctionFlags.TraitScoped) :
                         s.Symbol is PropertySymbol p ? !p.Flags.HasFlag(FunctionFlags.TraitScoped) : true))
                    {
                        results.Add(s);
                    }
                }

                if (includeAnyArityCallables && results.Count == 0)
                {
                    var callables = typeScope.GetCallableSymbolsAnyArity(part.Text, part.SyntaxContext);
                    foreach (var s in callables)
                    {
                        if (s.Symbol is FunctionSymbol m && !m.Flags.HasFlag(FunctionFlags.TraitScoped))
                            results.Add(s);
                    }
                }

                if (results.Count > 0)
                    return true;
            }

            IReadOnlyList<TypeRef>? bases = curSym switch
            {
                TypeSymbol ts => ts.BaseTypes,
                _ => null
            };
            if (bases is not null)
            {
                foreach (var b in bases)
                {
                    if (b.Handle is { } bh)
                        queue.Enqueue(bh);
                }
            }
        }

        // Also check sibling extensions whose target unifies with this extension's target type
        // (mirrors qualified `this.Member()` resolution in TryResolveExtensionMember).
        bool containingIsStatic = containingSym switch
        {
            FunctionSymbol m => m.Flags.HasFlag(FunctionFlags.Static),
            PropertySymbol p => p.Flags.HasFlag(FunctionFlags.Static),
            _ => false
        };
        foreach (var candExt in GetAllVisibleExtensions())
        {
            if (ReferenceEquals(candExt, ext))
                continue;
            // GetAllVisibleExtensions already filters referenced projects to Public extensions,
            // so any Internal extension yielded here belongs to the current project.

            Dictionary<SymbolHandle, TypeRef> typeArgs = [];
            if (!TryUnifyExtensionTarget(candExt.TargetTypeRef, ext.TargetTypeRef, candExt.GenericParameters, typeArgs))
                continue;

            foreach (var mH in candExt.Methods)
            {
                if (context.GetFunctionSymbol(mH) is not { } m || m.Name.Text != part.Text)
                    continue;
                if (m.Flags.HasFlag(FunctionFlags.TraitScoped))
                    continue;
                if (!includeAnyArityCallables && m.GenericParameters.Count != part.Arity)
                    continue;

                bool hasReceiver = m.Parameters.Count > 0 &&
                    context.GetParameterSymbol(m.Parameters[0])?.IsReceiver == true &&
                    !m.Flags.HasFlag(FunctionFlags.Static);
                if (containingIsStatic == hasReceiver)
                    continue;

                results.Add(new SymbolEntry(mH, m));
            }

            if (part.Arity == 0)
            {
                foreach (var pH in candExt.Properties)
                {
                    if (context.GetPropertySymbol(pH) is not { } p || p.Name.Text != part.Text)
                        continue;
                    if (p.Flags.HasFlag(FunctionFlags.TraitScoped))
                        continue;
                    if (containingIsStatic != p.Flags.HasFlag(FunctionFlags.Static))
                        continue;

                    results.Add(new SymbolEntry(pH, p));
                }
            }
        }

        return results.Count > 0;
    }

    /// <summary>
    /// Applies target-type generic arguments and property lifetime substitutions for an unqualified member
    /// resolved from an enclosing extension's target type (or a sibling extension on the same target).
    /// </summary>
    private TypeRef ApplyExtensionTargetMemberSubstitutions(
        Symbol member,
        TypeRef memberType,
        SymbolHandle containingFunction,
        ExtensionSymbol ext)
    {
        var targetType = ext.TargetTypeRef;
        SymbolHandle? memberParent = member switch
        {
            FunctionSymbol ms when ms.Parent is not null => ms.Parent,
            PropertySymbol ps => ps.Parent,
            _ => null
        };
        if (memberParent is { Kind: SymbolKind.Extension } ownerExtH &&
            context.GetSymbol(ownerExtH) is ExtensionSymbol ownerExt &&
            !ReferenceEquals(ownerExt, ext))
        {
            Dictionary<SymbolHandle, TypeRef> extArgs = [];
            if (TryUnifyExtensionTarget(ownerExt.TargetTypeRef, targetType, ownerExt.GenericParameters, extArgs) && extArgs.Count > 0)
                memberType = memberType.Substitute(extArgs, targetType, context);
        }
        else if ((ext.TargetTypeHandle ?? targetType.Handle) is { } th &&
            context.GetTypeSymbol(context.UnwrapAlias(th)) is { } targetTs &&
            BuildReceiverTypeSubstitutions(targetType, targetTs) is { Count: > 0 } recvSubst)
        {
            memberType = memberType.Substitute(recvSubst, targetType, context);
        }
        else if (memberType.ContainsSelfOrProjection() && !targetType.IsUnresolved && !targetType.IsError)
        {
            memberType = memberType.SubstituteSelf(targetType, context);
        }

        if (member is PropertySymbol propWithLts && propWithLts.GenericParameters.Count > 0)
            memberType = SubstitutePropertyReceiverLifetimes(propWithLts, memberType, containingFunction, targetType);

        return memberType;
    }

    /// <summary>
    /// Substitutes lifetime generic parameters declared on a property with the enclosing callable's receiver lifetime
    /// (falling back to <see cref="LifetimeRef.Inferred"/> when the receiver carries no explicit lifetime).
    /// </summary>
    private TypeRef SubstitutePropertyReceiverLifetimes(
        PropertySymbol propWithLts,
        TypeRef memberType,
        SymbolHandle containingFunction,
        TypeRef? targetType)
    {
        LifetimeRef ltRef = LifetimeRef.Inferred;
        var containingSym = context.GetSymbol(containingFunction);
        ParameterSymbol? recvParam = containingSym switch
        {
            FunctionSymbol m when m.IsMethod && m.Parameters.Count > 0 => context.GetParameterSymbol(m.Parameters[0]),
            PropertySymbol p => (currentAccessorKind == PropertyAccessorKind.Set ? p.SetterReceiver : p.GetterReceiver) is { } rh
                ? context.GetParameterSymbol(rh)
                : null,
            _ => null
        };
        if (recvParam?.Type.SpecialType is ReferenceSemanticType rRef && rRef.Lifetime.Kind != LifetimeKind.None)
            ltRef = rRef.Lifetime;

        var propLtSubst = new Dictionary<SymbolHandle, TypeRef>(propWithLts.GenericParameters.Count);
        foreach (var gpH in propWithLts.GenericParameters)
        {
            if (context.GetGenericParameterSymbol(gpH) is { ParameterKind: GenericParameterKind.Lifetime })
                propLtSubst[gpH] = TypeRef.Lifetime(ltRef);
        }
        return propLtSubst.Count > 0
            ? memberType.Substitute(propLtSubst, targetType, context)
            : memberType;
    }

    /// <summary>
    /// Resolves a scope-qualified expression (<c>Qualifier::Member</c>), handling overloaded callables, generic instantiation,
    /// literal-generic call validation, constants, and module-rooted namespace chains.
    /// </summary>
    /// <param name="scopeExpr">The scope resolution expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <param name="containingFunction">Handle to the enclosing function or method symbol.</param>
    /// <returns>The resolved semantic type of the member, or <see cref="TypeRef.Error"/>/<see cref="TypeRef.Unresolved"/>.</returns>
    private TypeRef ResolveScopeResolution(ScopeResolutionExpression scopeExpr, Scope scope, SymbolHandle containingFunction)
    {
        if (context.ResolvedTree.TryGetReference(scopeExpr, out var existingH))
            return GetTypeFromHandle(existingH);

        var syntaxContext = context.GetSyntaxContext(scopeExpr.Member);
        var part = scopeExpr.Member is GenericNameExpression generic
            ? new SymbolPart(generic.Identifier, generic.GenericArguments.Count, syntaxContext)
            : new SymbolPart(scopeExpr.Member.Identifier, 0, syntaxContext);

        List<TypeRef>? resolvedGenericArgs = null;
        if (scopeExpr.Member is GenericNameExpression genericExpr)
        {
            resolvedGenericArgs = new List<TypeRef>(genericExpr.GenericArguments.Count);
            foreach (var arg in genericExpr.GenericArguments)
                resolvedGenericArgs.Add(ResolveTypeSyntax(arg, scope));
        }

        var path = new SymbolName(part);
        var targets = context.ResolveModuleTargets(scopeExpr.Qualifier, scope, out _);
        if (targets.Count == 0)
        {
            context.Diagnostics.ReportNameNotFound(
                scopeExpr.Qualifier.Span,
                scopeExpr.Qualifier.Value,
                scopeExpr.GetSource());
            return TypeRef.Error;
        }

        var syms = context.ResolveScopedSymbols(
            scopeExpr.Qualifier,
            path,
            scope,
            typesOnly: false,
            scopeExpr.GetSpan() ?? default,
            scopeExpr.GetSource(),
            reportAmbiguity: true,
            out bool isAmbiguousAcrossModules);

        if (syms.Count == 1)
        {
            if (syms[0].Symbol is MacroSymbol)
                syms = [];
        }
        else if (syms.Count > 1)
        {
            List<SymbolEntry>? filtered = null;
            for (int i = 0; i < syms.Count; i++)
            {
                if (syms[i].Symbol is MacroSymbol)
                {
                    if (filtered is null)
                    {
                        filtered = new List<SymbolEntry>(syms.Count - 1);
                        for (int k = 0; k < i; k++)
                            filtered.Add(syms[k]);
                    }
                    continue;
                }
                filtered?.Add(syms[i]);
            }
            if (filtered is not null)
                syms = filtered;
        }

        if (syms.Count > 0)
        {
            SymbolHandle h = default;
            Symbol? sym = null;
            if (syms.Count == 1)
            {
                (h, sym) = syms[0];
            }
            else if (activeCallForCallee.TryGetValue(scopeExpr, out var callCtx))
            {
                List<CallableOverloadEntry>? callableEntries = null;
                for (int i = 0; i < syms.Count; i++)
                {
                    if (syms[i].Symbol is FunctionSymbol)
                        (callableEntries ??= new List<CallableOverloadEntry>(syms.Count)).Add(new CallableOverloadEntry(syms[i].Symbol));
                }
                if (callableEntries is { Count: > 0 })
                {
                    if (!TrySelectCallableOverload(
                            callableEntries,
                            callCtx,
                            isTypeAccess: true,
                            memberAccess: null,
                            explicitGenericArgs: scopeExpr.Member is GenericNameExpression gSr ? (SeparatedSyntaxList<TypeSyntax>?)gSr.GenericArguments : null,
                            scope,
                            containingFunction,
                            out var chosen))
                    {
                        return TypeRef.Error;
                    }
                    sym = chosen.Symbol;
                    h = FindHandle(sym);
                }
            }

            if (sym is null)
            {
                var uniqueSyms = new List<SymbolEntry>(syms.Count);
                for (int i = 0; i < syms.Count; i++)
                {
                    var cand = syms[i];
                    bool dup = false;
                    for (int k = 0; k < uniqueSyms.Count; k++)
                    {
                        if (uniqueSyms[k].Handle == cand.Handle)
                        {
                            dup = true;
                            break;
                        }
                    }
                    if (!dup)
                        uniqueSyms.Add(cand);
                }
                if (uniqueSyms.Count > 1)
                {
                    bool allCallables = true;
                    var rawSyms = new List<Symbol>(uniqueSyms.Count);
                    for (int i = 0; i < uniqueSyms.Count; i++)
                    {
                        var us = uniqueSyms[i].Symbol;
                        if (us is not FunctionSymbol)
                            allCallables = false;
                        rawSyms.Add(us);
                    }
                    context.Diagnostics.ReportAmbiguousSymbolReference(
                        scopeExpr.Member.GetSpan() ?? scopeExpr.GetSpan() ?? default,
                        scopeExpr.Member.Identifier.Value,
                        isCall: false,
                        BuildAmbiguityCandidates(rawSyms, includeParamSignature: allCallables),
                        scopeExpr.GetSource());
                    return TypeRef.Error;
                }
                (h, sym) = uniqueSyms[0];
            }

            context.ResolvedTree.AddReference(scopeExpr, h);
            context.ResolvedTree.AddReference(scopeExpr.Member, h);

            var resType = GetTypeFromSymbol(sym);
            if (scopeExpr.Member is GenericNameExpression gExpr && resolvedGenericArgs is not null)
            {
                resType = ValidateAndInstantiateGenericSymbol(
                    h,
                    sym,
                    [.. gExpr.GenericArguments],
                    resolvedGenericArgs,
                    resType,
                    scope,
                    containingFunction);
            }

            if (sym is FunctionSymbol &&
                HasFlagLiteral(sym) &&
                scopeExpr.Member is not GenericNameExpression &&
                !directCallCallees.Contains(scopeExpr))
            {
                ReportMissingLiteralGenericArgument(scopeExpr.Member.GetSpan() ?? scopeExpr.GetSpan() ?? default, sym, scopeExpr.GetSource());
                return TypeRef.Error;
            }

            if (sym is ConstantSymbol c && c.Value.Kind != ConstantValueKind.None)
                context.SetConstantValue(scopeExpr, c.Value);
            return resType;
        }

        if (isAmbiguousAcrossModules)
            return TypeRef.Error;

        if (scopeExpr.Member is IdentifierNameExpression)
        {
            var nsMatches = context.ResolveScopedNamespaces(
                scopeExpr.Qualifier,
                path,
                scope,
                scopeExpr.GetSpan() ?? default,
                scopeExpr.GetSource(),
                reportAmbiguity: false);
            if (nsMatches.Count > 0)
            {
                scopedNamespaceChains[scopeExpr] = nsMatches;
                return TypeRef.Unresolved;
            }
        }

        context.Diagnostics.ReportMemberNotFound(
            scopeExpr.Member.GetSpan() ?? scopeExpr.GetSpan() ?? default,
            part.Text,
            scopeExpr.Qualifier.Value,
            source: scopeExpr.GetSource());
        return TypeRef.Error;
    }

    /// <summary>
    /// Validates generic type argument constraints for a resolved generic symbol and substitutes its generic parameters into its signature type.
    /// </summary>
    private TypeRef ValidateAndInstantiateGenericSymbol(
        SymbolHandle symHandle,
        Symbol sym,
        IReadOnlyList<TypeSyntax> argSyntaxes,
        IReadOnlyList<TypeRef> resolvedArgs,
        TypeRef symbolType,
        Scope scope,
        SymbolHandle containingFunction,
        SyntaxNode? fallbackSyntax = null,
        IReadOnlyDictionary<SymbolHandle, TypeRef>? outerSubst = null)
    {
        IReadOnlyList<SymbolHandle> genericParams = sym switch
        {
            TypeSymbol ts => ts.GenericParameters,
            FunctionSymbol fn => fn.GenericParameters,
            _ => []
        };

        var effectiveArgs = PadDefaultGenericArguments(genericParams, resolvedArgs);

        context.ValidateGenericTypeArgumentConformances(
            symHandle,
            argSyntaxes,
            effectiveArgs,
            scope,
            containingFunction,
            reportDiagnostics: true,
            fallbackSyntax: fallbackSyntax,
            initialSubst: outerSubst);

        if (sym is TypeSymbol)
        {
            if (effectiveArgs.Count == 0)
                return symbolType;
            return TypeRef.Generic(symHandle, sym.Name.Text, [.. effectiveArgs]);
        }

        if (argSyntaxes.Count > 0 && genericParams.Count > 0)
        {
            ValidateExplicitCallableGenericArguments(sym, genericParams, argSyntaxes, resolvedArgs, fallbackSyntax);
        }
        if (genericParams.Count == 0 || effectiveArgs.Count == 0)
            return symbolType;

        var subs = new Dictionary<SymbolHandle, TypeRef>(genericParams.Count);
        if (argSyntaxes.Count > 0 &&
            TryMapExplicitCallableGenericArguments(
                genericParams,
                Math.Min(argSyntaxes.Count, resolvedArgs.Count),
                idx => argSyntaxes[idx] is LifetimeTypeSyntax,
                out var paramIndices))
        {
            int varParamIdx = genericParams.Count - 1;
            bool lastIsVariadic = (context.GetSymbol(genericParams[varParamIdx]) as GenericParameterSymbol)?.IsVariadic == true;
            List<TupleElement>? variadicArgs = null;
            for (int i = 0; i < paramIndices.Length; i++)
            {
                if (lastIsVariadic && paramIndices[i] == varParamIdx)
                {
                    variadicArgs ??= [];
                    variadicArgs.Add(new TupleElement(resolvedArgs[i], null));
                }
                else
                {
                    subs[genericParams[paramIndices[i]]] = resolvedArgs[i];
                }
            }
            if (lastIsVariadic && variadicArgs is not null)
            {
                context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Tuple, out var tupH);
                subs[genericParams[varParamIdx]] = TypeRef.Tuple(variadicArgs, tupH != default ? tupH : null);
            }

            // Fill trailing defaulted parameters that were omitted at the call/reference site.
            for (int i = 0; i < genericParams.Count; i++)
            {
                var gpH = genericParams[i];
                if (!subs.ContainsKey(gpH) &&
                    context.GetGenericParameterSymbol(gpH) is { ParameterKind: not GenericParameterKind.Lifetime, DefaultType: { IsResolved: true } def })
                {
                    subs[gpH] = subs.Count > 0 ? def.Substitute(subs, context: context) : def;
                }
            }
        }
        else if (ResolutionContext.BuildGenericSubstitutionForVariadic(context, genericParams, effectiveArgs) is { } varSubst)
        {
            foreach (var kv in varSubst)
                subs[kv.Key] = kv.Value;
        }
        else
        {
            int count = Math.Min(genericParams.Count, effectiveArgs.Count);
            for (int i = 0; i < count; i++)
                subs[genericParams[i]] = effectiveArgs[i];
        }

        return symbolType.Substitute(subs);
    }

    /// <summary>
    /// Appends resolved trailing <see cref="GenericParameterSymbol.DefaultType"/> arguments when fewer explicit type arguments
    /// were supplied than <paramref name="genericParams"/> declares (excluding variadic signatures).
    /// </summary>
    private IReadOnlyList<TypeRef> PadDefaultGenericArguments(
        IReadOnlyList<SymbolHandle> genericParams,
        IReadOnlyList<TypeRef> resolvedArgs)
    {
        if (resolvedArgs.Count == 0 || resolvedArgs.Count >= genericParams.Count)
            return resolvedArgs;

        if ((context.GetSymbol(genericParams[^1]) as GenericParameterSymbol)?.IsVariadic == true)
            return resolvedArgs;

        List<TypeRef>? padded = null;
        Dictionary<SymbolHandle, TypeRef>? defaultSubs = null;
        for (int i = resolvedArgs.Count; i < genericParams.Count; i++)
        {
            if (context.GetGenericParameterSymbol(genericParams[i]) is { DefaultType: { IsResolved: true } def })
            {
                if (padded is null)
                {
                    padded = [.. resolvedArgs];
                    defaultSubs = new Dictionary<SymbolHandle, TypeRef>();
                    for (int j = 0; j < resolvedArgs.Count; j++)
                        defaultSubs[genericParams[j]] = resolvedArgs[j];
                }
                var resolvedDef = defaultSubs is { Count: > 0 }
                    ? def.Substitute(defaultSubs, context: context)
                    : def;
                padded.Add(resolvedDef);
                defaultSubs![genericParams[i]] = resolvedDef;
            }
            else
            {
                break;
            }
        }
        return padded ?? resolvedArgs;
    }

    /// <summary>
    /// Maps explicit callable generic argument positions to indices in <paramref name="gpHandles"/>, skipping implicit
    /// <see cref="GenericParameterKind.Lifetime"/> parameters when the argument is not a lifetime and supporting trailing variadic parameters.
    /// </summary>
    /// <param name="gpHandles">The callable's declared generic parameter handles.</param>
    /// <param name="explicitCount">The number of explicit generic arguments provided.</param>
    /// <param name="isExplicitLifetimeArg">Predicate identifying whether the explicit argument at a given index is a lifetime argument.</param>
    /// <param name="paramIndices">Receives the mapped generic parameter index for each explicit argument.</param>
    /// <returns><see langword="true"/> if all explicit arguments map cleanly; otherwise <see langword="false"/>.</returns>
    private bool TryMapExplicitCallableGenericArguments(
        IReadOnlyList<SymbolHandle> gpHandles,
        int explicitCount,
        Func<int, bool> isExplicitLifetimeArg,
        out int[] paramIndices)
    {
        paramIndices = new int[explicitCount];
        int gpIdx = 0;
        bool hasVariadic = false;

        for (int argIdx = 0; argIdx < explicitCount; argIdx++)
        {
            bool argIsLifetime = isExplicitLifetimeArg(argIdx);
            while (gpIdx < gpHandles.Count &&
                   !argIsLifetime &&
                   context.GetGenericParameterSymbol(gpHandles[gpIdx]) is { ParameterKind: GenericParameterKind.Lifetime })
            {
                gpIdx++;
            }

            if (gpIdx >= gpHandles.Count)
                return hasVariadic;

            if (context.GetGenericParameterSymbol(gpHandles[gpIdx]) is { IsVariadic: true })
                hasVariadic = true;

            paramIndices[argIdx] = gpIdx;
            if (!hasVariadic)
                gpIdx++;
        }

        return true;
    }

    /// <summary>Checks whether <paramref name="sym"/> is a function or method marked with <see cref="FunctionFlags.Literal"/>.</summary>
    private static bool HasFlagLiteral(Symbol sym) => sym switch
    {
        FunctionSymbol fn => fn.Flags.HasFlag(FunctionFlags.Literal),
        _ => false
    };

    /// <summary>Returns the diagnostic display name for a literal generic parameter kind, or <see langword="null"/> if not a literal parameter.</summary>
    private static string? GetExpectedLiteralKindName(GenericParameterKind kind) => kind switch
    {
        GenericParameterKind.Integer => "integer",
        GenericParameterKind.Float => "float",
        GenericParameterKind.Str => "string",
        GenericParameterKind.Char => "char",
        _ => null
    };

    /// <summary>Checks whether a generic parameter's literal kind matches <paramref name="litKind"/>.</summary>
    private static bool MatchesLiteralParameterKind(GenericParameterKind gpKind, CompileTimeLiteralKind litKind) => gpKind switch
    {
        GenericParameterKind.Integer => litKind == CompileTimeLiteralKind.Int,
        GenericParameterKind.Float => litKind == CompileTimeLiteralKind.Float,
        GenericParameterKind.Str => litKind == CompileTimeLiteralKind.Str,
        GenericParameterKind.Char => litKind == CompileTimeLiteralKind.Char,
        _ => false
    };

    /// <summary>
    /// Validates explicit generic argument arity, lifetime parameter kinds, and literal generic parameter kinds for a callable symbol.
    /// </summary>
    /// <param name="sym">The target callable symbol.</param>
    /// <param name="genericParams">The declared generic parameter handles.</param>
    /// <param name="argSyntaxes">The explicit generic argument syntax nodes.</param>
    /// <param name="resolvedArgs">The resolved generic argument types.</param>
    /// <param name="fallbackSyntax">Optional fallback syntax node for diagnostic spans.</param>
    private void ValidateExplicitCallableGenericArguments(
        Symbol sym,
        IReadOnlyList<SymbolHandle> genericParams,
        IReadOnlyList<TypeSyntax> argSyntaxes,
        IReadOnlyList<TypeRef> resolvedArgs,
        SyntaxNode? fallbackSyntax)
    {
        bool hasVariadic = false;
        int minRequired = 0;
        for (int i = 0; i < genericParams.Count; i++)
        {
            if (context.GetGenericParameterSymbol(genericParams[i]) is { } gp)
            {
                if (gp.IsVariadic)
                    hasVariadic = true;
                else if (gp.Syntax?.DefaultType is null && gp.ParameterKind != GenericParameterKind.Lifetime)
                    minRequired++;
            }
        }

        if ((!hasVariadic && argSyntaxes.Count > genericParams.Count) || argSyntaxes.Count < minRequired)
        {
            var errNode = argSyntaxes[0];
            context.Diagnostics.ReportGenericArityMismatch(
                errNode.GetSpan() ?? fallbackSyntax?.GetSpan() ?? default,
                sym.Name.Text,
                genericParams.Count,
                argSyntaxes.Count,
                errNode.GetSource() ?? fallbackSyntax?.GetSource());
        }

        if (TryMapExplicitCallableGenericArguments(
            genericParams,
            Math.Min(argSyntaxes.Count, resolvedArgs.Count),
            idx => argSyntaxes[idx] is LifetimeTypeSyntax,
            out var mappedIndices))
        {
            for (int i = 0; i < mappedIndices.Length; i++)
            {
                if (context.GetGenericParameterSymbol(genericParams[mappedIndices[i]]) is not { } gp)
                    continue;

                if (gp.ParameterKind == GenericParameterKind.Lifetime && resolvedArgs[i].Kind != TypeRefKind.Lifetime)
                {
                    var argNode = argSyntaxes[i];
                    context.Diagnostics.ReportInvalidLiteralGenericArgument(
                        argNode.GetSpan() ?? default,
                        sym.Name.Text,
                        gp.Name.Text,
                        "lifetime",
                        resolvedArgs[i].ToDisplayString(context),
                        argNode.GetSource());
                    continue;
                }
            }
        }
    }

    /// <summary>Reports a missing generic argument diagnostic for a literal-generic callable referenced without type arguments.</summary>
    private void ReportMissingLiteralGenericArgument(TextSpan siteSpan, Symbol callableSym, Text.SourceText? siteSource)
    {
        IReadOnlyList<SymbolHandle> gps = callableSym switch
        {
            FunctionSymbol fn => fn.GenericParameters,
            _ => []
        };
        string paramName = "v";
        foreach (var gpH in gps)
        {
            if (context.GetGenericParameterSymbol(gpH) is { } gp && GetExpectedLiteralKindName(gp.ParameterKind) is not null)
            {
                paramName = gp.Name.Text;
                break;
            }
        }

        (TextSpan? declSpan, SourceText? declSource) = ResolutionContext.GetSymbolDeclarationLocation(callableSym);
        context.Diagnostics.ReportMissingGenericArguments(
            siteSpan,
            callableSym.Name.Text,
            paramName,
            isLiteralParam: true,
            siteSource,
            declSpan,
            declSource);
    }

    /// <summary>
    /// Checks whether an inner scope is enclosed by or identical to a target outer scope.
    /// </summary>
    private static bool IsEnclosedBy(Scope? inner, Scope target)
    {
        for (var curr = inner; curr != null; curr = curr.Parent)
        {
            if (curr == target) return true;
        }
        return false;
    }

    /// <summary>
    /// Extracts the semantic <see cref="TypeRef"/> associated with a declared symbol.
    /// </summary>
    /// <param name="sym">The symbol to inspect.</param>
    /// <returns>The resolved semantic type of the symbol.</returns>
    /// <summary>Returns the shallow-resolved type of <paramref name="local"/> and marks lazy locals as used.</summary>
    private TypeRef ResolveLocalSymbolType(LocalVariableSymbol local)
    {
        if (!inference.HasActiveState)
            return local.Type;
        if (inference.TryGetLazyLocal(local, out var entry) && entry is not null)
            entry.IsUsed = true;
        return inference.ResolveShallow(local.Type);
    }

    private TypeRef GetExpressionTypeFromSymbol(Symbol sym)
    {
        if (sym is ParameterSymbol { IsAlias: true } aliasParam)
        {
            bool isDyn = aliasParam.Type.SpecialType is DynSemanticType;
            bool isExplicitDyn = aliasParam.Type.SpecialType is DynSemanticType { IsExplicitDyn: true };
            var unwrapped = TypeRef.UnwrapDyn(aliasParam.Type);
            if (unwrapped.SpecialType is ReferenceSemanticType refSem)
            {
                var aliasType = TypeRef.Alias(refSem.ElementType, isMutable: refSem.IsMutable, lifetime: refSem.Lifetime, isRValue: aliasParam.IsRValueAlias, isOut: refSem.IsOut);
                return isDyn ? TypeRef.Dyn(aliasType, isExplicitDyn: isExplicitDyn) : aliasType;
            }
        }
        return GetTypeFromSymbol(sym);
    }

    /// <summary>Returns the raw semantic <see cref="TypeRef"/> associated with <paramref name="sym"/>.</summary>
    private TypeRef GetTypeFromSymbol(Symbol sym) => sym switch
    {
        LocalVariableSymbol local => ResolveLocalSymbolType(local),
        FieldSymbol field => field.Type,
        ParameterSymbol param => param.Type,
        GlobalVariableSymbol global => global.Type,
        ConstantSymbol constant => constant.Type,
        GenericParameterSymbol gp => gp.ParameterKind switch
        {
            GenericParameterKind.Integer => TypeRef.Literal(CompileTimeLiteralKind.Int, gp.Name.Text),
            GenericParameterKind.Float => TypeRef.Literal(CompileTimeLiteralKind.Float, gp.Name.Text),
            GenericParameterKind.Str => TypeRef.Literal(CompileTimeLiteralKind.Str, gp.Name.Text),
            GenericParameterKind.Char => TypeRef.Literal(CompileTimeLiteralKind.Char, gp.Name.Text),
            GenericParameterKind.Constant => gp.ConstantType.Kind != TypeRefKind.Unresolved ? gp.ConstantType : TypeRef.Inferred,
            GenericParameterKind.Type => TypeRef.Resolved(FindHandle(gp)),
            _ => TypeRef.Unresolved
        },
        TypeSymbol typeSymbol => TypeRef.Resolved(FindHandle(typeSymbol)),
        FunctionSymbol method => method.Type != default && method.Type.Kind != TypeRefKind.Unresolved
            ? method.Type
            : (method.IsMethod && !method.Flags.HasFlag(FunctionFlags.Static)
                ? TypeRef.Method(method.ReturnType, Array.Empty<TypeRef>())
                : TypeRef.Function(method.ReturnType, Array.Empty<TypeRef>())),
        ProcMacroSymbol pm => pm.Type != default && pm.Type.Kind != TypeRefKind.Unresolved ? pm.Type : TypeRef.Function(pm.ReturnType, Array.Empty<TypeRef>()),
        PropertySymbol prop => prop.Type,
        UnionVariantSymbol uv => uv.Type,
        _ => TypeRef.Unresolved
    };

    /// <summary>
    /// Resolves the semantic type of a symbol reference handle.
    /// </summary>
    /// <param name="handle">The symbol handle to inspect.</param>
    /// <returns>The resolved semantic type, or a resolved reference type to the handle.</returns>
    private TypeRef ResolveArrayCreation(ArrayCreationExpression arrayCreation, Scope scope, SymbolHandle containingFunction)
    {
        var elemType = ResolveTypeSyntax(arrayCreation.Type, scope);
        if (!elemType.IsError && !elemType.IsSized(context))
        {
            context.Diagnostics.ReportGenericConstraintNotSized(
                arrayCreation.Type.GetSpan() ?? arrayCreation.GetSpan() ?? default,
                elemType.ToDisplayString(context),
                "T",
                arrayCreation.Size is null ? KnownIntrinsics.Slice : KnownIntrinsics.Array,
                "Sized",
                arrayCreation.GetSource());
        }

        foreach (var sz in arrayCreation.Sizes)
            ResolveExpression(sz, scope, containingFunction);

        var allocArgTypes = new List<TypeRef>();
        if (arrayCreation.AllocationArguments is { } allocArgs)
        {
            foreach (var a in allocArgs)
                allocArgTypes.Add(ResolveExpression(a, scope, containingFunction));
        }

        if (arrayCreation.Initializer is { } init)
        {
            foreach (var item in init.Expressions)
            {
                if (!elemType.IsError && !elemType.IsUnresolved && !elemType.IsInferred)
                    expectedExpressionTypes[item] = elemType;
                var itemType = ResolveExpression(item, scope, containingFunction);
                if (itemType.IsLiteral && !elemType.IsError && !elemType.IsUnresolved && !elemType.IsInferred)
                {
                    if (IsLiteralCompatibleWith(itemType, elemType))
                        CollapseExpression(item, elemType, scope, containingFunction);
                }
            }
        }

        if (arrayCreation.WithClause?.Initializer is { } withInit)
        {
            foreach (var item in withInit.Expressions)
                ResolveExpression(item, scope, containingFunction);
        }

        TypeRef targetType;
        if (arrayCreation.Sizes.Count > 0)
        {
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Array, out var arrH);
            targetType = TypeRef.Array(elemType, [.. arrayCreation.Sizes], arrH != default ? arrH : null);
        }
        else
        {
            context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.Slice, out var sliceH);
            targetType = TypeRef.Slice(elemType, 1, sliceH != default ? sliceH : null);
        }

        ResolveAllocationAndTarget(
            targetType,
            arrayCreation.AllocationArguments,
            allocArgTypes,
            arrayCreation,
            scope,
            containingFunction,
            out TypeRef allocResultType,
            out TypeRef ctorTargetType);

        if (arrayCreation.Sizes.Count > 0 && arrayCreation.Initializer is null)
            ResolveConstructorMethod(arrayCreation, null, ctorTargetType, [], scope, containingFunction);

        return allocResultType;
    }

    /// <summary>
    /// Resolves the return type of an intrinsic macro invocation (<c>quote!</c>, <c>stringify!</c>, <c>file!</c>, <c>line!</c>, <c>column!</c>, <c>compile_error!</c>, <c>compile_warning!</c>).
    /// </summary>
    /// <param name="macroInv">The macro invocation expression syntax node.</param>
    /// <param name="scope">The current lexical scope.</param>
    /// <returns>The semantic type produced by the intrinsic macro, or <see cref="TypeRef.Unresolved"/> if not an intrinsic macro.</returns>
    private TypeRef ResolveIntrinsicMacroExpression(MacroInvocationExpression macroInv, Scope scope)
    {
        Token? nameToken = macroInv.Name switch
        {
            SimpleName s => s.Name,
            QualifiedName q when q.Parts.Count > 0 && q.Parts[^1] is SimpleName sn => sn.Name,
            ScopeQualifiedName sq when sq.MemberName is SimpleName sqn => sqn.Name,
            _ => null
        };
        if (nameToken is null)
            return TypeRef.Unresolved;

        var macroSpan = nameToken.AsSpan();
        IntrinsicMacroKind kind = IntrinsicMacroKind.None;

        for (int mi = 0; mi < context.MacroSymbols.Count; mi++)
        {
            var m = context.MacroSymbols[mi];
            if (m.Name.MatchesText(macroSpan) &&
                context.DiscoveredOperators.TryGetIntrinsicMacroKind(context.MakeHandle(SymbolKind.Macro, mi), out kind))
                break;
        }
        if (kind == IntrinsicMacroKind.None)
        {
            foreach (var proj in context.ReferencedProjects)
            {
                for (int mi = 0; mi < proj.MacroSymbols.Count; mi++)
                {
                    var m = proj.MacroSymbols[mi];
                    if (m.Name.MatchesText(macroSpan) &&
                        context.DiscoveredOperators.TryGetIntrinsicMacroKind(proj.MakeHandle(SymbolKind.Macro, mi), out kind))
                        break;
                }
                if (kind != IntrinsicMacroKind.None)
                    break;
            }
        }

        switch (kind)
        {
            case IntrinsicMacroKind.Quote:
            case IntrinsicMacroKind.QuoteSpanned:
                if (context.DiscoveredIntrinsics.TryGetConst(IntrinsicConstTypeKind.TokenStream, out var tsHandle))
                    return TypeRef.Resolved(tsHandle);
                return TypeRef.Error;

            case IntrinsicMacroKind.File:
                return hStr is { } hs ? TypeRef.Reference(TypeRef.Resolved(hs), lifetime: LifetimeRef.Static) : TypeRef.Literal(CompileTimeLiteralKind.Str, "");

            case IntrinsicMacroKind.Line:
            case IntrinsicMacroKind.Column:
                return TypeRef.Literal(CompileTimeLiteralKind.Int, "0");
        }

        return TypeRef.Unresolved;
    }

    /// <summary> Resolves a prefix from-end index expression (<c>^expr</c>) into <c>Std.Index&lt;T, true&gt;</c>. </summary>
    private TypeRef ResolveFromEnd(FromEndExpression fromEnd, Scope scope, SymbolHandle containingFunction)
    {
        var operandType = ResolveExpression(fromEnd.Operand, scope, containingFunction);
        if (operandType.IsLiteral)
        {
            var target = CollapseLiteralToDefault(operandType);
            operandType = CollapseExpression(fromEnd.Operand, target, scope, containingFunction, allowDefaultUnconstrained: true);
        }

        if (TryFindIndexTypeHandle(scope, out var indexH))
        {
            return TypeRef.Generic(indexH, "Index", [operandType, TypeRef.Literal(CompileTimeLiteralKind.Bool, "true")]);
        }

        return TypeRef.Error;
    }

    /// <summary> Resolves a range or unparenthesized stepping-range expression into its corresponding intrinsic range struct. </summary>
    private TypeRef ResolveRange(RangeExpression range, Scope scope, SymbolHandle containingFunction)
    {
        TypeRef? startType = range.Start is not null ? ResolveExpression(range.Start, scope, containingFunction) : null;
        TypeRef? endType = range.End is not null ? ResolveExpression(range.End, scope, containingFunction) : null;
        TypeRef? stepType = range.Step is not null ? ResolveExpression(range.Step, scope, containingFunction) : null;

        // If one side is concrete (e.g. `1..^1` or `^5..^1`), unwrap Index<T, _> to infer the sibling literal type.
        TypeRef? hintType = null;
        if (startType is { IsLiteral: false, IsError: false, IsUnresolved: false } st)
            hintType = UnwrapIndexInnerType(st);
        else if (endType is { IsLiteral: false, IsError: false, IsUnresolved: false } et)
            hintType = UnwrapIndexInnerType(et);
        else if (stepType is { IsLiteral: false, IsError: false, IsUnresolved: false } stp)
            hintType = stp;

        if (range.Start is not null && startType is { IsLiteral: true } sl)
        {
            var target = hintType ?? CollapseLiteralToDefault(sl);
            startType = CollapseExpression(range.Start, target, scope, containingFunction, allowDefaultUnconstrained: true);
        }
        if (range.End is not null && endType is { IsLiteral: true } el)
        {
            var target = hintType ?? CollapseLiteralToDefault(el);
            endType = CollapseExpression(range.End, target, scope, containingFunction, allowDefaultUnconstrained: true);
        }
        if (range.Step is not null && stepType is { IsLiteral: true } stpl)
        {
            var target = hintType ?? CollapseLiteralToDefault(stpl);
            stepType = CollapseExpression(range.Step, target, scope, containingFunction, allowDefaultUnconstrained: true);
        }

        if (range.HasStep)
        {
            var effStart = startType ?? endType ?? TypeRef.Error;
            var effEnd = endType ?? effStart;
            var effStep = stepType ?? effStart;
            var stepKind = (range.IsInclusive, range.IsChecked) switch
            {
                (true, true) => IntrinsicTypeKind.CheckedSteppingRangeInclusive,
                (false, true) => IntrinsicTypeKind.CheckedSteppingRange,
                (true, false) => IntrinsicTypeKind.SteppingRangeInclusive,
                (false, false) => IntrinsicTypeKind.SteppingRange
            };
            if (context.DiscoveredIntrinsics.TryGet(stepKind, out var stepH))
                return TypeRef.Generic(stepH, KnownIntrinsics.GetIntrinsicTypeName(stepKind), [effStart, effEnd, effStep]);
            return TypeRef.Error;
        }

        if (startType is { } s && endType is { } e)
        {
            var kind = range.IsInclusive ? IntrinsicTypeKind.RangeInclusive : IntrinsicTypeKind.Range;
            if (context.DiscoveredIntrinsics.TryGet(kind, out var h))
                return TypeRef.Generic(h, KnownIntrinsics.GetIntrinsicTypeName(kind), [s, e]);
            return TypeRef.Error;
        }

        if (startType is { } sf)
        {
            var fromKind = (range.IsChecked, range.IsInclusive) switch
            {
                (true, true) => IntrinsicTypeKind.RangeFromCheckedInclusive,
                (true, false) => IntrinsicTypeKind.RangeFromChecked,
                _ => IntrinsicTypeKind.RangeFrom
            };
            if (context.DiscoveredIntrinsics.TryGet(fromKind, out var h))
                return TypeRef.Generic(h, KnownIntrinsics.GetIntrinsicTypeName(fromKind), [sf]);
            return TypeRef.Error;
        }

        if (endType is { } et2)
        {
            var kind = range.IsInclusive ? IntrinsicTypeKind.RangeToInclusive : IntrinsicTypeKind.RangeTo;
            if (context.DiscoveredIntrinsics.TryGet(kind, out var h))
                return TypeRef.Generic(h, KnownIntrinsics.GetIntrinsicTypeName(kind), [et2]);
            return TypeRef.Error;
        }

        if (context.DiscoveredIntrinsics.TryGet(IntrinsicTypeKind.RangeFull, out var rfH))
            return TypeRef.Resolved(rfH);

        return TypeRef.Error;
    }

    /// <summary> Locates the non-intrinsic <c>Std.Index&lt;T, FromEnd&gt;</c> struct handle in the current compilation or referenced modules. </summary>
    private bool TryFindIndexTypeHandle(Scope scope, out SymbolHandle handle)
    {
        var candidates = scope.ResolveType(new SymbolName(new SymbolPart("Index")));
        foreach (var (h, sym) in candidates)
        {
            if (sym is TypeSymbol ts && ts.GenericParameters.Count == 2)
            {
                handle = h;
                return true;
            }
        }

        foreach (var mod in context.GetGlobalModules())
        {
            for (int ti = 0; ti < mod.TypeSymbols.Count; ti++)
            {
                var ts = mod.TypeSymbols[ti];
                if (ts.Name.Text == "Index" && ts.GenericParameters.Count == 2)
                {
                    handle = mod.MakeHandle(EishoCodec.TableId.TypeDef, ti);
                    return true;
                }
            }
        }

        handle = default;
        return false;
    }

    /// <summary> If <paramref name="type"/> is <c>Index&lt;T, _&gt;</c>, returns <c>T</c>; otherwise returns <paramref name="type"/>. </summary>
    private TypeRef UnwrapIndexInnerType(TypeRef type)
    {
        if (type.SpecialType is GenericSemanticType gst &&
            gst.TypeArguments.Count == 2 &&
            type.Handle is { } h &&
            context.GetTypeSymbol(context.UnwrapAlias(h)) is { Name.Text: "Index" })
        {
            return gst.TypeArguments[0];
        }
        return type;
    }

    /// <summary> Determines whether <paramref name="type"/> is one of the intrinsic range structs implementing <c>RangeBounds</c>. </summary>
    private bool TryGetRangeIntrinsicKind(TypeRef type, out IntrinsicTypeKind kind)
    {
        if (type.Handle is { } h && context.DiscoveredIntrinsics.TryGetKind(context.UnwrapAlias(h), out kind) &&
            kind is IntrinsicTypeKind.Range or IntrinsicTypeKind.RangeInclusive
                or IntrinsicTypeKind.RangeFrom or IntrinsicTypeKind.RangeFromChecked or IntrinsicTypeKind.RangeFromCheckedInclusive
                or IntrinsicTypeKind.RangeTo or IntrinsicTypeKind.RangeToInclusive or IntrinsicTypeKind.RangeFull)
        {
            return true;
        }
        kind = IntrinsicTypeKind.None;
        return false;
    }

    /// <summary> Determines whether <paramref name="type"/> is a stepped range struct (not valid for contiguous slicing). </summary>
    private bool IsSteppingRangeType(TypeRef type)
    {
        if (type.Handle is { } h)
        {
            var uh = context.UnwrapAlias(h);
            if (context.DiscoveredIntrinsics.TryGetKind(uh, out var kind) &&
                kind is IntrinsicTypeKind.SteppingRange or IntrinsicTypeKind.SteppingRangeInclusive
                    or IntrinsicTypeKind.CheckedSteppingRange or IntrinsicTypeKind.CheckedSteppingRangeInclusive)
                return true;
            if (context.GetTypeSymbol(uh) is { Name.Text: "SteppingRangeFrom" })
                return true;
        }
        return false;
    }

    private TypeRef ResolveAwait(AwaitExpression awaitExpr, Scope scope, SymbolHandle containingFunction)
    {
        var enclosingFn = context.GetFunctionSymbol(containingFunction);
        if (enclosingFn is null || !enclosingFn.Flags.HasFlag(FunctionFlags.Async))
        {
            context.Diagnostics.ReportAwaitOutsideAsync(
                awaitExpr.AwaitKeyword.Span,
                "await",
                awaitExpr.GetSource());
        }

        var operandType = ResolveExpression(awaitExpr.Operand, scope, containingFunction);
        if (operandType.IsError || operandType.IsUnresolved)
            return operandType;

        if (TryExtractAsyncTraitTypeArg(operandType, IntrinsicTypeKind.Future, out var outputType))
            return outputType;

        context.Diagnostics.ReportAwaitRequiresFuture(
            awaitExpr.Operand.GetSpan() ?? awaitExpr.AwaitKeyword.Span,
            operandType.ToDisplayString(context),
            awaitExpr.GetSource());
        return TypeRef.Error;
    }

    private bool TryExtractAsyncTraitTypeArg(TypeRef targetType, IntrinsicTypeKind traitKind, out TypeRef typeArg)
    {
        typeArg = TypeRef.Unresolved;
        if (!context.DiscoveredIntrinsics.TryGet(traitKind, out var requiredTraitH) || requiredTraitH == default)
            return false;
        requiredTraitH = context.UnwrapAlias(requiredTraitH);

        var unwrapped = TypeRef.UnwrapDyn(targetType);
        while (unwrapped.SpecialType is AliasSemanticType or ReferenceSemanticType or OpaqueSemanticType)
        {
            unwrapped = unwrapped.SpecialType switch
            {
                AliasSemanticType al => al.TargetType,
                ReferenceSemanticType rf => rf.ElementType,
                OpaqueSemanticType op => op.TargetTrait,
                _ => unwrapped
            };
        }

        if (unwrapped.Handle is not { } rawH)
            return false;

        var uH = context.UnwrapAlias(rawH);
        var sym = context.GetTypeSymbol(uH);
        if (sym is null)
            return false;

        bool MatchTrait(TypeRef candidate, Dictionary<SymbolHandle, TypeRef>? subst, out TypeRef arg)
        {
            arg = TypeRef.Unresolved;
            if (candidate.Handle is not { } ch)
                return false;
            var cu = context.UnwrapAlias(ch);
            if (cu == requiredTraitH)
            {
                if (candidate.SpecialType is GenericSemanticType cg && cg.TypeArguments.Count >= 1)
                {
                    arg = subst is { Count: > 0 } ? cg.TypeArguments[0].Substitute(subst, context: context) : cg.TypeArguments[0];
                    return true;
                }
                arg = TypeRef.EmptyTuple;
                return true;
            }
            return false;
        }

        Dictionary<SymbolHandle, TypeRef>? ownerSubst = null;
        if (unwrapped.SpecialType is GenericSemanticType uGen && sym.GenericParameters.Count == uGen.TypeArguments.Count)
        {
            ownerSubst = new Dictionary<SymbolHandle, TypeRef>(sym.GenericParameters.Count);
            for (int i = 0; i < sym.GenericParameters.Count; i++)
                ownerSubst[sym.GenericParameters[i]] = uGen.TypeArguments[i];
        }

        if (MatchTrait(unwrapped, ownerSubst, out typeArg))
            return true;

        for (int i = 0; i < sym.BaseTypes.Count; i++)
        {
            if (MatchTrait(sym.BaseTypes[i], ownerSubst, out typeArg))
                return true;
        }

        foreach (var ext in context.ExtensionSymbols)
        {
            if (ext.TargetTypeHandle is not { } eth || context.UnwrapAlias(eth) != uH)
                continue;
            for (int i = 0; i < ext.BaseTraits.Count; i++)
            {
                if (MatchTrait(ext.BaseTraits[i], ownerSubst, out typeArg))
                    return true;
            }
        }

        return false;
    }

    /// <summary>Resolves the semantic <see cref="TypeRef"/> for <paramref name="handle"/> from its symbol, or returns a resolved reference to <paramref name="handle"/>.</summary>
    private TypeRef GetTypeFromHandle(SymbolHandle handle)
    {
        var sym = context.GetSymbol(handle);
        return sym is not null ? GetTypeFromSymbol(sym) : TypeRef.Resolved(handle);
    }

}
