using System.Collections.Generic;
using Maho.Diagnostics;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Resolution.Macros;

/// <summary>
/// Execution boundary for compile-time procedural macros (<c>procmacro</c>, <c>procmacro attribute</c>, <c>procmacro derive</c>).
/// </summary>
internal interface IProcMacroEvaluator
{
    /// <summary>
    /// Evaluates a procedural macro body against lossless argument <see cref="TokenStream"/> inputs
    /// and returns the resulting token stream, or <c>null</c> if evaluation failed cleanly with diagnostics.
    /// </summary>
    TokenStream? EvaluateProcMacro(
        ProcMacroDeclaration procMacro,
        IReadOnlyList<TokenStream> arguments,
        ExpansionOrigin origin,
        SourceText callSource,
        DiagnosticsManager diagnostics);
}

