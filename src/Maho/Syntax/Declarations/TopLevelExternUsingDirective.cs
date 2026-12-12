namespace Maho.Syntax;

/// <summary> Top-level construct wrapping an <c>extern using</c> directive. </summary>
internal sealed class TopLevelExternUsingDirective : TopLevel
{
    public ExternUsingDirective Directive { get; }

    /// <summary> Creates one top-level extern using directive node. </summary>
    public TopLevelExternUsingDirective(ExternUsingDirective directive) => Directive = directive;
}

