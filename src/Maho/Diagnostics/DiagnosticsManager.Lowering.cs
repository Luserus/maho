using Maho.Text;

namespace Maho.Diagnostics;

internal sealed partial class DiagnosticsManager
{
    /// <summary>EI0001 (Error): Expression kind is not yet supported by the EIL lowerer.</summary>
    public void ReportUnloweredExpression(string expressionKind, TextSpan span, SourceText? source = null) =>
        ReportError("EI0001", $"expression kind '{expressionKind}' cannot be lowered to EIL", span, source);

    /// <summary>EI0002 (Error): Statement kind is not yet supported by the EIL lowerer.</summary>
    public void ReportUnloweredStatement(string statementKind, TextSpan span, SourceText? source = null) =>
        ReportError("EI0002", $"statement kind '{statementKind}' cannot be lowered to EIL", span, source);

    /// <summary>EI0003 (Error): Generator <c>yield</c> statement is deferred until state-machine lowering is implemented.</summary>
    public void ReportUnsupportedYield(TextSpan span, SourceText? source = null) =>
        ReportError("EI0003", "'yield' statements are not yet supported by the EIL lowerer", span, source);

    /// <summary>EI0004 (Error): Unexpanded macro invocation reached EIL lowering.</summary>
    public void ReportUnexpandedMacroInLowering(string macroName, TextSpan span, SourceText? source = null) =>
        ReportError("EI0004", $"unexpanded macro invocation '{macroName}' reached EIL lowering", span, source);

    /// <summary>EI0005 (Error): Missing resolved symbol or metadata token required to lower a site.</summary>
    public void ReportMissingLoweringTarget(string description, TextSpan span, SourceText? source = null) =>
        ReportError("EI0005", $"missing resolved target during EIL lowering: {description}", span, source);

    /// <summary>EI0006 (Warning): Lossy or incomplete metadata emitted during lowering.</summary>
    public void ReportIncompleteLoweringMetadata(string description, TextSpan span, SourceText? source = null) =>
        BuildWarning("EI0006", $"incomplete metadata during lowering: {description}", span, source).Report();
}
