namespace Maho.Syntax;

/// <summary> Top-level wrapper around an extension declaration. </summary>
internal sealed class TopLevelExtensionDeclaration : TopLevelDeclaration
{
    public ExtensionDeclaration Extension { get; }

    /// <summary> Creates one top-level extension declaration node. </summary>
    public TopLevelExtensionDeclaration(ExtensionDeclaration extension) => Extension = extension;
}

