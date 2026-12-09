using System;

namespace Maho.Resolution;

/// <summary>
/// Represents an interned set-of-marks hygiene context for a syntax token, reference, or symbol.
/// Unmarked user source code has <see cref="Root"/> (<c>Value == 0</c>).
/// Macro-generated tokens and symbols carry expansion mark sets preventing accidental capture
/// in both caller-to-macro and macro-to-caller directions.
/// </summary>
internal readonly record struct SyntaxContextId(int Value) : IEquatable<SyntaxContextId>
{
    /// <summary> Root syntax context (unmarked user source code). </summary>
    public static readonly SyntaxContextId Root = default;

    /// <summary> Gets whether this represents unmarked user source code. </summary>
    public bool IsRoot => Value == 0;

    /// <summary> Gets whether this context carries macro expansion provenance or opaque marks. </summary>
    public bool IsMacroGenerated => Value != 0;

    /// <summary>Returns <c>"root"</c> for unmarked code or <c>#ctx{Value}</c> for macro expansion contexts.</summary>
    public override string ToString() => IsRoot ? "root" : $"#ctx{Value}";
}

