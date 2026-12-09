namespace Maho.Syntax;

/// <summary>
/// Member declaration wrapper for a literal macro.
/// </summary>
internal sealed class MemberLiteralMacroDeclaration : Member
{
    public LiteralMacroDeclaration LiteralMacro { get; }

    /// <summary> Initializes a new <see cref="MemberLiteralMacroDeclaration"/> wrapper around a parsed literal macro declaration. </summary>
    public MemberLiteralMacroDeclaration(LiteralMacroDeclaration literalMacro)
    {
        LiteralMacro = literalMacro;
    }
}

