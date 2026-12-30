using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Distinguishes procedural macro forms declared via <c>procmacro</c>. </summary>
internal enum ProcMacroKind : byte
{
    Function,
    Attribute,
    Derive
}

/// <summary>
/// Declaration node for a procedural macro (<c>procmacro $Name(...)</c>, <c>procmacro attribute $Name(...)</c>,
/// or <c>procmacro derive Name(...)</c>).
/// </summary>
internal sealed class ProcMacroDeclaration : CompositeSyntaxNode
{
    public IReadOnlyList<AttributeListSyntax> Attributes { get; }
    public IReadOnlyList<Token> Modifiers { get; }
    public Token ProcMacroKeyword { get; }
    public Token? KindKeyword { get; }
    public Token? DollarToken { get; }
    public Token Name { get; }
    public Token? LessThanToken { get; }
    public SeparatedSyntaxList<GenericParameterSyntax>? GenericParameters { get; }
    public Token? GreaterThanToken { get; }
    public Token OpenParen { get; }
    public SeparatedSyntaxList<Parameter> Parameters { get; }
    public Token CloseParen { get; }
    public Token? ArrowToken { get; }
    public TypeSyntax ReturnType { get; }
    public FunctionBody Body { get; }

    public ProcMacroKind MacroKind => KindKeyword?.MatchingKind == MatchingKeywordKind.Attribute
        ? ProcMacroKind.Attribute
        : KindKeyword?.Value == "derive"
            ? ProcMacroKind.Derive
            : ProcMacroKind.Function;

    /// <summary>
    /// Initializes a <see cref="ProcMacroDeclaration"/> with its signature, attributes, modifiers, and body.
    /// </summary>
    /// <param name="attributes">Attributes applied to the procedural macro.</param>
    /// <param name="modifiers">Declaration modifiers such as visibility.</param>
    /// <param name="procMacroKeyword">The <c>procmacro</c> keyword token.</param>
    /// <param name="kindKeyword">Optional <c>attribute</c> or <c>derive</c> kind keyword.</param>
    /// <param name="dollarToken">Optional leading <c>$</c> token before the macro name.</param>
    /// <param name="name">The procedural macro identifier token.</param>
    /// <param name="lessThanToken">Opening <c>&lt;</c> token for generic parameters, if present.</param>
    /// <param name="genericParameters">Optional generic parameter list.</param>
    /// <param name="greaterThanToken">Closing <c>&gt;</c> token for generic parameters, if present.</param>
    /// <param name="openParen">Opening <c>(</c> token of the parameter list.</param>
    /// <param name="parameters">The procedural macro parameters.</param>
    /// <param name="closeParen">Closing <c>)</c> token of the parameter list.</param>
    /// <param name="arrowToken">Optional <c>-&gt;</c> token preceding the return type.</param>
    /// <param name="returnType">The declared return type syntax.</param>
    /// <param name="body">The procedural macro body.</param>
    public ProcMacroDeclaration(
        IReadOnlyList<AttributeListSyntax> attributes,
        IReadOnlyList<Token> modifiers,
        Token procMacroKeyword,
        Token? kindKeyword,
        Token? dollarToken,
        Token name,
        Token? lessThanToken,
        SeparatedSyntaxList<GenericParameterSyntax>? genericParameters,
        Token? greaterThanToken,
        Token openParen,
        SeparatedSyntaxList<Parameter> parameters,
        Token closeParen,
        Token? arrowToken,
        TypeSyntax returnType,
        FunctionBody body)
    {
        Attributes = attributes;
        Modifiers = modifiers;
        ProcMacroKeyword = procMacroKeyword;
        KindKeyword = kindKeyword;
        DollarToken = dollarToken;
        Name = name;
        LessThanToken = lessThanToken;
        GenericParameters = genericParameters;
        GreaterThanToken = greaterThanToken;
        OpenParen = openParen;
        Parameters = parameters;
        CloseParen = closeParen;
        ArrowToken = arrowToken;
        ReturnType = returnType;
        Body = body;
    }
}

/// <summary> Top-level procedural macro declaration. </summary>
internal sealed class TopLevelProcMacroDeclaration : TopLevelDeclaration
{
    public ProcMacroDeclaration ProcMacro { get; }
    /// <summary> Initializes a <see cref="TopLevelProcMacroDeclaration"/> wrapping the given procedural macro. </summary>
    public TopLevelProcMacroDeclaration(ProcMacroDeclaration procMacro) => ProcMacro = procMacro;
}

/// <summary> Member procedural macro declaration inside a type or extension. </summary>
internal sealed class MemberProcMacroDeclaration : Member
{
    public ProcMacroDeclaration ProcMacro { get; }
    /// <summary> Initializes a <see cref="MemberProcMacroDeclaration"/> wrapping the given procedural macro. </summary>
    public MemberProcMacroDeclaration(ProcMacroDeclaration procMacro) => ProcMacro = procMacro;
}

/// <summary> Local procedural macro declaration inside a block or function body. </summary>
internal sealed class LocalProcMacroDeclaration : LocalDeclaration
{
    public ProcMacroDeclaration ProcMacro { get; }
    /// <summary> Initializes a <see cref="LocalProcMacroDeclaration"/> wrapping the given procedural macro. </summary>
    public LocalProcMacroDeclaration(ProcMacroDeclaration procMacro) => ProcMacro = procMacro;
}
