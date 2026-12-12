using System.Collections.Generic;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Diagnostics;

/// <summary>
/// Internal diagnostic model used while the compiler is still in its analysis stages. It keeps the
/// reporting surface small and stage-agnostic until diagnostics are projected into the public API.
/// </summary>
internal sealed class Diagnostic
{
    private readonly string? message;
    private readonly DiagnosticText foundText;
    private readonly string? context;

    public string DiagnosticCode { get; }
    public TextSpan Span { get; }
    public TextSpan PrimarySpan => Span;
    public DiagnosticKind Kind { get; }
    public string? ExpectedText { get; }
    public DiagnosticMessageKind MessageKind { get; }
    /// <summary>
    /// Source buffer the diagnostic belongs to. Batch analysis uses this to route project-wide
    /// diagnostics back to the correct file result after shared passes have completed.
    /// </summary>
    public SourceText? Source { get; }

    /// <summary> Annotated source spans highlighting primary problem sites and secondary context sites. </summary>
    public IReadOnlyList<DiagnosticLabel> Labels { get; init; } = [];

    /// <summary> Contextual notes attached to the diagnostic. </summary>
    public IReadOnlyList<DiagnosticNote> Notes { get; init; } = [];

    /// <summary> Actionable advice or remediation hints attached to the diagnostic. </summary>
    public IReadOnlyList<DiagnosticHelp> HelpMessages { get; init; } = [];

    /// <summary> Machine-applicable or human-guided code fixes for this diagnostic. </summary>
    public IReadOnlyList<DiagnosticSuggestion> Suggestions { get; init; } = [];

    /// <summary> Arbitrary structured metadata for tooling or IDE extensions. </summary>
    public IReadOnlyDictionary<string, object?> CustomData { get; init; } = new Dictionary<string, object?>();

    /// <summary> Macro expansion provenance if this diagnostic occurred within macro-expanded code. </summary>
    public ExpansionOrigin? ExpansionOrigin { get; init; }

    /// <summary> Materializes the final diagnostic message at the presentation boundary. </summary>
    public string Message => MessageKind switch
    {
        DiagnosticMessageKind.Fixed => message ?? string.Empty,
        DiagnosticMessageKind.Expected => CreateExpectedMessage(ExpectedText ?? string.Empty, foundText, context),
        DiagnosticMessageKind.BadToken => $"invalid token {FormatTokenText(foundText)}",
        _ => string.Empty
    };

    /// <summary>
    /// Captures one reported problem together with its stable code, rendered message, raw source
    /// span, and internal severity category.
    /// </summary>
    public Diagnostic(string diagnosticCode, string message, TextSpan span, DiagnosticKind kind, string? expectedText = null, SourceText? source = null)
    {
        DiagnosticCode = diagnosticCode;
        this.message = message;
        Span = span;
        Kind = kind;
        ExpectedText = expectedText;
        MessageKind = DiagnosticMessageKind.Fixed;
        Source = source;
    }

    /// <summary>
    /// Captures a bad-token lexer diagnostic using the raw found token text and source span.
    /// </summary>
    public Diagnostic(string diagnosticCode, DiagnosticText foundText, TextSpan span, DiagnosticKind kind, SourceText? source = null)
    {
        DiagnosticCode = diagnosticCode;
        this.foundText = foundText;
        Span = span;
        Kind = kind;
        MessageKind = DiagnosticMessageKind.BadToken;
        Source = source ?? foundText.Source;
    }

    /// <summary>
    /// Captures an expectation diagnostic formatted as <c>expected &lt;expectedText&gt; [context], found &lt;foundText&gt;</c>.
    /// </summary>
    public Diagnostic(string diagnosticCode, string expectedText, DiagnosticText foundText, TextSpan span, DiagnosticKind kind, string? context = null, SourceText? source = null)
    {
        DiagnosticCode = diagnosticCode;
        ExpectedText = expectedText;
        this.foundText = foundText;
        Span = span;
        Kind = kind;
        this.context = context;
        MessageKind = DiagnosticMessageKind.Expected;
        Source = source ?? foundText.Source;
    }

    /// <summary>
    /// Returns a copy of this diagnostic with the specified macro expansion provenance attached.
    /// </summary>
    internal Diagnostic WithExpansionOrigin(ExpansionOrigin origin) => MessageKind switch
    {
        DiagnosticMessageKind.Fixed => new Diagnostic(DiagnosticCode, message ?? string.Empty, Span, Kind, ExpectedText, Source)
        {
            Labels = Labels,
            Notes = Notes,
            HelpMessages = HelpMessages,
            Suggestions = Suggestions,
            CustomData = CustomData,
            ExpansionOrigin = origin
        },
        DiagnosticMessageKind.BadToken => new Diagnostic(DiagnosticCode, foundText, Span, Kind, Source)
        {
            Labels = Labels,
            Notes = Notes,
            HelpMessages = HelpMessages,
            Suggestions = Suggestions,
            CustomData = CustomData,
            ExpansionOrigin = origin
        },
        DiagnosticMessageKind.Expected => new Diagnostic(DiagnosticCode, ExpectedText ?? string.Empty, foundText, Span, Kind, context, Source)
        {
            Labels = Labels,
            Notes = Notes,
            HelpMessages = HelpMessages,
            Suggestions = Suggestions,
            CustomData = CustomData,
            ExpansionOrigin = origin
        },
        _ => this
    };

    /// <summary> Formats an expectation diagnostic message from the expected fragment, optional context, and found token. </summary>
    private static string CreateExpectedMessage(string expected, DiagnosticText found, string? context)
    {
        if (string.IsNullOrWhiteSpace(context))
            return $"expected {expected}, found {FormatTokenText(found)}";

        return $"expected {expected} {context}, found {FormatTokenText(found)}";
    }

    /// <summary> Formats raw found token text for display, quoting non-EOF/non-missing tokens. </summary>
    private static string FormatTokenText(DiagnosticText tokenText)
    {
        string materialized = tokenText.Materialize();

        return tokenText.Kind switch
        {
            DiagnosticTextKind.EndOfFile or DiagnosticTextKind.MissingToken => materialized,
            _ when string.IsNullOrEmpty(materialized) => "<end of file>",
            _ => $"'{materialized}'"
        };
    }
}

internal enum DiagnosticMessageKind : byte
{
    Fixed,
    Expected,
    BadToken
}