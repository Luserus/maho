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
/// Declaration node for a procedural macro (<c>procmacro $Name(...)</c>, <c>procmacro attr $Name(...)</c>,
/// or <c>procmacro derive Name(...)</c>).
/// </summary>
internal sealed class ProcMacroDeclaration : SyntaxNode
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

    public ProcMacroKind MacroKind => KindKeyword?.Value switch
    {
        "attr" => ProcMacroKind.Attribute,
        "derive" => ProcMacroKind.Derive,
        _ => ProcMacroKind.Function
    };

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
    public TopLevelProcMacroDeclaration(ProcMacroDeclaration procMacro) => ProcMacro = procMacro;
}

/// <summary> Member procedural macro declaration inside a type or extension. </summary>
internal sealed class MemberProcMacroDeclaration : Member
{
    public ProcMacroDeclaration ProcMacro { get; }
    public MemberProcMacroDeclaration(ProcMacroDeclaration procMacro) => ProcMacro = procMacro;
}

/// <summary> Local procedural macro declaration inside a block or function body. </summary>
internal sealed class LocalProcMacroDeclaration : LocalDeclaration
{
    public ProcMacroDeclaration ProcMacro { get; }
    public LocalProcMacroDeclaration(ProcMacroDeclaration procMacro) => ProcMacro = procMacro;
}
