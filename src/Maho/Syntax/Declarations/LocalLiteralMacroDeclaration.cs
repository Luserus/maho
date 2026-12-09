namespace Maho.Syntax;

/// <summary>
/// Local declaration wrapper for a literal macro.
/// </summary>
internal sealed class LocalLiteralMacroDeclaration : LocalDeclaration
{
    public LiteralMacroDeclaration LiteralMacro { get; }

    /// <summary> Initializes a new <see cref="LocalLiteralMacroDeclaration"/> wrapper around a parsed literal macro declaration. </summary>
    public LocalLiteralMacroDeclaration(LiteralMacroDeclaration literalMacro)
    {
        LiteralMacro = literalMacro;
    }
}

