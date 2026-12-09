using System.Collections.Generic;
using Maho.Syntax;
using Maho.Text;

namespace Maho.Diagnostics;

/// <summary>
/// Fluent builder for constructing rich, multi-span diagnostics before reporting them to a <see cref="DiagnosticsManager"/>.
/// </summary>
internal sealed class DiagnosticBuilder
{
    private readonly DiagnosticsManager manager;
    private readonly string code;
    private readonly string message;
    private readonly DiagnosticKind kind;
    private readonly TextSpan primarySpan;
    private readonly SourceText? defaultSource;

    private List<DiagnosticLabel>? labels;
    private List<DiagnosticNote>? notes;
    private List<DiagnosticHelp>? helpMessages;
    private List<DiagnosticSuggestion>? suggestions;
    private Dictionary<string, object?>? customData;
    private ExpansionOrigin? expansionOrigin;

    /// <summary>
    /// Initializes a new <see cref="DiagnosticBuilder"/> targeting the specified diagnostics manager and primary span.
    /// </summary>
    /// <param name="manager">The <see cref="DiagnosticsManager"/> that will receive the built diagnostic.</param>
    /// <param name="code">Stable diagnostic code identifier.</param>
    /// <param name="message">Primary diagnostic message.</param>
    /// <param name="kind">Internal diagnostic severity kind.</param>
    /// <param name="primarySpan">Primary source span associated with the diagnostic.</param>
    /// <param name="defaultSource">Optional fallback source buffer used for the diagnostic and child annotations.</param>
    public DiagnosticBuilder(
        DiagnosticsManager manager,
        string code,
        string message,
        DiagnosticKind kind,
        TextSpan primarySpan,
        SourceText? defaultSource = null)
    {
        this.manager = manager;
        this.code = code;
        this.message = message;
        this.kind = kind;
        this.primarySpan = primarySpan;
        this.defaultSource = defaultSource;
    }

    /// <summary> Adds an annotated label with primary priority (rendered with ^^^^ in severity color). </summary>
    public DiagnosticBuilder WithPrimaryLabel(TextSpan span, string? message = null, SourceText? source = null) =>
        WithLabel(new DiagnosticLabel(span, message, DiagnosticLabelStyle.Primary, source ?? defaultSource));

    /// <summary> Adds an annotated label with secondary priority (rendered with ---- in context color). </summary>
    public DiagnosticBuilder WithSecondaryLabel(TextSpan span, string? message = null, SourceText? source = null) =>
        WithLabel(new DiagnosticLabel(span, message, DiagnosticLabelStyle.Secondary, source ?? defaultSource));

    /// <summary> Adds an explicit <see cref="DiagnosticLabel"/>. </summary>
    public DiagnosticBuilder WithLabel(DiagnosticLabel label)
    {
        labels ??= [];
        labels.Add(label);
        return this;
    }

    /// <summary> Adds a contextual note to the diagnostic. </summary>
    public DiagnosticBuilder WithNote(string message, SourceText? source = null, TextSpan? span = null)
    {
        notes ??= [];
        notes.Add(new DiagnosticNote(message, source ?? defaultSource, span));
        return this;
    }

    /// <summary> Adds actionable remediation advice or a hint. </summary>
    public DiagnosticBuilder WithHelp(string message, SourceText? source = null, TextSpan? span = null)
    {
        helpMessages ??= [];
        helpMessages.Add(new DiagnosticHelp(message, source ?? defaultSource, span));
        return this;
    }

    /// <summary> Adds a multi-edit code suggestion. </summary>
    public DiagnosticBuilder WithSuggestion(DiagnosticSuggestion suggestion)
    {
        suggestions ??= [];
        suggestions.Add(suggestion);
        return this;
    }

    /// <summary> Adds a single-replacement code suggestion. </summary>
    public DiagnosticBuilder WithSuggestion(
        string description,
        TextSpan span,
        string replacementText,
        SourceText? source = null,
        SuggestionApplicability applicability = SuggestionApplicability.MachineApplicable)
    {
        return WithSuggestion(new DiagnosticSuggestion(
            description,
            new TextEdit(span, replacementText, source ?? defaultSource),
            applicability));
    }

    /// <summary> Adds a multi-edit code suggestion with a collection of edits. </summary>
    public DiagnosticBuilder WithSuggestion(
        string description,
        IReadOnlyList<TextEdit> edits,
        SuggestionApplicability applicability = SuggestionApplicability.MachineApplicable)
    {
        return WithSuggestion(new DiagnosticSuggestion(description, edits, applicability));
    }

    /// <summary> Attaches arbitrary metadata for external tooling or IDEs. </summary>
    public DiagnosticBuilder WithCustomData(string key, object? value)
    {
        customData ??= [];
        customData[key] = value;
        return this;
    }

    /// <summary> Attaches macro expansion provenance if this diagnostic occurred within expanded code. </summary>
    public DiagnosticBuilder WithExpansionOrigin(ExpansionOrigin? origin)
    {
        expansionOrigin = origin;
        return this;
    }

    /// <summary> Materializes the configured <see cref="Diagnostic"/> instance. </summary>
    public Diagnostic Build()
    {
        return new Diagnostic(code, message, primarySpan, kind, source: defaultSource)
        {
            Labels = labels ?? (IReadOnlyList<DiagnosticLabel>)[],
            Notes = notes ?? (IReadOnlyList<DiagnosticNote>)[],
            HelpMessages = helpMessages ?? (IReadOnlyList<DiagnosticHelp>)[],
            Suggestions = suggestions ?? (IReadOnlyList<DiagnosticSuggestion>)[],
            CustomData = customData ?? (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>(),
            ExpansionOrigin = expansionOrigin
        };
    }

    /// <summary> Builds the diagnostic and appends it to the target <see cref="DiagnosticsManager"/>. </summary>
    public void Report() => manager.Report(Build());
}
