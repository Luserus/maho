namespace Maho.Syntax;

/// <summary> Member-level construct wrapping an <c>extern using</c> directive inside a type body. </summary>
internal sealed class MemberExternUsingDirective : Member
{
    public ExternUsingDirective Directive { get; }

    /// <summary> Initializes a new <see cref="MemberExternUsingDirective"/> node wrapping an <c>extern using</c> directive. </summary>
    public MemberExternUsingDirective(ExternUsingDirective directive) => Directive = directive;
}

