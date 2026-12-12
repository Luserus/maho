namespace Maho.Syntax;

/// <summary> Top-level wrapper around a throw statement. </summary>
internal sealed class TopLevelThrowStatement : TopLevelStatement
{
    /// <summary> Wrapped throw statement. </summary>
    public ThrowStatement Statement { get; }

    /// <summary> Creates a top-level throw statement wrapping <paramref name="statement"/>. </summary>
    public TopLevelThrowStatement(ThrowStatement statement) => Statement = statement;
}

