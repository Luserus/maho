namespace Maho.Tooling;

/// <summary>Controls how types are qualified in hover signature displays.</summary>
public enum HoverTypeVerbosity : byte
{
    /// <summary>Full module- and namespace-qualified names (default).</summary>
    Full = 0,
    /// <summary>Namespace-qualified names without the module prefix.</summary>
    Qualified = 1,
    /// <summary>Unqualified short type names.</summary>
    Short = 2
}

