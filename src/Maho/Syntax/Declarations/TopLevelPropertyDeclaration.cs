namespace Maho.Syntax;

/// <summary> Top-level declaration that introduces one namespace/global property. </summary>
internal sealed class TopLevelPropertyDeclaration : TopLevelDeclaration
{
    /// <summary> Underlying property declaration syntax. </summary>
    public MemberPropertyDeclaration Property { get; }

    /// <summary> Creates one top-level property declaration node. </summary>
    public TopLevelPropertyDeclaration(MemberPropertyDeclaration property)
    {
        Property = property;
    }
}

