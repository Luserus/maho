namespace Maho.Resolution;

/// <summary>Identifies the origin or binding state of a <see cref="LifetimeRef"/>.</summary>
internal enum LifetimeKind : byte
{
    /// <summary>No explicit or elided lifetime slot assigned.</summary>
    None = 0,
    /// <summary>The program-wide <c>'static</c> lifetime.</summary>
    Static,
    /// <summary>A declared lifetime generic parameter (e.g. <c>'a</c>).</summary>
    Param,
    /// <summary>An anonymous or elided signature lifetime assigned during elision (e.g. <c>'_0</c>).</summary>
    Elided,
    /// <summary>Explicit anonymous lifetime placeholder <c>'_</c>.</summary>
    Inferred
}

