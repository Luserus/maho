namespace Maho.Syntax;

/// <summary> Member declaration wrapper around a macro declaration within a type body. </summary>
internal sealed class MemberMacroDeclaration : Member
{
    /// <summary> The wrapped macro declaration. </summary>
    public MacroDeclaration Macro { get; }

    /// <summary> Initializes a new <see cref="MemberMacroDeclaration"/> wrapper around a parsed macro declaration. </summary>
    public MemberMacroDeclaration(MacroDeclaration macro) => Macro = macro;
}
