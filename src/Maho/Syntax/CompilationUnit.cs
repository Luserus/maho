using System.Collections.Generic;

namespace Maho.Syntax;

/// <summary> Root syntax node for one parsed source file. </summary>
internal sealed class CompilationUnit : CompositeSyntaxNode
{
    /// <summary> File-level directives that configure analysis or import namespaces for this compilation unit. </summary>
    public IReadOnlyList<Directive> Directives { get; }
    /// <summary> File-level pragmas that configure analysis of this compilation unit. </summary>
    public IReadOnlyList<PragmaDirective> Pragmas { get; }
    /// <summary> File-level <c>#define</c> and <c>#undef</c> boolean symbol directives. </summary>
    public IReadOnlyList<DefineDirective> Defines { get; }
    /// <summary> File-level using directives that import namespaces for this compilation unit. </summary>
    public IReadOnlyList<UsingDirective> Usings { get; }
    /// <summary> File-level <c>extern using</c> directives that import external module aliases. </summary>
    public IReadOnlyList<ExternUsingDirective> ExternUsings { get; }
    /// <summary> File-level <c>[module: ...]</c> attribute lists targeting the entire module. </summary>
    public IReadOnlyList<AttributeListSyntax> ModuleAttributes { get; }
    /// <summary> Top-level members contained in the file. </summary>
    public IReadOnlyList<TopLevel> Members { get; internal set; }
    /// <summary> Synthetic end-of-file token closing the unit. </summary>
    public Token EndToken { get; }
    /// <summary> Whether executable top-level statements are enabled for this unit. </summary>
    public bool EnablesTopLevelStatements { get; set; }
    /// <summary> Whether this parsed unit contains macro invocations, macro attributes, or suffixed literals. </summary>
    public bool ContainsMacroSyntax { get; internal set; }

    /// <summary> Creates one compilation unit from its directives, members, and end token. </summary>
    public CompilationUnit(
        IReadOnlyList<Directive> directives,
        IReadOnlyList<TopLevel> members,
        Token endToken,
        bool enablesTopLevelStatements = false,
        bool containsMacroSyntax = false,
        IReadOnlyList<AttributeListSyntax>? moduleAttributes = null)
    {
        Directives = directives;
        var pragmas = new List<PragmaDirective>();
        var defines = new List<DefineDirective>();
        var usings = new List<UsingDirective>();
        var externUsings = new List<ExternUsingDirective>();
        foreach (var directive in directives)
        {
            if (directive is PragmaDirective pragma)
                pragmas.Add(pragma);
            else if (directive is DefineDirective define)
                defines.Add(define);
            else if (directive is UsingDirective @using)
                usings.Add(@using);
            else if (directive is ExternUsingDirective externUsing)
                externUsings.Add(externUsing);
        }
        Pragmas = pragmas;
        Defines = defines;
        Usings = usings;
        ExternUsings = externUsings;
        ModuleAttributes = moduleAttributes ?? [];
        Members = members;
        EndToken = endToken;
        EnablesTopLevelStatements = enablesTopLevelStatements;
        ContainsMacroSyntax = containsMacroSyntax;
    }
}