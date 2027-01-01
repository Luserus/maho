using System;
using System.Collections.Generic;
using Maho.Text;

namespace Maho.Syntax;

internal sealed partial class Parser
{
    /// <summary> Parses a top-level declaration after leading attributes and modifiers. </summary>
    private TopLevelDeclaration ParseTopLevelDeclaration(bool topLevelStatementsEnabled)
    {
        IReadOnlyList<AttributeListSyntax> attributes = ParseAttributeLists();
        var modifiers = ParseModifiers();

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Literal)
            return new TopLevelFunctionDeclaration(ParseLiteralFunctionDeclaration(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Macro)
            return new TopLevelMacroDeclaration(ParseMacroDeclaration(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.ProcMacro)
            return new TopLevelProcMacroDeclaration(ParseProcMacroDeclaration(attributes, modifiers));
        else if (CurrentToken.Kind is TokenKind.Dollar)
            return ParseTopLevelMacroInvocationDeclaration();
        else if (CurrentToken.Kind is TokenKind.LeftBrace)
            return ParseTopLevelBlock(null, topLevelStatementsEnabled);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Attribute)
            return ParseTopLevelAttributeDeclaration(attributes, modifiers);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Extension)
            return new TopLevelExtensionDeclaration(ParseExtensionDeclaration(attributes, modifiers));
        else if (IsCurrentTokenTypeDeclarationStart)
            return ParseTopLevelTypeDeclaration(attributes, modifiers);
        else if (IsAliasDeclarationStart())
            return ParseTopLevelAliasDeclaration(attributes, modifiers);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Func && Peek().Kind is not TokenKind.LeftParen)
            return new TopLevelFunctionDeclaration(ParseFunction(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && Peek().Kind is not TokenKind.LeftBrace && Peek().MatchingKind is not (MatchingKeywordKind.If or MatchingKeywordKind.For))
            return ParseTopLevelConstantDeclaration(attributes, modifiers);
        else if (IsTopLevelPropertyDeclarationStart())
            return ParseTopLevelPropertyDeclaration(attributes, modifiers);
        else
            return ParseTopLevelVariableDeclaration(attributes, modifiers);
    }

    /// <summary> Parses a <c>namespace</c> declaration and its empty or block body. </summary>
    private NamespaceDeclaration ParseNamespaceDeclaration(bool topLevelStatementsEnabled)
    {
        var keyword = Consume();
        var name = ParseNamedSyntax(allowQualified: true, allowGenericName: false);
        var body = ParseNamespaceBody(topLevelStatementsEnabled);

        return new NamespaceDeclaration(keyword, name, body);
    }

    /// <summary> Parses a type alias or associated type declaration with optional attributes, modifiers, and generic constraints. </summary>
    private AliasDeclaration ParseAliasDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null)
    {
        Token keyword = Consume();
        NamedSyntax name = ParseNamedSyntax(allowQualified: true, allowGenericName: true);
        TypeBaseClause? bounds = CurrentToken.Kind is TokenKind.Colon && !LooksLikeColonColonAt(0)
            ? ParseTypeBaseClause()
            : null;
        List<TypeConstraintClause> constraints = [];

        while (CurrentToken.MatchingKind is MatchingKeywordKind.Where)
            constraints.Add(ParseTypeConstraintClause());

        Token? equals = null;
        TypeSyntax? target = null;
        if (CurrentToken.Kind is TokenKind.Equals)
        {
            equals = Consume();
            target = ParseTypeSyntax();
        }
        else if (bounds is null && constraints.Count == 0 && CurrentToken.Kind is not TokenKind.Semicolon)
        {
            equals = ExpectToken(TokenKind.Equals, "'='", "after the alias name or constraints");
            target = ParseTypeSyntax();
        }

        Token semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the alias target", MissingTokenAnchor.AfterPrevious);

        return new AliasDeclaration(keyword, name, constraints, equals, target, semicolon, attributes, modifiers, bounds);
    }

    /// <summary> Parses a top-level alias declaration. </summary>
    private TopLevelAliasDeclaration ParseTopLevelAliasDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null) =>
        new(ParseAliasDeclaration(attributes, modifiers));
    /// <summary> Parses a member alias declaration inside a type or extension. </summary>
    private MemberAliasDeclaration ParseMemberAliasDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null) =>
        new(ParseAliasDeclaration(attributes, modifiers));
    /// <summary> Parses a local alias declaration inside a block or function body. </summary>
    private LocalAliasDeclaration ParseLocalAliasDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null) =>
        new(ParseAliasDeclaration(attributes, modifiers));

    /// <summary> Parses either a semicolon-terminated or braced namespace body. </summary>
    private NamespaceBody ParseNamespaceBody(bool topLevelStatementsEnabled)
    {
        if (CurrentToken.Kind is TokenKind.Semicolon)
            return new NamespaceEmptyBody(Consume());
        else
            return ParseNamespaceBlockBody(topLevelStatementsEnabled);
    }

    /// <summary> Parses a braced namespace body containing directives and top-level members. </summary>
    private NamespaceBlockBody ParseNamespaceBlockBody(bool topLevelStatementsEnabled)
    {
        var openBrace = Consume();
        var directives = new List<Directive>();
        var members = new List<TopLevel>();

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            if (IsExternUsingDirective())
            {
                directives.Add(ParseExternUsingDirective());
                continue;
            }
            if (IsUsingDirective())
            {
                directives.Add(ParseUsingDirective());
                continue;
            }

            var start = current;
            var member = ParseTopLevel(topLevelStatementsEnabled);
            members.Add(member);
            RecoverTopLevelIfStalled(start);
        }
        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the namespace body");

        return new NamespaceBlockBody(openBrace, directives, members, closeBrace);
    }

    /// <summary>
    /// Parses a class, struct, trait, enum, or union declaration, including bases, constraints, and body.
    /// </summary>
    private TypeDeclaration ParseType(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var keyword = Consume();

        var kind = keyword.MatchingKind switch
        {
            MatchingKeywordKind.Class => TypeKind.Class,
            MatchingKeywordKind.Struct => TypeKind.Struct,
            MatchingKeywordKind.Trait => TypeKind.Trait,
            MatchingKeywordKind.Enum => TypeKind.Enum,
            MatchingKeywordKind.Union => TypeKind.Union,
            _ => throw new InvalidOperationException("Unhandeled case")
        };

        var name = ParseNamedSyntax(allowQualified: true, allowGenericQualifiedParts: false, validateDeclarationName: true);
        TypeSyntax? discriminantType = null;

        if (kind == TypeKind.Enum && CurrentToken.MatchingKind is MatchingKeywordKind.With)
        {
            Consume(); // consume 'with'
            discriminantType = ParseTypeSyntax();
        }

        TypeBaseClause? baseClause = null;

        if (CurrentToken.Kind is TokenKind.Colon)
            baseClause = ParseTypeBaseClause();

        List<TypeConstraintClause> constraints = [];

        while (CurrentToken.MatchingKind is MatchingKeywordKind.Where)
            constraints.Add(ParseTypeConstraintClause());

        bool previousInReceiver = inReceiverFunction;
        bool previousInConstType = inConstType;
        inReceiverFunction = false;
        inConstType = HasConstModifier(modifiers);
        TypeBody body;
        try
        {
            if (CurrentToken.Kind is TokenKind.LeftBrace or TokenKind.Semicolon ||
                TrySkipMalformedHeaderBeforeBody("a type body", "after the type declaration"))
            {
                body = CurrentToken.Kind is TokenKind.LeftBrace
                    ? kind switch
                    {
                        TypeKind.Enum => ParseEnumTypeBlockBody(),
                        TypeKind.Union => ParseUnionTypeBlockBody(),
                        _ => ParseTypeBlockBody()
                    }
                    : ParseTypeEmptyBody();
            }
            else
            {
                body = new TypeEmptyBody(CreateMissingToken());
            }
        }
        finally
        {
            inReceiverFunction = previousInReceiver;
            inConstType = previousInConstType;
        }

        return new TypeDeclaration(attributes, modifiers, keyword, kind, name, baseClause, constraints, body, discriminantType);
    }

    /// <summary> Parses every bracketed attribute list attached to the current declaration. </summary>
    private IReadOnlyList<AttributeListSyntax> ParseAttributeLists()
    {
        List<AttributeListSyntax> attributes = [];

        while (IsCurrentTokenAttributeListStart)
            attributes.Add(ParseAttributeList());

        return attributes;
    }

    /// <summary> Parses one bracketed attribute list with an optional <c>module:</c> or <c>field:</c> target specifier. </summary>
    private AttributeListSyntax ParseAttributeList()
    {
        Token openBracket = Consume();
        Token? targetToken = null;
        Token? colonToken = null;
        if (CurrentToken.Kind is TokenKind.Identifier &&
            (CurrentToken.Matches("module"u8) || CurrentToken.Matches("field"u8)) &&
            Peek().Kind is TokenKind.Colon)
        {
            targetToken = Consume();
            colonToken = Consume();
        }

        List<SyntaxNode> nodesAndSeparators = [];

        while (CurrentToken.Kind is not TokenKind.RightBracket and not TokenKind.EndToken)
        {
            nodesAndSeparators.Add(ParseAttributeApplication());

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        Token closeBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close the attribute list");
        return new AttributeListSyntax(openBracket, new SeparatedSyntaxList<AttributeApplication>(nodesAndSeparators), closeBracket, targetToken, colonToken);
    }

    /// <summary> Parses one attribute application, including any constructor arguments. </summary>
    private AttributeApplication ParseAttributeApplication()
    {
        Token? dollarToken = null;
        if (CurrentToken.Kind is TokenKind.Dollar)
        {
            containsMacroSyntax = true;
            dollarToken = Consume();
        }

        NamedSyntax name = ParseNamedSyntax(allowQualified: true);

        if (CurrentToken.Kind is not TokenKind.LeftParen)
            return new AttributeApplication(dollarToken, name, openParen: null, new SeparatedSyntaxList<Expression>([]), closeParen: null);

        Token openParen = Consume();
        SeparatedSyntaxList<Expression> arguments = ParseExpressionArgumentList();
        Token closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the attribute argument list");

        return new AttributeApplication(dollarToken, name, openParen, arguments, closeParen);
    }

    /// <summary> Parses a <c>: Base1, Base2</c> inheritance or trait implementation clause. </summary>
    private TypeBaseClause ParseTypeBaseClause()
    {
        var colon = Consume();
        List<SyntaxNode> nodesAndSeparators = new(3);

        while (CurrentToken.Kind is not TokenKind.LeftBrace and not TokenKind.Semicolon and not TokenKind.EndToken && CurrentToken.MatchingKind is not MatchingKeywordKind.Where)
        {
            Token? visibilityModifier = null;
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or MatchingKeywordKind.Internal or MatchingKeywordKind.Protected)
            {
                visibilityModifier = Consume();
            }

            Token? unsafeModifier = null;
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Unsafe)
            {
                unsafeModifier = Consume();
            }

            Token? polarityToken = null;
            var polarity = EishoCodec.TraitBoundPolarity.Positive;
            if (CurrentToken.Kind is TokenKind.ExclamationMark or TokenKind.QuestionMark)
            {
                polarityToken = Consume();
                polarity = polarityToken.Kind == TokenKind.ExclamationMark
                    ? EishoCodec.TraitBoundPolarity.Negative
                    : EishoCodec.TraitBoundPolarity.Relaxed;

                while (CurrentToken.Kind is TokenKind.ExclamationMark or TokenKind.QuestionMark)
                {
                    var dup = Consume();
                    diagnostics.ReportUnexpectedToken(dup.Span, GetTokenDisplay(dup), dup.Source);
                }

                if (polarity == EishoCodec.TraitBoundPolarity.Relaxed)
                {
                    diagnostics.ReportUnexpectedToken(polarityToken.Span, GetTokenDisplay(polarityToken), polarityToken.Source);
                }
            }

            if (CurrentToken.Kind is not TokenKind.Identifier)
            {
                diagnostics.ReportExpectedIdentifier(CurrentToken.Span, GetTokenDisplay(CurrentToken), "for the type");
                break;
            }

            TypeSyntax type = ParseTypeSyntax();
            nodesAndSeparators.Add(new BaseTypeItemSyntax(visibilityModifier, type, polarityToken, polarity, unsafeModifier));

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        var baseTypes = new SeparatedSyntaxList<BaseTypeItemSyntax>(nodesAndSeparators);

        return new TypeBaseClause(colon, baseTypes);
    }

    /// <summary> Parses a <c>where T : ...</c> type/lifetime constraint clause, a <c>where A.Item is B.Item</c> type-equality clause, or a <c>where N >= 0</c> value constraint clause. </summary>
    private TypeConstraintClause ParseTypeConstraintClause()
    {
        var whereKeyword = Consume();

        if (CurrentToken.Kind is not TokenKind.Lifetime && TokenAt(current + 1).Kind is not TokenKind.Colon)
        {
            if (IsTopLevelTypeEqualityClause())
            {
                var left = ParseTypeSyntax();
                var isKw = Consume();
                var right = ParseTypeSyntax();
                return new TypeConstraintClause(whereKeyword, null, null, new SeparatedSyntaxList<TypeConstraint>([new TypeEqualityConstraint(left, isKw, right)]));
            }

            var expr = ParseExpression();
            return new TypeConstraintClause(whereKeyword, null, null, new SeparatedSyntaxList<TypeConstraint>([new ValueConstraint(expr)]));
        }

        var typeToken = CurrentToken.Kind is TokenKind.Lifetime
            ? Consume()
            : ExpectIdentifierToken("for constraint type");
        var type = new SimpleName(typeToken);
        var colon = ExpectToken(TokenKind.Colon, "':'", "after the type");

        List<SyntaxNode> nodesAndSeparators = [];

        while (CurrentToken.Kind is not TokenKind.LeftBrace and not TokenKind.Semicolon and not TokenKind.Equals and not TokenKind.EqualsGreaterThan and not TokenKind.EndToken &&
               CurrentToken.MatchingKind is not MatchingKeywordKind.Where)
        {
            var constraint = ParseTypeConstraint();
            nodesAndSeparators.Add(constraint);

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        var typeConstraints = new SeparatedSyntaxList<TypeConstraint>(nodesAndSeparators);

        return new TypeConstraintClause(whereKeyword, type, colon, typeConstraints);
    }

    /// <summary>Returns true if the current <c>where</c> clause has a top-level <c>Type is Type</c> equality constraint.</summary>
    private bool IsTopLevelTypeEqualityClause()
    {
        int i = current;
        int paren = 0;
        int bracket = 0;
        while (true)
        {
            var tok = TokenAt(i);
            if (tok.Kind is TokenKind.EndToken or TokenKind.Semicolon or TokenKind.LeftBrace or TokenKind.Equals or TokenKind.EqualsGreaterThan or TokenKind.Comma)
                return false;
            if (tok.MatchingKind is MatchingKeywordKind.Where)
                return false;
            if (tok.Kind is TokenKind.LeftParen) { paren++; i++; continue; }
            if (tok.Kind is TokenKind.RightParen) { if (paren > 0) paren--; i++; continue; }
            if (tok.Kind is TokenKind.LeftBracket) { bracket++; i++; continue; }
            if (tok.Kind is TokenKind.RightBracket) { if (bracket > 0) bracket--; i++; continue; }
            if (paren == 0 && bracket == 0)
            {
                if (tok.Kind is TokenKind.EqualsEquals or TokenKind.ExclamationEquals or TokenKind.LessThanEquals or TokenKind.GreaterThanEquals)
                    return false;
                if (tok.MatchingKind is MatchingKeywordKind.Is)
                    return i > current;
            }
            i++;
        }
    }

    /// <summary> Parses a single lifetime or type constraint item (with optional <c>?</c> or <c>!</c> polarity) within a <c>where</c> clause. </summary>
    private TypeConstraint ParseTypeConstraint()
    {
        if (CurrentToken.Kind is TokenKind.Lifetime)
            return new LifetimeConstraint(Consume());

        Token? polarityToken = null;
        var polarity = EishoCodec.TraitBoundPolarity.Positive;
        if (CurrentToken.Kind is TokenKind.QuestionMark or TokenKind.ExclamationMark)
        {
            polarityToken = Consume();
            polarity = polarityToken.Kind == TokenKind.QuestionMark
                ? EishoCodec.TraitBoundPolarity.Relaxed
                : EishoCodec.TraitBoundPolarity.Negative;

            while (CurrentToken.Kind is TokenKind.QuestionMark or TokenKind.ExclamationMark)
            {
                var dup = Consume();
                diagnostics.ReportUnexpectedToken(dup.Span, GetTokenDisplay(dup), dup.Source);
            }
        }

        return new TypeTypeConstraint(ParseTypeSyntax(), polarityToken, polarity);
    }

    /// <summary> Parses a constructor <c>: BaseType(args)</c> base initializer clause. </summary>
    private BaseInitializerClause ParseBaseInitializerClause()
    {
        var colon = Consume();
        var nodesAndSeparators = new List<SyntaxNode>();

        while (CurrentToken.Kind is not TokenKind.LeftBrace and not TokenKind.Semicolon and not TokenKind.EndToken &&
               CurrentToken.MatchingKind is not MatchingKeywordKind.Where)
        {
            var baseType = ParseTypeSyntax();
            var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after base type in initializer");
            var arguments = ParseExpressionArgumentList();
            var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close base initializer argument list");

            nodesAndSeparators.Add(new BaseInitializer(baseType, openParen, arguments, closeParen));

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        return new BaseInitializerClause(colon, new SeparatedSyntaxList<BaseInitializer>(nodesAndSeparators));
    }

    /// <summary> Parses a braced type or extension body containing member declarations. </summary>
    private TypeBlockBody ParseTypeBlockBody()
    {
        var openBrace = Consume();
        var members = new List<Member>(8);

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            var start = current;
            var member = ParseMember();
            members.Add(member);
            RecoverMemberIfStalled(start);
        }

        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the type body");

        return new TypeBlockBody(openBrace, members, closeBrace);
    }

    /// <summary> Parses a semicolon-terminated empty type body. </summary>
    private TypeEmptyBody ParseTypeEmptyBody() => new TypeEmptyBody(Consume());

    /// <summary>
    /// Parses an enum body containing unit, tuple, or struct variants followed by optional enum members.
    /// </summary>
    private TypeEnumBody ParseEnumTypeBlockBody()
    {
        var openBrace = Consume();
        var variants = new List<EnumVariant>();
        var members = new List<Member>();
        IReadOnlyList<AttributeListSyntax>? pendingMemberAttributes = null;

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            if (IsCurrentTokenModifier || LooksLikeEnumMemberDeclaration())
                break;

            var variantAttrs = ParseAttributeLists();
            if (IsCurrentTokenModifier || LooksLikeEnumMemberDeclaration() || CurrentToken.Kind is not TokenKind.Identifier)
            {
                pendingMemberAttributes = variantAttrs;
                break;
            }

            var variantName = ParseNamedSyntax();
            EnumVariant variant;

            if (CurrentToken.Kind is TokenKind.LeftParen)
            {
                var openParen = Consume();
                var parameters = ParseParameterList();
                var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the tuple variant parameters");
                Token? equalsToken = null;
                Expression? explicitValue = null;
                if (CurrentToken.Kind is TokenKind.Equals)
                {
                    equalsToken = Consume();
                    explicitValue = ParseExpression();
                }
                variant = new EnumTupleVariant(variantAttrs, variantName, openParen, parameters, closeParen, equalsToken, explicitValue);
            }
            else if (CurrentToken.Kind is TokenKind.LeftBrace)
            {
                var openVariantBrace = Consume();
                var fields = new List<MemberFieldDeclaration>();
                while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
                {
                    int fieldStart = current;
                    var fieldAttrs = ParseAttributeLists();
                    var fieldModifiers = ParseModifiers();
                    var fieldName = ParseNamedSyntax(validateDeclarationName: true);
                    var fieldColon = ExpectToken(TokenKind.Colon, "':'", "after struct variant field name");
                    var fieldType = ParseTypeSyntax();
                    var semicolon = ExpectToken(TokenKind.Semicolon, ";", "after struct variant field");
                    fields.Add(new MemberFieldDeclaration(new VariableDeclaration(fieldAttrs, fieldModifiers, fieldType, new VariableDeclarator(fieldName, null), colonToken: fieldColon), semicolon));
                    if (current == fieldStart && CurrentToken.Kind is not TokenKind.EndToken)
                        Consume();
                }
                var closeVariantBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close struct variant body");
                Token? equalsToken = null;
                Expression? explicitValue = null;
                if (CurrentToken.Kind is TokenKind.Equals)
                {
                    equalsToken = Consume();
                    explicitValue = ParseExpression();
                }
                variant = new EnumStructVariant(variantAttrs, variantName, openVariantBrace, fields, closeVariantBrace, equalsToken, explicitValue);
            }
            else
            {
                Token? equalsToken = null;
                Expression? explicitValue = null;
                if (CurrentToken.Kind is TokenKind.Equals)
                {
                    equalsToken = Consume();
                    explicitValue = ParseExpression();
                }
                variant = new EnumUnitVariant(variantAttrs, variantName, equalsToken, explicitValue);
            }

            variants.Add(variant);

            if (CurrentToken.Kind is TokenKind.Comma)
                Consume();
            else if (CurrentToken.Kind is TokenKind.Semicolon)
                Consume();
        }

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            var start = current;
            var member = ParseMember(pendingMemberAttributes);
            pendingMemberAttributes = null;
            members.Add(member);
            RecoverMemberIfStalled(start);
        }

        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the enum body");
        return new TypeEnumBody(openBrace, variants, members, closeBrace);
    }

    /// <summary>
    /// Returns whether the current token begins a member declaration rather than an enum variant.
    /// </summary>
    private bool LooksLikeEnumMemberDeclaration()
    {
        if (IsCurrentTokenModifier || IsUnionMemberKeywordStart())
            return true;

        if (CurrentToken.Kind is TokenKind.Identifier && Peek().Kind is TokenKind.Colon && !LooksLikeColonColonAt(1))
            return true;

        return LooksLikePropertyAfterModifiersAt(current);
    }

    private bool IsUnionMemberKeywordStart() =>
        CurrentToken.MatchingKind is MatchingKeywordKind.Func or MatchingKeywordKind.Let or
        MatchingKeywordKind.Const or MatchingKeywordKind.Struct or MatchingKeywordKind.Class or
        MatchingKeywordKind.Enum or MatchingKeywordKind.Union or MatchingKeywordKind.Trait or
        MatchingKeywordKind.Type or MatchingKeywordKind.Using or MatchingKeywordKind.Macro or
        MatchingKeywordKind.ProcMacro or MatchingKeywordKind.Literal or MatchingKeywordKind.Attribute;

    /// <summary> Parses a braced nominal <c>union</c> body with comma-separated <c>name: Type</c> variants terminated by <c>;</c> before members. </summary>
    private TypeUnionBody ParseUnionTypeBlockBody()
    {
        var openBrace = Consume();
        var variants = new List<UnionVariantDeclaration>();
        var members = new List<Member>();
        IReadOnlyList<AttributeListSyntax>? pendingMemberAttributes = null;

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            if (CurrentToken.Kind is TokenKind.Semicolon)
            {
                Consume();
                break;
            }

            if (CurrentToken.Kind is TokenKind.LeftBrace or TokenKind.Dollar ||
                IsCurrentTokenModifier ||
                IsUnionMemberKeywordStart())
            {
                break;
            }

            var variantAttrs = ParseAttributeLists();
            if (CurrentToken.Kind is TokenKind.LeftBrace or TokenKind.Dollar ||
                IsCurrentTokenModifier ||
                IsUnionMemberKeywordStart() ||
                CurrentToken.Kind is not TokenKind.Identifier)
            {
                pendingMemberAttributes = variantAttrs;
                break;
            }

            var variantModifiers = Array.Empty<Token>();
            var variantName = CanBeDeclaredIdentifier(CurrentToken.MatchingKind)
                ? Consume()
                : ExpectIdentifierToken("for the union variant name", validateDeclarationName: true);
            var colonToken = ExpectToken(TokenKind.Colon, "':'", "after union variant name");
            var variantType = ParseTypeSyntax();

            Token terminatorToken;
            bool endVariantSection = false;
            if (CurrentToken.Kind is TokenKind.Comma)
            {
                terminatorToken = Consume();
            }
            else if (CurrentToken.Kind is TokenKind.Semicolon)
            {
                terminatorToken = Consume();
                endVariantSection = true;
            }
            else if (CurrentToken.Kind is TokenKind.RightBrace)
            {
                terminatorToken = CreateMissingToken();
                endVariantSection = true;
            }
            else
            {
                diagnostics.ReportExpectedToken(CurrentToken.Span, "',' or ';'", GetTokenDisplay(CurrentToken), "after union variant declaration");
                terminatorToken = CreateMissingToken();
                if (IsUnionMemberKeywordStart() || IsCurrentTokenModifier)
                    endVariantSection = true;
            }

            variants.Add(new UnionVariantDeclaration(variantAttrs, variantModifiers, variantName, colonToken, variantType, terminatorToken));
            if (endVariantSection)
                break;
        }

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            var start = current;
            var member = ParseMember(pendingMemberAttributes);
            pendingMemberAttributes = null;
            members.Add(member);
            RecoverMemberIfStalled(start);
        }

        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the union body");
        return new TypeUnionBody(openBrace, variants, members, closeBrace);
    }


    /// <summary> Parses a top-level <c>attribute</c> declaration terminated by a semicolon. </summary>
    private TopLevelAttributeDeclaration ParseTopLevelAttributeDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var attribute = ParseAttributeSignature(attributes, modifiers);
        var semicolon = ExpectToken(TokenKind.Semicolon, ";", "after the top level attribute definition", MissingTokenAnchor.AfterPrevious);

        return new TopLevelAttributeDeclaration(attribute, semicolon);
    }

    /// <summary> Parses a top-level type declaration. </summary>
    private TopLevelTypeDeclaration ParseTopLevelTypeDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var type = ParseType(attributes, modifiers);
        return new TopLevelTypeDeclaration(type);
    }

    /// <summary>
    /// Parses an <c>extension</c> declaration with optional generic parameters, base clause, constraints, and body.
    /// </summary>
    private ExtensionDeclaration ParseExtensionDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var keyword = Consume();

        Token? lessThan = null;
        SeparatedSyntaxList<GenericParameterSyntax>? genericParameters = null;
        Token? greaterThan = null;

        if (CurrentToken.Kind is TokenKind.LessThanSign && LooksLikeGenericParameters(fromLookahead: false).Success)
        {
            lessThan = Consume();
            genericParameters = ParseGenericParameterList();
            greaterThan = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close the generic parameter list");
        }

        TypeSyntax targetType = ParseTypeSyntax();

        TypeBaseClause? baseClause = null;
        if (CurrentToken.Kind is TokenKind.Colon)
            baseClause = ParseTypeBaseClause();

        List<TypeConstraintClause> constraints = [];
        while (CurrentToken.MatchingKind is MatchingKeywordKind.Where)
            constraints.Add(ParseTypeConstraintClause());

        TypeBody body;
        if (CurrentToken.Kind is TokenKind.LeftBrace or TokenKind.Semicolon ||
            TrySkipMalformedHeaderBeforeBody("an extension body", "after the extension declaration"))
        {
            body = CurrentToken.Kind is TokenKind.LeftBrace
                ? ParseTypeBlockBody()
                : ParseTypeEmptyBody();
        }
        else
        {
            body = new TypeEmptyBody(CreateMissingToken());
        }

        return new ExtensionDeclaration(attributes, modifiers, keyword, lessThan, genericParameters, greaterThan, targetType, baseClause, constraints, body);
    }

    /// <summary> Parses a braced top-level modifier/declaration block. </summary>
    private TopLevelBlockDeclaration ParseTopLevelBlock(Token? attachedKeyword, bool topLevelStatementsEnabled)
    {
        var openBrace = Consume();
        var members = new List<TopLevel>();

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            var start = current;
            var member = ParseTopLevel(topLevelStatementsEnabled);
            members.Add(member);
            RecoverTopLevelIfStalled(start);
        }
        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the top-level block");

        return new TopLevelBlockDeclaration(attachedKeyword, openBrace, members, closeBrace);
    }

    /// <summary> Parses a braced top-level block using the first modifier as the attached keyword. </summary>
    private TopLevelBlockDeclaration ParseTopLevelBlock(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers, bool topLevelStatementsEnabled)
    {
        Token? attached = modifiers.Count > 0 ? modifiers[0] : null;
        return ParseTopLevelBlock(attached, topLevelStatementsEnabled);
    }

    /// <summary> Checks whether the upcoming tokens form a top-level property declaration (<c>Name[&lt;...&gt;]: Type ({ ... } | =&gt; ...)</c>). </summary>
    private bool IsTopLevelPropertyDeclarationStart()
    {
        if (CurrentToken.Kind is not TokenKind.Identifier ||
            CurrentToken.MatchingKind is MatchingKeywordKind.Let or MatchingKeywordKind.Mut or
                MatchingKeywordKind.If or MatchingKeywordKind.Else or MatchingKeywordKind.While or
                MatchingKeywordKind.For or MatchingKeywordKind.Match or MatchingKeywordKind.Return or
                MatchingKeywordKind.Throw or MatchingKeywordKind.Try or MatchingKeywordKind.Break or
                MatchingKeywordKind.Goto or MatchingKeywordKind.Yield)
        {
            return false;
        }

        lookaheadCurrent = current;
        int saved = lookaheadCurrent;
        try
        {
            LookaheadConsume(); // identifier
            if (LookaheadCurrentToken.Kind is TokenKind.LessThanSign)
            {
                int depth = 1;
                LookaheadConsume();
                while (depth > 0 && LookaheadCurrentToken.Kind is not TokenKind.EndToken)
                {
                    if (LookaheadCurrentToken.Kind is TokenKind.LessThanSign) depth++;
                    else if (LookaheadCurrentToken.Kind is TokenKind.GreaterThanSign) depth--;
                    LookaheadConsume();
                }
                if (depth != 0)
                    return false;
            }
            if (LookaheadCurrentToken.Kind is not TokenKind.Colon)
                return false;
            LookaheadConsume(); // ':'
            var (_, typeOk, _) = LookaheadParseTypeSyntax();
            if (!typeOk)
                return false;
            return LookaheadCurrentToken.Kind is TokenKind.LeftBrace or TokenKind.EqualsGreaterThan ||
                   (LookaheadCurrentToken.Kind is TokenKind.Equals && TokenAt(lookaheadCurrent + 1).Kind is TokenKind.GreaterThanSign);
        }
        finally
        {
            lookaheadCurrent = saved;
        }
    }

    /// <summary> Parses a top-level property declaration inside a file or namespace. </summary>
    private TopLevelPropertyDeclaration ParseTopLevelPropertyDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var identifier = ParseNamedSyntax(allowQualified: true, validateDeclarationName: true);
        var colonToken = ExpectToken(TokenKind.Colon, "':'", "after the property name");
        var type = ParseTypeSyntax();
        var prop = ParseMemberPropertyDeclaration(attributes, modifiers, type, identifier, colonToken);
        return new TopLevelPropertyDeclaration(prop);
    }

    /// <summary> Parses a top-level variable or tuple-destructuring variable declaration. </summary>
    private TopLevelVariableDeclaration ParseTopLevelVariableDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var declaration = ParseVariableDeclaration(attributes, modifiers, allowOmittedLetForStatic: true);
        var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the top-level variable declaration", MissingTokenAnchor.AfterPrevious);

        return new TopLevelVariableDeclaration(declaration, semicolon);
    }

    /// <summary>
    /// Parses a <c>const</c> declaration (<c>const Name[: Type] [= Expr]</c>) and reports conflicting <c>mut</c> modifiers.
    /// </summary>
    private ConstantDeclaration ParseConstantDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers,
        bool allowQualified = false,
        bool allowAbstract = false)
    {
        var constKeyword = Consume();
        Token? conflictingMut = null;
        for (int i = 0; i < modifiers.Count; i++)
        {
            if (modifiers[i].MatchingKind == MatchingKeywordKind.Mut)
            {
                conflictingMut = modifiers[i];
                break;
            }
        }
        if (conflictingMut is null && CurrentToken.MatchingKind == MatchingKeywordKind.Mut)
        {
            conflictingMut = Consume();
        }

        var identifier = ParseNamedSyntax(allowQualified: allowQualified, allowGenericQualifiedParts: false, validateDeclarationName: true);
        Token? colonToken = null;
        TypeSyntax? type = null;

        if (CurrentToken.Kind is TokenKind.Colon && !LooksLikeColonColonAt(0))
        {
            colonToken = Consume();
            type = ParseTypeSyntax();
        }

        if (conflictingMut is not null)
        {
            diagnostics.ReportConflictingModifiers(conflictingMut.Span, "const", "mut", identifier.ToString() ?? "", text);
        }

        if (allowAbstract && CurrentToken.Kind is TokenKind.Semicolon)
            return new ConstantDeclaration(attributes, modifiers, constKeyword, type, identifier, equalsToken: null, value: null, colonToken);

        var equals = ExpectToken(TokenKind.Equals, "'='", "after the constant declaration");
        var value = ParseExpectedExpression("for the constant value");
        return new ConstantDeclaration(attributes, modifiers, constKeyword, type, identifier, equals, value, colonToken);
    }

    /// <summary> Parses a semicolon-terminated top-level constant declaration. </summary>
    private TopLevelConstantDeclaration ParseTopLevelConstantDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var decl = ParseConstantDeclaration(attributes, modifiers);
        var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the constant declaration", MissingTokenAnchor.AfterPrevious);
        return new TopLevelConstantDeclaration(decl, semicolon);
    }

    /// <summary> Parses a semicolon-terminated member constant declaration. </summary>
    private MemberConstantDeclaration ParseMemberConstantDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var decl = ParseConstantDeclaration(attributes, modifiers, allowQualified: true, allowAbstract: true);
        var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the constant declaration", MissingTokenAnchor.AfterPrevious);
        return new MemberConstantDeclaration(decl, semicolon);
    }

    /// <summary> Parses a semicolon-terminated local constant declaration. </summary>
    private LocalConstantDeclaration ParseLocalConstantDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var decl = ParseConstantDeclaration(attributes, modifiers);
        var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the constant declaration", MissingTokenAnchor.AfterPrevious);
        return new LocalConstantDeclaration(decl, semicolon);
    }

    /// <summary> Parses a member <c>attribute</c> declaration terminated by a semicolon. </summary>
    private MemberAttributeDeclaration ParseMemberAttributeDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var attribute = ParseAttributeSignature(attributes, modifiers);
        var semicolon = ExpectToken(TokenKind.Semicolon, ";", "after the member attribute definition", MissingTokenAnchor.AfterPrevious);

        return new MemberAttributeDeclaration(attribute, semicolon);
    }

    /// <summary> Parses a nested type declaration inside a type or extension body. </summary>
    private MemberTypeDeclaration ParseMemberTypeDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null)
    {
        attributes ??= ParseAttributeLists();
        modifiers ??= ParseModifiers();
        var type = ParseType(attributes, modifiers);

        return new MemberTypeDeclaration(type);
    }

    /// <summary> Parses a braced member block with an optional attached modifier keyword. </summary>
    private MemberBlockDeclaration ParseMemberBlockDeclaration(Token? attachedKeyword = null)
    {
        var openBrace = Consume();
        var members = new List<Member>(8);

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            var start = current;
            var member = ParseMember();
            members.Add(member);
            RecoverMemberIfStalled(start);
        }

        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the member block");

        return new MemberBlockDeclaration(attachedKeyword, openBrace, members, closeBrace);
    }

    /// <summary> Parses a braced member block using the first modifier as the attached keyword. </summary>
    private MemberBlockDeclaration ParseMemberBlockDeclaration(IReadOnlyList<AttributeListSyntax>? attributes, IReadOnlyList<Token>? modifiers)
    {
        Token? attached = modifiers is { Count: > 0 } ? modifiers[0] : null;
        return ParseMemberBlockDeclaration(attached);
    }

    /// <summary> Parses a type member field or property declaration (<c>ident[...]: Type [{ ... } | [= init];]</c>). </summary>
    private Member ParseMemberFieldOrPropertyDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null)
    {
        attributes ??= ParseAttributeLists();
        modifiers ??= ParseModifiers();

        var identifier = ParseNamedSyntax(allowQualified: true, validateDeclarationName: true);
        IReadOnlyList<Token>? ellipsis = null;
        if (identifier is SimpleName && CurrentToken.Kind is TokenKind.Dot && Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot)
        {
            ellipsis = [Consume(), Consume(), Consume()];
        }

        var colonToken = ExpectToken(TokenKind.Colon, "':'", "after the member name");
        var type = ParseTypeSyntax();

        if (ellipsis is null && (CurrentToken.Kind is TokenKind.LeftBrace || IsArrow()))
            return ParseMemberPropertyDeclaration(attributes, modifiers, type, identifier, colonToken);

        AssignmentClause? initializer = null;
        if (CurrentToken.Kind is TokenKind.Equals)
        {
            var assignmentOp = Consume();
            var initExpr = ParseExpectedExpression("after '=' in the field initializer", MissingTokenAnchor.AfterPrevious);
            initializer = new AssignmentClause(assignmentOp, initExpr);
        }

        var declarator = new VariableDeclarator(identifier, initializer, ellipsis);
        var declaration = new VariableDeclaration(attributes, modifiers, type, declarator, letKeyword: null, colonToken: colonToken);
        var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after the field declaration", MissingTokenAnchor.AfterPrevious);
        return new MemberFieldDeclaration(declaration, semicolon);
    }

    /// <summary> Parses one property declaration inside a type body (braced accessor list or expression-bodied <c>=&gt; expr;</c>). </summary>
    private MemberPropertyDeclaration ParseMemberPropertyDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers, TypeSyntax type, NamedSyntax identifier, Token? colonToken = null)
    {
        PropertyAccessorList body = IsArrow()
            ? ParseExpressionBodyPropertyAccessorList()
            : ParsePropertyAccessorList();
        return new MemberPropertyDeclaration(attributes, modifiers, type, identifier, body, colonToken);
    }

    /// <summary> Desugars an expression-bodied read-only property (<c>Prop: T =&gt; expr;</c>) into a single <c>get</c> accessor. </summary>
    private PropertyAccessorList ParseExpressionBodyPropertyAccessorList()
    {
        Token arrow = ConsumeArrow();
        Expression expr = ParseExpectedExpression("after '=>' in the computed property body", MissingTokenAnchor.AfterPrevious);
        Token semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after computed property expression", MissingTokenAnchor.AfterPrevious);
        var lambdaBody = new FunctionLambdaBody(arrow, new LocalReturnStatement(new ReturnStatement(arrow, expr, semicolon)));
        var getter = new PropertyAccessorDeclaration([], [], arrow, PropertyAccessorKind.Get, lambdaBody);
        return new PropertyAccessorList(arrow, [getter], semicolon);
    }

    /// <summary> Parses a local block expression or local declaration statement. </summary>
    private Local ParseLocalDeclaration(StatementParseMode parseMode = StatementParseMode.Normal)
    {
        IReadOnlyList<AttributeListSyntax> attributes = ParseAttributeLists();
        var modifiers = ParseModifiers();

        if (CurrentToken.Kind is TokenKind.LeftBrace)
        {
            var (openBrace, locals, finalExpression, closeBrace) = ParseBlock(allowFinalExpression: parseMode is StatementParseMode.AllowFinalExpression);
            var blockExpr = new BlockExpression(attributes, modifiers, openBrace, locals, finalExpression, closeBrace);
            Token semicolon;
            bool isFinal = false;

            if (CurrentToken.Kind is TokenKind.Semicolon)
                semicolon = Consume();
            else if (parseMode is StatementParseMode.AllowFinalExpression && CurrentToken.Kind is TokenKind.RightBrace or TokenKind.EndToken)
            {
                semicolon = CreateMissingToken();
                isFinal = true;
            }
            else
                semicolon = CreateMissingToken();

            return new LocalExpressionStatement(blockExpr, semicolon, isFinalExpression: isFinal);
        }
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Attribute)
            return ParseLocalAttributeDeclaration(attributes, modifiers);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Literal)
            return new LocalFunctionDeclaration(ParseLiteralFunctionDeclaration(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Macro)
            return ParseLocalMacroDeclaration(attributes, modifiers);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.ProcMacro)
            return ParseLocalProcMacroDeclaration(attributes, modifiers);
        else if (IsCurrentTokenTypeDeclarationStart)
            return ParseLocalTypeDeclaration(attributes, modifiers);
        else if (IsAliasDeclarationStart())
            return ParseLocalAliasDeclaration(attributes, modifiers);
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Func && Peek().Kind is not TokenKind.LeftParen)
            return new LocalFunctionDeclaration(ParseFunction(attributes, modifiers));
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && Peek().Kind is not TokenKind.LeftBrace && Peek().MatchingKind is not (MatchingKeywordKind.If or MatchingKeywordKind.For))
            return ParseLocalConstantDeclaration(attributes, modifiers);
        else
            return ParseLocalVariableDeclarationStatement(attributes, modifiers);
    }

    /// <summary> Parses a local <c>attribute</c> declaration terminated by a semicolon. </summary>
    private LocalAttributeDeclaration ParseLocalAttributeDeclaration(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var attribute = ParseAttributeSignature(attributes, modifiers);
        var semicolon = ExpectToken(TokenKind.Semicolon, ";", "after the attribute definition");

        return new LocalAttributeDeclaration(attribute, semicolon);
    }

    /// <summary> Parses a local type declaration inside a block or function body. </summary>
    private LocalTypeDeclaration ParseLocalTypeDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null)
    {
        attributes ??= ParseAttributeLists();
        modifiers ??= ParseModifiers();
        var type = ParseType(attributes, modifiers);

        return new LocalTypeDeclaration(type);
    }

    /// <summary> Parses a local variable declaration statement. </summary>
    private Local ParseLocalVariableDeclarationStatementOrFunction(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null) =>
        ParseLocalVariableDeclarationStatement(attributes, modifiers);

    /// <summary> Parses a local function declaration. </summary>
    private LocalFunctionDeclaration ParseLocalFunctionDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null)
    {
        var function = ParseFunction(attributes, modifiers);

        return new LocalFunctionDeclaration(function);
    }

    /// <summary> Parses an <c>attribute</c> declaration signature including its optional parameter list. </summary>
    private AttributeSignature ParseAttributeSignature(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var keyword = Consume();
        var identifier = ParseNamedSyntax();

        AttributeParameters? parameters = null;

        if (CurrentToken.Kind is TokenKind.LeftParen)
            parameters = ParseAttributeParameters();

        return new AttributeSignature(attributes, modifiers, keyword, identifier, parameters);
    }

    /// <summary> Parses the parenthesized parameter list of an <c>attribute</c> declaration. </summary>
    private AttributeParameters ParseAttributeParameters()
    {
        var leftParen = Consume();
        var parameters = ParseParameterList();
        var rightParen = ExpectToken(TokenKind.RightParen, "')'", "to close the parameter list");

        return new AttributeParameters(leftParen, parameters, rightParen);
    }

    /// <summary>
    /// <summary>
    /// Parses a <c>let</c> variable declaration (<c>let [mut] (ident|tuple) [: Type] [= init]</c>).
    /// </summary>
    private VariableDeclaration ParseVariableDeclaration(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null, bool requireTypeOrInitializer = true, bool allowOmittedLetForStatic = false)
    {
        attributes ??= ParseAttributeLists();
        var modifierList = modifiers is null ? new List<Token>(ParseModifiers()) : new List<Token>(modifiers);
        bool hasStaticModifier = false;
        for (int i = 0; i < modifierList.Count; i++)
        {
            if (modifierList[i].MatchingKind == MatchingKeywordKind.Static)
            {
                hasStaticModifier = true;
                break;
            }
        }
        Token letKeyword;
        if (CurrentToken.MatchingKind is MatchingKeywordKind.Let)
        {
            letKeyword = Consume();
        }
        else if (allowOmittedLetForStatic && hasStaticModifier)
        {
            letKeyword = new Token(text, new TextSpan(CurrentToken.Span.Start, 0), TokenKind.MissingToken, [], []);
        }
        else
        {
            letKeyword = ExpectToken(TokenKind.Identifier, "'let'", "to declare a variable");
        }

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut)
            modifierList.Add(Consume());

        NamedSyntax identifier;
        if (CurrentToken.Kind is TokenKind.LeftParen)
        {
            identifier = ParseTupleName();
        }
        else if (CurrentToken.Kind is TokenKind.Identifier && CanBeDeclaredIdentifier(CurrentToken.MatchingKind))
        {
            identifier = ParseNamedSyntax(allowQualified: true, validateDeclarationName: true);
        }
        else
        {
            diagnostics.ReportExpectedIdentifier(CurrentToken.Span, GetTokenDisplay(CurrentToken), "for the variable name");
            identifier = new SimpleName(new Token(text, new TextSpan(CurrentToken.Span.Start, 0), TokenKind.MissingToken, [], []));
        }

        IReadOnlyList<Token>? ellipsis = null;
        if (identifier is SimpleName && CurrentToken.Kind is TokenKind.Dot && Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot)
        {
            ellipsis = [Consume(), Consume(), Consume()];
        }

        Token? colonToken = null;
        TypeSyntax? type = null;
        if (CurrentToken.Kind is TokenKind.Colon && !LooksLikeColonColonAt(0))
        {
            colonToken = Consume();
            type = ParseTypeSyntax();
        }

        AssignmentClause? initializer = null;
        if (CurrentToken.Kind is TokenKind.Equals)
        {
            var assignmentOp = Consume();
            var initExpr = ParseExpectedExpression("after '=' in the variable initializer", MissingTokenAnchor.AfterPrevious);
            initializer = new AssignmentClause(assignmentOp, initExpr);
        }
        else if (requireTypeOrInitializer && type is null)
        {
            diagnostics.ReportExpectedToken(CurrentToken.Span, "'=' or ':'", GetTokenDisplay(CurrentToken), "in inferred 'let' declaration");
        }

        var declarator = new VariableDeclarator(identifier, initializer, ellipsis);
        return new VariableDeclaration(attributes, modifierList, type, declarator, letKeyword, colonToken);
    }


    /// <summary> Parses a parenthesized parameter list without exposing receiver state. </summary>
    private SeparatedSyntaxList<Parameter> ParseParameterList() => ParseParameterList(out _);

    /// <summary>
    /// Parses a comma-separated parameter list, including an optional leading <c>this</c> receiver parameter and default values.
    /// </summary>
    /// <param name="hasReceiver">Set to <c>true</c> when the first parameter is a valid <c>this</c> receiver.</param>
    /// <returns>The parsed parameter list.</returns>
    private SeparatedSyntaxList<Parameter> ParseParameterList(out bool hasReceiver)
    {
        var nodesAndSeparators = new List<SyntaxNode>();
        int paramIndex = 0;
        hasReceiver = false;

        bool previousInReceiver = inReceiverFunction;
        try
        {
            while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
            {
                var attributes = ParseAttributeLists();
                var modifiers = ParseModifiers();
                if (CurrentToken.MatchingKind is MatchingKeywordKind.Const or MatchingKeywordKind.ConstOnly &&
                    (Peek().MatchingKind is MatchingKeywordKind.This ||
                     (Peek().Kind is TokenKind.Identifier && Peek(2).Kind is TokenKind.Colon)))
                {
                    modifiers = [.. modifiers, Consume()];
                }

                // Check for explicit receiver parameter 'this'
                if (IsReceiverParameterStart())
                {
                    if (paramIndex > 0)
                    {
                        diagnostics.ReportUnexpectedToken(CurrentToken.Span, GetTokenDisplay(CurrentToken), CurrentToken.Source);
                    }
                    else
                    {
                        hasReceiver = true;
                        inReceiverFunction = true;
                    }

                    nodesAndSeparators.Add(ParseReceiverParameter(attributes, modifiers));
                    paramIndex++;

                    if (CurrentToken.Kind is TokenKind.Comma)
                        nodesAndSeparators.Add(Consume());
                    else
                        break;

                    continue;
                }

            NamedSyntax identifier;
            if (CurrentToken.Kind is TokenKind.Identifier && CanBeDeclaredIdentifier(CurrentToken.MatchingKind))
                identifier = ParseNamedSyntax(validateDeclarationName: true);
            else
            {
                diagnostics.ReportExpectedIdentifier(CurrentToken.Span, GetTokenDisplay(CurrentToken), "for the parameter name");
                identifier = new SimpleName(RecoverWithMissingToken());
            }

            var colonToken = ExpectToken(TokenKind.Colon, "':'", "after the parameter name");
            var type = ParseTypeSyntax();

            AssignmentClause? initializer = null;

            if (CurrentToken.Kind is TokenKind.Equals)
            {
                var assignmentOp = Consume();
                var initExpr = ParseExpectedExpression("after '=' in the parameter default value", MissingTokenAnchor.AfterPrevious);

                initializer = new AssignmentClause(assignmentOp, initExpr);
            }

            var declarator = new ParameterVariableDeclarator(modifiers, type, identifier, colonToken: colonToken);
            var variableDecl = new Parameter(attributes, declarator, initializer);

            nodesAndSeparators.Add(variableDecl);
            paramIndex++;

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
            }
        }
        finally
        {
            inReceiverFunction = previousInReceiver;
        }

        return new SeparatedSyntaxList<Parameter>(nodesAndSeparators);
    }

    /// <summary>
    /// Parses a <c>func</c> declaration including its signature, return type, constraints, base initializers, and body.
    /// </summary>
    private FunctionDeclaration ParseFunction(IReadOnlyList<AttributeListSyntax>? attributes = null, IReadOnlyList<Token>? modifiers = null)
    {
        attributes ??= ParseAttributeLists();
        var preModifiers = modifiers ?? ParseModifiers();

        Token funcKeyword = Consume();
        var identifier = ParseNamedSyntax(allowQualified: true, allowGenericName: true, validateDeclarationName: true);

        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after the function name");
        var parameters = ParseParameterList(out bool hasReceiver);
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the parameter list");

        var postModifiers = ParseModifiers();

        Token? arrowToken = null;
        TypeSyntax returnType;

        if (IsMinusGreaterThan())
        {
            arrowToken = ConsumeOperator();
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && !IsLiteralTypeKeyword(Peek().MatchingKind))
            {
                diagnostics.ReportUnexpectedToken(CurrentToken.Span, GetTokenDisplay(CurrentToken), CurrentToken.Source);
                Consume();
            }
            returnType = ParseTypeSyntax();
        }
        else
        {
            returnType = new SimpleType(Token.Create(text, new TextSpan(CurrentToken.Span.Start, 0), TokenKind.Identifier, [], [], MatchingKeywordKind.None, "Unit"));
        }

        List<TypeConstraintClause> constraints = [];
        BaseInitializerClause? baseClause = null;

        while (true)
        {
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Where)
                constraints.Add(ParseTypeConstraintClause());
            else if (CurrentToken.Kind is TokenKind.Colon && baseClause is null &&
                     (constraints.Count == 0 || IsLikelyBaseInitializerAfterConstraint()))
                baseClause = ParseBaseInitializerClause();
            else
                break;
        }

        var signature = new FunctionSignature(preModifiers, funcKeyword, identifier, openParen, parameters, closeParen, postModifiers, arrowToken, returnType, constraints, baseClause);

        bool previousInReceiver = inReceiverFunction;
        inReceiverFunction = hasReceiver;
        FunctionBody body;
        try
        {
            body = ParseFunctionBody();
        }
        finally
        {
            inReceiverFunction = previousInReceiver;
        }

        return new FunctionDeclaration(attributes, signature, body);
    }

    /// <summary> Parses the accessor list that forms a property body. </summary>
    private PropertyAccessorList ParsePropertyAccessorList()
    {
        Token openBrace = Consume();
        List<PropertyAccessorDeclaration> accessors = [];

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            int start = current;
            accessors.Add(ParsePropertyAccessorDeclaration());
            RecoverMemberIfStalled(start);
        }

        Token closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the property body");
        return new PropertyAccessorList(openBrace, accessors, closeBrace);
    }

    /// <summary> Parses one accessor inside a property body. </summary>
    private PropertyAccessorDeclaration ParsePropertyAccessorDeclaration()
    {
        IReadOnlyList<AttributeListSyntax> attributes = ParseAttributeLists();
        IReadOnlyList<Token> modifiers = ParseModifiers();

        Token keyword;
        PropertyAccessorKind kind;

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Get or MatchingKeywordKind.Set)
        {
            keyword = Consume();
            kind = keyword.MatchingKind is MatchingKeywordKind.Get ? PropertyAccessorKind.Get : PropertyAccessorKind.Set;
        }
        else
        {
            diagnostics.ReportExpectedToken(CurrentToken.Span, "'get' or 'set'", GetTokenDisplay(CurrentToken), "for the property accessor");
            keyword = RecoverWithMissingToken();
            kind = PropertyAccessorKind.Get;
        }

        Token? openParen = null;
        Parameter? receiver = null;
        Token? closeParen = null;

        if (CurrentToken.Kind is TokenKind.LeftParen)
        {
            openParen = Consume();

            if (CurrentToken.Kind is TokenKind.RightParen)
            {
                diagnostics.ReportExpectedToken(CurrentToken.Span, "a 'this' receiver", GetTokenDisplay(CurrentToken), "in the property accessor receiver list");
            }
            else
            {
                var recvAttrs = ParseAttributeLists();
                var recvMods = ParseModifiers();

                if (IsReceiverParameterStart())
                {
                    receiver = ParseReceiverParameter(recvAttrs, recvMods);
                }
                else
                {
                    diagnostics.ReportExpectedToken(CurrentToken.Span, "a 'this' receiver", GetTokenDisplay(CurrentToken), "in the property accessor receiver list");
                }

                while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
                {
                    if (receiver is not null && CurrentToken.Kind is TokenKind.Comma or not TokenKind.RightParen)
                        diagnostics.ReportUnexpectedToken(CurrentToken.Span, GetTokenDisplay(CurrentToken), CurrentToken.Source);
                    Consume();
                }
            }

            closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the property accessor receiver");
        }

        FunctionBody body = ParseFunctionBody();
        return new PropertyAccessorDeclaration(attributes, modifiers, keyword, kind, body, openParen, receiver, closeParen);
    }

    /// <summary> Checks whether the current token sequence begins a <c>this</c> receiver parameter. </summary>
    private bool IsReceiverParameterStart() =>
        (CurrentToken.MatchingKind is MatchingKeywordKind.This && !(Peek().Kind is TokenKind.Colon && !LooksLikeColonColonAt(1))) ||
        (CurrentToken.Kind is TokenKind.Ampersand && (Peek().MatchingKind is MatchingKeywordKind.This || (Peek().Kind is TokenKind.Lifetime && Peek(2).MatchingKind is MatchingKeywordKind.This))) ||
        (CurrentToken.Kind is TokenKind.Asterisk && Peek().MatchingKind is MatchingKeywordKind.This) ||
        (CurrentToken.MatchingKind is MatchingKeywordKind.Ref && (Peek().MatchingKind is MatchingKeywordKind.This || (Peek().MatchingKind is MatchingKeywordKind.Mut && Peek(2).MatchingKind is MatchingKeywordKind.This))) ||
        (CurrentToken.MatchingKind is MatchingKeywordKind.Out && Peek().MatchingKind is MatchingKeywordKind.This);

    /// <summary> Parses a single <c>this</c> receiver parameter with optional reference, pointer, alias, or lifetime modifiers. </summary>
    private Parameter ParseReceiverParameter(IReadOnlyList<AttributeListSyntax> attributes, IReadOnlyList<Token> modifiers)
    {
        var paramModifiers = new List<Token>(modifiers);
        bool hasMutModifier = false;
        for (int m = 0; m < paramModifiers.Count; m++)
        {
            if (paramModifiers[m].MatchingKind is MatchingKeywordKind.Mut)
            {
                hasMutModifier = true;
                break;
            }
        }

        ReceiverKind receiverKind;
        Token thisToken;
        Token? receiverLifetime = null;

        if (CurrentToken.Kind is TokenKind.Ampersand)
        {
            Consume();
            if (CurrentToken.Kind is TokenKind.Lifetime)
                receiverLifetime = Consume();
            thisToken = ExpectToken(TokenKind.Identifier, "'this'", "for receiver parameter");
            receiverKind = hasMutModifier ? ReceiverKind.MutAlias : ReceiverKind.Alias;
        }
        else if (CurrentToken.Kind is TokenKind.Asterisk)
        {
            Consume();
            thisToken = ExpectToken(TokenKind.Identifier, "'this'", "for receiver parameter");
            receiverKind = hasMutModifier ? ReceiverKind.MutUnsafeAlias : ReceiverKind.UnsafeAlias;
        }
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Ref)
        {
            Consume();
            bool hasInlineMut = false;
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut)
            {
                Consume();
                hasInlineMut = true;
            }
            thisToken = ExpectToken(TokenKind.Identifier, "'this'", "for receiver parameter");
            receiverKind = (hasMutModifier || hasInlineMut) ? ReceiverKind.MutManagedReference : ReceiverKind.ManagedReference;
        }
        else if (CurrentToken.MatchingKind is MatchingKeywordKind.Out)
        {
            Consume();
            thisToken = ExpectToken(TokenKind.Identifier, "'this'", "for receiver parameter");
            receiverKind = ReceiverKind.OutManagedReference;
        }
        else
        {
            thisToken = ExpectToken(TokenKind.Identifier, "'this'", "for receiver parameter");
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Out && Peek().Kind is TokenKind.Ampersand)
            {
                Consume();
                Consume();
                if (CurrentToken.Kind is TokenKind.Lifetime)
                    receiverLifetime = Consume();
                receiverKind = ReceiverKind.OutReference;
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut && Peek().Kind is TokenKind.Ampersand)
            {
                Consume();
                Consume();
                if (CurrentToken.Kind is TokenKind.Lifetime)
                    receiverLifetime = Consume();
                receiverKind = ReceiverKind.MutReference;
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut && Peek().Kind is TokenKind.Asterisk)
            {
                Consume();
                Consume();
                receiverKind = ReceiverKind.MutPointer;
            }
            else if (CurrentToken.Kind is TokenKind.Ampersand)
            {
                Consume();
                if (CurrentToken.Kind is TokenKind.Lifetime)
                    receiverLifetime = Consume();
                receiverKind = ReceiverKind.Reference;
            }
            else if (CurrentToken.Kind is TokenKind.Asterisk)
            {
                Consume();
                receiverKind = ReceiverKind.Pointer;
            }
            else
            {
                receiverKind = ReceiverKind.Value;
            }
        }

        var syntheticType = new SimpleType(Token.Create(text, thisToken.Span, TokenKind.Identifier, [], [], MatchingKeywordKind.This, "this"));
        var receiverIdentifier = new SimpleName(thisToken);
        var receiverDeclarator = new ParameterVariableDeclarator(paramModifiers, syntheticType, receiverIdentifier, receiverKind, receiverLifetime);
        return new Parameter(attributes, receiverDeclarator, null);
    }

    /// <summary>
    /// Looks ahead after a <c>:</c> following a <c>where</c> clause to distinguish a base initializer from a constraint.
    /// </summary>
    private bool IsLikelyBaseInitializerAfterConstraint()
    {
        for (int i = 1; i < 64; i++)
        {
            var token = Peek(i);
            if (token.Kind is TokenKind.LeftParen)
                return true;

            if (token.Kind is TokenKind.EndToken or TokenKind.LeftBrace or TokenKind.RightBrace or TokenKind.Semicolon ||
                token.MatchingKind is MatchingKeywordKind.Where ||
                (token.Kind is TokenKind.Equals && Peek(i + 1).Kind is TokenKind.GreaterThanSign))
                return false;
        }

        return false;
    }

    /// <summary>
    /// Reports a missing body diagnostic and skips malformed header tokens until a body delimiter or declaration boundary.
    /// </summary>
    private bool TrySkipMalformedHeaderBeforeBody(string expectedWhat, string contextDescription, bool allowArrow = false)
    {
        if (CurrentToken.Kind is TokenKind.LeftBrace or TokenKind.Semicolon || (allowArrow && IsArrow()))
            return true;

        diagnostics.ReportExpectedBody(CurrentToken.Span, expectedWhat, GetTokenDisplay(CurrentToken), contextDescription, CurrentToken.Source);

        for (int i = 0; i < 64; i++)
        {
            var token = Peek(i);
            if (token.Kind is TokenKind.LeftBrace or TokenKind.Semicolon)
            {
                for (int j = 0; j < i; j++)
                    Consume();
                return true;
            }

            if (allowArrow &&
                token.Kind is TokenKind.Equals &&
                Peek(i + 1) is { Kind: TokenKind.GreaterThanSign } gt &&
                (token.Source ?? text) == (gt.Source ?? text) &&
                token.Span.End == gt.Span.Start &&
                !token.HasTrailingTrivia &&
                !gt.HasLeadingTrivia)
            {
                for (int j = 0; j < i; j++)
                    Consume();
                return true;
            }

            if (token.Kind is TokenKind.EndToken or TokenKind.RightBrace ||
                token.MatchingKind is MatchingKeywordKind.Public or MatchingKeywordKind.Private or
                    MatchingKeywordKind.Internal or MatchingKeywordKind.Protected or
                    MatchingKeywordKind.Struct or MatchingKeywordKind.Class or MatchingKeywordKind.Enum or
                    MatchingKeywordKind.Union or MatchingKeywordKind.Trait or
                    MatchingKeywordKind.Extension or MatchingKeywordKind.Ext or
                    MatchingKeywordKind.Namespace or MatchingKeywordKind.Using or
                    MatchingKeywordKind.Func or MatchingKeywordKind.Macro or MatchingKeywordKind.ProcMacro or MatchingKeywordKind.Operator)
                return false;
        }

        return false;
    }

    /// <summary> Parses a block, expression-arrow (<c>=&gt;</c>), or semicolon-terminated function body. </summary>
    private FunctionBody ParseFunctionBody()
    {
        if (CurrentToken.Kind is not TokenKind.LeftBrace and not TokenKind.Semicolon &&
            !IsArrow() &&
            !TrySkipMalformedHeaderBeforeBody("a function body", "after the function signature", allowArrow: true))
            return new FunctionEmptyBody(CreateMissingToken());

        if (CurrentToken.Kind is TokenKind.LeftBrace)
            return ParseFunctionBlockBody();
        else if (IsArrow())
        {
            var arrow = ConsumeArrow();
            var expr = ParseExpression();
            var semicolon = ExpectToken(TokenKind.Semicolon, "';'", "after expression body");
            return new FunctionLambdaBody(arrow, new LocalReturnStatement(new ReturnStatement(arrow, expr, semicolon)));
        }
        else
            return ParseFunctionEmptyBody();
    }

    /// <summary> Parses a braced function body containing local statements and declarations. </summary>
    private FunctionBlockBody ParseFunctionBlockBody()
    {
        var openBrace = Consume();
        var locals = new List<Local>(8);

        while (CurrentToken.Kind is not TokenKind.RightBrace and not TokenKind.EndToken)
        {
            var start = current;
            var local = ParseLocal(StatementParseMode.FunctionBody);
            locals.Add(local);
            RecoverLocalIfStalled(start);
        }

        var closeBrace = ExpectToken(TokenKind.RightBrace, "'}'", "to close the function body");
        return new FunctionBlockBody(openBrace, locals, closeBrace);
    }

    /// <summary> Parses a semicolon-terminated empty function body. </summary>
    private FunctionEmptyBody ParseFunctionEmptyBody()
    {
        var semicolon = Consume();
        return new FunctionEmptyBody(semicolon);
    }

    /// <summary> Returns whether the current token sequence forms a <c>-&gt;</c> operator. </summary>
    private bool IsMinusGreaterThan() => GetCombinedOperatorData().Kind is TokenKind.MinusGreaterThan;

    /// <summary> Consumes a <c>-&gt;</c> token or reports a missing-token diagnostic. </summary>
    private Token ExpectMinusGreaterThan(string contextDescription = "before return type")
    {
        if (IsMinusGreaterThan())
            return ConsumeOperator();

        return ExpectToken(TokenKind.MinusGreaterThan, "'->'", contextDescription);
    }

    /// <summary> Parses a <c>func(T1, T2) -&gt; R</c> function pointer type syntax. </summary>
    private FunctionTypeSyntax ParseFunctionType()
    {
        var funcKeyword = Consume();
        var openParen = ExpectToken(TokenKind.LeftParen, "'('", "after 'func' in function pointer type");
        var parameterTypes = ParseFunctionTypeParameterList();
        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the function pointer parameter list");
        Token? arrowToken = null;
        TypeSyntax returnType;
        if (IsMinusGreaterThan())
        {
            arrowToken = ConsumeOperator();
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && !IsLiteralTypeKeyword(Peek().MatchingKind))
            {
                diagnostics.ReportUnexpectedToken(CurrentToken.Span, GetTokenDisplay(CurrentToken), CurrentToken.Source);
                Consume();
            }
            returnType = ParseTypeSyntax();
        }
        else
        {
            returnType = new SimpleType(Token.Create(text, new TextSpan(CurrentToken.Span.Start, 0), TokenKind.Identifier, [], [], MatchingKeywordKind.None, "Unit"));
        }
        return new FunctionTypeSyntax(funcKeyword, openParen, parameterTypes, closeParen, arrowToken, returnType);
    }

    /// <summary> Parses a comma-separated list of parameter types inside a function pointer type. </summary>
    private SeparatedSyntaxList<TypeSyntax> ParseFunctionTypeParameterList()
    {
        var nodesAndSeparators = new List<SyntaxNode>();

        while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
        {
            var type = ParseTypeSyntax();
            nodesAndSeparators.Add(type);

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        return new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators);
    }

    /// <summary>
    /// Parses a complete type syntax including prefix modifiers (<c>&amp;</c>, <c>*</c>, <c>mut &amp;</c>, <c>untagged</c>, <c>dyn</c>) and postfix modifiers.
    /// </summary>
    private TypeSyntax ParseTypeSyntax()
    {
        if (CurrentToken.MatchingKind is MatchingKeywordKind.Func && Peek().Kind is TokenKind.LeftParen)
            return ParseFunctionType();

        List<PrefixTypeModifier> prefixModifiers = [];
        while (true)
        {
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut &&
                (Peek().Kind is TokenKind.AmpersandAmpersand ||
                 (Peek().Kind is TokenKind.Ampersand && Peek(2).Kind is TokenKind.Ampersand)))
            {
                var mut = Consume();
                var amp1 = Consume();
                if (amp1.Kind is TokenKind.Ampersand)
                    Consume();
                Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp1, mut, lifetime, isRValue: true));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut && Peek().Kind is TokenKind.Asterisk && Peek(2).Kind is TokenKind.Asterisk)
            {
                var mut = Consume();
                var star1 = Consume();
                var star2 = Consume();
                prefixModifiers.Add(new UnsafeAliasTypeModifier(star1, mut, isRValue: true, secondAsteriskToken: star2));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut && Peek().Kind is TokenKind.Ampersand)
            {
                var mut = Consume();
                var amp = Consume();
                Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp, mut, lifetime));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Mut && Peek().Kind is TokenKind.Asterisk)
            {
                var mut = Consume();
                var star = Consume();
                prefixModifiers.Add(new UnsafeAliasTypeModifier(star, mut));
            }
            else if (CurrentToken.Kind is TokenKind.AmpersandAmpersand ||
                     (CurrentToken.Kind is TokenKind.Ampersand && Peek().Kind is TokenKind.Ampersand))
            {
                var amp1 = Consume();
                if (amp1.Kind is TokenKind.Ampersand)
                    Consume();
                Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp1, lifetime: lifetime, isRValue: true));
            }
            else if (CurrentToken.Kind is TokenKind.Asterisk && Peek().Kind is TokenKind.Asterisk)
            {
                var star1 = Consume();
                var star2 = Consume();
                prefixModifiers.Add(new UnsafeAliasTypeModifier(star1, isRValue: true, secondAsteriskToken: star2));
            }
            else if (CurrentToken.Kind is TokenKind.Ampersand)
            {
                var amp = Consume();
                Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp, lifetime: lifetime));
            }
            else if (CurrentToken.Kind is TokenKind.Asterisk)
            {
                prefixModifiers.Add(new UnsafeAliasTypeModifier(Consume()));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Untagged)
            {
                prefixModifiers.Add(new UntaggedTypeModifier(Consume()));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Dyn)
            {
                prefixModifiers.Add(new DynTypeModifier(Consume()));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Some && IsSomeTypeModifierStart())
            {
                prefixModifiers.Add(new SomeTypeModifier(Consume()));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Out && Peek().Kind is TokenKind.Ampersand)
            {
                var outTok = Consume();
                var amp = Consume();
                Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
                prefixModifiers.Add(new SafeAliasTypeModifier(amp, lifetime: lifetime, outToken: outTok));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Out && IsOutTypeModifierStart())
            {
                var outTok = Consume();
                prefixModifiers.Add(new ManagedReferenceTypeModifier(outTok, outToken: outTok));
            }
            else if (CurrentToken.MatchingKind is MatchingKeywordKind.Ref && IsRefTypeModifierStart())
            {
                var refTok = Consume();
                Token? mutTok = CurrentToken.MatchingKind is MatchingKeywordKind.Mut ? Consume() : null;
                prefixModifiers.Add(new ManagedReferenceTypeModifier(refTok, mutTok));
            }
            else
            {
                break;
            }
        }

        var type = ParseUnmodifiedType();

        if (CurrentToken.Kind is TokenKind.LeftBracket or TokenKind.QuestionMark or TokenKind.Asterisk or TokenKind.Ampersand ||
            (CurrentToken.MatchingKind is MatchingKeywordKind.Mut && (Peek().Kind is TokenKind.Ampersand || Peek().Kind is TokenKind.Asterisk)) ||
            (CurrentToken.MatchingKind is MatchingKeywordKind.Out && Peek().Kind is TokenKind.Ampersand) ||
            (CurrentToken.Kind is TokenKind.Dot && Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot))
            type = ParseModifiedType(type);

        for (int i = prefixModifiers.Count - 1; i >= 0; i--)
        {
            type = new PrefixModifiedType(prefixModifiers[i], type);
        }

        return type;
    }

    private bool IsOutTypeModifierStart()
    {
        var next = Peek();
        return next.Kind is TokenKind.Identifier or TokenKind.LeftParen &&
               next.Span.GetStartLine(text) == CurrentToken.Span.GetStartLine(text);
    }

    /// <summary> Returns whether <c>ref</c> at the current token begins a <c>ref [mut] T</c> managed reference type. </summary>
    private bool IsSomeTypeModifierStart()
    {
        var next = Peek();
        return next.Kind is TokenKind.Identifier or TokenKind.LeftParen &&
               next.Span.GetStartLine(text) == CurrentToken.Span.GetStartLine(text);
    }

    private bool IsRefTypeModifierStart()
    {
        var next = Peek();
        var after = next.MatchingKind is MatchingKeywordKind.Mut ? Peek(2) : next;
        return after.Kind is TokenKind.Identifier or TokenKind.LeftParen or TokenKind.Ampersand or TokenKind.Asterisk;
    }

    /// <summary> Parses a core type syntax without prefix or postfix type modifiers. </summary>
    private TypeSyntax ParseUnmodifiedType()
    {
        if (CurrentToken.MatchingKind is MatchingKeywordKind.For && Peek().Kind is TokenKind.LessThanSign)
        {
            var forKw = Consume();
            var lt = Consume();
            var items = new List<SyntaxNode>();
            while (CurrentToken.Kind is TokenKind.Lifetime)
            {
                items.Add(new LifetimeTypeSyntax(Consume()));
                if (CurrentToken.Kind is TokenKind.Comma)
                    items.Add(Consume());
                else
                    break;
            }
            var gt = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close higher-ranked lifetime binder");
            var inner = ParseTypeSyntax();
            return new ForallLifetimeTypeSyntax(forKw, lt, new SeparatedSyntaxList<LifetimeTypeSyntax>(items), gt, inner);
        }

        if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && IsLiteralTypeKeyword(Peek().MatchingKind))
        {
            var constKw = Consume();
            var litKw = Consume();
            return new ConstLiteralType(constKw, litKw);
        }

        if (CurrentToken.Kind is TokenKind.LeftParen)
        {
            var parenType = ParseParenthesizedType();
            while (CurrentToken.Kind is TokenKind.Dot && !(Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot))
            {
                var dot = Consume();
                var member = ParseQualifiedNamedType(allowSelf: false);
                parenType = new QualifiedType(parenType, dot, member);
            }
            return parenType;
        }

        if ((CurrentToken.MatchingKind is MatchingKeywordKind.Global ||
            (CurrentToken.Kind is TokenKind.Identifier && CanBeTypeIdentifier(CurrentToken.MatchingKind))) &&
            LooksLikeColonColonAt(1))
        {
            var qualifier = Consume();
            var colonColon = ConsumeColonColon();
            var member = ParseQualifiedNamedType(allowSelf: false);
            return new ScopeQualifiedType(qualifier, colonColon, member);
        }

        return ParseQualifiedNamedType();
    }

    /// <summary> Parses a dot-qualified named type. </summary>
    private TypeSyntax ParseQualifiedNamedType(bool allowSelf = true)
    {
        var baseType = ParsePrimaryNamedTypeSegment(allowSelf);

        if (CurrentToken.Kind is TokenKind.Dot && !(Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot))
        {
            var dot = Consume();
            var next = ParseQualifiedNamedType(allowSelf: false);
            return new QualifiedType(baseType, dot, next);
        }

        return baseType;
    }

    /// <summary> Parses a single simple or generic type segment, recovering if no valid type identifier is present. </summary>
    private TypeSyntax ParsePrimaryNamedTypeSegment(bool allowSelf = true)
    {
        if (allowSelf && CurrentToken.MatchingKind is MatchingKeywordKind.Self)
            return new SelfType(Consume());

        if (CurrentToken.Kind is not TokenKind.Identifier || !CanBeTypeIdentifier(CurrentToken.MatchingKind))
        {
            diagnostics.ReportExpectedType(CurrentToken.Span, GetTokenDisplay(CurrentToken), "for the type name");
            return new SimpleType(RecoverWithMissingToken());
        }

        var identifier = Consume();
        if (CurrentToken.Kind is TokenKind.LessThanSign && LooksLikeGenericArguments().Success)
            return ParseGenericType(identifier);

        return new SimpleType(identifier);
    }

    /// <summary> Parses a parenthesized unit, grouped, union (<c>A | B</c>), or tuple type (<c>(x: T, y: U)</c> / <c>(T, U)</c>). </summary>
    private TypeSyntax ParseParenthesizedType()
    {
        var openParen = Consume();
        if (CurrentToken.Kind is TokenKind.RightParen)
            return new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>([]), Consume());

        var nodesAndSeparators = new List<SyntaxNode>();

        Token? firstName = null;
        Token? firstColon = null;
        if (CurrentToken.Kind is TokenKind.Identifier &&
            CanBeDeclaredIdentifier(CurrentToken.MatchingKind) &&
            Peek().Kind is TokenKind.Colon &&
            !LooksLikeColonColonAt(1))
        {
            firstName = Consume();
            firstColon = Consume();
        }

        var firstType = ParseTypeSyntax();

        if (firstName is null && CurrentToken.Kind is TokenKind.Plus)
        {
            var additional = new List<AdditionalTraitBound>();
            while (CurrentToken.Kind is TokenKind.Plus)
            {
                var plusTok = Consume();
                Token? polTok = null;
                var pol = EishoCodec.TraitBoundPolarity.Positive;
                if (CurrentToken.Kind is TokenKind.ExclamationMark or TokenKind.QuestionMark)
                {
                    polTok = Consume();
                    pol = polTok.Kind == TokenKind.ExclamationMark
                        ? EishoCodec.TraitBoundPolarity.Negative
                        : EishoCodec.TraitBoundPolarity.Relaxed;

                    if (pol == EishoCodec.TraitBoundPolarity.Relaxed)
                        diagnostics.ReportUnexpectedToken(polTok.Span, GetTokenDisplay(polTok), polTok.Source);
                }

                var nextType = ParseTypeSyntax();
                additional.Add(new AdditionalTraitBound(plusTok, polTok, pol, nextType));
            }

            var combCloseParen = ExpectToken(TokenKind.RightParen, "')'", "to close the trait combination type");
            return new TraitCombinationType(openParen, firstType, additional, combCloseParen);
        }

        if (CurrentToken.Kind is TokenKind.VerticalBar)
        {
            var namedElements = new List<UnionTypeElement> { new(firstName, firstColon, firstType) };
            nodesAndSeparators.Add(firstType);
            nodesAndSeparators.Add(Consume());

            while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
            {
                Token? elemName = null;
                Token? elemColon = null;
                if (CurrentToken.Kind is TokenKind.Identifier &&
                    CanBeDeclaredIdentifier(CurrentToken.MatchingKind) &&
                    Peek().Kind is TokenKind.Colon &&
                    !LooksLikeColonColonAt(1))
                {
                    elemName = Consume();
                    elemColon = Consume();
                }
                var nextType = ParseTypeSyntax();
                namedElements.Add(new UnionTypeElement(elemName, elemColon, nextType));
                nodesAndSeparators.Add(nextType);

                if (CurrentToken.Kind is TokenKind.VerticalBar)
                    nodesAndSeparators.Add(Consume());
                else
                    break;
            }

            var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the union type");
            bool hasAnyName = false;
            for (int i = 0; i < namedElements.Count; i++)
            {
                if (namedElements[i].Name is not null) { hasAnyName = true; break; }
            }
            return new UnionType(openParen, new SeparatedSyntaxList<TypeSyntax>(nodesAndSeparators), closeParen, hasAnyName ? namedElements : null);
        }

        if (firstName is null && CurrentToken.MatchingKind is MatchingKeywordKind.As)
        {
            var asKw = Consume();
            var ifaceType = ParseTypeSyntax();
            firstType = new ConformanceQualifiedType(firstType, asKw, ifaceType);
        }

        if (firstName is null && CurrentToken.Kind is not TokenKind.Comma)
        {
            var groupedCloseParen = ExpectToken(TokenKind.RightParen, "')'", "to close the grouped type");
            return new GroupedType(openParen, firstType, groupedCloseParen);
        }

        nodesAndSeparators.Add(new TupleTypeElement(firstType, firstName, firstColon));

        if (CurrentToken.Kind is TokenKind.Comma)
        {
            nodesAndSeparators.Add(Consume());

            while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
            {
                Token? name = null;
                Token? colonToken = null;
                if (CurrentToken.Kind is TokenKind.Identifier &&
                    CanBeDeclaredIdentifier(CurrentToken.MatchingKind) &&
                    Peek().Kind is TokenKind.Colon &&
                    !LooksLikeColonColonAt(1))
                {
                    name = Consume();
                    colonToken = Consume();
                }

                var element = ParseTypeSyntax();
                nodesAndSeparators.Add(new TupleTypeElement(element, name, colonToken));

                if (CurrentToken.Kind is TokenKind.Comma)
                    nodesAndSeparators.Add(Consume());
                else
                    break;
            }
        }

        var tupleCloseParen = ExpectToken(TokenKind.RightParen, "')'", "to close the tuple type");
        return new TupleType(openParen, new SeparatedSyntaxList<TupleTypeElement>(nodesAndSeparators), tupleCloseParen);
    }

    /// <summary> Parses a parenthesized tuple declarator name <c>(mut a, b)</c>. </summary>
    private TupleName ParseTupleName()
    {
        var openParen = Consume();
        var nodesAndSeparators = new List<SyntaxNode>();
        var mutKeywords = new List<Token?>();
        bool hasAnyMut = false;

        while (CurrentToken.Kind is not TokenKind.RightParen and not TokenKind.EndToken)
        {
            Token? elemMut = CurrentToken.MatchingKind is MatchingKeywordKind.Mut ? Consume() : null;
            mutKeywords.Add(elemMut);
            if (elemMut is not null)
                hasAnyMut = true;

            NamedSyntax element = CurrentToken.Kind is TokenKind.LeftParen
                ? ParseTupleName()
                : new SimpleName(ExpectIdentifierToken("for the tuple declarator name", validateDeclarationName: true));
            nodesAndSeparators.Add(element);

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        var closeParen = ExpectToken(TokenKind.RightParen, "')'", "to close the tuple declarator");
        return new TupleName(openParen, new SeparatedSyntaxList<NamedSyntax>(nodesAndSeparators), closeParen, hasAnyMut ? mutKeywords : null);
    }

    /// <summary> Parses a generic type instantiation <c>Name&lt;...&gt;</c> after its identifier token. </summary>
    private GenericType ParseGenericType(Token identifier)
    {
        var (lessThan, genericArguments, GreaterThan) = ParseGenerics();

        return new GenericType(identifier, lessThan, genericArguments, GreaterThan);
    }

    /// <summary> Wraps <paramref name="baseType"/> in all trailing postfix type modifiers. </summary>
    private TypeSyntax ParseModifiedType(TypeSyntax baseType)
    {
        TypeSyntax type = baseType;

        while (CurrentToken.Kind is TokenKind.LeftBracket or TokenKind.QuestionMark or TokenKind.Asterisk or TokenKind.Ampersand ||
               (CurrentToken.MatchingKind is MatchingKeywordKind.Mut && (Peek().Kind is TokenKind.Ampersand || Peek().Kind is TokenKind.Asterisk)) ||
               (CurrentToken.MatchingKind is MatchingKeywordKind.Out && Peek().Kind is TokenKind.Ampersand) ||
               (CurrentToken.Kind is TokenKind.Dot && Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot))
        {
            PostfixTypeModifier modifier = CurrentToken.Kind switch
            {
                TokenKind.LeftBracket => ParseSliceOrArrayTypeModifier(),
                TokenKind.QuestionMark => ParseOptionalTypeModifier(),
                TokenKind.Asterisk => ParsePointerTypeModifier(),
                TokenKind.Ampersand => ParseReferenceTypeModifier(),
                TokenKind.Dot => ParseVariadicTypeModifier(),
                _ when CurrentToken.MatchingKind is MatchingKeywordKind.Mut && Peek().Kind is TokenKind.Ampersand => ParseMutReferenceTypeModifier(),
                _ when CurrentToken.MatchingKind is MatchingKeywordKind.Out && Peek().Kind is TokenKind.Ampersand => ParseOutReferenceTypeModifier(),
                _ when CurrentToken.MatchingKind is MatchingKeywordKind.Mut && Peek().Kind is TokenKind.Asterisk => ParseMutPointerTypeModifier(),
                _ => throw new InvalidOperationException()
            };

            type = new ModifiedType(type, modifier);

            if (modifier is VariadicTypeModifier && CurrentToken.Kind is TokenKind.LeftBracket)
            {
                var openBracket = Consume();
                var indexExpr = ParseExpectedExpression("for the pack index", MissingTokenAnchor.AfterPrevious);
                var closeBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close the pack index type");
                type = new PackIndexTypeSyntax(type, openBracket, indexExpr, closeBracket);
            }
        }

        return type;
    }

    /// <summary> Parses a variadic <c>...</c> postfix type modifier. </summary>
    private VariadicTypeModifier ParseVariadicTypeModifier()
    {
        var dot1 = Consume();
        var dot2 = ExpectToken(TokenKind.Dot, "'.'", "in the variadic type modifier");
        var dot3 = ExpectToken(TokenKind.Dot, "'.'", "in the variadic type modifier");
        return new VariadicTypeModifier([dot1, dot2, dot3]);
    }

    /// <summary> Parses a slice (<c>[]</c>, <c>[,]</c>) or sized array (<c>[N]</c>, <c>[N, M]</c>) postfix type modifier. </summary>
    private PostfixTypeModifier ParseSliceOrArrayTypeModifier()
    {
        var openBracket = Consume();

        if (CurrentToken.Kind is TokenKind.Comma)
        {
            int dimension = 1;
            while (CurrentToken.Kind is TokenKind.Comma)
            {
                Consume();
                dimension++;
            }
            var closeBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close the multidimensional slice type modifier");
            return new SliceTypeModifier(openBracket, closeBracket, dimension);
        }

        if (CurrentToken.Kind is not TokenKind.RightBracket)
        {
            var nodes = new List<SyntaxNode>();
            var size = ParseExpectedExpression("for the array size", MissingTokenAnchor.AfterPrevious);
            nodes.Add(size);
            while (CurrentToken.Kind is TokenKind.Comma)
            {
                nodes.Add(Consume());
                nodes.Add(ParseExpectedExpression("for the array size", MissingTokenAnchor.AfterPrevious));
            }
            var closeBracket = ExpectToken(TokenKind.RightBracket, "']'", "to close the array type modifier");
            return new ArrayTypeModifier(openBracket, new SeparatedSyntaxList<Expression>(nodes), closeBracket);
        }

        var rightBracket = Consume();
        return new SliceTypeModifier(openBracket, rightBracket);
    }

    /// <summary> Parses a postfix <c>*</c> pointer type modifier. </summary>
    private PointerTypeModifier ParsePointerTypeModifier()
    {
        var asterisk = Consume();
        return new PointerTypeModifier(asterisk);
    }

    /// <summary> Parses a postfix <c>mut *</c> mutable pointer type modifier. </summary>
    private PointerTypeModifier ParseMutPointerTypeModifier()
    {
        var mutToken = Consume();
        var asterisk = Consume();
        return new PointerTypeModifier(asterisk, mutToken);
    }

    /// <summary> Parses a postfix <c>?</c> optional type modifier. </summary>
    private OptionalTypeModifier ParseOptionalTypeModifier()
    {
        var questionMark = Consume();
        return new OptionalTypeModifier(questionMark);
    }

    /// <summary> Parses a postfix <c>&amp;</c> reference type modifier with an optional lifetime. </summary>
    private ReferenceTypeModifier ParseReferenceTypeModifier()
    {
        var ampersand = Consume();
        Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
        return new ReferenceTypeModifier(ampersand, lifetime: lifetime);
    }

    /// <summary> Parses a postfix <c>mut &amp;</c> mutable reference type modifier with an optional lifetime. </summary>
    private ReferenceTypeModifier ParseMutReferenceTypeModifier()
    {
        var mutToken = Consume();
        var ampersand = Consume();
        Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
        return new ReferenceTypeModifier(ampersand, mutToken, lifetime);
    }

    /// <summary> Parses a postfix <c>out &amp;</c> out reference type modifier with an optional lifetime. </summary>
    private ReferenceTypeModifier ParseOutReferenceTypeModifier()
    {
        var outToken = Consume();
        var ampersand = Consume();
        Token? lifetime = CurrentToken.Kind is TokenKind.Lifetime ? Consume() : null;
        return new ReferenceTypeModifier(ampersand, lifetime: lifetime, outToken: outToken);
    }

    /// <summary> Parses a list of modifiers. </summary>
    /// <returns> The modifier list. </returns>
    private IReadOnlyList<Token> ParseModifiers()
    {
        var list = new List<Token>();

        while (IsCurrentTokenModifier)
        {
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Const &&
                IsLiteralTypeKeyword(Peek().MatchingKind) &&
                Peek(2).Kind is not TokenKind.Equals &&
                (inConstType || HasConstModifier(list)))
            {
                break;
            }

            list.Add(Consume());
        }

        return list;
    }

    /// <summary> Parses a simple, tuple, dot-qualified, or scope-qualified (<c>::</c>) name. </summary>
    private NamedSyntax ParseNamedSyntax(bool allowQualified = false, bool allowGenericName = true, bool allowGenericQualifiedParts = true, bool validateDeclarationName = false)
    {
        if (CurrentToken.Kind is TokenKind.LeftParen)
            return ParseTupleName();

        if (allowQualified &&
            (CurrentToken.MatchingKind is MatchingKeywordKind.Global || CurrentToken.Kind is TokenKind.Identifier) &&
            LooksLikeColonColonAt(1))
        {
            Token qualifier = CurrentToken.MatchingKind is MatchingKeywordKind.Global
                ? Consume()
                : ExpectIdentifierToken("for the module qualifier");
            Token colonColon = ConsumeColonColon();
            NamedSyntax memberName = ParseDotQualifiedNamedSyntax(allowQualified, allowGenericName, allowGenericQualifiedParts, validateDeclarationName);
            return new ScopeQualifiedName(qualifier, colonColon, memberName);
        }

        return ParseDotQualifiedNamedSyntax(allowQualified, allowGenericName, allowGenericQualifiedParts, validateDeclarationName);
    }

    /// <summary> Parses a simple or dot-qualified name and validates generic-segment placement. </summary>
    private NamedSyntax ParseDotQualifiedNamedSyntax(bool allowQualified, bool allowGenericName, bool allowGenericQualifiedParts, bool validateDeclarationName = false)
    {
        NamedSyntax name = ParseNamedSyntaxPart(validateDeclarationName);

        if (!allowQualified ||
            CurrentToken.Kind is not TokenKind.Dot ||
            (Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot))
        {
            ReportInvalidGenericNameSegment(name, allowGenericName, isQualifiedPart: false);
            return name;
        }

        List<SyntaxNode> nodesAndSeparators = new(3) { name };
        ReportInvalidGenericNameSegment(name, allowGenericName, isQualifiedPart: true);

        while (CurrentToken.Kind is TokenKind.Dot &&
               !(Peek(1).Kind is TokenKind.Dot && Peek(2).Kind is TokenKind.Dot))
        {
            nodesAndSeparators.Add(Consume());
            NamedSyntax part = ParseNamedSyntaxPart(validateDeclarationName);
            nodesAndSeparators.Add(part);
            ReportInvalidGenericNameSegment(part, allowGenericName, isQualifiedPart: CurrentToken.Kind is TokenKind.Dot && !allowGenericQualifiedParts);
        }

        return new QualifiedName(new SeparatedSyntaxList<NamedSyntax>(nodesAndSeparators));
    }

    /// <summary> Reports an expected-token diagnostic if a generic segment appears where generics are disallowed. </summary>
    private void ReportInvalidGenericNameSegment(NamedSyntax name, bool allowGenericName, bool isQualifiedPart)
    {
        if (name is not GenericName genericName || (allowGenericName && !isQualifiedPart))
            return;

        diagnostics.ReportExpectedToken(genericName.LessThanToken.Span, "a non-generic name", GetTokenDisplay(genericName.LessThanToken), "in this qualified name");
    }

    /// <summary> Parses one simple or generic name segment. </summary>
    private NamedSyntax ParseNamedSyntaxPart(bool validateDeclarationName = false)
    {
        Token name = ExpectIdentifierToken("for the name", validateDeclarationName);

        if (CurrentToken.Kind is TokenKind.LessThanSign)
            return ParseGenericName(name);
        else
            return new SimpleName(name);
    }

    /// <summary> Parses a generic name <c>Identifier&lt;...&gt;</c> after its identifier token. </summary>
    private GenericName ParseGenericName(Token name)
    {
        var lessThan = Consume();
        var genericParameters = ParseGenericParameterList();
        var greaterThan = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close the generic parameter list");

        return new GenericName(name, lessThan, genericParameters, greaterThan);
    }

    /// <summary>
    /// Parses a comma-separated list of generic lifetime, type, variadic, or compile-time value parameters with optional defaults.
    /// </summary>
    private SeparatedSyntaxList<GenericParameterSyntax> ParseGenericParameterList()
    {
        var nodesAndSeparators = new List<SyntaxNode>();

        while (CurrentToken.Kind is not TokenKind.GreaterThanSign and not TokenKind.EndToken)
        {
            if (CurrentToken.Kind is TokenKind.Lifetime)
            {
                Token lifetimeToken = Consume();
                Token? ltColon = null;
                List<Token>? outlivesBounds = null;
                if (CurrentToken.Kind is TokenKind.Colon)
                {
                    ltColon = Consume();
                    outlivesBounds = [];
                    while (CurrentToken.Kind is TokenKind.Lifetime)
                    {
                        outlivesBounds.Add(Consume());
                        if (CurrentToken.Kind is TokenKind.Plus)
                            Consume();
                        else
                            break;
                    }
                }

                nodesAndSeparators.Add(new GenericParameterSyntax(
                    lifetimeToken,
                    [],
                    ltColon,
                    null,
                    GenericParameterKind.Lifetime,
                    outlivesLifetimes: outlivesBounds));

                if (CurrentToken.Kind is TokenKind.Comma)
                    nodesAndSeparators.Add(Consume());
                else
                    break;

                continue;
            }

            Token? varianceToken = null;
            GenericParameterVariance variance = GenericParameterVariance.Invariant;
            if (CurrentToken.Kind is TokenKind.Identifier &&
                CurrentToken.MatchingKind is MatchingKeywordKind.Out or MatchingKeywordKind.In &&
                Peek().Kind is TokenKind.Identifier &&
                CanBeDeclaredIdentifier(Peek().MatchingKind))
            {
                varianceToken = Consume();
                variance = varianceToken.MatchingKind == MatchingKeywordKind.Out
                    ? GenericParameterVariance.Covariant
                    : GenericParameterVariance.Contravariant;
            }

            if (CurrentToken.Kind is not TokenKind.Identifier || !CanBeDeclaredIdentifier(CurrentToken.MatchingKind))
            {
                diagnostics.ReportExpectedIdentifier(CurrentToken.Span, GetTokenDisplay(CurrentToken), "for the generic parameter name");
                break;
            }

            Token identifier = Consume();
            List<Token> ellipsis = [];

            if (CurrentToken.Kind is TokenKind.Dot)
            {
                ellipsis.Add(Consume());
                ellipsis.Add(ExpectToken(TokenKind.Dot, "'.'", "in the variadic marker"));
                ellipsis.Add(ExpectToken(TokenKind.Dot, "'.'", "in the variadic marker"));
            }

            Token? colon = null;
            Token? valueKindToken = null;
            TypeSyntax? constantType = null;
            GenericParameterKind kind = GenericParameterKind.Type;

            if (CurrentToken.Kind is TokenKind.Colon)
            {
                colon = Consume();
                valueKindToken = ExpectIdentifierToken("for the compile-time parameter kind");
                kind = valueKindToken.MatchingKind switch
                {
                    MatchingKeywordKind.Int => GenericParameterKind.Integer,
                    MatchingKeywordKind.Float => GenericParameterKind.Float,
                    MatchingKeywordKind.Str => GenericParameterKind.Str,
                    MatchingKeywordKind.Char => GenericParameterKind.Char,
                    MatchingKeywordKind.Const => GenericParameterKind.Constant,
                    MatchingKeywordKind.Any => GenericParameterKind.Any,
                    _ => GenericParameterKind.Type
                };

                if (valueKindToken.Kind is not TokenKind.MissingToken && kind is GenericParameterKind.Type)
                {
                    diagnostics.ReportExpectedToken(
                        valueKindToken.Span,
                        "'int', 'float', 'str', 'char', 'const', or 'any'",
                        GetTokenDisplay(valueKindToken),
                        "after ':' in generic parameter (use 'where T : Trait' for trait constraints)");
                }

                if (kind is GenericParameterKind.Constant)
                {
                    if (CurrentToken.Kind is TokenKind.Comma or TokenKind.GreaterThanSign or TokenKind.Equals or TokenKind.EndToken)
                    {
                        diagnostics.ReportExpectedToken(CurrentToken.Span, "a type", GetTokenDisplay(CurrentToken), "after 'const' in generic parameter");
                    }
                    else
                    {
                        constantType = ParseTypeSyntax();
                    }
                }
            }

            Token? equals = null;
            TypeSyntax? defaultType = null;
            if (CurrentToken.Kind is TokenKind.Equals)
            {
                equals = Consume();
                if (kind is not GenericParameterKind.Type && (IsLiteralTokenKind(CurrentToken.Kind) || CurrentToken.MatchingKind is MatchingKeywordKind.True or MatchingKeywordKind.False))
                    defaultType = new LiteralGenericArgument(new LiteralExpression(Consume()));
                else if (kind is not GenericParameterKind.Type && CurrentToken.MatchingKind is MatchingKeywordKind.Const && Peek().Kind is TokenKind.LeftBrace)
                    defaultType = new ConstGenericArgument(ParseConstExpression());
                else
                    defaultType = ParseTypeSyntax();
            }

            nodesAndSeparators.Add(new GenericParameterSyntax(identifier, ellipsis, colon, valueKindToken, kind, equals, defaultType, constantType: constantType, varianceToken: varianceToken, variance: variance));

            if (CurrentToken.Kind is TokenKind.Comma)
                nodesAndSeparators.Add(Consume());
            else
                break;
        }

        return new SeparatedSyntaxList<GenericParameterSyntax>(nodesAndSeparators);
    }

    /// <summary>
    /// Parses a <c>literal</c> suffix function declaration with optional return type, constraints, and body.
    /// </summary>
    private FunctionDeclaration ParseLiteralFunctionDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers)
    {
        var literalKeyword = Consume();
        var suffix = ExpectIdentifierToken("for the literal suffix");
        var lessThan = ExpectToken(TokenKind.LessThanSign, "'<'", "after the literal suffix");
        var genericParameters = ParseGenericParameterList();
        var greaterThan = ExpectToken(TokenKind.GreaterThanSign, "'>'", "to close the generic parameter list");
        NamedSyntax identifier = new GenericName(suffix, lessThan, genericParameters, greaterThan);

        var openParen = CreateMissingToken();
        var parameters = new SeparatedSyntaxList<Parameter>([]);
        var closeParen = CreateMissingToken();

        Token? arrowToken = null;
        TypeSyntax returnType;
        if (IsMinusGreaterThan())
        {
            arrowToken = ConsumeOperator();
            if (CurrentToken.MatchingKind is MatchingKeywordKind.Const && !IsLiteralTypeKeyword(Peek().MatchingKind))
            {
                diagnostics.ReportUnexpectedToken(CurrentToken.Span, GetTokenDisplay(CurrentToken), CurrentToken.Source);
                Consume();
            }
            returnType = ParseTypeSyntax();
        }
        else
        {
            // Synthesize a missing return type (sized member literal functions default to the enclosing type)
            returnType = new SimpleType(CreateMissingToken());
        }

        List<TypeConstraintClause> constraints = [];
        while (CurrentToken.MatchingKind is MatchingKeywordKind.Where)
            constraints.Add(ParseTypeConstraintClause());

        var signature = new FunctionSignature(
            modifiers,
            literalKeyword,
            identifier,
            openParen,
            parameters,
            closeParen,
            Array.Empty<Token>(),
            arrowToken,
            returnType,
            constraints);

        var body = ParseFunctionBody();

        return new FunctionDeclaration(
            attributes,
            signature,
            body,
            SpecialFunctionKind.Literal);
    }
}