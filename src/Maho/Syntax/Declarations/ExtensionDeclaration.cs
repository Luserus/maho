using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Represents an extension declaration extending an existing type. </summary>
internal sealed class ExtensionDeclaration : CompositeSyntaxNode
{
    /// <summary> Attributes attached to the extension declaration. </summary>
    public IReadOnlyList<AttributeListSyntax> Attributes { get; internal set; }
    /// <summary> Declaration modifiers (e.g. public, internal). </summary>
    public IReadOnlyList<Token> Modifiers { get; }
    /// <summary> The 'extension' keyword token. </summary>
    public Token Keyword { get; }
    public Token? LessThanToken { get; }
    public SeparatedSyntaxList<GenericParameterSyntax>? GenericParameters { get; }
    public Token? GreaterThanToken { get; }
    /// <summary> Target type being extended. </summary>
    public TypeSyntax TargetType { get; }
    /// <summary> Base traits implemented by this extension. </summary>
    public TypeBaseClause? Base { get; }
    /// <summary> Constraints on extension generic parameters. </summary>
    public IReadOnlyList<TypeConstraintClause> Constraints { get; }
    /// <summary> Members declared inside the extension body. </summary>
    public TypeBody Body { get; }

    /// <summary> Initializes a new <see cref="ExtensionDeclaration"/> syntax node from its parsed modifiers, generic parameters, target type, base clause, constraints, and body. </summary>
    public ExtensionDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers,
        Token keyword,
        Token? lessThanToken,
        SeparatedSyntaxList<GenericParameterSyntax>? genericParameters,
        Token? greaterThanToken,
        TypeSyntax targetType,
        TypeBaseClause? @base,
        IReadOnlyList<TypeConstraintClause> constraints,
        TypeBody body)
    {
        Attributes = attributes;
        Modifiers = modifiers;
        Keyword = keyword;
        LessThanToken = lessThanToken;
        GenericParameters = genericParameters;
        GreaterThanToken = greaterThanToken;
        TargetType = targetType;
        Base = @base;
        Constraints = constraints;
        Body = body;
    }
}

